namespace AgentStudio.Diagnostics;

/// <summary>
/// One reading of the API's memory against its limit. <see cref="UsedBytes"/>
/// is the larger of the process working set and the GC's committed bytes, so a
/// heap that is committed but not yet touched counts as well. The container
/// figure is context only: it also holds child processes (Git, build gates)
/// and file cache the kernel can drop. The last three fields are the GC's
/// running totals since process start (AGT-4797); the monitor turns the
/// difference between two readings into allocation rate, gen2 frequency and
/// the share of time spent paused for collection.
/// </summary>
public sealed record ApiMemorySample(
    long UsedBytes,
    long LimitBytes,
    string LimitSource,
    long GcHeapBytes,
    long GcCommittedBytes,
    long? ContainerUsedBytes,
    long TotalAllocatedBytes = 0,
    int Gen2Collections = 0,
    TimeSpan GcPauseTotal = default);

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
/// Allocation churn over the churn window (AGT-4797): bytes allocated per
/// second, gen2 collections per minute and the share of wall time the GC paused
/// the process, each averaged over <see cref="WindowSeconds"/>.
/// </summary>
public sealed record ApiMemoryChurn(
    double AllocationBytesPerSecond,
    double Gen2PerMinute,
    double GcPausePercent,
    double WindowSeconds);

/// <summary>
/// A sustained churn warning: the churn that raised it and which limits it
/// passed (<c>allocation</c>, <c>gen2</c>).
/// </summary>
public sealed record ApiMemoryChurnCrossing(
    DateTimeOffset DetectedAtUtc,
    double AllocationBytesPerSecond,
    double Gen2PerMinute,
    double GcPausePercent,
    double WindowSeconds,
    IReadOnlyList<string> Reasons,
    long GcHeapBytes,
    long GcCommittedBytes);

