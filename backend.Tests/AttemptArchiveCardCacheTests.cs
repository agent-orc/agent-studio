using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4793: archived attempt reads are served from a byte-bounded cache of
/// per-card history. These tests pin how often a shard is parsed, the byte
/// budget and LRU order, and that shard writes and quarantine drop stale
/// card entries.
/// </summary>
public sealed class AttemptArchiveCardCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "attempt-archive-card-cache-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
    private readonly Dictionary<string, int> _opens = new(StringComparer.Ordinal);

    private string Metadata => Path.Combine(_root, ".metadata");

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public void Repeated_projections_of_a_card_parse_each_of_its_shards_once(long? shardCacheBytes)
    {
        WriteShard("01", Run("run-a1", "AGT-A", 1), Review("review-a1", "AGT-A", "run-a1", 1), Run("run-b1", "AGT-B", 1));
        WriteShard("02", Run("run-a2", "AGT-A", 2), Run("run-c1", "AGT-C", 2));
        WriteShard("03", Run("run-a3", "AGT-A", 3), Review("review-a3", "AGT-A", "run-a3", 3));
        WriteShard("04", Run("run-b2", "AGT-B", 4));
        WriteLiveAuthority(
            new() { ["AGT-A"] = "run-a3", ["AGT-B"] = "run-b2" },
            new() { ["AGT-A"] = "review-a3" });
        var service = NewService(shardCacheBytes: shardCacheBytes);
        Assert.Equal(4, service.WarmArchiveIndex());
        _opens.Clear();

        for (var read = 0; read < 20; read++)
        {
            var current = service.GetTaskProjection("AGT-A", includeArchived: false);
            Assert.Equal("run-a3", current.CurrentRunAttempt!.AttemptId);
            Assert.Equal("review-a3", current.CurrentReviewAttempt!.AttemptId);
            Assert.Equal(["run-a3"], current.RunAttempts.Select(run => run.AttemptId));
            Assert.False(current.LegacyTask);

            var history = service.GetTaskProjection("AGT-A", includeArchived: true);
            Assert.Equal(["run-a1", "run-a2", "run-a3"], history.RunAttempts.Select(run => run.AttemptId));
            Assert.Equal(["review-a1", "review-a3"], history.ReviewAttempts.Select(review => review.AttemptId));
            Assert.Equal("run-a2", service.GetRun("RUN-A2")!.AttemptId);
            Assert.Equal("review-a1", service.GetReview("review-a1")!.AttemptId);
        }

        Assert.Equal(
            new Dictionary<string, int> { [ShardName("01")] = 1, [ShardName("02")] = 1, [ShardName("03")] = 1 },
            _opens);
        var cards = service.ArchiveReadCaches().Cards;
        Assert.Equal(["AGT-A"], cards.KeysOldestFirst);
        Assert.Equal(1, cards.Misses);
    }

    [Fact]
    public void A_completed_card_keeps_archived_current_pointers_and_repeated_board_reads_open_no_shard()
    {
        var service = NewService(terminalRetentionCount: 1);
        Assert.Equal(0, service.WarmArchiveIndex());
        var run = SettledRun(service, "AGT-1", previous: null);
        service.CompactTerminalTasks(["AGT-1"]);
        Assert.Single(Directory.GetFiles(Metadata, "attempt-authority.archive-*.json"));
        _opens.Clear();

        for (var read = 0; read < 10; read++)
        {
            var projection = service.GetTaskProjection("AGT-1");
            Assert.Equal(run, projection.CurrentRunAttempt!.AttemptId);
            Assert.Equal([run], projection.RunAttempts.Select(item => item.AttemptId));
        }
        Assert.Equal(new Dictionary<string, int> { [CurrentHourShard()] = 1 }, _opens);
    }

    [Fact]
    public void The_card_cache_stays_within_its_byte_budget_and_evicts_the_least_recently_used_card()
    {
        WriteShard("01", Run("run-a1", "AGT-A", 1));
        WriteShard("02", Run("run-b1", "AGT-B", 1));
        WriteShard("03", Run("run-c1", "AGT-C", 1));
        var probe = NewService(shardCacheBytes: 0);
        probe.GetTaskProjection("AGT-A", includeArchived: true);
        var oneCard = probe.ArchiveReadCaches().Cards.UsedBytes;
        Assert.True(oneCard > 0);

        var budget = oneCard * 5 / 2;
        var service = NewService(cardCacheBytes: budget, shardCacheBytes: 0);
        service.WarmArchiveIndex();
        _opens.Clear();
        service.GetTaskProjection("AGT-A", includeArchived: true);
        service.GetTaskProjection("AGT-B", includeArchived: true);
        service.GetTaskProjection("AGT-A", includeArchived: true);
        service.GetTaskProjection("AGT-C", includeArchived: true);

        var cards = service.ArchiveReadCaches().Cards;
        Assert.Equal(["AGT-A", "AGT-C"], cards.KeysOldestFirst);
        Assert.True(cards.UsedBytes <= budget, $"{cards.UsedBytes} > {budget}");
        Assert.Equal(budget, cards.BudgetBytes);
        Assert.Equal(1, cards.Evictions);
        Assert.Equal(1, _opens[ShardName("02")]);

        Assert.Single(service.GetTaskProjection("AGT-B", includeArchived: true).RunAttempts);
        Assert.Equal(2, _opens[ShardName("02")]);
        Assert.Equal(1, _opens[ShardName("01")]);
        Assert.True(service.ArchiveReadCaches().Cards.UsedBytes <= budget);
    }

    [Fact]
    public void A_card_larger_than_the_budget_is_served_but_not_cached()
    {
        WriteShard("01", Run("run-a1", "AGT-A", 1));
        var service = NewService(cardCacheBytes: 64, shardCacheBytes: 0);
        service.WarmArchiveIndex();
        _opens.Clear();

        Assert.Single(service.GetTaskProjection("AGT-A", includeArchived: true).RunAttempts);
        Assert.Single(service.GetTaskProjection("AGT-A", includeArchived: true).RunAttempts);
        Assert.Equal(2, _opens[ShardName("01")]);
        Assert.Equal(0, service.ArchiveReadCaches().Cards.Entries);
    }

    [Fact]
    public void The_shard_cache_is_byte_bounded_and_shared_by_cards_of_one_shard()
    {
        WriteShard("01", Run("run-a1", "AGT-A", 1), Run("run-b1", "AGT-B", 1));
        WriteShard("02", Run("run-c1", "AGT-C", 1));
        var shardBytes = new FileInfo(Path.Combine(Metadata, ShardName("01"))).Length * 2;
        var service = NewService(shardCacheBytes: shardBytes + shardBytes / 4);
        service.WarmArchiveIndex();
        _opens.Clear();

        service.GetTaskProjection("AGT-A", includeArchived: true);
        service.GetTaskProjection("AGT-B", includeArchived: true);
        Assert.Equal(1, _opens[ShardName("01")]);
        service.GetTaskProjection("AGT-C", includeArchived: true);

        var shards = service.ArchiveReadCaches().Shards;
        Assert.True(shards.UsedBytes <= shards.BudgetBytes);
        Assert.Equal([Path.Combine(Metadata, ShardName("02"))], shards.KeysOldestFirst);

        // Card hits keep serving; the idle shard is released.
        _time.Advance(AttemptAuthorityService.ArchiveShardCacheIdleLifetime + TimeSpan.FromSeconds(1));
        Assert.Single(service.GetTaskProjection("AGT-C", includeArchived: true).RunAttempts);
        Assert.Equal(0, service.ArchiveReadCaches().Shards.Entries);
        Assert.Equal(1, _opens[ShardName("02")]);
    }

    [Fact]
    public void A_compaction_into_a_shard_of_the_card_drops_its_entry_and_the_next_read_is_correct()
    {
        var service = NewService(terminalRetentionCount: 1);
        Assert.Equal(0, service.WarmArchiveIndex());
        var first = SettledRun(service, "AGT-1", previous: null);
        var second = SettledRun(service, "AGT-1", first);
        var shard = CurrentHourShard();
        Assert.Contains(first, ArchivedRunIds(shard));
        Assert.Equal(
            ArchivedRuns(service, "AGT-1"),
            ArchivedRuns(Restarted(), "AGT-1"));
        Assert.Contains("AGT-1", service.ArchiveReadCaches().Cards.KeysOldestFirst);

        // Same hour: a burst above the retention count compacts early and
        // merges the superseded runs into the same shard.
        var third = SettledRun(service, "AGT-1", second);
        var fourth = SettledRun(service, "AGT-1", third);
        Assert.Equal([first, second, third], ArchivedRunIds(shard));
        Assert.DoesNotContain("AGT-1", service.ArchiveReadCaches().Cards.KeysOldestFirst);
        _opens.Clear();
        Assert.Equal([first, second, third, fourth], ArchivedRuns(service, "AGT-1"));
        Assert.Equal(new Dictionary<string, int> { [shard] = 1 }, _opens);
        Assert.Equal([first, second, third, fourth], ArchivedRuns(service, "AGT-1"));
        Assert.Equal(new Dictionary<string, int> { [shard] = 1 }, _opens);

        // Next hour: a new shard joins the card's history.
        _time.Advance(TimeSpan.FromHours(1));
        var fifth = SettledRun(service, "AGT-1", fourth);
        Assert.NotEqual(shard, CurrentHourShard());
        Assert.Equal([fourth], ArchivedRunIds(CurrentHourShard()));
        Assert.DoesNotContain("AGT-1", service.ArchiveReadCaches().Cards.KeysOldestFirst);
        _opens.Clear();
        Assert.Equal([first, second, third, fourth, fifth], ArchivedRuns(service, "AGT-1"));
        // The hour-old whole shard was dropped as idle, so both shards are read once.
        Assert.Equal(new Dictionary<string, int> { [CurrentHourShard()] = 1, [shard] = 1 }, _opens);
        Assert.Equal(
            ArchivedRuns(service, "AGT-1"),
            ArchivedRuns(Restarted(), "AGT-1"));
    }

    [Fact]
    public void A_quarantined_shard_drops_the_entries_built_from_it()
    {
        var shard = CurrentHourShard();
        WriteShardAt(Path.Combine(Metadata, shard), Run("run-q1", "AGT-Q", 1));
        var service = NewService(terminalRetentionCount: 1);
        Assert.Equal(1, service.WarmArchiveIndex());
        Assert.Equal(["run-q1"], ArchivedRuns(service, "AGT-Q"));

        File.WriteAllText(Path.Combine(Metadata, shard), "{ damaged after indexing");
        var first = SettledRun(service, "AGT-1", previous: null);
        SettledRun(service, "AGT-1", first);
        Assert.Single(Directory.GetFiles(Metadata, shard + ".corrupt-*"));
        Assert.DoesNotContain("AGT-Q", service.ArchiveReadCaches().Cards.KeysOldestFirst);

        Assert.Empty(ArchivedRuns(service, "AGT-Q"));
        Assert.Empty(ArchivedRuns(Restarted(), "AGT-Q"));
        Assert.Contains(first, ArchivedRuns(service, "AGT-1"));
    }

    [Fact]
    public void Truncated_review_shard_after_warmup_preserves_other_history_and_retries_after_repair()
    {
        WriteShard("01", Run("run-first", "AGT-A", 1), Review("review-first", "AGT-A", "run-first", 1));
        WriteShard("02", Run("run-last", "AGT-A", 2), Review("review-last", "AGT-A", "run-last", 2));
        var service = NewService();
        Assert.Equal(2, service.WarmArchiveIndex());
        var path = Path.Combine(Metadata, ShardName("02"));
        var original = File.ReadAllText(path);
        File.WriteAllText(path, original[..(original.Length / 2)]);

        _opens.Clear();
        Assert.Equal("review-first", service.GetReview("review-first")!.AttemptId);
        Assert.Equal("run-first", service.GetRun("run-first")!.AttemptId);
        Assert.DoesNotContain(ShardName("02"), _opens.Keys);
        Assert.Throws<InvalidDataException>(() => service.GetReview("review-last"));
        Assert.Throws<InvalidDataException>(() => service.GetTaskProjection("AGT-A", includeArchived: true));

        File.WriteAllText(path, original);
        Assert.Equal("review-last", service.GetReview("review-last")!.AttemptId);
        Assert.Equal(2, service.GetTaskProjection("AGT-A", includeArchived: true).ReviewAttempts.Count);
    }

    [Fact]
    public void A_shard_rewritten_by_another_writer_is_detected_by_its_file_stamp()
    {
        WriteShard("01", Run("run-a1", "AGT-A", 1));
        var service = NewService();
        service.WarmArchiveIndex();
        Assert.Equal(["run-a1"], ArchivedRuns(service, "AGT-A"));

        var path = Path.Combine(Metadata, ShardName("01"));
        WriteShard("01", Run("run-a1", "AGT-A", 1), Run("run-a1b", "AGT-A", 2));
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(1));
        Assert.Equal(["run-a1", "run-a1b"], ArchivedRuns(service, "AGT-A"));

        File.Delete(path);
        Assert.Empty(ArchivedRuns(service, "AGT-A"));
        Assert.Equal(0, service.ArchiveReadCaches().Cards.Entries);
    }

    [Fact]
    public void A_negative_cache_budget_is_refused()
    {
        var error = Assert.Throws<InvalidDataException>(() => NewService(cardCacheBytes: -1));
        Assert.Contains("AttemptAuthority:ArchiveCardCacheBytes", error.Message);
    }

    [Fact]
    public void The_lru_cache_rejects_oversized_values_and_drops_rejected_entries()
    {
        var cache = new ByteBudgetLruCache<string>(100);
        Assert.True(cache.Set("a", "A", 40));
        Assert.True(cache.Set("b", "B", 40));
        Assert.True(cache.TryGet("a", _ => true, out var a));
        Assert.Equal("A", a);
        Assert.True(cache.Set("c", "C", 40));
        Assert.Equal(["a", "c"], cache.Statistics().KeysOldestFirst);

        Assert.False(cache.Set("a", "too large", 101));
        Assert.Equal(["c"], cache.Statistics().KeysOldestFirst);
        Assert.False(cache.TryGet("c", _ => false, out _));
        Assert.Equal(0, cache.Statistics().Entries);
        Assert.Equal(0, cache.Statistics().UsedBytes);
    }

    private static List<string> ArchivedRuns(AttemptAuthorityService service, string taskKey)
        => service.GetTaskProjection(taskKey, includeArchived: true).RunAttempts.Select(run => run.AttemptId).ToList();

    private List<string> ArchivedRunIds(string shard)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(Metadata, shard)));
        return document.RootElement.GetProperty("runAttempts").EnumerateArray()
            .Select(run => run.GetProperty("attemptId").GetString()!)
            .ToList();
    }

    private AttemptAuthorityService NewService(
        int? terminalRetentionCount = null, long? cardCacheBytes = null, long? shardCacheBytes = null,
        bool restartedReader = false)
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["AttemptAuthority:TerminalRetentionCount"] = terminalRetentionCount?.ToString(),
            ["AttemptAuthority:ArchiveCardCacheBytes"] = cardCacheBytes?.ToString(),
            ["AttemptAuthority:ArchiveShardCacheBytes"] = shardCacheBytes?.ToString(),
        }).Build();
        return new AttemptAuthorityService(
            config,
            NullLogger<AttemptAuthorityService>.Instance,
            () => _time.GetUtcNow().UtcDateTime,
            writer: null,
            readArchiveText: CountingRead,
            suppressStartupWrites: restartedReader);
    }

    /// <summary>A second service over the same files, as after a restart; it writes nothing.</summary>
    private AttemptAuthorityService Restarted() => NewService(terminalRetentionCount: 1, restartedReader: true);

    private string CountingRead(string path)
    {
        var name = Path.GetFileName(path);
        _opens[name] = _opens.GetValueOrDefault(name) + 1;
        return File.ReadAllText(path);
    }

    private string SettledRun(AttemptAuthorityService service, string taskKey, string? previous)
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        var stamp = _time.GetUtcNow().UtcDateTime.ToString("HHmm");
        var run = service.AcquireRun(
            taskKey, "PROJ-1", previous, "runner", "host", 300, $"{taskKey}-{stamp}-create").RunAttempt!;
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, $"{taskKey}-{stamp}-settle"),
            Outcome = "done",
            ResultSha = "sha-" + taskKey,
        }).Status);
        return run.AttemptId;
    }

    private static string ShardName(string hour) => $"attempt-authority.archive-2026-12-06-{hour}.json";

    private string CurrentHourShard() => $"attempt-authority.archive-{_time.GetUtcNow().UtcDateTime:yyyy-MM-dd-HH}.json";

    private void WriteShard(string hour, params object[] records)
        => WriteShardAt(Path.Combine(Metadata, ShardName(hour)), records);

    private void WriteShardAt(string path, params object[] records)
    {
        Directory.CreateDirectory(Metadata);
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            archivedAt = _time.GetUtcNow().UtcDateTime,
            runAttempts = records.OfType<RunFixture>().Select(run => run.Json).ToArray(),
            reviewAttempts = records.OfType<ReviewFixture>().Select(review => review.Json).ToArray(),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private void WriteLiveAuthority(Dictionary<string, string> currentRuns, Dictionary<string, string> currentReviews)
    {
        Directory.CreateDirectory(Metadata);
        File.WriteAllText(Path.Combine(Metadata, "attempt-authority.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 7,
            authorityEpoch = 1,
            lastCompactedAt = _time.GetUtcNow().UtcDateTime,
            runAttempts = Array.Empty<object>(),
            reviewAttempts = Array.Empty<object>(),
            currentRunByTask = currentRuns,
            currentReviewByTask = currentReviews,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private RunFixture Run(string attemptId, string taskKey, int createdHour)
    {
        var createdAt = _time.GetUtcNow().UtcDateTime.AddDays(-1).AddHours(createdHour);
        return new RunFixture(new
        {
            attemptId,
            taskKey,
            repositoryId = "PROJ-1",
            state = AttemptLifecycleState.Completed,
            createdAt,
            terminalAt = createdAt.AddMinutes(30),
        });
    }

    private ReviewFixture Review(string attemptId, string taskKey, string sourceRunAttemptId, int createdHour)
    {
        var createdAt = _time.GetUtcNow().UtcDateTime.AddDays(-1).AddHours(createdHour).AddMinutes(40);
        return new ReviewFixture(new
        {
            attemptId,
            taskKey,
            repositoryId = "PROJ-1",
            sourceRunAttemptId,
            state = AttemptLifecycleState.Completed,
            createdAt,
            terminalAt = createdAt.AddMinutes(20),
        });
    }

    private sealed record RunFixture(object Json);

    private sealed record ReviewFixture(object Json);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
