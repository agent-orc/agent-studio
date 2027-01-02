using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.Tokens;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5870: each role says from stored facts whether the card fits.</summary>
public sealed class CardStatementPolicyTests
{
    private static readonly CardConditions None = new(false, null, null, null, []);

    private static DateTimeOffset At(int hour) => new(2026, 12, 28, hour, 33, 0, TimeSpan.Zero);

    private static CardReviewRound Round(int number, string outcome, params (string Aspect, string Status, string Summary)[] verdicts)
        => CardStatementPolicy.Round(new(number, "rev_" + number, At(number), "sha", outcome, "host-1", null,
            verdicts.Select(item => new ReviewVerdictDto(item.Aspect, item.Status, "", item.Summary)).ToArray()));

    private static CardConditions Conditions(params (string State, bool Checked)[] items)
        => new(true, "rev_1", 1, At(1), items.Select((item, index) => new CardCondition(index + 1, $"Condition {index + 1}.", item.State, null, null, null,
            null, item.Checked ? new("Riley", At(5), "I opened the page.") : null)).ToArray());

    private static readonly CardReviewRound Passed = Round(3, ReviewOutcomeKinds.Pass,
        ("requirement-fit", "pass", "All four conditions hold. The tests show it."), ("code-quality", "pass", "Small and clear."),
        ("documentation-impact", "concerns", "One page is old."), ("tests-and-evidence", "pass", "Covered."),
        ("visual-review", "not-applicable", "No picture."));

    [Fact]
    public void A_round_has_one_entry_per_row_and_its_worst_state_as_result()
    {
        Assert.Equal([("requirements", "passed"), ("code", "passed"), ("documentation", "remarks"), ("tests", "passed"), ("look", null)],
            Passed.Aspects.Select(aspect => (aspect.Topic, aspect.State)));
        Assert.Equal(CardReviewResults.Remarks, Passed.Result);

        Assert.Equal(CardReviewResults.Passed, Round(1, ReviewOutcomeKinds.Pass, ("requirement-fit", "pass", "")).Result);
        Assert.Equal(CardReviewResults.Failed, Round(1, ReviewOutcomeKinds.ProductFailure, ("requirement-fit", "pass", "")).Result);
        var checks = Round(1, ReviewOutcomeKinds.Pass, ("requirement-fit", "pass", ""), ("build-tests", "block", "A test fails."), ("lint", "pass", ""));
        Assert.Equal((CardReviewResults.Failed, 2, "checks"), (checks.Result, checks.Aspects.Count, checks.Aspects[1].Topic));
        Assert.Equal(CardReviewResults.CouldNotRun, Round(1, ReviewOutcomeKinds.ReviewInfra).Result);
    }

    [Fact]
    public void The_quality_lead_reads_four_aspects_of_the_latest_round_and_the_conditions()
    {
        var fits = CardStatementPolicy.Quality([Round(1, "Pass", ("requirement-fit", "block", "Old.")), Passed], Conditions(("proven", false), ("partly", true)));
        // A remark on the documentation belongs to another role.
        Assert.Equal((CardStatementStates.Fits, "All four conditions hold.", 0), (fits.State, fits.Headline, fits.Objections));
        Assert.Equal(new("Review round 3, Requirements, Code and Tests and proof", At(3)), fits.Source);
        Assert.EndsWith("2 of 2 conditions are proven or were checked again.", fits.Text);

        var remark = CardStatementPolicy.Quality([Round(1, "Pass", ("requirement-fit", "concerns", "The phone view is not shown."), ("code-quality", "pass", ""))], None);
        Assert.Equal((CardStatementStates.Objection, "The phone view is not shown.", 1, "Review round 1, Requirements"),
            (remark.State, remark.Headline, remark.Objections, remark.Source.Label));

        var open = CardStatementPolicy.Quality([Passed], Conditions(("proven", false), ("open", false)));
        Assert.Equal((CardStatementStates.Objection, "Not fully proven: Condition 2.", 1), (open.State, open.Headline, open.Objections));

        var blocked = CardStatementPolicy.Quality([Round(1, "ProductFailure", ("requirement-fit", "pass", "Fine."), ("code-quality", "block", "The list is read twice."))], None);
        Assert.Equal((CardStatementStates.DoesNotFit, "The list is read twice."), (blocked.State, blocked.Headline));
    }

    [Fact]
    public void A_remark_on_the_requirements_ends_when_each_of_its_conditions_was_checked()
    {
        CardReviewRound[] rounds = [Round(1, "Pass", ("requirement-fit", "concerns", "The phone view is not shown."))];

        Assert.Equal(1, CardStatementPolicy.Quality(rounds, Conditions(("proven", false), ("partly", false))).Objections);
        Assert.Equal(CardStatementStates.Fits, CardStatementPolicy.Quality(rounds, Conditions(("proven", false), ("partly", true))).State);
        Assert.Equal(CardStatementStates.Objection, CardStatementPolicy.Quality(rounds, Conditions(("proven", false))).State);
    }

    [Fact]
    public void The_review_lead_repeats_its_verdict_else_the_result_of_the_latest_round()
    {
        var accept = CardStatementPolicy.Review([Passed], new("accept", "I opened the page. It works.", At(6)));
        Assert.Equal((CardStatementStates.Fits, "I opened the page.", new CardStatementSource("Acceptance verdict", At(6))), (accept.State, accept.Headline, accept.Source));
        Assert.Equal(CardStatementStates.DoesNotFit, CardStatementPolicy.Review([Passed], new("reject", "It is late.", At(6))).State);

        Assert.Equal((CardStatementStates.Objection, 1), (CardStatementPolicy.Review([Passed], null).State, CardStatementPolicy.Review([Passed], null).Objections));
        Assert.Equal((CardStatementStates.Fits, "Review round 1 passed."), Of(Round(1, "Pass", ("code-quality", "pass", ""))));
        Assert.Equal((CardStatementStates.DoesNotFit, "Review round 1 did not pass."), Of(Round(1, "ProductFailure", ("code-quality", "block", ""))));
        Assert.Equal((CardStatementStates.Waits, "Review round 1 could not run to its end."), Of(Round(1, ReviewOutcomeKinds.ReviewInfra)));

        static (string, string) Of(CardReviewRound round) => (CardStatementPolicy.Review([round], null).State, CardStatementPolicy.Review([round], null).Headline);
    }

