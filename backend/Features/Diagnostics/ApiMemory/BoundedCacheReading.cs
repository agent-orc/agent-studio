namespace AgentStudio.Diagnostics;

/// <summary>
/// One bounded in-memory cache as the memory monitor reports it (AGT-4799):
/// its entries and estimated retained bytes against its limit. A null limit
/// means the cache is not bounded on that axis. <see cref="OnMiss"/> names
/// where an entry the cache dropped is read again. <see cref="Hits"/>,
/// <see cref="Misses"/> and <see cref="Evictions"/> count since the cache was
/// created (AGT-5414); a cache without counters leaves all three null.
/// </summary>
public sealed record BoundedCacheReading(
    string Owner,
    string Cache,
    long Entries,
    long EstimatedBytes,
    long? LimitBytes,
    long? LimitEntries,
    string OnMiss,
    long? Hits = null,
    long? Misses = null,
    long? Evictions = null)
{
    /// <summary>
    /// What the cache did in the last hour. The memory monitor fills it when it
    /// serves the reading; null for a cache without counters and before the
    /// monitor's first check of the cache.
    /// </summary>
    public ApiCacheActivity? LastHour { get; init; }

    /// <summary>The reading of a byte-budgeted cache, with its counters.</summary>
    internal static BoundedCacheReading Of<T>(string owner, string cache, ByteBudgetLruCache<T> values, string onMiss)
        where T : class
    {
        var usage = values.Usage();
        return new BoundedCacheReading(owner, cache, usage.Entries, usage.UsedBytes, values.BudgetBytes, null, onMiss,
            usage.Hits, usage.Misses, usage.Evictions);
    }
}

/// <summary>
/// A long-lived service that holds bounded caches. The memory footprint
/// census reads every singleton the container already created that
/// implements it; reading never creates a service and never changes a cache.
/// </summary>
public interface IBoundedCacheOwner
{
    IEnumerable<BoundedCacheReading> BoundedCaches();
}
