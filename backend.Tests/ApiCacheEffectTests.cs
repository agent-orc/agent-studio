using System.Text.Json;
using AgentStudio.Diagnostics;
using AgentStudio.TestRuns;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5414: two caches smaller than one pass over their data never returned a
/// stored value, and nobody saw it until a CPU profile. The memory monitor now
/// raises one finding for a cache that drops its values faster than it uses them.
/// </summary>
public sealed class ApiCacheEffectTests : IDisposable
{
    // clock-independent: a fixed start for the fake clock, not a comparison with the wall clock.
    private static readonly DateTimeOffset T0 = new(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "api-cache-effect-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); }
        catch { /* best-effort */ }
    }

    [Theory]
    [InlineData(1_000, 19.9, 11, 10, true)]
    [InlineData(999, 19.9, 11, 10, false)]
    [InlineData(1_000, 20.0, 11, 10, false)]
    [InlineData(1_000, 19.9, 10, 10, false)]
    [InlineData(1_000, 0.0, 0, 0, false)]
    [InlineData(0, null, 0, 10, false)]
    public void Without_effect_needs_enough_requests_few_hits_and_more_evictions_than_entries(
        long requests, double? hitRate, long evictions, long entries, bool expected)
        => Assert.Equal(expected, ApiMemoryPolicy.CacheIsWithoutEffect(
            new ApiCacheActivity(requests, hitRate, evictions, 60), entries));

    [Theory]
    [InlineData(40.1, true, true)]
    [InlineData(40.0, true, false)]
    [InlineData(90.0, false, false)]
    [InlineData(null, true, false)]
    public void Effect_again_needs_a_full_window_above_the_recovery_rate(double? hitRate, bool fullWindow, bool expected)
        => Assert.Equal(expected, ApiMemoryPolicy.CacheHasEffectAgain(
            new ApiCacheActivity(1_000, hitRate, 0, 60), fullWindow));

    [Fact]
    public async Task A_cache_smaller_than_one_pass_raises_exactly_one_finding_after_two_checks()
    {
        var world = new World(budgetEntries: 10);
        await world.Observe();

        world.ReadInOrder(requests: 1_000);
        await world.NextCheck();
        Assert.Empty(world.Sent);

        world.ReadInOrder(requests: 1_000);
        await world.NextCheck();
        var finding = Assert.Single(world.Sent);
        Assert.Equal(("Tests", "records", 10L, 10L), (finding.Owner, finding.Cache, finding.LimitBytes, finding.Entries));
        Assert.Equal((2_000L, 0.0, 1_990L, "the test source"),
            (finding.Requests, finding.HitRatePercent, finding.EvictionsPerHour, finding.OnMiss));
        Assert.StartsWith("api-memory-cache-without-effect level=warning owner=Tests cache=records budget=10 bytes",
            Assert.Single(world.Logger.Entries, entry => entry.Level == LogLevel.Warning).Message);

        for (var check = 0; check < 15; check++)
        {
            world.ReadInOrder(requests: 1_000);
            await world.NextCheck();
        }
        Assert.Single(world.Sent);
        Assert.Same(finding, Assert.Single(world.Monitor.Snapshot().CacheFindings));
    }

    [Fact]
    public async Task The_same_reads_with_room_for_one_pass_raise_nothing()
    {
        var world = new World(budgetEntries: 30);
        for (var check = 0; check < 15; check++)
        {
            world.ReadInOrder(requests: 1_000);
            await world.NextCheck();
        }
        Assert.Empty(world.Sent);
        Assert.Empty(world.Monitor.CacheFindings());
    }

    [Fact]
    public async Task Five_hundred_requests_per_hour_raise_nothing()
    {
        var world = new World(budgetEntries: 10);
        await world.Observe();
        for (var check = 0; check < 36; check++)
        {
            world.ReadInOrder(requests: check % 3 == 0 ? 42 : 41);
            await world.NextCheck();
        }
        Assert.Empty(world.Sent);
        var activity = Assert.Single(world.Monitor.Snapshot().BoundedCaches).LastHour!;
        Assert.InRange(activity.Requests, 490, 500);
        Assert.Equal(60, activity.WindowMinutes);
        Assert.Equal(activity.Requests, activity.EvictionsPerHour);
    }

