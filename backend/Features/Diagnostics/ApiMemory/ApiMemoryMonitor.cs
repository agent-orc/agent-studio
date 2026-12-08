using System.Globalization;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Memory monitor of the API process (AGT-4744). On 6 December 2026 the API
/// threw 146 <c>OutOfMemoryException</c>s in three minutes, and that was the
/// first signal anyone saw. This service reads the process memory against its
/// limit every <see cref="ApiMemoryThresholds.Interval"/>. When usage first
/// passes <see cref="ApiMemoryThresholds.WarningPercent"/> (and again at
/// <see cref="ApiMemoryThresholds.CriticalPercent"/>) it logs an
/// <c>api-memory-pressure</c> warning with the largest long-lived owners from
/// <see cref="MemoryFootprintCensus"/> and posts one installation-wide event
/// to the operator feed. <c>GET /api/diagnostics/api-memory</c> serves the
/// current reading, the peaks, the last crossing and the directories the file
/// watchers cover (AGT-4800) to Operations.
/// </summary>
public sealed class ApiMemoryMonitor : BackgroundService
{
    internal const int TopConsumers = 5;

    private readonly ILogger<ApiMemoryMonitor> _logger;
    private readonly TimeProvider _time;
    private readonly ApiMemoryThresholds _thresholds;
    private readonly Func<ApiMemorySample> _sample;
    private readonly Func<IReadOnlyList<ApiMemoryConsumer>> _consumers;
    private readonly Func<ApiMemoryCrossing, CancellationToken, Task<bool>> _notify;
    private readonly Func<IReadOnlyList<ApiCacheReading>> _caches;
    private readonly Func<IReadOnlyList<BoundedCacheReading>> _boundedCaches;
    private readonly Func<IReadOnlyList<FileWatchOwnerCount>> _fileWatches;
    private readonly DateTimeOffset _startedAt;
    private readonly Lock _gate = new();
    private ApiMemorySample? _latest;
    private DateTimeOffset _checkedAt;
    private ApiMemoryLevel _raised = ApiMemoryLevel.Ok;
    private ApiMemoryCrossing? _lastCrossing;
    private ApiMemoryCrossing? _unsent;
    private long _peakBytes;
    private DateTimeOffset? _peakAt;
    private long _startupPeakBytes;

    public ApiMemoryMonitor(
        ILogger<ApiMemoryMonitor> logger,
        MemoryFootprintCensus census,
        AgentMessageBusBridge bus,
        IServiceProvider services,
        TimeProvider? time = null)
        : this(logger, time, null, ReadSample,
            () => census.Take(TopConsumers).Largest
                .Select(entry => new ApiMemoryConsumer(entry.Owner, entry.Field, entry.Items, entry.EstimatedBytes))
                .ToList(),
            bus.EmitApiMemoryPressureAsync,
            // Resolved when a snapshot is read, not at construction, so the
            // monitor's start with the host does not create the cache owners.
            () => services.GetServices<IApiBudgetedCache>().SelectMany(cache => cache.CacheReadings()).ToList(),
            census.BoundedCaches)
    {
    }

