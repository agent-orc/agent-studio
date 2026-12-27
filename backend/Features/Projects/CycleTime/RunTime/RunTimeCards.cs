namespace AgentStudio.Projects;

/// <summary>Builds per completed card in one stage: coding attempts, reviews, or the integration check.</summary>
public sealed record RunTimeStageBuilds(
    string Stage,
    /// <summary>Completed cards in the window.</summary>
    int Cards,
    /// <summary>Cards with at least one build in this stage; the per-card statistics run over these.</summary>
    int CardsWithBuilds,
    int Builds,
    double? P50PerCard,
    double? P90PerCard,
    int MaxPerCard,
    double? MeanPerCard,
    /// <summary>Wall hours of the builds (the integration check counts with its whole step).</summary>
    double Hours);

/// <summary>
/// One completed card: builds per stage, run time per category, and the waits
/// of the cycle-time report next to it. Run seconds come from the stored
/// breakdowns of the attempts inside the card's latest completion episode.
/// </summary>
public sealed record RunTimeCardRow(
    string TaskId,
    string TaskKey,
    /// <summary>Project watch path, so the row opens the card like every other task link.</summary>
    string WatchPath,
    string Title,
    DateTime CompletedAt,
    int CodingRuns,
    int Reviews,
    int CodingBuilds,
    int ReviewBuilds,
    int IntegrationChecks,
    /// <summary>Keys: <see cref="RunTimeCardReport.RunKeys"/>.</summary>
    IReadOnlyDictionary<string, double> RunSeconds,
    /// <summary>Keys: <see cref="RunTimeCardReport.WaitKeys"/>; the cycle-time report's own segments.</summary>
    IReadOnlyDictionary<string, double> WaitSeconds,
    /// <summary>Check seconds measured at a run-host load above two per thread, and all check seconds with a known load.</summary>
    double HighLoadCheckSeconds,
    double MeasuredCheckSeconds,
    double? MachineCycleSeconds);

/// <summary>Run and wait seconds of the cards completed on one UTC day.</summary>
public sealed record RunTimeCardDay(
    DateTime Day,
    int Cards,
    IReadOnlyDictionary<string, double> RunSeconds,
    IReadOnlyDictionary<string, double> WaitSeconds);

/// <summary>
/// Response of <c>GET /api/projects/{project}/cycle-time/run-time/cards</c>:
/// builds per card by stage and the time of each completed card split into
/// building, testing, model work and waiting. <see cref="Waits"/> and
/// <see cref="Flow"/> are the cycle-time report's own aggregates for the same
/// window, passed through unchanged.
/// </summary>
public sealed record ProjectRunTimeCardsResponse(
    string Project,
    string Window,
    DateTime CapturedAt,
    DateTime? Since,
    DateTime Until,
    int Cards,
    /// <summary>Completed cards with at least one stored attempt breakdown.</summary>
    int CardsWithRunTime,
    IReadOnlyList<RunTimeStageBuilds> Builds,
    /// <summary>Review attempts per completed card (cards with at least one review).</summary>
    CycleTimeStageAggregate ReviewsPerCard,
    IReadOnlyList<FlowDimensionAggregate> Waits,
    IReadOnlyList<CycleTimeStageAggregate> Flow,
    IReadOnlyList<RunTimeCardDay> Days,
    IReadOnlyList<RunTimeCardRow> Rows);

/// <summary>
/// Joins the completed cards of the cycle-time report with the stored run-time
/// breakdowns of their attempts. Pure: the caller supplies both inputs, so the
/// waiting times are the cycle-time report's numbers, never a second computation.
/// </summary>
public static class RunTimeCardReport
{
    public const string Integration = "integration";
    public const string CodingSlot = "codingSlot";
    public const string ReviewSlot = "reviewSlot";
    public const string GateQueue = "gateQueue";
    public const string IntegrationLane = "integrationLane";
    public const string Human = "human";

