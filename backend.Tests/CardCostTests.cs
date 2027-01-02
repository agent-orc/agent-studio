using AgentStudio.Shared;
using AgentStudio.Tokens;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5866: the pure rules of the card cost, and the log evidence behind an unmarked difference.</summary>
public sealed class CardCostTests : IDisposable
{
    private static readonly DateTime AfterTheWriter = CardRunSessionReader.DifferenceWriterSince.AddHours(1);
    private readonly string _folder = Directory.CreateTempSubdirectory("card-cost-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(TokenUsageKinds.Coding, true, CardCostParts.Build)]
    [InlineData(TokenUsageKinds.Coding, false, CardCostParts.Repairs)]
    [InlineData(TokenUsageKinds.FixRound, false, CardCostParts.Repairs)]
    [InlineData(TokenUsageKinds.Gate, true, CardCostParts.Repairs)]
    [InlineData(TokenUsageKinds.ReviewAspect, false, CardCostParts.Reviews)]
    [InlineData(TokenUsageKinds.Chat, true, CardCostParts.Reviews)]
    [InlineData("a-kind-of-tomorrow", true, CardCostParts.Reviews)]
    public void Every_kind_of_usage_belongs_to_one_part(string kind, bool firstRun, string part)
        => Assert.Equal(part, CardCostParts.Of(kind, firstRun));

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public void Without_changed_lines_there_is_no_cost_for_them(int? lines)
        => Assert.Null(CardCostFold.Per100Lines(10m, lines));

    [Fact]
    public void A_plan_or_a_subscription_key_makes_a_subscription()
    {
        var clis = CardCostFold.SubscriptionClis([
            new QuotaSnapshot { CliType = "claude", SubscriptionKey = "digest" },
            new QuotaSnapshot { CliType = "codex", Plan = "Plus" },
            new QuotaSnapshot { CliType = "gemini", Plan = " " },
        ]);

        Assert.Equal(["claude", "codex"], clis.Order());
        Assert.Contains("Claude", clis);
    }

    [Fact]
    public void Only_a_receipt_that_the_log_does_not_show_as_a_total_was_written_as_a_difference()
    {
        WriteLog("""[stdout] {"modelUsage":{"m":{"inputTokens":30,"outputTokens":20,"cacheReadInputTokens":10,"cacheCreationInputTokens":0}}}""");
        var reader = new CardRunSessionReader();

        Assert.False(reader.WrittenAsDifference(_folder, Receipt(30, AfterTheWriter)));
        Assert.True(reader.WrittenAsDifference(_folder, Receipt(5, AfterTheWriter)));
        Assert.False(reader.WrittenAsDifference(_folder, Receipt(5, CardRunSessionReader.DifferenceWriterSince.AddSeconds(-1))));
    }

    [Fact]
    public void A_damaged_log_line_does_not_stop_the_ledger()
    {
        WriteLog(
            """{"modelUsage":{"m":{"inputTokens":null,"outputTokens":"20","cacheReadInputTokens":1.5}}}""",
            """{"modelUsage":[1]}""",
            """{"modelUsage":{"m":{"inputTok""",
            """{"modelUsage":{"m":{"inputTokens":30,"outputTokens":20,"cacheReadInputTokens":10}}}""");

        Assert.False(new CardRunSessionReader().WrittenAsDifference(_folder, Receipt(30, AfterTheWriter)));
    }

    [Fact]
    public void Without_a_log_or_a_session_file_nothing_is_proven()
    {
        var reader = new CardRunSessionReader();

        Assert.False(reader.WrittenAsDifference(_folder, Receipt(5, AfterTheWriter)));
        Assert.Empty(reader.Runs(_folder));
    }

    private void WriteLog(params string[] lines)
    {
        var path = TaskPaths.CliOutputLog(_folder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
    }

    private static OrchestratorLogEntry Receipt(int input, DateTime at) => new()
    {
        Ts = at, JobId = "job-1", ParticipantId = "agent:remote-runner:run_1:usage:scope:abc", Topic = "task-receipt",
        TokenUsage = new OrchestratorTokenUsage { Model = "m", InputTokens = input, OutputTokens = 20, CacheReadTokens = 10 },
    };
}
