using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>Repair decisions follow lane ownership across the two-hour boundary (AGT-4102).</summary>
public sealed class RedDevelopRepairOwnershipTests
{
    [Theory]
    [InlineData(TaskStates.AutoReview)]
    [InlineData(TaskStates.HumanReview)]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.Archive)]
    public void Review_gate_integration_and_settled_deliveries_are_held(string state)
    {
        var decision = RedDevelopRepairPolicy.Decide(new(1, true, false, TimeSpan.FromMinutes(119), state));
        Assert.Equal(RedDevelopRepairAction.Hold, decision.Action);
        Assert.Null(decision.Question);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TaskStates.Backlog)]
    [InlineData(TaskStates.Preparation)]
    [InlineData(TaskStates.OrchestratorPrep)]
    [InlineData(TaskStates.Ready)]
    [InlineData(TaskStates.Progress)]
    [InlineData(TaskStates.FailedPickup)]
    [InlineData(TaskStates.CodeNotComplete)]
    [InlineData(TaskStates.Escalated)]
    public void Repairs_outside_delivery_keep_the_repair_route_before_two_hours(string? state)
    {
        Assert.Equal(RedDevelopRepairAction.Revert,
            RedDevelopRepairPolicy.Decide(new(1, true, false, TimeSpan.FromMinutes(119), state)).Action);
        Assert.Equal(RedDevelopRepairAction.FixForward,
            RedDevelopRepairPolicy.Decide(new(0, false, false, TimeSpan.FromMinutes(119), state)).Action);
    }

    [Theory]
    [InlineData(null, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.Backlog, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.Preparation, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.OrchestratorPrep, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.Ready, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.Progress, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.FailedPickup, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.CodeNotComplete, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.AutoReview, RedDevelopRepairAction.Hold)]
    [InlineData(TaskStates.Escalated, RedDevelopRepairAction.FixForward)]
    [InlineData(TaskStates.HumanReview, RedDevelopRepairAction.Hold)]
    [InlineData(TaskStates.Completed, RedDevelopRepairAction.Hold)]
    [InlineData(TaskStates.Archive, RedDevelopRepairAction.Hold)]
    public void At_two_hours_lane_ownership_still_applies_without_an_owner_question(
        string? state, RedDevelopRepairAction expected)
    {
        var decision = RedDevelopRepairPolicy.Decide(new(0, false, false, TimeSpan.FromHours(2), state));
        Assert.Equal(expected, decision.Action);
        Assert.Equal(RedDevelopRepairAction.FixForward, decision.Repair);
        Assert.Null(decision.Question);
    }
}
