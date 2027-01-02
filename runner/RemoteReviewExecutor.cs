using AgentRunner.Execution;
using AgentRunner.WorkContainers;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Executes one separately fenced ReviewAttempt. Workspace preparation remains
/// daemon-owned; the expensive review plan runs in a detached, durable worker
/// that a replacement daemon can positively identify and adopt.
/// </summary>
public sealed class RemoteReviewExecutor
{
    private readonly RunnerOptions _options;
    private readonly TaskServerClient _client;
    private readonly ReviewStateStore _state;
    private readonly Action<string> _log;
    private readonly TimeProvider _clock;
    private readonly object _slotGate = new();
    private readonly SemaphoreSlim _authorityOperationGate = new(1, 1);

    /// <summary>
    /// Live write authority for this slot. The heartbeat may re-fence it while
    /// the executor is saving phases, so nothing captures the lease by value.
    /// </summary>
    private ReviewAuthorityHandle _authority = null!;

    private PersistedReviewSlot _slot = null!;

    /// <summary>
    /// Set once this executor has deleted its own settled slot record. Guarded
    /// by <see cref="_slotGate"/> together with every persisting write.
    /// </summary>
    private bool _slotReaped;
    private long _renewSequence;
    private bool AuthorityLost
    {
        get { lock (_slotGate) return _slot.Phase == ReviewStateStore.AuthorityLostPhase; }
    }

    private bool ReportSubmissionStarted
    {
        get { lock (_slotGate) return _slot.ReportSubmissionAttempts > 0; }
    }

    /// <summary>
    /// Namespace the detached worker physically materialized under. A takeover
    /// mints a new fence, but the running workspace keeps its original name, so
    /// evidence must report the one that was used.
    /// </summary>
    private string _workspaceNamespace = string.Empty;

    internal Func<int, TimeSpan>? ReportRetryDelayOverride { get; set; }
    internal Func<int, TimeSpan>? AuthorityRetryDelayOverride { get; set; }
    internal Func<CancellationToken, Task>? BeforeReportSubmissionOverride { get; set; }

    /// <summary>
    /// Parks a renewal between the Task Server's answer and the durable write
    /// that answer causes. A busy host does the same thing for free when the
    /// continuation waits for a thread, and the persisted answer then lands
    /// wherever the executor has got to meanwhile. Tests only.
    /// </summary>
    internal Func<Task>? BeforeAuthorityPersistOverride { get; set; }

    public RemoteReviewExecutor(
        RunnerOptions options,
        TaskServerClient client,
        ReviewStateStore state,
        Action<string> log,
        TimeProvider? clock = null)
    {
        _options = options;
        _client = client;
        _state = state;
        _log = log;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<int> RunClaimedAsync(ReviewClaimResponse claim, CancellationToken shutdown)
    {
        ValidateClaim(claim);
        var workspace = new RemoteReviewWorkspace(
            _options, claim.Subject!, claim.Lease!, _log, sourceFacts: _client);
        var slot = _state.Create(claim, workspace.RepositoryPath);
        BindAuthority(slot);
        return await RunPersistedAsync(slot, workspace, shutdown, reattach: false);
    }

    /// <summary>
    /// AGT-3647: the Task Server handed back an attempt whose earlier lease
    /// expired while its worker was gone. The new fence names a new workspace,
    /// so the attempt runs again from scratch, still counted against the same
    /// relaunch budget.
    /// </summary>
    public async Task<int> RunReclaimedAsync(
        PersistedReviewSlot stale,
        ReviewClaimResponse claim,
        string reason,
        CancellationToken shutdown)
    {
        ValidateClaim(claim);
        _log(
            $"review worker relaunch attempt={stale.AttemptId} fence={claim.Lease!.Fence} " +
            $"relaunch={stale.WorkerRelaunches + 1}/{DurableReviewProcess.MaximumWorkerRelaunches} " +
            $"reclaimed=true: {reason}");
        if (!TryReleaseWorkerCgroups(stale, out _)) return 3;
        if (stale.Claim.Subject is not null && stale.Claim.Lease is not null)
            await new RemoteReviewWorkspace(_options, stale.Claim.Subject, stale.Claim.Lease, _log)
                .CleanupAsync(stale.AttemptId);
        DurableReviewProcess.ClearWorkerFiles(stale.WorkerDirectory);
        var workspace = new RemoteReviewWorkspace(
            _options, claim.Subject!, claim.Lease!, _log, sourceFacts: _client);
        var slot = _state.Create(claim, workspace.RepositoryPath);
        slot = _state.Save(slot with { WorkerRelaunches = stale.WorkerRelaunches + 1 });
        BindAuthority(slot);
        return await RunPersistedAsync(slot, workspace, shutdown, reattach: false);
    }

    public async Task<int> ReattachAsync(PersistedReviewSlot slot, CancellationToken shutdown)
    {
        ValidateClaim(slot.Claim);
        if (slot.Phase == ReviewStateStore.AuthorityLostPhase)
        {
            BindAuthority(slot);
            return await FinishLostAuthorityAsync();
        }
        // AGT-2863: an adopted worker is the previous generation's process, so
        // the build that grades this attempt can be older than the daemon that
        // reports it. Name both on the adoption line.
        slot = DurableReviewProcess.WithWorkerProvenance(slot);
        var provenance = DurableReviewProcess.Provenance(slot);
        if (slot.Phase == "report-accepted" && (slot.Claim.PhysicalGrant?.Limits is not null
            || WorkContainerResultSpool.For(slot) is { IsExported: true } or { IsMissing: true } or { IsAcknowledged: true }))
        {
            BindAuthority(slot);
            return await RetryAcceptedReviewCleanupAsync(slot, cancellationToken: shutdown);
        }
        _log(
            $"adopting persisted review attempt={slot.AttemptId} fence={slot.Claim.Lease!.Fence} " +
            $"pid={slot.ProcessId?.ToString() ?? "result-ready"} phase={slot.Phase} " +
            $"worker-release={provenance.WorkerReleaseId} " +
            $"daemon-release={provenance.DaemonReleaseId}");
        var workspace = new RemoteReviewWorkspace(
            _options,
            slot.Claim.Subject!,
            slot.Claim.Lease!,
            _log,
            sourceFacts: _client);
        BindAuthority(slot);
        return await RunPersistedAsync(slot, workspace, shutdown, reattach: true);
    }

    private void BindAuthority(PersistedReviewSlot slot)
    {
        // One executor drives exactly one review slot: its authority, sequence,
        // and workspace namespace are per-run state, not per-instance settings.
        if (_authority is not null)
            throw new InvalidOperationException(
                "This RemoteReviewExecutor already drives a review slot. Create one per slot.");
        _authority = new ReviewAuthorityHandle(slot.Claim);
        _workspaceNamespace = slot.Claim.Lease!.ResourceNamespace;
        lock (_slotGate) _slot = slot;
    }

    /// <summary>AGT-5038: the review attempt names its executor and capability before the worker starts.</summary>
    private async Task RecordExecutionChoiceAsync(ReviewLeaseDto lease, CancellationToken ct)
        => await new AttemptExecutionChoiceRecorder(_options.StateDir, _log).RecordBeforeLaunchAsync(
            AttemptExecutionRoles.Review, new AttemptExecutionKey(lease.AttemptId, lease.LeaseId, lease.Fence),
            chosenAt => AttemptExecutionChoices.ForDaemonWorker(AttemptContainmentCapability.Decide(_options), chosenAt),
            (choice, token) => _client.RecordReviewExecutionChoiceAsync(lease.AttemptId,
                new AttemptExecutionChoiceRequest(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, choice),
                token), ct);

    /// <summary>
    /// Persists a phase transition together with whatever write authority the
    /// heartbeat holds right now, so a takeover is never overwritten by a stale
    /// captured claim.
    /// </summary>
    private PersistedReviewSlot SaveSlot(PersistedReviewSlot slot)
    {
        lock (_slotGate)
        {
            if (_slot.Phase == ReviewStateStore.AuthorityLostPhase) return _slot;
            // Phase writers commonly hold a snapshot captured before a
            // heartbeat began authority recovery. PendingReClaim is an
            // in-flight mutation journal, so that stale snapshot must never
            // erase it. Only the explicit authority paths below may set or
            // clear the pending request.
            return Write(slot with
            {
                Claim = _authority.Claim,
                PendingReClaim = _slot.PendingReClaim,
            });
        }
    }

    /// <summary>Writes a re-fenced claim through without changing the phase.</summary>
    private void PersistAuthority(bool clearPendingReClaim = false)
    {
        lock (_slotGate)
        {
            Write(_slot with
            {
                Claim = _authority.Claim,
                PendingReClaim = clearPendingReClaim ? null : _slot.PendingReClaim,
            });
        }
    }

    private void PersistPendingReClaim(ReviewReClaimRequest request)
    {
        lock (_slotGate)
        {
            Write(_slot with
            {
                Claim = _authority.Claim,
                PendingReClaim = request,
            });
        }
    }

    /// <summary>
    /// The single durable write for this slot. Every writer holds
    /// <see cref="_slotGate"/>, so a reaped slot is a terminal state: the
    /// record stays gone and only this executor's in-memory view moves on.
    /// </summary>
    private PersistedReviewSlot Write(PersistedReviewSlot slot)
    {
        _slot = _slotReaped
            ? slot with { UpdatedAtUtc = DateTime.UtcNow }
            : _state.Save(slot);
        return _slot;
    }

    /// <summary>
    /// Reaps the settled slot record. Deleting it is the daemon's
    /// acknowledgement that this attempt is reported and cleaned up, so the
    /// deletion has to be final: the heartbeat runs until the executor returns
    /// and its renewal persists whatever authority it just obtained, which on a
    /// busy host can be scheduled after the delete. Marking the slot reaped
    /// under the write gate keeps that late save from resurrecting the record
    /// as an orphan the next daemon generation would adopt and re-report.
    /// </summary>
    private void ReapSlot(PersistedReviewSlot slot)
    {
        lock (_slotGate) _slotReaped = true;
        _state.Delete(slot);
    }

    private void ThrowIfAuthorityLost()
    {
        if (AuthorityLost) throw new OperationCanceledException("Review lease authority lost.");
    }

    private void MarkAuthorityLost()
    {
        lock (_slotGate)
        {
            if (_slotReaped) return;
            // Even when the disk rejects the write, this generation must
            // stop. A replacement with the older record verifies it again.
            _slot = _slot.WithLostAuthority();
            try { Write(_slot); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _log($"review authority loss could not be persisted attempt={_slot.AttemptId}: {exception.Message}");
            }
        }
    }

    private async Task<int> FinishLostAuthorityAsync()
    {
        var slot = _slot;
        if (slot.ProcessId is not null && slot.ProcessStartedAtUtc is not null)
            DurableReviewProcess.Attach(slot).Kill(_log);
        else if (DurableReviewProcess.TryRecoverIdentity(slot, out var recovered, out _))
            DurableReviewProcess.Attach(recovered).Kill(_log);
        if (!TryReleaseWorkerCgroups(slot, out _)) return 3;
        var workspace = new RemoteReviewWorkspace(_options, slot.Claim.Subject!, slot.Claim.Lease!, _log);
        return await FinalizeTerminalReportRejectionAsync(
            slot, workspace, ReviewReportSubmissionAction.TerminalRejected, exception: null);
    }

    /// <summary>
    /// Settles a persisted slot whose exact process generation cannot be proven.
    /// A caller may first replace <see cref="PersistedReviewSlot.Claim"/> with a
    /// freshly fenced claim for the same attempt when the original lease expired.
    /// </summary>
    public async Task<int> ReportNonAdoptableAsync(
        PersistedReviewSlot slot,
        string reason,
        CancellationToken shutdown)
    {
        ValidateClaim(slot.Claim);
        BindAuthority(slot);
        if (slot.Phase == "report-accepted" && (slot.Claim.PhysicalGrant?.Limits is not null
            || WorkContainerResultSpool.For(slot) is { IsExported: true } or { IsMissing: true } or { IsAcknowledged: true }))
            return await RetryAcceptedReviewCleanupAsync(slot, cancellationToken: shutdown);
        slot = SaveSlot(slot with
        {
            Phase = "adoption-failed",
            AdoptionFailure = reason,
        });
        var workspace = new RemoteReviewWorkspace(
            _options,
            slot.Claim.Subject!,
            slot.Claim.Lease!,
            _log);
        var summary = LostWorkSummary(slot, reason);
        _log(
            $"review adoption failed attempt={slot.AttemptId} fence={slot.Claim.Lease!.Fence}; " +
            $"settling visible restart loss: {summary}");
        return await FinalizeInfrastructureAsync(
            slot,
            workspace,
            "ExecutorRestarted",
            summary,
            // The HTTP mutation itself is never cancelled once sent. The daemon
            // token only interrupts a retry delay so replacement can adopt it.
            shutdown);
    }

    internal static ReviewSuiteSelectionDto? SuiteCoverage(ReviewSuiteSelectionDto? selection,
        IReadOnlyList<ReviewCommandEvidenceDto> commands)
        => selection is null ? null : selection with
        {
            AttemptedSuites = selection.SuiteSteps.Where(suite => commands.Any(command =>
                command.WorkspaceRole == "candidate" && command.StepId == suite.Value
                && (command.ExitCode is not null || command.Signal is not null)))
                .Select(suite => suite.Key).ToArray(),
        };

    private async Task<int> RunPersistedAsync(
        PersistedReviewSlot slot,
        RemoteReviewWorkspace workspace,
        CancellationToken shutdown,
        bool reattach)
    {
        var attempt = slot.Claim.Attempt!;
        var containerSpool = WorkContainerResultSpool.For(slot);
        if (containerSpool.OwnsAttempt)
            return await RunContainerAsync(slot, workspace, containerSpool, shutdown);
        var workerStarted = slot.ProcessId is not null || DurableReviewProcess.HasCompleted(slot);

        if (reattach)
        {
            try
            {
                if (!await VerifyAdoptedAuthorityAsync(attempt, shutdown) && !ReportSubmissionStarted)
                {
                    MarkAuthorityLost();
                    return await FinishLostAuthorityAsync();
                }
                slot = _slot;
            }
            catch (OperationCanceledException) when (
                shutdown.IsCancellationRequested && workerStarted)
            {
                await HandOffAsync(attempt);
                return 0;
            }
        }

        using var workStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var heartbeat = RenewLoopAsync(attempt.TaskId, workStop, heartbeatStop.Token);
        var exitCode = 3;
        try
        {
            exitCode = await RunDetachedWorkerAsync(slot, workspace, workStop.Token, reattach, workerStarted);
        }
        catch (OperationCanceledException) when (AuthorityLost) { }
        finally
        {
            heartbeatStop.Cancel();
            try { await heartbeat; }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                _log($"review heartbeat stopped with error: {exception.Message}");
            }
        }
        return AuthorityLost ? await FinishLostAuthorityAsync() : exitCode;
    }

