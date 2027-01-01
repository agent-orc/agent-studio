using AgentStudio.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class ApiLatencyStoreTests(ITestOutputHelper output)
{
    internal static readonly DateTimeOffset Start = new(2026, 12, 10, 18, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Percentiles_stay_in_the_exact_rank_buckets_and_maximum_is_measured()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new ApiLatencyStore(clock, new());
        var route = new RouteDefinition("GET", "/api/test/{id}");
        var durations = Enumerable.Range(1, 100).Select(n => n <= 90 ? n * 1.1 : n * 42.07).ToArray();
        foreach (var duration in durations.Reverse())
        {
            store.Record(route, duration);
            clock.Advance(TimeSpan.FromSeconds(4));
        }

        var (hour, day) = store.Read(clock.GetUtcNow());
        var result = Assert.Single(hour);
        Assert.Equal(result, Assert.Single(day));
        Assert.Equal(100, result.Count);
        Assert.Equal(durations.Max(), result.MaxMs);
        Assert.InRange(result.P50Ms, durations[49], 100);
        Assert.InRange(result.P95Ms, durations[94], 5000);
    }

    [Fact]
    public void Six_hundred_routes_across_every_minute_fit_under_twenty_megabytes()
    {
        var clock = new FakeTimeProvider(Start);
        var before = GC.GetAllocatedBytesForCurrentThread();
        RouteDefinition[] routes =
        [
            ApiLatencyOptions.BoardRead, ApiLatencyOptions.CardMove,
            .. Enumerable.Range(0, 598).Select(n => new RouteDefinition("GET", $"/api/test-{n}/{{id}}")),
        ];
        var store = new ApiLatencyStore(clock, new());
        for (var minute = 0; minute < 1440; minute++)
        {
            foreach (var route in routes) store.Record(route, 10);
            store.Record(ApiLatencyStore.Unmatched, 3);
            if (minute < 1439) clock.Advance(TimeSpan.FromMinutes(1));
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var (hour, day) = store.Read(clock.GetUtcNow());
        Assert.Equal(502, day.Length);
        Assert.Equal(600L * 1440 + 1440, day.Sum(row => row.Count));
        Assert.Equal(100L * 1440, day[0].Count);
        Assert.Equal("other", day[0].Route);
        Assert.Equal(100L * 60, hour[0].Count);
        Assert.Equal(1440, Assert.Single(day, row => row.Route == "unmatched").Count);
        output.WriteLine($"Dense 24-hour fixture allocated {allocated:N0} bytes.");
        Assert.True(allocated < 20_000_000, $"The fixture allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void Bucket_overflow_preserves_counts_and_is_removed_when_the_ring_wraps()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new ApiLatencyStore(clock, new());
        var route = ApiLatencyOptions.BoardRead;
        for (var i = 0; i < 2048; i++) store.Record(route, 17);
        Assert.Equal(2048, Assert.Single(store.Read(clock.GetUtcNow()).LastHour).Count);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Empty(store.Read(clock.GetUtcNow()).LastHour);
        Assert.Equal(2048, Assert.Single(store.Read(clock.GetUtcNow()).Last24Hours).Count);
        clock.Advance(TimeSpan.FromMinutes(1379));
        store.Record(route, 20);
        clock.Advance(TimeSpan.FromMinutes(1));
        store.Record(route, 63);
        var sample = Assert.Single(store.Read(clock.GetUtcNow()).Last24Hours);
        Assert.Equal((2L, 63.0, 63.0), (sample.Count, sample.P95Ms, sample.MaxMs));

        clock.Advance(TimeSpan.FromDays(2));
        Assert.Empty(store.Read(clock.GetUtcNow()).Last24Hours);
        store.Record(route, 41);
        Assert.Equal(1, Assert.Single(store.Read(clock.GetUtcNow()).Last24Hours).Count);
    }
}
