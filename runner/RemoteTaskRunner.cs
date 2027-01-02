using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentRunner.Execution;
using AgentRunner.WorkContainers;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using ArtifactIngestRequest = AgentStudio.TaskServer.Contracts.RunnerWire.ArtifactIngestRequest;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentRunner;

/// <summary>
/// Runs exactly one task end-to-end on the remote host (RM-5 MVP). The lifecycle:
/// acquire the fenced lease, start heartbeating, prepare the git working tree,
/// spawn the agent CLI with the fetched prompt, ship its output to the server,
/// publish the Git result and fenced completion, upload bounded results/ evidence,
/// and always release the lease. Before removing
/// a worktree it salvages changes to a generation-scoped ref on origin.
/// </summary>
public sealed partial class RemoteTaskRunner
{
    private CodexCaptureRegistration? ModelCallCapture(PersistedRunnerSlot slot,
        bool conflictResolution = false, bool technicalRetry = false)
        => _client.CanDeliverCodexCalls && (slot.RunSpec?.LedgerProjectId ?? slot.ProjectId) is { } project
            && slot.LeaseInstanceId is { } instance && slot.RunId is { } run
            ? new(_options.StateDir, slot.Lease.RunnerId, _options.Hostname, project, run, slot.Lease.LeaseId,
                instance, slot.Lease.FencingToken, ConflictResolution: conflictResolution,
                TechnicalRetry: technicalRetry, CardMode: slot.RunSpec?.CardMode) : null;

    internal static int? EffectiveRunTimeoutSeconds(RunSpecDto? runSpec, bool mechanicalResume)
        => mechanicalResume
            ? Math.Min(runSpec?.RunTimeoutSeconds ?? int.MaxValue,
                MechanicalSessionResumePolicy.DurationCeilingSeconds)
            : runSpec?.RunTimeoutSeconds;

    private sealed class PrelaunchAuthorityException(string message) : Exception(message);

    /// <summary>AGT-5481: the first worker waited the full limit for a sign-in and started no agent.</summary>
    private sealed class SignInWaitExpiredException(string message) : Exception(message);

    internal const int MaxEnvironmentPreparationAttempts = 3;
    private const int MaxArtifactTransferAttempts = 3;

    private readonly RunnerOptions _options;
    private readonly TaskServerClient _client;
    private readonly Action<string> _log;
    private readonly RunnerStateStore _state;
    private readonly RunnerProcessInventoryTracker _inventory;
    private readonly HostOrchestratorJournal? _hostJournal;
    private readonly MonolithResultPushOutbox _resultPushOutbox;

    internal Action<string>? SandboxFailed { get; init; }

    internal RepositoryPushRecovery PushRecovery { get; init; } = RepositoryPushRecovery.Host;

    public RemoteTaskRunner(
        RunnerOptions options,
        TaskServerClient client,
        Action<string> log,
        RunnerStateStore? state = null,
        RunnerProcessInventoryTracker? inventory = null,
        HostOrchestratorJournal? hostJournal = null)
    {
        _options = options;
        _client = client;
        _log = log;
        _state = state ?? new RunnerStateStore(options.StateDir);
        _inventory = inventory ?? new RunnerProcessInventoryTracker();
        _hostJournal = hostJournal;
        _resultPushOutbox = new MonolithResultPushOutbox(options, client, log);
    }

    /// <returns>Process exit code: 0 on a clean handoff, non-zero when the run could not complete.</returns>
    public async Task<int> RunAsync(string taskKey, CancellationToken shutdown)
    {
        // Connectivity preflight: over a reverse tunnel the Task Server is only
        // reachable while the tunnel is up. Probe /healthz first so a dropped
        // connection is reported once, cleanly, as a connection-lost diagnostic
        // that names the tunnel - instead of surfacing as a raw transport error
        // buried in register/lease and reading like a task launch failure.
        var health = await _client.ProbeHealthAsync(shutdown);
        if (health is not null)
        {
            _log($"connection lost: cannot reach the task server at {_options.ServerUrl} ({health}). " +
                 "Verify the reverse tunnel / autossh service is up (agent-host --health-check) before assigning tasks.");
            return 4;
        }
        _log("preflight ok: task server reachable");

        // Register the runner identity first: the server's X-Client-Id boundary
        // rejects every write (lease, logs, artifacts, completion) from an
        // unregistered id with 401, so this must precede the lease acquire.
        var clientId = await _client.RegisterAsync(_options.RunnerName, "service", shutdown);
        _log($"registered runner identity '{_options.RunnerName}' as client '{clientId}'");
        await new DurableHandoffRecovery(_options, _client, _log).RecoverAllAsync(shutdown, _state.LoadAll());
        await _resultPushOutbox.ReplayAsync(shutdown);

        _log($"acquiring lease for task '{taskKey}' as runner '{_options.RunnerId}' ({_options.RunnerName})");
        var acquire = await _client.AcquireLeaseAsync(new RunLeaseAcquireRequest(
            taskKey, _options.RunnerId, _options.RunnerName, _options.Hostname,
            Environment.ProcessId, _options.BackendName, _options.TtlSeconds,
            LeaseInstanceId: _client.RunnerInstanceId), shutdown);

        if (!acquire.Granted || acquire.Lease is null)
        {
            _log($"lease not granted: {acquire.Outcome} - {acquire.Message}");
            return 2;
        }

        var lease = acquire.Lease;
        _log($"lease {lease.LeaseId} granted, fencing token {lease.FencingToken}, expires {lease.ExpiresAt:o}");
        // AGT-5331: the server files the run under the card's authority key,
        // which can differ from the name given on the command line.
        if (!string.IsNullOrWhiteSpace(lease.TaskKey)) taskKey = lease.TaskKey;

        RunSpecDto? runSpec = null;
        if (ProviderAuthEnvironment.FederationProvider(_options.CliType) is { } provider
            && _client.CreateProviderFederationClient(taskKey, lease, TimeProvider.System) is { } federation)
        {
            try
            {
                if (await federation.ReadModeAsync(provider, shutdown) is not null)
                    runSpec = new(CliType: _options.CliType, FederatedProviderAuth: true);
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException
                or IOException or JsonException)
            {
                _log($"Could not confirm provider authentication for attempt {lease.AttemptId}.");
                await ReleaseWithRetryAsync(lease, "provider-federation-unavailable");
                return 3;
            }
        }
        return await RunClaimedAsync(taskKey, lease, shutdown, runSpec: runSpec);
    }

    /// <summary>Runs a daemon-claimed task using the lease minted by the atomic claim endpoint.</summary>
    public async Task<int> RunClaimedAsync(
        string taskKey,
        RunLeaseInfoDto lease,
        CancellationToken shutdown,
        string? projectId = null,
        string? repositoryUrl = null,
        string? defaultBranch = null,
        string? taskKind = null,
        string? runId = null,
        string? leaseInstanceId = null,
        RunSpecDto? runSpec = null,
        CancellationToken daemonShutdown = default,
        // AGT-2870: the salvage a previous round of this card left behind. The
        // server sends it with the claim, so the worktree below starts on the
        // rescued work instead of on the integration branch.
        string? continuationBaseRef = null,
        string? continuationBaseSha = null,
        AgentStudio.TaskServer.Contracts.SessionContinuationLedgerEntry? previousSession = null,
        AgentStudio.TaskServer.Contracts.MechanicalRoundDelta? mechanicalDelta = null,
        string? freshRunReason = null,
        IReadOnlyList<string>? requiredCapabilities = null,
        // AGT-3056: "review-fix-round" makes the base required for the worktree.
        string? continuationBaseReason = null,
        string? claimSubjectId = null,
        AgentStudio.TaskServer.Contracts.WorkPermitAcceptanceDto? hostPermit = null,
        PersistedRunnerSlot? pendingSlot = null,
        PhysicalHostGrant? physicalGrant = null)
    {
        if (_state.LoadAll().FirstOrDefault(slot =>
                string.Equals(slot.TaskKey, taskKey, StringComparison.OrdinalIgnoreCase)
                && HasTerminalDelivery(slot)) is { } finishing)
        {
            _log($"coding-claim-held-for-finalization task={taskKey} attempt={lease.AttemptId}");
            if (finishing.Lease.LeaseId != lease.LeaseId || finishing.Lease.FencingToken != lease.FencingToken)
                await ReleaseWithRetryAsync(lease, "runner-finalization-pending");
            return 3;
        }

        string? agyHold = null;
        CliSelection.Selection? selection = null;
        try { selection = CliSelection.Resolve(_options, runSpec); }
        catch (CliExecutionUnavailableException) { agyHold = CliSelection.ExecutionUnavailable; }
        if (selection?.CliType == CliSelection.GeminiCli
            && CodingAgentRunner.Model.CliPermissionModes.Normalize(runSpec?.PermissionMode)
                == CodingAgentRunner.Model.CliPermissionModes.WorkspaceWrite
            && !await AgySandboxProbe.Shared.IsReadyAsync(selection.FileName, shutdown))
            agyHold = AgySandboxProbe.Unavailable;
        if (agyHold is not null)
        {
            _log($"coding claim held before execution task={taskKey} reason={agyHold}");
            if (await ReleaseWithRetryAsync(lease, agyHold))
                SettleRejectedPermit(hostPermit, pendingSlot);
            return 2;
        }

        if (runSpec?.FederatedProviderAuth != true && selection!.CliType == CliSelection.ClaudeCli
            && (ProviderCredentialMonitor.Inspect(selection.FileName).SignInKind == ProviderCredentialMonitor.InteractiveClaudeFile
                || ProviderAuthProbe.Shared.Current(selection.FileName).Signal is
                    ProviderAccessClassifier.SignInExpiredSignal or ProviderAccessClassifier.InteractiveSignInUnsupportedSignal))
        {
            _log($"coding claim returned before execution task={taskKey}: {ProviderAuthProbe.Shared.Current(selection.FileName).Detail}");
            if (await ReleaseWithRetryAsync(lease, "provider-sign-in-unavailable"))
                SettleRejectedPermit(hostPermit, pendingSlot);
            return 2;
        }

        var isProjectClone = !string.IsNullOrWhiteSpace(projectId);
        if (isProjectClone && string.IsNullOrWhiteSpace(repositoryUrl))
        {
            _log(
                $"remote-runner-project-not-remote-capable projectId={projectId ?? "unknown"} " +
                $"task={taskKey} reason=repository-url-not-configured");
            if (await ReleaseAsync(lease, CancellationToken.None))
                SettleRejectedPermit(hostPermit, pendingSlot);
            return 2;
        }
        if (!WorkstationProfile.TryAdmitClaim(
                _options, repositoryUrl, requiredCapabilities, out var workstationReason))
        {
            _log($"workstation claim rejected before execution task={taskKey} reason={workstationReason}");
            if (await ReleaseWithRetryAsync(lease, "workstation-admission-rejected"))
                SettleRejectedPermit(hostPermit, pendingSlot);
            return 2;
        }

        _log($"running claimed task '{taskKey}' with lease {lease.LeaseId}, fencing token {lease.FencingToken}");

        var workspace = new GitWorkspace(
            _options,
            taskKey,
            _log,
            projectId,
            repositoryUrl,
            defaultBranch,
            isProjectClone,
            sourceRunAttemptId: runId ?? lease.AttemptId ?? lease.LeaseId,
            fencingToken: lease.FencingToken,
            continuationBaseRef: continuationBaseRef,
            continuationBaseSha: continuationBaseSha,
            continuationBaseReason: continuationBaseReason,
            taskTitle: runSpec?.TaskTitle,
            requiresContinuationBase: mechanicalDelta is not null
                || MechanicalRoundFallbackPolicy.RequiresPreparedCheckout(freshRunReason),
            commitCoAuthor: runSpec?.CommitCoAuthor)
        {
            PushRecovery = PushRecovery,
        };
        var slot = pendingSlot ?? _state.Create(
            taskKey, lease, workspace.RepoPath, runId, leaseInstanceId,
            projectId, repositoryUrl, defaultBranch, taskKind, runSpec, physicalGrant);
        slot = _state.Save(slot with
        {
            Lease = lease,
            PreviousSession = previousSession,
            MechanicalDelta = mechanicalDelta,
            FreshRunReason = freshRunReason,
            ClaimSubjectId = claimSubjectId,
        });
        // Confirm only after the slot and the claim metadata are durable.
        // No execution or worker evidence can be created before this write.
        if (hostPermit is not null)
            _hostJournal!.ConfirmSlot(hostPermit, slot);
        return await RunPersistedAsync(
            slot,
            workspace,
            shutdown,
            reattach: false,
            daemonShutdown);
    }

    private void SettleRejectedPermit(
        AgentStudio.TaskServer.Contracts.WorkPermitAcceptanceDto? permit,
        PersistedRunnerSlot? pendingSlot)
    {
        if (permit is not null)
            _hostJournal!.RecordSettlement(permit);
        if (pendingSlot is not null)
            _state.Delete(pendingSlot);
    }

    private void DeleteSettledSlot(PersistedRunnerSlot slot)
    {
        _hostJournal?.RecordSettlement(slot);
        _state.Delete(slot);
    }

    /// <summary>Continue a positively verified detached process from durable host state.</summary>
    public async Task<int> ReattachAsync(
        PersistedRunnerSlot slot,
        CancellationToken stopRun,
        CancellationToken daemonShutdown = default)
    {
        _log($"reattaching task '{slot.TaskKey}' attempt {slot.AttemptId} pid={slot.ProcessId} worktree={slot.WorktreePath}");
        // Restore the recorded base SHA: this process never prepared the worktree,
        // and without it the completion would be assembled with no envelope trio
        // after every daemon restart.
        if (slot.PendingCompletion is not null)
        {
            _log($"coding-finalization-redrive task={slot.TaskKey} attempt={slot.AttemptId} retry={slot.Finalization?.Attempts ?? 0}");
            return await ReplayLegacyCompletionAsync(slot, daemonShutdown);
        }
        var workspace = WorkspaceFor(slot);
        return await RunPersistedAsync(
            slot,
            workspace,
            stopRun,
            reattach: true,
            daemonShutdown);
    }

    internal static bool HasTerminalDelivery(PersistedRunnerSlot slot)
        => slot.PendingCompletion is not null
           || DurableAgentProcess.InspectForReattach(slot).Result is not null
           || WorkContainerResultSpool.For(slot).OwnsAttempt;

    private async Task<int> ReplayLegacyCompletionAsync(
        PersistedRunnerSlot slot, CancellationToken shutdown)
    {
        try
        {
            if (!slot.CompletionAcknowledged)
                slot = await SendLegacyCompletionAsync(slot, shutdown);
            _log($"task '{slot.TaskKey}' handed back to the local board; finalizationRetries={slot.Finalization?.Attempts ?? 0}");
            if (!await ReleaseSettledAsync(slot, "legacy completion acknowledged")) return 5;
            return slot.PendingCompletion!.Outcome is "Done" or "NoOp" ? 0 : 1;
        }
        catch (TaskServerException ex) when (IsDisplacedCompletion(ex.ErrorCode))
        {
            DiscardDisplacedFinalization(slot, ex.ErrorCode!, ex.Message);
            return 3;
        }
        catch (Exception ex) when (!shutdown.IsCancellationRequested)
        {
            DeferFinalization(slot, slot.Finalization?.Teardown, ex);
            return 5;
        }
    }

    private async Task<PersistedRunnerSlot> SendLegacyCompletionAsync(
        PersistedRunnerSlot slot, CancellationToken ct)
    {
        var request = slot.PendingCompletion!;
        var response = await _client.CompleteRunAsync(request, ct);
        if (response is null
            || (response.RunAttemptId is not null
                && !string.Equals(response.RunAttemptId, request.AttemptId, StringComparison.Ordinal)))
            throw new TaskServerException(502, "Task Server returned no matching completion acknowledgement.");
        LogRecordedCompletion(request, response);
        return _state.Save(slot with { CompletionAcknowledged = true });
    }

    private void DiscardDisplacedFinalization(PersistedRunnerSlot slot, string outcome, string reason)
    {
        _log($"coding-finalization-displaced task={slot.TaskKey} attempt={slot.AttemptId} fence={slot.Lease.FencingToken} outcome={outcome} reason={OneLine(reason)}");
        RunnerPreparationCopies.Release(_options.WorkDir, slot, _log);
        // The server moved the authority on; the host permit of this attempt is settled too.
        DeleteSettledSlot(slot);
    }

    /// <summary>
    /// A completion or finalization custody the Task Server refused because the
    /// attempt is no longer the current authority. <c>StaleToken</c> is the lease
    /// endpoint's name for a stale fence, an authority epoch mismatch, or a
    /// superseded (for example operator-revoked) attempt (AGT-5306).
    /// </summary>
    internal static bool IsDisplacedCompletion(string? classification)
        => classification is "Superseded" or "StaleFence" or "AuthorityEpochMismatch" or "SubjectMismatch"
            or StaleTokenOutcome;

    /// <summary>
    /// The lease endpoint maps <c>StaleFence</c>, <c>AuthorityEpochMismatch</c>
    /// and <c>Superseded</c> to this outcome. The runner holds nothing left to
    /// release or finalize for such an attempt.
    /// </summary>
    internal const string StaleTokenOutcome = "StaleToken";

    /// <summary>
    /// Lease release outcomes that leave this runner holding nothing for the
    /// attempt. A transport failure, a 5xx answer or a timeout never reaches
    /// this check: it throws and keeps the durable slot fail-closed.
    /// </summary>
    internal static bool IsSettledRelease(string? outcome)
        => outcome is not null
           && (string.Equals(outcome, "Released", StringComparison.OrdinalIgnoreCase)
               || string.Equals(outcome, "NotHeld", StringComparison.OrdinalIgnoreCase)
               || string.Equals(outcome, "Expired", StringComparison.OrdinalIgnoreCase)
               || string.Equals(outcome, "NotFound", StringComparison.OrdinalIgnoreCase)
               || string.Equals(outcome, "AlreadyReleased", StringComparison.OrdinalIgnoreCase)
               || outcome is "Superseded" or "StaleFence" or StaleTokenOutcome);

    /// <summary>
    /// A release the Task Server refuses because the lease is no longer active,
    /// the fence moved on, or the run lease does not exist leaves this runner
    /// holding nothing, the same as a settled outcome body (AGT-5333 D5). The
    /// release of an earlier attempt may have committed while its answer timed
    /// out. <c>completion-pending</c> stays unsettled: the fenced result handoff
    /// still owns the run.
    /// </summary>
    internal static bool IsSettledReleaseRefusal(TaskServerException exception)
        => exception.StatusCode switch
        {
            409 => exception.ErrorCode is "lease-not-active" or "stale-fence",
            404 => exception.ErrorCode is "not-found",
            _ => false,
        };

    private void DeferFinalization(PersistedRunnerSlot slot, WorktreeTeardownResult? teardown, Exception ex)
    {
        var pending = FinalizationRetryPolicy.Schedule(
            slot.Finalization, DescribeTransportFault(ex), teardown, DateTime.UtcNow);
        _state.Save(slot with { Phase = FinalizationRetryPolicy.Phase, Finalization = pending });
        _log(
            $"coding-finalization-deferred task={slot.TaskKey} attempt={slot.AttemptId} "
            + $"retry={pending.Attempts} pendingSince={pending.PendingSinceUtc:o} "
            + $"nextAttempt={pending.NextAttemptAtUtc:o} reason={pending.LastReason}");
    }

    public Task<bool> ReleaseDeadAsync(PersistedRunnerSlot slot, string reason)
        => ReleaseDeadAsync(slot, reason, CancellationToken.None);

    internal async Task<bool> ReleaseDeadAsync(PersistedRunnerSlot slot, string reason, CancellationToken ct)
    {
        _log($"releasing dead persisted attempt task={slot.TaskKey} attempt={slot.AttemptId}: {reason}");
        if (slot.PhysicalGrant is not null) ReleaseWorkerCgroup(slot);
        RunnerPreparationCopies.Release(_options.WorkDir, slot, _log);
        if (slot.ProjectDefinitionRefusal is { } refusal)
        {
            if (!await ReleaseWithRetryAsync(slot.Lease, ProjectDefinitionIssueText.Incompatibility, detail: refusal, ct: ct))
                return false;
            DeleteSettledSlot(slot);
            return true;
        }
        var authorityExhausted = string.Equals(
            slot.Phase,
            "authority-deadline-exhausted",
            StringComparison.Ordinal);
        // A slot whose worker died still owns the only copy of that attempt's
        // work. Salvage it under the attempt's own generation ref before the
        // lease goes: after the release the next claim can only quarantine it.
        // An exhausted deadline is the normal case after a host outage. The ref
        // carries the attempt and its fence, so a late publication replaces nothing.
        var handoff = await SalvageLostWorkerAsync(
            slot, WorkspaceFor(slot), reason, shipper: null, ct, discardCleanWorktree: true);
        var outcome = authorityExhausted
            ? "authority-deadline-exhausted"
            : LostWorkerRecoveryPolicy.ReleaseOutcome;
        if (await ReleaseWithRetryAsync(slot.Lease, outcome, handoff, ct: ct))
        {
            DeleteSettledSlot(slot);
            return true;
        }

        _log($"dead attempt state retained for release retry: {slot.TaskKey}");
        return false;
    }

    /// <summary>
    /// End the worker of an attempt an operator stopped, and compose the outcome
    /// the card will carry. The worker's process tree is its cgroup, so the
    /// cgroup kill is what a forking agent cannot escape; the reaper covers a
    /// host without a delegated subtree.
    /// </summary>
    private async Task<RunOutcome> StopRequestedAsync(
        PersistedRunnerSlot slot,
        GitWorkspace workspace,
        LogShipper shipper,
        RunStopDirectiveDto directive,
        Task heartbeatTask)
    {
        await SafeAwait(heartbeatTask);
        DurableAgentProcess.Attach(slot).Kill();
        var killed = ReleaseWorkerCgroup(slot);
        if (Directory.Exists(workspace.RepoPath))
            await WorktreeProcessReaper.ReapAsync(workspace.RepoPath, _log, CancellationToken.None);
        var line =
            $"[runner] operator-stop attempt={slot.AttemptId} reason={directive.Reason} " +
            $"requestedBy={directive.RequestedBy ?? "unknown"} terminatedProcesses={killed}";
        _log(line);
        shipper.Add("system", line);
        try { await shipper.FlushAsync(CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"operator-stop evidence could not be shipped: {ex.Message}");
        }
        return new RunOutcome(
            RunOutcomeKind.Stopped,
            $"The run was stopped by an operator ({directive.Reason}).");
    }

