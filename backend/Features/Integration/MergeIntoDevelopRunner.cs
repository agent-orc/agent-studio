using System.Text.Json;
using ProjectDefinitionIssueText = AgentStudio.TaskServer.Contracts.ProjectDefinitionIssueText;
using ProjectPreparationPaths = AgentStudio.TaskServer.Contracts.ProjectPreparationPaths;

namespace AgentStudio.Integration;

/// <summary>
/// Runs the common "Merge into Develop" post-step
/// (<see cref="PipelineCatalogue.MergeIntoDevelopStepId"/>). Green fenced Remote
/// deliveries invoke it immediately before Human Review. Human acceptance invokes
/// it again when immediate integration failed or a legacy delivery is still
/// pending. The catalogue remains <see cref="PipelineStep.Deferred"/> because the
/// ordinary local post-bracket does not execute this step by itself.
///
/// <para>
/// It performs the real, scoped git merge from the resolved delivery ref into
/// the configured integration branch via
/// <see cref="GitService.MergeBranchIntoIntegration"/>, in the Studio-owned
/// integration worktree rather than in the registered project checkout
/// (<see cref="IntegrationWorktreeProvider"/>, AGT-2832), and records the outcome
/// into the job's <c>pipeline-execution.json</c> so the deferred step flips from
/// pending to passed / failed / skipped in place. A conflict confined to
/// declared card-report paths keeps the integration version. Other unresolved
/// conflicts are recorded as <see cref="PipelineStepStatus.Failed"/> with the
/// conflicted files in the verdict summary; the merge is aborted and the working
/// tree is left clean. Only a successful result lets the
/// acceptance worker move the task to Completed. Immediate Remote failures remain
/// visible in Human Review and do not claim integration.
/// </para>
/// </summary>
public sealed partial class MergeIntoDevelopRunner
{
    private readonly GitService _git;
    private readonly PipelineExecutionLog _pipelineLog;
    private readonly ILogger<MergeIntoDevelopRunner> _logger;
    private readonly IntegrationPushQueue? _pushQueue;
    private readonly ProjectSettingsService? _projectSettings;
    private readonly PreMainTestGate? _preMainTestGate;
    private readonly PreDevelopBuildGate? _preDevelopBuildGate;
    private readonly AttemptAuthorityService? _attemptAuthority;
    private readonly TaskMutationService? _taskMutations;
    private readonly TaskScannerService? _taskScanner;
    private readonly TaskStateMachine? _taskStates;
    private readonly FailureInterventionService? _failureInterventions;
    private readonly AgentStudio.Git.GitStateIndexService? _gitStateIndex;
    private readonly AgentStudio.Tasks.AcceptanceRailHostedService? _acceptanceRail;
    private readonly IntegrationWorktreeProvider _integrationWorktrees;
    private readonly IConfiguration? _configuration;
    private readonly AgentStudio.Tasks.TimelineLog? _timeline;
    private readonly RefMutationLeaseService? _refMutationLeases;
    private readonly InterruptedIntegrationGateRecoveryService? _interruptedGateRecovery;
    private readonly StartupRepairAdmission? _startupRepairs;
    private readonly BatchIntegrationReservationService? _batchReservations;
    private readonly BatchGateStore? _batchGates;
    private readonly PipelineHealthService? _pipelineHealth;
    private readonly IIntegrationLaneStallAlarm? _laneStallAlarm;
    private readonly PostMergeModeService? _postMergeMode;
    private readonly AgentStudio.GitHubApp.GitHubAppHostCredentialReadiness? _hostCredentials;
    private readonly ProjectRegistry? _projectRegistry;

    /// <summary>How long one merge waits for the host's first App tokens before it fetches anyway.</summary>
    internal TimeSpan HostCredentialWaitLimit { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Interval of the wait's log line and readiness check.</summary>
    internal TimeSpan HostCredentialRetryInterval { get; set; } = TimeSpan.FromSeconds(30);
    internal Func<string, string, string, IReadOnlyList<string>?> ReadPublicationPaths { get; set; }
    internal Action? AfterGateReceiptForTesting { get; set; }
    internal Action? AfterHandoffPushForTesting { get; set; }
    /// <summary>AGT-4749: runs after a failed handoff publication is recorded, before rollback and release.</summary>
    internal Action? AfterHandoffPublicationFailureForTesting { get; set; }
    internal Action? AfterGateRollbackForTesting { get; set; }
    private readonly TimeProvider _gateTime;
    private readonly TimeSpan? _preMainTimeout;
    private readonly TimeSpan? _preDevelopTimeout;
    private readonly Func<int, TimeSpan> _environmentalBackoff;

    /// <summary>
    /// AGT-2843: the pre-develop/pre-main gate used to fall back to a
    /// hard-coded 30-minute budget whenever nobody passed an explicit
    /// <c>preDevelopTimeout</c>/<c>preMainTimeout</c>, so neither the operator's
    /// configured override nor <see cref="GateRunBudgetPolicy"/> ever reached it.
    /// A single shared key covers both immediate-integration gates, distinct
    /// from the post-step review gate's own
    /// <c>PostSteps:post-build-test-gate:TimeoutSeconds</c>.
    /// </summary>
    internal const string GateTimeoutConfigKey = "PostSteps:build-test-gate:TimeoutSeconds";
    internal const string GateInfrastructureTimeoutConfigKey = "PostSteps:build-test-gate:InfrastructureTimeoutSeconds";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _mergeGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _pushGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _mergeHolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Error prefix of an integration refused by a successor review generation.</summary>
    public const string SupersededReviewGenerationError = "superseded-review-generation";
    private int _mergeGateUsers;
    private readonly AsyncLocal<long?> _mergeLockWaitMs = new();
    // AGT-5392: fallback quarantines active when this delivery passed its hold check.
    private readonly AsyncLocal<IReadOnlyList<string>?> _fallbackQuarantineUnproven = new();
    private readonly AsyncLocal<RejectedPushReplayGateHolder?> _rejectedPushReplayGate = new();
    private sealed record RejectedPushReplayGate(
        string? DeliverySha, string BaseSha, BuildTestGateResult Gate);
    private sealed class RejectedPushReplayGateHolder
    {
        public RejectedPushReplayGate? Approval { get; set; }
    }
    private readonly AsyncLocal<bool> _holdsBatchReservation = new();
    // AGT-5487: the queued delivery this flow integrates; null for every merge outside the integration queue.
    private readonly AsyncLocal<RemoteDeliveryIntegrationRequest?> _queuedDelivery = new();
    private readonly DeliveryLaneRule? _laneRule;
    private readonly SteeringDeliveryScope? _steeringScope;
    private string? _integrationGateHolder;

    public MergeIntoDevelopRunner(
        GitService git,
        PipelineExecutionLog pipelineLog,
        ILogger<MergeIntoDevelopRunner> logger,
        IntegrationPushQueue? pushQueue = null,
        ProjectSettingsService? projectSettings = null,
        PreMainTestGate? preMainTestGate = null,
        TimeSpan? preMainTimeout = null,
        Func<int, TimeSpan>? environmentalBackoff = null,
        PreDevelopBuildGate? preDevelopBuildGate = null,
        TimeSpan? preDevelopTimeout = null,
        AttemptAuthorityService? attemptAuthority = null,
        TaskMutationService? taskMutations = null,
        TaskScannerService? taskScanner = null,
        FailureInterventionService? failureInterventions = null,
        AgentStudio.Git.GitStateIndexService? gitStateIndex = null,
        AgentStudio.Tasks.AcceptanceRailHostedService? acceptanceRail = null,
        IntegrationWorktreeProvider? integrationWorktrees = null,
        IConfiguration? configuration = null,
        AgentStudio.Tasks.TimelineLog? timeline = null,
        RefMutationLeaseService? refMutationLeases = null,
        BatchIntegrationReservationService? batchReservations = null,
        BatchGateStore? batchGates = null,
        PipelineHealthService? pipelineHealth = null,
        TimeProvider? timeProvider = null,
        IIntegrationLaneStallAlarm? laneStallAlarm = null,
        PostMergeModeService? postMergeMode = null,
        AgentStudio.GitHubApp.GitHubAppHostCredentialReadiness? hostCredentials = null,
        ProjectRegistry? projectRegistry = null,
        InterruptedIntegrationGateRecoveryService? interruptedGateRecovery = null,
        StartupRepairAdmission? startupRepairs = null,
        GateSlotUsageTracker? gateSlots = null,
        PullGateStore? pullGates = null,
        GateCapacitySettings? gateCapacity = null,
        SteeringDeliveryScope? steeringScope = null,
        TaskStateMachine? taskStates = null)
    {
        _steeringScope = steeringScope;
        _startupRepairs = startupRepairs;
        _stackedGateSlots = gateSlots;
        _stackedPullGates = pullGates;
        _stackedGateCapacity = gateCapacity;
        _hostCredentials = hostCredentials;
        _projectRegistry = projectRegistry;
        _gateTime = timeProvider ?? TimeProvider.System;
        _git = git;
        ReadPublicationPaths = git.ChangedPathsAgainstMergeBase;
        _pipelineLog = pipelineLog;
        _logger = logger;
        _pushQueue = pushQueue;
        _projectSettings = projectSettings;
        _preMainTestGate = preMainTestGate;
        _preDevelopBuildGate = preDevelopBuildGate;
        _attemptAuthority = attemptAuthority;
        _taskMutations = taskMutations;
        _taskScanner = taskScanner;
        _taskStates = taskStates;
        _laneRule = taskScanner is null || timeline is null ? null
            : new DeliveryLaneRule(taskScanner, timeline, taskStates);
        _failureInterventions = failureInterventions;
        _gitStateIndex = gitStateIndex;
        _acceptanceRail = acceptanceRail;
        // Deliveries are integrated in a Studio-owned worktree, never in the
        // registered project checkout (AGT-2832). The default keeps every entry
        // point - including tests and the compatibility worker - on that path.
        _integrationWorktrees = integrationWorktrees ?? new IntegrationWorktreeProvider(git);
        _configuration = configuration;
        _timeline = timeline;
        _refMutationLeases = refMutationLeases;
        _interruptedGateRecovery = interruptedGateRecovery;
        _batchReservations = batchReservations;
        _batchGates = batchGates;
        _pipelineHealth = pipelineHealth;
        _laneStallAlarm = laneStallAlarm ?? pipelineHealth;
        _postMergeMode = postMergeMode;
        // No hard-coded fallback here (AGT-2843): an unset explicit timeout is
        // resolved per call, per project, by ResolveGateTimeout.
        _preMainTimeout = preMainTimeout is { } configured && configured > TimeSpan.Zero
            ? configured
            : null;
        _preDevelopTimeout = preDevelopTimeout is { } configuredDevelop && configuredDevelop > TimeSpan.Zero
            ? configuredDevelop
            : null;
        // Default to the AGT-1944 environmental backoff (30s, 120s, cap 5min); a
        // test injects a zero backoff so it does not sleep between retries.
        _environmentalBackoff = environmentalBackoff ?? PostProcessingOutcomeTaxonomy.RetryBackoff;
    }

    /// <summary>
    /// Directly after a start the host's own Git may not have its App tokens
    /// yet, and a private repository then refuses the integration fetch. Wait
    /// for them, saying so on every retry. After the bound the merge fetches
    /// anyway: a refused credential is a transient fault that the bounded
    /// gate-environment ladder retries instead of parking the card.
    /// </summary>
    internal async Task WaitForHostGitCredentialsAsync(string project, string jobId, CancellationToken ct)
    {
        if (_hostCredentials is not { Pending: true } readiness) return;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < HostCredentialWaitLimit)
        {
            _logger.LogWarning(
                "integration-waits-for-host-git-credentials project={Project} job={JobId} waitedSeconds={Waited:0} retryInSeconds={Retry:0} reason={Reason}",
                project, jobId, waited.Elapsed.TotalSeconds, HostCredentialRetryInterval.TotalSeconds,
                readiness.LastFailure ?? "the GitHub App tokens for this host's own Git are not written yet");
            if (await readiness.WaitAsync(HostCredentialRetryInterval, ct).ConfigureAwait(false))
            {
                _logger.LogInformation(
                    "integration-host-git-credentials-ready project={Project} job={JobId} waitedSeconds={Waited:0}",
                    project, jobId, waited.Elapsed.TotalSeconds);
                return;
            }
        }
        _logger.LogWarning(
            "integration-proceeds-without-host-git-credentials project={Project} job={JobId} waitedSeconds={Waited:0} reason={Reason}",
            project, jobId, waited.Elapsed.TotalSeconds, readiness.LastFailure ?? "not written yet");
    }

    /// <summary>
    /// Triggers the merge of the task branch into <paramref name="integrationBranch"/>
    /// and records the post-step outcome. Returns the underlying
    /// <see cref="MergeIntoIntegrationResult"/> for callers / tests; the lane
    /// transition does not depend on it. Never throws.
    /// </summary>
    public MergeIntoIntegrationResult Run(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string integrationBranch,
        string integrationStrategy = IntegrationStrategies.DirectMerge,
        string pipelineType = PipelineTypes.Task)
        => RunAsync(
            project,
            jobId,
            jobFolderPath,
            watchPath,
            integrationBranch,
            CancellationToken.None,
            integrationStrategy,
            pipelineType).GetAwaiter().GetResult();

