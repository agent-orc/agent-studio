using System.Collections.Concurrent;

namespace AgentStudio.Shared;

/// <summary>
/// The call site a cache request belongs to, taken from the compiler's caller
/// info. Both parts are compile-time constants, so the number of distinct
/// values is the number of call sites in the source.
/// </summary>
internal readonly record struct CacheCaller(string File, string Member)
{
    /// <summary><c>Type.Member</c>, with the source file standing for the type.</summary>
    public override string ToString()
    {
        // The compiler writes the build machine's separators.
        var name = File[(File.LastIndexOfAny(['/', '\\']) + 1)..];
        if (name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
        return $"{name}.{Member}";
    }
}

/// <summary>Requests and misses of one caller of a bounded cache since the cache was created.</summary>
internal readonly record struct CacheCallerCount(string Caller, long Requests, long Misses);

/// <summary>
/// Counts the requests and misses of a cache per caller (AGT-5681), so a cache
/// without effect names the code that walks over more data than it holds.
/// Counting costs one dictionary lookup and one increment. Thread-safe.
/// </summary>
internal sealed class CacheCallerCounts
{
    /// <summary>Callers <see cref="Top"/> returns at most.</summary>
    public const int Reported = 10;

    private readonly ConcurrentDictionary<CacheCaller, Counter> _callers = new();

    public void Count(CacheCaller caller, bool hit)
    {
        var counter = _callers.GetOrAdd(caller, static _ => new Counter());
        Interlocked.Increment(ref counter.Requests);
        if (!hit) Interlocked.Increment(ref counter.Misses);
    }

    /// <summary>The callers with the most misses, at most <see cref="Reported"/>.</summary>
    public IReadOnlyList<CacheCallerCount> Top() => _callers
        .Select(pair => new CacheCallerCount(pair.Key.ToString(),
            Interlocked.Read(ref pair.Value.Requests), Interlocked.Read(ref pair.Value.Misses)))
        .OrderByDescending(count => count.Misses)
        .ThenByDescending(count => count.Requests)
        .ThenBy(count => count.Caller, StringComparer.Ordinal)
        .Take(Reported).ToList();

    private sealed class Counter
    {
        public long Requests;
        public long Misses;
    }
}