    /// <summary>
    /// Preserve the stopped attempt's work on its generation-scoped salvage ref.
    /// A salvage failure must not swallow the stop itself: the card is handed
    /// back either way, with the retained worktree named in the journal.
    /// </summary>
    private async Task<WorktreeTeardownResult> SecureStoppedWorktreeAsync(
        PersistedRunnerSlot slot,
        GitWorkspace workspace)
    {
        if (!Directory.Exists(workspace.RepoPath)) return WorktreeTeardownResult.NoWork;
        try
        {
            return await workspace.TeardownAsync(
                RunOutcomeKind.Stopped.ToString(),
                slot.RunId ?? slot.Lease.AttemptId ?? slot.AttemptId,
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !workspace.HasUnretainedResultPushReceipt)
        {
            _log(
                $"operator-stop-salvage-failed task={slot.TaskKey} attempt={slot.AttemptId} " +
                $"path={workspace.RepoPath} error={ex.Message}; worktree retained");
            return WorktreeTeardownResult.NoWork;
        }
    }

    /// <summary>
    /// Inventory whatever evidence the stopped run already wrote without
    /// allowing result-file I/O to block the code handoff. The empty manifest
    /// remains a valid immutable-envelope identity; the inventory failure is
    /// reported before settlement as a partial artifact outcome.
    /// </summary>
    private async Task<ArtifactTransferPlan> PrepareResultsSafeAsync(
        string taskKey,
        string attemptId,
        ArtifactTransferLimitsResponse limits,
        DurableRunOutbox? outbox)
    {
        try
        {
            await ResultOwnershipRepair.EnsureOwnedAsync(
                taskKey, ResultsDir(taskKey), _log, CancellationToken.None);
            return await PrepareResultsAsync(
                taskKey, attemptId, limits, outbox, CancellationToken.None);
        }
        catch (UnauthorizedAccessException ex) when (
            !ex.Message.StartsWith("Result ownership repair failed:", StringComparison.Ordinal))
        {
            try
            {
                await ResultOwnershipRepair.RepairOrThrowAsync(
                    taskKey, ResultsDir(taskKey), _log, CancellationToken.None);
                return await PrepareResultsAsync(
                    taskKey, attemptId, limits, outbox, CancellationToken.None);
            }
            catch (Exception retryError) when (retryError is not OperationCanceledException)
            {
                return FailurePlan(retryError);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FailurePlan(ex);
        }

        ArtifactTransferPlan FailurePlan(Exception ex)
        {
            var issue = new ArtifactTransferIssue(
                "results/",
                0,
                $"result inventory failed ({OneLine(ex.Message)})",
                ArtifactTransferOutcomes.TransferFailed);
            var manifest = BuildArtifactManifest([]);
            outbox?.Enqueue("artifact-manifest", manifest.Json);
            _log($"result artifact inventory failed task={taskKey}; delivery will continue: {OneLine(ex.Message)}");
            return new ArtifactTransferPlan(limits, [], [issue], manifest);
        }
    }

    /// <summary>
    /// The workspace of a persisted slot, restored with the same generation
    /// identity the slot was claimed under. Both reattachment and lost-worker
    /// salvage need it, and both must keep publishing under the attempt's own
    /// fenced refs rather than an anonymous one.
    /// </summary>
    private GitWorkspace WorkspaceFor(PersistedRunnerSlot slot)
        => new(
            _options, slot.TaskKey, _log, slot.ProjectId, slot.RepositoryUrl, slot.DefaultBranch,
            restoredBaseSha: slot.BaseSha,
            sourceRunAttemptId: slot.RunId ?? slot.Lease.AttemptId ?? slot.AttemptId,
            fencingToken: slot.Lease.FencingToken,
            taskTitle: slot.RunSpec?.TaskTitle,
            commitCoAuthor: slot.RunSpec?.CommitCoAuthor)
        {
            PushRecovery = PushRecovery,
        };

    /// <summary>
    /// Preserve and describe what a lost detached worker left behind: the crash
    /// evidence it wrote, the counters of the cgroup it died in, and the salvage
    /// ref its work is published under. Never throws - a failed salvage retains
    /// the worktree for the next pickup's quarantine path, which is still better
    /// than blocking the release the card is waiting for.
    /// </summary>
    private async Task<LostWorkerHandoff> SalvageLostWorkerAsync(
        PersistedRunnerSlot slot,
        GitWorkspace workspace,
        string detail,
        LogShipper? shipper,
        CancellationToken ct = default,
        bool discardCleanWorktree = false)
    {
        ct.ThrowIfCancellationRequested();
        var recorded = LostWorkerHandoff.ReadRecorded(slot.WorkerDirectory);
        var attemptId = slot.RunId ?? slot.Lease.AttemptId ?? slot.AttemptId;
        var evidence = WorkerCrashEvidenceReader.Read(slot.WorkerDirectory);
        foreach (var line in evidence.Describe(attemptId, detail))
        {
            _log(line);
            shipper?.Add("system", line);
        }
        if (shipper is not null)
        {
            try { await shipper.FlushAsync(CancellationToken.None); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log($"worker-lost evidence could not be shipped: {ex.Message}");
            }
        }

        var action = LostWorkerRecoveryPolicy.Decide(
            Directory.Exists(workspace.RepoPath),
            readOnlyCheckout: false,
            hasFencedGeneration: true);
        if (action == LostWorkerRecoveryAction.None)
            return recorded ?? new LostWorkerHandoff(null, null, evidence.HandoffDetail);

        UndeliveredWork? work = null;
        if (discardCleanWorktree)
        {
            try
            {
                work = await workspace.InspectUndeliveredWorkAsync(ct);
                if (work is { IsClean: true })
                {
                    await workspace.RemoveCleanWorktreeAsync(work, ct);
                    _log($"worker-lost-worktree-clean task={slot.TaskKey} attempt={attemptId}; nothing to save");
                    return new LostWorkerHandoff(null, null, evidence.HandoffDetail);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only the file count is lost. The worktree is saved below.
                _log($"worker-lost-inspection-failed task={slot.TaskKey} attempt={attemptId} error={OneLine(ex.Message)}");
            }
        }

        LostWorkerHandoff Handoff(WorktreeTeardownResult result) => new(
            result.Reconciliation?.RecoveryBranch ?? result.Branch,
            result.Reconciliation?.RecoveryCommitSha ?? result.ResultSha,
            evidence.HandoffDetail,
            work?.ChangedFiles);

        try
        {
            var teardown = await workspace.TeardownAsync(
                LostWorkerRecoveryPolicy.Outcome,
                attemptId,
                ct,
                beforeRemoval: secured =>
                {
                    if (Handoff(secured) is { HasSalvage: true } published) published.Record(slot.WorkerDirectory);
                });
            var handoff = Handoff(teardown);
            var (branch, sha) = (handoff.SalvageBranch, handoff.SalvageCommitSha);
            if (string.IsNullOrWhiteSpace(branch) || string.IsNullOrWhiteSpace(sha))
            {
                _log(
                    $"worker-lost-salvage-empty task={slot.TaskKey} attempt={attemptId}; " +
                    "the worktree held no work to continue from");
                return recorded ?? new LostWorkerHandoff(null, null, evidence.HandoffDetail);
            }
            _log(
                $"worker-lost-salvaged task={slot.TaskKey} attempt={attemptId} " +
                $"fence={slot.Lease.FencingToken} ref=refs/heads/{branch} sha={sha}");
            // The rest of an interrupted removal says nothing about the saved files.
            return recorded is not null && recorded.SalvageCommitSha == sha ? recorded : handoff;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log(
                $"worker-lost-salvage-failed task={slot.TaskKey} attempt={attemptId} " +
                $"path={workspace.RepoPath} error={ex.Message}; worktree retained");
            return recorded ?? new LostWorkerHandoff(null, null, evidence.HandoffDetail);
        }
    }

    /// <summary>
    /// Purges a deferred finalization whose delivery has meanwhile reached the
    /// Task Server on the durable plane. The outbox recovery pass owns that
    /// replay, so re-driving the worker here would journal and upload the same
    /// artifacts a second time under fresh sequences.
    /// </summary>
    public async Task<bool> ReleaseSettledAsync(PersistedRunnerSlot slot, string reason)
    {
        await WorkContainerExecutor.RecoverPendingResultAsync(_options.StateDir, WorkResultOwner.From(slot),
            slot.BaseSha, CancellationToken.None, credentialSource: () => _client.CreatePersistedGitCredentialSource(slot),
            abandon: true);
        RunnerPreparationCopies.Release(_options.WorkDir, slot, _log);
        _log($"releasing settled persisted attempt task={slot.TaskKey} attempt={slot.AttemptId}: {reason}");
        if (_client.UsesDurableTaskServer)
        {
            // Outbox recovery has already delivered the fenced completion.
            // A completed v1 lease has nothing left for the runner to release.
            _client.ForgetCompletedLease(slot.TaskKey, slot.Lease.LeaseId);
            DeleteSettledSlot(slot);
            return true;
        }
        if (await ReleaseWithRetryAsync(slot.Lease, "runner-finalization-settled"))
        {
            DeleteSettledSlot(slot);
            return true;
        }

        _log($"settled attempt state retained for release retry: {slot.TaskKey}");
        return false;
    }

    private Task<int> RunPersistedAsync(
        PersistedRunnerSlot slot,
        GitWorkspace workspace,
        CancellationToken shutdown,
        bool reattach,
        CancellationToken daemonShutdown = default)
        => RunnerPreparationCopies.DuringAttemptAsync(_options.WorkDir, slot, _state, daemonShutdown,
            () => RunPersistedCoreAsync(slot, workspace, shutdown, reattach, daemonShutdown), _log);

    private async Task<int> RunPersistedCoreAsync(
        PersistedRunnerSlot slot,
        GitWorkspace workspace,
        CancellationToken shutdown,
        bool reattach,
        CancellationToken daemonShutdown = default)
    {
        var taskKey = slot.TaskKey;
        var lease = slot.Lease;
        var containerSpool = WorkContainerResultSpool.For(slot);
        var containerAttempt = containerSpool.OwnsAttempt;
        // A reattached or imported worker may already have produced output. A fresh
        // claim owns preparation only until Start returns, even if saving its PID fails.
        var preparingWorker = !reattach && !containerAttempt;
        var containerOwner = WorkResultOwner.From(slot);
        Task DiscardContainerAsync(CancellationToken ct) =>
            WorkContainerExecutor.RecoverPendingResultAsync(_options.StateDir, containerOwner, slot.BaseSha, ct,
                credentialSource: () => _client.CreatePersistedGitCredentialSource(slot), abandon: true);
        var inventoryRunId = slot.RunId ?? slot.AttemptId;
        using var inventoryRegistration = _inventory.Track(
            inventoryRunId,
            taskKey,
            workspace.RepoPath);
        if (slot.ProcessId is > 0)
            _inventory.AttachProcess(inventoryRunId, slot.ProcessId.Value);

        var outbox = _client.UsesDurableTaskServer
            ? DurableRunOutbox.Open(
                Path.Combine(_options.WorkDir, "outbox"),
                _client.OutboxAuthority(taskKey))
            : null;
        using var activeOutbox = outbox?.MarkActive();
        using var stopRun = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var authority = _client.UsesDurableTaskServer
            ? DurableLeaseAuthority.Open(
                slot.WorkerDirectory,
                lease.ExpiresAt,
                TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatSeconds)),
                initiallyConfirmed: !reattach, honorHandoffRenewal: containerAttempt)
            : null;
        var heartbeat = new LeaseHeartbeat(
            _client,
            _options,
            lease,
            _log,
            inventory: _inventory,
            authority: authority,
            capacityWait: () => ProviderAdmissionState.Read(
                (_state.LoadAll().FirstOrDefault(item => item.AttemptId == slot.AttemptId) ?? slot).WorkerDirectory)?.Wait);
        Func<Task>? confirmReattachedStart = null;
        if (reattach
            && (_client.UsesDurableTaskServer || CliSelection.Describe(_options, slot.RunSpec).CliType != CliSelection.ClaudeCli)
            && slot.ProcessId is > 0
            && slot.RunSpec?.FollowUp is { } reattachedFollowUp
            && DurableAgentProcess.StartedWithClaimedFollowUp(
                slot.WorkerDirectory,
                reattachedFollowUp))
        {
            // The daemon may have stopped after the worker was launched but
            // before its start acknowledgement reached the Task Server. The
            // detached worker spec contains the exact prompt handed to the
            // still-running process. Repeat the idempotent hash only when that
            // prompt contains this claim's complete identity-marked block.
            // A worker that still waits for a sign-in may give the card back, so
            // its follow-up stays recoverable until the worker is admitted.
            confirmReattachedStart = () =>
            {
                heartbeat.ConfirmWorkerStartedWithPrompt(reattachedFollowUp.PromptSha256);
                return Task.CompletedTask;
            };
            if (ProviderAdmissionState.Passed(slot.WorkerDirectory))
                await confirmReattachedStart();
        }
        using var heartbeatShutdown = CancellationTokenSource.CreateLinkedTokenSource(
            shutdown,
            daemonShutdown);
        // A legacy terminal slot can be settled after its running lease expired.
        // Its explicit finalization renewal below serializes against new claims.
        var recoveringLegacyResult = reattach && outbox is null && HasTerminalDelivery(slot);
        var heartbeatTask = recoveringLegacyResult
            ? Task.CompletedTask
            : heartbeat.RunAsync(stopRun, heartbeatShutdown.Token, exactContainerAuthority: containerAttempt);

        outbox?.Enqueue("status", JsonSerializer.Serialize(
            new { phase = "claimed", taskKey },
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var shipper = new LogShipper(
            _client,
            taskKey,
            lease,
            _log,
            outbox,
            authority);
        workspace.PushRefusalRecorded = line => shipper.Add("system", line);
        workspace.ResultPushRecorded = receipt => RecordResultPushAsync(lease, outbox, receipt);
        var shipperTask = shipper.RunAsync(TimeSpan.FromSeconds(5), stopRun.Token);
        ArtifactTransferLimitsResponse? artifactLimits = null;
        var outcome = new RunOutcome(RunOutcomeKind.Unknown, "Runner ended before a terminal outcome was recorded.");
        var outcomeDecision = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            lease.AttemptId ?? lease.LeaseId,
            ExecutionAttemptKind.Coding,
            DurableOutputState: DurableOutputState.Missing));
        IReadOnlyList<string> outputLines = [];
        var handedBack = false;
        var teardownAttempted = false;
        var releaseOnly = false;
        string? infrastructureFailureCode = null;
        string? infrastructureFailureDetail = null;
        var daemonHandedOff = false;
        var lostWorker = LostWorkerHandoff.None;
        var missingContainerResult = false;
        // AGT-2869: a finalization that could not reach a restarting Task
        // Server is deferred, not abandoned. The slot stays persisted in
        // "finalizing" and the daemon's poll loop re-drives this exact attempt.
        var finalizationDeferred = false;
        var finalizationRetries = slot.Finalization?.Attempts ?? 0;
        var securedTeardown = slot.Finalization?.Teardown;
        DurableArtifactManifest? artifactManifest = null;
        ArtifactTransferPlan? artifactPlan = null;
        if (finalizationRetries > 0)
        {
            // "retry=N" counts the finalization attempts that already failed,
            // so the in-flight line, the journal, and the completion all quote
            // the same number.
            var pending = slot.Finalization!;
            _log(
                $"coding-finalization-redrive task={taskKey} attempt={slot.AttemptId} "
                + $"retry={finalizationRetries} pendingSince={pending.PendingSinceUtc:o} "
                + $"lastReason={pending.LastReason}");
            shipper.Add(
                "system",
                $"[runner] finalization-retry {finalizationRetries} "
                + $"pendingSince={pending.PendingSinceUtc:O} lastReason={pending.LastReason}");
        }
        try
        {
            if (containerAttempt)
            {
                if (authority is null)
                    throw new InvalidDataException("Container recovery requires fenced Task Server authority.");
                using var observation = CancellationTokenSource.CreateLinkedTokenSource(stopRun.Token, daemonShutdown);
                await authority.WaitForConfirmedAsync(observation.Token);
                await WorkContainerExecutor.RecoverPendingResultAsync(_options.StateDir, containerOwner, slot.BaseSha,
                    observation.Token, authority.WaitForConfirmedAsync, () => _client.CreatePersistedGitCredentialSource(slot));
                if (!containerSpool.IsExported)
                {
                    missingContainerResult = true;
                    throw new DetachedWorkerLostException(WorkContainerResultSpool.MissingResultReason);
                }
            }
            artifactLimits = await _client.GetArtifactTransferLimitsAsync(taskKey, stopRun.Token);
            _log(
                $"result-artifact-budget task={taskKey} "
                + $"fileBytes={artifactLimits.TransferFileLimitBytes} totalBytes={artifactLimits.MaxTotalBytes} "
                + $"requestBytes={artifactLimits.MaxRequestBodyBytes}");
            var exported = containerSpool.ReadExport();
            await using var reattachedFederation = reattach && exported is null
                ? await RestoreProviderFederationAsync(slot, stopRun.Token, daemonShutdown)
                : null;
            var execution = exported is not null
                ? await ImportContainerResultAsync(slot, workspace, exported, outbox, authority, shipper, stopRun.Token)
                : reattach
                ? await AwaitDetachedAsync(
                    slot,
                    workspace,
                    shipper,
                    outbox,
                    stopRun.Token,
                    daemonShutdown,
                    operatorStopRequested: () => heartbeat.StopRequest is not null,
                    onAdmitted: confirmReattachedStart)
                : await ExecuteAsync(
                    slot,
                    workspace,
                    shipper,
                    outbox,
                    artifactLimits,
                    stopRun,
                    shutdown,
                    daemonShutdown,
                    heartbeat,
                    onWorkerStarted: () => preparingWorker = false);
            outcome = execution.Outcome;
            outcomeDecision = execution.Decision;
            if (outcomeDecision.RawFacts.CodexSandboxFailure is { } failure)
                SandboxFailed?.Invoke(failure);
            outputLines = execution.OutputLines;
            var latest = _state.LoadAll().FirstOrDefault(candidate => candidate.AttemptId == slot.AttemptId);
            if (latest?.WorkflowDeliveryBlocker is { } recordedBlocker)
            {
                outcome = new RunOutcome(RunOutcomeKind.Blocked, recordedBlocker);
                outcomeDecision = ExecutionOutcomeAdapter.Classify(outcomeDecision.RawFacts with
                {
                    WorkflowDeliveryFailure = recordedBlocker,
                });
            }
            workspace.WorkflowDeliveryBlocked = outcomeDecision.RawFacts.WorkflowDeliveryFailure is not null;
            var legacyAlreadySettled = false;
            if (outbox is null && latest is not null && HasTerminalDelivery(latest))
            {
                // The compatibility server deletes its prompt stash at start acknowledgement.
                // Keep it recoverable until Claude proves it got past authentication.
                var legacyClaudeFollowUp = outcomeDecision.Outcome != ExecutionOutcomeKind.ProviderSignInExpired
                    && CliSelection.Describe(_options, slot.RunSpec).CliType == CliSelection.ClaudeCli
                    && slot.RunSpec?.FollowUp is { } followUp
                    && DurableAgentProcess.StartedWithClaimedFollowUp(slot.WorkerDirectory, followUp)
                    ? followUp.PromptSha256 : null;
                var custody = await _client.RenewLeaseAsync(new RunLeaseHeartbeatRequest(
                    taskKey, lease.LeaseId, lease.FencingToken, lease.RunnerId, _options.TtlSeconds,
                    lease.AttemptId, lease.AuthorityEpoch,
                    $"finalizing:{slot.AttemptId}:{Guid.NewGuid():N}",
                    StartedPromptSha256: legacyClaudeFollowUp, Finalizing: true), daemonShutdown);
                if (!custody.Granted)
                {
                    // Slots from older runners can lack the write-ahead request
                    // even though settlement committed. Reconstruct their replay.
                    legacyAlreadySettled = custody.Outcome == "InvalidState" && securedTeardown is not null;
                    if (!legacyAlreadySettled)
                        throw new TaskServerException(409, custody.Message ?? custody.Outcome, custody.Outcome);
                }
                else if (recoveringLegacyResult && custody.Lease is not null)
                {
                    heartbeat = new LeaseHeartbeat(_client, _options, custody.Lease, _log, inventory: _inventory);
                    heartbeatTask = heartbeat.RunAsync(stopRun, heartbeatShutdown.Token);
                }
            }
            var resumedMechanical = latest is { InputSessionId: not null, MechanicalDelta: not null };
            var mechanicalFallbackReason = workspace.WorkflowDeliveryBlocked ? null
                : outcome.Kind == RunOutcomeKind.MechanicalFallback
                ? outcomeDecision.Detail
                : MechanicalRoundFallbackPolicy.Reason(
                    resumedMechanical, outcome.Kind, outcomeDecision.Outcome, outcomeDecision.RawFacts.StdErr);
            if (mechanicalFallbackReason is not null)
            {
                outcome = new RunOutcome(RunOutcomeKind.MechanicalFallback,
                    $"The resumed mechanical round requires a policy-qualified fresh attempt ({mechanicalFallbackReason}).");
                outcomeDecision = MechanicalRoundFallbackPolicy.AsTypedDecision(
                    outcomeDecision, mechanicalFallbackReason);
            }
            await shipper.FlushAsync(stopRun.Token);
            NeedsInputArtifactWriter.Write(
                ResultsDir(taskKey),
                outcome,
                lease.AttemptId ?? lease.LeaseId,
                workspace.WorkBranch);
            await workspace.CaptureLegacyRepositoryReportsAsync(stopRun.Token);
            if (securedTeardown is null && Directory.Exists(workspace.RepoPath))
            {
                await workspace.CaptureAgentOwnerStepAsync(stopRun.Token);
                await workspace.PreserveWorkflowOwnerStepAsync(stopRun.Token);
            }
            artifactPlan = await PrepareResultsSafeAsync(
                taskKey, outbox?.Authority.RunId ?? lease.AttemptId ?? lease.LeaseId,
                artifactLimits, outbox);
            artifactManifest = artifactPlan.Manifest;

            if (heartbeat.LeaseLost)
            {
                _log("lease was lost mid-run; skipping completion so the takeover holder owns the outcome");
                return 3;
            }

            teardownAttempted = true;
            WorktreeTeardownResult teardown;
            ResultHandoffAck? handoffAcknowledgement = null;
            string? envelopeDigest = null;
            DurableCompletionPayload? completionDraft = null;
            if (outbox is not null && !workspace.WorkflowDeliveryBlocked)
            {
                teardown = securedTeardown ?? await SecureForHandoffWithRetryAsync(
                    taskKey,
                    workspace,
                    outcome,
                    outbox,
                    stopRun.Token);
                securedTeardown = teardown;
                var dependencyIdentities = await workspace.ReadDependencyIdentitiesAsync(shutdown);
                var repositoryId = !string.IsNullOrWhiteSpace(slot.ProjectId)
                    ? slot.ProjectId
                    : throw new InvalidOperationException(
                        "Durable result handoff requires the Task Server repository identity.");
                var envelope = new ImmutableResultEnvelope(
                    repositoryId,
                    outbox.Authority.RunId,
                    workspace.BaseSha
                    ?? throw new InvalidOperationException("Durable result handoff has no recorded base SHA."),
                    teardown.ResultSha
                    ?? throw new InvalidOperationException("Durable result handoff has no result SHA."),
                    teardown.ImmutableResultRef,
                    null,
                    artifactManifest.Digest,
                    dependencyIdentities.Submodules,
                    dependencyIdentities.LfsObjects,
                    workspace.RepositoryUrl);
                envelopeDigest = ResultEnvelopeDigest.Compute(envelope);
                outbox.Enqueue("git-facts", JsonSerializer.Serialize(
                    new DurableGitFactsPayload(
                        repositoryId,
                        envelope.BaseSha,
                        envelope.ResultSha,
                        teardown.ImmutableResultRef,
                        teardown.Reconciliation,
                        teardown.Reconciliation?.Kind == "divergent"
                            ? "inspect-preserved-divergent-tips"
                            : null),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                var sourceSlot = _state.LoadAll().First(candidate => candidate.AttemptId == slot.AttemptId);
                completionDraft = BuildDurableCompletion(
                    outcome, WithDurableOutput(outcomeDecision, teardown), teardown, workspace.BaseSha,
                    envelopeDigest, _options.Hostname,
                    SessionContinuationEvidence.Build(
                        sourceSlot, workspace, teardown, _options.Hostname,
                        CliSelection.Describe(_options, sourceSlot.RunSpec).CliType) with
                    { FallbackReason = mechanicalFallbackReason });
                outbox.RecordCompletionDraft(completionDraft);
                var finalItem = outbox.Enqueue(
                    "final-result",
                    JsonSerializer.Serialize(
                        envelope,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                await authority!.WaitForConfirmedAsync(stopRun.Token);
                await ReplayBeforeAsync(
                    outbox,
                    finalItem.Sequence,
                    stopRun.Token);
                handoffAcknowledgement = await _client.AcknowledgeResultHandoffAsync(
                    outbox.Authority,
                    finalItem,
                    envelope,
                    stopRun.Token);
                outbox.RecordHandoffAcknowledgement(handoffAcknowledgement);
                await ReportOutboxSafeAsync(outbox, stopRun.Token);
                await PublishSourceFactsSafeAsync(workspace, repositoryId, envelope, teardown, stopRun.Token);
                await workspace.TeardownAfterHandoffAsync(
                    teardown,
                    outbox.HandoffAcknowledgement
                    ?? throw new InvalidDataException(
                        "Durable handoff acknowledgement was not persisted."),
                    outbox.Authority.RunId,
                    envelopeDigest,
                    CancellationToken.None);
            }
            else
            {
                // Blocked workflow attempts secure only salvage, without a delivery ref.
                // A re-driven finalization finds the worktree already removed by
                // the attempt that failed afterwards. Reusing that attempt's
                // secured delivery keeps the retry from recording a completion
                // without the refs it has already pushed.
                if (securedTeardown is not null)
                    await workspace.RemovePersistedResultWorktreeAsync(securedTeardown, CancellationToken.None);
                teardown = securedTeardown ?? await workspace.TeardownAsync(
                    outcome.Kind.ToString(),
                    lease.AttemptId,
                    CancellationToken.None,
                    beforeRemoval: secured =>
                    {
                        securedTeardown = secured;
                        var current = _state.LoadAll().First(candidate => candidate.AttemptId == slot.AttemptId);
                        var pending = current.Finalization ?? new PendingFinalization(
                            0, DateTime.UtcNow, DateTime.UtcNow, "result secured");
                        _state.Save(current with
                        {
                            Finalization = pending with { Teardown = secured },
                        });
                    });
                securedTeardown = teardown;
            }
            outcomeDecision = WithDurableOutput(outcomeDecision, teardown);
            if (outbox is not null && workspace.WorkflowDeliveryBlocked)
            {
                completionDraft = BuildDurableCompletion(outcome, outcomeDecision, teardown,
                    workspace.BaseSha, null, _options.Hostname);
                outbox.RecordCompletionDraft(completionDraft);
            }
            var currentSlot = _state.LoadAll().FirstOrDefault(candidate =>
                string.Equals(candidate.AttemptId, slot.AttemptId, StringComparison.Ordinal)) ?? slot;
            var continuationEntry = SessionContinuationEvidence.Build(
                currentSlot, workspace, teardown, _options.Hostname,
                CliSelection.Describe(_options, currentSlot.RunSpec).CliType) with
                { FallbackReason = mechanicalFallbackReason };
            if (finalizationRetries > 0)
            {
                // Delivery evidence: the card must say that this completion is
                // the late one, not a second run.
                var delivered =
                    $"[runner] finalization-delivered retries={finalizationRetries} "
                    + $"pendingSince={slot.Finalization!.PendingSinceUtc:O}";
                shipper.Add("system", delivered);
                await shipper.FlushAsync(stopRun.Token);
            }
            // Artifacts and their partial-transfer receipt are run writes. They
            // must finish while this attempt is leased: settling first turns a
            // later upload into a fenced 409 and loses otherwise eligible
            // evidence. Transfer faults remain non-fatal for the code handoff.
            if (!legacyAlreadySettled)
                await TransferResultsSafeAsync(taskKey, lease, artifactPlan, shipper, outbox, teardown.ResultSha,
                    requirePartialAcknowledgement: outbox is null || exported is not null,
                    requireTransferAcknowledgement: exported is not null);

            if (outbox is not null)
            {
                // The isolated checkout has now either been removed after a
                // Task-Server-acknowledged immutable handoff or torn down by the
                // read-only path. This is the host-side containment work, so it
                // must be acknowledged before fenced run completion.
                await _client.CompleteHostPostProcessingAsync(
                    taskKey,
                    envelopeDigest,
                    stopRun.Token);
            }
            if (outbox is not null)
            {
                // AGT-2820: the durable plane completes through the outbox and
                // never reaches CompleteOrReconcileAsync, so the missing-sentinel
                // incident is decided here as well. Same pure policy and the same
                // admission conditions; only the transport differs. Without this
                // the incident existed on the legacy plane alone, and the plane
                // the fleet actually runs on reported a bare
                // ProtocolInconclusive with no incident on the card.
                var durableCompletion = completionDraft!;
                if (durableCompletion.GateItems is { Count: > 0 })
                {
                    _log(
                        $"remote-runner-missing-terminal-sentinel task={taskKey} " +
                        $"plane=durable ref={teardown.DeliveryProof!.Ref} " +
                        $"sha={teardown.DeliveryProof.CommitSha}; routing to review as an incident");
                }
                var completion = outbox.Enqueue(
                    "completion",
                    JsonSerializer.Serialize(
                        durableCompletion,
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                await authority!.WaitForConfirmedAsync(stopRun.Token);
                if (workspace.WorkflowDeliveryBlocked)
                    await ReplayBeforeAsync(outbox, completion.Sequence, stopRun.Token);
                await _client.SendOutboxItemAsync(
                    outbox.Authority,
                    completion,
                    stopRun.Token);
                outbox.Acknowledge(completion.Sequence);
                outbox.RecordHandoffState(
                    outbox.Snapshot.FinalHandoffState == "artifact-replay"
                        ? "artifact-replay"
                        : "completed",
                    envelopeDigest);
                await ReportOutboxSafeAsync(outbox, stopRun.Token);
            }
            else
            {
                await CompleteOrReconcileAsync(
                    taskKey,
                    lease,
                    outcome,
                    outcomeDecision,
                    teardown,
                    workspace.RepositoryUrl,
                    workspace.BaseSha,
                    workspace.IntegrationBranchRef,
                    artifactManifest?.Digest,
                    outputLines,
                    shutdown,
                    continuationEntry,
                    currentSlot);
            }
            handedBack = true;
            if (outbox?.Snapshot.FinalHandoffState != "artifact-replay")
                containerSpool.Acknowledge();
            _log(
                $"task '{taskKey}' handed back to the local board: {outcome.Kind}"
                + (finalizationRetries > 0
                    ? $"; finalizationRetries={finalizationRetries}"
                    : string.Empty));
            return outcome.Kind is RunOutcomeKind.Done or RunOutcomeKind.NoOp ? 0 : 1;
        }
        catch (PrelaunchAuthorityException ex)
        {
            _log($"coding-worker-launch-refused task={taskKey} attempt={slot.AttemptId} reason={ex.Message}");
            if (await ReleaseAsync(lease, CancellationToken.None, "runner-launch-authority-rejected"))
            {
                outbox?.RecordHandoffState("abandoned-prelaunch");
                _state.Delete(slot);
            }
            finalizationDeferred = true;
            return 3;
        }
        catch (DetachedWorkerLostException ex)
        {
            releaseOnly = true;
            _log($"detached worker lost; attempt will be released to Ready: {ex.Message}");
            // This process still holds the attempt identity and the fence, so
            // the work is published under the attempt's own salvage ref and
            // named on the release. Ordering is load-bearing: after the release
            // the card can be claimed again, and the next claim would only be
            // able to quarantine whatever is still on disk.
            lostWorker = await SalvageLostWorkerAsync(slot, workspace, ex.Message, shipper);
            teardownAttempted = true;
            return 3;
        }
        catch (SignInWaitExpiredException ex)
        {
            // No agent started. The server returns the card to its old Ready
            // position and charges no failure budget.
            releaseOnly = true;
            handedBack = true;
            infrastructureFailureCode = RunCapacityWaitReasons.Expired;
            infrastructureFailureDetail = ex.Message;
            _log($"{RunCapacityWaitReasons.Expired} task={taskKey} attempt={slot.AttemptId} {ex.Message}");
            return 1;
        }
        catch (ContinuationBaseUnavailableException ex)
        {
            // No agent started. Preserve the required base and release once
            // with its typed reason so the server escalates for operator repair.
            releaseOnly = true;
            handedBack = true;
            teardownAttempted = true;
            infrastructureFailureCode = ex.ReasonCode;
            infrastructureFailureDetail = ex.Message;
            shipper.Add("system", $"[runner] {ex.Message}");
            _log(ex.Message);
            return 1;
        }
        catch (ProjectDefinitionIncompatibleException ex)
        {
            slot = _state.Save(slot with { ProjectDefinitionRefusal = ex.Message });
            releaseOnly = true;
            handedBack = true;
            teardownAttempted = true;
            infrastructureFailureCode = ProjectDefinitionIssueText.Incompatibility;
            infrastructureFailureDetail = ex.Message;
            shipper.Add("system", $"[runner] {ex.Message}");
            _log(ex.Message);
            return 1;
        }
        catch (CardDefinitionInvalidException ex)
        {
            releaseOnly = true;
            handedBack = true;
            teardownAttempted = true;
            infrastructureFailureCode = ProjectDefinitionIssueText.CardDefinitionInvalid;
            infrastructureFailureDetail = ex.Message;
            shipper.Add("system", $"[runner] {ProjectDefinitionIssueText.CardDefinitionInvalid}: {ex.Message}");
            _log($"{ProjectDefinitionIssueText.CardDefinitionInvalid} task={taskKey} {ex.Message}");
            return 1;
        }
        catch (RunnerResultsPreparationException ex)
        {
            releaseOnly = true;
            handedBack = true;
            infrastructureFailureCode = "runner-results-handling-failed";
            infrastructureFailureDetail = $"{OneLine(ex.Message)}; host={_options.Hostname}";
            _log($"remote-results-preparation-failed task={taskKey} {infrastructureFailureDetail}");
            return 1;
        }
        catch (WorktreeSalvageException ex)
        {
            if (workspace.HasUnretainedResultPushReceipt)
            {
                teardownAttempted = true;
                return 1;
            }
            var latestSlot = _state.LoadAll().FirstOrDefault(item =>
                                 string.Equals(item.AttemptId, slot.AttemptId, StringComparison.Ordinal))
                             ?? slot;
            if (!heartbeat.LeaseLost && ShouldReleasePrelaunchSalvageFailure(
                    _client.UsesDurableTaskServer, reattach,
                    latestSlot.Phase, latestSlot.ProcessId, latestSlot.ProcessStartedAtUtc))
            {
                // Preparation tried to salvage a checkout before any agent
                // process started. There is no result to recover from the
                // outbox, so release the lease with the same bounded budget as
                // other infrastructure failures.
                releaseOnly = true;
                handedBack = true;
                teardownAttempted = true;
                (infrastructureFailureCode, infrastructureFailureDetail) =
                    PrelaunchSalvageRelease(ex, _options.Hostname);
                _log($"remote-prelaunch-salvage-failed task={taskKey} " +
                    $"branch={ex.Branch} {infrastructureFailureDetail}");
                return 1;
            }
            if (outbox is not null && ex.PushProtection is null && !ex.PushRetryExhausted)
            {
                outbox.RecordHandoffState("transfer-recovery");
                await ReportOutboxSafeAsync(outbox, CancellationToken.None);
                _log($"result transfer remains recoverable without a new coding attempt: {ex.Message}");
                return 4;
            }
            if (TryDeferUnverifiedPublication(ex))
                return 5;
            handedBack = await ReportUnsecuredWorktreeAsync(taskKey, lease, ex, outbox, outcomeDecision);
            return 1;
        }
        catch (TaskServerException ex) when (outbox is null && IsDisplacedCompletion(ex.ErrorCode))
        {
            finalizationDeferred = true;
            DiscardDisplacedFinalization(slot, ex.ErrorCode!, ex.Message);
            return 3;
        }
        catch (Exception failure) when (failure is RemoteClaimPreparationException
            || ShouldReportPreparationFailure(preparingWorker, heartbeat.LeaseLost,
                heartbeat.StopRequest is not null, shutdown.IsCancellationRequested, daemonShutdown.IsCancellationRequested))
        {
            var ex = failure as RemoteClaimPreparationException
                ?? new RemoteClaimPreparationException(
                    DescribePreparationFailure(DescribeTransportFault(failure)), failure);
            if (ex.InnerException is PhysicalLaunchException launchFailure)
                _client.HoldPhysicalLaunch(launchFailure.Grant.AllocationVersion, launchFailure.Message);
            outcome = new RunOutcome(RunOutcomeKind.EnvironmentFailure, ex.Message);
            shipper.Add("system", $"[runner] remote-claim-environment-failed: {ex.Message}");
            if (!heartbeat.LeaseLost && (_client.UsesDurableTaskServer
                || CodingPreparationFailure.IsPreparationFailure(ex.Message)))
            {
                if (CodingPreparationFailure.IsPreparationFailure(ex.Message)) teardownAttempted = true;
                // Both claim authorities count repository preparation failures
                // on the fenced release, before the next host can claim.
                releaseOnly = true;
                handedBack = true;
                infrastructureFailureCode = CodingPreparationFailure.ReleaseOutcome;
                infrastructureFailureDetail = $"{ex.Message}; worktree={workspace.RepoPath}; host={_options.Hostname}";
                return 1;
            }
            if (!heartbeat.LeaseLost)
            {
                try
                {
                    await shipper.FlushAsync(CancellationToken.None);
                    teardownAttempted = true;
                    var failedTeardown = WorktreeTeardownResult.NoWork;
                    if (Directory.Exists(workspace.RepoPath))
                    {
                        failedTeardown = await workspace.TeardownAsync(
                            outcome.Kind.ToString(),
                            lease.AttemptId,
                            CancellationToken.None);
                    }
                    outcomeDecision = WithDurableOutput(outcomeDecision, failedTeardown);
                    await _client.CompleteHostPostProcessingAsync(
                        taskKey,
                        evidenceHash: null,
                        CancellationToken.None);
                    await CompleteAsync(
                        taskKey,
                        lease,
                        outcome,
                        outcomeDecision,
                        failedTeardown,
                        workspace.RepositoryUrl,
                        baseSha: null,
                        workspace.IntegrationBranchRef,
                        artifactManifestDigest: null,
                        outputLines,
                        CancellationToken.None);
                    handedBack = true;
                }
                catch (Exception cleanupError) when (cleanupError is not OperationCanceledException)
                {
                    releaseOnly = true;
                    handedBack = true;
                    infrastructureFailureCode = CodingPreparationFailure.ReleaseOutcome;
                    infrastructureFailureDetail = $"{ex.Message}; salvage: {OneLine(cleanupError.Message)}; " +
                        $"worktree={workspace.RepoPath}; host={_options.Hostname}";
                    _log($"remote-claim-cleanup-failed task={taskKey} {infrastructureFailureDetail}");
                }
            }
            return 1;
        }
        catch (Exception ex) when (
            heartbeat.StopRequest is null && !heartbeat.LeaseLost && !daemonShutdown.IsCancellationRequested
            && (RemoteRunnerDaemon.IsTransientServerFault(ex) || securedTeardown is not null || reattach)
            && _state.LoadAll().Any(item => item.AttemptId == slot.AttemptId
                && (item.PendingCompletion is not null || FinalizationRetryPolicy.CanDefer(
                     item.FinalizationStage, HasTerminalDelivery(item)))))
        {
            var latest = _state.LoadAll().First(item => item.AttemptId == slot.AttemptId);
            finalizationDeferred = true;
            DeferFinalization(latest, securedTeardown, ex);
            return 5;
        }
        catch (OperationCanceledException) when (
            heartbeat.StopRequest is not null && !heartbeat.LeaseLost)
        {
            await DiscardContainerAsync(CancellationToken.None);
            // An operator stop is the one cancellation this runner still owns
            // the lease for, so it ends the attempt itself: kill the worker's
            // process tree, salvage what the agent already wrote, and hand back
            // 'Stopped' with the salvage named. A queued follow-up then starts
            // the next round on that work instead of on the integration branch.
            outcome = await StopRequestedAsync(
                slot,
                workspace,
                shipper,
                heartbeat.StopRequest!,
                heartbeatTask);
            teardownAttempted = true;
            var stopTeardown = await SecureStoppedWorktreeAsync(slot, workspace);
            outcomeDecision = WithDurableOutput(outcomeDecision, stopTeardown);
            if (artifactLimits is not null)
                artifactPlan = await PrepareResultsSafeAsync(
                    taskKey, outbox?.Authority.RunId ?? lease.AttemptId ?? lease.LeaseId,
                    artifactLimits, outbox);
            artifactManifest = artifactPlan?.Manifest;
            await TransferResultsSafeAsync(taskKey, lease, artifactPlan, shipper, outbox, stopTeardown.ResultSha);
            await CompleteAsync(
                taskKey,
                lease,
                outcome,
                outcomeDecision,
                stopTeardown,
                workspace.RepositoryUrl,
                workspace.BaseSha,
                workspace.IntegrationBranchRef,
                artifactManifest?.Digest,
                outputLines,
                CancellationToken.None);
            handedBack = true;
            _log($"task '{taskKey}' handed back after an operator stop: {outcome.Kind}");
            return 0;
        }
        catch (OperationCanceledException) when (
            daemonShutdown.IsCancellationRequested
            && !heartbeat.LeaseLost)
        {
            await SafeAwait(heartbeatTask);
            daemonHandedOff = await HandOffForDaemonRestartAsync(slot, authority);
            if (!daemonHandedOff)
            {
                releaseOnly = true;
                _log(
                    $"coding daemon handoff could not prove a live worker task={taskKey} " +
                    $"attempt={slot.AttemptId}; releasing the persisted slot");
                return 3;
            }
            return 0;
        }
        catch (Exception ex) when (heartbeat.LeaseLost && (ex is OperationCanceledException || containerAttempt))
        {
            var phase = authority?.Snapshot.Detail?.Contains(
                "deadline exhausted",
                StringComparison.OrdinalIgnoreCase) == true
                ? "authority-deadline-exhausted"
                : "lease-authority-rejected";
            var latestSlot = _state.LoadAll().FirstOrDefault(item =>
                                 string.Equals(
                                     item.AttemptId,
                                     slot.AttemptId,
                                     StringComparison.Ordinal))
                             ?? slot;
            _state.Save(latestSlot with { Phase = phase });
            await DiscardContainerAsync(CancellationToken.None);
            if (outbox is not null
                && !outbox.Items.Any(item => item.Kind == "terminal"))
            {
                outbox.Enqueue(
                    "terminal",
                    JsonSerializer.Serialize(
                        new DurableTerminalPayload(
                            "LeaseLoss",
                            phase == "authority-deadline-exhausted"
                                ? "Local autonomy deadline exhausted; contained process generation death was proven."
                                : "Task Server rejected the fenced lease; contained process generation death was proven."),
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                outbox.RecordHandoffState(phase);
            }
            _log(
                $"lease-loss terminal journaled task={taskKey} phase={phase}; " +
                "no replacement starts from this execution path");
            return 3;
        }
        finally
        {
            stopRun.Cancel();
            await SafeAwait(heartbeatTask);
            // Cancellation starts a final flush that can still write the
            // journal. Finish it before releasing the slot or closing the outbox.
            try { await shipperTask; }
            catch (Exception ex) { _log($"final log flush failed task={taskKey}: {ex.Message}"); }
            if (!handedBack && !finalizationDeferred && !missingContainerResult
                && _state.LoadAll().FirstOrDefault(item => item.AttemptId == slot.AttemptId) is { } pendingSlot
                && HasTerminalDelivery(pendingSlot))
            {
                finalizationDeferred = true;
                DeferFinalization(pendingSlot, securedTeardown,
                    new InvalidOperationException("terminal delivery has no acknowledgement"));
            }
            // A generation whose authority is known dead may retain useful
            // local content, but it must not publish a delivery candidate.
            // Preserve that content under a generation-specific quarantine ref.
            if (!daemonHandedOff
                && !finalizationDeferred
                && !workspace.HasUnretainedResultPushReceipt
                && heartbeat.LeaseLost
                && Directory.Exists(workspace.RepoPath))
            {
                try
                {
                    teardownAttempted = true;
                    var quarantined = await workspace.TeardownToQuarantineAsync(
                        outcome.Kind.ToString(),
                        slot.RunId ?? lease.AttemptId ?? lease.LeaseId,
                        CancellationToken.None);
                    if (heartbeat.LeaseLossReason?.Contains("revoked", StringComparison.OrdinalIgnoreCase) == true
                        && quarantined.Branch is { } quarantineBranch
                        && quarantined.CommitSha is { } quarantineSha)
                    {
                        try
                        {
                            await _client.ReportRevokedReferenceAsync(
                                lease, quarantineBranch, quarantineSha, CancellationToken.None);
                        }
                        catch (Exception reportError)
                        {
                            _log($"revoked-run-reference-report-failed task={taskKey} attempt={lease.AttemptId} error={reportError.Message}");
                        }
                    }
                    _log(
                        $"lease-loss worktree quarantined task={taskKey} " +
                        $"attempt={slot.RunId ?? lease.AttemptId ?? lease.LeaseId} " +
                        $"fence={lease.FencingToken}");
                }
                catch (Exception ex)
                {
                    _log(
                        $"lease-loss quarantine failed; retained worktree task={taskKey} " +
                        $"path={workspace.RepoPath} error={ex.Message}");
                }
            }
            // This path covers shutdown, cancellation, quota death, and any
            // exception before the normal completion handoff. Salvage uses an
            // independent token because SIGINT has already cancelled the run.
            if (!daemonHandedOff
                && !finalizationDeferred
                && !workspace.HasUnretainedResultPushReceipt
                && outbox is null
                && !teardownAttempted
                && Directory.Exists(workspace.RepoPath))
            {
                try
                {
                    // Every failed legacy handoff still crosses the same
                    // generation-scoped salvage boundary as a normal delivery.
                    // An artifact fault must never leave the only code copy as
                    // uncommitted files in a retained checkout.
                    teardownAttempted = true;
                    await workspace.TeardownAsync(
                        outcome.Kind.ToString(),
                        lease.AttemptId,
                        CancellationToken.None);
                }
                catch (WorktreeSalvageException ex)
                {
                    // Even a lost lease cannot hide an unsecured host-local
                    // checkout. The gate is safety evidence, not an ownership
                    // claim over the run's successful outcome.
                    if (!handedBack && !workspace.HasUnretainedResultPushReceipt
                        && !TryDeferUnverifiedPublication(ex))
                    {
                        await ReportUnsecuredWorktreeAsync(taskKey, lease, ex);
                        handedBack = true;
                    }
                }
                catch (Exception ex)
                {
                    _log($"task worktree teardown failed; worktree retained at {workspace.RepoPath}: {ex.Message}");
                }
            }

            // Completion is fenced by the live lease, so release only after the
            // normal or fail-closed handoff has finished.
            if (!daemonHandedOff && !finalizationDeferred && !workspace.HasUnretainedResultPushReceipt
                && (outbox is null || handedBack || missingContainerResult))
            {
                if (slot.PhysicalGrant is not null)
                {
                    var current = _state.LoadAll().FirstOrDefault(candidate => candidate.AttemptId == slot.AttemptId);
                    ReleaseWorkerCgroup(current ?? slot);
                }
                var released = releaseOnly
                    ? await ReleaseWithRetryAsync(
                        lease,
                        infrastructureFailureCode ?? (lostWorker.HasSalvage
                            ? LostWorkerRecoveryPolicy.ReleaseOutcome
                            : "runner-process-missing"),
                        lostWorker,
                        missingContainerResult ? WorkContainerResultSpool.MissingResultReason : infrastructureFailureDetail)
                    : await ReleaseAsync(lease, CancellationToken.None);
                if (released)
                {
                    if (infrastructureFailureCode is not null)
                        outbox?.RecordHandoffState("abandoned-prelaunch");
                    DeleteSettledSlot(slot);
                }
                else if (missingContainerResult || infrastructureFailureCode == RunCapacityWaitReasons.Expired)
                {
                    var latest = _state.LoadAll().FirstOrDefault(item => item.AttemptId == slot.AttemptId) ?? slot;
                    DeferFinalization(latest, securedTeardown,
                        new InvalidOperationException("The release of the run has no acknowledgement."));
                }
            }
        }

        bool TryDeferUnverifiedPublication(WorktreeSalvageException error)
        {
            if (outbox is not null || !error.PublicationUnverified || error.PushProtection is not null
                || heartbeat.LeaseLost || heartbeat.StopRequest is not null)
                return false;

            var latest = _state.LoadAll().FirstOrDefault(item =>
                string.Equals(item.AttemptId, slot.AttemptId, StringComparison.Ordinal)) ?? slot;
            if (!FinalizationRetryPolicy.CanDefer(latest.FinalizationStage,
                    HasTerminalDelivery(latest)))
                return false;

            finalizationDeferred = true;
            DeferFinalization(latest, securedTeardown, error.InnerException!);
            return true;
        }
    }

    internal static bool ShouldReportPreparationFailure(
        bool preparingWorker, bool leaseLost, bool stopRequested, bool shuttingDown, bool daemonStopping)
        => preparingWorker && !leaseLost && !stopRequested && !shuttingDown && !daemonStopping;

    internal static bool ShouldReleasePrelaunchSalvageFailure(
        bool usesDurableTaskServer, bool reattach, string phase,
        int? processId, DateTime? processStartedAtUtc)
        => usesDurableTaskServer && !reattach
            && string.Equals(phase, "claimed", StringComparison.Ordinal)
            && processId is null && processStartedAtUtc is null;

    internal static (string Outcome, string Detail) PrelaunchSalvageRelease(
        WorktreeSalvageException exception, string host)
        => (RunnerDiskWriteFailure.IsDiskFull(exception) ? "host-disk-full" : "runner-salvage-failed",
            $"{OneLine(exception.InnerException?.Message ?? exception.Message)}; " +
            $"worktree={exception.WorktreePath}; host={host}");

    private async Task VerifyClaimedGitReadAsync(PersistedRunnerSlot slot, GitWorkspace workspace, CancellationToken ct)
    {
        var settings = WorkContainerSettings.FromEnvironment(Environment.GetEnvironmentVariable,
            WorkContainerSettings.HostCores(), HostMemory.Read().TotalBytes,
            Path.Combine(_options.StateDir, "work-containers"));
        if (!OperatingSystem.IsLinux() || settings.Mode != WorkContainerMode.Canary
            || settings.Launcher is not { Length: > 0 } launcher)
            throw new InvalidOperationException("The Git-read canary requires Linux canary mode and a restricted launcher socket.");
        var image = RoleImageManifest.TryLoad(settings.ImageManifestPath)?.Resolve("coding")
            ?? throw new InvalidOperationException("The Git-read canary requires a pinned coding image.");
        var grant = slot.PhysicalGrant is { } physical
            ? new WorkContainerGrant(physical.AllocationVersion, physical.AllocationVersion, physical.HalfCores, physical.Limits)
            : new WorkContainerGrant(await _client.GetHostAllocationVersionAsync(_options.Hostname, ct),
                _client.AcknowledgedWorkAllocationVersion, WorkContainerShadow.ProvisionalGrantHalfCores);
        var receipt = await RunClaimedGitReadAsync(slot, workspace.RepositoryUrl, workspace.BaseSha, settings,
            new CliWorkContainerRuntime(settings.Runtime, launcher), image, grant, ct,
            sourceLineage: workspace.ContainerSourceLineage(), prepareProject: true);
        ct.ThrowIfCancellationRequested();
        if (receipt.Outcome != "succeeded" || !receipt.ShaVerified || !receipt.CleanupVerified
            || receipt.SecretDeletionStatus != "container-tmpfs-removed")
            throw new InvalidOperationException($"Checkout or credential cleanup failed ({receipt.Outcome}, {receipt.SecretDeletionStatus}).");
    }

    /// <summary>
    /// AGT-5038: the attempt names its executor and capability on the Task
    /// Server before the detached worker starts. The legacy monolith lease has
    /// no attempt record for it.
    /// </summary>
    private async Task RecordExecutionChoiceAsync(PersistedRunnerSlot slot, CancellationToken ct)
    {
        if (!_client.UsesDurableTaskServer) return;
        try
        {
            await new AttemptExecutionChoiceRecorder(_options.StateDir, _log).RecordBeforeLaunchAsync(
                AttemptExecutionRoles.Coding,
                new AttemptExecutionKey(slot.AttemptId, slot.Lease.LeaseId, slot.Lease.FencingToken),
                chosenAt => AttemptExecutionChoices.ForDaemonWorker(AttemptContainmentCapability.Decide(_options), chosenAt),
                (choice, token) => _client.RecordCodingExecutionChoiceAsync(slot.TaskKey, choice, token), ct);
        }
        catch (TaskServerException ex) when (AttemptExecutionChoiceRecorder.IsAuthorityRefusal(ex))
        {
            throw new PrelaunchAuthorityException($"executor choice refused: {ex.Message}");
        }
    }

    internal Task<WorkContainerReceipt> RunClaimedGitReadAsync(PersistedRunnerSlot slot,
        string? repositoryUrl, string? exactSha, WorkContainerSettings settings, IWorkContainerRuntime runtime,
        string image, WorkContainerGrant grant, CancellationToken ct, Func<HostMemory>? readMemory = null,
        TimeProvider? clock = null, WorkContainerSourceLineage? sourceLineage = null, bool prepareProject = false)
    {
        var source = GitHubRepositoryName.TryParse(repositoryUrl)?.CloneUrl
            ?? (HostedRepositoryCredentials.IsRepositoryUrl(repositoryUrl) ? repositoryUrl : null);
        if (_options.Role != "coding" || slot.Lease.Hostname != _options.Hostname
            || source is null || exactSha is null)
            throw new InvalidOperationException("The Git-read canary requires a coding claim, repository source and exact commit.");
        // The checkout canary is a fixed command. The detached coding worker's
        // existing platform-owned result handoff retains publication authority.
        var attempt = new WorkContainerAttempt(_options.Hostname, _options.Role, slot.AttemptId,
            slot.Lease.LeaseId, slot.Lease.FencingToken,
            slot.Lease.AuthorityEpoch > 0 ? slot.Lease.AuthorityEpoch : slot.Lease.FencingToken,
            RepositoryIdentityContract.FromUrl(source)!, source, exactSha, ["/bin/true"])
        {
            SourceLineage = sourceLineage,
            PrepareProject = prepareProject,
        };
        return new WorkContainerExecutor(runtime, settings, readMemory, clock, _log,
            _client.CreateClaimGitCredentialSource(slot)).RunAsync(attempt, image, grant, ct);
    }

    private async Task<RemoteExecutionResult> ExecuteAsync(
        PersistedRunnerSlot slot, GitWorkspace workspace, LogShipper shipper,
        DurableRunOutbox? outbox, ArtifactTransferLimitsResponse artifactLimits,
        CancellationTokenSource stopRun,
        CancellationToken shutdown, CancellationToken daemonShutdown,
        LeaseHeartbeat heartbeat, Action onWorkerStarted)
    {
        var taskKey = slot.TaskKey;
        var lease = slot.Lease;
        var invocation = CliSelection.Resolve(_options, slot.RunSpec);
        var provider = ProviderAuthEnvironment.FederationProvider(invocation.CliType);
        var federationClient = slot.RunSpec?.FederatedProviderAuth == true
            ? _client.CreateProviderFederationClient(slot, TimeProvider.System)
                ?? throw new InvalidOperationException("The federated attempt has no Studio lease client.")
            : null;
        var providerAuth = federationClient is null ? null
            : await federationClient.ReadModeAsync(provider ?? throw new InvalidOperationException("Unsupported federated CLI."), stopRun.Token)
                ?? throw new InvalidOperationException("Studio did not confirm the claimed provider federation mode.");
        if (providerAuth is not null)
        {
            var inherited = Environment.GetEnvironmentVariables().Keys.OfType<string>()
                .ToDictionary(name => name, _ => (string?)null, StringComparer.Ordinal);
            foreach (var removed in ProviderAuthEnvironment.RemoveOverrides(inherited).Order(StringComparer.Ordinal))
                shipper.Add("system", $"[runner] provider federation removed inherited variable {removed}");
        }
        shipper.Add("system", $"[runner] provider-auth attempt={slot.AttemptId} cli={invocation.CliType} mode={providerAuth?.Mode ?? "default"}");
        Func<bool> operatorStopRequested = () => heartbeat.StopRequest is not null;
        var resultsDir = ResultsDir(taskKey);
        if (Directory.Exists(resultsDir))
        {
            try { Directory.Delete(resultsDir, recursive: true); }
            catch (UnauthorizedAccessException)
            {
                try
                {
                    await ResultOwnershipRepair.RepairOrThrowAsync(taskKey, resultsDir, _log, shutdown);
                    Directory.Delete(resultsDir, recursive: true);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new RunnerResultsPreparationException(ex.Message, ex);
                }
            }
        }
        try { Directory.CreateDirectory(resultsDir); }
        catch (UnauthorizedAccessException ex)
        {
            throw new RunnerResultsPreparationException(ex.Message, ex);
        }
        async Task PrepareCheckoutAsync(bool replaceRetained, CancellationToken ct)
        {
            try
            {
                var branch = replaceRetained
                    ? await workspace.ReplaceRetainedAfterPreparationFailureAsync(ct)
                    : await RetryEnvironmentPreparationAsync(workspace.PrepareAsync, _log, ct);
                shipper.Add("system", $"[runner] working tree ready on branch '{branch}'");
            }
            catch (Exception ex) when (ex is WorktreeSalvageException or ContinuationBaseUnavailableException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var detail = PreparationFailureDetail(ex);
                if (replaceRetained) detail = $"{CodingPreparationFailure.DiagnosticPrefix} while replacing the retained worktree. {detail}";
                throw new RemoteClaimPreparationException(detail, ex);
            }
        }

        await PrepareCheckoutAsync(replaceRetained: false, shutdown);
        if (string.Equals(_options.WorkContainerGitReadTask, taskKey, StringComparison.OrdinalIgnoreCase))
        {
            var definition = ProjectDefinitionReader.ReadWorkspace(workspace.RepoPath, strict: true);
            RefuseIncompatibleProjectDefinition(definition.Issues);
            using var checkoutStop = CancellationTokenSource.CreateLinkedTokenSource(stopRun.Token, daemonShutdown);
            try
            {
                await VerifyClaimedGitReadAsync(slot, workspace, checkoutStop.Token);
                shipper.Add("system", $"[runner] container checkout verified for {workspace.BaseSha}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new RemoteClaimPreparationException("Claimed Git-read canary failed. " + OneLine(ex.Message), ex);
            }
        }
        var mechanicalRound = slot.MechanicalDelta is not null
            || MechanicalRoundFallbackPolicy.RequiresPreparedCheckout(slot.FreshRunReason);
        ContinuationMergePreparation? continuationPreparation;
        bool needsConflictEdits;
        bool hasSavedResolution;
        WorkerCgroup? cgroup = null;
        ProjectPreparationResult? projectPreparation;
        for (var attempt = 0; ; attempt++)
        {
            continuationPreparation = workspace.ContinuationPreparation;
            needsConflictEdits = continuationPreparation?.Outcome == ContinuationMergePreparationOutcome.Conflicted;
            hasSavedResolution = mechanicalRound && !needsConflictEdits && continuationPreparation is not null
                && slot.PreviousSession is { IntegrationConflictResolved: true } previousSession
                && string.Equals(previousSession.ResultSha, continuationPreparation.DeliverySha, StringComparison.OrdinalIgnoreCase);
            Exception? preparationError = null;
            try
            {
                if (!needsConflictEdits && !hasSavedResolution
                    && File.Exists(Path.Combine(workspace.RepoPath, ProjectPreparationPaths.Definition)))
                    RunnerPreparationCopies.Register(_options.WorkDir, slot);
                (WorkerCgroup Cgroup, PhysicalHostGrant Grant)? preparationLaunch = null;
                if (slot.PhysicalGrant is { } grant)
                {
                    cgroup ??= WorkerCgroup.PreparePhysical(_options, slot.WorkerDirectory, grant, _log);
                    preparationLaunch = (cgroup, grant);
                }
                projectPreparation = await RunProjectPreparationAsync(
                    workspace, hasSavedResolution, resultsDir, slot.PreparationCopyId,
                    message => shipper.Add("system", "[runner] " + message), stopRun.Token, preparationLaunch,
                    workspace.ReadIntegrationTargetDefinitionAsync, providerAuth is not null);
            }
            catch (PhysicalLaunchException exception)
            {
                throw new RemoteClaimPreparationException(exception.Message, exception);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                preparationError = ex;
                projectPreparation = null;
            }
            stopRun.Token.ThrowIfCancellationRequested();
            var failure = preparationError?.Message ?? projectPreparation?.FailureReason;
            if (attempt == 0 && workspace.ResumedRetainedWorktree
                && (preparationError is not null || projectPreparation is { Configured: true, Succeeded: false }))
            {
                _log($"worktree-retained-preparation-retry task={taskKey} failure={OneLine(CredentialRedactor.Redact(failure ?? "prepare command failed"))}");
                await PrepareCheckoutAsync(replaceRetained: true, stopRun.Token);
                continue;
            }

            if (preparationError is not null)
                throw new RemoteClaimPreparationException(
                    $"{CodingPreparationFailure.DiagnosticPrefix}: {DescribePreparationFailure(preparationError)}", preparationError);
            break;
        }
        if (projectPreparation is { Configured: true, Succeeded: false })
        {
            RefuseIncompatibleProjectDefinition(projectPreparation.DefinitionIssues);
            // AGT-4822: an invalid definition on the card's own branch is a
            // delivery defect of the card, never a runner environment fault.
            if (IsCardDefinitionRefusal(projectPreparation))
                throw new CardDefinitionInvalidException(CardDefinitionRefusalDetail(projectPreparation, workspace.BaseSha));
            throw new RemoteClaimPreparationException(
                $"{CodingPreparationFailure.DiagnosticPrefix} ({projectPreparation.FailureSignature ?? "unknown"}): " +
                (projectPreparation.FailureReason ?? "prepare command failed"),
                new InvalidOperationException(projectPreparation.FailureReason ?? "prepare command failed"));
        }
        shipper.Add("system", projectPreparation switch
        {
            null => "[runner] project preparation skipped for conflict resolution",
            { Configured: true } => $"[runner] project preparation ready; manifest={ProjectPreparationPaths.ManifestFileName}; cacheHit={projectPreparation.CacheHit}",
            _ => "[runner] repository has no .agent-studio/project.yml; compatibility preparation remains active",
        });
        var definitionFallback = projectPreparation?.DefinitionFallback is { Applied: true } applied ? applied : null;
        if (definitionFallback is not null)
        {
            var substitution = RemoteRunPrompt.CardDefinitionSubstitutionEvent(definitionFallback, workspace.BaseSha);
            shipper.Add("system", "[runner] " + substitution);
            await _client.RecordRunnerDiagnosticAsync(
                taskKey, lease, "card-definition-substituted", substitution, _log, shutdown);
        }
        if (outbox is not null)
        {
            outbox.Enqueue(
                "run-context",
                JsonSerializer.Serialize(
                    new DurableRunContextPayload(
                        slot.ProjectId
                        ?? throw new InvalidOperationException(
                            "Durable coding execution requires a repository identity."),
                        workspace.RepositoryUrl,
                        slot.DefaultBranch,
                        workspace.BaseSha
                        ?? throw new InvalidOperationException(
                            "Durable coding execution has no base SHA."),
                        slot.RunSpec?.TaskTitle, slot.RunSpec?.CommitCoAuthor),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        if (workspace.PickupReconciliation is { } recovery)
        {
            shipper.Add("system",
                $"[runner] salvage-reconciliation kind={recovery.Kind} " +
                $"canonicalRef=refs/heads/{recovery.CanonicalBranch} canonicalSha={recovery.CanonicalCommitSha} " +
                $"localSha={recovery.LocalCommitSha} " +
                $"recoveryRef={(recovery.RecoveryBranch is null ? "none" : $"refs/heads/{recovery.RecoveryBranch}")} " +
                $"recoverySha={recovery.RecoveryCommitSha ?? "none"} " +
                $"authoritativeBaseRef=refs/heads/{recovery.AuthoritativeBaseBranch} " +
                $"authoritativeBaseSha={recovery.AuthoritativeBaseSha}");
        }

        var runSpec = slot.RunSpec;
        var skillPreface = RunSkillSelection.Preface(runSpec?.SkillPlatformRules, runSpec?.SkillSelection?.PromptText);
        runSpec?.SkillSelection?.WriteReceipt(resultsDir);
        string prompt;
        string? mechanicalPrompt = null;
        FollowUpDeliveryDto? acknowledgedFollowUp = null;
            var taskPrompt = await _client.ReadTaskFileAsync(taskKey, "prompt.md", shutdown)
                             ?? throw new InvalidOperationException($"Task '{taskKey}' has no prompt.md to run.");
            var followUpApplication = RemoteRunPrompt.ApplyClaimedFollowUp(taskPrompt, runSpec?.FollowUp);
            acknowledgedFollowUp = followUpApplication.AcknowledgedFollowUp;
            prompt = RemoteRunPrompt.Build(
                followUpApplication.Prompt,
                runSpec?.ModeFraming,
                ResultsDir(taskKey),
                artifactLimits,
                runSpec?.TaskSummary,
                skillPreface,
                DurableAgentProcess.WebAccessLevel(_options, runSpec, invocation.CliType, taskKey) == RunWebAccess.ReadOnly
                    ? workspace.RepoPath : null);
            var missingAttachments = new List<string>();
            var attachments = await TaskAttachmentMaterializer.MaterializeAsync(
                _client, taskKey, taskPrompt, runSpec?.FollowUp?.Prompt, runSpec?.ModeFraming,
                workspace.RepoPath, artifactLimits.MaxRequestBodyBytes, shutdown, (name, reason) =>
                {
                    _log($"[runner] task={taskKey} attachment={name} unavailable ({reason})");
                    missingAttachments.Add(name);
                });
            if (attachments.Paths.Count > 0)
                shipper.Add("system", $"[runner] materialized {attachments.Paths.Count} attachment(s) in the workspace "
                    + $"(brief={attachments.Brief} follow-up={attachments.FollowUp} mode framing={attachments.Framing})");
            shipper.Add("system", acknowledgedFollowUp is null
                ? string.IsNullOrWhiteSpace(runSpec?.ModeFraming)
                    ? "[runner] results-dir context + remote-completion-protocol appended to task prompt"
                    : "[runner] server-composed mode framing + results-dir context + remote-completion-protocol appended to task prompt"
                : $"[runner] claimed follow-up claim={acknowledgedFollowUp.ClaimId ?? "legacy"} mode={acknowledgedFollowUp.Mode} hash={acknowledgedFollowUp.PromptSha256} delivered as this run's prompt");
        // Record the effective typed provider selection in the durable journal
        // and the task's shipped log.
        if (!string.IsNullOrWhiteSpace(slot.FreshRunReason))
        {
            slot = _state.Save(slot with
            {
                InputSessionId = null,
                ResumeDecision = "fresh-run",
                ResumeRejectionReason = slot.FreshRunReason,
            });
            shipper.Add("system", $"[runner] mechanical-continuation decision=fresh-run reason={slot.FreshRunReason}");
        }
        else if (slot.MechanicalDelta is not null)
        {
            var continuation = await MechanicalSessionContinuation.DecideAsync(
                slot, workspace, invocation.CliType,
                CodingAgentRunner.Model.CliContextModes.Normalize(runSpec?.ContextMode),
                _options.Hostname, shutdown);
            if (continuation.SessionId is not null)
            {
                mechanicalPrompt = skillPreface + continuation.DeltaPrompt! + "\n\n" + RemoteRunPrompt.WorkflowDeliveryInstruction;
                slot = _state.Save(slot with
                {
                    InputSessionId = continuation.SessionId,
                    ResumeDecision = "resumed-mechanical",
                    ResumeRejectionReason = null,
                });
            }
            else
            {
                slot = _state.Save(slot with
                {
                    InputSessionId = null,
                    ResumeDecision = "fresh-run",
                    ResumeRejectionReason = continuation.Reason ?? "resume-precondition-failed",
                });
            }
            shipper.Add("system",
                $"[runner] mechanical-continuation decision={slot.ResumeDecision} reason={slot.ResumeRejectionReason ?? "none"} " +
                $"inputSession={slot.InputSessionId ?? "none"}");
        }
        else if (runSpec?.FollowUp?.SavedReason == FollowUpDeliveryDto.DiagnosticRecoveryReason)
        {
            var previous = slot.PreviousSession;
            if (previous is { ResultRef: { } reference, ResultSha: { } sha } &&
                previous.Model == invocation.Model && previous.ThinkingLevel == runSpec.ThinkingLevel &&
                string.Equals(workspace.BaseSha, sha, StringComparison.OrdinalIgnoreCase))
            {
                var continuation = await MechanicalSessionContinuation.DecideAsync(slot, workspace, invocation.CliType,
                    CodingAgentRunner.Model.CliContextModes.Normalize(runSpec.ContextMode), _options.Hostname, shutdown,
                    diagnostic: new(sha, reference, sha, [], string.Empty, string.Empty));
                slot = _state.Save(slot with
                {
                    InputSessionId = continuation.SessionId,
                    ResumeDecision = continuation.SessionId is null ? "fresh-run" : "resumed-diagnostic",
                    ResumeRejectionReason = continuation.Reason,
                });
            }
            else
                slot = _state.Save(slot with { InputSessionId = null, ResumeDecision = "fresh-run",
                    ResumeRejectionReason = "diagnostic-route-or-result-changed" });
            shipper.Add("system", $"[runner] diagnostic-continuation decision={slot.ResumeDecision} reason={slot.ResumeRejectionReason ?? "none"}");
        }
        foreach (var name in missingAttachments)
        {
            var notice = $"\n\nThe attachment {name} is unavailable.";
            prompt += notice;
            if (mechanicalPrompt is not null) mechanicalPrompt += notice;
        }
        if (needsConflictEdits)
        {
            var scope = "\n\n## Prepared conflict resolution\n"
                + $"The integration target is {continuationPreparation!.IntegrationSha}. "
                + "List the unresolved paths with `git diff --name-only --diff-filter=U`. "
                + continuationPreparation.Instructions + " " + MechanicalRoundDelta.ConflictVerification
                + " Report the resolution and finish with the task terminal sentinel.";
            prompt += scope;
            if (mechanicalPrompt is not null) mechanicalPrompt += scope;
        }
        else if (hasSavedResolution)
        {
            prompt += "\n\nThe prepared checkout contains the saved conflict resolution and the current integration target. "
                + "Confirm the preparation record, report the saved resolution, and finish with the task terminal sentinel. "
                + "Leave builds, tests, lint and live probes to the normal review and integration pipeline.";
        }
        if (workspace.PushProtectionRecovery is { } pushProtection)
        {
            var recoveryPrompt = "\n\n## Retained worktree recovery required\n" +
                      $"GitHub push protection rejected {pushProtection.SecretType} at " +
                      $"{pushProtection.Path}:{pushProtection.Line}" +
                      (pushProtection.Commit is null ? "" : $" in commit {pushProtection.Commit}") + ". " +
                      "You are in the retained worktree. Remove every provider-shaped literal from the " +
                      "unpushed commit history, build fake test credentials at runtime, and rewrite the " +
                      "unpushed commit(s). Verify the offending value is absent from the commits before finishing. " +
                      "Do not discard unrelated task work.\n";
            prompt += recoveryPrompt;
            if (mechanicalPrompt is not null) mechanicalPrompt += recoveryPrompt;
            shipper.Add("system", $"[runner] retained worktree recovery: {pushProtection.Summary}");
        }
        if (definitionFallback is not null)
        {
            // AGT-4822: the repair comes first, ahead of the authored task.
            var preface = RemoteRunPrompt.CardDefinitionRepairPreface(definitionFallback, workspace.BaseSha);
            prompt = preface + prompt;
            if (mechanicalPrompt is not null) mechanicalPrompt = preface + mechanicalPrompt;
        }
        var specLine =
            $"[runner] spec cli={invocation.CliType} model={invocation.Model ?? "<cli-default>"} " +
            $"thinking={invocation.ThinkingLevel ?? "<cli-default>"} " +
            $"permission={runSpec?.PermissionMode ?? "<host-config>"} " +
            $"context={runSpec?.ContextMode ?? "<host-config>"} " +
            $"source={invocation.Source}" +
            (invocation.Note is null ? "" : $" note={invocation.Note}");
        _log(specLine);
        shipper.Add("system", specLine);
        // Keep an explicit CAR marker for the execution boundary.
        var engineLine = $"[runner] engine=car cli={invocation.CliType} model={invocation.Model ?? "<cli-default>"} " +
                         $"thinking={invocation.ThinkingLevel ?? "<cli-default>"} " +
                         $"permission={CodingAgentRunner.Model.CliPermissionModes.Normalize(runSpec?.PermissionMode)} " +
                         $"context={CodingAgentRunner.Model.CliContextModes.Normalize(runSpec?.ContextMode)}";
        _log(engineLine);
        shipper.Add("system", engineLine);
        slot = _state.Save(slot with
        {
            WorktreePath = workspace.RepoPath,
            // Only this process observed the prepared checkout's start commit; a
            // replacement daemon reattaching to the detached worker reads it back
            // from here to complete with a full Result-Envelope.
            BaseSha = workspace.BaseSha ?? slot.BaseSha,
            // Persist the spec this run actually starts with so a same-session
            // resume or a reattaching daemon relaunches the same CLI selection.
            RunSpec = runSpec,
            Phase = "launching",
        });
        await using var authorCheck = AuthorCheckCommandHost.Start(
            _client, outbox?.Authority, slot.ProjectId, workspace.RepoPath, stopRun.Token);
        var launchEnvironment = projectPreparation?.Environment;
        if (authorCheck is not null)
        {
            var environment = launchEnvironment is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(launchEnvironment);
            environment["STUDIO_AUTHOR_CHECK_SOCKET"] = authorCheck.SocketPath;
            launchEnvironment = environment;
        }
        stopRun.Token.ThrowIfCancellationRequested();
        try
        {
            var launchLease = await _client.RenewLeaseAsync(new RunLeaseHeartbeatRequest(
                taskKey, lease.LeaseId, lease.FencingToken, lease.RunnerId, _options.TtlSeconds,
                lease.AttemptId, lease.AuthorityEpoch, $"worker-launch:{slot.AttemptId}",
                CodingBaseCommit: slot.BaseSha), stopRun.Token);
            if (!launchLease.Granted || launchLease.StopRequest is not null)
                throw new PrelaunchAuthorityException($"worker launch authority refused: {launchLease.Outcome} {launchLease.Message}");
        }
        catch (TaskServerException ex) when (LeaseHeartbeat.IsDefinitiveLeaseRejection(ex))
        {
            throw new PrelaunchAuthorityException(ex.Message);
        }
        await RecordExecutionChoiceAsync(slot, stopRun.Token);
        stopRun.Token.ThrowIfCancellationRequested();
        await using var federation = providerAuth is null ? null : new ProviderFederationHost(
            provider!, providerAuth, federationClient!, TimeProvider.System, stopRun.Token, daemonShutdown,
            message => shipper.Add("system", "[runner] " + message));
        DurableAgentProcess process;
        try
        {
            _log($"coding-emergency-limit task={taskKey} attempt={slot.AttemptId} "
                + $"seconds={EffectiveRunTimeoutSeconds(runSpec, mechanicalPrompt is not null) ?? _options.RunTimeoutSeconds} "
                + $"source={(mechanicalPrompt is null ? runSpec?.RunTimeoutSource : "mechanical-resume") ?? "runner-default"}");
            process = DurableAgentProcess.Start(
                _options, slot.WorkerDirectory, workspace.RepoPath, prompt, resultsDir,
                runSpec: runSpec,
                runId: slot.AttemptId,
                resumeSessionId: slot.InputSessionId,
                cleanContextKey: taskKey,
                tokenCeiling: mechanicalPrompt is null ? null : MechanicalSessionResumePolicy.TokenCeiling,
                timeoutSeconds: EffectiveRunTimeoutSeconds(runSpec, mechanicalResume: false),
                tokenBaseline: slot.InputSessionId is null ? null : slot.PreviousSession?.TotalTokens,
                mechanicalResume: mechanicalPrompt is null ? null : new DetachedMechanicalResume(
                    mechanicalPrompt, EffectiveRunTimeoutSeconds(runSpec, mechanicalResume: true)!.Value),
                // The agent runs this repository's own build, test and lint
                // commands. Without the preparation's cache binding its first
                // `--no-restore` build resolves against a package folder the
                // prepare restore never wrote to (TE-52).
                environment: launchEnvironment,
                log: _log, modelCallCapture: ModelCallCapture(slot, needsConflictEdits || hasSavedResolution),
                physicalGrant: slot.PhysicalGrant, preparedCgroup: cgroup, providerFederation: federation?.Launch,
                signInWaitLimit: RunCapacityWaitReasons.MaximumWait);
        }
        catch (Exception ex)
        {
            throw new RemoteClaimPreparationException(DescribePreparationFailure(ex), ex);
        }
        onWorkerStarted();
        slot = _state.Save(slot with
        {
            ProcessId = process.ProcessId,
            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
            WorktreePath = workspace.RepoPath,
            Phase = "running",
        });
        _inventory.AttachProcess(slot.RunId ?? slot.AttemptId, process.ProcessId);
        // The acknowledgement consumes the operator's follow-up on the server. It
        // waits until the worker has its sign-in: an expired wait returns the
        // card, and the follow-up with it.
        Func<Task>? acknowledgeStart = null;
        if (acknowledgedFollowUp is { } followUp
            && (_client.UsesDurableTaskServer || invocation.CliType != CliSelection.ClaudeCli))
        {
            acknowledgeStart = async () =>
            {
                heartbeat.ConfirmWorkerStartedWithPrompt(followUp.PromptSha256);
                try
                {
                    var acknowledged = await _client.RenewLeaseAsync(
                        new RunLeaseHeartbeatRequest(
                            taskKey,
                            lease.LeaseId,
                            lease.FencingToken,
                            _options.RunnerId,
                            _options.TtlSeconds,
                            lease.AttemptId,
                            lease.AuthorityEpoch,
                            $"worker-start:{slot.AttemptId}:{followUp.PromptSha256}",
                            Inventory: _inventory.Snapshot(),
                            StartedPromptSha256: followUp.PromptSha256),
                        shutdown);
                    if (!acknowledged.Granted)
                        throw new InvalidOperationException(
                            $"Task Server refused the worker-start prompt acknowledgement: {acknowledged.Outcome} {acknowledged.Message}");
                }
                catch
                {
                    process.Kill();
                    throw;
                }
            };
        }
        _log($"detached worker started task={taskKey} pid={process.ProcessId} attempt={slot.AttemptId}");
        return await AwaitDetachedAsync(
            slot,
            workspace,
            shipper,
            outbox,
            stopRun.Token,
            daemonShutdown,
            operatorStopRequested: operatorStopRequested,
            onAdmitted: acknowledgeStart);
    }

    private async Task<ProviderFederationHost?> RestoreProviderFederationAsync(PersistedRunnerSlot slot,
        CancellationToken stop, CancellationToken daemonShutdown)
    {
        var previous = DurableAgentProcess.TryReadSpec(slot.WorkerDirectory)?.ProviderFederation;
        if (previous is null) return null;
        var client = _client.CreateProviderFederationClient(slot, TimeProvider.System)
            ?? throw new InvalidOperationException("The federated attempt has no Studio lease client.");
        var mode = await client.ReadModeAsync(previous.Provider, stop)
            ?? throw new InvalidOperationException("Provider federation was disabled during a running attempt.");
        return new(previous.Provider, mode, client, TimeProvider.System, stop, daemonShutdown, _log, previous);
    }

    internal static async Task<ProjectPreparationResult?> RunProjectPreparationAsync(
        GitWorkspace workspace, bool hasSavedResolution,
        string resultsDir, Guid? copyId, Action<string> log, CancellationToken ct,
        (WorkerCgroup Cgroup, PhysicalHostGrant Grant)? physicalLaunch = null,
        Func<CancellationToken, Task<ProjectDefinitionTarget?>>? readIntegrationTarget = null,
        bool federatedProvider = false)
    {
        if (workspace.ContinuationPreparation?.Outcome == ContinuationMergePreparationOutcome.Conflicted || hasSavedResolution)
            return null;

        Task<ProjectPreparationResult> RunOnceAsync(
            Action<ProcessStartInfo>? configureLaunch, ProjectDefinitionTarget? integrationTarget)
            => ProjectPreparationExecutor.RunCodingCheckoutAsync(
                workspace.RepoPath, workspace.PreparationCachePath,
                Path.Combine(resultsDir, ProjectPreparationPaths.ManifestFileName),
                workspace.BaseSha, log, ct, copyId,
                federatedProvider ? start =>
                {
                    ProviderAuthEnvironment.RemoveOverrides(start.Environment);
                    configureLaunch?.Invoke(start);
                } : configureLaunch, integrationTarget);

        // AGT-4822: the integration target is read only after the card
        // checkout's own definition was refused. That refusal returns before
        // any cache or process work, so the second attempt starts clean.
        async Task<ProjectPreparationResult> RunAsync(Action<ProcessStartInfo>? configureLaunch = null)
        {
            var result = await RunOnceAsync(configureLaunch, integrationTarget: null);
            if (readIntegrationTarget is null || !IsCardDefinitionRefusal(result)) return result;
            ProjectDefinitionTarget? target;
            try { target = await readIntegrationTarget(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The refusal stays a card fault; a failed read must not turn it into a host failure.
                log($"project-definition-fallback unavailable: {OneLine(ex.Message)}");
                return result;
            }
            if (target is null)
            {
                log("project-definition-fallback unavailable: the integration target has no readable definition");
                return result;
            }
            return await RunOnceAsync(configureLaunch, target);
        }

        if (physicalLaunch is not { } launch) return await RunAsync();

        var receiptDirectory = Directory.CreateTempSubdirectory("agent-cgroup-attach-");
        try
        {
            var receipt = Path.Combine(receiptDirectory.FullName, "attached");
            var result = await RunAsync(start => launch.Cgroup.WrapStart(start, receipt));
            // An exit code means the launcher ran. Definition errors, cancellation,
            // and start failures have no exit code and retain their preparation outcome.
            if (result.ExitCode is not null && !File.Exists(receipt))
                throw new PhysicalLaunchException(launch.Grant, "The prepare command did not confirm cgroup attachment.");
            return result;
        }
        finally { receiptDirectory.Delete(recursive: true); }
    }

    private async Task<RemoteExecutionResult> ImportContainerResultAsync(
        PersistedRunnerSlot slot, GitWorkspace workspace, WorkContainerResultSpool.Export exported,
        DurableRunOutbox? outbox, DurableLeaseAuthority? authority, LogShipper shipper, CancellationToken ct)
    {
        if (outbox is null || authority is null || exported.Input.Owner != WorkResultOwner.From(slot)
            || exported.Input.InputSha != slot.BaseSha
            || exported.Input.SourceLineage is not { } lineage || lineage.WorkBranch != workspace.WorkBranch
            || lineage.IntegrationRef != workspace.IntegrationBranchRef
            || exported.Input.RepositoryKey != RepositoryIdentityContract.FromUrl(workspace.RepositoryUrl))
            throw new InvalidDataException("Container result does not match the durable coding claim.");
        await authority.WaitForConfirmedAsync(ct);
        var payload = exported.Payload;
        var result = payload.Coding!;
        _state.Save(slot with
        {
            Phase = FinalizationRetryPolicy.Phase,
            FinalizationStage = FinalizationRetryPolicy.ResultReadyStage,
        });
        if (slot.Finalization?.Teardown is null)
            await workspace.ImportContainerChangesAsync(payload, ct);

        var results = ResultsDir(slot.TaskKey);
        if (slot.Finalization?.Teardown is null || !Directory.Exists(results))
        {
            if (Directory.Exists(results)) Directory.Delete(results, recursive: true);
            Directory.CreateDirectory(results);
            foreach (var item in payload.Files)
            {
                var path = Path.Combine(results, item.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, item.Content, ct);
            }
        }
        var execution = result.TimedOut
            ? ClassifyTimedOutResult(slot.Lease, workspace, result, 0)
            : ClassifyProcessResult(slot.Lease, workspace, ProcessResultFrom(result), result.LaunchFailed, 0,
                CliSelection.Describe(_options, slot.RunSpec), webAccess: slot.RunSpec?.WebAccess);
        // A terminal container export has already closed its execution
        // boundary. It cannot safely launch a corrective host CLI. Apply the
        // same refusal policy before the exported result can report success.
        if (slot.WorkflowDeliveryBlocker is not null || slot.Finalization?.Teardown is null
            && (execution.Outcome.Kind is RunOutcomeKind.Done or RunOutcomeKind.NoOp
                || execution.Decision.Outcome == ExecutionOutcomeKind.ProtocolInconclusive
                && execution.Decision.RawFacts.ExitCode == 0))
            execution = (await CheckWorkflowDeliveryAsync(slot, workspace, shipper,
                execution, ct, feedbackAvailable: false)).Result;
        outbox.Enqueue("run-context", JsonSerializer.Serialize(new DurableRunContextPayload(
            slot.ProjectId ?? throw new InvalidDataException("Container result has no repository identity."),
            workspace.RepositoryUrl, slot.DefaultBranch, slot.BaseSha!, slot.RunSpec?.TaskTitle,
            slot.RunSpec?.CommitCoAuthor), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        outbox.Enqueue("terminal", JsonSerializer.Serialize(new DurableTerminalPayload(
            execution.Decision.Outcome.ToString(), execution.Outcome.Reason), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        shipper.Add("system", $"[runner] imported container result tree={payload.OutputTree} typedOutcome={execution.Decision.Outcome}");
        return execution;
    }

    private async Task<RemoteExecutionResult> AwaitDetachedAsync(
        PersistedRunnerSlot slot,
        GitWorkspace workspace,
        LogShipper shipper,
        DurableRunOutbox? outbox,
        CancellationToken stopRun,
        CancellationToken daemonShutdown = default,
        int sameSessionResumeAttempts = 0,
        Func<bool>? operatorStopRequested = null,
        Func<Task>? onAdmitted = null)
    {
        var process = DurableAgentProcess.Attach(slot);
        slot.RunSpec?.SkillSelection?.WriteDeliveryEvidence(ResultsDir(slot.TaskKey), "delivered");
        var activeInvocation = CliSelection.Describe(_options, slot.RunSpec);
        var federatedAuth = slot.RunSpec?.FederatedProviderAuth == true;
        var modelGeneration = RunnerModelAcceptanceProbe.Shared.CredentialGeneration(activeInvocation.CliType);
        var tracksProviderAuth = activeInvocation.CliType != CliSelection.GeminiCli;
        var providerRunRecorded = tracksProviderAuth;
        if (tracksProviderAuth)
            ProviderAuthProbe.Shared.RecordRunStarted(activeInvocation.FileName);
        var sequence = slot.LastOutputSequence;
        using var waitStop = CancellationTokenSource.CreateLinkedTokenSource(
            stopRun,
            daemonShutdown);
        await using var memoryThrottle = WorkerMemoryThrottleWatch.Start(
            () => WorkerMemorySubject.From(slot.WorkerDirectory, slot.ProcessId, slot.ProcessStartedAtUtc),
            slot.AttemptId, _options, _log, line => shipper.Add("system", line));
        try
        {
            while (true)
            {
                daemonShutdown.ThrowIfCancellationRequested();
                // Observe first: the worker writes its result after its last output
                // line, so the read below is complete once a result is present.
                var observation = DurableAgentProcess.InspectForReattach(slot);
                var lines = process.ReadAfter(sequence);
                foreach (var line in lines)
                {
                    shipper.Add(line.Stream, line.Text);
                    sequence = Math.Max(sequence, line.Sequence);
                }
                if (lines.Count > 0 || shipper.PendingCount > 0)
                {
                    var flushed = await shipper.FlushAsync(stopRun);
                    if (outbox is not null || flushed)
                        slot = _state.Save(slot with { LastOutputSequence = sequence });
                }

                // The worker is done: its cgroup is released below, and a resumed
                // worker gets a watch of its own.
                if (observation.Result is not null) await memoryThrottle.DisposeAsync();

                if (observation.Result is { RunnerFailureReason: RunCapacityWaitReasons.Expired } expired)
                {
                    stopRun.ThrowIfCancellationRequested();
                    ReportWorkerEnvelope(slot, shipper);
                    await shipper.FlushAsync(stopRun);
                    throw new SignInWaitExpiredException(expired.StdErr);
                }
                if (onAdmitted is not null
                    && (observation.Result is not null || ProviderAdmissionState.Passed(slot.WorkerDirectory)))
                {
                    await onAdmitted();
                    onAdmitted = null;
                }
                if (observation.Result is { } result)
                {
                    if (result.ContextFallback == MechanicalContextFallback.FreshSession)
                    {
                        slot = slot with
                        {
                            InputSessionId = null,
                            ResumeDecision = "fresh-run",
                            ResumeRejectionReason = MechanicalSessionContinuation.SessionLostBeforeLaunch,
                        };
                    }
                    slot = _state.Save(slot with
                    {
                        Phase = FinalizationRetryPolicy.Phase,
                        FinalizationStage = FinalizationRetryPolicy.ResultReadyStage,
                        LastOutputSequence = sequence,
                    });
                    if (providerRunRecorded)
                        ProviderAuthProbe.Shared.RecordRunCompleted(activeInvocation.FileName);
                    providerRunRecorded = false;
                    var envelopeObservation = ReportWorkerEnvelope(slot, shipper);
                    var processResult = ProcessResultFrom(result);
                    var invocation = activeInvocation;
                    var classified = result.TimedOut
                        ? ClassifyTimedOutResult(slot.Lease, workspace, result, sameSessionResumeAttempts)
                        : ClassifyProcessResult(
                            slot.Lease,
                            workspace,
                            processResult,
                            result.LaunchFailed,
                            sameSessionResumeAttempts,
                            invocation,
                            slot.ModelCapacityRetryAttempts,
                            MemoryLimitEvidence(result, envelopeObservation), slot.RunSpec?.WebAccess);
                    if (result.ContextFallback == MechanicalContextFallback.RequiresFreshClaim)
                    {
                        classified = classified with
                        {
                            Outcome = new RunOutcome(RunOutcomeKind.MechanicalFallback,
                                "The planned mechanical session is unavailable. Request a fresh attempt."),
                            Decision = MechanicalRoundFallbackPolicy.AsTypedDecision(classified.Decision,
                                MechanicalSessionContinuation.SessionLostBeforeLaunch),
                        };
                    }
                    var providerAccess = ProviderAccessClassifier.ClassifyRun(
                        processResult.ExitCode,
                        processResult.StdOut,
                        processResult.StdErr,
                        completedSuccessfully: classified.Decision.Outcome == ExecutionOutcomeKind.SuccessfulCompletion);
                    var completedGeneration = tracksProviderAuth && processResult.ExitCode == 0
                        ? SameGenerationForCompletedWork(invocation.FileName, slot.ProcessStartedAtUtc) : null;
                    if (!federatedAuth && processResult.ExitCode == 0 && !string.IsNullOrWhiteSpace(invocation.Model)
                        && classified.Decision.Outcome is (ExecutionOutcomeKind.SuccessfulCompletion
                            or ExecutionOutcomeKind.ExplicitAgentBlocker)
                        && (invocation.CliType != CliSelection.ClaudeCli
                            || ClaudeCliRelease.MinimumVersionForModel(invocation.Model) is null
                            || RunnerModelAcceptanceProbe.ObservedRequestedModel(processResult, invocation.Model)))
                        RunnerModelAcceptanceProbe.Shared.RecordSuccess(invocation.CliType, invocation.Model, completedGeneration ?? modelGeneration);
                    var stopped = operatorStopRequested?.Invoke() == true;
                    var raw = classified.Decision.RawFacts;
                    var providerFailure = processResult.ExitCode != 0 && !stopped && !raw.OperatorCancelled
                        && raw.Signal is null && !raw.HostShutdown && !daemonShutdown.IsCancellationRequested;
                    var usageRetry = !federatedAuth && providerFailure && providerAccess.Kind == ProviderAccessEvidenceKind.RateLimited
                        ? RunnerModelAcceptanceProbe.Shared.RecordQuota(invocation.CliType, invocation.Model, providerAccess) : (DateTimeOffset?)null;
                    var providerAuth = federatedAuth || !tracksProviderAuth ? null : RecordProviderProcessResult(
                        ProviderAuthProbe.Shared,
                        invocation.FileName,
                        processResult,
                        classified.Decision.RawFacts,
                        evidenceId: slot.RunId ?? slot.AttemptId,
                        stopDirectiveRecorded: stopped,
                        daemonShutdownRecorded: daemonShutdown.IsCancellationRequested,
                        credentialGeneration: completedGeneration, usageRetry: usageRetry);
                    var expiredSignIn = classified.Decision.Outcome == ExecutionOutcomeKind.ProviderSignInExpired;
                    if (federatedAuth && providerFailure)
                    {
                        shipper.Add("system", $"[runner] federated provider request failed cli={invocation.CliType} kind={providerAccess.Kind}");
                    }
                    else if (tracksProviderAuth && providerFailure
                        && (expiredSignIn || providerAccess.Kind == ProviderAccessEvidenceKind.AuthenticationFailure))
                    {
                        var provider = invocation.CliType;
                        var claimId = outbox?.Authority.RunId;
                        var diagnostic = expiredSignIn
                            ? classified.Decision.Detail!
                            : ProviderAuthenticationFailureReason(providerAccess);
                        // Diagnosis only: the run's own classification and fenced
                        // completion below must survive a server that rejects or
                        // does not mount the capability route.
                        await CapabilityFailureReporter.TryReportAsync(
                            _client,
                            _log,
                            CapabilityProtocol.ProviderAuthentication(provider),
                            expiredSignIn ? nameof(ExecutionOutcomeKind.ProviderSignInExpired) : "ProviderUnauthorized",
                            diagnostic,
                            $"provider-auth:{claimId ?? slot.Lease.LeaseId}:{slot.Lease.FencingToken}",
                            "run",
                            claimId,
                            slot.Lease.FencingToken,
                            stopRun);
                        shipper.Add(
                            "system",
                            $"[runner] capability-failure capability={CapabilityProtocol.ProviderAuthentication(provider)} classification={(expiredSignIn ? nameof(ExecutionOutcomeKind.ProviderSignInExpired) : "ProviderUnauthorized")} reason={diagnostic}");
                    }
                    else if (providerAccess.Kind == ProviderAccessEvidenceKind.RateLimited
                             && providerAuth?.Status == ProviderAuthProbe.Limited)
                    {
                        shipper.Add(
                            "system",
                            $"[runner] provider-auth state=limited provider={invocation.CliType} until={providerAuth!.LimitedUntil:o}; claims wait for provider recovery, not sign-in");
                    }
                    else if (providerAccess.Kind == ProviderAccessEvidenceKind.TransientFailure)
                    {
                        shipper.Add(
                            "system",
                            $"[runner] provider-auth state=retrying provider={invocation.CliType}; last-good capability retained");
                    }
                    else if (providerFailure && providerAccess.Kind == ProviderAccessEvidenceKind.RequestRejected)
                    {
                        // A model request refusal proves neither logout nor a
                        // transient auth failure. Leave provider-auth capability
                        // state exactly as it was and let the typed outcome drive
                        // a model-specific continuation.
                        shipper.Add(
                            "system",
                            $"[runner] provider rejected model request provider={invocation.CliType}; provider-auth capability unchanged");
                        if (!string.IsNullOrWhiteSpace(invocation.Model)
                            && RunnerModelAcceptanceProbe.IsModelRejection(processResult, invocation.Model))
                        {
                            RunnerModelAcceptanceProbe.Shared.RecordRejection(invocation.CliType, invocation.Model,
                                RunnerModelAcceptanceProbe.IsAccountRestriction(processResult, invocation.Model),
                                RunnerModelAcceptanceProbe.ProbeDetail(processResult, invocation.Model,
                                    ProviderAccessClassifier.ClassifyRun(processResult.ExitCode,
                                        processResult.StdOut, processResult.StdErr)));
                            var recorded = await _client.PostModelSelectionEventAsync(new
                            {
                                id = TaskServerClient.NewModelSelectionId(), at = DateTimeOffset.UtcNow,
                                kind = "health-marked", consumer = "remote-coding-run", host = _options.RunnerId,
                                taskKey = slot.TaskKey, attemptId = slot.AttemptId,
                                @from = new { cliType = invocation.CliType, model = invocation.Model, thinkingLevel = invocation.ThinkingLevel },
                                rule = "provider-rejection", reason = "The provider refused the selected model on this host.",
                                evidence = new
                                {
                                    excerpt = processResult.StdErr is { Length: > 300 } message
                                        ? message[..300] : processResult.StdErr,
                                    classifierKind = "model-unavailable",
                                },
                            }, waitStop.Token);
                            if (!recorded) _log("model-selection health receipt could not reach Studio after bounded retry");
                        }
                    }
                    else if (providerFailure && providerAccess.Kind == ProviderAccessEvidenceKind.ModelCapacity
                             && !string.IsNullOrWhiteSpace(invocation.Model))
                    {
                        RunnerModelAcceptanceProbe.Shared.RecordCapacity(
                            invocation.CliType, invocation.Model, providerAccess.LimitedUntil);
                        shipper.Add("system",
                            $"[runner] model-health-marked provider={invocation.CliType} model={invocation.Model} kind=capacity ttl=15m; provider-auth capability unchanged");
                    }
                    var capacityRetry = classified.Decision.Outcome == ExecutionOutcomeKind.TransientModelCapacity
                        && classified.Decision.RecoveryAction == ExecutionRecoveryAction.ResumeSameSession;
                    if (classified.Decision.RecoveryAction == ExecutionRecoveryAction.ResumeSameSession
                        && (capacityRetry || (slot.InputSessionId is null
                            && sameSessionResumeAttempts < ExecutionOutcomeAdapter.MaxSameSessionResumeAttempts)))
                    {
                        var sessionId = classified.Decision.RawFacts.SessionId!;
                        var nextCapacityRetry = slot.ModelCapacityRetryAttempts + (capacityRetry ? 1 : 0);
                        if (capacityRetry)
                        {
                            var backoff = ModelCapacityRetryPolicy.DelayForRetry(nextCapacityRetry);
                            shipper.Add("system",
                                $"[runner] transient model capacity; same-session retry {nextCapacityRetry}/{ExecutionOutcomeAdapter.MaxModelCapacityRetryAttempts} after {backoff.TotalSeconds:0}s");
                            slot = _state.Save(slot with { ModelCapacityRetryAttempts = nextCapacityRetry });
                            await Task.Delay(backoff, waitStop.Token);
                        }
                        // CAR resumes through the typed ResumeSessionId field.
                        shipper.Add(
                            "system",
                            $"[runner] bounded same-session resume; session={sessionId}");
                        var resumeSlot = _state.Save(slot with
                        {
                            WorkerDirectory = Path.Combine(slot.WorkerDirectory,
                                capacityRetry ? $"capacity-retry-{nextCapacityRetry}" : "resume-1"),
                            ProcessId = null,
                            ProcessStartedAtUtc = null,
                            LastOutputSequence = 0,
                            Phase = "launching",
                        });
                        var previousSpec = DurableAgentProcess.TryReadSpec(slot.WorkerDirectory);
                        var resumed = DurableAgentProcess.Start(
                            _options,
                            resumeSlot.WorkerDirectory,
                            workspace.RepoPath,
                            "Continue the interrupted attempt from the durable workspace state. Complete the requested work, verify it, and end with exactly one required [[TASK_*]] terminal sentinel.",
                            ResultsDir(slot.TaskKey),
                            runSpec: resumeSlot.RunSpec,
                            runId: resumeSlot.AttemptId,
                            resumeSessionId: sessionId,
                            cleanContextKey: resumeSlot.TaskKey,
                            // The resumed attempt is the same run and keeps the
                            // same preparation cache binding, which a reattaching
                            // daemon can only read back from the first attempt's
                            // own worker specification.
                            environment: previousSpec?.Environment,
                            statusGuardDirectory: previousSpec?.StatusGuardDirectory,
                            log: _log, modelCallCapture: ModelCallCapture(resumeSlot,
                                previousSpec?.ModelCallCapture?.ConflictResolution == true, technicalRetry: true),
                            physicalGrant: resumeSlot.PhysicalGrant,
                            providerFederation: previousSpec?.ProviderFederation,
                            requireSessionResume: resumeSlot.SkillExtension is not null);
                        resumeSlot = _state.Save(resumeSlot with
                        {
                            ProcessId = resumed.ProcessId,
                            ProcessStartedAtUtc = resumed.ProcessStartedAtUtc,
                            Phase = "running",
                        });
                        _inventory.AttachProcess(
                            resumeSlot.RunId ?? resumeSlot.AttemptId,
                            resumed.ProcessId);
                        return await AwaitDetachedAsync(
                            resumeSlot,
                            workspace,
                            shipper,
                            outbox,
                            stopRun,
                            daemonShutdown,
                            sameSessionResumeAttempts + (capacityRetry ? 0 : 1),
                            operatorStopRequested);
                    }

                    if (!stopped && slot.Finalization?.Teardown is null
                        && (slot.WorkflowFeedbackIssued || classified.Outcome.Kind is RunOutcomeKind.Done or RunOutcomeKind.NoOp
                            || classified.Decision.Outcome == ExecutionOutcomeKind.ProtocolInconclusive
                            && classified.Decision.RawFacts.ExitCode == 0))
                    {
                        var workflowCheck = await CheckWorkflowDeliveryAsync(slot, workspace, shipper,
                            classified, waitStop.Token);
                        if (workflowCheck.Resume is { } workflowSlot)
                            return await AwaitDetachedAsync(workflowSlot, workspace, shipper, outbox,
                                stopRun, daemonShutdown, sameSessionResumeAttempts, operatorStopRequested);
                        classified = workflowCheck.Result;
                    }
                    if (!stopped && slot.Finalization?.Teardown is null
                        && (classified.Outcome.Kind is RunOutcomeKind.Done or RunOutcomeKind.NoOp
                            || classified.Decision.Outcome == ExecutionOutcomeKind.ProtocolInconclusive
                            && classified.Decision.RawFacts.ExitCode == 0)
                        && slot.RunSpec?.SkillSelection is not null)
                    {
                        var skillCheck = await CheckSkillDeliveryAsync(slot, workspace, shipper,
                            classified, waitStop.Token);
                        if (skillCheck.Resume is { } extensionSlot)
                            return await AwaitDetachedAsync(extensionSlot, workspace, shipper, outbox,
                                stopRun, daemonShutdown, sameSessionResumeAttempts, operatorStopRequested);
                        classified = skillCheck.Result;
                    }
                    if (result.StatusCommands is { IsValid: true } statusCommands)
                        shipper.Add("system", new StatusCommandRunSummary(slot.AttemptId, statusCommands).ToLogLine());
                    shipper.Add(
                        "system",
                        $"[runner] CLI exited {classified.Decision.RawFacts.ExitCode?.ToString() ?? "without an exit code"}; launchFailed={classified.Decision.RawFacts.LaunchFailed} typedOutcome={classified.Decision.Outcome} recovery={classified.Decision.RecoveryAction} classifier={classified.Decision.ClassifierVersion} legacyOutcome={classified.Outcome.Kind}");
                    outbox?.Enqueue(
                        "terminal",
                        JsonSerializer.Serialize(
                            new DurableTerminalPayload(
                                classified.Decision.Outcome.ToString(),
                                classified.Outcome.Reason),
                            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                    return classified;
                }

                if (!observation.IsLive)
                    throw new DetachedWorkerLostException(
                        $"Detached worker disappeared before recording a result: {observation.Detail}");
                await Task.Delay(TimeSpan.FromMilliseconds(250), waitStop.Token);
            }
        }
        catch (OperationCanceledException) when (
            daemonShutdown.IsCancellationRequested
            && !stopRun.IsCancellationRequested)
        {
            // A daemon replacement hands this exact worker to the next process.
            // The outer lifecycle extends and persists the lease before exit.
            throw;
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            await WorktreeProcessReaper.ReapAsync(
                workspace.RepoPath,
                _log,
                CancellationToken.None);
            throw;
        }
        finally
        {
            if (providerRunRecorded)
                ProviderAuthProbe.Shared.RecordRunCompleted(activeInvocation.FileName);
        }
    }

    /// <summary>
    /// AGT-2866 visibility: one line per finished worker naming the envelope it
    /// ran under and what it actually consumed, in the journal and in the run
    /// summary shipped with the delivery. A card that legitimately needed 2,000
    /// CPU seconds is then distinguishable from one that spun, without an
    /// operator having to have been watching at the time. Reading the counters
    /// has to happen before the cgroup is removed.
    /// </summary>
    private int ReleaseWorkerCgroup(PersistedRunnerSlot slot)
    {
        WorkerCgroup.LogPhysical(slot.WorkerDirectory, slot.PhysicalGrant, _log);
        return slot.PhysicalGrant is { } grant
            ? WorkerCgroup.ReleasePhysical(slot.WorkerDirectory, grant, _log)
            : WorkerCgroup.ReleaseFor(slot.WorkerDirectory);
    }

    private WorkerEnvelopeObservation ReportWorkerEnvelope(PersistedRunnerSlot slot, LogShipper shipper)
    {
        var envelope = WorkerResourceEnvelope.FromOptions(_options);
        var observation = WorkerCgroup.ObserveWorker(slot.WorkerDirectory, slot.ProcessId);
        // Preserve the kernel reading if the daemon exits after cleanup but
        // before the task server acknowledges the final log batch.
        if (slot.ProcessId is > 0 && observation.Usage?.Method == "cgroup")
            WorkerProcessAccounting.Save(slot.WorkerDirectory, slot.ProcessId.Value, observation);
        // AGT-2868: the release kills whatever the run left behind in its own
        // cgroup, so the count has to be taken before the line is composed.
        var leftovers = ReleaseWorkerCgroup(slot);
        var line = $"[runner] worker-envelope attempt={slot.AttemptId} "
            + $"{observation.Describe()} {envelope.Describe()} killedLeftovers={leftovers}";
        _log(line);
        shipper.Add("system", line);
        return observation;
    }

    /// <summary>
    /// AGT-4234: the memory-limit evidence of a finished worker. The worker's own
    /// watch names the killed command; a worker binary without the watch still
    /// leaves the kernel's count in its cgroup, read before the release.
    /// </summary>
    internal static WorkerMemoryLimitEvidence? MemoryLimitEvidence(
        DetachedJobResult result, WorkerEnvelopeObservation observation)
        => result.MemoryLimit
           ?? (observation.Usage is { OomKills: > 0, MemoryMaxBytes: > 0 } usage
               ? new WorkerMemoryLimitEvidence(usage.MemoryMaxBytes, usage.OomKills, null)
               : null);

    private async Task<bool> HandOffForDaemonRestartAsync(
        PersistedRunnerSlot originalSlot,
        DurableLeaseAuthority? authority)
    {
        var slot = _state.LoadAll().FirstOrDefault(item =>
                       string.Equals(
                           item.AttemptId,
                           originalSlot.AttemptId,
                           StringComparison.Ordinal))
                   ?? originalSlot;
        var observation = DurableAgentProcess.InspectForReattach(slot);
        var container = WorkContainerResultSpool.For(slot).OwnsAttempt;
        if (!observation.IsLive && observation.Result is null && !container) return false;

        try
        {
            var renewed = await _client.RenewLeaseAsync(
                new RunLeaseHeartbeatRequest(
                    slot.TaskKey,
                    slot.Lease.LeaseId,
                    slot.Lease.FencingToken,
                    _options.RunnerId,
                    _options.HandoffLeaseTtlSeconds,
                    slot.Lease.AttemptId,
                    slot.Lease.AuthorityEpoch,
                    $"coding-handoff:{slot.AttemptId}:{Guid.NewGuid():N}"),
                CancellationToken.None, exactContainerAuthority: container);
            if (!renewed.Granted || renewed.Lease is null)
            {
                throw new InvalidOperationException(
                    $"{renewed.Outcome} - {renewed.Message ?? "lease was not granted"}");
            }

            slot = _state.Save(slot with
            {
                Lease = renewed.Lease,
                Phase = "handed-off",
            });
            authority?.Confirm(
                renewed.Lease.ExpiresAt,
                "planned coding daemon handoff renewed fenced authority");
            _log(
                $"coding handoff lease extended task={slot.TaskKey} " +
                $"attempt={slot.AttemptId} fence={slot.Lease.FencingToken} " +
                $"requestedTtlSeconds={_options.HandoffLeaseTtlSeconds} " +
                $"expiresAt={slot.Lease.ExpiresAt:O}");
        }
        catch (Exception exception)
        {
            slot = _state.Save(slot with { Phase = "handed-off" });
            _log(
                $"coding handoff lease extension failed task={slot.TaskKey} " +
                $"attempt={slot.AttemptId}: {exception.Message}; " +
                "the replacement daemon retains the persisted authority deadline");
        }

        _log(
            $"coding daemon handoff task={slot.TaskKey} attempt={slot.AttemptId} " +
            $"pid={slot.ProcessId?.ToString() ?? "result-ready"}; " +
            "detached worker left running for replacement reattachment");
        return true;
    }

    private RemoteExecutionResult ClassifyTimedOutResult(
        RunLeaseInfoDto lease,
        GitWorkspace workspace,
        DetachedJobResult result,
        int sameSessionResumeAttempts)
    {
        var decision = ExecutionOutcomeAdapter.Classify(Facts(
            lease,
            workspace,
            StdOut: result.StdOut,
            StdErr: result.StdErr,
            ExitCode: result.ExitCode,
            TimedOut: true,
            SameSessionResumeAttempts: sameSessionResumeAttempts));
        return new RemoteExecutionResult(
            new RunOutcome(RunOutcomeKind.Unknown, decision.Outcome.ToString()),
            result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            decision);
    }

    private RemoteExecutionResult ClassifyProcessResult(
        RunLeaseInfoDto lease,
        GitWorkspace workspace,
        ProcessResult result,
        bool launchFailed,
        int sameSessionResumeAttempts,
        CliSelection.Selection? invocation = null,
        int modelCapacityRetryAttempts = 0,
        WorkerMemoryLimitEvidence? memoryLimit = null,
        string? webAccess = null)
    {
        var execution = ClassifyDetachedResult(lease, workspace, result, launchFailed, sameSessionResumeAttempts,
            invocation, modelCapacityRetryAttempts, memoryLimit, webAccess);
        if (execution.ApprovalOnlyReclassified)
            _log($"[runner] review-requested: reclassified approval-only NeedsInput as Done for {lease.TaskKey}");
        return execution.Result;
    }

    /// <summary>
    /// The classification of a finished coding process, without side effects.
    /// AGT-4234: a worker whose memory limit killed a process and whose agent
    /// then did not finish is <see cref="ExecutionOutcomeKind.OutOfMemory"/>
    /// with the memory-limit sentence as its reason, not a CLI crash. A run
    /// whose agent recovered and finished, or ended for another reason, keeps
    /// its own outcome.
    /// </summary>
    internal static (RemoteExecutionResult Result, bool ApprovalOnlyReclassified) ClassifyDetachedResult(
        RunLeaseInfoDto lease,
        GitWorkspace workspace,
        ProcessResult result,
        bool launchFailed,
        int sameSessionResumeAttempts,
        CliSelection.Selection? invocation = null,
        int modelCapacityRetryAttempts = 0,
        WorkerMemoryLimitEvidence? memoryLimit = null,
        string? webAccess = null)
    {
        var provider = ProviderOutputEvidenceExtractor.Extract(result.StdOut);
        var sessionState = !string.IsNullOrWhiteSpace(provider.SessionId)
            ? ExecutionSessionState.Resumable
            : ExecutionSessionState.Unsupported;
        var factsAfterExit = BuildProcessFacts(
            lease,
            workspace,
            result,
            ProviderTerminalEvent: provider.TerminalEvent,
            FinalAssistantOutput: provider.FinalAssistantOutput,
            LaunchFailed: launchFailed,
            SessionState: sessionState,
            SessionId: provider.SessionId,
            SameSessionResumeAttempts: sameSessionResumeAttempts,
            ModelCapacityRetryAttempts: modelCapacityRetryAttempts,
            EffectiveCliType: invocation?.CliType,
            EffectiveModel: invocation?.Model,
            EffectiveThinkingLevel: invocation?.ThinkingLevel,
            ObservedModels: provider.ObservedModels,
            // Only a CLI the kernel killed counts: an agent that lost a test host
            // at the limit and then ended for another reason keeps that reason.
            OomKilled: memoryLimit is { OomKills: > 0 } && (result.Signal == 9 || result.ExitCode == 137));
        var sentinelOutcome = SentinelScanner.Scan(result.StdOut);
        if (webAccess == RunWebAccess.ReadOnly && invocation?.CliType == CliSelection.CodexCli
            && sentinelOutcome.Kind is not (RunOutcomeKind.Done or RunOutcomeKind.NoOp)
            && CodexReviewCheckoutFailure.ResultsFailure(result, sentinelOutcome.Kind == RunOutcomeKind.Blocked) is { } sandboxFailure)
            factsAfterExit = factsAfterExit with { CodexSandboxFailure = sandboxFailure };
        var typed = ExecutionOutcomeAdapter.Classify(factsAfterExit);
        if (typed.Outcome == ExecutionOutcomeKind.OutOfMemory && factsAfterExit.OomKilled)
            typed = typed with { Detail = memoryLimit!.Sentence() };
        if (result.RunnerFailureReason is { } failureReason)
            typed = typed with { Detail = failureReason };
        var rawOutcome = BuildRunOutcome(typed, provider, sentinelOutcome, result.StdErr);
        var outcome = ApprovalOnlyNeedsInputPolicy.Classify(rawOutcome);
        return (new RemoteExecutionResult(
            outcome,
            result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            typed), rawOutcome.Kind == RunOutcomeKind.NeedsInput && outcome.Kind == RunOutcomeKind.Done);
    }

    internal static RunOutcome BuildRunOutcome(
        ExecutionOutcomeDecision typed,
        ProviderOutputEvidence provider,
        RunOutcome sentinelOutcome,
        string? stdErr)
        => typed.Outcome switch
        {
            ExecutionOutcomeKind.SuccessfulCompletion when sentinelOutcome.Kind == RunOutcomeKind.NoOp
                => sentinelOutcome,
            ExecutionOutcomeKind.SuccessfulCompletion
                => new RunOutcome(RunOutcomeKind.Done, sentinelOutcome.Reason),
            ExecutionOutcomeKind.ExplicitAgentBlocker when sentinelOutcome.Kind is RunOutcomeKind.Blocked or RunOutcomeKind.NeedsInput
                => sentinelOutcome,
            ExecutionOutcomeKind.LaunchFailure when typed.RawFacts.CodexSandboxFailure is { } sandboxFailure
                => new RunOutcome(RunOutcomeKind.EnvironmentFailure, sandboxFailure),
            ExecutionOutcomeKind.LaunchFailure
                => new RunOutcome(
                    RunOutcomeKind.EnvironmentFailure,
                    DescribePreparationFailure(stdErr ?? string.Empty)),
            ExecutionOutcomeKind.ProviderSignInExpired
                => new RunOutcome(RunOutcomeKind.TransientFailure, typed.Detail),
            ExecutionOutcomeKind.TransientModelCapacity
                => new RunOutcome(RunOutcomeKind.TransientFailure,
                    provider.FailureMessage ?? "Selected model remained at capacity after same-session retries."),
            // AGT-4234: the memory-limit sentence names the command and the limit;
            // a provider's generic failure text must not replace it.
            ExecutionOutcomeKind.OutOfMemory when !string.IsNullOrWhiteSpace(typed.Detail)
                => new RunOutcome(RunOutcomeKind.Unknown, typed.Detail),
            _ => new RunOutcome(
                RunOutcomeKind.Unknown,
                provider.FailureMessage ?? typed.Detail ?? typed.Outcome.ToString()),
        };

    private async Task<ArtifactTransferPlan> PrepareResultsAsync(
        string taskKey,
        string attemptId,
        ArtifactTransferLimitsResponse limits,
        DurableRunOutbox? outbox,
        CancellationToken ct)
    {
        var resultsDir = ResultsDir(taskKey);
        var observed = ObserveResultFiles(resultsDir);
        var previewIssues = FilterPreviewArtifacts(observed);
        var (selected, skipped) = ArtifactTransferPolicy.Select(resultsDir, observed, limits);
        if (skipped.Count > 0 || previewIssues.Count > 0)
        {
            UpdateDeliverablesArtifactPolicy(resultsDir, skipped.Concat(previewIssues).ToArray(), limits);
            observed = ObserveResultFiles(resultsDir);
            previewIssues = FilterPreviewArtifacts(observed);
            (selected, skipped) = ArtifactTransferPolicy.Select(resultsDir, observed, limits);
        }

        var evidenceDir = AttemptEvidenceDir(_options.WorkDir, taskKey, attemptId);
        CopyResultEvidence(resultsDir, evidenceDir);
        observed = ObserveResultFiles(evidenceDir);
        (selected, skipped) = ArtifactTransferPolicy.Select(evidenceDir, observed, limits);

        var manifest = new List<ArtifactManifestEntry>();
        var prepared = new List<ArtifactTransferCandidate>();
        foreach (var file in selected)
        {
            var bytes = await File.ReadAllBytesAsync(file.FullPath, ct);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            manifest.Add(new ArtifactManifestEntry(file.RelativePath, sha, bytes.LongLength));
            prepared.Add(file with { SizeBytes = bytes.LongLength, Sha256 = sha });
        }
        manifest.AddRange(await BuildWithheldManifestEntriesAsync(evidenceDir, skipped, ct));
        var artifactManifest = BuildArtifactManifest(manifest);
        if (outbox is not null)
        {
            outbox.Enqueue("artifact-manifest", artifactManifest.Json);
            _log(
                $"durably journaled artifact manifest files={manifest.Count} skipped={skipped.Count}");
        }
        return new ArtifactTransferPlan(limits, prepared, skipped.Concat(previewIssues).ToArray(), artifactManifest);
    }

    private List<ArtifactTransferIssue> FilterPreviewArtifacts(
        List<(string FullPath, string RelativePath, long SizeBytes)> observed)
    {
        var issues = new List<ArtifactTransferIssue>();
        foreach (var file in observed.Where(file => string.Equals(
                     file.RelativePath, "preview-url.json", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            var valid = file.SizeBytes <= 4096
                        && (File.GetAttributes(file.FullPath) & FileAttributes.ReparsePoint) == 0
                        && WorkstationProfile.TryValidatePreviewArtifact(
                            File.ReadAllBytes(file.FullPath),
                            _options.WorkstationPreview,
                            DateTimeOffset.UtcNow,
                            out _);
            if (valid) continue;
            observed.Remove(file);
            issues.Add(new ArtifactTransferIssue(
                "results/preview-url.json", file.SizeBytes,
                "preview URL is outside the declared origin, reachability, or lifetime"));
        }
        return issues;
    }

    private async Task TransferResultsSafeAsync(
        string taskKey,
        RunLeaseInfoDto lease,
        ArtifactTransferPlan? plan,
        LogShipper shipper,
        DurableRunOutbox? outbox,
        string? resultSha,
        bool requirePartialAcknowledgement = false,
        bool requireTransferAcknowledgement = false)
    {
        if (plan is null) return;
        var transfer = await new ResultFileTransfer(_client, _log).SendAsync(
            new ResultFileOwner(taskKey, lease.RunnerId, lease.LeaseId, lease.FencingToken, lease.AttemptId, lease.AuthorityEpoch),
            plan.Files, plan.Limits,
            ArtifactAcknowledgementJournal.Open(_options.WorkDir, taskKey, lease.AttemptId ?? lease.LeaseId),
            MaxArtifactTransferAttempts, CancellationToken.None);
        foreach (var refused in transfer.Issues.Where(issue => issue.Outcome == ArtifactTransferOutcomes.ArtifactTooLarge))
            shipper.Add("system", $"[runner] {ArtifactFact(refused)}");
        var issues = plan.Skipped.Concat(transfer.Issues).ToList();

        try
        {
            var finalization = await _client.UploadArtifactsAsync(new ArtifactIngestRequest(
                taskKey,
                [],
                RunnerId: lease.RunnerId,
                LeaseId: lease.LeaseId,
                FencingToken: lease.FencingToken,
                AttemptId: lease.AttemptId,
                Fence: lease.FencingToken,
                AuthorityEpoch: lease.AuthorityEpoch,
                IdempotencyKey: $"artifact-finalize:{lease.AttemptId}:{plan.Manifest.Digest}",
                FinalizeResult: true,
                ResultSha: resultSha), CancellationToken.None);
            _log($"artifact result-document finalization task={taskKey} ResultDocumentStatus={finalization?.ResultDocumentStatus ?? "missing"}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (requireTransferAcknowledgement) throw;
            _log($"artifact result-document finalization was non-fatal task={taskKey}: {OneLine(ex.Message)}");
        }

        var reportFailed = false;
        if (issues.Count > 0)
        {
            var report = new ArtifactTransferReportRequest(
                taskKey,
                "partial",
                issues,
                lease.RunnerId,
                lease.LeaseId,
                lease.FencingToken,
                lease.AttemptId);
            outbox?.RecordPendingArtifactReport(report);
            try
            {
                await shipper.FlushAsync(CancellationToken.None);
                await _client.ReportArtifactTransferAsync(report, CancellationToken.None);
                outbox?.ClearPendingArtifactReport();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (requirePartialAcknowledgement) throw;
                reportFailed = true;
                _log($"artifact partial-outcome report was non-fatal task={taskKey}: {OneLine(ex.Message)}");
            }
        }
        if (reportFailed || issues.Any(issue => issue.Outcome == ArtifactTransferOutcomes.TransferFailed))
        {
            outbox?.RecordHandoffState("artifact-replay");
            _log($"artifact transfer remains partial task={taskKey} attempt={lease.AttemptId}");
            if (requireTransferAcknowledgement)
                throw new IOException("Container artifact upload is awaiting fenced acknowledgement.");
        }
        else if (outbox?.Snapshot.FinalHandoffState == "artifact-replay")
        {
            outbox.RecordHandoffState("transferring");
        }
        _log($"artifact-transfer task={taskKey} artifacts={(issues.Count == 0 ? "complete" : "partial")} uploaded={transfer.Uploaded} alreadyStored={transfer.AlreadyStored} notTransferred={issues.Count}");
    }

    internal static List<(string FullPath, string RelativePath, long SizeBytes)> ObserveResultFiles(
        string resultsDirectory)
        => !Directory.Exists(resultsDirectory)
            ? []
            : Directory.EnumerateFiles(resultsDirectory, "*", SearchOption.AllDirectories)
                .Select(path =>
                {
                    var info = new FileInfo(path);
                    return (path, Path.GetRelativePath(resultsDirectory, path).Replace('\\', '/'), info.Length);
                })
                .ToList();

    internal static string AttemptEvidenceDir(string workDir, string taskKey, string attemptId)
        => Path.Combine(workDir, "evidence", GitWorkspace.SafeSegment(taskKey),
            GitWorkspace.SafeSegment(attemptId), "results");

    internal static void CopyResultEvidence(string resultsDirectory, string evidenceDirectory)
    {
        if (Directory.Exists(evidenceDirectory)) return;
        var staging = evidenceDirectory + ".tmp-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var file in ObserveResultFiles(resultsDirectory))
            {
                var target = Path.Combine(staging,
                    file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file.FullPath, target);
            }
            Directory.Move(staging, evidenceDirectory);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    internal static void UpdateDeliverablesArtifactPolicy(
        string resultsDirectory,
        IReadOnlyList<ArtifactTransferIssue> issues,
        ArtifactTransferLimitsResponse limits)
    {
        Directory.CreateDirectory(resultsDirectory);
        var path = Path.Combine(resultsDirectory, "deliverables.md");
        var existing = File.Exists(path) ? File.ReadAllText(path) : "# Deliverables\n";
        const string start = "<!-- artifact-transfer-policy:start -->";
        const string end = "<!-- artifact-transfer-policy:end -->";
        var section = new StringBuilder()
            .AppendLine(start)
            .AppendLine()
            .AppendLine("## Artifact transfer")
            .AppendLine()
            .AppendLine("- Status: `partial`")
            .AppendLine($"- Per-file budget: {ArtifactTransferPolicy.FormatMb(limits.TransferFileLimitBytes)} MB")
            .AppendLine($"- Total budget: {ArtifactTransferPolicy.FormatMb(limits.MaxTotalBytes)} MB")
            .AppendLine("- Not transferred:");
        foreach (var issue in issues)
        {
            var relative = issue.Path.StartsWith("results/", StringComparison.Ordinal)
                ? issue.Path["results/".Length..]
                : issue.Path;
            var evidencePath = Path.Combine(resultsDirectory,
                relative.Replace('/', Path.DirectorySeparatorChar));
            var sha = "unavailable";
            if (File.Exists(evidencePath))
            {
                using var stream = File.OpenRead(evidencePath);
                sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            section.AppendLine($"  - `{issue.Path}` ({issue.SizeBytes} bytes, sha256 `{sha}`): {issue.Reason}.");
        }
        section.AppendLine().AppendLine(end);
        var pattern = Regex.Escape(start) + ".*?" + Regex.Escape(end);
        var updated = Regex.IsMatch(existing, pattern, RegexOptions.Singleline)
            ? Regex.Replace(existing, pattern, section.ToString().TrimEnd(), RegexOptions.Singleline)
            : existing.TrimEnd() + Environment.NewLine + Environment.NewLine + section;
        File.WriteAllText(path, updated.TrimEnd() + Environment.NewLine);
    }

    internal static string ArtifactFact(ArtifactTransferIssue issue)
        => $"result artifact {Path.GetFileName(issue.Path)} "
           + $"{ArtifactTransferPolicy.FormatMb(issue.SizeBytes)} MB {issue.Reason}; not transferred";

    internal static void ValidateArtifactAcknowledgement(
        string taskKey,
        IReadOnlyList<RunnerArtifactUpload> uploads,
        ArtifactIngestResponse? response)
    {
        if (response is null)
            throw new InvalidDataException($"Task Server returned no artifact acknowledgement for '{taskKey}'.");

        var expected = uploads
            .Select(upload => upload.Path.Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        // A server that omits the list entirely acknowledged nothing, which is a
        // mismatch for any non-empty upload rather than a NullReferenceException
        // inside the validation that exists to report exactly that.
        var acknowledged = (response.Files ?? [])
            .Select(path => path.Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
        if (response.Uploaded != expected.Count
            || !expected.SequenceEqual(acknowledged, StringComparer.Ordinal))
        {
            throw new InvalidDataException(
                $"Task Server acknowledged {response.Uploaded}/{expected.Count} artifact(s) for '{taskKey}'.");
        }
    }

    private async Task<WorktreeTeardownResult> SecureForHandoffWithRetryAsync(
        string taskKey,
        GitWorkspace workspace,
        RunOutcome outcome,
        DurableRunOutbox outbox,
        CancellationToken shutdown)
    {
        for (var attempt = 1; ; attempt++)
        {
            shutdown.ThrowIfCancellationRequested();
            try
            {
                outbox.RecordHandoffState("transferring");
                await ReportOutboxSafeAsync(outbox, shutdown);
                return await workspace.SecureForHandoffAsync(
                    outcome.Kind.ToString(),
                    outbox.Authority.RunId,
                    shutdown);
            }
            catch (WorktreeSalvageException ex) when (ex.PushProtection is not null || ex.PushRetryExhausted)
            {
                throw;
            }
            catch (WorktreeSalvageException ex) when (!shutdown.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(60, Math.Max(2, attempt * 5)));
                outbox.Enqueue(
                    "transfer-recovery",
                    JsonSerializer.Serialize(
                        new
                        {
                            taskKey,
                            attempt,
                            delaySeconds = delay.TotalSeconds,
                            worktree = ex.WorktreePath,
                            ex.Branch,
                            ex.LocalCommitSha,
                            ex.RemoteCommitSha,
                            recoveryAction = "retry-transfer-without-coding",
                            error = ex.InnerException?.Message ?? ex.Message,
                        },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                outbox.RecordHandoffState("transfer-recovery");
                await ReportOutboxSafeAsync(outbox, CancellationToken.None);
                _log($"result transfer failed; coding result retained, transfer-only retry {attempt} in {delay.TotalSeconds:0}s: {ex.InnerException?.Message ?? ex.Message}");
                await Task.Delay(delay, shutdown);
            }
        }
    }

    private async Task ReplayBeforeAsync(
        DurableRunOutbox outbox,
        long exclusiveSequence,
        CancellationToken ct)
    {
        foreach (var item in outbox.Pending.Where(item => item.Sequence < exclusiveSequence))
        {
            await _client.SendOutboxItemAsync(outbox.Authority, item, ct);
            outbox.Acknowledge(item.Sequence);
        }
    }

    /// <summary>
    /// AGT-3318: the fenced producer publishes the diff object against the
    /// merge base, path history and blame of the delivered result while the
    /// worktree still holds both commits. The handoff is already acknowledged;
    /// this step is bounded and never fails the run.
    /// </summary>
    private async Task PublishSourceFactsSafeAsync(
        GitWorkspace workspace,
        string repositoryId,
        ImmutableResultEnvelope envelope,
        WorktreeTeardownResult teardown,
        CancellationToken ct)
    {
        if (!_options.SourceFactsProducerEnabled) return;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(SourceFactsHandoffBudget);
        try
        {
            AgentRunner.SourceFacts.SourceFactsDemandSweep.WriteMarker(workspace.ProjectCachePath, repositoryId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log($"source-facts repository marker not written: {exception.Message}");
        }
        var repositoryPath = Directory.Exists(workspace.RepoPath) ? workspace.RepoPath : workspace.SharedRepoPath;
        var producer = new AgentRunner.SourceFacts.SourceFactsProducer(
            _client, $"{_options.RunnerId}:{_client.RunnerInstanceId}", _log);
        await producer.PublishHandoffAsync(
            repositoryId,
            repositoryPath,
            envelope.ResultSha,
            envelope.BaseSha,
            workspace.IntegrationBranchRef,
            teardown.ImmutableResultRef,
            bounded.Token);
    }

    private static readonly TimeSpan SourceFactsHandoffBudget = TimeSpan.FromSeconds(90);

    private async Task ReportOutboxSafeAsync(
        DurableRunOutbox outbox,
        CancellationToken ct)
    {
        try
        {
            await _client.ReportOutboxAsync(
                _options.RunnerId,
                _client.RunnerInstanceId,
                outbox,
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log($"outbox observability report deferred: {ex.Message}");
        }
    }

    internal static DurableArtifactManifest BuildArtifactManifest(
        IReadOnlyList<ArtifactManifestEntry> entries)
    {
        var ordered = entries.OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray();
        var json = JsonSerializer.Serialize(
            ordered,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))
            .ToLowerInvariant();
        return new DurableArtifactManifest(digest, json);
    }

    internal static async Task<List<ArtifactManifestEntry>> BuildWithheldManifestEntriesAsync(
        string resultsDirectory,
        IReadOnlyList<ArtifactTransferIssue> skipped,
        CancellationToken ct)
    {
        var entries = new List<ArtifactManifestEntry>(skipped.Count);
        foreach (var issue in skipped)
        {
            var relative = issue.Path.StartsWith("results/", StringComparison.Ordinal)
                ? issue.Path["results/".Length..]
                : issue.Path;
            var fullPath = Path.Combine(resultsDirectory,
                relative.Replace('/', Path.DirectorySeparatorChar));
            await using var stream = File.OpenRead(fullPath);
            var sha = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            entries.Add(new ArtifactManifestEntry(
                issue.Path, sha, stream.Length, "withheld", issue.Reason));
        }
        return entries;
    }

    private async Task CompleteAsync(
        string taskKey,
        RunLeaseInfoDto lease,
        RunOutcome outcome,
        ExecutionOutcomeDecision outcomeDecision,
        WorktreeTeardownResult teardown,
        string? repository,
        string? baseSha,
        string integrationBranch,
        string? artifactManifestDigest,
        IReadOnlyList<string> outputLines,
        CancellationToken ct,
        IReadOnlyList<string>? gateItems = null,
        SessionContinuationLedgerEntry? sessionContinuation = null)
    {
        var request = BuildCompletionRequest(
            _options, taskKey, lease, outcome, outcomeDecision, teardown, repository, baseSha,
            integrationBranch, artifactManifestDigest, outputLines, gateItems,
            sessionContinuation);
        LogRecordedCompletion(request, await _client.CompleteRunAsync(request, ct));
    }

    private void LogRecordedCompletion(RemoteRunCompletionRequest request, RemoteRunCompletionResponse? response)
        => _log($"remote-runner-completion recorded: outcome {response?.Outcome}, state {response?.TargetState}, result-envelope {(request.ImmutableResultRef is null ? "absent" : "attached")}");

    /// <summary>
    /// The fenced completion exactly as the runner sends it. Shared with the
    /// legacy-plane completion contract test (AGT-2985), which must post the
    /// production shape rather than a hand-built one.
    /// </summary>
    internal static RemoteRunCompletionRequest BuildCompletionRequest(
        RunnerOptions options,
        string taskKey,
        RunLeaseInfoDto lease,
        RunOutcome outcome,
        ExecutionOutcomeDecision outcomeDecision,
        WorktreeTeardownResult teardown,
        string? repository,
        string? baseSha,
        string integrationBranch,
        string? artifactManifestDigest,
        IReadOnlyList<string> outputLines,
        IReadOnlyList<string>? gateItems = null,
        SessionContinuationLedgerEntry? sessionContinuation = null)
    {
        var (envelopeBaseSha, envelopeResultRef, envelopeManifestDigest) =
            BuildEnvelopeCompletionFields(teardown, baseSha, artifactManifestDigest);
        return new RemoteRunCompletionRequest(
            taskKey, lease.LeaseId, lease.FencingToken, options.RunnerId,
            outcome.Kind.ToString(), teardown.ResultRefFailure is null
                ? outcome.Reason
                : $"{outcome.Reason} [runner-result-ref-push-failed: {teardown.ResultRefFailure}]",
            options.RunnerName,
            SalvageBranch: teardown.Branch,
            SalvageCommitSha: teardown.CommitSha,
            SalvageBranchUrl: teardown.BranchUrl,
            ResultSha: teardown.ResultSha,
            AttemptChainId: lease.LeaseId,
            Repository: repository,
            SalvageResolution: teardown.Reconciliation?.Kind,
            SalvageLocalCommitSha: teardown.Reconciliation?.LocalCommitSha,
            SalvageRecoveryBranch: teardown.Reconciliation?.RecoveryBranch,
            SalvageRecoveryCommitSha: teardown.Reconciliation?.RecoveryCommitSha,
            SalvageRecoveryBranchUrl: null,
            SalvageAuthoritativeBaseBranch: teardown.Reconciliation?.AuthoritativeBaseBranch,
            SalvageAuthoritativeBaseSha: teardown.Reconciliation?.AuthoritativeBaseSha,
            AttemptId: lease.AttemptId,
            AuthorityEpoch: lease.AuthorityEpoch,
            IdempotencyKey: $"completion:{lease.AttemptId}:{outcome.Kind}:{teardown.ResultSha ?? "none"}",
            OutcomeDecision: outcomeDecision,
            BaseSha: envelopeBaseSha,
            ImmutableResultRef: envelopeResultRef,
            ArtifactManifestDigest: envelopeManifestDigest,
            IntegrationBranch: integrationBranch,
            NeedsInputMessage: outcome.NeedsInputMessage,
            GateItems: gateItems,
            SessionContinuation: sessionContinuation);
    }

    private async Task CompleteOrReconcileAsync(
        string taskKey,
        RunLeaseInfoDto lease,
        RunOutcome outcome,
        ExecutionOutcomeDecision outcomeDecision,
        WorktreeTeardownResult teardown,
        string? repository,
        string? baseSha,
        string integrationBranch,
        string? artifactManifestDigest,
        IReadOnlyList<string> outputLines,
        CancellationToken ct,
        SessionContinuationLedgerEntry? sessionContinuation,
        PersistedRunnerSlot slot)
    {
        // AGT-2820: a run that delivered without a terminal sentinel used to be
        // reconciled into 5-human-review as "Completed out-of-band", where the
        // acceptance guard refused it for not being in the integration branch -
        // so the delivery was neither reviewed nor integrated. It is an
        // incident, and its delivery is unreviewed, so it is reported as a
        // delivery bound for the review lane with the incident named on the card.
        var incident = MissingSentinelIncidentFor(
            outcome, outcomeDecision, teardown, baseSha, _options.Hostname);
        if (incident is not null)
        {
            _log(
                $"remote-runner-missing-terminal-sentinel task={taskKey} " +
                $"cause=\"{incident.Cause}\" ref={teardown.DeliveryProof!.Ref} " +
                $"sha={teardown.DeliveryProof.CommitSha}; routing to review as an incident");
        }

        var reported = incident is null ? outcome : outcome with
        {
            Kind = RunOutcomeKind.Done,
            Reason = incident.Reason,
        };
        var request = BuildCompletionRequest(
            _options, taskKey, lease, reported, outcomeDecision, teardown, repository, baseSha,
            integrationBranch, artifactManifestDigest, outputLines,
            incident is null ? null : [incident.GateItem], sessionContinuation);
        var latest = _state.LoadAll().First(candidate => candidate.AttemptId == slot.AttemptId);
        var staged = _state.Save(latest with { PendingCompletion = request });
        await SendLegacyCompletionAsync(staged, ct);
    }

    /// <summary>
    /// AGT-2820: the durable plane's completion payload, incident included.
    /// <para>
    /// The durable plane hands its completion to the Task Server through the
    /// outbox and never passes through <c>CompleteOrReconcileAsync</c>, so it
    /// needs its own call into the same pure incident policy. Until this
    /// existed, a run that delivered without a terminal sentinel reached the
    /// durable plane as a bare <c>ProtocolInconclusive</c> with the agent's own
    /// last words as the reason, and nothing on the card said the delivery was
    /// unreviewed - the exact failure this card was opened for, on the plane
    /// the fleet actually runs.
    /// </para>
    /// <para>
    /// The outcome itself is not rewritten here. The durable plane reports the
    /// typed <see cref="ExecutionOutcomeDecision"/>, which the Task Server
    /// re-validates against <c>CompleteRunRequest.Outcome</c> and which already
    /// routes an inconclusive run to the review lane. What was missing was the
    /// incident: the named cause, and a line on the card that refuses to read
    /// as an acceptance.
    /// </para>
    /// </summary>
    internal static DurableCompletionPayload BuildDurableCompletion(
        RunOutcome outcome,
        ExecutionOutcomeDecision outcomeDecision,
        WorktreeTeardownResult teardown,
        string? baseSha,
        string? envelopeDigest,
        string host,
        SessionContinuationLedgerEntry? sessionContinuation = null)
    {
        var incident = MissingSentinelIncidentFor(
            outcome, outcomeDecision, teardown, baseSha, host);
        return new DurableCompletionPayload(
            outcomeDecision.Outcome.ToString(),
            incident?.Reason ?? outcome.Reason,
            envelopeDigest,
            outcomeDecision,
            outcome.NeedsInputMessage,
            teardown.Branch,
            teardown.CommitSha,
            incident is null ? null : [incident.GateItem],
            sessionContinuation);
    }

    /// <summary>
    /// The incident this run is, or null when it is an ordinary completion. The
    /// admission conditions are the ones the retired out-of-band reconciliation
    /// used: an inconclusive protocol outcome whose delivery was nonetheless
    /// secured and proven against the registered project repository.
    /// </summary>
    internal static MissingSentinelIncident? MissingSentinelIncidentFor(
        RunOutcome outcome,
        ExecutionOutcomeDecision outcomeDecision,
        WorktreeTeardownResult teardown,
        string? baseSha,
        string host)
    {
        var proof = teardown.DeliveryProof;
        var verified = outcome.Kind == RunOutcomeKind.Unknown
                       && teardown.SecuredWork
                       && proof is not null
                       && IsCommitSha(baseSha)
                       && !string.IsNullOrWhiteSpace(teardown.ResultSha)
                       && !string.Equals(baseSha, teardown.ResultSha, StringComparison.OrdinalIgnoreCase)
                       && string.Equals(
                           proof.CommitSha,
                           teardown.ResultSha,
                           StringComparison.OrdinalIgnoreCase);
        return MissingSentinelIncidentPolicy.Evaluate(
            outcomeDecision.Outcome,
            outcomeDecision.RawFacts,
            verified,
            proof?.Ref,
            proof?.CommitSha,
            host);
    }

    /// <summary>
    /// The server materialises a result envelope only from a complete trio
    /// (BaseSha + ImmutableResultRef + ArtifactManifestDigest) and rejects
    /// fields that fail ResultEnvelopeDigest.Validate. A partial or malformed
    /// set must therefore be omitted as a unit. The compatibility completion
    /// boundary then records delivery-failed and requeues once rather than
    /// accepting a review subject that cannot be materialized.
    /// </summary>
    internal static (string? BaseSha, string? ImmutableResultRef, string? ArtifactManifestDigest)
        BuildEnvelopeCompletionFields(
            WorktreeTeardownResult teardown,
            string? baseSha,
            string? artifactManifestDigest)
        => IsCommitSha(baseSha)
           && IsCommitSha(teardown.ResultSha)
           && !string.IsNullOrWhiteSpace(teardown.ImmutableResultRef)
           && IsManifestDigest(artifactManifestDigest)
            ? (baseSha, teardown.ImmutableResultRef, artifactManifestDigest)
            : (null, null, null);

    private static bool IsCommitSha(string? value) =>
        value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);

    private static bool IsManifestDigest(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private async Task RecordResultPushAsync(
        RunLeaseInfoDto lease, DurableRunOutbox? outbox, ResultPushReceipt receipt)
    {
        if (outbox is not null)
        {
            await outbox.RecordResultPushAsync(receipt);
            return;
        }

        if (!_client.UsesDurableTaskServer)
            await _resultPushOutbox.RecordAsync(lease, receipt);
    }

    private async Task<bool> ReportUnsecuredWorktreeAsync(
        string taskKey,
        RunLeaseInfoDto lease,
        WorktreeSalvageException ex,
        DurableRunOutbox? outbox = null,
        ExecutionOutcomeDecision? executionDecision = null)
    {
        // Keep the worker deadline evidence even if Git could not secure the worktree.
        var timeoutDecision = !ex.PushRetryExhausted && executionDecision?.RawFacts.TimedOut == true
            ? executionDecision : null;
        if (!ex.PushRetryExhausted && RunnerDiskWriteFailure.IsDiskFull(ex))
        {
            var reason = $"Infrastructure disk full on {_options.Hostname}; worktree retained at {ex.WorktreePath}.";
            _log($"worktree-salvage-infrastructure-disk-full task={taskKey} {reason}");
            try
            {
                await _client.CompleteRunAsync(new RemoteRunCompletionRequest(
                    taskKey, lease.LeaseId, lease.FencingToken, _options.RunnerId,
                    RunOutcomeKind.EnvironmentFailure.ToString(), reason, _options.RunnerName,
                    AttemptId: lease.AttemptId, AuthorityEpoch: lease.AuthorityEpoch,
                    IdempotencyKey: $"completion:{lease.AttemptId}:host-disk-full",
                    OutcomeDecision: timeoutDecision), CancellationToken.None);
            }
            catch (Exception reportError)
            {
                _log($"worktree-salvage-infrastructure-report-deferred task={taskKey} error={reportError.Message}");
            }
            return true;
        }
        var failure = ex.InnerException?.Message.Replace('\r', ' ').Replace('\n', ' ').Trim()
                      ?? ex.Message;
        var workflowScopeMissing = GitPushProbe.IsWorkflowScopeFailure(failure);
        _log($"worktree-salvage-escalated task={taskKey} host={_options.Hostname} path={ex.WorktreePath} branch={ex.Branch} localSha={ex.LocalCommitSha ?? "unknown"} remoteSha={ex.RemoteCommitSha ?? "unknown"}");
        if (workflowScopeMissing)
        {
            try
            {
                await _client.ReportGitCapabilityAsync(
                    _client.ClientId,
                    new RunnerGitCapabilityRequest(
                        GitPushProbe.ReadyNoWorkflowScope,
                        GitPushProbe.WorkflowScopeFix(failure),
                        DateTime.UtcNow),
                    CancellationToken.None);
            }
            catch (Exception capabilityEx)
            {
                _log(
                    $"runner-git-workflow-capability-report-failed task={taskKey} " +
                    $"error={capabilityEx.Message}");
            }
        }
        try
        {
            if (outbox is not null)
            {
                await _client.CompleteHostPostProcessingAsync(taskKey, evidenceHash: null, CancellationToken.None);
                var completion = outbox.Enqueue("completion", JsonSerializer.Serialize(
                    BuildUnsecuredWorktreeCompletion(_options.Hostname, ex, timeoutDecision),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                await ReplayBeforeAsync(outbox, completion.Sequence, CancellationToken.None);
                await _client.SendOutboxItemAsync(outbox.Authority, completion, CancellationToken.None);
                outbox.Acknowledge(completion.Sequence);
                outbox.RecordHandoffState("completed");
                await ReportOutboxSafeAsync(outbox, CancellationToken.None);
                return true;
            }
            await _client.CompleteRunAsync(new RemoteRunCompletionRequest(
                taskKey,
                lease.LeaseId,
                lease.FencingToken,
                _options.RunnerId,
                RunOutcomeKind.Blocked.ToString(),
                BuildUnsecuredWorktreeReason(ex),
                _options.RunnerName,
                AttemptId: lease.AttemptId,
                AuthorityEpoch: lease.AuthorityEpoch,
                IdempotencyKey: $"completion:{lease.AttemptId}:worktree-blocked",
                GateItems: [BuildUnsecuredWorktreeGate(_options.Hostname, ex)],
                OutcomeDecision: timeoutDecision), CancellationToken.None);
            return true;
        }
        catch (Exception reportEx)
        {
            _log($"worktree-salvage-escalation-failed task={taskKey} path={ex.WorktreePath} error={reportEx.Message}");
            return false;
        }
    }

    internal static DurableCompletionPayload BuildUnsecuredWorktreeCompletion(
        string hostname, WorktreeSalvageException ex, ExecutionOutcomeDecision? timeoutDecision = null)
    {
        const string omitted = " [See runner log for full details.]";
        var gate = BuildUnsecuredWorktreeGate(hostname, ex);
        var boundedGate = SentinelScanner.TruncateUtf8(gate, 4096 - omitted.Length);
        if (boundedGate.Length < gate.Length) boundedGate += omitted;
        return new DurableCompletionPayload(
            RunOutcomeKind.Blocked.ToString(),
            BuildUnsecuredWorktreeReason(ex),
            null,
            OutcomeDecision: timeoutDecision,
            NeedsInputMessage: ex.PushRetryExhausted ? boundedGate : null,
            GateItems: [boundedGate]);
    }

    internal static string BuildUnsecuredWorktreeGate(
        string hostname,
        WorktreeSalvageException ex)
    {
        var refs = $"canonical refs/heads/{ex.Branch} at {ex.RemoteCommitSha ?? "unknown"}; " +
                   $"retained local HEAD {ex.LocalCommitSha ?? "unknown"}";
        var failure = ex.InnerException?.Message.Replace('\r', ' ').Replace('\n', ' ').Trim()
                      ?? ex.Message;
        if (ex.PushProtection is { } cause)
        {
            var location = $"{cause.Path}:{cause.Line}";
            var commit = cause.Commit ?? ex.LocalCommitSha ?? "uncommitted staged diff";
            var inspect = cause.Commit is null
                ? $"git diff --cached -- '{cause.Path}'"
                : $"git show {cause.Commit} -- '{cause.Path}'";
            var rewrite = cause.Commit is null
                ? $"replace the literal with a runtime-built fixture, then git add -- '{cause.Path}'"
                : "replace the literal with a runtime-built fixture, then rewrite the unpushed commit(s) " +
                  "with git commit --amend or git rebase -i before continuing";
            var recipe = $"On {hostname}: cd '{ex.WorktreePath}' && git status --short && {inspect}; " +
                         $"at {location}, {rewrite}. Continue the card after checking the unpushed history.";
            return $"worktree-blocked: {cause.Summary}; host={hostname}; worktree={ex.WorktreePath}; " +
                   $"branch={ex.Branch}; commit={commit}; path={location}; {refs}. Recovery recipe: {recipe}";
        }
        var remediation = GitPushProbe.IsWorkflowScopeFailure(failure)
            ? GitPushProbe.WorkflowScopeFix()
            : "Restore origin push access, then requeue. The card's next round on this host continues " +
              "from the retained worktree; a round on another host needs the retained HEAD published to a new ref first.";
        return $"worktree-blocked: host={hostname}; worktree={ex.WorktreePath}; branch={ex.Branch}; " +
               $"{refs}; failure={failure}. No ref was overwritten. Recovery recipe: {remediation}";
    }

    internal static string BuildUnsecuredWorktreeReason(WorktreeSalvageException ex)
        => ex.PushProtection?.Summary
           ?? $"Remote runner retained unsecured worktree at {ex.WorktreePath}; intended branch {ex.Branch}. " +
              $"Push failure: {OneLine(ex.InnerException?.Message ?? ex.Message)}";

    private async Task<bool> ReleaseAsync(
        RunLeaseInfoDto lease,
        CancellationToken ct,
        string outcome = "runner-process-missing",
        LostWorkerHandoff? handoff = null,
        string? detail = null)
    {
        try
        {
            var resp = await _client.ReleaseLeaseAsync(new RunLeaseReleaseRequest(
                lease.TaskKey, lease.LeaseId, lease.FencingToken, _options.RunnerId,
                lease.AttemptId, lease.AuthorityEpoch,
                $"release:{lease.AttemptId}:{lease.LeaseId}",
                outcome,
                handoff?.SalvageBranch,
                handoff?.SalvageCommitSha,
                detail ?? handoff?.Detail,
                handoff?.ChangedFiles), ct);
            _log($"lease released: {resp.Outcome}");
            return IsSettledRelease(resp.Outcome);
        }
        catch (TaskServerException ex) when (IsSettledReleaseRefusal(ex))
        {
            _log($"lease release settled: the Task Server no longer holds this lease for the runner ({ex.ErrorCode}): {ex.Message}");
            return true;
        }
        catch (Exception ex)
        {
            _log($"lease release failed (server TTL will reclaim it): {ex.Message}");
            return false;
        }
    }

    private async Task<bool> ReleaseWithRetryAsync(
        RunLeaseInfoDto lease,
        string outcome,
        LostWorkerHandoff? handoff = null,
        string? detail = null,
        CancellationToken ct = default)
    {
        const int maximumAttempts = 3;
        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestDeadline.CancelAfter(TimeSpan.FromSeconds(_options.ServerRequestTimeoutSeconds));
            if (await ReleaseAsync(lease, requestDeadline.Token, outcome, handoff, detail))
                return true;
            ct.ThrowIfCancellationRequested();
            if (attempt == maximumAttempts)
                break;

            var delay = TaskServerConnectivityMonitor.RetryDelay(
                _options.PollSeconds,
                attempt);
            _log(
                $"lease release retry scheduled task={lease.TaskKey} " +
                $"attempt={attempt + 1}/{maximumAttempts} retrySeconds={delay.TotalSeconds:0}");
            await Task.Delay(delay, ct);
        }

        return false;
    }

    private string ResultsDir(string taskKey)
        => Path.Combine(_options.WorkDir, "tasks", GitWorkspace.SafeSegment(taskKey), "results");

    private static readonly Regex CredentialedHttpUrl = new(
        @"(?<scheme>https?://)[^/@\s]+(?::[^/@\s]+)?@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// One short, credential-free line naming why the Task Server could not be
    /// reached. It is what the journal, the persisted slot, and the operator
    /// feed all quote, so it must stay one line.
    /// </summary>
    internal static string DescribeTransportFault(Exception exception)
    {
        var status = exception is TaskServerException server ? $"HTTP {server.StatusCode}: " : string.Empty;
        var inner = exception.InnerException?.Message;
        var message = string.IsNullOrWhiteSpace(inner) ? exception.Message : $"{exception.Message} ({inner})";
        var sanitized = CredentialedHttpUrl
            .Replace(message, "${scheme}***@")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        var line = CredentialRedactor.Redact($"{status}{sanitized}");
        return line.Length <= 300 ? line : line[..300];
    }

    /// <summary>
    /// The operator-facing cause. It leads with the first error of the attempts and
    /// adds the last one. A repository preparation failure keeps its prefix in
    /// front, because the claim authorities recognize it there.
    /// </summary>
    internal static string PreparationFailureDetail(Exception exception)
    {
        var last = exception is RemoteEnvironmentPreparationException ? exception.InnerException ?? exception : exception;
        var first = (exception as RemoteEnvironmentPreparationException)?.FirstCause ?? last;
        var repositoryFailure = CodingPreparationFailure.IsPreparationFailure(last.Message);
        var lead = repositoryFailure ? last.Message : DescribePreparationFailure(first);
        if (first.Message == last.Message) return lead;
        return repositoryFailure
            ? $"{lead}; first cause: {DescribePreparationFailure(first)}"
            : $"{lead}; last error: {DescribePreparationFailure(last)}";
    }

    private static string DescribePreparationFailure(Exception exception)
        => DescribePreparationFailure(exception.Message);

    private static string DescribePreparationFailure(string diagnostic)
    {
        var message = CredentialedHttpUrl
            .Replace(diagnostic, "${scheme}***@")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (message.StartsWith("git clone ", StringComparison.OrdinalIgnoreCase))
            return $"clone failed: {message}";
        if (message.StartsWith("git fetch ", StringComparison.OrdinalIgnoreCase))
            return $"fetch failed: {message}";
        return $"environment preparation failed: {message}";
    }

    private sealed class RemoteClaimPreparationException : Exception
    {
        public RemoteClaimPreparationException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private static void RefuseIncompatibleProjectDefinition(IReadOnlyList<ProjectDefinitionIssue> issues)
    {
        if (issues.Any(ProjectDefinitionIssueText.IsCompatibilityIssue))
            throw new ProjectDefinitionIncompatibleException(ProjectDefinitionIssueText.RefusalReason(issues));
    }

    private sealed class ProjectDefinitionIncompatibleException(string reason) : Exception(reason);

    /// <summary>A refusal of the card checkout's own definition that is not a platform compatibility issue.</summary>
    internal static bool IsCardDefinitionRefusal(ProjectPreparationResult result)
        => result is { Configured: true, Succeeded: false, FailureKind: PreparationFailureKind.Definition }
           && !result.DefinitionIssues.Any(ProjectDefinitionIssueText.IsCompatibilityIssue);

    /// <summary>
    /// AGT-4822: release detail of a <c>card-definition-invalid</c> refusal: the
    /// card's issue text and why the integration target could not stand in.
    /// </summary>
    internal static string CardDefinitionRefusalDetail(ProjectPreparationResult result, string? cardSha)
    {
        // The Task Server keeps 1000 characters of a release detail; both parts must fit.
        var card = (result.DefinitionIssues.Count > 0
            ? ProjectDefinitionIssueText.InvalidReason(result.DefinitionIssues, maxLength: 500)
            : result.FailureReason ?? ProjectDefinitionIssueText.InvalidPrefix).TrimEnd('.');
        var target = result.DefinitionFallback is { Applied: false } fallback
            ? $"The integration target {fallback.TargetRef} at {fallback.TargetSha} is invalid too: "
              + ProjectDefinitionIssueText.InvalidReason(fallback.TargetIssues, maxLength: 300)
            : "No integration target definition was available to stand in.";
        return $"Card branch{(string.IsNullOrWhiteSpace(cardSha) ? string.Empty : $" at {cardSha}")}: {card}. {target}";
    }

    private sealed class CardDefinitionInvalidException(string detail) : Exception(detail);

    internal static ExecutionOutcomeDecision WithDurableOutput(
        ExecutionOutcomeDecision decision,
        WorktreeTeardownResult teardown)
    {
        // ResultSha is the exact local result preserved by salvage. In a
        // divergence, CommitSha can name the canonical remote branch tip while
        // ResultSha names the separately published recovery result.
        var reference = teardown.ResultSha ?? teardown.CommitSha ?? teardown.Branch;
        var state = string.IsNullOrWhiteSpace(reference)
            ? decision.RawFacts.DurableOutputState
            : DurableOutputState.Acknowledged;
        return ExecutionOutcomeAdapter.WithUpdatedFacts(decision, decision.RawFacts with
        {
            DurableOutputState = state,
            DurableOutputReference = reference ?? decision.RawFacts.DurableOutputReference,
        });
    }

    /// <summary>
    /// Applies a completed run to the host-wide provider status without losing
    /// the termination facts already recorded by outcome classification. A
    /// provider-looking message from an operator stop, host shutdown, or
    /// signal-terminated process is run evidence, not provider-limit evidence.
    /// </summary>
    internal static ProviderAuthStatus RecordProviderProcessResult(
        ProviderAuthProbe providerAuth,
        string cliBinary,
        ProcessResult result,
        ExecutionRawFacts facts,
        string? evidenceId = null,
        bool stopDirectiveRecorded = false,
        bool daemonShutdownRecorded = false,
        string? credentialGeneration = null,
        DateTimeOffset? usageRetry = null)
        => providerAuth.RecordProcessResult(
            cliBinary,
            result,
            evidenceId,
            operatorStopped: facts.OperatorCancelled || stopDirectiveRecorded,
            signal: facts.Signal,
            hostShutdown: facts.HostShutdown || daemonShutdownRecorded,
            credentialGeneration: credentialGeneration, usageRetry: usageRetry);

    internal static string ProviderAuthenticationFailureReason(ProviderAccessEvidence evidence)
        => $"Unauthorized provider response: {ProviderAuthProbe.Excerpt(evidence.Detail)}";

    private static string? SameGenerationForCompletedWork(string cliBinary, DateTime? processStartedAtUtc)
    {
        if (processStartedAtUtc is null) return null;
        var current = ProviderAuthProbe.Shared.Current(cliBinary);
        if (current.CredentialGeneration is null) return null;
        var effective = ProviderCredentialMonitor.Inspect(cliBinary);
        return SameGenerationForCompletedWork(current, effective, processStartedAtUtc);
    }

    internal static string? SameGenerationForCompletedWork(
        ProviderAuthStatus current, ProviderCredentialFreshness effective, DateTime? processStartedAtUtc)
        => processStartedAtUtc is not null
            && effective.CredentialGeneration == current.CredentialGeneration
            && current.CredentialGeneration is not null
            && effective.EffectiveSource == current.EffectiveSource
            && effective.ModifiedAt is { } modified
            && modified.UtcDateTime <= processStartedAtUtc.Value
                ? current.CredentialGeneration : null;

    internal static ProcessResult ProcessResultFrom(DetachedJobResult result)
        => new(result.ExitCode, result.StdOut, result.StdErr, result.Signal) { RunnerFailureReason = result.RunnerFailureReason };

    internal static ExecutionRawFacts BuildProcessFacts(
        RunLeaseInfoDto lease,
        GitWorkspace workspace,
        ProcessResult result,
        string? ProviderTerminalEvent = null,
        string? FinalAssistantOutput = null,
        bool LaunchFailed = false,
        ExecutionSessionState SessionState = ExecutionSessionState.Unsupported,
        string? SessionId = null,
        int SameSessionResumeAttempts = 0,
        int ModelCapacityRetryAttempts = 0,
        string? EffectiveCliType = null,
        string? EffectiveModel = null,
        string? EffectiveThinkingLevel = null,
        IReadOnlyList<string>? ObservedModels = null,
        bool OomKilled = false)
        => Facts(
            lease,
            workspace,
            ProviderTerminalEvent,
            FinalAssistantOutput,
            result.StdOut,
            result.StdErr,
            result.ExitCode,
            result.Signal,
            LaunchFailed: LaunchFailed,
            OomKilled: OomKilled,
            SessionState: SessionState,
            SessionId: SessionId,
            SameSessionResumeAttempts: SameSessionResumeAttempts,
            ModelCapacityRetryAttempts: ModelCapacityRetryAttempts,
            EffectiveCliType: EffectiveCliType,
            EffectiveModel: EffectiveModel,
            EffectiveThinkingLevel: EffectiveThinkingLevel,
            ObservedModels: ObservedModels);

    private static ExecutionRawFacts Facts(
        RunLeaseInfoDto lease,
        GitWorkspace workspace,
        string? ProviderTerminalEvent = null,
        string? FinalAssistantOutput = null,
        string? StdOut = null,
        string? StdErr = null,
        int? ExitCode = null,
        int? Signal = null,
        bool LaunchFailed = false,
        bool TimedOut = false,
        bool OomKilled = false,
        bool OperatorCancelled = false,
        bool HostShutdown = false,
        bool LeaseLost = false,
        ExecutionTransportState TransportState = ExecutionTransportState.Connected,
        ExecutionSessionState SessionState = ExecutionSessionState.Unsupported,
        string? SessionId = null,
        int SameSessionResumeAttempts = 0,
        int FreshSalvageAttempts = 0,
        string? EffectiveCliType = null,
        string? EffectiveModel = null,
        string? EffectiveThinkingLevel = null,
        IReadOnlyList<string>? ObservedModels = null,
        int ModelCapacityRetryAttempts = 0)
        => new(
            lease.AttemptId ?? lease.LeaseId,
            ExecutionAttemptKind.Coding,
            ProviderTerminalEvent,
            FinalAssistantOutput,
            StdOut,
            StdErr,
            ExitCode,
            Signal,
            LaunchFailed,
            TimedOut,
            OomKilled,
            OperatorCancelled,
            HostShutdown,
            LeaseLost,
            TransportState,
            SessionState,
            SessionId,
            DurableOutputState.LocalOnly,
            workspace.RepoPath,
            SameSessionResumeAttempts,
            FreshSalvageAttempts,
            ReviewSubject: null,
            EffectiveCliType,
            EffectiveModel,
            EffectiveThinkingLevel,
            ObservedModels,
            ModelCapacityRetryAttempts);

    internal static async Task<T> RetryEnvironmentPreparationAsync<T>(
        Func<CancellationToken, Task<T>> prepare,
        Action<string> log,
        CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(log);
        delay ??= Task.Delay;

        Exception? first = null;
        Exception? last = null;
        for (var attempt = 1; attempt <= MaxEnvironmentPreparationAttempts; attempt++)
        {
            try
            {
                return await prepare(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not WorktreeSalvageException
                and not ContinuationBaseUnavailableException)
            {
                first ??= ex;
                last = ex;
                log(
                    $"remote-environment-preparation-failed attempt={attempt}/{MaxEnvironmentPreparationAttempts} " +
                    $"error={OneLine(ex.Message)}");
                if (attempt < MaxEnvironmentPreparationAttempts)
                    await delay(TimeSpan.FromSeconds(attempt), ct);
            }
        }

        last ??= new InvalidOperationException("Environment preparation failed without an exception.");
        throw new RemoteEnvironmentPreparationException(MaxEnvironmentPreparationAttempts, first ?? last, last);
    }

    private static string OneLine(string value)
        => value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static async Task SafeAwait(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { /* expected on teardown */ }
        catch { /* background loops already logged their own failures */ }
    }
}

internal sealed class RemoteEnvironmentPreparationException : Exception
{
    public RemoteEnvironmentPreparationException(int attempts, Exception firstCause, Exception lastError)
        : base($"Remote environment preparation failed after {attempts} attempts. First cause: {firstCause.Message}" +
            (firstCause.Message == lastError.Message ? string.Empty : $" Last error: {lastError.Message}"), lastError)
    {
        Attempts = attempts;
        FirstCause = firstCause;
    }

    public int Attempts { get; }
    /// <summary>The error of the first attempt. Later attempts can fail on its consequences.</summary>
    public Exception FirstCause { get; }
}

internal sealed class RunnerResultsPreparationException : Exception
{
    public RunnerResultsPreparationException(string message, Exception innerException)
        : base(message, innerException) { }
}

internal sealed record RemoteExecutionResult(
    RunOutcome Outcome,
    IReadOnlyList<string> OutputLines,
    ExecutionOutcomeDecision Decision);