    [Fact]
    public async Task A_cache_that_still_fills_after_the_start_raises_nothing()
    {
        var world = new World(budgetEntries: 100_000);
        for (var check = 0; check < 4; check++)
        {
            world.ReadNewKeys(requests: 5_000);
            await world.NextCheck();
        }
        Assert.Equal((0L, 20_000L, 0L), world.Counters);
        Assert.Empty(world.Sent);
    }

    [Fact]
    public async Task One_check_without_effect_between_two_good_ones_raises_nothing()
    {
        var world = new World(budgetEntries: 10);
        await world.Observe();
        world.ReadInOrder(requests: 1_000);
        await world.NextCheck();
        world.ReadOneKey(requests: 1_000);
        await world.NextCheck();
        await world.NextCheck();
        Assert.Empty(world.Sent);
    }

    [Fact]
    public async Task The_finding_ends_after_one_hour_above_forty_percent_and_can_return()
    {
        var world = await World.WithFinding();

        // An idle hour is no proof of an effect.
        for (var check = 0; check < 13; check++) await world.NextCheck();
        Assert.Null(Assert.Single(world.Monitor.Snapshot().BoundedCaches).LastHour!.HitRatePercent);
        Assert.Single(world.Monitor.CacheFindings());

        // 30 % is better, but not above the limit.
        for (var check = 0; check < 13; check++)
        {
            world.ReadOneKey(requests: 300);
            world.ReadNewKeys(requests: 700);
            await world.NextCheck();
        }
        Assert.Single(world.Monitor.CacheFindings());

        for (var check = 0; check < 12; check++)
        {
            world.ReadOneKey(requests: 500);
            world.ReadNewKeys(requests: 500);
            await world.NextCheck();
        }
        Assert.Empty(world.Monitor.CacheFindings());
        Assert.Empty(world.Monitor.Snapshot().CacheFindings);
        Assert.Contains(world.Logger.Entries, entry =>
            entry.Message == "api-memory-cache-without-effect-ended owner=Tests cache=records");

        for (var check = 0; check < 14; check++)
        {
            world.ReadInOrder(requests: 1_000);
            await world.NextCheck();
        }
        Assert.Equal(2, world.Sent.Count);
    }

    [Fact]
    public async Task A_finding_is_not_ended_by_a_good_start_shorter_than_one_hour()
    {
        var world = await World.WithFinding();
        for (var check = 0; check < 5; check++)
        {
            world.ReadOneKey(requests: 10_000);
            await world.NextCheck();
        }
        Assert.True(Assert.Single(world.Monitor.Snapshot().BoundedCaches).LastHour!.HitRatePercent > 90);
        Assert.Single(world.Monitor.CacheFindings());
    }

    [Fact]
    public async Task A_replaced_cache_restarts_its_counters_and_keeps_the_last_hour()
    {
        var world = new World(budgetEntries: 10);
        await world.Observe();
        world.ReadInOrder(requests: 1_500);
        await world.NextCheck();
        world.Replace(budgetEntries: 10);
        world.ReadInOrder(requests: 200);
        await world.NextCheck();

        Assert.Equal(1_700, Assert.Single(world.Monitor.Snapshot().BoundedCaches).LastHour!.Requests);
        Assert.Single(world.Sent);
    }

    [Fact]
    public async Task A_failed_reading_keeps_the_finding_and_a_cache_that_is_gone_for_an_hour_ends_it()
    {
        var world = await World.WithFinding();
        world.ReadingFails = true;
        await world.NextCheck();
        Assert.Single(world.Monitor.CacheFindings());

        world.ReadingFails = false;
        world.Hidden = true;
        await world.NextCheck();
        Assert.Single(world.Monitor.CacheFindings());
        for (var check = 0; check < 12; check++) await world.NextCheck();
        Assert.Empty(world.Monitor.CacheFindings());
    }

