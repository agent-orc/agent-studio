namespace AgentStudio.Projects.CycleTime.RunTime;

/// <summary>
/// One accepted documentation-only card: where its time went from Ready to
/// integrated. Waits are the cycle-time episode segments; run seconds are the
/// stored breakdowns of the attempts inside the card's latest completion episode.
/// </summary>
public sealed record RunTimeDocsOnlyRow(
    string TaskId,
    string TaskKey,
    /// <summary>Project watch path, so the row opens the card like every other task link.</summary>
    string WatchPath,
    string Title,
    DateTime CompletedAt,
    /// <summary>Changed paths of the accepted delivery; null when its settlement recorded no count.</summary>
    int? ChangedPaths,
    /// <summary>Time in Ready before the claim: the cycle-time <c>codingSlot</c> wait.</summary>
    double ReadySeconds,
    int CodingRuns,
    double CodingSeconds,
    /// <summary>Worktree preparation (<c>project-prepare</c>) before the CLI started, summed over the coding runs.</summary>
    double CodingPreparationSeconds,
    /// <summary>Build, test, lint, guard and end-to-end time inside the coding runs.</summary>
    double CodingCheckSeconds,
    double ReviewWaitSeconds,
    int Reviews,
    /// <summary>Review commands: agent aspects plus tool commands, over all review rounds.</summary>
    int ReviewSteps,
    int ReviewAspects,
    IReadOnlyList<string> ReviewModels,
    double ReviewSeconds,
    /// <summary>Build, test, lint, guard and end-to-end time inside the reviews.</summary>
    double ReviewCheckSeconds,
    double IntegrationWaitSeconds,
    int IntegrationChecks,
    double IntegrationSeconds,
    double HumanWaitSeconds,
    /// <summary>First coding run start to the end of the last integration check; null when either is missing.</summary>
    double? ClaimToIntegratedSeconds,
    decimal CostUsd,
    long Tokens,
    /// <summary>Model calls of the episode without a price; their cost is not in <see cref="CostUsd"/>.</summary>
    int UnpricedCalls);

/// <summary>One time sink over the selected docs-only cards. <see cref="Share"/> is of the sum over all sinks.</summary>
public sealed record RunTimeDocsOnlyStage(
    string Key,
    string Label,
    double? P50Seconds,
    double? P90Seconds,
    double TotalSeconds,
    double Share);

/// <summary>
/// Response of <c>GET /api/projects/{project}/cycle-time/run-time/docs-only</c>
/// (AGT-4771): the newest accepted documentation-only cards of the window and
/// what each still costs end to end.
/// </summary>
public sealed record ProjectRunTimeDocsOnlyResponse(
    string Project,
    string Window,
    DateTime CapturedAt,
    DateTime? Since,
    DateTime Until,
    /// <summary>Only cards completed at or after this instant; null for the whole window.</summary>
    DateTime? CompletedSince,
    int Limit,
    /// <summary>Completed cards of the window (after <see cref="CompletedSince"/>).</summary>
    int CompletedCards,
    /// <summary>Docs-only cards found before the limit applied.</summary>
    int DocsOnlyCards,
    /// <summary>Cards whose accepted delivery changed a path outside the documentation paths.</summary>
    int ExcludedCards,
    /// <summary>Cards whose latest review recorded no delivery paths (older settlements before a backfill, or no review).</summary>
    int UnclassifiedCards,
    double TargetSeconds,
    double? P50ClaimToIntegratedSeconds,
    double? P90ClaimToIntegratedSeconds,
    /// <summary>Selected cards integrated within <see cref="TargetSeconds"/> of their claim.</summary>
    int CardsWithinTarget,
    decimal? P50CostUsd,
    decimal TotalCostUsd,
    /// <summary>Every time sink, largest total first.</summary>
    IReadOnlyList<RunTimeDocsOnlyStage> Stages,
    /// <summary>Keys of the two largest time sinks.</summary>
    IReadOnlyList<string> LargestTimeSinks,
    IReadOnlyList<RunTimeDocsOnlyRow> Rows);

