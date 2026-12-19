using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AgentStudio.Diagnostics;

public sealed record ApiLatencyRoute(string Method, string Route, double P50Ms, double P95Ms, double MaxMs, long Count);

/// <summary>Minute rings indexed by the method and template selected by endpoint routing.</summary>
public sealed class ApiLatencyStore
{
    internal const int RetainedMinutes = 24 * 60;
    internal const int RouteLimit = 500;
    internal static readonly RouteDefinition Unmatched = new("", "unmatched");
    internal static readonly RouteDefinition Other = new("", "other");
    private const int BucketCount = 11;

    private readonly TimeProvider _clock;
    private readonly double[] _bounds;
    private readonly Lock _routesGate = new();
    private readonly Dictionary<RouteDefinition, MinuteRing> _routes;

    public ApiLatencyStore(TimeProvider clock, ApiLatencyOptions options)
    {
        _clock = clock;
        _bounds = [1, 20, 50, 100, 250, 500, 1000, options.BoardReadThresholdMs,
            options.CardMoveThresholdMs, 10_000, double.PositiveInfinity];
        Array.Sort(_bounds);
        // Keep both warning routes observable even if other routes fill the inventory first.
        _routes = new()
        {
            [ApiLatencyOptions.BoardRead] = new(),
            [ApiLatencyOptions.CardMove] = new(),
            [Unmatched] = new(),
            [Other] = new(),
        };
    }

    internal void Record(RouteDefinition route, double elapsedMs)
    {
        MinuteRing ring;
        lock (_routesGate)
        {
            if (!_routes.TryGetValue(route, out ring!))
            {
                if (_routes.Count == RouteLimit + 2)
                    ring = _routes[Other];
                else
                    _routes.Add(route, ring = new());
            }
        }

        var bucket = 0;
        while (elapsedMs > _bounds[bucket]) bucket++;
        ring.Record(_clock, bucket, elapsedMs);
    }

    internal (ApiLatencyRoute[] LastHour, ApiLatencyRoute[] Last24Hours) Read(DateTimeOffset now)
    {
        KeyValuePair<RouteDefinition, MinuteRing>[] routes;
        lock (_routesGate) routes = _routes.ToArray();

        var hourly = new List<ApiLatencyRoute>();
        var daily = new List<ApiLatencyRoute>();
        var minute = MinuteOf(now);
        foreach (var (route, ring) in routes)
        {
            var (hour, day) = ring.Read(minute, RetainedMinutes, includeHour: true);
            if (hour.Count > 0) hourly.Add(ToRoute(route, hour));
            if (day.Count > 0) daily.Add(ToRoute(route, day));
        }
        return (Rank(hourly), Rank(daily));
    }

    internal (long Count, double P95Ms, bool AboveThreshold) ReadWarningWindow(
        RouteDefinition route, DateTimeOffset now, int minutes, double thresholdMs)
    {
        MinuteRing ring;
        lock (_routesGate) ring = _routes[route];
        var (_, window) = ring.Read(MinuteOf(now), minutes, includeHour: false);
        var bucket = window.PercentileBucket(95);
        // Each configured threshold is itself an inclusive bucket boundary.
        return (window.Count, PercentileMs(window, bucket), window.Count > 0 && _bounds[bucket] > thresholdMs);
    }

    private ApiLatencyRoute ToRoute(RouteDefinition route, Window window)
        => new(route.Method, route.Template, PercentileMs(window, window.PercentileBucket(50)),
            PercentileMs(window, window.PercentileBucket(95)), window.MaxMs, window.Count);

    private double PercentileMs(Window window, int bucket) => Math.Min(_bounds[bucket], window.MaxMs);

    private static ApiLatencyRoute[] Rank(List<ApiLatencyRoute> rows)
        => rows.OrderByDescending(row => row.P95Ms * row.Count)
            .ThenBy(row => row.Route, StringComparer.Ordinal)
            .ThenBy(row => row.Method, StringComparer.Ordinal)
            .ToArray();

