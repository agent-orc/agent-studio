using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ReviewRedTestPolicyTests
{
    private static readonly ReviewRedTestFacts Unrepaired = new(false, true, false, false, false, false);

    [Fact]
    public void An_unrepaired_red_test_opens_a_repair()
        => Assert.Equal(ReviewRedTestAction.OpenRepair, ReviewRedTestPolicy.Decide(Unrepaired).Action);

    [Fact]
    public void Evidence_joins_an_open_repair_even_while_the_test_is_quarantined()
        => Assert.Equal(ReviewRedTestAction.AddEvidence,
            ReviewRedTestPolicy.Decide(Unrepaired with { NamedByOpenRepair = true, Quarantined = true }).Action);

    [Fact]
    public void A_known_foreign_quarantined_or_repaired_result_changes_nothing()
        => Assert.All(new[]
        {
            Unrepaired with { AlreadyRecorded = true, NamedByOpenRepair = true },
            Unrepaired with { ComparedCommitOnIntegrationBranch = false, NamedByOpenRepair = true },
            Unrepaired with { Quarantined = true },
            Unrepaired with { PassedOnLaterTip = true },
            Unrepaired with { RepairedAfterComparison = true },
        }, facts => Assert.Equal(ReviewRedTestAction.Drop, ReviewRedTestPolicy.Decide(facts).Action));

    [Theory]
    [InlineData(TaskStates.Ready, false)]
    [InlineData(TaskStates.Progress, false)]
    [InlineData(TaskStates.HumanReview, false)]
    [InlineData(TaskStates.Completed, true)]
    [InlineData(TaskStates.Archive, true)]
    [InlineData(null, true)]
    public void A_settled_or_missing_repair_card_closes_a_review_incident(string? lane, bool closes)
        => Assert.Equal(closes, ReviewRedTestPolicy.ClosesWithRepair(lane));
}
