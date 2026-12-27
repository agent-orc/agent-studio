using System.Collections.Concurrent;
using AgentStudio.Runner;
using AgentStudio.Tasks;

namespace AgentStudio.Pipeline;

/// <summary>
/// Code-owned alarm thresholds for the pipeline sensors. These are operational
/// conventions, not project settings: every project and runner sees the same
/// definition of a hanging gate, a repeated failure, and a stalled lane.
/// </summary>
public static class PipelineHealthConventions
{
    public static readonly TimeSpan IntegrationConflictHoldBudget = TimeSpan.FromMinutes(60);
    public const string IntegrationConflictHoldKind = "integration-conflict-hold-stalled";
    public static readonly TimeSpan GateCompletionBudget = TimeSpan.FromMinutes(30);
    public const int RepeatedFingerprintCount = 3;
    public static readonly TimeSpan DrainWindow = TimeSpan.FromHours(1);
    public static readonly TimeSpan FilledQueueMinimumAge = TimeSpan.FromMinutes(15);
    public const int FilledQueueMinimumTasks = 2;
    public static readonly TimeSpan SensorInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan AlertCooldown = TimeSpan.FromHours(1);
    public const string EvidenceFlushStalledKind = "evidence-flush-stalled";
    public const string ArtifactUploadAfterSettlementKind = "artifact-upload-after-settlement";
    public const int ArtifactUploadAfterSettlementAttempts = 3;
    public static readonly TimeSpan ArtifactUploadAfterSettlementWindow = TimeSpan.FromHours(1);
    public const string ServerCheckoutDamagedKind = "server-checkout-damaged";
    public const string IntegrationLaneDivergedKind = "integration-lane-diverged";
    public const string BatchAdmissionFailedKind = "batch-admission-failed";
    public const string GateHostUnreachableKind = "gate-host-unreachable";
    public const string OrchestrationApplicationStalledKind = "orchestration-application-stalled";
}

public sealed record PipelineGateContext(
    string GateRunId,
    string Project,
    string WatchPath,
    string JobId,
    DateTime AcquiredAtUtc);

public sealed record PipelineGateCompletion(
    string GateRunId,
    string Project,
    string WatchPath,
    string JobId,
    DateTime CompletedAtUtc,
    string? FailureFingerprint);

public sealed record PipelineHealthAlert(
    string Kind,
    string Severity,
    string Summary,
    string Detail,
    DateTime DetectedAtUtc,
    string? JobId = null,
    string? Repository = null,
    AgentStudio.TaskServer.Contracts.ResultPushReceipt? ResultPush = null,
    string? DeliveryId = null)
{
    internal string? ReservingCardKey { get; init; }
}

public sealed record PipelineActiveGateHealth(
    string GateRunId,
    string Project,
    string JobId,
    DateTime AcquiredAtUtc,
    int ElapsedMinutes,
    int BudgetMinutes,
    bool IsHanging);

public sealed record PipelineFingerprintHealth(
    string Fingerprint,
    int ConsecutiveFailures,
    int Threshold,
    IReadOnlyList<string> Projects,
    bool IsSystemic);

public sealed record PipelineLaneDrainHealth(
    string Lane,
    int QueueCount,
    double CompletedPerHour,
    DateTime? OldestQueuedAtUtc,
    bool IsStalled);

public sealed record PipelineHealthSnapshot(
    string Project,
    DateTime CapturedAtUtc,
    string Status,
    PipelineActiveGateHealth? ActiveGate,
    PipelineFingerprintHealth? Fingerprint,
    IReadOnlyList<PipelineLaneDrainHealth> Lanes,
    IReadOnlyList<PipelineHealthAlert> Alerts)
{
    public IReadOnlyList<IntegrationConflictReservationStatus> IntegrationConflictReservations { get; init; } = [];
}

/// <summary>
/// Pure, deterministic state machine shared by live sensing and log replay.
/// It never changes a task, gate, or lane.
/// </summary>
public sealed class PipelineHealthDetector
{
    private readonly object _sync = new();
    private readonly Dictionary<string, PipelineGateContext> _activeGates =
        new(StringComparer.Ordinal);
    private readonly List<PipelineGateCompletion> _consecutiveFailures = [];

    public void GateAcquired(PipelineGateContext gate)
    {
        lock (_sync) _activeGates[gate.GateRunId] = gate;
    }

    public PipelineHealthAlert? GateCompleted(PipelineGateCompletion completion)
    {
        lock (_sync)
        {
            _activeGates.Remove(completion.GateRunId);
            if (string.IsNullOrWhiteSpace(completion.FailureFingerprint))
            {
                _consecutiveFailures.Clear();
                return null;
            }

            if (_consecutiveFailures.Count > 0
                && !string.Equals(
                    _consecutiveFailures[^1].FailureFingerprint,
                    completion.FailureFingerprint,
                    StringComparison.Ordinal))
            {
                _consecutiveFailures.Clear();
            }

            var repeatedCardIndex = _consecutiveFailures.FindIndex(item =>
                string.Equals(item.JobId, completion.JobId, StringComparison.OrdinalIgnoreCase));
            if (repeatedCardIndex >= 0)
            {
                // Environmental retry attempts for one card are still one card
                // failure. Do not let a single noisy task manufacture the
                // cross-card systemic signal by consuming its retry budget,
                // even when another card's gate ran between those attempts.
                _consecutiveFailures[repeatedCardIndex] = completion;
                return null;
            }

            _consecutiveFailures.Add(completion);
            if (_consecutiveFailures.Count != PipelineHealthConventions.RepeatedFingerprintCount)
                return null;

            var projects = _consecutiveFailures
                .Select(item => item.Project)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var jobs = string.Join(", ", _consecutiveFailures.Select(item => item.JobId));
            return new PipelineHealthAlert(
                "systemic-gate-failure",
                "high",
                "Systemic gate problem detected",
                $"Failure fingerprint {completion.FailureFingerprint} occurred in " +
                $"{_consecutiveFailures.Count} consecutive gates across {projects.Length} project(s). " +
                $"Tasks: {jobs}.",
                completion.CompletedAtUtc,
                completion.JobId);
        }
    }