/// <summary>
/// Wire shape of <c>GET /api/diagnostics/api-memory</c>. <see cref="Caches"/>
/// lists the byte-budgeted caches (AGT-4798); <see cref="BoundedCaches"/>
/// lists the bounded caches of the singletons created so far (AGT-4799);
/// <see cref="FileWatches"/> the directories the file watchers cover (AGT-4800);
/// <see cref="CacheFindings"/> the open findings of caches without effect (AGT-5414).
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
    string ChurnStatus,
    double? AllocationBytesPerSecond,
    double? Gen2PerMinute,
    double? GcPausePercent,
    double ChurnWindowSeconds,
    int ChurnWindowMinutes,
    long AllocationWarningBytesPerSecond,
    int Gen2WarningIntervalSeconds,
    ApiMemoryChurnCrossing? LastChurnCrossing,
    ApiMemoryCaches Caches,
    IReadOnlyList<BoundedCacheReading> BoundedCaches,
    ApiFileWatchSummary FileWatches,
    IReadOnlyList<ApiCacheFinding> CacheFindings);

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
/// Thresholds of the memory monitor. The footprint shares are code-owned
/// (AGT-4744): on 6 December 2026 the API's first sign of trouble was an
/// <c>OutOfMemoryException</c>; the warning at 70 % of the limit leaves room to
/// act before .NET's heap limit (75 % of the container limit) is reached.
/// <para>
/// The churn limits are configurable (AGT-4797, <see cref="FromConfiguration"/>).
/// On 7 December 2026 the API held 11.3 GiB with only 2.24 GB of live objects:
/// it allocated 1.1 to 1.75 GiB per second and ran a gen2 collection about
/// every 5 seconds. 500 MiB/s is a third of the incident rate; a gen2
/// collection more often than every 30 seconds is six times rarer than the
/// incident and means the GC keeps scanning the whole heap. The
/// production-shaped load test still passes both after the overlap and archive
/// fixes, because the other allocation sites of that day are open
/// (docs/operations/api-memory.md). Both are averaged over five minutes, because one
/// 15-second reading sees zero or one gen2 collection and a single burst (a
/// board rebuild, a gcdump) must not warn. A raised churn warning is armed
/// again once both averages fell below <see cref="ChurnRearmFraction"/> of
/// their limits.
/// </para>
/// </summary>
public sealed record ApiMemoryThresholds(
    TimeSpan Interval,
    double WarningPercent,
    double CriticalPercent,
    double RearmPercent,
    TimeSpan StartupWindow,
    long AllocationWarningBytesPerSecond,
    TimeSpan Gen2WarningInterval,
    TimeSpan ChurnWindow,
    double ChurnRearmFraction)
{
    public const string Section = "ApiMemory";
    public const string AllocationWarningKey = Section + ":AllocationWarningMiBPerSecond";
    public const string Gen2WarningIntervalKey = Section + ":Gen2WarningIntervalSeconds";
    public const string ChurnWindowKey = Section + ":ChurnWindowMinutes";

    public static ApiMemoryThresholds Default { get; } = new(
        Interval: TimeSpan.FromSeconds(15),
        WarningPercent: 70,
        CriticalPercent: 85,
        RearmPercent: 65,
        StartupWindow: TimeSpan.FromMinutes(10),
        AllocationWarningBytesPerSecond: 500L * 1024 * 1024,
        Gen2WarningInterval: TimeSpan.FromSeconds(30),
        ChurnWindow: TimeSpan.FromMinutes(5),
        ChurnRearmFraction: 0.8);

    /// <summary>The gen2 limit as collections per minute; 0 when the gen2 warning is off.</summary>
    public double Gen2WarningPerMinute
        => Gen2WarningInterval <= TimeSpan.Zero ? 0 : 60 / Gen2WarningInterval.TotalSeconds;

    /// <summary>
    /// The defaults with the churn limits from <c>ApiMemory:*</c>: an
    /// allocation limit in MiB per second, the shortest healthy spacing of gen2
    /// collections in seconds, and the averaging window in minutes. A limit of
    /// 0 turns that warning off. A value that is not a whole number of zero or
    /// more (window: one or more) stops the start, like other misread limits.
    /// </summary>
    public static ApiMemoryThresholds FromConfiguration(IConfiguration configuration)
    {
        var defaults = Default;
        var allocationMiB = Read(configuration, AllocationWarningKey,
            defaults.AllocationWarningBytesPerSecond / (1024 * 1024), minimum: 0);
        var gen2Seconds = Read(configuration, Gen2WarningIntervalKey,
            (long)defaults.Gen2WarningInterval.TotalSeconds, minimum: 0);
        var windowMinutes = Read(configuration, ChurnWindowKey,
            (long)defaults.ChurnWindow.TotalMinutes, minimum: 1);
        return defaults with
        {
            AllocationWarningBytesPerSecond = allocationMiB * 1024 * 1024,
            Gen2WarningInterval = TimeSpan.FromSeconds(gen2Seconds),
            ChurnWindow = TimeSpan.FromMinutes(windowMinutes),
        };
    }

    private static long Read(IConfiguration configuration, string key, long fallback, long minimum)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!long.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var value) || value < minimum || value > 1_000_000)
            throw new InvalidDataException($"{key} must be a whole number from {minimum} to 1000000.");
        return value;
    }
}

/// <summary>Pure decisions of the memory monitor.</summary>
public static class ApiMemoryPolicy
{
    public const string Ok = "ok";
    public const string Warning = "warning";
    public const string Critical = "critical";

    /// <summary>Fewer requests than this in the last hour say nothing about a cache (AGT-5414).</summary>
    public const long CacheMinimumRequestsPerHour = 1_000;

    /// <summary>A cache whose hit rate is below this can be without effect.</summary>
    public const double CacheMinimumHitRatePercent = 20;

    /// <summary>Evictions per hour, as a multiple of the current entries, above which the values turn over too fast.</summary>
    public const long CacheMaximumEvictionsPerEntry = 1;

    /// <summary>An open finding ends when the hit rate over a full hour is above this.</summary>
    public const double CacheRecoveredHitRatePercent = 40;

    /// <summary>Checks in a row that must find a cache without effect before it becomes a finding.</summary>
    public const int CacheChecksBeforeFinding = 2;

    /// <summary>Time between two checks of the cache counters.</summary>
    public static readonly TimeSpan CacheCheckInterval = TimeSpan.FromMinutes(5);

