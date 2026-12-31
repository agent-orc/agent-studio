using AgentStudio.CliHosting;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Bounded daemon loop for the separately registered review service. Persisted
/// attempts are continued before load-aware admission may claim new work.
/// </summary>
public sealed class RemoteReviewDaemon
{
    private static readonly TimeSpan CheckoutReadProbeInterval = TimeSpan.FromMinutes(1);
    private readonly RunnerOptions _options;
    private readonly TaskServerClient _client;
    private readonly Action<string> _log;
    private readonly OneShotClaimRouteObservation _oneShotClaimRoute = new();
    private readonly ReviewLoadGateObservation _loadGate = new();
    private readonly Func<int, TaskServerConnectivitySnapshot?, HostTelemetrySample?>? _telemetryProbe;
    private readonly ReviewPlaneBudgetProbe? _planeBudgetProbe;
    internal TimeProvider AdmissionClock { get; init; } = TimeProvider.System;
    internal Func<WorkerResourceEnvelope>? AdmissionEnvelopeProbe { get; init; }
    internal WorkerResourceEnvelope AdmissionEnvelope()
        => AdmissionEnvelopeProbe?.Invoke() ?? WorkerResourceEnvelope.FromOptions(_options);

    internal TimeProvider CapabilityClock { get; init; } = TimeProvider.System;
    internal Func<CancellationToken, Task<CodexReviewSandboxProbe>>? CheckoutReadProbeOverride { get; init; }

    /// <param name="telemetryProbe">
    /// Test seam: deterministic host telemetry (active slots, connectivity ->
    /// sample) for the load-aware admission gate. The real
    /// <see cref="HostTelemetrySampler"/> reads <c>/proc/loadavg</c>, so
    /// admission genuinely depends on host state: on Windows there is no load
    /// average at all (the gate stays closed), and on an idle Linux box Load1
    /// can be exactly 0.00 (a gate that should close never does). Null keeps
    /// the production sampler.
    /// </param>
    /// <param name="planeBudgetProbe">
    /// Test seam for the review role's CPU quota. Production reads the host
    /// cgroup; daemon tests can supply a fixed quota independent of their host.
    /// </param>
    public RemoteReviewDaemon(
        RunnerOptions options,
        TaskServerClient client,
        Action<string> log,
        Func<int, TaskServerConnectivitySnapshot?, HostTelemetrySample?>? telemetryProbe = null,
        ReviewPlaneBudgetProbe? planeBudgetProbe = null)
    {
        _options = options;
        _client = client;
        _log = log;
        _telemetryProbe = telemetryProbe;
        _planeBudgetProbe = planeBudgetProbe;
    }

    // Review plan commands run below the durable worker. Its verified PID
    // protects their entire process tree, including nodes with no readable CWD.
    internal static IReadOnlyList<int> ActiveReviewWorkerPids(
        IEnumerable<(string AttemptId, int? ProcessId, bool IsLive)> persisted,
        IEnumerable<string> activeAttemptIds)
    {
        var active = activeAttemptIds.ToHashSet(StringComparer.Ordinal);
        return persisted
            .Where(slot => active.Contains(slot.AttemptId) && slot.IsLive && slot.ProcessId is > 0)
            .Select(slot => slot.ProcessId!.Value)
            .Distinct()
            .ToArray();
    }

