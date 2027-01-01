using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using AgentStudio.Git;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.BatchGate;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Bus;
using HostDiskPressureDecision = AgentStudio.TaskServer.Contracts.HostDiskPressureDecision;
using HostDiskPressureLevel = AgentStudio.TaskServer.Contracts.HostDiskPressureLevel;
using HostDiskPressurePolicy = AgentStudio.TaskServer.Contracts.HostDiskPressurePolicy;
using HostDiskPressureThresholds = AgentStudio.TaskServer.Contracts.HostDiskPressureThresholds;
using HostFilesystemProbes = AgentStudio.TaskServer.Contracts.HostFilesystemProbes;
using IHostFilesystemProbe = AgentStudio.TaskServer.Contracts.IHostFilesystemProbe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentStudio.Gates;

/// <summary>Project-scoped route from settled review to verified batch publication.</summary>
public sealed partial class BatchGatePilotService
{
    private readonly BatchGateStore _store;
    private readonly BatchGateLeaseService _leases;
    private readonly RefMutationLeaseService _refLeases;
    private readonly GitService _git;
    private readonly IBuildTestGateRunner _gate;
    private readonly AttemptAuthorityService _authority;
    private readonly TaskScannerService _scanner;
    private readonly ProjectSettingsService _settings;
    private readonly TaskTransitionService _transitions;
    private readonly TaskMutationService _mutations;
    private readonly HumanReviewEscalation _reviewJournal;
    private readonly RemoteDeliveryIntegrationCoordinator _directIntegration;
    private readonly IntegrationAgentRoundService _agentRounds;
    private readonly ILogger<BatchGatePilotService> _logger;
    private readonly ILoadThrottleGate? _load;
    private readonly TimeProvider _time;
    private readonly BatchGateSnapshotBuilder _snapshots;
    private readonly BatchGateAdvisorService? _advisor;
    private readonly BatchIntegrationReservationService? _reservations;
    private readonly PipelineExecutionLog _pipelineLog;
    private readonly GateSlotUsageTracker? _gateSlots;
    private readonly PipelineHealthDetector? _pipelineHealth;
    private readonly PipelineHealthService? _healthAlerts;
    private readonly ConcurrentDictionary<string, string> _activeBatchGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _runHangs = new(StringComparer.Ordinal);
    // AGT-3864: per parent, the child phases its isolation findings were last derived from.
    private readonly ConcurrentDictionary<string, string> _derivedIsolation = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BatchPhase> _terminalChildPhases = new(StringComparer.Ordinal);
    private readonly IServiceProvider? _services;
    private readonly IConfiguration? _configuration;
    private readonly TimelineLog? _timeline;
    private readonly PostMergeModeService? _postMergeMode;
    private readonly ProjectRegistry? _projectRegistry;
    private readonly ConcurrentDictionary<string, byte> _pushAgeAlerts =
        new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _tick = new(1, 1);
    private readonly Dictionary<string, FallbackFlight> _fallbackFlights = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fallbackClearEjectOnFinish = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _runningStacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _stackGateCancellations =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _startedBatchIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _assemblingBatchIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _runningPreChecks = new(StringComparer.Ordinal);
    private readonly GateQueueStallMonitor _queueStalls;
    private bool _diskCritical;
    private string? _diskPauseReason;
    private readonly IHostFilesystemProbe _diskProbe;
    private DateTimeOffset _nextStorageRetentionAt;
    private readonly GateHostOutageMonitor _hostOutage;

    /// <summary>Coordinator lease renewal cadence; well inside the two-minute grant.</summary>
    internal TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
    internal bool WaitForFlightsInTick { get; set; }
    internal Action? AfterAssemblyForTesting { get; set; }
    internal Action? BeforeFormationAdmissionForTesting { get; set; }
    internal Action? AfterRemotePushForTesting { get; set; }
    internal Action<string>? AfterMemberMoveForTesting { get; set; }
    // AGT-3562: a hold before the reservation that ignores the lease deadline.
    internal Func<BatchGateManifest, Task>? BeforeReservationForTesting { get; set; }
    /// <summary>Runs once the flight was granted its reservation, before the flight records it.</summary>
    internal Func<BatchGateManifest, Task>? AfterReservationForTesting { get; set; }
    // AGT-3755: holds a tick after it took the tick lock.
    internal Func<Task>? DuringTickForTesting { get; set; }

    /// <summary>Per-task gate starts per review generation before GateInfra (D8).</summary>
    internal const int FallbackGateStartBudget = 2;
    internal const int IsolationFlightRetryLimit = 2;
    /// <summary>AGT-3858: trigger and rerun cause of a flaky suspect's same-code re-gate.</summary>
    internal const string FlakySuspectRegateCause = "flaky-suspect-regate:";

    /// <summary>
    /// Identity of this service instance on a charged per-task gate start. A
    /// replacement instance never shares it, so it can tell a start the restart
    /// cut from one this instance spent (AGT-3647).
    /// </summary>
    internal string ServiceInstanceId { get; } = Guid.NewGuid().ToString("N");

    public BatchGatePilotService(ITokenPricing pricing,
        BatchGateStore store, BatchGateLeaseService leases,
        RefMutationLeaseService refLeases, GitService git,
        IBuildTestGateRunner gate, AttemptAuthorityService authority,
        TaskScannerService scanner, ProjectSettingsService settings,
        TaskTransitionService transitions, TaskMutationService mutations,
        HumanReviewEscalation reviewJournal,
        RemoteDeliveryIntegrationCoordinator directIntegration,
        IntegrationAgentRoundService agentRounds,
        ILogger<BatchGatePilotService> logger,
        ILoadThrottleGate? load = null, TimeProvider? timeProvider = null,
        BatchGateAdvisorService? advisor = null,
        BatchIntegrationReservationService? reservations = null,
        PipelineExecutionLog? pipelineLog = null,
        GateSlotUsageTracker? gateSlots = null,
        PipelineHealthDetector? pipelineHealth = null,
        IServiceProvider? services = null, IConfiguration? configuration = null,
        TimelineLog? timeline = null, PostMergeModeService? postMergeMode = null,
        PipelineHealthService? healthAlerts = null, ProjectRegistry? projectRegistry = null)
    {
        _store = store;
        _timeline = timeline;
        _postMergeMode = postMergeMode;
        _projectRegistry = projectRegistry;
        _leases = leases;
        _refLeases = refLeases;
        _git = git;
        _gate = gate;
        _authority = authority;
        _scanner = scanner;
        _settings = settings;
        _transitions = transitions;
        _mutations = mutations;
        _reviewJournal = reviewJournal;
        _directIntegration = directIntegration;
        _agentRounds = agentRounds;
        _logger = logger;
        _load = load;
        _time = timeProvider ?? TimeProvider.System;
        _snapshots = new BatchGateSnapshotBuilder(store, authority, scanner, git, logger);
        _queueStalls = new GateQueueStallMonitor(store, _time);
        // AGT-3792: the installation's one gate host health state, when the host provides it.
        _hostOutage = services?.GetService<GateHostOutageMonitor>() ?? new GateHostOutageMonitor(_time);
        _hostOutage.Ended += OnGateHostOutageEnded;
        _advisor = advisor;
        _reservations = reservations;
        _reservations?.LoadPersistedProjects(_settings.GetAll().Keys);
        _pipelineLog = pipelineLog ?? new PipelineExecutionLog(pricing,
            NullLogger<PipelineExecutionLog>.Instance);
        _gateSlots = gateSlots;
        _pipelineHealth = pipelineHealth;
        _healthAlerts = healthAlerts;
        _services = services;
        _configuration = configuration;
        // AGT-3866: a test host pins the probe; measuring the machine that
        // runs the suite paused every tick once its disk passed 95 %.
        _diskProbe = services?.GetService<IHostFilesystemProbe>() ?? HostFilesystemProbes.Default;
    }

    /// <summary>The file system probe disk admission reads; guard tests assert test hosts pin it.</summary>
    internal IHostFilesystemProbe DiskProbe => _diskProbe;

    public async Task<BatchGatePendingRecord> EnqueueAsync(TaskInfo task, ReviewAttemptDto review,
        RunAttemptDto sourceRun, DateTimeOffset reviewedAtUtc, CancellationToken ct)
    {
        if (!HasAttributedCurrentDelivery(task, sourceRun))
            throw new InvalidOperationException(
                MissingAttributionMessage(task, sourceRun));
        var priorOwnership = BatchGateOwnershipStore.Read(task.FolderPath);
        if (task.State == TaskStates.AutoReview
            && priorOwnership?.ReviewAttemptId == review.AttemptId
            && (priorOwnership.FallbackGateActive || priorOwnership.FallbackTestedSha is not null))
            throw new InvalidOperationException("Per-task fallback is already in progress.");
        if (priorOwnership?.ReviewAttemptId == review.AttemptId
            && _store.ReadPending(review.AttemptId) is { } prior)
            return prior;
        var candidate = BuildPending(task, review, sourceRun, reviewedAtUtc);
        var project = _settings.Get(task.ProjectName);
        var scope = Scope(candidate.Subject);
        var reason = BatchGatePolicy.Exclusion(candidate.Subject with { EnqueueSequence = 1 },
            scope, project.BatchGate);
        if (reason is { } refused)
            throw new BatchAdmissionRefusedException(refused, BatchGatePolicy.AdmissionRefusal(
                refused, review.Subject.Plan?.BuildTestDeferralDisabledReason));
        // The card must fail closed before it becomes visible to the queue.
        await BatchGateOwnershipStore.WriteAsync(task.FolderPath,
            new BatchGateOwnership(review.AttemptId, candidate.Subject), ct).ConfigureAwait(false);
        var pending = _store.Enqueue(candidate);
        await BatchGateOwnershipStore.WriteAsync(task.FolderPath,
            new BatchGateOwnership(review.AttemptId, pending.Subject), ct).ConfigureAwait(false);
        Lane(pending, "enqueued", deliveredAtUtc: pending.Subject.ReviewCompletedAtUtc);
        return pending;
    }

    public async Task RunEmergencyFallbackAsync(TaskInfo task, ReviewAttemptDto review,
        RunAttemptDto sourceRun, DateTimeOffset reviewedAtUtc, CancellationToken ct)
    {
        if (task.State != TaskStates.AutoReview) return;
        var pending = BuildPending(task, review, sourceRun, reviewedAtUtc);
        if (!HasAttributedCurrentDelivery(task, sourceRun))
        {
            await EscalateFallbackAsync(task, pending,
                MissingAttributionMessage(task, sourceRun),
                infrastructure: false, recordInStore: false, ct,
                resolution: "release-unattributed").ConfigureAwait(false);
            return;
        }
        await RunPerTaskFallbackAsync(pending, ct, new PerTaskFallbackCause(
                PerTaskFallbackRules.EmergencyAdmission,
                "batch admission failed when the review settled"), recordInStore: false)
            .ConfigureAwait(false);
    }

    private static bool HasAttributedCurrentDelivery(TaskInfo task, RunAttemptDto sourceRun)
        => sourceRun.ResultEnvelope is { } envelope
           && RemoteCommitAttributionGuard.CoversDelivery(task.Commits, sourceRun.AttemptId, envelope.ResultSha);

    private string MissingAttributionMessage(TaskInfo task, RunAttemptDto sourceRun)
    {
        var subject = ReviewSubjectStore.Read(task.FolderPath);
        var envelope = sourceRun.ResultEnvelope;
        var repo = _git.ResolveRepoRootForWatchPath(task.WatchPath);
        var deliveryRef = subject?.ImmutableResultRef ?? subject?.ResultRef
            ?? envelope?.ImmutableRemoteRef;
        var resultSha = envelope?.ResultSha ?? subject?.ResultSha;
        var missing = new List<string>();
        if (!string.IsNullOrWhiteSpace(repo) && !string.IsNullOrWhiteSpace(deliveryRef)
            && !string.IsNullOrWhiteSpace(resultSha))
        {
            var range = _git.InspectRemoteDeliveryCommitRange(repo, deliveryRef, resultSha,
                subject?.IntegrationBranch ?? task.IntegrationBranch,
                subject?.BaseSha, taskKey: task.Key ?? task.Id);
            if (range.Success)
                missing.AddRange(range.Commits.Where(commit => !task.Commits.Any(recorded =>
                        string.Equals(recorded.Sha, commit.Sha, StringComparison.OrdinalIgnoreCase)
                        && (string.Equals(recorded.RunAttemptId, sourceRun.AttemptId, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(recorded.ResultSha, resultSha, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(recorded.DeliveryAttemptId, sourceRun.AttemptId, StringComparison.OrdinalIgnoreCase))))
                    .Select(commit => $"{commit.ShortSha} ({commit.Subject})"));
        }
        if (missing.Count == 0 && !string.IsNullOrWhiteSpace(resultSha))
            missing.Add(resultSha[..Math.Min(12, resultSha.Length)]);
        if (missing.Count == 0)
            missing.Add("result SHA unavailable");
        return "Commit attribution is missing for this reviewed delivery. "
            + $"Commits missing this delivery's attribution: {string.Join(", ", missing)}. "
            + "The next round must publish task-owned commits that name this card and leave merging develop to the runner. "
            + "The card cannot enter a batch until the result SHA has a commit entry for its run attempt.";
    }

    public void ReportAdmissionFailure(TaskInfo task, ReviewAttemptDto review, string reason)
        => _healthAlerts?.BatchAdmissionFailed(task.ProjectName, task.WatchPath,
            task.Key ?? task.Id, review.AttemptId, reason);

    public void ClearAdmissionFailure(TaskInfo task, ReviewAttemptDto review)
        => _healthAlerts?.BatchAdmissionRecovered(task.ProjectName,
            task.Key ?? task.Id, review.AttemptId);

    public bool IsPerTaskGateRunning(string reviewAttemptId) => FallbackInFlight(reviewAttemptId);

    public bool IsIsolationFlightActive(string parentBatchId)
    {
        return HasLiveFlight(parentBatchId);
    }

    /// <summary>
    /// Records the review-side verification minutes of a settled batch-deferred
    /// review once per review attempt, whatever its outcome. Replays find the
    /// fact and are no-ops; a failed write is logged and never fails settlement.
    /// </summary>
    public bool RecordReviewVerification(string project, ReviewAttemptDto review,
        IReadOnlyList<AgentStudio.TaskServer.Contracts.ReviewCommandEvidenceDto> commands)
    {
        if (review.Subject.Plan?.BuildTestDeferredToBatch != true) return false;
        try
        {
            var minutes = BatchGateReviewVerificationCount.Count(commands);
            return _store.RecordReviewVerification(new BatchGateReviewVerificationFact(
                project, review.TaskKey, review.AttemptId,
                review.TestedResultSha ?? review.Subject.ExpectedResultSha,
                review.Outcome?.ToString() ?? "unknown",
                minutes.CandidateMinutes, minutes.BaselineMinutes,
                minutes.CountedCommands, _time.GetUtcNow()));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "batch-gate-review-verification-record-failed attempt={AttemptId}",
                review.AttemptId);
            return false;
        }
    }

    private BatchGatePendingRecord BuildPending(TaskInfo task, ReviewAttemptDto review,
        RunAttemptDto sourceRun, DateTimeOffset reviewedAtUtc)
    {
        var project = _settings.Get(task.ProjectName);
        if (!HasPerCardModelReview(review.Subject.Plan))
            throw new InvalidDataException("Batch admission requires a passed per-card model review.");
        var repo = _git.ResolveRepoRootForWatchPath(task.WatchPath)
            ?? throw new InvalidDataException("Batch repository is unavailable.");
        var branch = TaskIntegrationBranch.Resolve(task, project.IntegrationBranch);
        var envelope = sourceRun.ResultEnvelope;
        // The result SHA against the fetched integration line: the Studio
        // checkout has neither the local result ref nor a current local branch.
        var changed = BatchGateDeliveryDiff.ChangedPaths(_git, repo, branch,
            envelope?.ResultSha);
        var profile = GateProfile(project.BuildProfile, repo);
        var projection = _authority.GetTaskProjection(AuthorityKey(task));
        var subject = new BatchGateSubject(
            AuthorityKey(task), task.ProjectName, review.RepositoryId, branch,
            "complete-suite", profile, PlatformVersion(),
            envelope?.ImmutableRemoteRef ?? string.Empty,
            envelope?.ResultSha ?? string.Empty,
            sourceRun.AttemptId, sourceRun.AuthorityEpoch,
            sourceRun.LastFence,
            review.TestedResultSha ?? string.Empty,
            envelope is not null && sourceRun.State == AttemptLifecycleState.Completed,
            review.Outcome is ReviewTerminalOutcome.Pass
                or ReviewTerminalOutcome.IntegrationBranchDefect,
            review.Subject.Plan?.BuildTestDeferredToBatch == true,
            projection.CurrentRunAttempt?.AttemptId == sourceRun.AttemptId
                && projection.CurrentReviewAttempt?.AttemptId == review.AttemptId,
            false, null,
            DocsOnlyDeliveryPolicy.IsDocsOnly(changed),
            reviewedAtUtc, 0);
        // The planner may have frozen a docs-only plan, but the immutable
        // result or current generation may have changed before settlement.
        return new BatchGatePendingRecord(
            review.AttemptId, subject, repo, task.WatchPath, task.FolderPath,
            project.IntegrationStrategy, PipelineTypes.Resolve(task), _time.GetUtcNow());
    }

    internal static bool HasPerCardModelReview(AgentStudio.TaskServer.Contracts.ReviewPlanDto? plan)
    {
        if (plan is null) return false;
        var agentAspects = plan.Commands
            .Where(command => AgentStudio.TaskServer.Contracts.ReviewCommandKinds.IsAgent(command.ExecutionKind))
            .Select(command => command.Aspect).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var carried = plan.CarriedVerdicts ?? [];
        var carriedAspects = carried.Select(verdict => verdict.Aspect)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (agentAspects.Count == 0 && carriedAspects.Count == 0) return false;
        var plannedAspects = plan.Commands.Select(command => command.Aspect)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return carried.All(verdict => string.Equals(verdict.Status, "pass", StringComparison.OrdinalIgnoreCase)
                && string.Equals(verdict.Classification, "carried-over", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(verdict.CarriedOverFrom)
                && plan.RequiredAspects.Contains(verdict.Aspect, StringComparer.OrdinalIgnoreCase))
            && plan.RequiredAspects.All(aspect => plannedAspects.Contains(aspect)
                || carriedAspects.Contains(aspect));
    }

    // The attempt authority keys a card by its reference key in the flat task
    // layout (AGT-3048) and by its folder id in the legacy lane layout. Use the
    // first identity the authority knows, as ReviewDecisionOrchestrator does.
    private string AuthorityKey(TaskInfo task)
        => new[] { task.Key, task.TaskKey, task.Id }
               .Where(value => !string.IsNullOrWhiteSpace(value))
               .Distinct(StringComparer.OrdinalIgnoreCase)
               .FirstOrDefault(value => !_authority.GetTaskProjection(value!).LegacyTask)
           ?? task.Key ?? task.Id;

    public BatchGatePilotSnapshot Report(string project)
    {
        var falseCompleted = 0;
        var staleReleased = 0;
        foreach (var pending in _store.ListAllPending().Where(item =>
                     string.Equals(item.Subject.Project, project, StringComparison.Ordinal))
                 .GroupBy(item => item.Subject.TaskKey, StringComparer.Ordinal)
                 .Select(group => group.MaxBy(item => item.Subject.EnqueueSequence)!))
        {
            var task = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath);
            if (task?.State is not (TaskStates.HumanReview or TaskStates.Completed)) continue;
            var projection = _authority.GetTaskProjection(AuthorityKey(task));
            if (projection.CurrentReviewAttempt?.AttemptId != pending.ReviewAttemptId)
                continue;
            try
            {
                var ownership = BatchGateOwnershipStore.Read(task.FolderPath);
                if (ownership is not null
                    && (projection.CurrentRunAttempt?.AttemptId != ownership.Subject.RunAttempt
                        || projection.CurrentReviewAttempt?.AttemptId != ownership.ReviewAttemptId
                        || !string.Equals(projection.CurrentRunAttempt.ResultEnvelope?.ResultSha,
                            ownership.Subject.ResultSha, StringComparison.OrdinalIgnoreCase)
                        || projection.CurrentRunAttempt.ResultEnvelope?.ImmutableRemoteRef
                            != ownership.Subject.ResultRef
                        || projection.CurrentRunAttempt.AuthorityEpoch
                            != ownership.Subject.DeliveryEpoch
                        || projection.CurrentRunAttempt.LastFence
                            != ownership.Subject.FencingToken))
                    staleReleased++;
                if (ownership is null
                    || ownership.ReviewAttemptId != pending.ReviewAttemptId
                    || BatchGateOwnershipStore.ReleaseFailure(
                        ownership, projection, _store, task.FolderPath) is not null)
                {
                    if (task.State == TaskStates.Completed) falseCompleted++;
                }
            }
            catch
            {
                if (task.State == TaskStates.Completed) falseCompleted++;
            }
        }
        return BatchGatePilotSnapshotReader.Read(_store, project,
            falseCompleted, staleReleased) with
        {
            PendingPushWait = CodeBatchEnabled(project)
                ? _reservations?.GetWait(project) : null,
        };
    }

    public bool RequestEject(string project, string taskKey)
        => TryRequestEject(project, taskKey, "operator", "Operator requested eject") is null;

    /// <summary>Returns a refusal sentence, or null when the request is durable.</summary>
    public string? TryRequestEject(string project, string taskKey, string actor, string reason)
    {
        var item = _store.ListPending().FirstOrDefault(item => item.Subject.Project == project
            && item.Subject.TaskKey == taskKey);
        if (item is null) return $"Batch member '{taskKey}' is no longer pending. Refresh the panel to see its outcome.";
        if (BatchGateOwnershipStore.Read(item.JobFolderPath)?.BatchId is { } batchId)
        {
            if (_store.ReadPublication(batchId) is not null)
                return $"Batch {batchId} has already published. Wait for member release, then use the card's next action.";
            var phase = _store.LatestState(batchId).Phase;
            if (phase is BatchPhase.Green or BatchPhase.Publishing)
                return $"Batch {batchId} is {phase.ToString().ToLowerInvariant()}. Publication will release the member; resolve a stalled publication before trying eject again.";
            if (phase == BatchPhase.Red)
            {
                if (IsIsolationFlightActive(batchId))
                    return $"Batch {batchId} is still running red isolation. Wait for isolation to finish, then eject the member.";
            }
            if (phase == BatchPhase.Red && _store.ListManifests().Any(batch =>
                    batch.ParentBatchId == batchId && _store.LatestState(batch.BatchId).Phase
                        is not BatchPhase.Abandoned and not BatchPhase.Published and not BatchPhase.Red))
                return $"Batch {batchId} is isolating its red result. Wait for isolation to finish, then eject the member.";
            if (phase is not BatchPhase.Red and not BatchPhase.Abandoned and not BatchPhase.Paused)
                return $"Batch {batchId} is {phase.ToString().ToLowerInvariant()}. Wait for it to finish or pause before ejecting; resolve the batch gate if it is stuck.";
        }
        _store.RequestEject(project, taskKey, actor, reason);
        return null;
    }

    public void RequestCloseNow(string project) => _store.RequestCloseNow(project);

    /// <summary>
    /// AGT-3207: drops a pending member whose card is already completed or
    /// left Auto Review. It runs under the pass lock, so a forming batch never
    /// takes the member while it is dropped; a member that a formed batch owns
    /// stays with that batch. <paramref name="droppable"/> decides on the
    /// card's lane read from disk under that lock (null when the folder is
    /// gone). Returns false when nothing was dropped.
    /// </summary>
    public bool DropPendingMember(string reviewAttemptId, string reason, Func<string?, bool>? droppable = null)
    {
        if (!_tick.Wait(TimeSpan.FromSeconds(30)))
        {
            _logger.LogInformation("batch-gate-drop-deferred attempt={AttemptId} reason=pilot-pass-running", reviewAttemptId);
            return false;
        }
        try
        {
            var pending = _store.ListPending().FirstOrDefault(item => item.ReviewAttemptId == reviewAttemptId);
            if (pending is null) return false;
            var folder = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath)?.FolderPath ?? pending.JobFolderPath;
            if (BatchGateOwnershipStore.Read(folder)?.BatchId is not null) return false;
            if (droppable is not null && !droppable(Directory.Exists(folder) ? LaneOf(folder) : null)) return false;
            ResolveSuperseded(pending, reason);
            return true;
        }
        finally
        {
            _tick.Release();
        }
    }

    /// <summary>The lane folder a card folder sits in (archive cards may be nested), or null.</summary>
    private static string? LaneOf(string folder)
    {
        for (var directory = Path.GetDirectoryName(folder); directory is not null; directory = Path.GetDirectoryName(directory))
            if (TaskStates.All.FirstOrDefault(state => string.Equals(state, Path.GetFileName(directory),
                    StringComparison.OrdinalIgnoreCase)) is { } lane) return lane;
        return null;
    }

    private readonly BatchGateReadCache _readCache = new();

    public object State(string project, int history = 10)
        => _readCache.Read(_store, Service<GateRunLedger>(), project, history,
            snapshot => ReadState(project, history, snapshot, triage: false));

    internal (object State, GateQueueStallReport QueueStalls) TriageState(string project, int history)
        => _readCache.Read(_store, Service<GateRunLedger>(), project, null,
            snapshot => (ReadState(project, history, snapshot, triage: true), QueueStallReport(project, snapshot)));