    public IReadOnlyList<(PipelineGateContext Gate, PipelineHealthAlert Alert)> DetectHangingGates(
        DateTime nowUtc)
    {
        lock (_sync)
        {
            return _activeGates.Values
                .Where(gate => nowUtc - gate.AcquiredAtUtc >= PipelineHealthConventions.GateCompletionBudget)
                .Select(gate => (
                    gate,
                    new PipelineHealthAlert(
                        "gate-hanging",
                        "high",
                        $"Build/test gate hanging for {ElapsedMinutes(nowUtc, gate.AcquiredAtUtc)} min",
                        $"Gate {gate.GateRunId} was acquired at {gate.AcquiredAtUtc:O} and has no completed event. " +
                        $"The visibility budget is {PipelineHealthConventions.GateCompletionBudget.TotalMinutes:F0} min.",
                        nowUtc,
                        gate.JobId)))
                .ToArray();
        }
    }

    public PipelineFingerprintHealth? FingerprintHealth()
    {
        lock (_sync)
        {
            if (_consecutiveFailures.Count == 0) return null;
            var fingerprint = _consecutiveFailures[^1].FailureFingerprint!;
            var projects = _consecutiveFailures
                .Select(item => item.Project)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return new PipelineFingerprintHealth(
                fingerprint,
                _consecutiveFailures.Count,
                PipelineHealthConventions.RepeatedFingerprintCount,
                projects,
                _consecutiveFailures.Count >= PipelineHealthConventions.RepeatedFingerprintCount);
        }
    }

    public PipelineActiveGateHealth? ActiveGateHealth(string project, DateTime nowUtc)
    {
        lock (_sync)
        {
            var gate = _activeGates.Values
                .Where(item => string.Equals(item.Project, project, StringComparison.OrdinalIgnoreCase))
                .OrderBy(item => item.AcquiredAtUtc)
                .FirstOrDefault();
            if (gate is null) return null;
            var elapsed = nowUtc - gate.AcquiredAtUtc;
            return new PipelineActiveGateHealth(
                gate.GateRunId,
                gate.Project,
                gate.JobId,
                gate.AcquiredAtUtc,
                ElapsedMinutes(nowUtc, gate.AcquiredAtUtc),
                (int)PipelineHealthConventions.GateCompletionBudget.TotalMinutes,
                elapsed >= PipelineHealthConventions.GateCompletionBudget);
        }
    }

    public string? HoldingProject()
    {
        lock (_sync)
            return _activeGates.Values.OrderBy(item => item.AcquiredAtUtc)
                .FirstOrDefault()?.Project;
    }

    public static PipelineLaneDrainHealth MeasureLane(
        string lane,
        IReadOnlyList<DateTime> queuedAtUtc,
        int completedInWindow,
        DateTime nowUtc)
    {
        var oldest = queuedAtUtc
            .Select(value => (DateTime?)value.ToUniversalTime())
            .OrderBy(value => value)
            .FirstOrDefault();
        var rate = completedInWindow / PipelineHealthConventions.DrainWindow.TotalHours;
        var stalled = queuedAtUtc.Count >= PipelineHealthConventions.FilledQueueMinimumTasks
            && rate <= 0
            && oldest is not null
            && nowUtc - oldest.Value >= PipelineHealthConventions.FilledQueueMinimumAge;
        return new PipelineLaneDrainHealth(lane, queuedAtUtc.Count, rate, oldest, stalled);
    }

    private static int ElapsedMinutes(DateTime nowUtc, DateTime startedAtUtc)
        => Math.Max(0, (int)Math.Floor((nowUtc - startedAtUtc).TotalMinutes));
}

public interface IPipelineHealthSensor
{
    void GateAcquired(PipelineGateContext gate);
    void GateCompleted(PipelineGateCompletion completion);
    PipelineHealthSnapshot? Snapshot(string project, DateTime? nowUtc = null);
}

