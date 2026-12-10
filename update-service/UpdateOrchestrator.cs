using System.Diagnostics;
using System.Text;
using AgentStudio.TaskServer.Contracts;
using AgentTaskboard.UpdateService.Installation;

namespace AgentTaskboard.UpdateService;

/// <summary>
/// ADR-0031 9-phase pipeline:
///   1. preparing               — write run folder + pre-snapshot
///   2. pausing-runners         — PUT mode=manual on every project
///   3. pulling                 — git fetch + pull --ff-only
///   4. building                - run the tagged project's release restore commands
///   5. restarting              — stop-stable.sh + start-stable.sh (DETACH=1)
///   6. verifying-after-restart — six-check matrix (ADR-0031)
///   7. resuming                — restore each project's pre mode
///   8. done                    — write post-snapshot + summary, append history
///   9. idle                    — steady state until the next trigger
///
/// Failure of any phase (3..7) flips to <c>phase=failed</c> with a
/// structured <see cref="VerificationFailure"/> array (when verification
/// caused the failure) plus a captured run folder. Auto-rollback is opt-in
/// via <see cref="UpdateServiceOptions.AutoRollback"/>.
/// </summary>
public sealed class UpdateOrchestrator
{
    /// <summary>
    /// Run-folder copy of the manifest the run intends to install. It is the
    /// identity source handed to the restarted backend; it is copied into the
    /// checkout root only after verification passes.
    /// </summary>
    public const string IntendedManifestFileName = "intended-build-manifest.json";

    /// <summary>Run-folder copy of the manifest a rollback restores.</summary>
    public const string RollbackManifestFileName = "rollback-build-manifest.json";

    /// <summary>
    /// Run-folder evidence for the post-restart frontend probe: every
    /// loopback origin that was tried with its status or error, and the
    /// listener list for the frontend port at the moment of the verdict
    /// (AGT-2862). Written whether the probe passed or failed, because a
    /// passing probe on the "wrong" spelling is exactly what a future
    /// loopback regression looks like.
    /// </summary>
    public const string FrontendProbeFileName = "frontend-probe.txt";

    /// <summary>
    /// Environment variable <c>BuildIdentity.Load</c> reads before falling
    /// back to <c>&lt;AppContext.BaseDirectory&gt;/build-manifest.json</c>.
    /// The restart phases export it so the backend they start reports the
    /// identity this run intends, without the run having to install that
    /// manifest into the checkout before the mutation boundary.
    /// </summary>
    public const string BuildManifestEnvironmentVariable = "ATP_BUILD_MANIFEST";

    /// <summary>
    /// Per-run record of what the post-restart verification steps needed from
    /// the instance that was running when the run started (AGT-2865). Written
    /// by both pipelines, so a refusal is readable from the run folder alone.
    /// </summary>
    public const string VerificationPreconditionsFileName = "verification-preconditions.json";

    private readonly UpdateStatusStore _store;
    private readonly IGitProbe _git;
    private readonly IBackendProbe _backend;
    private readonly UpdateVerifier _verifier;
    private readonly ReleasePreflightService _releasePreflight;
    private readonly VerificationPreconditionService _preconditions;
    private readonly UpdateServiceOptions _options;
    private readonly ILogger<UpdateOrchestrator> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public UpdateOrchestrator(
        UpdateStatusStore store,
        IGitProbe git,
        IBackendProbe backend,
        UpdateVerifier verifier,
        ReleasePreflightService releasePreflight,
        VerificationPreconditionService preconditions,
        UpdateServiceOptions options,
        ILogger<UpdateOrchestrator> logger,
        ILoggerFactory loggerFactory)
    {
        _store = store;
        _git = git;
        _backend = backend;
        _verifier = verifier;
        _releasePreflight = releasePreflight;
        _preconditions = preconditions;
        _options = options;
        _logger = logger;
        _loggerFactory = loggerFactory;
    }

    /// <summary>
    /// AGT-2947 (Dossier AGT-W63 D6): this loopback service owns dev/stable
    /// checkouts only. Installed Compose, systemd and runner-host placements
    /// have their own updater, so the service refuses them until an explicit
    /// adapter exists.
    /// </summary>
    private string? PlacementRefusal()
    {
        if (InstallationUpgradePolicy.MayApply(InstallationUpdater.CheckoutUpdateService, _options.Placement))
            return null;
        var owner = InstallationUpgradePolicy.SelectUpdater(_options.Placement);
        _logger.LogWarning("Update refused: placement {Placement} is owned by {Owner}", _options.Placement, owner);
        return $"placement {_options.Placement} is owned by {owner}; the checkout update service does not apply it";
    }

    /// <summary>
    /// Starts an update run. <paramref name="force"/> overrides manual mode and
    /// an in-flight run; it only arrives here from a token-authorized request,
    /// and every forced trigger is logged with its <paramref name="caller"/>.
    /// </summary>
    public (string RunId, string Phase, string Message) StartTrigger(string trigger, bool force, string caller, CancellationToken ct)
    {
        if (force)
            _logger.LogWarning("Forced update trigger from {Caller} (trigger={Trigger})", caller, trigger);
        if (PlacementRefusal() is { } refusal)
            return ("(none)", _store.Get().Phase, refusal);
        var (origin, behindBy) = RefreshGitStatus();
        // Release-mode updates are driven by an approved immutable tag, not by
        // whether this checkout happens to be behind the moving main branch.
        if (!_options.RequireReleaseManifest && string.IsNullOrEmpty(origin))
            return ("(none)", _store.Get().Phase, "Stable release source unavailable");
        if (!_options.RequireReleaseManifest && behindBy <= 0)
        {
            _logger.LogInformation("Update trigger ignored because stable is not behind origin (behindBy={BehindBy})", behindBy);
            return ("(none)", _store.Get().Phase, "already up to date");
        }

        if (!CanApplyForTrigger(trigger, force))
        {
            _logger.LogInformation(
                "Update trigger ignored because apply mode is manual (trigger={Trigger}, force={Force}, behindBy={BehindBy})",
                trigger, force, behindBy);
            return ("(none)", _store.Get().Phase, "manual apply mode");
        }

        if (!_gate.Wait(0, CancellationToken.None))
        {
            var current = _store.Get();
            if (!force) return (current.CurrentRunId ?? "(unknown)", current.Phase, "already running");
            var queuedRunId = NewRunId();
            _ = Task.Run(async () =>
            {
                await _gate.WaitAsync(ct);
                try { await RunOrchestrationAsync(queuedRunId, trigger, force, ct); }
                finally { _gate.Release(); }
            }, ct);
            return (queuedRunId, "preparing", "queued behind in-flight run");
        }

        var runId = NewRunId();
        var startedAt = DateTime.UtcNow;
        SetPhase("preparing", $"run {runId}: queued", runId, startedAt);

        _ = Task.Run(async () =>
        {
            try { await RunOrchestrationAsync(runId, trigger, force, ct); }
            finally { _gate.Release(); }
        }, ct);

        return (runId, "preparing", "accepted");
    }