    /// <summary>The time the cache activity covers.</summary>
    public static readonly TimeSpan CacheWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// Whether a cache dropped its values faster than it used them: enough
    /// requests to judge, few hits, and more evictions than it holds entries.
    /// A cache that is still filling evicts nothing and is never without effect.
    /// </summary>
    public static bool CacheIsWithoutEffect(ApiCacheActivity activity, long entries)
        => activity.Requests >= CacheMinimumRequestsPerHour
            && activity.HitRatePercent < CacheMinimumHitRatePercent
            && activity.EvictionsPerHour > entries * CacheMaximumEvictionsPerEntry;

    /// <summary>
    /// Whether the activity ends a finding: a full window with a high enough
    /// hit rate. A shorter time or an hour without a request does not.
    /// </summary>
    public static bool CacheHasEffectAgain(ApiCacheActivity activity, bool coversFullWindow)
        => coversFullWindow && activity.HitRatePercent > CacheRecoveredHitRatePercent;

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

    /// <summary>
    /// Churn between the oldest and the newest reading of the window, or null
    /// while the two are the same reading or the clock did not move.
    /// </summary>
    public static ApiMemoryChurn? Churn(DateTimeOffset fromAt, ApiMemorySample from, DateTimeOffset toAt, ApiMemorySample to)
    {
        var span = toAt - fromAt;
        if (span <= TimeSpan.Zero) return null;
        return new ApiMemoryChurn(
            Math.Round(Math.Max(0, to.TotalAllocatedBytes - from.TotalAllocatedBytes) / span.TotalSeconds),
            Math.Round(Math.Max(0, to.Gen2Collections - from.Gen2Collections) / span.TotalMinutes, 2),
            Math.Round(Math.Max(0, (to.GcPauseTotal - from.GcPauseTotal).TotalMilliseconds) * 100 / span.TotalMilliseconds, 1),
            Math.Round(span.TotalSeconds, 1));
    }

    /// <summary>
    /// The limits a churn reading passes: <c>allocation</c> when more bytes per
    /// second were allocated than the limit, <c>gen2</c> when gen2 collections
    /// ran more often than the limit spacing. Empty until the readings cover
    /// the whole churn window, so a short burst after start cannot warn.
    /// </summary>
    public static IReadOnlyList<string> ChurnReasons(ApiMemoryChurn? churn, ApiMemoryThresholds thresholds)
    {
        if (churn is null || churn.WindowSeconds < thresholds.ChurnWindow.TotalSeconds) return [];
        var reasons = new List<string>(2);
        if (thresholds.AllocationWarningBytesPerSecond > 0
            && churn.AllocationBytesPerSecond > thresholds.AllocationWarningBytesPerSecond)
            reasons.Add("allocation");
        if (thresholds.Gen2WarningPerMinute > 0 && churn.Gen2PerMinute > thresholds.Gen2WarningPerMinute)
            reasons.Add("gen2");
        return reasons;
    }

    /// <summary>
    /// Whether a raised churn warning stays raised: until both averages over a
    /// full window fell below <see cref="ApiMemoryThresholds.ChurnRearmFraction"/>
    /// of their limits, so churn that hovers at a limit is one warning.
    /// </summary>
    public static bool ChurnStillRaised(ApiMemoryChurn? churn, ApiMemoryThresholds thresholds)
    {
        if (churn is null || churn.WindowSeconds < thresholds.ChurnWindow.TotalSeconds) return true;
        var fraction = thresholds.ChurnRearmFraction;
        return (thresholds.AllocationWarningBytesPerSecond > 0
                && churn.AllocationBytesPerSecond >= thresholds.AllocationWarningBytesPerSecond * fraction)
            || (thresholds.Gen2WarningPerMinute > 0
                && churn.Gen2PerMinute >= thresholds.Gen2WarningPerMinute * fraction);
    }

    public static string Name(ApiMemoryLevel level) => level switch
    {
        ApiMemoryLevel.Critical => Critical,
        ApiMemoryLevel.Warning => Warning,
        _ => Ok,
    };
}
