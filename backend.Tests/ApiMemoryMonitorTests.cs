using AgentStudio.Diagnostics;
using System.Text.Json;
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
/// AGT-4797: on 7 December 2026 the API held 11.3 GiB with 2.24 GB of live
/// objects because it allocated 1.1 to 1.75 GiB/s and ran a gen2 collection
/// about every 5 s. The monitor also reports allocation rate, gen2 frequency
/// and GC pause share over five minutes and warns once when they stay high.
/// </summary>
public sealed class ApiMemoryMonitorTests : IDisposable
{
    // clock-independent: a fixed start for the fake clock, not a comparison with the wall clock.
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 21, 57, 25, TimeSpan.Zero);
    private const long GiB = 1024L * 1024 * 1024;
    private const long Limit = 20 * GiB;
    private const long MiB = 1024L * 1024;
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

        var limit = AgentStudio.Gates.GateHostMemory.ReadProcessLimit(path => files.GetValueOrDefault(path) ?? []);

        Assert.Equal((20 * GiB, (long?)(16 * GiB)), limit);
        Assert.Null(AgentStudio.Gates.GateHostMemory.ReadProcessLimit(_ => []));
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

    // ---- Churn (AGT-4797) -----------------------------------------------------

    [Fact]
    public void Churn_is_the_difference_of_the_running_totals_over_the_time_between_readings()
    {
        var earlier = Sample(8 * GiB) with { TotalAllocatedBytes = 10 * GiB, Gen2Collections = 40, GcPauseTotal = TimeSpan.FromSeconds(20) };
        var later = earlier with { TotalAllocatedBytes = 10 * GiB + 300 * 1200 * MiB, Gen2Collections = 100, GcPauseTotal = TimeSpan.FromSeconds(50) };

        var churn = ApiMemoryPolicy.Churn(T0, earlier, T0.AddMinutes(5), later);

        Assert.Equal(1200 * MiB, churn!.AllocationBytesPerSecond);
        Assert.Equal(12.0, churn.Gen2PerMinute);
        Assert.Equal(10.0, churn.GcPausePercent);
        Assert.Equal(300.0, churn.WindowSeconds);
        Assert.Null(ApiMemoryPolicy.Churn(T0, earlier, T0, later));
    }

    [Theory]
    [InlineData(300, 1200, 12.0, "allocation,gen2")] // the 7 December incident
    [InlineData(300, 501, 0.0, "allocation")]
    [InlineData(300, 500, 2.0, "")] // at a limit is not above it
    [InlineData(300, 100, 2.5, "gen2")]
    [InlineData(285, 1200, 12.0, "")] // the readings do not cover five minutes yet
    public void Churn_reasons_need_a_full_window_above_a_limit(
        double windowSeconds, int allocMiBPerSecond, double gen2PerMinute, string expected)
    {
        var churn = new ApiMemoryChurn(allocMiBPerSecond * MiB, gen2PerMinute, 0, windowSeconds);
        Assert.Equal(expected, string.Join(',', ApiMemoryPolicy.ChurnReasons(churn, Thresholds)));
    }

    [Fact]
    public void A_churn_limit_of_zero_turns_that_warning_off()
    {
        var thresholds = Thresholds with { AllocationWarningBytesPerSecond = 0, Gen2WarningInterval = TimeSpan.Zero };
        Assert.Empty(ApiMemoryPolicy.ChurnReasons(new ApiMemoryChurn(5000 * MiB, 30, 50, 300), thresholds));
        Assert.False(ApiMemoryPolicy.ChurnStillRaised(new ApiMemoryChurn(5000 * MiB, 30, 50, 300), thresholds));
    }

    [Theory]
    [InlineData(400, 0.0, true)] // 80 % of 500 MiB/s
    [InlineData(399, 1.6, true)] // 80 % of two per minute
    [InlineData(399, 1.5, false)]
    public void A_raised_churn_warning_stays_until_both_averages_fell_below_eighty_percent(
        int allocMiBPerSecond, double gen2PerMinute, bool raised)
        => Assert.Equal(raised, ApiMemoryPolicy.ChurnStillRaised(
            new ApiMemoryChurn(allocMiBPerSecond * MiB, gen2PerMinute, 0, 300), Thresholds));

    [Fact]
    public async Task Sustained_churn_warns_once_after_five_minutes_with_one_feed_event_and_rearms_after_it_fell()
    {
        var clock = new FakeTimeProvider(T0);
        var churn = new ChurnFeed(clock);
        var logger = new CapturingLogger();
        var sent = new List<ApiMemoryChurnCrossing>();
        var monitor = new ApiMemoryMonitor(logger, clock, Thresholds, churn.Next, Consumers,
            (_, _) => Task.FromResult(true), (crossing, _) =>
            {
                sent.Add(crossing);
                return Task.FromResult(true);
            });

        // 7 December: 1.2 GiB/s and a gen2 collection every 5 s, read every 15 s.
        churn.AllocPerSecond = 1229 * MiB;
        churn.Gen2EveryReading = 3;
        churn.PausePerReading = TimeSpan.FromSeconds(1.5);
        for (var reading = 0; reading < 20; reading++) await Step(monitor, clock);
        Assert.Empty(sent);
        Assert.Equal(ApiMemoryPolicy.Ok, monitor.Snapshot().ChurnStatus);

        await Step(monitor, clock); // the readings now cover five minutes
        var crossing = Assert.Single(sent);
        Assert.Equal(["allocation", "gen2"], crossing.Reasons);
        Assert.Equal(1229 * MiB, crossing.AllocationBytesPerSecond);
        Assert.Equal(12.0, crossing.Gen2PerMinute);
        Assert.Equal(10.0, crossing.GcPausePercent);
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.StartsWith("api-memory-churn level=warning reasons=allocation,gen2 allocMiBPerSecond=1229 gen2PerMinute=12", warning.Message);

        var snapshot = monitor.Snapshot();
        Assert.Equal(ApiMemoryPolicy.Warning, snapshot.ChurnStatus);
        Assert.Equal(ApiMemoryPolicy.Ok, snapshot.Status);
        Assert.Equal(1229 * MiB, snapshot.AllocationBytesPerSecond);
        Assert.Equal(12.0, snapshot.Gen2PerMinute);
        Assert.Equal(300.0, snapshot.ChurnWindowSeconds);
        Assert.Same(crossing, snapshot.LastChurnCrossing);

        // Still high: the same episode.
        for (var reading = 0; reading < 10; reading++) await Step(monitor, clock);
        Assert.Single(sent);

        // The fixes land: 200 MiB/s and a gen2 collection a minute. The five-minute
        // average falls below 80 % of both limits within the window, then re-arms.
        churn.AllocPerSecond = 200 * MiB;
        churn.Gen2EveryReading = 0;
        churn.PausePerReading = TimeSpan.Zero;
        for (var reading = 0; reading < 21; reading++) await Step(monitor, clock);
        Assert.Contains(logger.Entries, entry => entry.Message.StartsWith("api-memory-churn-recovered", StringComparison.Ordinal));
        Assert.Equal(ApiMemoryPolicy.Ok, monitor.Snapshot().ChurnStatus);
        Assert.Same(crossing, monitor.Snapshot().LastChurnCrossing);

        churn.AllocPerSecond = 1229 * MiB;
        for (var reading = 0; reading < 21; reading++) await Step(monitor, clock);
        Assert.Equal(2, sent.Count);
        Assert.Equal(["allocation"], sent[1].Reasons);
    }

    [Fact]
    public async Task A_one_minute_burst_does_not_warn_because_the_average_spans_five_minutes()
    {
        var clock = new FakeTimeProvider(T0);
        var churn = new ChurnFeed(clock) { AllocPerSecond = 100 * MiB };
        var sent = new List<ApiMemoryChurnCrossing>();
        var monitor = new ApiMemoryMonitor(new CapturingLogger(), clock, Thresholds, churn.Next, Consumers,
            (_, _) => Task.FromResult(true), (crossing, _) =>
            {
                sent.Add(crossing);
                return Task.FromResult(true);
            });

        for (var reading = 0; reading < 30; reading++)
        {
            // One minute at 1.5 GiB/s with a gen2 collection per reading (a board rebuild, a gcdump).
            var burst = reading is >= 21 and < 25;
            churn.AllocPerSecond = burst ? 1536 * MiB : 100 * MiB;
            churn.Gen2EveryReading = burst ? 1 : 0;
            await Step(monitor, clock);
        }

        Assert.Empty(sent);
        Assert.Null(monitor.Snapshot().LastChurnCrossing);
        Assert.InRange(monitor.Snapshot().AllocationBytesPerSecond!.Value, 300 * MiB, 500 * MiB);
    }

    [Fact]
    public async Task A_churn_feed_event_that_could_not_be_appended_is_sent_on_the_next_reading()
    {
        var clock = new FakeTimeProvider(T0);
        var churn = new ChurnFeed(clock) { AllocPerSecond = 1024 * MiB };
        var attempts = 0;
        var monitor = new ApiMemoryMonitor(new CapturingLogger(), clock, Thresholds, churn.Next, Consumers,
            (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(++attempts > 1));

        for (var reading = 0; reading < 21; reading++) await Step(monitor, clock);
        Assert.Equal(1, attempts);
        await Step(monitor, clock);
        Assert.Equal(2, attempts);
        await Step(monitor, clock);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task The_endpoint_shape_carries_the_churn_fields_and_their_limits()
    {
        var clock = new FakeTimeProvider(T0);
        var churn = new ChurnFeed(clock) { AllocPerSecond = 64 * MiB };
        var monitor = new ApiMemoryMonitor(new CapturingLogger(), clock, Thresholds, churn.Next, Consumers,
            (_, _) => Task.FromResult(true));

        var unread = JsonSerializer.SerializeToElement(monitor.Snapshot(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(JsonValueKind.Null, unread.GetProperty("allocationBytesPerSecond").ValueKind);

        await Step(monitor, clock);
        await Step(monitor, clock);
        var json = JsonSerializer.SerializeToElement(monitor.Snapshot(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal("ok", json.GetProperty("churnStatus").GetString());
        Assert.Equal(64 * MiB, json.GetProperty("allocationBytesPerSecond").GetDouble());
        Assert.Equal(0, json.GetProperty("gen2PerMinute").GetDouble());
        Assert.Equal(0, json.GetProperty("gcPausePercent").GetDouble());
        Assert.Equal(15, json.GetProperty("churnWindowSeconds").GetDouble());
        Assert.Equal(5, json.GetProperty("churnWindowMinutes").GetInt32());
        Assert.Equal(500 * MiB, json.GetProperty("allocationWarningBytesPerSecond").GetInt64());
        Assert.Equal(30, json.GetProperty("gen2WarningIntervalSeconds").GetInt32());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("lastChurnCrossing").ValueKind);
    }

    [Fact]
    public void Churn_limits_come_from_configuration_and_a_misread_limit_stops_the_start()
    {
        Assert.Equal(Thresholds, ApiMemoryThresholds.FromConfiguration(Config(new())));

        var configured = ApiMemoryThresholds.FromConfiguration(Config(new()
        {
            [ApiMemoryThresholds.AllocationWarningKey] = "800",
            [ApiMemoryThresholds.Gen2WarningIntervalKey] = "0",
            [ApiMemoryThresholds.ChurnWindowKey] = "10",
        }));
        Assert.Equal(800 * MiB, configured.AllocationWarningBytesPerSecond);
        Assert.Equal(0, configured.Gen2WarningPerMinute);
        Assert.Equal(TimeSpan.FromMinutes(10), configured.ChurnWindow);
        Assert.Equal(Thresholds.WarningPercent, configured.WarningPercent);

        Assert.Throws<InvalidDataException>(() => ApiMemoryThresholds.FromConfiguration(
            Config(new() { [ApiMemoryThresholds.AllocationWarningKey] = "0.5" })));
        Assert.Throws<InvalidDataException>(() => ApiMemoryThresholds.FromConfiguration(
            Config(new() { [ApiMemoryThresholds.ChurnWindowKey] = "0" })));
    }

    [Fact]
    public async Task The_churn_feed_event_belongs_to_the_installation_and_names_the_rates()
    {
        Directory.CreateDirectory(_workspace);
        var store = new AgentMessageBusStore();
        var bridge = new AgentMessageBusBridge(store, Config(new() { ["TaskRepository"] = _workspace }),
            NullLogger<AgentMessageBusBridge>.Instance, new FakeTimeProvider(T0));

        Assert.True(await bridge.EmitApiMemoryChurnAsync(new ApiMemoryChurnCrossing(
            T0, 1229 * MiB, 12, 10.2, 300, ["allocation", "gen2"], 4 * GiB, 10 * GiB)));

        var message = Assert.Single(store.Recent(_workspace, null, 20), m => m.Topic == "api_memory_churn");
        Assert.Null(message.Project);
        Assert.Equal("Warn", message.Severity);
        Assert.Equal("Studio API memory churn over 5 minutes: 1229 MiB allocated per second, 12 gen2 collections per minute, 10.2 % of the time in GC pauses.",
            message.Summary);
        Assert.Contains("installation", message.Tags!);
        Assert.Contains("churn:gen2", message.Tags!);
    }

    [Fact]
    public void A_process_reading_carries_the_running_gc_totals()
    {
        // Other tests allocate and collect in parallel, and the imprecise allocation total also counts the
        // unused part of every thread's allocation context. Each reading is therefore bracketed by the
        // same process-wide running totals, which only grow, instead of expecting an exact growth.
        GC.KeepAlive(new byte[1024 * 1024]);
        var allocatedFloor = GC.GetTotalAllocatedBytes(precise: false);
        var gen2Floor = GC.CollectionCount(2);
        var pauseFloor = GC.GetTotalPauseDuration();
        var before = ApiMemoryMonitor.ReadSample();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        var after = ApiMemoryMonitor.ReadSample();
        var allocatedCeiling = GC.GetTotalAllocatedBytes(precise: false);
        var gen2Ceiling = GC.CollectionCount(2);
        var pauseCeiling = GC.GetTotalPauseDuration();

        Assert.InRange(before.TotalAllocatedBytes, allocatedFloor, after.TotalAllocatedBytes);
        Assert.InRange(after.TotalAllocatedBytes, before.TotalAllocatedBytes, allocatedCeiling);
        Assert.True(after.TotalAllocatedBytes >= 1024 * 1024);
        Assert.InRange(before.Gen2Collections, gen2Floor, after.Gen2Collections - 1);
        Assert.InRange(after.Gen2Collections, before.Gen2Collections + 1, gen2Ceiling);
        Assert.InRange(before.GcPauseTotal, pauseFloor, after.GcPauseTotal);
        Assert.InRange(after.GcPauseTotal, before.GcPauseTotal, pauseCeiling);
    }

    private static async Task Step(ApiMemoryMonitor monitor, FakeTimeProvider clock)
    {
        clock.Advance(Thresholds.Interval);
        await monitor.ObserveAsync(CancellationToken.None);
    }

    private static IConfiguration Config(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    /// <summary>Running GC totals that grow by the set rates between readings of the fake clock.</summary>
    private sealed class ChurnFeed(FakeTimeProvider clock)
    {
        private DateTimeOffset? _lastAt;
        private long _allocated;
        private int _gen2;
        private TimeSpan _pause;

        public long AllocPerSecond { get; set; }
        public int Gen2EveryReading { get; set; }
        public TimeSpan PausePerReading { get; set; }

        public ApiMemorySample Next()
        {
            var now = clock.GetUtcNow();
            if (_lastAt is { } last)
            {
                _allocated += (long)(AllocPerSecond * (now - last).TotalSeconds);
                _gen2 += Gen2EveryReading;
                _pause += PausePerReading;
            }
            _lastAt = now;
            return Sample(4 * GiB) with { TotalAllocatedBytes = _allocated, Gen2Collections = _gen2, GcPauseTotal = _pause };
        }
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
