using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.Shared;
using AgentStudio.Tokens;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: fixed timestamps are ledger data, and the services run on an injected clock.

/// <summary>
/// AGT-5866: a run that resumed a conversation reports the running total of it.
/// The board, the card and a new report count those tokens once; the receipt
/// and every stored report stay as they were written.
/// </summary>
public sealed class ContinuedConversationUsageTests : IDisposable
{
    private const string Project = "Studio";
    private const string Model = "claude-opus-5";
    private static readonly DateTime T0 = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "continued-usage-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;

    public ContinuedConversationUsageTests()
    {
        _watchPath = Path.Combine(_root, "studio");
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Board_card_and_new_report_count_a_continued_conversation_once()
    {
        var folder = WriteCard("job-1", "AGT-1",
            [Usage(1, 200_000, 600_000, 4_000_000), Usage(2, 210_000, 630_000, 4_200_000), Usage(3, 8_000, 10_000, 100_000)],
            [Session(1, "s-1"), Session(2, "s-1", resumes: "s-1"), Session(3, "s-2")]);
        var storedReport = Path.Combine(folder, "results", "report.json");
        Directory.CreateDirectory(Path.GetDirectoryName(storedReport)!);
        File.WriteAllText(storedReport, """{"costUsd":20.80}""");
        var recorded = Receipt(folder);
        var services = Services();

        var board = services.Tokens.WorkspacePerJob(Project, _watchPath)["job-1"];
        var card = services.Cost.Read(Project, _watchPath, "AGT-1", new HashSet<string> { "claude" })!;
        var analysis = services.Analysis.Analyze([new TokenAnalysisProjectSource("PROJ-1", Project, _watchPath)], 30);
        var report = services.Report.Build(Project, _watchPath, 30, T0.AddDays(1));

        Assert.Equal([10.00m, 0.50m, 0.30m], board.Entries.Select(call => call.EstimatedApiCostUsd));
        Assert.Equal(10.80m, board.EstimatedApiCostUsd);
        Assert.Equal(10.80m, card.CostUsd);
        Assert.Equal(10.80m, Assert.Single(analysis.Cards).CostUsd);
        Assert.Equal(10.80m, report.TotalCostUsd);

        Assert.Equal([10.00m, 0.80m], card.Parts.Select(part => part.CostUsd));
        Assert.Equal([10.00m, 10.50m, 0.30m], card.Records.Select(record => record.CostUsd));
        Assert.Equal([true, false, false], card.Records.Select(record => record.ContainedInLater));
        Assert.Equal([false, true, false], card.Records.Select(record => record.ContainsEarlier));
        Assert.Equal((210_000, 630_000, 4_200_000),
            (card.Records[1].Written, card.Records[1].NewInput, card.Records[1].ReadAgain));
        Assert.True(card.Subscription);

        var effect = analysis.ContinuedConversations!;
        Assert.Equal((1, 1, 10.00m), (effect.Cards, effect.Records, effect.RemovedCostUsd));
        Assert.Equal(10.00 / 20.80, effect.ShareOfCost!.Value, 6);

        // The raw records and the stored report keep what was written.
        Assert.Equal(recorded, Receipt(folder));
        Assert.Equal("""{"costUsd":20.80}""", File.ReadAllText(storedReport));
    }

    [Fact]
    public void A_resumed_run_that_does_not_contain_the_earlier_one_stands()
    {
        var counted = Count([Usage(1, 200_000, 600_000, 4_000_000), Usage(2, 210_000, 599_999, 4_200_000)],
            [Session(1, "s-1"), Session(2, "s-1", resumes: "s-1")]);

        Assert.Equal([200_000, 210_000], counted.Select(usage => usage.OutputTokens));
        Assert.All(counted, usage => Assert.Null(usage.Continued));
    }

    [Fact]
    public void A_new_conversation_with_larger_counters_stands()
    {
        var counted = Count([Usage(1, 200_000, 600_000, 4_000_000), Usage(2, 210_000, 630_000, 4_200_000)],
            [Session(1, "s-1"), Session(2, "s-2")]);

        Assert.Equal([200_000, 210_000], counted.Select(usage => usage.OutputTokens));
        Assert.All(counted, usage => Assert.Null(usage.Continued));
    }

    [Fact]
    public void Three_runs_in_one_conversation_add_up_to_the_last_record()
    {
        // Each resume of this CLI starts under a new session id.
        var counted = Count([Usage(1, 100, 1_000, 5_000), Usage(2, 250, 1_500, 9_000), Usage(3, 300, 1_500, 20_000)],
            [Session(1, "s-1"), Session(2, "s-2", resumes: "s-1"), Session(3, "s-3", resumes: "s-2")]);

        Assert.Equal([100, 150, 50], counted.Select(usage => usage.OutputTokens));
        Assert.Equal([1_000, 500, 0], counted.Select(usage => usage.InputTokens));
        Assert.Equal(20_000, counted.Sum(usage => usage.CacheReadTokens));
        Assert.Equal([true, true, false], counted.Select(usage => usage.Continued!.ContainedInLater));
        Assert.Equal([null, 250, 300], counted.Select(usage => usage.Continued!.Recorded?.OutputTokens));
    }

    [Fact]
    public void A_lower_counter_starts_a_new_count_for_the_runs_after_it()
    {
        var counted = Count([Usage(1, 900, 900, 900), Usage(2, 10, 10, 10), Usage(3, 40, 40, 40)],
            [Session(1, "s-1"), Session(2, "s-1", resumes: "s-1"), Session(3, "s-1", resumes: "s-1")]);

        Assert.Equal([900, 10, 30], counted.Select(usage => usage.OutputTokens));
    }

    [Fact]
    public void A_record_written_as_the_difference_is_not_reduced_again()
    {
        var counted = Count(
            [Usage(1, 100, 100, 100), Usage(2, 400, 400, 400) with { CountsOnlyAdded = true }, Usage(3, 600, 600, 600)],
            [Session(1, "s-1"), Session(2, "s-1", resumes: "s-1"), Session(3, "s-1", resumes: "s-1")]);

        Assert.Equal([100, 400, 100], counted.Select(usage => usage.OutputTokens));
    }

    [Fact]
    public void Another_model_in_the_same_conversation_keeps_its_own_count()
    {
        var counted = Count([Usage(1, 100, 100, 100), Usage(2, 400, 400, 400) with { Model = "claude-sonnet-5" }],
            [Session(1, "s-1"), Session(2, "s-1", resumes: "s-1")]);

        Assert.Equal([100, 400], counted.Select(usage => usage.OutputTokens));
    }

    [Fact]
    public void Nearest_finished_cards_by_cost_stand_beside_this_one()
    {
        var card = new CardCostCandidate("me", "AGT-9", "This", 10m);
        var others = new[] { 1m, 9m, 11m, 12m, 14m, 8m, 40m, 0m }
            .Select((cost, index) => new CardCostCandidate("job-" + index, "AGT-" + index, "Card", cost));

        var compared = CardCostFold.Nearest(card, others);

        Assert.Equal([14m, 12m, 11m, 10m, 9m, 8m], compared.Select(other => other.CostUsd));
        Assert.Empty(CardCostFold.Nearest(card, []));
        Assert.Null(CardCostFold.Per100Lines(10m, null));
        Assert.Equal(2m, CardCostFold.Per100Lines(10m, 500));
    }

    [Fact]
    public void Compared_cards_are_finished_in_the_last_thirty_days_and_a_card_without_usage_says_so()
    {
        WriteCard("job-1", "AGT-1", [Usage(1, 100_000, 0, 0)], [Session(1, "s-1")]);
        WriteCard("done", "AGT-2", [Usage(1, 120_000, 0, 0)], [Session(1, "s-1")], TaskStates.Completed, T0);
        WriteCard("old", "AGT-3", [Usage(1, 110_000, 0, 0)], [Session(1, "s-1")], TaskStates.Completed, T0.AddDays(-40));
        WriteCard("open", "AGT-4", [Usage(1, 110_000, 0, 0)], [Session(1, "s-1")]);
        WriteCard("fresh", "AGT-5", [], []);
        WriteCard("silent", "AGT-6", [], [Session(1, "s-1")]);
        var cost = Services().Cost;

        var card = cost.Read(Project, _watchPath, "job-1", new HashSet<string>())!;
        Assert.Equal(["AGT-2", "AGT-1"], card.Compared.Select(other => other.Key));
        Assert.True(card.Compared[1].ThisCard);
        Assert.Null(card.CostPer100LinesUsd);
        Assert.False(card.Subscription);
        Assert.False(cost.Read(Project, _watchPath, "fresh", new HashSet<string>())!.Started);
        var silent = cost.Read(Project, _watchPath, "silent", new HashSet<string>())!;
        Assert.True(silent.Started);
        Assert.Empty(silent.Records);
        Assert.Null(cost.Read(Project, _watchPath, "missing", new HashSet<string>()));
    }

    private static List<OrchestratorTokenUsage> Count(IReadOnlyList<TaskTokenCall> calls, IReadOnlyList<SessionEvent> runs)
        => ContinuedConversationUsage.CountOnce(calls.Select(call => new OrchestratorLogEntry
        {
            Ts = call.Ts, JobId = "job-1", ParticipantId = call.ParticipantId, Topic = "task-receipt",
            TokenUsage = new OrchestratorTokenUsage
            {
                Model = call.Model, InputTokens = (int)call.InputTokens, OutputTokens = (int)call.OutputTokens,
                CacheReadTokens = (int)call.CacheReadTokens, CountsOnlyAdded = call.CountsOnlyAdded,
            },
        }).ToList(), _ => runs, (_, _) => false).Select(entry => entry.TokenUsage!).ToList();

    private static TaskTokenCall Usage(int run, long written, long input, long readAgain) => new()
    {
        Ts = T0.AddHours(run).AddMinutes(30), Model = Model, CliType = "claude",
        ParticipantId = "agent:remote-runner:run_" + run,
        InputTokens = input, OutputTokens = written, CacheReadTokens = readAgain,
    };

    private static SessionEvent Session(int run, string captured, string? resumes = null) => new()
    {
        Ts = T0.AddHours(run), Kind = resumes is null ? "start" : "continue", RunAttemptId = "run_" + run,
        Cli = "claude", Model = Model, Resumed = resumes is not null, InputSessionId = resumes, CapturedSessionId = captured,
    };

    private string WriteCard(string id, string key, TaskTokenCall[] calls, SessionEvent[] runs,
        string state = TaskStates.HumanReview, DateTime? enteredLane = null)
    {
        var folder = Path.Combine(_watchPath, state, id);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key, title = "Card " + key, state, order = 1, agent = "claude", enteredLaneAt = enteredLane ?? T0,
            tokenSummary = new TaskTokenSummary
            {
                Calls = calls.Length, InputTokens = calls.Sum(call => call.InputTokens), OutputTokens = calls.Sum(call => call.OutputTokens),
                CacheReadTokens = calls.Sum(call => call.CacheReadTokens), Entries = [.. calls],
                TotalTokens = calls.Sum(call => call.InputTokens + call.OutputTokens + call.CacheReadTokens),
            },
        }, web));
        File.WriteAllLines(TaskPaths.SessionEventsLog(folder), runs.Select(run => JsonSerializer.Serialize(run, web)));
        return folder;
    }

    private static string Receipt(string folder)
    {
        using var card = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "task.json")));
        return JsonSerializer.Serialize(card.RootElement.GetProperty("tokenSummary"));
    }

    private (TokenAggregationService Tokens, CardCostService Cost, TokenAnalysisService Analysis, ProjectPipelineCostService Report) Services()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
        }).Build();
        var clock = new FakeTimeProvider(new DateTimeOffset(T0.AddDays(1)));
        var store = new AgentMessageBusStore();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var pricing = TokenTestServices.Pricing();
        var receipts = new ProjectTokenReceiptReader();
        var ledger = new ProjectTokenLedger(store, config, receipts);
        var tokens = TokenTestServices.Aggregator(store, config, new JobStatsMetadataCache(scanner, config, NullLogger<JobStatsMetadataCache>.Instance), receipts);
        var analysis = new TokenAnalysisService(pricing, scanner,
            new PipelineExecutionLog(pricing, NullLogger<PipelineExecutionLog>.Instance), ledger, store, config, clock);
        return (tokens, new CardCostService(pricing, tokens, ledger, scanner, clock), analysis,
            new ProjectPipelineCostService(pricing, analysis));
    }
}
