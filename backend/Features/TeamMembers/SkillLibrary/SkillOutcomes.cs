using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TestRuns;

namespace AgentStudio.TeamMembers;

internal sealed record SkillOutcomeFigures(int CardsReached, int? CardsOpen, int? TerminalCards,
    int? AcceptedTerminalCards, double? MeanFixRounds, int? CardsWithFindings);

internal sealed record SkillOutcomeProject(string ProjectId, SkillOutcomeFigures Figures);

internal sealed record SkillOutcomeVersion(string? Version, IReadOnlyList<SkillOutcomeProject> Projects,
    SkillOutcomeFigures Total);

internal sealed record SkillOutcomesResponse(string Interpretation, DateTimeOffset? From, DateTimeOffset? To,
    IReadOnlyList<SkillOutcomeVersion> Versions);

internal sealed record SkillCardOutcome(bool? Terminal, bool? Accepted, int? FixRounds, bool? HasFindings);

internal static class SkillOutcomes
{
    internal static SkillOutcomesResponse Read(StudioDecisionStore decisions, TaskScannerService scanner,
        ReviewProjectionService reviews, TimelineLog timeline, string skillId, IReadOnlyList<ProjectRecord> projects,
        DateTimeOffset? from, DateTimeOffset? to)
    {
        var deliveries = decisions.SkillDeliveredCards(skillId, projects.Select(project => project.Id).ToArray(), from, to);
        var projectLookup = projects.ToDictionary(project => project.Id);
        var outcomes = new Dictionary<(string Project, string Card), SkillCardOutcome>();
        var versions = deliveries.GroupBy(delivery => delivery.Version).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(version =>
            {
                var rows = version.GroupBy(delivery => delivery.ProjectId).OrderBy(group => group.Key, StringComparer.Ordinal)
                    .Select(project =>
                    {
                        var storage = projectLookup[project.Key].StorageLocation;
                        var cards = project.Select(delivery =>
                        {
                            var task = string.IsNullOrWhiteSpace(storage) ? null
                                : scanner.FindJobInPublication(delivery.TaskKey, storage);
                            return (Key: task?.TaskKey ?? delivery.TaskKey, Task: task);
                        }).DistinctBy(card => card.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(card =>
                            {
                                var key = (project.Key, card.Key);
                                if (!outcomes.TryGetValue(key, out var outcome))
                                {
                                    outcome = ReadCard(card.Task, reviews, timeline);
                                    outcomes.Add(key, outcome);
                                }
                                return outcome;
                            }).ToArray();
                        return new SkillOutcomeProject(project.Key, Measure(cards));
                    }).ToArray();
                return new SkillOutcomeVersion(version.Key, rows, Total(rows.Select(row => row.Figures).ToArray()));
            }).ToArray();
        return new("observed-co-occurrence", from, to, versions);
    }

    private static SkillCardOutcome ReadCard(TaskInfo? task, ReviewProjectionService reviews, TimelineLog timeline)
    {
        if (task is null) return new(null, null, null, null);
        var events = timeline.ReadLaneHistory(task.FolderPath).ToArray();
        var projection = reviews.Read(task);
        var evidence = ReviewEvidenceLog.ReadLatestPerId(task.FolderPath);
        return Card(task.State, events, projection, evidence.Count > 0,
            File.Exists(TaskPaths.ReviewEvidenceLog(task.FolderPath)));
    }

    internal static SkillCardOutcome Card(string state, IReadOnlyList<TimelineEvent> events,
        ReviewProjectionView review, bool hasEvidence, bool evidenceAvailable)
    {
        var terminal = state is TaskStates.Completed or TaskStates.Archive;
        bool? accepted = state == TaskStates.Completed;
        if (state == TaskStates.Archive)
        {
            var archived = events.Where(row => row.Kind == TimelineEventKinds.LaneChanged
                && row.Details?.GetValueOrDefault("to") == TaskStates.Archive).MaxBy(row => row.Ts);
            var prior = archived?.Details?.GetValueOrDefault("from");
            accepted = string.IsNullOrWhiteSpace(prior) ? null : prior == TaskStates.Completed;
        }
        var reviewAvailable = review.Attempts.Count > 0;
        // A fix round is a return from review to coding, excluding review-only retries.
        int? fixes = reviewAvailable && events.Any(row => row.Kind == TimelineEventKinds.LaneChanged)
            ? events.Count(row => row.Kind == TimelineEventKinds.LaneChanged
                && row.Details?.GetValueOrDefault("from") is TaskStates.AutoReview or TaskStates.HumanReview
                && row.Details?.GetValueOrDefault("to") is TaskStates.Ready or TaskStates.Progress)
            : null;
        bool? findings = reviewAvailable || evidenceAvailable
            ? hasEvidence || review.Attempts.Any(attempt =>
                attempt.Aspects.Any(aspect => IsFinding(aspect.Status))
                || attempt.Plane == ReviewPlane.Local && IsFinding(attempt.Outcome))
            : null;
        return new(terminal, accepted, fixes, findings);
    }

    private static bool IsFinding(string? status) => status is not null
        && (TaskScopedTestEvidenceReader.IsBlocking(status) || status.Equals("concerns", StringComparison.OrdinalIgnoreCase));

    internal static SkillOutcomeFigures Measure(IReadOnlyList<SkillCardOutcome> cards)
    {
        var terminal = cards.Where(card => card.Terminal == true).ToArray();
        var statesKnown = cards.All(card => card.Terminal.HasValue);
        return new(cards.Count,
            statesKnown ? cards.Count(card => card.Terminal == false) : null,
            statesKnown ? terminal.Length : null,
            statesKnown && terminal.All(card => card.Accepted.HasValue) ? terminal.Count(card => card.Accepted == true) : null,
            statesKnown && terminal.Length > 0 && terminal.All(card => card.FixRounds.HasValue)
                ? terminal.Average(card => card.FixRounds!.Value) : null,
            cards.All(card => card.HasFindings.HasValue) ? cards.Count(card => card.HasFindings == true) : null);
    }

    internal static SkillOutcomeFigures Total(IReadOnlyList<SkillOutcomeFigures> rows)
    {
        int? Sum(Func<SkillOutcomeFigures, int?> select) => rows.All(row => select(row).HasValue)
            ? rows.Sum(row => select(row)!.Value) : null;
        var terminal = Sum(row => row.TerminalCards);
        return new(rows.Sum(row => row.CardsReached), Sum(row => row.CardsOpen), terminal,
            Sum(row => row.AcceptedTerminalCards),
            terminal > 0 && rows.All(row => row.MeanFixRounds.HasValue)
                ? rows.Sum(row => row.MeanFixRounds!.Value * row.TerminalCards!.Value) / terminal : null,
            Sum(row => row.CardsWithFindings));
    }
}
