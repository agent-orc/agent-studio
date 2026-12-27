using System.Globalization;

namespace AgentStudio.Diagnostics;

/// <summary>
/// What one bounded cache did in the last hour (AGT-5414).
/// <see cref="HitRatePercent"/> is null without a request.
/// <see cref="WindowMinutes"/> is below 60 until the monitor watched the cache
/// for an hour; the counts then cover that shorter time and are not
/// extrapolated.
/// </summary>
public sealed record ApiCacheActivity(
    long Requests,
    double? HitRatePercent,
    long EvictionsPerHour,
    int WindowMinutes);

/// <summary>
/// A cache without effect: it dropped its values faster than it used them.
/// The numbers are those of the check that raised the finding.
/// </summary>
public sealed record ApiCacheFinding(
    DateTimeOffset DetectedAtUtc,
    string Owner,
    string Cache,
    long? LimitBytes,
    long? LimitEntries,
    long Entries,
    long Requests,
    double HitRatePercent,
    long EvictionsPerHour,
    int WindowMinutes,
    string OnMiss)
{
    /// <summary>The budget in words: MiB (bytes below one MiB), entries, or both.</summary>
    public string Budget()
    {
        var parts = new List<string>(2);
        if (LimitBytes is { } bytes)
            parts.Add(bytes >= 1048576
                ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576.0:0.#} MiB")
                : string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes"));
        if (LimitEntries is { } entries)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{entries} entries"));
        return parts.Count == 0 ? "no limit" : string.Join(" and ", parts);
    }

    /// <summary>One sentence for the operator feed and the Watcher.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"Cache {Owner}.{Cache} has no effect: {HitRatePercent:0.#} % hits over {Requests} requests and "
        + $"{EvictionsPerHour} evictions in {WindowMinutes} minutes, with {Entries} entries in a budget of {Budget()}.");
}

/// <summary>The findings one check raised and ended.</summary>
internal sealed record ApiCacheCheck(
    IReadOnlyList<ApiCacheFinding> Raised,
    IReadOnlyList<ApiCacheFinding> Ended);

/// <summary>
/// Turns the counters of the bounded caches into the activity of the last hour
/// and into findings (AGT-5414). A check runs every
/// <see cref="ApiMemoryPolicy.CacheCheckInterval"/> and keeps one step per
/// cache, so an hour is twelve steps. Not thread-safe: the monitor calls it
/// under its own lock.
/// </summary>
internal sealed class ApiCacheEffectTracker(DateTimeOffset startedAt)
{
    // The monitor's timer runs a little late and by a varying amount. Half a
    // step of tolerance keeps an hour at exactly twelve steps.
    private static readonly TimeSpan Tolerance = ApiMemoryPolicy.CacheCheckInterval / 2;

    private readonly Dictionary<(string Owner, string Cache), Tracked> _caches = [];
    private DateTimeOffset? _lastCheckAt;

    public bool IsDue(DateTimeOffset now)
        => _lastCheckAt is not { } last || now - last >= ApiMemoryPolicy.CacheCheckInterval;

    public IReadOnlyList<ApiCacheFinding> Findings()
        => _caches.Values.Select(tracked => tracked.Finding).OfType<ApiCacheFinding>()
            .OrderBy(finding => finding.DetectedAtUtc)
            .ThenBy(finding => finding.Owner, StringComparer.Ordinal)
            .ThenBy(finding => finding.Cache, StringComparer.Ordinal).ToList();

    public ApiCacheActivity? Activity(BoundedCacheReading reading)
        => reading.Hits is null ? null : _caches.GetValueOrDefault((reading.Owner, reading.Cache))?.Activity;