    private object ReadState(string project, int history, BatchGateReadSnapshot snapshot, bool triage)
    {
        var now = _time.GetUtcNow();
        var claim = snapshot.LiveFlight(now);
        var claimedBatch = claim is null ? null : snapshot.ClaimManifest;
        var isolationFlights = claimedBatch is null ? null
            : new HashSet<string>([claimedBatch.ParentBatchId ?? claimedBatch.BatchId], StringComparer.Ordinal);
        var settings = _settings.Get(project);
        var options = settings.BatchGate;
        var postMerge = PostMergeModeService.Effective(_postMergeMode, project, settings) == IntegrationTestModes.PostMerge;
        var codeBatchEnabled = options.Enabled && !postMerge && options.EffectiveScope == "code";
        var pushWaits = codeBatchEnabled ? _reservations?.GetWaits(project) : null;
        var publication = Service<TaskIndexCache>()?.GetSnapshotPublication();
        var reviewFixWaits = publication is null
            ? ReviewFixWaits(_scanner.ScanAllJobs(), project)
            : publication.GetOrAddDerived("batch-review-fix:" + project, 1,
                current => ReviewFixWaits(current.Live, project));
        var pending = snapshot.ListPending();
        var slotUsage = _gateSlots is null ? null
            : Service<PullGateStore>() is { } pull
                ? GateCapacityEndpoints.Usage(_gateSlots, pull) : _gateSlots.ReportedOrLocalSnapshot();
        // A read route starts no Git: risk and paths come from the planner tick's cache.
        HashSet<string> activeFallbacks;
        lock (_fallbackFlights) activeFallbacks = _fallbackFlights.Keys.ToHashSet(StringComparer.Ordinal);
        return BatchGateStateSnapshotReader.Read(snapshot, project, options, history,
            triage ? null : _snapshots.Cached(project, pending, snapshot),
            pushWaits?.FirstOrDefault(),
            slotUsage,
            pushWaits,
            now, reviewFixWaits: reviewFixWaits,
            gateCapacity: Service<GateCapacitySettings>()?.Current(), detachedFlights: DetachedFlights(project),
            liveFlight: id => claim is not null && (claim.BatchId == id || claim.BatchId == snapshot.ReadManifest(id).ParentBatchId),
            recoveryStatus: RecoveryStatus, laneIdle: snapshot.LaneIdle(_claimOwner, now),
            activeIsolationFlights: isolationFlights,
            leaseDeadlineDeferredBatchId: LeaseDeadlineDeferred(snapshot.ReadFlightClaim(project) is { } stored ? [stored] : [])(project),
            fallbackWaits: FallbackWaits(project, pending), activePerTaskFlights: activeFallbacks, invariants: LastInvariantReport(project),
            diskPauseReason: _diskPauseReason, configuredGateSlots: ConfiguredGateSlots(),
            reservationWait: codeBatchEnabled ? _reservations?.GetBatchWait(project) : null,
            laneAdmission: Service<BatchLaneAdmission>()?.Snapshot(), postMerge: postMerge,
            settledMember: SettledMembers(snapshot, publication),
            readLedgerDay: Service<GateRunLedger>() is null ? null : snapshot.LedgerRows, triage: triage);
    }

