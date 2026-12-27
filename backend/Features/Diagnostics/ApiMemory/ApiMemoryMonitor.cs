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
/// <para>
/// AGT-4797: on 7 December 2026 the API held 11.3 GiB with 2.24 GB of live
/// objects; the pressure was allocation churn, which the footprint shares do
/// not show. Each reading also takes the GC's running totals. Over the churn
/// window the monitor reports allocation rate, gen2 collections per minute and
/// GC pause share, and raises one <c>api-memory-churn</c> warning and one
/// <c>api_memory_churn</c> feed event when an average passes its limit.
/// </para>
/// <para>
/// AGT-5414: on 27 December 2026 two caches smaller than one pass over their
/// data used 38 % of the managed CPU time without returning a stored value.
/// Every five minutes the monitor reads the counters of the bounded caches and
/// raises one <c>api-memory-cache-without-effect</c> warning and one
/// <c>api_memory_cache_without_effect</c> feed event per cache that dropped its
/// values faster than it used them. The Watcher drafts a card from the finding.
/// </para>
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
    private readonly Func<ApiMemoryChurnCrossing, CancellationToken, Task<bool>> _notifyChurn;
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
    private readonly Queue<(DateTimeOffset At, ApiMemorySample Sample)> _churnReadings = new();
    private ApiMemoryChurn? _churn;
    private bool _churnRaised;
    private ApiMemoryChurnCrossing? _lastChurnCrossing;
    private ApiMemoryChurnCrossing? _unsentChurn;
    private readonly Func<ApiCacheFinding, CancellationToken, Task<bool>> _notifyCache;
    private readonly ApiCacheEffectTracker _cacheEffect;
    private readonly List<ApiCacheFinding> _unsentCacheFindings = [];

    public ApiMemoryMonitor(
        ILogger<ApiMemoryMonitor> logger,
        MemoryFootprintCensus census,
        AgentMessageBusBridge bus,
        IConfiguration configuration,
        IServiceProvider services,
        TimeProvider? time = null)
        : this(logger, time, ApiMemoryThresholds.FromConfiguration(configuration), ReadSample,
            () => census.Take(TopConsumers).Largest
                .Select(entry => new ApiMemoryConsumer(entry.Owner, entry.Field, entry.Items, entry.EstimatedBytes))
                .ToList(),
            bus.EmitApiMemoryPressureAsync,
            bus.EmitApiMemoryChurnAsync,
            // Resolved when a snapshot is read, not at construction, so the
            // monitor's start with the host does not create the cache owners.
            () => services.GetServices<IApiBudgetedCache>().SelectMany(cache => cache.CacheReadings()).ToList(),
            census.BoundedCaches,
            notifyCache: bus.EmitApiMemoryCacheWithoutEffectAsync)
    {
    }

    internal ApiMemoryMonitor(
        ILogger<ApiMemoryMonitor> logger,
        TimeProvider? time,
        ApiMemoryThresholds? thresholds,
        Func<ApiMemorySample> sample,
        Func<IReadOnlyList<ApiMemoryConsumer>> consumers,
        Func<ApiMemoryCrossing, CancellationToken, Task<bool>> notify,
        Func<ApiMemoryChurnCrossing, CancellationToken, Task<bool>>? notifyChurn = null,
        Func<IReadOnlyList<ApiCacheReading>>? caches = null,
        Func<IReadOnlyList<BoundedCacheReading>>? boundedCaches = null,
        Func<IReadOnlyList<FileWatchOwnerCount>>? fileWatches = null,
        Func<ApiCacheFinding, CancellationToken, Task<bool>>? notifyCache = null)
    {
        _logger = logger;
        _fileWatches = fileWatches ?? FileWatchCensus.Snapshot;
        _time = time ?? TimeProvider.System;
        _thresholds = thresholds ?? ApiMemoryThresholds.Default;
        _sample = sample;
        _consumers = consumers;
        _notify = notify;
        _notifyChurn = notifyChurn ?? ((_, _) => Task.FromResult(true));
        _caches = caches ?? (() => []);
        _boundedCaches = boundedCaches ?? (() => []);
        _startedAt = _time.GetUtcNow();
        _checkedAt = _startedAt;
        _notifyCache = notifyCache ?? ((_, _) => Task.FromResult(true));
        _cacheEffect = new ApiCacheEffectTracker(_startedAt);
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

        ObserveChurn(sample, now);
        ObserveCaches(now);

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

        ApiMemoryChurnCrossing? unsentChurn;
        lock (_gate) unsentChurn = _unsentChurn;
        if (unsentChurn is not null && await _notifyChurn(unsentChurn, cancellationToken).ConfigureAwait(false))
        {
            lock (_gate)
            {
                if (ReferenceEquals(_unsentChurn, unsentChurn)) _unsentChurn = null;
            }
        }

        ApiCacheFinding[] unsentCacheFindings;
        lock (_gate) unsentCacheFindings = [.. _unsentCacheFindings];
        foreach (var finding in unsentCacheFindings)
        {
            if (!await _notifyCache(finding, cancellationToken).ConfigureAwait(false)) continue;
            lock (_gate) _unsentCacheFindings.Remove(finding);
        }
        return crossing;
    }

    /// <summary>
    /// Adds the reading to the churn window and averages from the newest
    /// reading at least one window old, so a full window covers at least
    /// <see cref="ApiMemoryThresholds.ChurnWindow"/>. A churn warning raised
    /// by this reading is logged and queued for the operator feed.
    /// </summary>
    private void ObserveChurn(ApiMemorySample sample, DateTimeOffset now)
    {
        ApiMemoryChurn? churn;
        IReadOnlyList<string> reasons;
        bool recovered;
        lock (_gate)
        {
            _churnReadings.Enqueue((now, sample));
            while (_churnReadings.Count > 2
                   && _churnReadings.ElementAt(1).At <= now - _thresholds.ChurnWindow)
                _churnReadings.Dequeue();
            var (oldestAt, oldest) = _churnReadings.Peek();
            churn = ApiMemoryPolicy.Churn(oldestAt, oldest, now, sample);
            _churn = churn;
            reasons = _churnRaised ? [] : ApiMemoryPolicy.ChurnReasons(churn, _thresholds);
            recovered = _churnRaised && !ApiMemoryPolicy.ChurnStillRaised(churn, _thresholds);
            if (recovered) _churnRaised = false;
            if (reasons.Count > 0) _churnRaised = true;
        }

        if (recovered)
            _logger.LogInformation(
                "api-memory-churn-recovered allocMiBPerSecond={AllocMiBPerSecond} gen2PerMinute={Gen2PerMinute} gcPausePercent={GcPausePercent}",
                MiB(churn!.AllocationBytesPerSecond), churn.Gen2PerMinute, churn.GcPausePercent);
        if (reasons.Count == 0) return;

        var crossing = new ApiMemoryChurnCrossing(now, churn!.AllocationBytesPerSecond, churn.Gen2PerMinute,
            churn.GcPausePercent, churn.WindowSeconds, reasons, sample.GcHeapBytes, sample.GcCommittedBytes);
        _logger.LogWarning(
            "api-memory-churn level=warning reasons={Reasons} allocMiBPerSecond={AllocMiBPerSecond} gen2PerMinute={Gen2PerMinute} "
                + "gcPausePercent={GcPausePercent} windowSeconds={WindowSeconds} allocLimitMiBPerSecond={AllocLimit} "
                + "gen2LimitSeconds={Gen2Limit} gcHeapMiB={GcHeapMiB} gcCommittedMiB={GcCommittedMiB} usedMiB={UsedMiB}",
            string.Join(',', reasons), MiB(crossing.AllocationBytesPerSecond), crossing.Gen2PerMinute,
            crossing.GcPausePercent, crossing.WindowSeconds, _thresholds.AllocationWarningBytesPerSecond / 1048576,
            (int)_thresholds.Gen2WarningInterval.TotalSeconds, sample.GcHeapBytes / 1048576,
            sample.GcCommittedBytes / 1048576, sample.UsedBytes / 1048576);
        lock (_gate)
        {
            _lastChurnCrossing = crossing;
            _unsentChurn = crossing;
        }
    }

    /// <summary>
    /// Reads the cache counters when a check is due. A finding raised by this
    /// check is logged and queued for the operator feed. When the caches cannot
    /// be read, the check runs again on the next reading.
    /// </summary>
    private void ObserveCaches(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_cacheEffect.IsDue(now)) return;
        }
        IReadOnlyList<BoundedCacheReading> readings;
        // Read outside the gate: each cache takes its own lock.
        try { readings = _boundedCaches(); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "api-memory bounded cache reading failed");
            return;
        }

        ApiCacheCheck check;
        lock (_gate)
        {
            check = _cacheEffect.Check(readings, now);
            _unsentCacheFindings.AddRange(check.Raised);
        }
        foreach (var finding in check.Raised)
            _logger.LogWarning(
                "api-memory-cache-without-effect level=warning owner={Owner} cache={Cache} budget={Budget} entries={Entries} "
                    + "requests={Requests} hitRatePercent={HitRatePercent} evictionsPerHour={EvictionsPerHour} "
                    + "windowMinutes={WindowMinutes} onMiss={OnMiss}",
                finding.Owner, finding.Cache, finding.Budget(), finding.Entries, finding.Requests,
                finding.HitRatePercent, finding.EvictionsPerHour, finding.WindowMinutes, finding.OnMiss);
        foreach (var finding in check.Ended)
            _logger.LogInformation("api-memory-cache-without-effect-ended owner={Owner} cache={Cache}",
                finding.Owner, finding.Cache);
    }

    /// <summary>The open findings of caches without effect, oldest first.</summary>
    public IReadOnlyList<ApiCacheFinding> CacheFindings()
    {
        lock (_gate) return _cacheEffect.Findings();
    }

    /// <summary>
    /// Whether the monitor has run for a full cache window. Before that, a
    /// missing finding does not prove that a cache has an effect.
    /// </summary>
    public bool CacheWindowIsFull => _time.GetUtcNow() - _startedAt >= ApiMemoryPolicy.CacheWindow;

    private static string MiB(double bytes) => (bytes / 1048576).ToString("F0", CultureInfo.InvariantCulture);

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
                _churnRaised ? ApiMemoryPolicy.Warning : ApiMemoryPolicy.Ok,
                _churn?.AllocationBytesPerSecond,
                _churn?.Gen2PerMinute,
                _churn?.GcPausePercent,
                _churn?.WindowSeconds ?? 0,
                (int)_thresholds.ChurnWindow.TotalMinutes,
                _thresholds.AllocationWarningBytesPerSecond,
                (int)_thresholds.Gen2WarningInterval.TotalSeconds,
                _lastChurnCrossing,
                caches,
                boundedCaches.Select(reading => reading with { LastHour = _cacheEffect.Activity(reading) }).ToList(),
                fileWatches,
                _cacheEffect.Findings());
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
    /// the memory the GC may use when no cgroup limit is set, with the GC's
    /// running totals of allocated bytes, gen2 collections and pause time.
    /// </summary>
    internal static ApiMemorySample ReadSample()
    {
        var gc = GC.GetGCMemoryInfo();
        var used = Math.Max(Environment.WorkingSet, gc.TotalCommittedBytes);
        var container = GateHostMemory.ReadProcessLimit();
        var sample = container is { } limited
            ? new ApiMemorySample(used, limited.Limit, "cgroup", gc.HeapSizeBytes, gc.TotalCommittedBytes, limited.Used)
            : new ApiMemorySample(used, gc.TotalAvailableMemoryBytes, "gc-available", gc.HeapSizeBytes,
                gc.TotalCommittedBytes, null);
        return sample with
        {
            TotalAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false),
            Gen2Collections = GC.CollectionCount(2),
            GcPauseTotal = GC.GetTotalPauseDuration(),
        };
    }
}