    private static long MinuteOf(DateTimeOffset time) => time.UtcTicks / TimeSpan.TicksPerMinute;

    [InlineArray(BucketCount)]
    private struct MinuteHistogram { private byte _first; }

    [InlineArray(BucketCount)]
    private struct WindowHistogram { private long _first; }

    // 27 bytes per minute. A bucket that exceeds 255 gets a sparse overflow
    // entry for the excess so a busy route still counts every request.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Minute
    {
        public double SumMs;
        public double MaxMs;
        public MinuteHistogram Buckets;
    }

    private struct Window
    {
        public long Count;
        public double MaxMs;
        public WindowHistogram Buckets;

        public readonly int PercentileBucket(int percent)
        {
            var rank = (Count * percent + 99) / 100;
            for (var bucket = 0; bucket < BucketCount; bucket++)
            {
                rank -= Buckets[bucket];
                if (rank <= 0) return bucket;
            }
            return BucketCount - 1;
        }
    }

    private sealed class MinuteRing
    {
        private readonly Lock _gate = new();
        private Minute[]? _minutes;
        private Dictionary<int, long>? _overflow;
        private long _latest;
        private long _first;

        public void Record(TimeProvider clock, int bucket, double elapsedMs)
        {
            lock (_gate)
            {
                var minute = MinuteOf(clock.GetUtcNow());
                if (_minutes is null)
                {
                    _minutes = new Minute[RetainedMinutes];
                    _first = _latest = minute;
                }
                // Clamp a backwards clock correction to the most recent minute.
                minute = Math.Max(minute, _latest);
                if (minute - _latest >= RetainedMinutes)
                {
                    Array.Clear(_minutes);
                    _overflow = null;
                }
                else
                {
                    for (var expired = _latest + 1; expired <= minute; expired++)
                    {
                        var index = (int)(expired % RetainedMinutes);
                        if (_overflow is not null)
                        {
                            for (var i = 0; i < BucketCount; i++)
                                if (_minutes[index].Buckets[i] == byte.MaxValue)
                                    _overflow.Remove(index * BucketCount + i);
                            if (_overflow.Count == 0) _overflow = null;
                        }
                        _minutes[index] = default;
                    }
                }
                _latest = minute;
                var slot = (int)(minute % RetainedMinutes);
                ref var entry = ref _minutes[slot];
                entry.SumMs += elapsedMs;
                entry.MaxMs = Math.Max(entry.MaxMs, elapsedMs);
                if (entry.Buckets[bucket] < byte.MaxValue)
                    entry.Buckets[bucket]++;
                else
                {
                    _overflow ??= new();
                    var key = slot * BucketCount + bucket;
                    _overflow[key] = _overflow.GetValueOrDefault(key) + 1;
                }
            }
        }

        public (Window Hour, Window Whole) Read(long now, int minutes, bool includeHour)
        {
            Window hour = default;
            Window whole = default;
            lock (_gate)
            {
                if (_minutes is null) return (hour, whole);
                var start = Math.Max(_first, Math.Max(now - minutes + 1, _latest - RetainedMinutes + 1));
                var end = Math.Min(now, _latest);
                for (var minute = start; minute <= end; minute++)
                {
                    var slot = (int)(minute % RetainedMinutes);
                    ref readonly var entry = ref _minutes[slot];
                    var inHour = includeHour && minute > now - 60;
                    whole.MaxMs = Math.Max(whole.MaxMs, entry.MaxMs);
                    if (inHour) hour.MaxMs = Math.Max(hour.MaxMs, entry.MaxMs);
                    for (var bucket = 0; bucket < BucketCount; bucket++)
                    {
                        long count = entry.Buckets[bucket];
                        if (count == byte.MaxValue && _overflow is not null)
                            count += _overflow.GetValueOrDefault(slot * BucketCount + bucket);
                        whole.Buckets[bucket] += count;
                        whole.Count += count;
                        if (inHour)
                        {
                            hour.Buckets[bucket] += count;
                            hour.Count += count;
                        }
                    }
                }
            }
            return (hour, whole);
        }
    }
}
