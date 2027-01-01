namespace AgentStudio.Projects;

public sealed record RunTimeCategoryShare(string Category, string Label, double Seconds, double Share);

/// <summary>Exclusive wall-time composition of one attempt kind; shares sum to 1.</summary>
public sealed record RunTimeComposition(
    string Kind,
    int Attempts,
    /// <summary>Attempts whose wall time is split; attempts without command events stay out of the shares.</summary>
    int AttemptsWithCommands,
    double WallSeconds,
    double? P50WallSeconds,
    double? P90WallSeconds,
    IReadOnlyList<RunTimeCategoryShare> Categories);

public sealed record RunTimeDay(DateTime Day, string Kind, IReadOnlyDictionary<string, double> Seconds);

/// <summary>One row of the check table. <see cref="Host"/> null is the row over all hosts.</summary>
public sealed record RunTimeCheckRow(
    string Source,
    string Name,
    string Category,
    string? Host,
    int Count,
    double? P50Seconds,
    double? P90Seconds,
    double TimeoutShare,
    double FailureShare,
    int Timeouts,
    int Failures,
    double Hours);

/// <summary>Check duration by run-host load, the load average divided by the host's thread count.</summary>
public sealed record RunTimeLoadBucketRow(
    string Category,
    string Bucket,
    string Label,
    int Count,
    double? P50Seconds,
    double? P90Seconds,
    double TimeoutShare,
    double Hours);

/// <summary>
/// Waiting for CPU inside runs: check time measured while the run host's load
/// average was at least <see cref="RunTimeReport.HighLoadPerThread"/> per thread.
/// <see cref="Category"/> <c>all</c> is the row over every check category.
/// </summary>
public sealed record RunTimeLoadPressureRow(
    string Source,
    string Category,
    double CheckHours,
    /// <summary>Check hours with a recorded host load; the share is over these.</summary>
    double MeasuredHours,
    double HighLoadHours,
    double HighLoadShare);

public sealed record RunTimeCpu(int Runs, double? P50Seconds, double? P90Seconds, double? MeanSeconds, int? P50QuotaPercent);

public sealed record RunTimeWorkerResources(string Kind, string Host, int TotalRuns, RunTimeCpu Cpu,
    int MemoryRuns, long? P50MemoryPeakBytes, long? P90MemoryPeakBytes, double? MeanMemoryPeakBytes);

public sealed record RunTimeReviewSummary(
    int Reviews,
    double? P50WallSeconds,
    double? P90WallSeconds,
    double? MeanAspectUnionSeconds,
    double? P50AspectUnionSeconds,
    /// <summary>Mean summed command time per review and category (parallel commands counted each).</summary>
    IReadOnlyList<RunTimeCategoryShare> MeanCategorySums,
    IReadOnlyList<CycleTimeOutcomeCount> Outcomes);

public sealed record RunTimeIntegrationSummary(int Count, double? P50Seconds, double? P90Seconds, int Failed);

/// <summary>Wall time and model share of one host, CLI, or model.</summary>
public sealed record RunTimeGroupRow(string Kind, string Dimension, string Value, int Attempts, double WallSeconds,
    IReadOnlyList<RunTimeCategoryShare> Categories);

public sealed record RunTimeCoverage(int CodingAttempts, int CodingWithoutCommandEvents, int CodingUnfinished,
    int Reviews, int IntegrationChecks, DateTime? OldestComputedAt);

/// <summary>Response of <c>GET /api/projects/{project}/cycle-time/run-time</c>: aggregates only.</summary>
public sealed record ProjectRunTimeResponse(
    string Project,
    string Window,
    DateTime CapturedAt,
    DateTime? Since,
    DateTime Until,
    int ClassifierVersion,
    RunTimeCoverage Coverage,
    IReadOnlyList<RunTimeComposition> Composition,
    IReadOnlyList<RunTimeDay> Days,
    IReadOnlyList<RunTimeCheckRow> Checks,
    IReadOnlyList<RunTimeLoadBucketRow> LoadBuckets,
    IReadOnlyList<RunTimeLoadPressureRow> LoadPressure,
    RunTimeCpu Cpu,
    RunTimeReviewSummary Review,
    RunTimeIntegrationSummary Integration,
    IReadOnlyList<RunTimeGroupRow> Groups)
{
    public IReadOnlyList<RunTimeWorkerResources> WorkerResources { get; init; } = [];
}

/// <summary>Response of <c>GET /api/projects/{project}/cycle-time/run-time/tasks/{taskKey}</c>: one card's attempts.</summary>
public sealed record ProjectRunTimeTaskResponse(string Project, string TaskKey, DateTime CapturedAt,
    IReadOnlyList<RunTimeBreakdown> Attempts);

