namespace AgentStudio.Improvements;

/// <summary>The figures of one window. The cycle-time report carries the flow segments (<c>detail=transitions</c>).</summary>
public sealed record ImprovementLossInput(
    ProjectCycleTimeResponse CycleTime,
    ProjectRunTimeResponse RunTime,
    IReadOnlyList<ImprovementExtraRound> ExtraRounds);

/// <summary>
/// Pure function from the existing reports of two weeks to the sorted list. The
/// table of losses is fixed and documented in <c>docs/operations/improvements.md</c>.
/// </summary>
public static class ImprovementLossBuilder
{
    private const int MaxExamples = 3;

    private sealed record Loss(string Key, string Label, string Group,
        Func<ImprovementLossInput, double> Seconds,
        Func<ImprovementLossInput, IEnumerable<(string Card, double Seconds)>>? Cards = null);

    private static readonly IReadOnlyList<Loss> Table =
    [
        Run("coding.build", "Builds in coding runs", RunTimeAttemptKinds.Coding, c => c == RunTimeCategories.Build),
        Run("coding.tests", "Tests in coding runs", RunTimeAttemptKinds.Coding, c => c == RunTimeCategories.Tests),
        Run("coding.e2e", "End-to-end tests in coding runs", RunTimeAttemptKinds.Coding, c => c == RunTimeCategories.EndToEnd),
        Run("coding.lint", "Lint and guards in coding runs", RunTimeAttemptKinds.Coding, c => c == RunTimeCategories.LintGuards),
        Run("coding.other", "Other commands in coding runs", RunTimeAttemptKinds.Coding, c => c == RunTimeCategories.Other),
        Run("coding.model", "Model time in coding runs", RunTimeAttemptKinds.Coding, c => c == RunTimeCategories.Model),
        Run("review.build", "Builds in reviews", RunTimeAttemptKinds.Review, c => c == RunTimeCategories.Build),
        Run("review.tests", "Tests in reviews", RunTimeAttemptKinds.Review, c => c == RunTimeCategories.Tests),
        Run("review.other", "Other work in reviews", RunTimeAttemptKinds.Review,
            c => c is not (RunTimeCategories.Build or RunTimeCategories.Tests)),
        Resource("wait.coding-slot", "Waiting for a coding slot", "codingSlot"),
        Resource("wait.review-slot", "Waiting for a review slot", "reviewSlot"),
        Resource("wait.integration-lane", "Waiting in the integration lane", "integrationLane"),
        new("wait.system-hold", "Held by the system", ImprovementLossGroups.Wait,
            input => input.CycleTime.Holds.Sum(h => h.Duration.Total),
            input => Segments(input, s => s.Class == "systemHold" && s.Kind is not null)),
        Rework("rework.conflict", "Extra rounds after a merge conflict", TimelineEventKinds.IntegrationRecoveryQueued),
        Rework("rework.findings", "Extra rounds after review findings", TimelineEventKinds.QualityLoopReopened),
        new("rework.no-delivery", "Coding without delivery", ImprovementLossGroups.Rework,
            input => Total(input.CycleTime.Steps, "codingNoDelivery"),
            input => Segments(input, s => s.Class == "active" && s.Step == "codingNoDelivery")),
    ];

    /// <summary><paramref name="before"/> is null when the week before has no figures.</summary>
    public static ImprovementLossList Build(string projectId, string project, DateOnly day, DateTime computedAt,
        ImprovementLossInput current, ImprovementLossInput? before)
    {
        var cards = current.CycleTime.Coverage.TasksInWindow;
        var cardsBefore = before?.CycleTime.Coverage.TasksInWindow ?? 0;
        var losses = Table
            .Select(loss => (Loss: loss, Seconds: loss.Seconds(current), Before: before is null ? 0 : loss.Seconds(before)))
            .Where(row => row.Seconds > 0 || row.Before > 0)
            .OrderByDescending(row => row.Seconds)
            .Select(row =>
            {
                var minutes = MinutesPerCard(row.Seconds, cards);
                var minutesBefore = MinutesPerCard(row.Before, cardsBefore);
                return new ImprovementLoss(row.Loss.Key, row.Loss.Label, row.Loss.Group, Hours(row.Seconds),
                    minutes, minutesBefore, ChangePercent(minutes, minutesBefore),
                    row.Loss.Cards is null ? [] : Largest(row.Loss.Cards(current)));
            })
            .ToList();
        var until = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return new ImprovementLossList(projectId, project)
        {
            Day = day,
            Since = until.AddDays(-7),
            Until = until,
            ComputedAt = computedAt,
            FinishedCards = cards,
            FinishedCardsBefore = before is null ? null : cardsBefore,
            Losses = losses,
            ExcludedHours = new ImprovementExcludedHours(FlowHours(current, "humanWait"), FlowHours(current, "dependencyWait")),
        };
    }

    private static Loss Run(string key, string label, string kind, Func<string, bool> category)
        => new(key, label, ImprovementLossGroups.Run, input => input.RunTime.Composition
            .Where(c => c.Kind == kind)
            .SelectMany(c => c.Categories)
            .Where(c => category(c.Category))
            .Sum(c => c.Seconds));

    private static Loss Resource(string key, string label, string resource)
        => new(key, label, ImprovementLossGroups.Wait,
            input => Total(input.CycleTime.Resources, resource),
            input => Segments(input, s => s.Class == "resourceWait" && s.Resource == resource));

    private static Loss Rework(string key, string label, string trigger)
        => new(key, label, ImprovementLossGroups.Rework,
            input => input.ExtraRounds.Where(r => r.Trigger == trigger).Sum(r => r.Seconds),
            input => input.ExtraRounds.Where(r => r.Trigger == trigger).Select(r => (r.TaskKey, r.Seconds)));

    private static double Total(IEnumerable<FlowDimensionAggregate> rows, string id)
        => rows.Where(r => r.Id == id).Sum(r => r.Duration.Total);

    private static IEnumerable<(string Card, double Seconds)> Segments(ImprovementLossInput input, Func<FlowSegment, bool> matches)
        => input.CycleTime.Tasks.SelectMany(task => (task.Flow?.Segments ?? []).Where(matches)
            .Select(segment => (task.TaskKey, segment.Seconds)));

    private static IReadOnlyList<string> Largest(IEnumerable<(string Card, double Seconds)> shares)
        => shares.GroupBy(s => s.Card, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Card: g.Key, Seconds: g.Sum(s => s.Seconds)))
            .Where(c => c.Seconds > 0)
            .OrderByDescending(c => c.Seconds).ThenBy(c => c.Card, StringComparer.OrdinalIgnoreCase)
            .Take(MaxExamples).Select(c => c.Card).ToList();

    private static double FlowHours(ImprovementLossInput input, string stage)
        => Hours(input.CycleTime.Flow.Where(f => f.Stage == stage).Sum(f => f.Total));

    private static double Hours(double seconds) => Math.Round(seconds / 3600, 2);

    private static double? MinutesPerCard(double seconds, int cards)
        => cards == 0 ? null : Math.Round(seconds / 60 / cards, 1);

    private static double? ChangePercent(double? now, double? before)
        => now is null || before is null or 0 ? null : Math.Round((now.Value - before.Value) / before.Value * 100, 1);
}
