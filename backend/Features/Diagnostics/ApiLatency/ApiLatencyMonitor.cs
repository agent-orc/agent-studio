namespace AgentStudio.Diagnostics;

public sealed record ApiLatencyWarning(
    string Method, string Route, double ThresholdMs, int MinimumCount, string Status, DateTimeOffset? RaisedAtUtc);

public sealed record ApiLatencyCrossing(
    string Method, string Route, DateTimeOffset DetectedAtUtc, int WindowMinutes, double P95Ms, double ThresholdMs, long Count);

public sealed class ApiLatencyMonitor : BackgroundService
{
    internal const int WindowMinutes = 15;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RecoveryPeriod = TimeSpan.FromMinutes(WindowMinutes);

    private readonly ILogger<ApiLatencyMonitor> _logger;
    private readonly TimeProvider _clock;
    private readonly ApiLatencyStore _store;
    private readonly Func<ApiLatencyCrossing, CancellationToken, Task<bool>> _notify;
    private readonly Lock _gate = new();
    private readonly Watch[] _watches;
    private readonly Queue<ApiLatencyCrossing> _unsent = new();
    private DateTimeOffset? _checkedAt;

    public ApiLatencyMonitor(ILogger<ApiLatencyMonitor> logger, TimeProvider clock, ApiLatencyStore store,
        ApiLatencyOptions options, AgentMessageBusBridge bus)
        : this(logger, clock, store, options, bus.EmitApiLatencyWarningAsync)
    {
    }

    internal ApiLatencyMonitor(ILogger<ApiLatencyMonitor> logger, TimeProvider clock, ApiLatencyStore store,
        ApiLatencyOptions options, Func<ApiLatencyCrossing, CancellationToken, Task<bool>> notify)
    {
        _logger = logger;
        _clock = clock;
        _store = store;
        _notify = notify;
        _watches =
        [
            new(ApiLatencyOptions.BoardRead, options.BoardReadThresholdMs, options.BoardReadMinimumCount),
            new(ApiLatencyOptions.CardMove, options.CardMoveThresholdMs, options.CardMoveMinimumCount),
        ];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, _clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            await EvaluateAsync(stoppingToken).ConfigureAwait(false);
    }

    internal async Task EvaluateAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var watch in _watches)
                Evaluate(watch, now);
            _checkedAt = now;
        }

        // Only the hosted loop drains this queue. A failed append leaves the
        // crossing pending for the next evaluation, without raising it again.
        while (_unsent.TryPeek(out var crossing) && await _notify(crossing, cancellationToken).ConfigureAwait(false))
            _unsent.Dequeue();
    }

    private void Evaluate(Watch watch, DateTimeOffset now)
    {
        var (count, p95Ms, slow) = _store.ReadWarningWindow(watch.Route, now, WindowMinutes, watch.ThresholdMs);
        if (count < watch.MinimumCount || slow)
            watch.RecoveredSince = null;

        if (count < watch.MinimumCount) return;
        if (slow && watch.RaisedAt is null)
        {
            watch.RaisedAt = now;
            var crossing = new ApiLatencyCrossing(watch.Route.Method, watch.Route.Template, now,
                WindowMinutes, p95Ms, watch.ThresholdMs, count);
            _unsent.Enqueue(crossing);
            _logger.LogWarning(
                "api-latency-warning method={Method} route={Route} p95Ms={P95Ms} thresholdMs={ThresholdMs} count={Count} windowMinutes={WindowMinutes}",
                crossing.Method, crossing.Route, p95Ms, watch.ThresholdMs, count, WindowMinutes);
        }
        else if (!slow && watch.RaisedAt is not null)
        {
            watch.RecoveredSince ??= now;
            if (now - watch.RecoveredSince >= RecoveryPeriod)
            {
                watch.RaisedAt = null;
                watch.RecoveredSince = null;
            }
        }
    }

    internal (DateTimeOffset? CheckedAtUtc, ApiLatencyWarning[] Warnings) Read()
    {
        lock (_gate)
            return (_checkedAt, _watches.Select(watch => new ApiLatencyWarning(
                watch.Route.Method, watch.Route.Template, watch.ThresholdMs, watch.MinimumCount,
                watch.RaisedAt is null ? "ok" : "warning", watch.RaisedAt)).ToArray());
    }

    private sealed class Watch(RouteDefinition route, double thresholdMs, int minimumCount)
    {
        public RouteDefinition Route { get; } = route;
        public double ThresholdMs { get; } = thresholdMs;
        public int MinimumCount { get; } = minimumCount;
        public DateTimeOffset? RaisedAt { get; set; }
        public DateTimeOffset? RecoveredSince { get; set; }
    }
}
