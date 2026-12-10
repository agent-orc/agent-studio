namespace AgentStudio.Diagnostics;

/// <summary>
/// One bounded in-memory cache as the memory monitor reports it (AGT-4799):
/// its entries and estimated retained bytes against its limit. A null limit
/// means the cache is not bounded on that axis. <see cref="OnMiss"/> names
/// where an entry the cache dropped is read again.
/// </summary>
public sealed record BoundedCacheReading(
    string Owner,
    string Cache,
    long Entries,
    long EstimatedBytes,
    long? LimitBytes,
    long? LimitEntries,
    string OnMiss);

/// <summary>
/// A long-lived service that holds bounded caches. The memory footprint
/// census reads every singleton the container already created that
/// implements it; reading never creates a service and never changes a cache.
/// </summary>
public interface IBoundedCacheOwner
{
    IEnumerable<BoundedCacheReading> BoundedCaches();
}