    private bool CanApplyForTrigger(string trigger, bool force)
    {
        if (force) return true;
        if (!string.Equals(_options.Mode, "manual", StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(trigger, "manual", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trigger, "manual-rollback", StringComparison.OrdinalIgnoreCase);
    }

    private bool ShouldQuiesceRunners()
        => !string.Equals(_options.Mode, "manual", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Manual-rollback entry. The runId must match the most recent run; the
    /// snapshot HEAD is read from <c>pre-snapshot.json</c> in that run's
    /// folder, then we replay phases 5+6+7 against that SHA.
    /// </summary>
    public (string RunId, string Phase, string Message) StartManualRollback(string runId, CancellationToken ct)
    {
        if (PlacementRefusal() is { } refusal)
            return (runId, _store.Get().Phase, refusal);
        if (!_gate.Wait(0, CancellationToken.None))
            return (runId, _store.Get().Phase, "already running");

        var startedAt = DateTime.UtcNow;
        SetPhase("rolling-back", $"manual rollback for run {runId}", runId, startedAt);
        _ = Task.Run(async () =>
        {
            try { await RunRollbackAsync(runId, manual: true, ct); }
            finally { _gate.Release(); }
        }, ct);
        return (runId, "rolling-back", "accepted");
    }

    // ─── pipeline ───────────────────────────────────────────────────────────

    private async Task RunOrchestrationAsync(string runId, string trigger, bool force, CancellationToken ct)
    {
        var startedAt = DateTime.UtcNow;
        var folder = new RunFolder(_options.RunsDirectory, runId, _loggerFactory.CreateLogger<RunFolder>());

        var headBefore = _git.HeadShort();
        UpdateRunSnapshot? preSnapshot = null;
        Dictionary<string, string>? restoreModes = null;

        try
        {
            var (_, behindBy) = RefreshGitStatus();
            if (!_options.RequireReleaseManifest && behindBy <= 0 && !force)
            {
                _logger.LogInformation(
                    "Update run {RunId} ignored at execution time because stable is not behind origin (behindBy={BehindBy})",
                    runId, behindBy);
                SetPhase("idle", "already up to date", null, null);
                return;
            }

            if (!CanApplyForTrigger(trigger, force))
            {
                _logger.LogInformation(
                    "Update run {RunId} ignored at execution time because apply mode is manual (trigger={Trigger}, force={Force}, behindBy={BehindBy})",
                    runId, trigger, force, behindBy);
                SetPhase("idle", "manual apply mode", null, null);
                return;
            }

            // PHASE 1 — preparing
            SetPhase("preparing", "snapshotting pre-state", runId, startedAt);
            ReleaseManifest? intendedRelease = null;
            ReleaseManifest? observedRelease = null;
            ReleaseComparison? releaseComparison = null;
            ProjectReleaseDefinition? releaseDefinition = null;
            if (_options.RequireReleaseManifest)
            {
                var release = await _releasePreflight.EvaluateAsync(allowDowngrade: false, ct);
                releaseComparison = release;
                folder.WriteOutput("release-preflight.json", System.Text.Json.JsonSerializer.Serialize(release,
                    new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, WriteIndented = true }));
                if (release.VerificationPreconditions is not null)
                    folder.WriteOutput(VerificationPreconditionsFileName, SerializeIndented(release.VerificationPreconditions));
                if (!release.Allowed)
                {
                    FinishFailed(runId, startedAt, headBefore, headBefore, trigger,
                        $"release preflight refused: {string.Join("; ", release.Errors)}", null, folder, preSnapshot,
                        release.Candidate, release.Running, release.Direction.ToString());
                    return;
                }
                intendedRelease = release.Candidate;
                if (release.Installed is not null)
                    folder.WriteOutput(RollbackManifestFileName, System.Text.Json.JsonSerializer.Serialize(release.Installed,
                        new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, WriteIndented = true }));
                if (intendedRelease is not null)
                    folder.WriteOutput(IntendedManifestFileName, System.Text.Json.JsonSerializer.Serialize(intendedRelease,
                        new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, WriteIndented = true }));

                if (release.Direction == ReleaseDirection.SameVersion)
                {
                    FinishHistory(runId, startedAt, headBefore, headBefore, "no-op", null, trigger,
                        null, null, folder.Root, intendedRelease?.Tag, release.Running?.Tag,
                        release.Direction.ToString(), intendedRelease?.Integrity, intendedRelease, release.Running);
                    FinishDone(runId, startedAt, headBefore, headBefore,
                        $"release {intendedRelease?.Tag ?? "unknown"} is already running", null);
                    return;
                }

                var rollbackBundle = Path.Combine(folder.Root, "rollback-source.bundle");
                var (bundleRc, bundleOut) = await RunProcessAsync(
                    "git", new[] { "bundle", "create", rollbackBundle, "HEAD" },
                    _options.StableCheckoutDir, ct);
                folder.WriteOutput("rollback-source-output.txt", bundleOut);
                if (bundleRc != 0)
                {
                    FinishFailed(runId, startedAt, headBefore, headBefore, trigger,
                        $"could not preserve immutable rollback source (rc={bundleRc})", null, folder, preSnapshot);
                    return;
                }

                var (candidateRc, candidateOutput, candidateErrors, candidateDefinition) =
                    await FetchAndValidateCandidateAsync(intendedRelease!, ct);
                releaseDefinition = candidateDefinition;
                folder.WriteOutput("candidate-artifact-preflight.txt", candidateOutput);
                if (candidateRc != 0 || candidateErrors.Count > 0)
                {
                    var errors = candidateErrors.Count > 0
                        ? candidateErrors
                        : new[] { $"candidate immutable tag fetch failed (rc={candidateRc})" };
                    releaseComparison = release with
                    {
                        Allowed = false,
                        Errors = release.Errors.Concat(errors).ToArray()
                    };
                    _store.SetReleaseComparison(releaseComparison);
                    folder.WriteOutput("release-preflight.json", System.Text.Json.JsonSerializer.Serialize(releaseComparison,
                        new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, WriteIndented = true }));
                    FinishFailed(runId, startedAt, headBefore, headBefore, trigger,
                        $"release preflight refused: {string.Join("; ", errors)}", null, folder, preSnapshot,
                        intendedRelease, release.Running, release.Direction.ToString());
                    return;
                }
            }
            else
            {
                // AGT-2865: the branch pipeline has no release gate, so the
                // verification preconditions are evaluated here directly. The
                // rule is the release path's rule: only a step the running
                // instance proves cannot pass - its endpoint absent or closed
                // by configuration - refuses the run, and it refuses before
                // anything has been stopped.
                var preconditions = await _preconditions.EvaluateAsync(ct);
                folder.WriteOutput(VerificationPreconditionsFileName, SerializeIndented(preconditions));
                var blocking = VerificationPreconditionPolicy.BlockingErrors(preconditions);
                if (blocking.Count > 0)
                {
                    FinishFailed(runId, startedAt, headBefore, headBefore, trigger,
                        $"verification preconditions refused: {string.Join("; ", blocking)}",
                        null, folder, preSnapshot);
                    return;
                }
            }
            var preModes = await _backend.ReadProjectModesAsync(ct) ?? new Dictionary<string, string>();
            var shouldQuiesceRunners = ShouldQuiesceRunners();
            restoreModes = shouldQuiesceRunners ? new Dictionary<string, string>(preModes) : null;
            preSnapshot = await CaptureSnapshotAsync("pre", runId, headBefore, preModes, ct);
            folder.WriteSnapshot(preSnapshot);

            // PHASE 2 — pausing-runners
            if (shouldQuiesceRunners)
            {
                SetPhase("pausing-runners", $"pausing {preModes.Count} project runner(s)", runId, startedAt);
                foreach (var kv in preModes)
                    if (kv.Value != "manual")
                        await _backend.SetModeAsync(kv.Key, "manual", "update-quiesce", ct);
            }
            else
            {
                _logger.LogInformation(
                    "Update run {RunId} is applying without runner quiesce because update apply mode is manual",
                    runId);
            }

            // PHASE 3 — install the exact immutable release commit. Legacy
            // mode retains the old origin/main path only when the release gate
            // is explicitly disabled for a development/test installation.
            SetPhase("pulling", intendedRelease is null
                ? "git fetch + merge --ff-only"
                : $"fetching immutable release {intendedRelease.Tag}", runId, startedAt);
            var (pullRc, pullOut) = intendedRelease is null
                ? await FetchAndMergeMainAsync(ct)
                : await RunProcessAsync("git", new[] { "checkout", "--detach", "--force", intendedRelease.Commit },
                    _options.StableCheckoutDir, ct);
            folder.WriteOutput("pull-output.txt", pullOut);
            if (pullRc != 0)
            {
                FinishFailed(runId, startedAt, headBefore, _git.HeadShort(), trigger,
                    $"git pull failed (rc={pullRc})", null, folder, preSnapshot);
                return;
            }
            // Do NOT install the candidate build-manifest.json here. It is
            // kept only in the run folder (intended-build-manifest.json,
            // written above) until restart clears health + runtime-identity
            // verification. Installing it early made a failure between here
            // and restart look, to the next preflight, like the new
            // candidate was already running when the live backend was still
            // the old process (the "false divergence refusal" incident).
            // The restarted backend still reports the candidate identity:
            // phase 5 hands it that same run-folder manifest through
            // ATP_BUILD_MANIFEST (see IdentityHandoffFor below), so the
            // mutation boundary and the identity source no longer
            // contradict each other.
            var headAfterPull = _git.HeadShort();
            _store.SetHead(headAfterPull);

            // Terminal transition for the three failure sites between the
            // restart and the mutation boundary. The checkout revert runs
            // before "failed" is published, because that phase is what every
            // observer treats as "the run is over and its side effects are on
            // disk": the operator view, the next preflight, and the restart
            // drill all read the checkout the moment they see it. Publishing
            // the phase first left the revert trailing behind it by one
            // `git checkout` process spawn (measured 4-7 ms on an idle Linux
            // host, far wider on a loaded gate host), so a reader could see a
            // failed run whose checkout was still on the candidate commit
            // (AGT-2855). The failure sites before the restart already revert
            // first; this puts the later ones on the same order.
            //
            // Auto-rollback stays behind the transition on purpose: it drives
            // its own observable "rolling-back" phases and writes its own
            // result artefact, so it is a successor to the failure rather
            // than part of it, and it restores the checkout itself.
            //
            // The head the transition records is the one the revert left
            // behind, not the candidate the run passed through, for the same
            // reason: a terminal record has to describe the state a reader
            // will actually find. It is also what makes the ordering provable
            // after the fact, because that field is frozen into the snapshot
            // and the history row at the moment the phase flips.
            async Task FailAfterRestoringCheckoutAsync(
                string error,
                IReadOnlyList<VerificationFailure>? failures,
                ReleaseManifest? observed)
            {
                var headAfter = _options.AutoRollback
                    ? headAfterPull
                    : await RollbackCheckoutToAsync(headBefore, ct);
                FinishFailed(runId, startedAt, headBefore, headAfter, trigger, error, failures,
                    folder, preSnapshot, intendedRelease, observed, releaseComparison?.Direction.ToString());
                if (_options.AutoRollback) await RunRollbackAsync(runId, manual: false, ct);
            }

            // PHASE 4 — building. Stop the whole stack (backend, frontend dev
            // server, any process it owns under the checkout) BEFORE the
            // locked restore/npm ci runs. Running `npm ci` while the frontend
            // dev server (and its esbuild children) still holds files open
            // under frontend/node_modules fails with EPERM on Windows.
            SetPhase("building", "stopping stack before locked dependency restore", runId, startedAt);
            var (stopRc, stopOut) = await StopStackAsync(ct);
            folder.WriteOutput("stop-output.txt", stopOut);
            if (stopRc != 0)
            {
                var headAfterStopFailure = await RollbackCheckoutToAsync(headBefore, ct);
                FinishFailed(runId, startedAt, headBefore, headAfterStopFailure, trigger,
                    $"stopping the stack before dependency restore failed (rc={stopRc})", null, folder, preSnapshot);
                return;
            }

            var (locked, holder) = await CheckNodeModulesUnlockedAsync(ct);
            if (locked)
            {
                var headAfterLockFailure = await RollbackCheckoutToAsync(headBefore, ct);
                FinishFailed(runId, startedAt, headBefore, headAfterLockFailure, trigger,
                    $"frontend/node_modules is still held open by {holder}; refusing to run npm ci", null, folder, preSnapshot);
                return;
            }

            SetPhase("building", "locked dependency restore", runId, startedAt);
            var (buildRc, buildOut, buildRan) = await RestoreDependenciesAsync(releaseDefinition, ct);
            if (buildRan) folder.WriteOutput("dependency-restore-output.txt", buildOut);
            if (buildRc != 0)
            {
                var headAfterRestoreFailure = await RollbackCheckoutToAsync(headBefore, ct);
                FinishFailed(runId, startedAt, headBefore, headAfterRestoreFailure, trigger,
                    $"dependency restore failed (rc={buildRc})", null, folder, preSnapshot);
                return;
            }

            // PHASE 5 — restarting
            SetPhase("restarting", "starting stable backend", runId, startedAt);
            var restartStartedAt = DateTime.UtcNow;
            var identityHandoff = IdentityHandoffFor(intendedRelease is null ? null : folder.Root, IntendedManifestFileName);
            if (intendedRelease is not null && identityHandoff is null)
            {
                // Without the handoff the restarted backend would report the
                // manifest still sitting in the checkout root, i.e. the
                // previous release, and fail its own identity check further
                // down for a reason that has nothing to do with the build.
                // Say so here instead.
                var headAfterHandoffFailure = await RollbackCheckoutToAsync(headBefore, ct);
                FinishFailed(runId, startedAt, headBefore, headAfterHandoffFailure, trigger,
                    $"run folder is missing {IntendedManifestFileName}; refusing to restart without the identity handoff",
                    null, folder, preSnapshot, intendedRelease, null, releaseComparison?.Direction.ToString());
                return;
            }
            var (startRc, startOut) = await StartStackAsync(identityHandoff, ct);
            folder.WriteOutput("start-stable-output.txt", DescribeHandoff(identityHandoff) + startOut);
            if (startRc != 0)
            {
                var headAfterRestartFailure = await RollbackCheckoutToAsync(headBefore, ct);
                FinishFailed(runId, startedAt, headBefore, headAfterRestartFailure, trigger,
                    $"restart failed (rc={startRc})", null, folder, preSnapshot);
                return;
            }

            // Wait until backend is reachable before starting the strict matrix.
            // A cold compile (many changed commits) can take ~3 minutes before
            // dotnet starts listening; the budget below (default 10 minutes)
            // gives that headroom instead of failing fast on a process that
            // is still alive and compiling.
            var healthWaitBudget = TimeSpan.FromSeconds(Math.Max(_options.HealthWaitSeconds, _options.RestartHealthWaitSeconds));
            var healthy = await _backend.WaitForHealthyAsync(healthWaitBudget, ct);
            var backendStartupSeconds = (int)(DateTime.UtcNow - restartStartedAt).TotalSeconds;

            // Facts first, decision second (AGT-2862). Each check only runs
            // when the previous one leaves a backend worth asking: a dead
            // backend has no identity to read, and a backend on the wrong
            // identity makes the frontend irrelevant.
            var identityRequired = intendedRelease is not null;
            var identityMatched = false;
            if (healthy && identityRequired)
            {
                observedRelease = ReleasePreflightService.ToManifest(await _backend.ReadRuntimeVersionAsync(ct));
                identityMatched = observedRelease is not null
                    && StableReleaseContract.IdentityEquals(observedRelease, intendedRelease!);
            }

            // A run must not report success with the backend up and the
            // frontend still down, so the frontend port is the last check
            // before the mutation boundary.
            FrontendProbeResult? frontendProbe = null;
            if (healthy && (!identityRequired || identityMatched))
            {
                frontendProbe = await ProbeFrontendAsync(ct);
                folder.WriteOutput(FrontendProbeFileName, FrontendProbe.Render(frontendProbe));
            }
            var frontendStartupSeconds = frontendProbe?.Seconds;

            var verdict = RestartVerdictPolicy.Decide(new RestartFacts(
                BackendHealthy: healthy,
                IdentityRequired: identityRequired,
                IdentityMatched: identityMatched,
                FrontendUp: frontendProbe?.Up ?? false));

            if (verdict == RestartVerdict.RollBack)
            {
                var (error, failure) = healthy
                    ? ("runtime identity does not equal intended build manifest",
                        new VerificationFailure("runtime-identity", observedRelease?.Tag ?? "missing", intendedRelease!.Tag))
                    : ("backend did not come back healthy",
                        new VerificationFailure("healthz-stable", $"timeout after {healthWaitBudget.TotalSeconds:F0}s", "/healthz=200"));
                await FailAfterRestoringCheckoutAsync(error, new[] { failure }, healthy ? observedRelease : null);
                return;
            }

            if (verdict == RestartVerdict.Degraded)
            {
                FinishDegraded(runId, startedAt, headBefore, headAfterPull, trigger, frontendProbe!,
                    folder, preSnapshot, intendedRelease, observedRelease, releaseComparison?.Direction.ToString(),
                    backendStartupSeconds);
                return;
            }

            // Mutation boundary: only now, after restart has cleared health,
            // runtime-identity, and the frontend port check, do we commit the
            // intended manifest into the live checkout. If this write itself
            // fails the backend is already confirmed running the candidate,
            // so we do not roll the checkout back (that would desync the
            // running process from HEAD); the run is reported failed and the
            // next preflight's divergence explanation will point at this run.
            if (intendedRelease is not null)
            {
                try
                {
                    File.Copy(_options.CandidateManifestFile,
                        Path.Combine(_options.StableCheckoutDir, _options.BuildManifestFile), overwrite: true);
                }
                catch (Exception ex)
                {
                    FinishFailed(runId, startedAt, headBefore, headAfterPull, trigger,
                        $"backend verified at candidate identity but could not commit the build manifest: {ex.Message}",
                        null, folder, preSnapshot, intendedRelease, observedRelease, releaseComparison?.Direction.ToString());
                    return;
                }
            }

            // PHASE 6 — verifying-after-restart
            SetPhase("verifying-after-restart", "running 6-check matrix", runId, startedAt);
            var verification = await _verifier.RunAsync(runId, preModes, folder.AppendVerification, ct);
            if (!verification.AllPassed)
            {
                var failedSteps = string.Join(", ", verification.Failures.Select(f => f.Step));
                var hint = verification.Failures.Any(f => f.Observed != null && f.Observed.Contains("no response"))
                    ? ". The backend may not have finished starting after the update"
                    : "";
                FinishFailed(runId, startedAt, headBefore, headAfterPull, trigger,
                    $"verification failed ({failedSteps}){hint}",
                    verification.Failures, folder, preSnapshot);

                if (_options.AutoRollback)
                    await RunRollbackAsync(runId, manual: false, ct);
                return;
            }

            // PHASE 7 — resuming
            if (restoreModes is not null)
            {
                SetPhase("resuming", "restoring runner modes", runId, startedAt);
                await RestoreRunnerModesAsync(restoreModes, folder, "resume-output.txt", ct);
                restoreModes = null;
            }

            // PHASE 8 — done
            var headAfter = _git.HeadShort();
            _store.SetHead(headAfter);
            var postModes = await _backend.ReadProjectModesAsync(ct) ?? new Dictionary<string, string>();
            var postSnapshot = await CaptureSnapshotAsync("post", runId, headAfter, postModes, ct);
            folder.WriteSnapshot(postSnapshot);
            folder.WriteSummary(BuildSummaryMarkdown(runId, trigger, startedAt, headBefore, headAfter, preSnapshot, postSnapshot, verification, null,
                backendStartupSeconds, frontendStartupSeconds, frontendProbe));

            FinishHistory(runId, startedAt, headBefore, headAfter, "ok", null, trigger, null, null, folder.Root,
                intendedRelease?.Tag, observedRelease?.Tag, releaseComparison?.Direction.ToString(), intendedRelease?.Integrity,
                intendedRelease, observedRelease, backendStartupSeconds, frontendStartupSeconds);
            FinishDone(runId, startedAt, headBefore, headAfter,
                $"updated {headBefore} -> {headAfter}", null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Run {RunId} crashed", runId);
            var headNow = _git.HeadShort();
            FinishFailed(runId, startedAt, headBefore, headNow, trigger,
                $"orchestration crashed: {ex.Message}", null, folder, preSnapshot);
        }
        finally
        {
            if (restoreModes is not null)
                await RestoreRunnerModesAsync(restoreModes, folder, "resume-output.txt", CancellationToken.None);
        }
    }