    public ApiCacheCheck Check(IReadOnlyList<BoundedCacheReading> readings, DateTimeOffset now)
    {
        var raised = new List<ApiCacheFinding>();
        var ended = new List<ApiCacheFinding>();
        var seen = new HashSet<(string, string)>();
        foreach (var group in readings
            .Where(reading => reading is { Hits: not null, Misses: not null, Evictions: not null })
            .GroupBy(reading => (reading.Owner, reading.Cache)))
        {
            seen.Add(group.Key);
            if (!_caches.TryGetValue(group.Key, out var tracked))
                // A cache is created with its counters at zero, so everything it
                // counted before its first check happened since the last check.
                _caches[group.Key] = tracked = new Tracked(_lastCheckAt ?? startedAt);
            tracked.Add(new Counters(group.Sum(r => r.Hits!.Value), group.Sum(r => r.Misses!.Value),
                group.Sum(r => r.Evictions!.Value)), now);
            var reading = group.First() with { Entries = group.Sum(r => r.Entries) };
            tracked.Judge(reading, now, raised, ended);
        }

        foreach (var (key, tracked) in _caches.Where(item => !seen.Contains(item.Key)).ToList())
        {
            tracked.Streak = 0;
            // One failed or empty reading proves nothing; a cache that stayed
            // away for the whole window is gone, and its finding with it.
            if (now - tracked.LastSeenAt < ApiMemoryPolicy.CacheWindow - Tolerance) continue;
            if (tracked.Finding is { } finding) ended.Add(finding);
            _caches.Remove(key);
        }
        _lastCheckAt = now;
        return new ApiCacheCheck(raised, ended);
    }

    private readonly record struct Counters(long Hits, long Misses, long Evictions)
    {
        /// <summary>Growth since <paramref name="previous"/>; a counter that fell means a new cache that began at zero.</summary>
        public Counters Since(Counters previous)
            => Hits < previous.Hits || Misses < previous.Misses || Evictions < previous.Evictions
                ? this
                : new Counters(Hits - previous.Hits, Misses - previous.Misses, Evictions - previous.Evictions);
    }

    private sealed class Tracked(DateTimeOffset firstFrom)
    {
        private readonly Queue<(DateTimeOffset From, DateTimeOffset At, Counters Delta)> _steps = new();
        private Counters _last;

        public DateTimeOffset LastSeenAt { get; private set; } = firstFrom;
        public ApiCacheActivity? Activity { get; private set; }
        public ApiCacheFinding? Finding { get; private set; }
        public int Streak { get; set; }

        public void Add(Counters counters, DateTimeOffset now)
        {
            _steps.Enqueue((LastSeenAt, now, counters.Since(_last)));
            _last = counters;
            LastSeenAt = now;
            while (_steps.Peek().At <= now - ApiMemoryPolicy.CacheWindow + Tolerance) _steps.Dequeue();
            var hits = _steps.Sum(step => step.Delta.Hits);
            var requests = hits + _steps.Sum(step => step.Delta.Misses);
            Activity = new ApiCacheActivity(requests,
                requests == 0 ? null : ApiMemoryPolicy.Percent(hits, requests),
                _steps.Sum(step => step.Delta.Evictions),
                (int)Math.Round((now - _steps.Peek().From).TotalMinutes));
        }

        public void Judge(BoundedCacheReading reading, DateTimeOffset now,
            List<ApiCacheFinding> raised, List<ApiCacheFinding> ended)
        {
            var activity = Activity!;
            if (Finding is { } open)
            {
                var fullWindow = now - _steps.Peek().From >= ApiMemoryPolicy.CacheWindow - Tolerance;
                if (!ApiMemoryPolicy.CacheHasEffectAgain(activity, fullWindow)) return;
                ended.Add(open);
                Finding = null;
                Streak = 0;
                return;
            }
            Streak = ApiMemoryPolicy.CacheIsWithoutEffect(activity, reading.Entries) ? Streak + 1 : 0;
            if (Streak < ApiMemoryPolicy.CacheChecksBeforeFinding) return;
            Finding = new ApiCacheFinding(now, reading.Owner, reading.Cache, reading.LimitBytes, reading.LimitEntries,
                reading.Entries, activity.Requests, activity.HitRatePercent!.Value, activity.EvictionsPerHour,
                activity.WindowMinutes, reading.OnMiss);
            raised.Add(Finding);
        }
    }
}
