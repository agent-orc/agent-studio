using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TeamMemberItemDecisionPolicyTests
{
    [Theory]
    [InlineData("decision-request", null, "Weekly", "accepted")]
    [InlineData("decision-request", " Accepted ", "Weekly", "accepted")]
    [InlineData("decision-request", "Rejected", null, "rejected")]
    [InlineData("decision-request", "resolved", null, "resolved")]
    [InlineData("objection", "changed", null, "changed")]
    [InlineData("proposal", "deferred", null, "deferred")]
    [InlineData("finding", "resolved", null, "resolved")]
    public void An_answer_that_fits_the_kind_gives_the_outcome(string kind, string? outcome, string? chosen, string expected) =>
        Assert.Equal((expected, null), Decide(kind, outcome, chosen));

    [Theory]
    [InlineData("proposal", "accepted", "Weekly", "Only a decision request takes a chosen option.")]
    [InlineData("objection", null, "Weekly", "Only a decision request takes a chosen option.")]
    [InlineData("decision-request", "rejected", "Weekly", "A chosen option needs the outcome accepted.")]
    [InlineData("decision-request", null, "Monthly", "The decision request has no such option.")]
    [InlineData("decision-request", null, "weekly", "The decision request has no such option.")]
    [InlineData("decision-request", null, "", "The decision request has no such option.")]
    [InlineData("decision-request", null, null, "This outcome is unavailable for the team member item kind.")]
    [InlineData("decision-request", "deferred", null, "This outcome is unavailable for the team member item kind.")]
    [InlineData("proposal", "resolved", null, "This outcome is unavailable for the team member item kind.")]
    [InlineData("finding", "accepted", null, "This outcome is unavailable for the team member item kind.")]
    public void An_answer_that_does_not_fit_is_refused(string kind, string? outcome, string? chosen, string refusal) =>
        Assert.Equal(refusal, Decide(kind, outcome, chosen).Refusal);

    [Fact]
    public void A_request_without_options_takes_no_chosen_option() =>
        Assert.Equal("The decision request has no such option.", TeamMemberItemDecisionPolicy.Decide(
            TeamMemberItemKinds.DecisionRequest, null, new() { ChosenOption = "Weekly" }).Refusal);

    private static (string Outcome, string? Refusal) Decide(string kind, string? outcome, string? chosen) =>
        TeamMemberItemDecisionPolicy.Decide(kind, ["Daily", "Weekly"], new(outcome) { ChosenOption = chosen });
}