    // ─── rollback ───────────────────────────────────────────────────────────

    private async Task RunRollbackAsync(string parentRunId, bool manual, CancellationToken ct)
    {
        var folder = new RunFolder(_options.RunsDirectory, parentRunId, _loggerFactory.CreateLogger<RunFolder>());
        var headBefore = _git.HeadShort();
        var rollbackStartedAt = DateTime.UtcNow;
        var rollbackTrigger = manual ? "manual-rollback" : "auto-rollback";
        var rollbackManifest = ReadReleaseManifest(Path.Combine(folder.Root, RollbackManifestFileName));

        // Read the snapshot SHA + project modes from disk so manual rollback
        // works even after a process restart. Modes feed phase-6 (strict
        // matrix needs the pre-snapshot project list) and phase-7 (resume
        // restores each project's pre-update mode).
        var (targetSha, preModes) = await ReadPreSnapshotAsync(folder.Root, ct);

        if (string.IsNullOrWhiteSpace(targetSha))
        {
            _logger.LogWarning("rollback: pre-snapshot SHA unknown, aborting");
            var missing = new RollbackResult(parentRunId, "failed",
                headBefore, headBefore, rollbackStartedAt, DateTime.UtcNow,
                "pre-snapshot.json missing or unparsable", VerificationFailures: null);
            folder.WriteRollbackResult(missing);
            AppendRollbackHistory(parentRunId, rollbackTrigger, rollbackStartedAt, headBefore, headBefore, missing, folder.Root);
            return;
        }

        SetPhase("rolling-back", $"resetting to {targetSha}", parentRunId, DateTime.UtcNow);
        var startedAt = rollbackStartedAt;
        try
        {
            // PHASE 5' — stop + git reset + start.
            var (stopRc, stopOut) = await RunBashAsync(_options.StopScript, "", _options.DevspaceDir, ct);
            folder.WriteOutput("rollback-stop-output.txt", stopOut);
            // Continue regardless: a stable that's already down is not an error.

            var (rsRc, rsOut) = await RunProcessAsync(
                "git", new[] { "reset", "--hard", targetSha }, _options.StableCheckoutDir, ct);
            if (rsRc != 0 && File.Exists(Path.Combine(folder.Root, "rollback-source.bundle")))
            {
                var (fetchRc, fetchOut) = await RunProcessAsync(
                    "git", new[] { "fetch", Path.Combine(folder.Root, "rollback-source.bundle"), "HEAD" },
                    _options.StableCheckoutDir, ct);
                rsOut += $"\n--- bundle recovery (rc={fetchRc}) ---\n{fetchOut}";
                if (fetchRc == 0)
                {
                    var retry = await RunProcessAsync(
                        "git", new[] { "reset", "--hard", targetSha }, _options.StableCheckoutDir, ct);
                    rsRc = retry.Rc;
                    rsOut += $"\n--- reset retry (rc={rsRc}) ---\n{retry.Output}";
                }
            }
            folder.WriteOutput("rollback-reset-output.txt", rsOut);
            if (rsRc != 0)
            {
                var failedReset = new RollbackResult(parentRunId, "failed",
                    headBefore, _git.HeadShort(), startedAt, DateTime.UtcNow,
                    $"git reset --hard rc={rsRc}", VerificationFailures: null);
                folder.WriteRollbackResult(failedReset);
                AppendRollbackHistory(parentRunId, rollbackTrigger, startedAt, headBefore, _git.HeadShort(), failedReset, folder.Root);
                return;
            }

            var headAfterReset = _git.HeadShort();
            _store.SetHead(headAfterReset);

            if (rollbackManifest is not null)
            {
                File.Copy(Path.Combine(folder.Root, RollbackManifestFileName),
                    Path.Combine(_options.StableCheckoutDir, _options.BuildManifestFile), overwrite: true);
            }

            // The rollback target manifest is already back in the checkout
            // root, but the backend is started against the run folder's copy
            // for the same reason the forward path does: the identity the
            // restarted process reports must be the identity this phase
            // decided on, never whatever a previous build happened to leave
            // next to the assembly.
            var rollbackHandoff = IdentityHandoffFor(
                rollbackManifest is null ? null : folder.Root, RollbackManifestFileName);
            var (startRc, startOut) = await RunRestartAsync(rollbackHandoff, ct);
            folder.WriteOutput("rollback-start-output.txt", DescribeHandoff(rollbackHandoff) + startOut);
            var healthy = await _backend.WaitForHealthyAsync(TimeSpan.FromSeconds(_options.HealthWaitSeconds), ct);

            if (startRc != 0 || !healthy)
            {
                var failedStart = new RollbackResult(parentRunId, "failed",
                    headBefore, headAfterReset, startedAt, DateTime.UtcNow,
                    $"start rc={startRc} healthy={healthy}",
                    VerificationFailures: new[]
                    {
                        new VerificationFailure(
                            "healthz-stable",
                            $"start rc={startRc} healthy={healthy} after {_options.HealthWaitSeconds}s wait",
                            "/healthz=200 after rollback restart")
                    });
                folder.WriteRollbackResult(failedStart);
                AppendRollbackHistory(parentRunId, rollbackTrigger, startedAt, headBefore, headAfterReset, failedStart, folder.Root);
                return;
            }

            if (rollbackManifest is not null)
            {
                var observedRollback = ReleasePreflightService.ToManifest(await _backend.ReadRuntimeVersionAsync(ct));
                if (observedRollback is null || !StableReleaseContract.IdentityEquals(observedRollback, rollbackManifest))
                {
                    var mismatch = new[]
                    {
                        new VerificationFailure("runtime-identity", observedRollback?.Tag ?? "missing", rollbackManifest.Tag)
                    };
                    var failedIdentity = new RollbackResult(parentRunId, "failed",
                        headBefore, headAfterReset, startedAt, DateTime.UtcNow,
                        "runtime identity does not equal rollback manifest", mismatch);
                    folder.WriteRollbackResult(failedIdentity);
                    AppendRollbackHistory(parentRunId, rollbackTrigger, startedAt, headBefore, headAfterReset, failedIdentity, folder.Root);
                    return;
                }
            }

            // PHASE 6' — re-run the strict 6-check matrix against the reverted
            // backend. ADR-0031 reissue-2026-05-11: rollback must clear the
            // same bar as a forward run; healthz alone is not enough.
            SetPhase("rolling-back", "verifying after rollback", parentRunId, startedAt);
            var verification = await _verifier.RunAsync(parentRunId, preModes, folder.AppendRollbackVerification, ct);

            if (!verification.AllPassed)
            {
                _logger.LogWarning("rollback verification failed: {Steps}",
                    string.Join(",", verification.Failures.Select(f => f.Step)));
                var failedMatrix = new RollbackResult(parentRunId, "failed",
                    headBefore, headAfterReset, startedAt, DateTime.UtcNow,
                    "verification after rollback failed",
                    VerificationFailures: verification.Failures);
                folder.WriteRollbackResult(failedMatrix);
                AppendRollbackHistory(parentRunId, rollbackTrigger, startedAt, headBefore, headAfterReset, failedMatrix, folder.Root);
                return;
            }

            // PHASE 7' — resume runners using the pre-snapshot modes.
            SetPhase("rolling-back", "restoring runner modes", parentRunId, startedAt);
            await RestoreRunnerModesAsync(preModes, folder, "rollback-resume-output.txt", ct);

            var okResult = new RollbackResult(parentRunId, "ok",
                headBefore, headAfterReset, startedAt, DateTime.UtcNow,
                null, VerificationFailures: null);
            folder.WriteRollbackResult(okResult);
            AppendRollbackHistory(parentRunId, rollbackTrigger, startedAt, headBefore, headAfterReset, okResult, folder.Root);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "rollback crashed");
            var crashed = new RollbackResult(parentRunId, "failed",
                headBefore, _git.HeadShort(), startedAt, DateTime.UtcNow,
                ex.Message, VerificationFailures: null);
            folder.WriteRollbackResult(crashed);
            AppendRollbackHistory(parentRunId, rollbackTrigger, startedAt, headBefore, _git.HeadShort(), crashed, folder.Root);
        }
    }

    private void AppendRollbackHistory(string parentRunId, string trigger, DateTime startedAt,
        string headBefore, string headAfter, RollbackResult result, string runFolderRoot)
    {
        // ADR-0031 reissue-2026-05-11: emit a dedicated history row for the
        // rollback so dashboards + the integration suite can observe the
        // rollback outcome without parsing rollback-result.json. RunId
        // matches the parent so the rollback row stays linked to its
        // forward run; trigger distinguishes auto vs. manual.
        var entry = new UpdateHistoryEntry(
            RunId: parentRunId,
            StartedAt: startedAt,
            FinishedAt: result.FinishedAt,
            Status: result.Status,
            HeadBefore: headBefore,
            HeadAfter: headAfter,
            DurationSeconds: (int)(result.FinishedAt - startedAt).TotalSeconds,
            Error: result.Error,
            Trigger: trigger,
            VerificationFailures: result.VerificationFailures,
            RollbackStatus: result.Status,
            RunFolder: runFolderRoot);
        _store.AppendHistory(entry);
    }

    private async Task<(string? Sha, Dictionary<string, string> Modes)> ReadPreSnapshotAsync(string runFolderRoot, CancellationToken ct)
    {
        var preSnapPath = Path.Combine(runFolderRoot, "pre-snapshot.json");
        if (!File.Exists(preSnapPath)) return (null, new Dictionary<string, string>());
        try
        {
            var json = await File.ReadAllTextAsync(preSnapPath, ct);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? sha = root.TryGetProperty("head", out var h) ? h.GetString() : null;
            var modes = new Dictionary<string, string>();
            if (root.TryGetProperty("projectModes", out var pm) && pm.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var prop in pm.EnumerateObject())
                {
                    var v = prop.Value.ValueKind == System.Text.Json.JsonValueKind.String ? prop.Value.GetString() : null;
                    if (!string.IsNullOrEmpty(v)) modes[prop.Name] = v;
                }
            }
            return (sha, modes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "rollback: failed to read pre-snapshot at {Path}", preSnapPath);
            return (null, new Dictionary<string, string>());
        }
    }

    private (string Origin, int BehindBy) RefreshGitStatus()
    {
        var head = _git.HeadShort();
        if (!string.IsNullOrEmpty(head)) _store.SetHead(head);

        var (origin, behindBy) = _git.FetchAndCompare();
        if (!string.IsNullOrEmpty(origin))
        {
            var pending = behindBy > 0 ? _git.PendingCommits(50) : Array.Empty<CommitInfo>();
            _store.SetFetchResult(origin, behindBy, pending);
        }

        return (origin, behindBy);
    }

    private async Task RestoreRunnerModesAsync(
        IReadOnlyDictionary<string, string> modes,
        RunFolder folder,
        string outputName,
        CancellationToken ct)
    {
        var resumeOut = new StringBuilder();
        foreach (var (project, prev) in modes)
        {
            var ok = await _backend.SetModeAsync(project, prev, "update-resume", ct);
            resumeOut.AppendLine($"{project} -> {prev}: {(ok ? "ok" : "FAIL")}");
        }
        folder.WriteOutput(outputName, resumeOut.ToString());
    }

    // ─── snapshots ──────────────────────────────────────────────────────────

    private async Task<UpdateRunSnapshot> CaptureSnapshotAsync(string kind, string runId, string head, Dictionary<string, string> modes, CancellationToken ct)
    {
        var hz = await _backend.ProbeHealthzAsync(ct);
        var (runnerHttp, _) = await _backend.GetAsync("/api/runner/status", TimeSpan.FromSeconds(5), ct);
        var (jobsHttp, jobsBody) = await _backend.GetAsync("/api/tasks?limit=5", TimeSpan.FromSeconds(5), ct);
        var jobsCount = TryCountJobs(jobsBody);
        var (clientsHttp, clientsBody) = await _backend.GetAsync("/api/clients", TimeSpan.FromSeconds(5), ct);
        var clientsCount = TryCountClients(clientsBody);
        var (quotaHttp, _) = await _backend.GetAsync("/api/cli/quota", TimeSpan.FromSeconds(5), ct);

        return new UpdateRunSnapshot(
            Kind: kind,
            RunId: runId,
            CapturedAt: DateTime.UtcNow,
            Head: head,
            ProjectModes: modes,
            HealthzOk: hz.Ok,
            HealthzBody: hz.Body,
            RunnerStatusHttp: runnerHttp == 0 ? null : runnerHttp,
            JobsRecentCount: jobsCount,
            ClientsCount: clientsCount,
            CliQuotaReachable: quotaHttp == 200);
    }

    private static int? TryCountJobs(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                return doc.RootElement.GetArrayLength();
            if (doc.RootElement.TryGetProperty("jobs", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                return arr.GetArrayLength();
        }
        catch { }
        return null;
    }

    private static int? TryCountClients(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                return doc.RootElement.GetArrayLength();
            if (doc.RootElement.TryGetProperty("clients", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                return arr.GetArrayLength();
        }
        catch { }
        return null;
    }

    // ─── shell helpers ──────────────────────────────────────────────────────

    private async Task<(int Rc, string Output)> RunBashAsync(
        string firstArg,
        string secondArg,
        string workingDir,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _options.BashPath,
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(firstArg);
        if (!string.IsNullOrEmpty(secondArg)) psi.ArgumentList.Add(secondArg);
        // Inherited environment plus the run-scoped entries. start-stable.sh
        // and api.sh pass their environment straight through to `dotnet run`,
        // so anything set here reaches the backend process itself.
        if (environment is not null)
            foreach (var (name, value) in environment) psi.Environment[name] = value;

        try
        {
            using var p = Process.Start(psi)!;
            var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return (p.ExitCode, stdout + (string.IsNullOrWhiteSpace(stderr) ? "" : "\n--- stderr ---\n" + stderr));
        }
        catch (Exception ex)
        {
            return (-1, $"bash launch failed: {ex.Message}");
        }
    }

    private static async Task<(int Rc, string Output)> RunProcessAsync(
        string fileName, IReadOnlyList<string> args, string workingDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(psi)!;
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return (process.ExitCode, stdout + (string.IsNullOrWhiteSpace(stderr) ? "" : $"\n{stderr}"));
        }
        catch (Exception ex)
        {
            return (-1, $"{fileName} launch failed: {ex.Message}");
        }
    }

    private async Task<(int Rc, string Output)> FetchAndMergeMainAsync(CancellationToken ct)
    {
        const string main = "+refs/heads/main:refs/remotes/origin/main";
        var fetch = await ReleaseGitReader.FetchAsync(_options, main, ct);
        if (fetch.ExitCode != 0) return (fetch.ExitCode, fetch.Error);
        return await RunProcessAsync("git", new[] { "merge", "--ff-only", fetch.Ref }, _options.StableCheckoutDir, ct);
    }

    private async Task<(int Rc, string Output, IReadOnlyList<string> Errors, ProjectReleaseDefinition? Definition)> FetchAndValidateCandidateAsync(
        ReleaseManifest release, CancellationToken ct)
    {
        var tagRef = $"refs/tags/{release.Tag}";
        var refSpec = $"{tagRef}:{tagRef}";
        var output = new StringBuilder();
        var fetch = await ReleaseGitReader.FetchAsync(_options, refSpec, ct);
        output.AppendLine(fetch.Error);
        if (fetch.ExitCode != 0) return (fetch.ExitCode, output.ToString(), Array.Empty<string>(), null);

        var resolved = await RunProcessAsync("git", new[] { "rev-parse", $"{fetch.Ref}^{{commit}}" },
            _options.StableCheckoutDir, ct);
        output.AppendLine(resolved.Output);
        if (resolved.Rc != 0) return (resolved.Rc, output.ToString(), Array.Empty<string>(), null);
        if (!string.Equals(resolved.Output.Trim(), release.Commit, StringComparison.OrdinalIgnoreCase))
            return (0, output.ToString(), new[]
            {
                $"candidate tag {release.Tag} resolves to {resolved.Output.Trim()}, manifest declares {release.Commit}"
            }, null);

        var definitionPath = ProjectPreparationPaths.Definition;
        var definitionShow = await RunProcessAsync("git", new[] { "show", $"{release.Commit}:{definitionPath}" },
            _options.StableCheckoutDir, ct);
        if (definitionShow.Rc != 0)
        {
            output.AppendLine(definitionShow.Output);
            return (definitionShow.Rc, output.ToString(),
                new[] { $"candidate {definitionPath} could not be read from {release.Tag}" }, null);
        }
        var read = ProjectDefinitionReader.Parse(definitionShow.Output);
        if (!read.IsValid || read.Definition is null)
        {
            var issues = read.Issues.Select(issue =>
                $"candidate {definitionPath} {issue.Path}: {issue.Message}").ToArray();
            return (0, output.ToString(), issues, null);
        }
        if (read.Definition.Release is null)
            return (0, output.ToString(),
                new[] { $"candidate {definitionPath} does not declare a release contract" }, null);

        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var identity in read.Definition.Release.Identity.Where(identity => identity.UsesLockFile))
        {
            files.Add(identity.Source!);
            if (string.Equals(identity.Ecosystem, "npm", StringComparison.Ordinal))
                files.Add(SiblingPath(identity.Source!, "package.json"));
        }
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var show = await RunProcessAsync("git", new[] { "show", $"{release.Commit}:{file}" },
                _options.StableCheckoutDir, ct);
            if (show.Rc != 0)
            {
                output.AppendLine(show.Output);
                return (show.Rc, output.ToString(),
                    new[] { $"candidate {file} could not be read from {release.Tag}" }, null);
            }
            contents[file] = show.Output;
        }

        var errors = StableReleaseContract.ValidateCandidateDependencies(
            release, read.Definition, contents);
        foreach (var error in errors) output.AppendLine(error);
        return (0, output.ToString(), errors, read.Definition.Release);
    }

    private static string SiblingPath(string path, string fileName)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? fileName : $"{path[..slash]}/{fileName}";
    }

    private static ReleaseManifest? ReadReleaseManifest(string path)
    {
        if (!File.Exists(path)) return null;
        try { return StableReleaseContract.Read(File.ReadAllText(path)); }
        catch { return null; }
    }

    private async Task<(int Rc, string Output, bool Ran)> RestoreDependenciesAsync(
        ProjectReleaseDefinition? releaseDefinition,
        CancellationToken ct)
    {
        // The fallback exists only for explicitly configured legacy branch
        // updates. Immutable release updates always carry a validated project
        // definition from the candidate commit.
        var commands = releaseDefinition?.Restore
            ?? ["dotnet restore backend/OrchestratorApi.csproj --locked-mode", "npm --prefix frontend ci"];
        var script = "set -e\n" + string.Join('\n', commands);
        var (rc, output) = await RunBashAsync("-c", script, _options.StableCheckoutDir, ct);
        if (rc != 0) return (rc, output, true);

        if (commands.Any(command => command.Contains("npm", StringComparison.Ordinal)
                                    && command.Contains("frontend", StringComparison.Ordinal)))
        {
            var angularCache = Path.GetFullPath(Path.Combine(
                _options.StableCheckoutDir, "frontend", ".angular", "cache"));
            var expectedCache = Path.Combine(Path.GetFullPath(_options.StableCheckoutDir),
                "frontend", ".angular", "cache");
            if (!string.Equals(angularCache, expectedCache, StringComparison.OrdinalIgnoreCase))
                return (-1, output + "\nrefusing to remove unexpected Angular cache path", true);
            if (Directory.Exists(angularCache)) Directory.Delete(angularCache, recursive: true);
            output += "\nremoved frontend/.angular/cache after npm restore";
        }
        return (0, output, true);
    }

    private async Task<(int Rc, string Output)> RunRestartAsync(
        IReadOnlyDictionary<string, string>? identityHandoff, CancellationToken ct)
    {
        var (stopRc, stopOut) = await RunBashAsync(_options.StopScript, "", _options.DevspaceDir, ct);
        // Stop always succeeds in spirit; downstream start is what we care about.
        var (startRc, startOut) = await RunBashAsync("-c",
            $"DETACH=1 ./{_options.StartScript}",
            _options.DevspaceDir, ct, identityHandoff);
        return (startRc, $"--- stop (rc={stopRc}) ---\n{stopOut}\n--- start (rc={startRc}) ---\n{startOut}");
    }

    // ─── store transitions ──────────────────────────────────────────────────

    private void SetPhase(string phase, string message, string? runId, DateTime? startedAt, DateTime? finishedAt = null,
        DateTime? lastSuccessAt = null, DateTime? lastRunFinishedAt = null,
        string? lastRunHeadBefore = null, string? lastRunHeadAfter = null,
        IReadOnlyList<VerificationFailure>? verificationFailures = null)
    {
        _store.SetPhase(phase, message, runId, startedAt, finishedAt, lastSuccessAt,
            lastRunFinishedAt, lastRunHeadBefore, lastRunHeadAfter, verificationFailures,
            phaseLabel: PhaseLabels.For(phase, message),
            autoRollbackEnabled: _options.AutoRollback);
    }

    private void FinishDone(string runId, DateTime startedAt, string headBefore, string headAfter, string message, IReadOnlyList<VerificationFailure>? failures)
    {
        var now = DateTime.UtcNow;
        SetPhase("done", message, runId, startedAt,
            finishedAt: now,
            lastSuccessAt: now,
            lastRunFinishedAt: now,
            lastRunHeadBefore: headBefore,
            lastRunHeadAfter: headAfter,
            verificationFailures: failures);
    }

    /// <summary>Camel-cased, indented JSON for a run-folder artefact.</summary>
    private static string SerializeIndented<T>(T value) =>
        System.Text.Json.JsonSerializer.Serialize(value, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        });

    private void FinishFailed(string runId, DateTime startedAt, string headBefore, string headAfter, string trigger,
        string error, IReadOnlyList<VerificationFailure>? failures, RunFolder folder, UpdateRunSnapshot? preSnapshot,
        ReleaseManifest? intendedRelease = null, ReleaseManifest? observedRelease = null, string? releaseDirection = null)
    {
        var now = DateTime.UtcNow;
        FinishHistory(runId, startedAt, headBefore, headAfter, "failed", error, trigger, failures, null, folder.Root,
            intendedRelease?.Tag, observedRelease?.Tag, releaseDirection, intendedRelease?.Integrity,
            intendedRelease, observedRelease);

        // Always write a summary so the operator has a quick read.
        try
        {
            folder.WriteSummary(BuildSummaryMarkdown(runId, trigger, startedAt, headBefore, headAfter, preSnapshot, null, null, error));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "summary write failed for {RunId}", runId);
        }

        SetPhase("failed", error, runId, startedAt,
            finishedAt: now,
            lastRunFinishedAt: now,
            lastRunHeadBefore: headBefore,
            lastRunHeadAfter: headAfter,
            verificationFailures: failures);
    }

    /// <summary>
    /// AGT-2862 terminal transition for "backend up, frontend down". The
    /// backend already serves the candidate, so the checkout stays on the
    /// candidate commit: reverting it would desync HEAD from the live process
    /// and is exactly what the v0.6.0 rollout had to repair by hand. The
    /// manifest stays out of the checkout root as well, so the next preflight
    /// reads the state as <c>upgradeInVerification</c> and a re-triggered run
    /// simply re-verifies the same candidate.
    ///
    /// The operator owns the next move; this transition's job is to hand them
    /// the evidence, so the probe report goes into the phase message, the
    /// verification failure, and the run folder's summary.
    /// </summary>
    private void FinishDegraded(string runId, DateTime startedAt, string headBefore, string headAfter, string trigger,
        FrontendProbeResult frontendProbe, RunFolder folder, UpdateRunSnapshot? preSnapshot,
        ReleaseManifest? intendedRelease, ReleaseManifest? observedRelease, string? releaseDirection,
        int? backendStartupSeconds)
    {
        var runningIdentity = observedRelease?.Tag ?? headAfter;
        var error = $"backend is up and verified at {runningIdentity}; the frontend dev server did not answer on any "
            + $"loopback origin within {_options.FrontendWaitSeconds}s. The checkout was left on the candidate so the "
            + "running backend keeps its source; roll back or restart the frontend manually.";
        var failures = new[]
        {
            new VerificationFailure(
                "frontend-listening",
                string.Join("; ", frontendProbe.Attempts.Select(a => $"{a.Url}: {a.Detail}")),
                $"one of {string.Join(", ", frontendProbe.Attempts.Select(a => a.Url))} reachable"),
            new VerificationFailure(
                "frontend-listeners",
                string.Join("; ", frontendProbe.Listeners),
                $"a listener on port {frontendProbe.Port}"),
        };

        var now = DateTime.UtcNow;
        FinishHistory(runId, startedAt, headBefore, headAfter, "degraded", error, trigger, failures, null, folder.Root,
            intendedRelease?.Tag, observedRelease?.Tag, releaseDirection, intendedRelease?.Integrity,
            intendedRelease, observedRelease, backendStartupSeconds, frontendProbe.Seconds);

        try
        {
            folder.WriteSummary(BuildSummaryMarkdown(runId, trigger, startedAt, headBefore, headAfter,
                preSnapshot, null, null, error, backendStartupSeconds, frontendProbe.Seconds, frontendProbe,
                status: "degraded"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "summary write failed for {RunId}", runId);
        }

        _logger.LogWarning(
            "update_run_degraded run={RunId} head={Head} running={Running} listeners={Listeners}",
            runId, headAfter, runningIdentity, string.Join("; ", frontendProbe.Listeners));

        SetPhase("degraded", error, runId, startedAt,
            finishedAt: now,
            lastRunFinishedAt: now,
            lastRunHeadBefore: headBefore,
            lastRunHeadAfter: headAfter,
            verificationFailures: failures);
    }

    private void FinishHistory(string runId, DateTime startedAt, string headBefore, string headAfter, string status,
        string? error, string trigger, IReadOnlyList<VerificationFailure>? failures, string? rollbackStatus, string? runFolder,
        string? intendedTag = null, string? observedTag = null, string? releaseDirection = null, string? manifestIntegrity = null,
        ReleaseManifest? intendedRelease = null, ReleaseManifest? observedRelease = null,
        int? backendStartupSeconds = null, int? frontendStartupSeconds = null)
    {
        var finishedAt = DateTime.UtcNow;
        var entry = new UpdateHistoryEntry(
            RunId: runId,
            StartedAt: startedAt,
            FinishedAt: finishedAt,
            Status: status,
            HeadBefore: headBefore,
            HeadAfter: headAfter,
            DurationSeconds: (int)(finishedAt - startedAt).TotalSeconds,
            Error: error,
            Trigger: trigger,
            VerificationFailures: failures,
            RollbackStatus: rollbackStatus,
            RunFolder: runFolder,
            IntendedTag: intendedTag,
            ObservedTag: observedTag,
            ReleaseDirection: releaseDirection,
            ManifestIntegrity: manifestIntegrity,
            IntendedRelease: intendedRelease,
            ObservedRelease: observedRelease,
            BackendStartupSeconds: backendStartupSeconds,
            FrontendStartupSeconds: frontendStartupSeconds);
        _store.AppendHistory(entry);
    }

    // ─── restart-time side effects ──────────────────────────────────────────

    private Task<(int Rc, string Output)> StopStackAsync(CancellationToken ct)
        => RunBashAsync(_options.StopScript, "", _options.DevspaceDir, ct);

    private Task<(int Rc, string Output)> StartStackAsync(
        IReadOnlyDictionary<string, string>? identityHandoff, CancellationToken ct)
        => RunBashAsync("-c", $"DETACH=1 ./{_options.StartScript}", _options.DevspaceDir, ct, identityHandoff);

    /// <summary>
    /// Build-manifest handoff for a backend this run is about to start.
    /// <c>BuildIdentity.Load</c> prefers <c>ATP_BUILD_MANIFEST</c> over the
    /// manifest next to the assembly, which the build copies from the
    /// checkout root. Without the handoff a restarted backend can only ever
    /// report the *previous* release, because the mutation boundary keeps the
    /// candidate manifest out of the checkout root until verification has
    /// passed, so every upgrade failed its own runtime-identity check.
    /// Returns null when the run has no manifest to hand over (legacy branch
    /// updates), leaving the backend on its default lookup.
    /// </summary>
    private static IReadOnlyDictionary<string, string>? IdentityHandoffFor(string? runFolderRoot, string manifestFileName)
    {
        if (string.IsNullOrEmpty(runFolderRoot)) return null;
        var manifestPath = Path.Combine(runFolderRoot, manifestFileName);
        if (!File.Exists(manifestPath)) return null;
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BuildManifestEnvironmentVariable] = manifestPath,
        };
    }

    /// <summary>
    /// Records the handoff at the top of the captured start output so a run
    /// folder shows which manifest the restarted backend was told to report.
    /// </summary>
    private static string DescribeHandoff(IReadOnlyDictionary<string, string>? identityHandoff) =>
        identityHandoff is not null && identityHandoff.TryGetValue(BuildManifestEnvironmentVariable, out var path)
            ? $"--- identity handoff ---\n{BuildManifestEnvironmentVariable}={path}\n"
            : "--- identity handoff ---\n(none; backend uses the manifest beside its assembly)\n";

    /// <summary>
    /// Reverts the checkout to <paramref name="sha"/> when it is not already
    /// there. Used for failures between the candidate checkout (phase 3) and
    /// the manifest commit (end of phase 5): the checkout move is allowed to
    /// happen speculatively to build/restart from the candidate, but any
    /// failure before the mutation boundary must leave the checkout, and the
    /// installed manifest (never touched at this point), exactly as they
    /// were before the run. Callers run this before publishing the terminal
    /// phase, so the status snapshot that first reports "failed" already
    /// carries the reverted head.
    /// </summary>
    /// <returns>
    /// The head the checkout is left on, so the caller can record it as the
    /// run's outcome instead of the candidate it passed through.
    /// </returns>
    private async Task<string> RollbackCheckoutToAsync(string sha, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sha)) return _git.HeadShort();
        var current = _git.HeadShort();
        if (string.Equals(current, sha, StringComparison.OrdinalIgnoreCase)) return current;
        await RunProcessAsync("git", new[] { "checkout", "--detach", "--force", sha }, _options.StableCheckoutDir, ct);
        var reverted = _git.HeadShort();
        _store.SetHead(reverted);
        return reverted;
    }

    /// <summary>
    /// Confirms nothing still holds files open under frontend/node_modules
    /// before the locked npm ci runs. A leftover frontend dev server (and
    /// its esbuild children) holding files open there causes npm ci to fail
    /// with EPERM trying to unlink them; renaming the directory and back is
    /// a cheap way to surface the same sharing violation before npm ci does,
    /// so the run can fail fast and name the holder instead.
    /// </summary>
    private async Task<(bool Locked, string? Holder)> CheckNodeModulesUnlockedAsync(CancellationToken ct)
    {
        var nodeModules = Path.Combine(_options.StableCheckoutDir, "frontend", "node_modules");
        if (!Directory.Exists(nodeModules)) return (false, null);

        var probe = nodeModules + ".lock-probe";
        try
        {
            if (Directory.Exists(probe)) Directory.Delete(probe, recursive: true);
            Directory.Move(nodeModules, probe);
            Directory.Move(probe, nodeModules);
            return (false, null);
        }
        catch (IOException)
        {
            return (true, await FindNodeModulesHolderAsync(ct) ?? "an unknown process (rename of frontend/node_modules failed with a sharing violation)");
        }
        catch (UnauthorizedAccessException)
        {
            return (true, await FindNodeModulesHolderAsync(ct) ?? "an unknown process (rename of frontend/node_modules failed with access denied)");
        }
    }

    /// <summary>
    /// Best-effort scan for a still-running process launched from inside the
    /// Stable checkout (the frontend dev server or one of its esbuild/vite
    /// children). Not a complete "who has this handle open" answer — .NET has
    /// no cross-platform API for that — but it is enough to report a PID and
    /// command line to the operator instead of a bare failure.
    /// </summary>
    private Task<string?> FindNodeModulesHolderAsync(CancellationToken ct)
    {
        var checkoutRoot = Path.GetFullPath(_options.StableCheckoutDir);
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var path = proc.MainModule?.FileName;
                if (string.IsNullOrEmpty(path)) continue;
                if (Path.GetFullPath(path).StartsWith(checkoutRoot, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult<string?>($"pid={proc.Id} command={path}");
            }
            catch { /* processes we cannot inspect (cross-user, already exited) are not candidates */ }
            finally { proc.Dispose(); }
        }
        return Task.FromResult<string?>(null);
    }

    /// <summary>
    /// Polls the frontend dev server's loopback port after backend restart.
    /// A run must not report success with the backend up and the frontend
    /// still down (or vice versa).
    ///
    /// Every loopback spelling of the configured origin is tried before the
    /// frontend is called down: <c>ng serve</c> binds one address family, and
    /// which one it binds depends on the host's name resolution, so a probe
    /// pinned to a single spelling reports a running frontend as missing
    /// (AGT-2862). The verdict, the attempts, and the port's listener list
    /// are logged so the run folder can be read without re-running anything.
    /// </summary>
    private async Task<FrontendProbeResult> ProbeFrontendAsync(CancellationToken ct)
    {
        var result = await FrontendProbe.WaitForAsync(
            _options.FrontendUrl, TimeSpan.FromSeconds(_options.FrontendWaitSeconds), ct);

        if (result.Up)
        {
            _logger.LogInformation(
                "update_frontend_probe up=true reached={Reached} seconds={Seconds} tried={Tried}",
                result.ReachedUrl, result.Seconds, string.Join(", ", result.Attempts.Select(a => a.Url)));
        }
        else
        {
            _logger.LogWarning(
                "update_frontend_probe up=false seconds={Seconds} attempts={Attempts} listeners={Listeners}",
                result.Seconds,
                string.Join("; ", result.Attempts.Select(a => $"{a.Url}: {a.Detail}")),
                string.Join("; ", result.Listeners));
        }
        return result;
    }

    // ─── summary writer ─────────────────────────────────────────────────────

    private static string BuildSummaryMarkdown(string runId, string trigger, DateTime startedAt,
        string headBefore, string headAfter, UpdateRunSnapshot? pre, UpdateRunSnapshot? post,
        VerificationOutcome? verification, string? failureMessage,
        int? backendStartupSeconds = null, int? frontendStartupSeconds = null,
        FrontendProbeResult? frontendProbe = null, string? status = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Update run {runId}");
        sb.AppendLine();
        sb.AppendLine($"- Trigger: `{trigger}`");
        sb.AppendLine($"- Started: {startedAt:O}");
        sb.AppendLine($"- HEAD before: `{headBefore}`");
        sb.AppendLine($"- HEAD after: `{headAfter}`");
        sb.AppendLine($"- Status: **{status ?? (failureMessage == null ? "ok" : "failed")}**");
        if (failureMessage != null) sb.AppendLine($"- Error: {failureMessage}");
        if (backendStartupSeconds is not null) sb.AppendLine($"- Backend startup: {backendStartupSeconds}s");
        if (frontendStartupSeconds is not null) sb.AppendLine($"- Frontend startup: {frontendStartupSeconds}s");
        sb.AppendLine();

        if (frontendProbe is not null)
        {
            sb.AppendLine("## Frontend probe");
            sb.AppendLine();
            sb.AppendLine("```");
            sb.Append(FrontendProbe.Render(frontendProbe));
            sb.AppendLine("```");
            sb.AppendLine();
        }

        if (verification != null && verification.Checks.Count > 0)
        {
            sb.AppendLine("## Verification");
            sb.AppendLine();
            sb.AppendLine("| Step | Ok | Observed | Duration |");
            sb.AppendLine("|------|----|----------|----------|");
            foreach (var c in verification.Checks)
                sb.AppendLine($"| {c.Step} | {(c.Ok ? "✓" : "✗")} | {c.Observed} | {c.DurationMs} ms |");
            sb.AppendLine();
        }

        if (pre != null)
        {
            sb.AppendLine("## Pre-snapshot");
            sb.AppendLine($"- Healthz: {(pre.HealthzOk ? "ok" : "fail")}");
            sb.AppendLine($"- Project modes: {string.Join(", ", pre.ProjectModes.Select(kv => $"{kv.Key}={kv.Value}"))}");
            sb.AppendLine();
        }
        if (post != null)
        {
            sb.AppendLine("## Post-snapshot");
            sb.AppendLine($"- Healthz: {(post.HealthzOk ? "ok" : "fail")}");
            sb.AppendLine($"- Project modes: {string.Join(", ", post.ProjectModes.Select(kv => $"{kv.Key}={kv.Value}"))}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string NewRunId() => Guid.NewGuid().ToString("N").Substring(0, 8);
}

internal static class PhaseLabels
{
    public static string? For(string phase, string? message)
    {
        return phase switch
        {
            "preparing"               => "Preparing snapshot",
            "pausing-runners"         => "Pausing runners",
            "pulling"                 => "Pulling and rebuilding",
            "building"                => "Building",
            "restarting"              => "Restarting backend",
            "verifying-after-restart" => "Verifying restart",
            "resuming"                => "Resuming runners",
            "rolling-back"            => "Rolling back",
            "done"                    => "Update verified",
            "degraded"                => "Backend up, frontend down",
            "failed"                  => "Update failed",
            "idle"                    => null,
            _                         => phase,
        };
    }
}
