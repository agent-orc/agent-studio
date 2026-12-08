namespace AgentStudio.Diagnostics;

/// <summary>
/// One reading of the API's memory against its limit. <see cref="UsedBytes"/>
/// is the larger of the process working set and the GC's committed bytes, so a
/// heap that is committed but not yet touched counts as well. The container
/// figure is context only: it also holds child processes (Git, build gates)
/// and file cache the kernel can drop.
/// </summary>
public sealed record ApiMemorySample(
    long UsedBytes,
    long LimitBytes,
    string LimitSource,
    long GcHeapBytes,
    long GcCommittedBytes,
    long? ContainerUsedBytes);

/// <summary>One owner of long-lived memory, from <see cref="MemoryFootprintCensus"/>.</summary>
public sealed record ApiMemoryConsumer(string Owner, string Field, long Items, long EstimatedBytes);

/// <summary>A threshold crossing: what the API used, and its largest owners at that moment.</summary>
public sealed record ApiMemoryCrossing(
    DateTimeOffset DetectedAtUtc,
    string Level,
    long UsedBytes,
    long LimitBytes,
    double Percent,
    long GcHeapBytes,
    IReadOnlyList<ApiMemoryConsumer> TopConsumers);

/// <summary>
/// Wire shape of <c>GET /api/diagnostics/api-memory</c>. <see cref="Caches"/>
/// lists the byte-budgeted caches (AGT-4798); <see cref="BoundedCaches"/>
/// lists the bounded caches of the singletons created so far (AGT-4799);
/// <see cref="FileWatches"/> the directories the file watchers cover (AGT-4800).
/// </summary>
public sealed record ApiMemorySnapshot(
    string Status,
    DateTimeOffset CheckedAtUtc,
    DateTimeOffset StartedAtUtc,
    int IntervalSeconds,
    double WarningPercent,
    double CriticalPercent,
    long UsedBytes,
    long LimitBytes,
    string LimitSource,
    double Percent,
    long GcHeapBytes,
    long GcCommittedBytes,
    long? ContainerUsedBytes,
    long PeakBytes,
    DateTimeOffset? PeakAtUtc,
    long StartupPeakBytes,
    int StartupWindowMinutes,
    ApiMemoryCrossing? LastCrossing,
    ApiMemoryCaches Caches,
    IReadOnlyList<BoundedCacheReading> BoundedCaches,
    ApiFileWatchSummary FileWatches);

/// <summary>
/// Directories the API's file watchers cover (AGT-4800). On Linux each one is
/// a kernel inotify watch and a source of events the API has to process.
/// </summary>
public sealed record ApiFileWatchSummary(
    int Watchers,
    int WatchedDirectories,
    int ExcludedSubtrees,
    IReadOnlyList<FileWatchOwnerCount> Owners)
{
    public static ApiFileWatchSummary From(IReadOnlyList<FileWatchOwnerCount> owners)
        => new(owners.Sum(owner => owner.Watchers), owners.Sum(owner => owner.WatchedDirectories),
            owners.Sum(owner => owner.ExcludedSubtrees), owners);
}

/// <summary>
/// The byte-budgeted caches (AGT-4798): each cache's entries, estimated bytes,
/// budget and estimate method, and the sums over all of them. An empty list
/// means no budgeted cache has been created yet in this process.
/// </summary>
public sealed record ApiMemoryCaches(
    long EstimatedBytes,
    long BudgetBytes,
    IReadOnlyList<ApiCacheReading> Items)
{
    public static ApiMemoryCaches Empty { get; } = new(0, 0, []);

    public static ApiMemoryCaches Of(IReadOnlyList<ApiCacheReading> items)
        => new(items.Sum(item => item.EstimatedBytes), items.Sum(item => item.BudgetBytes), items);
}

public enum ApiMemoryLevel
{
    Ok,
    Warning,
    Critical,
}

/// <summary>
/// Code-owned thresholds of the memory monitor (AGT-4744). On 6 December 2026
/// the API's first sign of trouble was an <c>OutOfMemoryException</c>; the
/// warning at 70 % of the limit leaves room to act before .NET's heap limit
/// (75 % of the container limit) is reached.
/// </summary>
public sealed record ApiMemoryThresholds(
    TimeSpan Interval,
    double WarningPercent,
    double CriticalPercent,
    double RearmPercent,
    TimeSpan StartupWindow)
{
    public static ApiMemoryThresholds Default { get; } = new(
        Interval: TimeSpan.FromSeconds(15),
        WarningPercent: 70,
        CriticalPercent: 85,
        RearmPercent: 65,
        StartupWindow: TimeSpan.FromMinutes(10));
}

/// <summary>Pure decisions of the memory monitor.</summary>
public static class ApiMemoryPolicy
{
    public const string Ok = "ok";
    public const string Warning = "warning";
    public const string Critical = "critical";

    public static double Percent(long used, long limit)
        => limit <= 0 ? 0 : Math.Round(used * 100.0 / limit, 1);

    public static ApiMemoryLevel Classify(double percent, ApiMemoryThresholds thresholds)
        => percent >= thresholds.CriticalPercent ? ApiMemoryLevel.Critical
            : percent >= thresholds.WarningPercent ? ApiMemoryLevel.Warning
            : ApiMemoryLevel.Ok;

    /// <summary>
    /// The level to raise now, or null. A level is raised once when usage
    /// first reaches it; it is raised again only after usage fell below the
    /// re-arm mark, so a reading that hovers at the threshold is one event.
    /// </summary>
    public static ApiMemoryLevel? Raise(ApiMemoryLevel current, ApiMemoryLevel raised)
        => current > raised ? current : null;

    /// <summary>The highest level still raised after this reading.</summary>
    public static ApiMemoryLevel Rearm(double percent, ApiMemoryLevel raised, ApiMemoryThresholds thresholds)
        => percent < thresholds.RearmPercent ? ApiMemoryLevel.Ok
            : raised == ApiMemoryLevel.Critical && percent < thresholds.WarningPercent ? ApiMemoryLevel.Warning
            : raised;

    public static string Name(ApiMemoryLevel level) => level switch
    {
        ApiMemoryLevel.Critical => Critical,
        ApiMemoryLevel.Warning => Warning,
        _ => Ok,
    };
}