    /// <summary>Run-time keys of a card: the check categories, model, other (other commands and preparation) and the integration check.</summary>
    public static readonly IReadOnlyList<string> RunKeys =
    [
        RunTimeCategories.Build, RunTimeCategories.Tests, RunTimeCategories.LintGuards, RunTimeCategories.EndToEnd,
        RunTimeCategories.Model, RunTimeCategories.Other, Integration,
    ];

    /// <summary>
    /// Wait keys of a card: coding slot and review slot (the cycle-time resources of
    /// the same name), gate queue (gate host and batch gate queues of the review),
    /// integration lane (the cycle-time lane wait, every reason) and human (the
    /// cycle-time human wait). The same split as the cycle-time page (AGT-5393).
    /// </summary>
    public static readonly IReadOnlyList<string> WaitKeys = [CodingSlot, ReviewSlot, GateQueue, IntegrationLane, Human];

    public static ProjectRunTimeCardsResponse Build(
        ProjectCycleTimeResponse cycle,
        DateTime until,
        IReadOnlyList<RunTimeBreakdown> breakdowns)
    {
        var byTask = breakdowns
            .GroupBy(b => b.TaskKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var cards = cycle.Tasks.Where(t => t.Stages is not null)
            .Select(t => (Task: t, Attempts: byTask.TryGetValue(t.TaskKey, out var found) ? InEpisode(t, found) : []))
            .ToList();
        var rows = cards.Select(c => Row(c.Task, c.Attempts)).ToList();
        var attempts = cards.SelectMany(c => c.Attempts).ToList();

        var withRunTime = rows.Count(r => r.CodingRuns + r.Reviews + r.IntegrationChecks > 0);
        var builds = new List<RunTimeStageBuilds>
        {
            StageBuilds(RunTimeAttemptKinds.Coding, rows, r => r.CodingBuilds, BuildSeconds(attempts, RunTimeAttemptKinds.Coding)),
            StageBuilds(RunTimeAttemptKinds.Review, rows, r => r.ReviewBuilds, BuildSeconds(attempts, RunTimeAttemptKinds.Review)),
            StageBuilds(RunTimeAttemptKinds.Integration, rows, r => r.IntegrationChecks,
                attempts.Where(a => a.Kind == RunTimeAttemptKinds.Integration).Sum(a => a.WallSeconds)),
        };
        var reviewsPerCard = CycleTimeStatistics.Aggregate("reviewsPerCard", "count", "count",
            rows.Where(r => r.Reviews > 0).Select(r => (double)r.Reviews)) with { Label = "Review attempts per card" };

        var days = rows
            .GroupBy(r => r.CompletedAt.Date)
            .OrderBy(g => g.Key)
            .Select(g => new RunTimeCardDay(DateTime.SpecifyKind(g.Key, DateTimeKind.Utc), g.Count(),
                Sum(g.Select(r => r.RunSeconds), RunKeys), Sum(g.Select(r => r.WaitSeconds), WaitKeys)))
            .ToList();

        return new ProjectRunTimeCardsResponse(cycle.Project, cycle.Window, cycle.CapturedAt, cycle.Since, until,
            rows.Count, withRunTime, builds, reviewsPerCard, cycle.Resources, cycle.Flow, days, rows);
    }

    /// <summary>
    /// Attempts that started inside the card's latest completion episode (the
    /// span the cycle-time waits cover); without an episode, from creation to completion.
    /// </summary>
    internal static List<RunTimeBreakdown> InEpisode(TaskCycleTime task, IReadOnlyList<RunTimeBreakdown> attempts)
    {
        var from = task.Flow?.Start ?? task.CreatedAt;
        var to = task.Flow?.End ?? task.CompletedAt;
        return attempts.Where(a => a.StartedAt >= from && a.StartedAt <= to).ToList();
    }

    private static RunTimeCardRow Row(TaskCycleTime task, IReadOnlyList<RunTimeBreakdown> attempts)
    {
        var coding = attempts.Where(a => a.Kind == RunTimeAttemptKinds.Coding).ToList();
        var reviews = attempts.Where(a => a.Kind == RunTimeAttemptKinds.Review).ToList();
        var integration = attempts.Where(a => a.Kind == RunTimeAttemptKinds.Integration).ToList();

        var run = RunKeys.ToDictionary(k => k, _ => 0.0, StringComparer.Ordinal);
        foreach (var attempt in coding.Concat(reviews))
        foreach (var (category, seconds) in attempt.Categories)
        {
            var key = run.ContainsKey(category) && category != Integration ? category : RunTimeCategories.Other;
            run[key] += seconds;
        }
        run[Integration] = integration.Sum(a => a.WallSeconds);

        var checks = coding.Concat(reviews).SelectMany(a => a.Checks).ToList();
        var measured = checks.Where(c => RunTimeReport.LoadBucket(c.Load1, c.CpuCores) != RunTimeReport.UnknownLoadBucket).ToList();
        return new RunTimeCardRow(
            task.TaskId,
            task.TaskKey,
            task.WatchPath,
            task.Title,
            task.CompletedAt,
            coding.Count,
            reviews.Count,
            coding.Sum(a => a.Checks.Count(c => c.Category == RunTimeCategories.Build)),
            reviews.Count(r => r.Checks.Any(c => c.Category == RunTimeCategories.Build)),
            integration.Count,
            run.ToDictionary(p => p.Key, p => Round(p.Value), StringComparer.Ordinal),
            Waits(task),
            Round(measured.Where(RunTimeReport.IsHighLoad).Sum(c => c.Seconds)),
            Round(measured.Sum(c => c.Seconds)),
            task.MachineCycleSeconds is { } machine ? Round(machine) : null);
    }

    /// <summary>The card's wait seconds, read off the cycle-time episode segments.</summary>
    internal static IReadOnlyDictionary<string, double> Waits(TaskCycleTime task)
    {
        var segments = task.Flow?.Segments ?? [];
        double Resource(params string[] resources) => segments
            .Where(s => s.Class == "resourceWait" && s.Resource is not null && resources.Contains(s.Resource))
            .Sum(s => s.Seconds);
        return new Dictionary<string, double>(StringComparer.Ordinal)
        {
            [CodingSlot] = Round(Resource("codingSlot")),
            [ReviewSlot] = Round(Resource("reviewSlot")),
            [GateQueue] = Round(Resource("gateHost", "batchGate")),
            [IntegrationLane] = Round(Resource(IntegrationLaneFlowEvidence.Resource)),
            [Human] = Round(task.HumanWaitSeconds ?? 0),
        };
    }

    private static double BuildSeconds(IEnumerable<RunTimeBreakdown> attempts, string kind) => attempts
        .Where(a => a.Kind == kind)
        .Sum(a => a.Checks.Where(c => c.Category == RunTimeCategories.Build).Sum(c => c.Seconds));

    private static RunTimeStageBuilds StageBuilds(
        string stage, IReadOnlyList<RunTimeCardRow> rows, Func<RunTimeCardRow, int> count, double seconds)
    {
        var perCard = rows.Select(count).Where(c => c > 0).Select(c => (double)c).OrderBy(c => c).ToList();
        return new RunTimeStageBuilds(stage, rows.Count, perCard.Count, (int)perCard.Sum(),
            perCard.Count == 0 ? null : Round(CycleTimeStatistics.Median(perCard)),
            perCard.Count == 0 ? null : Round(CycleTimeStatistics.Percentile(perCard, 0.9)),
            perCard.Count == 0 ? 0 : (int)perCard[^1],
            perCard.Count == 0 ? null : Math.Round(perCard.Average(), 2),
            Math.Round(seconds / 3600.0, 2));
    }

    private static IReadOnlyDictionary<string, double> Sum(IEnumerable<IReadOnlyDictionary<string, double>> values, IReadOnlyList<string> keys)
    {
        var list = values.ToList();
        return keys.ToDictionary(k => k, k => Round(list.Sum(v => v.GetValueOrDefault(k))), StringComparer.Ordinal);
    }

    private static double Round(double value) => Math.Round(value, 1);
}