    [Fact]
    public async Task A_feed_event_that_could_not_be_appended_is_sent_on_the_next_reading()
    {
        var world = new World(budgetEntries: 10) { FeedAccepts = false };
        await world.Observe();
        for (var check = 0; check < 2; check++)
        {
            world.ReadInOrder(requests: 1_000);
            await world.NextCheck();
        }
        Assert.Equal((1, 0), (world.Attempts, world.Sent.Count));

        world.FeedAccepts = true;
        await world.Observe();
        await world.Observe();
        Assert.Equal((2, 1), (world.Attempts, world.Sent.Count));
    }

    [Fact]
    public async Task The_route_shape_carries_the_counters_and_null_for_a_cache_without_them()
    {
        var world = await World.WithFinding();
        world.Extra = new BoundedCacheReading("Tests", "uncounted", 5, 500, 100, null, "elsewhere");
        for (var check = 0; check < 3; check++) await world.NextCheck();

        var json = JsonSerializer.SerializeToElement(world.Monitor.Snapshot(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var counted = json.GetProperty("boundedCaches")[0];
        Assert.Equal((0L, 2_000L, 1_990L), (counted.GetProperty("hits").GetInt64(),
            counted.GetProperty("misses").GetInt64(), counted.GetProperty("evictions").GetInt64()));
        Assert.Equal(2_000, counted.GetProperty("lastHour").GetProperty("requests").GetInt64());
        Assert.Equal(0, counted.GetProperty("lastHour").GetProperty("hitRatePercent").GetDouble());
        Assert.Equal(1_990, counted.GetProperty("lastHour").GetProperty("evictionsPerHour").GetInt64());

        var uncounted = json.GetProperty("boundedCaches")[1];
        foreach (var field in new[] { "hits", "misses", "evictions", "lastHour" })
            Assert.Equal(JsonValueKind.Null, uncounted.GetProperty(field).ValueKind);

        var finding = Assert.Single(json.GetProperty("cacheFindings").EnumerateArray());
        Assert.Equal(("records", "the test source"),
            (finding.GetProperty("cache").GetString(), finding.GetProperty("onMiss").GetString()));
    }

    [Fact]
    public async Task The_feed_event_belongs_to_the_installation_and_names_the_numbers()
    {
        Directory.CreateDirectory(_workspace);
        var store = new AgentMessageBusStore();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _workspace }).Build();
        var bridge = new AgentMessageBusBridge(store, configuration, NullLogger<AgentMessageBusBridge>.Instance,
            new FakeTimeProvider(T0));

        // A long repository id must not make the message invalid.
        var cache = new string('r', 80) + ":commits";
        Assert.True(await bridge.EmitApiMemoryCacheWithoutEffectAsync(new ApiCacheFinding(T0, "Owner", cache,
            64L * 1024 * 1024, null, 2_100, 51_240, 0.4, 48_900, 60, "the file")));

        var message = Assert.Single(store.Recent(_workspace, null, 20), m => m.Topic == "api_memory_cache_without_effect");
        Assert.Null(message.Project);
        Assert.Equal("Warn", message.Severity);
        Assert.Equal($"Cache Owner.{cache} has no effect: 0.4 % hits over 51240 requests and 48900 evictions in 60 minutes, "
            + "with 2100 entries in a budget of 64 MiB.", message.Summary);
    }