    private async Task<int> RunDetachedWorkerAsync(
        PersistedReviewSlot slot,
        RemoteReviewWorkspace workspace,
        CancellationToken shutdown,
        bool reattach,
        bool workerStarted)
    {
        var attempt = slot.Claim.Attempt!;
        var subject = slot.Claim.Subject!;
        var lease = slot.Claim.Lease!;
        try
        {
            if (reattach && DurableReviewProcess.HasCompleted(slot))
            {
                var completedResult = DurableReviewProcess.Attach(slot).ReadResult();
                if (completedResult is not null)
                {
                    slot = SaveSlot(slot with { Phase = "finalizing" });
                    return await FinalizeResultAsync(
                        slot,
                        workspace,
                        completedResult,
                        shutdown);
                }
            }

            if (!reattach)
            {
                var settled = await PrepareOrSettleAsync();
                if (settled is not null) return settled.Value;
                settled = await LaunchOrSettleAsync();
                if (settled is not null) return settled.Value;
            }

            var attached = DurableReviewProcess.Attach(slot);
            await using var memoryThrottle = WorkerMemoryThrottleWatch.Start(
                () => WorkerMemorySubject.From(slot.WorkerDirectory, slot.ProcessId, slot.ProcessStartedAtUtc),
                slot.AttemptId, _options, _log,
                line => ReviewWorkerMemoryEvidence.Append(slot.WorkerDirectory, line, _clock.GetUtcNow()));
            while (true)
            {
                ThrowIfAuthorityLost();
                var result = attached.ReadResult();
                if (result is not null)
                {
                    await memoryThrottle.DisposeAsync();
                    slot = SaveSlot(slot with { Phase = "finalizing" });
                    return await FinalizeResultAsync(slot, workspace, result, shutdown);
                }
                if (!DurableReviewProcess.VerifyLive(slot, out var processProof))
                {
                    // The worker writes identity before executing the plan. Give
                    // the narrow Process.Start-to-identity window one bounded
                    // chance to close before declaring visible lost work.
                    if (string.Equals(slot.Phase, "launching", StringComparison.Ordinal))
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(250), shutdown);
                        if (DurableReviewProcess.TryRecoverIdentity(
                                slot,
                                out var recovered,
                                out processProof))
                        {
                            slot = SaveSlot(recovered with { Phase = "running" });
                            attached = DurableReviewProcess.Attach(slot);
                            continue;
                        }
                    }
                    // A worker that wrote its result and exited between the two
                    // reads above finished its review.
                    if (attached.ReadResult() is not null) continue;
                    if (DurableReviewProcess.CanRelaunch(slot))
                    {
                        var settled = await RelaunchOrSettleAsync(processProof);
                        if (settled is not null) return settled.Value;
                        attached = DurableReviewProcess.Attach(slot);
                        continue;
                    }
                    await memoryThrottle.DisposeAsync();
                    return await FinalizeInfrastructureAsync(
                        slot,
                        workspace,
                        "ExecutorRestarted",
                        LostWorkSummary(slot, processProof),
                        shutdown);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(200), shutdown);
            }

            // Each helper returns null when the slot may continue, or the exit
            // code of the terminal report it settled instead.
            async Task<int?> PrepareOrSettleAsync()
            {
                try
                {
                    _log(
                        $"materializing review attempt={attempt.AttemptId} " +
                        $"subject={subject.SubjectId} expected={subject.ExpectedResultSha}");
                    await workspace.PrepareAsync(_client, shutdown);
                    return null;
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    ThrowIfAuthorityLost();
                    // AGT-3647: a daemon stop during preparation is not a lost
                    // review. The replacement prepares again under this lease.
                    await HandOffAsync(attempt);
                    return 0;
                }
                catch (ReviewInfrastructureException exception)
                {
                    return await FinalizeInfrastructureAsync(
                        slot,
                        workspace,
                        RunnerDiskWriteFailure.IsDiskFull(exception) ? "DiskFull" : exception.Classification,
                        exception.Message,
                        shutdown);
                }
                catch (Exception exception)
                {
                    return await FinalizeInfrastructureAsync(
                        slot, workspace, RunnerDiskWriteFailure.IsDiskFull(exception) ? "DiskFull" : "WorkspacePreparationFailed",
                        $"Review workspace preparation failed at '{workspace.RepositoryPath}': {exception.Message}",
                        shutdown);
                }
            }

