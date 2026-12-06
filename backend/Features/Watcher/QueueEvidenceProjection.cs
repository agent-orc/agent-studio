using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using AgentStudio.Clients;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.OrchestrationDecisions;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Watcher;

internal sealed record QueueEvidenceResponse(DateTime ObservedAt, bool BoardAvailable,
    IReadOnlyList<WaitingWork> WaitingWork, IReadOnlyList<QueueStallEpisode> StallEpisodes,
    bool WaitingWorkTruncated, bool StallEpisodesTruncated,
    IReadOnlyList<CardReviewRounds>? ReviewRounds = null, bool ReviewRoundsTruncated = false);

internal sealed record CardReviewRounds(string Project, string TaskKey, DateTime ObservedAt,
    int? DeliveredCount, IReadOnlyList<DeliveredReviewRound> Rounds, string CardReference);

internal sealed record WaitingWork(string Project, string TaskKey, string Lane, DateTime? LaneEntryAt,
    string? AttemptId, DateTime? AttemptCreatedAt, ReviewClaimDelivery? LastDeliveredClaim,
    string? Cause, int? UnfulfilledDependencyCount, IReadOnlyList<ReviewCapabilityRefusal> Refusals,
    IReadOnlyList<RefusalCoverage> Coverage, string CardReference);

internal sealed record RefusalCoverage(string CapabilityKey, string Status, int RefusingHosts);

internal sealed record QueueStallEpisode(string Id, string Project, string? TaskKey, string? AttemptId,
    DateTime? StartedAt, DateTime ObservedAt, DateTime? EndedAt, string? Cause,
    string? State, IReadOnlyList<QueueRepairEffect> Repairs, int? ActiveJobs = null, string? CardReference = null);

internal sealed record QueueRepairEffect(string Id, string Action, DateTime? At, string Summary,
    IReadOnlyList<string> Executors, string Outcome, ReviewClaimDelivery? NextDeliveredClaim);