    public async Task RunAsync(CancellationToken shutdown)
    {
        // Refuse claims before any background work starts if this host cannot
        // provide an absolute, writable source cache directory.
        HostSourceObjectCache.EnsureRoot();
        await using var sourceMaintenance = HostSourceCacheMaintenance.StopWithDaemon();
        await using var idleWatchdog = new DaemonIdleWatchdog(
            _log,
            TimeSpan.FromMinutes(_options.IdleWatchdogMinutes));
        using var daemonStop = CancellationTokenSource.CreateLinkedTokenSource(
            shutdown,
            idleWatchdog.AbortToken);
        shutdown = daemonStop.Token;
        using var claimAcknowledgement = new DaemonClaimAcknowledgement(shutdown, _log);
        CodexReviewSandboxProbe? codexReviewSandbox = null;
        string? probedCheckoutReadToken = null;
        long lastCheckoutReadProbe = 0;
        using var auxiliaryStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        Task oneShotPoll = Task.CompletedTask;
        var invocationPoll = ClaimedInvocationCapture.PollAsync(_options, _client, _log, auxiliaryStop.Token);
        var gitSetupPoll = new RunnerGitSetupAgent(_options, _client, _log)
            .PollAsync(auxiliaryStop.Token);
        var repositoryProbePoll = new RunnerProjectRepositoryProbe(_options, _client,
            new PlatformRepositoryGitProof(_ => null, _options.StateDir), _log)
            .PollAsync(auxiliaryStop.Token);
        var modelCallPoll = _client.CanDeliverCodexCalls
            ? new CodexCallDelivery(_options.StateDir, _options.RunnerId, _client.SendCodexCallBatchAsync, _log,
                review: true).RunAsync(auxiliaryStop.Token)
            : Task.CompletedTask;
        var state = new ReviewStateStore(_options.StateDir);
        // A drain request remains authoritative across daemon generations. It
        // is cleared only by an explicit start/replacement after the service is
        // confirmed stopped, so an accidental relaunch cannot reopen claims.
        var persistedAtStartup = state.LoadAll();
        var reconciler = new ReviewSlotReconciler(state, _client.GetReviewAttemptAsync, log: _log);
        var registeredRepositoryKeys = RunnerCapabilityProbe.ReviewRepositoryReadCapabilities(_options);
        Task<string> RegisterAsync(CancellationToken ct) => _client.RegisterAsync(
            _options.RunnerName,
            "review-executor",
            ct,
            RunnerActiveAttemptReporter.Review(state.LoadAll()));
        var active = new List<(Task<int> Run, string AttemptId, string ResourceNamespace)>();
        var reviewStartedAt = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var packageSlot = new PackageReviewSlot(_options, _client, () => _client.RunnerInstanceId, _log);
        // AGT-2863: adopted attempts whose worker binary is a superseded release.
        // Reported always; in release-drain mode they also hold claim admission
        // until they finish. The workers themselves are never touched.
        var supersededWorkers = new Dictionary<string, string>(StringComparer.Ordinal);
        var drainedToStop = false;
        string? startupControlRequestId = null;
        idleWatchdog.RecordActiveSlots(persistedAtStartup.Count(slot =>
            ReviewRestartGuardPolicy.IsBusyPhase(slot.Phase)));
        var connectivity = new TaskServerConnectivityMonitor(_log);
        var telemetry = new HostTelemetrySampler(_options, log: _log);
        var planeBudgetProbe = _planeBudgetProbe ?? new ReviewPlaneBudgetProbe();
        HostTelemetrySample? latestTelemetry = null;
        var nextSlotHygieneLog = DateTime.MinValue;
        var nextSlotReconciliation = DateTime.MinValue;

        await using var modelProbes = new ModelAcceptanceProbeRefresh(_options, _log, shutdown);
        await using var workerPressure = WorkerPressureObserver.Start();

        // AGT-2820: the workspaces this daemon still owns, in the shape the
        // orphan sweep compares against. A durable worker survives a daemon
        // restart on purpose, so it must never be reaped for having been
        // reparented to init before reconciliation re-adopted it.
        IReadOnlyList<string> ActiveWorkspacePaths()
        {
            var root = Path.GetFullPath(_options.ReviewWorkDir);
            return active
                .Select(slot => Path.Combine(root, RemoteReviewWorkspace.SafeSegment(slot.ResourceNamespace)))
                .Concat(state.LoadAll().Select(slot => slot.WorkspacePath))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        IReadOnlyList<int> ActiveReviewProcessIds()
            => ActiveReviewWorkerPids(
                state.LoadAll().Select(slot => (
                    slot.AttemptId,
                    slot.ProcessId,
                    DurableReviewProcess.VerifyLive(slot, out _))),
                active.Select(slot => slot.AttemptId));

        void LogSlotHygiene(bool force = false)
        {
            var now = DateTime.UtcNow;
            if (!force && now < nextSlotHygieneLog) return;
            var hygiene = state.GetHygieneSnapshot(now);
            _log(
                $"review-slot-hygiene total={hygiene.Total} " +
                $"reportPending={hygiene.ReportPending} " +
                $"oldestReportPendingSeconds={(hygiene.OldestReportPendingAge?.TotalSeconds ?? 0):0} " +
                $"terminalCleanupPending={hygiene.TerminalCleanupPending}");
            nextSlotHygieneLog = now.AddMinutes(1);
        }

        HostTelemetrySample? TakeTelemetry(bool force = false)
        {
            try
            {
                if (_telemetryProbe is not null)
                {
                    latestTelemetry = _telemetryProbe(active.Count, connectivity.Snapshot);
                    return latestTelemetry;
                }
                latestTelemetry = force
                    ? telemetry.SampleNow(active.Count, connectivity.Snapshot)
                    : telemetry.SampleIfDue(active.Count, connectivity.Snapshot) ?? latestTelemetry;
                return latestTelemetry;
            }
            catch (Exception exception)
            {
                _log(
                    $"review host telemetry sample failed error={exception.GetType().Name} " +
                    $"message={exception.Message}");
                return null;
            }
        }

        void StartContinuations(ReviewSlotReconciliation reconciliation, string scope)
        {
            foreach (var continuation in reconciliation.Continuations)
            {
                var slot = continuation.Slot;
                var executor = new RemoteReviewExecutor(_options, _client, state, _log);
                if (continuation.Kind is ReviewSlotContinuationKind.Reattach
                    or ReviewSlotContinuationKind.Relaunch)
                {
                    _log(continuation.Kind == ReviewSlotContinuationKind.Reattach
                        ? $"persisted review accepted attempt={slot.AttemptId} " +
                          $"fence={slot.Claim.Lease!.Fence} verification={continuation.Reason}"
                        : $"persisted review has valid lease but no live worker " +
                          $"attempt={slot.AttemptId} fence={slot.Claim.Lease!.Fence}; " +
                          $"relaunching within the same attempt: {continuation.Reason}");
                    NoteWorkerRelease(slot);
                    active.Add((
                        executor.ReattachAsync(slot, shutdown),
                        slot.AttemptId,
                        slot.Claim.Lease.ResourceNamespace));
                    reviewStartedAt[slot.AttemptId] = slot.CreatedAtUtc ?? DateTime.UtcNow;
                }
                else
                {
                    _log(
                        $"persisted review has valid lease but no live worker " +
                        $"attempt={slot.AttemptId} fence={slot.Claim.Lease!.Fence}; " +
                        $"settling restart loss: {continuation.Reason}");
                    active.Add((
                        executor.ReportNonAdoptableAsync(
                            slot,
                            continuation.Reason,
                            shutdown),
                        slot.AttemptId,
                        slot.Claim.Lease.ResourceNamespace));
                    reviewStartedAt[slot.AttemptId] = slot.CreatedAtUtc ?? DateTime.UtcNow;
                }
            }

            if (scope == "startup"
                || reconciliation.Purged > 0
                || reconciliation.Deferred > 0
                || reconciliation.Continuations.Count > 0)
            {
                _log(reconciliation.JournalLine(scope));
            }
            if (scope == "startup" || reconciliation.AgedPurged > 0)
            {
                _log(reconciliation.AgingJournalLine(
                    scope,
                    ReviewSlotReconciler.MaximumDormantAge));
            }
        }

        // One line per adopted attempt whose worker is a superseded build. The
        // attempt always finishes; drain mode only decides whether the daemon
        // may claim new work beside it.
        void NoteWorkerRelease(PersistedReviewSlot persisted)
        {
            var provenance = DurableReviewProcess.Provenance(
                DurableReviewProcess.WithWorkerProvenance(persisted));
            if (ReviewWorkerProvenancePolicy.SupersededNotice(provenance) is not { } notice) return;
            supersededWorkers[persisted.AttemptId] = provenance.WorkerReleaseId;
            _log(
                $"review worker release superseded attempt={persisted.AttemptId} {notice} " +
                $"worker-binary={provenance.WorkerBinaryPath}; the adopted attempt finishes on its " +
                "own release" +
                (_options.ReviewReleaseDrain
                    ? " and this daemon holds claims until it does (release drain)"
                    : string.Empty));
        }

        async Task HonorControlBeforeClaimsAsync(CancellationToken ct)
        {
            var request = _options.HostAdapter ? null : ReviewDrainGuard.ReadDrainRequest(_options.StateDir);
            if (request is null)
            {
                if (startupControlRequestId is not null)
                {
                    _log("review startup control request withdrawn; resuming Task Server startup");
                    startupControlRequestId = null;
                }
                return;
            }

            var snapshot = ReviewDrainGuard.Inspect(_options.StateDir);
            var liveActive = active.Count(slot => !slot.Run.IsCompleted);
            var workAtRisk = Math.Max(liveActive, snapshot.Busy + snapshot.Unreadable);
            ReviewDrainGuard.AcknowledgeDrain(
                _options.StateDir,
                request,
                workAtRisk);
            if (!string.Equals(
                    startupControlRequestId,
                    request.RequestId,
                    StringComparison.Ordinal))
            {
                startupControlRequestId = request.RequestId;
                _log(
                    $"review startup admission closed mode={request.Mode ?? ReviewDrainGuard.DrainMode} " +
                    $"request={request.RequestId} activeSlots={workAtRisk}");
            }

            if (workAtRisk > 0)
                return;

            if (!ReviewDrainGuard.IsRestartGuard(request))
            {
                drainedToStop = true;
                _log(
                    "review daemon drained before Task Server startup: no persisted reviews remain; " +
                    "stopping without registration");
                throw new ReviewStartupControlException();
            }

            // A replacement guard differs from a drain: it holds an idle
            // generation alive but claim-free until the helper either
            // withdraws the request or sends SIGTERM.
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var current = ReviewDrainGuard.ReadDrainRequest(_options.StateDir);
                if (!string.Equals(current?.RequestId, request.RequestId, StringComparison.Ordinal))
                {
                    _log("review restart admission barrier withdrawn; resuming Task Server startup");
                    startupControlRequestId = null;
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
        }

        async Task ObserveStartupControlAsync(CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await HonorControlBeforeClaimsAsync(ct);
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
        }

        async Task AdvertiseCapabilitiesWithControlAsync(
            long generation,
            CancellationToken ct)
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var advertisement = ProveRepositoryReadThenAdvertiseAsync();
            async Task ProveRepositoryReadThenAdvertiseAsync()
            {
                // AGT-3077: a repository-read key is advertised ready only after
                // its credential answered a real ls-remote. The probe bounds
                // each proof by its own timeout, outside the request deadline.
                await ReviewRepositoryReadProbe.Shared.RefreshDueAsync(
                    _options.ReviewGitCredentialsFile, _log, operation.Token, _options.StateDir,
                    _options.EnrolledRepositoryIdentity);
                // The App can gain a repository while this daemon runs. Claim
                // admission reads the keys named at registration.
                var repositoryKeys = RunnerCapabilityProbe.ReviewRepositoryReadCapabilities(_options);
                if (!repositoryKeys.SequenceEqual(registeredRepositoryKeys))
                {
                    await RegisterAsync(operation.Token);
                    registeredRepositoryKeys = repositoryKeys;
                }
                await AdvertiseAsync();
            }
            Task AdvertiseAsync() => CapabilityAdvertisementRecovery.ExecuteAsync(
                "review capability advertisement",
                async operationToken =>
                {
                    var probeToken = _client.CheckoutReadProbeToken;
                    var probeDue = codexReviewSandbox is not null
                        && CapabilityClock.GetElapsedTime(lastCheckoutReadProbe) >= CheckoutReadProbeInterval;
                    if (probeDue && probeToken is not null && probeToken == probedCheckoutReadToken)
                    {
                        await _client.RenewCheckoutReadProbeAsync(operationToken);
                        probeToken = _client.CheckoutReadProbeToken;
                    }
                    if (codexReviewSandbox is null || probeDue || probeToken != probedCheckoutReadToken)
                    {
                        codexReviewSandbox = await (CheckoutReadProbeOverride?.Invoke(operation.Token)
                            ?? CodexReviewSandboxProbe.RunAsync(_options, operation.Token, log: _log));
                        probedCheckoutReadToken = probeToken;
                        lastCheckoutReadProbe = CapabilityClock.GetTimestamp();
                        _log($"review Codex checkout read ready={codexReviewSandbox.Ready}: {codexReviewSandbox.Detail}");
                    }
                    var planeBudget = planeBudgetProbe.Sample(
                        _options,
                        _client.RoleMaxParallelism);
                    await _client.AdvertiseCapabilitiesAsync(
                        RunnerCapabilityProbe.Advertise(
                            _options,
                            gitPushReady: false,
                            connectivity: connectivity.Snapshot,
                            codexReviewSandbox: codexReviewSandbox,
                            repositoryAccessRefusal: RepositoryCredentialRouting.AccessRefusal),
                        RunnerCapabilityProbe.Telemetry(
                            TakeTelemetry(force: true),
                            planeBudget,
                            claimLoadGate: _loadGate.Snapshot(_client.ClaimMaxLoadPerCore,
                                _client.ClaimMaxLoadPerCoreSource, DateTime.UtcNow),
                            oneShotClaimRoute: _oneShotClaimRoute.Current),
                        generation,
                        operationToken,
                        checkoutReadProbeToken: codexReviewSandbox.Ready ? probedCheckoutReadToken : null);
                },
                async operationToken =>
                {
                    _ = await RegisterAsync(operationToken);
                },
                connectivity,
                () => active.Count,
                _options.PollSeconds,
                TimeSpan.FromSeconds(_options.ServerRequestTimeoutSeconds),
                _log,
                operation.Token);
            var control = ObserveStartupControlAsync(operation.Token);
            var completed = await Task.WhenAny(advertisement, control);
            if (completed == control)
            {
                try
                {
                    await control;
                }
                finally
                {
                    operation.Cancel();
                    try { await advertisement; }
                    catch (Exception) when (operation.IsCancellationRequested) { }
                }
                return;
            }

            operation.Cancel();
            try { await control; }
            catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
            await advertisement;
        }

        Task quotaPoll = Task.CompletedTask;
        using var containerAuthorityWatch = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var containerWatchers = persistedAtStartup
            .Where(slot => WorkContainerResultSpool.For(slot).IsPending)
            .Select(slot => WorkContainerExecutor.WatchUnadoptedAsync(_options.StateDir, WorkResultOwner.From(slot),
                slot.Claim.Subject!.ExpectedResultSha, slot.WorkerDirectory, slot.Claim.Lease!.ExpiresAt,
                TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatSeconds)),
                _log, containerAuthorityWatch.Token))
            .ToArray();
        try
        {
            try
            {
                await HonorControlBeforeClaimsAsync(shutdown);
                await WithServerRetryAsync(
                    "review registration",
                    () => RegisterAsync(shutdown),
                    connectivity,
                    () => Math.Max(active.Count, persistedAtStartup.Count),
                    shutdown,
                    HonorControlBeforeClaimsAsync);
            }
            finally
            {
                await containerAuthorityWatch.CancelAsync();
                await Task.WhenAll(containerWatchers);
            }
            oneShotPoll = new OneShotJobAdmission(_options, _client, _log, route: _oneShotClaimRoute).PollAsync(auxiliaryStop.Token);

            var startupReconciliation = await reconciler.ReconcileAsync(
                new HashSet<string>(StringComparer.Ordinal),
                DateTime.UtcNow,
                shutdown);
            StartContinuations(startupReconciliation, "startup");
            CliProcessReaper.RecordExternalReap(CliOrphanSweep.Sweep(
                [_options.ReviewWorkDir],
                ReviewSlotReconciler.MaximumDormantAge,
                _log,
                ActiveWorkspacePaths()));
            // AGT-3005: host-wide stale build-node sweep; the hourly repeat runs
            // with the workspace retention sweep below.
            BuildNodeSweep.Run(ActiveReviewProcessIds(), ActiveWorkspacePaths(), _log);
            if (active.Count > 0)
            {
                _log(
                    $"recovering {active.Count} persisted review slot(s) before replacement claims; " +
                    "load admission applies only to fresh slots");
            }
            nextSlotReconciliation = DateTime.UtcNow.AddMinutes(1);
            idleWatchdog.RecordActiveSlots(active.Count);
            LogSlotHygiene(force: true);
            WorkerCgroup.AnnounceEnvelope(
                _options,
                persistedAtStartup.Select(slot => slot.WorkerDirectory),
                StraySweepContextFor(persistedAtStartup),
                "detached review workers",
                _log);

            var capabilityGeneration = DateTime.UtcNow.Ticks;
            await AdvertiseCapabilitiesWithControlAsync(capabilityGeneration, shutdown);
            if (_options.HasServiceCredential)
                quotaPoll = new HostQuotaPoller(_client, _options, _log).PollAsync(auxiliaryStop.Token);
            modelProbes.Start();

            var nextCapabilityAdvertisement = CapabilityClock.GetUtcNow().UtcDateTime.AddMinutes(1);
            var admissionClosed = false;
            var emptyClaimWarning = new ReviewClaimEmptyWarning();
            int? announcedSlotCeiling = null;
            var announcedLoadThreshold = _client.ClaimMaxLoadPerCore;
            var announcedLoadThresholdSource = _client.ClaimMaxLoadPerCoreSource;
            _log($"claim-load-gate threshold={announcedLoadThreshold:0.00} source={announcedLoadThresholdSource}");
            var nextRetentionSweep = DateTime.MinValue;
            var diskAdmission = new RunnerDiskAdmission(_options);
            var consecutiveFaults = 0;
            string? announcedControlRequestId = null;
            while (!shutdown.IsCancellationRequested)
            {
                idleWatchdog.RecordActiveSlots(active.Count);
                LogSlotHygiene();
                for (var index = active.Count - 1; index >= 0; index--)
                {
                    if (!active[index].Run.IsCompleted) continue;
                    try
                    {
                        var exitCode = await active[index].Run;
                        _log($"remote review slot finished exit={exitCode}");
                    }
                    catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                    {
                        _log("remote review slot stopped during shutdown");
                    }
                    catch (Exception exception)
                    {
                        _log($"remote review slot failed after cleanup: {exception.Message}");
                    }
                    if (reviewStartedAt.Remove(active[index].AttemptId, out var startedAt))
                        planeBudgetProbe.RecordReviewDuration(DateTime.UtcNow - startedAt);
                    active.RemoveAt(index);
                }
                idleWatchdog.RecordActiveSlots(active.Count);

                // Re-drive pending cleanup and results even behind a claim barrier.
                try
                {
                    if (DateTime.UtcNow >= nextSlotReconciliation)
                    {
                        var reconciliation = await reconciler.ReconcileAsync(
                            active.Select(slot => slot.AttemptId)
                                .ToHashSet(StringComparer.Ordinal),
                            DateTime.UtcNow,
                            shutdown);
                        StartContinuations(reconciliation, "periodic");
                        nextSlotReconciliation = DateTime.UtcNow.AddMinutes(1);
                        idleWatchdog.RecordActiveSlots(active.Count);
                    }
                }
                catch (Exception ex) when (RemoteRunnerDaemon.IsTransientServerFault(ex))
                {
                    _log($"review slot reconciliation deferred: {ex.Message}");
                    nextSlotReconciliation = DateTime.UtcNow.AddMinutes(1);
                }

                // A drain stops claiming immediately and lets the running reviews
                // finish. Exiting on an empty slot set deliberately stops the role;
                // only a later guarded replacement clears the marker and claims.
                var controlRequest = _options.HostAdapter ? null : ReviewDrainGuard.ReadDrainRequest(_options.StateDir);
                var hostDrain = _options.HostAdapter
                    ? HostRoleDrainControl.ReadRequest(_options.StateDir, "review") : null;
                if (hostDrain is not null)
                {
                    var persisted = ReviewDrainGuard.Inspect(_options.StateDir);
                    var occupied = Math.Max(active.Count, persisted.Total + persisted.Unreadable)
                                   + (packageSlot.Busy ? 1 : 0);
                    if (!hostDrain.Standby)
                        occupied += (oneShotPoll.IsCompleted ? 0 : 1) + (gitSetupPoll.IsCompleted ? 0 : 1);
                    HostRoleDrainControl.Acknowledge(_options.StateDir, "review", hostDrain, occupied);
                    idleWatchdog.RecordPollStarted();
                    if (occupied == 0 && !hostDrain.Standby)
                    {
                        drainedToStop = true;
                        _log("review host adapter drained: no persisted attempts remain");
                        break;
                    }
                    await DelayThroughShutdown(TimeSpan.FromSeconds(_options.PollSeconds), shutdown);
                    continue;
                }
                if (controlRequest is not null)
                {
                    // This acknowledgement is the admission barrier for the
                    // operator command. The loop can reach it only after an atomic
                    // claim already in flight has returned and its accepted slot
                    // has been placed in the active set. No claim occurs below
                    // while this request remains present.
                    ReviewDrainGuard.AcknowledgeDrain(
                        _options.StateDir,
                        controlRequest,
                        active.Count);
                    if (!string.Equals(
                            announcedControlRequestId,
                            controlRequest.RequestId,
                            StringComparison.Ordinal))
                    {
                        announcedControlRequestId = controlRequest.RequestId;
                        if (ReviewDrainGuard.IsRestartGuard(controlRequest))
                        {
                            _log(
                                $"review restart admission barrier acknowledged: {controlRequest.Reason} " +
                                $"(requested {controlRequest.RequestedAtUtc:O}); no new claims, " +
                                $"{active.Count} running review(s)");
                        }
                        else
                        {
                            _log(
                                $"review daemon draining: {controlRequest.Reason} " +
                                $"(requested {controlRequest.RequestedAtUtc:O}); no new claims, " +
                                $"finishing {active.Count} running review(s)");
                        }
                    }
                    // A drain can outlast the idle deadline by design, so the
                    // watchdog must not mistake it for a stalled poll loop.
                    idleWatchdog.RecordPollStarted();
                    if (!ReviewDrainGuard.IsRestartGuard(controlRequest) && active.Count == 0)
                    {
                        drainedToStop = true;
                        _log("review daemon drained: no running reviews left; stopping without replacement");
                        break;
                    }
                    await DelayThroughShutdown(
                        TimeSpan.FromSeconds(_options.PollSeconds),
                        shutdown);
                    continue;
                }
                if (announcedControlRequestId is not null)
                {
                    announcedControlRequestId = null;
                    _log("review control request withdrawn; resuming review claims");
                }

                try
                {
                    if (DateTime.UtcNow >= nextRetentionSweep)
                    {
                        try
                        {
                            ReviewWorkspaceRetention.Sweep(
                                _options.ReviewWorkDir,
                                active.Select(slot => slot.ResourceNamespace),
                                DateTime.UtcNow,
                                _log, maximumRetainedBytes: _options.ReviewRetentionBytes);
                            CliProcessReaper.RecordExternalReap(CliOrphanSweep.Sweep(
                                [_options.ReviewWorkDir],
                                ReviewSlotReconciler.MaximumDormantAge,
                                _log,
                                ActiveWorkspacePaths()));
                            BuildNodeSweep.Run(ActiveReviewProcessIds(), ActiveWorkspacePaths(), _log);
                        }
                        catch (Exception exception)
                        {
                            _log(
                                "review workspace retention sweep failed; " +
                                $"retrying next interval: {exception.Message}");
                        }
                        nextRetentionSweep = DateTime.UtcNow.AddHours(1);
                    }
                    var observedServer = false;
                    if (CapabilityClock.GetUtcNow().UtcDateTime >= nextCapabilityAdvertisement)
                    {
                        await RunnerCapabilityProbe.RefreshDueCanariesAsync(_options, _client, _log, shutdown);
                        var generation = ++capabilityGeneration;
                        await AdvertiseCapabilitiesWithControlAsync(generation, shutdown);
                        modelProbes.Start();
                        observedServer = true;
                        nextCapabilityAdvertisement = CapabilityClock.GetUtcNow().UtcDateTime.AddMinutes(1);
                        // The concurrent control observer may have acknowledged a
                        // barrier just before advertisement won the race. Yield to
                        // the loop's control branch before any claim in that case.
                        if (!_options.HostAdapter && ReviewDrainGuard.ReadDrainRequest(_options.StateDir) is not null)
                            continue;
                    }

                    idleWatchdog.RecordPollStarted();

                    var slotCeiling = _client.RoleMaxParallelism;
                    if (slotCeiling != announcedSlotCeiling)
                    {
                        _log(
                            $"review slot ceiling adopted={slotCeiling} " +
                            $"previous={(announcedSlotCeiling?.ToString() ?? "bootstrap")} " +
                            $"bootstrap={_options.HostMaxParallelism} " +
                            $"activeSlots={active.Count}; active slots are never cancelled by a lower ceiling");
                        announcedSlotCeiling = slotCeiling;
                    }

                    // AGT-4781: the runner record's threshold applies from the next admission decision.
                    var loadThreshold = _client.ClaimMaxLoadPerCore;
                    var loadThresholdSource = _client.ClaimMaxLoadPerCoreSource;
                    if (loadThreshold != announcedLoadThreshold || loadThresholdSource != announcedLoadThresholdSource)
                    {
                        _log($"claim-load-gate threshold={loadThreshold:0.00} previous={announcedLoadThreshold:0.00} " +
                             $"source={loadThresholdSource}; applied without a restart");
                        announcedLoadThreshold = loadThreshold;
                        announcedLoadThresholdSource = loadThresholdSource;
                    }

                    var supersededRunning = _options.ReviewReleaseDrain
                        ? ReviewReleaseDrainPolicy.RunningReleases(
                            supersededWorkers,
                            active.Select(slot => slot.AttemptId))
                        : [];
                    var admission = supersededRunning.Count > 0
                        ? ReviewReleaseDrainPolicy.Held(supersededRunning)
                        : CheckReviewCapacity();
                    ReviewSlotAdmissionDecision CheckReviewCapacity()
                    {
                        // AGT-2866: admission reads the same slot budget the per-worker
                        // cgroup is derived from. Admission polls read only cpu.max; the
                        // stateful throttling delta belongs to the capability advertisement.
                        var roleQuota = planeBudgetProbe.ReadRoleQuotaCores();
                        var diskPressure = diskAdmission.Observe();
                        return ReviewSlotAdmissionPolicy.Decide(
                            TakeTelemetry(force: true), active.Count, slotCeiling,
                            loadThreshold, AdmissionEnvelope(),
                            roleQuota, diskPressure, AdmissionClock.GetUtcNow().UtcDateTime,
                            workerPressure.Current());
                    }
                    _loadGate.Observe(admission, active.Count, DateTime.UtcNow);
                    if (!admission.Admitted)
                    {
                        if (!admissionClosed)
                        {
                            _log(
                                $"review slot admission closed: {admission.Reason}; " +
                                $"activeSlots={active.Count}");
                        }
                        admissionClosed = true;
                    }
                    else
                    {
                        if (admissionClosed)
                        {
                            _log(
                                $"review slot admission reopened: {admission.Reason}; " +
                                $"activeSlots={active.Count}");
                        }
                        admissionClosed = false;

                        // Admission owns at most one new lease per fresh telemetry
                        // observation. Persisted continuations above do not pass
                        // through this gate and never lose completed test time.
                        shutdown.ThrowIfCancellationRequested();
                        var claim = await claimAcknowledgement.WaitAsync("review claim", ct => _client.ClaimReviewAsync(
                            new ReviewClaimRequest(
                                _options.RunnerId,
                                _client.RunnerInstanceId,
                                _options.TtlSeconds,
                                AvailableSlots: 1),
                            ct));
                        observedServer = true;
                        if (emptyClaimWarning.Next(claim, DateTime.UtcNow) is { } warning)
                            _log(warning);
                        // AGT-3840: an operator re-probe from Execution Hosts.
                        // Advertise the fresh verdict before the next claim poll.
                        if (claim.ReprobeCapabilities is { Count: > 0 })
                        {
                            await ProviderAuthReprobe.RefreshAsync(_options, claim.ReprobeCapabilities, _log, shutdown);
                            nextCapabilityAdvertisement = DateTime.MinValue;
                        }
                        if (string.Equals(claim.Status, "claimed", StringComparison.OrdinalIgnoreCase))
                        {
                            if (active.Any(slot => string.Equals(
                                    slot.AttemptId,
                                    claim.Attempt!.AttemptId,
                                    StringComparison.Ordinal)))
                            {
                                _log(
                                    $"claim returned attempt {claim.Attempt!.AttemptId} already in flight " +
                                    "on this host; skipping duplicate execution");
                            }
                            else
                            {
                                _log(
                                    $"claimed remote review attempt={claim.Attempt!.AttemptId} " +
                                    $"subject={claim.Subject!.SubjectId} " +
                                    $"slot={active.Count + 1}/{slotCeiling}");
                                var executor = new RemoteReviewExecutor(_options, _client, state, _log);
                                var stale = state.Find(claim.Attempt.AttemptId);
                                if (stale is not null
                                    && !DurableReviewProcess.HasCompleted(stale)
                                    && !DurableReviewProcess.VerifyLive(stale, out var adoptionReason)
                                    && DurableReviewProcess.CanRelaunch(stale))
                                {
                                    // AGT-3647: the old lease expired with the worker
                                    // gone. The new fence runs the same attempt again
                                    // from a fresh workspace; nothing is settled as lost.
                                    active.Add((
                                        executor.RunReclaimedAsync(
                                            stale,
                                            claim,
                                            adoptionReason,
                                            shutdown),
                                        claim.Attempt.AttemptId,
                                        claim.Lease!.ResourceNamespace));
                                    reviewStartedAt[claim.Attempt.AttemptId] = DateTime.UtcNow;
                                    idleWatchdog.RecordActiveSlots(active.Count);
                                }
                                else if (stale is not null
                                    && !DurableReviewProcess.HasCompleted(stale)
                                    && !DurableReviewProcess.VerifyLive(stale, out adoptionReason))
                                {
                                    // A previous lease can expire before its loss
                                    // report is accepted. Rebind only that terminal
                                    // report to the new fence. An unproven process is
                                    // never allowed to recover write authority.
                                    stale = state.Save(stale with
                                    {
                                        Claim = claim,
                                        Phase = "adoption-failed-reclaimed",
                                        AdoptionFailure = adoptionReason,
                                    });
                                    active.Add((
                                        executor.ReportNonAdoptableAsync(
                                            stale,
                                            adoptionReason,
                                            shutdown),
                                        claim.Attempt.AttemptId,
                                        claim.Lease!.ResourceNamespace));
                                    reviewStartedAt[claim.Attempt.AttemptId] = DateTime.UtcNow;
                                    idleWatchdog.RecordActiveSlots(active.Count);
                                }
                                else
                                {
                                    active.Add((
                                        executor.RunClaimedAsync(claim, shutdown),
                                        claim.Attempt.AttemptId,
                                        claim.Lease!.ResourceNamespace));
                                    reviewStartedAt[claim.Attempt.AttemptId] = DateTime.UtcNow;
                                    idleWatchdog.RecordActiveSlots(active.Count);
                                }
                            }
                        }
                        else
                        {
                            // AGT-3400 S4: an idle per-card queue may run one
                            // shadow package beside the per-card slots.
                            await packageSlot.PollAsync(DateTime.UtcNow, shutdown);
                        }
                    }

                    consecutiveFaults = 0;
                    if (observedServer
                        && connectivity.RecordSuccess(DateTime.UtcNow, "review claim poll"))
                    {
                        TakeTelemetry(force: true);
                        nextCapabilityAdvertisement = DateTime.MinValue;
                    }
                    await DelayThroughShutdown(
                        TimeSpan.FromSeconds(_options.PollSeconds),
                        shutdown);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    // Active durable workers observe the handoff below.
                }
                catch (TaskServerException fatal) when (fatal.StatusCode is 401 or 403)
                {
                    _log(
                        $"review claim poll rejected with {fatal.StatusCode}; " +
                        $"exiting for re-registration: {fatal.Message}");
                    throw;
                }
                catch (TaskServerException exception) when (
                    ReviewClaimRegistrationRecovery.IsRequired(exception)
                    && !shutdown.IsCancellationRequested)
                {
                    _log(
                        $"review claim authority lost code={exception.ErrorCode}; " +
                        "performing full review executor re-registration");
                    await WithServerRetryAsync(
                        "review claim authority recovery registration",
                        () => RegisterAsync(shutdown),
                        connectivity,
                        () => active.Count,
                        shutdown,
                        HonorControlBeforeClaimsAsync);
                    nextCapabilityAdvertisement = DateTime.MinValue;
                }
                catch (Exception exception) when (RemoteRunnerDaemon.IsTransientServerFault(exception))
                {
                    var delay = TaskServerConnectivityMonitor.RetryDelay(
                        _options.PollSeconds,
                        ++consecutiveFaults);
                    connectivity.RecordFailure(
                        DateTime.UtcNow,
                        "review claim poll",
                        exception,
                        delay,
                        active.Count);
                    TakeTelemetry(force: true);
                    await DelayThroughShutdown(delay, shutdown);
                }
                catch (Exception exception)
                {
                    // A server-side conflict is visible but must not churn the
                    // daemon or its detached workers.
                    _log($"review claim poll failed; retrying next tick: {exception.Message}");
                    await DelayThroughShutdown(
                        TimeSpan.FromSeconds(_options.PollSeconds),
                        shutdown);
                }
            }

        }
        catch (ReviewStartupControlException)
        {
            // The host-local control request already logged why startup ended.
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            _log("review daemon startup stopped during Task Server communication");
        }

