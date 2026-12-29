using System.Text;
using System.Text.Json;
using AgentStudio.Diagnostics;
using AgentStudio.Dispatch;
using AgentStudio.Integration;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5681: a pass over cards that have not changed does not read their
/// timelines again, although all of them together do not fit in the log cache,
/// and every result equals the one from a fresh read.
/// </summary>
public sealed class LogDerivedCacheTests : IDisposable
{
    private const int Cards = 12;
    private const long LogBudget = 64 * 1024;

    // clock-independent: every pass gets this time, and the write times are set relative to it.
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "log-derived-cache-" + Guid.NewGuid().ToString("N"));
    private readonly AppendOnlyLogCache _logs = new(LogBudget);
    private readonly TimelineLog _timeline;
    private readonly TaskScannerService _scanner;

    public LogDerivedCacheTests()
    {
        for (var card = 0; card < Cards; card++)
        {
            Directory.CreateDirectory(Path.Combine(Folder(card), "logs"));
            File.WriteAllText(Path.Combine(Folder(card), "task.json"), JsonSerializer.Serialize(new
            {
                id = "card-" + card, title = "Card " + card, state = TaskStates.Completed, order = card, agent = "claude",
                createdAt = Now.AddDays(-1), enteredLaneAt = Now.AddMinutes(-card - 1),
            }));
            Write(card, Rows(card));
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "Demo",
            ["WatchPaths:0:Path"] = _root,
            ["WatchPaths:0:RootPath"] = _root,
        }).Build();
        _scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        _timeline = new TimelineLog(NullLogger<TimelineLog>.Instance, logCache: _logs);
    }

    public void Dispose()
    {
        _timeline.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    public static TheoryData<string> Services => ["throughput", "lane-drain", "integration-receipts", "integration-waits", "acceptance-alert"];

    public static TheoryData<string, string> ServicesAndChanges()
    {
        var data = new TheoryData<string, string>();
        foreach (string service in (string[])["throughput", "lane-drain", "integration-receipts", "integration-waits", "acceptance-alert"])
            foreach (var change in (string[])["truncated", "replaced", "rewritten"]) data.Add(service, change);
        return data;
    }

    [Theory]
    [MemberData(nameof(Services))]
    public void A_second_pass_over_unchanged_cards_reads_no_log(string service)
    {
        Assert.True(Enumerable.Range(0, Cards).Sum(LogLength) > LogBudget);

        var first = Pass(service, _timeline);
        var read = _logs.BytesRead;
        Assert.True(read >= Enumerable.Range(0, Cards).Sum(LogLength));
        var second = Pass(service, _timeline);

        Assert.Equal(read, _logs.BytesRead);
        Assert.Equal(first, second);
        Assert.Equal(Fresh(service), second);
    }

    [Theory]
    [MemberData(nameof(Services))]
    public void After_one_append_the_next_pass_reads_only_that_log(string service)
    {
        var before = Pass(service, _timeline);
        File.AppendAllText(LogPath(3), Line(Reopened(3)) + Line(Started(minutesAgo: 3)) + Line(Completed(3, minutesAgo: 2)) + Line(Integrated(minutesAgo: 1)));
        Touch(3);
        var read = _logs.BytesRead;

        var after = Pass(service, _timeline);

        // The first pass evicted the log, so all of it is read, and nothing else.
        Assert.Equal(LogLength(3), _logs.BytesRead - read);
        Assert.NotEqual(before, after);
        Assert.Equal(Fresh(service), after);
    }

    [Theory]
    [MemberData(nameof(ServicesAndChanges))]
    public void A_log_that_is_not_only_appended_to_gives_the_result_of_a_fresh_read(string service, string change)
    {
        var before = Pass(service, _timeline);
        var path = LogPath(5);
        var length = LogLength(5);
        switch (change)
        {
            case "truncated":
                using (var stream = new FileStream(path, FileMode.Open)) stream.SetLength(length / 2);
                break;
            case "replaced":
                var replacement = Path.Combine(_root, "replacement.jsonl");
                File.WriteAllText(replacement, string.Concat(Rows(5).Append(Reopened(5)).Append(Started(minutesAgo: 2))
                    .Append(Completed(5, minutesAgo: 1)).Append(Integrated(minutesAgo: 1)).Select(Line)));
                File.Move(replacement, path, overwrite: true);
                break;
            case "rewritten":
                // The same length with other rows, as a repair of the file leaves it.
                File.WriteAllText(path, File.ReadAllText(path)
                    .Replace(TimelineEventKinds.LaneChanged, new string('k', TimelineEventKinds.LaneChanged.Length))
                    .Replace(TimelineEventKinds.IntegrationStarted, new string('k', TimelineEventKinds.IntegrationStarted.Length))
                    .Replace(TimelineEventKinds.IntegrationSucceeded, new string('k', TimelineEventKinds.IntegrationSucceeded.Length)));
                Assert.Equal(length, LogLength(5));
                break;
        }
        File.SetLastWriteTimeUtc(path, Now.AddSeconds(-30));

        var after = Pass(service, _timeline);

        Assert.NotEqual(before, after);
        Assert.Equal(Fresh(service), after);
    }

    [Fact]
    public void Lane_moves_keep_the_ledger_order_and_an_unnamed_lane_is_null()
    {
        var at = Now.AddMinutes(-5);
        var moves = TimelineLog.LaneMoves.Derive(
        [
            Move(TaskStates.HumanReview, TaskStates.Completed, minutesAgo: 1),
            Integrated(minutesAgo: 2),
            new() { Ts = at, Kind = TimelineEventKinds.LaneChanged, Details = null },
            new() { Ts = at, Kind = TimelineEventKinds.LaneChanged, Details = new() { ["to"] = TaskStates.Ready } },
        ]);

        Assert.Equal(
        [
            new TimelineLog.LaneMove(Now.AddMinutes(-1), TaskStates.HumanReview, TaskStates.Completed),
            new TimelineLog.LaneMove(at, null, null),
            new TimelineLog.LaneMove(at, null, TaskStates.Ready),
        ], moves);
        Assert.True(TimelineLog.LaneMoves.EstimateBytes(moves) > 0);
    }

    [Fact]
    public void The_last_integration_receipt_is_the_latest_time_or_null_without_one()
    {
        var derive = DispatchReviewService.LastIntegrationReceipt.Derive;

        Assert.Equal(new DateTimeOffset(Now.AddMinutes(-2)), derive([Integrated(minutesAgo: 2), Integrated(minutesAgo: 9)]));
        Assert.Null(derive([Move(TaskStates.HumanReview, TaskStates.Completed, minutesAgo: 1)]));
        Assert.Null(derive([]));
    }

    [Fact]
    public void The_last_acceptance_start_ignores_the_integration_before_human_review()
    {
        var derive = TaskIntegrationRecordDetector.LastAcceptanceStart.Derive;
        var onDelivery = Started(minutesAgo: 1) with
            { Details = new() { ["stage"] = RemoteDeliveryIntegrationCoordinator.PreHumanReviewStage } };

        Assert.Equal(Now.AddMinutes(-3), derive([Started(minutesAgo: 3), Started(minutesAgo: 9), onDelivery]));
        Assert.Null(derive([onDelivery, Integrated(minutesAgo: 1)]));
        Assert.Null(derive([]));
    }

    [Fact]
    public void A_missing_log_is_never_kept_and_a_new_one_is_read()
    {
        File.Delete(LogPath(0));
        Assert.Empty(_timeline.ReadDerived(Folder(0), TimelineLog.LaneMoves));
        Assert.Equal(0, Derived(_timeline).Entries);

        Write(0, Rows(0));
        Assert.Equal(2, _timeline.ReadDerived(Folder(0), TimelineLog.LaneMoves).Count);
        File.Delete(LogPath(0));
        Assert.Empty(_timeline.ReadDerived(Folder(0), TimelineLog.LaneMoves));
    }

    [Fact]
    public void A_log_written_during_its_read_is_returned_but_not_kept()
    {
        var cache = new LogDerivedCache(1024 * 1024, 100);
        var lines = new LogDerivation<string, int>("lines", rows => rows.Count, _ => 4);
        var path = Path.Combine(_root, "racing.jsonl");
        File.WriteAllText(path, "one\n");

        var racing = cache.Get(path, lines, () =>
        {
            var rows = File.ReadAllLines(path);
            File.AppendAllText(path, "two\n");
            return rows;
        });

        Assert.Equal(1, racing);
        Assert.Equal(2, cache.Get(path, lines, () => File.ReadAllLines(path)));
    }

    [Fact]
    public void A_failed_read_is_reported_and_not_kept()
    {
        var cache = new LogDerivedCache(1024 * 1024, 100);
        var lines = new LogDerivation<string, int>("lines", rows => rows.Count, _ => 4);

        Assert.Throws<IOException>(() => cache.Get(LogPath(0), lines, () => throw new IOException("locked")));

        Assert.Equal(0, cache.Usage().Entries);
        Assert.Equal(44, cache.Get(LogPath(0), lines, () => File.ReadAllLines(LogPath(0))));
        Assert.Equal(1, cache.Usage().Entries);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, -1)]
    [InlineData(-1, 1)]
    public void A_limit_that_cannot_hold_is_refused(long budgetBytes, int maxEntries)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new LogDerivedCache(budgetBytes, maxEntries));

    [Fact]
    public void Derived_results_stay_within_their_entry_and_byte_limits()
    {
        using var byEntries = new TimelineLog(NullLogger<TimelineLog>.Instance, null, _logs, new LogDerivedCache(1024 * 1024, 5));
        Pass("throughput", byEntries);
        var reading = Derived(byEntries);
        Assert.Equal((5, 5, 1024L * 1024, (long)Cards - 5),
            (reading.Entries, reading.LimitEntries, reading.LimitBytes, reading.Evictions));

        using var byBytes = new TimelineLog(NullLogger<TimelineLog>.Instance, null, _logs, new LogDerivedCache(2_000, 1_000));
        Pass("throughput", byBytes);
        reading = Derived(byBytes);
        Assert.InRange(reading.Entries, 1, Cards - 1);
        Assert.InRange(reading.EstimatedBytes, 1, 2_000);

        // Evicted results are derived again with the same content.
        Assert.Equal(Fresh("throughput"), Pass("throughput", byEntries));
        Assert.Equal(Fresh("throughput"), Pass("throughput", byBytes));
    }

    [Fact]
    public void The_derived_results_appear_in_the_bounded_cache_readings()
    {
        Pass("throughput", _timeline);
        Pass("throughput", _timeline);

        var reading = Derived(_timeline);

        Assert.Equal((Cards, TimelineLog.DefaultDerivedEntries, TimelineLog.DefaultDerivedBudgetBytes),
            (reading.Entries, reading.LimitEntries, reading.LimitBytes));
        Assert.Equal(((long)Cards, (long)Cards, 0L), (reading.Hits, reading.Misses, reading.Evictions));
    }

    [Fact]
    public void The_log_cache_names_the_code_that_missed()
    {
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        for (var read = 0; read < 3; read++) timeline.ReadAll(Folder(0));
        Pass("throughput", timeline);

        var callers = Assert.Single(timeline.BoundedCaches(), reading => reading.Cache == "logs").Callers!;

        // The service finds the one log this test already read.
        Assert.Equal(new CacheCallerReading("ProjectThroughputService.ReadAnchors", Cards, Cards - 1), callers[0]);
        Assert.Equal(new CacheCallerReading($"{nameof(LogDerivedCacheTests)}.{nameof(The_log_cache_names_the_code_that_missed)}", 3, 1),
            callers[1]);
        var json = JsonSerializer.Serialize(callers[0], Web);
        Assert.Equal($"{{\"caller\":\"ProjectThroughputService.ReadAnchors\",\"requests\":{Cards},\"misses\":{Cards - 1}}}", json);
    }

    [Fact]
    public void Caller_counts_name_at_most_ten_callers_with_the_most_misses_first()
    {
        var counts = new CacheCallerCounts();
        for (var caller = 1; caller <= 12; caller++)
            for (var request = 0; request < 20; request++)
                counts.Count(new CacheCaller(caller % 2 == 0 ? $"/src/Type{caller}.cs" : $@"C:\src\Type{caller}.cs", "Read"),
                    hit: request >= caller);

        var top = counts.Top();

        Assert.Equal(10, top.Count);
        Assert.Equal(new CacheCallerCount("Type12.Read", 20, 12), top[0]);
        Assert.Equal(new CacheCallerCount("Type3.Read", 20, 3), top[^1]);
    }

    private string Pass(string service, TimelineLog timeline) => service switch
    {
        // A new instance per pass: the service keeps its last summary for some seconds.
        "throughput" => JsonSerializer.Serialize(new ProjectThroughputService(_scanner, timeline,
            NullLogger<ProjectThroughputService>.Instance).Build("Demo", Now)),
        "lane-drain" => JsonSerializer.Serialize(new PipelineHealthService(new PipelineHealthDetector(), _scanner, timeline,
            new OrchestratorLog(NullLogger<OrchestratorLog>.Instance), NullLogger<PipelineHealthService>.Instance)
            .BuildLaneDrainHealth("Demo", _root, Now)),
        "integration-receipts" => JsonSerializer.Serialize(Folders()
            .Select(folder => timeline.ReadDerived(folder, DispatchReviewService.LastIntegrationReceipt))),
        "integration-waits" => JsonSerializer.Serialize(Folders().Select(folder => timeline.ReadIntegrationWaitHistory(folder))),
        "acceptance-alert" => JsonSerializer.Serialize(Folders()
            .Select(folder => Backstop(timeline).ResolveAcceptanceRecord(new TaskInfo { FolderPath = folder }, null))
            .Select(record => new { record.Exists, record.RecordedAt })),
        _ => throw new ArgumentOutOfRangeException(nameof(service), service, null),
    };

    // Resolving the acceptance record uses the timeline alone; the other collaborators stay unused.
    private static AcceptedIntegrationBackstopHostedService Backstop(TimelineLog timeline) => new(null!, null!, null!, null!, null!,
        new ConfigurationBuilder().Build(), NullLogger<AcceptedIntegrationBackstopHostedService>.Instance, timeline: timeline);

    private string Fresh(string service)
    {
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        return Pass(service, timeline);
    }

    private static BoundedCacheReading Derived(TimelineLog timeline)
        => Assert.Single(timeline.BoundedCaches(), reading => reading.Cache == "derived");

    private static IEnumerable<TimelineEvent> Rows(int card)
    {
        for (var row = 0; row < 40; row++)
            yield return new TimelineEvent { Ts = Now.AddHours(-2), Kind = "note", Actor = "system", Summary = new string('x', 250) };
        yield return Move(TaskStates.AutoReview, TaskStates.HumanReview, minutesAgo: 45);
        yield return Started(minutesAgo: 41);
        yield return Integrated(minutesAgo: 40);
        yield return Completed(card, minutesAgo: 30 + card);
    }

    private static TimelineEvent Reopened(int card) => Move(TaskStates.Completed, TaskStates.Progress, minutesAgo: 29 - card);
    private static TimelineEvent Completed(int card, int minutesAgo) => Move(TaskStates.HumanReview, TaskStates.Completed, minutesAgo);
    private static TimelineEvent Started(int minutesAgo) => new()
        { Ts = Now.AddMinutes(-minutesAgo), Kind = TimelineEventKinds.IntegrationStarted, Actor = "system", Summary = "started" };
    private static TimelineEvent Integrated(int minutesAgo) => new()
        { Ts = Now.AddMinutes(-minutesAgo), Kind = TimelineEventKinds.IntegrationSucceeded, Actor = "system", Summary = "integrated" };
    private static TimelineEvent Move(string from, string to, int minutesAgo) => new()
    {
        Ts = Now.AddMinutes(-minutesAgo), Kind = TimelineEventKinds.LaneChanged, Actor = "system", Summary = "moved",
        Details = new Dictionary<string, string> { ["from"] = from, ["to"] = to },
    };

    private static string Line(TimelineEvent evt) => JsonSerializer.Serialize(evt, Web) + "\n";
    private void Write(int card, IEnumerable<TimelineEvent> rows)
    {
        File.WriteAllText(LogPath(card), string.Concat(rows.Select(Line)), new UTF8Encoding(false));
        File.SetLastWriteTimeUtc(LogPath(card), Now.AddMinutes(-30));
    }

    private void Touch(int card) => File.SetLastWriteTimeUtc(LogPath(card), Now.AddMinutes(-1));
    private string Folder(int card) => Path.Combine(_root, TaskStates.Completed, "card-" + card);
    private IEnumerable<string> Folders() => Enumerable.Range(0, Cards).Select(Folder);
    private string LogPath(int card) => TaskPaths.TimelineLog(Folder(card));
    private long LogLength(int card) => new FileInfo(LogPath(card)).Length;
}
