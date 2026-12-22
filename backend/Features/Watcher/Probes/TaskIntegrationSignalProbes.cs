using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Watcher;

/// <summary>
/// Repetition detector (§10.2) wired to the durable integration-status
/// projection every task already carries. Groups cards in one project that
/// share the same integration failure fingerprint (<see cref="TaskIntegrationFailure.Code"/>)
/// - the real signal behind the QS-102 "nine reviewed deliveries blocked by
/// one dirty integration checkout" finding.
/// </summary>
public sealed class IntegrationFailureRepetitionProbe : IWatcherSignalProbe
{
    public string Name => "integration-failure-repetition";

    private readonly TaskScannerService _scanner;
    private readonly IConfiguration _configuration;

    public IntegrationFailureRepetitionProbe(TaskScannerService scanner, IConfiguration configuration)
    {
        _scanner = scanner;
        _configuration = configuration;
    }

    public IReadOnlyList<WatcherSignalObservation> Collect(string workspaceRoot, DateTime nowUtc)
    {
        var minCards = Math.Max(2, _configuration.GetValue("Watcher:RepetitionMinAffectedCards", 2));
        var tasks = _scanner.ScanAllJobs()
            .Where(t => t.Integration is { Status: IntegrationStatuses.ConflictSkipped, Failure: not null });

        var results = new List<WatcherSignalObservation>();
        foreach (var group in tasks.GroupBy(t => (t.ProjectName, t.Integration!.Failure!.Code)))
        {
            var members = group.ToList();
            if (members.Count < minCards) continue;
            var failure = members[0].Integration!.Failure!;
            results.Add(new WatcherSignalObservation
            {
                DetectorClass = WatcherDetectorClasses.Repetition,
                Project = group.Key.ProjectName,
                FingerprintKey = group.Key.Code,
                Summary = $"{members.Count} cards in {group.Key.ProjectName} blocked by the same integration failure '{failure.Label}': {failure.Reason}",
                ObservedAtUtc = nowUtc,
                AffectedCards = members.Select(t => t.Id).ToList(),
                Details = new Dictionary<string, string>
                {
                    ["failureCode"] = failure.Code,
                    ["failureReason"] = failure.Reason,
                    ["rebaseRecoveryAvailable"] = failure.RebaseRecoveryAvailable.ToString(),
                    ["affectedCount"] = members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            });
        }
        return results;
    }
}

/// <summary>
/// Contradiction detector (§10.2) wired to the durable lane-vs-integration
/// projection. A card that reached a completed/reviewed lane while its own
/// integration truth says the work never landed is exactly the "Completed
/// without Git-proven integration" contradiction of the AGT-2531 mockup and
/// the AGT-2713 crash-plus-empty-completion finding of §10.1. A no-branch card
/// counts only when it delivered something (AGT-5320): without a commit or a
/// result reference there is nothing to integrate.
/// </summary>
public sealed class TaskLaneIntegrationContradictionProbe : IWatcherSignalProbe
{
    public const string ProbeName = "lane-integration-contradiction";

    public string Name => ProbeName;

    private readonly TaskScannerService _scanner;

    public TaskLaneIntegrationContradictionProbe(TaskScannerService scanner)
    {
        _scanner = scanner;
    }

    public IReadOnlyList<WatcherSignalObservation> Collect(string workspaceRoot, DateTime nowUtc)
        => Observe(_scanner.ScanAllJobs(), nowUtc);

    public static IReadOnlyList<WatcherSignalObservation> Observe(IEnumerable<TaskInfo> tasks, DateTime nowUtc)
    {
        var results = new List<WatcherSignalObservation>();
        var contradictions = tasks
            .Select(task => (Task: task, Status: LaneIntegrationContradictionPolicy.ContradictingStatus(
                task.State, task.Integration?.Status, LaneIntegrationContradictionPolicy.HasDelivery(task))))
            .Where(x => x.Status is not null);
        foreach (var group in contradictions.GroupBy(x => (x.Task.ProjectName, Status: x.Status!)))
        {
            var members = group.ToList();
            if (members.Count > LaneIntegrationContradictionPolicy.MaxSingleCardFindings)
            {
                var cards = members.Select(x => x.Task.Id).ToList();
                results.Add(new WatcherSignalObservation
                {
                    DetectorClass = WatcherDetectorClasses.Contradiction,
                    Project = group.Key.ProjectName,
                    FingerprintKey = $"cards:{group.Key.Status}",
                    Summary = $"{cards.Count} cards in {group.Key.ProjectName} sit in a completed or review lane but integration status is '{group.Key.Status}': {string.Join(", ", cards)}.",
                    ObservedAtUtc = nowUtc,
                    AffectedCards = cards,
                    Details = new Dictionary<string, string>
                    {
                        ["integrationStatus"] = group.Key.Status,
                        ["affectedCount"] = cards.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["affectedCards"] = string.Join(", ", cards),
                    },
                });
                continue;
            }

            foreach (var (task, status) in members)
                results.Add(new WatcherSignalObservation
                {
                    DetectorClass = WatcherDetectorClasses.Contradiction,
                    Project = task.ProjectName,
                    FingerprintKey = $"{task.Id}:{status}",
                    Summary = $"{task.Id} sits in {task.State} but integration status is '{status}': the lane projection and Git-proven integration truth disagree.",
                    ObservedAtUtc = nowUtc,
                    AffectedCards = [task.Id],
                    Details = new Dictionary<string, string>
                    {
                        ["lane"] = task.State,
                        ["integrationStatus"] = status!,
                        ["integrationDetail"] = task.Integration?.Detail ?? "(none)",
                    },
                });
        }
        return results;
    }
}

/// <summary>Pure rule of the lane-vs-integration contradiction detector.</summary>
public static class LaneIntegrationContradictionPolicy
{
    /// <summary>More cards with the same cause in one project collapse into one finding.</summary>
    public const int MaxSingleCardFindings = 5;

    private static readonly string[] ContradictingLanes = [TaskStates.Completed, TaskStates.AutoReview];

    /// <summary>The integration status that contradicts the lane, or null when the card is consistent.</summary>
    public static string? ContradictingStatus(string lane, string? integrationStatus, bool hasDelivery)
    {
        if (!ContradictingLanes.Contains(lane)) return null;
        var status = integrationStatus ?? IntegrationStatuses.NoBranch;
        if (status == IntegrationStatuses.ConflictSkipped) return status;
        return status == IntegrationStatuses.NoBranch && hasDelivery ? status : null;
    }

    /// <summary>A task commit or a result reference proves that the card delivered something.</summary>
    public static bool HasDelivery(TaskInfo task)
        => task.Commits.Count > 0
            || !string.IsNullOrWhiteSpace(task.Integration?.DeliveryRef)
            || task.Commit is not null
            || !string.IsNullOrWhiteSpace(task.CompletionClaim?.ResultSha)
            || !string.IsNullOrWhiteSpace(task.CompletionClaim?.CommitSha);
}
