using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using System.Net;
using System.Net.Http.Json;
using AgentRunner.WorkContainers;
using System.Net.Http;
using System.Collections.Concurrent;

namespace AgentRunner;

/// <summary>
/// Continuously fills a bounded set of host slots from the Task Server's
/// assignment-aware claim endpoint. Each claim already owns a fenced lease and
/// is executed in its own linked git worktree by <see cref="RemoteTaskRunner"/>.
///
/// <para>
/// The daemon is long-lived and the Task Server is reached over a link that is
/// expected to blip (the backend restarts on deploy; a reverse tunnel drops). A
/// blip must never churn the daemon: detached workers can survive a planned
/// handoff, but repeated main-process exits would interrupt heartbeats and delay
/// output delivery. Transient connectivity faults are therefore absorbed here
/// (retry with backoff) instead of bubbling up to the fatal exit-4 handler.
/// </para>
/// </summary>
public sealed class RemoteRunnerDaemon
{
    private static readonly TimeSpan OrphanCliMaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan SlotFlushTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AuxiliaryShutdownTimeout = TimeSpan.FromSeconds(40);
    private const string HostPermitReleaseFailed = "the exact local slot could not be released";

    private readonly RunnerOptions _options;
    private readonly TaskServerClient _client;
    private readonly Action<string> _log;
    private readonly CodexResultsWriteCheck _resultsWrite;
    private readonly OneShotClaimRouteObservation _oneShotClaimRoute = new();
    private readonly Func<int, TaskServerConnectivitySnapshot?, HostTelemetrySample?>? _telemetryProbe;

    // Test seams for the host-local admission facts. Production leaves them unset
    // and reads the host; telemetry uses the constructor's telemetryProbe.
    internal TimeProvider AdmissionClock { get; init; } = TimeProvider.System;

    /// <summary>Clock of the startup authority-deadline watch over persisted coding slots.</summary>
    internal TimeProvider AuthorityClock { get; init; } = TimeProvider.System;
    internal Func<double>? AdmissionRoleQuotaProbe { get; init; }
    internal Func<HostDiskPressureDecision>? AdmissionDiskProbe { get; init; }
    internal Func<WorkerResourceEnvelope>? AdmissionEnvelopeProbe { get; init; }
    internal Func<IReadOnlyList<WorkerMemoryPressure>>? AdmissionWorkerPressureProbe { get; init; }

    /// <param name="telemetryProbe">
    /// Test seam: replaces the host sampler so load-gate behaviour is
    /// deterministic. Production passes null and samples the host.
    /// </param>
    public RemoteRunnerDaemon(RunnerOptions options, TaskServerClient client, Action<string> log,
        Func<int, TaskServerConnectivitySnapshot?, HostTelemetrySample?>? telemetryProbe = null)
    {
        _options = options;
        _client = client;
        _log = log;
        _resultsWrite = new CodexResultsWriteCheck(options, log);
        _telemetryProbe = telemetryProbe;
    }

    /// <summary>
    /// A fault that means "the Task Server is momentarily unreachable or unwell",
    /// not "this runner is misconfigured": transport failures, HttpClient timeouts,
    /// and server-side (5xx) replies. These are retried; anything else - a 4xx that
    /// signals a real client/protocol problem, or an unexpected exception - is left
    /// to propagate so it is not silently masked.
    /// </summary>
    internal static bool IsTransientServerFault(Exception ex) => ex switch
    {
        HttpRequestException => true,
        TaskCanceledException => true, // HttpClient request timeout (shutdown is checked separately by callers)
        TaskServerException tse => tse.StatusCode >= 500,
        _ => false,
    };

    /// <summary>
    /// Run a Task Server call, absorbing transient connectivity faults with a
    /// bounded backoff until it succeeds or shutdown is requested. Used for the
    /// one-time startup calls so a server that is briefly down at boot no longer
    /// costs a fatal exit and a systemd restart cycle.
    /// </summary>
    private async Task<T> WithServerRetryAsync<T>(
        string what,
        Func<Task<T>> call,
        TaskServerConnectivityMonitor connectivity,
        Func<int> activeSlots,
        CancellationToken shutdown)
    {
        for (var attempt = 1; ; attempt++)
        {
            shutdown.ThrowIfCancellationRequested();
            try
            {
                var result = await call();
                connectivity.RecordSuccess(DateTime.UtcNow, what);
                return result;
            }
            catch (Exception ex) when (IsTransientServerFault(ex) && !shutdown.IsCancellationRequested)
            {
                var delay = TaskServerConnectivityMonitor.RetryDelay(_options.PollSeconds, attempt);
                connectivity.RecordFailure(DateTime.UtcNow, what, ex, delay, activeSlots());
                await Task.Delay(delay, shutdown);
            }
        }
    }

