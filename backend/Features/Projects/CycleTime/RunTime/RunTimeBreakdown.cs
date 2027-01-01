namespace AgentStudio.Projects;

/// <summary>Kinds of attempts the run-time report covers.</summary>
public static class RunTimeAttemptKinds
{
    public const string Coding = "coding";
    public const string Review = "review";
    /// <summary>The integration check: the <c>post-merge-into-develop</c> pipeline step.</summary>
    public const string Integration = "integration";
}

/// <summary>
/// One check (a build, test, lint, guard or end-to-end command) inside an
/// attempt. <see cref="Load1"/> and <see cref="CpuCores"/> are the run host's
/// load average and thread count while the check ran, from the host telemetry
/// history; null when the history no longer covers the check.
/// </summary>
public sealed record RunTimeCheck(
    string Name,
    string Category,
    DateTime StartedAt,
    double Seconds,
    int? ExitCode,
    bool TimedOut,
    bool Finished)
{
    public double? Load1 { get; init; }
    public int? CpuCores { get; init; }
    /// <summary>A finished check with a non-zero exit that is not a timeout; an unfinished check is neither.</summary>
    public bool Failed => Finished && !TimedOut && ExitCode is not 0;
}

/// <summary>Wall time of one review aspect (agent command).</summary>
public sealed record RunTimeAspect(string Aspect, string? Model, double Seconds);

/// <summary>
/// The stored run-time breakdown of one attempt, computed once when the
/// attempt completes (or by the backfill) and never recomputed by a report
/// request. <see cref="Categories"/> is the exclusive attribution of
/// <see cref="WallSeconds"/>: its values sum to the wall time.
/// </summary>
public sealed record RunTimeBreakdown
{
    public required string Kind { get; init; }
    public required string AttemptId { get; init; }
    public required string TaskKey { get; init; }
    /// <summary>Watch path of the project; the report filters on it.</summary>
    public required string WatchPath { get; init; }
    public DateTime StartedAt { get; init; }
    public DateTime? FinishedAt { get; init; }
    /// <summary>False when the attempt never reached its end marker (killed runner, lost lease, still open at backfill).</summary>
    public bool Finished { get; init; }
    public string? RunnerId { get; init; }
    public string? Host { get; init; }
    public string? Cli { get; init; }
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    /// <summary>Coding: the runner's typed outcome; review: the report outcome; integration: the step status.</summary>
    public string? Outcome { get; init; }
    public double WallSeconds { get; init; }
    public IReadOnlyDictionary<string, double> Categories { get; init; } = new Dictionary<string, double>();
    /// <summary>False for old records whose log carries no command events; their wall time is not split.</summary>
    public bool HasCommandEvents { get; init; }
    public int CommandCount { get; init; }
    /// <summary>Union of all command intervals (tool commands for a review).</summary>
    public double CommandUnionSeconds { get; init; }
    /// <summary>Sum of all command durations (tool commands for a review); exceeds the union when commands overlap.</summary>
    public double CommandSumSeconds { get; init; }
    /// <summary>Review only: union of the agent aspect intervals.</summary>
    public double? AspectUnionSeconds { get; init; }
    /// <summary>Review only: summed duration per category, the parallel view next to the exclusive <see cref="Categories"/>.</summary>
    public IReadOnlyDictionary<string, double>? CategorySums { get; init; }
    public IReadOnlyList<RunTimeAspect>? Aspects { get; init; }
    /// <summary>Review only: changed paths of the reviewed delivery, from its settlement's change size.</summary>
    public int? DeliveryPathCount { get; init; }
    /// <summary>
    /// Review only (AGT-4771): true when every changed path of the reviewed
    /// delivery is documentation by <see cref="AgentStudio.Integration.DocsOnlyDeliveryPolicy"/>,
    /// false when one is not, null when the delivery's paths were not known.
    /// </summary>
    public bool? DocsOnly { get; init; }
    /// <summary>Coding only: <c>project-prepare</c> duration before the CLI started.</summary>
    public double? PreparationSeconds { get; init; }
    /// <summary>Measured CPU for the coding or review worker, including its children.</summary>
    public double? CpuSeconds { get; init; }
    public long? MemoryPeakBytes { get; init; }
    public string? MeasurementMethod { get; init; }
    public int? CpuQuotaPercent { get; init; }
    public IReadOnlyList<RunTimeCheck> Checks { get; init; } = [];
    public int ClassifierVersion { get; init; } = RunTimeClassifier.Version;
    public DateTime ComputedAt { get; init; }
}
