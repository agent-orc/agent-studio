using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4793 measurement on production-shaped attempt archives (7 December
/// 2026, runner-01: 734 shards, 706 hourly and 28 daily, 208 MB, the largest
/// 32 MB, 3,778 task keys). Counts archive shard parses and allocated bytes
/// for 1,000 <see cref="AttemptAuthorityService.GetTaskProjection"/> reads of
/// completed cards whose current run and review pointers point into the
/// archive. Uses only the service surface that existed before the per-card
/// cache, so the same file measures the older commit for the before numbers.
/// Set <c>ARCHIVE_CARD_BENCH_SCALE</c> (default 1.0) to scale the archive bytes,
/// <c>ARCHIVE_CARD_BENCH_SHARD_CACHE_BYTES</c> to override the whole-shard cache
/// budget, and <c>ARCHIVE_CARD_BENCH_LABEL</c> to write a JSON report to
/// <c>JOB_RESULTS_DIR</c>.
/// </summary>
public sealed class AttemptArchiveCardCacheBenchmarkTests : IDisposable
{
    private const int HourlyShards = 706;
    private const int DailyShards = 28;
    private const int CardCount = 3_778;
    private const int HotCards = 200;
    private const int Reads = 1_000;
    private const long ProductionBytes = 208L * 1000 * 1000;
    private static readonly long[] LargeShards = [32_000_000, 24_000_000, 16_000_000, 12_000_000, 8_000_000];

    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "attempt-archive-card-bench-" + Guid.NewGuid().ToString("N"));
    private readonly DateTime _now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private long _loads;

    public AttemptArchiveCardCacheBenchmarkTests(ITestOutputHelper output) => _output = output;

    private string Metadata => Path.Combine(_root, ".metadata");

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Projection_reads_of_completed_cards_on_production_shaped_archives()
    {
        var scale = double.TryParse(Environment.GetEnvironmentVariable("ARCHIVE_CARD_BENCH_SCALE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 1.0;
        var generation = Stopwatch.StartNew();
        var shape = WriteArchives(scale);
        generation.Stop();
        _output.WriteLine(
            $"archives: {shape.Shards} shards, {shape.Bytes / 1e6:F1} MB, largest {shape.LargestBytes / 1e6:F1} MB, "
            + $"{shape.Runs} runs, {shape.Reviews} reviews, {CardCount} keys; shards per key p50={shape.P50} "
            + $"p95={shape.P95} max={shape.Max}; hot cards: {shape.HotShards} distinct shards; "
            + $"generated in {generation.Elapsed.TotalSeconds:F1} s");

        var hot = shape.HotKeys;
        var scenarios = new List<Row>();
        // Board shape: 200 completed cards read round-robin, five passes.
        var board = NewWarmService();
        string HotKey(int read) => hot[read % hot.Count];
        var firstPass = Measure(board, "hot-200-cards pass 1", 0, HotCards, HotKey);
        var laterPasses = Measure(board, "hot-200-cards passes 2-5", HotCards, Reads, HotKey);
        scenarios.Add(firstPass);
        scenarios.Add(laterPasses);
        scenarios.Add(Row.Sum("hot-200-cards total", firstPass, laterPasses));
        // First touch: 1,000 distinct cards once each, then the same reads again.
        var sweep = NewWarmService();
        string ColdKey(int read) => shape.AllKeys[(read * 7) % shape.AllKeys.Count];
        scenarios.Add(Measure(sweep, "cold-1000-cards", 0, Reads, ColdKey));
        scenarios.Add(Measure(sweep, "cold-1000-cards again", 0, Reads, ColdKey));
        foreach (var row in scenarios)
            _output.WriteLine(
                $"{row.Scenario,-26} reads {row.Reads,5}  LoadArchive {row.LoadArchiveCalls,6} "
                + $"({row.LoadArchivePerRead,6:F3}/read)  allocated {row.AllocatedMB,9:F1} MB "
                + $"({row.AllocatedPerReadKB,9:F1} KB/read)  elapsed {row.ElapsedMs,7:F0} ms");

        var label = Environment.GetEnvironmentVariable("ARCHIVE_CARD_BENCH_LABEL");
        var results = Environment.GetEnvironmentVariable("JOB_RESULTS_DIR");
        if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(results))
        {
            Directory.CreateDirectory(results);
            File.WriteAllText(Path.Combine(results, $"archive-card-cache-benchmark-{label}.json"),
                JsonSerializer.Serialize(new
                {
                    label,
                    scale,
                    shape = new
                    {
                        shape.Shards, shape.Bytes, shape.LargestBytes, shape.Runs, shape.Reviews,
                        shape.P50, shape.P95, shape.Max, shape.HotShards,
                    },
                    scenarios,
                }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private AttemptAuthorityService NewWarmService()
    {
        var service = NewService();
        Assert.Equal(HourlyShards + DailyShards, service.WarmArchiveIndex());
        return service;
    }

    /// <summary>Reads <c>[from, to)</c>; every tenth read asks for the full history.</summary>
    private Row Measure(AttemptAuthorityService service, string name, int from, int to, Func<int, string> keyAt)
    {
        Interlocked.Exchange(ref _loads, 0);
        GC.Collect();
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var timer = Stopwatch.StartNew();
        for (var read = from; read < to; read++)
        {
            var projection = service.GetTaskProjection(keyAt(read), includeArchived: read % 10 == 9);
            Assert.NotNull(projection.CurrentRunAttempt);
            Assert.NotNull(projection.CurrentReviewAttempt);
        }
        timer.Stop();
        return Row.Of(name, to - from, Interlocked.Read(ref _loads),
            GC.GetAllocatedBytesForCurrentThread() - allocatedBefore, timer.Elapsed.TotalMilliseconds);
    }

    private sealed record Row(
        string Scenario, int Reads, long LoadArchiveCalls, double LoadArchivePerRead,
        double AllocatedMB, double AllocatedPerReadKB, double ElapsedMs, long AllocatedBytes)
    {
        public static Row Of(string name, int reads, long loads, long allocated, double elapsedMs) => new(
            name, reads, loads, Math.Round(loads / (double)reads, 3),
            Math.Round(allocated / 1e6, 1), Math.Round(allocated / 1e3 / reads, 1),
            Math.Round(elapsedMs, 0), allocated);

        public static Row Sum(string name, Row first, Row second) => Of(
            name, first.Reads + second.Reads, first.LoadArchiveCalls + second.LoadArchiveCalls,
            first.AllocatedBytes + second.AllocatedBytes, first.ElapsedMs + second.ElapsedMs);
    }

    private AttemptAuthorityService NewService()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            // Ignored by builds before AGT-4793.
            ["AttemptAuthority:ArchiveShardCacheBytes"] =
                Environment.GetEnvironmentVariable("ARCHIVE_CARD_BENCH_SHARD_CACHE_BYTES"),
        }).Build();
        return new AttemptAuthorityService(
            config,
            NullLogger<AttemptAuthorityService>.Instance,
            utcNow: () => _now,
            writer: null,
            readArchiveText: path =>
            {
                Interlocked.Increment(ref _loads);
                return File.ReadAllText(path);
            },
            suppressStartupWrites: true);
    }

    private sealed record Shape(
        int Shards, long Bytes, long LargestBytes, int Runs, int Reviews, int P50, int P95, int Max,
        int HotShards, IReadOnlyList<string> HotKeys, IReadOnlyList<string> AllKeys);

    /// <summary>
    /// Writes 28 daily and 706 hourly shards. Shard sizes follow the measured
    /// total and the five largest files; the remainder is shared evenly. A card
    /// starts in a shard picked by shard weight (busy hours hold more cards)
    /// and its history continues in the following shards: half the cards sit
    /// in one shard, the tail spans up to twelve. Each card has one completed
    /// run and one completed review per shard. The live authority file points
    /// every card's current run and review at its newest archived attempt, the
    /// state a completed card has after terminal-lane compaction.
    /// </summary>
    private Shape WriteArchives(double scale)
    {
        var random = new Random(4793);
        Directory.CreateDirectory(Metadata);
        var shardCount = HourlyShards + DailyShards;
        var names = Enumerable.Range(0, DailyShards)
            .Select(day => $"attempt-authority.archive-{new DateTime(2026, 10, 1).AddDays(day):yyyy-MM-dd}.json")
            .Concat(Enumerable.Range(0, HourlyShards)
                .Select(hour => $"attempt-authority.archive-{new DateTime(2026, 11, 1).AddHours(hour * 1.5):yyyy-MM-dd-HH}.json"))
            .ToArray();
        Assert.Equal(shardCount, names.Distinct(StringComparer.Ordinal).Count());

        var total = (long)(ProductionBytes * scale);
        var large = LargeShards.Select(bytes => (long)(bytes * scale)).ToArray();
        var budgets = Enumerable.Repeat((total - large.Sum()) / (shardCount - large.Length), shardCount).ToArray();
        int[] largeAt = [DailyShards + 120, DailyShards + 310, DailyShards + 480, DailyShards + 600, DailyShards + 690];
        for (var i = 0; i < large.Length; i++) budgets[largeAt[i]] = large[i];
        var weightSum = budgets.Sum();

        var keys = Enumerable.Range(0, CardCount).Select(i => $"AGT-{1000 + i}").ToArray();
        var span = keys.Select((_, i) =>
        {
            var p = random.NextDouble();
            return p < 0.5 ? 1 : p < 0.8 ? random.Next(2, 4) : p < 0.95 ? random.Next(4, 7) : random.Next(7, 13);
        }).ToArray();
        var shardsOf = new int[CardCount][];
        for (var k = 0; k < CardCount; k++)
        {
            var pick = (long)(random.NextDouble() * weightSum);
            var start = 0;
            for (long acc = budgets[0]; acc <= pick && start < shardCount - 1; acc += budgets[++start]) { }
            start = Math.Min(start, shardCount - span[k]);
            shardsOf[k] = Enumerable.Range(start, span[k]).ToArray();
        }

        var cardsIn = Enumerable.Range(0, shardCount).Select(_ => new List<int>()).ToArray();
        for (var k = 0; k < CardCount; k++)
            foreach (var shard in shardsOf[k])
                cardsIn[shard].Add(k);

        var currentRun = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var currentReview = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long written = 0, largest = 0;
        var runCount = 0;
        for (var shard = 0; shard < shardCount; shard++)
        {
            var cards = cardsIn[shard];
            var pad = (int)Math.Max(0, budgets[shard] / Math.Max(1, cards.Count * 2) - 900);
            var at = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(shard);
            var path = Path.Combine(Metadata, names[shard]);
            using (var stream = File.Create(path))
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                json.WriteNumber("schemaVersion", 2);
                json.WriteString("archivedAt", at);
                json.WriteStartArray("runAttempts");
                foreach (var card in cards)
                {
                    var id = $"run_{shard}_{card}";
                    WriteRun(json, keys[card], id, at, pad);
                    currentRun[keys[card]] = id;
                    runCount++;
                }
                json.WriteEndArray();
                json.WriteStartArray("reviewAttempts");
                foreach (var card in cards)
                {
                    var id = $"review_{shard}_{card}";
                    WriteReview(json, keys[card], id, $"run_{shard}_{card}", at, pad);
                    currentReview[keys[card]] = id;
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            var length = new FileInfo(path).Length;
            written += length;
            largest = Math.Max(largest, length);
        }

        File.WriteAllText(Path.Combine(Metadata, "attempt-authority.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 7,
            authorityEpoch = 1,
            lastCompactedAt = _now,
            runAttempts = Array.Empty<object>(),
            reviewAttempts = Array.Empty<object>(),
            currentRunByTask = currentRun,
            currentReviewByTask = currentReview,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var hot = keys.OrderBy(_ => random.Next()).Take(HotCards).ToList();
        var spread = span.Order().ToArray();
        return new Shape(
            shardCount, written, largest, runCount, runCount,
            spread[spread.Length / 2], spread[(int)(spread.Length * 0.95)], spread[^1],
            hot.SelectMany(key => shardsOf[Array.IndexOf(keys, key)]).Distinct().Count(),
            hot, keys);
    }

    private static void WriteRun(Utf8JsonWriter json, string key, string id, DateTime at, int pad)
    {
        json.WriteStartObject();
        json.WriteString("attemptId", id);
        json.WriteString("taskKey", key);
        json.WriteString("repositoryId", "PROJ-002");
        json.WriteNumber("state", (int)AttemptLifecycleState.Completed);
        json.WriteNumber("lastFence", 3);
        json.WriteNumber("authorityEpoch", 1);
        json.WriteString("createdAt", at);
        json.WriteString("terminalAt", at.AddMinutes(40));
        json.WriteString("resultSha", new string('a', 40));
        json.WriteString("terminalOutcome", "done");
        json.WriteString("terminalReason", "Run settled by the remote runner.");
        json.WriteStartArray("evidenceDigests");
        for (var i = 0; i < 4; i++) json.WriteStringValue(new string((char)('a' + i), 64));
        json.WriteEndArray();
        Pad(json, id, pad);
        json.WriteEndObject();
    }

    private static void WriteReview(Utf8JsonWriter json, string key, string id, string runId, DateTime at, int pad)
    {
        json.WriteStartObject();
        json.WriteString("attemptId", id);
        json.WriteString("taskKey", key);
        json.WriteString("repositoryId", "PROJ-002");
        json.WriteString("sourceRunAttemptId", runId);
        json.WriteNumber("state", (int)AttemptLifecycleState.Completed);
        json.WriteNumber("lastFence", 2);
        json.WriteNumber("authorityEpoch", 1);
        json.WriteString("createdAt", at.AddMinutes(45));
        json.WriteString("terminalAt", at.AddMinutes(70));
        json.WriteString("terminalReason", "Review settled.");
        Pad(json, id, pad);
        json.WriteEndObject();
    }

    /// <summary>Idempotency keys are the field that makes real archived records large.</summary>
    private static void Pad(Utf8JsonWriter json, string id, int bytes)
    {
        json.WriteStartArray("idempotencyKeys");
        for (var i = 0; i < bytes / 80; i++)
            json.WriteStringValue($"lease-renew:{id}:{i:D6}:0123456789abcdef0123456789abcdef0123456789");
        json.WriteEndArray();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
