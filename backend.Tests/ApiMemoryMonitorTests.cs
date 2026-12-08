using AgentStudio.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4744: on 6 December 2026 the Studio API threw 146 OutOfMemoryExceptions
/// before anything said its memory was high. The monitor warns once at 70 %
/// of the limit (and once more at 85 %), names the largest owners, and posts
/// one installation-wide operator-feed event per crossing.
/// </summary>
public sealed class ApiMemoryMonitorTests : IDisposable
{
    // clock-independent: a fixed start for the fake clock, not a comparison with the wall clock.
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 21, 57, 25, TimeSpan.Zero);
    private const long GiB = 1024L * 1024 * 1024;
    private const long Limit = 20 * GiB;
    private static readonly ApiMemoryThresholds Thresholds = ApiMemoryThresholds.Default;

    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "api-memory-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); }
        catch { /* best-effort */ }
    }

    // ---- Policy matrix -------------------------------------------------------

    [Theory]
    [InlineData(0.0, ApiMemoryLevel.Ok)]
    [InlineData(69.9, ApiMemoryLevel.Ok)]
    [InlineData(70.0, ApiMemoryLevel.Warning)]
    [InlineData(84.9, ApiMemoryLevel.Warning)]
    [InlineData(85.0, ApiMemoryLevel.Critical)]
    [InlineData(100.0, ApiMemoryLevel.Critical)]
    public void Classify_uses_the_warning_and_critical_shares(double percent, ApiMemoryLevel expected)
        => Assert.Equal(expected, ApiMemoryPolicy.Classify(percent, Thresholds));

    [Theory]
    [InlineData(ApiMemoryLevel.Warning, ApiMemoryLevel.Ok, ApiMemoryLevel.Warning)]
    [InlineData(ApiMemoryLevel.Warning, ApiMemoryLevel.Warning, null)]
    [InlineData(ApiMemoryLevel.Critical, ApiMemoryLevel.Warning, ApiMemoryLevel.Critical)]
    [InlineData(ApiMemoryLevel.Warning, ApiMemoryLevel.Critical, null)]
    [InlineData(ApiMemoryLevel.Ok, ApiMemoryLevel.Warning, null)]
    public void Raise_only_reports_a_level_above_the_one_already_raised(
        ApiMemoryLevel current, ApiMemoryLevel raised, ApiMemoryLevel? expected)
        => Assert.Equal(expected, ApiMemoryPolicy.Raise(current, raised));

    [Theory]
    [InlineData(64.9, ApiMemoryLevel.Warning, ApiMemoryLevel.Ok)]
    [InlineData(66.0, ApiMemoryLevel.Warning, ApiMemoryLevel.Warning)]
    [InlineData(69.0, ApiMemoryLevel.Critical, ApiMemoryLevel.Warning)]
    [InlineData(80.0, ApiMemoryLevel.Critical, ApiMemoryLevel.Critical)]
    public void Rearm_needs_usage_below_the_rearm_mark(double percent, ApiMemoryLevel raised, ApiMemoryLevel expected)
        => Assert.Equal(expected, ApiMemoryPolicy.Rearm(percent, raised, Thresholds));

    // ---- Monitor -------------------------------------------------------------

    [Fact]
    public async Task Passing_seventy_percent_warns_once_with_the_top_consumers_and_one_feed_event()
    {
        var used = 8 * GiB;
        var logger = new CapturingLogger();
        var sent = new List<ApiMemoryCrossing>();
        var monitor = NewMonitor(logger, new FakeTimeProvider(T0), () => used, sent);

        Assert.Null(await monitor.ObserveAsync(CancellationToken.None));
        Assert.Equal(ApiMemoryPolicy.Ok, monitor.Snapshot().Status);

        used = 14 * GiB + 512L * 1024 * 1024; // 72.5 %
        var crossing = await monitor.ObserveAsync(CancellationToken.None);

        Assert.NotNull(crossing);
        Assert.Equal(ApiMemoryPolicy.Warning, crossing!.Level);
        Assert.Equal(72.5, crossing.Percent);
        Assert.Equal("TaskIndexCache", crossing.TopConsumers[0].Owner);
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.StartsWith("api-memory-pressure level=warning percent=72.5", warning.Message);
        Assert.Contains("TaskIndexCache._folderFacts items=4017", warning.Message);
        Assert.Same(crossing, Assert.Single(sent));

        // A reading that stays above the threshold is the same condition.
        used = 15 * GiB;
        Assert.Null(await monitor.ObserveAsync(CancellationToken.None));
        Assert.Single(sent);
        var snapshot = monitor.Snapshot();
        Assert.Equal(ApiMemoryPolicy.Warning, snapshot.Status);
        Assert.Equal(75.0, snapshot.Percent);
        Assert.Same(crossing, snapshot.LastCrossing);
    }

    [Fact]
    public async Task Critical_share_raises_again_and_a_drop_below_the_rearm_mark_arms_the_warning()
    {
        var used = 15 * GiB;
        var logger = new CapturingLogger();
        var sent = new List<ApiMemoryCrossing>();
        var monitor = NewMonitor(logger, new FakeTimeProvider(T0), () => used, sent);

        await monitor.ObserveAsync(CancellationToken.None);
        used = 18 * GiB; // 90 %
        var critical = await monitor.ObserveAsync(CancellationToken.None);
        Assert.Equal(ApiMemoryPolicy.Critical, critical!.Level);

        used = 12 * GiB; // 60 %: recovered
        Assert.Null(await monitor.ObserveAsync(CancellationToken.None));
        Assert.Contains(logger.Entries, entry => entry.Message.StartsWith("api-memory-recovered", StringComparison.Ordinal));

        used = 14 * GiB + GiB / 2;
        var again = await monitor.ObserveAsync(CancellationToken.None);
        Assert.Equal(ApiMemoryPolicy.Warning, again!.Level);
        Assert.Equal([ApiMemoryPolicy.Warning, ApiMemoryPolicy.Critical, ApiMemoryPolicy.Warning],
            sent.Select(item => item.Level));
    }

    [Fact]
    public async Task A_feed_event_that_could_not_be_appended_is_sent_on_the_next_reading()
    {
        var used = 15 * GiB;
        var attempts = 0;
        var monitor = new ApiMemoryMonitor(new CapturingLogger(), new FakeTimeProvider(T0), Thresholds,
            () => Sample(used), Consumers, (_, _) => Task.FromResult(++attempts > 1));

        var crossing = await monitor.ObserveAsync(CancellationToken.None);
        Assert.NotNull(crossing);
        Assert.Equal(1, attempts);
        Assert.Null(await monitor.ObserveAsync(CancellationToken.None));
        Assert.Equal(2, attempts);
        await monitor.ObserveAsync(CancellationToken.None);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Snapshot_keeps_the_startup_peak_apart_from_the_peak_since_start()
    {
        var used = 9 * GiB;
        var time = new FakeTimeProvider(T0);
        var monitor = NewMonitor(new CapturingLogger(), time, () => used, []);

        await monitor.ObserveAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(4));
        used = 6 * GiB;
        await monitor.ObserveAsync(CancellationToken.None);
        time.Advance(Thresholds.StartupWindow);
        used = 10 * GiB;
        await monitor.ObserveAsync(CancellationToken.None);

        var snapshot = monitor.Snapshot();
        Assert.Equal(9 * GiB, snapshot.StartupPeakBytes);
        Assert.Equal(10 * GiB, snapshot.PeakBytes);
        Assert.Equal(T0 + TimeSpan.FromMinutes(4) + Thresholds.StartupWindow, snapshot.PeakAtUtc);
        Assert.Equal(10 * GiB, snapshot.UsedBytes);
        Assert.Equal(Limit, snapshot.LimitBytes);
        Assert.Equal("cgroup", snapshot.LimitSource);
    }

    [Fact]
    public void Snapshot_reports_each_budgeted_cache_and_their_combined_budget()
    {
        // AGT-4798: the memory monitor names every byte-budgeted cache with its entries, estimate and budget.
        var gate = new AgentStudio.Tasks.BoardReadConcurrencyGate();
        IReadOnlyList<ApiCacheReading> readings =
        [
            new("git-sha-range", "GitService", 12, 3 * 1024 * 1024, 64L * 1024 * 1024, CacheEntrySize.Method),
            .. gate.CacheReadings(),
        ];
        var monitor = new ApiMemoryMonitor(new CapturingLogger(), new FakeTimeProvider(T0), Thresholds,
            () => Sample(GiB), Consumers, (_, _) => Task.FromResult(true), caches: () => readings);

        var caches = monitor.Snapshot().Caches;

        Assert.Equal(["git-sha-range", "board-bodies"], caches.Items.Select(item => item.Name));
        Assert.Equal(3 * 1024 * 1024, caches.EstimatedBytes);
        Assert.Equal(128L * 1024 * 1024, caches.BudgetBytes);
    }

    [Fact]
    public void Snapshot_survives_a_cache_reading_that_fails()
    {
        var monitor = new ApiMemoryMonitor(new CapturingLogger(), new FakeTimeProvider(T0), Thresholds,
            () => Sample(GiB), Consumers, (_, _) => Task.FromResult(true), caches: () => throw new InvalidOperationException());

        Assert.Same(ApiMemoryCaches.Empty, monitor.Snapshot().Caches);
    }

    [Fact]
    public async Task The_feed_event_belongs_to_the_installation_and_names_the_largest_owner()
    {
        Directory.CreateDirectory(_workspace);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _workspace })
            .Build();
        var store = new AgentMessageBusStore();
        var bridge = new AgentMessageBusBridge(store, config, NullLogger<AgentMessageBusBridge>.Instance,
            new FakeTimeProvider(T0));
        var monitor = new ApiMemoryMonitor(new CapturingLogger(), new FakeTimeProvider(T0), Thresholds,
            () => Sample(18 * GiB), Consumers, bridge.EmitApiMemoryPressureAsync);

        await monitor.ObserveAsync(CancellationToken.None);

        var message = Assert.Single(store.Recent(_workspace, null, 20), m => m.Topic == "api_memory_pressure");
        Assert.Null(message.Project);
        Assert.Equal("High", message.Severity);
        Assert.Equal("Studio API memory at 90 % of its limit (18.0 of 20.0 GiB). Largest owner: TaskIndexCache._folderFacts, about 300 MiB.",
            message.Summary);
        Assert.Contains("installation", message.Tags!);
    }

    [Fact]
    public void Process_limit_is_the_innermost_cgroup_limit_and_its_usage_without_inactive_file_cache()
    {
        var files = new Dictionary<string, string[]>
        {
            ["/proc/self/cgroup"] = ["0::/system.slice/docker-api.scope"],
            ["/sys/fs/cgroup/system.slice/docker-api.scope/memory.max"] = [(20 * GiB).ToString()],
            ["/sys/fs/cgroup/system.slice/docker-api.scope/memory.current"] = [(17 * GiB).ToString()],
            ["/sys/fs/cgroup/system.slice/docker-api.scope/memory.stat"] = ["anon 1", $"inactive_file {GiB}", "active_file 5"],
            ["/sys/fs/cgroup/system.slice/memory.max"] = ["max"],
            ["/sys/fs/cgroup/memory.max"] = [(62 * GiB).ToString()],
        };

        var limit = AgentStudio.Pipeline.GateHostMemory.ReadProcessLimit(path => files.GetValueOrDefault(path) ?? []);

        Assert.Equal((20 * GiB, (long?)(16 * GiB)), limit);
        Assert.Null(AgentStudio.Pipeline.GateHostMemory.ReadProcessLimit(_ => []));
    }

    /// <summary>AGT-4799: the reading lists every bounded cache with its entries, bytes and limit.</summary>
    [Fact]
    public async Task Snapshot_lists_the_bounded_caches_with_their_size_and_limit()
    {
        var caches = new List<BoundedCacheReading>
        {
            new("AttemptAuthorityService", "review-subjects", 120, 3L * 1024 * 1024, 64L * 1024 * 1024, null,
                "attempt-authority.subjects/<digest>.json"),
            new("AgentMessageBusStore", "window:agent-taskboard", 4_000, 9L * 1024 * 1024, null, 50_000,
                "older day files under logs/bus/<project>/"),
        };
        var monitor = new ApiMemoryMonitor(new CapturingLogger(), new FakeTimeProvider(T0), Thresholds,
            () => Sample(8 * GiB), Consumers, (_, _) => Task.FromResult(true), boundedCaches: () => caches);
        await monitor.ObserveAsync(CancellationToken.None);

        var snapshot = monitor.Snapshot();

        Assert.Equal(caches, snapshot.BoundedCaches);
        var json = System.Text.Json.JsonSerializer.Serialize(snapshot,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"boundedCaches\":[{\"owner\":\"AttemptAuthorityService\",\"cache\":\"review-subjects\",\"entries\":120", json);
        Assert.Empty(NewMonitor(new CapturingLogger(), new FakeTimeProvider(T0), () => GiB, []).Snapshot().BoundedCaches);
    }

    [Fact]
    public void Snapshot_survives_a_failing_cache_reading()
    {
        var logger = new CapturingLogger();
        var monitor = new ApiMemoryMonitor(logger, new FakeTimeProvider(T0), Thresholds, () => Sample(GiB), Consumers,
            (_, _) => Task.FromResult(true), boundedCaches: () => throw new InvalidOperationException("census"));

        Assert.Empty(monitor.Snapshot().BoundedCaches);
    }

    private static ApiMemoryMonitor NewMonitor(CapturingLogger logger, FakeTimeProvider time, Func<long> used,
        List<ApiMemoryCrossing> sent)
        => new(logger, time, Thresholds, () => Sample(used()), Consumers, (crossing, _) =>
        {
            sent.Add(crossing);
            return Task.FromResult(true);
        });

    private static ApiMemorySample Sample(long used) => new(used, Limit, "cgroup", used - GiB, used, used + GiB);

    private static IReadOnlyList<ApiMemoryConsumer> Consumers() =>
    [
        new("TaskIndexCache", "_folderFacts", 4017, 300L * 1024 * 1024),
        new("GitService", "_shaRangeCache", 512, 64L * 1024 * 1024),
    ];

    private sealed class CapturingLogger : ILogger<ApiMemoryMonitor>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (_entries) return _entries.ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
