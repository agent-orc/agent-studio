using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TeamMemberNamesTests
{
    [Theory]
    [InlineData("V3", null)]
    [InlineData("V4", "stars")]
    [InlineData("V4", "rivers")]
    [InlineData("V4", "minerals")]
    [InlineData("V5", null)]
    public void Exhausted_strategies_use_neutral_names_then_the_next_free_number(string kind, string? theme)
    {
        var strategy = new TeamMemberNamingStrategy(kind, theme, kind == "V5" ? ["Cypress"] : null);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preferred = kind switch
        {
            "V3" => TeamMemberNames.Neutral.Where(name => name.StartsWith('Q')),
            "V4" => TeamMemberNames.Themes[theme!],
            _ => strategy.Names!,
        };

        foreach (var name in preferred)
            Assert.True(used.Add(TeamMemberNames.Next(strategy, "Quality", "AGT", used)));
        Assert.True(used.SetEquals(preferred));
        var fallback = TeamMemberNames.Neutral.First(name => !used.Contains(name));
        Assert.Equal(fallback, TeamMemberNames.Next(strategy, "Quality", "AGT", used));
        used.UnionWith(TeamMemberNames.Neutral);
        Assert.Equal("Quinn 2", TeamMemberNames.Next(strategy, "Quality", "AGT", used));
        used.Add("QUINN 2");
        Assert.Equal("Avery 2", TeamMemberNames.Next(strategy, "Quality", "AGT", used));
    }

    [Fact]
    public void Installation_default_writes_no_naming_strategy_into_the_team_file()
    {
        var content = System.Text.Json.JsonSerializer.Serialize(new TeamDefinition(1, [], [], []), TeamDefinition.Json);
        Assert.DoesNotContain("namingStrategy", content, StringComparison.Ordinal);
        Assert.Null(TeamDefinition.Parse(content).NamingStrategy);
    }

    [Theory]
    [InlineData("\"V3\"", null)]
    [InlineData("""{"kind":"V5","names":["Cypress","Kestrel"],"order":"random"}""", null)]
    [InlineData("""{"kind":"V4"}""", "naming-strategy")]
    [InlineData("""{"kind":"V5","names":["Cypress","cypress"]}""", "naming-strategy")]
    public void Editor_check_reports_an_invalid_naming_strategy(string strategy, string? code)
    {
        using var document = System.Text.Json.JsonDocument.Parse(strategy);
        var team = new TeamDefinition(1, [], [], [], document.RootElement.Clone());
        var issues = TeamDefinitionValidator.CheckStructure(new TeamScope("ws"), team);
        Assert.Equal(code, issues.SingleOrDefault()?.Code);
    }

    [Fact]
    public void Catalogues_meet_the_minimum_unique_counts()
    {
        Assert.True(TeamMemberNames.Neutral.Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 200);
        foreach (var theme in TeamMemberNames.Themes.Values)
            Assert.True(theme.Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 100);
    }

    [Fact]
    public void Random_team_list_only_selects_unused_names()
    {
        var strategy = new TeamMemberNamingStrategy("V5", Names: ["Cypress", "Kestrel"], Order: "random");
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CYPRESS" };
        Assert.Equal("Kestrel", TeamMemberNames.Next(strategy, "Quality", "AGT", used));
        used.Add("Kestrel");
        Assert.Equal("Quinn", TeamMemberNames.Next(strategy, "Quality", "AGT", used));
    }

    [Fact]
    public void Missing_settings_use_the_neutral_default_for_every_place()
    {
        var empty = new Dictionary<string, string>();
        foreach (var place in new TeamMemberPlace[] { new("installation", "inst"), new("workspace", "ws"), new("project", "p") })
            Assert.Equal(TeamMemberNamingStrategy.Default, TeamMemberNamingSettings.Resolve(empty, "ws", place));
    }
}