/// <summary>Pure aggregation of stored breakdowns into the run-time report.</summary>
public static class RunTimeReport
{
    /// <summary>Upper bounds of the load buckets as multiples of the host's thread count (12, 24, 48, 96 on a 12-thread host).</summary>
    public static readonly IReadOnlyList<(string Bucket, double UpTo, string Label)> LoadBuckets =
    [
        ("below-1x", 1, "below 1x threads"),
        ("1x-2x", 2, "1x to 2x threads"),
        ("2x-4x", 4, "2x to 4x threads"),
        ("4x-8x", 8, "4x to 8x threads"),
        ("above-8x", double.PositiveInfinity, "above 8x threads"),
    ];

    public const string UnknownLoadBucket = "unknown";

    /// <summary>Load average per thread above which a check counts as waiting for CPU.</summary>
    public const double HighLoadPerThread = 2;

    /// <summary>
    /// A check measured at a load average of <see cref="HighLoadPerThread"/> per thread or more:
    /// exactly the checks of the <c>2x-4x</c>, <c>4x-8x</c> and <c>above-8x</c> load buckets.
    /// </summary>
    public static bool IsHighLoad(RunTimeCheck check)
        => check.Load1 is { } load && check.CpuCores is > 0 && load / check.CpuCores.Value >= HighLoadPerThread;

    public static string LoadBucket(double? load1, int? cores)
    {
        if (load1 is null || cores is null or <= 0) return UnknownLoadBucket;
        var ratio = load1.Value / cores.Value;
        return LoadBuckets.First(b => ratio < b.UpTo).Bucket;
    }