    public async Task RunAsync(CancellationToken shutdown)
    {
        await using var idleWatchdog = new DaemonIdleWatchdog(
            _log,
            TimeSpan.FromMinutes(_options.IdleWatchdogMinutes));
        using var daemonStop = CancellationTokenSource.CreateLinkedTokenSource(
            shutdown,
            idleWatchdog.AbortToken);
        shutdown = daemonStop.Token;
        using var claimAcknowledgement = new DaemonClaimAcknowledgement(shutdown, _log);
        var connectivity = new TaskServerConnectivityMonitor(_log);
        var state = new RunnerStateStore(_options.StateDir);
        var preparationCopies = new RunnerPreparationCopies(_options, state, _log,
            RunnerPreparationCopies.ResolveLegacyPilotCacheRoot());
        var cleanContexts = new RunnerCleanContexts(TaskCleanContextStore.ResolveRoot(), state.LoadAll, _log);
        preparationCopies.Sweep(startup: true);
        var hostJournal = new HostOrchestratorJournal(
            Path.Combine(_options.StateDir, "host-orchestrator.json"));
        Task<string> RegisterAsync(CancellationToken ct)
        {
            var journal = _client.UsesHostOrchestrator ? hostJournal.Snapshot() : [];
            var slots = state.LoadAll().Where(slot => !journal.Any(item => item.IsForTask(slot.TaskKey)
                && (!CanOwnPermit(item) || !item.Matches(slot) || item.HoldReason is not null)));
            return _client.RegisterAsync(_options.RunnerName, "service", ct,
                RunnerActiveAttemptReporter.Coding(slots));
        }
        if (!_options.HostAdapter
            && CodingDrainGuard.ReadRequest(_options.StateDir) is { } startupDrain
            && state.LoadAll().Count == 0
            && hostJournal.RecoverAcceptedWork().Count == 0)
        {
            CodingDrainGuard.Acknowledge(_options.StateDir, startupDrain, 0);
            _log("coding daemon drained before Task Server registration");
            return;
        }
        var persistedAtStartup = state.LoadAll();
        var journalAtStartup = hostJournal.Snapshot();
        using var startupAuthorityWatch = CancellationTokenSource.CreateLinkedTokenSource(
            shutdown);
        var startupAuthorityTasks = persistedAtStartup
            .Where(slot => !journalAtStartup.Any(item => IsPendingSlot(item, slot)))
            .Where(slot => !RemoteTaskRunner.HasTerminalDelivery(slot))
            .Select(slot => EnforcePersistedAuthorityDeadlineAsync(
                slot,
                state,
                startupAuthorityWatch.Token))
            .ToArray();

        using var containerAuthorityWatch = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var containerWatchers = persistedAtStartup
            .Where(slot => WorkContainerResultSpool.For(slot).IsPending)
            .Select(slot => WorkContainerExecutor.WatchUnadoptedAsync(_options.StateDir, WorkResultOwner.From(slot),
                slot.BaseSha, slot.WorkerDirectory, slot.Lease.ExpiresAt,
                TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatSeconds)),
                _log, containerAuthorityWatch.Token, () => _client.CreatePersistedGitCredentialSource(slot)))
            .ToArray();

        var envelopeAvailable = WorkerCgroup.AnnounceEnvelope(
            _options,
            persistedAtStartup.Select(slot => slot.WorkerDirectory),
            StraySweepContextFor(persistedAtStartup),
            "detached workers",
            _log);
        var dedicated = _options is { Role: "coding", PostMergeEnabled: true, PostMergeDedicated: true };
        var delegated = envelopeAvailable
            || dedicated && !_options.WorkerEnvelopeEnabled && PostMergeEnvelopeProbe.TestEnvelopeKind() == "worker";
        _options.CheckContainer = PostMergeContainer.Detect(delegated, dedicated, out var cleanupRefusal);
        var postMergeAvailable = envelopeAvailable || _options.CheckContainer is not null;
        if (!postMergeAvailable)
            _client.PostMergeEnvelopeRefusal = cleanupRefusal
                ?? AgentStudio.TaskServer.Contracts.PostMergeClaimProtocol.EnvelopeUnavailable;
        string clientId;
        try
        {
            clientId = await WithServerRetryAsync(
                "runner registration",
                () => RegisterAsync(shutdown),
                connectivity,
                () => 0,
                shutdown);
        }
        finally
        {
            await containerAuthorityWatch.CancelAsync();
            await Task.WhenAll(containerWatchers);
        }
        _log(
            $"authenticated daemon '{_options.RunnerName}' with attribution '{clientId}'; " +
            $"slots={_client.HostMaxParallelism} " +
            $"admission={(_client.UsesHostOrchestrator ? "host-permits" : "claims")}");
        var handoffRecovery = new DurableHandoffRecovery(_options, _client, _log);
        var resultPushOutbox = new MonolithResultPushOutbox(_options, _client, _log);

        var inventory = new RunnerProcessInventoryTracker();
        var active = new List<ActiveSlot>();
        var teamMembers = new TeamMemberLeaseRunner(_options, _client, _log);
        var teamMemberSlots = 0;
        var recoveredHostWork = _client.UsesHostOrchestrator ? journalAtStartup : [];
        int OccupiedCodingSlots()
            => active.Count + teamMemberSlots + (_client.UsesHostOrchestrator
                ? hostJournal.Snapshot().Count(item => item.Phase == "running"
                    && !active.Any(slot => slot.Permit is { } permit && item.Matches(permit)))
                : 0);
        var startupOutboxes = CodingFinalizationReconciler.OpenOutboxes(_options, _client);
        foreach (var persisted in state.LoadAll())
        {
            var work = recoveredHostWork.FirstOrDefault(item => item.IsForTask(persisted.TaskKey));
            if (work is not null && (!CanOwnPermit(work) || !work.Matches(persisted)
                                     || work.Phase == "queued"))
            {
                HoldHostPermit(hostJournal, work, "local slot and permit ownership could not be matched");
                continue;
            }
            var taskRunner = new RemoteTaskRunner(_options, _client, _log, state, inventory, hostJournal)
            { SandboxFailed = _resultsWrite.Revoke };
            if (work is { Settled: true })
            {
                await taskRunner.ReleaseSettledAsync(persisted, "host journal records central settlement");
                hostJournal.Complete(work.Acceptance);
                continue;
            }

            if (work?.HoldReason is { } reason && reason != HostPermitReleaseFailed)
                continue;

            var container = WorkContainerResultSpool.For(persisted);
            var slot = container.OwnsAttempt ? persisted : await RecoverLaunchingIdentityAsync(persisted, state);
            var observation = DurableAgentProcess.InspectForReattach(slot);
            var recoveryDetail = container.OwnsAttempt ? "persisted container custody" : observation.Detail;
            if (work is { SlotPending: true })
            {
                if (!IsPendingSlot(work, slot) || observation.Result is not null || observation.IsLive)
                    HoldHostPermit(hostJournal, work, "worker evidence conflicts with the pending slot handoff");
                continue;
            }

            _client.RestoreRunAuthority(slot.TaskKey, slot.RunId, slot.LeaseInstanceId, slot.Lease);
            if (CodingFinalizationReconciler.OutboxFor(slot, startupOutboxes) is { } outbox
                && DurableHandoffRecovery.OwnsFinalization(outbox))
            {
                _log($"coding-slot-reconciliation scope=startup task={slot.TaskKey} attempt={slot.AttemptId} outcome=outbox-owned");
                continue;
            }

            var accepted = work?.Acceptance;
            if (accepted is not null)
                _client.RestoreHostWorkAuthority(accepted);
            if (RemoteTaskRunner.HasTerminalDelivery(slot) || observation.IsLive)
            {
                _log(
                    $"coding-slot-reconciliation scope=startup task={slot.TaskKey} " +
                    $"attempt={slot.AttemptId} outcome=reattached reason={recoveryDetail}");
                _log($"persisted attempt accepted task={slot.TaskKey} attempt={slot.AttemptId} " +
                     $"pid={slot.ProcessId} verification={recoveryDetail}");
                var execution = taskRunner.ReattachAsync(
                    slot,
                    CancellationToken.None,
                    shutdown);
                active.Add(new ActiveSlot(
                    slot.TaskKey,
                    accepted is null ? execution : RunAcceptedPermitAsync(hostJournal, accepted, execution),
                    accepted));
            }
            else
            {
                if (!await taskRunner.ReleaseDeadAsync(slot, observation.Detail))
                {
                    _log(
                        $"coding-slot-reconciliation scope=startup task={slot.TaskKey} " +
                        $"attempt={slot.AttemptId} outcome=retained reason=release-failed");
                    if (work is not null)
                    {
                        HoldHostPermit(hostJournal, work, HostPermitReleaseFailed);
                        continue;
                    }
                    throw new InvalidOperationException(
                        $"Dead attempt '{slot.AttemptId}' for task '{slot.TaskKey}' could not be released. " +
                        "Startup is fail-closed and retained the durable state for the next bounded systemd retry.");
                }
                _log(
                    $"coding-slot-reconciliation scope=startup task={slot.TaskKey} " +
                    $"attempt={slot.AttemptId} outcome=purged reason={observation.Detail}");
                if (accepted is not null)
                    hostJournal.Complete(accepted);
            }
        }
        startupAuthorityWatch.Cancel();
        foreach (var watcher in startupAuthorityTasks)
        {
            try { await watcher; }
            catch (OperationCanceledException) { }
        }
        if (active.Count > 0)
            _log($"recovered {active.Count} persisted slot(s); no replacement claim will use those slots");
        idleWatchdog.RecordActiveSlots(active.Count);
        var hostReconciliationRequired = false;
        if (_client.UsesHostOrchestrator && hostJournal.RecoverAcceptedWork().Count > 0)
        {
            await WithServerRetryAsync<object?>(
                "host recovery report",
                async () =>
                {
                    var recoveryReport = hostJournal.PrepareReport(
                        _options.RunnerId,
                        _options.Hostname,
                        _client.RunnerInstanceId,
                        _client.HostMaxParallelism,
                        [new HostCapabilityDto("post-worktree-containment", "ready", ObservedAt: DateTime.UtcNow)],
                        effectiveCapacity: OccupiedCodingSlots(),
                        occupiedCapacity: OccupiedCodingSlots());
                    var response = await _client.ReportHostAsync(recoveryReport, shutdown);
                    hostJournal.AcknowledgeReport(response.AcceptedSequence);
                    await RecoverHostPermitsAsync(
                        hostJournal, state, inventory, active, response.AcceptedSequence,
                        reconcileAttachedAndQueued: true, shutdown);
                    return null;
                },
                connectivity,
                () => active.Count,
                shutdown);
        }
        var nextPermitRecovery = DateTime.UtcNow.AddMinutes(1);
        await handoffRecovery.RecoverAllAsync(shutdown, state.LoadAll());
        await resultPushOutbox.ReplayAsync(shutdown);

        // Recover heartbeats before the potentially slow fallback-remote probe.
        // This startup result is host diagnostics only. Delivery admission is
        // decided by the repository-specific preflight before each project can
        // receive a lease.
        var gitCapability = await GitPushProbe.RunAsync(_options, _log, shutdown);
        if (!string.IsNullOrWhiteSpace(_options.WorkspaceGitRemote))
        {
            try
            {
                var workspaceBinding = new RepositoryAccessBinding(
                    "workspace", _options.WorkspaceGitRemote, _options.WorkspaceGitRequiresPush);
                var workspaceProof = await RepositoryAccessRenewal.ProbeBindingsAsync(
                    [workspaceBinding], new PlatformRepositoryGitProof(_ => null, _options.WorkDir), shutdown);
                var proof = workspaceProof.Proofs[0];
                _log($"runner-workspace-git-access status={proof.Status} fetch={proof.FetchVerified} push={proof.PushVerified}");
                gitCapability = GitPushProbe.WithWorkspaceProof(gitCapability, proof);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log($"runner-workspace-git-access status=unverified error={ex.GetType().Name}");
                gitCapability = new GitPushProbeResult(GitPushProbe.ReadOnly,
                    "Workspace repository access could not be verified. Check the exact configured origin and host transport.");
            }
        }
        await WithServerRetryAsync<object?>(
            "git-capability report",
            async () =>
            {
                await _client.ReportGitCapabilityAsync(clientId, new RunnerGitCapabilityRequest(
                    gitCapability.Status, gitCapability.Detail, DateTime.UtcNow), shutdown);
                return null;
            },
            connectivity,
            () => active.Count,
            shutdown);
        _log($"runner-git-capability status={gitCapability.Status} detail={gitCapability.Detail}");
        if (!gitCapability.CanPush)
            _log("Configured fallback Git remote is read-only; project claims remain eligible and are gated by their own delivery preflight.");
        var providerAuthChecks = await Task.WhenAll(
            RunnerCapabilityProbe.CodingCliBinaries(_options)
                .GroupBy(item => item.Binary, StringComparer.Ordinal)
                .Select(async group =>
                {
                    var status = await ProviderAuthProbe.Shared.RefreshAsync(group.Key, shutdown);
                    return (Binary: group.Key, Status: status);
                }));
        foreach (var check in providerAuthChecks)
        {
            var logStatus = check.Status.IsReady ? "ok" : check.Status.Status;
            _log(
                $"runner-provider-auth status={logStatus} binary={check.Binary} " +
                $"detail={check.Status.Detail}");
        }
        // Run process cleanup after startup reconciliation and reuse the hourly build-node cadence.
        var nextProcessSweep = DateTime.MinValue;
        void SweepProcessesIfDue()
        {
            if (DateTime.UtcNow < nextProcessSweep) return;
            nextProcessSweep = DateTime.UtcNow.Add(BuildNodeSweep.Interval);
            try
            {
                var tracked = inventory.Snapshot().Processes;
                var protectedPaths = tracked.Select(process => process.Cwd)
                    .Concat(state.LoadAll().SelectMany(slot => new[] { slot.WorktreePath, slot.WorkerDirectory }))
                    .ToArray();
                BuildNodeSweep.Run(tracked.Select(process => process.Pid), protectedPaths, _log);
                CliProcessReaper.RecordExternalReap(CliOrphanSweep.Sweep(
                    [_options.WorkDir], OrphanCliMaxAge, _log, protectedPaths));
            }
            catch (Exception exception)
            {
                _log($"coding process sweep failed; retrying next interval: {exception.Message}");
            }
        }
        SweepProcessesIfDue();
        await using var modelProbes = new ModelAcceptanceProbeRefresh(_options, _log, shutdown);
        var capabilityGeneration = DateTime.UtcNow.Ticks;
        cleanContexts.Sweep(DateTimeOffset.UtcNow, shutdown);
        var telemetry = new HostTelemetrySampler(_options, preparationCopyBytes: () => preparationCopies.Bytes,
            cleanContextUsage: () => cleanContexts.Usage, log: _log);
        // Claim admission and salvage deletion share this gate. A claim is
        // protected from the server mutation until its card is visible here.
        var salvageAdmissionGate = new SemaphoreSlim(1, 1);
        var admittedCardKeys = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        foreach (var slot in active.Where(slot => slot.TaskKey is not null))
            admittedCardKeys.TryAdd(slot.TaskKey!, 0);
        // AGT-2999: the coding host owns its salvage store. The sweep runs on its
        // own timer. Deletion and claim admission meet only at the final boundary.
        string[] ProtectedTaskKeys() => ActiveTaskKeys(inventory.Snapshot(), state)
            .Concat(admittedCardKeys.Keys)
            .Concat(hostJournal.RecoverAcceptedWork().Select(accepted => accepted.Task.TaskKey))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var worktreeRetention = new RunnerWorktreeRetention(_options, _client,
            ProtectedTaskKeys, salvageAdmissionGate, _log);
        var salvage = _options.Role == "coding" && !string.IsNullOrWhiteSpace(_options.SalvageDir)
            ? new SalvageRetentionSweeper(
                _options,
                new TaskServerSalvageCardDirectory(_client),
                new GitSalvageRefStore(_options),
                ProtectedTaskKeys,
                _log,
                runAdmissionGate: salvageAdmissionGate,
                worktreeSweep: worktreeRetention.SweepOnceAsync,
                repositoryMaintenance: new SharedRepositoryMaintenance(_options, _log).SweepOnceAsync)
            : null;
        using var auxiliaryStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var modelCalls = _client.CanDeliverCodexCalls
            ? new CodexCallDelivery(_options.StateDir, _options.RunnerId, _client.SendCodexCallBatchAsync, _log)
                .RunAsync(auxiliaryStop.Token)
            : Task.CompletedTask;
        var preparationSweep = preparationCopies.MonitorAsync(cleanContexts, auxiliaryStop.Token);
        var salvageSweep = salvage?.RunAsync(auxiliaryStop.Token) ?? Task.CompletedTask;
        HostTelemetrySample? latestTelemetry = null;
        // A forced sample feeds an admission decision: it is the probe's answer or
        // nothing, never an earlier sample. Unforced reads keep the last sample.
        HostTelemetrySample? TakeTelemetry(bool force = false)
        {
            try
            {
                latestTelemetry = force
                    ? _telemetryProbe is { } probe
                        ? probe(OccupiedCodingSlots(), connectivity.Snapshot)
                        : telemetry.SampleNow(OccupiedCodingSlots(), connectivity.Snapshot)
                    : (_telemetryProbe is { } dueProbe
                        ? dueProbe(OccupiedCodingSlots(), connectivity.Snapshot)
                        : telemetry.SampleIfDue(OccupiedCodingSlots(), connectivity.Snapshot)) ?? latestTelemetry;
                return latestTelemetry;
            }
            catch (Exception ex)
            {
                _log($"host-telemetry-sample-failed error={ex.GetType().Name} message={ex.Message}");
                return null;
            }
        }

        await using var workerPressure = WorkerPressureObserver.Start();
        IReadOnlyList<WorkerMemoryPressure> WorkerPressure()
            => AdmissionWorkerPressureProbe?.Invoke() ?? workerPressure.Current();

        TakeTelemetry();
        // AGT-4781: the gate starts on the threshold the client knows now (the
        // bootstrap value until Studio states the runner record's value) and
        // follows every later change before each admission decision.
        var loadGate = new RunnerLoadGate(
            _client.ClaimMaxLoadPerCore,
            TimeSpan.FromSeconds(_options.LoadGateSustainedSeconds));
        var loadGateThresholdSource = _client.ClaimMaxLoadPerCoreSource;
        _log($"claim-load-gate threshold={loadGate.Threshold:0.00} source={loadGateThresholdSource}");
        void ApplyClaimLoadThreshold()
        {
            var previous = loadGate.Threshold;
            var source = _client.ClaimMaxLoadPerCoreSource;
            if (!loadGate.SetThreshold(_client.ClaimMaxLoadPerCore) && source == loadGateThresholdSource) return;
            loadGateThresholdSource = source;
            _log($"claim-load-gate threshold={loadGate.Threshold:0.00} previous={previous:0.00} " +
                 $"source={source}; applied without a restart");
        }
        RunnerLoadGateDecision? lastLoadDecision = loadGate.Observe(
            latestTelemetry, AdmissionClock.GetUtcNow().UtcDateTime);
        // AGT-4234: memory closes claims next to the sustained load gate. The
        // snapshot names which of the two closed them, so the card's waiting
        // line and Operations show the memory facts instead of a load sentence.
        DateTime? memoryClosedSince = null;
        AgentStudio.TaskServer.Contracts.ClaimLoadGateDto? ClaimLoadGateSnapshot()
        {
            if (lastLoadDecision is not { } decision) return null;
            var memory = HostMemoryAdmission.Decide(latestTelemetry, WorkerPressure());
            var now = AdmissionClock.GetUtcNow().UtcDateTime;
            memoryClosedSince = memory.Closed ? memoryClosedSince ?? now : null;
            var memoryOnly = memory.Closed && !decision.Throttle;
            return ClaimGateSnapshot.WithMemory(new AgentStudio.TaskServer.Contracts.ClaimLoadGateDto(
                decision.Throttle || memory.Closed ? "closed" : "open",
                decision.LoadPerCore,
                loadGate.Threshold,
                decision.Throttle ? (long)decision.SustainedFor.TotalSeconds
                    : memoryOnly ? (long)(now - memoryClosedSince!.Value).TotalSeconds : 0,
                memoryOnly ? memoryClosedSince : decision.Since,
                active.Count,
                loadGateThresholdSource), decision.Throttle ? memory with { Reason = null } : memory);
        }
        // Chat sessions close with the daemon, after the chat drain below.
        await using var chatSessions = new RunnerChatSessions(_options, _log);
        var interactiveChat = new InteractiveChatAdmission(_options, _client, _log, chatSessions);
        var roleBudgetProbe = new ReviewPlaneBudgetProbe();
        var diskAdmission = new RunnerDiskAdmission(_options);
        var nextCapabilityAdvertisement = DateTime.MinValue;
        bool? admissionOpen = null;
        DateTime? lastAdmissionLogAt = null;
        RunnerClaimHoldDto? claimHold = null;

        (HostResourceAdmissionDecision Decision, HostTelemetrySample? Sample) CheckCodingCapacity(
            int occupied, bool sustainedLoad = false)
        {
            var quota = AdmissionRoleQuotaProbe?.Invoke() ?? roleBudgetProbe.ReadRoleQuotaCores();
            var disk = AdmissionDiskProbe?.Invoke() ?? diskAdmission.Observe();
            var sample = TakeTelemetry(force: true);
            var envelope = AdmissionEnvelopeProbe?.Invoke() ?? WorkerResourceEnvelope.FromOptions(_options);
            var now = AdmissionClock.GetUtcNow().UtcDateTime;
            var decision = HostAdmissionPolicy.DecideResources(
                sample, occupied + interactiveChat.HeavyCount, _client.HostMaxParallelism,
                loadGate.Threshold, envelope, quota, disk, isReview: false, now,
                declaredReviewSlots: _options.HostReviewSlots, workers: WorkerPressure());
            if (sustainedLoad && decision.HoldCode is null)
                decision = new(0, $"Sustained load gate closed at the {loadGate.Threshold:0.00} load/core threshold.",
                    decision.LoadPerCore, HoldCode: "host-load-gate");
            decision = HostAdmissionPolicy.ReservePostMergeCapacity(decision, _client.PostMergeReservation);

            if (decision.HoldCode != claimHold?.Code)
                nextCapabilityAdvertisement = DateTime.MinValue;
            claimHold = decision.HoldCode is { } code
                ? new(code, decision.Reason, claimHold?.Code == code ? claimHold.Since : now, now)
                : null;
            if (admissionOpen != decision.Admitted ||
                (!decision.Admitted && now - lastAdmissionLogAt >= TimeSpan.FromMinutes(5)))
            {
                admissionOpen = decision.Admitted;
                lastAdmissionLogAt = now;
                _log($"coding slot admission {(decision.Admitted ? "open" : "closed")}, " +
                     $"{decision.Reason}, occupiedSlots={occupied}");
            }
            return (decision, sample);
        }

        await _resultsWrite.RefreshIfDueAsync(AdmissionClock, shutdown);
        _resultsWrite.Changed();
        CheckCodingCapacity(OccupiedCodingSlots(), lastLoadDecision?.Throttle == true);
        // Read before taking the snapshot so a verdict arriving during the send
        // still triggers a fresh advertisement on the next claim poll.
        var advertisedModelSequence = RunnerModelAcceptanceProbe.Shared.Sequence;
        await CapabilityAdvertisementRecovery.ExecuteAsync(
            "capability advertisement",
            async ct =>
            {
                await _client.AdvertiseCapabilitiesAsync(
                    RunnerCapabilityProbe.Advertise(
                        _options,
                        gitCapability.CanPush,
                        gitCapability.CanPushWorkflows,
                        gitCapability.Detail,
                        connectivity: connectivity.Snapshot,
                        repositoryAccessRefusal: RepositoryCredentialRouting.AccessRefusal,
                        postMergeEnvelopeRefusal: _client.PostMergeEnvelopeRefusal,
                        postMergeAdmissionRefusal: _client.PostMergeAdmissionRefusal,
                        codexResultsWrite: _resultsWrite.Current),
                    RunnerCapabilityProbe.Telemetry(latestTelemetry, salvageStore: salvage?.Current,
                        claimLoadGate: ClaimLoadGateSnapshot(), oneShotClaimRoute: _oneShotClaimRoute.Current,
                        claimHold: claimHold),
                    capabilityGeneration,
                    ct);
            },
            async ct =>
            {
                _ = await RegisterAsync(ct);
            },
            connectivity,
            () => active.Count,
            _options.PollSeconds,
            TimeSpan.FromSeconds(_options.ServerRequestTimeoutSeconds),
            _log,
            shutdown);
        if (_options.Role == "coding") modelProbes.Start();
        if (!gitCapability.CanPush)
        {
            // Diagnosis only: read-only admission is already decided above, so a
            // server that rejects or does not mount the capability route must not
            // stop the daemon from coming up and recovering its slots.
            await CapabilityFailureReporter.TryReportAsync(
                _client,
                _log,
                AgentStudio.TaskServer.Contracts.CapabilityProtocol.GitPush,
                "GitPushUnavailable",
                gitCapability.Detail ?? "Git push probe failed.",
                $"startup-git-push:{_options.RunnerId}:{capabilityGeneration}",
                null,
                null,
                null,
                shutdown);
        }

        // A newly staged generation has a separate, empty attempt directory.
        // Keep auxiliary claim loops behind the same barrier as coding admission.
        while (_options.HostAdapter
               && HostRoleDrainControl.ReadRequest(_options.StateDir, "coding") is { Standby: true } standby)
        {
            idleWatchdog.RecordPollStarted();
            var occupied = Math.Max(active.Count, state.LoadAll().Count) + hostJournal.RecoverAcceptedWork().Count;
            HostRoleDrainControl.Acknowledge(_options.StateDir, "coding", standby, occupied);
            await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), shutdown);
        }

        var finalizationReconciler = new CodingFinalizationReconciler(
            _options,
            _client,
            state,
            _log);
        nextCapabilityAdvertisement = DateTime.UtcNow.AddMinutes(1);
        var consecutiveFaults = 0;
        var cliUpdateAttempted = false;
        var codingOccupancy = OccupiedCodingSlots();
        var interactivePoll = interactiveChat.PollAsync(auxiliaryStop.Token);
        using var postMergeStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var postMergePoll = _options.Role == "coding" && _options.PostMergeEnabled && postMergeAvailable
            ? PostMergeHostScheduler.RunForHostAsync(_options, _client,
                () => Volatile.Read(ref codingOccupancy)
                    + (_options.CheckContainer is null ? interactiveChat.HeavyCount : interactiveChat.ActiveCount),
                _log, postMergeStop.Token,
                () => HostMemoryAdmission.Decide(latestTelemetry, WorkerPressure()) is { Closed: true } memory ? memory.Detail : null)
            : Task.CompletedTask;
        var invocationPoll = ClaimedInvocationCapture.PollAsync(_options, _client, _log, auxiliaryStop.Token);
        var decisionPoll = new OrchestratorDecisionJobAdmission(_options, _client, _log).PollAsync(auxiliaryStop.Token);
        var oneShotPoll = new OneShotJobAdmission(_options, _client, _log, route: _oneShotClaimRoute).PollAsync(auxiliaryStop.Token);
        var repositoryProbePoll = new RunnerProjectRepositoryProbe(_options, _client,
            new PlatformRepositoryGitProof(_ => null, _options.StateDir), _log).PollAsync(
                _options.Role == "coding" && _client.SupportsHostPlacementObservation
                    ? new RunnerHostPlacementPublisher(_options, _client)
                    : null,
                auxiliaryStop.Token);
        var gitSetupPoll = new RunnerGitSetupAgent(_options, _client, _log).PollAsync(auxiliaryStop.Token);
        var sourceFactsPoll = new AgentRunner.SourceFacts.SourceFactsDemandSweep(
            _options,
            new AgentRunner.SourceFacts.SourceFactsProducer(
                _client, $"{_options.RunnerId}:{_client.RunnerInstanceId}", _log),
            _log).PollAsync(auxiliaryStop.Token);
        var quotaPoll = _options.HasServiceCredential
            ? new HostQuotaPoller(_client, _options, _log).PollAsync(auxiliaryStop.Token)
            : Task.CompletedTask;
        HostRoleDrainControl.Request? completedDrain = null;
        while (!shutdown.IsCancellationRequested)
        {
            // Release completed slots at the poll boundary, before choosing
            // between a team member and the next card.
            teamMemberSlots = teamMembers.OccupiedSlots;
            idleWatchdog.RecordActiveSlots(active.Count + teamMemberSlots);
            for (var i = active.Count - 1; i >= 0; i--)
            {
                if (!active[i].Execution.IsCompleted) continue;
                try { _log($"slot completed with exit code {await active[i].Execution}"); }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
                catch (Exception ex) { _log($"slot failed: {ex}"); }
                if (active[i].TaskKey is { } completedKey)
                    admittedCardKeys.TryRemove(completedKey, out _);
                active.RemoveAt(i);
            }
            idleWatchdog.RecordActiveSlots(active.Count + teamMemberSlots);
            Volatile.Write(ref codingOccupancy, OccupiedCodingSlots());
            SweepProcessesIfDue();

            try
            {
                await handoffRecovery.RecoverAllAsync(shutdown, state.LoadAll());
                await resultPushOutbox.ReplayAsync(shutdown);
                // AGT-2869: re-drive a finalization the Task Server was too busy
                // restarting to accept. This runs before the claim path so a
                // stranded delivery is always ahead of new work.
                var journalForRedrive = _client.UsesHostOrchestrator ? hostJournal.Snapshot() : [];
                var slotsForRedrive = journalForRedrive.Count > 0 ? state.LoadAll() : [];
                foreach (var redrive in await finalizationReconciler.DriveAsync(
                             active.Where(slot => slot.TaskKey is not null)
                                 .Select(slot => slot.TaskKey!)
                                 .Concat(journalForRedrive.Where(item => item.HoldReason is not null)
                                     .Select(item => item.Acceptance.Task.TaskKey))
                                 .ToArray(),
                             inventory,
                             shutdown))
                {
                    var permit = journalForRedrive.FirstOrDefault(item => item.IsForTask(redrive.TaskKey)
                        && item.HoldReason is null && slotsForRedrive.Any(item.Matches))?.Acceptance;
                    active.Add(new ActiveSlot(redrive.TaskKey, redrive.Execution, permit));
                    admittedCardKeys.TryAdd(redrive.TaskKey, 0);
                    idleWatchdog.RecordActiveSlots(active.Count + teamMemberSlots);
                }
                // AGT-4545: a run whose finalization left this host's authority
                // frees its permit. Pending, held and attached permits stay with
                // permit recovery.
                foreach (var item in hostJournal.Snapshot())
                    if (item.Phase == "running" && !item.SlotPending && item.HoldReason is null && !item.Settled
                        && !active.Any(slot => slot.Permit is { } permit && item.Matches(permit))
                        && !_client.HasAcceptedHostWork(item.Acceptance.Task.TaskKey))
                        hostJournal.Complete(item.Acceptance);
                Volatile.Write(ref codingOccupancy, OccupiedCodingSlots());
                // The migration marker is checked after every in-flight claim has
                // returned to this loop and after durable finalization recovery.
                // Acknowledgement is the barrier the host agent waits for.
                var drain = _options.HostAdapter ? null : CodingDrainGuard.ReadRequest(_options.StateDir);
                var hostDrain = _options.HostAdapter
                    ? HostRoleDrainControl.ReadRequest(_options.StateDir, "coding") : null;
                var draining = drain is not null || hostDrain is not null;
                if (draining)
                {
                    auxiliaryStop.Cancel();
                    var persisted = state.LoadAll();
                    var occupied = Math.Max(active.Count, persisted.Count) + teamMemberSlots
                                   + hostJournal.RecoverAcceptedWork().Count + (postMergePoll.IsCompleted ? 0 : 1);
                    if (drain is not null)
                        CodingDrainGuard.Acknowledge(_options.StateDir, drain, occupied);
                    if (hostDrain is not null && occupied != 0)
                        HostRoleDrainControl.Acknowledge(_options.StateDir, "coding", hostDrain, occupied);
                    if (occupied == 0)
                    {
                        completedDrain = hostDrain;
                        _log("coding daemon drained: no persisted attempts remain");
                        break;
                    }
                }
                var cliUpdate = draining ? null : await _client.GetCliUpdateAsync(shutdown);
                if (cliUpdate is not null)
                {
                    var advertised = RunnerCapabilityProbe.Advertise(
                        _options,
                        gitCapability.CanPush,
                        gitCapability.CanPushWorkflows,
                        gitCapability.Detail,
                        connectivity: connectivity.Snapshot);
                    var targetsInstalled = advertised.Any(item =>
                            item.Key == AgentStudio.TaskServer.Contracts.CapabilityProtocol.CliExecution("codex")
                            && item.Version == cliUpdate.CodexTargetVersion)
                        && advertised.Any(item =>
                            item.Key == AgentStudio.TaskServer.Contracts.CapabilityProtocol.CliExecution("claude")
                            && item.Version == cliUpdate.ClaudeTargetVersion)
                        && (cliUpdate.AgyTargetVersion is null || advertised.Any(item =>
                            item.Key == AgentStudio.TaskServer.Contracts.CapabilityProtocol.HostAgyInstallation
                            && item.Version == cliUpdate.AgyTargetVersion));
                    if (cliUpdate.State == AgentStudio.TaskServer.Contracts.CliUpdateStates.Upgrading && targetsInstalled)
                    {
                        await _client.RecordCliUpdateResultAsync(
                            AgentStudio.TaskServer.Contracts.CliUpdateStates.Probing,
                            "Replacement daemon found the requested CLI versions; login and model probes passed during staged activation.",
                            shutdown);
                        await _client.RecordCliUpdateResultAsync(
                            AgentStudio.TaskServer.Contracts.CliUpdateStates.Succeeded,
                            "Replacement daemon reported the requested CLI versions after version, login, and model probes.",
                            shutdown);
                        cliUpdateAttempted = false;
                    }
                    else if ((cliUpdate.State == AgentStudio.TaskServer.Contracts.CliUpdateStates.Ready
                              || cliUpdate.State == AgentStudio.TaskServer.Contracts.CliUpdateStates.Upgrading)
                             && OccupiedCodingSlots() == 0
                             && _options.Role == "coding"
                             && !cliUpdateAttempted)
                    {
                        cliUpdateAttempted = true;
                        if (cliUpdate.State == AgentStudio.TaskServer.Contracts.CliUpdateStates.Ready)
                            await _client.RecordCliUpdateResultAsync(
                                AgentStudio.TaskServer.Contracts.CliUpdateStates.Upgrading,
                                "Host is drained; starting the allowlisted pinned package update.",
                                shutdown);
                        List<string> arguments = ["-n", "/usr/local/sbin/agent-runner-deploy", "update-clis",
                            cliUpdate.CodexTargetVersion, cliUpdate.ClaudeTargetVersion];
                        if (cliUpdate.AgyTargetVersion is { } agyTarget)
                            arguments.Add($"agy={agyTarget}");
                        var update = await ProcessRunner.RunAsync("sudo", arguments, ct: shutdown);
                        if (!update.Success)
                        {
                            await _client.RecordCliUpdateResultAsync(
                                AgentStudio.TaskServer.Contracts.CliUpdateStates.Failed,
                                $"Allowlisted CLI update failed with exit {update.ExitCode}: {update.StdErr.Trim()}",
                                shutdown);
                        }
                    }
                    if (cliUpdate.State is AgentStudio.TaskServer.Contracts.CliUpdateStates.Cancelled
                        or AgentStudio.TaskServer.Contracts.CliUpdateStates.Failed)
                        cliUpdateAttempted = false;
                    if (cliUpdate.State is AgentStudio.TaskServer.Contracts.CliUpdateStates.Draining
                        or AgentStudio.TaskServer.Contracts.CliUpdateStates.Ready
                        or AgentStudio.TaskServer.Contracts.CliUpdateStates.Upgrading
                        or AgentStudio.TaskServer.Contracts.CliUpdateStates.Probing)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), shutdown);
                        continue;
                    }
                }
                await _resultsWrite.RefreshIfDueAsync(AdmissionClock, shutdown);
                if (_resultsWrite.Changed())
                    nextCapabilityAdvertisement = DateTime.MinValue;
                var modelSequence = RunnerModelAcceptanceProbe.Shared.Sequence;
                var refreshDue = DateTime.UtcNow >= nextCapabilityAdvertisement;
                if (refreshDue || modelSequence != advertisedModelSequence)
                {
                    // Publishing new evidence must not start another round of paid probes.
                    if (refreshDue)
                        await RunnerCapabilityProbe.RefreshDueCanariesAsync(_options, _client, _log, shutdown);
                    var capabilityTelemetry = TakeTelemetry();
                    var generation = ++capabilityGeneration;
                    await CapabilityAdvertisementRecovery.ExecuteAsync(
                        "capability advertisement",
                        ct => _client.AdvertiseCapabilitiesAsync(
                            RunnerCapabilityProbe.Advertise(
                                _options,
                                gitCapability.CanPush,
                                gitCapability.CanPushWorkflows,
                                gitCapability.Detail,
                                connectivity: connectivity.Snapshot,
                                repositoryAccessRefusal: RepositoryCredentialRouting.AccessRefusal,
                                postMergeEnvelopeRefusal: _client.PostMergeEnvelopeRefusal,
                                postMergeAdmissionRefusal: _client.PostMergeAdmissionRefusal,
                                codexResultsWrite: _resultsWrite.Current),
                            RunnerCapabilityProbe.Telemetry(capabilityTelemetry, salvageStore: salvage?.Current,
                                claimLoadGate: ClaimLoadGateSnapshot(), oneShotClaimRoute: _oneShotClaimRoute.Current,
                                claimHold: claimHold),
                            generation,
                            ct),
                        async ct =>
                        {
                            _ = await RegisterAsync(ct);
                        },
                        connectivity,
                        () => active.Count,
                        _options.PollSeconds,
                        TimeSpan.FromSeconds(_options.ServerRequestTimeoutSeconds),
                        _log,
                        shutdown);
                    advertisedModelSequence = modelSequence;
                    if (refreshDue)
                    {
                        if (_options.Role == "coding") modelProbes.Start();
                        nextCapabilityAdvertisement = DateTime.UtcNow.AddMinutes(1);
                    }
                }
                // Record the attempt before entering any claim-path HTTP call.
                // A request which never returns must still count as the last
                // observed poll for the independent stall deadline.
                idleWatchdog.RecordPollStarted();
                var claimedAny = false;
                ApplyClaimLoadThreshold();
                var loadDecision = loadGate.Observe(
                    TakeTelemetry(),
                    AdmissionClock.GetUtcNow().UtcDateTime);
                lastLoadDecision = loadDecision;
                if (loadDecision.EmitEvent || loadDecision.EmitOpenEvent)
                {
                    if (!draining)
                        CheckCodingCapacity(OccupiedCodingSlots(), loadDecision.Throttle);
                    var generation = ++capabilityGeneration;
                    await CapabilityAdvertisementRecovery.ExecuteAsync(
                        "claim load gate transition",
                        ct => _client.AdvertiseCapabilitiesAsync(
                            RunnerCapabilityProbe.Advertise(
                                _options, gitCapability.CanPush, gitCapability.CanPushWorkflows,
                                gitCapability.Detail, connectivity: connectivity.Snapshot,
                                repositoryAccessRefusal: RepositoryCredentialRouting.AccessRefusal,
                                postMergeEnvelopeRefusal: _client.PostMergeEnvelopeRefusal,
                                postMergeAdmissionRefusal: _client.PostMergeAdmissionRefusal,
                                codexResultsWrite: _resultsWrite.Current),
                            RunnerCapabilityProbe.Telemetry(latestTelemetry, salvageStore: salvage?.Current,
                                claimLoadGate: ClaimLoadGateSnapshot(), oneShotClaimRoute: _oneShotClaimRoute.Current,
                                claimHold: claimHold),
                            generation, ct),
                        async ct => { _ = await RegisterAsync(ct); },
                        connectivity, () => active.Count, _options.PollSeconds,
                        TimeSpan.FromSeconds(_options.ServerRequestTimeoutSeconds), _log, shutdown);
                    nextCapabilityAdvertisement = DateTime.UtcNow.AddMinutes(1);
                }
                if (loadDecision.EmitEvent)
                {
                    _log(
                        $"claim-load-gate closed loadPerCore={loadDecision.LoadPerCore:0.00} " +
                        $"threshold={loadGate.Threshold:0.00} source={loadGateThresholdSource} " +
                        $"sustainedSeconds={loadDecision.SustainedFor.TotalSeconds:0} activeSlots={active.Count}");
                    inventory.Report(new RunnerInvariantReport(
                        $"inv_{Guid.NewGuid():N}",
                        "load-invariant",
                        DateTime.UtcNow,
                        "claim-stopped",
                        $"Sustained load gate closed after load/core {loadDecision.LoadPerCore:0.00} remained high for {loadDecision.SustainedFor.TotalSeconds:0}s."));
                }
                if (loadDecision.EmitOpenEvent)
                {
                    inventory.Report(new RunnerInvariantReport(
                        $"inv_{Guid.NewGuid():N}",
                        "load-invariant",
                        DateTime.UtcNow,
                        "claim-resumed",
                        $"Sustained load gate reopened after {loadDecision.SustainedFor.TotalSeconds:0}s closed; load/core {loadDecision.LoadPerCore:0.00} is below {loadGate.Threshold:0.00}."));
                }
                // One lease covers all claim paths, including team members, host permits and preflight.
                // Publish occupancy before releasing it, including exceptional exits.
                using var codingClaim = _options.CheckContainer?.TryClaimCoding(
                    () => Volatile.Write(ref codingOccupancy, OccupiedCodingSlots()));
                if (_options.CheckContainer is not null && codingClaim is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), shutdown);
                    continue;
                }
                // The team member claim owns the free slot before a card can
                // claim it or start from an accepted host permit.
                if (!draining && !loadDecision.Throttle && teamMemberSlots == 0 && teamMembers.CanPoll
                    && CheckCodingCapacity(OccupiedCodingSlots()).Decision.Admitted)
                {
                    claimedAny = await claimAcknowledgement.WaitAsync("team member claim",
                        ct => teamMembers.TryStartAsync(ct, auxiliaryStop.Token));
                    if (claimedAny) teamMemberSlots = 1;
                    Volatile.Write(ref codingOccupancy, OccupiedCodingSlots());
                    idleWatchdog.RecordActiveSlots(active.Count + teamMemberSlots);
                }
                if (_client.UsesHostOrchestrator)
                {
                    var occupied = OccupiedCodingSlots();
                    var available = draining ? 0
                        : CheckCodingCapacity(occupied, loadDecision.Throttle).Decision.AvailableSlots;
                    var report = hostJournal.PrepareReport(
                        _options.RunnerId,
                        _options.Hostname,
                        _client.RunnerInstanceId,
                        _client.HostMaxParallelism,
                        [
                            new AgentStudio.TaskServer.Contracts.HostCapabilityDto(
                                "git-push",
                                gitCapability.CanPush ? "ready" : "faulted",
                                Reason: gitCapability.Detail,
                                ObservedAt: DateTime.UtcNow),
                            new AgentStudio.TaskServer.Contracts.HostCapabilityDto(
                                "post-worktree-containment",
                                "ready",
                                ObservedAt: DateTime.UtcNow),
                        ],
                        effectiveCapacity: occupied + available,
                        occupiedCapacity: occupied,
                        codingPlacement: _client.CodingPlacementReport());
                    var hostReport = await _client.ReportHostAsync(report, shutdown);
                    hostJournal.AcknowledgeReport(hostReport.AcceptedSequence);

                    if (hostReconciliationRequired || DateTime.UtcNow >= nextPermitRecovery)
                    {
                        await RecoverHostPermitsAsync(
                            hostJournal, state, inventory, active, hostReport.AcceptedSequence,
                            hostReconciliationRequired, shutdown);
                        hostReconciliationRequired = false;
                        nextPermitRecovery = DateTime.UtcNow.AddMinutes(1);
                        Volatile.Write(ref codingOccupancy, OccupiedCodingSlots());
                    }

                    var availableQueueSlots = Math.Max(
                        0,
                        InteractiveChatAdmission.FreeCodingSlots(
                            _client.HostMaxParallelism, OccupiedCodingSlots(),
                            interactiveChat.HeavyCount) - hostJournal.QueuedCount);
                    if (!draining && !loadDecision.Throttle && availableQueueSlots > 0)
                    {
                        var reserved = hostJournal.Snapshot();
                        var offerable = hostReport.AvailableWork.Where(permit =>
                            !reserved.Any(item => item.Acceptance.Task.TaskId == permit.Task.TaskId
                                                  || item.IsForTask(permit.Task.TaskKey)));
                        string? deferredPlacementProject = null;
                        foreach (var permit in offerable)
                        {
                            if (availableQueueSlots == 0) break;
                            if (permit.Task.ProjectId == deferredPlacementProject) continue;
                            availableQueueSlots--;
                            try
                            {
                                await salvageAdmissionGate.WaitAsync(shutdown);
                                try
                                {
                                    var (admission, _) = CheckCodingCapacity(
                                        OccupiedCodingSlots() + hostJournal.QueuedCount);
                                    if (!admission.Admitted) break;
                                    shutdown.ThrowIfCancellationRequested();
                                    var acceptance = await claimAcknowledgement.WaitAsync(
                                        "host permit", ct => _client.AcceptWorkPermitAsync(
                                            permit, hostReport.AcceptedSequence, hostReport.PolicyVersion, ct));
                                    hostJournal.Enqueue(acceptance);
                                    admittedCardKeys.TryAdd(acceptance.Task.TaskKey, 0);
                                    claimedAny = true;
                                    _log(
                                        $"accepted host permit {permit.PermitId} for " +
                                        $"{acceptance.Task.ProjectId}/{acceptance.Task.TaskKey}; " +
                                        $"queued={hostJournal.QueuedCount}, {admission.Reason}");
                                }
                                finally
                                {
                                    salvageAdmissionGate.Release();
                                }
                            }
                            catch (TaskServerException ex) when (ex.StatusCode == 409)
                            {
                                if (deferredPlacementProject is null
                                    && ex.ErrorCode is "warm-repository-preference" or "coding-placement-refused")
                                {
                                    deferredPlacementProject = permit.Task.ProjectId;
                                    availableQueueSlots++;
                                }
                                // Permit lists are snapshots shared across hosts.
                                // Losing an acceptance race is expected.
                                _log(
                                    $"host permit {permit.PermitId} was no longer claimable: {ex.Message}");
                            }
                        }
                    }
                }
                // The configured sustained gate keeps its claim stop; every claim,
                // permit acceptance and queued start below also needs a fresh
                // host-local admission decision.
                if (loadDecision.Throttle && !(draining && hostJournal.QueuedCount > 0))
                {
                    if (!_client.UsesHostOrchestrator)
                    {
                        CheckCodingCapacity(OccupiedCodingSlots(), sustainedLoad: true);
                        var inventorySnapshot = inventory.Snapshot();
                        var response = await _client.ClaimAsync(new RunnerClaimRequest(
                            _options.RunnerId, _options.RunnerName, _options.Hostname,
                            Environment.ProcessId, _options.BackendName, _options.TtlSeconds,
                            latestTelemetry,
                            AvailableSlots: 0,
                            ActiveSlots: active.Count + teamMemberSlots,
                            IdempotencyKey: $"load-gate:{_options.RunnerId}:{Guid.NewGuid():N}",
                            ActiveTaskKeys: ActiveTaskKeys(inventorySnapshot, state),
                            Inventory: inventorySnapshot), shutdown);
                        AcknowledgeInventory(inventory, inventorySnapshot, response);
                    }
                    codingClaim?.Dispose();
                    await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), shutdown);
                    consecutiveFaults = 0;
                    if (connectivity.RecordSuccess(DateTime.UtcNow, "claim poll"))
                    {
                        TakeTelemetry(force: true);
                        nextCapabilityAdvertisement = DateTime.MinValue;
                    }
                    continue;
                }
                while ((!draining || _client.UsesHostOrchestrator) && !shutdown.IsCancellationRequested)
                {
                    if (_client.UsesHostOrchestrator)
                    {
                        if (hostJournal.QueuedCount == 0) break;
                        var (admission, _) = CheckCodingCapacity(OccupiedCodingSlots());
                        if (!admission.Admitted) break;
                        shutdown.ThrowIfCancellationRequested();
                        var acceptance = hostJournal.TryStartNext();
                        if (acceptance is null) break;
                        claimedAny = true;
                        _log($"host permit {acceptance.PermitId} admitted for start, {admission.Reason}");
                        active.Add(StartHostPermit(hostJournal, state, inventory, acceptance, shutdown));
                        Volatile.Write(ref codingOccupancy, OccupiedCodingSlots());
                        idleWatchdog.RecordActiveSlots(active.Count + teamMemberSlots);
                        continue;
                    }

                    var inventorySnapshot = inventory.Snapshot();
                    var activeTaskKeys = ActiveTaskKeys(inventorySnapshot, state);
                    await salvageAdmissionGate.WaitAsync(shutdown);
                    try
                    {
                        var (admission, sample) = CheckCodingCapacity(OccupiedCodingSlots());
                        shutdown.ThrowIfCancellationRequested();
                        var claimRequest = new RunnerClaimRequest(
                            _options.RunnerId, _options.RunnerName, _options.Hostname,
                            Environment.ProcessId, _options.BackendName, _options.TtlSeconds,
                            sample,
                            AvailableSlots: admission.AvailableSlots,
                            ActiveSlots: active.Count + teamMemberSlots,
                            IdempotencyKey: $"claim:{_options.RunnerId}:{Guid.NewGuid():N}",
                            ActiveTaskKeys: activeTaskKeys,
                            Inventory: inventorySnapshot,
                            EnforcesWebAccess: true,
                            CodexResultsWrite: _resultsWrite.Current);
                        // Give an in-flight authority mutation a grace period to return its fence.
                        var claim = admission.Admitted
                            ? await ClaimWithProjectPreflightAsync(claimRequest,
                                () => (admission, sample) = CheckCodingCapacity(OccupiedCodingSlots()),
                                claimAcknowledgement, shutdown)
                            : await _client.ClaimAsync(claimRequest, shutdown);
                        AcknowledgeInventory(inventory, inventorySnapshot, claim);
                        if (!shutdown.IsCancellationRequested && claim.ReprobeCapabilities is { Count: > 0 })
                        {
                            await ProviderAuthReprobe.RefreshAsync(_options, claim.ReprobeCapabilities, _log, shutdown);
                            // Publish the forced verdict before the next claim poll,
                            // so retry-dispatch cannot bounce against stale memory.
                            nextCapabilityAdvertisement = DateTime.MinValue;
                        }
                        if (!admission.Admitted || claim.Status != RunnerClaimStatus.Claimed
                            || string.IsNullOrWhiteSpace(claim.TaskKey)
                            || claim.Lease is null)
                        {
                            if (claim.Status is RunnerClaimStatus.PreflightFailed or RunnerClaimStatus.Invalid)
                                _log($"claim refused status={claim.Status} project={claim.ProjectName ?? "unknown"} reason={claim.Message ?? "no detail"}");
                            break;
                        }

                        var taskRunner = new RemoteTaskRunner(
                            _options,
                            _client,
                            _log,
                            state,
                            inventory)
                        { SandboxFailed = _resultsWrite.Revoke };
                        if (shutdown.IsCancellationRequested)
                        {
                            var workspace = new GitWorkspace(
                                _options, claim.TaskKey, _log,
                                claim.ProjectId, claim.RepositoryUrl, claim.DefaultBranch,
                                sourceRunAttemptId: claim.RunId
                                    ?? claim.Lease.AttemptId
                                    ?? claim.Lease.LeaseId,
                                fencingToken: claim.Lease.FencingToken,
                                commitCoAuthor: claim.RunSpec?.CommitCoAuthor);
                            var slot = state.Create(
                                claim.TaskKey, claim.Lease, workspace.RepoPath,
                                claim.RunId, claim.LeaseInstanceId, claim.ProjectId,
                                claim.RepositoryUrl, claim.DefaultBranch, claim.TaskKind,
                                claim.RunSpec);
                            const string reason = "planned daemon shutdown completed an in-flight claim before worker start";
                            _log($"releasing claim completed during shutdown task={claim.TaskKey} lease={claim.Lease.LeaseId}");
                            using var releaseDeadline = new CancellationTokenSource(SlotFlushTimeout);
                            try
                            {
                                if (!await taskRunner.ReleaseDeadAsync(slot, reason, releaseDeadline.Token))
                                    _log($"shutdown could not release task={slot.TaskKey}; retained slot for startup recovery");
                            }
                            catch (OperationCanceledException) when (releaseDeadline.IsCancellationRequested)
                            {
                                _log($"shutdown skipped remaining lease release for task={slot.TaskKey}; retained slot for startup recovery");
                            }
                            break;
                        }

                        claimedAny = true;
                        _log($"claimed {claim.ProjectName}/{claim.TaskKey} using project cache {claim.ProjectId ?? "legacy fallback"} into slot {active.Count + 1}/{_client.HostMaxParallelism}, {admission.Reason}");
                        active.Add(new ActiveSlot(
                            claim.TaskKey,
                            taskRunner.RunClaimedAsync(
                                claim.TaskKey,
                                claim.Lease,
                                CancellationToken.None,
                                claim.ProjectId,
                                claim.RepositoryUrl,
                                claim.DefaultBranch,
                                claim.TaskKind,
                                claim.RunId,
                                claim.LeaseInstanceId,
                                // T0b: the card's execution spec. Null from a server
                                // that predates it - the runner then falls back to
                                // its RUNNER_CLI_* configuration as before.
                                claim.RunSpec,
                                shutdown,
                                claim.ContinuationBaseRef,
                                claim.ContinuationBaseSha,
                                claim.PreviousSession,
                                claim.MechanicalDelta,
                                claim.FreshRunReason,
                                claim.RequiredCapabilities,
                                claim.ContinuationBaseReason,
                                claimSubjectId: claim.JobId, physicalGrant: claim.PhysicalGrant)));
                        admittedCardKeys.TryAdd(claim.TaskKey, 0);
                        idleWatchdog.RecordActiveSlots(active.Count + teamMemberSlots);
                    }
                    finally
                    {
                        salvageAdmissionGate.Release();
                    }
                }

                codingClaim?.Dispose();
                if (!claimedAny)
                    await Task.Delay(TimeSpan.FromSeconds(_options.PollSeconds), shutdown);
                consecutiveFaults = 0;
                if (connectivity.RecordSuccess(DateTime.UtcNow, "claim poll"))
                {
                    TakeTelemetry(force: true);
                    nextCapabilityAdvertisement = DateTime.MinValue;
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                // Clean shutdown: the loop ends and leaves in-flight detached
                // workers for the replacement daemon.
            }
            catch (Exception ex) when (IsTransientServerFault(ex))
            {
                // The Task Server blipped while we polled for work. This is the exact
                // fault that used to bubble to Program.cs and exit the process with
                // code 4 - killing the whole cgroup and stranding leases. Instead:
                // keep every in-flight slot running (their heartbeats tolerate the
                // same blip) and retry the claim after a bounded backoff.
                var delay = TaskServerConnectivityMonitor.RetryDelay(
                    _options.PollSeconds,
                    ++consecutiveFaults);
                hostReconciliationRequired |= _client.UsesHostOrchestrator
                                              && hostJournal.RecoverAcceptedWork().Count > 0;
                connectivity.RecordFailure(
                    DateTime.UtcNow,
                    "claim poll",
                    ex,
                    delay,
                    active.Count);
                TakeTelemetry(force: true);
                await DelayThroughShutdown(delay, shutdown);
            }
        }

        auxiliaryStop.Cancel();
        postMergeStop.Cancel();
        using var auxiliaryDeadline = new CancellationTokenSource(AuxiliaryShutdownTimeout);

        // Detached workers stay alive while their owners persist the handoff.
        // Slot and journal writes are synchronous and atomic at each boundary.
        var codingHandoffs = active
            .Where(slot => slot.TaskKey is not null)
            .Select(slot => slot.Execution)
            .ToArray();
        if (codingHandoffs.Length > 0)
            await Task.WhenAll(codingHandoffs);
        await ConfirmDurableWritesAsync(state, hostJournal);

        var hostedLoops = new (string Name, Task Completion)[]
        {
            ("interactive chat poll", interactivePoll),
            ("orchestrator decision poll", decisionPoll),
            ("model-call invocation delivery", invocationPoll),
            ("team member run", teamMembers.Completion),
            ("one-shot poll", oneShotPoll),
            ("repository probe", repositoryProbePoll),
            ("Git setup poll", gitSetupPoll),
            ("source facts poll", sourceFactsPoll),
            ("quota poll", quotaPoll),
            ("Codex call delivery", modelCalls),
            ("preparation and clean-context sweep", preparationSweep),
            ("salvage retention", salvageSweep),
            ("post-merge scheduler", postMergePoll),
        };
        try
        {
            await JoinHostedLoopsAsync().WaitAsync(auxiliaryDeadline.Token);
        }
        catch (OperationCanceledException) when (auxiliaryDeadline.IsCancellationRequested)
        {
            var pending = hostedLoops.Where(loop => !loop.Completion.IsCompleted).Select(loop => loop.Name).ToArray();
            _log($"shutdown skipped waiting for {(pending.Length > 0 ? string.Join(", ", pending) : "interactive chat drain")}");
        }
        if (completedDrain is not null)
            HostRoleDrainControl.Acknowledge(_options.StateDir, "coding", completedDrain, 0);
        if (!shutdown.IsCancellationRequested)
            _log($"daemon drain complete; leaving {active.Count} detached job(s) for startup reattach");
        if (idleWatchdog.Tripped)
            throw new InvalidOperationException(
                "The slot-free daemon stopped polling and was terminated by its idle watchdog.");

        async Task JoinHostedLoopsAsync()
        {
            try { await Task.WhenAll(hostedLoops.Select(loop => loop.Completion)); }
            catch (OperationCanceledException) when (auxiliaryStop.IsCancellationRequested) { }
            try { await interactiveChat.DrainAsync(); }
            catch (OperationCanceledException) when (auxiliaryStop.IsCancellationRequested) { }
            catch (Exception ex) { _log($"interactive chat drain ended with error: {ex.Message}"); }
        }
    }

    private async Task ConfirmDurableWritesAsync(RunnerStateStore state, HostOrchestratorJournal journal)
    {
        using var deadline = new CancellationTokenSource(SlotFlushTimeout);
        var slots = Task.Run(state.WaitForPendingWrites);
        var permits = Task.Run(journal.WaitForPendingWrites);
        try { await Task.WhenAll(slots, permits).WaitAsync(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!slots.IsCompleted)
                _log("shutdown slot-state flush timed out; skipped waiting for in-progress slot writes");
            if (!permits.IsCompleted)
                _log("shutdown slot-state flush timed out; skipped waiting for in-progress host journal writes");
        }
    }

    private bool CanOwnPermit(HostJournalWork item)
    {
        var accepted = item.Acceptance;
        return accepted.Lease.RunnerId == _options.RunnerId
               && accepted.Run.RunnerId == accepted.Lease.RunnerId
               && accepted.Run.TaskId == accepted.Task.TaskId
               && accepted.Lease.TaskId == accepted.Task.TaskId
               && accepted.Lease.RunId == accepted.Run.RunId
               && accepted.Run.Fence == accepted.Lease.Fence;
    }

    private static bool IsPendingSlot(HostJournalWork item, PersistedRunnerSlot slot)
        => item.SlotPending && item.Matches(slot) && slot.Phase == "claimed"
           && slot.ProcessId is null && slot.ProcessStartedAtUtc is null;

    private void HoldHostPermit(HostOrchestratorJournal journal, HostJournalWork item, string reason)
    {
        if (item.HoldReason == reason) return;
        journal.Hold(item.Acceptance, reason);
        _log($"host-permit-recovery-held permit={item.Acceptance.PermitId} " +
             $"task={item.Acceptance.Task.TaskKey} run={item.Acceptance.Run.RunId} " +
             $"fence={item.Acceptance.Lease.Fence} reason={reason}");
    }

    private static bool IsTerminalHostWork(
        AgentStudio.TaskServer.Contracts.WorkPermitAcceptanceDto accepted,
        RunnerStateStore state)
        => state.LoadAll().Any(slot => slot.RunId == accepted.Run.RunId
            && WorkContainerResultSpool.For(slot) is not { IsPending: true, IsExported: false, IsMissing: false }
            && RemoteTaskRunner.HasTerminalDelivery(slot));

    private async Task RecoverHostPermitsAsync(
        HostOrchestratorJournal journal,
        RunnerStateStore state,
        RunnerProcessInventoryTracker inventory,
        List<ActiveSlot> active,
        long reportSequence,
        bool reconcileAttachedAndQueued,
        CancellationToken shutdown)
    {
        var work = journal.Snapshot();
        if (work.Count == 0) return;
        var slots = state.LoadAll();
        foreach (var item in work)
        {
            var accepted = item.Acceptance;
            var attached = active.Any(slot => slot.Permit is { } permit && item.Matches(permit));
            if (attached && (!reconcileAttachedAndQueued || item.Settled)) continue;

            var slot = slots.FirstOrDefault(slot => item.IsForTask(slot.TaskKey));
            if (!CanOwnPermit(item) || (slot is not null && !item.Matches(slot)))
            {
                HoldHostPermit(journal, item, "local slot and permit ownership could not be matched");
                continue;
            }
            if (item.Settled)
            {
                if (slot is not null)
                    await new RemoteTaskRunner(_options, _client, _log, state, inventory, journal)
                        .ReleaseSettledAsync(slot, "host journal records central settlement");
                RetireHostPermit(journal, accepted, "durable settlement receipt");
                continue;
            }
            if (item.Phase == "queued" && !reconcileAttachedAndQueued) continue;

            var pending = item.SlotPending && (slot is null || IsPendingSlot(item, slot));
            var unlaunched = (item.Phase == "queued" && slot is null) || pending;
            if (!attached)
            {
                if (slot is not null && !pending)
                {
                    // A startup release that failed leaves the exact slot held;
                    // retry it here so a transient failure does not strand the
                    // capacity until the next restart.
                    if (item.HoldReason != HostPermitReleaseFailed) continue;
                    var observed = DurableAgentProcess.InspectForReattach(slot);
                    if (observed.Result is not null || observed.IsLive) continue;
                    if (!await new RemoteTaskRunner(_options, _client, _log, state, inventory, journal)
                            .ReleaseDeadAsync(slot, observed.Detail))
                        continue;
                    _log($"coding-slot-reconciliation scope=periodic task={slot.TaskKey} " +
                         $"attempt={slot.AttemptId} outcome=purged reason={observed.Detail}");
                    journal.Complete(accepted);
                    continue;
                }
                var workerDirectory = Path.Combine(state.Root, GitWorkspace.SafeSegment(accepted.Lease.LeaseId));
                var hasWorkerEvidence = Directory.Exists(workerDirectory)
                                        && Directory.EnumerateFileSystemEntries(workerDirectory).Any();
                DurableRunOutbox? outbox;
                try
                {
                    outbox = FindHostPermitOutbox(item);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException
                                               or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    HoldHostPermit(journal, item, "the local completion journal could not be verified");
                    continue;
                }
                if (slot is null && (outbox?.Items.Any(entry => entry.Kind == "completion"
                    && entry.Sequence <= outbox.LastAcknowledgedSequence) == true
                    || (!unlaunched || item.HoldReason is not null)
                       && !hasWorkerEvidence && await _client.IsHostPermitSettledAsync(accepted, shutdown)))
                {
                    RetireHostPermit(journal, accepted, "exact central attempt is settled");
                    continue;
                }
                if (!unlaunched || hasWorkerEvidence || outbox is not null || item.HoldReason is not null)
                {
                    HoldHostPermit(journal, item, item.HoldReason ?? "local launch or settlement could not be proven");
                    continue;
                }
                _client.RestoreHostWorkAuthority(accepted);
            }

            if (IsTerminalHostWork(accepted, state)) continue;
            try
            {
                await _client.ReconcileHostRunAsync(accepted, reportSequence, shutdown);
            }
            catch (TaskServerException ex) when (ex.StatusCode is 403 or 404 or 409)
            {
                if (attached)
                {
                    _log($"host-permit-reconcile-deferred permit={accepted.PermitId} reason={ex.ErrorCode ?? ex.Message}");
                    continue;
                }
                if (ex.ErrorCode == "lease-not-reconcilable"
                    || await _client.IsHostPermitSettledAsync(accepted, shutdown))
                {
                    // Task Server checks run, lease, runner, instance and fence
                    // before returning this for released, completed or fenced leases.
                    if (slot is not null)
                        await new RemoteTaskRunner(_options, _client, _log, state, inventory, journal)
                            .ReleaseSettledAsync(slot, "exact central lease already settled");
                    RetireHostPermit(journal, accepted, "exact central lease already settled");
                }
                else
                {
                    _client.ForgetCompletedLease(accepted.Task.TaskKey, accepted.Lease.LeaseId);
                    HoldHostPermit(journal, item, ex.ErrorCode ?? $"reconciliation returned HTTP {ex.StatusCode}");
                }
                continue;
            }

            if (attached) continue;
            var expiresAt = _client.ReconciledHostPermitExpiry(accepted.Task.TaskKey);
            journal.RefreshLease(accepted, expiresAt);
            if (pending)
            {
                _log($"host-permit-slot-replayed permit={accepted.PermitId} " +
                     $"run={accepted.Run.RunId} fence={accepted.Lease.Fence}");
                active.Add(StartHostPermit(journal, state, inventory,
                    accepted with { Lease = accepted.Lease with { ExpiresAt = expiresAt } }, shutdown, slot));
            }
        }
    }

    private DurableRunOutbox? FindHostPermitOutbox(HostJournalWork item)
    {
        var root = Path.Combine(_options.WorkDir, "outbox");
        // Task Server generates nonempty run ids with the run_ prefix, using
        // the same safe path characters accepted by the outbox.
        var directory = Path.Combine(root, GitWorkspace.SafeSegment(item.Acceptance.Run.RunId));
        return File.Exists(Path.Combine(directory, "authority.json"))
            ? DurableRunOutbox.Open(root, item.OutboxAuthority())
            : null;
    }

    private void RetireHostPermit(
        HostOrchestratorJournal journal, WorkPermitAcceptanceDto accepted, string reason)
    {
        journal.Complete(accepted);
        _client.ForgetCompletedLease(accepted.Task.TaskKey, accepted.Lease.LeaseId);
        _log($"host-permit-retired permit={accepted.PermitId} " +
             $"run={accepted.Run.RunId} fence={accepted.Lease.Fence} reason={reason}");
    }

    private ActiveSlot StartHostPermit(
        HostOrchestratorJournal journal,
        RunnerStateStore state,
        RunnerProcessInventoryTracker inventory,
        WorkPermitAcceptanceDto accepted,
        CancellationToken shutdown,
        PersistedRunnerSlot? pendingSlot = null)
    {
        var claim = _client.RestoreHostWorkAuthority(accepted);
        if (claim.Lease is null || string.IsNullOrWhiteSpace(claim.TaskKey))
            throw new InvalidDataException($"Accepted permit '{accepted.PermitId}' has no executable lease or task identity.");

        _log($"starting host permit {accepted.PermitId} for {claim.ProjectName}/{claim.TaskKey}");
        var runner = new RemoteTaskRunner(_options, _client, _log, state, inventory, journal)
        { SandboxFailed = _resultsWrite.Revoke };
        return new ActiveSlot(claim.TaskKey, RunAcceptedPermitAsync(journal, accepted, runner.RunClaimedAsync(
            claim.TaskKey, claim.Lease, CancellationToken.None, claim.ProjectId,
            claim.RepositoryUrl, claim.DefaultBranch, claim.TaskKind, claim.RunId, claim.LeaseInstanceId,
            claim.RunSpec, shutdown, claim.ContinuationBaseRef, claim.ContinuationBaseSha,
            claim.PreviousSession, claim.MechanicalDelta, claim.FreshRunReason,
            continuationBaseReason: claim.ContinuationBaseReason, claimSubjectId: claim.JobId,
            hostPermit: accepted, pendingSlot: pendingSlot, physicalGrant: claim.PhysicalGrant)), accepted);
    }

    private static async Task<int> RunAcceptedPermitAsync(
        HostOrchestratorJournal journal, WorkPermitAcceptanceDto accepted, Task<int> execution)
    {
        var exitCode = await execution;
        if (journal.Snapshot().Any(item => item.Matches(accepted) && item.Settled))
            journal.Complete(accepted);
        return exitCode;
    }

    private async Task EnforcePersistedAuthorityDeadlineAsync(
        PersistedRunnerSlot slot,
        RunnerStateStore state,
        CancellationToken adopted)
    {
        var durable = DurableLeaseAuthority.Read(slot.WorkerDirectory);
        var persistedLeaseStopBefore = DurableLeaseAuthority.ComputeStopBefore(
            slot.Lease.ExpiresAt,
            TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatSeconds)));
        // The ordinary heartbeat persists its latest deadline in
        // lease-authority.json, while the planned-handoff renewal also writes
        // the returned lease into the slot. A crash between those two atomic
        // writes must retain whichever server-confirmed deadline is later.
        var stopBefore = durable is null || persistedLeaseStopBefore > durable.StopBeforeUtc
            ? persistedLeaseStopBefore
            : durable.StopBeforeUtc;
        var remaining = stopBefore - AuthorityClock.GetUtcNow().UtcDateTime;
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining, AuthorityClock, adopted);
        adopted.ThrowIfCancellationRequested();

        _log(
            $"persisted authority deadline exhausted task={slot.TaskKey} " +
            $"attempt={slot.AttemptId} stop-before={stopBefore:o}; " +
            "reaping the contained process generation before any replacement");
        if (OperatingSystem.IsWindows())
        {
            // Windows has no /proc worktree sweep. The persisted PID and start
            // time identify this exact detached worker generation after sleep.
            if (slot.ProcessId is not { } processId || slot.ProcessStartedAtUtc is null)
                throw new InvalidOperationException(
                    $"Expired workstation attempt '{slot.AttemptId}' has no proven worker process identity.");
            ProcessSignalGuard.TryKillTree(
                processId,
                "workstation-authority-deadline",
                slot.ProcessStartedAtUtc,
                _log);
            for (var attempt = 0; attempt < 20
                                  && DurableAgentProcess.InspectForReattach(slot).IsLive; attempt++)
                await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None);
            if (DurableAgentProcess.InspectForReattach(slot).IsLive)
                throw new InvalidOperationException(
                    $"Expired workstation attempt '{slot.AttemptId}' still has a live worker; refusing new claims.");
        }
        else
        {
            await WorktreeProcessReaper.ReapAsync(
                slot.WorktreePath,
                _log,
                CancellationToken.None);
        }
        state.Save(slot with
        {
            Phase = "authority-deadline-exhausted",
        });
        _log(
            $"persisted authority generation death proven task={slot.TaskKey} " +
            $"attempt={slot.AttemptId}; durable state retained for honest release reconciliation");
    }

    private async Task<PersistedRunnerSlot> RecoverLaunchingIdentityAsync(
        PersistedRunnerSlot slot,
        RunnerStateStore state)
    {
        if (slot.ProcessId is not null
            || DurableAgentProcess.InspectForReattach(slot).Result is not null)
            return slot;

        // "launching" is persisted before Process.Start. The worker writes its
        // own atomic identity before it starts the CLI, so a replacement waits
        // briefly for that proof instead of releasing a child which was merely
        // between Process.Start and the daemon's PID slot write.
        var attempts = string.Equals(slot.Phase, "launching", StringComparison.Ordinal)
            ? 20
            : 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (DurableAgentProcess.TryRecoverIdentity(slot, out var recovered, out var reason))
            {
                _log($"recovered worker identity task={slot.TaskKey} pid={recovered.ProcessId}: {reason}");
                return state.Save(recovered with { Phase = "running" });
            }

            if (attempt + 1 < attempts)
                await Task.Delay(TimeSpan.FromMilliseconds(250));
        }
        return slot;
    }

    private async Task<RunnerClaimResponse> ClaimWithProjectPreflightAsync(
        RunnerClaimRequest request,
        Func<(HostResourceAdmissionDecision Decision, HostTelemetrySample? Sample)> checkCapacity,
        DaemonClaimAcknowledgement acknowledgement,
        CancellationToken preflightCancellation)
    {
        var claim = await acknowledgement.WaitAsync("coding claim", ct => _client.ClaimAsync(request, ct));
        if (claim.Status != RunnerClaimStatus.PreflightRequired) return claim;
        if (string.IsNullOrWhiteSpace(claim.ProjectId)
            || string.IsNullOrWhiteSpace(claim.RepositoryUrl)
            || string.IsNullOrWhiteSpace(claim.DefaultBranch)
            || string.IsNullOrWhiteSpace(claim.RegistrationFingerprint))
            return claim with
            {
                Status = RunnerClaimStatus.Invalid,
                Message = "Server requested project preflight without project id, repository URL, and registration fingerprint."
            };

        _log($"project-delivery-preflight-started project={claim.ProjectName ?? claim.ProjectId} projectId={claim.ProjectId}");
        var result = await GitWorkspace.PreflightProjectAsync(
            _options, claim.ProjectId, claim.RepositoryUrl, claim.DefaultBranch, _log, preflightCancellation);
        _log($"project-delivery-preflight-finished project={claim.ProjectName ?? claim.ProjectId} status={(result.Succeeded ? "ready" : "failed")} detail={result.Detail}");

        var (admission, sample) = checkCapacity();
        preflightCancellation.ThrowIfCancellationRequested();
        if (!admission.Admitted)
            return claim with { Status = RunnerClaimStatus.Empty, Message = admission.Reason };

        // A preflight can span an upgrade or a namespace failure in a different slot.
        await _resultsWrite.RefreshIfDueAsync(AdmissionClock, preflightCancellation);
        return await acknowledgement.WaitAsync("coding claim after preflight", ct => _client.ClaimAsync(request with
        {
            Telemetry = sample,
            AvailableSlots = admission.AvailableSlots,
            CodexResultsWrite = _resultsWrite.Current,
            ProjectPreflight = new RunnerProjectPreflightReport(
                claim.ProjectId,
                claim.RegistrationFingerprint,
                result.Succeeded,
                result.Detail,
                DateTime.UtcNow,
                result.FetchUrl,
                result.PushUrl),
        }, ct));
    }

    private static async Task DelayThroughShutdown(TimeSpan delay, CancellationToken shutdown)
    {
        try { await Task.Delay(delay, shutdown); }
        catch (OperationCanceledException) { /* shutting down; the loop condition ends it */ }
    }

    internal static string[] ActiveTaskKeys(
        RunnerProcessInventory inventory,
        RunnerStateStore state)
        => inventory.Processes.Select(process => process.TaskKey)
            // A terminal worker has no process, but its persisted result still
            // owns the delivery. Reporting it absent would let the legacy
            // Task Server requeue the card while finalization is being retried.
            .Concat(RunnerActiveAttemptReporter.Coding(state.LoadAll())
                .Select(attempt => attempt.TaskKey))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private void AcknowledgeInventory(
        RunnerProcessInventoryTracker inventory,
        RunnerProcessInventory snapshot,
        RunnerClaimResponse response)
    {
        if (_client.UsesDurableTaskServer)
            inventory.AcknowledgeReports(snapshot);
        inventory.Apply(response.ReconciliationActions);
    }

    /// <summary>
    /// Which directories can name the generation a stray belonged to. The slots
    /// this daemon adopts contribute their own attempt id, so their surviving
    /// helper processes are parked rather than killed; the work and state roots
    /// answer for everything else with the attempt directory it was started in.
    /// </summary>
    private StraySweepContext StraySweepContextFor(IReadOnlyList<PersistedRunnerSlot> retained)
    {
        var roots = new List<StrayGenerationRoot>
        {
            new(_options.WorkDir),
            new(_options.StateDir),
        };
        foreach (var slot in retained)
        {
            roots.Add(new StrayGenerationRoot(slot.WorktreePath, slot.AttemptId));
            roots.Add(new StrayGenerationRoot(slot.WorkerDirectory, slot.AttemptId));
        }
        return new StraySweepContext(
            TimeSpan.FromSeconds(Math.Max(1, _options.RunTimeoutSeconds)),
            roots);
    }

    private sealed record ActiveSlot(string? TaskKey, Task<int> Execution, WorkPermitAcceptanceDto? Permit = null);
}

