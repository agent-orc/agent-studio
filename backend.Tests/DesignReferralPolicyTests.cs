using AgentStudio.DecisionRecords;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class DesignReferralPolicyTests
{
    [Fact]
    public void Only_an_open_active_referral_with_one_card_can_reach_the_desk()
    {
        const string kind = DesignReviewDecisions.RuleChange;
        var grounds = new DesignDecisionGrounds(kind, "revision", false, null, [], [], [], "Rule change.");
        var start = new StudioDecisionStep(DesignReviewDecisions.GroundsStep, DateTime.UnixEpoch,
            StudioDecisionStatuses.Open, null, null, []) { DesignGrounds = grounds };
        var referral = new StudioDecisionStep(TeamDecisionCoordinator.Outcome, DateTime.UnixEpoch,
            StudioDecisionStatuses.Open, null, null, [])
        {
            TeamDecision = new("flow", TeamDecisionCoordinator.Outcome, kind, TeamDecisionRight.OwnerOnly,
                null, "CARD-1", grounds.ResultSha, false),
        };
        var record = new StudioDecisionRecord("DEC-1", "project", "Accept the change?", [],
            new() { CardKeys = ["CARD-1"] }, [], [start, referral]);

        Assert.True(DesignReferralPolicy.IsCandidate(record));
        Assert.False(DesignReferralPolicy.IsCandidate(record with { Places = new() }));
        Assert.False(DesignReferralPolicy.IsCandidate(record with { Places = new() { CardKeys = [" "] } }));
        Assert.False(DesignReferralPolicy.IsCandidate(record with { Places = new() { CardKeys = ["CARD-1", "CARD-2"] } }));
        Assert.False(DesignReferralPolicy.IsCandidate(record with { Timeline = [] }));
        Assert.False(DesignReferralPolicy.IsCandidate(record with { Timeline = [start] }));
        Assert.False(DesignReferralPolicy.IsCandidate(record with
        {
            Timeline = [start with { DesignGrounds = grounds with { Shadow = true } }, referral],
        }));
        Assert.False(DesignReferralPolicy.IsCandidate(record with
        {
            Timeline = [start, referral with { Status = StudioDecisionStatuses.Decided }],
        }));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(TaskStates.AutoReview, true)]
    [InlineData(TaskStates.HumanReview, true)]
    [InlineData(TaskStates.Completed, false)]
    [InlineData(TaskStates.Archive, false)]
    public void Missing_and_finished_cards_cannot_wait_for_acceptance(string? state, bool expected)
    {
        var card = state is null ? null : new TaskInfo { State = state };
        Assert.Equal(expected, DesignReferralPolicy.CanAwaitAcceptance(card));
    }

    [Fact]
    public void The_current_delivery_must_be_blocked_by_the_same_decision()
    {
        var current = new TaskDesignDecision("DEC-2", DesignReviewDecisions.ReviewUi, "Accept?", null, true);
        Assert.False(DesignReferralPolicy.IsCurrentBlocker(current.Id, []));
        Assert.False(DesignReferralPolicy.IsCurrentBlocker("DEC-1", [current]));
        Assert.False(DesignReferralPolicy.IsCurrentBlocker(current.Id, [current with { BlocksAcceptance = false }]));
        Assert.True(DesignReferralPolicy.IsCurrentBlocker(current.Id, [current]));
    }
}
