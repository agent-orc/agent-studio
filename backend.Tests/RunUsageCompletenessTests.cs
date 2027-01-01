using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.Tokens;

using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every timestamp is fixed receipt data; pricing uses the supplied instant.

/// <summary>
/// AGT-4660: research AGT-4646 could not compare cost per finished card.
/// 46 remote coding runs of cards finished 27-30 November 2026 had no receipt
/// row (34 mechanical fallbacks stopped before Codex reported a turn, nine
/// runs closed as superseded and three blocked runs), and GPT-6.1 Sol rows
/// were saved at 0 USD. These tests pin the explicit unpriced marker, the
/// receipt of a superseded attempt, the dated GPT-6.x Sol listings and that
/// receipts written before the marker still load.
/// </summary>
public sealed class RunUsageCompletenessTests : IDisposable
{
    private const string ProjectName = "Agent Studio";
    private const string JobId = "agt-4305";
    private const string Attempt = "run_3119e00223ba49f4b031f726a047213f";
    private const string Successor = "run_1b17ebf18fd74679a0514ed870e71a86";
    private static readonly DateTime StartedAt = new(2026, 11, 29, 14, 21, 36, DateTimeKind.Utc);
    private static readonly DateTime FinishedAt = new(2026, 11, 29, 14, 34, 23, DateTimeKind.Utc);

    private readonly string _workspace;
    private readonly string _watchPath;