/// <summary>Reads published board, review claim and watchdog facts without asking any executor to probe.</summary>
internal sealed class QueueEvidenceProjection(
    TaskScannerService scanner, TaskListGitProjectionCache git, ProjectSettingsService settings,
    AttemptAuthorityService authority, V1ReviewExecutorRegistry registry, ClientIdentityStore clients,
    AccessSecurityStore security, ProjectRegistry projects, ReviewQueueEvidence evidence,
    WatcherCaseStore cases, StallInterventionStore interventions, TimelineLog timeline,
    IConfiguration configuration, TimeProvider time, ILogger<QueueEvidenceProjection> logger) : IDisposable
{
    private const int MaxRows = 100;
    private const int MaxRefusals = 32;
    private const int MaxRepairs = 16;
    private const int MaxRoundCards = 20;
    private const int MaxRoundsPerCard = 20;
    private const int RecoveryTimelineBytes = 256 * 1024;
    private readonly MemoryCache _receipts = new(new MemoryCacheOptions { SizeLimit = 128 });
    private readonly object _receiptGate = new();

    public void Dispose() => _receipts.Dispose();

    public QueueEvidenceResponse Read(Func<string?, bool> visible, int? requestedLimit, bool includeRounds = false)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var limit = Math.Clamp(requestedLimit ?? 50, 1, MaxRows);
        var board = scanner.TryGetPublishedBoard();
        var recorded = evidence.Read(now);
        var refusals = recorded.Refusals.ToLookup(row => row.View.AttemptId, StringComparer.Ordinal);
        var hosts = registry.ListCapabilitySnapshots();
        var runnerIdentities = security.ListRunners().ToDictionary(row => row.Id, StringComparer.Ordinal);
        var clientIdentities = clients.ListPublished().ToDictionary(row => row.Id, StringComparer.Ordinal);
        TaskInfo? FindVisible(string key)
            => scanner.FindPublishedJob(key) is { Fixture: false } task && visible(task.ProjectName) ? task : null;

        var pending = authority.ListPendingReviewAttempts()
            .Select(attempt => (Attempt: attempt, Task: FindVisible(attempt.TaskKey)))
            .Where(row => row.Task is not null)
            .ToLookup(row => row.Task!.TaskKey, row => row.Attempt, StringComparer.OrdinalIgnoreCase);
        var candidates = (board?.Live ?? [])
            .Where(task => !task.Fixture && visible(task.ProjectName))
            .SelectMany(task => task.State switch
            {
                TaskStates.Ready => new[] { (Task: task, Attempt: (ReviewAttemptDto?)null) },
                TaskStates.AutoReview => pending[task.TaskKey].Select(attempt => (Task: task, Attempt: (ReviewAttemptDto?)attempt)),
                _ => [],
            })
            .OrderBy(row => row.Task.RecordedLaneEntryAt is null)
            .ThenBy(row => row.Task.RecordedLaneEntryAt)
            .ThenBy(row => row.Task.TaskKey, StringComparer.Ordinal)
            .ThenBy(row => row.Attempt?.AttemptId, StringComparer.Ordinal)
            .Take(limit + 1).ToArray();
        var graph = board?.AutomationReferences;
        var dependencyFacts = git.ReadDependencyIntegration(graph?.DependencyTargets(
            candidates.Take(limit).Where(row => row.Task.State == TaskStates.Ready).Select(row => row.Task)) ?? []);
        var visibleClaims = recorded.Claims.Select(claim => (Claim: claim, Task: FindVisible(claim.TaskKey)))
            .Where(row => row.Task is not null)
            .Select(row => (Claim: row.Claim with { CardReference = CardReference(row.Task!) }, row.Task))
            .OrderBy(row => row.Claim.DeliveredAt).ToArray();
        var lastClaims = visibleClaims.ToLookup(row => row.Task!.ProjectName, StringComparer.OrdinalIgnoreCase);

        var waiting = candidates.Take(limit).Select(row =>
        {
            var task = row.Task;
            var project = settings.Get(task.ProjectName);
            if (row.Attempt is not { } attempt)
            {
                var dependencies = graph!.EvaluateWaitsOn(task, dependencyFacts, project.IntegrationBranch);
                return new WaitingWork(task.ProjectName, task.TaskKey, task.State, Known(task.RecordedLaneEntryAt),
                    null, null, null, dependencies.CycleDetected ? "dependency-cycle" : dependencies.Blocked ? "dependency" : null,
                    dependencies.Items.Count(edge => !edge.Fulfilled), [], [], CardReference(task));
            }

            var eligible = hosts.Where(host => Eligible(host, task.ProjectName, attempt, project.RequireDifferentReviewHost,
                runnerIdentities.GetValueOrDefault(host.RunnerId), clientIdentities.GetValueOrDefault(host.RunnerId))).ToArray();
            var currentInstances = eligible.ToDictionary(host => host.RunnerId, StringComparer.Ordinal);
            var current = refusals[attempt.AttemptId]
                .Where(row => ReferenceEquals(row.Plan, attempt.Subject.Plan)
                    && currentInstances.GetValueOrDefault(row.View.ExecutorId) is { } host
                    && host.InstanceId == row.View.InstanceId && host.HostId == row.View.HostId
                    && IsFresh(host, now))
                .Select(row => row.View)
                .OrderByDescending(row => row.ObservedAt).ThenBy(row => row.ExecutorId, StringComparer.Ordinal)
                .Take(MaxRefusals).ToArray();
            var coverage = current.SelectMany(row => row.CapabilityKeys).Distinct(StringComparer.Ordinal).Take(MaxRefusals)
                .Select(key => Coverage(key, current, eligible, attempt.Subject.Plan is not null, now)).ToArray();
            return new WaitingWork(task.ProjectName, task.TaskKey, task.State, Known(task.RecordedLaneEntryAt),
                attempt.AttemptId, Known(attempt.CreatedAt), lastClaims[task.ProjectName].LastOrDefault().Claim,
                current.FirstOrDefault()?.Reason, null, current, coverage, CardReference(task));
        }).ToArray();

        var stalls = ReadStalls(now, limit, visible, FindVisible, recorded.Stalls, visibleClaims,
            candidates.Where(row => row.Attempt is not null).Select(row => row.Task));
        var roundCards = includeRounds
            ? candidates.Take(limit).Select(row => row.Task)
                .Concat(visibleClaims.Reverse().Select(row => row.Task!))
                .DistinctBy(task => task.TaskKey, StringComparer.OrdinalIgnoreCase)
                .Take(MaxRoundCards + 1).ToArray()
            : [];
        return new(now, board is not null, waiting, stalls.Take(limit).ToArray(),
            candidates.Length > limit, stalls.Length > limit,
            includeRounds && board is not null ? roundCards.Take(MaxRoundCards).Select(task => ReadRounds(task, now)).ToArray() : null,
            roundCards.Length > MaxRoundCards);
    }

    private CardReviewRounds ReadRounds(TaskInfo task, DateTime now)
    {
        var key = ("review-rounds", task.FolderPath);
        lock (_receiptGate)
        {
            if (_receipts.TryGetValue(key, out var cached)) return (CardReviewRounds)cached!;
            var result = new CardReviewRounds(task.ProjectName, task.TaskKey, now, null, [], CardReference(task));
            try
            {
                if (Directory.Exists(task.FolderPath))
                {
                    var legacy = File.Exists(Path.Combine(task.FolderPath, ReviewRoundBudgetStore.FileName))
                        ? null : ReviewProjectionReader.Read(task, [], null).Attempts;
                    var rounds = ReviewRoundBudgetStore.Read(task.FolderPath, legacy).Rounds;
                    result = result with { DeliveredCount = rounds.Count, Rounds = rounds.TakeLast(MaxRoundsPerCard).ToArray() };
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(exception, "Review rounds unavailable for {TaskKey}", task.TaskKey);
            }
            Cache(key, result);
            return result;
        }
    }

    private bool Eligible(Contract.RunnerCapabilitySnapshotDto host, string project, ReviewAttemptDto attempt,
        bool requireDifferentHost, RunnerServiceIdentity? runner, ClientIdentity? client)
    {
        if (!registry.TryGetReviewExecutor(host.RunnerId, host.InstanceId, out var executor)
            || !executor.Capabilities.Contains(Contract.ReviewCapabilities.BaselineComparison)
            || !executor.Capabilities.Contains(Contract.ReviewCapabilities.DependencyPreparation)
            || client is { DrainRequestedAt: not null } or { Kind: ClientIdentityKind.Retired }
            || runner is { RevokedAt: not null } or { DrainRequestedAt: not null } or { RetireRequestedAt: not null }
            || runner?.Projects is { } bindings && !bindings.Any(bound => bound == RunnerProjectBinding.AllProjects
                || ProjectAccessAuthorization.SameProject(bound, project, projects))
            || MonolithTransitionAdapter.ReviewCheckoutRetryExcludesHost(
                authority.LastReviewCheckoutFailureOnHost(attempt.AttemptId, host.HostId),
                registry.CheckoutReadProbeIssuedAt(host.RunnerId, host.InstanceId)))
            return false;
        var codingHost = attempt.Subject.CodingHostId ?? authority.GetRun(attempt.SourceRunAttemptId)?.Lease?.HostId;
        return !(requireDifferentHost || attempt.Subject.Plan?.RequireDifferentHostFailureDomain == true)
            || !string.Equals(codingHost, host.HostId, StringComparison.Ordinal);
    }

    private RefusalCoverage Coverage(string key, ReviewCapabilityRefusal[] refusals,
        Contract.RunnerCapabilitySnapshotDto[] eligible, bool hasPlan, DateTime now)
    {
        var byExecutor = refusals.ToDictionary(row => row.ExecutorId, StringComparer.Ordinal);
        var model = key.Split(':', 3);
        var hosts = eligible.GroupBy(host => host.HostId, StringComparer.Ordinal).Select(host =>
        {
            var observations = host.Select(executor =>
            {
                if (!IsFresh(executor, now)) return (Accepts: false, Refuses: false);
                var refused = byExecutor.GetValueOrDefault(executor.RunnerId)?.CapabilityKeys
                    .Contains(key, StringComparer.Ordinal) == true;
                if (model is ["model-acceptance", var provider, var name])
                {
                    var probe = executor.Capabilities.FirstOrDefault(entry => entry.Key == key);
                    if (probe is null || probe.FreshUntil <= now) return (Accepts: false, Refuses: false);
                    var admission = registry.ModelAdmission(executor.RunnerId, executor.InstanceId, provider, name);
                    return (Accepts: admission == Contract.ModelAcceptanceAdmission.Accepted,
                        Refuses: refused && admission is Contract.ModelAcceptanceAdmission.Unavailable or Contract.ModelAcceptanceAdmission.Refused);
                }
                var admits = registry.AdmittedReviewCapabilities(executor.RunnerId, executor.InstanceId).Contains(key);
                return (Accepts: admits, Refuses: refused && !admits);
            }).ToArray();
            return (Accepts: observations.Any(row => row.Accepts), Refuses: observations.All(row => row.Refuses));
        }).ToArray();
        var refusing = hosts.Count(row => row.Refuses);
        var status = !hasPlan || hosts.Length == 0 || hosts.Any(row => !row.Accepts && !row.Refuses)
            ? "incomplete-observations"
            : hosts.All(row => row.Refuses) ? "all-eligible-hosts-refused"
            : refusing switch { 0 => "no-current-refusals", 1 => "one-host-refused", _ => "some-hosts-refused" };
        return new(key, status, refusing);
    }

    private static bool IsFresh(Contract.RunnerCapabilitySnapshotDto host, DateTime now)
        => host.HostAdmission.AdmissionState == "open" && host.LastSeenAt <= now
            && now - host.LastSeenAt <= V1ReviewExecutorRegistry.ReviewExecutorHeartbeatStaleAfter;

    private QueueStallEpisode[] ReadStalls(DateTime now, int limit, Func<string?, bool> visible, Func<string, TaskInfo?> find,
        ReviewQueueStall[] stalls, (ReviewClaimDelivery Claim, TaskInfo? Task)[] claims, IEnumerable<TaskInfo> pending)
    {
        var root = configuration["TaskRepository"];
        var (cases, records) = ReadReceipts(root, now);
        var visibleRecords = records.Where(record => visible(record.Project)).ToArray();
        var byCase = visibleRecords.Where(record => record.CaseId is not null)
            .ToLookup(record => record.CaseId!, StringComparer.Ordinal);
        var reviewStalls = stalls.Select(stall => (Stall: stall, Task: find(stall.TaskKey)))
            .Where(row => row.Task is not null).ToArray();

        var repairCards = reviewStalls.Select(row => row.Task!)
            .Concat(claims.Reverse().Select(row => row.Task!))
            .Concat(pending)
            .DistinctBy(task => task.TaskKey, StringComparer.OrdinalIgnoreCase)
            .Take(MaxRows).ToArray();
        var recovery = repairCards.SelectMany(task => ReadReviewRepairs(task, now))
            .DistinctBy(repair => repair.Id, StringComparer.Ordinal)
            .Where(repair => repair.At is null || repair.At >= now - ReviewQueueEvidence.History)
            .ToLookup(repair => repair.AttemptId, StringComparer.Ordinal);
        var repairClaims = MatchRepairClaims(recovery, visibleRecords, claims);
        var review = reviewStalls.Select(row =>
        {
            var (stall, task) = row;
            var repairs = recovery[stall.AttemptId].Where(repair => InEpisode(repair.At, stall));
            return new QueueStallEpisode($"review:{stall.AttemptId}:{stall.ObservedAt.Ticks}", task!.ProjectName,
                task.TaskKey, stall.AttemptId, stall.StartedAt, stall.ObservedAt, stall.EndedAt, stall.Cause, stall.EndedAt is null ? "open" : "resolved",
                repairs.OrderByDescending(repair => repair.At).Take(MaxRepairs)
                    .Select(repair => CheckoutRepair(repair, repairClaims)).ToArray(),
                visible(QuotaProbeSignalProbe.WorkspaceProject) ? stall.ActiveJobs : null, CardReference(task!));
        });
        var receiptOnly = recovery.SelectMany(group => group).Where(repair => !reviewStalls.Any(row =>
                row.Stall.AttemptId == repair.AttemptId && InEpisode(repair.At, row.Stall)))
            .Select(repair => new QueueStallEpisode($"repair:{repair.Id}", repair.Project,
                repair.TaskKey, repair.AttemptId, null, repair.At ?? now, null, null, null,
                [CheckoutRepair(repair, repairClaims)], CardReference: repair.CardReference));

        var watcher = cases.Where(item => visible(item.Project) && item.Subject is not null
                && (item.LastSeenUtc >= now - ReviewQueueEvidence.History
                    || item.State is WatcherCaseStates.Open or WatcherCaseStates.DecisionRequired))
            .OrderByDescending(item => item.LastSeenUtc).Take(limit + 1)
            .Select(item => new QueueStallEpisode(item.Id, item.Project, null, null, Known(item.SinceUtc), item.LastSeenUtc,
                null, item.DetectorClass, item.State, byCase[item.Id].Where(record =>
                        string.Equals(record.Project, item.Project, StringComparison.OrdinalIgnoreCase)
                        && record.Subject == item.Subject && (Known(item.SinceUtc) is not { } since || record.DecidedAtUtc >= since))
                    .OrderByDescending(record => record.DecidedAtUtc).DistinctBy(record => record.Id).Take(MaxRepairs)
                    .Select(record => WatcherRepair(record, repairClaims)).ToArray()));

        return review.Concat(receiptOnly).Concat(watcher).OrderByDescending(row => row.ObservedAt)
            .ThenBy(row => row.Id, StringComparer.Ordinal).Take(limit + 1).ToArray();
    }

    private (IReadOnlyCollection<WatcherCase> Cases, IReadOnlyList<StallInterventionRecord> Receipts)
        ReadReceipts(string? root, DateTime now)
    {
        lock (_receiptGate)
        {
            if (!_receipts.TryGetValue("watcher", out var entry))
            {
                entry = (string.IsNullOrWhiteSpace(root) ? Array.Empty<WatcherCase>() : cases.All(root),
                    interventions.All().Where(record => record.DecidedAtUtc >= now - ReviewQueueEvidence.History).ToArray());
                Cache("watcher", entry);
            }
            return ((IReadOnlyCollection<WatcherCase>, StallInterventionRecord[]))entry!;
        }
    }

    private ReviewQueueRepair[] ReadReviewRepairs(TaskInfo task, DateTime now)
    {
        lock (_receiptGate)
        {
            if (_receipts.TryGetValue(task.FolderPath, out var cached)) return (ReviewQueueRepair[])cached!;
            List<TimelineEvent> events;
            try
            {
                events = timeline.ReadRecent(task.FolderPath, RecoveryTimelineBytes);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(exception, "Queue recovery timeline unavailable for {TaskKey}", task.TaskKey);
                return [];
            }

            var repairs = events.Where(row => row.Kind == TimelineEventKinds.ReviewClaimPauseScoped && row.RunId is not null
                    && (Known(row.Ts) is null || row.Ts >= now - ReviewQueueEvidence.History)
                    && row.Details?.GetValueOrDefault(ReviewClaimStallRecovery.ReceiptIdKey) is not null)
                .OrderByDescending(row => row.Ts)
                .DistinctBy(row => row.Details![ReviewClaimStallRecovery.ReceiptIdKey], StringComparer.Ordinal)
                .Take(MaxRepairs)
                .Select(row => new ReviewQueueRepair(row.Details![ReviewClaimStallRecovery.ReceiptIdKey], row.RunId!,
                    task.TaskKey, task.ProjectName, Known(row.Ts), row.Summary, ReadExecutors(row.Details.GetValueOrDefault(ReviewClaimStallRecovery.ExecutorsKey)),
                    CardReference(task)))
                .ToArray();
            Cache(task.FolderPath, repairs);
            return repairs;
        }
    }

    private void Cache(object key, object entry)
        => _receipts.Set(key, entry, new MemoryCacheEntryOptions
            { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15) });

    private static string[] ReadExecutors(string? raw)
    {
        if (raw is null) return [];
        try { return JsonSerializer.Deserialize<string[]>(raw)?.Take(MaxRefusals).ToArray() ?? []; }
        catch (JsonException) { return []; }
    }

    private static bool InEpisode(DateTime? at, ReviewQueueStall stall)
        => at is { } known && known >= (stall.StartedAt ?? stall.ObservedAt)
            && (stall.EndedAt is null || known < stall.EndedAt);

    private static Dictionary<(string Action, string Id), ReviewClaimDelivery> MatchRepairClaims(
        ILookup<string, ReviewQueueRepair> checkoutRepairs, IEnumerable<StallInterventionRecord> records,
        (ReviewClaimDelivery Claim, TaskInfo? Task)[] claims)
    {
        var restarts = records.Where(record => record.Action == StallInterventionActions.RestartService
                && record.EffectObserved == true && Known(record.RestartObservedAtUtc) is not null)
            .ToLookup(record => record.Host, StringComparer.Ordinal);
        var matches = new Dictionary<(string Action, string Id), ReviewClaimDelivery>();
        foreach (var (claim, task) in claims)
        {
            var repairs = checkoutRepairs[claim.AttemptId].Where(repair => repair.At <= claim.DeliveredAt
                    && repair.Executors.Contains(claim.ExecutorId, StringComparer.Ordinal))
                .Select(repair => (Action: TimelineEventKinds.ReviewClaimPauseScoped, repair.Id, repair.At))
                .Concat(restarts[claim.HostId].Where(record => record.RestartObservedAtUtc <= claim.DeliveredAt
                        && MatchesRestartScope(record, claim, task!))
                    .Select(record => (Action: record.Action, record.Id, At: record.RestartObservedAtUtc)))
                .ToArray();
            // Consider superseding receipts before applying episode and display limits.
            var latest = repairs.Max(repair => repair.At);
            foreach (var repair in repairs.Where(repair => repair.At == latest))
                matches.TryAdd((repair.Action, repair.Id), claim);
        }
        return matches;
    }

    private static bool MatchesRestartScope(StallInterventionRecord record, ReviewClaimDelivery claim, TaskInfo task)
        => (record.Project == QuotaProbeSignalProbe.WorkspaceProject
                || string.Equals(task.ProjectName, record.Project, StringComparison.OrdinalIgnoreCase))
            && (record.ReviewAttemptId is { } attempt ? claim.AttemptId == attempt
                : record.AffectedCards.Any(key => string.Equals(key, claim.TaskKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, task.Key, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(key, task.Id, StringComparison.OrdinalIgnoreCase)));

    private static QueueRepairEffect CheckoutRepair(ReviewQueueRepair repair,
        Dictionary<(string Action, string Id), ReviewClaimDelivery> claims)
    {
        var next = claims.GetValueOrDefault((TimelineEventKinds.ReviewClaimPauseScoped, repair.Id));
        return new(repair.Id, TimelineEventKinds.ReviewClaimPauseScoped, repair.At, repair.Summary,
            repair.Executors, next is null ? "unconfirmed" : "claim-observed", next);
    }

    private static QueueRepairEffect WatcherRepair(StallInterventionRecord record,
        Dictionary<(string Action, string Id), ReviewClaimDelivery> claims)
    {
        var at = Known(record.RestartObservedAtUtc);
        var next = claims.GetValueOrDefault((record.Action, record.Id));
        return new(record.Id, record.Action, at ?? Known(record.DecidedAtUtc), record.Status,
            [], next is null ? "unconfirmed" : "claim-observed", next);
    }

    private static DateTime? Known(DateTime? value) => value == default(DateTime) ? null : value;

    private static string CardReference(TaskInfo task)
        => string.IsNullOrWhiteSpace(task.Key) ? task.Id : task.Key;
}
