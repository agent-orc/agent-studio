using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class AcceptanceTeamDecisionPolicyTests
{
    [Theory]
    [InlineData(IntegrationStatuses.Integrated, false, false, null, true)]
    [InlineData(IntegrationStatuses.Integrated, true, false, null, false)]
    [InlineData(IntegrationStatuses.Integrated, false, true, null, false)]
    [InlineData(IntegrationStatuses.Pending, false, false, null, false)]
    [InlineData(IntegrationStatuses.MergedLocally, false, false, null, false)]
    [InlineData(IntegrationStatuses.Integrated, false, false, "coding", false)]
    [InlineData(IntegrationStatuses.Integrated, false, false, "task", false)]
    [InlineData(IntegrationStatuses.Integrated, false, false, "bug", false)]
    public void Only_held_cards_with_integrated_delivery_and_no_gate_failure_are_eligible(
        string status, bool failed, bool batchRefused, string? keptKind, bool expected)
    {
        var card = new TaskInfo { State = TaskStates.HumanReview, Mode = TaskModes.Coding, TaskType = TaskTypes.Bug };
        var right = new TeamDecisionRight(OperatorOperationIds.CardAcceptance, TeamDecisionRight.WithSecondOpinion,
            "@member", new("workspace", "project"), OwnerKeptCardKinds: keptKind is null ? [] : [keptKind]);
        var integration = new TaskIntegrationStatus { Status = status, Verification = new() { GateFailed = failed } };
        Assert.Equal(expected, AcceptanceTeamDecisions.Eligible(card, right, integration, true, batchRefused));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("shadow", true)]
    [InlineData("act", true)]
    [InlineData("unknown", false)]
    public void Team_right_mode_defaults_to_shadow_and_invalid_values_are_refused(string? mode, bool valid)
    {
        var scope = new TeamScope("workspace", "project");
        var right = new TeamDecisionRight(OperatorOperationIds.CardAcceptance, TeamDecisionRight.WithSecondOpinion,
            "@member", scope, mode);
        var definition = new TeamDefinition(1, [], [], [right]);
        Assert.Equal(valid, TeamDefinitionValidator.CheckStructure(scope, definition).Count == 0);
        var roundTrip = TeamDefinition.Parse(System.Text.Json.JsonSerializer.Serialize(definition, TeamDefinition.Json));
        Assert.Equal(mode, roundTrip.Rights[0].Mode);
    }
}