            async Task<int?> LaunchOrSettleAsync()
            {
                slot = SaveSlot(slot with { Phase = "launching" });
                await ReviewVerifyReceiptExchange.OfferAsync(
                    _client, _authority.Lease, slot.AttemptId, workspace, slot.WorkerDirectory, _log);
                DurableReviewProcess? process = null;
                try
                {
                    await RecordExecutionChoiceAsync(_authority.Lease, shutdown);
                    await _authorityOperationGate.WaitAsync(shutdown);
                    try
                    {
                        ThrowIfAuthorityLost();
                        slot = slot with { Claim = _authority.Claim };
                        process = DurableReviewProcess.Start(_options, slot, _log);
                        workerStarted = true;
                        slot = SaveSlot(slot with
                        {
                            ProcessId = process.ProcessId,
                            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
                            WorkerReleaseId = process.ReleaseId,
                            WorkerBinaryPath = process.BinaryPath,
                            Phase = "running",
                        });
                    }
                    finally
                    {
                        _authorityOperationGate.Release();
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException && process is null)
                {
                    if (exception is PhysicalLaunchException launchFailure)
                        _client.HoldPhysicalLaunch(launchFailure.Grant.AllocationVersion, launchFailure.Message);
                    return await FinalizeInfrastructureAsync(
                        slot,
                        workspace,
                        RunnerDiskWriteFailure.IsDiskFull(exception) ? "DiskFull" : "ReviewWorkerStartFailed",
                        $"Detached review worker could not start: {exception.Message}",
                        shutdown);
                }
                _log(
                    $"detached review worker started attempt={attempt.AttemptId} " +
                    $"fence={lease.Fence} pid={process.ProcessId}");
                return null;
            }

            // AGT-3647: the worker is gone without a result while this host
            // still holds the lease, for example after a daemon or container
            // replacement. Start it again; it resumes from its checkpoint.
            async Task<int?> RelaunchOrSettleAsync(string reason)
            {
                if (!TryReleaseWorkerCgroups(slot, out _)) return 3;
                var launched = DurableReviewProcess.MayHaveLaunched(slot);
                // A recreated container can keep its state volume but lose the
                // workspace; the checkpoint then names results that are gone.
                var prepareAgain = !launched || !Directory.Exists(workspace.RepositoryPath);
                if (prepareAgain && launched) DurableReviewProcess.ClearWorkerFiles(slot.WorkerDirectory);
                var relaunches = slot.WorkerRelaunches + 1;
                slot = SaveSlot(slot with
                {
                    WorkerRelaunches = relaunches,
                    ProcessId = null,
                    ProcessStartedAtUtc = null,
                    AdoptionFailure = null,
                    Phase = prepareAgain ? "preparing" : "launching",
                });
                var progress = DurableReviewProcess.Attach(slot).ReadProgress();
                _log(
                    $"review worker relaunch attempt={attempt.AttemptId} fence={lease.Fence} " +
                    $"relaunch={relaunches}/{DurableReviewProcess.MaximumWorkerRelaunches} " +
                    $"prepareAgain={prepareAgain} " +
                    $"resumeCompleted={progress?.CompletedStepIds.Count ?? 0}: {reason}");
                if (prepareAgain)
                {
                    if (!await workspace.CleanupAsync(attempt.AttemptId))
                        return await FinalizeInfrastructureAsync(
                            slot,
                            workspace,
                            "DirtyBefore",
                            $"Interrupted review preparation could not be removed before preparing again: {workspace.AttemptRoot}",
                            shutdown);
                    var prepared = await PrepareOrSettleAsync();
                    if (prepared is not null) return prepared;
                }
                else
                {
                    // Commands of the dead worker may outlive it where no cgroup
                    // envelope applies; they must not run beside their replacement.
                    await workspace.ReapResidentProcessesAsync(attempt.AttemptId);
                }
                return await LaunchOrSettleAsync();
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested && workerStarted)
        {
            ThrowIfAuthorityLost();
            // A handoff must not let the lease expire in the restart window. The
            // replacement instance renews with exactly this authority, so the
            // outgoing instance buys it enough runway to get there.
            await HandOffAsync(attempt);
            return 0;
        }
        catch (Exception exception) when (RunnerDiskWriteFailure.IsDiskFull(exception))
        {
            return await FinalizeInfrastructureAsync(slot, workspace, "DiskFull",
                $"Review host state write failed because its disk is full: {exception.Message}", shutdown);
        }
    }

