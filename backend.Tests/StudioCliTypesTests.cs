using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Studio owns its persisted CLI type vocabulary since CodingAgentRunner 0.9.0
/// dropped <c>gemini</c>. These pin the CodingAgentRunner 0.8.0 rules that
/// stored settings, cards and routes depend on.
/// </summary>
public sealed class StudioCliTypesTests
{
    [Fact]
    public void All_keeps_gemini_as_a_selectable_cli()
        => Assert.Equal(["claude", "codex", "gemini"], StudioCliTypes.All);

    [Theory]
    [InlineData("claude", true)]
    [InlineData("Codex", true)]
    [InlineData("GEMINI", true)]
    [InlineData("agy", false)]
    [InlineData("antigravity", false)]
    [InlineData("human", false)]
    [InlineData(" codex ", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValid_accepts_only_selectable_clis_ignoring_case(string? cliType, bool expected)
        => Assert.Equal(expected, StudioCliTypes.IsValid(cliType));

    [Theory]
    [InlineData("GEMINI", "gemini")]
    [InlineData("Codex", "codex")]
    [InlineData("Agy", "agy")]
    [InlineData("antigravity", "antigravity")]
    [InlineData("human", "claude")]
    [InlineData("not-a-cli", "claude")]
    [InlineData(" ", "claude")]
    [InlineData(null, "claude")]
    public void Normalize_keeps_known_ids_and_falls_back_to_claude(string? cliType, string expected)
        => Assert.Equal(expected, StudioCliTypes.Normalize(cliType));

    [Fact]
    public void Gemini_never_normalizes_to_claude_as_it_does_in_the_package()
    {
        Assert.Equal("claude", CodingAgentRunner.Model.CliTypes.Normalize("gemini"));
        Assert.Equal(StudioCliTypes.Gemini, CliTypes.Normalize("gemini"));
        Assert.Equal(CliTypes.Agy, GenericCliExecutionService.CarCliTypeFor(CliTypes.Normalize("gemini")));
    }
}