    [Fact]
    public void Before_the_first_review_the_leads_wait()
    {
        foreach (var words in new[] { CardStatementPolicy.Quality([], None), CardStatementPolicy.Review([], null) })
            Assert.Equal((CardStatementStates.Waits, "Waits for the first review.", (DateTimeOffset?)null), (words.State, words.Headline, words.Source.At));
        Assert.Equal(CardStatementStates.Waits, CardStatementPolicy.Quality([Round(1, ReviewOutcomeKinds.ReviewInfra)], None).State);
    }

    [Fact]
    public void The_release_manager_follows_the_merge_the_full_check_and_the_deploy()
    {
        var delivered = new CardDeliveryResponse(false, "develop", At(4), IntegrationStatuses.Pending, null, new("waiting", null), [],
            new(false, null, new(true, 1), []));
        var merged = delivered with { IntegrationStatus = IntegrationStatuses.Integrated, Merge = new(At(5), "sha", null) };
        (string, string) Of(CardDeliveryResponse delivery) => (CardStatementPolicy.Release(delivery).State, CardStatementPolicy.Release(delivery).Headline);

        Assert.Equal((CardStatementStates.Waits, "Waits for a delivery."), Of(delivered with { DeliveredAt = null }));
        Assert.Equal((CardStatementStates.Waits, "Not on develop yet."), Of(delivered));
        Assert.Equal((CardStatementStates.DoesNotFit, "Could not be merged into develop."), Of(delivered with { IntegrationStatus = IntegrationStatuses.ConflictSkipped }));
        Assert.Equal((CardStatementStates.Waits, "Only a part of the change is on develop."), Of(merged with { IntegrationStatus = IntegrationStatuses.Partial }));
        Assert.Equal((CardStatementStates.Waits, "Already on develop. Its full check has not run yet."), Of(merged));
        Assert.Equal((CardStatementStates.Waits, "Already on develop. Its full check is running."), Of(merged with { FullCheck = new("running", null) }));
        Assert.Equal((CardStatementStates.DoesNotFit, "Already on develop, but its full check is red."), Of(merged with { FullCheck = new("red", At(6)) }));
        var green = merged with { FullCheck = new("green", At(6)) };
        Assert.Equal((CardStatementStates.Fits, "Already on develop. Goes live with the next deploy."), Of(green));
        Assert.Equal(new CardStatementSource("Merge and full check", At(6)), CardStatementPolicy.Release(green).Source);
        Assert.Equal((CardStatementStates.Fits, "Already on develop."), Of(green with { Deploys = null }));
        Assert.Equal("The project runs no full check.", CardStatementPolicy.Release(merged with { FullCheck = null }).Text);
        Assert.Equal((CardStatementStates.Fits, "Live with deploy 7."), Of(green with { Deploys = new(true, "7", null,
            [new("7", "7", At(7), At(8), "succeeded", 1, null, null, true)]) }));
        Assert.Equal((CardStatementStates.Fits, "Nothing to merge or to deploy."), Of(delivered with { Document = true }));
    }

    [Fact]
    public void The_cost_controller_compares_with_three_times_the_median()
    {
        CardCostFigure Cost(decimal? usd) => new(true, usd, true, [], 0);
        (string, string) Of(decimal? usd, CardCostMedian? median) => (CardStatementPolicy.Cost(Cost(usd), median, 30).State, CardStatementPolicy.Cost(Cost(usd), median, 30).Headline);
        var median = CardCostFold.Median([4m, 0m, 2m, 9m, 3m]);

        Assert.Equal(new CardCostMedian(3.5m, 4), median);
        Assert.Null(CardCostFold.Median([0m]));
        Assert.Equal((CardStatementStates.Fits, "Cost $10.50, 3.0 times the median of the project."), Of(10.5m, median));
        Assert.Equal((CardStatementStates.DoesNotFit, "Cost $10.51, more than 3 times the median of the project."), Of(10.51m, median));
        Assert.Equal(CardStatementStates.Waits, Of(null, median).Item1);
        Assert.Equal((CardStatementStates.Waits, "Cost $4.00 so far, with nothing to compare it with."), Of(4m, null));
        Assert.Contains("not counted", CardStatementPolicy.Cost(Cost(4m) with { Complete = false }, median, 30).Text);
    }

    [Fact]
    public void A_headline_is_one_sentence_of_at_most_ninety_characters()
    {
        Assert.Equal("It holds.", CardStatementPolicy.Headline("It holds. The rest follows."));
        Assert.InRange(CardStatementPolicy.Headline(string.Join(' ', Enumerable.Repeat("words", 40))).Length, 60, CardStatementPolicy.HeadlineLimit);
        var one = CardStatementPolicy.Statement("quality-lead", "Quality lead", "quinn", "Quinn", null, CardStatementPolicy.Quality([Passed], None));
        var other = CardStatementPolicy.Statement("quality-lead", "Quality lead", "quinn", "Quinn", null, CardStatementPolicy.Quality([], None));
        Assert.NotEqual(one.Revision, other.Revision);
    }
}