    public RunUsageCompletenessTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "run-usage-completeness-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "watched");
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); }
        catch { /* best-effort */ }
    }

    [Fact]
    public void Run_that_ends_without_usage_leaves_a_visible_unpriced_marker()
    {
        var (scanner, receipts) = BuildServices();
        WriteTask(tokenSummary: null);
        AppendRun(scanner, Attempt, StartedAt, FinishedAt);
        // AGT-4305: the resumed mechanical round ran 12 minutes and was stopped
        // at its duration ceiling before Codex emitted turn.completed.
        WriteCliLog(
            $"[{Stamp(StartedAt.AddSeconds(18))}] [system] [runner] working tree ready",
            $"[{Stamp(StartedAt.AddMinutes(3))}] [stdout] {{\"type\":\"item.completed\",\"item\":{{\"id\":\"item_3\",\"type\":\"command_execution\"}}}}");

        var result = receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1");

        Assert.True(result.Persisted);
        Assert.Equal(TokenUsageUnpricedReasons.NoUsageReported, result.UnpricedReason);
        var summary = ReadReceipt();
        var marker = Assert.Single(summary.Entries);
        Assert.Equal($"agent:remote-runner:{Attempt}", marker.ParticipantId);
        Assert.Equal(TokenUsageUnpricedReasons.NoUsageReported, marker.UnpricedReason);
        Assert.False(marker.ModelPriced);
        Assert.Equal(0m, marker.EstimatedApiCostUsd);
        Assert.Equal("gpt-6.2-sol", marker.Model);
        Assert.Equal(FinishedAt, marker.Ts);
        Assert.Equal("runner-1", marker.Host);
        Assert.False(summary.AllModelsPriced);
        Assert.Equal(0, summary.TotalTokens);

        // A replay keeps the marker exactly as written.
        var before = File.ReadAllText(TaskJsonPath());
        Assert.True(receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1").Persisted);
        Assert.Equal(before, File.ReadAllText(TaskJsonPath()));
    }

    [Fact]
    public void Marker_never_replaces_recorded_usage_and_later_usage_replaces_the_marker()
    {
        var (scanner, receipts) = BuildServices();
        var recorded = new TaskTokenCall
        {
            Ts = StartedAt.AddMinutes(5), Model = "gpt-6.2-sol", InputTokens = 1_000, OutputTokens = 100,
            InputIncludesCached = true, ModelPriced = true, EstimatedApiCostUsd = 0.003m,
            ParticipantId = $"agent:remote-runner:{Attempt}:usage:turn:00000001:00",
        };
        WriteTask(new TaskTokenSummary { Calls = 1, InputTokens = 1_000, OutputTokens = 100, TotalTokens = 1_100,
            AllModelsPriced = true, Entries = [recorded] });
        AppendRun(scanner, Attempt, StartedAt, FinishedAt);
        WriteCliLog($"[{Stamp(StartedAt.AddSeconds(18))}] [system] [runner] working tree ready");

        receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1");

        Assert.Equal(recorded, Assert.Single(ReadReceipt().Entries));

        // A card whose only row is a marker gets the usage once the log has it.
        WriteTask(tokenSummary: null);
        receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1");
        Assert.NotNull(Assert.Single(ReadReceipt().Entries).UnpricedReason);
        WriteCliLog(
            $"[{Stamp(StartedAt.AddMinutes(5))}] [stdout] "
            + "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":1000,\"cached_input_tokens\":0,\"output_tokens\":100}}");

        var replay = receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1");

        Assert.Null(replay.UnpricedReason);
        var usage = Assert.Single(ReadReceipt().Entries);
        Assert.Null(usage.UnpricedReason);
        Assert.Equal(1_000, usage.InputTokens);
        Assert.True(usage.ModelPriced);
    }

    [Fact]
    public void Superseded_attempt_without_completion_gets_its_receipt_with_the_next_completion()
    {
        var (scanner, receipts) = BuildServices();
        WriteTask(tokenSummary: null);
        AppendRun(scanner, Attempt, StartedAt, finishedAt: null);
        // The successor's start closes the open row as superseded.
        AppendRun(scanner, Successor, FinishedAt, FinishedAt.AddMinutes(40));
        WriteCliLog(
            $"[{Stamp(FinishedAt.AddMinutes(20))}] [stdout] "
            + "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":2000,\"cached_input_tokens\":0,\"output_tokens\":200}}");
        var task = scanner.FindJob(JobId, _watchPath)!;
        Assert.True(receipts.PersistFromLog(task, Successor, "runner-1").Persisted);

        Assert.Equal(1, receipts.PersistMissingAttemptReceipts(task, Successor));

        var entries = ReadReceipt().Entries;
        var superseded = Assert.Single(entries, entry => entry.ParticipantId == $"agent:remote-runner:{Attempt}");
        Assert.Equal(TokenUsageUnpricedReasons.NoUsageReported, superseded.UnpricedReason);
        Assert.Single(entries, entry => entry.ParticipantId!.StartsWith($"agent:remote-runner:{Successor}:usage:"));
        // Every finished attempt now owns a row; a second pass writes nothing.
        Assert.Equal(0, receipts.PersistMissingAttemptReceipts(task, Successor));
    }

    [Theory]
    [InlineData(true, "no-usage-reported")]
    [InlineData(false, "session-evidence-missing")]
    public void Last_lost_attempt_without_a_later_completion_gets_its_receipt_from_the_sweep(
        bool hasSession, string expectedReason)
    {
        var (scanner, receipts) = BuildServices();
        var claimedAt = StartedAt;
        var authority = new AgentStudio.Review.AttemptAuthorityService(Config(),
            NullLogger<AgentStudio.Review.AttemptAuthorityService>.Instance, () => claimedAt);
        // The runner claimed the card and was lost: no completion, no successor.
        var lost = authority.AcquireRun("AGT-4305", "PROJ-1", null, "runner-1", "host-1", 60,
            "lost-attempt-claim").RunAttempt!;
        WriteTask(tokenSummary: null);
        if (hasSession)
            AppendRun(scanner, lost.AttemptId, StartedAt, finishedAt: null);
        // A shared card log can still hold usage from a previous attempt.
        WriteCliLog($"[{Stamp(StartedAt.AddMinutes(-20))}] [stdout] "
            + "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":2000,\"cached_input_tokens\":0,\"output_tokens\":200}}");
        var sweep = new RemoteAttemptReceiptSweep(authority, scanner, receipts,
            NullLogger<RemoteAttemptReceiptSweep>.Instance);

        // While the lease can still be renewed the attempt is not ended.
        Assert.Equal(0, sweep.RunOnce(StartedAt.AddMinutes(10)));
        using (var before = JsonDocument.Parse(File.ReadAllText(TaskJsonPath())))
            Assert.Equal(JsonValueKind.Null, before.RootElement.GetProperty("tokenSummary").ValueKind);

        var later = StartedAt.AddHours(2);
        Assert.Equal(1, sweep.RunOnce(later));

        var marker = Assert.Single(ReadReceipt().Entries);
        Assert.Equal($"agent:remote-runner:{lost.AttemptId}", marker.ParticipantId);
        Assert.Equal(expectedReason, marker.UnpricedReason);
        Assert.Equal(0, ReadReceipt().TotalTokens);
        // Idempotent: the next pass writes nothing.
        Assert.Equal(0, sweep.RunOnce(later));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sweep_recovers_missing_receipt_after_two_weeks_even_if_attempt_was_archived(bool archiveAttempt)
    {
        var (scanner, receipts) = BuildServices();
        var now = StartedAt;
        var authority = new AgentStudio.Review.AttemptAuthorityService(Config(),
            NullLogger<AgentStudio.Review.AttemptAuthorityService>.Instance, () => now);
        var lost = authority.AcquireRun("AGT-4305", "PROJ-1", null, "runner-1", "host-1", 60,
            "lost-attempt-claim").RunAttempt!;
        var sweep = new RemoteAttemptReceiptSweep(authority, scanner, receipts,
            NullLogger<RemoteAttemptReceiptSweep>.Instance);

        now = StartedAt.AddHours(2);
        // The card is unavailable on the first attempt to persist its receipt.
        Assert.Equal(0, sweep.RunOnce(now));
        if (archiveAttempt)
        {
            authority.CompactTerminalTasks(["AGT-4305"]);
            var archive = Assert.Single(Directory.GetFiles(
                Path.Combine(_workspace, ".metadata"), "attempt-authority.archive-*.json"));
            Assert.Contains(lost.AttemptId, File.ReadAllText(archive));
        }

        now = StartedAt.AddDays(15);
        WriteTask(tokenSummary: null);
        var restarted = new AgentStudio.Review.AttemptAuthorityService(Config(),
            NullLogger<AgentStudio.Review.AttemptAuthorityService>.Instance, () => now);
        var restartedSweep = new RemoteAttemptReceiptSweep(restarted, scanner, receipts,
            NullLogger<RemoteAttemptReceiptSweep>.Instance);

        Assert.Equal(1, restartedSweep.RunOnce(now));
        var marker = Assert.Single(ReadReceipt().Entries);
        Assert.Equal($"agent:remote-runner:{lost.AttemptId}", marker.ParticipantId);
        Assert.Equal(TokenUsageUnpricedReasons.SessionEvidenceMissing, marker.UnpricedReason);
        Assert.Equal(0, restartedSweep.RunOnce(now));
    }

    [Fact]
    public void Receipt_written_before_markers_still_loads()
    {
        const string legacy = """
            {"Calls":1,"InputTokens":68417,"OutputTokens":10856,"CacheReadTokens":1375360,"CacheCreationTokens":0,
             "TotalTokens":1454633,"EstimatedApiCostUsd":0,"AllModelsPriced":false,"LastModel":"gpt-6-sol",
             "Entries":[{"Ts":"2026-09-25T10:21:07.746Z","Model":"gpt-6-sol","DisplayModel":"gpt-6-sol",
               "ParticipantId":"agent:remote-runner:run_2f381ad10f2a432fadb02fc1a15e0f32","InputTokens":68417,
               "OutputTokens":10856,"CacheReadTokens":1375360,"CacheCreationTokens":0,"InputIncludesCached":true,
               "UsageNormalization":null,"EstimatedApiCostUsd":0,"ModelPriced":false}]}
            """;
        WriteTask(JsonSerializer.Deserialize<JsonElement>(legacy));

        var summary = ReadReceipt();
        var entry = Assert.Single(summary.Entries);
        Assert.Null(entry.UnpricedReason);
        Assert.Equal(1_375_360, entry.CacheReadTokens);

        // A marker written beside the old receipt keeps its row unchanged.
        var (scanner, receipts) = BuildServices();
        AppendRun(scanner, Attempt, StartedAt, FinishedAt);
        WriteCliLog($"[{Stamp(StartedAt.AddSeconds(18))}] [system] [runner] working tree ready");
        Assert.True(receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1").Persisted);
        var merged = ReadReceipt();
        Assert.Equal(entry, Assert.Single(merged.Entries, call => call.UnpricedReason is null));
        Assert.Single(merged.Entries, call => call.UnpricedReason == TokenUsageUnpricedReasons.NoUsageReported);
        Assert.Equal(1_454_633, merged.TotalTokens);
    }

    [Fact]
    public void Claude_run_with_cache_write_tokens_shows_them_in_usage_and_cost()
    {
        // CodingAgentRunner 0.10.0 counts cache writes (CAR-48). The run receipt
        // keeps Claude's cache_creation_input_tokens as their own dimension and
        // prices them at the cache-write rate.
        const string model = "claude-sonnet-5-5";
        var (scanner, receipts) = BuildServices();
        WriteTask(tokenSummary: null, cliType: "claude", model: model);
        AppendRun(scanner, Attempt, StartedAt, FinishedAt, model);
        var frame = "{\"type\":\"result\",\"subtype\":\"success\",\"model\":\"" + model + "\","
                    + "\"usage\":{\"input_tokens\":1200,\"output_tokens\":800,"
                    + "\"cache_read_input_tokens\":50000,\"cache_creation_input_tokens\":30000}}";
        WriteCliLog($"[{Stamp(StartedAt.AddMinutes(5))}] [stdout] {frame}");

        var result = receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1");

        Assert.True(result.Persisted);
        var summary = ReadReceipt();
        var usage = Assert.Single(summary.Entries);
        Assert.Equal(1_200, usage.InputTokens);
        Assert.Equal(50_000, usage.CacheReadTokens);
        Assert.Equal(30_000, usage.CacheCreationTokens);
        Assert.Equal(30_000, summary.CacheCreationTokens);
        Assert.Equal(82_000, summary.TotalTokens);
        Assert.True(usage.ModelPriced);

        var at = StartedAt.AddMinutes(5);
        var withWrite = TokenTestServices.Pricing().Estimate(model, 1_200, 800, 50_000, 30_000, at);
        var withoutWrite = TokenTestServices.Pricing().Estimate(model, 1_200, 800, 50_000, 0, at);
        Assert.True(withWrite.CacheWriteUsd > 0m);
        Assert.Equal(withWrite.Total, usage.EstimatedApiCostUsd, 6);
        Assert.Equal(withWrite.Total, summary.EstimatedApiCostUsd, 6);
        Assert.True(summary.EstimatedApiCostUsd > withoutWrite.Total);
    }

    [Fact]
    public void Codex_run_with_several_requests_shows_their_sum_once()
    {
        // A Codex turn reports the sum over its model requests in turn.completed;
        // CodingAgentRunner 0.10.0 reports the same sum (CAR-48). The per-request
        // token_count frames before it must not be counted a second time.
        var (scanner, receipts) = BuildServices();
        WriteTask(tokenSummary: null);
        AppendRun(scanner, Attempt, StartedAt, FinishedAt);
        string[] requests =
        [
            TokenCount(input: 40_000, cached: 30_000, output: 1_000, written: 4_000),
            TokenCount(input: 50_000, cached: 41_000, output: 2_000, written: 3_000),
            TokenCount(input: 60_000, cached: 52_000, output: 3_000, written: 2_000),
        ];
        const string turnCompleted = "{\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":150000,"
                                     + "\"cached_input_tokens\":123000,\"output_tokens\":6000,"
                                     + "\"reasoning_output_tokens\":1500,\"cache_write_input_tokens\":9000}}";
        WriteCliLog(
            $"[{Stamp(StartedAt.AddMinutes(1))}] [stdout] {requests[0]}",
            $"[{Stamp(StartedAt.AddMinutes(2))}] [stdout] {requests[1]}",
            $"[{Stamp(StartedAt.AddMinutes(3))}] [stdout] {requests[2]}",
            $"[{Stamp(StartedAt.AddMinutes(4))}] [stdout] {turnCompleted}");

        Assert.True(receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1").Persisted);

        var summary = ReadReceipt();
        var usage = Assert.Single(summary.Entries);
        // Fresh input excludes the cached and the newly written prompt tokens.
        Assert.Equal(150_000 - 123_000 - 9_000, usage.InputTokens);
        Assert.Equal(123_000, usage.CacheReadTokens);
        Assert.Equal(9_000, usage.CacheCreationTokens);
        Assert.Equal(6_000, usage.OutputTokens);
        Assert.Equal(150_000 + 6_000, summary.TotalTokens);
        var expected = TokenTestServices.Pricing().Estimate("gpt-6.2-sol", 18_000, 6_000, 123_000, 9_000,
            StartedAt.AddMinutes(4));
        Assert.Equal(expected.Total, summary.EstimatedApiCostUsd, 6);

        // The package's own turn summary carries the same sum.
        var completed = Assert.IsType<CliRunEvent.TurnCompleted>(
            Assert.Single(CodexEventAdapter.Map(turnCompleted, "::codex-sum")));
        Assert.Contains("input=150000", completed.UsageSummary);
        Assert.Contains("cached=123000", completed.UsageSummary);
        Assert.Contains("cache_write=9000", completed.UsageSummary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Gpt62Sol_turn_above_272K_persists_a_short_context_estimate(bool includeRequests)
    {
        var (scanner, receipts) = BuildServices();
        WriteTask(tokenSummary: null);
        AppendRun(scanner, Attempt, StartedAt, FinishedAt);
        var lines = new List<string>();
        if (includeRequests)
        {
            for (var minute = 1; minute <= 3; minute++)
                lines.Add($"[{Stamp(StartedAt.AddMinutes(minute))}] [stdout] {TokenCount(100_000, 80_000, 1_000, 0)}");
        }
        const string turn = """
            {"type":"turn.completed","usage":{"input_tokens":300000,"cached_input_tokens":240000,"output_tokens":3000}}
            """;
        lines.Add($"[{Stamp(StartedAt.AddMinutes(4))}] [stdout] {turn}");
        WriteCliLog(lines.ToArray());

        Assert.True(receipts.PersistFromLog(scanner.FindJob(JobId, _watchPath)!, Attempt, "runner-1").Persisted);

        var summary = ReadReceipt();
        var usage = Assert.Single(summary.Entries);
        Assert.Equal("gpt-6.2-sol", usage.Model);
        Assert.Equal(60_000, usage.InputTokens);
        Assert.Equal(240_000, usage.CacheReadTokens);
        Assert.True(usage.ModelPriced);
        // 60K fresh at $2, 240K cached at $0.10 and 3K output at $10 per million.
        Assert.Equal(0.174m, usage.EstimatedApiCostUsd);
        Assert.Equal(0.174m, summary.EstimatedApiCostUsd);
    }

    private static string TokenCount(long input, long cached, long output, long written)
        => "{\"type\":\"token_count\",\"info\":{\"last_token_usage\":{"
           + $"\"input_tokens\":{input},\"cached_input_tokens\":{cached},\"output_tokens\":{output},"
           + $"\"cache_write_input_tokens\":{written}}}}}}}";

    [Fact]
    public void Gpt61Sol_codex_turn_above_the_long_context_threshold_is_priced()
    {
        // 330 of 360 GPT-6.1 Sol rows of 27-30 November were saved unpriced:
        // a Codex turn aggregates many requests, so its total exceeds the
        // published 272K tier and resolved to AmbiguousPromptSize.
        var at = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);

        var estimate = TokenTestServices.Pricing().Estimate("gpt-6.1-sol", 200_000, 30_000, 3_000_000, 0, at);

        Assert.True(estimate.ModelKnown);
        Assert.Equal(0.40m + 0.30m + 0.30m, estimate.Total);
        Assert.Equal("https://developers.openai.com/api/docs/pricing", estimate.PriceBasis!.Source);
        Assert.Equal(new DateTime(2026, 9, 29, 0, 0, 0, DateTimeKind.Utc), estimate.PriceBasis.ValidFrom);
    }

    [Theory]
    // model, release (OpenAI API changelog), cached input per MTok (OpenAI API pricing, verified 2026-12-01)
    [InlineData("gpt-6.1-sol", "2026-09-29", 0.10)]
    [InlineData("gpt-6-sol", "2026-09-22", 0.20)]
    public void Gpt6x_sol_listings_are_dated_and_cited(string model, string released, double cached)
    {
        var release = DateTime.SpecifyKind(DateTime.Parse(released, System.Globalization.CultureInfo.InvariantCulture),
            DateTimeKind.Utc);
        var listing = TokenEconomyPriceProvider.FindListing(model)!;
        Assert.Equal(DateOnly.FromDateTime(release), listing.ReleaseDate);
        Assert.Equal("https://developers.openai.com/api/docs/changelog", listing.ReleaseDateSource);

        var estimate = TokenTestServices.Pricing().Estimate(model, 1_000_000, 1_000_000, 1_000_000, 1_000_000, release);
        Assert.True(estimate.ModelKnown);
        Assert.Equal(2m, estimate.PriceBasis!.InputPerMillion);
        Assert.Equal((decimal)cached, estimate.PriceBasis.CacheReadPerMillion);
        Assert.Equal(2.50m, estimate.PriceBasis.CacheWritePerMillion);
        Assert.Equal(10m, estimate.PriceBasis.OutputPerMillion);
        Assert.Contains("Long context (>272K input)", estimate.PriceBasis.Note);
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate,
            TokenTestServices.Pricing().Estimate(model, 1, 1, 0, 0, release.AddTicks(-1)).Status);
    }

    private static string Stamp(DateTime at)
        => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    private string TaskJsonPath() => Path.Combine(_watchPath, "6-completed", JobId, "task.json");

    private void WriteTask(object? tokenSummary, string cliType = "codex", string model = "gpt-6.2-sol")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(TaskJsonPath())!);
        File.WriteAllText(TaskJsonPath(), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = JobId,
            ["key"] = "AGT-4305",
            ["title"] = "Open the accepted decision desk",
            ["state"] = "6-completed",
            ["order"] = 1,
            ["agent"] = cliType,
            ["cliType"] = cliType,
            ["model"] = model,
            ["tokenSummary"] = tokenSummary,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private void WriteCliLog(params string[] lines)
    {
        var path = TaskPaths.CliOutputLog(Path.GetDirectoryName(TaskJsonPath())!);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
    }

    private void AppendRun(TaskScannerService scanner, string attemptId, DateTime startedAt, DateTime? finishedAt,
        string model = "gpt-6.2-sol")
        => Assert.True(new TaskSessionLog(scanner, NullLogger<TaskSessionLog>.Instance).AppendSessionEvent(JobId,
            new SessionEvent
            {
                Ts = startedAt, Kind = "start", FinishedAt = finishedAt, RunAttemptId = attemptId,
                Cli = "remote-runner", Model = model, ThinkingLevel = "high",
                Result = finishedAt is null ? null : "mechanicalfallback",
            }, _watchPath));

    private TaskTokenSummary ReadReceipt()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(TaskJsonPath()));
        return document.RootElement.GetProperty("tokenSummary")
            .Deserialize<TaskTokenSummary>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private IConfiguration Config()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["WatchPaths:0:Name"] = ProjectName,
                ["WatchPaths:0:Path"] = _watchPath,
            })
            .Build();

    private (TaskScannerService Scanner, RemoteTokenReceiptService Receipts) BuildServices()
    {
        var config = Config();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
        var receipts = new RemoteTokenReceiptService(TokenTestServices.Pricing(),
            new CliUsageParserRegistry([new ClaudeUsageParser(), new CodexUsageParser()]),
            new CliModelRegistry(),
            mutations,
            new TaskSessionLog(scanner, NullLogger<TaskSessionLog>.Instance),
            NullLogger<RemoteTokenReceiptService>.Instance);
        return (scanner, receipts);
    }
}