// Recovery uses the same authenticated Task Server connection as host reports.
public sealed partial class TaskServerClient
{
    internal DateTime ReconciledHostPermitExpiry(string taskKey) => V1Authority(taskKey).Lease.ExpiresAt;

    internal async Task<bool> IsHostPermitSettledAsync(WorkPermitAcceptanceDto permit, CancellationToken ct)
    {
        var project = Uri.EscapeDataString(permit.Task.ProjectId);
        var task = Uri.EscapeDataString(permit.Task.TaskId);
        using var response = await _http.GetAsync($"/api/v1/projects/{project}/tasks/{task}/attempts", ct);
        // Service credentials can read attempt history while they lease a card.
        // For a former lease the runner can still use its durable settlement evidence.
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) return false;
        if (!response.IsSuccessStatusCode)
            throw new TaskServerException((int)response.StatusCode, "Host permit attempt lookup failed.");
        var attempts = await response.Content.ReadFromJsonAsync<ExecutionAttemptTimelineDto[]>(TaskServerContractJson, ct)
                       ?? throw new TaskServerException(502, "Host permit attempt lookup returned no response.");
        return attempts.Any(attempt => attempt.Run.RunId == permit.Run.RunId
                                       && attempt.Run.TaskId == permit.Task.TaskId
                                       && attempt.Run.RunnerId == permit.Lease.RunnerId
                                       && attempt.Run.Fence == permit.Lease.Fence
                                       && attempt.Run.FinishedAt is not null);
    }
}