    public static ProjectRunTimeResponse Build(string project, string window, DateTime now, DateTime? since, DateTime until,
        IReadOnlyList<RunTimeBreakdown> rows)
    {
        var coding = rows.Where(r => r.Kind == RunTimeAttemptKinds.Coding).ToList();
        var reviews = rows.Where(r => r.Kind == RunTimeAttemptKinds.Review).ToList();
        var integration = rows.Where(r => r.Kind == RunTimeAttemptKinds.Integration).ToList();

        var coverage = new RunTimeCoverage(coding.Count, coding.Count(r => !r.HasCommandEvents),
            coding.Count(r => !r.Finished), reviews.Count, integration.Count,
            rows.Count == 0 ? null : rows.Min(r => r.ComputedAt));

        var composition = new List<RunTimeComposition> { Compose(RunTimeAttemptKinds.Coding, coding), Compose(RunTimeAttemptKinds.Review, reviews) };

        var days = rows.Where(r => r.Kind != RunTimeAttemptKinds.Integration && r.HasCommandEvents)
            .GroupBy(r => (Day: r.StartedAt.Date, r.Kind))
            .OrderBy(g => g.Key.Day).ThenBy(g => g.Key.Kind, StringComparer.Ordinal)
            .Select(g => new RunTimeDay(DateTime.SpecifyKind(g.Key.Day, DateTimeKind.Utc), g.Key.Kind, SumCategories(g)))
            .ToList();

        var checks = new List<RunTimeCheckRow>();
        var allChecks = rows.Where(r => r.Kind != RunTimeAttemptKinds.Integration)
            .SelectMany(r => r.Checks.Select(c => (Source: r.Kind, r.Host, Check: c)))
            .ToList();
        foreach (var group in allChecks.GroupBy(c => (c.Source, c.Check.Name, c.Check.Category))
                     .OrderBy(g => g.Key.Source, StringComparer.Ordinal)
                     .ThenByDescending(g => g.Sum(c => c.Check.Seconds)))
        {
            checks.Add(CheckRow(group.Key.Source, group.Key.Name, group.Key.Category, null, group.Select(c => c.Check)));
            foreach (var host in group.GroupBy(c => c.Host ?? "unknown", StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(h => h.Count()))
                checks.Add(CheckRow(group.Key.Source, group.Key.Name, group.Key.Category, host.Key, host.Select(c => c.Check)));
        }

        var loadRows = new List<RunTimeLoadBucketRow>();
        foreach (var category in RunTimeCategories.Checks)
        {
            var inCategory = allChecks.Where(c => c.Check.Category == category).Select(c => c.Check).ToList();
            if (inCategory.Count == 0) continue;
            foreach (var (bucket, _, label) in LoadBuckets.Append((UnknownLoadBucket, double.NaN, "load not recorded")))
            {
                var inBucket = inCategory.Where(c => LoadBucket(c.Load1, c.CpuCores) == bucket).ToList();
                if (inBucket.Count == 0) continue;
                var durations = Sorted(inBucket.Select(c => c.Seconds));
                loadRows.Add(new RunTimeLoadBucketRow(category, bucket, label, inBucket.Count,
                    Round(CycleTimeStatistics.Median(durations)), Round(CycleTimeStatistics.Percentile(durations, 0.9)),
                    Share(inBucket.Count(c => c.TimedOut), inBucket.Count), Hours(inBucket.Sum(c => c.Seconds))));
            }
        }

        var pressure = new List<RunTimeLoadPressureRow>();
        foreach (var source in new[] { RunTimeAttemptKinds.Coding, RunTimeAttemptKinds.Review })
        {
            var inSource = allChecks.Where(c => c.Source == source).Select(c => c.Check).ToList();
            if (inSource.Count == 0) continue;
            pressure.Add(Pressure(source, "all", inSource));
            foreach (var category in RunTimeCategories.Checks)
            {
                var inCategory = inSource.Where(c => c.Category == category).ToList();
                if (inCategory.Count > 0) pressure.Add(Pressure(source, category, inCategory));
            }
        }

        var reviewWall = Sorted(reviews.Where(r => r.HasCommandEvents).Select(r => r.WallSeconds));
        var aspectUnion = Sorted(reviews.Where(r => r.AspectUnionSeconds is not null).Select(r => r.AspectUnionSeconds!.Value));
        var withSums = reviews.Where(r => r.CategorySums is not null).ToList();
        var meanSums = RunTimeCategories.All
            .Select(category => (category, seconds: withSums.Count == 0 ? 0 : withSums.Sum(r => r.CategorySums!.GetValueOrDefault(category)) / withSums.Count))
            .Where(p => p.seconds > 0)
            .Select(p => new RunTimeCategoryShare(p.category, RunTimeCategories.Label(p.category), Round(p.seconds), 0))
            .ToList();
        var outcomes = reviews.GroupBy(r => string.IsNullOrWhiteSpace(r.Outcome) ? "unknown" : r.Outcome!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CycleTimeOutcomeCount(g.Key, g.Count()))
            .OrderByDescending(o => o.Count).ThenBy(o => o.Outcome, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var review = new RunTimeReviewSummary(reviews.Count,
            reviewWall.Count == 0 ? null : Round(CycleTimeStatistics.Median(reviewWall)),
            reviewWall.Count == 0 ? null : Round(CycleTimeStatistics.Percentile(reviewWall, 0.9)),
            aspectUnion.Count == 0 ? null : Round(aspectUnion.Average()),
            aspectUnion.Count == 0 ? null : Round(CycleTimeStatistics.Median(aspectUnion)),
            meanSums, outcomes);

        var integrationSorted = Sorted(integration.Select(r => r.WallSeconds));
        var integrationSummary = new RunTimeIntegrationSummary(integration.Count,
            integrationSorted.Count == 0 ? null : Round(CycleTimeStatistics.Median(integrationSorted)),
            integrationSorted.Count == 0 ? null : Round(CycleTimeStatistics.Percentile(integrationSorted, 0.9)),
            integration.Count(r => string.Equals(r.Outcome, "Failed", StringComparison.OrdinalIgnoreCase)));

        var groups = new List<RunTimeGroupRow>();
        foreach (var (kind, attempts) in new[] { (RunTimeAttemptKinds.Coding, coding), (RunTimeAttemptKinds.Review, reviews) })
        {
            var split = attempts.Where(r => r.HasCommandEvents).ToList();
            AddGroups(groups, kind, "host", split, r => r.Host);
            if (kind == RunTimeAttemptKinds.Coding)
            {
                AddGroups(groups, kind, "cli", split, r => r.Cli);
                AddGroups(groups, kind, "model", split, r => r.Model);
            }
        }

        return new ProjectRunTimeResponse(project, window, now, since, until, RunTimeClassifier.Version, coverage,
            composition, days, checks, loadRows, pressure, CpuSummary(coding), review, integrationSummary, groups)
        {
            WorkerResources = coding.Concat(reviews)
                .GroupBy(row => row.Kind)
                .SelectMany(kind => kind.GroupBy(row => string.IsNullOrWhiteSpace(row.Host) ? "unknown" : row.Host,
                        StringComparer.OrdinalIgnoreCase)
                    .OrderBy(host => host.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(host => Resources(kind.Key, host))).ToList(),
        };
    }

    private static RunTimeWorkerResources Resources(string kind, IGrouping<string, RunTimeBreakdown> attempts)
    {
        var peaks = Sorted(attempts.Where(r => r.MemoryPeakBytes is > 0).Select(r => (double)r.MemoryPeakBytes!.Value));
        return new(kind, attempts.Key, attempts.Count(), CpuSummary(attempts), peaks.Count,
            peaks.Count == 0 ? null : (long)CycleTimeStatistics.Median(peaks),
            peaks.Count == 0 ? null : (long)CycleTimeStatistics.Percentile(peaks, 0.9),
            peaks.Count == 0 ? null : peaks.Average());
    }

    private static RunTimeCpu CpuSummary(IEnumerable<RunTimeBreakdown> attempts)
    {
        var cpuRuns = attempts.Where(r => r.CpuSeconds is > 0 and < double.PositiveInfinity).ToList();
        var cpuSorted = Sorted(cpuRuns.Select(r => r.CpuSeconds!.Value));
        var quotas = Sorted(cpuRuns.Where(r => r.CpuQuotaPercent is not null).Select(r => (double)r.CpuQuotaPercent!.Value));
        return new RunTimeCpu(cpuRuns.Count,
            cpuSorted.Count == 0 ? null : CycleTimeStatistics.Median(cpuSorted),
            cpuSorted.Count == 0 ? null : CycleTimeStatistics.Percentile(cpuSorted, 0.9),
            cpuSorted.Count == 0 ? null : cpuSorted.Average(),
            quotas.Count == 0 ? null : (int)CycleTimeStatistics.Median(quotas));
    }

    private static RunTimeComposition Compose(string kind, IReadOnlyList<RunTimeBreakdown> attempts)
    {
        var split = attempts.Where(r => r.HasCommandEvents).ToList();
        var wall = split.Sum(r => r.WallSeconds);
        var sorted = Sorted(attempts.Where(r => r.WallSeconds > 0).Select(r => r.WallSeconds));
        return new RunTimeComposition(kind, attempts.Count, split.Count, Round(wall),
            sorted.Count == 0 ? null : Round(CycleTimeStatistics.Median(sorted)),
            sorted.Count == 0 ? null : Round(CycleTimeStatistics.Percentile(sorted, 0.9)),
            Shares(SumCategories(split)));
    }

    private static void AddGroups(List<RunTimeGroupRow> groups, string kind, string dimension,
        IReadOnlyList<RunTimeBreakdown> attempts, Func<RunTimeBreakdown, string?> key)
    {
        foreach (var group in attempts.GroupBy(r => string.IsNullOrWhiteSpace(key(r)) ? "unknown" : key(r)!, StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(g => g.Sum(r => r.WallSeconds)))
            groups.Add(new RunTimeGroupRow(kind, dimension, group.Key, group.Count(), Round(group.Sum(r => r.WallSeconds)),
                Shares(SumCategories(group))));
    }

    private static RunTimeCheckRow CheckRow(string source, string name, string category, string? host, IEnumerable<RunTimeCheck> checks)
    {
        var list = checks.ToList();
        var durations = Sorted(list.Select(c => c.Seconds));
        var timeouts = list.Count(c => c.TimedOut);
        var failures = list.Count(c => c.Failed);
        return new RunTimeCheckRow(source, name, category, host, list.Count,
            Round(CycleTimeStatistics.Median(durations)), Round(CycleTimeStatistics.Percentile(durations, 0.9)),
            Share(timeouts, list.Count), Share(failures, list.Count), timeouts, failures, Hours(list.Sum(c => c.Seconds)));
    }

    private static RunTimeLoadPressureRow Pressure(string source, string category, IReadOnlyList<RunTimeCheck> checks)
    {
        var measured = checks.Where(c => LoadBucket(c.Load1, c.CpuCores) != UnknownLoadBucket).ToList();
        var measuredSeconds = measured.Sum(c => c.Seconds);
        var high = measured.Where(IsHighLoad).Sum(c => c.Seconds);
        return new RunTimeLoadPressureRow(source, category, Hours(checks.Sum(c => c.Seconds)), Hours(measuredSeconds),
            Hours(high), measuredSeconds <= 0 ? 0 : Math.Round(high / measuredSeconds, 4));
    }

    private static IReadOnlyDictionary<string, double> SumCategories(IEnumerable<RunTimeBreakdown> rows)
    {
        var sums = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var row in rows)
        foreach (var (category, seconds) in row.Categories)
            sums[category] = sums.GetValueOrDefault(category) + seconds;
        return sums.ToDictionary(p => p.Key, p => Round(p.Value), StringComparer.Ordinal);
    }

    private static IReadOnlyList<RunTimeCategoryShare> Shares(IReadOnlyDictionary<string, double> sums)
    {
        var total = sums.Values.Sum();
        return RunTimeCategories.All
            .Where(sums.ContainsKey)
            .Select(c => new RunTimeCategoryShare(c, RunTimeCategories.Label(c), sums[c],
                total <= 0 ? 0 : Math.Round(sums[c] / total, 4)))
            .ToList();
    }

    private static List<double> Sorted(IEnumerable<double> values) => values.OrderBy(v => v).ToList();
    private static double Share(int part, int whole) => whole == 0 ? 0 : Math.Round((double)part / whole, 4);
    private static double Hours(double seconds) => Math.Round(seconds / 3600.0, 2);
    private static double Round(double value) => Math.Round(value, 1);
}
