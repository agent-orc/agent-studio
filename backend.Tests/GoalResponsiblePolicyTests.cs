using AgentStudio.Goals;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>Who answers for a goal, in order of precedence, and which moves need that member (AGT-5559).</summary>
public sealed class GoalResponsiblePolicyTests
{
    private static readonly TeamMemberActivationV1 Lead = Member("quality-lead", "Quinn");
    private static readonly TeamMemberActivationV1 Owner = Member("product-manager", "Pat");

    [Fact]
    public void The_lead_comes_before_the_owner_and_the_owner_before_the_Owner()
    {
        Assert.Equal("Quinn", GoalResponsiblePolicy.Decide(new(Lead, Owner) { HeldByOwner = true, LeadRole = "quality-lead" }).Name);
        Assert.Equal(new GoalResponsible("@pat", "Pat", "product-manager", true) { InstanceId = "prs_pat" },
            GoalResponsiblePolicy.Decide(new(null, Owner) { HeldByOwner = true, LeadRole = "quality-lead" }));
        Assert.Equal(new GoalResponsible("owner", "Owner", null, true),
            GoalResponsiblePolicy.Decide(new(null, null) { HeldByOwner = true, LeadRole = "quality-lead" }));
    }

    [Theory]
    [InlineData("quality-lead", "product-manager", "quality-lead")]
    [InlineData(null, "product-manager", "product-manager")]
    [InlineData(null, null, null)]
    public void An_unfilled_goal_names_the_lead_role_else_the_role_of_its_owner(string? leadRole, string? ownerRole, string? expected) =>
        Assert.Equal(new GoalResponsible(null, null, expected, false),
            GoalResponsiblePolicy.Decide(new(null, null) { LeadRole = leadRole, OwnerRole = ownerRole }));

    [Theory]
    [InlineData("outcome", "active", false, true)]
    [InlineData("outcome", "active", true, false)]
    [InlineData("outcome", "paused", false, false)]
    [InlineData("outcome", "dropped", false, false)]
    [InlineData("guardrail", "healthy", false, false)]
    public void Only_an_unfilled_Outcome_on_its_way_to_active_is_refused(string type, string to, bool filled, bool refused) =>
        Assert.Equal(refused, GoalResponsiblePolicy.RefusesMove(type, to, new(null, null, null, filled)));

    private static TeamMemberActivationV1 Member(string role, string name) => GoalServiceTests.Activation(role) with
    {
        InstanceId = $"prs_{name.ToLowerInvariant()}", Name = name, DisplayName = name, Handle = $"@{name.ToLowerInvariant()}",
    };
}
