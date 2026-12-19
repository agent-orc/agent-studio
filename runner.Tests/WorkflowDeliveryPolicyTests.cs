using Xunit;

namespace AgentRunner.Tests;

public sealed class WorkflowDeliveryPolicyTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Clean_delivery_proceeds_regardless_of_feedback_state(bool feedbackIssued, bool feedbackAvailable)
    {
        var decision = WorkflowDeliveryPolicy.Decide([], feedbackIssued, null, feedbackAvailable);
        Assert.Equal(WorkflowDeliveryAction.Continue, decision.Action);
        Assert.Null(decision.Reason);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public void Changed_paths_offer_at_most_one_available_feedback_turn(
        bool issued, bool available, bool offersFeedback)
    {
        var decision = WorkflowDeliveryPolicy.Decide(
            [".github/workflows/ci.yml", ".github/workflows/nightly.yml"], issued, null, available);
        Assert.Equal(offersFeedback ? WorkflowDeliveryAction.OfferFeedback : WorkflowDeliveryAction.Block, decision.Action);
        Assert.Contains(".github/workflows/ci.yml", decision.Reason);
        Assert.Contains(".github/workflows/nightly.yml", decision.Reason);
        Assert.Contains("Owner step", decision.Reason);
    }

    [Fact]
    public void Recorded_blocker_survives_cleanup_and_restart()
    {
        const string reason = "Workflow delivery blocked for .github/workflows/ci.yml. Owner step required.";
        var decision = WorkflowDeliveryPolicy.Decide([], true, reason);
        Assert.Equal(WorkflowDeliveryAction.Block, decision.Action);
        Assert.Equal(reason, decision.Reason);
    }
}
