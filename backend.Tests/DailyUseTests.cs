using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class DailyUseTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "daily-use-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private string Daily => Path.Combine(_root, "daily-use");
    private RunTimeStore Attempts => new(Path.Combine(_root, "run-time"));
    private DailyUseStore Restart() => new(Daily, new AtomicJsonFileWriter());
    private HostTelemetryStore Telemetry(TimeProvider clock) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build(),
        NullLogger<HostTelemetryStore>.Instance, clock);

    private static HostTelemetrySample Point(DateTime at, double cpu)
        => new(at, cpu, 4, 3, 2, 8L << 30, 16L << 30, 0, 0, 0, 0, 8, 1);

    private static RunTimeBreakdown Run(string id, string host, string kind = "coding") => new()
    {
        AttemptId = id, Host = host, Kind = kind, TaskKey = "AGT-1", WatchPath = "/project",
        StartedAt = Start, ComputedAt = Start, WallSeconds = 120, CpuSeconds = 240,
        MemoryPeakBytes = 1L << 30, MeasurementMethod = "cgroup",
    };

    private static readonly IReadOnlyList<ServerMachine> Machines = ServerMachines.Join(
        [new ServerSource("node-a", "Builder", ServerSources.Coding, Start) { RunnerId = "one", Keys = ["kernel:shared"] },
         new ServerSource("node-b", "Builder", ServerSources.Coding, Start) { RunnerId = "two", Keys = ["kernel:shared"] }],
        new Dictionary<string, string>());

    [Fact]
    public void Twenty_days_survive_compaction_replay_and_a_late_run()
    {
        var clock = new FakeTimeProvider(Start);
        var telemetry = Telemetry(clock);
        var runs = Attempts;
        var store = Restart();
        var collector = new DailyUseCollector(telemetry, runs, store);
        for (var i = 0; i < 20; i++)
        {
            telemetry.Append("one", Point(clock.GetUtcNow().UtcDateTime, i));
            clock.Advance(TimeSpan.FromDays(1));
            collector.Refresh(clock.GetUtcNow().UtcDateTime, Machines);
        }
        Assert.DoesNotContain(telemetry.History("one"), sample => sample.Timestamp == Start);
        Assert.Equal(20, Restart().Snapshot().Count);
        var late = Run("first", "two");
        runs.Append(late);
        var restarted = new DailyUseCollector(Telemetry(clock), Attempts, Restart());
        restarted.Refresh(Start.AddDays(20), Machines);
        var first = Path.Combine(Daily, "2026-01-01.json");
        var saved = File.ReadAllText(first);
        restarted.Refresh(Start.AddDays(20), Machines);
        Assert.Equal(saved, File.ReadAllText(first));
        var row = Assert.Single(Restart().Snapshot()[DateOnly.FromDateTime(Start)].Rows);
        Assert.Equal(0d, row.Host!.CpuMean);
        Assert.Equal(1, Assert.Single(row.Runs).Total);

        runs.Append(late with { CpuSeconds = 120, ComputedAt = Start.AddDays(21) });
        restarted.Refresh(Start.AddDays(21), Machines);
        Assert.Equal(1, Assert.Single(Assert.Single(Restart().Snapshot()[DateOnly.FromDateTime(Start)].Rows).Runs).Cores!.Median);
    }

    [Fact]
    public void Backfill_joins_runners_skips_gaps_and_retries_an_interrupted_publication()
    {
        var clock = new FakeTimeProvider(Start);
        var telemetry = Telemetry(clock);
        for (var i = 0; i < 72; i++)
        {
            var time = clock.GetUtcNow().UtcDateTime;
            telemetry.Append("one", Point(time, i));
            telemetry.Append("two", Point(time, 90));
            clock.Advance(TimeSpan.FromMinutes(5));
        }
        var runs = Attempts;
        runs.AppendMany([Run("a", "one"), Run("b", "two") with
            { CpuSeconds = 120, MemoryPeakBytes = 3L << 30, MeasurementMethod = "process-tree" },
            Run("c", "node-b", "review"), Run("d", "one") with
            { CpuSeconds = null, MemoryPeakBytes = null, MeasurementMethod = null },
            Run("e", "orphan") with { StartedAt = Start.AddDays(2) }]);
        var now = Start.AddDays(3);
        var interrupted = new DailyUseStore(Daily, new FailSecond());
        Assert.Throws<IOException>(() => new DailyUseCollector(telemetry, runs, interrupted).Refresh(now, Machines));
        Assert.Single(Restart().Snapshot());
        new DailyUseCollector(telemetry, runs, Restart()).Refresh(now, Machines);
        var complete = new DailyUseStore(Path.Combine(_root, "complete"), new AtomicJsonFileWriter());
        new DailyUseCollector(telemetry, runs, complete).Refresh(now, Machines);
        var days = Restart().Snapshot();
        Assert.Equal(JsonSerializer.Serialize(complete.Snapshot().OrderBy(pair => pair.Key)),
            JsonSerializer.Serialize(days.OrderBy(pair => pair.Key)));
        Assert.False(days.ContainsKey(new(2026, 1, 2)));
        Assert.Equal("orphan", Assert.Single(days[new(2026, 1, 3)].Rows).Machine.Name);
        var row = Assert.Single(days[new(2026, 1, 1)].Rows);
        Assert.Equal(6, row.Host!.Hours);
        Assert.Equal(35.5, row.Host.CpuMean);
        Assert.Equal(68, row.Host.CpuP95);
        Assert.Equal(71, row.Host.CpuMax);
        Assert.Equal(2, row.Host.SlotsMax);
        var coding = row.Runs.Single(run => run.Kind == "coding");
        Assert.Equal((3, 2, 1, 1), (coding.Total, coding.Measured, coding.Cgroup, coding.ProcessTree));
        Assert.Equal(new DailyRunValues(2, 1.5, 2, 2), coding.Cores);
        Assert.Equal(new DailyRunValues(2, 2L << 30, 3L << 30, 3L << 30), coding.PeakBytes);
        Assert.Equal(1, row.Runs.Single(run => run.Kind == "review").Total);
    }

    [Fact]
    public void Staggered_slot_readings_share_one_total_until_the_next_report_is_overdue()
    {
        var host = DailyUse.Host([
            new("one", true, Point(Start, 22)),
            new("two", true, Point(Start.AddSeconds(3), 22)),
            new("one", true, Point(Start.AddSeconds(30), 22)),
            new("two", true, Point(Start.AddSeconds(33), 22)),
            new("two", true, Point(Start.AddSeconds(61), 22)),
        ]);
        Assert.True(host.SlotsMax >= host.SlotsMean);
        Assert.Equal(2, host.SlotsMax);
        Assert.Equal(1.6, host.SlotsMean);
    }

    [Fact]
    public void A_warm_inventory_joins_saved_runner_rows_and_replays_unchanged_runs_after_restart()
    {
        var telemetry = Telemetry(new FakeTimeProvider(Start));
        telemetry.Append("one", Point(Start, 22));
        telemetry.Append("two", Point(Start.AddSeconds(3), 22));
        var runs = Attempts;
        runs.AppendMany([Run("a", "one"), Run("b", "two") with { CpuSeconds = 120 }]);
        var now = Start.AddDays(1);
        new DailyUseCollector(telemetry, runs, Restart()).Refresh(now, []);
        Assert.Equal(2, Assert.Single(Restart().Snapshot()).Value.Rows.Length);

        var collector = new DailyUseCollector(telemetry, runs, Restart());
        collector.Refresh(now, []);
        collector.Refresh(now.AddMinutes(15), Machines);
        var day = Assert.Single(Restart().Snapshot()).Value;
        var row = Assert.Single(day.Rows);
        Assert.Equal("node-a", row.Machine.Id);
        Assert.Equal(2, row.Host!.SlotsMax);
        var coding = Assert.Single(row.Runs);
        Assert.Equal(2, coding.Total);
        Assert.Equal(1.5, coding.Cores!.Median);
        new DailyUseCollector(telemetry, runs, Restart()).Refresh(now, Machines);
        Assert.Equal(JsonSerializer.Serialize(day), JsonSerializer.Serialize(Assert.Single(Restart().Snapshot()).Value));
    }

    [Theory]
    [InlineData(3, 3, 8)] // Compaction reduces the slot peak.
    [InlineData(3, 1, 12)] // Compaction reduces the memory peak.
    [InlineData(14, 1, 8)] // Only the final interval survives.
    [InlineData(16, 1, 8)] // Both series have expired for this day.
    public void Regrouping_preserves_saved_coverage_and_peaks_after_compaction(int daysLater, int slots, long memoryGiB)
    {
        var clock = new FakeTimeProvider(Start);
        var telemetry = Telemetry(clock);
        telemetry.Append("two", Point(Start, 88) with { ActiveSlots = slots, MemoryUsedBytes = memoryGiB << 30 });
        clock.Advance(TimeSpan.FromMinutes(1));
        telemetry.Append("two", Point(Start.AddMinutes(1), 88));
        clock.Advance(TimeSpan.FromHours(23) - TimeSpan.FromMinutes(1));
        telemetry.Append("two", Point(clock.GetUtcNow().UtcDateTime, 12));
        telemetry.Append("one", Point(clock.GetUtcNow().UtcDateTime, 12));
        var runs = Attempts;
        runs.AppendMany([Run("a", "one"), Run("b", "two")]);
        var day = DateOnly.FromDateTime(Start);
        var partialInventory = new[] { Machines[0] with { Sources = [Machines[0].Sources[0]] } };
        new DailyUseCollector(telemetry, runs, Restart()).Refresh(Start.AddDays(1), partialInventory);
        var saved = Restart().Snapshot()[day].Rows.Single(row => row.Machine.Id != "node-a").Host!;
        Assert.Equal(0.17, saved.Hours);
        Assert.Equal(88, saved.CpuMax);

        clock.Advance(TimeSpan.FromDays(daysLater));
        var now = clock.GetUtcNow().UtcDateTime;
        telemetry.Append("one", Point(now, 10));
        telemetry.Append("two", Point(now, 10));
        new DailyUseCollector(Telemetry(clock), runs, Restart()).Refresh(now, Machines);
        var joined = Assert.Single(Restart().Snapshot()[day].Rows);
        Assert.Equal("node-a", joined.Machine.Id);
        Assert.Equal(saved, joined.Host);
        Assert.Equal(2, Assert.Single(joined.Runs).Total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Regrouping_keeps_each_saved_peak_when_equal_coverage_replay_loses_one(bool reverse)
    {
        var day = DateOnly.FromDateTime(Start);
        var machine = new DailyHostUse(0.08, 20, 20, 20, 4, 800, 800, 1, 1);
        DailyUseRow[] rows =
        [
            new(day, new("one", "First"), new(0.08, 90, 90, 90, 6, 500, 500, 1, 1), []),
            new(day, new("two", "Second"), new(0.08, null, null, null, null, null, null, 3, 3), []),
            new(day, new("node-a", "Builder"), machine, []),
        ];
        if (reverse) Array.Reverse(rows);
        Restart().Save(day, new(null, rows));

        var telemetry = Telemetry(new FakeTimeProvider(Start));
        telemetry.Append("one", Point(Start, 20) with { MemoryUsedBytes = 800, ActiveSlots = 3 });
        var now = Start.AddDays(1);
        new DailyUseCollector(telemetry, Attempts, Restart()).Refresh(now, Machines);
        var document = Restart().Snapshot()[day];
        var joined = Assert.Single(document.Rows);
        Assert.Equal("node-a", joined.Machine.Id);
        Assert.Equal(machine with { CpuMax = 90, SlotsMax = 3 }, joined.Host);
        Assert.True(joined.Host!.CpuMean <= joined.Host.CpuMax);
        Assert.True(joined.Host.CpuP95 <= joined.Host.CpuMax);
        Assert.True(joined.Host.MemoryMeanBytes <= joined.Host.MemoryMaxBytes);
        Assert.True(joined.Host.SlotsMean <= joined.Host.SlotsMax);

        new DailyUseCollector(telemetry, Attempts, Restart()).Refresh(now, Machines);
        Assert.Equal(JsonSerializer.Serialize(document), JsonSerializer.Serialize(Restart().Snapshot()[day]));
    }

    [Theory]
    [InlineData(6, 6)]
    [InlineData(6, 4)]
    public void Regrouping_uses_coverage_then_ordinal_runner_id_when_the_machine_has_less_history(
        double firstHours, double secondHours)
    {
        var day = DateOnly.FromDateTime(Start);
        var first = new DailyHostUse(firstHours, 30, 40, 50, 2, 400, 500, 1, 2);
        Restart().Save(day, new(null, [
            new(day, new("two", "Second"), new(secondHours, 20, 30, 40, 3, 700, 900, 2, 3), []),
            new(day, new("one", "First"), first, []),
            new(day, new("node-a", "Builder"), new(1, 10, 10, 10, 1, 300, 300, 4, 4), []),
        ]));

        new DailyUseCollector(Telemetry(new FakeTimeProvider(Start)), Attempts, Restart())
            .Refresh(Start.AddDays(1), Machines);
        var joined = Assert.Single(Restart().Snapshot()[day].Rows);
        Assert.Equal(first with { MemoryMaxBytes = 900, SlotsMax = 4 }, joined.Host);
    }

    [Fact]
    public void Readings_cross_interval_boundaries_but_expire_after_thirty_seconds()
    {
        var host = DailyUse.Host([
            new("two", true, Point(Start.AddMinutes(5), 22)),
            new("one", true, Point(Start.AddMinutes(4.5), 22)),
            new("two", true, Point(Start.AddMinutes(5).AddSeconds(1), 22)),
        ]);
        Assert.Equal(2, host.SlotsMax);
        Assert.Equal(1.25, host.SlotsMean);
    }

    [Fact]
    public void An_expired_host_and_a_run_with_a_private_runner_id_join_the_machine_without_telemetry()
    {
        const string runner = "builder@example.test";
        var inventory = new[] { Machines[0] with { Sources = [Machines[0].Sources[0] with { RunnerId = runner }] } };
        var telemetry = Telemetry(new FakeTimeProvider(Start));
        telemetry.Append(runner, Point(Start, 22));
        var runs = Attempts;
        runs.Append(Run("a", "other") with { RunnerId = runner });
        var now = Start.AddDays(1);
        new DailyUseCollector(telemetry, runs, Restart()).Refresh(now, []);
        Directory.Move(Path.Combine(_root, "telemetry"), Path.Combine(_root, "offline"));
        new DailyUseCollector(telemetry, runs, Restart()).Refresh(now.AddDays(20), inventory);
        var row = Assert.Single(Assert.Single(Restart().Snapshot()).Value.Rows);
        Assert.Equal("node-a", row.Machine.Id);
        Assert.Equal(22, row.Host!.CpuMean);
        Assert.Equal(1, Assert.Single(row.Runs).Total);
    }

    [Fact]
    public void Slot_peak_counts_only_coding_runners_busy_at_the_same_time()
    {
        var next = Start.AddMinutes(1);
        var host = DailyUse.Host([
            new("one", true, Point(Start, 22)),
            new("two", true, Point(Start, 22) with { ActiveSlots = 0 }),
            new("one", true, Point(next, 22) with { ActiveSlots = 0 }),
            new("two", true, Point(next, 22)),
            new("review", false, Point(next, 22) with { ActiveSlots = 4 }),
        ]);
        Assert.Equal(1, host.SlotsMean);
        Assert.Equal(1, host.SlotsMax);
    }

    [Fact]
    public void Repeated_samples_count_once_and_review_only_hosts_have_no_coding_slots()
    {
        var coding = new DailyUse.Reading("one", true, Point(Start, 22));
        var review = new DailyUse.Reading("two", false, Point(Start, 22));
        Assert.Equal(1, DailyUse.Host([coding, coding]).SlotsMax);
        Assert.Equal(0, DailyUse.Host([review]).SlotsMax);
    }

    private sealed class FailSecond : IAtomicJsonFileWriter
    {
        private int _calls;
        public void Write(string path, string content)
        {
            if (++_calls == 2) throw new IOException("test interruption");
            new AtomicJsonFileWriter().Write(path, content);
        }
    }

    [Fact]
    public async Task Daily_use_returns_the_wire_record_read_by_the_Angular_report()
    {
        var telemetry = Telemetry(new FakeTimeProvider(Start));
        telemetry.Append("one", Point(Start, 22));
        var runs = Attempts;
        runs.Append(Run("a", "one"));
        var now = Start.AddDays(1);
        new DailyUseCollector(telemetry, runs, Restart()).Refresh(now, Machines);
        var result = DailyUseEndpoint.Read(Restart(), new DateTimeOffset(now), null, null, "30d");
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        using var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        Assert.Equal(200, context.Response.StatusCode);
        var path = Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "testdata", "daily-use.json");
        var expected = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path));
        var actual = JsonSerializer.Deserialize<JsonElement>(body.ToArray());
        Assert.True(JsonElement.DeepEquals(expected, actual), actual.GetRawText());
    }

    [Fact]
    public void Read_handles_old_records_and_filters_completed_days_without_touching_inputs()
    {
        var clock = new FakeTimeProvider(Start);
        var telemetry = Telemetry(clock);
        var runs = Attempts;
        var store = Restart();
        telemetry.Append("one", Point(Start, 22));
        runs.AppendMany([Run("a", "node-b") with { RunnerId = null },
            Run("b", "other", "review") with { RunnerId = "two" }, Run("next", "one") with { StartedAt = Start.AddDays(1) }]);
        new DailyUseCollector(telemetry, runs, store).Refresh(Start.AddDays(1), Machines);
        var now = new DateTimeOffset(Start.AddDays(1));
        var restarted = Restart();
        Directory.Move(Path.Combine(_root, "telemetry"), Path.Combine(_root, "offline"));
        Directory.Move(runs.Root, Path.Combine(_root, "archive"));
        var result = Assert.IsType<Ok<DailyUseResponse>>(DailyUseEndpoint.Read(restarted, now, "node-a", "review", "all")).Value!;
        var day = Assert.Single(result.Days);
        Assert.Equal("review", Assert.Single(day.Runs).Kind);
        Assert.Equal(22, day.Host!.CpuMean);
        var response = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);
        var host = response.GetProperty("days")[0].GetProperty("host");
        Assert.Equal(0.08, host.GetProperty("hours").GetDouble());
        Assert.Equal(4, host.GetProperty("load1").GetDouble());
        Assert.Equal(1, host.GetProperty("slotsMean").GetDouble());
        Assert.Equal(1, host.GetProperty("slotsMax").GetInt32());
        Assert.Equal(400, ((IStatusCodeHttpResult)DailyUseEndpoint.Read(restarted, now, null, "integration", "all")).StatusCode);
        Assert.Equal(400, ((IStatusCodeHttpResult)DailyUseEndpoint.Read(restarted, now, null, null, "7d")).StatusCode);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Year_for_four_machines_reads_only_daily_records()
    {
        var store = Restart();
        var report = DailyUse.Attempts("coding", [Run("x", "one"), Run("y", "two") with { CpuSeconds = 178, MemoryPeakBytes = 1372987354, MeasurementMethod = "process-tree" }]);
        var host = DailyUse.Host([new("one", true, Point(Start, 22))]);
        for (var offset = 0; offset < 365; offset++)
        {
            var day = DateOnly.FromDateTime(Start.AddDays(offset));
            store.Save(day, new(new(12456, Start.Ticks), Enumerable.Range(1, 4).Select(n =>
                new DailyUseRow(day, new($"runner-{n}", $"Machine {n}"), host, [report, report with { Kind = "review" }])).ToArray()));
        }
        // The restarted reader has only its daily directory. Neither source store exists.
        var now = new DateTimeOffset(Start.AddYears(1));
        var timer = Stopwatch.StartNew();
        var reader = Restart();
        reader.Snapshot(); // DailyUseWorker.StartAsync pays the one-time load, before any HTTP request.
        output.WriteLine($"Startup: {timer.Elapsed.TotalMilliseconds:F1} ms");
        timer.Restart();
        var response = Assert.IsType<Ok<DailyUseResponse>>(DailyUseEndpoint.Read(reader, now, null, null, "1y")).Value!;
        var payload = JsonSerializer.SerializeToUtf8Bytes(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        timer.Stop();
        output.WriteLine($"Year: {timer.Elapsed.TotalMilliseconds:F1} ms, {payload.Length} response bytes, {Directory.GetFiles(Daily).Sum(file => new FileInfo(file).Length)} stored bytes");
        Assert.Equal(1460, response.Days.Length);
        Assert.True(timer.Elapsed < TimeSpan.FromMilliseconds(200), timer.Elapsed.ToString());
        var filtered = Assert.IsType<Ok<DailyUseResponse>>(DailyUseEndpoint.Read(reader, now, "runner-2", "review", "90d")).Value!;
        Assert.Equal(90, filtered.Days.Length);
        Assert.All(filtered.Days, day => Assert.Equal("review", Assert.Single(day.Runs).Kind));
        Assert.Equal(30, Assert.IsType<Ok<DailyUseResponse>>(DailyUseEndpoint.Read(reader, now, "runner-1", null, null)).Value!.Days.Length);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