/// <summary>
/// Visibility-only pipeline sensor. It observes gate lifecycle, the
/// append-only lane ledger, stalled workspace evidence flushes and artifact
/// uploads refused after settlement, integration lanes stalled by unpublished
/// work, emits deduplicated feed alarms, and exposes a compact read model. It
/// never cancels gates or moves tasks.
/// </summary>
public sealed partial class PipelineHealthService
    : BackgroundService, IPipelineHealthSensor, IEvidenceFlushAlarm, IArtifactUploadAfterSettlementAlarm,
        IIntegrationLaneStallAlarm
{
    private static readonly string[] ObservedLanes =
    [
        TaskStates.Ready,
        TaskStates.Progress,
        TaskStates.AutoReview,
        TaskStates.HumanReview,
    ];

    private readonly PipelineHealthDetector _detector;
    private readonly TaskScannerService _scanner;
    private readonly TimelineLog _timeline;
    private readonly OrchestratorLog _orchestratorLog;
    private readonly ILogger<PipelineHealthService> _logger;
    private readonly ConcurrentDictionary<string, DateTime> _lastAlertAt =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PipelineHealthAlert> _currentAlerts =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly AutoReviewQueueStagnationWatchdog? _reviewQueue;
    private readonly RemoteQueueStarvationWatchdog? _queueStarvation;
    private readonly GateHostOutageMonitor? _gateHost;
    private readonly BatchGateStore? _batchGates;
    private readonly DeliveryIntegrationQueueBoard? _deliveryQueue;
    private readonly ResultPushJournal? _resultPushes;
    private readonly IHttpClientFactory? _httpClients;
    private readonly IConfiguration? _configuration;
    private readonly AgentStudio.Deploy.DeployStore? _deployments;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DateTime>> _laneBlockedCards =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Alert identity of the review-claim stall, separate from the file-based lane drain.</summary>
    internal const string ReviewClaimStallIdentity = "review-claims:" + TaskStates.AutoReview;

    /// <summary>Alert identity of the gate host health state (AGT-3792).</summary>
    internal const string GateHostIdentity = "gate-host";

    public PipelineHealthService(
        PipelineHealthDetector detector,
        TaskScannerService scanner,
        TimelineLog timeline,
        OrchestratorLog orchestratorLog,
        ILogger<PipelineHealthService> logger,
        AutoReviewQueueStagnationWatchdog? reviewQueue = null,
        RemoteQueueStarvationWatchdog? queueStarvation = null,
        GateHostOutageMonitor? gateHost = null,
        BatchGateStore? batchGates = null,
        ResultPushJournal? resultPushes = null,
        IHttpClientFactory? httpClients = null,
        IConfiguration? configuration = null,
        AgentStudio.Deploy.DeployStore? deployments = null,
        DeliveryIntegrationQueueBoard? deliveryQueue = null)
    {
        _detector = detector;
        _scanner = scanner;
        _timeline = timeline;
        _orchestratorLog = orchestratorLog;
        _logger = logger;
        _reviewQueue = reviewQueue;
        _queueStarvation = queueStarvation;
        _gateHost = gateHost;
        _batchGates = batchGates;
        _resultPushes = resultPushes;
        _httpClients = httpClients;
        _configuration = configuration;
        _deployments = deployments;
        _deliveryQueue = deliveryQueue;
    }

    public void GateAcquired(PipelineGateContext gate) => _detector.GateAcquired(gate);

    public string? HoldingProject() => _detector.HoldingProject();

    public void GateCompleted(PipelineGateCompletion completion)
    {
        var alert = _detector.GateCompleted(completion);
        if (alert is not null)
        {
            EmitAlert(
                completion.Project,
                completion.WatchPath,
                alert,
                $"fingerprint:{completion.FailureFingerprint}");
        }
    }

    public PipelineHealthSnapshot? Snapshot(string project, DateTime? nowUtc = null)
    {
        var entry = _scanner.GetWatchPaths().FirstOrDefault(item =>
            string.Equals(item.Name, project, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;

        var now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        var lanes = BuildLaneDrainHealth(project, entry.Path, now);
        var activeGate = _detector.ActiveGateHealth(project, now);
        var fingerprint = _detector.FingerprintHealth();
        // The gate host state is read live, so the snapshot clears with the outage.
        var gateHost = GateHostAlert(project, now);
        var alerts = _currentAlerts
            .Where(pair => pair.Key.StartsWith(project + "\0", StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .Where(alert => alert.Kind != PipelineHealthConventions.GateHostUnreachableKind)
            .Concat(gateHost is null ? [] : [gateHost])
            .Concat(ResultPushAlerts(project, entry.Path))
            .OrderByDescending(alert => alert.DetectedAtUtc)
            .ToArray();
        var unhealthy = activeGate?.IsHanging == true
            || fingerprint?.IsSystemic == true
            || lanes.Any(lane => lane.IsStalled)
            || alerts.Any(alert => alert.Kind is PipelineHealthConventions.EvidenceFlushStalledKind
                or PipelineHealthConventions.ArtifactUploadAfterSettlementKind
                or PipelineHealthConventions.ServerCheckoutDamagedKind
                or PipelineHealthConventions.IntegrationLaneDivergedKind
                or PipelineHealthConventions.IntegrationConflictHoldKind
                or PipelineHealthConventions.BatchAdmissionFailedKind
                or PipelineHealthConventions.GateHostUnreachableKind
                or PipelineHealthConventions.OrchestrationApplicationStalledKind
                or ResultPushJournal.DeliveryKind or ResultPushJournal.IncidentKind)
            || _currentAlerts.ContainsKey(project + "\0" + ReviewClaimStallIdentity);
        return new PipelineHealthSnapshot(
            project,
            now,
            unhealthy ? "alarm" : activeGate is null ? "healthy" : "running",
            activeGate,
            fingerprint,
            lanes,
            alerts)
        {
            IntegrationConflictReservations = IntegrationConflictReservations(project),
        };
    }

    /// <summary>
    /// Raises <c>evidence-flush-stalled</c> for every project whose watch path
    /// lives in the stalled workspace repository (AGT-3000). The alert stays in
    /// the snapshot, and keeps the status at <c>alarm</c>, until the next
    /// successful flush reports recovery.
    /// </summary>
    public void EvidenceFlushStalled(EvidenceFlushStall stall)
    {
        var minutes = Math.Max(0, (int)Math.Floor(stall.FailingFor.TotalMinutes));
        var alert = new PipelineHealthAlert(
            PipelineHealthConventions.EvidenceFlushStalledKind,
            "high",
            $"Workspace evidence flush failing for {minutes} min",
            $"Repository {stall.GitRoot}: {stall.ConsecutiveFailures} consecutive evidence flushes failed since " +
            $"{stall.FirstFailedAtUtc:O}. No evidence commit reaches the workspace repository until this clears. " +
            $"Last error: {stall.Error}",
            stall.LastFailedAtUtc,
            Repository: stall.GitRoot);
        var projects = ProjectsIn(stall.GitRoot);
        if (projects.Count == 0)
        {
            _logger.LogWarning(
                "pipeline_health_alarm kind={Kind} project=n/a repo={Repo} summary={Summary} error={Error}",
                alert.Kind, stall.GitRoot, alert.Summary, stall.Error);
            return;
        }
        foreach (var (project, watchPath) in projects)
            EmitAlert(project, watchPath, alert, EvidenceFlushIdentity(stall.GitRoot));
    }

    public void EvidenceFlushRecovered(string gitRoot, DateTime recoveredAtUtc)
    {
        var suffix = "\0" + EvidenceFlushIdentity(gitRoot);
        foreach (var key in _currentAlerts.Keys.Where(key => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _currentAlerts.TryRemove(key, out _);
            // Re-arm: a later stall of the same repository alarms immediately.
            _lastAlertAt.TryRemove(key, out _);
        }
        _logger.LogInformation(
            "pipeline_health_alarm_cleared kind={Kind} repo={Repo} at={At:O}",
            PipelineHealthConventions.EvidenceFlushStalledKind, gitRoot, recoveredAtUtc);
    }

    private static string EvidenceFlushIdentity(string gitRoot) => "evidence-flush:" + gitRoot;

    /// <summary>
    /// AGT-3792: <c>gate-host-unreachable</c> while the one gate host health
    /// state is open. It names the first failure, the last error, the batch
    /// members of <paramref name="project"/> that wait, and what the owner can do.
    /// </summary>
    internal PipelineHealthAlert? GateHostAlert(string project, DateTime nowUtc)
    {
        if (_gateHost?.Current is not { } outage) return null;
        var waiting = (_batchGates?.ListPending() ?? [])
            .Where(item => string.Equals(item.Subject.Project, project, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Subject.EnqueueSequence)
            .Select(item => item.Subject.TaskKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new PipelineHealthAlert(
            PipelineHealthConventions.GateHostUnreachableKind,
            "high",
            GateHostOutageText.Summary(outage, _gateHost.Host),
            GateHostOutageText.Detail(outage, _gateHost.Host, waiting),
            outage.SinceUtc.UtcDateTime,
            waiting.FirstOrDefault());
    }

    /// <summary>Raises the gate host state once per cooldown in every project feed, and clears it with the outage.</summary>
    private void EvaluateGateHost(string project, string watchPath, DateTime nowUtc)
    {
        var key = project + "\0" + GateHostIdentity;
        if (GateHostAlert(project, nowUtc) is { } alert)
        {
            EmitAlert(project, watchPath, alert with { DetectedAtUtc = nowUtc }, GateHostIdentity);
            return;
        }
        if (!_currentAlerts.TryRemove(key, out _)) return;
        // Re-arm: the next outage alarms immediately.
        _lastAlertAt.TryRemove(key, out _);
        _logger.LogInformation("pipeline_health_alarm_cleared kind={Kind} project={Project} at={At:O}",
            PipelineHealthConventions.GateHostUnreachableKind, project, nowUtc);
    }

    /// <summary>
    /// Raises <c>artifact-upload-after-settlement</c> in the project of the
    /// attempt that crossed the threshold (AGT-3095). The alert stays in the
    /// snapshot, and keeps the status at <c>alarm</c>, until the runner's next
    /// accepted artifact write reports recovery.
    /// </summary>
    public void ArtifactUploadsRejectedAfterSettlement(ArtifactUploadAfterSettlement rejection)
    {
        var tasks = string.Join(", ", rejection.Attempts.Select(attempt => attempt.TaskKey)
            .Distinct(StringComparer.OrdinalIgnoreCase));
        var attempts = string.Join(", ", rejection.Attempts.Select(attempt =>
            $"{attempt.TaskKey} {attempt.AttemptId} ({attempt.RejectedWrites} write(s))"));
        var release = rejection.ReleaseId is null ? "unknown" : rejection.ReleaseId;
        var alert = new PipelineHealthAlert(
            PipelineHealthConventions.ArtifactUploadAfterSettlementKind,
            "high",
            $"Runner {rejection.RunnerId} uploads artifacts after settlement for {rejection.Attempts.Count} attempts ({tasks})",
            $"The Task Server refused artifact writes from runner {rejection.RunnerId} (release {release}) because " +
            $"the RunAttempt had already settled: {attempts}. Their result files never reached the board, so " +
            "reviewers see the result scaffold. Check that the host runs a release that uploads before completing.",
            rejection.DetectedAtUtc,
            rejection.Attempts[^1].TaskKey);
        EmitAlert(rejection.Project, rejection.WatchPath, alert, ArtifactUploadAfterSettlementIdentity(rejection.RunnerId));
    }

    public void ArtifactUploadsRecovered(string runnerId, DateTime recoveredAtUtc)
    {
        var suffix = "\0" + ArtifactUploadAfterSettlementIdentity(runnerId);
        foreach (var key in _currentAlerts.Keys.Where(key => key.EndsWith(suffix, StringComparison.Ordinal)).ToArray())
        {
            _currentAlerts.TryRemove(key, out _);
            // Re-arm: a later regression of the same runner alarms immediately.
            _lastAlertAt.TryRemove(key, out _);
        }
        _logger.LogInformation(
            "pipeline_health_alarm_cleared kind={Kind} runner={Runner} at={At:O}",
            PipelineHealthConventions.ArtifactUploadAfterSettlementKind, runnerId, recoveredAtUtc);
    }

    private static string ArtifactUploadAfterSettlementIdentity(string runnerId)
        => "artifact-after-settlement:" + runnerId;

    public void BatchAdmissionFailed(string project, string watchPath, string jobId,
        string reviewAttemptId, string reason)
    {
        var identity = BatchAdmissionIdentity(jobId, reviewAttemptId);
        var alert = new PipelineHealthAlert(
            PipelineHealthConventions.BatchAdmissionFailedKind, "high",
            $"Batch admission failed for {jobId}",
            $"Settled review {reviewAttemptId} has no batch entry or completed per-task gate. {reason}",
            DateTime.UtcNow, jobId);
        // The feed is durable across restarts. The snapshot is rebuilt by the
        // admission recovery pass, but the operator receives one entry per card.
        var alreadyReported = _orchestratorLog.Read(watchPath).Any(entry =>
            entry.Kind == OrchestratorLogKinds.Alert
            && entry.Topic == OrchestratorLogTopics.PipelineHealth
            && entry.JobId == jobId
            && entry.Reasoning?.Contains(reviewAttemptId, StringComparison.Ordinal) == true);
        if (alreadyReported)
        {
            _currentAlerts[project + "\0" + identity] = alert;
            return;
        }
        EmitAlert(project, watchPath, alert, identity);
    }

    public void BatchAdmissionRecovered(string project, string jobId, string reviewAttemptId)
    {
        var key = project + "\0" + BatchAdmissionIdentity(jobId, reviewAttemptId);
        _currentAlerts.TryRemove(key, out _);
        _lastAlertAt.TryRemove(key, out _);
    }

    private static string BatchAdmissionIdentity(string jobId, string reviewAttemptId)
        => "batch-admission:" + jobId + ":" + reviewAttemptId;

    /// <summary>
    /// Raises <c>integration-lane-diverged</c> (AGT-3215): the lane carries
    /// genuinely unpublished work while origin moved on, so no delivery
    /// integrates. Each refused card joins the blocked set; the feed gets one
    /// entry per cooldown while the snapshot keeps the current count and stays
    /// at <c>alarm</c> until a lane sync succeeds again.
    /// </summary>
    public void IntegrationLaneStalled(IntegrationLaneStall stall)
    {
        var identity = IntegrationLaneIdentity(stall.Branch);
        var blocked = _laneBlockedCards.GetOrAdd(
            stall.Project + "\0" + identity,
            _ => new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase));
        blocked.AddOrUpdate(stall.JobId, stall.DetectedAtUtc, (_, _) => stall.DetectedAtUtc);
        var jobs = _scanner.ScanAllAutomationJobsWithArchive()
            .Where(job => string.Equals(job.ProjectName, stall.Project, StringComparison.OrdinalIgnoreCase)
                || (stall.WatchPath is not null && WatchPathComparison.PathsEqual(job.WatchPath, stall.WatchPath)))
            .GroupBy(job => job.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var (card, blockedAt) in blocked)
        {
            if (jobs.TryGetValue(card, out var job)
                && IntegrationLaneEvents.Read(job.FolderPath).Any(entry =>
                    entry.Kind == "published" && entry.AtUtc.UtcDateTime > blockedAt))
                blocked.TryRemove(card, out _);
        }
        var cards = blocked.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToArray();
        var commits = stall.Commits
            .Where(commit => commit.Status == AgentStudio.Git.LaneCommitStatus.Unpublished)
            .Select(commit => commit.Describe())
            .ToArray();
        var alert = new PipelineHealthAlert(
            PipelineHealthConventions.IntegrationLaneDivergedKind,
            "high",
            $"Integration lane {stall.Branch} diverged from origin; {cards.Length} card(s) blocked",
            $"The integration lane of {stall.Branch} carries unpublished work origin does not contain: "
            + $"{string.Join("; ", commits)}. No delivery integrates until it is published or removed. "
            + $"Blocked cards ({cards.Length}): {string.Join(", ", cards)}.",
            stall.DetectedAtUtc,
            stall.JobId);
        EmitAlert(stall.Project, stall.WatchPath, alert, identity);
    }

    public void CheckoutIntegrityObserved(string project, string? watchPath, string? damage, DateTime atUtc)
    {
        const string identity = PipelineHealthConventions.ServerCheckoutDamagedKind;
        var key = project + "\0" + identity;
        if (damage is null)
        {
            _currentAlerts.TryRemove(key, out _);
            _lastAlertAt.TryRemove(key, out _);
            return;
        }
        var alert = new PipelineHealthAlert(identity, "high", "Server checkout damaged", damage, atUtc);
        if (_currentAlerts.TryAdd(key, alert))
            EmitAlert(project, watchPath, alert, identity);
    }

    internal IEnumerable<(string Project, PipelineHealthAlert Alert)> ReadCheckoutDamageAlerts()
        => _currentAlerts.Where(pair => pair.Value.Kind == PipelineHealthConventions.ServerCheckoutDamagedKind)
            .Select(pair => (pair.Key.Split('\0')[0], pair.Value));

    public void IntegrationLaneRecovered(string project, string branch, DateTime recoveredAtUtc)
    {
        var key = project + "\0" + IntegrationLaneIdentity(branch);
        _laneBlockedCards.TryRemove(key, out _);
        if (!_currentAlerts.TryRemove(key, out _)) return;
        // Re-arm: a later divergence of the same lane alarms immediately.
        _lastAlertAt.TryRemove(key, out _);
        _logger.LogInformation(
            "pipeline_health_alarm_cleared kind={Kind} project={Project} branch={Branch} at={At:O}",
            PipelineHealthConventions.IntegrationLaneDivergedKind, project, branch, recoveredAtUtc);
    }

    private static string IntegrationLaneIdentity(string branch) => "integration-lane:" + branch;

    private IReadOnlyList<(string Project, string WatchPath)> ProjectsIn(string gitRoot)
    {
        var root = Path.GetFullPath(gitRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return _scanner.GetWatchPaths()
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Path))
            .Where(entry =>
            {
                var path = Path.GetFullPath(entry.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return WatchPathComparison.PathsEqual(path, root)
                    || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(root + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            })
            .Select(entry => (entry.Name, entry.Path))
            .ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        await EvaluateAsync(DateTime.UtcNow, stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(PipelineHealthConventions.SensorInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await EvaluateAsync(DateTime.UtcNow, stoppingToken).ConfigureAwait(false);
        }
    }

    internal async Task EvaluateAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        foreach (var (gate, alert) in _detector.DetectHangingGates(nowUtc))
        {
            EmitAlert(gate.Project, gate.WatchPath, alert, $"gate:{gate.GateRunId}");
        }

        var queueStarvation = _queueStarvation?.Refresh(nowUtc);
        foreach (var entry in _scanner.GetWatchPaths())
        {
            ct.ThrowIfCancellationRequested();
            EvaluateGateHost(entry.Name, entry.Path, nowUtc);
            EvaluateIntegrationConflictHolds(entry.Name, entry.Path, nowUtc);
            await ImportResultPushesAsync(entry.Name, entry.Path, ct);
            foreach (var lane in BuildLaneDrainHealth(entry.Name, entry.Path, nowUtc).Where(item => item.IsStalled))
            {
                var oldest = lane.OldestQueuedAtUtc is null
                    ? "unknown"
                    : $"{Math.Max(0, (int)(nowUtc - lane.OldestQueuedAtUtc.Value).TotalMinutes)} min";
                var placementCauses = lane.Lane == TaskStates.Ready
                    ? queueStarvation?.Items.Where(item => item.ProjectName == entry.Name
                        && item.BlockReasonCode == RemoteExecutionRequirement.Code)
                        .Select(item => item.BlockReason).Distinct().ToArray() ?? []
                    : [];
                var cause = placementCauses.Length > 0
                    ? $" Waiting {queueStarvation!.Items.Count(item => item.ProjectName == entry.Name && item.BlockReasonCode == RemoteExecutionRequirement.Code)}: {string.Join("; ", placementCauses)}"
                    : "";
                var alert = new PipelineHealthAlert(
                    "lane-drain-stalled",
                    "high",
                    $"{lane.Lane} drain rate is 0/h with {lane.QueueCount} queued",
                    $"No task left {lane.Lane} in the last hour while the queue remained filled. " +
                    $"Oldest queued age: {oldest}.{cause}",
                    nowUtc);
                EmitAlert(entry.Name, entry.Path, alert, $"lane:{lane.Lane}");
            }
        }

        EvaluateReviewClaims(nowUtc);
    }

    private IReadOnlyList<IntegrationConflictReservationStatus> IntegrationConflictReservations(string project)
    {
        var reservations = _deliveryQueue?.ReadProject(project)?.Reservations ?? [];
        if (reservations.Count == 0 || _scanner.TryGetPublishedBoard()?.Live is not { } cards)
            return reservations;
        var keys = cards.Where(card => string.Equals(card.ProjectName, project, StringComparison.OrdinalIgnoreCase))
            .ToLookup(card => card.Id, card => card.Key, StringComparer.OrdinalIgnoreCase);
        return reservations.Select(reservation => reservation with
        {
            HeldDeliveries = reservation.HeldDeliveries.Select(id =>
                keys[id].FirstOrDefault() is { Length: > 0 } key ? key : id).ToArray(),
        }).ToArray();
    }

    internal IEnumerable<(string Project, string Occurrence, PipelineHealthAlert Alert)> ReadIntegrationConflictHoldAlerts()
    {
        foreach (var (key, alert) in _currentAlerts)
        {
            if (alert.Kind != PipelineHealthConventions.IntegrationConflictHoldKind) continue;
            var separator = key.IndexOf('\0');
            yield return (key[..separator], key[(separator + 1)..].Replace('\0', '/'), alert);
        }
    }

    private void EvaluateIntegrationConflictHolds(string project, string watchPath, DateTime nowUtc)
    {
        if (_deliveryQueue is null) return;
        var prefix = project + "\0" + PipelineHealthConventions.IntegrationConflictHoldKind + ":";
        var rows = _deliveryQueue.ReadProject(project)?.Rows ?? [];
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var holds = rows.Where(row => row.Activity == DeliveryIntegrationQueueBoard.Waiting)
            .SelectMany(row => row.Holds.Select(hold => (Card: row.JobId, Hold: hold)))
            .GroupBy(item => (item.Hold.Holder, item.Hold.Target));

        foreach (var group in holds)
        {
            var since = group.Min(item => item.Hold.HeldSinceUtc).UtcDateTime;
            if (nowUtc - since < PipelineHealthConventions.IntegrationConflictHoldBudget) continue;

            var (owner, target) = group.Key;
            var cardKey = group.First().Hold.CardKey;
            var identity = PipelineHealthConventions.IntegrationConflictHoldKind + ":" + target + "\0" + owner;
            var key = project + "\0" + identity;
            active.Add(key);
            var held = string.Join(", ", group.Select(item => item.Card).Distinct().Order(StringComparer.Ordinal));
            var alert = new PipelineHealthAlert(PipelineHealthConventions.IntegrationConflictHoldKind, "high",
                $"Integration reservation for {cardKey} is holding {held}",
                $"The oldest hold on {target} began at {since:O}.", nowUtc, owner)
            { ReservingCardKey = cardKey };
            if (_currentAlerts.TryGetValue(key, out var previous))
                _currentAlerts[key] = alert with { DetectedAtUtc = previous.DetectedAtUtc };
            else
                EmitAlert(project, watchPath, alert, identity);
        }

        foreach (var key in _currentAlerts.Keys.Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                     && !active.Contains(key)))
        {
            _currentAlerts.TryRemove(key, out _);
            _lastAlertAt.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// AGT-2987: the file-based lane drain above counts cards leaving Auto
    /// Review, which other exits (supersede, human moves) can satisfy while no
    /// ReviewAttempt is ever claimed. This raises the same alarm kind from the
    /// claim-side verdict of <see cref="AutoReviewQueueStagnationWatchdog"/>,
    /// naming the oldest pending attempt and, when known, why it is unclaimable.
    /// </summary>
    private void EvaluateReviewClaims(DateTime nowUtc)
    {
        if (_reviewQueue is null) return;
        var queue = _reviewQueue.Refresh(nowUtc);
        if (!queue.ReviewClaimStagnant)
        {
            foreach (var key in _currentAlerts.Keys.Where(key =>
                         key.EndsWith("\0" + ReviewClaimStallIdentity, StringComparison.OrdinalIgnoreCase)))
                _currentAlerts.TryRemove(key, out _);
            return;
        }

        var owner = queue.OldestPendingTaskKey is null
            ? null
            : V1ReviewPlaneEndpoints.FindTask(_scanner, queue.OldestPendingTaskKey);
        var project = owner?.ProjectName ?? "review-plane";

        var lastClaim = queue.LastReviewClaimAt is { } claimedAt ? claimedAt.ToString("O") : "never";
        var waitingSince = Later(queue.OldestPendingAttemptCreatedAt, queue.LastReviewClaimAt);
        var waitingMinutes = waitingSince is null
            ? queue.StagnantThresholdMinutes
            : Math.Max(0, (int)(nowUtc - waitingSince.Value).TotalMinutes);
        var cause = queue.UnclaimableReason is { } reason ? $" Unclaimable: {reason}." : "";
        if (queue.UnclaimableMissingCapabilities is { Count: > 0 } missing)
            cause += $" Missing: {string.Join(", ", missing)}.";
        if (queue.LastEmptyReviewClaims.Count > 0)
            cause += $" Last empty claim answers: {queue.DescribeEmptyReviewClaims()}.";
        if (cause.Length == 0)
            cause = " No recent empty claim answer was recorded. Check that a review executor is registered and polling.";
        var alert = new PipelineHealthAlert(
            "lane-drain-stalled",
            "high",
            $"{TaskStates.AutoReview} has {queue.PendingReviewAttempts} pending review attempt(s) "
            + $"and no claim for {waitingMinutes} min",
            $"Oldest pending attempt {queue.OldestPendingAttemptId} ({queue.OldestPendingTaskKey}) was created "
            + $"{queue.OldestPendingAttemptCreatedAt:O}. Last review claim: {lastClaim}.{cause}",
            nowUtc,
            queue.OldestPendingTaskKey);
        EmitAlert(project, owner?.WatchPath, alert, ReviewClaimStallIdentity);
    }

    private static DateTime? Later(DateTime? a, DateTime? b)
        => a is null ? b : b is null ? a : a > b ? a : b;

    internal IReadOnlyList<PipelineLaneDrainHealth> BuildLaneDrainHealth(
        string project,
        string watchPath,
        DateTime nowUtc)
    {
        var since = nowUtc - PipelineHealthConventions.DrainWindow;
        var tasks = _scanner.ScanAllAutomationJobsWithArchive()
            .Where(task => string.Equals(task.ProjectName, project, StringComparison.OrdinalIgnoreCase)
                || WatchPathComparison.PathsEqual(task.WatchPath, watchPath))
            .ToArray();
        var exits = ObservedLanes.ToDictionary(lane => lane, _ => 0, StringComparer.OrdinalIgnoreCase);

        foreach (var task in tasks)
        {
            IReadOnlyList<TimelineEvent> events;
            try
            {
                // AGT-3864: the timeline is append-only and an event is stamped
                // when it is written, so a file last written before the window
                // holds no event inside it, and an idle or archived card is skipped unread.
                var path = TaskPaths.TimelineLog(task.FolderPath);
                if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < since) continue;
                events = _timeline.ReadAll(task.FolderPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex,
                    "pipeline-health-timeline-read-failed project={Project} task={TaskId}",
                    project,
                    task.Id);
                continue;
            }

            foreach (var evt in events)
            {
                if (evt.Ts < since || evt.Ts > nowUtc
                    || !string.Equals(evt.Kind, TimelineEventKinds.LaneChanged, StringComparison.Ordinal)
                    || evt.Details is null
                    || !evt.Details.TryGetValue("from", out var from)
                    || !exits.ContainsKey(from))
                {
                    continue;
                }
                exits[from]++;
            }
        }

        return ObservedLanes.Select(lane =>
        {
            var queued = tasks
                .Where(task => string.Equals(task.State, lane, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var queuedAt = queued
                .Where(task => task.EnteredLaneAt != default)
                .Select(task => task.EnteredLaneAt.ToUniversalTime())
                .ToArray();
            return PipelineHealthDetector.MeasureLane(lane, queuedAt, exits[lane], nowUtc);
        }).ToArray();
    }

    internal void ObserveOverdueOrchestrationApplications(
        IReadOnlyList<MonolithOrchestrationOccurrence> overdue, DateTime now)
    {
        const string kind = PipelineHealthConventions.OrchestrationApplicationStalledKind;
        var projects = _scanner.GetWatchPaths().ToLookup(path => path.Name, StringComparer.OrdinalIgnoreCase);
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in overdue)
        {
            var run = item.Run;
            var identity = $"{kind}:{run.RunId}";
            open.Add(run.ProjectId + "\0" + identity);
            EmitAlert(run.ProjectId, projects[run.ProjectId].FirstOrDefault()?.Path,
                new PipelineHealthAlert(kind, "high",
                    $"{run.TaskId} is waiting for engine decision {run.RunId} to be applied.",
                    $"The decision entered application at {MonolithOrchestrationStore.SubmittedAt(item):O} "
                    + "and has no recorded application result.",
                    now, run.TaskId), identity);
        }
        foreach (var key in _currentAlerts.Keys.Where(key => key.Contains("\0" + kind + ":", StringComparison.Ordinal)
                     && !open.Contains(key)))
        {
            _currentAlerts.TryRemove(key, out _);
            _lastAlertAt.TryRemove(key, out _);
        }
    }

    private void EmitAlert(
        string project,
        string? watchPath,
        PipelineHealthAlert alert,
        string identity)
    {
        var key = project + "\0" + identity;
        var now = alert.DetectedAtUtc;
        _currentAlerts[key] = alert;
        if (_lastAlertAt.TryGetValue(key, out var prior)
            && now - prior < PipelineHealthConventions.AlertCooldown)
        {
            return;
        }
        _lastAlertAt[key] = now;
        if (watchPath is not null)
        {
            _orchestratorLog.Append(watchPath, new OrchestratorLogEntry
            {
                Ts = now,
                Kind = OrchestratorLogKinds.Alert,
                Topic = OrchestratorLogTopics.PipelineHealth,
                Summary = alert.Summary,
                Reasoning = alert.Detail,
                JobId = alert.JobId,
            });
        }
        PublishAlarm(_logger, project, alert);
    }

    internal static void PublishServiceCpuIncident(ILogger logger, TaskServerCpuStatus status,
        DateTimeOffset at, bool recovered)
    {
        const string kind = "task-server-cpu";
        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["host_id"] = status.HostId,
            ["service"] = status.Service,
            ["opened_at"] = status.Incident?.OpenedAt,
        });
        if (recovered)
        {
            logger.LogInformation("pipeline_health_alarm_cleared kind={Kind} host={Host} service={Service} at={At:O}",
                kind, status.HostId, status.Service, at);
            return;
        }

        var detail = FormattableString.Invariant(
            $"Host {status.HostId}. Two-minute mean {status.MeanCores:0.00} cores, latest {status.CoresUsed:0.00} cores, host capacity {status.HostCores?.ToString() ?? "unknown"} cores.");
        PublishAlarm(logger, "installation", new(kind, "warning", "Task Server sustained CPU is high", detail, at.UtcDateTime));
    }

    private static void PublishAlarm(ILogger logger, string project, PipelineHealthAlert alert)
        => logger.LogWarning(
            "pipeline_health_alarm kind={Kind} project={Project} job_id={JobId} summary={Summary} detail={Detail}",
            alert.Kind,
            project,
            alert.JobId ?? "n/a",
            alert.Summary,
            alert.Detail);
}