/// <summary>
/// Selects the accepted documentation-only cards and measures them. A card
/// counts when the latest review inside its completion episode judged a
/// delivery whose every changed path is documentation by
/// <see cref="AgentStudio.Integration.DocsOnlyDeliveryPolicy"/>. Fail closed: a
/// latest review without a known class leaves the card unclassified, even
/// when an earlier round was docs-only. Pure, like <see cref="RunTimeCardReport"/>.
/// </summary>
public static class RunTimeDocsOnlyReport
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 200;
    /// <summary>The AGT-4771 target: claim to integrated in under 15 minutes.</summary>
    public const double TargetSeconds = 15 * 60;

    public const string Ready = "ready";
    public const string Coding = "coding";
    public const string ReviewWait = "reviewWait";
    public const string Review = "review";
    public const string IntegrationWait = "integrationWait";
    public const string Integration = "integration";
    public const string Human = "human";

    private static readonly IReadOnlyList<(string Key, string Label, Func<RunTimeDocsOnlyRow, double> Seconds)> Sinks =
    [
        (Ready, "Ready before claim", r => r.ReadySeconds),
        (Coding, "Coding round", r => r.CodingSeconds),
        (ReviewWait, "Waiting for review", r => r.ReviewWaitSeconds),
        (Review, "Review", r => r.ReviewSeconds),
        (IntegrationWait, "Waiting for integration", r => r.IntegrationWaitSeconds),
        (Integration, "Integration", r => r.IntegrationSeconds),
        (Human, "Human wait", r => r.HumanWaitSeconds),
    ];

    public static ProjectRunTimeDocsOnlyResponse Build(
        ProjectCycleTimeResponse cycle,
        DateTime until,
        IReadOnlyList<RunTimeBreakdown> breakdowns,
        DateTime? completedSince,
        int limit)
    {
        var byTask = breakdowns
            .GroupBy(b => b.TaskKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var cards = cycle.Tasks
            .Where(t => t.Stages is not null && (completedSince is null || t.CompletedAt >= completedSince.Value))
            .OrderByDescending(t => t.CompletedAt)
            .Select(t => (Task: t, Attempts: byTask.TryGetValue(t.TaskKey, out var found)
                ? RunTimeCardReport.InEpisode(t, found) : []))
            .ToList();

        int excluded = 0, unclassified = 0;
        var docsOnly = new List<(TaskCycleTime Task, List<RunTimeBreakdown> Attempts, RunTimeBreakdown Review)>();
        foreach (var (task, attempts) in cards)
        {
            var latest = attempts.Where(a => a.Kind == RunTimeAttemptKinds.Review).MaxBy(a => a.StartedAt);
            switch (latest?.DocsOnly)
            {
                case true: docsOnly.Add((task, attempts, latest)); break;
                case false: excluded++; break;
                default: unclassified++; break;
            }
        }

        var rows = docsOnly.Take(limit).Select(c => Row(c.Task, c.Attempts, c.Review)).ToList();
        var claim = Sorted(rows.Where(r => r.ClaimToIntegratedSeconds is not null).Select(r => r.ClaimToIntegratedSeconds!.Value));
        var costs = rows.Select(r => r.CostUsd).OrderBy(c => c).ToList();
        var total = rows.Sum(r => Sinks.Sum(s => s.Seconds(r)));
        var stages = Sinks
            .Select(s =>
            {
                var values = Sorted(rows.Select(s.Seconds));
                var sum = values.Sum();
                return new RunTimeDocsOnlyStage(s.Key, s.Label,
                    values.Count == 0 ? null : Round(CycleTimeStatistics.Median(values)),
                    values.Count == 0 ? null : Round(CycleTimeStatistics.Percentile(values, 0.9)),
                    Round(sum), total <= 0 ? 0 : Math.Round(sum / total, 4));
            })
            .OrderByDescending(s => s.TotalSeconds)
            .ToList();

        return new ProjectRunTimeDocsOnlyResponse(cycle.Project, cycle.Window, cycle.CapturedAt, cycle.Since, until,
            completedSince, limit, cards.Count, docsOnly.Count, excluded, unclassified, TargetSeconds,
            claim.Count == 0 ? null : Round(CycleTimeStatistics.Median(claim)),
            claim.Count == 0 ? null : Round(CycleTimeStatistics.Percentile(claim, 0.9)),
            claim.Count(s => s < TargetSeconds),
            costs.Count == 0 ? null : MedianCost(costs),
            rows.Sum(r => r.CostUsd),
            stages,
            stages.Where(s => s.TotalSeconds > 0).Take(2).Select(s => s.Key).ToList(),
            rows);
    }

    private static RunTimeDocsOnlyRow Row(TaskCycleTime task, IReadOnlyList<RunTimeBreakdown> attempts, RunTimeBreakdown accepted)
    {
        var coding = attempts.Where(a => a.Kind == RunTimeAttemptKinds.Coding).ToList();
        var reviews = attempts.Where(a => a.Kind == RunTimeAttemptKinds.Review).ToList();
        var integration = attempts.Where(a => a.Kind == RunTimeAttemptKinds.Integration).ToList();
        var waits = RunTimeCardReport.Waits(task);
        var aspects = reviews.SelectMany(r => r.Aspects ?? []).ToList();
        var claimedAt = coding.Count > 0 ? coding.Min(a => a.StartedAt) : (DateTime?)null;
        var integratedAt = integration.Count > 0 ? integration.Max(a => a.FinishedAt ?? a.StartedAt) : (DateTime?)null;
        return new RunTimeDocsOnlyRow(
            task.TaskId,
            task.TaskKey,
            task.WatchPath,
            task.Title,
            task.CompletedAt,
            accepted.DeliveryPathCount,
            waits.GetValueOrDefault(RunTimeCardReport.CodingSlot),
            coding.Count,
            Round(coding.Sum(a => a.WallSeconds)),
            Round(coding.Sum(a => a.PreparationSeconds ?? 0)),
            Round(CheckSeconds(coding)),
            waits.GetValueOrDefault(RunTimeCardReport.ReviewSlot),
            reviews.Count,
            reviews.Sum(r => r.CommandCount) + aspects.Count,
            aspects.Count,
            aspects.Select(a => a.Model).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Round(reviews.Sum(a => a.WallSeconds)),
            Round(CheckSeconds(reviews)),
            waits.GetValueOrDefault(RunTimeCardReport.Integration),
            integration.Count,
            Round(integration.Sum(a => a.WallSeconds)),
            waits.GetValueOrDefault(RunTimeCardReport.Human),
            claimedAt is { } from && integratedAt is { } to && to >= from ? Round((to - from).TotalSeconds) : null,
            task.EpisodeCostUsd,
            task.EpisodeTokens,
            task.EpisodeUnpricedCalls);
    }

    private static double CheckSeconds(IEnumerable<RunTimeBreakdown> attempts) => attempts.Sum(a =>
        RunTimeCategories.Checks.Sum(category => a.Categories.GetValueOrDefault(category)));

    private static decimal MedianCost(IReadOnlyList<decimal> sorted)
    {
        var middle = sorted.Count / 2;
        return Math.Round(sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2, 4);
    }

    private static List<double> Sorted(IEnumerable<double> values) => values.OrderBy(v => v).ToList();
    private static double Round(double value) => Math.Round(value, 1);
}
