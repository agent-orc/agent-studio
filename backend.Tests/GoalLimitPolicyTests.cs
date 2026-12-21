using AgentStudio.Goals;
using Xunit;

namespace AgentStudio.Tests;

public sealed class GoalLimitPolicyTests
{
    [Theory]
    [InlineData("create-card")]
    [InlineData("order-ready")]
    [InlineData("start-follow-up")]
    [InlineData("request-owner-decision")]
    [InlineData("move-milestone")]
    [InlineData("write-journal")]
    public void Default_team_actions_are_allowed_unless_restricted(string action)
    {
        Assert.Equal(GoalActionPermission.Allowed, GoalLimitPolicy.Classify(action));
        Assert.Equal(GoalActionPermission.OwnerNeeded, GoalLimitPolicy.Classify(action, touchesHardLimit: true));
        Assert.Equal(GoalActionPermission.OwnerNeeded, GoalLimitPolicy.Classify(action, new GoalLimits([action], [])));
        Assert.Equal(GoalActionPermission.Forbidden, GoalLimitPolicy.Classify(action, new GoalLimits([action], [action])));
        Assert.Equal(GoalActionPermission.Forbidden,
            GoalLimitPolicy.Classify(action, new GoalLimits([], [action]), touchesHardLimit: true));
    }

    [Theory]
    [InlineData("change-budget")]
    [InlineData("change-milestone-criteria")]
    [InlineData("change-reached-or-missed-milestone-date")]
    [InlineData("drop-goal")]
    [InlineData("achieve-goal")]
    [InlineData("pause-goal")]
    [InlineData("production-deploy")]
    [InlineData("user-data-restore")]
    [InlineData("unrecognized-action")]
    public void Default_owner_actions_and_unknown_actions_need_owner(string action)
    {
        Assert.Equal(GoalActionPermission.OwnerNeeded, GoalLimitPolicy.Classify(action));
        Assert.Equal(GoalActionPermission.OwnerNeeded, GoalLimitPolicy.Classify(action, new GoalLimits([], [])));
        Assert.Equal(GoalActionPermission.Forbidden, GoalLimitPolicy.Classify(action, new GoalLimits([], [action])));
    }

    [Theory]
    [InlineData("firewall-change")]
    [InlineData("network-policy-change")]
    [InlineData("production-switch-over")]
    [InlineData("purchase")]
    [InlineData("paid-plan")]
    [InlineData("credential-create")]
    [InlineData("credential-rotate")]
    public void Built_in_forbidden_actions_cannot_be_relaxed(string action)
    {
        Assert.Equal(GoalActionPermission.Forbidden, GoalLimitPolicy.Classify(action));
        Assert.Equal(GoalActionPermission.Forbidden, GoalLimitPolicy.Classify(action, new GoalLimits([], [])));
        Assert.Equal(GoalActionPermission.Forbidden,
            GoalLimitPolicy.Classify(action, new GoalLimits([action], []), touchesHardLimit: true));
        Assert.Equal(GoalActionPermission.Forbidden, GoalLimitPolicy.Classify(action.ToUpperInvariant()));
    }
}
