using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5281: pausing an Outcome holds its Ready cards; running cards finish.
/// Direct matrix over <see cref="GoalPausePickupPolicy"/>.
/// </summary>
public sealed class GoalPausePickupPolicyTests
{
    // clock-independent: the pause dates are fixture data the rule never compares with now.
    private static readonly GoalPaused Paused = new("AGT-G7", new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero),
        new DateOnly(2027, 1, 15));

    [Fact]
    public void A_ready_card_of_a_paused_goal_is_refused_and_admitted_after_resume()
    {
        var held = GoalPausePickupPolicy.Decide(new GoalPickupFacts("AGT-1", "AGT-G7", true, [Paused]));

        Assert.False(held.Admit);
        Assert.Equal(GoalPausePickupPolicy.GoalPausedReason, held.Reason);
        Assert.Equal("goal-paused", held.Reason);
        Assert.Same(Paused, held.Goal);

        var resumed = GoalPausePickupPolicy.Decide(new GoalPickupFacts("AGT-1", "AGT-G7", true, []));
        Assert.True(resumed.Admit);
        Assert.Equal(GoalPausePickupPolicy.GoalNotPausedReason, resumed.Reason);
        Assert.Null(resumed.Goal);
    }

    [Fact]
    public void A_running_card_of_a_paused_goal_is_not_touched()
    {
        var running = GoalPausePickupPolicy.Decide(new GoalPickupFacts("AGT-1", "AGT-G7", false, [Paused]));

        Assert.True(running.Admit);
        Assert.Equal(GoalPausePickupPolicy.NotInPickupLaneReason, running.Reason);
        Assert.Null(running.Goal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_card_without_a_goal_link_is_admitted(string? goalKey)
    {
        var decision = GoalPausePickupPolicy.Decide(new GoalPickupFacts("AGT-1", goalKey, true, [Paused]));

        Assert.True(decision.Admit);
        Assert.Equal(GoalPausePickupPolicy.NoGoalReason, decision.Reason);
    }

    [Fact]
    public void Only_the_paused_goal_holds_and_the_key_match_ignores_case_and_padding()
    {
        Assert.True(GoalPausePickupPolicy.Decide(new GoalPickupFacts("AGT-1", "AGT-G8", true, [Paused])).Admit);
        var held = GoalPausePickupPolicy.Decide(new GoalPickupFacts("AGT-1", " agt-g7 ", true, [Paused]));
        Assert.False(held.Admit);
        Assert.Equal("AGT-G7", held.Goal!.GoalKey);
    }
}
