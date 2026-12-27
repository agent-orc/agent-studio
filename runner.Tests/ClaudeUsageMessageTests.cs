using AgentStudio.CliHosting;
using Xunit;

namespace AgentRunner.Tests;

// clock-independent: the dates are parser input and never meet "now".

public sealed class ClaudeUsageMessageTests
{
    internal const string RecordedLine = """
        {"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1798545600,"rateLimitType":"seven_day","isUsingOverage":false,"unifiedWindows":{"seven_day":{"utilization":0.2,"resetsAt":1798545600,"status":"allowed"}},"usageScopes":{"others":{"264d05e766ec":{"utilization":0.01,"resets_at":1798545600,"at_limit":false}}}}}
        """;

    [Fact]
    public void ReadsTheRecordedLine()
    {
        var window = Assert.Single(ClaudeUsageMessage.Read(RecordedLine));
        Assert.Equal("Weekly (all models)", window.Label);
        Assert.Equal(20, window.UsedPct);
        Assert.Equal(new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc), window.ResetAt);
        Assert.Equal(DateTimeKind.Utc, window.ResetAt!.Value.Kind);
    }

    [Fact]
    public void ReadsBothWindowsWithTheLabelsOfTheUsagePanel()
    {
        var windows = ClaudeUsageMessage.Read(Line(
            """{"five_hour":{"utilization":0.014},"seven_day":{"utilization":0.29},"seven_day_opus":{"utilization":0.5}}"""));
        Assert.Equal([("Current session (5h)", 1d), ("Weekly (all models)", 29d)],
            windows.Select(window => (window.Label, window.UsedPct!.Value)));
    }

    [Theory]
    [InlineData("0.996", 99)]
    [InlineData("1", 100)]
    [InlineData("1.2", 100)]
    public void RoundsDownAndStopsAtOneHundred(string utilization, double expected)
        => Assert.Equal(expected, Assert.Single(ClaudeUsageMessage.Read(
            Line($$$"""{"seven_day":{"utilization":{{{utilization}}}}}"""))).UsedPct);

    [Fact]
    public void TheLastLineWithWindowsCounts()
    {
        var output = string.Join('\n', RecordedLine, Line("""{"seven_day":{"utilization":0.4}}"""),
            """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed"}}""");
        Assert.Equal(40, Assert.Single(ClaudeUsageMessage.Read(output)).UsedPct);
    }

    [Fact]
    public void AcceptsSnakeCaseNames()
    {
        var window = Assert.Single(ClaudeUsageMessage.Read(
            """{"type":"rate_limit_event","rate_limit_info":{"unified_windows":{"seven_day":{"utilization":0.2,"resets_at":1798545600}}}}"""));
        Assert.Equal(new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc), window.ResetAt);
    }

    [Fact]
    public void SkipsBrokenLinesAndWindowsWithoutANumber()
    {
        var output = string.Join('\n', "{\"type\":\"rate_limit_event\",", "[\"rate_limit_event\"]",
            Line("""{"five_hour":{"utilization":"0.5"},"seven_day":{"utilization":0.2}}"""));
        Assert.Equal("Weekly (all models)", Assert.Single(ClaudeUsageMessage.Read(output)).Label);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"unifiedWindows\":")]
    [InlineData("{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed\"}}")]
    [InlineData("{\"type\":\"rate_limit_event\",\"rate_limit_info\":null}")]
    public void OutputWithoutWindowsGivesAnEmptyList(string output)
        => Assert.Empty(ClaudeUsageMessage.Read(output));

    internal static string Line(string windows)
        => $$$"""{"type":"rate_limit_event","rate_limit_info":{"unifiedWindows":{{{windows}}}}}""";
}