    private async Task<int> RunContainerAsync(PersistedReviewSlot slot, RemoteReviewWorkspace workspace,
        WorkContainerResultSpool spool, CancellationToken shutdown)
    {
        var attempt = slot.Claim.Attempt!;
        var subject = slot.Claim.Subject!;
        var owner = WorkResultOwner.From(slot);
        var interval = TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatSeconds));
        var authority = DurableLeaseAuthority.Open(slot.WorkerDirectory, slot.Claim.Lease!.ExpiresAt,
            interval, initiallyConfirmed: false, () => _clock.GetUtcNow().UtcDateTime, honorHandoffRenewal: true);
        using var observe = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var heartbeat = RenewContainerAuthorityAsync(authority, interval, observe);
        try
        {
            await authority.WaitForConfirmedAsync(observe.Token);
            await WorkContainerExecutor.RecoverPendingResultAsync(_options.StateDir, owner,
                subject.ExpectedResultSha, observe.Token, authority.WaitForConfirmedAsync);
            if (spool.IsAcknowledged)
                return await RetryAcceptedReviewCleanupAsync(slot, shutdown, workspace);
            if (spool.ReadExport() is not { } exported)
                return await FinalizeInfrastructureAsync(slot, workspace, "ExecutorRestarted",
                    WorkContainerResultSpool.MissingResultReason, observe.Token, owner);

            if (exported.Input.Owner != owner || exported.Input.InputSha != subject.ExpectedResultSha)
                throw new InvalidDataException("Container report does not match the durable review claim.");
            var result = exported.Payload.Review!;
            if (result.Evidence?.Workspace is { } proof &&
                (proof.RepositoryId != subject.RepositoryId || proof.ExpectedResultSha != subject.ExpectedResultSha))
                throw new InvalidDataException("Container report proof does not match the review subject.");
            return await FinalizeResultAsync(SaveSlot(slot with { Phase = "finalizing" }),
                workspace, result, observe.Token, owner);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            await HandOffAsync(attempt);
            return 0;
        }
        catch (Exception ex) when (observe.IsCancellationRequested || _clock.GetUtcNow().UtcDateTime >= authority.StopBeforeUtc)
        {
            _log($"review container authority ended attempt={slot.AttemptId}: {ex.Message}");
            await WorkContainerExecutor.RecoverPendingResultAsync(_options.StateDir, owner, subject.ExpectedResultSha,
                CancellationToken.None, abandon: true);
            // Reconcile report acknowledgement or invalid authority through the
            // existing review slot pass. The spool prevents a same-fence relaunch.
            return 3;
        }
        finally
        {
            observe.Cancel();
            await heartbeat;
        }
    }

    private async Task RenewContainerAuthorityAsync(DurableLeaseAuthority authority, TimeSpan interval,
        CancellationTokenSource observe)
    {
        var ct = observe.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var remaining = authority.StopBeforeUtc - _clock.GetUtcNow().UtcDateTime;
                if (remaining <= TimeSpan.Zero) break;
                using var renewal = CancellationTokenSource.CreateLinkedTokenSource(ct);
                renewal.CancelAfter(remaining);
                try
                {
                    await _authorityOperationGate.WaitAsync(renewal.Token);
                    try { await RenewOnceAsync(_options.TtlSeconds, renewal.Token, exactContainerAuthority: true); }
                    finally { _authorityOperationGate.Release(); }
                    if (_clock.GetUtcNow().UtcDateTime >= authority.StopBeforeUtc) break;
                    authority.Confirm(_authority.Lease.ExpiresAt, "exact review container lease renewed");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    (ex is HttpRequestException or TaskCanceledException
                    || ex is TaskServerException && IsAmbiguousAuthorityMutation(ex)))
                {
                    authority.MarkUncertain("review container lease renewal unavailable");
                    _log($"review container lease renewal will retry: {ex.Message}");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log($"review container lease rejected: {ex.Message}");
                    break;
                }
                remaining = authority.StopBeforeUtc - _clock.GetUtcNow().UtcDateTime;
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(remaining < interval ? remaining : interval, _clock, ct);
            }
            if (!ct.IsCancellationRequested)
            {
                authority.Reject("review container authority ended");
                observe.Cancel();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task<int> FinalizeResultAsync(
        PersistedReviewSlot slot,
        RemoteReviewWorkspace workspace,
        DetachedReviewResult result,
        CancellationToken ct,
        WorkResultOwner? containerOwner = null)
    {
        if (result.Evidence is null)
        {
            return await FinalizeInfrastructureAsync(
                slot,
                workspace,
                result.FailureClassification ?? "ReviewWorkerFailed",
                result.Summary ?? "Detached review worker returned no execution evidence.",
                ct, containerOwner);
        }

        var evidence = result.Evidence;
        slot = slot with
        {
            ReportPendingSinceUtc = slot.ReportPendingSinceUtc ?? result.CompletedAtUtc,
        };
        return await SubmitReportAndCleanupAsync(
            slot,
            workspace,
            evidence,
            result.FailureClassification,
            result.Summary ?? ExecutionSummary(evidence, slot.Claim.Subject?.Plan),
            ct, containerOwner);
    }

    private Task<int> FinalizeInfrastructureAsync(
        PersistedReviewSlot slot,
        RemoteReviewWorkspace workspace,
        string classification,
        string summary,
        CancellationToken ct,
        WorkResultOwner? containerOwner = null)
    {
        var subject = slot.Claim.Subject!;
        var evidence = InfrastructureEvidence(
            workspace,
            subject,
            _workspaceNamespace,
            classification);
        slot = slot with
        {
            ReportPendingSinceUtc = slot.ReportPendingSinceUtc ?? DateTime.UtcNow,
        };
        return SubmitReportAndCleanupAsync(
            slot,
            workspace,
            evidence,
            classification,
            summary,
            ct, containerOwner);
    }

    /// <summary>
    /// AGT-2866 visibility: what this review worker was allowed to use and what
    /// it actually used, before the cgroup is released. A review has no
    /// <c>results/</c> delivery of its own, so the daemon journal is the
    /// operator-facing surface for it.
    /// </summary>
    private bool TryReleaseWorkerCgroups(PersistedReviewSlot slot, out int leftovers)
    {
        WorkerCgroup.LogPhysical(slot.WorkerDirectory, slot.Claim.PhysicalGrant, _log);
        return WorkerCgroup.TryReleaseReviewFor(slot.WorkerDirectory, slot.Claim.PhysicalGrant, _log, out leftovers);
    }

    private bool ReportWorkerEnvelope(ref PersistedReviewSlot slot)
    {
        var envelope = WorkerResourceEnvelope.FromOptions(_options);
        var observation = WorkerCgroup.ObserveWorker(slot.WorkerDirectory, slot.ProcessId);
        // Freeze the optional wire field before cleanup. Reattachment must replay
        // exactly the same payload even if cleanup stopped halfway through.
        if (slot.ReportSubmissionAttempts == 0 && slot.WorkerResources is null
            && observation.Usage?.Measurement is { } resources)
            slot = SaveSlot(slot with { WorkerResources = resources });
        // AGT-2868: releasing the cgroup kills the test fixtures, dev servers,
        // and watchers a review plan left running, so the count is taken before
        // the line is composed.
        if (!TryReleaseWorkerCgroups(slot, out var leftovers)) return false;
        _log($"review worker-envelope attempt={slot.AttemptId} "
            + $"{observation.Describe()} {envelope.Describe()} killedLeftovers={leftovers}");
        return true;
    }

    private async Task<int> SubmitReportAndCleanupAsync(
        PersistedReviewSlot slot,
        RemoteReviewWorkspace workspace,
        ReviewExecutionEvidence evidence,
        string? failureClassification,
        string summary,
        CancellationToken ct,
        WorkResultOwner? containerOwner = null)
    {
        var attempt = slot.Claim.Attempt!;
        ThrowIfAuthorityLost();
        if (failureClassification == "DiskFull")
            await RunnerDiskAdmission.WaitForRecoveryAsync(_options, _log, ct);
        if (!ReportWorkerEnvelope(ref slot)) return 3;
        evidence = ReviewWorkerMemoryEvidence.Attach(evidence, slot.WorkerDirectory, _log);
        if (failureClassification is not null)
        {
            var capabilityLease = _authority.Lease;
            _log(
                $"review infrastructure outcome attempt={attempt.AttemptId} " +
                $"classification={failureClassification}: {summary}");
            var failedCapability = FailedCapability(
                failureClassification, slot.Claim.Subject, out var repositoryReadKey);
            if (repositoryReadKey is not null)
            {
                ReviewRepositoryReadProbe.Shared.Invalidate(repositoryReadKey);
                _log($"review repository-read reprobe attempt={attempt.AttemptId} key={repositoryReadKey}");
            }
            if (failedCapability is not null)
            {
                await CapabilityFailureReporter.TryReportAsync(
                    _client,
                    _log,
                    failedCapability,
                    failureClassification,
                    summary.Length <= 500 ? summary : summary[..500],
                    $"review-capability:{attempt.AttemptId}:{capabilityLease.Fence}:{failedCapability}",
                    "review",
                    attempt.AttemptId,
                    capabilityLease.Fence,
                    CancellationToken.None);
            }
        }

        await ReviewVerifyReceiptExchange.PublishAsync(
            _client, _authority.Lease, slot.AttemptId, evidence.Commands, _log);
        if (BeforeReportSubmissionOverride is not null)
            await BeforeReportSubmissionOverride(ct);

        ReviewReportDto? report = null;
        while (true)
        {
            TaskServerException? taskServer = null;
            Exception? retryFailure = null;
            var authorityAdvanced = false;
            var delay = TimeSpan.Zero;

            // Renewal recovery and report delivery share one gate. A heartbeat
            // therefore cannot mint a higher fence after this request snapshots
            // its lease but before the Task Server validates it.
            await _authorityOperationGate.WaitAsync(CancellationToken.None);
            try
            {
                ThrowIfAuthorityLost();
                // Built inside the gate and inside the retry loop: a takeover
                // between attempts must make the next report use its new fence.
                var lease = _authority.Lease;
                if (containerOwner is not null && WorkResultOwner.From(slot with { Claim = slot.Claim with { Lease = lease } }) != containerOwner)
                    throw new InvalidDataException("Review authority changed before container report delivery.");
                var diagnosedClassification = evidence.Outcome == "ReviewInfra"
                    ? evidence.Verdicts.FirstOrDefault(verdict => ReviewMeasurementPolicy.Disposition(verdict)
                        == ReviewMeasurementDisposition.InfrastructureFailure)?.Classification
                    : null;
                var failedHashes = evidence.Commands
                    .Where(command => command.ExitCode is { } exitCode && exitCode != 0)
                    .SelectMany(command => new[] { command.StdoutSha256, command.StderrSha256 })
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var boundedArtifacts = ReviewReportPayloadPolicy.Bound(
                    evidence.Artifacts, priorityHashes: failedHashes);
                if (boundedArtifacts.Omitted > 0)
                    _log($"review-report inline evidence omitted attempt={attempt.AttemptId} " +
                         $"count={boundedArtifacts.Omitted} reason=request-body-budget");
                var request = ReviewReportArtifactBudget.Apply(new ReviewReportRequest(
                    lease.ExecutorId,
                    lease.InstanceId,
                    lease.LeaseId,
                    lease.Fence,
                    $"review-report:{attempt.AttemptId}:{lease.Fence}",
                    failureClassification is null ? evidence.Outcome : "ReviewInfra",
                    failureClassification ?? diagnosedClassification,
                    summary,
                    evidence.Workspace,
                    workspace.EnvironmentEvidence(
                        lease,
                        DurableReviewProcess.Provenance(slot)),
                    evidence.Commands,
                    boundedArtifacts.Artifacts,
                    evidence.Verdicts,
                    AuthorityEpoch: lease.AuthorityEpoch,
                    BriefSha256: slot.Claim.Subject?.Plan.BriefSha256,
                    SkippedAspects: slot.Claim.Subject?.Plan.SkippedAspects,
                    SuiteSelection: SuiteCoverage(slot.Claim.Subject?.Plan.SuiteSelection, evidence.Commands))
                {
                    WorkerResources = slot.WorkerResources,
                    TargetMergeConflict = evidence.TargetMergeConflict,
                    VerifyReuse = ReviewVerifyReceiptPolicy.Summarize(evidence.Commands),
                });
                if (slot.ReducedReportSubmitted)
                    request = ReviewReportArtifactBudget.Reduce(request);
                var submittedAt = DateTime.UtcNow;
                slot = SaveSlot(slot with
                {
                    Phase = "report-submitting",
                    ReportPendingSinceUtc = slot.ReportPendingSinceUtc ?? submittedAt,
                    ReportSubmissionAttempts = slot.ReportSubmissionAttempts + 1,
                    LastReportSubmissionAtUtc = submittedAt,
                    LastReportStatusCode = null,
                    LastReportErrorCode = null,
                    LastReportError = null,
                });
                try
                {
                    // The idempotency key makes this atomic write replay-safe. Do not
                    // cancel a request once sent; shutdown only interrupts backoff.
                    report = await _client.ReportReviewAsync(
                        attempt.AttemptId,
                        request,
                        CancellationToken.None);
                }
                catch (Exception exception)
                {
                    taskServer = exception as TaskServerException;
                    retryFailure = exception;
                    authorityAdvanced = !SameAuthority(lease, _authority.Lease);
                    var transportFailure = exception is HttpRequestException or TaskCanceledException;
                    var authorityRecovered = false;
                    if (!authorityAdvanced && containerOwner is null
                        && ReviewLeaseRecoveryPolicy.IsRecoverableReportAuthorityRejection(
                            taskServer?.StatusCode,
                            taskServer?.ErrorCode))
                    {
                        authorityRecovered = await TryRecoverAuthorityAsync(
                            "report",
                            attempt.TaskId,
                            exception,
                            ct);
                        authorityAdvanced = !SameAuthority(lease, _authority.Lease);
                    }
                    var badGatewayCount = taskServer?.StatusCode == 502
                        ? slot.ConsecutiveReportBadGateway + 1
                        : 0;
                    var reduce = !slot.ReducedReportSubmitted
                                 && (taskServer?.StatusCode == 413 || badGatewayCount >= 3);
                    var reducedFailures = slot.ReducedReportSubmitted
                        ? slot.ConsecutiveReducedReportFailures + 1
                        : 0;
                    var action = authorityAdvanced || authorityRecovered || reduce
                        ? ReviewReportSubmissionAction.Retry
                        : slot.ReducedReportSubmitted
                            ? ReviewReportSubmissionPolicy.DecideReduced(
                                taskServer?.StatusCode,
                                taskServer?.ErrorCode,
                                transportFailure,
                                reducedFailures)
                            : ReviewReportSubmissionPolicy.Decide(
                                taskServer?.StatusCode,
                                taskServer?.ErrorCode,
                                transportFailure);
                    var error = exception.Message.Length <= 500
                        ? exception.Message
                        : exception.Message[..500];
                    slot = SaveSlot(slot with
                    {
                        Phase = action == ReviewReportSubmissionAction.Retry
                            ? "report-pending"
                            : "report-rejected-terminal",
                        LastReportStatusCode = taskServer?.StatusCode,
                        LastReportErrorCode = taskServer?.ErrorCode,
                        LastReportError = error,
                        ReducedReportSubmitted = slot.ReducedReportSubmitted || reduce,
                        ConsecutiveReportBadGateway = badGatewayCount,
                        ConsecutiveReducedReportFailures = authorityAdvanced || authorityRecovered
                            ? 0
                            : reducedFailures,
                        TerminalClassification = action == ReviewReportSubmissionAction.Retry
                            ? null
                            : ReviewReportSubmissionPolicy.TerminalClassification(action),
                    });
                    if (reduce)
                        _log($"review-report-reduced attempt={attempt.AttemptId} " +
                             $"status={taskServer?.StatusCode} " +
                             $"originalBytes={ReviewReportArtifactBudget.WireBytes(request)} " +
                             $"reducedBytes={ReviewReportArtifactBudget.WireBytes(ReviewReportArtifactBudget.Reduce(request))}");

                    if (action != ReviewReportSubmissionAction.Retry)
                    {
                        // Keep recovery outside this destructive terminal path.
                        // Once a current-authority rejection is classified, the
                        // heartbeat cannot re-fence the slot during cleanup.
                        return await FinalizeTerminalReportRejectionAsync(
                            slot,
                            workspace,
                            action,
                            taskServer,
                            settle: ReviewReportSubmissionPolicy.SettlesWithInfrastructureReport(action));
                    }

                    delay = authorityAdvanced || authorityRecovered || reduce
                        ? TimeSpan.Zero
                        : ReportRetryDelayOverride?.Invoke(slot.ReportSubmissionAttempts)
                          ?? ReviewReportSubmissionPolicy.RetryDelay(
                              slot.ReportSubmissionAttempts,
                              transportFailure,
                              _options.PollSeconds);
                }
            }
            finally
            {
                _authorityOperationGate.Release();
            }

            if (report is not null) break;

            var age = DateTime.UtcNow - slot.ReportPendingSinceUtc!.Value;
            _log(
                $"review-report-pending attempt={attempt.AttemptId} " +
                $"submissionAttempts={slot.ReportSubmissionAttempts} " +
                $"ageSeconds={Math.Max(0, age.TotalSeconds):0} " +
                $"status={taskServer?.StatusCode.ToString() ?? "transport"} " +
                $"code={taskServer?.ErrorCode ?? retryFailure?.GetType().Name ?? "unknown"} " +
                $"authorityAdvanced={authorityAdvanced.ToString().ToLowerInvariant()} " +
                $"retryInMs={(long)delay.TotalMilliseconds}");
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ThrowIfAuthorityLost();
                await ExtendLeaseForHandoffAsync(attempt.AttemptId);
                PersistAuthority();
                _log(
                    $"review report retry handed off attempt={attempt.AttemptId} " +
                    $"submissionAttempts={slot.ReportSubmissionAttempts} " +
                    $"phase=report-pending");
                return 0;
            }
        }
        var acceptedReport = report
                             ?? throw new InvalidOperationException(
                                 "Review report loop exited without an acknowledgement.");
        _log(
            $"review report accepted attempt={attempt.AttemptId} outcome={acceptedReport.Outcome} " +
            $"classification={acceptedReport.FailureClassification ?? "none"} taskState={acceptedReport.TaskState} " +
            $"submissionAttempts={slot.ReportSubmissionAttempts}");
        slot = SaveSlot(slot with { Phase = "report-accepted" });
        if (containerOwner is not null)
            WorkContainerResultSpool.For(slot).Acknowledge();
        if (containerOwner is not null || slot.Claim.PhysicalGrant?.Limits is not null)
        {
            var status = await RetryAcceptedReviewCleanupAsync(slot, ct, workspace);
            return status != 0 ? status : acceptedReport.Outcome == "Pass" ? 0
                : acceptedReport.Outcome == "ProductFailure" ? 2 : 3;
        }

        var removed = false;
        try
        {
            removed = await CleanupWorkspaceAsync(slot, workspace);
        }
        catch (Exception exception)
        {
            _log(
                $"review workspace cleanup failed attempt={attempt.AttemptId} " +
                $"path={slot.WorkspacePath}: {exception.Message}");
        }

        try
        {
            var cleanupLease = _authority.Lease;
            var cleanup = await _client.CleanupReviewAsync(
                attempt.AttemptId,
                new ReviewCleanupRequest(
                    cleanupLease.ExecutorId,
                    cleanupLease.InstanceId,
                    cleanupLease.LeaseId,
                    cleanupLease.Fence,
                    $"review-cleanup:{attempt.AttemptId}:{cleanupLease.Fence}",
                    removed,
                    removed ? null : "WorkspaceCleanupFailed",
                    AuthorityEpoch: cleanupLease.AuthorityEpoch),
                CancellationToken.None);
            _log(
                $"review cleanup recorded attempt={attempt.AttemptId} " +
                $"status={cleanup.Status} retry={cleanup.RetryScheduled}");
        }
        catch (Exception exception)
        {
            _log($"review cleanup report rejected attempt={attempt.AttemptId}: {exception.Message}");
        }
        if (removed)
        {
            ReapSlot(slot);
            _log(
                $"review slot state deleted attempt={attempt.AttemptId} " +
                $"terminalOutcome={acceptedReport.Outcome}");
        }

        return acceptedReport.Outcome == "Pass"
            ? 0
            : acceptedReport.Outcome == "ProductFailure"
                ? 2
                : 3;
    }

    private async Task<int> RetryAcceptedReviewCleanupAsync(PersistedReviewSlot slot,
        CancellationToken cancellationToken, RemoteReviewWorkspace? workspace = null)
    {
        var lease = slot.Claim.Lease!;
        await WorkContainerExecutor.RecoverPendingResultAsync(_options.StateDir, WorkResultOwner.From(slot),
            slot.Claim.Subject!.ExpectedResultSha, cancellationToken, abandon: true);
        WorkContainerResultSpool.For(slot).Acknowledge();
        if (!TryReleaseWorkerCgroups(slot, out _)) return 3;
        workspace ??= new RemoteReviewWorkspace(_options, slot.Claim.Subject!, lease, _log);
        var removed = await CleanupWorkspaceAsync(slot, workspace);
        if (!removed)
        {
            _log($"review fenced cleanup remains pending attempt={slot.AttemptId}");
            return 3;
        }
        await _client.CleanupReviewAsync(slot.AttemptId,
            new ReviewCleanupRequest(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence,
                $"review-cleanup:{slot.AttemptId}:{lease.Fence}", true, AuthorityEpoch: lease.AuthorityEpoch),
            cancellationToken);
        ReapSlot(slot);
        return 0;
    }

    private async Task<int> FinalizeTerminalReportRejectionAsync(
        PersistedReviewSlot slot,
        RemoteReviewWorkspace workspace,
        ReviewReportSubmissionAction action,
        TaskServerException? exception,
        bool settle = false)
    {
        var classification = ReviewReportSubmissionPolicy.TerminalClassification(action);
        var age = DateTime.UtcNow - (slot.ReportPendingSinceUtc ?? slot.UpdatedAtUtc);
        // AGT-5336: settle the attempt before its workspace goes, so the
        // host-failure budget decides the retry instead of the lease timer.
        var settled = settle && await SettleRejectedReportAsync(slot, workspace, action);
        var removed = false;
        try
        {
            removed = await CleanupWorkspaceAsync(slot, workspace);
        }
        catch (Exception cleanupException)
        {
            slot = SaveSlot(slot with { Phase = "terminal-cleanup-pending" });
            _log(
                $"review-report-terminal attempt={slot.AttemptId} classification={classification} " +
                $"status={exception?.StatusCode.ToString() ?? "none"} " +
                $"code={exception?.ErrorCode ?? "none"} " +
                $"submissionAttempts={slot.ReportSubmissionAttempts} " +
                $"ageSeconds={Math.Max(0, age.TotalSeconds):0} cleanup=pending " +
                $"error={cleanupException.GetType().Name}");
            return 3;
        }

        _log(
            $"review-report-terminal attempt={slot.AttemptId} classification={classification} " +
            $"status={exception?.StatusCode.ToString() ?? "none"} " +
            $"code={exception?.ErrorCode ?? "none"} " +
            $"submissionAttempts={slot.ReportSubmissionAttempts} " +
            $"ageSeconds={Math.Max(0, age.TotalSeconds):0} " +
            $"cleanup={(removed ? "removed" : "pending")} settled={settled.ToString().ToLowerInvariant()}");
        if (settled && removed)
            await RecordSettledCleanupAsync(slot.AttemptId);
        if (removed)
        {
            ReapSlot(slot);
            _log(
                $"review slot state deleted attempt={slot.AttemptId} " +
                $"terminalOutcome={classification}");
        }
        else
            SaveSlot(slot with { Phase = "terminal-cleanup-pending" });
        return 3;
    }

    /// <summary>
    /// Posts the short ReviewInfra report that settles an attempt whose own
    /// report the server refused for good or never took. It carries no command
    /// evidence, only the reason. A refusal of this report leaves the lease
    /// timer as before. The caller still holds
    /// <see cref="_authorityOperationGate"/>, so the lease cannot be re-fenced
    /// between this report and the cleanup; that also pauses the heartbeat,
    /// which is why transient failures get only a few short retries.
    /// </summary>
    private async Task<bool> SettleRejectedReportAsync(
        PersistedReviewSlot slot,
        RemoteReviewWorkspace workspace,
        ReviewReportSubmissionAction action)
    {
        var classification = ReviewReportSubmissionPolicy.TerminalClassification(action);
        var summary = ReviewReportSubmissionPolicy.SettlementSummary(
            action, slot.LastReportStatusCode, slot.LastReportErrorCode, slot.LastReportError);
        var subject = slot.Claim.Subject!;
        for (var failures = 1; ; failures++)
        {
            try
            {
                var lease = _authority.Lease;
                var report = await _client.ReportReviewAsync(
                    slot.AttemptId,
                    new ReviewReportRequest(
                        lease.ExecutorId,
                        lease.InstanceId,
                        lease.LeaseId,
                        lease.Fence,
                        $"review-report-settlement:{slot.AttemptId}:{lease.Fence}",
                        "ReviewInfra",
                        classification,
                        summary,
                        InfrastructureEvidence(workspace, subject, _workspaceNamespace, classification).Workspace,
                        workspace.EnvironmentEvidence(lease, DurableReviewProcess.Provenance(slot)),
                        [],
                        [],
                        [],
                        AuthorityEpoch: lease.AuthorityEpoch,
                        BriefSha256: subject.Plan.BriefSha256)
                    {
                        WorkerResources = slot.WorkerResources,
                    },
                    CancellationToken.None);
                _log(
                    $"review-report-settled attempt={slot.AttemptId} classification={report.FailureClassification} " +
                    $"outcome={report.Outcome} retry={report.RetryScheduled} taskState={report.TaskState}");
                return true;
            }
            catch (Exception exception)
            {
                var taskServer = exception as TaskServerException;
                var status = taskServer?.StatusCode;
                var code = taskServer?.ErrorCode;
                var transportFailure = exception is HttpRequestException or TaskCanceledException;
                if (ReviewReportSubmissionPolicy.Decide(status, code, transportFailure)
                        != ReviewReportSubmissionAction.Retry
                    || failures >= ReviewReportSubmissionPolicy.MaxSettlementAttempts)
                {
                    _log(
                        $"review-report-settlement-failed attempt={slot.AttemptId} classification={classification} " +
                        $"status={status?.ToString() ?? "transport"} code={code ?? "none"} failures={failures}: " +
                        ReviewFailureText.Shorten(exception.Message, 500));
                    return false;
                }
            }
            await Task.Delay(ReportRetryDelayOverride?.Invoke(failures)
                             ?? ReviewReportSubmissionPolicy.SettlementRetryDelay);
        }
    }

    private async Task RecordSettledCleanupAsync(string attemptId)
    {
        try
        {
            var lease = _authority.Lease;
            var cleanup = await _client.CleanupReviewAsync(
                attemptId,
                new ReviewCleanupRequest(
                    lease.ExecutorId,
                    lease.InstanceId,
                    lease.LeaseId,
                    lease.Fence,
                    $"review-cleanup:{attemptId}:{lease.Fence}",
                    true,
                    AuthorityEpoch: lease.AuthorityEpoch),
                CancellationToken.None);
            _log($"review cleanup recorded attempt={attemptId} status={cleanup.Status} retry={cleanup.RetryScheduled}");
        }
        catch (Exception exception)
        {
            _log($"review cleanup report rejected attempt={attemptId}: {exception.Message}");
        }
    }

    private async Task<bool> CleanupWorkspaceAsync(
        PersistedReviewSlot slot,
        RemoteReviewWorkspace currentWorkspace)
    {
        if (PathsEqual(slot.WorkspacePath, currentWorkspace.RepositoryPath))
            return await currentWorkspace.CleanupAsync(slot.AttemptId);

        // A dead slot can be re-claimed under a fresh fence solely to report its
        // loss. In that case the current claim's derived workspace differs from
        // the old one that must be removed.
        var attemptRoot = Directory.GetParent(slot.WorkspacePath)?.FullName
                          ?? throw new InvalidOperationException(
                              $"Persisted review workspace has no attempt root: {slot.WorkspacePath}");
        var expectedRoot = Path.GetFullPath(_options.ReviewWorkDir)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(attemptRoot);
        if (!target.StartsWith(expectedRoot, StringComparison.Ordinal)
            || string.Equals(
                target.TrimEnd(Path.DirectorySeparatorChar),
                expectedRoot.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Refusing persisted review cleanup outside the configured review root.");
        await CliProcessReaper.ReapWorkspaceAsync(target, slot.AttemptId, _log, CancellationToken.None);
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        return !Directory.Exists(target);
    }

    private async Task RenewLoopAsync(string taskId, CancellationTokenSource workStop, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(
            Math.Max(1, Math.Min(_options.HeartbeatSeconds, Math.Max(1, _options.TtlSeconds / 3)))));
        while (await timer.WaitForNextTickAsync(stop))
        {
            var recovered = true;
            await _authorityOperationGate.WaitAsync(stop);
            try
            {
                try
                {
                    await RenewOnceAsync(_options.TtlSeconds, stop);
                }
                catch (Exception exception) when (!stop.IsCancellationRequested)
                {
                    recovered = await TryRecoverAuthorityAsync(
                        "heartbeat",
                        taskId,
                        exception,
                        stop);
                    // A submitted report can already be accepted even if its
                    // response was lost. Keep its existing settlement path.
                    if (!recovered && !ReportSubmissionStarted)
                    {
                        MarkAuthorityLost();
                        workStop.Cancel();
                    }
                }
            }
            finally
            {
                _authorityOperationGate.Release();
            }
            if (!recovered) return;
        }
    }

    /// <summary>
    /// Renews the current lease and adopts the server's answer, so the persisted
    /// slot carries a live expiry for the next reconciliation pass.
    /// </summary>
    private async Task RenewOnceAsync(int ttlSeconds, CancellationToken ct, bool exactContainerAuthority = false)
    {
        var lease = _authority.Lease;
        var sequence = Interlocked.Increment(ref _renewSequence);
        var activity = ReviewCodexActivity.Read(_slot.WorkerDirectory);
        var renewed = await _client.RenewReviewLeaseAsync(
            lease.AttemptId,
            new ReviewLeaseRenewRequest(
                lease.ExecutorId,
                lease.InstanceId,
                lease.LeaseId,
                lease.Fence,
                $"review-renew:{lease.AttemptId}:{lease.Fence}:{_client.RunnerInstanceId}:{sequence}",
                ttlSeconds,
                AuthorityEpoch: lease.AuthorityEpoch,
                CodexSteps: activity.Steps, CodexWaitingSteps: activity.Waiting),
            ct);
        if (exactContainerAuthority && (!SameAuthority(lease, renewed) || lease.AttemptId != renewed.AttemptId
            || lease.SubjectId != renewed.SubjectId || lease.HostId != renewed.HostId))
            throw new InvalidDataException("Review container lease identity changed.");
        _authority.Rebind(_authority.Attempt, renewed);
        if (BeforeAuthorityPersistOverride is not null) await BeforeAuthorityPersistOverride();
        ReviewReClaimRequest? disprovedPendingReClaim;
        lock (_slotGate) disprovedPendingReClaim = _slot.PendingReClaim;
        PersistAuthority(clearPendingReClaim: disprovedPendingReClaim is not null);
        if (disprovedPendingReClaim is not null)
        {
            // A higher-fence reclaim and this old-fence renewal cannot both be
            // authoritative. The successful renewal proves the journaled
            // request never committed, so it must not shadow a later recovery.
            _log(
                $"review lease renewal disproved pending re-claim " +
                $"attempt={lease.AttemptId} fence={lease.Fence} " +
                $"pendingInstance={disprovedPendingReClaim.InstanceId}; journal cleared");
        }
    }

    /// <summary>
    /// Confirms the adopted authority before the replacement instance starts
    /// heartbeating. A refusal here is repaired (re-registration, then takeover
    /// under a higher fence) while the worker still exists. Unrecoverable
    /// authority ends the slot before it can adopt or relaunch a worker.
    /// </summary>
    private async Task<bool> VerifyAdoptedAuthorityAsync(
        ReviewAttemptDto attempt,
        CancellationToken shutdown)
    {
        await _authorityOperationGate.WaitAsync(shutdown);
        try
        {
            try
            {
                // A second planned shutdown must interrupt recovery promptly;
                // the catch in RunPersistedAsync extends and persists the same
                // handoff authority for the following daemon generation.
                await RenewOnceAsync(_options.TtlSeconds, shutdown);
                _log(
                    $"review adoption lease verified attempt={attempt.AttemptId} " +
                    $"fence={_authority.Lease.Fence} expiresAt={_authority.Lease.ExpiresAt:O}");
                return true;
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return await TryRecoverAuthorityAsync(
                    "adoption",
                    attempt.TaskId,
                    exception,
                    shutdown);
            }
        }
        finally
        {
            _authorityOperationGate.Release();
        }
    }

    /// <summary>
    /// Repairs a refused lease renewal. Returns true when the slot still holds
    /// write authority (kept, re-adopted, or re-claimed under a higher fence)
    /// and false when nothing can be recovered.
    /// </summary>
    private async Task<bool> TryRecoverAuthorityAsync(
        string context,
        string taskId,
        Exception exception,
        CancellationToken ct)
    {
        var attemptId = _authority.Lease.AttemptId;
        var taskServer = exception as TaskServerException;
        var transportFailure = exception is HttpRequestException or TaskCanceledException;
        var action = ReviewLeaseRecoveryPolicy.Decide(
            taskServer?.StatusCode,
            taskServer?.ErrorCode,
            transportFailure);

        if (action == ReviewLeaseRecoveryAction.RetryLater)
        {
            _log(
                $"review lease renew failed attempt={attemptId} scope={context}; " +
                $"retrying next tick: {exception.Message}");
            return true;
        }

        if (action == ReviewLeaseRecoveryAction.ReRegister)
        {
            var lease = _authority.Lease;
            PersistedReviewSlot workerSlot;
            lock (_slotGate) workerSlot = _slot;
            var reportedAttempt = new RunnerActiveAttempt(
                RunnerAttemptKinds.Review,
                attemptId,
                taskId,
                lease.LeaseId,
                lease.Fence,
                lease.AuthorityEpoch,
                lease.InstanceId,
                RunnerReleaseIdentity.DescribeWorker(workerSlot.WorkerReleaseId, workerSlot.WorkerBinaryPath));
            var adopted = await TryReRegisterAttemptAsync(
                reportedAttempt,
                context,
                ct);
            action = ReviewLeaseRecoveryPolicy.AfterReRegistration(adopted, WorkerStillLive());
            if (action == ReviewLeaseRecoveryAction.RetryLater)
            {
                try
                {
                    // Registration saying "adopted" is not enough. Prove that
                    // the Task Server will renew the authority now, and persist
                    // its returned expiry before any worker or report continues.
                    await RenewOnceAsync(_options.TtlSeconds, ct);
                    _log(
                        $"review lease authority re-adopted and renewed attempt={attemptId} " +
                        $"fence={_authority.Lease.Fence} scope={context} " +
                        $"after HTTP {taskServer?.StatusCode}");
                    return true;
                }
                catch (Exception renewalException) when (
                    renewalException is not OperationCanceledException)
                {
                    var renewedTaskServer = renewalException as TaskServerException;
                    var verificationAction = ReviewLeaseRecoveryPolicy.Decide(
                        renewedTaskServer?.StatusCode,
                        renewedTaskServer?.ErrorCode,
                        renewalException is HttpRequestException or TaskCanceledException);
                    if (verificationAction == ReviewLeaseRecoveryAction.Abandon)
                    {
                        _log(
                            $"review lease re-adoption verification refused attempt={attemptId} " +
                            $"scope={context}: {renewalException.Message}");
                        return false;
                    }

                    if (verificationAction == ReviewLeaseRecoveryAction.RetryLater)
                    {
                        _log(
                            $"review lease re-adoption verification transient attempt={attemptId} " +
                            $"scope={context}; keeping persisted authority for the next renewal: " +
                            renewalException.Message);
                        return true;
                    }

                    taskServer = renewedTaskServer ?? taskServer;
                    _log(
                        $"review lease re-adoption did not renew attempt={attemptId} " +
                        $"scope={context}; attempting a fenced re-claim: {renewalException.Message}");
                    action = WorkerStillLive()
                        ? ReviewLeaseRecoveryAction.ReClaim
                        : ReviewLeaseRecoveryAction.Abandon;
                }
            }
        }

        if (action == ReviewLeaseRecoveryAction.ReClaim
            && await TryReClaimAsync(context, taskServer, ct))
        {
            return true;
        }

        _log(
            $"review lease authority lost attempt={attemptId} " +
            $"({taskServer?.StatusCode.ToString() ?? "transport"}) scope={context} " +
            $"code={taskServer?.ErrorCode ?? exception.GetType().Name}; " +
            $"recovery ended: {exception.Message}");
        return false;
    }

    /// <summary>
    /// Registration is a replay-safe PUT, but its response can be lost after
    /// the server has already extended the old lease. Replaying the identical
    /// active-attempt inventory resolves that ambiguity; immediately re-claiming
    /// would be refused because the committed adoption made the lease live.
    /// </summary>
    private async Task<bool> TryReRegisterAttemptAsync(
        RunnerActiveAttempt reportedAttempt,
        string context,
        CancellationToken ct)
    {
        for (var submissionAttempt = 1; ; submissionAttempt++)
        {
            try
            {
                return await _client.ReRegisterAttemptAsync(reportedAttempt, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (!IsAmbiguousAuthorityMutation(exception))
                {
                    _log(
                        $"review lease re-adoption failed attempt={reportedAttempt.AttemptId} " +
                        $"scope={context}: {exception.Message}");
                    return false;
                }

                var delay = AuthorityRetryDelayOverride?.Invoke(submissionAttempt)
                            ?? TaskServerConnectivityMonitor.RetryDelay(
                                _options.PollSeconds,
                                submissionAttempt);
                _log(
                    $"review lease re-adoption response ambiguous attempt={reportedAttempt.AttemptId} " +
                    $"scope={context} submissionAttempts={submissionAttempt} " +
                    $"retryInMs={(long)delay.TotalMilliseconds}: {exception.Message}");
                await Task.Delay(delay, ct);
            }
        }
    }

    /// <summary>
    /// Takes the attempt over under a higher fence. The running worker and its
    /// workspace are untouched: only the write authority the report will travel
    /// under is replaced.
    /// </summary>
    private async Task<bool> TryReClaimAsync(
        string context,
        TaskServerException? refusal,
        CancellationToken ct)
    {
        var previous = _authority.Lease;
        PersistedReviewSlot currentSlot;
        lock (_slotGate) currentSlot = _slot;
        var request = currentSlot.PendingReClaim
                      ?? CreateReClaimRequest(previous, _client.RunnerInstanceId);
        if (currentSlot.PendingReClaim is null)
        {
            // The request and its key are durable before the first byte is sent.
            // If the server commits and the response is lost during shutdown,
            // the following daemon replays this exact mutation and learns the
            // already-minted fence instead of inventing a conflicting request.
            PersistPendingReClaim(request);
        }
        var submissionAttempt = 0;
        while (true)
        {
            submissionAttempt++;
            try
            {
                var reclaimed = await _client.ReClaimReviewAsync(
                    previous.AttemptId,
                    request,
                    ct);
                if (!string.Equals(reclaimed.Status, "claimed", StringComparison.OrdinalIgnoreCase)
                    || reclaimed.Attempt is null
                    || reclaimed.Lease is null)
                {
                    PersistAuthority(clearPendingReClaim: true);
                    _log(
                        $"review lease re-claim refused attempt={previous.AttemptId} " +
                        $"scope={context} status={reclaimed.Status} " +
                        $"reason={reclaimed.Message ?? "none"}");
                    return false;
                }
                if (!string.Equals(
                        reclaimed.Attempt.SubjectId,
                        _authority.Claim.Subject!.SubjectId,
                        StringComparison.Ordinal))
                {
                    PersistAuthority(clearPendingReClaim: true);
                    _log(
                        $"review lease re-claim rejected attempt={previous.AttemptId} scope={context}: " +
                        $"server subject {reclaimed.Attempt.SubjectId} is not the running " +
                        $"subject {_authority.Claim.Subject!.SubjectId}");
                    return false;
                }

                _authority.Rebind(reclaimed.Attempt, reclaimed.Lease);
                PersistAuthority(clearPendingReClaim: true);
                _log(
                    $"review lease re-claimed attempt={previous.AttemptId} scope={context} " +
                    $"previousFence={previous.Fence} fence={reclaimed.Lease.Fence} " +
                    $"after HTTP {refusal?.StatusCode.ToString() ?? "transport"} " +
                    $"{refusal?.ErrorCode ?? "none"}; running worker and workspace kept");
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (IsDefinitiveStaleGenerationReplayMiss(request, exception))
                {
                    var staleRequest = request;
                    var replayMiss = (TaskServerException)exception;
                    request = CreateReClaimRequest(previous, _client.RunnerInstanceId);
                    // The old generation's exact delivery was definitively not
                    // committed. Replace it durably before the first current-
                    // generation byte is sent, preserving crash replay safety.
                    PersistPendingReClaim(request);
                    submissionAttempt = 0;
                    _log(
                        $"review lease re-claim replay missed for stale daemon generation " +
                        $"attempt={previous.AttemptId} scope={context} " +
                        $"staleInstance={staleRequest.InstanceId} " +
                        $"currentInstance={request.InstanceId} " +
                        $"status={replayMiss.StatusCode} " +
                        $"code={replayMiss.ErrorCode}; " +
                        $"durably rotated idempotencyKey={request.IdempotencyKey} and retrying");
                    continue;
                }

                if (!IsAmbiguousAuthorityMutation(exception))
                {
                    PersistAuthority(clearPendingReClaim: true);
                    _log(
                        $"review lease re-claim failed attempt={previous.AttemptId} " +
                        $"scope={context}: {exception.Message}");
                    return false;
                }

                var delay = AuthorityRetryDelayOverride?.Invoke(submissionAttempt)
                            ?? TaskServerConnectivityMonitor.RetryDelay(
                                _options.PollSeconds,
                                submissionAttempt);
                _log(
                    $"review lease re-claim response ambiguous attempt={previous.AttemptId} " +
                    $"scope={context} submissionAttempts={submissionAttempt} " +
                    $"idempotencyKey={request.IdempotencyKey} " +
                    $"retryInMs={(long)delay.TotalMilliseconds}: {exception.Message}");
                await Task.Delay(delay, ct);
            }
        }
    }

    private ReviewReClaimRequest CreateReClaimRequest(
        ReviewLeaseDto previous,
        string instanceId)
        => new(
            previous.ExecutorId,
            instanceId,
            previous.LeaseId,
            previous.Fence,
            $"review-reclaim:{previous.AttemptId}:{previous.Fence}:{instanceId}",
            _options.TtlSeconds);

    private bool IsDefinitiveStaleGenerationReplayMiss(
        ReviewReClaimRequest request,
        Exception exception)
    {
        if (string.Equals(
                request.InstanceId,
                _client.RunnerInstanceId,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (exception is not TaskServerException { StatusCode: 409 } taskServer)
            return false;
        return string.Equals(
                   taskServer.ErrorCode,
                   "runner-instance-stale",
                   StringComparison.OrdinalIgnoreCase)
               || string.Equals(
                   taskServer.ErrorCode,
                   "review-executor-not-registered",
                   StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A takeover is only legitimate while this host still owns the work: either
    /// the detached worker runs or it left a durable result to deliver.
    /// </summary>
    private bool WorkerStillLive()
    {
        PersistedReviewSlot slot;
        lock (_slotGate) slot = _slot;
        return DurableReviewProcess.HasCompleted(slot)
               || DurableReviewProcess.VerifyLive(slot, out _);
    }

    /// <summary>
    /// Buys the handed-off lease enough runway to survive the restart window.
    /// The Task Server clamps the request to its own ceiling.
    /// </summary>
    private async Task ExtendLeaseForHandoffAsync(string attemptId)
    {
        await _authorityOperationGate.WaitAsync(CancellationToken.None);
        try
        {
            ThrowIfAuthorityLost();
            await RenewOnceAsync(_options.HandoffLeaseTtlSeconds, CancellationToken.None,
                exactContainerAuthority: WorkContainerResultSpool.For(_slot).OwnsAttempt);
            _log(
                $"review handoff lease extended attempt={attemptId} " +
                $"fence={_authority.Lease.Fence} " +
                $"requestedTtlSeconds={_options.HandoffLeaseTtlSeconds} " +
                $"expiresAt={_authority.Lease.ExpiresAt:O}");
        }
        catch (Exception exception) when (!AuthorityLost)
        {
            _log(
                $"review handoff lease extension failed attempt={attemptId}: {exception.Message}; " +
                "the replacement instance verifies and re-claims on adoption");
        }
        finally
        {
            _authorityOperationGate.Release();
        }
    }

    private async Task HandOffAsync(ReviewAttemptDto attempt)
    {
        await ExtendLeaseForHandoffAsync(attempt.AttemptId);
        PersistedReviewSlot currentSlot;
        lock (_slotGate) currentSlot = _slot;
        SaveSlot(currentSlot with { Phase = "handed-off" });
        _log(
            $"review daemon handoff attempt={attempt.AttemptId} fence={_authority.Lease.Fence} " +
            $"pid={currentSlot.ProcessId}; detached worker left running for replacement adoption");
    }

    private static bool IsAmbiguousAuthorityMutation(Exception exception)
    {
        if (exception is HttpRequestException or TaskCanceledException) return true;
        var taskServer = exception as TaskServerException;
        return ReviewLeaseRecoveryPolicy.Decide(
                taskServer?.StatusCode,
                taskServer?.ErrorCode,
                transportFailure: false)
            == ReviewLeaseRecoveryAction.RetryLater;
    }

    private static bool SameAuthority(ReviewLeaseDto left, ReviewLeaseDto right)
        => string.Equals(left.ExecutorId, right.ExecutorId, StringComparison.Ordinal)
           && string.Equals(left.InstanceId, right.InstanceId, StringComparison.Ordinal)
           && string.Equals(left.LeaseId, right.LeaseId, StringComparison.Ordinal)
           && left.Fence == right.Fence
           && left.AuthorityEpoch == right.AuthorityEpoch;

    private static string LostWorkSummary(PersistedReviewSlot slot, string reason)
    {
        var progress = DurableReviewProcess.Attach(slot).ReadProgress();
        var completed = progress?.CompletedStepIds.Count ?? 0;
        var planned = slot.Claim.Subject?.Plan.Commands.Count ?? 0;
        var seconds = progress?.CompletedCommandSeconds ?? 0;
        var steps = completed == 0
            ? "none"
            : string.Join(", ", progress!.CompletedStepIds);
        return
            $"The replacement daemon could not adopt or relaunch the persisted review process: {reason}. " +
            $"Lost work extent: {completed} of {planned} review commands completed " +
            $"({seconds:0.###} command-seconds; steps: {steps}). " +
            "The immutable subject must be retried because no unproven process may retain review authority.";
    }

    private static string ExecutionSummary(ReviewExecutionEvidence evidence, ReviewPlanDto? plan)
    {
        var measurements = ReviewMeasurementPolicy.Summary(plan, evidence.Verdicts);
        var skipped = plan?.SkippedAspects is { Count: > 0 }
            ? " Skipped aspects: " + string.Join("; ", plan.SkippedAspects.Select(item =>
                $"{item.Aspect} ({item.Reason})"))
            : string.Empty;
        return (measurements.Length > 0 ? measurements : $"Remote Review ended as {evidence.Outcome}; no aspect measurement was recorded.") + skipped;
    }

    private static ReviewExecutionEvidence InfrastructureEvidence(
        RemoteReviewWorkspace workspace,
        ReviewSubjectDto subject,
        string workspaceNamespace,
        string classification)
    {
        var repositoryId = classification == "RepositoryMismatch" ? "unknown" : subject.RepositoryId;
        var actualHead = classification == "ShaMismatch" ? "unknown" : subject.ExpectedResultSha;
        var dirtyBefore = classification == "DirtyBefore";
        var proof = new ReviewWorkspaceProofDto(
            repositoryId,
            subject.ExpectedResultSha,
            actualHead,
            "unknown",
            dirtyBefore,
            false,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(workspace.AttemptRoot))).ToLowerInvariant(),
            workspaceNamespace);
        return new ReviewExecutionEvidence("ReviewInfra", proof, [], [], []);
    }

    /// <summary>
    /// The capability a failure drains. AGT-3077: a private subject whose
    /// snapshot could not be fetched points at its scoped read credential,
    /// not at this host's repository access, so it re-proves that one key
    /// (<paramref name="repositoryReadKey"/>) instead of pausing the executor
    /// for every project.
    /// </summary>
    internal static string? FailedCapability(
        string classification,
        ReviewSubjectDto? subject,
        out string? repositoryReadKey)
    {
        repositoryReadKey = classification == "SnapshotUnavailable" && subject is not null
            ? ReviewRepositoryAccessPolicy.RequiredCapability(subject.Plan, subject.RepositoryUrl)
            : null;
        return repositoryReadKey is null ? CapabilityFor(classification) : null;
    }

    private static string? CapabilityFor(string classification)
        => classification switch
        {
            "SnapshotUnavailable" or "RepositoryMismatch" or "ShaMismatch"
                => CapabilityProtocol.RepositoryAccess,
            "PreparationFailed" => ReviewCapabilities.DependencyPreparation,
            "ToolUnavailable" => ReviewCapabilities.SemanticReview,
            ReviewCheckoutReadPolicy.FailureClassification => ReviewCapabilities.CodexCheckoutRead,
            "VisionUnavailable" => CapabilityProtocol.Vision,
            "DiskFull" => CapabilityProtocol.Disk,
            "LeaseAuthorityInvalid" => CapabilityProtocol.LeaseAuthority,
            _ => null,
        };

    private static void ValidateClaim(ReviewClaimResponse claim)
    {
        if (claim.Attempt is null || claim.Subject is null || claim.Lease is null)
            throw new ArgumentException(
                "Claim must contain an attempt, immutable subject, and review lease.",
                nameof(claim));
        if (!ReviewLibraryStepPolicy.ValidPlan(
                claim.Subject.Plan, claim.Subject.ExpectedResultSha))
            throw new ArgumentException(
                "Claim contains an unsupported review-library step or a changed step digest.",
                nameof(claim));
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }
}
