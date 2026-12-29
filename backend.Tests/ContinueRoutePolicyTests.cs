using AgentStudio.Runner;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ContinueRoutePolicyTests
{
    private static readonly TaskInfo Card = new()
    {
        CliType = CliTypes.Claude, Model = ModelIds.ClaudeOpus56, ThinkingLevel = "medium",
    };

    [Fact]
    public void No_fields_leave_selection_to_the_existing_card()
    {
        var (route, error) = ContinueRoutePolicy.Resolve(Card, null, null, null);
        Assert.Null(error);
        Assert.Null(route);
    }

    [Theory]
    [InlineData(null, null, "high", CliTypes.Claude, ModelIds.ClaudeOpus56, "high")]
    [InlineData(null, ModelIds.ClaudeSonnet56, null, CliTypes.Claude, ModelIds.ClaudeSonnet56, "medium")]
    [InlineData(CliTypes.Codex, null, null, CliTypes.Codex, ModelIds.Gpt62Sol, "medium")]
    [InlineData(CliTypes.Codex, ModelIds.Gpt62Sol, "high", CliTypes.Codex, ModelIds.Gpt62Sol, "high")]
    public void Resolve_combines_compatible_card_defaults_and_round_fields(string? cli, string? model,
        string? level, string expectedCli, string expectedModel, string expectedLevel)
    {
        var (route, error) = ContinueRoutePolicy.Resolve(Card, cli, model, level);
        Assert.Null(error);
        Assert.NotNull(route);
        Assert.Equal((expectedCli, expectedModel, expectedLevel), (route.CliType, route.Model, route.ThinkingLevel));
    }

    [Theory]
    [InlineData("unknown-provider", null, null)]
    [InlineData(CliTypes.Codex, ModelIds.ClaudeOpus56, "high")]
    [InlineData(null, ModelIds.Gpt62Sol, null)]
    [InlineData(CliTypes.Codex, ModelIds.Gpt62Sol, "unknown-level")]
    public void Invalid_fields_refuse_the_whole_route(string? cli, string? model, string? level)
    {
        var (route, error) = ContinueRoutePolicy.Resolve(Card, cli, model, level);
        Assert.Null(route);
        Assert.NotNull(error);
    }
}