    private static BatchGateReviewFixWait[] ReviewFixWaits(IEnumerable<TaskInfo> tasks, string project)
        => tasks
            .Where(task => string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase)
                && task.State is TaskStates.Ready or TaskStates.Progress)
            .Select(task => (Task: task, Round: ReviewConcernRoundStore.Read(task.FolderPath)))
            .Where(item => item.Round is { StillOpen: true, RoundKind: RunTriggers.ReviewConcern })
            .Select(item => new BatchGateReviewFixWait(item.Task.Key ?? item.Task.Id,
                item.Round!.ReviewAttemptId, item.Round.Used, item.Round.Maximum,
                item.Round.AspectIds)).ToArray();

    private bool CodeBatchEnabled(string project)
    {
        var options = _settings.Get(project).BatchGate;
        return BatchEnabled(project) && options.EffectiveScope == "code";
    }

    /// <summary>
    /// Runs one pilot pass. A call that meets a running pass waits for it and
    /// then runs its own pass, so an explicit tick never returns before the
    /// state it was asked to observe has been processed (AGT-3195).
    /// </summary>
    public Task TickAsync(CancellationToken ct)
        => Stopping ? Task.CompletedTask : TickCoreAsync(ct, replanMovedBase: true);

    private async Task TickCoreAsync(CancellationToken ct, bool replanMovedBase)
    {
        using var work = _scanner.BeginIndexWork("batch-tick");
        var baseMovedDuringPlanning = false;
        await _tick.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DuringTickForTesting is { } hold) await hold().ConfigureAwait(false);
            // AGT-3755: a tick that waited for the lock across host stop ends here.
            _shutdown.Token.ThrowIfCancellationRequested();
            await ProcessInfrastructureRetriesAsync(ct).ConfigureAwait(false);
            // AGT-3563: every later step reads each manifest's phase record.
            ReconcilePhaseRecords();
            SettleCompletedPending();
            // AGT-3568: an intent a dead host left open owns its generations
            // until it completes; nothing may read batch ownership before.
            RecoverFormationIntents();
            // AGT-3569: expire stale durable claims before recovery reads phases.
            ExpireFlightClaims();
            ObserveFallbackFlights();
            // AGT-3792: an unreachable gate host is probed, not run against.
            await ProbeGateHostAsync(ct).ConfigureAwait(false);
            if (_configuration is not null && _time.GetUtcNow() >= _nextStorageRetentionAt)
            {
                _nextStorageRetentionAt = _time.GetUtcNow().AddHours(6);
                try
                {
                    HostStorageRetention.Sweep(_store, _scanner, _time.GetUtcNow(),
                        _configuration.GetValue("DiskPressure:RetentionDays", 14),
                        message => _logger.LogInformation("{RetentionEvent}", message),
                        key =>
                        {
                            var projection = _authority.GetTaskProjection(key);
                            return projection.CurrentRunAttempt?.State is
                                    (AttemptLifecycleState.Pending or AttemptLifecycleState.Leased)
                                || projection.CurrentReviewAttempt?.State is
                                    (AttemptLifecycleState.Pending or AttemptLifecycleState.Leased);
                        });
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    _logger.LogWarning(error, "host-storage-retention-failed");
                }
            }
            if (DiskPressure().Level == HostDiskPressureLevel.Critical)
            {
                ObserveLaneIdle("critical disk pressure pauses the batch gate");
                return;
            }
            var fetchedBases = new Dictionary<(string Repo, string Branch), string?>();
            if (_reservations is not null)
                foreach (var project in _reservations.ProjectsWithPending())
                {
                    try
                    {
                        if (!CodeBatchEnabled(project)) continue;
                        using var grant = _reservations.TryAcquire(project);
                        if (grant is null) continue;
                        _reservations.Reconcile(project,
                            marker => IsStalePush(project, marker, fetchedBases, ct));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex,
                            "batch-gate push reconciliation failed project={Project}", project);
                    }
                    var wait = _reservations.GetWait(project);
                    if (wait is { AgeAlert: true }
                        && _pushAgeAlerts.TryAdd(project + "\n" + wait.JobId
                            + "\n" + wait.ApprovedSha, 0))
                        _logger.LogWarning(
                            "batch-gate push wait exceeded age limit project={Project} job={JobId} approvedSha={ApprovedSha} since={SinceUtc}",
                            project, wait.JobId, wait.ApprovedSha, wait.SinceUtc);
                }
            try { await RecoverGreenBatchesAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // AGT-3647: interrupted batches still return their members below.
                _logger.LogWarning(ex, "batch-gate green batch recovery failed");
            }
            RecoverInterrupted();
            RepairBatchInvariants();
            RepairOrphanedPending();
            foreach (var project in _store.ListPending().Select(item => item.Subject.Project)
                         .Distinct(StringComparer.Ordinal))
                await HandOffProvenRedsAsync(project, ct).ConfigureAwait(false);
            await ResolvePausedAsync(fetchedBases, ct).ConfigureAwait(false);
            await RecoverPublishedAsync(ct).ConfigureAwait(false);
            await RepairPublishedUnattributedAsync(ct).ConfigureAwait(false);
            await ReconcilePassedAutoReviewsAsync(ct).ConfigureAwait(false);
            foreach (var manifest in _store.ListManifests().Where(item =>
                         _store.LatestState(item.BatchId) is
                             { Phase: BatchPhase.Abandoned, Reason: "no-admitted-members" }))
                foreach (var member in manifest.Members)
                {
                    var replay = _store.TryReadReplay(manifest.BatchId, member.TaskKey);
                    if (replay?.Outcome != "conflict") continue;
                    var pending = _store.ListPending().FirstOrDefault(item =>
                        item.Subject.TaskKey == member.TaskKey
                        && item.Subject.RunAttempt == member.RunAttempt);
                    if (pending is not null)
                        await StartConflictRoundAsync(pending, replay).ConfigureAwait(false);
                }
            ReconcileFormedBatches(ct);
            CancelOrphanedStacks();
            ReleaseEjectedTerminalBatches(ct);
            foreach (var item in _store.ListPending().Where(item =>
                         _store.HasEject(item.Subject.Project, item.Subject.TaskKey)
                         && string.IsNullOrWhiteSpace(
                             BatchGateOwnershipStore.Read(item.JobFolderPath)?.BatchId)).ToArray())
                await HandOffEjectedAsync(item, fetchedBases, ct).ConfigureAwait(false);
            var waiting = _store.ListPending();
            foreach (var item in waiting)
            {
                var task = _scanner.FindJob(item.Subject.TaskKey, item.WatchPath);
                if (task?.State == TaskStates.Escalated
                    && File.Exists(Path.Combine(TaskPaths.LogsDir(task.FolderPath),
                        $"batch-fallback-{item.ReviewAttemptId}.json")))
                {
                    _store.ResolvePending(item.ReviewAttemptId, "per-task-gate-red");
                    _store.ClearQueueWait(item.ReviewAttemptId);
                    continue;
                }
                if (task?.State != TaskStates.HumanReview) continue;
                var ownership = BatchGateOwnershipStore.Read(task.FolderPath);
                if (ownership?.ReviewAttemptId == item.ReviewAttemptId
                    && ownership.FallbackIntegrated)
                {
                    _store.ResolvePending(item.ReviewAttemptId,
                        ownership.ContainedInSha is null ? "per-task-gate" : AlreadyIntegratedResolution);
                    _store.ClearQueueWait(item.ReviewAttemptId);
                }
            }
            RestoreQueueWaiters();
            RecoverFallbackHandoffs(ct, fetchedBases);
            // A persisted active per-task marker with no flight in this process
            // is a gate the process lost: it stopped or the gate threw. Resume
            // it on the same immutable subject; exclusion alone would keep the
            // member in AutoReview on every later tick.
            foreach (var item in _store.ListPending().Select(Refresh)
                         .Where(item => item.Subject.ActivePerTaskGate
                             && !FallbackInFlight(item.ReviewAttemptId)).ToArray())
            {
                ct.ThrowIfCancellationRequested();
                ScheduleFallback(item, ct, new PerTaskFallbackCause(PerTaskFallbackRules.InterruptedGate,
                        "a per-task gate marker had no running gate in this process"),
                    containedInSha: PublishedIn(item, fetchedBases, ct, gateInterrupted: true));
            }
            // A newer passed review of the same task supersedes any older
            // pending record. Left in the queue, the older record would share
            // the task key with its replacement and break member selection.
            foreach (var stale in _store.ListPending()
                         .GroupBy(item => item.Subject.TaskKey, StringComparer.Ordinal)
                         .SelectMany(group => group
                             .OrderByDescending(item => item.Subject.EnqueueSequence)
                             .Skip(1))
                         .ToArray())
                ResolveSuperseded(stale, "superseded-by-newer-review");
            // Recover durable formed snapshots before planning. A prior tick may
            // have closed a manifest and exited before its final start sweep.
            StartClosedBatches(ct);
            // Refresh before choosing the scope. A queued subject may have
            // outlived a project gate profile change or a platform upgrade.
            // Grouping on the stored values would exclude it from its own
            // batch on every subsequent tick.
            var isolationRetryMembers = _store.ListPausedManifests()
                .Where(manifest => _store.LatestState(manifest.BatchId).Reason?
                    .StartsWith("isolation flight ", StringComparison.Ordinal) == true)
                .SelectMany(manifest => manifest.Members)
                .Select(member => (member.TaskKey, member.RunAttempt)).ToHashSet();
            var allPendingForPlan = _store.ListPending().Select(Refresh).ToArray();
            waiting = allPendingForPlan
                .Where(item => _snapshots.PendingExclusion(item) is null
                    && !isolationRetryMembers.Contains((item.Subject.TaskKey, item.Subject.RunAttempt))
                    && !HeldOnRedBase(item)).ToArray();
            foreach (var projectPending in allPendingForPlan.GroupBy(item => item.Subject.Project,
                         StringComparer.OrdinalIgnoreCase))
            {
                if (waiting.Any(item => string.Equals(item.Subject.Project, projectPending.Key,
                        StringComparison.OrdinalIgnoreCase))) continue;
                var optionsForProject = _settings.Get(projectPending.Key).BatchGate;
                var excluded = ExcludedMembers(projectPending, optionsForProject);
                if (excluded.Length == 0) continue;
                var previous = _store.LatestPlanDecision(projectPending.Key);
                if (previous is { Decision: "wait" } && previous.ProposedMembers.Count == 0
                    && (previous.ExcludedMembers ?? []).SequenceEqual(excluded)) continue;
                _store.AppendPlanDecision(projectPending.Key, new BatchPlanDecision("wait",
                    "all pending members excluded", null, [], 0, [], ExcludedMembers: excluded));
            }
            ObserveQueueEpisodes(waiting);
            // A running or formed manifest owns its members even if a task's
            // ownership marker is temporarily absent during a lane move.
            var activeMembers = _store.ListRecoverableManifests()
                .SelectMany(manifest => manifest.Members)
                .Select(member => (member.TaskKey, member.RunAttempt))
                .ToHashSet();
            foreach (var group in waiting.GroupBy(item =>
                         (item.Subject.Project, item.Subject.Repository,
                             item.Subject.IntegrationBranch, item.Subject.GateProfileDigest,
                             item.Subject.PlatformVersion, item.RepositoryPath)))
            {
                ct.ThrowIfCancellationRequested();
                var first = group.First();
                var options = _settings.Get(first.Subject.Project).BatchGate;
                if (!BatchEnabled(first.Subject.Project))
                {
                    _store.ClearCloseNow(first.Subject.Project);
                    foreach (var item in group)
                        if (PrepareDisabledFallback(item))
                            ScheduleFallback(item, ct, new PerTaskFallbackCause(PerTaskFallbackRules.BatchDisabled,
                                    "the batch gate is off or the project integrates post-merge"),
                                containedInSha: PublishedIn(Refresh(item), fetchedBases, ct));
                    continue;
                }
                // AGT-3746: no batch forms while the gate host outage holds runs.
                if (_hostOutage.RunsHeld) continue;
                var scope = Scope(first.Subject);
                var lane = (first.RepositoryPath, scope.IntegrationBranch);
                if (!fetchedBases.TryGetValue(lane, out var baseSha))
                {
                    var observation = _git.ObservePublishedIntegrationTip(lane.RepositoryPath, lane.IntegrationBranch, ct, _time);
                    baseSha = observation.Tip;
                    if (observation.Fetched) fetchedBases[lane] = baseSha;
                }
                // AGT-3103: a member the branch already carries (for example
                // one an operator pushed before its review settled) needs no
                // candidate and no per-task gate. It leaves as integrated.
                var contained = baseSha is null
                    ? []
                    : group.Where(item => BatchGatePolicy.LeavesAsIntegrated(item.Subject,
                            resultSha => _git.IsObservedDeliveryPublished(item.RepositoryPath,
                                resultSha, baseSha, publicationBranch: scope.IntegrationBranch)))
                        .ToArray();
                if (contained.Length > 0)
                {
                    var confirmed = FetchBaseOnce(fetchedBases, first.RepositoryPath, scope.IntegrationBranch, ct);
                    if (!string.Equals(confirmed, baseSha, StringComparison.Ordinal))
                    {
                        if (confirmed is not null) baseMovedDuringPlanning = true;
                        continue;
                    }
                    foreach (var item in contained)
                        ScheduleFallback(item, ct, new PerTaskFallbackCause(PerTaskFallbackRules.AlreadyIntegrated,
                            $"the integration branch at {Short(baseSha!)} already contains the result"),
                            containedInSha: baseSha);
                }
                var current = group.Except(contained)
                    .Where(item => ProvenRed(item) is null)
                    .Where(item => !activeMembers.Contains((item.Subject.TaskKey,
                        item.Subject.RunAttempt)))
                    .OrderByDescending(item => baseSha is not null && ProvenGreen(item, baseSha))
                    .ThenBy(item => item.Subject.EnqueueSequence).ToArray();
                // AGT-3466: cards that only wait for their pre-check are batch
                // partners. The planner holds a lone card for them instead of
                // a per-task gate; they are admitted at their deadline at the latest.
                var queuedPartners = 0;
                if (baseSha is not null && options.PreCheckFor(first.Subject.Project))
                {
                    var admitted = new List<BatchGatePendingRecord>();
                    foreach (var item in current)
                    {
                        var verdict = _store.ReadPreCheck(item.Subject.Project, item.Subject.ResultSha,
                            baseSha, item.Subject.GateProfileDigest);
                        var action = BatchGatePreCheckPolicy.Decide(true, verdict?.Outcome,
                            item.EnqueuedAtUtc, _time.GetUtcNow(), options.DeadlineMinutes,
                            BatchGateOwnershipStore.Read(item.JobFolderPath)?.BatchId is not null);
                        if (action == BatchGatePreCheckAction.ReturnToAgent)
                        {
                            SchedulePreCheckRed(item, verdict!, ct);
                            continue;
                        }
                        if (action == BatchGatePreCheckAction.Admit)
                            admitted.Add(item);
                        else
                        {
                            SchedulePreCheck(item, baseSha, ct);
                            if (BatchGatePolicy.Exclusion(item.Subject, scope, options) is null)
                                queuedPartners++;
                        }
                    }
                    current = admitted.ToArray();
                }
                var provenGreenKeys = baseSha is null ? new HashSet<string>(StringComparer.Ordinal)
                    : current.Where(item => ProvenGreen(item, baseSha))
                        .Select(item => item.Subject.TaskKey)
                        .ToHashSet(StringComparer.Ordinal);
                var gateBacklog = GateBacklogged(first.Subject.Project, waiting);
                if (options.EffectiveScope == "documentation")
                    foreach (var item in current.Where(item => !item.Subject.DocumentationOnly
                                 && BatchGateOwnershipStore.Read(item.JobFolderPath)?.BatchId is null))
                        ScheduleFallback(item, ct, new PerTaskFallbackCause(PerTaskFallbackRules.DocumentationScope,
                            "a code delivery under a documentation-only batch scope"));
                if (baseSha is null || current.Length == 0 && queuedPartners == 0) continue;
                if (await PlanScopeFormationAsync(new ScopeFormationFacts(first, ScopeKey(group.Key), scope,
                        baseSha, options, current, queuedPartners, gateBacklog, provenGreenKeys), ct)
                        .ConfigureAwait(false))
                    baseMovedDuringPlanning = true;
            }
            await RepackFormedBatchesAsync(ct).ConfigureAwait(false);
            StartClosedBatches(ct);
            ObserveLaneIdle();
            if (WaitForFlightsInTick)
                await WaitForFlightsAsync(includeFallbacks: true, ct).ConfigureAwait(false);
            RecordInvariants();
        }
        finally
        {
            _tick.Release();
        }
        if (baseMovedDuringPlanning && replanMovedBase)
            await TickCoreAsync(ct, replanMovedBase: false).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until no batch flight, and with <paramref name="includeFallbacks"/>
    /// no per-task fallback flight, is running. Tests use it instead of polling
    /// the state a background flight writes.
    /// </summary>
    internal async Task WaitForFlightsAsync(bool includeFallbacks, CancellationToken ct)
    {
        // A batch can schedule its ejected members only after releasing
        // the project reservation. Observe that second wave as well.
        while (true)
        {
            Task[] batches;
            Task[] stacks;
            Task[] fallbacks = [];
            Task[] preChecks;
            lock (_flights)
                batches = AttachedFlightTasks().Concat(AwaitedFlightExits()).ToArray();
            lock (_runningStacks) stacks = _runningStacks.Values.ToArray();
            lock (_runningPreChecks) preChecks = _runningPreChecks.Values.ToArray();
            if (includeFallbacks)
                lock (_fallbackFlights) fallbacks = _fallbackFlights.Values.Select(flight => flight.Task).ToArray();
            if (batches.Length == 0 && stacks.Length == 0 && fallbacks.Length == 0 && preChecks.Length == 0) return;
            await Task.WhenAll(batches.Concat(stacks).Concat(fallbacks).Concat(preChecks)).WaitAsync(ct).ConfigureAwait(false);
            lock (_flights)
                if (AttachedFlightTasks().Concat(AwaitedFlightExits())
                        .Any(task => !task.IsCompleted)) continue;
            lock (_runningStacks)
                if (_runningStacks.Values.Any(task => !task.IsCompleted)) continue;
            lock (_runningPreChecks)
                if (_runningPreChecks.Values.Any(task => !task.IsCompleted)) continue;
            if (includeFallbacks)
                lock (_fallbackFlights)
                    if (_fallbackFlights.Values.Any(flight => !flight.Task.IsCompleted)) continue;
            return;
        }
    }

    // A manual return from Escalated can leave a passed review in Auto Review
    // after its pending fact was resolved. Re-admit that exact generation.
    private async Task ReconcilePassedAutoReviewsAsync(CancellationToken ct)
    {
        foreach (var task in _scanner.ScanAllJobs().Where(item =>
                     item.State == TaskStates.AutoReview && item.PendingIntent is null))
        {
            ct.ThrowIfCancellationRequested();
            var projection = _authority.GetTaskProjection(AuthorityKey(task));
            if (projection.CurrentReviewAttempt is not { } review
                || projection.CurrentRunAttempt is not { } source
                || !BatchEnabled(task.ProjectName) && !UsesPostMerge(task.ProjectName)
                || source.State != AttemptLifecycleState.Completed
                || review.SourceRunAttemptId != source.AttemptId
                || review.Subject.Plan?.BuildTestDeferredToBatch != true
                || review.Outcome is not (ReviewTerminalOutcome.Pass
                    or ReviewTerminalOutcome.IntegrationBranchDefect)
                || !string.Equals(review.TestedResultSha,
                    source.ResultEnvelope?.ResultSha, StringComparison.OrdinalIgnoreCase)
                || _store.IsQueued(review.AttemptId)) continue;
            // AGT-5487: the card came back after a move took its delivery out of
            // the integration queue, or out of this queue before the handoff.
            var returned = DeliveryLaneRule.LastWithdrawn(task.FolderPath);
            if (!BatchEnabled(task.ProjectName) && !returned
                && _store.ReadPendingOutcome(review.AttemptId) != "superseded") continue;
            var ownership = BatchGateOwnershipStore.Read(task.FolderPath);
            if (returned && ownership?.ReviewAttemptId == review.AttemptId && ownership.BatchId is null)
            {
                BatchGateOwnershipStore.ClearIfReviewAttempt(task.FolderPath, review.AttemptId);
                ownership = null;
            }
            if (ownership?.ReviewAttemptId == review.AttemptId
                && (ownership.BatchId is not null || ownership.FallbackGateActive
                    || ownership.FallbackTestedSha is not null || ownership.FallbackIntegrated))
                continue;
            try
            {
                // A manual return re-admits the same review generation. Its
                // old fallback cause is history, not a new recovery handoff.
                // Clear it before reopening the queue so a crash at that seam
                // cannot restart the failed per-task gate instead of planning.
                _store.ClearFallbackCause(task.ProjectName, review.AttemptId);
                _store.ReopenPending(review.AttemptId);
                await EnqueueAsync(task, review, source, ReviewedAt(review), ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException)
            {
                _logger.LogWarning(ex, "batch-gate-auto-review-readmission-failed task={TaskKey} attempt={AttemptId}",
                    task.Id, review.AttemptId);
            }
        }
    }

    private bool PrepareDisabledFallback(BatchGatePendingRecord pending)
    {
        var task = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath);
        if (task is null) return false;
        var ownership = BatchGateOwnershipStore.Read(task.FolderPath);
        if (ownership?.BatchId is not { } batchId) return true;
        var manifest = _store.ReadManifest(batchId);
        if (_store.ReadPublication(batchId) is not null) return false;
        BatchCoordinatorLease? rollback;
        try { rollback = _leases.TryAcquire(LeaseScope(manifest), "batch-rollback"); }
        catch (IOException) { return false; }
        if (rollback is null) return false;
        try
        {
            // An abandoned batch never changes phase again; it only returns
            // the member its ownership still names.
            if (_store.LatestState(batchId).Phase != BatchPhase.Abandoned)
                State(manifest, BatchPhase.Abandoned, null, rollback.Fence,
                    "abandoned-by-rollback");
            ReturnToPending(manifest);
            return true;
        }
        finally { _leases.Release(rollback); }
    }

    /// <summary>
    /// Abandons batches whose coordinator is gone and returns their members to
    /// planning; an abandoned batch charges no member. AGT-3647: each batch is
    /// recovered on its own, so one unreadable manifest or lease cannot hold
    /// every other batch's members on every tick (batch 9960e7c6, 9 November 2026).
    /// </summary>
    private void RecoverInterrupted()
    {
        // AGT-3864: one listing per tick; each parent takes its children from
        // the index instead of listing every manifest again.
        var manifests = _store.ListManifests();
        var children = manifests.Where(item => item.ParentBatchId is not null)
            .ToLookup(item => item.ParentBatchId!, StringComparer.Ordinal);
        // AGT-3681: the store quarantines an unreadable record; a batch whose
        // own reads still fail is skipped so every other batch recovers.
        foreach (var parent in manifests.Where(item => item.ParentBatchId is null))
        {
            try { DeriveIsolationFindings(parent, children[parent.BatchId], skipSettled: true); }
            catch (BatchGateRecordUnreadableException ex)
            {
                _logger.LogWarning(ex, "batch-recovery-skipped-unreadable batch={BatchId}", parent.BatchId);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
            {
                _logger.LogWarning(ex, "batch-recovery-isolation-findings-failed batch={BatchId}", parent.BatchId);
            }
        }
        // Red is a verdict, but isolation is still work in progress. A restart
        // loses the bisection's in-memory frontier, so close the parent and
        // return every unresolved member to planning as one recovery action.
        // An operator eject releases a red batch itself (ReleaseEjectedTerminalBatches).
        foreach (var parent in manifests.Where(item => item.ParentBatchId is null
                     && _store.LatestState(item.BatchId).Phase == BatchPhase.Red
                     && !item.Members.Any(member => _store.HasEject(item.Scope.Project, member.TaskKey))))
        {
            var waiting = _store.ListPending();
            var hasPendingMember = parent.Members.Any(member => waiting.Any(item =>
                item.Subject.TaskKey == member.TaskKey
                && item.Subject.RunAttempt == member.RunAttempt));
            var findings = _store.ListIsolationFindings(parent.Scope.Project)
                .Where(item => item.ParentBatchId == parent.BatchId).ToArray();
            var allFound = parent.Members.All(member => findings.Any(item =>
                item.TaskKey == member.TaskKey && item.RunAttempt == member.RunAttempt));
            var active = IsIsolationFlightActive(parent.BatchId);
            if (!MonolithTransitionAdapter.BatchEndInterruptedIsolation(true, active,
                    hasPendingMember, allFound)) continue;
            BatchCoordinatorLease? recovery;
            try { recovery = _leases.TryAcquire(LeaseScope(parent), "red-isolation-recovery"); }
            catch (IOException) { continue; }
            if (recovery is null) continue;
            try
            {
                if (_store.LatestState(parent.BatchId).Phase != BatchPhase.Red) continue;
                ReturnToPending(parent);
                State(parent, BatchPhase.Paused, _store.LatestState(parent.BatchId).CandidateSha,
                    recovery.Fence, "isolation interrupted");
                EndInterruptedFlakySuspect(parent);
            }
            finally { _leases.Release(recovery); }
        }
        foreach (var manifest in _store.ListRecoverableManifests())
        {
            try { RecoverInterrupted(manifest); }
            catch (BatchGateRecordUnreadableException ex)
            {
                _logger.LogWarning(ex, "batch-recovery-skipped-unreadable batch={BatchId}", manifest.BatchId);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException
                                           or InvalidOperationException)
            {
                _logger.LogWarning(ex, "batch-recovery-failed batch={BatchId}; other batches continue", manifest.BatchId);
            }
        }
    }

    private void RecoverInterrupted(BatchGateManifest manifest)
    {
        if (_store.LatestState(manifest.BatchId).Phase is BatchPhase.Formed or BatchPhase.Unknown)
            return;
        // The expiry settlement owns this batch until it reaches its typed outcome.
        if (_store.ReadFlightClaim(manifest.Scope.Project) is { End.Settled: false } expired
            && (expired.BatchId == manifest.BatchId || expired.BatchId == manifest.ParentBatchId))
            return;
        BatchCoordinatorLease? recovery;
        try { recovery = _leases.TryAcquire(LeaseScope(manifest), "batch-recovery"); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            RecordRecoveryDelay(manifest, _leases.RecoveryBlocker(LeaseScope(manifest)));
            return;
        }
        if (recovery is null)
        {
            RecordRecoveryDelay(manifest, _leases.RecoveryBlocker(LeaseScope(manifest)));
            return;
        }
        try
        {
            if (_store.LatestState(manifest.BatchId).Phase is BatchPhase.Formed or BatchPhase.Unknown)
                return;
            _recoveryDelays.TryRemove(manifest.BatchId, out _);
            if (manifest.ParentBatchId is { } parentId)
                DeriveIsolationFindings(_store.ReadManifest(parentId));
            State(manifest, BatchPhase.Abandoned, null, recovery.Fence,
                "interrupted before a publishable verdict; reconstruct from the closed snapshot");
            ReturnToPending(manifest);
        }
        finally { _leases.Release(recovery); }
    }

    private void CancelOrphanedStacks()
    {
        foreach (var manifest in _store.ListRecoverableManifests()
                     .Where(item => item.StackedOnBatchId is not null
                         && _store.LatestState(item.BatchId).Phase == BatchPhase.Formed))
        {
            if (PredecessorCanLead(manifest, manifest.StackedOnBatchId!)) continue;
            BatchCoordinatorLease? lease;
            try { lease = _leases.TryAcquire(LeaseScope(manifest), "orphaned-stack-recovery"); }
            catch (IOException) { continue; }
            if (lease is null) continue;
            try
            {
                if (_store.LatestState(manifest.BatchId).Phase != BatchPhase.Formed) continue;
                State(manifest, BatchPhase.Abandoned, null, lease.Fence,
                    "predecessor did not publish");
                ReturnToPending(manifest);
            }
            finally { _leases.Release(lease); }
        }
    }

    internal void ReconcileFormedBatches(CancellationToken ct = default)
    {
        foreach (var manifest in _store.ListRecoverableManifests()
                     .Where(manifest => _store.LatestState(manifest.BatchId).Phase == BatchPhase.Formed))
        {
            ct.ThrowIfCancellationRequested();
            var waiting = _store.ListPending();
            if (FormedExclusions(manifest, waiting).Length == 0) continue;
            var repo = waiting.FirstOrDefault(item => manifest.Members.Any(member =>
                member.TaskKey == item.Subject.TaskKey
                && member.RunAttempt == item.Subject.RunAttempt));
            if (repo is not null)
            {
                var currentBase = _git.FetchBatchIntegrationTip(repo.RepositoryPath,
                    manifest.Scope.IntegrationBranch, ct);
                if (currentBase is not null
                    && !string.Equals(currentBase, manifest.BaseSha,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            BatchCoordinatorLease? lease;
            try { lease = _leases.TryAcquire(LeaseScope(manifest), "formed-batch-replan"); }
            catch (IOException) { continue; }
            if (lease is null) continue;
            try { ReconcileFormedBatch(manifest, lease.Fence); }
            finally { _leases.Release(lease); }
        }
    }

    private bool ReconcileFormedBatch(BatchGateManifest manifest, long fence)
    {
        if (_store.LatestState(manifest.BatchId).Phase != BatchPhase.Formed) return false;
        var exclusions = FormedExclusions(manifest, _store.ListPending());
        if (exclusions.Length == 0) return false;

        // Closed manifests are immutable. Retire this snapshot with a per-member
        // audit reason, then let the normal planner select the eligible survivors.
        ReturnToPending(manifest);
        State(manifest, BatchPhase.Abandoned, null, fence,
            "formed-batch-replanned; removed " + string.Join("; ", exclusions));
        return true;
    }

    private string[] FormedExclusions(BatchGateManifest manifest,
        IReadOnlyList<BatchGatePendingRecord> waiting)
        => manifest.Members.Select(member =>
        {
            var pending = waiting.FirstOrDefault(item => item.Subject.TaskKey == member.TaskKey
                && item.Subject.RunAttempt == member.RunAttempt);
            var reason = pending is null ? "no longer pending" : _snapshots.PendingExclusion(pending);
            return reason is null ? null : $"{member.TaskKey}: {reason}";
        }).OfType<string>().ToArray();

    /// <summary>
    /// Starts formed batches in start-policy order, optionally for one project.
    /// The hosted tick and a finished flight both run this pass, one at a time.
    /// </summary>
    private void StartClosedBatches(CancellationToken ct, string? project = null,
        bool followsCompletedFlight = false)
    {
        lock (_startPass) StartClosedBatchesCore(ct, project, followsCompletedFlight);
    }

    private void StartClosedBatchesCore(CancellationToken ct, string? project,
        bool followsCompletedFlight)
    {
        var waiting = _store.ListPending();
        // AGT-3710: only the head of a project's queue may stack on the running
        // flight, so a younger batch on the running base cannot overtake it.
        var queueHeads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in OrderForStart(_store.ListRecoverableManifests()
                     .Where(manifest => (project is null || string.Equals(manifest.Scope.Project,
                             project, StringComparison.OrdinalIgnoreCase))
                         && _store.LatestState(manifest.BatchId).Phase == BatchPhase.Formed)
                     .ToArray()))
        {
            if (!BatchEnabled(manifest.Scope.Project)) continue;
            var members = manifest.Members.Select(member => waiting.FirstOrDefault(item =>
                item.Subject.TaskKey == member.TaskKey
                && item.Subject.RunAttempt == member.RunAttempt)).ToArray();
            if (members.Any(item => item is null))
            {
                BatchCoordinatorLease? recovery;
                try { recovery = _leases.TryAcquire(LeaseScope(manifest), "formed-batch-recovery"); }
                catch (IOException) { continue; }
                if (recovery is not null)
                {
                    try
                    {
                        if (_store.LatestState(manifest.BatchId).Phase != BatchPhase.Formed)
                            continue;
                        State(manifest, BatchPhase.Abandoned, null,
                            recovery.Fence, "formed-batch-recovery: member no longer pending");
                        ReturnToPending(manifest);
                    }
                    finally { _leases.Release(recovery); }
                }
                continue;
            }
            var current = members.OfType<BatchGatePendingRecord>().ToArray();
            var membersByKey = current.ToDictionary(item => item.Subject.TaskKey,
                StringComparer.Ordinal);
            if (manifest.StackedOnBatchId is not null)
            {
                StartStack(manifest, membersByKey, current[0].RepositoryPath, ct);
                continue;
            }
            var head = queueHeads.Add(manifest.Scope.Project);
            if (head && TryStartStack(manifest, membersByKey, current[0].RepositoryPath, ct))
                continue;
            StartBatch(manifest, membersByKey, current[0].RepositoryPath, ct,
                followsCompletedFlight);
        }
    }

    private void StartBatch(BatchGateManifest manifest,
        IReadOnlyDictionary<string, BatchGatePendingRecord> pending,
        string repo, CancellationToken ct, bool followsCompletedFlight = false)
    {
        if (DiskPressure().Level == HostDiskPressureLevel.Critical) return;
        // A successor has already gated against the predecessor's candidate.
        // Keep later ordinary batches behind it until it publishes or retires.
        // AGT-3569: the durable flight claim decides whether the batch may fly,
        // across processes; this process only keeps a join handle.
        lock (_runningStacks)
        lock (_flights)
        {
            if (_runningStacks.TryGetValue(manifest.Scope.Project, out var stack)
                && !stack.IsCompleted) return;
            // A flight detached at a claim expiry may still be unwinding.
            if (_flights.TryGetValue(manifest.BatchId, out var unwinding)
                && unwinding.Task is { IsCompleted: false }) return;
            if (ClaimFlight(manifest) is not { } claim) return;
            var flight = new BatchFlight(manifest, claim,
                CancellationTokenSource.CreateLinkedTokenSource(ct), followsCompletedFlight);
            flight.Task = Task.Run(() => ExecuteAsync(manifest, pending, repo, ct, flight), ct);
            _flights[manifest.BatchId] = flight;
            _startedBatchIds.Add(manifest.BatchId);
            _deferredForTesting.Remove(manifest.Scope.Project);
            // Not inline: the exit runs after this lock and may start the next batch.
            _flightExits[flight] = flight.Task.ContinueWith(
                done => FinishBatchFlight(flight, done, ct), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private BatchGateScope LeaseScope(BatchGateManifest manifest)
        => manifest.StackedOnBatchId is null ? manifest.Scope
            : manifest.Scope with { GateProfile = manifest.Scope.GateProfile + ":stack:" + manifest.BatchId };

    private bool PredecessorCanLead(BatchGateManifest successor, string predecessorId)
    {
        var predecessor = _store.ReadManifest(predecessorId);
        return BatchStackingPolicy.CanLead(predecessor,
            _store.LatestState(predecessorId), _store.ReadPublication(predecessorId), successor);
    }

    private bool TryStartStack(BatchGateManifest formed,
        IReadOnlyDictionary<string, BatchGatePendingRecord> pending,
        string repo, CancellationToken ct)
    {
        if (_settings.Get(formed.Scope.Project).BatchGate.Stacking != "1") return false;
        if (pending.Count != formed.Members.Count) return false;
        var slots = _gateSlots is null
            ? new GateSlotUsage(1, Math.Max(1, ConfiguredGateSlots()))
            : Service<PullGateStore>() is { } pull
                ? GateCapacityEndpoints.Usage(_gateSlots, pull)
                : _gateSlots.ReportedOrLocalSnapshot();
        if (slots.Total < 2 || slots.Busy >= slots.Total) return false;
        lock (_runningStacks)
            if (_runningStacks.TryGetValue(formed.Scope.Project, out var active)
                && !active.IsCompleted) return false;
        // The predecessor is the batch the project's live flight claim runs.
        if (_store.LiveFlightClaim(formed.Scope.Project, _time.GetUtcNow()) is not { } flying) return false;
        var predecessor = _store.ListRecoverableManifests().FirstOrDefault(item =>
            item.BatchId == flying.BatchId && item.Scope == formed.Scope && item.BaseSha == formed.BaseSha
            && _store.LatestState(item.BatchId).Phase == BatchPhase.Running);
        if (predecessor is null) return false;
        var predicted = _store.LatestState(predecessor.BatchId).CandidateSha;
        if (predicted is null || _store.LatestState(formed.BatchId).Phase != BatchPhase.Formed)
            return false;
        var stacked = formed with
        {
            BatchId = Guid.NewGuid().ToString("N"), BaseSha = predicted,
            MembershipDigest = BatchGatePolicy.MembershipDigest(predicted, formed.Scope, formed.Members),
            ReformedFromBatchId = formed.BatchId, StackedOnBatchId = predecessor.BatchId,
        };
        // AGT-3568: the stacked successor owns the members before the formed batch retires.
        if (CommitIntent(FormationIntent(BatchIntentKind.Replacement, "stack", stacked, pending.Values,
                Retirement(formed, $"stacked as {stacked.BatchId} on {predecessor.BatchId}"))) is not null)
            return false;
        StartStack(stacked, pending, repo, ct);
        return true;
    }

    private void StartStack(BatchGateManifest manifest,
        IReadOnlyDictionary<string, BatchGatePendingRecord> pending,
        string repo, CancellationToken ct)
    {
        if (DiskPressure().Level == HostDiskPressureLevel.Critical) return;
        lock (_runningStacks)
        {
            if (_runningStacks.TryGetValue(manifest.Scope.Project, out var active)
                && !active.IsCompleted) return;
            if (manifest.StackedOnBatchId is not { } predecessor
                || !PredecessorCanLead(manifest, predecessor)) return;
            if (_store.LatestState(predecessor).Phase != BatchPhase.Published
                && _store.LiveFlightClaim(manifest.Scope.Project, _time.GetUtcNow())?.BatchId != predecessor)
                return;
            var flight = Task.Run(() => ExecuteAsync(manifest, pending, repo, ct), ct);
            _runningStacks[manifest.Scope.Project] = flight;
            _startedBatchIds.Add(manifest.BatchId);
            _ = flight.ContinueWith(done =>
            {
                if (done.Exception is { } error)
                    _logger.LogError(error, "batch-stack-flight-failed batch={BatchId}", manifest.BatchId);
                lock (_runningStacks)
                {
                    _startedBatchIds.Remove(manifest.BatchId);
                    if (_runningStacks.TryGetValue(manifest.Scope.Project, out var current)
                        && ReferenceEquals(current, done))
                        _runningStacks.Remove(manifest.Scope.Project);
                }
                _ = ScheduleFollowUpTick();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private bool AnyBatchRunning()
    {
        var now = _time.GetUtcNow();
        return _store.ListFlightClaims().Any(claim =>
            MonolithTransitionAdapter.BatchFlightClaimLive(claim.Facts(now)));
    }

    /// <summary>
    /// AGT-3407: a per-task gate that runs or waits for a slot, and a busy
    /// slot, keep the gate host busy as a running batch does. A process
    /// without a slot tracker counts its configured slots as free.
    /// </summary>
    private bool GateHostIdle()
    {
        int perTaskGates;
        lock (_fallbackFlights) perTaskGates = _fallbackFlights.Values.Count(flight => !flight.Task.IsCompleted);
        var slots = _gateSlots?.Snapshot() ?? new GateSlotUsage(0, Math.Max(1, ConfiguredGateSlots()));
        return MonolithTransitionAdapter.BatchGateHostIdle(_load?.Current.Throttle == false,
            AnyBatchRunning(), perTaskGates, slots.Busy, slots.Total);
    }

    // A pause stops the batch, not its members. Released members already
    // published leave through containment; the rest return to the per-task
    // gate on their unchanged immutable subjects. Members are released before
    // the terminal state is written, so an interruption only repeats the release.
    private async Task ResolvePausedAsync(
        Dictionary<(string Repo, string Branch), string?> fetchedBases,
        CancellationToken ct)
    {
        foreach (var manifest in _store.ListPausedManifests())
        {
            ct.ThrowIfCancellationRequested();
            // Recovery already released these members. Keep the interrupted
            // isolation verdict visible as its terminal state and send each
            // unresolved member through its own gate, as any pause does.
            if (_store.LatestState(manifest.BatchId).Reason == "isolation interrupted")
            {
                EndInterruptedFlakySuspect(manifest);
                ReturnToPending(manifest);
                var cause = new PerTaskFallbackCause(PerTaskFallbackRules.BatchPaused,
                    $"batch {manifest.BatchId} paused: isolation interrupted", manifest.BatchId);
                foreach (var item in _store.ListPending().Where(item => manifest.Members.Any(member =>
                             member.TaskKey == item.Subject.TaskKey && member.RunAttempt == item.Subject.RunAttempt)
                             && BatchGateOwnershipStore.Read(item.JobFolderPath)?.BatchId is null).ToArray())
                {
                    PersistFallbackHandoff(item, cause);
                    var containedInSha = PublishedIn(Refresh(item), fetchedBases, ct,
                        gateInterrupted: !FallbackInFlight(item.ReviewAttemptId));
                    var handoff = ScheduleFallback(item, ct, cause, containedInSha: containedInSha);
                    if (containedInSha is not null) await handoff.ConfigureAwait(false);
                }
                continue;
            }
            BatchCoordinatorLease? lease;
            try { lease = _leases.TryAcquire(LeaseScope(manifest), "batch-pause-fallback"); }
            catch (IOException) { continue; }
            if (lease is null) continue;
            IReadOnlyList<BatchGatePendingRecord> released;
            var ejectedOnly = false;
            PerTaskFallbackCause? pauseCause = null;
            try
            {
                var paused = _store.LatestState(manifest.BatchId);
                if (paused.Phase != BatchPhase.Paused) continue;
                if (paused.Reason?.StartsWith("isolation flight ", StringComparison.Ordinal) == true)
                {
                    var interrupted = _store.ListManifests()
                        .Where(child => child.ParentBatchId == manifest.BatchId && child.Diagnostic
                            && _store.LatestState(child.BatchId).Reason
                                == nameof(BatchGateFailureClass.InfrastructureRed))
                        .MaxBy(child => child.ClosedAtUtc);
                    var retryKeys = interrupted?.Members.Select(member => member.TaskKey)
                        .ToHashSet(StringComparer.Ordinal) ?? [];
                    var members = _store.ListPending().Where(item => retryKeys.Contains(item.Subject.TaskKey)
                        && interrupted!.Members.Any(member => member.RunAttempt == item.Subject.RunAttempt
                            && member.TaskKey == item.Subject.TaskKey))
                        .ToDictionary(item => item.Subject.TaskKey, StringComparer.Ordinal);
                    if (members.Count == 0 || members.Count != retryKeys.Count
                        || members.Values.Any(item => !Refresh(item).Subject.CurrentGeneration))
                    {
                        State(manifest, BatchPhase.Abandoned, paused.CandidateSha,
                            lease.Fence, "isolation retry lost its review generation");
                        ReturnToPending(manifest);
                        foreach (var stale in members.Values.Where(item =>
                                     !Refresh(item).Subject.CurrentGeneration))
                            ResolveSuperseded(stale, "superseded-during-isolation-retry");
                        continue;
                    }
                    foreach (var item in members.Values)
                    {
                        var task = _scanner.FindJob(item.Subject.TaskKey, item.WatchPath);
                        if (task is not null && Refresh(item).Subject.CurrentGeneration)
                            BatchGateOwnershipStore.Write(task.FolderPath,
                                new BatchGateOwnership(item.ReviewAttemptId, item.Subject, manifest.BatchId));
                    }
                    var repo = members.Values.First().RepositoryPath;
                    var replays = manifest.Members.Select(member =>
                        (member.TaskKey, Replay: _store.TryReadReplay(manifest.BatchId, member.TaskKey)))
                        .ToArray();
                    var admitted = replays.Where(item => item.Replay?.Outcome == "admitted")
                        .Select(item => item.TaskKey).ToArray();
                    var ejected = replays.Where(item => item.Replay?.Outcome is "conflict" or "unattributable")
                        .Select(item => item.TaskKey).ToArray();
                    var deferred = replays.Where(item => item.Replay is null)
                        .Select(item => item.TaskKey).ToArray();
                    var candidateSha = paused.CandidateSha
                        ?? _store.ListRuns(manifest.BatchId).LastOrDefault()?.CandidateSha
                        ?? manifest.BaseSha;
                    var assembly = new BatchGateAssembly(manifest.BatchId, manifest.MembershipDigest,
                        BatchGatePolicy.CandidateRef(manifest, lease.Fence), candidateSha,
                        admitted, ejected, deferred, deferred.Length > 0);
                    await IsolateAsync(manifest, assembly, lease, members, repo,
                        new HashSet<string>(StringComparer.Ordinal), ct, retryKeys).ConfigureAwait(false);
                    continue;
                }
                var options = _settings.Get(manifest.Scope.Project).BatchGate;
                if (paused.Reason == "integration-branch-red" && BatchEnabled(manifest.Scope.Project)
                    && (options.EffectiveScope == "code"
                        || manifest.Members.All(member => member.DocumentationOnly)))
                {
                    if (manifest.Members.Any(member =>
                            _store.HasEject(manifest.Scope.Project, member.TaskKey)))
                    {
                        released = ReturnToPending(manifest);
                        State(manifest, BatchPhase.Abandoned, paused.CandidateSha,
                            lease.Fence, "operator eject from held batch");
                        ejectedOnly = true;
                    }
                    else
                    {
                        var pending = _store.ListPending().FirstOrDefault(item =>
                            manifest.Members.Any(member => member.TaskKey == item.Subject.TaskKey
                                && member.RunAttempt == item.Subject.RunAttempt));
                        if (pending is null) continue;
                        var currentBase = FetchBaseOnce(fetchedBases,
                            pending.RepositoryPath, manifest.Scope.IntegrationBranch, ct);
                        if (currentBase is null || string.Equals(currentBase, manifest.BaseSha,
                                StringComparison.OrdinalIgnoreCase))
                            continue;
                        ReturnToPending(manifest);
                        State(manifest, BatchPhase.Abandoned, paused.CandidateSha, lease.Fence,
                            "integration base changed; reconstruct batch");
                        continue;
                    }
                }
                else
                {
                    _logger.LogWarning("batch-gate-paused batch={BatchId} reason={Reason}",
                        manifest.BatchId, paused.Reason);
                    var returned = ReturnToPending(manifest);
                    // A crash during isolation can leave a member on its
                    // queued marker already. It still needs the same durable
                    // fallback handoff as a member just released here.
                    var protectedChildren = _store.ListManifests()
                        .Where(child => child.ParentBatchId == manifest.BatchId
                            && _store.LatestState(child.BatchId).Phase is
                                (BatchPhase.Green or BatchPhase.Publishing or BatchPhase.Published))
                        .SelectMany(child => child.Members.Select(member =>
                            (member.TaskKey, member.RunAttempt))).ToHashSet();
                    released = returned.Concat(_store.ListPending().Where(item =>
                            manifest.Members.Any(member => member.TaskKey == item.Subject.TaskKey
                                && member.RunAttempt == item.Subject.RunAttempt)
                            && !protectedChildren.Contains((item.Subject.TaskKey, item.Subject.RunAttempt))
                            && BatchGateOwnershipStore.Read(MemberFolder(item)) is
                                { BatchId: null, FallbackGateActive: false }))
                        .DistinctBy(item => item.ReviewAttemptId).ToArray();
                    pauseCause = new PerTaskFallbackCause(PerTaskFallbackRules.BatchPaused,
                        $"batch {manifest.BatchId} paused: {paused.Reason}", manifest.BatchId);
                    foreach (var item in released) PersistFallbackHandoff(item, pauseCause);
                    State(manifest, BatchPhase.Abandoned, paused.CandidateSha, lease.Fence,
                        "paused-to-per-task-gate: " + paused.Reason);
                }
            }
            finally { _leases.Release(lease); }
            foreach (var item in released)
                if (!ejectedOnly)
                {
                    var containedInSha = PublishedIn(Refresh(item), fetchedBases, ct,
                        gateInterrupted: !FallbackInFlight(item.ReviewAttemptId));
                    var handoff = ScheduleFallback(item, ct, pauseCause!, containedInSha: containedInSha);
                    if (containedInSha is not null) await handoff.ConfigureAwait(false);
                }
                else if (_store.HasEject(item.Subject.Project, item.Subject.TaskKey))
                    await HandOffEjectedAsync(item, fetchedBases, ct).ConfigureAwait(false);
            if (pauseCause is not null && Service<AgentMessageBusBridge>() is { } bus)
                await bus.EmitBatchPauseHandoffAsync(manifest.Scope.Project, manifest.BatchId,
                    pauseCause.Event, released.Select(item => item.Subject.TaskKey).ToArray(), ct)
                    .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// AGT-3139: the branch tip that already carries the member's result, by
    /// ancestry or as a patch equivalent publication under another SHA. A
    /// fallback handed this SHA leaves through its containment record instead
    /// of a gate and the per-task coordinator.
    /// </summary>
    private string? PublishedIn(BatchGatePendingRecord pending,
        Dictionary<(string Repo, string Branch), string?> fetchedBases,
        CancellationToken ct, bool gateInterrupted = false)
    {
        string? baseSha = null;
        return BatchGatePolicy.LeavesAsIntegrated(pending.Subject, resultSha =>
                (baseSha = FetchBaseOnce(fetchedBases, pending.RepositoryPath,
                    pending.Subject.IntegrationBranch, ct)) is not null
                && _git.IsDeliveryPublished(pending.RepositoryPath, resultSha, baseSha),
            gateInterrupted)
            ? baseSha
            : null;
    }

    // Ejected members skip formation, so check containment before fallback.
    private async Task HandOffEjectedAsync(BatchGatePendingRecord pending,
        Dictionary<(string Repo, string Branch), string?> fetchedBases,
        CancellationToken ct)
    {
        var request = _store.ReadEject(pending.Subject.Project, pending.Subject.TaskKey);
        var containedInSha = PublishedIn(Refresh(pending), fetchedBases, ct,
            gateInterrupted: !FallbackInFlight(pending.ReviewAttemptId));
        var handoff = ScheduleFallback(pending, ct, new PerTaskFallbackCause(PerTaskFallbackRules.OperatorEject,
                request is null ? "an operator ejected the card from the batch queue"
                    : $"{request.Actor} ejected the card: {request.Reason}"), clearEject: true,
            containedInSha: containedInSha);
        if (request is not null) _store.MarkEjectReleased(request);
        if (containedInSha is not null) await handoff.ConfigureAwait(false);
    }

    private void ReleaseEjectedTerminalBatches(CancellationToken ct)
    {
        foreach (var manifest in _store.ListManifests().Where(manifest =>
                     (_store.LatestState(manifest.BatchId).Phase is BatchPhase.Red or BatchPhase.Abandoned)
                     && manifest.Members.Any(member =>
                         _store.HasEject(manifest.Scope.Project, member.TaskKey))))
        {
            ct.ThrowIfCancellationRequested();
            if (_store.ListManifests().Any(child => child.ParentBatchId == manifest.BatchId
                && _store.LatestState(child.BatchId).Phase
                    is not BatchPhase.Abandoned and not BatchPhase.Published and not BatchPhase.Red))
                continue;
            BatchCoordinatorLease? lease;
            try { lease = _leases.TryAcquire(LeaseScope(manifest), "operator-eject-red-batch"); }
            catch (IOException) { continue; }
            if (lease is null) continue;
            try
            {
                var phase = _store.LatestState(manifest.BatchId).Phase;
                if (phase is not BatchPhase.Red and not BatchPhase.Abandoned) continue;
                ReturnToPending(manifest);
                if (phase == BatchPhase.Red)
                    State(manifest, BatchPhase.Abandoned, null, lease.Fence,
                        "operator eject from red batch");
            }
            finally { _leases.Release(lease); }
        }
    }

    private void HandOffPublishedEject(BatchGateManifest manifest, BatchGatePendingRecord pending,
        Dictionary<(string Repo, string Branch), string?> fetchedBases,
        CancellationToken ct)
    {
        var current = Refresh(pending);
        // A conflict or unattributable replay has released this member, even
        // though its durable ownership still names the published batch.
        current = current with { Subject = current.Subject with { OwningBatchId = null } };
        ScheduleFallback(pending, ct, EjectedCause(manifest, pending.Subject.TaskKey),
            containedInSha: PublishedIn(current, fetchedBases, ct,
                gateInterrupted: !FallbackInFlight(pending.ReviewAttemptId)));
    }

    // AGT-3466: the batch event that released an ejected member, for the state.
    private PerTaskFallbackCause EjectedCause(BatchGateManifest manifest, string taskKey)
    {
        if (_store.TryReadReplay(manifest.BatchId, taskKey) is { Outcome: "unattributable" } replay)
            return new(PerTaskFallbackRules.UnattributableReplay,
                $"batch {Short(manifest.BatchId)} could not attribute the replay: {replay.Reason ?? "no commit mapping"}",
                manifest.BatchId);
        var state = _store.LatestState(manifest.BatchId);
        return new(PerTaskFallbackRules.BatchEjected,
            $"batch {Short(manifest.BatchId)} {state.Phase.ToString().ToLowerInvariant()}: "
            + (state.Reason ?? "the member left the batch"), manifest.BatchId);
    }

    private bool HeldOnRedBase(BatchGatePendingRecord pending)
    {
        var batchId = BatchGateOwnershipStore.Read(pending.JobFolderPath)?.BatchId;
        if (batchId is null) return false;
        var state = _store.LatestState(batchId);
        return state.Phase == BatchPhase.Paused
            && state.Reason == "integration-branch-red";
    }

    private string? FetchBaseOnce(
        Dictionary<(string Repo, string Branch), string?> fetchedBases,
        string repo, string branch, CancellationToken ct)
        => FetchBaseOnce(fetchedBases, repo, branch, _git.FetchBatchIntegrationTip, ct);

    internal static string? FetchBaseOnce(
        Dictionary<(string Repo, string Branch), string?> fetchedBases,
        string repo, string branch,
        Func<string, string, CancellationToken, string?> fetch,
        CancellationToken ct)
    {
        var key = (repo, branch);
        if (!fetchedBases.TryGetValue(key, out var sha))
        {
            sha = fetch(repo, branch, ct);
            fetchedBases[key] = sha;
        }
        return sha;
    }

    internal bool IsStalePush(string project, PendingIntegrationPush marker,
        Dictionary<(string Repo, string Branch), string?> fetchedBases,
        CancellationToken ct)
    {
        var task = _scanner.FindJob(marker.JobId, marker.WatchPath);
        // The merge can enqueue its push before the lane leaves Auto Review.
        // Keep that short transition window fenced.
        if (task is null || task.State is not (TaskStates.AutoReview
                or TaskStates.HumanReview or TaskStates.Completed or TaskStates.Archive))
            return true;
        var record = _pipelineLog.Read(task.FolderPath)
            ?? (marker.JobFolderPath is null ? null
                : _pipelineLog.Read(marker.JobFolderPath));
        var merge = record?.Steps.LastOrDefault(step =>
            step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        if (merge?.Status != PipelineStepStatus.Passed
            || !string.Equals(merge.ApprovedIntegrationSha, marker.ApprovedSha,
                StringComparison.OrdinalIgnoreCase))
            return true;
        var push = record?.Steps.LastOrDefault(step =>
            step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        if (push?.StartedAt is { } pushStarted
            && merge.CompletedAt is { } mergeCompleted
            && pushStarted >= mergeCompleted
            && (push.Status is PipelineStepStatus.Passed or PipelineStepStatus.Skipped
                || push.Status == PipelineStepStatus.Failed
                    && push.Verdict is ("push-blocked" or "lineage-blocked")))
            return true;
        var repo = marker.RepositoryPath
            ?? _git.ResolveRepoRootForWatchPath(task.WatchPath);
        var branch = marker.IntegrationBranch
            ?? TaskIntegrationBranch.Resolve(task, _settings.Get(project).IntegrationBranch);
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(branch)
            || string.IsNullOrWhiteSpace(marker.ApprovedSha)) return false;
        var remote = FetchBaseOnce(fetchedBases, repo, branch, ct);
        return remote is not null && _git.IsAncestor(repo, marker.ApprovedSha, remote);
    }

    private IReadOnlyList<BatchGatePendingRecord> ReturnToPending(BatchGateManifest manifest)
    {
        var released = new List<BatchGatePendingRecord>();
        if (manifest.ParentBatchId is { } parentId)
        {
            // A diagnostic child may be abandoned before its red parent has
            // finished isolation. Its cleanup must not release the parent.
            if (_store.LatestState(parentId).Phase == BatchPhase.Red) return released;
            released.AddRange(ReturnToPending(_store.ReadManifest(parentId)));
        }
        // A red parent can be paused while a proven-green child has already
        // entered publication. That child owns its member until its exact-SHA
        // release completes; returning the parent's marker would admit a
        // competing per-task fallback for the same card.
        var publishingChildren = _store.ListManifests()
            .Where(child => child.ParentBatchId == manifest.BatchId
                && (_store.LatestState(child.BatchId).Phase is
                        (BatchPhase.Publishing or BatchPhase.Published)
                    || _store.LatestState(child.BatchId).Phase == BatchPhase.Green
                        && _store.ListRuns(child.BatchId).Any(run =>
                            _store.ReadVerdict(child.BatchId, run.BatchRunId)?.Outcome == "pass")))
            .SelectMany(child => child.Members.Select(member => (member.TaskKey, member.RunAttempt)))
            .ToHashSet();
        foreach (var member in manifest.Members)
        {
            if (publishingChildren.Contains((member.TaskKey, member.RunAttempt))) continue;
            var pending = _store.ListPending().FirstOrDefault(item =>
                item.Subject.TaskKey == member.TaskKey
                && item.Subject.RunAttempt == member.RunAttempt);
            if (pending is null) continue;
            var task = _scanner.FindJob(member.TaskKey, pending.WatchPath);
            if (task is null) continue;
            var ownership = BatchGateOwnershipStore.Read(task.FolderPath);
            if (ownership is not null
                && (ownership.BatchId == manifest.BatchId
                    || manifest.ParentBatchId is not null
                    && ownership.BatchId == manifest.ParentBatchId)
                && ownership.BatchRunId is null)
            {
                BatchGateOwnershipStore.Write(task.FolderPath,
                    new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                        CascadeDeferred: BatchReplayOutcomes.IsDeferred(_store.TryReadReplay(manifest.BatchId,
                            member.TaskKey)?.Outcome)));
                Lane(pending, "requeued", reason: $"batch:{manifest.BatchId}");
                released.Add(pending);
            }
        }
        return released;
    }

    /// <summary>
    /// Runs one batch. An ordinary flight (<paramref name="flight"/> set) holds
    /// the project's durable flight claim (AGT-3569) and renews it beside the
    /// run; a stacked successor runs without one.
    /// </summary>
    private async Task ExecuteAsync(BatchGateManifest manifest,
        IReadOnlyDictionary<string, BatchGatePendingRecord> pending,
        string repo, CancellationToken ct, BatchFlight? flight = null)
    {
        if (flight is null)
        {
            await ExecuteFlightAsync(manifest, pending, repo, ct, null).ConfigureAwait(false);
            return;
        }
        using var stopHeartbeat = new CancellationTokenSource();
        var heartbeat = ClaimHeartbeatAsync(flight, stopHeartbeat.Token);
        try { await ExecuteFlightAsync(manifest, pending, repo, ct, flight).ConfigureAwait(false); }
        finally
        {
            await stopHeartbeat.CancelAsync().ConfigureAwait(false);
            try { await heartbeat.ConfigureAwait(false); }
            catch (OperationCanceledException ex)
            {
                SilentCatch.Note(ex, "Batch flight claim heartbeat stopped");
            }
        }
    }

    private async Task ExecuteFlightAsync(BatchGateManifest manifest,
        IReadOnlyDictionary<string, BatchGatePendingRecord> pending,
        string repo, CancellationToken ct, BatchFlight? flight)
    {
        var leaseRequestedAtUtc = _time.GetUtcNow();
        var fallbackKeys = new HashSet<string>(StringComparer.Ordinal);
        var conflictKeys = new HashSet<string>(StringComparer.Ordinal);
        var deferredKeys = new HashSet<string>(StringComparer.Ordinal);
        var fetchedBases = new Dictionary<(string Repo, string Branch), string?>();
        // AGT-3569: a lost or expired claim cancels the whole flight, the
        // reservation wait included (AGT-3562).
        var flightToken = flight?.Cancellation.Token ?? ct;
        IDisposable? acquired;
        try
        {
            if (flight is not null && BeforeReservationForTesting is { } hold)
                await hold(manifest).ConfigureAwait(false);
            acquired = _reservations is null || manifest.StackedOnBatchId is not null ? null
                : await _reservations.AcquireBatchAsync(manifest.Scope.Project,
                    marker => IsStalePush(manifest.Scope.Project, marker, fetchedBases, flightToken),
                    flightToken, fetchedBases.Clear, manifest.BatchId)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested
            && flightToken.IsCancellationRequested)
        {
            return;
        }
        using var reservation = acquired;
        if (flight is not null && AfterReservationForTesting is { } granted)
            await granted(manifest).ConfigureAwait(false);
        HoldReservation(flight, acquired);
        // A flight whose claim expired while it waited must not take the lease.
        if (!AdvanceFlight(flight, BatchFlightStage.Assembling)) return;
        BatchCoordinatorLease? lease;
        try { lease = _leases.TryAcquire(LeaseScope(manifest), Environment.MachineName); }
        catch (IOException) { return; }
        if (lease is null) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(flightToken);
        if (manifest.StackedOnBatchId is { } stackedOn)
            _stackGateCancellations[stackedOn] = cancellation;
        var heartbeat = HeartbeatAsync(lease, cancellation);
        try
        {
            // A formed flight may have waited on the project reservation while a
            // continuation arrived or another tick retired its manifest.
            lock (_flights)
            {
                if (_store.LatestState(manifest.BatchId).Phase != BatchPhase.Formed)
                    return;
                _assemblingBatchIds.Add(manifest.BatchId);
            }
            if (!RouteEnabled())
            {
                AbandonRollback();
                return;
            }
            var currentBase = _git.FetchBatchIntegrationTip(
                repo, manifest.Scope.IntegrationBranch, cancellation.Token);
            if (manifest.StackedOnBatchId is { } predecessorId
                && !PredecessorCanLead(manifest, predecessorId))
            {
                AbandonStack("predecessor did not publish");
                return;
            }
            if (manifest.StackedOnBatchId is null && currentBase is not null && !string.Equals(currentBase, manifest.BaseSha,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (!ReformOnMovedBase(manifest, pending, repo,
                        currentBase, lease.Fence, conflictKeys))
                {
                    _store.AppendState(new BatchGateState(manifest.BatchId,
                        manifest.MembershipDigest, BatchPhase.Abandoned, null,
                        lease.Fence, _time.GetUtcNow(), "base moved before replay",
                        BaseMoveToSha: currentBase, BaseMoveOutcome: "abandoned"));
                    ReturnToPending(manifest);
                }
                return;
            }
            if (ReconcileFormedBatch(manifest, lease.Fence)) return;
            if (!MembersCurrent())
            {
                AbandonSuperseded("superseded before replay");
                return;
            }
            // AGT-3569: only the live claim may write the candidate ref.
            if (!FlightClaimLive(manifest)) return;
            foreach (var member in manifest.Members)
                Lane(pending[member.TaskKey], "dequeued", reason: $"batch:{manifest.BatchId}");
            var assembly = new BatchGateAssembler(_store, _git, repo, _time)
                .Assemble(manifest.BatchId, lease.Fence);
            var keyProject = _projectRegistry?.FindByIdOrDisplayName(manifest.Scope.Project)
                ?? throw new InvalidDataException("Batch document keys require a registered project.");
            var keyed = _git.IncludeDocumentKeysInCandidate(repo, manifest.BaseSha,
                assembly.CandidateSha, keyProject, _projectRegistry!);
            if (!keyed.Success || keyed.Sha is null)
                throw new IOException("Batch document key assignment failed: " + keyed.Error);
            if (!string.Equals(keyed.Sha, assembly.CandidateSha, StringComparison.OrdinalIgnoreCase))
            {
                if (!FlightClaimLive(manifest)) return;
                var updated = _git.UpdateBatchCandidateRef(repo, assembly.CandidateRef,
                    keyed.Sha, assembly.CandidateSha);
                if (!updated.Success) throw new IOException(updated.Error);
                assembly = assembly with { CandidateSha = keyed.Sha };
                State(manifest, BatchPhase.Assembled, keyed.Sha, lease.Fence);
            }
            AfterAssemblyForTesting?.Invoke();
            if (!RouteEnabled())
            {
                AbandonRollback();
                return;
            }
            if (!MembersCurrent())
            {
                AbandonSuperseded("superseded after replay");
                return;
            }
            foreach (var key in assembly.EjectedKeys)
            {
                var ejection = _store.TryReadReplay(manifest.BatchId, key);
                if (ejection?.Outcome == "conflict") conflictKeys.Add(key);
                if (ejection?.Outcome == "unattributable")
                    _logger.LogWarning("batch-member-unattributable batch={BatchId} task={TaskKey} reason={Reason}",
                        manifest.BatchId, key, ejection.Reason);
                else
                    _logger.LogWarning("batch-member-conflict batch={BatchId} task={TaskKey}", manifest.BatchId, key);
                Lane(pending[key], "ejected", outcome: ejection?.Outcome == "unattributable" ? "Unattributable" : "Conflict",
                    reason: $"batch:{manifest.BatchId}");
            }
            if (assembly.CascadeStopped)
                _logger.LogWarning("batch-conflict-cascade batch={BatchId} deferred={Members}",
                    manifest.BatchId, string.Join(',', assembly.DeferredKeys));
            foreach (var key in assembly.SiblingDeferredKeys)
            {
                // AGT-3968: the replay record names the sibling and the files.
                deferredKeys.Add(key);
                var replay = _store.TryReadReplay(manifest.BatchId, key);
                var task = _scanner.FindJob(key, pending[key].WatchPath);
                if (task is null) continue;
                BatchGateOwnershipStore.Write(task.FolderPath,
                    new BatchGateOwnership(pending[key].ReviewAttemptId,
                        pending[key].Subject, CascadeDeferred: true));
                _logger.LogInformation("batch-member-sibling-deferred batch={BatchId} task={TaskKey} siblings={Siblings}",
                    manifest.BatchId, key, string.Join(',', replay?.SiblingKeys ?? []));
                _timeline?.Append(task.FolderPath, TimelineEventKinds.IntegrationSiblingDeferred,
                    TimelineActors.System, replay?.Reason
                        ?? "Conflicts only with a card admitted ahead in this batch; waits for the next batch.",
                    details: new Dictionary<string, string>
                    {
                        ["batchId"] = manifest.BatchId,
                        ["conflictedFiles"] = string.Join(", ", replay?.ConflictedFiles ?? []),
                        ["involvedCards"] = string.Join(", ", replay?.SiblingKeys ?? []),
                    });
            }
            foreach (var key in assembly.AdmittedKeys)
            {
                if (_store.TryReadReplay(manifest.BatchId, key)?.UnionResolvedHunks is not { Count: > 0 } hunks)
                    continue;
                var task = _scanner.FindJob(key, pending[key].WatchPath);
                if (task is null) continue;
                _timeline?.Append(task.FolderPath, TimelineEventKinds.IntegrationUnionResolved,
                    TimelineActors.System,
                    $"Resolved {hunks.Count} add/add conflict {(hunks.Count == 1 ? "hunk" : "hunks")} by keeping both sides; "
                    + "the batch gate builds and tests the result.",
                    details: new Dictionary<string, string>
                    {
                        ["batchId"] = manifest.BatchId,
                        ["candidateSha"] = assembly.CandidateSha,
                        ["files"] = string.Join(", ", hunks.Select(hunk => hunk.Path).Distinct(StringComparer.Ordinal)),
                        ["hunks"] = string.Join("; ", hunks.Select(hunk =>
                            $"{hunk.Path}:{hunk.Line} (+{hunk.OursLines} integration, +{hunk.TheirsLines} delivery)")),
                    });
            }
            foreach (var key in assembly.DeferredKeys)
            {
                deferredKeys.Add(key);
                _store.RecordReplay(new BatchGateReplayRecord(
                    manifest.BatchId, manifest.MembershipDigest, key,
                    pending[key].Subject.ResultSha, assembly.CandidateSha, null,
                    [], [], "cascade-deferred", _time.GetUtcNow()));
                var task = _scanner.FindJob(key, pending[key].WatchPath);
                if (task is not null)
                    BatchGateOwnershipStore.Write(task.FolderPath,
                        new BatchGateOwnership(pending[key].ReviewAttemptId,
                            pending[key].Subject, CascadeDeferred: true));
            }
            if (assembly.AdmittedKeys.Count == 0)
            {
                State(manifest, BatchPhase.Abandoned, null, lease.Fence, "no-admitted-members");
                ReturnToPending(manifest);
                // Cascade-deferred members stay queued; replay conflicts return
                // to the agent round without entering the per-task gate.
                foreach (var key in assembly.EjectedKeys.Except(conflictKeys))
                    fallbackKeys.Add(key);
                if (assembly.DeferredKeys.Count > 0)
                    _store.RequestCloseNow(manifest.Scope.Project);
                return;
            }
            if (!AdvanceFlight(flight, BatchFlightStage.Gating)) return;
            if (!_hostOutage.TryStartRun())
            {
                // AGT-3746: the members wait in the pool for the next due probe.
                HoldForGateHost(manifest.BatchId, assembly.AdmittedKeys.Select(key => pending[key].WatchPath)
                    .FirstOrDefault() ?? string.Empty);
                State(manifest, BatchPhase.Abandoned, null, lease.Fence,
                    _hostOutage.Current?.WaitingReason ?? "gate host unreachable; waiting");
                ReturnToPending(manifest);
                return;
            }
            var run = NewRun(manifest, assembly.CandidateSha, lease.Fence,
                repo, _settings.Get(manifest.Scope.Project).BuildProfile);
            _store.RecordRun(run);
            State(manifest, BatchPhase.Running, assembly.CandidateSha, lease.Fence);
            var gated = assembly.AdmittedKeys.Select(key => pending[key]).ToArray();
            var gate = await RunGateAsync(run, repo, cancellation.Token, lease.AcquiredAtUtc,
                () => MembersCurrent() && RouteEnabled()
                    && (manifest.StackedOnBatchId is null
                        || PredecessorCanLead(manifest, manifest.StackedOnBatchId)), gated,
                requestedAtUtc: leaseRequestedAtUtc).ConfigureAwait(false);
            // A gate that returned after its claim expired records nothing:
            // the expiry outcome owns the batch.
            if (!FlightClaimOwned(manifest)) return;
            if (!RouteEnabled())
            {
                AbandonRollback();
                return;
            }
            if (!MembersCurrent())
            {
                AbandonSuperseded("superseded during gate");
                return;
            }
            if (manifest.StackedOnBatchId is { } gatedPredecessor
                && !PredecessorCanLead(manifest, gatedPredecessor))
            {
                AbandonStack("predecessor did not publish");
                return;
            }
            if (manifest.StackedOnBatchId is { } redPredecessor
                && gate.Verdict != BuildTestGateVerdict.Ok)
            {
                while (_store.LatestState(redPredecessor).Phase is
                           BatchPhase.Running or BatchPhase.Green or BatchPhase.Publishing)
                {
                    if (!MembersCurrent())
                    {
                        AbandonSuperseded("superseded while waiting for predecessor");
                        return;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(250), cancellation.Token)
                        .ConfigureAwait(false);
                }
                if (!PredecessorCanLead(manifest, redPredecessor))
                {
                    AbandonStack("predecessor did not publish");
                    return;
                }
            }
            if (MonolithTransitionAdapter.IsGateQueueOverrun(gate.ViolatedBudget?.Name, gate.ViolatedBudget?.Phase))
            {
                // The candidate never reached a slot: a queue stall, not a
                // GateInfra red. The members return to the queue for the next
                // batch instead of an immediate retry.
                await RequeueBatchAfterQueueOverrunAsync(manifest, gate, gated, lease.Fence, ct)
                    .ConfigureAwait(false);
                return;
            }
            if (GateHostUnavailable(gate))
            {
                HoldBatchForGateHost(manifest, run, gate, gated, lease.Fence);
                return;
            }
            if (gate.IsInfrastructureFailure)
            {
                // Only the same candidate SHA can consume the one healthy-host
                // retry. The second infrastructure red remains a visible pause.
                if (_load?.Current.Throttle != false)
                {
                    RecordVerdict(run, gate, InfrastructureVerdict(gate));
                    State(manifest, BatchPhase.Paused, assembly.CandidateSha,
                        lease.Fence, InfrastructurePause(gate, "no healthy host for same-SHA retry"));
                    return;
                }
                gate = await RunGateAsync(run, repo, cancellation.Token, null, gated: gated,
                    rerunCause: "infrastructure-red")
                    .ConfigureAwait(false);
                if (!FlightClaimOwned(manifest)) return;
                if (MonolithTransitionAdapter.IsGateQueueOverrun(gate.ViolatedBudget?.Name, gate.ViolatedBudget?.Phase))
                {
                    await RequeueBatchAfterQueueOverrunAsync(manifest, gate, gated, lease.Fence, ct)
                        .ConfigureAwait(false);
                    return;
                }
                if (GateHostUnavailable(gate))
                {
                    HoldBatchForGateHost(manifest, run, gate, gated, lease.Fence);
                    return;
                }
                if (gate.IsInfrastructureFailure)
                {
                    RecordVerdict(run, gate, InfrastructureVerdict(gate));
                    State(manifest, BatchPhase.Paused, assembly.CandidateSha,
                        lease.Fence, InfrastructurePause(gate, "second infrastructure red"));
                    return;
                }
            }
            if (gate.FailureKind != BuildTestGateFailureKind.Cancellation)
                RecordGateHostReachable();
            if (gate.Verdict != BuildTestGateVerdict.Ok
                || !string.Equals(gate.TestedSha, assembly.CandidateSha,
                    StringComparison.OrdinalIgnoreCase))
            {
                // A base red holds the candidate only when it is uncontended
                // and its failing tests can explain the candidate failure.
                var baseAnswer = await CheckBaseAsync(manifest, run, gate, repo,
                    cancellation.Token).ConfigureAwait(false);
                if (baseAnswer is { Red: true }
                    && string.Equals(gate.TestedSha, assembly.CandidateSha,
                        StringComparison.OrdinalIgnoreCase))
                {
                    RecordVerdict(run, gate, "pre-existing-base-red", baseAnswer);
                    State(manifest, BatchPhase.Paused, assembly.CandidateSha, lease.Fence,
                        "integration-branch-red");
                    return;
                }
                if (gate.FlakyQuarantinedFailures.Count > 0
                    && gate.FailureKind != BuildTestGateFailureKind.Code)
                {
                    RecordVerdict(run, gate, "flaky-red", baseAnswer);
                    State(manifest, BatchPhase.Paused, assembly.CandidateSha,
                        lease.Fence, "re-run cleared requires a fresh gate verdict");
                    return;
                }
                RecordVerdict(run, gate, "deterministic-suite-red", baseAnswer);
                State(manifest, BatchPhase.Red, assembly.CandidateSha, lease.Fence,
                    "deterministic suite red");
                await IsolateAsync(manifest, assembly, lease, pending, repo,
                    fallbackKeys, cancellation.Token).ConfigureAwait(false);
                return;
            }
            var verdict = RecordVerdict(run, gate,
                gate.FlakyQuarantinedFailures.Count > 0
                    ? "flaky-quarantined-pass" : "pass");
            State(manifest, BatchPhase.Green, assembly.CandidateSha, lease.Fence);
            _settings.MarkBuildProfileRemotelyValidated(manifest.Scope.Project,
                BuildProfileValidationFingerprint.Create(
                    _settings.Get(manifest.Scope.Project).BuildProfile),
                run.BatchRunId, run.Host, run.CandidateSha, _time.GetUtcNow().UtcDateTime);
            await PublishGreenAsync(manifest, assembly, run, verdict, lease,
                pending, repo, fallbackKeys, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !FlightClaimOwned(manifest))
        {
            // AGT-3569: the claim expired; its outcome reaches the batch through
            // the expiry, never through this stale flight.
            _logger.LogWarning("batch-flight-stopped-claim-lost batch={BatchId}", manifest.BatchId);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !RouteEnabled())
        {
            AbandonRollback();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !MembersCurrent())
        {
            AbandonSuperseded("superseded during gate");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested
            && manifest.StackedOnBatchId is { } predecessor
            && !PredecessorCanLead(manifest, predecessor))
        {
            AbandonStack("predecessor did not publish");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested
            && cancellation.IsCancellationRequested)
        {
            // Only the heartbeat cancels this batch on its own: the coordinator
            // lease is gone, so the batch may not publish. A verified remote
            // publication keeps its phase for the next tick's recovery.
            if (_store.ReadPublication(manifest.BatchId) is null
                && _store.LatestState(manifest.BatchId).Phase is not
                    (BatchPhase.Publishing or BatchPhase.Unknown or BatchPhase.Abandoned or BatchPhase.Published))
            {
                State(manifest, BatchPhase.Abandoned, null, lease.Fence,
                    "coordinator lease lost during the gate");
                ReturnToPending(manifest);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "batch-gate-failed batch={BatchId}", manifest.BatchId);
            // A verified remote publication is durable. Keep its phase so the
            // next tick can finish local attribution and lane release. A flight
            // that lost its claim leaves the batch to the expiry outcome.
            if (FlightClaimOwned(manifest) && _store.ReadPublication(manifest.BatchId) is null
                && _store.LatestState(manifest.BatchId).Phase is not
                    (BatchPhase.Publishing or BatchPhase.Unknown or BatchPhase.Abandoned or BatchPhase.Published))
                State(manifest, BatchPhase.Paused, null, lease.Fence,
                    AgentStudio.Tasks.HostDiskWriteFailure.IsDiskFull(ex)
                        ? "GateInfra: host disk full" : ex.GetType().Name);
        }
        finally
        {
            if (manifest.StackedOnBatchId is { } predecessor)
                _stackGateCancellations.TryRemove(predecessor, out _);
            lock (_flights) _assemblingBatchIds.Remove(manifest.BatchId);
            await cancellation.CancelAsync().ConfigureAwait(false);
            try { await heartbeat.ConfigureAwait(false); }
            catch (OperationCanceledException ex)
            {
                SilentCatch.Note(ex, "Batch gate coordinator heartbeat stopped");
            }
            _leases.Release(lease);
            reservation?.Dispose();
            foreach (var key in conflictKeys)
                try
                {
                    await StartConflictRoundAsync(pending[key],
                        _store.ReadReplay(manifest.BatchId, key)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "batch-conflict-round-failed batch={BatchId} task={TaskKey}",
                        manifest.BatchId, key);
                }
            if (deferredKeys.Count > 0 && _store.LatestState(manifest.BatchId).Phase
                    is BatchPhase.Abandoned or BatchPhase.Published)
            {
                _store.RequestCloseNow(manifest.Scope.Project);
                _store.RequestSuccessorTick(manifest.Scope.Project, manifest.BatchId,
                    "cascade-deferred members return to the queue", _time.GetUtcNow());
            }
            var publishedBases = new Dictionary<(string Repo, string Branch), string?>();
            foreach (var key in fallbackKeys.Except(conflictKeys))
                HandOffPublishedEject(manifest, pending[key], publishedBases, ct);
        }

        bool MembersCurrent() => manifest.Members.All(member =>
            pending.ContainsKey(member.TaskKey)
            &&
            !_store.HasEject(manifest.Scope.Project, member.TaskKey)
            && Refresh(pending[member.TaskKey]).Subject.CurrentGeneration);

        bool RouteEnabled() => BatchRouteEnabled(manifest);

        void AbandonRollback()
        {
            State(manifest, BatchPhase.Abandoned, null, lease.Fence,
                "abandoned-by-rollback");
            ReturnToPending(manifest);
        }

        void AbandonSuperseded(string reason)
        {
            State(manifest, BatchPhase.Abandoned, null, lease.Fence, reason);
            ReturnToPending(manifest);
            foreach (var member in manifest.Members.Where(member =>
                         !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration))
                ResolveSuperseded(pending[member.TaskKey], "superseded");
        }

        void AbandonStack(string reason)
        {
            State(manifest, BatchPhase.Abandoned, null, lease.Fence, reason);
            ReturnToPending(manifest);
            _store.RequestSuccessorTick(manifest.Scope.Project, manifest.BatchId, reason, _time.GetUtcNow());
        }
    }

    private async Task StartConflictRoundAsync(BatchGatePendingRecord pending,
        BatchGateReplayRecord replay)
    {
        var task = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath);
        if (task?.State != TaskStates.AutoReview
            || !Refresh(pending).Subject.CurrentGeneration) return;
        BatchGateOwnershipStore.Write(task.FolderPath,
            new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject));
        var request = new RemoteDeliveryIntegrationRequest(
            pending.Subject.Project, task.Id, task.FolderPath, task.WatchPath,
            pending.Subject.IntegrationBranch, pending.IntegrationStrategy,
            pending.PipelineType, _time.GetUtcNow(), pending.ReviewAttemptId,
            pending.Subject.ResultSha);
        var result = AgentStudio.Git.MergeIntoIntegrationResult.Conflicted(
            replay.ConflictedFiles, "Batch replay conflicted with the integration branch.");
        // AGT-3968: name the other cards whose integrated commits touched the
        // conflicting files, for the agent and for a parked card.
        var involved = _git.CardsTouchingPaths(pending.RepositoryPath, pending.Subject.ResultSha,
            replay.TipBeforeSha, replay.ConflictedFiles, pending.Subject.TaskKey);
        var round = await _agentRounds.TryStartAsync(request, result, involved).ConfigureAwait(false);
        if (!round.Started)
        {
            _logger.LogWarning("batch-conflict-round-refused task={TaskKey} reason={Reason}",
                task.Id, round.Reason);
            // AGT-3968: a refused round parks the card. Left queued, the same
            // conflict ejected it from every later batch without end.
            var current = _scanner.FindJob(task.Id, task.WatchPath);
            if (current?.State != TaskStates.AutoReview) return;
            var summary = IntegrationAgentRoundService.ConflictSummary(replay.ConflictedFiles, involved);
            var reason = round.BudgetExhausted
                ? $"Integration conflict parked: {round.Reason}"
                : $"Integration conflict parked: the automatic agent round was not started ({round.Reason.TrimEnd('.')}).{summary}";
            await EscalateFallbackAsync(current, pending, reason, infrastructure: false,
                recordInStore: true, CancellationToken.None, laneOutcome: "Conflict",
                resolution: "batch-conflict-parked").ConfigureAwait(false);
            return;
        }
        _store.ResolvePending(pending.ReviewAttemptId, "batch-conflict-agent-round");
        _store.ClearQueueWait(pending.ReviewAttemptId);
        var queued = _scanner.FindJob(task.Id, task.WatchPath);
        if (queued is not null)
            BatchGateOwnershipStore.ClearIfReviewAttempt(queued.FolderPath,
                pending.ReviewAttemptId);
    }

    private void TrySyncPublishedCheckout(string repo, string branch, string sha)
    {
        try
        {
            var local = _git.FastForwardPublishedBatchCheckout(repo, branch, sha);
            if (!local.Success)
                _logger.LogWarning("batch-local-sync-deferred branch={Branch} sha={Sha} reason={Reason}",
                    branch, sha, local.Error);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "batch-local-sync-deferred branch={Branch} sha={Sha}", branch, sha);
        }
    }

    private bool QueueOnMovedDocumentationBase(BatchGateManifest manifest,
        IReadOnlyDictionary<string, BatchGatePendingRecord> pending,
        string repo, string? newBase, long fence)
    {
        if (string.IsNullOrWhiteSpace(newBase)
            || string.Equals(newBase, manifest.BaseSha, StringComparison.OrdinalIgnoreCase)
            || !_git.IsAncestor(repo, manifest.BaseSha, newBase)
            || !DocsOnlyDeliveryPolicy.IsDocsOnly(
                _git.ChangedPathsAgainstMergeBase(repo, manifest.BaseSha, newBase))
            || manifest.Members.Any(member => !pending.TryGetValue(member.TaskKey, out var item)
                || !Refresh(item).Subject.CurrentGeneration))
            return false;
        var members = manifest.Members.Select(member =>
            Refresh(pending[member.TaskKey]).Subject).ToArray();
        var successor = manifest with
        {
            BatchId = Guid.NewGuid().ToString("N"),
            BaseSha = newBase,
            MembershipDigest = BatchGatePolicy.MembershipDigest(newBase,
                manifest.Scope, members),
            ClosedAtUtc = _time.GetUtcNow(),
            Members = members,
            ParentBatchId = manifest.BatchId,
            PlanningCards = members.Select(member =>
            {
                var risk = _snapshots.Cached(member.Project, [pending[member.TaskKey]]);
                return risk.TryGetValue(member.TaskKey, out var cached)
                    ? new BatchPlanCard(member.TaskKey, member.ReviewCompletedAtUtc,
                        cached.Risk, cached.Paths, [])
                    : new BatchPlanCard(member.TaskKey, member.ReviewCompletedAtUtc,
                        BatchGateRiskModel.UnknownDiff, [], []);
            }).ToArray(),
        };
        // AGT-3568: the successor is durable before the gated batch retires.
        return CommitIntent(FormationIntent(BatchIntentKind.Replacement, "documentation-base-move",
            successor, pending.Values, new BatchGateIntentRetirement(new BatchGateState(manifest.BatchId,
                manifest.MembershipDigest, BatchPhase.Abandoned, null, fence, _time.GetUtcNow(),
                "documentation-only base movement; successor replay queued"), 0, RetiredByOwnFlight: true)))
            is null;
    }

    private async Task IsolateAsync(BatchGateManifest failedManifest,
        BatchGateAssembly failedAssembly, BatchCoordinatorLease lease,
        IReadOnlyDictionary<string, BatchGatePendingRecord> pending,
        string repo, ISet<string> fallbackKeys, CancellationToken ct,
        ISet<string>? retryOnlyKeys = null)
    {
        var ordered = failedManifest.Members
            .Where(member => failedAssembly.AdmittedKeys.Contains(member.TaskKey)
                && pending.ContainsKey(member.TaskKey)
                && (retryOnlyKeys is null || retryOnlyKeys.Contains(member.TaskKey)))
            .ToArray();
        var green = new Dictionary<string,
            (BatchGateManifest Manifest, BatchGateAssembly Assembly,
                BatchGateRunRecord Run, BatchGateRunVerdict Verdict)>(StringComparer.OrdinalIgnoreCase);
        var budget = Math.Min(6, BatchGatePolicy.DiagnosticRunsPerCycle(ordered.Length) * 2);
        // AGT-3752: after a subset of this isolation publishes, the remaining
        // subsets are assembled on the published SHA. Only an own publication
        // moves this base, so an external tip move still ends as StaleBase.
        var isolationBase = failedManifest.BaseSha;
        // AGT-3858: the tips this isolation published from the cohort's own
        // green members. A child on one of them still tests the cohort's code.
        var ownBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { isolationBase };
        // AGT-3792: an isolation flight that could not reach the gate host
        // judged nothing, like a batch run that could not (HoldBatchForGateHost).
        var hostUnavailable = false;
        async Task<BatchGateProbeResult> Probe(IReadOnlyList<BatchGateSubject> subset,
            CancellationToken token, string? sameCodeRerunOfRunId = null)
        {
            var digest = BatchGatePolicy.MembershipDigest(
                isolationBase, failedManifest.Scope, subset);
            var diagnostic = new BatchGateManifest(
                Guid.NewGuid().ToString("N"), failedManifest.Scope,
                isolationBase, digest, _time.GetUtcNow(),
                subset.ToArray(), [], subset.Select(item => item.TaskKey).ToArray(),
                failedManifest.BatchId, Diagnostic: true,
                SameCodeRerunOfRunId: sameCodeRerunOfRunId);
            if (!FlightClaimLive(failedManifest))
                throw new OperationCanceledException("The batch flight lost its claim during isolation.");
            _store.CloseManifest(diagnostic);
            var candidate = new BatchGateAssembler(_store, _git, repo, _time)
                .Assemble(diagnostic.BatchId, lease.Fence);
            if (candidate.EjectedKeys.Count > 0 || candidate.AdmittedKeys.Count != subset.Count)
            {
                State(diagnostic, BatchPhase.Red, candidate.CandidateSha,
                    lease.Fence, nameof(BatchGateFailureClass.InfrastructureRed));
                return new BatchGateProbeResult(BatchGateFailureClass.InfrastructureRed,
                    candidate.CandidateSha, "diagnostic-replay-incomplete", "diagnostic replay incomplete");
            }
            var probeRun = NewRun(diagnostic, candidate.CandidateSha,
                lease.Fence, repo, _settings.Get(diagnostic.Scope.Project).BuildProfile);
            _store.RecordRun(probeRun);
            State(diagnostic, BatchPhase.Running, candidate.CandidateSha, lease.Fence);
            BuildTestGateResult gate;
            try
            {
                gate = await RunGateAsync(probeRun, repo, token, null,
                    () => BatchRouteEnabled(diagnostic)
                        && subset.All(member =>
                            Refresh(pending[member.TaskKey]).Subject.CurrentGeneration),
                    subset.Select(member => pending[member.TaskKey]).ToArray(),
                    rerunCause: (sameCodeRerunOfRunId is null ? "red-candidate:" : FlakySuspectRegateCause)
                        + failedManifest.BatchId)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested
                && subset.Any(member => !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration))
            {
                foreach (var stale in subset.Where(member =>
                             !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration))
                    RecordIsolationSuperseded(failedManifest, stale);
                State(diagnostic, BatchPhase.Abandoned, candidate.CandidateSha,
                    lease.Fence, "member superseded during isolation");
                return new BatchGateProbeResult(BatchGateFailureClass.Superseded,
                    candidate.CandidateSha, probeRun.EvidencePath);
            }
            if (subset.Any(member => !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration))
            {
                foreach (var stale in subset.Where(member =>
                             !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration))
                    RecordIsolationSuperseded(failedManifest, stale);
                State(diagnostic, BatchPhase.Abandoned, candidate.CandidateSha,
                    lease.Fence, "member superseded during isolation");
                return new BatchGateProbeResult(BatchGateFailureClass.Superseded,
                    candidate.CandidateSha, probeRun.EvidencePath);
            }
            var classification = BatchGateProbeClassifier.Classify(gate, candidate.CandidateSha);
            var heldByHost = classification == BatchGateFailureClass.InfrastructureRed
                && GateHostUnavailable(gate);
            if (heldByHost)
            {
                hostUnavailable = true;
                RecordGateHostUnavailable(probeRun.BatchRunId, gate,
                    pending[subset[0].TaskKey].WatchPath ?? string.Empty);
            }
            var verdict = RecordVerdict(probeRun, gate,
                classification == BatchGateFailureClass.Pass ? "pass"
                : heldByHost ? GateHostUnavailableVerdict
                : gate.DiskPressure is not null ? GateDiskPressure.Verdict : classification.ToString());
            // A host-held flight is no InfrastructureRed attempt: it spends no isolation retry.
            State(diagnostic, classification == BatchGateFailureClass.Pass
                    ? BatchPhase.Green : BatchPhase.Red,
                candidate.CandidateSha, lease.Fence,
                heldByHost ? GateHostUnavailableVerdict : classification.ToString());
            DeriveIsolationFindings(failedManifest);
            if (classification == BatchGateFailureClass.Pass)
                green[candidate.CandidateSha] = (diagnostic, candidate, probeRun, verdict);
            return new BatchGateProbeResult(classification,
                candidate.CandidateSha, probeRun.EvidencePath,
                classification == BatchGateFailureClass.InfrastructureRed
                    ? gate.FailureKind == BuildTestGateFailureKind.Cancellation
                        ? "cancelled" : gate.Reason
                    : null);
        }
        var isolated = await BatchGateIsolation.RunAsync(ordered,
            (subset, token) => Probe(subset, token), budget, ct,
            member => Refresh(pending[member.TaskKey]).Subject.CurrentGeneration,
            async (subset, result, token) =>
            {
                if (!green.TryGetValue(result.TestedSha, out var prepared)
                    || subset.Any(member => !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration))
                    return false;
                await PublishGreenAsync(prepared.Manifest, prepared.Assembly,
                    prepared.Run, prepared.Verdict, lease, pending, repo, fallbackKeys, token)
                    .ConfigureAwait(false);
                if (_store.LatestState(prepared.Manifest.BatchId).Phase != BatchPhase.Published)
                    return false;
                if (_store.ReadPublication(prepared.Manifest.BatchId) is { } publication
                    && publication.PreTipSha == isolationBase
                    && string.Equals(publication.VerifiedRemoteSha, publication.TestedCandidateSha,
                        StringComparison.OrdinalIgnoreCase))
                {
                    isolationBase = publication.VerifiedRemoteSha;
                    ownBases.Add(isolationBase);
                }
                return true;
            }, initialCohortRed: retryOnlyKeys is null).ConfigureAwait(false);
        var diagnosticIds = _store.ListManifests()
            .Where(manifest => manifest.ParentBatchId == failedManifest.BatchId
                && manifest.Diagnostic)
            .Select(manifest => manifest.BatchId).ToHashSet(StringComparer.Ordinal);
        var isolationExecutions = _store.ListExecutions(failedManifest.Scope.Project)
            .Where(execution => execution.BatchId is { } id && diagnosticIds.Contains(id))
            .ToArray();
        _store.RecordIsolationCost(new BatchIsolationCostFact(failedManifest.BatchId,
            isolationExecutions.Length,
            isolationExecutions.Sum(execution => execution.DurationMs is { } duration
                ? duration / 60000d
                : Math.Max(0, (execution.CompletedAtUtc - execution.StartedAtUtc).TotalMinutes)),
            _time.GetUtcNow(),
            diagnosticIds.Count(id => _store.LatestState(id) is
                { Phase: BatchPhase.Abandoned, Reason: nameof(BatchPublishDecision.StaleBase) })));
        foreach (var member in ordered.Where(member =>
                     !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration))
        {
            RecordIsolationSuperseded(failedManifest, member);
            ResolveSuperseded(pending[member.TaskKey], "superseded");
        }
        DeriveIsolationFindings(failedManifest);
        await HandOffProvenRedsAsync(failedManifest.Scope.Project, ct).ConfigureAwait(false);
        var interrupted = isolated.Diagnostics.LastOrDefault(diagnostic =>
            diagnostic.Result.Classification == BatchGateFailureClass.InfrastructureRed);
        if (interrupted is not null && hostUnavailable)
        {
            // The members wait in their pool for the gate host; the outage
            // probe lets them form again once it answers. Nobody is escalated.
            var waiting = _hostOutage.Current?.WaitingReason ?? "gate host transport failed; waiting";
            State(failedManifest, BatchPhase.Paused, failedAssembly.CandidateSha,
                lease.Fence, $"isolation flight could not reach the gate host; {waiting}");
            ReturnToPending(failedManifest);
            foreach (var key in ordered.Select(member => member.TaskKey))
                Lane(pending[key], GateHostUnavailableVerdict, outcome: "requeued", reason: waiting);
            return;
        }
        if (interrupted is not null)
        {
            var cause = interrupted.Result.Cause ?? "without a test verdict";
            var failedMembers = interrupted.MemberKeys.ToHashSet(StringComparer.Ordinal);
            var attempts = _store.ListManifests().Count(child =>
                child.ParentBatchId == failedManifest.BatchId && child.Diagnostic
                && child.Members.Select(member => member.TaskKey).ToHashSet(StringComparer.Ordinal)
                    .SetEquals(failedMembers)
                && _store.LatestState(child.BatchId).Reason == nameof(BatchGateFailureClass.InfrastructureRed));
            if (attempts <= IsolationFlightRetryLimit)
            {
                State(failedManifest, BatchPhase.Paused, failedAssembly.CandidateSha,
                    lease.Fence, $"isolation flight {cause} (InfrastructureRed); member re-queued");
                ReturnToPending(failedManifest);
                return;
            }
            State(failedManifest, BatchPhase.Abandoned, failedAssembly.CandidateSha,
                lease.Fence, "isolation flight could not run after bounded retries");
            ReturnToPending(failedManifest);
            foreach (var key in failedMembers)
            {
                var item = pending[key];
                var task = _scanner.FindJob(key, item.WatchPath);
                if (task is not null && Refresh(item).Subject.CurrentGeneration)
                    await EscalateFallbackAsync(task, item,
                        $"GateInfra: isolation flight could not run: {cause} (InfrastructureRed); retried {IsolationFlightRetryLimit} times",
                        infrastructure: true, recordInStore: true, ct).ConfigureAwait(false);
            }
            return;
        }
        var regatedPublished = new HashSet<string>(StringComparer.Ordinal);
        if (await RegateFlakySuspectAsync().ConfigureAwait(false)) return;
        if (retryOnlyKeys is not null)
        {
            State(failedManifest, BatchPhase.Abandoned, failedAssembly.CandidateSha,
                lease.Fence, "isolation retry finished with a test verdict");
            ReturnToPending(failedManifest);
            return;
        }
        if (isolated.SurvivorVerdict is not { Classification: BatchGateFailureClass.Pass } survivor
            || !green.TryGetValue(survivor.TestedSha, out var prepared))
        {
            State(failedManifest, BatchPhase.Paused, failedAssembly.CandidateSha,
                lease.Fence, "unresolved-cohort:" + string.Join(',', isolated.UnresolvedCohortKeys));
            foreach (var key in isolated.UnresolvedCohortKeys
                         .Concat(isolated.SurvivorKeys)
                         .Concat(isolated.EjectedKeys)
                         .Concat(failedAssembly.EjectedKeys)
                         .Distinct(StringComparer.Ordinal))
                if (ProvenRed(pending[key]) is null
                    && Refresh(pending[key]).Subject.CurrentGeneration)
                    fallbackKeys.Add(key);
            return;
        }
        if (_store.LatestState(prepared.Manifest.BatchId).Phase == BatchPhase.Green)
            await PublishGreenAsync(prepared.Manifest, prepared.Assembly,
                prepared.Run, prepared.Verdict, lease, pending, repo, fallbackKeys, ct).ConfigureAwait(false);
        if (_store.LatestState(prepared.Manifest.BatchId).Phase == BatchPhase.Published)
        {
            foreach (var key in isolated.EjectedKeys
                         .Concat(failedAssembly.EjectedKeys)
                         .Distinct(StringComparer.Ordinal)
                         .Where(key => !regatedPublished.Contains(key)))
                if (ProvenRed(pending[key]) is null)
                    fallbackKeys.Add(key);
        }

        // AGT-3858: when every child passed on the cohort's own code, the red
        // names no culprit. The members the paths below would send to
        // per-card suites are gated together once more instead. True when
        // that re-gate published them or the gate host held it.
        async Task<bool> RegateFlakySuspectAsync()
        {
            var survivorPublishes = isolated.SurvivorVerdict is { Classification: BatchGateFailureClass.Pass } passed
                && green.ContainsKey(passed.TestedSha);
            var leftover = (survivorPublishes ? isolated.EjectedKeys
                    : isolated.UnresolvedCohortKeys.Concat(isolated.SurvivorKeys).Concat(isolated.EjectedKeys))
                .Where(key => ProvenRed(pending[key]) is null
                    && Refresh(pending[key]).Subject.CurrentGeneration)
                .ToHashSet(StringComparer.Ordinal);
            var cohortMembers = failedManifest.Members.ToDictionary(member => member.TaskKey, StringComparer.Ordinal);
            var children = _store.ListManifests()
                .Where(manifest => manifest.ParentBatchId == failedManifest.BatchId && manifest.Diagnostic)
                .ToArray();
            var onCohortCode = children.All(child => ownBases.Contains(child.BaseSha)
                && _store.LatestState(child.BatchId).Phase is BatchPhase.Green or BatchPhase.Published
                && child.Members.All(member => cohortMembers.TryGetValue(member.TaskKey, out var original)
                    && original.RunAttempt == member.RunAttempt
                    && string.Equals(original.ResultSha, member.ResultSha, StringComparison.OrdinalIgnoreCase)));
            var everyChildPassed = isolated.Diagnostics.All(diagnostic =>
                    diagnostic.Result.Classification == BatchGateFailureClass.Pass)
                && isolated.SurvivorVerdict is null or { Classification: BatchGateFailureClass.Pass };
            var project = failedManifest.Scope.Project;
            var suspect = MonolithTransitionAdapter.BatchRedIsFlakySuspect(children.Length,
                everyChildPassed, onCohortCode);
            var redRun = _store.ListRuns(failedManifest.BatchId)
                .Where(run => _store.ReadVerdict(failedManifest.BatchId, run.BatchRunId)?.Outcome == "fail")
                .MaxBy(run => run.StartedAtUtc);
            if (redRun is null
                || !MonolithTransitionAdapter.BatchRegatesFlakySuspectCohort(suspect,
                    _store.ReadFlakySuspect(project, failedManifest.BatchId) is not null,
                    retryOnlyKeys is not null, leftover.Count)
                || !_store.RecordFlakySuspect(new BatchFlakySuspect(project, failedManifest.BatchId,
                    redRun.BatchRunId, failedManifest.BaseSha,
                    failedManifest.Members.Select(member => member.TaskKey).ToArray(),
                    RedRunFailedTests(_store.ReadVerdict(failedManifest.BatchId, redRun.BatchRunId)?.EvidencePath,
                        redRun.CandidateSha),
                    _time.GetUtcNow())))
                return false;
            var cohort = ordered.Where(member => leftover.Contains(member.TaskKey)).ToArray();
            _logger.LogInformation("batch-flaky-suspect batch={BatchId} run={RunId} regate={Members}",
                failedManifest.BatchId, redRun.BatchRunId, string.Join(',', cohort.Select(member => member.TaskKey)));
            var regate = await Probe(cohort, ct, redRun.BatchRunId).ConfigureAwait(false);
            var regateBatch = _store.ListManifests()
                .Where(manifest => manifest.ParentBatchId == failedManifest.BatchId
                    && manifest.SameCodeRerunOfRunId == redRun.BatchRunId)
                .MaxBy(manifest => manifest.ClosedAtUtc);
            var published = false;
            string? unpublished = null;
            if (regate.Classification == BatchGateFailureClass.Pass)
            {
                var superseded = cohort.Where(member =>
                    !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration).ToArray();
                if (superseded.Length > 0)
                    unpublished = "superseded by a newer run: "
                        + string.Join(", ", superseded.Select(member => member.TaskKey));
                else if (!green.TryGetValue(regate.TestedSha, out var regated))
                    unpublished = "its green candidate was not ready to publish";
                else
                {
                    await PublishGreenAsync(regated.Manifest, regated.Assembly, regated.Run, regated.Verdict,
                        lease, pending, repo, fallbackKeys, ct).ConfigureAwait(false);
                    var landed = _store.LatestState(regated.Manifest.BatchId);
                    published = landed.Phase == BatchPhase.Published;
                    if (!published)
                        unpublished = $"publication ended {landed.Phase.ToString().ToLowerInvariant()}"
                            + (string.IsNullOrWhiteSpace(landed.Reason) ? string.Empty : ": " + landed.Reason);
                }
            }
            var heldByHost = regate.Classification == BatchGateFailureClass.InfrastructureRed && hostUnavailable;
            _store.RecordFlakySuspectRegate(project, new BatchFlakySuspectRegate(failedManifest.BatchId,
                regateBatch?.BatchId ?? string.Empty, cohort.Select(member => member.TaskKey).ToArray(),
                published ? BatchFlakySuspectRegate.Passed
                : unpublished is not null ? BatchFlakySuspectRegate.Unpublished
                : regate.Classification == BatchGateFailureClass.DeterministicSuiteRed
                    ? BatchFlakySuspectRegate.Reproduced
                : heldByHost ? BatchFlakySuspectRegate.Requeued
                : BatchFlakySuspectRegate.Inconclusive,
                _store.ListExecutions(project).Where(execution => regateBatch is not null
                        && execution.BatchId == regateBatch.BatchId)
                    .Sum(execution => execution.DurationMs is { } duration
                        ? duration / 60000d
                        : Math.Max(0, (execution.CompletedAtUtc - execution.StartedAtUtc).TotalMinutes)),
                _time.GetUtcNow(), unpublished));
            foreach (var member in cohort.Where(member =>
                         !Refresh(pending[member.TaskKey]).Subject.CurrentGeneration))
                ResolveSuperseded(pending[member.TaskKey], "superseded");
            if (published && survivorPublishes)
            {
                // The survivors' own publication below still runs.
                regatedPublished.UnionWith(cohort.Select(member => member.TaskKey));
                return false;
            }
            if (published)
            {
                foreach (var key in failedAssembly.EjectedKeys)
                    if (ProvenRed(pending[key]) is null)
                        fallbackKeys.Add(key);
                return true;
            }
            if (heldByHost)
            {
                var waiting = _hostOutage.Current?.WaitingReason ?? "gate host transport failed; waiting";
                State(failedManifest, BatchPhase.Paused, failedAssembly.CandidateSha,
                    lease.Fence, $"flaky suspect re-gate could not reach the gate host; {waiting}");
                ReturnToPending(failedManifest);
                foreach (var member in cohort)
                    Lane(pending[member.TaskKey], GateHostUnavailableVerdict, outcome: "requeued", reason: waiting);
                return true;
            }
            return false;
        }
    }

    // A flaky suspect whose parent left isolation before its re-gate recorded
    // a verdict (claim lost, cancellation, process death) ends as interrupted:
    // its members take the per-card path and no re-gate follows.
    private void EndInterruptedFlakySuspect(BatchGateManifest parent)
    {
        var project = parent.Scope.Project;
        if (_store.ReadFlakySuspect(project, parent.BatchId) is not { Regate: null } suspect) return;
        var regateBatch = _store.ListManifests()
            .Where(manifest => manifest.ParentBatchId == parent.BatchId
                && manifest.SameCodeRerunOfRunId == suspect.Mark.RedRunId)
            .MaxBy(manifest => manifest.ClosedAtUtc);
        _store.RecordFlakySuspectRegate(project, new BatchFlakySuspectRegate(parent.BatchId,
            regateBatch?.BatchId ?? string.Empty,
            regateBatch?.Members.Select(member => member.TaskKey).ToArray() ?? [],
            BatchFlakySuspectRegate.Interrupted, 0,
            _time.GetUtcNow(), "isolation interrupted"));
    }

    private async Task HeartbeatAsync(BatchCoordinatorLease lease, CancellationTokenSource cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            await Task.Delay(HeartbeatInterval, cancellation.Token).ConfigureAwait(false);
            if (_leases.Renew(lease) is null)
            {
                await cancellation.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
    }

    private BatchGateRunRecord NewRun(BatchGateManifest manifest, string sha,
        long fence, string repo, BuildProfile? profile)
    {
        var selection = PlanCandidateVerification(repo, manifest.BaseSha, sha, profile, BatchSelectionPaths(manifest, repo, sha));
        var commands = AtLevel(selection, BatchTestLevel(manifest, repo, sha))
            .Select(command => command.Command).ToArray();
        return new BatchGateRunRecord(
            Guid.NewGuid().ToString("N"), manifest.BatchId,
            manifest.MembershipDigest, manifest.BaseSha, sha,
            manifest.Scope.GateProfile, manifest.Scope.GateProfileDigest,
            Environment.MachineName, fence, commands, _time.GetUtcNow(),
            Path.Combine(_store.BatchDirectory(manifest.BatchId), "gate-evidence.jsonl"));
    }

    private StagedVerifyPlan PlanCandidateVerification(string repo, string baseSha, string sha, BuildProfile? profile,
        IReadOnlyList<string>? selectionPaths)
    {
        var inspection = Path.Combine(Path.GetTempPath(),
            "agentstudio-batch-plan-" + Guid.NewGuid().ToString("N"));
        var added = _git.WorktreeAddDetached(repo, inspection, sha);
        if (!added.Success)
            throw new IOException(added.Error ?? "Candidate command plan could not be materialized.");
        try
        {
            var plan = VerifyCommandPlanner.Plan(inspection, profile);
            var packages = PackageVersionChanges.Read(repo, baseSha, sha, selectionPaths);
            if (packages.RequiresVerification)
            {
                var selection = DeterministicTestScope.Plan(inspection, plan, selectionPaths, null, null,
                    "batch-gate", TestExecutionLevels.WorkPackage, packageChanges: packages);
                var prepare = AgentStudio.TaskServer.Contracts.ProjectDefinitionReader.ReadWorkspace(inspection)
                    .Definition?.Commands.Prepare;
                return string.IsNullOrWhiteSpace(prepare) ? selection : selection with { PreparationCommands = [prepare] };
            }
            return ProjectAffectedVerifyPlanner.TryPlan(inspection, plan,
                selectionPaths, "batch-gate", TestExecutionLevels.WorkPackage)
                ?? new StagedVerifyPlan(plan.Commands, new TestSelectionAudit());
        }
        finally
        {
            var removed = _git.WorktreeRemove(repo, inspection);
            if (!removed.Success)
                throw new IOException(removed.Error ?? "Candidate command-plan worktree cleanup failed.");
        }
    }

    private async Task<BuildTestGateResult> RunGateAsync(BatchGateRunRecord run,
        string repo, CancellationToken ct, DateTimeOffset? leaseAcquiredAtUtc,
        Func<bool>? stillCurrent = null,
        IReadOnlyList<BatchGatePendingRecord>? gated = null, string? rerunCause = null,
        DateTimeOffset? requestedAtUtc = null)
    {
        var manifest = _store.ReadManifest(run.BatchId);
        // AGT-3569: each gate step of a flight gets a fresh gate deadline.
        EnterGateStep(manifest);
        var started = _time.GetUtcNow();
        var gateHostLoadAtStart = GateRunLedger.HostLoad();
        var level = BatchTestLevel(manifest, repo, run.CandidateSha);
        var selectionPaths = BatchSelectionPaths(manifest, repo, run.CandidateSha);
        RepositoryFileCompatibility.InspectCandidate(_git, repo, run.CandidateSha, selectionPaths, _logger);
        foreach (var member in gated ?? [])
            Lane(member, "gate-requested", level: level,
                reuseToken: run.BatchRunId, reason: $"batch:{run.BatchId}");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var project = manifest.Scope.Project;
        var claimed = ClaimedBatchGateRunner.Enabled(_configuration)
            ? Service<ClaimedBatchGateRunner>() : null;
        var gateTask = claimed is not null
            ? RunClaimedGateAsync(claimed, run, repo, project, gated, level, linked.Token)
            : _gate.RunAsync(new BuildTestGateRequest(
                repo, run.CandidateSha, "batch-gate")
            {
                Project = project,
                GateId = "batch-gate",
                LedgerRunId = run.BatchRunId + (rerunCause == "infrastructure-red" ? "-retry" : ""),
                LedgerProfile = run.GateProfileDigest,
                LedgerRequestedAtUtc = requestedAtUtc,
                LedgerLeaseAcquiredAtUtc = leaseAcquiredAtUtc,
                LedgerType = rerunCause is null ? null : "clean-diagnostic-rerun",
                LedgerBatchId = run.BatchId,
                LedgerCards = manifest.Members.Select(member => member.TaskKey).ToArray(),
                LedgerTriggerEvent = rerunCause ?? "batch-formed:" + run.BatchId,
                SubjectRef = run.CandidateSha,
                IntegrationRef = run.BaseSha,
                RequiredTestLevel = level,
                TestExecution = _settings.Get(_store.ReadManifest(run.BatchId).Scope.Project).TestExecution,
                DisableVerdictCache = true,
                OnMachineGateSlotWaiting = (busy, total) =>
                    _queueStalls.Waiting(project, run.BatchRunId, busy, total),
                OnMachineGateWaiting = () =>
                {
                    var holder = _pipelineHealth?.HoldingProject()
                        ?? _activeBatchGates.Values.FirstOrDefault();
                    foreach (var member in gated ?? [])
                        Lane(member, "gate-token-waiting", level: level,
                            holdingProject: holder);
                },
                OnMachineGateAcquired = () =>
                {
                    _queueStalls.Left(run.BatchRunId);
                    _activeBatchGates[run.BatchRunId] = project;
                    foreach (var member in gated ?? [])
                        Lane(member, "gate-token-acquired", level: level);
                },
            }, selectionPaths, _settings.Get(_store.ReadManifest(run.BatchId).Scope.Project).BuildProfile,
            PostStepMode.Fail,
            TimeSpan.FromMinutes(_settings.Get(_store.ReadManifest(run.BatchId).Scope.Project)
                .BatchGate.GateTimeoutMinutes), linked.Token);
        var overloadMinutes = 0d;
        BuildTestGateResult result;
        try
        {
            while (!gateTask.IsCompleted)
            {
                var tick = Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (await Task.WhenAny(gateTask, tick).ConfigureAwait(false) == gateTask) break;
                if (stillCurrent is not null && !stillCurrent())
                {
                    await linked.CancelAsync().ConfigureAwait(false);
                    try { await gateTask.ConfigureAwait(false); }
                    catch (OperationCanceledException ex)
                    {
                        SilentCatch.Note(ex, "Superseded batch gate stopped after cleanup");
                    }
                    throw new OperationCanceledException("Batch member was superseded during the gate.");
                }
                if (_load?.Current.Throttle == true) overloadMinutes += .25;
            }
            result = WithLocalDiskPressure(await gateTask.ConfigureAwait(false));
        }
        finally
        {
            _activeBatchGates.TryRemove(run.BatchRunId, out _);
            _queueStalls.Left(run.BatchRunId);
        }
        if (GateProfile(_settings.Get(project).BuildProfile, repo)
            != run.GateProfileDigest)
            throw new InvalidDataException("Batch gate profile changed during execution.");
        if (claimed is not null)
        {
            try
            {
                if (Service<GateRunLedger>() is { } ledger)
                {
                    var request = new BuildTestGateRequest(repo, run.CandidateSha, "batch-gate")
                    {
                        Project = project, GateId = "batch-gate", IntegrationRef = run.BaseSha,
                        LedgerRunId = run.BatchRunId + (rerunCause == "infrastructure-red" ? "-retry" : ""),
                        LedgerProfile = run.GateProfileDigest,
                        LedgerLeaseAcquiredAtUtc = leaseAcquiredAtUtc,
                        LedgerBatchId = run.BatchId,
                        LedgerCards = manifest.Members.Select(member => member.TaskKey).ToArray(),
                        LedgerType = rerunCause is null ? null : "clean-diagnostic-rerun",
                        LedgerTriggerEvent = rerunCause ?? "batch-formed:" + run.BatchId,
                        RequiredTestLevel = level,
                    };
                    ledger.Record(GateRunLedger.FromResult(request, result, requestedAtUtc ?? started, _time.GetUtcNow(),
                        result.GateStartedAtUtc?.AddMilliseconds(result.GateQueueWaitMs), gateHostLoadAtStart,
                        GateRunLedger.HostLoad()), request, result);
                }
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "gate-run-ledger-append-failed run_id={RunId}", run.BatchRunId);
            }
        }
        using var stream = new FileStream(run.EvidencePath,
            FileMode.Append, FileAccess.Write, FileShare.None);
        result = result.WithoutCaseReports();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result);
        stream.Write(bytes);
        stream.WriteByte((byte)'\n');
        stream.Flush(flushToDisk: true);
        _store.RecordExecution(new BatchGateExecutionFact(
            project,
            run.BatchId, run.BatchRunId, result.TestedSha ?? run.CandidateSha,
            result.Verdict.ToString(), Environment.MachineName, started,
            _time.GetUtcNow(), result.GateQueueWaitMs, overloadMinutes,
            run.EvidencePath, result.DurationMs, gated?.Select(member => member.Subject.TaskKey).ToArray(),
            EvidenceGateRunId: result.GateRunId));
        foreach (var member in gated ?? [])
            Lane(member, "gate-finished", level: level,
                durationMs: result.DurationMs, queueWaitMs: result.GateQueueWaitMs,
                outcome: result.Verdict.ToString(), reuseToken: run.BatchRunId,
                reason: $"batch:{run.BatchId}");
        await EmitBatchShardHangsAsync(project, run, result).ConfigureAwait(false);
        return result;
    }

    /// <summary>The batch suite as a claimed gate attempt on a runner host (D16 A).</summary>
    private async Task<BuildTestGateResult> RunClaimedGateAsync(ClaimedBatchGateRunner claimed,
        BatchGateRunRecord run, string repo, string project,
        IReadOnlyList<BatchGatePendingRecord>? gated, string level, CancellationToken ct)
    {
        var settings = _settings.Get(project);
        var selection = PlanCandidateVerification(repo, run.BaseSha, run.CandidateSha, settings.BuildProfile,
            BatchSelectionPaths(_store.ReadManifest(run.BatchId), repo, run.CandidateSha));
        var verify = AtLevel(selection, level);
        if (selection.PreparationCommands is { } preparation)
            verify = preparation.Select(command => new VerifyCommand(VerifyEcosystem.Custom,
                VerifyCommandKind.Build, "", command)).Concat(verify).ToArray();
        _activeBatchGates[run.BatchRunId] = project;
        foreach (var member in gated ?? [])
            Lane(member, "gate-token-acquired", level: level);
        var result = await claimed.RunAsync(_store.ReadManifest(run.BatchId), run, repo, verify,
            TimeSpan.FromMinutes(settings.BatchGate.GateTimeoutMinutes), ct).ConfigureAwait(false);
        if (selection.Audit.Selector is AgentStudio.TaskServer.Contracts.ProjectTestSelectionPolicy.Selector
            or DeterministicTestScope.PackageImpactSelector)
        {
            var stepCommands = verify.Select((command, index) =>
                (Id: $"{command.Kind.ToString().ToLowerInvariant()}-{index + 1}", command.Command))
                .ToDictionary(item => item.Id, item => item.Command, StringComparer.Ordinal);
            result = result with
            {
                Processes = result.Processes.Select(process => process with
                { Command = stepCommands.GetValueOrDefault(process.Command, process.Command) }).ToArray(),
            };
            var attemptedTests = verify.Where(command => command.Kind == VerifyCommandKind.Test && result.Processes.Any(process =>
                process.LaunchError is null && process.Command == command.Command)).ToArray();
            var attempted = selection.Audit.SuiteCommands.Where(suite => attemptedTests.Any(command =>
                command.Command == suite.Value)).Select(suite => suite.Key).ToArray();
            var attemptedDescriptions = attemptedTests.Select(TestSelectionPlanner.Describe).ToArray();
            var audit = DeterministicTestScope.WithDigest(selection with
            {
                Audit = selection.Audit with
                {
                    AttemptedSuites = attempted,
                    AttemptedTestCommands = attemptedDescriptions,
                    FullSuiteRan = selection.Audit.Level == TestExecutionLevels.Full
                        && selection.Audit.SelectedCommands.All(attemptedDescriptions.Contains),
                    OmittedTestCommands = selection.Audit.OmittedTestCommands.Concat(
                        selection.Audit.SelectedCommands.Except(attemptedDescriptions)).ToArray(),
                },
            }).Audit;
            result = result with { TestSelection = audit, TestSelectionAuditDigest = audit.Digest };
        }
        await EmitBatchShardHangsAsync(project, run, result).ConfigureAwait(false);
        return result;
    }

    private async Task EmitBatchShardHangsAsync(string project, BatchGateRunRecord run,
        BuildTestGateResult result)
    {
        var bus = Service<AgentMessageBusBridge>();
        foreach (var hang in result.TestShards.SelectMany(suite => suite.Shards)
                     .Select(shard => shard.Hang).Where(item => item is not null))
        {
            _runHangs.TryAdd(run.BatchRunId, hang!.Summary());
            if (bus is not null)
                await bus.EmitBatchShardHangAsync(project, run.BatchId, run.BatchRunId, hang!)
                    .ConfigureAwait(false);
        }
    }

    private BatchGateRunVerdict RecordVerdict(BatchGateRunRecord run,
        BuildTestGateResult gate, string classification, BaseAnswer? baseAnswer = null)
    {
        var hang = gate.TestShards.SelectMany(suite => suite.Shards)
            .Select(shard => shard.Hang).FirstOrDefault(item => item is not null);
        _runHangs.TryRemove(run.BatchRunId, out var earlierHang);
        var verdict = new BatchGateRunVerdict(
            run.BatchRunId, run.BatchId, run.MembershipDigest,
            gate.TestedSha ?? run.CandidateSha, run.GateProfileDigest,
            classification is "pass" or "flaky-quarantined-pass"
                ? "pass" : "fail", classification,
            run.EvidencePath, _time.GetUtcNow(),
            baseAnswer?.Source, baseAnswer?.Minutes,
            hang?.Summary() ?? earlierHang);
        _store.RecordVerdict(verdict);
        RecordFirstCandidateOutcome(_store, run.BatchId, verdict, _logger);
        return verdict;
    }

    internal static void RecordFirstCandidateOutcome(BatchGateStore store, string batchId,
        BatchGateRunVerdict verdict, ILogger logger)
    {
        try
        {
            var manifest = store.ReadManifest(batchId);
            if (manifest.Diagnostic || manifest.ParentBatchId is not null
                || manifest.Members.Count == 0) return;
            var cards = manifest.PlanningCards ?? [];
            var areas = cards.SelectMany(card => card.Paths)
                .Select(path => path.Split('/', 2)[0].ToLowerInvariant())
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var overlap = cards.Count == 0 || cards.Any(card => card.Paths.Count == 0)
                ? "unknown" : cards.SelectMany(card => card.Paths)
                    .GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Any(group => group.Count() > 1) ? "shared-path" : "disjoint";
            store.RecordFirstCandidate(new BatchFirstCandidateFact(batchId,
                manifest.Scope.Project, verdict.CompletedAtUtc, manifest.Members.Count,
                cards.Count == 0 ? BatchGateRiskModel.UnknownDiff : cards.Max(card => card.Risk),
                areas, overlap, verdict.Outcome == "fail",
                verdict.Classification));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogError(exception,
                "batch-first-candidate-recording-failed batch_id={BatchId}", batchId);
        }
    }

    // One per-task gate per review generation in this process. A retried
    // settlement request, or a tick that meets a running fallback, joins it
    // instead of starting a second gate on the same immutable subject.
    private Task ScheduleFallback(BatchGatePendingRecord pending,
        CancellationToken ct, PerTaskFallbackCause cause, bool clearEject = false, string? containedInSha = null)
    {
        var flight = RunPerTaskFallbackAsync(pending, ct, cause, containedInSha: containedInSha,
            clearEject: clearEject);
        return flight.ContinueWith(done =>
        {
            if (done.Exception is { } error)
                _logger.LogError(error, "batch-fallback-flight-failed task={TaskKey}",
                    pending.Subject.TaskKey);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private Task RunPerTaskFallbackAsync(BatchGatePendingRecord pending,
        CancellationToken ct, PerTaskFallbackCause cause, bool recordInStore = true,
        string? containedInSha = null, bool clearEject = false)
    {
        if (DiskPressure().Level == HostDiskPressureLevel.Critical) return Task.CompletedTask;
        FallbackFlight? flight;
        lock (_fallbackFlights)
        {
            if (clearEject) _fallbackClearEjectOnFinish.Add(pending.ReviewAttemptId);
            if (!_fallbackFlights.TryGetValue(pending.ReviewAttemptId, out flight))
            {
                RecordFallbackCause(pending, cause);
                flight = new FallbackFlight(pending, _time.GetUtcNow());
                flight.Task = RunFallbackFlightAsync(flight, recordInStore, containedInSha, ct);
                _fallbackFlights[pending.ReviewAttemptId] = flight;
            }
        }
        return flight.Task.WaitAsync(ct);
    }

    private bool FallbackInFlight(string reviewAttemptId)
    {
        lock (_fallbackFlights) return _fallbackFlights.ContainsKey(reviewAttemptId);
    }

    private async Task RunFallbackFlightAsync(FallbackFlight flight,
        bool recordInStore, string? containedInSha, CancellationToken ct)
    {
        // Yield first so the flight is registered before it can complete.
        await Task.Yield();
        var pending = flight.Pending;
        var settled = false;
        // AGT-3694: a stall cancels only this flight; the host token still
        // tells a service stop apart from it.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct, flight.Stall.Token);
        try
        {
            settled = await RunPerTaskFallbackCoreAsync(pending, stall.Token, recordInStore, containedInSha,
                serviceStopping: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (flight.Stall.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Cancelled before the gate charged its start: keep a durable
            // active marker with the start charged, so the resume is bounded.
            if (!UsesPostMerge(pending.Subject.Project)) MarkStalledFallbackActive(pending);
        }
        finally
        {
            lock (_fallbackFlights)
            {
                // A detached flight that ends late must not remove its successor.
                var current = _fallbackFlights.TryGetValue(pending.ReviewAttemptId, out var registered)
                    && ReferenceEquals(registered, flight);
                try
                {
                    if (current && settled && _fallbackClearEjectOnFinish.Contains(pending.ReviewAttemptId))
                        _store.ClearEject(pending.Subject.Project, pending.Subject.TaskKey);
                }
                finally
                {
                    if (current)
                    {
                        _fallbackFlights.Remove(pending.ReviewAttemptId);
                        _fallbackClearEjectOnFinish.Remove(pending.ReviewAttemptId);
                    }
                    if (_detachedFallbackFlights.TryGetValue(pending.ReviewAttemptId, out var detached)
                        && ReferenceEquals(detached, flight))
                        _detachedFallbackFlights.Remove(pending.ReviewAttemptId);
                    flight.Stall.Dispose();
                }
            }
        }
    }

    private async Task<bool> RunPerTaskFallbackCoreAsync(BatchGatePendingRecord pending,
        CancellationToken ct, bool recordInStore, string? containedInSha = null,
        CancellationToken? serviceStopping = null)
    {
        var stopping = serviceStopping ?? ct;
        var refreshed = Refresh(pending);
        if (!refreshed.Subject.CurrentGeneration)
        {
            if (recordInStore) ResolveSuperseded(pending, "superseded");
            else BatchGateOwnershipStore.ClearIfReviewAttempt(pending.JobFolderPath,
                pending.ReviewAttemptId);
            return true;
        }
        var task = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath);
        if (task is null || task.State != TaskStates.AutoReview) return task is not null;
        var evidence = Path.Combine(TaskPaths.LogsDir(task.FolderPath),
            $"batch-fallback-{pending.ReviewAttemptId}.json");
        var ownership = BatchGateOwnershipStore.Read(task.FolderPath);
        // The first containment is this gate outcome's durable fact. A later
        // publication fetch may see a newer tip, but changing the SHA here
        // would change the occurrence key and strand an engine wait or count
        // another shadow observation for the same release.
        if (ownership?.ReviewAttemptId == pending.ReviewAttemptId
            && ownership.ContainedInSha is not null)
            containedInSha = ownership.ContainedInSha;
        // An engine-owned decision on this generation's gate outcome, a
        // release or a red gate, holds the card until the engine applies it,
        // within the bound of PerTaskFallbackWaitPolicy (AGT-3694).
        if (OpenEngineDecision(pending, containedInSha) is { } engineWait)
            return await SettleEngineDecisionWaitAsync(task, pending, engineWait, ownership,
                recordInStore, ct).ConfigureAwait(false) ?? false;
        if (OpenEngineDecision(pending, containedInSha, stallSuperseded: true) is { } stalledWait)
            return await EscalateAfterEngineStallAsync(task, pending, stalledWait,
                "was superseded after a stall", ownership, recordInStore, ct).ConfigureAwait(false);
        var alreadyPassed = ownership?.ReviewAttemptId == pending.ReviewAttemptId
            && string.Equals(ownership.FallbackTestedSha, pending.Subject.ResultSha,
                StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(TaskPaths.LogsDir(task.FolderPath),
                ownership.FallbackEvidencePath ?? Path.GetFileName(evidence)));
        // AGT-3139: a patch equivalent publication carries the result's tree
        // under another SHA. The per-task coordinator checks ancestry, so it
        // would merge and gate it again; the containment record releases it.
        var patchEquivalent = containedInSha is not null
            && !_git.IsAncestor(pending.RepositoryPath, pending.Subject.ResultSha, containedInSha);
        if (containedInSha is not null)
        {
            // AGT-3103: the branch already carries this result. Record the SHA
            // that proved it and integrate as a no-op; no gate runs.
            ownership = RecordContainment(task, pending, containedInSha,
                fallbackIntegrated: patchEquivalent);
        }
        else if (!alreadyPassed && !UsesPostMerge(pending.Subject.Project))
        {
            // A cascade-deferred replay never entered a conflicting tree.
            // Even a forced close below the batch minimum cannot turn it
            // into a per-task gate.
            if (ownership?.CascadeDeferred == true) return false;
            // Starts are counted only across interrupted gates of this review
            // generation; the budget turns a gate that never returns into
            // GateInfra instead of an endless restart.
            var ownGeneration = ownership?.ReviewAttemptId == pending.ReviewAttemptId
                && ownership.FallbackGateActive;
            var starts = ownGeneration ? ownership!.FallbackGateStarts : 0;
            // AGT-3647: a start charged by an earlier service instance was cut by
            // the restart, not by the gate. It never counts against the card.
            var refunded = AgentStudio.Runner.MonolithTransitionAdapter.GateStartsAfterServiceRestart(
                starts, ownGeneration ? ownership!.FallbackGateRunBy : null, ServiceInstanceId);
            if (refunded != starts)
                _logger.LogInformation(
                    "batch-fallback-gate-restart-refund task={TaskKey} attempt={AttemptId} chargedStarts={Starts} previousInstance={Instance}",
                    pending.Subject.TaskKey, pending.ReviewAttemptId, refunded, ownership!.FallbackGateRunBy);
            starts = refunded;
            // AGT-3694: a stalled flight that ignored its cancellation may still
            // hold a gate; its resume escalates instead of starting a second one.
            var detached = DetachedFallback(pending.ReviewAttemptId);
            if (starts >= FallbackGateStartBudget || detached is not null)
            {
                await EscalateFallbackAsync(task, pending, detached is not null
                        ? $"GateInfra: per-task gate flight stalled in {detached.Stage} since "
                          + $"{detached.StageSinceUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC and did not stop after "
                          + $"its cancellation; {FallbackAttempts(ownership, pending)}"
                        : $"GateInfra: per-task gate interrupted {starts} times; {FallbackAttempts(ownership, pending)}",
                    infrastructure: true, recordInStore, ct).ConfigureAwait(false);
                RecordFallbackSuites(pending, "escalated");
                return FallbackSettled(pending);
            }
            // AGT-3746: while the gate host is unreachable only a due probe
            // starts; every other gate keeps its active marker and waits.
            if (!_hostOutage.TryStartRun())
            {
                if (ownership?.ReviewAttemptId != pending.ReviewAttemptId || !ownership.FallbackGateActive)
                    BatchGateOwnershipStore.Write(task.FolderPath,
                        new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject, FallbackGateActive: true));
                HoldForGateHost(pending.Subject.TaskKey, task.WatchPath);
                return false;
            }
            FallbackStage(pending, PerTaskFallbackWaitKinds.PerTaskSlot);
            // AGT-3466: wait for a per-task slot before the subject is chosen,
            // so the merged candidate is built on the tip the gate meets. The
            // slot is released when the gate returns, before any retest.
            using var gateSlot = await EnterPerTaskGateAsync(pending, ct).ConfigureAwait(false);
            if (UsesPostMerge(pending.Subject.Project)) return false;
            FallbackStage(pending, PerTaskFallbackWaitKinds.Preparing);
            // AGT-3434: the gate tests the delivery merged onto the current
            // integration tip. A conflict goes to the agent without a gate.
            var ownBase = ownership?.ReviewAttemptId == pending.ReviewAttemptId && ownership.FallbackOwnBase;
            var subject = PrepareFallbackSubject(pending, ownership, ownBase, ct);
            if (subject.Kind == PerTaskFallbackSubjectKind.MergeRound)
            {
                gateSlot.Dispose();
                await StartFallbackMergeRoundAsync(task, pending, subject, recordInStore, ct)
                    .ConfigureAwait(false);
                return FallbackSettled(pending);
            }
            if (ownBase)
                evidence = Path.Combine(TaskPaths.LogsDir(task.FolderPath),
                    FallbackOwnBaseEvidenceName(pending.ReviewAttemptId));
            var started = _time.GetUtcNow();
            BatchGateOwnershipStore.Write(task.FolderPath,
                new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                    FallbackGateActive: true, FallbackGateStarts: starts + 1,
                    FallbackBaseSha: subject.BaseSha,
                    FallbackCandidateSha: subject.Merged ? subject.TestedSha : null,
                    FallbackCandidateTreeSha: subject.TreeSha, FallbackOwnBase: ownBase,
                    FallbackGateRunBy: ServiceInstanceId));
            // AGT-3414: classify the exact tree this fallback gate tests.
            var level = FallbackTestLevel(pending, subject);
            Lane(pending, "gate-requested", level: level,
                reason: subject.Merged ? "per-task-fallback" : "per-task-fallback-own-base");
            _logger.LogInformation(
                "batch-fallback-subject task={TaskKey} attempt={AttemptId} kind={Kind} tested={TestedSha} base={BaseSha} reason={Reason}",
                pending.Subject.TaskKey, pending.ReviewAttemptId, subject.Kind, subject.TestedSha,
                subject.BaseSha ?? "own", subject.Reason);
            if (subject.Merged)
                _git.PinFallbackCandidate(pending.RepositoryPath, pending.ReviewAttemptId, subject.TestedSha);
            BuildTestGateResult gate;
            try
            {
                while (AnyBatchRunning() || _store.ListManifests().Any(manifest =>
                           BatchEnabled(manifest.Scope.Project)
                           && _store.LatestState(manifest.BatchId).Phase == BatchPhase.Formed))
                {
                    FallbackStage(pending, PerTaskFallbackWaitKinds.BatchSlot);
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                // AGT-3856: partners can arrive while the suite waits. A card a
                // batch gates anyway returns to the batch queue instead.
                if (recordInStore && PerTaskSuiteRefusal(pending, subject.BaseSha) is { } refusal)
                {
                    RefusePerTaskSuite(task, pending, refusal);
                    return false;
                }
                FallbackStage(pending, PerTaskFallbackWaitKinds.GateRunning);
                started = _time.GetUtcNow();
                // AGT-3466: the per-task slot taken above already keeps the batch slot free.
                gate = await _gate.RunAsync(new BuildTestGateRequest(
                        pending.RepositoryPath, subject.TestedSha, "batch-fallback")
                    {
                        Project = pending.Subject.Project,
                        JobId = pending.Subject.TaskKey,
                        IntegrationRef = subject.BaseSha,
                        LedgerTriggerEvent = "fallback:" + pending.ReviewAttemptId,
                        LedgerProfile = pending.Subject.GateProfileDigest,
                        SubjectRef = subject.Merged ? subject.TestedSha : pending.Subject.ResultRef,
                        RequiredTestLevel = level,
                        ReserveBatchSlot = ConfiguredGateSlots() > 1,
                        TestExecution = _settings.Get(pending.Subject.Project).TestExecution,
                        // AGT-3856: the suite waits while a batch gate and one other full suite run.
                        OnBatchLaneWaiting = reason =>
                        {
                            FallbackStage(pending, PerTaskFallbackWaitKinds.BatchSlot);
                            Lane(pending, "gate-token-waiting", level: level, reason: reason);
                        },
                        OnMachineGateSlotWaiting = (busy, total) =>
                        {
                            FallbackStage(pending, PerTaskFallbackWaitKinds.MachineGateSlot);
                            _queueStalls.Waiting(pending.Subject.Project, pending.ReviewAttemptId, busy, total);
                        },
                        OnMachineGateAcquired = () =>
                        {
                            FallbackStage(pending, PerTaskFallbackWaitKinds.GateRunning);
                            var activeOwnership = BatchGateOwnershipStore.Read(task.FolderPath);
                            if (activeOwnership?.ReviewAttemptId == pending.ReviewAttemptId)
                                BatchGateOwnershipStore.Write(task.FolderPath, activeOwnership with
                                {
                                    FallbackGateStartedAtUtc = _time.GetUtcNow(),
                                    FallbackGateHost = _configuration?["RemoteGate:SshHost"] ?? Environment.MachineName,
                                });
                            _queueStalls.Left(pending.ReviewAttemptId);
                        },
                    }, subject.Merged
                        ? CandidatePaths(pending.RepositoryPath, subject.BaseSha!, subject.TestedSha!)
                        : DeliveryPaths(pending.RepositoryPath, pending.Subject.IntegrationBranch, pending.Subject.ResultSha),
                    _settings.Get(pending.Subject.Project).BuildProfile,
                    PostStepMode.Fail,
                    TimeSpan.FromMinutes(_settings.Get(pending.Subject.Project)
                        .BatchGate.GateTimeoutMinutes), ct).ConfigureAwait(false);
                gate = WithLocalDiskPressure(gate);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested
                && FallbackFlightStalled(pending.ReviewAttemptId))
            {
                // AGT-3694: a stalled flight keeps its charged start and its
                // active marker, so the resume counts against the budget.
                _logger.LogWarning(
                    "batch-fallback-gate-stalled task={TaskKey} attempt={AttemptId} start={Start}",
                    pending.Subject.TaskKey, pending.ReviewAttemptId, starts + 1);
                return false;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !recordInStore)
            {
                gate = new BuildTestGateResult(BuildTestGateVerdict.Fail, null, 0, "",
                    "Emergency gate interrupted.", false, false)
                {
                    FailureKind = BuildTestGateFailureKind.Cancellation,
                };
            }
            catch (OperationCanceledException)
            {
                var reason = stopping.IsCancellationRequested
                    ? GateCancellationReasons.Shutdown : GateCancellationReasons.Operator;
                gate = new BuildTestGateResult(BuildTestGateVerdict.Fail, null, 0, "",
                    $"Gate cancelled: {reason}.", false, false)
                { FailureKind = BuildTestGateFailureKind.Cancellation,
                    CancellationReason = reason };
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The active marker stays; the next tick resumes this gate.
                _logger.LogWarning(ex, "batch-fallback-gate-interrupted task={TaskKey} attempt={AttemptId} start={Start}",
                    pending.Subject.TaskKey, pending.ReviewAttemptId, starts + 1);
                return false;
            }
            finally
            {
                gateSlot.Dispose();
                // Every exit, a cancellation included, ends this request's slot wait.
                _queueStalls.Left(pending.ReviewAttemptId);
                if (subject.Merged)
                    _git.PinFallbackCandidate(pending.RepositoryPath, pending.ReviewAttemptId, null);
            }
            if (!stopping.IsCancellationRequested && FallbackFlightStalled(pending.ReviewAttemptId)
                && gate.FailureKind == BuildTestGateFailureKind.Cancellation)
            {
                _logger.LogWarning(
                    "batch-fallback-gate-stalled task={TaskKey} attempt={AttemptId} start={Start}",
                    pending.Subject.TaskKey, pending.ReviewAttemptId, starts + 1);
                return false;
            }
            // The strategy switch owns this cancellation, not the card's gate verdict.
            if (UsesPostMerge(pending.Subject.Project)) return false;
            // A stale result resolves as superseded; a queue overrun returns
            // to the queue. Neither reaches the settlement. A cancellation
            // keeps its own classification below, which supersedes a stale one.
            if (await ResolveBeforeSettlementAsync(task, pending, gate, evidence, started, level,
                    recordInStore, ct)
                    .ConfigureAwait(false))
                return FallbackSettled(pending);
            if (!recordInStore && !ct.IsCancellationRequested
                && gate.FailureKind == BuildTestGateFailureKind.Cancellation)
            {
                // A live host retries either form of cancellation. Reset the
                // start budget while retaining any other ownership evidence.
                if (!Refresh(pending).Subject.CurrentGeneration)
                    BatchGateOwnershipStore.ClearIfReviewAttempt(task.FolderPath,
                        pending.ReviewAttemptId);
                else
                    BatchGateOwnershipStore.Write(task.FolderPath,
                        ownership is { ReviewAttemptId: var id } && id == pending.ReviewAttemptId
                            ? ownership with { FallbackGateActive = true, FallbackGateStarts = 0 }
                            : new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                                FallbackGateActive: true));
                _logger.LogWarning(
                    "batch-emergency-fallback-cancelled task={TaskKey} attempt={AttemptId} reason={Reason}",
                    pending.Subject.TaskKey, pending.ReviewAttemptId, "gate-interrupted");
                return false;
            }
            // The policy defaults an unreported cancellation to operator. Only a
            // reported operator cancel returns to planning; the rest is infra.
            var reportedOperatorCancel = gate.CancellationReason == GateCancellationReasons.Operator;
            if (gate.FailureKind == BuildTestGateFailureKind.Cancellation)
            {
                var live = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath);
                var latest = Refresh(pending);
                var reason = AgentStudio.Runner.MonolithTransitionAdapter.GateCancellation(pending.Subject.ResultSha,
                    latest.Subject.CurrentGeneration ? pending.Subject.ResultSha : null,
                    TaskStates.AutoReview, live?.State, live?.PendingIntent is not null,
                    ct.IsCancellationRequested, gate.CancellationReason);
                gate = GateCancellationResultProjector.Apply(gate, reason);
                if (live is not null)
                    evidence = Path.Combine(TaskPaths.LogsDir(live.FolderPath), Path.GetFileName(evidence));
                _timeline?.Append(live?.FolderPath ?? task.FolderPath, new TimelineEvent
                {
                    Ts = _time.GetUtcNow().UtcDateTime, Kind = "gate-cancelled",
                    Actor = TimelineActors.System, Summary = gate.Reason,
                    Details = new Dictionary<string, string> { ["reason"] = reason },
                });
            }
            RecordFallbackExecution(pending, gate, evidence, started, level);
            if (gate.CancellationReason == GateCancellationReasons.Superseded)
            {
                SupersedeFallbackResult(task, pending, recordInStore);
                return true;
            }
            if (reportedOperatorCancel && recordInStore)
            {
                BatchGateOwnershipStore.Write(task.FolderPath,
                    new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject));
                _store.ClearFallbackCause(pending.Subject.Project, pending.ReviewAttemptId);
                if (_store.HasEject(pending.Subject.Project, pending.Subject.TaskKey))
                    _store.ClearEject(pending.Subject.Project, pending.Subject.TaskKey);
                return false;
            }
            // Only a cancelled (abandoned) pull job lacks a verdict. A budget
            // overrun of the execution phase is a real outcome and escalates.
            if (gate.FailureKind == BuildTestGateFailureKind.Cancellation
                && !stopping.IsCancellationRequested
                && starts + 1 < FallbackGateStartBudget)
            {
                // An abandoned pull job has no test verdict. Keep the review
                // and its durable active marker for the next planner tick.
                BatchGateOwnershipStore.Write(task.FolderPath,
                    new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                        FallbackGateActive: true, FallbackGateStarts: starts + 1));
                Lane(pending, "requeued", reason: "per-task flight cancelled; member re-queued");
                return false;
            }
            // Keep the durable active marker so the next host tick resumes the
            // gate. The service's own stop refunds the start it charged; a crash
            // never reaches this line, so its start stays charged. A remote gate
            // host's shutdown spends the start as before.
            if (gate.CancellationReason == GateCancellationReasons.Shutdown)
            {
                var charged = AgentStudio.Runner.MonolithTransitionAdapter.GateStartsAfterCancellation(
                    starts, gate.CancellationReason, serviceStopping: stopping.IsCancellationRequested);
                if (charged < FallbackGateStartBudget)
                {
                    var current = BatchGateOwnershipStore.Read(task.FolderPath);
                    // The refund settles the start in flight, so no later
                    // instance refunds it a second time.
                    if (current?.ReviewAttemptId == pending.ReviewAttemptId
                        && (current.FallbackGateStarts != charged || current.FallbackGateRunBy is not null))
                        BatchGateOwnershipStore.Write(task.FolderPath,
                            current with { FallbackGateActive = true, FallbackGateStarts = charged,
                                FallbackGateRunBy = null });
                    _logger.LogInformation(
                        "batch-fallback-gate-interrupted-by-shutdown task={TaskKey} attempt={AttemptId} chargedStarts={Starts}",
                        pending.Subject.TaskKey, pending.ReviewAttemptId, charged);
                    return false;
                }
            }
            if (gate.Verdict != BuildTestGateVerdict.Ok
                || !string.Equals(gate.TestedSha, subject.TestedSha,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (gate.FailureKind == BuildTestGateFailureKind.Cancellation)
                {
                    await EscalateFallbackAsync(task, pending,
                        $"GateInfra: per-task flight could not run: {gate.Reason}; retried {FallbackGateStartBudget - 1} times",
                        infrastructure: true, recordInStore, ct).ConfigureAwait(false);
                    RecordFallbackSuites(pending, "escalated");
                    return FallbackSettled(pending);
                }
                if (await TipIsRedAsync(task, pending, subject, gate, ct).ConfigureAwait(false))
                {
                    // What the old base protected: a red integration branch
                    // does not escalate a delivery that is green on its own.
                    _logger.LogWarning(
                        "batch-fallback-red-tip task={TaskKey} attempt={AttemptId} tip={Tip}: retesting the delivery on its own base",
                        pending.Subject.TaskKey, pending.ReviewAttemptId, subject.BaseSha);
                    BatchGateOwnershipStore.Write(task.FolderPath,
                        new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                            FallbackGateActive: true, FallbackOwnBase: true));
                    return await RunPerTaskFallbackCoreAsync(pending, ct, recordInStore)
                        .ConfigureAwait(false);
                }
                var infrastructure = BatchGateProbeClassifier.Classify(gate, subject.TestedSha!)
                    == BatchGateFailureClass.InfrastructureRed;
                await EscalateFallbackAsync(task, pending,
                    FallbackGateFailureReason(gate), infrastructure,
                    recordInStore, ct,
                    category: gate.ProjectDefinitionIncompatible
                        ? AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible
                        : HumanReviewEscalationCategories.AutoReviewEscalation).ConfigureAwait(false);
                RecordFallbackSuites(pending, "escalated");
                return FallbackSettled(pending);
            }
            // FallbackTestedSha keeps naming the delivery whose gate passed;
            // lane release and acceptance compare it with the result SHA.
            ownership = new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                FallbackTestedSha: pending.Subject.ResultSha,
                FallbackEvidencePath: Path.GetFileName(evidence),
                FallbackBaseSha: subject.BaseSha,
                FallbackCandidateSha: subject.Merged ? subject.TestedSha : null,
                FallbackCandidateTreeSha: subject.TreeSha, FallbackOwnBase: ownBase);
            BatchGateOwnershipStore.Write(task.FolderPath, ownership);
            // The review passed its gate; its queue wait no longer counts.
            _store.ClearQueueWait(pending.ReviewAttemptId);
        }
        ownership ??= new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject);
        if (!patchEquivalent)
        {
            // The coordinator opens its own lane sequence for the same delivery.
            FallbackStage(pending, PerTaskFallbackWaitKinds.Integration);
            Lane(pending, "handed-off", reason: "per-task-fallback");
            var result = await _directIntegration.EnqueueAsync(new RemoteDeliveryIntegrationRequest(
                task.ProjectName, task.Id, task.FolderPath, task.WatchPath,
                pending.Subject.IntegrationBranch, pending.IntegrationStrategy,
                pending.PipelineType, pending.Subject.ReviewCompletedAtUtc)).ConfigureAwait(false);
            if (containedInSha is null && result.Outcome.IsSuccessfulIntegration())
                RecordFallbackSuites(pending, "published", result);
            else if (containedInSha is null && result.Outcome == MergeIntoIntegrationOutcome.GateFailed)
                RecordFallbackSuites(pending, "publish-failed", result);
            if (!result.Outcome.IsSuccessfulIntegration())
            {
                if (AcceptedIntegrationFailureCodes.For(result) == AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible)
                {
                    await EscalateFallbackAsync(task, pending, result.Error!,
                        infrastructure: false, recordInStore, ct,
                        category: AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible).ConfigureAwait(false);
                    return FallbackSettled(pending);
                }
                if (result.FailureCode == AcceptedIntegrationFailureCodes.GateCapacity)
                {
                    await EscalateFallbackAsync(task, pending, HumanReviewEscalation.FormatReason(
                            GateQueueStallPolicy.GateCapacityCategory, result.Error ?? "Gate capacity exhausted."),
                        infrastructure: true, recordInStore, ct,
                        category: GateQueueStallPolicy.GateCapacityCategory).ConfigureAwait(false);
                    return FallbackSettled(pending);
                }
                // A contained member whose tree already failed its gate has a
                // verdict; replaying the no-op on every tick would not change it.
                if (containedInSha is not null && result.Outcome == MergeIntoIntegrationOutcome.GateFailed)
                    await EscalateFallbackAsync(task, pending,
                        result.Error ?? "integration-unverified", infrastructure: false,
                        recordInStore, ct).ConfigureAwait(false);
                return FallbackSettled(pending);
            }
            if (UsesPostMerge(pending.Subject.Project) && ownership.FallbackTestedSha is null
                && ReviewSubjectStore.IsValidResultSha(result.MergedSha))
            {
                // Persist publication evidence for lane admission without inventing a full-suite green.
                ownership = RecordContainment(task, pending, result.MergedSha!, fallbackIntegrated: true);
            }
            else
                BatchGateOwnershipStore.Write(task.FolderPath,
                    ownership with { FallbackIntegrated = true });
        }
        var strategyHandoff = UsesPostMerge(pending.Subject.Project) && ownership.FallbackTestedSha is null;
        const string handoffReason = "Integrated under the post-merge testing strategy; integration evidence is recorded and tests run afterwards.";
        var fallbackRelease = new BatchGateOutcome(FallbackReleaseKey(pending, ownership.ContainedInSha ?? containedInSha),
            strategyHandoff ? handoffReason : containedInSha is null
                ? FallbackPassedReason(ownership)
                : "The integration branch already contained the result SHA.");
        if (HoldForEngineBatchDecision(task, pending.ReviewAttemptId, fallbackRelease)) return false;
        RecordBatchShadowIntent(task, pending.ReviewAttemptId, fallbackRelease);
        var moved = await _transitions.MoveAsync(task.Id, TaskStates.HumanReview,
            task.WatchPath, ct, cause: $"batch-fallback:{pending.ReviewAttemptId}",
            suppressProductExecution: true,
            expectedSourceState: TaskStates.AutoReview,
            transitionCause: LaneChangeCauses.ReviewVerdict,
            transitionDetail: strategyHandoff ? "strategy-handoff-integrated"
                : containedInSha is null ? "per-task-gate-passed" : AlreadyIntegratedResolution)
            .ConfigureAwait(false);
        if (moved.Status == MoveJobStatus.Success)
        {
            RecordBatchShadowOutcome(task, pending.ReviewAttemptId, fallbackRelease);
            if (recordInStore)
                _store.ResolvePending(pending.ReviewAttemptId,
                    strategyHandoff ? "strategy-handoff-integrated"
                        : containedInSha is null ? "per-task-gate" : AlreadyIntegratedResolution);
            _reviewJournal.RecordRemoteReviewParkVerdict(task.ProjectName, task.Id,
                moved.NewFolderPath ?? task.FolderPath, "Pass",
                strategyHandoff ? handoffReason : containedInSha is null
                    ? FallbackPassedReason(ownership)
                    : $"The integration branch already contained the result SHA at {containedInSha}; "
                      + "no batch candidate and no gate ran.");
        }
        else WithdrawBatchShadowIntent(fallbackRelease);
        return moved.Status == MoveJobStatus.Success;
    }

    private bool FallbackSettled(BatchGatePendingRecord pending)
        => _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath) is { State: not TaskStates.AutoReview };

    private void RecordFallbackExecution(BatchGatePendingRecord pending, BuildTestGateResult gate,
        string evidence, DateTimeOffset started, string level)
    {
        FallbackGateEvidence.Write(evidence, gate);
        var task = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath);
        if (task is not null) DeliveryFailureEvidence.RecordGate(task.FolderPath, gate);
        // Every per-task gate that ran costs host minutes, emergency
        // fallbacks included; only the queue mutations depend on recordInStore.
        _store.RecordExecution(new BatchGateExecutionFact(
            pending.Subject.Project, null, null,
            gate.TestedSha ?? pending.Subject.ResultSha,
            gate.CancellationReason ?? gate.Verdict.ToString(), Environment.MachineName,
            started, _time.GetUtcNow(), gate.GateQueueWaitMs, 0, evidence,
            gate.DurationMs));
        Lane(pending, "gate-finished", level: level,
            durationMs: gate.DurationMs, queueWaitMs: gate.GateQueueWaitMs,
            outcome: gate.Verdict.ToString(), reason: "per-task-fallback");
    }

    /// <summary>A delivery's own changed paths, or null when Git cannot tell.</summary>
    private IReadOnlyList<string>? DeliveryPaths(string repo, string branch, string resultSha)
    {
        try { return BatchGateDeliveryDiff.ChangedPaths(_git, repo, branch, resultSha); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "batch-gate-delivery-diff-unavailable sha={Sha}", resultSha);
            return null;
        }
    }

    private string FallbackTestLevel(BatchGatePendingRecord pending, PerTaskFallbackSubject subject)
    {
        IReadOnlyList<string>? paths;
        if (subject.Merged)
        {
            try
            {
                paths = _git.ChangedPathsAgainstMergeBase(pending.RepositoryPath,
                    subject.BaseSha!, subject.TestedSha!);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "batch-fallback-candidate-diff-unavailable sha={Sha}",
                    subject.TestedSha);
                paths = null;
            }
        }
        else
            paths = DeliveryPaths(pending.RepositoryPath, pending.Subject.IntegrationBranch,
                pending.Subject.ResultSha);
        if (HasTestSelection(pending.RepositoryPath)) return TestExecutionLevels.WorkPackage;
        return BatchGatePolicy.GateTestLevel([pending.Subject], paths,
            BuildStepPlanned(pending.RepositoryPath, pending.Subject.Project));
    }

    /// <summary>
    /// The test level of a batch candidate: its members' flags and the
    /// candidate's own diff against the manifest base (AGT-3414).
    /// </summary>
    private string BatchTestLevel(BatchGateManifest manifest, string repo, string candidateSha)
    {
        IReadOnlyList<string>? paths;
        try { paths = _git.ChangedPathsAgainstMergeBase(repo, manifest.BaseSha, candidateSha); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "batch-gate-candidate-diff-unavailable batch={BatchId}", manifest.BatchId);
            paths = null;
        }
        if (HasTestSelection(repo)) return TestExecutionLevels.WorkPackage;
        return BatchGatePolicy.GateTestLevel(manifest.Members, paths,
            BuildStepPlanned(repo, manifest.Scope.Project));
    }

    private static bool HasTestSelection(string repo)
        => AgentStudio.TaskServer.Contracts.ProjectDefinitionReader.ReadWorkspace(repo)
            .Definition?.TestSelection.Count > 0;

    private IReadOnlyList<string>? BatchSelectionPaths(BatchGateManifest manifest, string repo, string candidateSha)
    {
        var candidate = CandidatePaths(repo, manifest.BaseSha, candidateSha);
        if (candidate is null) return null;
        var paths = new HashSet<string>(candidate, StringComparer.OrdinalIgnoreCase);
        foreach (var member in manifest.Members)
        {
            var memberPaths = CandidatePaths(repo, manifest.BaseSha, member.ResultSha);
            if (memberPaths is null) return null;
            paths.UnionWith(memberPaths);
        }
        return paths.Order(StringComparer.Ordinal).ToArray();
    }

    private IReadOnlyList<string>? CandidatePaths(string repo, string baseSha, string candidateSha)
    {
        try { return _git.ChangedPathsAgainstMergeBase(repo, baseSha, candidateSha); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "gate-selection-diff-unavailable candidate={CandidateSha}", candidateSha);
            return null;
        }
    }

    // A documentation-only delivery cannot change the command inventory: its
    // project files are not documentation. The checkout's plan stands for it.
    private bool BuildStepPlanned(string repo, string project)
    {
        try
        {
            return VerifyCommandPlanner.Plan(repo, _settings.Get(project).BuildProfile).Commands
                .Any(command => command.Kind != VerifyCommandKind.Test);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "batch-gate-command-plan-unavailable project={Project}", project);
            return false;
        }
    }

    private static IReadOnlyList<VerifyCommand> AtLevel(StagedVerifyPlan selection, string level)
        => level == TestExecutionLevels.BuildOnly && selection.Audit.Selector != DeterministicTestScope.PackageImpactSelector
            ? selection.Commands.Where(command => command.Kind != VerifyCommandKind.Test).ToArray()
            : selection.Commands;

    private static string FallbackReleaseKey(BatchGatePendingRecord pending, string? containedInSha)
        => $"batch-fallback:{pending.ReviewAttemptId}:{containedInSha ?? pending.Subject.ResultSha}";

    /// <summary>One red per-task gate outcome per review generation (AGT-3234).</summary>
    private static string FallbackRedKey(BatchGatePendingRecord pending)
        => $"batch-fallback-red:{pending.ReviewAttemptId}:{pending.Subject.ResultSha}";

    private bool EngineDecisionPending(string occurrenceKey)
    {
        var orchestration = Service<MonolithOrchestrationStore>();
        var run = orchestration?.GetByIdempotencyKey(occurrenceKey);
        return run is not null && orchestration!.GetOccurrence(run.RunId) is { Shadow: false }
            && run.Status is "pending" or "leased" or "applying";
    }

    /// <summary>
    /// AGT-3234: one real gate outcome of a batch member for the GateResult
    /// profile. A release (batch pass, per-task gate pass, containment) moves
    /// the card to Human Review. A red per-task gate escalates it: the batch
    /// route grants no automatic fix round, which the payload states as a card
    /// round budget of zero. A release keeps the payload it had before, so a
    /// replayed release finds its occurrence; without a failed gate the round
    /// budget takes no part in the decision.
    /// </summary>
    private sealed record BatchGateOutcome(string OccurrenceKey, string Reason, bool Failed = false,
        bool Infrastructure = false)
    {
        public string TargetState => Failed ? TaskStates.Escalated : TaskStates.HumanReview;
        public int MaximumCardRounds => Failed ? 0 : 1;

        public string Payload(string reviewAttemptId) => Failed
            ? JsonSerializer.Serialize(new
            {
                monolithGateResult = true,
                gateAttemptId = reviewAttemptId,
                reviewAttemptId,
                automaticRoundsUsed = 0,
                maximumCardRounds = MaximumCardRounds,
                gateReason = Reason,
                infrastructureFailure = Infrastructure,
                gates = new[] { new { status = "failed" } },
            })
            : JsonSerializer.Serialize(new
            {
                monolithGateResult = true,
                gateAttemptId = reviewAttemptId,
                reviewAttemptId,
                automaticRoundsUsed = 0,
                maximumCardRounds = MaximumCardRounds,
                targetState = TaskStates.HumanReview,
                reviewOutcome = "Pass",
                gateReason = Reason,
                gates = new[] { new { status = "passed" } },
            });
    }

    private bool HoldForEngineBatchDecision(TaskInfo task, string reviewAttemptId, BatchGateOutcome outcome)
    {
        if (_configuration is null) return false;
        var mode = MonolithTransitionSwitch.For(_configuration, "GateResult");
        if (EngineDecisionPending(outcome.OccurrenceKey)) return true;
        if (mode == OrchestrationExecutionMode.Monolith) return false;
        var orchestration = Service<MonolithOrchestrationStore>()
            ?? throw new InvalidOperationException("The orchestration authority is unavailable.");
        // A retry after promotion must not inherit the shadow occurrence. The
        // engine applier never claims shadow runs, so that would hold the card.
        var prior = orchestration.GetByIdempotencyKey(outcome.OccurrenceKey);
        var occurrenceKey = mode == OrchestrationExecutionMode.Engine && prior is not null
            && orchestration.GetOccurrence(prior.RunId)?.Shadow == true
                ? outcome.OccurrenceKey + ":engine" : outcome.OccurrenceKey;
        if (occurrenceKey != outcome.OccurrenceKey && EngineDecisionPending(occurrenceKey)) return true;
        var source = _authority.GetTaskProjection(task.Key ?? task.Id).CurrentRunAttempt
            ?? throw new InvalidOperationException("The batch source attempt is unavailable.");
        // A repeated outcome of the same generation, such as a red gate that
        // ran again after its escalation failed, reuses the first occurrence:
        // its facts may differ in wording, and the generation decides once.
        var occurrence = orchestration.GetByIdempotencyKey(occurrenceKey)
            ?? orchestration.Create(task.ProjectName, task.Id,
                AgentStudio.TaskServer.Contracts.OrchestrationStage.GateDispatch,
                outcome.Payload(reviewAttemptId), occurrenceKey,
                TaskStates.AutoReview, source.AttemptId, source.LastFence,
                source.AuthorityEpoch, profile: "GateResult",
                shadow: mode == OrchestrationExecutionMode.Shadow);
        if (mode == OrchestrationExecutionMode.Shadow) return false;
        if (orchestration.GetOccurrence(occurrence.RunId)?.Shadow == true)
            throw new InvalidOperationException("The engine gate occurrence is shadow-only.");
        if (occurrence.Status is "pending" or "leased" or "applying")
            EngineDecisionWaitMarker.Write(task.FolderPath, occurrence.RunId);
        _scanner.PublishCoreFromKnownFolder(task.FolderPath);
        _scanner.InvalidateCache();
        return true;
    }

    /// <summary>
    /// The shadow comparison counts only an applied monolith outcome. The
    /// decision is saved as an intent before the lane move and becomes the
    /// receipt after the move succeeded, so a failed lane move never matches
    /// the engine. If the process stops after the move, the card has left
    /// AutoReview and no replay reaches this path; recovery then reads the
    /// intent and the lane.
    /// </summary>
    private void RecordBatchShadowIntent(TaskInfo task, string reviewAttemptId, BatchGateOutcome outcome)
    {
        if (BatchShadowOccurrence(outcome.OccurrenceKey) is not { } shadow) return;
        if (HasBatchShadowReceipt(shadow)) return;
        var decision = BatchShadowDecision(task, reviewAttemptId, outcome);
        shadow.Store.RecordMonolithIntent(shadow.RunId, decision.Action.ToString(), decision.Reason,
            outcome.TargetState);
    }

    private void WithdrawBatchShadowIntent(BatchGateOutcome outcome)
    {
        if (BatchShadowOccurrence(outcome.OccurrenceKey) is { } shadow)
            shadow.Store.WithdrawMonolithIntent(shadow.RunId);
    }

    private void RecordBatchShadowOutcome(TaskInfo task, string reviewAttemptId, BatchGateOutcome outcome)
    {
        if (BatchShadowOccurrence(outcome.OccurrenceKey) is not { } shadow) return;
        if (HasBatchShadowReceipt(shadow)) return;
        var decision = BatchShadowDecision(task, reviewAttemptId, outcome);
        shadow.Store.RecordMonolithDecision(shadow.RunId, decision.Action.ToString(), decision.Reason);
    }

    private static bool HasBatchShadowReceipt((MonolithOrchestrationStore Store, string RunId) shadow)
        => shadow.Store.GetOccurrence(shadow.RunId)?.MonolithReceipt is not null;

    private (MonolithOrchestrationStore Store, string RunId)? BatchShadowOccurrence(string occurrenceKey)
    {
        var orchestration = Service<MonolithOrchestrationStore>();
        var run = orchestration?.GetByIdempotencyKey(occurrenceKey);
        return run is null || orchestration!.GetOccurrence(run.RunId) is not { Shadow: true }
            ? null : (orchestration, run.RunId);
    }

    private static TransitionDecision BatchShadowDecision(TaskInfo task, string reviewAttemptId, BatchGateOutcome outcome)
        => AgentStudio.Runner.MonolithTransitionAdapter.StageGateTransition(task.Id, reviewAttemptId,
            outcome.Failed ? 1 : 0, 0, outcome.MaximumCardRounds, outcome.Infrastructure).Transition!;

    private static string FallbackGateFailureReason(BuildTestGateResult gate)
    {
        var reason = gate.Reason ?? (gate.IsInfrastructureFailure ? "GateInfra" : "deterministic-suite-red");
        var failedTests = BatchGateProbeClassifier.FailedTests(gate);
        return !gate.IsInfrastructureFailure && failedTests.Count > 0
            ? "Failing tests: " + string.Join(", ", failedTests) + ". " + reason
            : reason;
    }

    /// <summary>
    /// AGT-3234: the batch effects of an applied engine GateResult decision
    /// that does not release the member (Escalate, ReturnToReady). They match
    /// a red per-task gate's escalation by the monolith: a lane event, no batch
    /// ownership, which would refuse the card's later release, and a resolved
    /// queue entry. A repeated application changes nothing.
    /// </summary>
    public void LeaveAfterEngineGateDecision(TaskInfo task, string reviewAttemptId, string reason,
        bool infrastructure)
    {
        var pending = _store.ListPending().FirstOrDefault(item => item.ReviewAttemptId == reviewAttemptId);
        if (pending is not null)
            Lane(pending, "ejected", outcome: infrastructure ? "GateInfra" : "GateFailed", reason: reason);
        BatchGateOwnershipStore.ClearIfReviewAttempt(task.FolderPath, reviewAttemptId);
        if (pending is not null) _store.ResolvePending(reviewAttemptId, "per-task-gate-red");
    }

    /// <summary>Pending-queue resolution of a member that left as integrated (AGT-3103).</summary>
    internal const string AlreadyIntegratedResolution = "already-integrated";

    /// <summary>
    /// AGT-3103: the durable evidence of a member that left the queue because
    /// the integration branch already contained its result SHA. The lane
    /// release guard reads it instead of a gate verdict.
    /// </summary>
    private BatchGateOwnership RecordContainment(TaskInfo task,
        BatchGatePendingRecord pending, string containedInSha, bool fallbackIntegrated)
    {
        var ownership = BatchGateOwnershipStore.RecordContainment(task.FolderPath,
            new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject),
            containedInSha, _time, fallbackIntegrated);
        // The lane guard reads integration attribution before it permits the
        // move, and a patch equivalent result is no ancestor of the branch.
        if (!_mutations.AppendIntegrationRecordOnFolder(task.FolderPath,
                BatchGateOwnershipStore.ContainmentMapping(ownership, _time.GetUtcNow())).Succeeded)
            throw new IOException("Batch containment mapping could not be recorded.");
        _logger.LogInformation(
            "batch-member-already-integrated task={TaskKey} attempt={AttemptId} result={ResultSha} containedIn={ContainedIn}",
            pending.Subject.TaskKey, pending.ReviewAttemptId, pending.Subject.ResultSha, containedInSha);
        return ownership;
    }

    /// <summary>
    /// A red per-task gate, interrupted gate, or gate capacity failure of the
    /// current review. The outcome is observed in Shadow mode and held for the
    /// engine in Engine mode. A stale generation resolves as superseded.
    /// </summary>
    private async Task EscalateFallbackAsync(TaskInfo task, BatchGatePendingRecord pending,
        string reason, bool infrastructure, bool recordInStore, CancellationToken ct,
        string category = HumanReviewEscalationCategories.AutoReviewEscalation, bool engineStalled = false,
        string? occurrenceKey = null, string? laneOutcome = null, string? resolution = null)
    {
        var capacity = category == GateQueueStallPolicy.GateCapacityCategory;
        var review = _authority.GetTaskProjection(pending.Subject.TaskKey).CurrentReviewAttempt;
        if (review?.AttemptId != pending.ReviewAttemptId || !Refresh(pending).Subject.CurrentGeneration)
        {
            _logger.LogWarning(
                "batch-fallback-escalation-superseded task={TaskKey} attempt={AttemptId} reason={Reason}",
                pending.Subject.TaskKey, pending.ReviewAttemptId, reason);
            SupersedeFallbackResult(task, pending, recordInStore);
            return;
        }
        if (infrastructure && !capacity)
        {
            category = HumanReviewEscalationCategories.GateInfrastructure;
            reason = HumanReviewEscalation.FormatReason(category, GateDiskPressure.Names(reason)
                // AGT-3866: a full disk is named, not reported as a generic gate failure.
                ? "The verification gate failed while the gate host was under disk pressure. "
                    + "Free disk space on the gate host, then retry the gate. "
                    + "Gate detail: " + reason.Trim().TrimEnd('.')
                : "The verification gate could not run or complete. "
                    + "Check the remote gate host and worker, then retry the gate. "
                    + "You can also disable batch verification for this project. "
                    + "Gate detail: " + reason.Trim().TrimEnd('.'));
        }
        else if (category == AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible)
            reason = HumanReviewEscalation.FormatReason(category, reason);
        var red = new BatchGateOutcome(occurrenceKey ?? FallbackRedKey(pending), reason, Failed: true,
            Infrastructure: infrastructure);
        // AGT-3694: after a stalled engine decision was superseded the card is
        // parked for an operator; no new occurrence waits for the same engine.
        if (!engineStalled && HoldForEngineBatchDecision(task, pending.ReviewAttemptId, red)) return;
        if (!engineStalled) RecordBatchShadowIntent(task, pending.ReviewAttemptId, red);
        var movedRed = await _reviewJournal.EscalateAsync(task.Id,
            task.WatchPath, task.ProjectName, category, reason, ct,
            authorityWrite: new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, $"batch-fallback-escalation:{review.AttemptId}"),
            expectedSourceState: TaskStates.AutoReview).ConfigureAwait(false);
        if (movedRed.Status == MoveJobStatus.SourceStateMismatch)
        {
            WithdrawBatchShadowIntent(red);
            _logger.LogWarning(
                "batch-fallback-escalation-refused task={TaskKey} attempt={AttemptId} message={Message}",
                pending.Subject.TaskKey, pending.ReviewAttemptId, movedRed.Message);
            SupersedeFallbackResult(task, pending, recordInStore);
            return;
        }
        if (movedRed.Status != MoveJobStatus.Success)
        {
            WithdrawBatchShadowIntent(red);
            return;
        }
        RecordBatchShadowOutcome(task, pending.ReviewAttemptId, red);
        Lane(pending, "ejected", outcome: laneOutcome ?? (capacity ? "GateCapacity"
            : infrastructure ? "GateInfra" : "GateFailed"), reason: reason);
        BatchGateOwnershipStore.ClearIfReviewAttempt(
            movedRed.NewFolderPath ?? task.FolderPath, pending.ReviewAttemptId);
        if (recordInStore)
            _store.ResolvePending(pending.ReviewAttemptId,
                resolution ?? (capacity ? category : "per-task-gate-red"));
        // The escalation ends the generation's wait; a release grants a fresh cap.
        _store.ClearQueueWait(pending.ReviewAttemptId);
    }

    private BatchGatePendingRecord Refresh(BatchGatePendingRecord pending)
    {
        var subject = pending.Subject;
        var projection = _authority.GetTaskProjection(subject.TaskKey);
        var task = _scanner.FindJob(subject.TaskKey, pending.WatchPath);
        var settings = _settings.Get(subject.Project);
        var ownership = task is null ? null : BatchGateOwnershipStore.Read(task.FolderPath);
        var current = CurrentGeneration(pending, task, projection);
        return pending with
        {
            Subject = subject with
            {
                CurrentGeneration = current,
                ActivePerTaskGate = ownership?.FallbackGateActive == true
                    || ownership?.FallbackIntegrated == true
                    || FallbackInFlight(pending.ReviewAttemptId),
                OwningBatchId = ownership?.BatchId,
                GateProfileDigest = GateProfile(settings.BuildProfile, pending.RepositoryPath),
                PlatformVersion = PlatformVersion(),
                FencingToken = projection.CurrentRunAttempt?.LastFence ?? subject.FencingToken,
                DeliveryEpoch = projection.CurrentRunAttempt?.AuthorityEpoch
                    ?? subject.DeliveryEpoch,
                ResultRef = projection.CurrentRunAttempt?.ResultEnvelope?.ImmutableRemoteRef
                    ?? subject.ResultRef,
                ResultSha = projection.CurrentRunAttempt?.ResultEnvelope?.ResultSha
                    ?? subject.ResultSha,
            },
        };
    }

    private static bool CurrentGeneration(BatchGatePendingRecord pending, TaskInfo? task,
        AttemptAuthorityProjection projection)
    {
        var subject = pending.Subject;
        return task is { State: TaskStates.AutoReview, PendingIntent: null }
            && projection.CurrentRunAttempt?.AttemptId == subject.RunAttempt
            && projection.CurrentReviewAttempt?.AttemptId == pending.ReviewAttemptId
            && (projection.CurrentReviewAttempt.Outcome is ReviewTerminalOutcome.Pass
                or ReviewTerminalOutcome.IntegrationBranchDefect)
            && string.Equals(projection.CurrentReviewAttempt.TestedResultSha,
                subject.ResultSha, StringComparison.OrdinalIgnoreCase)
            && string.Equals(projection.CurrentRunAttempt.ResultEnvelope?.ResultSha,
                subject.ResultSha, StringComparison.OrdinalIgnoreCase)
            && projection.CurrentRunAttempt.ResultEnvelope?.ImmutableRemoteRef == subject.ResultRef
            && projection.CurrentRunAttempt.LastFence == subject.FencingToken
            && projection.CurrentRunAttempt.AuthorityEpoch == subject.DeliveryEpoch;
    }

    private void ResolveSuperseded(BatchGatePendingRecord pending, string reason)
    {
        Lane(pending, "ejected", outcome: "Superseded", reason: reason);
        var task = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath);
        if (task is not null)
            BatchGateOwnershipStore.ClearIfReviewAttempt(task.FolderPath,
                pending.ReviewAttemptId);
        _store.ResolvePending(pending.ReviewAttemptId, reason);
        _store.ClearQueueWait(pending.ReviewAttemptId);
    }

    /// <summary>
    /// A per-task gate result of a review generation that is no longer current:
    /// the queued record resolves as superseded, an emergency gate only drops
    /// its ownership. The card keeps its lane.
    /// </summary>
    private void SupersedeFallbackResult(TaskInfo task, BatchGatePendingRecord pending, bool recordInStore)
    {
        if (recordInStore || _store.IsQueued(pending.ReviewAttemptId))
        {
            ResolveSuperseded(pending, "superseded");
            return;
        }
        BatchGateOwnershipStore.ClearIfReviewAttempt(
            _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath)?.FolderPath ?? task.FolderPath,
            pending.ReviewAttemptId);
        _store.ClearQueueWait(pending.ReviewAttemptId);
    }

    // AGT-3070: typed lane events for batch-deferred deliveries. The durable
    // batch enqueue sequence identifies the delivery; an emergency fallback
    // was never enqueued, has no sequence and records nothing.
    private void Lane(BatchGatePendingRecord pending, string kind,
        DateTimeOffset? deliveredAtUtc = null, long? queueWaitMs = null,
        long? durationMs = null, long? publicationLockWaitMs = null,
        string? level = null, string? outcome = null, string? reuseToken = null,
        string? reason = null, string? receipt = null,
        string? holdingProject = null)
    {
        if (pending.Subject.EnqueueSequence <= 0) return;
        var folder = _scanner.FindJob(pending.Subject.TaskKey, pending.WatchPath)?.FolderPath
            ?? pending.JobFolderPath;
        IntegrationLaneEvents.Append(folder, pending.Subject.Project, pending.Subject.TaskKey,
            kind, sequence: pending.Subject.EnqueueSequence, deliveredAtUtc: deliveredAtUtc,
            queueWaitMs: queueWaitMs, durationMs: durationMs,
            publicationLockWaitMs: publicationLockWaitMs, level: level, outcome: outcome,
            reuseToken: reuseToken, reason: reason, receipt: receipt,
            holdingProject: holdingProject, atUtc: _time.GetUtcNow());
    }

    private void State(BatchGateManifest manifest, BatchPhase phase,
        string? sha, long fence, string? reason = null,
        string? runId = null, long? refFence = null, BatchFlightClaimExpiry? claimExpiry = null)
    {
        var withdrawal = phase == BatchPhase.Abandoned
            ? _store.ListWithdrawals(manifest.BatchId)
                .Where(item => manifest.Members.Any(member => member.TaskKey == item.TaskKey))
                .OrderBy(item => item.AtUtc).LastOrDefault()
            : null;
        var causingMember = phase == BatchPhase.Abandoned
            ? manifest.Members.FirstOrDefault(member =>
                member.TaskKey == withdrawal?.TaskKey
                || _store.HasEject(manifest.Scope.Project, member.TaskKey)
                || reason?.Contains(member.TaskKey, StringComparison.Ordinal) == true
                || _store.ListPending().FirstOrDefault(item =>
                    item.Subject.TaskKey == member.TaskKey
                    && item.Subject.RunAttempt == member.RunAttempt) is { } pending
                    && !Refresh(pending).Subject.CurrentGeneration)
            : null;
        if (withdrawal is not null)
            reason = $"{reason}; {withdrawal.Actor} withdrew {withdrawal.TaskKey}: {withdrawal.Reason}";
        _store.AppendState(new BatchGateState(manifest.BatchId,
            manifest.MembershipDigest, phase, sha, fence, _time.GetUtcNow(),
            reason, runId, refFence,
            CausedByTaskKey: causingMember?.TaskKey, FlightClaimExpiry: claimExpiry));
        if ((phase is BatchPhase.Red or BatchPhase.Abandoned or BatchPhase.Paused)
            && _stackGateCancellations.TryGetValue(manifest.BatchId, out var cancellation))
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException ex)
            {
                SilentCatch.Note(ex, "Stacked batch cancellation raced with completion");
            }
        }
    }

    private static BatchGateScope Scope(BatchGateSubject subject)
        => new(subject.Project, subject.Repository,
            subject.IntegrationBranch, subject.GateProfile,
            subject.GateProfileDigest, subject.PlatformVersion);

    internal static string GateProfile(BuildProfile? profile, string repo)
    {
        var commands = VerifyCommandPlanner.Plan(repo, profile).Commands
            .Select(command => new { command.Command, command.WorkingSubdir,
                kind = command.Kind.ToString() }).ToArray();
        return Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { fingerprint = BuildProfileValidationFingerprint.Create(profile), commands })));
    }

    private bool BatchEnabled(string project)
    {
        var settings = _settings.Get(project);
        return settings.BatchGate.Enabled
            && PostMergeModeService.Effective(_postMergeMode, project, settings) != IntegrationTestModes.PostMerge;
    }

    /// <summary>
    /// AGT-3866: a gate that failed while this host's own disk admission is
    /// critical names that file system. A worker that measured critical disk
    /// on the gate host already attached its own evidence.
    /// </summary>
    private BuildTestGateResult WithLocalDiskPressure(BuildTestGateResult gate)
        => gate.Verdict != BuildTestGateVerdict.Fail || gate.DiskPressure is not null
            ? gate
            : GateDiskPressure.Attach(gate, DiskPressure(), Environment.MachineName);

    internal const string DiskPauseReasonPrefix = "Batch gate paused by disk pressure: ";

    private static string InfrastructureVerdict(BuildTestGateResult gate)
        => gate.DiskPressure is not null ? GateDiskPressure.Verdict : "infrastructure-red";

    private static string InfrastructurePause(BuildTestGateResult gate, string detail)
        => gate.DiskPressure is { } disk
            ? "GateInfra: " + GateDiskPressure.Describe(disk)
            : "GateInfra: " + detail;

    private HostDiskPressureDecision DiskPressure()
    {
        if (_services?.GetService<SshGateHostProbe>()?.LatestDisk is { Level: "critical" } remote)
        {
            _diskPauseReason = DiskPauseReasonPrefix + $"Gate host {remote.Host}: {remote.Reason}";
            return new(HostDiskPressureLevel.Critical, _diskPauseReason, remote.Filesystems.FirstOrDefault());
        }
        if (_configuration is null)
            return new(HostDiskPressureLevel.Healthy, "Disk monitor is not configured.", null);
        var data = _configuration["TaskRepository"];
        if (string.IsNullOrWhiteSpace(data))
            return new(HostDiskPressureLevel.Healthy, "Instance data path is not configured.", null);
        var paths = new List<(string Purpose, string Path)> { ("instance data", data) };
        var work = _configuration["DiskPressure:RunnerWorkRoot"];
        if (!string.IsNullOrWhiteSpace(work)) paths.Add(("runner work", work));
        var containers = _configuration["DiskPressure:ContainerStoragePath"];
        if (!string.IsNullOrWhiteSpace(containers)) paths.Add(("container storage", containers));
        var disks = _diskProbe.Measure(paths);
        var thresholds = new HostDiskPressureThresholds(
            _configuration.GetValue("DiskPressure:WarningFreeBytes", 20L * 1024 * 1024 * 1024),
            _configuration.GetValue("DiskPressure:WarningFreePercent", 15d),
            _configuration.GetValue("DiskPressure:CriticalFreeBytes", 8L * 1024 * 1024 * 1024),
            _configuration.GetValue("DiskPressure:CriticalFreePercent", 5d));
        var decision = HostDiskPressurePolicy.Decide(disks, thresholds, _diskCritical);
        var critical = decision.Level == HostDiskPressureLevel.Critical;
        if (critical != _diskCritical)
            _logger.LogWarning("batch-gate-disk-admission state={State} reason={Reason}",
                critical ? "paused" : "resumed", decision.Reason);
        _diskCritical = critical;
        _diskPauseReason = critical ? DiskPauseReasonPrefix + decision.Reason : null;
        return decision;
    }

    private bool BatchRouteEnabled(BatchGateManifest manifest)
    {
        var options = _settings.Get(manifest.Scope.Project).BatchGate;
        return BatchEnabled(manifest.Scope.Project) && (options.EffectiveScope == "code"
            || manifest.Members.All(member => member.DocumentationOnly));
    }

    private static string PlatformVersion()
        => typeof(BatchGatePilotService).Assembly.GetName().Version?.ToString() ?? "unknown";
}

