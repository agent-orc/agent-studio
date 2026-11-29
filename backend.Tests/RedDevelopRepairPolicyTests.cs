using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RedDevelopRepairPolicyTests
{
    [Theory]
    [InlineData(1, true, false, 119, RedDevelopRepairAction.Revert)]
    [InlineData(0, true, false, 119, RedDevelopRepairAction.FixForward)]
    [InlineData(2, true, false, 119, RedDevelopRepairAction.FixForward)]
    [InlineData(1, false, false, 119, RedDevelopRepairAction.FixForward)]
    [InlineData(1, true, true, 119, RedDevelopRepairAction.FixForward)]
    [InlineData(1, true, false, 120, RedDevelopRepairAction.Revert)]
    [InlineData(0, false, true, 121, RedDevelopRepairAction.FixForward)]
    [InlineData(0, false, false, 60 * 72, RedDevelopRepairAction.FixForward)]
    public void D2DecisionTable(int suspects, bool clean, bool dependent, int incidentMinutes,
        RedDevelopRepairAction expected)
    {
        var decision = RedDevelopRepairPolicy.Decide(new(suspects, clean, dependent,
            TimeSpan.FromMinutes(incidentMinutes)));
        Assert.Equal(expected, decision.Action);
        Assert.NotEmpty(decision.Reason);
    }

    [Fact]
    public void The_vocabulary_has_no_escalation_or_lane_move()
        => Assert.Equal(["Revert", "FixForward", "Hold", "AskOwner"], Enum.GetNames<RedDevelopRepairAction>());

    [Theory]
    [InlineData(TaskStates.AutoReview)]
    [InlineData(TaskStates.HumanReview)]
    [InlineData(TaskStates.Completed)]
    public void An_elapsed_timer_preserves_a_delivery_owned_repair(string lane)
    {
        var decision = RedDevelopRepairPolicy.Decide(new(1, true, false, TimeSpan.FromDays(3), lane));

        Assert.Equal(RedDevelopRepairAction.Hold, decision.Action);
        Assert.Null(decision.Question);
    }

    [Theory]
    [InlineData(TaskStates.Completed, RecurringRepairCardAction.CreateNew)]
    [InlineData(TaskStates.Archive, RecurringRepairCardAction.CreateNew)]
    [InlineData(null, RecurringRepairCardAction.CreateNew)]
    [InlineData(TaskStates.Progress, RecurringRepairCardAction.Attach)]
    [InlineData(TaskStates.AutoReview, RecurringRepairCardAction.Attach)]
    [InlineData(TaskStates.HumanReview, RecurringRepairCardAction.Attach)]
    [InlineData(TaskStates.Backlog, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.Preparation, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.OrchestratorPrep, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.Ready, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.FailedPickup, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.CodeNotComplete, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.Escalated, RecurringRepairCardAction.Reopen)]
    public void A_recurring_fingerprint_never_pulls_a_delivery_or_settled_card_back(string? lane,
        RecurringRepairCardAction expected)
        => Assert.Equal(expected, RedDevelopRepairPolicy.RecurringCard(lane));

    [Fact]
    public void ContainmentHoldsOnlyOverlappingMergesAndEveryReleaseCandidate()
    {
        Assert.False(RedDevelopRepairPolicy.MayMerge(["backend/A.cs"], ["backend/A.cs"]));
        Assert.True(RedDevelopRepairPolicy.MayMerge(["frontend/B.ts"], ["backend/A.cs"]));
        Assert.False(RedDevelopRepairPolicy.MayCreateRelease(true));
        Assert.True(RedDevelopRepairPolicy.MayCreateRelease(false));
    }
}