        state.Flush();
        auxiliaryStop.Cancel();
        await oneShotPoll;
        await gitSetupPoll;
        await repositoryProbePoll;
        await modelCallPoll;
        await invocationPoll;
        await quotaPoll;
        if (active.Count > 0)
            await Task.WhenAll(active.Select(slot => slot.Run));
        await packageSlot.DrainAsync();
        _log(drainedToStop
            ? "review daemon stopped after the acknowledged drain"
            : "review daemon handoff complete; durable review workers are ready for replacement adoption");
        if (idleWatchdog.Tripped)
            throw new InvalidOperationException(
                "The slot-free review daemon stopped polling and was terminated by its idle watchdog.");
    }

    private async Task<T> WithServerRetryAsync<T>(
        string operation,
        Func<Task<T>> call,
        TaskServerConnectivityMonitor connectivity,
        Func<int> activeSlots,
        CancellationToken shutdown,
        Func<CancellationToken, Task>? controlCheck = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            shutdown.ThrowIfCancellationRequested();
            if (controlCheck is not null)
                await controlCheck(shutdown);
            try
            {
                var result = await call();
                connectivity.RecordSuccess(DateTime.UtcNow, operation);
                return result;
            }
            catch (Exception exception) when (
                RemoteRunnerDaemon.IsTransientServerFault(exception)
                && !shutdown.IsCancellationRequested)
            {
                var delay = TaskServerConnectivityMonitor.RetryDelay(
                    _options.PollSeconds,
                    attempt);
                connectivity.RecordFailure(
                    DateTime.UtcNow,
                    operation,
                    exception,
                    delay,
                    activeSlots());
                var deadline = DateTime.UtcNow.Add(delay);
                while (DateTime.UtcNow < deadline)
                {
                    if (controlCheck is not null)
                        await controlCheck(shutdown);
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;
                    await Task.Delay(
                        remaining < TimeSpan.FromMilliseconds(250)
                            ? remaining
                            : TimeSpan.FromMilliseconds(250),
                        shutdown);
                }
            }
        }
    }

    /// <summary>
    /// AGT-2868: which directories can name the generation a stray belonged to.
    /// The review unit is where the seven orphaned MSBuild nodes were found, and
    /// they were all started below the review work root, so the attempt
    /// directory alone already attributes them.
    /// </summary>
    private StraySweepContext StraySweepContextFor(IReadOnlyList<PersistedReviewSlot> retained)
    {
        var roots = new List<StrayGenerationRoot>
        {
            new(_options.ReviewWorkDir),
            new(_options.StateDir),
        };
        foreach (var slot in retained)
        {
            var attemptId = slot.Claim.Attempt?.AttemptId;
            if (attemptId is null) continue;
            roots.Add(new StrayGenerationRoot(slot.WorkspacePath, attemptId));
            roots.Add(new StrayGenerationRoot(slot.WorkerDirectory, attemptId));
        }
        return new StraySweepContext(
            TimeSpan.FromSeconds(Math.Max(1, _options.RunTimeoutSeconds)),
            roots);
    }

    private sealed class ReviewStartupControlException : Exception
    {
    }

    private static async Task DelayThroughShutdown(
        TimeSpan delay,
        CancellationToken shutdown)
    {
        try { await Task.Delay(delay, shutdown); }
        catch (OperationCanceledException) { }
    }
}