    internal ApiMemoryMonitor(
        ILogger<ApiMemoryMonitor> logger,
        TimeProvider? time,
        ApiMemoryThresholds? thresholds,
        Func<ApiMemorySample> sample,
        Func<IReadOnlyList<ApiMemoryConsumer>> consumers,
        Func<ApiMemoryCrossing, CancellationToken, Task<bool>> notify,
        Func<IReadOnlyList<ApiCacheReading>>? caches = null,
        Func<IReadOnlyList<BoundedCacheReading>>? boundedCaches = null,
        Func<IReadOnlyList<FileWatchOwnerCount>>? fileWatches = null)
    {
        _logger = logger;
        _fileWatches = fileWatches ?? FileWatchCensus.Snapshot;
        _time = time ?? TimeProvider.System;
        _thresholds = thresholds ?? ApiMemoryThresholds.Default;
        _sample = sample;
        _consumers = consumers;
        _notify = notify;
        _caches = caches ?? (() => []);
        _boundedCaches = boundedCaches ?? (() => []);
        _startedAt = _time.GetUtcNow();
        _checkedAt = _startedAt;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ObserveAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "api-memory reading failed");
            }

            try
            {
                await Task.Delay(_thresholds.Interval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Takes one reading. Returns the crossing raised by this reading, or null.
    /// A crossing whose feed event could not be appended is sent again on the
    /// next reading.
    /// </summary>
    internal async Task<ApiMemoryCrossing?> ObserveAsync(CancellationToken cancellationToken)
    {
        var sample = _sample();
        var now = _time.GetUtcNow();
        var percent = ApiMemoryPolicy.Percent(sample.UsedBytes, sample.LimitBytes);
        var level = ApiMemoryPolicy.Classify(percent, _thresholds);
        ApiMemoryLevel? raise;
        ApiMemoryLevel previous;
        lock (_gate)
        {
            _latest = sample;
            _checkedAt = now;
            if (sample.UsedBytes > _peakBytes)
            {
                _peakBytes = sample.UsedBytes;
                _peakAt = now;
            }
            if (now - _startedAt <= _thresholds.StartupWindow)
                _startupPeakBytes = Math.Max(_startupPeakBytes, sample.UsedBytes);
            previous = _raised;
            raise = ApiMemoryPolicy.Raise(level, _raised);
            _raised = raise ?? ApiMemoryPolicy.Rearm(percent, _raised, _thresholds);
        }

        if (previous != ApiMemoryLevel.Ok && raise is null && _raised == ApiMemoryLevel.Ok)
            _logger.LogInformation(
                "api-memory-recovered percent={Percent} usedMiB={UsedMiB} limitMiB={LimitMiB}",
                percent, sample.UsedBytes / 1048576, sample.LimitBytes / 1048576);

        ApiMemoryCrossing? crossing = null;
        if (raise is { } raisedLevel)
        {
            IReadOnlyList<ApiMemoryConsumer> top;
            try { top = _consumers(); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "api-memory census failed");
                top = [];
            }
            crossing = new ApiMemoryCrossing(now, ApiMemoryPolicy.Name(raisedLevel), sample.UsedBytes,
                sample.LimitBytes, percent, sample.GcHeapBytes, top);
            _logger.LogWarning(
                "api-memory-pressure level={Level} percent={Percent} usedMiB={UsedMiB} limitMiB={LimitMiB} limitSource={LimitSource} "
                    + "gcHeapMiB={GcHeapMiB} gcCommittedMiB={GcCommittedMiB} containerMiB={ContainerMiB} "
                    + "watchedDirectories={WatchedDirectories} top={Top}",
                crossing.Level, percent, sample.UsedBytes / 1048576, sample.LimitBytes / 1048576, sample.LimitSource,
                sample.GcHeapBytes / 1048576, sample.GcCommittedBytes / 1048576,
                sample.ContainerUsedBytes is { } container ? (container / 1048576).ToString(CultureInfo.InvariantCulture) : "n/a",
                ReadFileWatches().WatchedDirectories,
                string.Join("; ", top.Select(entry => string.Create(CultureInfo.InvariantCulture,
                    $"{entry.Owner}.{entry.Field} items={entry.Items} est={entry.EstimatedBytes / 1048576.0:F1}MiB"))));
            lock (_gate)
            {
                _lastCrossing = crossing;
                _unsent = crossing;
            }
        }

        ApiMemoryCrossing? unsent;
        lock (_gate) unsent = _unsent;
        if (unsent is not null && await _notify(unsent, cancellationToken).ConfigureAwait(false))
        {
            lock (_gate)
            {
                if (ReferenceEquals(_unsent, unsent)) _unsent = null;
            }
        }
        return crossing;
    }

    public ApiMemorySnapshot Snapshot()
    {
        var fileWatches = ReadFileWatches();
        // Read outside the gate: each cache takes its own lock.
        ApiMemoryCaches caches;
        try { caches = ApiMemoryCaches.Of(_caches()); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "api-memory cache reading failed");
            caches = ApiMemoryCaches.Empty;
        }
        IReadOnlyList<BoundedCacheReading> boundedCaches;
        try { boundedCaches = _boundedCaches(); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "api-memory bounded cache reading failed");
            boundedCaches = [];
        }
        lock (_gate)
        {
            var sample = _latest ?? new ApiMemorySample(0, 0, "unread", 0, 0, null);
            var percent = ApiMemoryPolicy.Percent(sample.UsedBytes, sample.LimitBytes);
            return new ApiMemorySnapshot(
                ApiMemoryPolicy.Name(ApiMemoryPolicy.Classify(percent, _thresholds)),
                _checkedAt,
                _startedAt,
                (int)_thresholds.Interval.TotalSeconds,
                _thresholds.WarningPercent,
                _thresholds.CriticalPercent,
                sample.UsedBytes,
                sample.LimitBytes,
                sample.LimitSource,
                percent,
                sample.GcHeapBytes,
                sample.GcCommittedBytes,
                sample.ContainerUsedBytes,
                _peakBytes,
                _peakAt,
                _startupPeakBytes,
                (int)_thresholds.StartupWindow.TotalMinutes,
                _lastCrossing,
                caches,
                boundedCaches,
                fileWatches);
        }
    }

    private ApiFileWatchSummary ReadFileWatches()
    {
        try { return ApiFileWatchSummary.From(_fileWatches()); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "api-memory file watch census failed");
            return ApiFileWatchSummary.From([]);
        }
    }

    /// <summary>
    /// Reads the process against the innermost cgroup memory limit, or against
    /// the memory the GC may use when no cgroup limit is set.
    /// </summary>
    internal static ApiMemorySample ReadSample()
    {
        var gc = GC.GetGCMemoryInfo();
        var used = Math.Max(Environment.WorkingSet, gc.TotalCommittedBytes);
        var container = GateHostMemory.ReadProcessLimit();
        return container is { } limited
            ? new ApiMemorySample(used, limited.Limit, "cgroup", gc.HeapSizeBytes, gc.TotalCommittedBytes, limited.Used)
            : new ApiMemorySample(used, gc.TotalAvailableMemoryBytes, "gc-available", gc.HeapSizeBytes,
                gc.TotalCommittedBytes, null);
    }
}
