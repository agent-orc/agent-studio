using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Claude <c>rate_limit_event</c> frames reach the run as typed
/// <see cref="CliRunEvent.RateLimitObserved"/> events through the Claude
/// behavior's line mapping. Since CodingAgentRunner 0.10.0 the packaged adapter
/// owns the tolerant read, so Studio's former mapping shim is gone; these
/// tests pin the forms the shim used to cover.
/// </summary>
public class ClaudeRateLimitEventParserTests
{
    [Fact]
    public void Claude_run_maps_the_legacy_camel_case_frame()
    {
        const string frame = """
        {"type":"rate_limit_event","rate_limit_info":{"rateLimitType":"five_hour","status":"allowed","resetsAt":1777999999,"overageStatus":"allowed","isUsingOverage":false}}
        """;

        var mapped = Assert.IsType<CliRunEvent.RateLimitObserved>(Assert.Single(Map(frame)));

        Assert.Equal("5-hour", mapped.Window);
        Assert.Equal("allowed", mapped.Status);
        Assert.Equal(1777999999L, mapped.ResetsAt);
        Assert.Equal("allowed", mapped.OverageStatus);
        Assert.False(mapped.IsUsingOverage);
    }

    [Fact]
    public void Claude_run_maps_snake_case_strings_and_ignores_unknown_fields()
    {
        const string frame = """
        {"type":"rate_limit_event","unknown_top_level":{"future":true},"rate_limit_info":{"rate_limit_type":"seven_day","status":"allowed_warning","resets_at":"2026-07-30T12:00:00Z","overage_status":"not_allowed","is_using_overage":"true","future_field":[1,2,3]}}
        """;

        var mapped = Assert.IsType<CliRunEvent.RateLimitObserved>(Assert.Single(Map(frame)));

        Assert.Equal("weekly", mapped.Window);
        Assert.Equal("allowed_warning", mapped.Status);
        Assert.Equal(new DateTimeOffset(2026, 7, 30, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), mapped.ResetsAt);
        Assert.Equal("not_allowed", mapped.OverageStatus);
        Assert.True(mapped.IsUsingOverage);
    }

    [Theory]
    [InlineData("1777999999000")]
    [InlineData("1777999999.25")]
    public void Claude_run_reads_a_reset_in_milliseconds_or_fractional_seconds_as_the_same_moment(string resetsAt)
    {
        var frame = "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"rateLimitType\":\"five_hour\",\"status\":\"rejected\",\"resetsAt\":"
                    + resetsAt + "}}";

        var mapped = Assert.IsType<CliRunEvent.RateLimitObserved>(Assert.Single(Map(frame)));

        Assert.Equal(1777999999L, mapped.ResetsAt);
    }

    [Theory]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":null,"future":42}""")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{"status":{"future":"shape"},"resetsAt":[]}}""")]
    public void Claude_run_survives_unreadable_optional_fields(string frame)
    {
        var exception = Record.Exception(() => Map(frame));

        Assert.Null(exception);
        Assert.All(Map(frame), evt =>
        {
            var mapped = Assert.IsType<CliRunEvent.RateLimitObserved>(evt);
            Assert.Null(mapped.Window);
            Assert.Equal(0, mapped.ResetsAt);
        });
    }

    private static List<CliRunEvent> Map(string frame)
    {
        var configuration = new ConfigurationBuilder().Build();
        var claude = GenericCliExecutionService.ForClaude(NullLogger<GenericCliExecutionService>.Instance, configuration);
        return claude.MapLineToRunEvents("::test-job", new CliOutputLine
        {
            Stream = "stdout",
            Text = frame,
            Timestamp = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc),
        }).ToList();
    }
}
