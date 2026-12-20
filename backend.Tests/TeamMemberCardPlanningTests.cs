using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TeamMemberCardPlanningTests
{
    private static readonly TeamMemberCardPlanGround Ground = new("project", "Brief",
        [new("developer", "Developer", "codex", "model", "high")], []);
    private static readonly TeamMemberPlannedCard Card = new("Title", "Summary", "Prompt", "developer", []);

    [Fact]
    public void Plan_validates_all_cards_before_publication()
    {
        Assert.Null(TeamMemberCardPlanning.Validate([Card, Card with { Title = "Second", DependsOn = [1] }], Ground));
        Assert.Equal("card-plan-limit", TeamMemberCardPlanning.Validate(Enumerable.Repeat(Card, 21).ToArray(), Ground));
        Assert.Equal("invalid-card-plan", TeamMemberCardPlanning.Validate([Card with { DependsOn = [1] }], Ground));
        Assert.Equal("invalid-card-plan", TeamMemberCardPlanning.Validate([Card, Card], Ground));
        Assert.Equal("card-plan-member-out-of-scope", TeamMemberCardPlanning.Validate([Card with { MemberId = "other" }], Ground));
        Assert.Equal("card-plan-not-granted", TeamMemberCardPlanning.Validate([Card], null));
    }
}