    [Fact]
    public void The_caches_named_by_the_profile_and_the_shared_log_cache_report_their_counters()
    {
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var timelineCaches = timeline.BoundedCaches().ToArray();
        Assert.Equal(["logs", "derived"], timelineCaches.Select(reading => reading.Cache));
        var logs = timelineCaches[0];
        Assert.Equal((nameof(AppendOnlyLogCache), AppendOnlyLogCache.DefaultBudgetBytes), (logs.Owner, logs.LimitBytes));
        var pairs = new TestRunAncestryCache().BoundedCaches().ToArray();
        Assert.All(pairs.Prepend(logs), reading =>
            Assert.Equal((0L, 0L, 0L), (reading.Hits, reading.Misses, reading.Evictions)));
        Assert.Equal(["review-ancestry-pairs", "run-ancestry-pairs"], pairs.Select(reading => reading.Cache));
        Assert.All(pairs, reading => Assert.Equal(nameof(TestRunService), reading.Owner));
        Assert.Equal(16L * 1024 * 1024, pairs.Sum(reading => reading.LimitBytes));
        Assert.True(typeof(IBoundedCacheOwner).IsAssignableFrom(typeof(TestRunService)));
        Assert.True(typeof(IBoundedCacheOwner).IsAssignableFrom(typeof(GitService)));
    }

    /// <summary>A real cache of one-byte values, read by a monitor on a test clock.</summary>
    internal sealed class World
    {
        private const int Keys = 20;
        private ByteBudgetLruCache<string> _cache;
        private int _next;
        private int _fresh;

        public World(int budgetEntries)
        {
            _cache = new ByteBudgetLruCache<string>(budgetEntries);
            Monitor = new ApiMemoryMonitor(Logger, Clock, ApiMemoryThresholds.Default,
                () => new ApiMemorySample(1, 100, "cgroup", 1, 1, null), () => [], (_, _) => Task.FromResult(true),
                boundedCaches: Read,
                notifyCache: (finding, _) =>
                {
                    Attempts++;
                    if (FeedAccepts) Sent.Add(finding);
                    return Task.FromResult(FeedAccepts);
                });
        }

        public FakeTimeProvider Clock { get; } = new(T0);
        public CapturingLogger Logger { get; } = new();
        public ApiMemoryMonitor Monitor { get; }
        public List<ApiCacheFinding> Sent { get; } = [];
        public int Attempts { get; private set; }
        public bool FeedAccepts { get; set; } = true;
        public bool ReadingFails { get; set; }
        public bool Hidden { get; set; }
        public BoundedCacheReading? Extra { get; set; }
        public (long, long, long) Counters
        {
            get { var usage = _cache.Usage(); return (usage.Hits, usage.Misses, usage.Evictions); }
        }

        public static async Task<World> WithFinding()
        {
            var world = new World(budgetEntries: 10);
            await world.Observe();
            for (var check = 0; check < 2; check++)
            {
                world.ReadInOrder(requests: 1_000);
                await world.NextCheck();
            }
            Assert.Single(world.Monitor.CacheFindings());
            return world;
        }

        public void ReadInOrder(int requests)
        {
            for (var i = 0; i < requests; i++) Get("key-" + _next++ % Keys);
        }

        public void ReadNewKeys(int requests)
        {
            for (var i = 0; i < requests; i++) Get("fresh-" + _fresh++);
        }

        public void ReadOneKey(int requests)
        {
            for (var i = 0; i < requests; i++) Get("one");
        }

        public void Replace(int budgetEntries) => _cache = new ByteBudgetLruCache<string>(budgetEntries);

        public Task Observe() => Monitor.ObserveAsync(CancellationToken.None);

        public Task NextCheck()
        {
            Clock.Advance(ApiMemoryPolicy.CacheCheckInterval);
            return Observe();
        }

        private void Get(string key)
        {
            if (!_cache.TryGet(key, static _ => true, out _)) _cache.Set(key, key, 1);
        }

        private IReadOnlyList<BoundedCacheReading> Read()
        {
            if (ReadingFails) throw new InvalidOperationException("reading failed");
            var readings = new List<BoundedCacheReading>();
            if (!Hidden) readings.Add(BoundedCacheReading.Of("Tests", "records", _cache, "the test source"));
            if (Extra is not null) readings.Add(Extra);
            return readings;
        }
    }

    internal sealed class CapturingLogger : ILogger<ApiMemoryMonitor>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