public sealed class BatchGatePilotHostedService : BackgroundService
{
    private readonly BatchGatePilotService _pilot;
    private readonly TaskScannerService _scanner;
    private readonly ILogger<BatchGatePilotHostedService> _logger;
    private readonly bool _enabled;

    public BatchGatePilotHostedService(BatchGatePilotService pilot, TaskScannerService scanner,
        ILogger<BatchGatePilotHostedService> logger, IHostEnvironment environment,
        IConfiguration configuration)
    {
        _pilot = pilot;
        _scanner = scanner;
        _logger = logger;
        var underTestHost = AppDomain.CurrentDomain.GetAssemblies().Any(assembly =>
            assembly.GetName().Name?.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) == true);
        _enabled = (!underTestHost && !environment.IsEnvironment("Test")
            && !environment.IsEnvironment("Testing"))
            || configuration.GetValue<bool>("BatchGatePilot:RunInTestHost");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled) return;
        // BackgroundService.StartAsync runs ExecuteAsync through its first
        // incomplete await. The scanner may already be published at startup,
        // so yield before the first potentially synchronous reconciliation.
        await Task.Yield();
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            // Keep the existing cadence and a minimum gap after an overrun.
            // A PeriodicTimer can hand back an already queued tick immediately.
            var interval = Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            try { await _pilot.TickAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Batch gate pilot tick failed."); }
            await Task.WhenAll(interval, Task.Delay(TimeSpan.FromSeconds(1), stoppingToken)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A cancelled tick stops waiting, but its per-task gate flights still
    /// record the shutdown that refunds their start. Give them the host's
    /// shutdown window to do so.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (!_enabled) return;
        // AGT-3755: a flight that ends now must not start a tick on a stopping host.
        _pilot.BeginShutdown();
        try { await _pilot.WaitForFlightsAsync(includeFallbacks: true, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Batch gate pilot stopped before its gate flights recorded the shutdown.");
        }
    }
}