    /// <summary>
    /// Async merge entry point used by immediate Remote integration and by the
    /// compatibility worker/backstop for durable legacy transactions. A configured
    /// <c>main</c> target is a release mutation, so it is fail-closed behind the
    /// mandatory full-suite gate and advances only to the exact tested SHA.
    /// </summary>
    public Task<MergeIntoIntegrationResult> RunAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string integrationBranch,
        CancellationToken ct,
        string integrationStrategy = IntegrationStrategies.DirectMerge,
        string pipelineType = PipelineTypes.Task,
        Func<Action, bool>? publicationFence = null,
        string? reviewedResultSha = null,
        RemoteDeliveryIntegrationRequest? handoffDelivery = null)
        => RunWithCandidateAsync(project, jobId, jobFolderPath, watchPath, integrationBranch,
            ct, integrationStrategy, pipelineType, publicationFence, reviewedResultSha, null, handoffDelivery);

    internal async Task<MergeIntoIntegrationResult> RunWithCandidateAsync(
        string project, string jobId, string jobFolderPath, string? watchPath, string integrationBranch,
        CancellationToken ct, string integrationStrategy, string pipelineType, Func<Action, bool>? publicationFence,
        string? reviewedResultSha, StackedIntegrationCandidate? candidate,
        RemoteDeliveryIntegrationRequest? handoffDelivery = null, IntegrationLookAhead? lookAhead = null,
        DeliveryRefResolution? managedDelivery = null)
    {
        var conflictSubject = ReviewSubjectStore.Read(jobFolderPath);
        using var conflictCapture = IntegrationConflictCapture.Begin(project,
            conflictSubject?.TaskKey ?? jobId, integrationBranch, conflictSubject?.ResultSha ?? "",
            conflictSubject?.BaseSha, reviewTimeProvider: () =>
            {
                var conflictJob = _taskScanner?.FindJob(jobId, watchPath);
                var reviewed = conflictJob is null ? null : AgentStudio.Review.ReviewProjectionReader.Read(
                    conflictJob, _timeline?.ReadAll(jobFolderPath) ?? [], null).Attempts
                    .Where(attempt => attempt.SubjectSha == conflictSubject?.ResultSha
                        && string.Equals(attempt.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(attempt => attempt.ReceivedAt).FirstOrDefault()?.ReceivedAt;
                return reviewed is { } at ? new DateTimeOffset(at.ToUniversalTime()) : null;
            });
        // Count both the active operation and serialized waiters. The external
        // stable watchdog uses this drain signal to avoid cutting the process
        // between merge and gate/rollback. The accepted lane and pipeline facts
        // still recover queued work that has not entered this boundary.
        Interlocked.Increment(ref _mergeGateUsers);
        _queuedDelivery.Value = handoffDelivery;
        try
        {
            await WaitForHostGitCredentialsAsync(project, jobId, ct).ConfigureAwait(false);
            var reservationRepo = _git.ResolveRepoRootForWatchPath(watchPath)
                ?? (string.IsNullOrWhiteSpace(watchPath) ? null : watchPath);
            await WaitForStartupAdmissionAsync(StartupAdmission.Integration, project, jobId, jobFolderPath,
                reservationRepo, integrationBranch, ct).ConfigureAwait(false);
            // GP-D8 B: a Steering card merges only a delivery inside its live grant.
            if (_steeringScope is not null && !string.IsNullOrWhiteSpace(reservationRepo)
                && _steeringScope.RefuseIntegration(jobId, jobFolderPath, watchPath, reservationRepo, integrationBranch,
                    reviewedResultSha ?? ReviewSubjectStore.Read(jobFolderPath)?.ResultSha) is { } steeringRefusal)
                return steeringRefusal;
            // Deliberately NOT the caller's token. Merge + gate + rollback form
            // one consistency boundary after acceptance is already durable.
            var mergeWait = System.Diagnostics.Stopwatch.StartNew();
            var key = BranchLockKey(project, integrationBranch);
            var gate = _mergeGates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            _mergeHolders.TryGetValue(key, out var holdingProject);
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            _mergeLockWaitMs.Value = mergeWait.ElapsedMilliseconds;
            _mergeHolders[key] = project;
            IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "merge-lock-acquired",
                mergeLockWaitMs: mergeWait.ElapsedMilliseconds, holdingProject: holdingProject);
            try
            {
                using var batchReservation = _batchReservations is null
                    || string.IsNullOrWhiteSpace(reservationRepo)
                    || IsDocumentationDelivery(reservationRepo, integrationBranch,
                        ReviewSubjectStore.Read(jobFolderPath))
                    ? null
                    : await _batchReservations.AcquireAsync(project, ReservationKind(jobFolderPath),
                        jobId, ct).ConfigureAwait(false);
                _holdsBatchReservation.Value = batchReservation is not null;
                _rejectedPushReplayGate.Value = new RejectedPushReplayGateHolder();
                // A rejected publication is restored to origin before this
                // method returns. Reconstruct once on that new base while the
                // project reservation still excludes a batch publication.
                for (var replay = 0; ; replay++)
                {
                    if (replay > 0) IntegrationLaneEvents.Append(jobFolderPath, project, jobId,
                        "integration-cycle", reason: "origin advanced and rejected the prior push; reconstructing on the new base");
                    var outcome = await RunSerializedAsync(
                        project, jobId, jobFolderPath, watchPath,
                        integrationBranch, integrationStrategy, pipelineType, publicationFence,
                        reviewedResultSha, ct, replay, candidate, handoffDelivery, lookAhead, managedDelivery).ConfigureAwait(false);
                    if (replay > 0 || outcome.FailureCode != AcceptedIntegrationFailureCodes.IntegrationPushBlocked
                        || outcome.Error?.Contains("replay on origin", StringComparison.Ordinal) != true)
                        return outcome;
                }
            }
            finally
            {
                _rejectedPushReplayGate.Value = null;
                _mergeLockWaitMs.Value = null;
                _mergeHolders.TryRemove(key, out _);
                gate.Release();
            }
        }
        finally
        {
            _holdsBatchReservation.Value = false;
            Interlocked.Decrement(ref _mergeGateUsers);
        }
    }

    /// <summary>
    /// True while a delivery integration is inside, or waiting to enter, the
    /// serialized merge + build-gate + rollback consistency boundary.
    /// </summary>
    public bool IsMergeGateBusy => Volatile.Read(ref _mergeGateUsers) > 0;

    /// <summary>
    /// AGT-3882: a merge after a per-task batch fallback gate, or any other
    /// per-task integration. Both wait while a batch flight reserves the project.
    /// </summary>
    private static string ReservationKind(string jobFolderPath)
    {
        try
        {
            return BatchGateOwnershipStore.Read(jobFolderPath)?.FallbackTestedSha is not null
                ? IntegrationReservationKinds.PerTaskFallbackIntegration
                : IntegrationReservationKinds.PerTaskIntegration;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: an unreadable batch marker names a per-task integration");
            return IntegrationReservationKinds.PerTaskIntegration;
        }
    }

    private static string BranchLockKey(string project, string branch)
        => project + "\0" + TaskIntegrationBranch.Name(branch);

    private bool IsDocumentationDelivery(string repo, string branch,
        ReviewSubjectRecord? subject)
    {
        if (subject is null) return false;
        try
        {
            return DocsOnlyDeliveryPolicy.IsDocsOnly(_git.ChangedPathsAgainstMergeBase(
                repo, branch, subject.ImmutableResultRef ?? subject.ResultSha));
        }
        catch (Exception) { return false; }
    }

    private async Task<MergeIntoIntegrationResult> RunSerializedAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string integrationBranch,
        string integrationStrategy,
        string pipelineType,
        Func<Action, bool>? publicationFence,
        string? reviewedResultSha,
        CancellationToken ct,
        int replay,
        StackedIntegrationCandidate? candidate,
        RemoteDeliveryIntegrationRequest? handoffDelivery, IntegrationLookAhead? lookAhead,
        DeliveryRefResolution? managedDelivery)
    {
        var cancellationSubject = CaptureCancellationSubject(jobId, watchPath, jobFolderPath, reviewedResultSha);
        var cancellationAttempt = _pipelineLog.Read(jobFolderPath)?.Attempt;
        var startedAt = DateTime.UtcNow;
        var strategy = IntegrationStrategies.Normalize(integrationStrategy);
        try
        {
            var developerRoot = _git.ResolveRepoRootForWatchPath(watchPath)
                ?? (string.IsNullOrWhiteSpace(watchPath) ? null : watchPath);
            if (string.IsNullOrWhiteSpace(developerRoot))
            {
                return await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, UnresolvedDelivery, integrationBranch, strategy,
                    MergeIntoIntegrationResult.Failed(
                        AcceptedIntegrationFailureCodes.RepositoryRootUnavailable,
                        "Could not resolve repository root for the project."),
                    null, null, startedAt, ct).ConfigureAwait(false);
            }

            var reviewSubject = ReviewSubjectStore.Read(jobFolderPath);

            var branch = _git.ResolveIntegrationBranch(developerRoot, integrationBranch);
            var priorJournal = IntegrationGateJournal.Read(jobFolderPath);
            var handoffOwner = priorJournal is { Handoff.RecoveredGate: not null, Owner: { } priorOwner }
                && priorJournal.RepoRoot == developerRoot && priorJournal.IntegrationBranch == branch
                && handoffDelivery is not null
                && priorJournal.Handoff.Delivery.ReviewAttemptId == handoffDelivery.ReviewAttemptId
                && priorJournal.Handoff.Delivery.ReviewedResultSha == handoffDelivery.ReviewedResultSha
                && priorJournal.Handoff.Delivery.PipelineType == pipelineType
                && priorJournal.Handoff.Delivery.IntegrationStrategy == integrationStrategy
                ? priorOwner : null;

            // Batch, merge and publication all use the same cross-process ref boundary.
            using var refMutationLease = _refMutationLeases is null
                ? null
                : await _refMutationLeases.AcquireAsync(
                    project, developerRoot, branch, ct, handoffOwner).ConfigureAwait(false);

            var checkoutDamage = _git.RepairCheckoutIntegrity(developerRoot, ct,
                damage => _laneStallAlarm?.CheckoutIntegrityObserved(project, watchPath, damage, DateTime.UtcNow));
            _laneStallAlarm?.CheckoutIntegrityObserved(project, watchPath, checkoutDamage, DateTime.UtcNow);
            if (checkoutDamage is not null)
            {
                return await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, UnresolvedDelivery, branch, strategy,
                    MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.ServerCheckoutDamaged, checkoutDamage),
                    null, null, startedAt, ct).ConfigureAwait(false);
            }

            if (_interruptedGateRecovery is not null && refMutationLease is not null)
                _interruptedGateRecovery.ReconcileBeforeMerge(
                    developerRoot, branch, refMutationLease, ct, handoffOwner);
            var resumed = handoffOwner is not null && IntegrationGateJournal.Read(jobFolderPath) is { } current
                && current.Owner == handoffOwner ? current : null;
            if (resumed is { Handoff: { } replayed, Owner: { } replayOwner })
            {
                // AGT-4749: count the replay before anything can end it, so recovery
                // settles a handoff whose replays never reach a conclusion.
                IntegrationGateJournal.RecordHandoff(jobFolderPath, replayOwner,
                    replayed with { Replays = replayed.Replays + 1 });
                resumed = IntegrationGateJournal.Read(jobFolderPath);
                IntegrationHandoffDecisions.Log(_logger, resumed!, resumed!.Handoff!, "replay", "verdict-recovered",
                    $"replay {resumed.Handoff!.Replays} of {IntegrationHandoffDecisions.MaxReplays}");
            }

            if (reviewSubject is not null
                && _attemptAuthority is not null
                && !ReviewSubjectStore.TryValidateCurrentAttempt(
                    jobFolderPath,
                    reviewSubject,
                    _attemptAuthority,
                    out var subjectError))
            {
                // A task-key lookup failure is storage, not staleness, and keeps
                // its own retryable code.
                var staleCode = AcceptedIntegrationFailurePolicy.InferErrorCode(subjectError)
                    == AcceptedIntegrationFailureCodes.ReviewSubjectTaskKeyUnavailable
                        ? AcceptedIntegrationFailureCodes.ReviewSubjectTaskKeyUnavailable
                        : AcceptedIntegrationFailureCodes.StaleAttempt;
                return await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, UnresolvedDelivery, integrationBranch, strategy,
                    MergeIntoIntegrationResult.Failed(staleCode, subjectError),
                    null, null, startedAt, ct).ConfigureAwait(false);
            }
            var delivery = managedDelivery ?? DeliveryRefResolver.Resolve(jobId, jobFolderPath);
            // AGT-3091: a review-driven integration merges exactly what the
            // review passed. The subject check above runs only while a subject
            // exists and compares it with the current RunAttempt, not with the
            // review; without a subject Resolve falls back to the card's last
            // attributed commit. Either way any other SHA, or none, is refused
            // before a single ref moves.
            if (reviewedResultSha is not null
                && !string.Equals(delivery.ExpectedResultSha, reviewedResultSha, StringComparison.OrdinalIgnoreCase))
            {
                return await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, delivery.Ref, integrationBranch, strategy,
                    MergeIntoIntegrationResult.Failed(
                        AcceptedIntegrationFailureCodes.StaleAttempt,
                        $"The reviewed delivery {reviewedResultSha} no longer matches the task's current delivery "
                        + $"{delivery.ExpectedResultSha ?? "(none)"} from {delivery.Source}; nothing was merged."),
                    null, null, startedAt, ct,
                    // Like a cleanly rolled-back supersession this is routine:
                    // the card is being reworked, nobody needs an intervention.
                    raiseIntervention: false).ConfigureAwait(false);
            }
            // The caller supplies current project/repository truth. A review
            // subject stores only the branch observed when the run was prepared
            // and must not retarget acceptance after project settings or
            // origin/HEAD change.
            var conflictCard = _taskScanner?.FindJob(jobId, watchPath);
            var conflictOwnership = _taskScanner is null ? null : new IntegrationConflictOwnership(_taskScanner);
            var sharedConflict = conflictCard is null ? null : conflictOwnership!.ForDelivery(conflictCard, branch);
            LinkedIntegrationConflict? FindRepairConflict(string repo)
                => sharedConflict is null && conflictCard is not null
                    ? conflictOwnership!.ForRepairResult(conflictCard, branch, _git, repo, delivery.ExpectedResultSha)
                    : null;
            var repairConflict = FindRepairConflict(developerRoot);
            var repairReceipt = repairConflict?.Publication ?? repairConflict?.Candidate;
            var replayConflict = sharedConflict ?? (repairReceipt is not null
                && PublicationContainsRepairResult(developerRoot, delivery.ExpectedResultSha!, repairReceipt.Sha)
                    ? repairConflict : null);
            if (resumed is null && replayConflict?.EvidenceOwner is not null
                && ReconcileConflictPublication(conflictOwnership!, conflictCard!, replayConflict,
                    developerRoot, publicationFence, ct, isRepairResult: sharedConflict is null)
                    is { } conflictReplay)
            {
                return await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, delivery.Ref, branch, strategy,
                    conflictReplay, null, null, startedAt, ct).ConfigureAwait(false);
            }

            if (resumed is null && strategy != IntegrationStrategies.PullRequest
                && PrepareReviewedAttribution(project, jobId, jobFolderPath, watchPath, developerRoot, branch,
                    delivery, reviewSubject, reviewedResultSha, publicationFence, ct) is { } attribution)
            {
                var concluded = await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, delivery.Ref, branch, strategy,
                    attribution, null, null, startedAt, ct, raiseIntervention: false,
                    recordStep: attribution.FailureCode != AcceptedIntegrationFailureCodes.StaleAttempt)
                    .ConfigureAwait(false);
                if (concluded.Outcome.IsSuccessfulIntegration())
                    RecordPushStep(jobFolderPath, project, jobId,
                        new GitPushResult(true, concluded.ContainmentSha!, "already-remote", null),
                        startedAt, environmentalRetries: 0);
                return concluded;
            }
            // Capture publication before any gate runs. The merge outcome can be
            // a fresh local merge even when origin already carries an equivalent
            // delivery, so that outcome cannot establish when it was published.
            var publishedAtStart = _git.CheckPublishedDelivery(developerRoot, branch,
                delivery.ExpectedResultSha ?? "", ct);

            // From here on every git mutation runs in the integration worktree.
            // The developer checkout is only ever read: the uncommitted changes
            // of the person working there are none of integration's business
            // and must never refuse a delivery (AGT-2832).
            var workspace = _integrationWorktrees.Resolve(developerRoot, branch, ct);
            if (!workspace.Success)
            {
                return await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, delivery.Ref, branch, strategy,
                    MergeIntoIntegrationResult.Failed(
                        workspace.CheckoutMissing
                            ? AcceptedIntegrationFailureCodes.ServerCheckoutMissing
                            : AcceptedIntegrationFailureCodes.WorktreeUnavailable,
                        workspace.Error ?? "The integration worktree is unavailable."),
                    null, null, startedAt, ct).ConfigureAwait(false);
            }
            var repoRoot = workspace.Path!;
            // Publishing a conflict resolution needs a real gate pass (ConflictGateApproval).
            // Read after the merge, when the immutable delivery is present locally.
            bool SettlesConflict() => (sharedConflict ?? FindRepairConflict(repoRoot)) is not null;

            var taskBranch = delivery.Ref;
            var isPullRequest = string.Equals(
                strategy,
                IntegrationStrategies.PullRequest,
                StringComparison.Ordinal);
            BuildTestGateResult? preMainResult = null;
            BuildTestGateResult? preDevelopResult = null;
            string? pushBranch = null;
            string? approvedPushSha = null;
            var mechanicalAttributionHandled = false;
            MergeIntoIntegrationResult result;
            ImmediateIntegrationLineageDecision? lineage = null;
            IntegrationBranchSyncResult synchronized;
            var laneLineage = LaneDeliveryLineage(project, watchPath);
            // Repository identity is read where it is stable: the integration
            // worktree runs on a detached HEAD and cannot answer "what is this
            // repository's default line".
            if (resumed is not null)
            {
                // Recovery already fetched and matched the lane and origin under this lease.
                synchronized = new IntegrationBranchSyncResult(IntegrationBranchSyncOutcome.UpToDate);
            }
            else if (!isPullRequest && IsReleaseBranch(branch) && HasDevelopLine(developerRoot))
            {
                synchronized = _git.SynchronizeIntegrationBranch(repoRoot, "develop", ct, laneLineage);
                if (synchronized.Success)
                    synchronized = _git.SynchronizeIntegrationBranch(repoRoot, branch, ct, laneLineage);

                if (synchronized.Success)
                {
                    lineage = ImmediateIntegrationLineagePolicy.Decide(
                        branch,
                        developAvailable: true,
                        mainIsAncestorOfDevelop: _git.IsAncestor(
                            repoRoot,
                            _git.IntegrationLineRef(repoRoot, branch),
                            _git.IntegrationLineRef(repoRoot, "develop")));
                }
            }
            else
            {
                synchronized = _git.SynchronizeIntegrationBranch(repoRoot, branch, ct, laneLineage);
                lineage = ImmediateIntegrationLineagePolicy.Decide(
                    branch,
                    developAvailable: false,
                    mainIsAncestorOfDevelop: false);
            }

            // A failed initial fetch is unknown, not proof that delivery was missing.
            // Branch sync supplies another chance to establish the pre-gate baseline.
            if (synchronized.Success && publishedAtStart == PublishedDeliveryContainment.Unavailable)
                publishedAtStart = _git.CheckPublishedDelivery(developerRoot, branch,
                    delivery.ExpectedResultSha ?? "", ct);

            // The synchronized local tips a refused publication restores. Every
            // local mutation below stays unpublished until the fence admits it.
            var fenceAnchors = new Dictionary<string, string>(StringComparer.Ordinal);
            if (synchronized.Success)
            {
                foreach (var anchored in lineage?.Mode == ImmediateIntegrationLineageMode.DevelopThenMain
                             ? new[] { branch, "develop" }
                             : new[] { branch })
                {
                    if (_git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, anchored)) is { } tip)
                        fenceAnchors[anchored] = resumed?.PreMergeTip ?? tip;
                }
            }

            var startHandoff = handoffDelivery is { ReviewAttemptId: not null, ReviewedResultSha: not null }
                && refMutationLease is not null && _interruptedGateRecovery is not null
                && PublishWithinGate(project, pipelineType, repoRoot, branch)
                ? handoffDelivery : null;

            ReportLaneSync(project, watchPath, branch, jobId, synchronized);
            if (!synchronized.Success)
            {
                result = MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.ForBranchSync(synchronized),
                    synchronized.Error);
            }
            else if (!isPullRequest && QuarantineHoldReason(project, jobId, watchPath, repoRoot,
                         lineage?.Mode == ImmediateIntegrationLineageMode.DevelopThenMain ? "develop" : branch,
                         delivery.ExpectedResultSha ?? delivery.Ref) is { } holdReason)
            {
                result = MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.BlockedFailingArea, error: holdReason);
            }
            else if (lineage?.Mode == ImmediateIntegrationLineageMode.Blocked)
            {
                result = MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.LineageBlocked,
                    lineage.Reason);
            }
            else if (isPullRequest)
            {
                result = MergeIntoIntegrationResult.Of(
                    MergeIntoIntegrationOutcome.PushedForReview,
                    error: $"Delivery '{taskBranch}' remains outside {branch} because the project uses the pull-request integration strategy.");
            }
            else if (lineage?.Mode == ImmediateIntegrationLineageMode.DevelopThenMain)
            {
                var advance = await MergeIntoDevelopThenMainAsync(
                    project,
                    jobId,
                    jobFolderPath,
                    watchPath,
                    developerRoot,
                    repoRoot,
                    delivery,
                    branch,
                    ct).ConfigureAwait(false);
                result = advance.Merge;
                preMainResult = advance.PreMainGate;
                preDevelopResult = advance.PreDevelopGate;
                pushBranch = advance.PushBranch;
                approvedPushSha = advance.ApprovedPushSha;
                mechanicalAttributionHandled = advance.MechanicalAttributionHandled;
            }
            else if (IsReleaseBranch(branch))
            {
                (result, preMainResult) = await MergeIntoMainAsync(
                    project,
                    jobId,
                    jobFolderPath,
                    developerRoot,
                    repoRoot,
                    delivery,
                    branch,
                    ct).ConfigureAwait(false);
            }
            else if (resumed is { Handoff: { } original, GatedSha: { } resumedSha })
            {
                var gate = original.RecoveredGate
                    ?? throw new IOException("The recovered integration gate receipt is unavailable.");
                if (resumed.BackendGuardTree is { } guardTree)
                    gate = IntegrationBackendGuardCheck.RequireEvidence(gate, resumedSha, guardTree)
                        with { IntegrationGateOwner = resumed.Owner };
                if (RejectsPreDevelopCandidate(original.Merge, resumedSha, gate))
                    IntegrationGateJournal.RequireRollbackOwned(jobFolderPath, resumed.Owner);
                if (IntegrationGateReceipts.ReadExact(jobFolderPath, resumed.Step, resumedSha) is null)
                    IntegrationGateReceipts.Record(jobFolderPath, resumed.Step, gate, _timeline,
                        fallbackQuarantineUnproven: _fallbackQuarantineUnproven.Value);
                (result, preDevelopResult) = FinishPreDevelopGate(
                    project, jobId, jobFolderPath, repoRoot, branch, resumed.Owner!, resumedSha,
                    resumed.PreMergeTip!, original.Merge, gate, BuildProfileFor(project));
            }
            else if (candidate is not null)
            {
                (result, preDevelopResult) = ApplyStackedCandidate(
                    project, jobId, jobFolderPath, developerRoot, repoRoot, branch, candidate,
                    delivery, publishedAtStart, pipelineType, ct);
                if (result.FailureCode == StackedCandidateInvalidated) return result;
                candidate.VerdictApplied = preDevelopResult is not null;
            }
            else if (delivery.IsRemote)
            {
                (result, preDevelopResult) = await MergeIntoIntegrationGatedAsync(
                    project,
                    jobId,
                    jobFolderPath,
                    watchPath,
                    developerRoot,
                    repoRoot,
                    branch,
                    () => _git.MergeRemoteDeliveryIntoIntegration(
                        repoRoot,
                        delivery.Ref,
                        delivery.ExpectedResultSha ?? string.Empty,
                        branch,
                        ct, MergeSubjectFor(jobId, watchPath)), startHandoff, refMutationLease, lookAhead, handoffDelivery,
                    settlesConflict: SettlesConflict).ConfigureAwait(false);
            }
            else
            {
                (result, preDevelopResult) = await MergeIntoIntegrationGatedAsync(
                    project,
                    jobId,
                    jobFolderPath,
                    watchPath,
                    developerRoot,
                    repoRoot,
                    branch,
                    () => _git.MergeBranchIntoIntegration(repoRoot, taskBranch, branch, ct,
                        MergeSubjectFor(jobId, watchPath)), settlesConflict: SettlesConflict).ConfigureAwait(false);
            }

            if (synchronized.Success)
            {
                var reportTarget = lineage?.Mode == ImmediateIntegrationLineageMode.DevelopThenMain
                    ? "develop" : branch;
                if (fenceAnchors.TryGetValue(reportTarget, out var reportBaseSha))
                    PreserveDeliveryReports(repoRoot, jobFolderPath, reportBaseSha,
                        delivery.ExpectedResultSha ?? delivery.Ref);
            }

            if (result.Outcome == MergeIntoIntegrationOutcome.NoTaskBranch
                && TryResolveDirectDelivery(
                    jobFolderPath,
                    developerRoot,
                    _git.IntegrationLineRef(developerRoot, branch),
                    out var directEvidence))
            {
                result = MergeIntoIntegrationResult.Of(
                    MergeIntoIntegrationOutcome.AlreadyOnIntegrationBranch,
                    mergedSha: _git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, branch)) ?? directEvidence[^1]) with
                {
                    EvidenceShas = directEvidence,
                };
            }

            // AGT-3002: containment says the delivery is on the branch, not that
            // anything verified the branch with it. A contained delivery
            // completes only on gate evidence for the exact tree it would claim.
            // AGT-3103: when the published branch already carries it, the
            // integration is a no-op: no gate, no push, and the integration
            // reservation is released as soon as this call returns.
            // Containment observed here is this attempt's own premise, not a
            // later integration that would make its gate result stale.
            ContainedDeliveryVerification? verification = null;
            var noOpIntegration = false;
            if (result.Outcome.IsAlreadyContained())
            {
                verification = await VerifyContainedDeliveryAsync(
                    project,
                    jobId,
                    jobFolderPath,
                    watchPath,
                    repoRoot,
                    pushBranch ?? branch,
                    pipelineType,
                    delivery,
                    result,
                    SettlesConflict).ConfigureAwait(false);
                result = verification.Result;
                if (verification.Gate is not null)
                {
                    if (verification.ReleaseGate) preMainResult = verification.Gate;
                    else preDevelopResult = verification.Gate;
                }
                noOpIntegration = verification.NoOp && result.Outcome.IsSuccessfulIntegration();
                if (!result.Outcome.IsSuccessfulIntegration() || noOpIntegration)
                {
                    pushBranch = null;
                    approvedPushSha = null;
                }
            }
            else if (candidate is null && result.Outcome.IsFreshMerge()
                && !PublishWithinGate(project, pipelineType, repoRoot, branch))
            {
                var target = pushBranch ?? branch;
                var candidateSha = approvedPushSha ?? result.MergedSha;
                var before = fenceAnchors.GetValueOrDefault(target) ?? result.PreviousIntegrationSha;
                if (candidateSha is not null && (before is null
                    || ReadPublicationPaths(repoRoot, before, candidateSha)?.Contains(
                        ProjectPreparationPaths.Definition, StringComparer.Ordinal) != false))
                {
                    if (before is not null) fenceAnchors.TryAdd(target, before);
                    var refusal = await CheckLocalMergeDefinitionAsync(repoRoot, target, before, candidateSha)
                        .ConfigureAwait(false);
                    if (refusal is { } blocked)
                    {
                        result = handoffDelivery is { ReviewAttemptId: not null, ReviewedResultSha: not null }
                            && MonolithTransitionAdapter.PublicationAwaitsCatalog(blocked.Status)
                            ? WaitForRuntimeCatalog(repoRoot, fenceAnchors, handoffDelivery, blocked.Status, blocked.Detail)
                            : RefuseCompatibilityPublication(repoRoot, fenceAnchors, blocked.Status, blocked.Detail);
                        pushBranch = null;
                        approvedPushSha = null;
                    }
                }
                if (result.Outcome.IsFreshMerge())
                    RecordFreshMergeVerification(jobFolderPath, repoRoot, target, result, preMainResult ?? preDevelopResult);
            }

            if (!mechanicalAttributionHandled
                && result.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase
                && result.RebasedCommits.Count > 0
                && _taskMutations is not null
                && await PersistMechanicalRebaseAttributionAsync(
                    jobId, jobFolderPath, result.RebasedCommits, reviewSubject).ConfigureAwait(false)
                    is { Write.Persisted: false } refused)
            {
                var rollback = string.IsNullOrWhiteSpace(result.PreviousIntegrationSha)
                    ? null
                    : _git.ResetIntegrationBranch(repoRoot, branch, result.PreviousIntegrationSha);
                result = MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.RebaseAttributionFailed,
                    RebaseAttributionFailure(refused.Write, refused.Attempts,
                        $"{branch} was rolled back and nothing was pushed", rollback));
            }
            if (pushBranch is null && result.Outcome.IsSuccessfulIntegration() && !noOpIntegration)
            {
                // Pin the object the push may publish: the merge result this card's
                // gate released, or, for AlreadyMerged, the exact SHA recovered
                // from the gate receipt. A project without an applicable gate uses
                // the branch tip as it stands at release time. Reading it here and
                // not in the worker closes the gate window: by the time the queued
                // push runs, the tip may carry a merge no gate approved.
                approvedPushSha = !string.IsNullOrWhiteSpace(result.MergedSha)
                    ? result.MergedSha
                    : _git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, branch));
                pushBranch = branch;
            }
            var candidateParent = resumed is null && candidate is not null && result.Outcome.IsFreshMerge()
                ? candidate.Parent : null;
            var custodyFolder = CaptureCancellationSubject(jobId, watchPath, jobFolderPath, null).Folder;
            var custody = IntegrationGateJournal.Read(custodyFolder);
            if (custody?.Handoff is { } held
                && (refMutationLease is null || custody.Owner is null
                    || !RefMutationLeaseService.OwnsHandoff(refMutationLease, custody.Owner, held.RefFence)))
                throw new IOException("Integration publication lost its ref handoff grant.");
            var originalOrigin = custody?.Handoff?.OriginSha;
            var reviewedPublication = handoffDelivery is { ReviewAttemptId: not null, ReviewedResultSha: not null };
            bool PublishInline(string target) => managedDelivery is not null
                || candidateParent is not null || originalOrigin is not null
                || PublishWithinGate(project, pipelineType, repoRoot, target,
                    includeRelease: reviewedPublication);
            var pushDecidedByFence = false;
            GitPushResult? inlinePush = null;
            var supersededCleanly = false;
            var conclusionFolderPath = jobFolderPath;
            var cancelledGate = preMainResult?.FailureKind == BuildTestGateFailureKind.Cancellation
                ? preMainResult : preDevelopResult?.FailureKind == BuildTestGateFailureKind.Cancellation
                    ? preDevelopResult : null;
            var shutdownCancellation = false;
            var supersededCancellation = false;
            if (cancelledGate is not null)
            {
                var live = CaptureCancellationSubject(jobId, watchPath, jobFolderPath, null);
                var reason = AgentStudio.Runner.MonolithTransitionAdapter.GateCancellation(cancellationSubject.Sha, live.Sha,
                    cancellationSubject.Lane, live.Lane, live.ContinuePending,
                    ct.IsCancellationRequested, cancelledGate.CancellationReason);
                cancelledGate = GateCancellationResultProjector.Apply(cancelledGate, reason);
                supersededCancellation = reason == GateCancellationReasons.Superseded;
                conclusionFolderPath = live.Folder;
                IntegrationGateReceipts.Record(live.Folder,
                    preMainResult?.FailureKind == BuildTestGateFailureKind.Cancellation
                        ? "pre-main-test-gate" : IntegrationGateJournal.PreDevelopBuildGateStep,
                    cancelledGate, _timeline);
                if (preMainResult?.FailureKind == BuildTestGateFailureKind.Cancellation) preMainResult = cancelledGate;
                else preDevelopResult = cancelledGate;
                _timeline?.Append(live.Folder, new TimelineEvent
                {
                    Ts = _gateTime.GetUtcNow().UtcDateTime, Kind = "gate-cancelled",
                    Actor = TimelineActors.System, Summary = cancelledGate.Reason,
                    Details = new Dictionary<string, string> { ["reason"] = reason },
                });
                // The gate already refused publication. Restore all captured
                // anchors before treating a cancelled merge as routine recovery.
                var rolledBack = RollBackSupersededPublication(repoRoot, fenceAnchors, out var clean);
                pushBranch = null;
                if (!clean) result = rolledBack;
                else if (reason == GateCancellationReasons.Superseded)
                {
                    supersededCleanly = true;
                    result = rolledBack with { FailureCode = AcceptedIntegrationFailureCodes.StaleAttempt };
                }
                else if (reason == GateCancellationReasons.Shutdown)
                {
                    shutdownCancellation = true;
                    result = MergeIntoIntegrationResult.Failed(
                        AcceptedIntegrationFailureCodes.GateInterrupted, cancelledGate.Reason);
                }
            }
            var returnedGate = preMainResult ?? preDevelopResult;
            CancellationSubject? staleGateSubject = null;
            bool HasSupersededGateResult(bool useFetchedTrackingRef = false)
            {
                if (returnedGate is null || supersededCancellation) return false;
                var live = CaptureCancellationSubject(jobId, watchPath, jobFolderPath, null);
                var checkPublished = publishedAtStart == PublishedDeliveryContainment.Missing
                    && cancellationSubject.Lane is not (TaskStates.Completed or TaskStates.Archive);
                var published = PublishedDeliveryContainment.Unavailable;
                if (checkPublished)
                {
                    var expectedSha = delivery.ExpectedResultSha ?? "";
                    if (useFetchedTrackingRef)
                    {
                        var publishedTip = _git.GetBranchTip(repoRoot, $"refs/remotes/origin/{branch}");
                        if (publishedTip is not null && ReviewSubjectStore.IsValidResultSha(expectedSha))
                            published = _git.IsDeliveryPublished(repoRoot, expectedSha, publishedTip)
                                ? PublishedDeliveryContainment.Contained
                                : PublishedDeliveryContainment.Missing;
                    }
                    else
                    {
                        published = _git.CheckPublishedDelivery(developerRoot, branch, expectedSha);
                    }
                }
                if (live.Lane is TaskStates.Completed or TaskStates.Archive
                    && (cancellationSubject.Lane is not (TaskStates.Completed or TaskStates.Archive)
                        || returnedGate.Verdict == BuildTestGateVerdict.Fail)
                    || checkPublished && published == PublishedDeliveryContainment.Contained)
                {
                    staleGateSubject = live;
                    return true;
                }
                return false;
            }

            var conflictApprovalRefused = false;
            string? conflictApprovalError = null;
            bool SaveConflictApproval(string publicationBranch, string? publicationSha)
            {
                try
                {
                    // The lane may have fetched the immutable delivery since the first read.
                    var conflict = sharedConflict ?? FindRepairConflict(repoRoot);
                    if (conflict?.Owner is null || conflict.Target != publicationBranch
                        || sharedConflict is null && conflict.Publication is not null)
                        return true;
                    if (sharedConflict is not null && !conflictOwnership!.IsResolution(conflictCard!, sharedConflict))
                        return false;
                    if (sharedConflict is null && (!ReviewSubjectStore.IsValidResultSha(publicationSha)
                        || !PublicationContainsRepairResult(repoRoot, delivery.ExpectedResultSha!, publicationSha!)))
                        return true;
                    var gate = IsReleaseBranch(publicationBranch) ? preMainResult : preDevelopResult;
                    if (!ReviewSubjectStore.IsValidResultSha(publicationSha)
                        || ConflictGateApproval(jobFolderPath, repoRoot, publicationBranch,
                            publicationSha!, gate, conflict) is not { } approval)
                    {
                        if (sharedConflict is null) return true;
                        conflictApprovalError = "The conflict resolution has no matching gate approval for publication.";
                        return false;
                    }
                    return conflictOwnership!.Approve(conflictCard!, conflict, approval);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    _logger.LogWarning(ex, "Conflict publication approval could not be saved for {JobId}", jobId);
                    conflictApprovalError = "The verified conflict candidate could not be saved before publication.";
                    return false;
                }
            }

            // AGT-5487: a card that left its lane while the gate ran is not
            // published, whatever the verdict was. The fence asks once more
            // directly before the push.
            var publishes = pushBranch is not null || result.Outcome.IsFreshMerge();
            var leftLane = publishes && LeftDeliveryLane(handoffDelivery);
            // Recheck inside the publication fence as well: acceptance can win
            // after the gate returns but before the fence enqueues its push.
            var staleGateResult = !leftLane && HasSupersededGateResult();
            if (!leftLane && !staleGateResult && publicationFence is not null
                && (pushBranch is not null || result.Outcome.IsSuccessfulIntegration()))
            {
                var admittedPushBranch = pushBranch;
                var admittedPushSha = approvedPushSha;
                if (!publicationFence(() =>
                    {
                        if (publishes && LeftDeliveryLane(handoffDelivery))
                        {
                            leftLane = true;
                            return;
                        }
                        if (HasSupersededGateResult(useFetchedTrackingRef: true))
                        {
                            staleGateResult = true;
                            return;
                        }
                        if (admittedPushBranch is not null)
                        {
                            if (!SaveConflictApproval(admittedPushBranch, admittedPushSha))
                            {
                                conflictApprovalRefused = true;
                                return;
                            }
                            // The start is recorded under the lane mutex, so a
                            // move either stops this push or is told about it.
                            if (handoffDelivery is not null
                                && _laneRule?.TryStartPublication(handoffDelivery, admittedPushSha) == false)
                            {
                                leftLane = true;
                                return;
                            }
                            if (PublishInline(admittedPushBranch))
                                inlinePush = PushIntegrationBranchSerializedAsync(
                                    project, jobId, jobFolderPath, watchPath,
                                    admittedPushBranch, admittedPushSha, ct,
                                    expectedOrigin: originalOrigin, candidateParent: candidateParent,
                                    reviewedCatalogWait: reviewedPublication).GetAwaiter().GetResult();
                            else
                                MaybeEnqueueIntegrationPush(
                                    project, jobId, jobFolderPath, watchPath,
                                    admittedPushBranch, admittedPushSha, pipelineType);
                        }
                    }))
                {
                    result = RollBackSupersededPublication(repoRoot, fenceAnchors, out supersededCleanly);
                    preMainResult = null;
                    preDevelopResult = null;
                }
                pushDecidedByFence = true;
            }
            if (leftLane)
            {
                var rollback = RollBackSupersededPublication(repoRoot, fenceAnchors, out var clean,
                    preservePublishedCommits: true, refusal: CardLeftLaneRefusal);
                if (clean)
                    SettleGateHandoff(custodyFolder, custody, refMutationLease, AcceptedIntegrationFailureCodes.CardLeftLane);
                return await ConcludeAsync(
                    project, jobId, conclusionFolderPath, watchPath, taskBranch, branch, strategy,
                    rollback with
                    {
                        FailureCode = clean ? AcceptedIntegrationFailureCodes.CardLeftLane
                            : AcceptedIntegrationFailureCodes.IntegrationError,
                    },
                    null, null, startedAt, ct).ConfigureAwait(false);
            }
            if (staleGateResult)
            {
                var live = staleGateSubject!;
                // A stale verdict never authorizes an unpublished merge. Report
                // rollback failure as a repairable integration error instead of
                // claiming routine supersession while the local ref is dirty.
                var rollback = RollBackSupersededPublication(repoRoot, fenceAnchors,
                    out var clean, preservePublishedCommits: true);
                _timeline?.Append(live.Folder, new TimelineEvent
                {
                    Ts = _gateTime.GetUtcNow().UtcDateTime,
                    Kind = "gate-result-superseded", Actor = TimelineActors.System,
                    Summary = "Merge gate result belongs to a completed or integrated delivery.",
                    Details = new Dictionary<string, string>
                    {
                        ["expectedSha"] = delivery.ExpectedResultSha ?? "",
                        ["gateId"] = returnedGate!.GateId,
                        ["verdict"] = returnedGate.Verdict.ToString(),
                    },
                });
                if (clean)
                {
                    SettleGateHandoff(custodyFolder, custody, refMutationLease, "gate-result-superseded");
                    return MergeIntoIntegrationResult.Failed(
                        AcceptedIntegrationFailureCodes.StaleAttempt,
                        "The gate result was superseded by completion or published integration.");
                }
                _timeline?.Append(live.Folder, new TimelineEvent
                {
                    Ts = _gateTime.GetUtcNow().UtcDateTime,
                    Kind = "integration-rollback-failed", Actor = TimelineActors.System,
                    Summary = rollback!.Error ?? "Unpublished merge rollback failed; manual repair is required.",
                });
                return await ConcludeAsync(
                    project, jobId, live.Folder, watchPath, taskBranch, branch, strategy,
                    rollback! with { FailureCode = AcceptedIntegrationFailureCodes.IntegrationError },
                    null, null, startedAt, ct, recordStep: false).ConfigureAwait(false);
            }
            if (!pushDecidedByFence && pushBranch is not null)
            {
                if (!SaveConflictApproval(pushBranch, approvedPushSha))
                    conflictApprovalRefused = true;
                else if (PublishInline(pushBranch))
                {
                    inlinePush = await PushIntegrationBranchSerializedAsync(
                        project, jobId, jobFolderPath, watchPath, pushBranch,
                        approvedPushSha, ct, expectedOrigin: originalOrigin, candidateParent: candidateParent,
                        reviewedCatalogWait: reviewedPublication).ConfigureAwait(false);
                    pushDecidedByFence = true;
                }
            }
            if (conflictApprovalRefused)
            {
                var rollback = RollBackSupersededPublication(repoRoot, fenceAnchors, out var clean,
                    preservePublishedCommits: custody?.Handoff is not null);
                if (clean)
                    SettleGateHandoff(custodyFolder, custody, refMutationLease, "conflict-publication-refused");
                return await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, taskBranch, branch, strategy,
                    clean ? MergeIntoIntegrationResult.Failed(conflictApprovalError is null
                            ? AcceptedIntegrationFailureCodes.StaleAttempt : AcceptedIntegrationFailureCodes.IntegrationError,
                        conflictApprovalError ?? "The conflict publication was refused by the current ownership fence.") : rollback!,
                    null, null, startedAt, ct).ConfigureAwait(false);
            }
            if (inlinePush is not null)
            {
                if (inlinePush.Success && inlinePush.Status is ("pushed" or "already-remote"))
                {
                    if (result.Outcome.IsFreshMerge())
                    {
                        RecordFreshMergeVerification(jobFolderPath, repoRoot, pushBranch!,
                            result, preMainResult ?? preDevelopResult);
                        RecordPublishedGate(project, jobId, jobFolderPath, watchPath,
                            repoRoot, pushBranch!, inlinePush.Sha);
                    }
                    else if (verification is { NoOp: false }
                             && verification.Decision.State == IntegrationVerificationStates.Verified)
                        RecordVerification(jobFolderPath, repoRoot, verification.Branch,
                            result.MergedSha, verification.Decision, verification.Gate,
                            result.EvidenceShas);
                    IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "published",
                        outcome: inlinePush.Status, receipt: inlinePush.Sha);
                }
                else if (candidateParent is not null
                    && inlinePush.Status == "candidate-base-moved")
                {
                    return InvalidateStackedCandidate();
                }
                else if (inlinePush.Status == AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible)
                {
                    result = RefuseCompatibilityPublication(repoRoot, fenceAnchors, inlinePush.Status, inlinePush.Error);
                    approvedPushSha = null;
                }
                else
                {
                    var repair = candidateParent is null && inlinePush.Status == "remote-rejected"
                        ? _git.RestartRejectedIntegrationLane(repoRoot, pushBranch!, approvedPushSha!, ct)
                        : null;
                    if (managedDelivery is not null && repair is not { Success: true })
                    {
                        // The outbox retries the delivery. Keep a candidate that
                        // origin accepted even if the local push result was lost.
                        var rollback = RollBackSupersededPublication(repoRoot, fenceAnchors, out var restored,
                            preservePublishedCommits: true);
                        if (!restored)
                            inlinePush = inlinePush with { Error = $"{inlinePush.Error} {rollback?.Error}" };
                    }
                    var replayCovered = false;
                    if (repair is { Success: true })
                    {
                        var oldBase = _git.GetFirstParent(repoRoot, approvedPushSha!);
                        var newBase = _git.GetBranchTip(repoRoot, $"refs/remotes/origin/{pushBranch}");
                        var deliveryPaths = oldBase is null ? null
                            : _git.ChangedPathsAgainstMergeBase(repoRoot, oldBase, approvedPushSha!);
                        var movedPaths = oldBase is null || newBase is null ? null
                            : _git.ChangedPathsAgainstMergeBase(repoRoot, oldBase, newBase);
                        replayCovered = originalOrigin is null && RejectedPushReplayPolicy.Decide(
                            replay, oldBase is not null && newBase is not null
                                && _git.IsAncestor(repoRoot, oldBase, newBase),
                            (preMainResult ?? preDevelopResult) is { Verdict: BuildTestGateVerdict.Ok },
                            deliveryPaths, movedPaths)
                            == RejectedPushReplayAction.ReuseGreenOnNewBase;
                        if (replayCovered)
                            _rejectedPushReplayGate.Value!.Approval = new RejectedPushReplayGate(
                                delivery.ExpectedResultSha, newBase!,
                                (preMainResult ?? preDevelopResult)!);
                        var reviewAttempt = BatchGateOwnershipStore.Read(jobFolderPath)?.ReviewAttemptId;
                        if (!replayCovered && !string.IsNullOrWhiteSpace(reviewAttempt)
                            && _batchGates?.ReadPending(reviewAttempt) is not null)
                            _batchGates.ReopenPending(reviewAttempt);
                    }
                    result = MergeIntoIntegrationResult.Failed(
                        inlinePush.Status == AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit
                            ? AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit
                            : AcceptedIntegrationFailureCodes.IntegrationPushBlocked,
                        replayCovered || (originalOrigin is not null && repair is { Success: true } && replay == 0)
                            ? "Publication was rejected after origin moved; the lane was restored for replay on origin."
                            : repair is { Success: true }
                            ? "Publication was rejected after origin moved; the lane was restored and the card returned to the batch queue."
                            : inlinePush.Status == "sha-not-on-branch"
                                && AcceptedIntegrationFailurePolicy.DescribeApprovedMergeOffLane(inlinePush.Error) is { } offLane
                            ? offLane
                            : $"Publication failed ({inlinePush.Status}); {repair?.Error ?? inlinePush.Error}");
                    approvedPushSha = null;
                    if (handoffDelivery is { ReviewAttemptId: not null, ReviewedResultSha: not null }
                        && MonolithTransitionAdapter.PublicationAwaitsCatalog(inlinePush.Status))
                    {
                        result = custody is { Handoff: not null }
                            ? RecordRuntimeCatalogWait(handoffDelivery, inlinePush.Status, inlinePush.Error)
                            : WaitForRuntimeCatalog(repoRoot, fenceAnchors, handoffDelivery, inlinePush.Status, inlinePush.Error);
                    }
                    if (custody is { Handoff: not null } && refMutationLease is not null)
                        result = SettleRefusedHandoffPublication(repoRoot, branch, custodyFolder, custody,
                            refMutationLease, inlinePush, result);
                }
            }
            var containedConflict = noOpIntegration ? sharedConflict ?? FindRepairConflict(repoRoot) : null;
            if (noOpIntegration && result.Outcome.IsSuccessfulIntegration()
                && containedConflict is { Resolution: { } resolution, Publication: null } && conflictCard is not null
                && (sharedConflict is null || conflictOwnership!.IsResolution(conflictCard, containedConflict))
                && result.ContainmentSha is { } contained && !result.VerificationPending
                && (sharedConflict is null
                    ? PublicationContainsRepairResult(repoRoot, delivery.ExpectedResultSha!, contained)
                    : PublicationContainsRepairResult(repoRoot, resolution.CommitSha, contained))
                && ConflictGateApproval(jobFolderPath, repoRoot, branch, contained,
                    verification?.Gate, containedConflict) is { } containedApproval)
            {
                void Confirm() => ConfirmAndSettleConflict(conflictOwnership!, conflictCard, containedConflict,
                    containedApproval, repoRoot, contained);
                if (publicationFence is null) Confirm();
                else publicationFence(Confirm);
            }

            // A cleanly rolled-back supersession is routine, not a failure; only
            // a failed rollback needs the operator.
            var unverifiedBranch = verification?.Decision.Action == IntegrationVerificationAction.FailUnverified;
            result = await ConcludeAsync(
                project, jobId, conclusionFolderPath, watchPath, taskBranch, branch, strategy,
                result, preMainResult, preDevelopResult, startedAt, ct,
                raiseIntervention: !supersededCleanly && !shutdownCancellation && !unverifiedBranch
                    && result.FailureCode != AcceptedIntegrationFailureCodes.IntegrationPushBlocked,
                approvedPushSha: approvedPushSha,
                recordStep: !supersededCancellation || cancellationAttempt.HasValue,
                expectedAttempt: supersededCancellation ? cancellationAttempt : null).ConfigureAwait(false);
            if (!supersededCleanly && !shutdownCancellation && unverifiedBranch)
            {
                await RaiseUnverifiedBranchCauseAsync(jobId, watchPath, verification!, startedAt, ct)
                    .ConfigureAwait(false);
            }
            if (noOpIntegration && result.Outcome.IsSuccessfulIntegration())
            {
                // The published branch already carries the delivery: nothing
                // to publish. A terminal push step keeps the push backstop from
                // looking for an approval this call deliberately never gave.
                RecordPushStep(
                    jobFolderPath,
                    project,
                    jobId,
                    new GitPushResult(
                        true,
                        result.ContainmentSha ?? string.Empty,
                        _git.HasOriginRemote(repoRoot) ? "already-remote" : "no-remote",
                        null),
                    startedAt,
                    environmentalRetries: 0);
            }

            if (custody?.Handoff is { } custodyHandoff)
            {
                var settleReason = inlinePush is { Success: true } && _pipelineLog.Read(conclusionFolderPath)?.Steps
                        .LastOrDefault(step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId)
                        is { Status: PipelineStepStatus.Passed, ApprovedIntegrationSha: { } ackSha }
                        && ackSha == custody.GatedSha
                    ? "publication-confirmed"
                    : IntegrationGateJournal.Read(custodyFolder)?.Phase == IntegrationGatePhase.RollbackCompleted
                    ? "rollback-completed"
                    : !string.Equals(_git.GetBranchTip(repoRoot, _git.IntegrationBaseRef(repoRoot, branch)),
                        custody.GatedSha, StringComparison.OrdinalIgnoreCase)
                    ? "lane-moved"
                    : null;
                if (settleReason is not null)
                    SettleGateHandoff(CaptureCancellationSubject(jobId, watchPath, custodyFolder, null).Folder,
                        custody, refMutationLease, settleReason);
                else if (refMutationLease is not null && custody.Owner is { } keptOwner
                    && RefMutationLeaseService.OwnsHandoff(refMutationLease, keptOwner, custodyHandoff.RefFence)
                    && IntegrationGateJournal.Read(custodyFolder)?.Handoff?.PublicationFailure is null)
                    // AGT-4749: still owned after this run; the handoff replay in
                    // recovery finishes it within IntegrationHandoffDecisions.MaxReplays.
                    IntegrationHandoffDecisions.Log(_logger, custody, custodyHandoff, "keep", "publication-unsettled",
                        result.Error ?? result.Outcome.ToString());
            }

            // Legacy and unwired paths keep the deferred push. Per-task code
            // integrations with the publication lease pushed before ConcludeAsync.
            // AGT-2996: the push helper releases the developer checkout only
            // after origin carries the approved result.
            // A disabled or unavailable push leaves the branch on the lane.
            if (!pushDecidedByFence && pushBranch is not null)
            {
                MaybeEnqueueIntegrationPush(
                    project,
                    jobId,
                    jobFolderPath,
                    watchPath,
                    pushBranch,
                    approvedPushSha,
                    pipelineType);
            }

            return result;
        }
        catch (RefMutationLeaseService.RepositoryHoldException hold) when (hold.HandoffOwner is not null)
        {
            // AGT-4749: another delivery's integration handoff still owns the
            // ref. That says nothing about this delivery, so it is the same
            // host fault as an interrupted gate: the bounded ladder replays the
            // unchanged delivery once recovery settles the handoff.
            _logger.LogWarning(
                "merge-into-develop refused by integration handoff project={Project} job={JobId} branch={Branch} handoffOwner={Owner} handoffFence={Fence} evidence={Evidence}",
                project, jobId, integrationBranch, hold.HandoffOwner, hold.HandoffFence, hold.FencePath);
            var held = MergeIntoIntegrationResult.Failed(
                AcceptedIntegrationFailureCodes.GateInterrupted, HandoffHoldReason(integrationBranch, hold));
            try
            {
                held = await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, UnresolvedDelivery, integrationBranch, strategy,
                    held, null, null, startedAt, ct, raiseIntervention: false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SilentCatch.Note(ex, "MergeIntoDevelopRunner: recording is best-effort");
            }
            return held;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "merge-into-develop post-step failed for {JobId}", jobId);
            var errored = MergeIntoIntegrationResult.Failed(
                AcceptedIntegrationFailureCodes.IntegrationError,
                ex.Message);
            try
            {
                errored = await ConcludeAsync(
                    project, jobId, jobFolderPath, watchPath, UnresolvedDelivery, integrationBranch, strategy,
                    errored, null, null, startedAt, ct).ConfigureAwait(false);
            }
            catch (Exception __ex)
            {
                SilentCatch.Note(__ex, "MergeIntoDevelopRunner: recording is best-effort");
            }
            return errored;
        }
    }

    private const string CardLeftLaneRefusal =
        AcceptedIntegrationFailureCodes.CardLeftLane + ": the card left the lane its delivery is owed in";

    private bool LeftDeliveryLane(RemoteDeliveryIntegrationRequest? queued)
        => queued is not null && _laneRule?.HoldsLane(queued) == false;

    /// <summary>Delivery label for a log line written before the delivery ref was resolved.</summary>
    private const string UnresolvedDelivery = "unresolved";

    /// <summary>Start of the plain reason for a merge refused by another delivery's integration handoff (AGT-4749).</summary>
    internal const string HandoffHoldReasonPrefix = "Integration handoff hold:";

    internal static string HandoffHoldReason(string integrationBranch, RefMutationLeaseService.RepositoryHoldException hold)
        => $"{HandoffHoldReasonPrefix} the {integrationBranch} ref is held by the integration handoff of owner "
           + $"{hold.HandoffOwner} (fence {hold.HandoffFence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}, "
           + $"evidence {hold.FencePath}). Its gate run or publication has not settled yet. Nothing was merged; "
           + "the same reviewed delivery is integrated again once interrupted-gate recovery releases the handoff, "
           + "or with Retry integration.";

    /// <summary>
    /// The one exit of a merge attempt: names the typed failure code of an
    /// Error, writes the log line, records the pipeline step, and raises the
    /// failure intervention. Every Error therefore carries the same
    /// <c>failureCode</c> in the log, in <c>pipeline-execution.json</c>, and on
    /// the card (AGT-2995).
    /// </summary>
    private async Task<MergeIntoIntegrationResult> ConcludeAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string delivery,
        string integrationBranch,
        string strategy,
        MergeIntoIntegrationResult result,
        BuildTestGateResult? preMainResult,
        BuildTestGateResult? preDevelopResult,
        DateTime startedAt,
        CancellationToken ct,
        bool raiseIntervention = true,
        string? approvedPushSha = null,
        bool recordStep = true,
        int? expectedAttempt = null)
    {
        if (result.Outcome == MergeIntoIntegrationOutcome.Error && string.IsNullOrWhiteSpace(result.FailureCode))
            result = result with { FailureCode = AcceptedIntegrationFailureCodes.For(result) };

        // AGT-5487: nothing a merge attempt found out about a delivery is a
        // failure once a person took its card out of the lane. Only a rollback
        // that needs a person stays one, because the branch is still dirty.
        if (!result.Outcome.IsSuccessfulIntegration() && _queuedDelivery.Value is { } queued
            && result.FailureCode != AcceptedIntegrationFailureCodes.CardLeftLane
            && result.Error?.Contains(AcceptedIntegrationFailureCodes.RebaseAttributionManualRepair,
                StringComparison.OrdinalIgnoreCase) != true
            && _laneRule?.Withdrawal(queued) is not null)
            result = MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.CardLeftLane,
                $"{CardLeftLaneRefusal}; the attempt had ended with {AcceptedIntegrationFailureCodes.For(result) ?? result.Outcome.ToString()}.");
        if (result.FailureCode == AcceptedIntegrationFailureCodes.CardLeftLane)
        {
            recordStep = false;
            raiseIntervention = false;
        }

        var failureCode = AcceptedIntegrationFailureCodes.For(result);
        if (result.Outcome == MergeIntoIntegrationOutcome.Error)
        {
            _logger.LogWarning(
                "merge-into-develop project={Project} job={JobId} delivery={Delivery} integration={Integration} strategy={Strategy} outcome={Outcome} failureCode={FailureCode} reason={Reason}",
                project, jobId, delivery, integrationBranch, strategy, result.Outcome,
                failureCode, OneLine(result.Error));
        }
        else
        {
            _logger.LogInformation(
                "merge-into-develop project={Project} job={JobId} delivery={Delivery} integration={Integration} strategy={Strategy} outcome={Outcome} failureCode={FailureCode} reason={Reason}",
                project, jobId, delivery, integrationBranch, strategy, result.Outcome,
                failureCode ?? "none", result.Outcome.IsSuccessfulIntegration() ? "none" : OneLine(result.Error));
        }

        if (recordStep)
        {
            Record(jobFolderPath, project, jobId, integrationBranch, result, preMainResult,
                preDevelopResult, approvedPushSha, startedAt, expectedAttempt);
            if (_timeline is not null && _taskScanner?.FindJob(jobId, watchPath) is { } stopped)
                MergeStopLog.Record(_timeline, _git, stopped, integrationBranch,
                    ReviewSubjectStore.Read(stopped.FolderPath)?.ResultSha, result, _logger);
        }
        if (raiseIntervention && failureCode != AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible)
            await MaybeRaiseInterventionAsync(project, jobId, watchPath, result,
                preMainResult, preDevelopResult, startedAt, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>Collapses a multi-line diagnostic into one bounded log field.</summary>
    internal static string OneLine(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return "none";
        var collapsed = string.Join(
            ' ',
            reason.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return collapsed.Length <= 300 ? collapsed : collapsed[..297] + "...";
    }

    private void PreserveDeliveryReports(
        string repoRoot, string jobFolderPath, string integrationTip, string deliveryRef)
    {
        if (!DeliveryReportPathPolicy.IsEnabled(repoRoot)) return;
        try
        {
            var changed = _git.ChangedPathsAgainstMergeBase(repoRoot, integrationTip, deliveryRef);
            if (changed is null) return;
            var deliverySha = _git.GetBranchTip(repoRoot, deliveryRef);
            if (string.IsNullOrWhiteSpace(deliverySha)) return;
            foreach (var path in changed.Where(DeliveryReportPathPolicy.IsReportPath))
            {
                var stem = path == "status.md" ? "legacy-repository-status" : "legacy-repository-results-status";
                foreach (var oldSnapshot in Directory.EnumerateFiles(jobFolderPath, $"{stem}-*.md"))
                    File.Delete(oldSnapshot);
                var fallbackArtifact = Path.Combine(jobFolderPath, $"{stem}.md");
                var runnerArtifact = Path.Combine(jobFolderPath, "results", $"{stem}.md");
                if (File.Exists(runnerArtifact))
                {
                    if (File.Exists(fallbackArtifact)) File.Delete(fallbackArtifact);
                    continue;
                }
                var content = _git.GetFileAtCommit(repoRoot, deliverySha, path);
                if (content is null) continue;
                const int reportLimit = 16 * 1024;
                var bytes = System.Text.Encoding.UTF8.GetBytes(content);
                if (bytes.Length <= reportLimit) File.WriteAllBytes(fallbackArtifact, bytes);
                else
                {
                    var firstEnd = reportLimit / 2;
                    while (firstEnd > 0 && (bytes[firstEnd] & 0xC0) == 0x80) firstEnd--;
                    var endStart = bytes.Length - reportLimit / 2;
                    while (endStart < bytes.Length && (bytes[endStart] & 0xC0) == 0x80) endStart++;
                    File.WriteAllBytes(fallbackArtifact,
                        [.. bytes[..firstEnd], .. bytes[endStart..]]);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not preserve legacy delivery report for {JobFolder}", jobFolderPath);
        }
    }

    internal IntegrationRedDevelopFacts? ReadQueuePriorityFacts(string project)
        => _postMergeMode?.ReadState(project) is { } state
            ? RemoteDeliveryIntegrationCoordinator.RedDevelopFacts(state, _gateTime.GetUtcNow()) : null;

    internal string? QueuedQuarantineHoldReason(RemoteDeliveryIntegrationRequest request)
    {
        if (request.IntegrationStrategy == IntegrationStrategies.PullRequest) return null;
        var state = _postMergeMode?.ReadState(request.Project);
        var holds = MonolithTransitionAdapter.ActiveQuarantineHolds(state, _gateTime.GetUtcNow());
        if (holds.Count == 0) return null;
        var repository = _git.ResolveRepoRootForWatchPath(request.WatchPath) ?? request.WatchPath;
        if (string.IsNullOrWhiteSpace(repository)) return null;
        var branch = _git.ResolveIntegrationBranch(repository, request.IntegrationBranch);
        if (IsReleaseBranch(branch) && HasDevelopLine(repository)) branch = "develop";
        var delivery = DeliveryRefResolver.Resolve(request.JobId, request.JobFolderPath);
        var deliveryRef = request.ReviewedResultSha ?? delivery.ExpectedResultSha ?? delivery.Ref;
        if (delivery.IsRemote && ReviewSubjectStore.IsValidResultSha(deliveryRef)
            && !_git.HasCommitObject(repository, deliveryRef))
            _git.FetchFencedDeliveryForInspection(repository, delivery.Ref, deliveryRef, CancellationToken.None);
        return QuarantineHoldReason(request.JobId, request.WatchPath, repository, branch, deliveryRef, holds);
    }

    internal string? QuarantineHoldReason(string project, string jobId, string? watchPath,
        string repository, string branch, string deliveryRef)
    {
        _fallbackQuarantineUnproven.Value = null;
        var state = _postMergeMode?.ReadState(project);
        if (state is null) return null;
        var holds = MonolithTransitionAdapter.ActiveQuarantineHolds(state, _gateTime.GetUtcNow());
        var reason = QuarantineHoldReason(jobId, watchPath, repository, branch, deliveryRef, holds);
        if (reason is null) _fallbackQuarantineUnproven.Value = MonolithTransitionAdapter.QuarantineUnprovenByFallback(holds);
        return reason;
    }

    private string? QuarantineHoldReason(string jobId, string? watchPath, string repository, string branch,
        string deliveryRef, IReadOnlyList<AgentStudio.TaskServer.Contracts.TestQuarantineHoldFact> holds)
    {
        var task = _taskScanner?.FindJob(jobId, watchPath);
        var aliases = new[] { task?.Id, task?.Key, task?.TaskKey }
            .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).ToArray();
        var paths = holds.Count == 0 ? Array.Empty<string>()
            : _git.ChangedPathsAgainstMergeBase(repository, _git.IntegrationBaseRef(repository, branch), deliveryRef);
        var reason = holds.Count == 0 ? null : paths is null
            ? "Active quarantine hold: delivery merge-base paths are unavailable. Waiting for "
                + string.Join(", ", holds.Select(hold => $"{hold.Test} repair {hold.RepairCardId}")) + "."
                + string.Concat(holds.Where(hold => hold.AwaitedCheck is not null).Select(hold => $" {hold.Test}: {hold.AwaitedCheck}"))
            : MonolithTransitionAdapter.QuarantineIntegrationBlock(paths, holds, jobId, aliases);
        if (task is not null && _timeline is not null)
            GuardianIntegrationWaitJournal.Record(_timeline, task.FolderPath, reason is not null,
                paths is not null, _gateTime.GetUtcNow(), deliveryRef);
        return reason;
    }

    private async Task MaybeRaiseInterventionAsync(
        string project,
        string jobId,
        string? watchPath,
        MergeIntoIntegrationResult result,
        BuildTestGateResult? preMainResult,
        BuildTestGateResult? preDevelopResult,
        DateTime startedAt,
        CancellationToken ct)
    {
        // A refused Git credential is a host fault the bounded ladder replays;
        // a follow-up card for it would only repeat what the ladder does.
        if (result.Outcome.IsSuccessfulIntegration()
            || result.Outcome is MergeIntoIntegrationOutcome.BlockedFailingArea
                or MergeIntoIntegrationOutcome.RuntimeCatalogWaiting or MergeIntoIntegrationOutcome.RuntimeCatalogTimedOut
            || result.FailureCode is AcceptedIntegrationFailureCodes.GitCredentialUnavailable
                or AcceptedIntegrationFailureCodes.GitCommandTimeout
            || result.FailureCode == AcceptedIntegrationFailureCodes.RebaseAttributionFailed
                && RemoteDeliveryParkReason.ReplayableRebaseAttribution(result.Error) is not null
            || _failureInterventions is null
            || _taskScanner is null
            || _projectSettings is null)
            return;
        var task = _taskScanner.FindJob(jobId, watchPath);
        if (task is null) return;
        var settings = PipelineTypeSettings.ForTask(_projectSettings.Get(project), task);
        var interventionStep = PipelineCatalogue.FindStep(PipelineCatalogue.FailureInterventionStepId)!;
        if (!PipelineStepConfigResolver.IsEnabled(settings, interventionStep)) return;

        var gate = new[] { preMainResult, preDevelopResult }
            .FirstOrDefault(item => item?.Verdict == BuildTestGateVerdict.Fail);
        var code = gate?.FailureKind == BuildTestGateFailureKind.MissingSource
            ? "MissingSource"
            : gate is not null
                ? AcceptedIntegrationFailureCodes.BuildGateFailed
                : AcceptedIntegrationFailureCodes.IntegrationError;
        await _failureInterventions.RaiseAsync(task, new FailureCommandEvidence(
            code,
            result.Outcome.ToString(),
            gate?.ExitCode,
            (long)(DateTime.UtcNow - startedAt).TotalMilliseconds,
            gate?.Output ?? result.Error,
            result.Error ?? gate?.Reason,
            PipelineCatalogue.MergeIntoDevelopStepId,
            [PipelineExecutionLog.FileName, "post-steps/"],
            startedAt), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Integrates a delivery into the work line and advances the release line
    /// only from the exact resulting <c>develop</c> commit. Both mutations run
    /// under the caller's merge gate, so another immediate integration cannot
    /// interleave between them.
    /// </summary>
    private async Task<LineageAdvanceResult> MergeIntoDevelopThenMainAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string developerRoot,
        string repoRoot,
        DeliveryRefResolution delivery,
        string releaseBranch,
        CancellationToken ct)
    {
        const string workBranch = "develop";
        var (developMerge, preDevelopGate) = delivery.IsRemote
            ? await MergeIntoIntegrationGatedAsync(
                project,
                jobId,
                jobFolderPath,
                watchPath,
                developerRoot,
                repoRoot,
                workBranch,
                () => _git.MergeRemoteDeliveryIntoIntegration(
                    repoRoot,
                    delivery.Ref,
                    delivery.ExpectedResultSha ?? string.Empty,
                    workBranch,
                    ct, MergeSubjectFor(jobId, watchPath))).ConfigureAwait(false)
            : await MergeIntoIntegrationGatedAsync(
                project,
                jobId,
                jobFolderPath,
                watchPath,
                developerRoot,
                repoRoot,
                workBranch,
                () => _git.MergeBranchIntoIntegration(
                    repoRoot,
                    delivery.Ref,
                    workBranch,
                    ct, MergeSubjectFor(jobId, watchPath))).ConfigureAwait(false);

        if (!developMerge.Outcome.IsSuccessfulIntegration())
        {
            return new(
                developMerge,
                null,
                preDevelopGate,
                null,
                null,
                MechanicalAttributionHandled: false);
        }

        var developSha = !string.IsNullOrWhiteSpace(developMerge.MergedSha)
            ? developMerge.MergedSha
            : _git.GetBranchTip(repoRoot, _git.IntegrationLineRef(repoRoot, workBranch));
        if (string.IsNullOrWhiteSpace(developSha))
        {
            return new(
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    "Immediate integration could not resolve the exact develop merge commit."),
                null,
                preDevelopGate,
                null,
                null,
                MechanicalAttributionHandled: false);
        }

        var attributionHandled = false;
        if (developMerge.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase
            && developMerge.RebasedCommits.Count > 0
            && _taskMutations is not null)
        {
            attributionHandled = true;
            var (write, attempts) = await PersistMechanicalRebaseAttributionAsync(
                jobId, jobFolderPath, developMerge.RebasedCommits,
                ReviewSubjectStore.Read(jobFolderPath)).ConfigureAwait(false);
            if (!write.Persisted)
            {
                var rollback = string.IsNullOrWhiteSpace(developMerge.PreviousIntegrationSha)
                    ? null
                    : _git.ResetIntegrationBranch(repoRoot, workBranch, developMerge.PreviousIntegrationSha);
                return new(
                    MergeIntoIntegrationResult.Failed(
                        AcceptedIntegrationFailureCodes.RebaseAttributionFailed,
                        RebaseAttributionFailure(write, attempts,
                            "develop was rolled back and main remained unchanged", rollback)),
                    null,
                    preDevelopGate,
                    null,
                    null,
                    MechanicalAttributionHandled: true);
            }
        }

        var (mainAdvance, preMainGate) = await PromoteDevelopToMainAsync(
            project,
            jobId,
            jobFolderPath,
            repoRoot,
            workBranch,
            releaseBranch,
            ct).ConfigureAwait(false);
        if (!mainAdvance.Outcome.IsSuccessfulIntegration())
        {
            return new(
                mainAdvance,
                preMainGate,
                preDevelopGate,
                workBranch,
                developSha,
                attributionHandled);
        }

        var result = developMerge.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase
            ? mainAdvance with
            {
                Outcome = MergeIntoIntegrationOutcome.MergedAfterRebase,
                MergedSha = developSha,
                RebasedCommits = developMerge.RebasedCommits,
                PreviousIntegrationSha = developMerge.PreviousIntegrationSha,
            }
            : mainAdvance with { MergedSha = developSha };
        return new(
            result,
            preMainGate,
            preDevelopGate,
            releaseBranch,
            developSha,
            attributionHandled);
    }

    /// <summary>
    /// Performs a non-release integration merge behind the pre-develop build gate
    /// (<see cref="PreDevelopBuildGate"/>). The gated subject is the MERGE RESULT,
    /// not the delivery: only after the merge commit exists is there something to
    /// build that nobody built before.
    ///
    /// <list type="number">
    /// <item>capture the exact pre-merge tip of the integration branch;</item>
    /// <item>merge exactly as before (<paramref name="merge"/>);</item>
    /// <item>build the merged SHA in an isolated worktree - the live checkout is
    ///   only an object store, never a command workspace;</item>
    /// <item>red gate -&gt; hard-reset the integration branch back to the captured
    ///   tip and report <see cref="MergeIntoIntegrationOutcome.GateFailed"/>, so
    ///   nothing is pushed and the card is honestly not integrated;</item>
    /// <item>green gate -&gt; the merge stands and the push is enqueued as before.</item>
    /// </list>
    ///
    /// <para>The whole sequence runs inside the project and branch merge lock, so the
    /// merge, the gate, and the rollback are one atomic step against the
    /// project's integration worktree.</para>
    /// </summary>
    private async Task<(MergeIntoIntegrationResult Merge, BuildTestGateResult? Gate)> MergeIntoIntegrationGatedAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string developerRoot,
        string repoRoot,
        string integrationBranch,
        Func<MergeIntoIntegrationResult> merge,
        RemoteDeliveryIntegrationRequest? handoffDelivery = null,
        RefMutationLeaseService.Lease? refLease = null, IntegrationLookAhead? lookAhead = null,
        RemoteDeliveryIntegrationRequest? reviewedDelivery = null,
        Func<bool>? settlesConflict = null)
    {
        var profile = BuildProfileFor(project);
        // AGT-3695: a lane left on the merge that this card's own green-gated
        // key amend replaced is moved onto that amend, so a replay publishes the
        // approved keyed result instead of the ungated merge before it.
        if (IntegrationGateReceipts.ReadNewest(jobFolderPath,
                [IntegrationGateJournal.PreDevelopBuildGateStep], _ => true)
            is { Verdict: BuildTestGateVerdict.Ok, TestedSha: { } approvedKeyed })
            _git.AdoptDocumentKeyAmend(repoRoot, integrationBranch, approvedKeyed);
        // AGT-2849: from here until a verdict is recorded, this process owns an
        // integration branch that may carry a merge nobody has judged. The
        // journal is the only durable trace of that ownership, so it is opened
        // BEFORE the merge, with the anchor the branch can be returned to.
        var journalOwner = Guid.NewGuid().ToString("N");
        IntegrationGateJournal.Open(jobFolderPath, new IntegrationGateJournalEntry
        {
            Owner = journalOwner,
            DeliverySha = reviewedDelivery?.ReviewedResultSha,
            Project = project,
            JobId = jobId,
            RepoRoot = developerRoot,
            IntegrationBranch = integrationBranch,
            PreMergeTip = _git.GetBranchTip(repoRoot, _git.IntegrationBaseRef(repoRoot, integrationBranch)),
            StartedAt = DateTimeOffset.UtcNow,
        });
        var mergeTimer = System.Diagnostics.Stopwatch.StartNew();
        var result = merge();
        IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "merge-finished",
            durationMs: mergeTimer.ElapsedMilliseconds, outcome: result.Outcome.ToString(),
            stageDurationsMs: new Dictionary<string, long> { ["merge"] = mergeTimer.ElapsedMilliseconds });
        if (!result.Outcome.IsSuccessfulIntegration())
        {
            IntegrationGateJournal.Clear(jobFolderPath);
            return (result, null);
        }

        if (!result.Outcome.IsFreshMerge())
        {
            // This invocation did not create the graph, so it owns no rollback
            // anchor and restart recovery must not invent one. The contained
            // delivery is verified once, for every target branch alike, by
            // VerifyContainedDeliveryAsync (AGT-3002): gate evidence for the
            // exact tree, or one gate run on the current tip.
            IntegrationGateJournal.Clear(jobFolderPath);
            return (result, null);
        }

        var gatedSha = result.MergedSha;
        if (string.IsNullOrWhiteSpace(gatedSha))
        {
            IntegrationGateJournal.Clear(jobFolderPath);
            return (
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    $"The build gate could not resolve the exact {integrationBranch} SHA."),
                null);
        }

        // Include keys in the exact merge result that the gate will test. The
        // merge is still under its publication lock and has not been journaled.
        if (_projectRegistry?.FindByIdOrDisplayName(project) is { } keyProject)
        {
            var keyBase = _git.GetFirstParent(repoRoot, gatedSha);
            if (keyBase is null)
            {
                IntegrationGateJournal.Clear(jobFolderPath);
                return (MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    "The integration merge has no first parent for document key assignment."), null);
            }
            var keyed = _git.IncludeDocumentKeysInIntegrationMerge(repoRoot, integrationBranch,
                keyBase, gatedSha, keyProject, _projectRegistry);
            if (!keyed.Success || keyed.Sha is null)
            {
                var rollback = _git.ResetIntegrationBranch(repoRoot, integrationBranch, keyBase);
                IntegrationGateJournal.Clear(jobFolderPath);
                return (MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    $"Document key assignment failed before the gate: {keyed.Error}. "
                    + (rollback.Success ? "The merge was rolled back." : $"Rollback failed: {rollback.Error}")), null);
            }
            if (!string.Equals(keyed.Sha, gatedSha, StringComparison.OrdinalIgnoreCase))
            {
                // The amend moved only this worktree's detached HEAD. The lane
                // was already published at the unkeyed merge, and publication
                // refuses a SHA the line does not carry (sha-not-on-branch),
                // which stranded every new concept Dossier (AGT-3696).
                var advanced = _git.ResetIntegrationBranch(repoRoot, integrationBranch, keyed.Sha);
                if (!advanced.Success)
                {
                    var rollback = _git.ResetIntegrationBranch(repoRoot, integrationBranch, keyBase);
                    IntegrationGateJournal.Clear(jobFolderPath);
                    return (MergeIntoIntegrationResult.Failed(
                        AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                        $"The keyed integration merge could not be placed on {integrationBranch}: {advanced.Error}. "
                        + (rollback.Success ? "The merge was rolled back." : $"Rollback failed: {rollback.Error}")), null);
                }
                var originalSha = gatedSha;
                gatedSha = keyed.Sha;
                result = result with
                {
                    MergedSha = gatedSha,
                    RebasedCommits = result.RebasedCommits.Select(item =>
                        string.Equals(item.RebasedSha, originalSha, StringComparison.OrdinalIgnoreCase)
                            ? item with { RebasedSha = gatedSha } : item).ToArray(),
                    EvidenceShas = result.EvidenceShas.Select(sha =>
                        string.Equals(sha, originalSha, StringComparison.OrdinalIgnoreCase)
                            ? gatedSha : sha).ToArray(),
                };
            }
        }

        // Reuse the previous candidate only after normal synchronization and
        // merge validation prove both ordered parents and tree are unchanged.
        // The gate still runs again; no failed verdict is reused.
        var previousCandidate = IntegrationGateReceipts.ReadEnvironmentCandidate(
            jobFolderPath, IntegrationGateJournal.PreDevelopBuildGateStep);
        if (previousCandidate is not null
            && _git.HaveSameMergeInputs(repoRoot, gatedSha, previousCandidate))
        {
            var restored = _git.ResetIntegrationBranch(repoRoot, integrationBranch, previousCandidate);
            if (restored.Success)
            {
                gatedSha = previousCandidate;
                result = result with { MergedSha = previousCandidate };
            }
        }

        // The remote-delivery merge may create the configured local integration
        // branch from origin. In that case there was no local tip to capture
        // before the merge. The first parent of the new --no-ff merge commit is
        // the exact synchronized integration tip and therefore the authoritative
        // rollback anchor.
        var preMergeTip = _git.GetFirstParent(repoRoot, gatedSha);
        var changedPaths = string.IsNullOrWhiteSpace(preMergeTip)
            ? null
            : ReadPublicationPaths(repoRoot, preMergeTip, gatedSha);
        var packageVerification = PackageVersionChanges.Read(repoRoot, preMergeTip, gatedSha, changedPaths)
            .RequiresVerification;
        var settings = ProjectSettingsFor(project);
        var postMergeMode = PostMergeModeService.Effective(_postMergeMode, project, settings)
            == IntegrationTestModes.PostMerge
            && !IsReleaseBranch(integrationBranch);
        var testingStrategy = TestingStrategies.Resolve(settings);
        var fastPostMerge = postMergeMode && TestingStrategies.Normalize(testingStrategy) == TestingStrategies.Fast;
        // Unknown scope cannot clear the scanner obligation or authorize
        // compile-only reuse. The missing-source verdict below owns rollback.
        var guardTree = fastPostMerge && IntegrationBackendGuardCheck.IsEnabled(_configuration)
            && (changedPaths is null || IntegrationBackendGuardCheck.AppliesTo(repoRoot, changedPaths))
                ? _git.GetCommitTree(repoRoot, gatedSha) ?? string.Empty : null;
        IntegrationGateJournal.RecordMergeResult(jobFolderPath, gatedSha, preMergeTip, guardTree);
        RepositoryFileCompatibility.InspectCandidate(_git, repoRoot, gatedSha, changedPaths, _logger);
        // A card that a post-merge train covers keeps the train as its evidence.
        var documentsOnlyReason = DocumentsOnlySkipReason(project, integrationBranch, repoRoot, gatedSha, changedPaths, settlesConflict);
        if (documentsOnlyReason is not null && TrainCompileFor(repoRoot, jobFolderPath, gatedSha) is not null)
            documentsOnlyReason = null;
        var gateApplies = guardTree is not null
            || documentsOnlyReason is null && PreDevelopBuildGate.AppliesTo(profile, changedPaths, repoRoot);
        var replayGate = _rejectedPushReplayGate.Value?.Approval;
        var replayCovered = gateApplies && replayGate is not null
            && string.Equals(preMergeTip, replayGate.BaseSha, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ReviewSubjectStore.Read(jobFolderPath)?.ResultSha,
                replayGate.DeliverySha, StringComparison.OrdinalIgnoreCase)
            && replayGate.Gate.Verdict == BuildTestGateVerdict.Ok
            && replayGate.Gate.TestedSha is { Length: > 0 } priorTestedSha
            && _git.GetCommitTree(repoRoot, priorTestedSha) is { Length: > 0 } priorTree
            && string.Equals(_git.GetCommitTree(repoRoot, gatedSha), priorTree, StringComparison.OrdinalIgnoreCase);
        if (replayCovered && guardTree is null && !packageVerification)
        {
            var reused = replayGate!.Gate with
            {
                ExpectedSha = gatedSha,
                TestedSha = gatedSha,
                VerdictSource = GateVerdictSource.CacheHit,
                StageDurationsMs = GateStageTimings.Reused(),
                GateAttempts = 0, GateRetryReasons = [], StageTimingsIncomplete = false, StageTimingsVersion = 1,
                Reason = "The reconstructed candidate has the exact tree already covered by the prior green gate.",
            };
            IntegrationGateReceipts.Record(jobFolderPath,
                IntegrationGateJournal.PreDevelopBuildGateStep, reused, _timeline,
                mergeLockWaitMs: _mergeLockWaitMs.Value,
                fallbackQuarantineUnproven: _fallbackQuarantineUnproven.Value);
            IntegrationGateJournal.ClearOwned(jobFolderPath, journalOwner);
            _rejectedPushReplayGate.Value!.Approval = null;
            return (result with { GateVerdictReused = true }, reused);
        }
        if (!gateApplies && changedPaths is not null)
        {
            var skipReason = documentsOnlyReason ?? PreDevelopBuildGate.NotApplicableReason;
            _logger.LogInformation(
                "merge-into-develop build gate skipped for project={Project} job={JobId} integration={Integration}: {Reason}",
                project, jobId, integrationBranch, skipReason);
            IntegrationGateJournal.Clear(jobFolderPath);
            return (result with { GateSkipReason = skipReason }, null);
        }
        if (string.IsNullOrWhiteSpace(preMergeTip))
        {
            var missingAnchorReason =
                $"The build gate could not determine the pre-merge tip of {integrationBranch}; " +
                "the merged branch requires manual verification and repair.";
            var missingAnchor = new BuildTestGateResult(
                BuildTestGateVerdict.Fail,
                null,
                0,
                string.Empty,
                missingAnchorReason,
                false,
                false)
            {
                ExpectedSha = gatedSha,
                FailureKind = BuildTestGateFailureKind.MissingSource,
            };
            IntegrationGateReceipts.Record(
                jobFolderPath, IntegrationGateJournal.PreDevelopBuildGateStep, missingAnchor, _timeline,
                mergeLockWaitMs: _mergeLockWaitMs.Value,
                fallbackQuarantineUnproven: _fallbackQuarantineUnproven.Value);
            IntegrationGateJournal.Clear(jobFolderPath);
            return (
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    missingAnchor.Reason,
                    mergedSha: gatedSha),
                missingAnchor);
        }

        // AGT-3434: the batch per-task fallback ran its selected gate on this
        // delivery merged onto an integration tip. The same tree on the same
        // tip stands on that verdict; anything else keeps the gate below.
        var perTask = DecidePerTaskVerdictReuse(repoRoot, integrationBranch, jobFolderPath, gatedSha, preMergeTip);
        if (perTask.Reused && guardTree is null && !packageVerification)
        {
            var reused = new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 0, string.Empty,
                "Reused the per-task gate verdict: " + perTask.Reason + ".", false, false)
            {
                VerdictSource = GateVerdictSource.CacheHit,
                OriginEvidencePath = perTask.EvidencePath,
                StageDurationsMs = GateStageTimings.Reused(),
                GateAttempts = 0, GateRetryReasons = [], StageTimingsIncomplete = false, StageTimingsVersion = 1,
                ExpectedSha = gatedSha,
                TestedSha = gatedSha,
            };
            IntegrationGateReceipts.Record(
                jobFolderPath, IntegrationGateJournal.PreDevelopBuildGateStep, reused, _timeline,
                mergeLockWaitMs: _mergeLockWaitMs.Value,
                fallbackQuarantineUnproven: _fallbackQuarantineUnproven.Value);
            IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "gate-finished",
                level: "per-task-verdict", durationMs: 0, outcome: reused.Verdict.ToString(),
                reuseToken: "per-task-verdict", reason: perTask.Reason, stageDurationsMs: reused.StageDurationsMs, gateAttempts: 0);
            IntegrationGateJournal.ClearOwned(jobFolderPath, journalOwner);
            _logger.LogInformation(
                "merge-into-develop build gate reused the per-task verdict for project={Project} job={JobId} integration={Integration} merged={MergedSha} reason={Reason}",
                project, jobId, integrationBranch, gatedSha, perTask.Reason);
            return (result with { GateVerdictReused = true }, reused);
        }

        var postMergeLevel = postMergeMode
            ? packageVerification ? TestExecutionLevels.WorkPackage
                : ResolvePostMergeLevel(repoRoot, jobFolderPath, preMergeTip, testingStrategy, result)
            : null;

        // AGT-4020: a fast card that a post-merge train already compiled with
        // the cards in front of it stands on that compile, provided the train
        // entry still proves the tree of its own merge (ProveByTrain).
        var trainCompile = fastPostMerge && postMergeLevel == TestExecutionLevels.CompileOnly
            ? TrainCompileFor(repoRoot, jobFolderPath, gatedSha) : null;
        var train = trainCompile?.Entry;
        if (train is not null && guardTree is null)
        {
            var reused = new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 0, string.Empty,
                $"{(train.CompileCount == 0 ? "Covered by" : "Compiled in")} post-merge train {train.TrainId} with {train.Members.Count} card(s) "
                + $"at {Short(train.CompiledSha!)}; no test command runs before the merge in strategy fast"
                + (train.CompileCount == 0 ? $"; {train.Reason}" : "")
                + (trainCompile!.Value.Proof.DocumentsChanged > 0 ? $"; {trainCompile.Value.Proof.Reason}." : "."),
                false, false)
            {
                VerdictSource = GateVerdictSource.CacheHit,
                StageDurationsMs = GateStageTimings.Reused(),
                GateAttempts = 0, GateRetryReasons = [], StageTimingsIncomplete = false, StageTimingsVersion = 1,
                ExpectedSha = gatedSha,
                TestedSha = gatedSha,
            };
            IntegrationGateReceipts.Record(
                jobFolderPath, IntegrationGateJournal.PreDevelopBuildGateStep, reused, _timeline,
                mergeLockWaitMs: _mergeLockWaitMs.Value,
                fallbackQuarantineUnproven: _fallbackQuarantineUnproven.Value);
            IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "gate-finished",
                level: "post-merge-train", durationMs: 0, outcome: reused.Verdict.ToString(),
                reuseToken: "post-merge-train", reason: reused.Reason, receipt: train.CompiledSha,
                stageDurationsMs: reused.StageDurationsMs, gateAttempts: 0);
            IntegrationGateJournal.ClearOwned(jobFolderPath, journalOwner);
            RecordWindowCoverage(project, jobId, jobFolderPath, gatedSha, testingStrategy, postMergeLevel, train);
            _logger.LogInformation(
                "merge-into-develop build gate reused the post-merge train compile for project={Project} job={JobId} integration={Integration} merged={MergedSha} train={TrainId} compiled={CompiledSha}",
                project, jobId, integrationBranch, gatedSha, train.TrainId, train.CompiledSha);
            return (result with { GateVerdictReused = true }, reused);
        }

        // The exact reviewed-tree proof can cover this final integration
        // candidate, including its build. Stricter suite reuse also checks
        // the integration tip and ancestry before skipping all commands.
        var reuse = packageVerification
            ? new IntegrationGateReuseDecision(IntegrationGateReuseState.FullGate, "Package versions require verification on the integration candidate.")
            : DecideGateReuse(project, repoRoot, integrationBranch, jobFolderPath, gatedSha, preMergeTip, result,
                postMergeLevel == TestExecutionLevels.CompileOnly);

        BuildTestGateResult gate;
        if (changedPaths is null)
        {
            gate = UnresolvedPublicationPaths(gatedSha);
        }
        else if (reuse.Reused && guardTree is null)
        {
            gate = new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 0, "", reuse.Reason, false, false)
            {
                ExpectedSha = gatedSha, TestedSha = gatedSha, VerdictSource = GateVerdictSource.CacheHit,
                StageDurationsMs = GateStageTimings.Reused(),
                GateAttempts = 0, GateRetryReasons = [], StageTimingsIncomplete = false, StageTimingsVersion = 1,
            };
        }
        else if (_preDevelopBuildGate is null)
        {
            gate = UnwiredGate("pre-develop build gate", gatedSha);
        }
        else
        {
            var (preDevelopTimeout, preDevelopTimeoutSource) = ResolveGateTimeout(project, _preDevelopTimeout);
            IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "gate-requested",
                level: postMergeLevel ?? (reuse.Reused ? "exact" : "full"));
            var originSha = _git.GetBranchTip(repoRoot, "origin/" + integrationBranch);
            var tree = _git.GetCommitTree(repoRoot, gatedSha);
            var handoff = handoffDelivery is not null && refLease is not null && tree is not null
                && originSha is not null && originSha == preMergeTip
                ? new DetachedGateBinding((invocation, digest, options, deadline, bytes, transferMs) =>
                {
                    var flight = new IntegrationGateHandoff(invocation.RunId, invocation.InstallationId,
                        options.Host, options.Root, invocation.BundleSha256, digest,
                        invocation.Request.GateId, invocation.Request.Executor, deadline, bytes, transferMs, tree, originSha,
                        refLease.Fence, handoffDelivery, result);
                    var folder = CaptureCancellationSubject(jobId, watchPath, jobFolderPath, null).Folder;
                    IntegrationGateJournal.RecordHandoff(folder, journalOwner, flight);
                    _refMutationLeases!.ReserveHandoff(refLease, journalOwner);
                    return flight;
                }) : null;
            var runningGate = _preDevelopBuildGate.RunAsync(
                IntegrationGateRequest(repoRoot, gatedSha, "merge-into-develop-build-gate", project, jobId,
                    jobFolderPath, integrationBranch, preDevelopTimeoutSource) with
                {
                    TestExecution = TestExecutionFor(project),
                    DiffBaseSha = preMergeTip,
                    CoveredRequirements = reuse.Reused ? reuse.CoveredRequirements : [],
                    DetachedRun = handoff,
                    BackendGuardTree = guardTree,
                    UseBackendGuardBuild = !packageVerification
                        && (train is not null || replayCovered || perTask.Reused || reuse.Reused),
                    OnMachineGateWaiting = IntegrationGateWaiting(jobFolderPath, project, jobId),
                    OnMachineGateAcquired = IntegrationGateAcquired(jobFolderPath, project, jobId),
                },
                changedPaths,
                profile,
                preDevelopTimeout,
                // Deliberately NOT the caller's token: once the background worker
                // starts a merge, its gate and possible rollback must reach a
                // consistent terminal state. The gate stays bounded by its timeout.
                CancellationToken.None,
                reuse.Reused, postMergeLevel);
            if (!runningGate.IsCompleted)
                StartSpeculativeGate(lookAhead, repoRoot, integrationBranch, gatedSha, reviewedDelivery);
            gate = await runningGate.ConfigureAwait(false);
        }
        if (guardTree is not null)
            gate = gate with { IntegrationGateOwner = journalOwner };
        Volatile.Write(ref _integrationGateHolder, null);
        var gateEvidenceFolder = CaptureCancellationSubject(jobId, watchPath, jobFolderPath, null).Folder;
        if (RejectsPreDevelopCandidate(result, gatedSha, gate))
            IntegrationGateJournal.RequireRollbackOwned(gateEvidenceFolder, journalOwner);
        if (gate.FailureKind != BuildTestGateFailureKind.Cancellation)
            IntegrationGateReceipts.Record(
                gateEvidenceFolder, IntegrationGateJournal.PreDevelopBuildGateStep, gate, _timeline, reuse,
                _mergeLockWaitMs.Value, fallbackQuarantineUnproven: _fallbackQuarantineUnproven.Value);
        IntegrationLaneEvents.Append(gateEvidenceFolder, project, jobId, "gate-finished",
            level: postMergeLevel ?? (reuse.Reused ? "exact" : "full"), durationMs: gate.DurationMs,
            queueWaitMs: gate.GateQueueWaitMs, outcome: gate.Verdict.ToString(),
            reuseToken: reuse.Token, reason: reuse.Reason,
            collisionDetected: gate.GateCollisionDetected, stageDurationsMs: gate.StageDurationsMs,
            gateAttempts: gate.GateAttempts, gateRetryReasons: gate.GateRetryReasons,
            stageTimingsIncomplete: gate.StageTimingsIncomplete,
            gateStartedAtUtc: gate.GateStartedAtUtc?.AddMilliseconds(gate.GateQueueWaitMs),
            gateCompletedAtUtc: gate.GateCompletedAtUtc);

        _logger.LogInformation(
            "remote-delivery-integration gate project={Project} job={JobId} sequence={Sequence} gateTimeMs={GateTimeMs} speculative=False",
            project, jobId, IntegrationLaneEvents.CurrentSequence, gate.DurationMs);

        var applied = FinishPreDevelopGate(project, jobId, gateEvidenceFolder, repoRoot, integrationBranch,
            journalOwner, gatedSha, preMergeTip!, result, gate, profile);
        if (applied.Merge.Outcome.IsSuccessfulIntegration() && postMergeLevel is not null)
            RecordWindowCoverage(project, jobId, jobFolderPath, gatedSha, testingStrategy, postMergeLevel, train);
        return applied;
    }

    private (MergeIntoIntegrationResult Merge, BuildTestGateResult? Gate) FinishPreDevelopGate(
        string project, string jobId, string gateEvidenceFolder, string repoRoot, string integrationBranch,
        string journalOwner, string gatedSha, string preMergeTip, MergeIntoIntegrationResult result,
        BuildTestGateResult gate, BuildProfile? profile)
    {
        var invalidNetChangeGate = InvalidNetChangeGate(result, gatedSha, gate);
        AfterGateReceiptForTesting?.Invoke();

        // AGT-3428: the gate applied but found no verify command and no
        // declaration. Roll the unverified merge back and refuse it with the
        // typed code; it is not a red gate and is never triaged as one.
        if (VerifyDefinitionPolicy.IsMissingDefinition(gate))
        {
            var rollback = _git.ResetIntegrationBranch(repoRoot, integrationBranch, preMergeTip!);
            if (rollback.Success) CompleteGateRollback(gateEvidenceFolder, journalOwner);
            _logger.LogWarning(
                "merge-into-develop refused for project={Project} job={JobId} integration={Integration}: verify definition missing rollback={Rollback}",
                project, jobId, integrationBranch,
                rollback.Success ? "reset-to-pre-merge-tip" : "FAILED: " + (rollback.Error ?? "unknown"));
            var refused = MissingVerifyDefinition(repoRoot, profile, rollback.Success ? null : gatedSha);
            return (rollback.Success
                ? refused
                : refused with
                {
                    Error = refused.Error + $"\n\nRolling {integrationBranch} back to {Short(preMergeTip!)} FAILED "
                            + $"({rollback.Error ?? "unknown error"}); the unverified merge is still on the local "
                            + "integration branch and needs manual repair.",
                }, gate);
        }

        var executed = gate.VerdictSource == GateVerdictSource.Executed
            && gate.FailureKind is not (BuildTestGateFailureKind.MissingSource or BuildTestGateFailureKind.Cancellation);
        // A green gate on a net-change publication must have passed on the
        // exact published commit, or acceptance finds a hole on the
        // first-parent line. A red gate keeps its own failure code below.
        if (invalidNetChangeGate)
        {
            var rollback = _git.ResetIntegrationBranch(repoRoot, integrationBranch, preMergeTip!);
            if (rollback.Success) CompleteGateRollback(gateEvidenceFolder, journalOwner);
            return (MergeIntoIntegrationResult.Failed(
                AcceptedIntegrationFailureCodes.GateUnavailable,
                $"The net-change publication {gatedSha} has no passed gate on its exact tree. "
                + (rollback.Success ? "The integration branch was rolled back."
                    : $"Rolling the integration branch back failed: {rollback.Error}")), gate);
        }
        if (PreDevelopBuildGate.IsGreen(gate))
        {
            if (IntegrationGateJournal.Read(gateEvidenceFolder)?.Handoff is null)
                IntegrationGateJournal.ClearOwned(gateEvidenceFolder, journalOwner);
            _logger.LogInformation(
                "merge-into-develop build gate passed for project={Project} job={JobId} integration={Integration} merged={MergedSha} verdict={Verdict}",
                project, jobId, integrationBranch, gatedSha, gate.Verdict);
            return (result with { GateExecuted = executed }, gate);
        }

        // The merge was created by this invocation, so it owns an exact
        // rollback anchor. The failed outcome prevents Passed and a push.
        var reset = _git.ResetIntegrationBranch(repoRoot, integrationBranch, preMergeTip!);
        if (reset.Success) CompleteGateRollback(gateEvidenceFolder, journalOwner);
        _logger.LogWarning(
            "merge-into-develop build gate FAILED for project={Project} job={JobId} integration={Integration} merged={MergedSha} verdict={Verdict} reason={Reason} rollback={Rollback}",
            project, jobId, integrationBranch, gatedSha, gate.Verdict, gate.Reason,
            reset.Success
                ? "reset-to-pre-merge-tip"
                : "FAILED: " + (reset.Error ?? "unknown"));

        // CAC-18: a toolchain/bundler crash or torn executor-owned dependency
        // cache before test discovery is never a product failure. Roll back the
        // unverified merge the same as any other gate failure, but classify it
        // separately so the card is never marked
        // a conflict and no rebase-recovery steer round is spent chasing a gate
        // environment problem the delivery cannot fix.
        if (reset.Success && MonolithTransitionAdapter.IsGateQueueOverrun(
                gate.ViolatedBudget?.Name, gate.ViolatedBudget?.Phase))
            return (MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.GateCapacity,
                "Gate capacity: the integration merge check could not acquire its reserved slot after 3 admission attempts. "
                + $"{integrationBranch} was rolled back and nothing was pushed. Retry integration when gate capacity is available.")
                with { GateExecuted = false }, gate);

        var outcome = gate.FailureKind == BuildTestGateFailureKind.Environment
            ? MergeIntoIntegrationOutcome.GateEnvironmentFailure
            : MergeIntoIntegrationOutcome.GateFailed;
        if (gate.ProjectDefinitionIncompatible)
            return (MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible,
                gate.Reason + (reset.Success ? "" : $" Rolling {integrationBranch} back failed: {reset.Error}.")), gate);
        var error = reset.Success
            ? $"The build gate blocked the merge into {integrationBranch}: {gate.Reason}. " +
              (outcome == MergeIntoIntegrationOutcome.GateEnvironmentFailure
                  ? $"{integrationBranch} was rolled back to {Short(preMergeTip!)} and nothing was pushed; " +
                    "GateEnvironment: the gate host or run budget prevented verification from completing; the same reviewed delivery will be retried without a new review."
                  : $"{integrationBranch} was rolled back to {Short(preMergeTip!)} and nothing was pushed; " +
                    "start a steer round so the delivery builds on top of the current integration branch.")
            : $"The build gate blocked the merge into {integrationBranch}: {gate.Reason}. " +
              $"Rolling {integrationBranch} back to {Short(preMergeTip!)} FAILED ({reset.Error ?? "unknown error"}); " +
              "the unverified merge is still on the local integration branch and needs manual repair.";
        return (MergeIntoIntegrationResult.Of(outcome, error: error) with { GateExecuted = executed }, gate);
    }

    private static bool InvalidNetChangeGate(MergeIntoIntegrationResult merge, string sha, BuildTestGateResult gate)
        => merge.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase
            && PreDevelopBuildGate.IsGreen(gate)
            && (gate.Verdict != BuildTestGateVerdict.Ok
                || !string.Equals(gate.TestedSha, sha, StringComparison.OrdinalIgnoreCase));

    private static bool RejectsPreDevelopCandidate(MergeIntoIntegrationResult merge, string sha, BuildTestGateResult gate)
        => !PreDevelopBuildGate.IsGreen(gate) || VerifyDefinitionPolicy.IsMissingDefinition(gate)
            || InvalidNetChangeGate(merge, sha, gate);

    private void SettleGateHandoff(string folder, IntegrationGateJournalEntry? journal,
        RefMutationLeaseService.Lease? lease, string reason)
    {
        if (lease is null || journal is not { Handoff: { } handoff, Owner: { } owner }
            || !RefMutationLeaseService.OwnsHandoff(lease, owner, handoff.RefFence)) return;
        IntegrationHandoffDecisions.Log(_logger, journal, handoff, "release", reason);
        IntegrationGateJournal.RecordHandoff(folder, owner, handoff with { Acknowledged = true });
        RefMutationLeaseService.ReleaseHandoff(lease, owner, handoff.RefFence);
        _interruptedGateRecovery?.ReleaseHandoffEvidence(handoff);
        IntegrationGateJournal.ClearOwned(folder, owner);
    }

    /// <summary>
    /// A push refusal ends this handoff. Recovery uses its recorded status
    /// to settle the same rollback if the process stops. A catalog wait keeps
    /// the delivery queued independently of this handoff. Then the
    /// unpublished merge is rolled back under the rollback obligation and the
    /// handoff is released, so develop stays open for the next delivery. A merge
    /// origin already carries stays. A failed reset keeps the handoff with the
    /// obligation, and recovery repeats the rollback.
    /// </summary>
    private MergeIntoIntegrationResult SettleRefusedHandoffPublication(string repoRoot, string branch,
        string custodyFolder, IntegrationGateJournalEntry custody, RefMutationLeaseService.Lease lease,
        GitPushResult push, MergeIntoIntegrationResult result)
    {
        if (custody is not { Handoff: { } handoff, Owner: { } owner, GatedSha: { } gatedSha }
            || !RefMutationLeaseService.OwnsHandoff(lease, owner, handoff.RefFence))
            return result;
        var failed = handoff with { PublicationFailure = push.Status };
        IntegrationGateJournal.RecordHandoff(custodyFolder, owner, failed);
        AfterHandoffPublicationFailureForTesting?.Invoke();
        var failedCustody = custody with { Handoff = failed };
        var reason = (result.Outcome == MergeIntoIntegrationOutcome.RuntimeCatalogWaiting
            ? "publication-waiting:" : "publication-failed:") + push.Status;
        var released = $"the integration handoff (owner {owner}, fence "
            + $"{handoff.RefFence.ToString(System.Globalization.CultureInfo.InvariantCulture)}) was released.";
        if (!string.Equals(_git.GetBranchTip(repoRoot, _git.IntegrationBaseRef(repoRoot, branch)),
                gatedSha, StringComparison.OrdinalIgnoreCase)
            || _git.CheckPublishedDelivery(repoRoot, branch, gatedSha, exactCommit: true)
                == PublishedDeliveryContainment.Contained)
        {
            SettleGateHandoff(custodyFolder, failedCustody, lease, reason);
            return result with { Error = $"{result.Error} The gated merge is off the lane or already on origin; {released}" };
        }
        IntegrationGateJournal.RequireRollbackOwned(custodyFolder, owner);
        var reset = custody.PreMergeTip is { } anchor
            ? _git.ResetIntegrationBranch(repoRoot, branch, anchor)
            : null;
        if (reset is not { Success: true })
        {
            IntegrationHandoffDecisions.Log(_logger, failedCustody, failed, "keep", reason + ":rollback-failed",
                reset?.Error ?? "missing pre-merge tip");
            return result with
            {
                Error = $"{result.Error} Rolling {branch} back to {Short(custody.PreMergeTip ?? "unknown")} failed "
                    + $"({reset?.Error ?? "missing pre-merge tip"}); the integration handoff (owner {owner}, fence "
                    + $"{handoff.RefFence.ToString(System.Globalization.CultureInfo.InvariantCulture)}) stays held "
                    + "until interrupted-gate recovery completes the rollback.",
            };
        }
        IntegrationGateJournal.CompleteRollbackOwned(custodyFolder, owner);
        SettleGateHandoff(custodyFolder, failedCustody, lease, reason);
        return result with
        {
            Error = $"{result.Error} {branch} was rolled back to {Short(custody.PreMergeTip!)}, nothing was "
                + $"published, and {released}",
        };
    }

    private static BuildTestGateResult UnresolvedPublicationPaths(string sha)
        => new(BuildTestGateVerdict.Fail, null, 0, string.Empty,
            "The pre-develop gate could not derive the exact publication changed-file set.", false, false)
        {
            ExpectedSha = sha,
            FailureKind = BuildTestGateFailureKind.MissingSource,
        };

    private void CompleteGateRollback(string folder, string owner)
    {
        AfterGateRollbackForTesting?.Invoke();
        IntegrationGateJournal.CompleteRollbackOwned(folder, owner);
        if (IntegrationGateJournal.Read(folder)?.Handoff is null)
            IntegrationGateJournal.ClearOwned(folder, owner);
    }

    /// <summary>
    /// Whether this merge may stand on the per-task batch fallback verdict
    /// (AGT-3434). Gathers the marker beside the card and the Git facts for the
    /// pure <see cref="PerTaskGateVerdictReusePolicy"/>.
    /// </summary>
    private PerTaskGateVerdictReuseDecision DecidePerTaskVerdictReuse(
        string repoRoot,
        string integrationBranch,
        string jobFolderPath,
        string gatedSha,
        string? preMergeTip)
    {
        BatchGateOwnership? ownership;
        try { ownership = BatchGateOwnershipStore.Read(jobFolderPath); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: an unreadable batch marker keeps the merge gate");
            ownership = null;
        }
        var resultSha = ownership?.Subject.ResultSha;
        return PerTaskGateVerdictReusePolicy.Decide(new PerTaskGateVerdictReuseInput(
            ownership,
            integrationBranch,
            preMergeTip,
            ReviewSubjectStore.IsValidResultSha(resultSha)
                && _git.IsAncestor(repoRoot, resultSha!, gatedSha),
            ownership?.FallbackCandidateTreeSha is null ? null : _git.GetCommitTree(repoRoot, gatedSha)));
    }

    /// <summary>
    /// Whether this merge may stand on the Remote Review verdict for its tests
    /// and lint (AGT-2839). Gathers the Git facts the pure
    /// <see cref="IntegrationGateReusePolicy"/> needs - is the reviewed delivery
    /// really inside this merge result, was it replayed or conflict-resolved, and
    /// do the integration tip and merged tree match the review proof.
    ///
    /// <para>
    /// Only a plain fresh merge produced by this invocation has a trustworthy
    /// pre-merge anchor. An <c>AlreadyMerged</c> recovery inherits history it
    /// did not create, so it reports no reviewed integration tip and runs in full.
    /// </para>
    /// </summary>
    private IntegrationGateReuseDecision DecideGateReuse(
        string project,
        string repoRoot,
        string integrationBranch,
        string jobFolderPath,
        string gatedSha,
        string? preMergeTip,
        MergeIntoIntegrationResult result, bool compileOnlyRequired = false)
    {
        var review = ReviewVerificationStore.Read(jobFolderPath);
        var replayed = result.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase
                       || result.RebasedCommits.Count > 0;
        var anchored = result.Outcome == MergeIntoIntegrationOutcome.Merged
                       && !string.IsNullOrWhiteSpace(preMergeTip);
        var reviewedSha = review?.ResultSha;
        return IntegrationGateReusePolicy.Decide(new IntegrationGateReuseInput(
            IntegrationGateReusePolicy.IsEnabled(ProjectSettingsFor(project)),
            review,
            integrationBranch,
            anchored ? preMergeTip : null,
            ReviewSubjectStore.IsValidResultSha(reviewedSha)
                && _git.IsAncestor(repoRoot, reviewedSha!, gatedSha),
            replayed,
            _git.GetCommitTree(repoRoot, gatedSha),
            result.ConflictsResolved, compileOnlyRequired));
    }

    /// <summary>
    /// The project's persisted settings, or null when no settings service is
    /// wired (legacy fixtures) or the read fails.
    /// </summary>
    private ProjectSettings? ProjectSettingsFor(string project)
    {
        if (_projectSettings == null) return null;
        try { return _projectSettings.Get(project); }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: project-settings read is best-effort");
            return null;
        }
    }

    /// <summary>
    /// The project's declared build profile, or null when no settings service is
    /// wired (legacy fixtures) or the read fails. A null profile still permits
    /// the convention-derived frontend work-package gate.
    /// </summary>
    private BuildProfile? BuildProfileFor(string project)
    {
        if (_projectSettings == null) return null;
        try { return _projectSettings.Get(project).BuildProfile; }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: build-profile read is best-effort");
            return null;
        }
    }

    private TestExecutionPolicy? TestExecutionFor(string project)
    {
        if (_projectSettings == null) return null;
        try { return _projectSettings.Get(project).TestExecution; }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: test-execution read is best-effort");
            return null;
        }
    }

    /// <summary>
    /// AGT-2843: sizes the pre-develop/pre-main gate budget the same way
    /// <c>ReviewDecisionOrchestrator</c> sizes the post-step gate budget - an
    /// explicit constructor timeout (test/DI injection) wins outright; absent
    /// that, the configured <see cref="GateTimeoutConfigKey"/> wins; absent
    /// that, <see cref="GateRunBudgetPolicy.ResolveSeconds"/> applies the
    /// project's <see cref="ProjectSettings.BuildTestGateTimeoutSeconds"/>
    /// override, or the platform default absent both. Never the old
    /// hard-coded 30-minute/1-hour fallback.
    /// </summary>
    private (TimeSpan Timeout, string Source) ResolveGateTimeout(string project, TimeSpan? explicitTimeout)
    {
        (TimeSpan Timeout, string Source) Cap(TimeSpan requested, string source)
        {
            var capped = BatchIntegrationReservationService.GateBudget(
                requested, _holdsBatchReservation.Value);
            return (capped, capped < requested ? source + ";batch-reservation-cap" : source);
        }
        if (explicitTimeout is { } configured && configured > TimeSpan.Zero)
            return Cap(configured, "explicit-override");

        var configuredSeconds = _configuration?.GetValue<int?>(GateTimeoutConfigKey);
        if (configuredSeconds is { } fromConfig)
            return Cap(TimeSpan.FromSeconds(Math.Max(1, fromConfig)), $"config:{GateTimeoutConfigKey}");

        var projectOverrideSeconds = ProjectGateTimeoutOverrideSecondsFor(project);
        var resolvedSeconds = GateRunBudgetPolicy.ResolveSeconds(projectOverrideSeconds);
        var source = projectOverrideSeconds is not null
            ? "project-override:ProjectSettings.BuildTestGateTimeoutSeconds"
            : "policy-default:GateRunBudgetPolicy";
        return Cap(TimeSpan.FromSeconds(resolvedSeconds), source);
    }

    private TimeSpan ResolveGateInfrastructureTimeout() => TimeSpan.FromSeconds(Math.Max(1,
        _configuration?.GetValue<int?>(GateInfrastructureTimeoutConfigKey) ?? 120));

    /// <summary>
    /// AGT-5337: the one place every integration check request is built. A
    /// check that holds the project reservation (or, with
    /// <paramref name="holdsLane"/>, the merge lock alone) waits at most
    /// <see cref="BatchIntegrationReservationService.IntegrationGateQueueCap"/>
    /// for a gate slot and for the batch lane admission; the queue overrun
    /// then reads as "no free slot", not as a verdict on the code.
    /// </summary>
    private BuildTestGateRequest IntegrationGateRequest(string repoRoot, string sha, string executor,
        string project, string jobId, string? jobFolderPath, string? subjectRef, string? timeoutSource,
        bool? holdsLane = null)
        => new(repoRoot, sha, executor)
        {
            Project = project,
            JobId = jobId,
            Lane = TaskStates.Completed,
            JobFolderPath = jobFolderPath,
            SubjectRef = subjectRef,
            TimeoutBudgetSource = timeoutSource,
            QueueWaitTimeout = holdsLane ?? _holdsBatchReservation.Value
                ? BatchIntegrationReservationService.IntegrationGateQueueCap : null,
            InfrastructureTimeout = ResolveGateInfrastructureTimeout(),
        };

    private int? ProjectGateTimeoutOverrideSecondsFor(string project)
    {
        if (_projectSettings == null) return null;
        try { return _projectSettings.Get(project).BuildTestGateTimeoutSeconds; }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: gate-timeout override read is best-effort");
            return null;
        }
    }

    private async Task<(MergeIntoIntegrationResult Merge, BuildTestGateResult? Gate)> PromoteDevelopToMainAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string repoRoot,
        string workBranch,
        string releaseBranch,
        CancellationToken ct)
    {
        var deliverySha = ReviewSubjectStore.Read(jobFolderPath)?.ResultSha;
        var workLine = _git.IntegrationLineRef(repoRoot, workBranch);
        var releaseLine = _git.IntegrationLineRef(repoRoot, releaseBranch);
        var sourceSha = _git.GetBranchTip(repoRoot, workLine);
        var targetSha = _git.GetBranchTip(repoRoot, releaseLine);
        if (string.IsNullOrWhiteSpace(sourceSha) || string.IsNullOrWhiteSpace(targetSha))
        {
            return (
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    "Could not resolve the exact develop and main SHAs for immediate release integration."),
                null);
        }
        if (!_git.IsAncestor(repoRoot, releaseLine, workLine))
        {
            return (
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.LineageBlocked,
                    "Immediate integration refused to advance main because the develop candidate is not a descendant of main."),
                null);
        }
        if (string.Equals(sourceSha, targetSha, StringComparison.OrdinalIgnoreCase))
        {
            return (
                MergeIntoIntegrationResult.Of(
                    MergeIntoIntegrationOutcome.AlreadyMerged,
                    mergedSha: sourceSha),
                null);
        }
        if (_preMainTestGate is null || _projectSettings is null)
        {
            return (
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.GateUnavailable,
                    "Pre-main test gate is unavailable; refusing to advance main."),
                null);
        }

        var changedPaths = _git.ChangedPathsAgainstMergeBase(repoRoot, releaseLine, workLine);
        BuildTestGateResult gate;
        if (DocsOnlyDeliveryPolicy.IsDocsOnly(changedPaths))
        {
            gate = new BuildTestGateResult(
                BuildTestGateVerdict.Skipped,
                null,
                0,
                string.Empty,
                $"Docs-only develop candidate ({changedPaths!.Count} changed path(s), all documentation/evidence); "
                + "the full-suite release gate is not applicable and main may fast-forward to the exact develop commit.",
                false,
                false)
            {
                ExpectedSha = sourceSha,
                TestedSha = sourceSha,
            };
            IntegrationGateReceipts.Record(jobFolderPath, "pre-main-test-gate", gate, _timeline, deliverySha: deliverySha);
            _logger.LogInformation(
                "merge-into-main develop-candidate docs-only light gate for project={Project} job={JobId} changedPaths={Count}",
                project,
                jobId,
                changedPaths.Count);
        }
        else
        {
            var settings = _projectSettings.Get(project);
            var (preMainTimeout, preMainTimeoutSource) = ResolveGateTimeout(project, _preMainTimeout);
            gate = await _preMainTestGate.RunAsync(
                IntegrationGateRequest(repoRoot, sourceSha, "merge-into-main", project, jobId,
                    jobFolderPath, workBranch, preMainTimeoutSource) with
                {
                    TestExecution = settings.TestExecution,
                    DiffBaseSha = targetSha,
                },
                settings.BuildProfile,
                preMainTimeout,
                ct).ConfigureAwait(false);
            if (gate.FailureKind != BuildTestGateFailureKind.Cancellation)
                IntegrationGateReceipts.Record(jobFolderPath, "pre-main-test-gate", gate, _timeline, deliverySha: deliverySha);
            if (VerifyDefinitionPolicy.IsMissingDefinition(gate))
                return (MissingVerifyDefinition(repoRoot, settings.BuildProfile), gate);
            if (!VerifyDefinitionPolicy.AdmitsMerge(gate))
            {
                return (
                    PreMainGateBlocked(gate,
                        $"Pre-main full suite blocked the develop-to-main fast-forward: {gate.Reason}"),
                    gate);
            }
        }

        return (
            _git.MergeBranchFastForward(
                repoRoot,
                workBranch,
                releaseBranch,
                sourceSha,
                targetSha),
            gate);
    }

    private async Task<(MergeIntoIntegrationResult Merge, BuildTestGateResult? Gate)> MergeIntoMainAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string developerRoot,
        string repoRoot,
        DeliveryRefResolution delivery,
        string releaseBranch,
        CancellationToken ct)
    {
        var taskBranch = delivery.Ref;
        if (delivery.IsRemote)
        {
            if (!ReviewSubjectStore.IsValidResultSha(delivery.ExpectedResultSha))
            {
                return (
                    MergeIntoIntegrationResult.Failed(
                        AcceptedIntegrationFailureCodes.ReviewSubjectInvalid,
                        $"Remote delivery '{taskBranch}' has no valid fenced result SHA."),
                    null);
            }
            var inspected = _git.InspectRemoteDeliveryCommitRange(
                repoRoot,
                taskBranch,
                delivery.ExpectedResultSha!,
                releaseBranch,
                ct);
            if (!inspected.Success)
            {
                return (
                    MergeIntoIntegrationResult.Of(
                        MergeIntoIntegrationOutcome.NoTaskBranch,
                        error: inspected.Warning),
                    null);
            }
            taskBranch = "origin/" + taskBranch;
        }
        else if (!_git.BranchExists(repoRoot, taskBranch))
        {
            return (
                MergeIntoIntegrationResult.Of(
                    MergeIntoIntegrationOutcome.NoTaskBranch,
                    error: $"Task branch '{taskBranch}' does not exist."),
                null);
        }
        var releaseLine = _git.IntegrationLineRef(repoRoot, releaseBranch);
        if (_git.GetBranchTip(repoRoot, releaseLine) is null)
        {
            return (
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    $"Release branch '{releaseBranch}' does not exist."),
                null);
        }
        if (_git.IsAncestor(repoRoot, taskBranch, releaseLine))
        {
            return (
                MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged),
                null);
        }
        if (_preMainTestGate is null || _projectSettings is null)
        {
            return (
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.GateUnavailable,
                    "Pre-main test gate is unavailable; refusing to advance main."),
                null);
        }

        var sourceSha = _git.GetBranchTip(repoRoot, taskBranch);
        var targetSha = _git.GetBranchTip(repoRoot, releaseLine);
        if (string.IsNullOrWhiteSpace(sourceSha) || string.IsNullOrWhiteSpace(targetSha))
        {
            return (
                MergeIntoIntegrationResult.Failed(
                    AcceptedIntegrationFailureCodes.IntegrationRefUnresolved,
                    "Could not resolve the exact source and main SHAs for the pre-main gate."),
                null);
        }

        // AGT-2417 docs rule: a delivery whose whole diff (against the merge
        // base) is documentation / task evidence cannot change any build or
        // test signal. It skips the full-suite release gate AND the
        // rebased-onto-main requirement and integrates through the same
        // conflict-checked merge the non-release path uses; a real conflict
        // still surfaces honestly. Unknown diffs stay on the strict path.
        var changedPaths = _git.ChangedPathsAgainstMergeBase(repoRoot, releaseLine, taskBranch);
        if (DocsOnlyDeliveryPolicy.IsDocsOnly(changedPaths))
        {
            var lightGate = new BuildTestGateResult(
                BuildTestGateVerdict.Skipped,
                null,
                0,
                string.Empty,
                $"Docs-only delivery ({changedPaths!.Count} changed path(s), all documentation/evidence); " +
                "the full-suite release gate is not applicable and a conflict-checked merge probe integrates directly.",
                false,
                false)
            {
                ExpectedSha = sourceSha,
            };
            IntegrationGateReceipts.Record(jobFolderPath, "pre-main-test-gate", lightGate, _timeline, deliverySha: sourceSha);
            _logger.LogInformation(
                "merge-into-main docs-only light gate for project={Project} job={JobId} changedPaths={Count}",
                project, jobId, changedPaths.Count);
            var docsMerge = delivery.IsRemote
                ? _git.MergeRemoteDeliveryIntoIntegration(
                    repoRoot,
                    delivery.Ref,
                    delivery.ExpectedResultSha ?? string.Empty,
                    releaseBranch,
                    ct, MergeSubjectFor(jobId))
                : _git.MergeBranchIntoIntegration(repoRoot, taskBranch, releaseBranch, ct,
                    MergeSubjectFor(jobId));
            return (docsMerge, lightGate);
        }

        // AGT-3435: a delivery behind the release line is merged, and the full
        // suite runs on that merge result. Main still only advances to a SHA the
        // full suite passed; only a real conflict goes back to the agent.
        if (!_git.IsAncestor(repoRoot, releaseLine, taskBranch))
        {
            return await MergeBehindReleaseLineAsync(
                project, jobId, jobFolderPath, developerRoot, repoRoot, delivery, releaseBranch, ct)
                .ConfigureAwait(false);
        }

        var settings = _projectSettings.Get(project);
        var (preMainTimeout, preMainTimeoutSource) = ResolveGateTimeout(project, _preMainTimeout);
        var gate = await _preMainTestGate.RunAsync(
            IntegrationGateRequest(repoRoot, sourceSha, "merge-into-main", project, jobId,
                jobFolderPath, taskBranch, preMainTimeoutSource) with
            {
                TestExecution = settings.TestExecution,
            },
            settings.BuildProfile,
            preMainTimeout,
            ct).ConfigureAwait(false);
        if (gate.FailureKind != BuildTestGateFailureKind.Cancellation)
            IntegrationGateReceipts.Record(jobFolderPath, "pre-main-test-gate", gate, _timeline, deliverySha: sourceSha);

        // AGT-3428: no gate ran, so this is neither a red gate nor something the
        // gate failure router can classify. Only a declared empty definition
        // lets a not-applicable gate through.
        if (VerifyDefinitionPolicy.IsMissingDefinition(gate))
            return (MissingVerifyDefinition(repoRoot, settings.BuildProfile), gate);
        if (!VerifyDefinitionPolicy.AdmitsMerge(gate))
        {
            return (PreMainGateBlocked(gate, $"Pre-main full suite blocked the merge: {gate.Reason}"), gate);
        }

        var merge = _git.MergeBranchFastForward(
            repoRoot,
            taskBranch,
            releaseBranch,
            sourceSha,
            targetSha);
        return (merge, gate);
    }

    /// <summary>
    /// The refusal of a merge the pre-main full suite did not admit. AGT-3792:
    /// a gate environment failure, the gate transport included, carries the
    /// same outcome as on the develop line, so the gate-environment retry and
    /// the transport recovery read every gate path alike instead of an Error.
    /// </summary>
    internal static MergeIntoIntegrationResult PreMainGateBlocked(BuildTestGateResult gate, string error)
        => gate.ProjectDefinitionIncompatible
            ? MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible, error)
            : gate.FailureKind == BuildTestGateFailureKind.Environment
            ? MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.GateEnvironmentFailure, error: error)
            : MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.BuildGateFailed, error);

    /// <summary>
    /// The typed refusal of a delivery that no check could verify because the
    /// repository defines no verify commands (AGT-3428).
    /// </summary>
    private static MergeIntoIntegrationResult MissingVerifyDefinition(
        string repoRoot, BuildProfile? profile, string? mergedSha = null)
        => MergeIntoIntegrationResult.Failed(
            AcceptedIntegrationFailureCodes.VerifyDefinitionMissing,
            VerifyDefinitionPolicy.Inspect(repoRoot, profile).Message
            ?? VerifyDefinitionPolicy.Message(VerifyDefinitionPolicy.ExampleFor(repoRoot)),
            mergedSha);

    private static bool IsReleaseBranch(string branch)
        => string.Equals(branch, "main", StringComparison.OrdinalIgnoreCase);

    private bool HasDevelopLine(string repoRoot)
        => string.Equals(
            _git.ResolveIntegrationBranch(repoRoot, "develop"),
            "develop",
            StringComparison.OrdinalIgnoreCase);

    private sealed record LineageAdvanceResult(
        MergeIntoIntegrationResult Merge,
        BuildTestGateResult? PreMainGate,
        BuildTestGateResult? PreDevelopGate,
        string? PushBranch,
        string? ApprovedPushSha,
        bool MechanicalAttributionHandled);

    /// <summary>
    /// Restores unpublished local tips after publication was refused or a gate
    /// result became stale. A stale result preserves only exact published commits.
    /// </summary>
    private MergeIntoIntegrationResult RollBackSupersededPublication(
        string repoRoot,
        IReadOnlyDictionary<string, string> anchors,
        out bool rolledBack,
        bool preservePublishedCommits = false,
        string? refusal = null)
    {
        var failures = new List<string>();
        foreach (var (anchoredBranch, anchorSha) in anchors)
        {
            var integrationRef = _git.IntegrationLineRef(repoRoot, anchoredBranch);
            var currentSha = _git.GetBranchTip(repoRoot, integrationRef);
            if (string.Equals(currentSha, anchorSha, StringComparison.OrdinalIgnoreCase))
                continue;
            if (preservePublishedCommits && currentSha is not null
                && _git.CheckPublishedDelivery(repoRoot, anchoredBranch, currentSha,
                    exactCommit: true) == PublishedDeliveryContainment.Contained)
                continue;
            var reset = _git.ResetIntegrationBranch(repoRoot, anchoredBranch, anchorSha);
            if (!reset.Success) failures.Add($"{anchoredBranch}: {reset.Error ?? "reset failed"}");
        }
        rolledBack = failures.Count == 0;
        var reason = refusal ?? $"{SupersededReviewGenerationError}: a successor review owns the task";
        return MergeIntoIntegrationResult.Of(
            MergeIntoIntegrationOutcome.Error,
            error: failures.Count == 0
                ? $"{reason}; the unpublished merge was rolled back and nothing was pushed."
                : $"{reason} and the unpublished merge rollback failed ({string.Join("; ", failures)}); manual repair is required.");
    }

    private MergeIntoIntegrationResult RefuseCompatibilityPublication(string repoRoot,
        IReadOnlyDictionary<string, string> anchors, string status, string? detail)
        => RollBackSupersededPublication(repoRoot, anchors, out _, preservePublishedCommits: true,
            refusal: $"Publication refused ({status}). {detail?.TrimEnd('.')}") with
        {
            FailureCode = status == AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible
                || status == AcceptedIntegrationFailureCodes.BuildGateFailed
                || status == AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit
                ? status : AcceptedIntegrationFailureCodes.IntegrationPushBlocked,
        };

    private async Task<(string Status, string? Detail)?> CheckLocalMergeDefinitionAsync(string root,
        string target, string? before, string candidate)
    {
        if (_git.HasOriginRemote(root))
        {
            var result = await _git.VerifyRuntimeAssetPublicationAsync(
                root, target, before, candidate, CancellationToken.None).ConfigureAwait(false);
            return result.Allowed ? null : (result.Status, result.Detail);
        }
        var refusal = RepositoryFileCompatibility.LocalDefinitionRefusal(_git, root, candidate);
        if (refusal is null) return null;
        return (ProjectDefinitionIssueText.IsCompatibilityRefusal(refusal)
            ? ProjectDefinitionIssueText.Incompatibility : AcceptedIntegrationFailureCodes.BuildGateFailed, refusal);
    }

    /// <summary>
    /// Enqueues the integration-branch push onto the background
    /// <see cref="IntegrationPushQueue"/> when one is wired (production) and the
    /// push step is enabled for the project. No queue means no offload wiring
    /// (the unit-test fixtures) - <see cref="Run"/> then stays merge-only and a
    /// test drives <see cref="PushIntegrationBranchAsync"/> directly. Never
    /// throws: the merge has already landed and the push is best-effort.
    /// The push worker also releases the result to the developer checkout;
    /// a closed queue leaves that to the restart backstop.
    /// </summary>
    private void MaybeEnqueueIntegrationPush(
        string project, string jobId, string jobFolderPath, string? watchPath, string integrationBranch,
        string? approvedSha,
        string pipelineType)
    {
        if (_pushQueue == null) return;
        if (!IntegrationPushEnabled(project, pipelineType))
        {
            _logger.LogInformation(
                "merge-into-develop push disabled for project={Project} job={JobId}; leaving origin unchanged",
                project, jobId);
            return;
        }
        var reservationRepo = _git.ResolveRepoRootForWatchPath(watchPath)
            ?? (string.IsNullOrWhiteSpace(watchPath) ? null : watchPath);
        if (_batchReservations is not null && !string.IsNullOrWhiteSpace(reservationRepo)
            && !IsDocumentationDelivery(reservationRepo, integrationBranch,
                ReviewSubjectStore.Read(jobFolderPath)))
            _batchReservations.MarkPushPending(project, jobId, approvedSha,
                jobFolderPath, reservationRepo, integrationBranch, watchPath);

        var sequence = IntegrationLaneEvents.CurrentSequence;
        IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "publication-queued",
            sequence: sequence, receipt: approvedSha);
        var enqueued = _pushQueue.Enqueue(new IntegrationPushRequest(
            project, jobId, jobFolderPath, watchPath, integrationBranch, approvedSha, sequence));
        if (enqueued)
            _logger.LogInformation(
                "merge-into-develop push enqueued for project={Project} job={JobId} branch={Branch} approved={ApprovedSha}",
                project, jobId, integrationBranch, approvedSha ?? "branch-tip");
        else
            _logger.LogWarning(
                "merge-into-develop push enqueue failed (queue closed) for project={Project} job={JobId}",
                project, jobId);
    }

    /// <summary>
    /// True unless the operator disabled the deferred push step for this project
    /// (<see cref="PipelineCatalogue.MergeIntoDevelopPushStepId"/>, default on).
    /// A missing settings service (legacy fixtures) defaults to on.
    /// </summary>
    private bool IntegrationPushEnabled(string project, string pipelineType)
    {
        if (_projectSettings == null) return true;
        try
        {
            var settings = PipelineTypeSettings.ForType(_projectSettings.Get(project), pipelineType);
            return PipelineStepConfigResolver.IsEnabled(settings, PipelineCatalogue.MergeIntoDevelopPushStepId);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: push-enabled read is best-effort; default on");
            return true;
        }
    }

    private bool PublishWithinGate(string project, string pipelineType, string repoRoot, string branch,
        bool includeRelease = false)
        => _pushQueue is not null
           && _batchReservations is not null
           && _refMutationLeases is not null
           && (includeRelease || !IsReleaseBranch(branch))
           && _git.HasOriginRemote(repoRoot)
           && IntegrationPushEnabled(project, pipelineType);

    /// <summary>
    /// Start-up repairs close integration and push admission until they end
    /// (AGT-4115, AGT-4239). A caller that has to wait says why, once, in the
    /// log and on the card's integration lane, then proceeds when it opens.
    /// </summary>
    private async Task WaitForStartupAdmissionAsync(StartupAdmission admission, string project, string jobId,
        string jobFolderPath, string? repoRoot, string integrationBranch, CancellationToken ct)
    {
        var operation = admission == StartupAdmission.Push ? "push" : "integration";
        if (_startupRepairs?.WaitingReason(admission) is { } repairReason)
            await WaitVisiblyAsync(operation, repairReason, project, jobId, jobFolderPath,
                () => _startupRepairs.WaitAsync(admission, ct)).ConfigureAwait(false);
        if (_interruptedGateRecovery is null) return;
        var branch = string.IsNullOrWhiteSpace(repoRoot) ? null
            : _git.ResolveIntegrationBranch(repoRoot, integrationBranch);
        var status = string.IsNullOrWhiteSpace(repoRoot) ? "ready"
            : _interruptedGateRecovery.GetStartupRecoveryStatus(repoRoot, branch);
        if (status == "ready")
        {
            await _interruptedGateRecovery.WaitForStartupRecoveryAsync(repoRoot, ct, branch).ConfigureAwait(false);
            return;
        }
        await WaitVisiblyAsync(operation, "interrupted-integration-repair:" + status, project, jobId, jobFolderPath,
            () => _interruptedGateRecovery.WaitForStartupRecoveryAsync(repoRoot, ct, branch)).ConfigureAwait(false);
    }

    private async Task WaitVisiblyAsync(string operation, string reason, string project, string jobId,
        string jobFolderPath, Func<Task> wait)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogWarning("{Operation}-admission-waiting project={Project} job={JobId} reason={Reason}",
            operation, project, jobId, reason);
        IntegrationLaneEvents.Append(jobFolderPath, project, jobId, operation + "-admission-waiting", reason: reason);
        await wait().ConfigureAwait(false);
        _logger.LogInformation("{Operation}-admission-open project={Project} job={JobId} reason={Reason} waitedMs={WaitedMs}",
            operation, project, jobId, reason, waited.ElapsedMilliseconds);
    }

    /// <summary>
    /// Pushes the integration branch to <c>origin</c> and records the deferred
    /// <see cref="PipelineCatalogue.MergeIntoDevelopPushStepId"/> step outcome.
    /// This is the offloaded body the <see cref="IntegrationPushWorker"/> runs
    /// (and tests drive directly). A transient failure is classified environmental
    /// and retried with backoff per the AGT-1944 taxonomy; once the retry budget
    /// is spent the step is recorded <see cref="PipelineStepStatus.Failed"/>
    /// flagged <c>environmental</c> so a reviewer does not read an infra blip as a
    /// failed change. Never throws (except on cooperative cancellation).
    /// <para>
    /// <paramref name="approvedSha"/> is the merge result the gate released. It is
    /// what gets pushed, so nothing that landed on the integration branch after
    /// the approval rides along. Omitting it keeps the historical branch-tip push
    /// only for legacy fixture callers; the durable restart backstop reads the
    /// exact approval from the passed merge step.
    /// </para>
    /// </summary>
    public async Task<GitPushResult> PushIntegrationBranchAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string integrationBranch,
        CancellationToken ct = default,
        string? approvedSha = null,
        long? deliverySequence = null)
    {
        deliverySequence ??= IntegrationLaneEvents.PublicationSequence(jobFolderPath, approvedSha);
        var reservationRepo = _git.ResolveRepoRootForWatchPath(watchPath)
            ?? (string.IsNullOrWhiteSpace(watchPath) ? null : watchPath);
        await WaitForStartupAdmissionAsync(StartupAdmission.Push, project, jobId, jobFolderPath,
            reservationRepo, integrationBranch, ct).ConfigureAwait(false);
        using var batchReservation = _batchReservations is null
            || string.IsNullOrWhiteSpace(reservationRepo)
            || IsDocumentationDelivery(reservationRepo, integrationBranch,
                ReviewSubjectStore.Read(jobFolderPath))
            ? null
            : await _batchReservations.AcquireAsync(project,
                IntegrationReservationKinds.IntegrationPush, jobId, ct).ConfigureAwait(false);
        var publicationWait = System.Diagnostics.Stopwatch.StartNew();
        var pushGate = _pushGates.GetOrAdd(BranchLockKey(project, integrationBranch),
            static _ => new SemaphoreSlim(1, 1));
        await pushGate.WaitAsync(ct);
        try
        {
            var repoRoot = _git.ResolveRepoRootForWatchPath(watchPath)
                ?? (string.IsNullOrWhiteSpace(watchPath) ? null : watchPath);
            using var refMutationLease = _refMutationLeases is null
                || string.IsNullOrWhiteSpace(repoRoot)
                ? null
                : await _refMutationLeases.AcquireAsync(
                    project, repoRoot, _git.ResolveIntegrationBranch(repoRoot, integrationBranch), ct).ConfigureAwait(false);
            IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "publication-lock-acquired",
                sequence: deliverySequence, publicationLockWaitMs: publicationWait.ElapsedMilliseconds);
            if (!string.IsNullOrWhiteSpace(repoRoot)
                && IsReleaseBranch(integrationBranch)
                && HasDevelopLine(repoRoot))
            {
                // AGT-2688: publish develop first and unconditionally. The
                // lineage guard below only ever decides whether MAIN may
                // follow; it must never gate develop's own push, or origin/develop
                // starves on an unrelated main/develop divergence while the
                // delivery sits merged-but-invisible and acceptance loops
                // forever reading it as still pending.
                var developPush = await PushIntegrationBranchSerializedAsync(
                    project,
                    jobId,
                    jobFolderPath,
                    watchPath,
                    "develop",
                    approvedSha,
                    ct,
                    recordSuccessfulStep: false,
                    deliverySequence: deliverySequence);
                if (!developPush.Success)
                {
                    _batchReservations?.MarkPushVerified(project, jobId, approvedSha);
                    return developPush;
                }

                var decision = ImmediateIntegrationLineagePolicy.Decide(
                    integrationBranch,
                    developAvailable: true,
                    mainIsAncestorOfDevelop: _git.IsAncestor(
                        repoRoot,
                        _git.IntegrationLineRef(repoRoot, integrationBranch),
                        _git.IntegrationLineRef(repoRoot, "develop")));
                if (decision.Mode == ImmediateIntegrationLineageMode.Blocked)
                {
                    var blocked = new GitPushResult(
                        false,
                        approvedSha ?? developPush.Sha,
                        "lineage-blocked",
                        decision.Reason);
                    RecordPushStep(jobFolderPath, project, jobId, blocked, DateTime.UtcNow, environmentalRetries: 0);
                    _batchReservations?.MarkPushVerified(project, jobId, approvedSha);
                    _logger.LogWarning(
                        "merge-into-develop push: develop published to origin but {Branch} is blocked project={Project} job={JobId}; {Reason}",
                        integrationBranch, project, jobId, decision.Reason);
                    return blocked;
                }
            }

            var pushed = await PushIntegrationBranchSerializedAsync(
                project,
                jobId,
                jobFolderPath,
                watchPath,
                integrationBranch,
                approvedSha,
                ct,
                deliverySequence: deliverySequence);
            if (pushed.Success && pushed.Status is ("pushed" or "already-remote"))
            {
                _batchReservations?.MarkPushVerified(project, jobId, approvedSha);
                IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "published",
                    sequence: deliverySequence, outcome: pushed.Status, receipt: pushed.Sha);
            }
            else
                _batchReservations?.MarkPushVerified(project, jobId, approvedSha);
            return pushed;
        }
        finally
        {
            pushGate.Release();
        }
    }

    private async Task<GitPushResult> PushIntegrationBranchSerializedAsync(
        string project,
        string jobId,
        string jobFolderPath,
        string? watchPath,
        string integrationBranch,
        string? approvedSha,
        CancellationToken ct,
        bool recordSuccessfulStep = true,
        string? expectedOrigin = null,
        string? candidateParent = null,
        bool reviewedCatalogWait = false,
        long? deliverySequence = null)
    {
        var startedAt = DateTime.UtcNow;
        var pushTimer = System.Diagnostics.Stopwatch.StartNew();
        GitPushResult result;
        var environmentalRetries = 0;
        string? releaseRoot = null;
        string? releaseBranch = null;
        try
        {
            var repoRoot = _git.ResolveRepoRootForWatchPath(watchPath)
                ?? (string.IsNullOrWhiteSpace(watchPath) ? null : watchPath);
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                result = new GitPushResult(false, string.Empty, "repo-missing", "Could not resolve repository root for the integration push.");
            }
            else
            {
                var branch = _git.ResolveIntegrationBranch(repoRoot, integrationBranch);
                releaseRoot = repoRoot;
                releaseBranch = branch;
                var delivery = ReviewSubjectStore.Read(jobFolderPath);
                while (true)
                {
                    result = await _git.PushIntegrationBranchAsync(repoRoot, branch, ct, approvedSha,
                        expectedOrigin: expectedOrigin, candidateParent: candidateParent,
                        deliveryTaskKey: delivery?.TaskKey, deliveryWatchPath: watchPath,
                        deliveryAttempt: delivery?.RunAttemptId);
                    // A deferred push can reach origin before a restart resets the lane.
                    // Confirm the exact approval without trying to put it back on the lane.
                    if (expectedOrigin is null && candidateParent is null
                        && result.Status == "sha-not-on-branch"
                        && ReviewSubjectStore.IsValidResultSha(approvedSha)
                        && _git.CheckPublishedDelivery(repoRoot, branch, approvedSha!, ct, exactCommit: true)
                            == PublishedDeliveryContainment.Contained)
                        result = new GitPushResult(true, approvedSha!, "already-remote", null);
                    if (result.Success) break;

                    var issue = ClassifyPushFailure(result.Status);
                    if (!PostProcessingOutcomeTaxonomy.IsRetryableEnvironmental(issue)) break;

                    var decision = PostProcessingOutcomeTaxonomy.DecideEnvironmentalRetry(issue, environmentalRetries);
                    if (decision.Action != EnvironmentalRetryAction.RetryWithBackoff) break;

                    environmentalRetries = decision.Attempt;
                    var backoff = _environmentalBackoff(environmentalRetries);
                    _logger.LogWarning(
                        "merge-into-develop push failed (environmental {Status}) project={Project} job={JobId} branch={Branch}; {Reason} (backoff {Backoff})",
                        result.Status, project, jobId, branch, decision.Reason, backoff);
                    if (backoff > TimeSpan.Zero)
                    {
                        try { await Task.Delay(backoff, ct); }
                        catch (OperationCanceledException) { break; }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "merge-into-develop push threw for project={Project} job={JobId}", project, jobId);
            result = new GitPushResult(false, string.Empty, "error", ex.Message);
        }

        if (expectedOrigin is not null && result.Status == "pushed")
            AfterHandoffPushForTesting?.Invoke();
        IntegrationLaneEvents.Append(jobFolderPath, project, jobId, "push-finished",
            sequence: deliverySequence ?? IntegrationLaneEvents.CurrentSequence
                ?? IntegrationLaneEvents.PublicationSequence(jobFolderPath, approvedSha),
            outcome: result.Status, receipt: result.Sha, reason: result.RuntimeCompatibilityDetail,
            stageDurationsMs: new Dictionary<string, long> { ["push"] = pushTimer.ElapsedMilliseconds });
        _logger.LogInformation(
            "merge-into-develop-push project={Project} job={JobId} branch={Branch} status={Status} retries={Retries} runtimeReceipt={RuntimeReceipt} detail={Detail}",
            project, jobId, integrationBranch, result.Status, environmentalRetries, result.RuntimeCompatibilityReceipt,
            result.RuntimeCompatibilityDetail);
        string? releaseWarning = null;
        if (result.Success
            && result.Status is ("pushed" or "already-remote")
            && releaseRoot is not null
            && !string.IsNullOrWhiteSpace(result.Sha))
        {
            // AGT-2996: the only point at which the developer checkout's local
            // branch moves - after the gate passed and origin carries the result.
            try
            {
                var release = _git.ReleaseIntegrationBranchToCheckout(releaseRoot, releaseBranch!, result.Sha);
                if (!release.Success)
                    releaseWarning = release.Error;
            }
            catch (Exception ex)
            {
                releaseWarning = ex.Message;
            }
            if (releaseWarning is not null)
            {
                releaseWarning = $"Origin/{releaseBranch} was pushed to {result.Sha}, but developer checkout "
                    + $"'{releaseRoot}' was not released: {releaseWarning}. Inspect checkout status and use "
                    + $"POST /api/projects/{project}/checkout/sync after resolving its obstacles.";
                _logger.LogInformation("merge-into-develop push: {ReleaseWarning}", releaseWarning);
            }
            ConfirmConflictPush(jobId, watchPath, releaseRoot, releaseBranch!, approvedSha, result.Sha);
            RecordPublishedGate(project, jobId, jobFolderPath, watchPath, releaseRoot, integrationBranch, result.Sha);
            NotifyPublished(new IntegrationPublication(project, integrationBranch, result.Sha, watchPath));
        }
        try
        {
            if (!(reviewedCatalogWait && MonolithTransitionAdapter.PublicationAwaitsCatalog(result.Status))
                && (!result.Success || recordSuccessfulStep || releaseWarning is not null))
            {
                RecordPushStep(jobFolderPath, project, jobId, result, startedAt, environmentalRetries, releaseWarning);
                if (result.RuntimeCompatibilityDetail is not null)
                    RequestIntegrationProjectionRefresh(project, "runtime-compatibility-refusal");
            }
        }
        catch (Exception ex) when (expectedOrigin is null)
        { SilentCatch.Note(ex, "MergeIntoDevelopRunner: push-step recording is best-effort"); }
        if (result.Success) RequestImmediateIntegrationFollowUp(project);
        return result;
    }

    /// <summary>
    /// AGT-2838: a green push means the card's Git-derived integration
    /// projection is stale the instant it lands - without this, the board and
    /// the acceptance rail only notice on their next debounced watch event or
    /// periodic sweep, so an already-integrated card can sit in Human Review
    /// looking unfinished. Primes both the read-side board projection
    /// (<see cref="AgentStudio.Git.GitStateIndexService.RequestRefresh"/>) and an
    /// immediate acceptance-rail pass, which accepts a now-integrated card out
    /// of Human Review and, by leaving a parked lane, clears any parked-blocker
    /// marker the earlier review verdict left on it. Both hooks are optional
    /// (legacy fixtures construct this class without them) and best-effort: a
    /// missed prime still self-heals on the next watch event or periodic sweep.
    /// </summary>
    private void RequestImmediateIntegrationFollowUp(string project)
    {
        RequestIntegrationProjectionRefresh(project, "integration-push");

        if (_acceptanceRail is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _acceptanceRail.RunOnceAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SilentCatch.Note(ex, "MergeIntoDevelopRunner: immediate acceptance-rail pass is best-effort");
            }
        });
    }

    private void RequestIntegrationProjectionRefresh(string project, string trigger)
    {
        try
        {
            _gitStateIndex?.RequestRefresh(project, trigger);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: immediate git-state refresh is best-effort");
        }
    }

    /// <summary>
    /// Maps a failed push status to the AGT-1944 issue kind that drives the
    /// retry / escalation decision. A generic push failure is treated as a
    /// transient environmental fault (network / remote availability) that retries;
    /// a non-fast-forward rejection is a diverged remote - an environmental
    /// blocker a blind retry cannot clear, so it escalates immediately (visible).
    /// Anything else is a non-environmental hard error.
    /// </summary>
    private static RunIssueKind ClassifyPushFailure(string status) => status switch
    {
        "failed" => RunIssueKind.EnvironmentalTransient,
        "remote-rejected" => RunIssueKind.EnvironmentBlocker,
        _ => RunIssueKind.None,
    };

    private void RecordPushStep(
        string jobFolderPath,
        string project,
        string jobId,
        GitPushResult result,
        DateTime startedAt,
        int environmentalRetries,
        string? releaseWarning = null)
    {
        var pipelineRecord = _pipelineLog.Read(jobFolderPath)
            ?? _pipelineLog.EnsureRun(jobFolderPath, PipelineCatalogue.Standard, project, jobId);
        using var pipelineAttempt = _pipelineLog.EnterAttempt(jobFolderPath, pipelineRecord.Attempt);

        var completedAt = DateTime.UtcNow;
        var (status, verdict, reason, summary) = ProjectPush(result, environmentalRetries);
        if (releaseWarning is not null)
        {
            reason = releaseWarning;
            summary = releaseWarning;
        }
        var failure = AcceptedIntegrationFailurePolicy.Classify(status, verdict, reason, summary);
        var previousPush = pipelineRecord.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        var merge = pipelineRecord.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        var missingCatalogAttempts = !result.Success && result.Status == RuntimeAssetPublicationPolicy.EvidenceUnavailable
            && !_git.RuntimeCatalogFileExists()
            ? Math.Clamp((merge?.CompletedAt <= previousPush?.CompletedAt
                ? previousPush?.MissingRuntimeCatalogAttempts : null) ?? 0, 0, 5) + 1
            : (int?)null;

        _pipelineLog.RecordStep(jobFolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
            Kind = StepKind.Tool,
            Status = status,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            DurationMs = (long)(completedAt - startedAt).TotalMilliseconds,
            Verdict = verdict,
            VerdictSummary = summary,
            Reason = reason,
            FailureCode = failure?.Code,
            MissingRuntimeCatalogAttempts = missingCatalogAttempts,
        });
        if (IsRuntimePublicationBlocker(verdict) || IsRuntimePublicationBlocker(previousPush?.Verdict)
            || previousPush?.Verdict == RuntimeAssetPublicationPolicy.CatalogWaiting)
            RefreshRuntimePublicationBlocker(jobFolderPath);
    }

    private static (PipelineStepStatus Status, string? Verdict, string? Reason, string? Summary) ProjectPush(
        GitPushResult result, int environmentalRetries)
    {
        if (result.Success)
        {
            return result.Status switch
            {
                "pushed" => (PipelineStepStatus.Passed, "pushed", $"Pushed integration branch to origin{ShaSuffix(result.Sha)}.", null),
                "already-remote" => (PipelineStepStatus.Passed, "already-remote", "Integration branch already up to date on origin; nothing to push.", null),
                "no-remote" => (PipelineStepStatus.Skipped, "no-remote", "No origin remote configured; nothing to push.", null),
                _ => (PipelineStepStatus.Passed, result.Status, "Integration branch push completed.", null),
            };
        }

        if (string.Equals(result.Status, "lineage-blocked", StringComparison.Ordinal))
        {
            // Develop was published before main was withheld.
            // Keep this terminal verdict so the backstop does not retry main forever.
            return (
                PipelineStepStatus.Failed,
                "lineage-blocked",
                $"Integration push blocked: {result.Error ?? "main is not an ancestor of develop yet."}",
                null);
        }

        var issue = ClassifyPushFailure(result.Status);
        if (issue == RunIssueKind.EnvironmentBlocker)
        {
            // A non-fast-forward rejection is a genuinely diverged remote, not a
            // transient blip a retry can clear. Distinct verdict from
            // "environmental" so it surfaces as integration-push-blocked instead
            // of reading as an ordinary pending push (AGT-2688).
            return (
                PipelineStepStatus.Failed,
                "push-blocked",
                $"Push of the integration branch to origin was rejected ({result.Status}); the remote has diverged and needs reconciliation.",
                result.Error);
        }

        if (PostProcessingOutcomeTaxonomy.IsEnvironmental(issue))
        {
            // AGT-1944: flag the failure environmental so a reviewer does not read
            // an infra blip as a failed change. Retryable transients reach here
            // only after their retry budget is spent.
            var retried = environmentalRetries > 0
                ? $" after {environmentalRetries} retr{(environmentalRetries == 1 ? "y" : "ies")}"
                : string.Empty;
            return (
                PipelineStepStatus.Failed,
                "environmental",
                $"Push of the integration branch to origin failed{retried} ({result.Status}); flagged environmental (AGT-1944).",
                result.Error);
        }

        if (result.Status == "sha-not-on-branch"
            && AcceptedIntegrationFailurePolicy.DescribeApprovedMergeOffLane(result.Error) is { } offLane)
            return (PipelineStepStatus.Failed, "error", offLane, result.Error);

        if (result.Status is AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible or "ci-review-required" or "platform-push-required")
            return (PipelineStepStatus.Failed, result.Status, result.Error ?? ProjectDefinitionIssueText.CompatibilityRecovery, null);

        if (result.RuntimeCompatibilityDetail is { } detail)
            return (PipelineStepStatus.Failed, result.Status, $"Publication failed ({result.Status}); {detail}", detail);

        return (PipelineStepStatus.Failed, "error", $"Push of the integration branch to origin failed ({result.Status}).", result.Error);
    }

    private static string ShaSuffix(string? sha) =>
        string.IsNullOrWhiteSpace(sha) ? string.Empty : $" ({Short(sha!)})";

    private void Record(
        string jobFolderPath,
        string project,
        string jobId,
        string integrationBranch,
        MergeIntoIntegrationResult result,
        BuildTestGateResult? preMainResult,
        BuildTestGateResult? preDevelopResult,
        string? approvedPushSha,
        DateTime startedAt,
        int? expectedAttempt = null)
    {
        // Record into the existing run when one is present (the deferred merge
        // step already sits in it as "pending"); only begin a fresh baseline when
        // none exists yet, so RecordStep is never a silent no-op. The merge step
        // only lives in the standard pipeline (the read-only variant drops every
        // git step), so the baseline uses the standard catalogue.
        var pipelineRecord = _pipelineLog.Read(jobFolderPath);
        if (expectedAttempt.HasValue && pipelineRecord?.Attempt != expectedAttempt.Value)
            return;
        pipelineRecord ??= _pipelineLog.EnsureRun(jobFolderPath, PipelineCatalogue.Standard, project, jobId);
        using var pipelineAttempt = _pipelineLog.EnterAttempt(jobFolderPath,
            expectedAttempt ?? pipelineRecord.Attempt);

        var completedAt = DateTime.UtcNow;
        var (status, verdict, reason, summary) = Project(
            result, integrationBranch, preMainResult, preDevelopResult);
        var failure = AcceptedIntegrationFailurePolicy.Classify(
            status,
            verdict,
            reason,
            summary,
            result.FailureCode);

        _pipelineLog.RecordStep(jobFolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            ApprovedIntegrationSha = status == PipelineStepStatus.Passed ? approvedPushSha : null,
            Kind = StepKind.Tool,
            Status = status,
            StartedAt = startedAt,
            CompletedAt = completedAt,
            DurationMs = (long)(completedAt - startedAt).TotalMilliseconds,
            Verdict = verdict,
            VerdictSummary = summary,
            Reason = reason,
            FailureCode = failure?.Code,
            ConflictReport = result.ConflictReport,
            GateVerdictSource = preMainResult?.VerdictSource ?? preDevelopResult?.VerdictSource,
            GateOriginEvidencePath = preMainResult?.OriginEvidencePath ?? preDevelopResult?.OriginEvidencePath,
            GateOriginCompletedAtUtc = preMainResult?.GateCompletedAtUtc ?? preDevelopResult?.GateCompletedAtUtc,
        });
    }

    private static (PipelineStepStatus Status, string? Verdict, string? Reason, string? Summary) Project(
        MergeIntoIntegrationResult result,
        string integrationBranch,
        BuildTestGateResult? preMainResult,
        BuildTestGateResult? preDevelopResult)
    {
        if ((preMainResult ?? preDevelopResult)?.CancellationReason == GateCancellationReasons.Superseded
            && result.FailureCode == AcceptedIntegrationFailureCodes.StaleAttempt)
            return (PipelineStepStatus.Skipped, GateCancellationReasons.Superseded,
                "Gate cancelled: superseded.", null);
        switch (result.Outcome)
        {
            case MergeIntoIntegrationOutcome.Merged:
                var sha = string.IsNullOrWhiteSpace(result.MergedSha)
                    ? string.Empty
                    : $" ({Short(result.MergedSha!)})";
                var fullSuite = preMainResult is null
                    ? string.Empty
                    : " after the mandatory full suite passed";
                var buildGate = preDevelopResult is null
                    ? string.Empty
                    : " after the build gate passed on the merge result";
                return (
                    PipelineStepStatus.Passed,
                    "merged",
                    $"Merged into {integrationBranch}{sha}{fullSuite}{buildGate}.",
                    preMainResult?.Reason ?? preDevelopResult?.Reason);
            case MergeIntoIntegrationOutcome.BlockedFailingArea:
                return (PipelineStepStatus.Pending, "blocked-failing-area", result.Error, result.Error);
            case MergeIntoIntegrationOutcome.RuntimeCatalogWaiting:
            case MergeIntoIntegrationOutcome.RuntimeCatalogTimedOut:
                return (PipelineStepStatus.Pending, RuntimeAssetPublicationPolicy.CatalogWaiting, result.Error, null);
            case MergeIntoIntegrationOutcome.GateFailed:
                return (
                    PipelineStepStatus.Failed,
                    "gate-failed",
                    result.Error ?? $"The build gate blocked the merge into {integrationBranch}.",
                    (preDevelopResult ?? preMainResult)?.Reason);
            case MergeIntoIntegrationOutcome.GateEnvironmentFailure:
                return (
                    PipelineStepStatus.Failed,
                    "gate-environment-failure",
                    result.Error
                        ?? $"The build gate for {integrationBranch} failed before verification reached test discovery.",
                    (preDevelopResult ?? preMainResult)?.Reason);
            case MergeIntoIntegrationOutcome.MergedAfterRebase:
                var replacementCount = result.RebasedCommits.Count;
                var rebaseGate = preDevelopResult is not null
                    ? $" Build gate {preDevelopResult.Verdict} checked the rebased merge result."
                    : preMainResult is not null
                        ? $" Mandatory full suite {preMainResult.Verdict} checked the rebased merge result."
                        : string.Empty;
                return (
                    PipelineStepStatus.Passed,
                    "merged-after-rebase",
                    $"Delivery replayed cleanly onto {integrationBranch} and the rebased result was merged.",
                    $"{replacementCount} commit SHA(s) were superseded.{rebaseGate}");
            case MergeIntoIntegrationOutcome.AlreadyMerged:
                var containedGate = preMainResult ?? preDevelopResult;
                var exactGate = containedGate is null || string.IsNullOrWhiteSpace(result.MergedSha)
                    ? string.Empty
                    : $" Exact build-gate verdict {containedGate.Verdict} exists for {Short(result.MergedSha!)}.";
                return (
                    PipelineStepStatus.Passed,
                    "already-merged",
                    (result.GateSkipReason is null
                        ? $"Task branch already contained in {integrationBranch}; no merge needed."
                        : $"Delivery already contained in {integrationBranch}.")
                    + $"{NoOpNote(result)}{exactGate}",
                    containedGate?.Reason ?? result.GateSkipReason);
            case MergeIntoIntegrationOutcome.AlreadyOnIntegrationBranch:
                var evidence = result.EvidenceShas.Count == 0
                    ? "attributed commits"
                    : string.Join(", ", result.EvidenceShas.Select(Short));
                var directGate = preMainResult ?? preDevelopResult;
                return (
                    PipelineStepStatus.Passed,
                    "already-on-integration-branch",
                    $"No task branch exists; attributed commits are already on {integrationBranch}."
                    + NoOpNote(result)
                    + (directGate is null || string.IsNullOrWhiteSpace(result.MergedSha)
                        ? string.Empty
                        : $" Exact build-gate verdict {directGate.Verdict} exists for {Short(result.MergedSha!)}."),
                    $"Evidence: {evidence}.");
            case MergeIntoIntegrationOutcome.NoTaskBranch:
                return (PipelineStepStatus.Skipped, "no-branch", result.Error ?? "No task branch to merge.", null);
            case MergeIntoIntegrationOutcome.PushedForReview:
                return (
                    PipelineStepStatus.Skipped,
                    "pushed-for-review",
                    result.Error ?? "The configured pull-request strategy did not merge the delivery.",
                    null);
            case MergeIntoIntegrationOutcome.Conflict:
                var files = result.ConflictedFiles is { Count: > 0 }
                    ? string.Join(", ", result.ConflictedFiles)
                    : "unknown files";
                return (
                    PipelineStepStatus.Failed,
                    "conflict",
                    $"Merge conflict in {result.ConflictedFiles?.Count ?? 0} file(s); merge aborted, working tree left clean. Start a steer round to rebase the delivery onto the current integration branch.",
                    $"Conflicted: {files}. Recovery: rebase the delivery onto the current integration branch, resolve the conflicts, and accept again.");
            case MergeIntoIntegrationOutcome.AgentRoundRequired:
                var ambiguousFiles = result.ConflictedFiles is { Count: > 0 }
                    ? string.Join(", ", result.ConflictedFiles)
                    : "none recorded";
                return (
                    PipelineStepStatus.Failed,
                    "agent-round-required",
                    result.Error ?? "Automatic merge and cardinality-preserving rebase paths could not retain unambiguous delivery SHA attribution.",
                    $"A bounded automatic steer round is required. Conflicted files: {ambiguousFiles}.");
            default:
                return (PipelineStepStatus.Failed,
                    result.FailureCode == AcceptedIntegrationFailureCodes.GitCommandTimeout ? "environmental" : "error",
                    result.Error ?? "Merge failed.", null);
        }
    }

    /// <summary>
    /// AGT-3103: names the SHA that proved a no-op integration and says that
    /// nothing was built, tested, or pushed for it.
    /// </summary>
    private static string NoOpNote(MergeIntoIntegrationResult result)
        => string.IsNullOrWhiteSpace(result.ContainmentSha)
            ? string.Empty
            : $" Containment proven by {Short(result.ContainmentSha!)}; no gate ran and nothing was pushed"
              + (result.VerificationPending
                  ? " (integrated-unverified: no gate evidence names a tree that carries the delivery)."
                  : ".");

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    private bool TryResolveDirectDelivery(
        string jobFolderPath,
        string repositoryRoot,
        string integrationBranch,
        out IReadOnlyList<string> evidenceShas)
    {
        evidenceShas = [];
        try
        {
            var path = Path.Combine(jobFolderPath, "task.json");
            if (!File.Exists(path)) return false;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("commits", out var commitsElement)
                || commitsElement.ValueKind != JsonValueKind.Array)
                return false;

            var origin = _git.ReadOriginUrlAt(repositoryRoot);
            var repositoryLabel = RepositoryLabel(origin ?? repositoryRoot);
            var commits = new List<TaskCommitInfo>();
            foreach (var element in commitsElement.EnumerateArray())
            {
                var commit = JsonSerializer.Deserialize<TaskCommitInfo>(
                    element.GetRawText(),
                    TaskJsonFile.ReadOpts);
                if (commit is null
                    || string.IsNullOrWhiteSpace(commit.Sha)
                    || TaskCommitSupersession.IsSuperseded(commit))
                    continue;
                commit = TaskCommitRepository.NormalizeLegacy(commit);
                if (TaskIntegrationStatusService.IsZeroFileLifecycleMarker(commit)
                    && !_git.IsAncestor(repositoryRoot, commit.Sha, integrationBranch))
                    continue;
                if (!string.IsNullOrWhiteSpace(commit.Repository)
                    && !SameRepository(commit.Repository, origin, repositoryLabel))
                    continue;
                commits.Add(commit);
            }

            if (commits.Count == 0) return false;
            var landed = commits.All(commit =>
                _git.IsAncestor(repositoryRoot, commit.Sha, integrationBranch));
            if (!landed) return false;
            evidenceShas = commits.Select(commit => commit.Sha).ToList();
            return true;
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "MergeIntoDevelopRunner: direct-delivery attribution is best-effort");
            return false;
        }
    }

    private static bool SameRepository(string candidate, string? origin, string repositoryLabel)
        => string.Equals(candidate.Trim().TrimEnd('/', '\\'), origin?.Trim().TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase)
            || string.Equals(RepositoryLabel(candidate), repositoryLabel, StringComparison.OrdinalIgnoreCase);

    private static string RepositoryLabel(string value)
    {
        var normalized = value.Trim().TrimEnd('/', '\\');
        var separator = Math.Max(normalized.LastIndexOf('/'), Math.Max(normalized.LastIndexOf('\\'), normalized.LastIndexOf(':')));
        var label = separator < 0 ? normalized : normalized[(separator + 1)..];
        return label.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? label[..^4] : label;
    }
}
