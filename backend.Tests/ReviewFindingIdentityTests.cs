using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ReviewFindingIdentityTests
{
    private const string Parser = "runner/ReviewTestFailureAttribution.cs";

    [Fact]
    public void Delivered_rounds_keep_exact_recurrences_and_unchecked_claims_independent()
    {
        var confirmation = new ReviewFindingClaim("backend/OperatorBatchService.cs ConfirmAsync",
            "A persisted confirmation reaches finalization.", "Audit failure skips finalization.",
            "backend/OperatorBatchService.cs:77");
        var omitted = new ReviewFindingClaim(Parser + " ReadAssertion",
            "Preserve failed test identity.", "Passing sibling output contaminates the fingerprint.", Parser + ":30");
        var related = omitted with
        {
            Violation = "A real sibling boundary truncates the selected diagnostic.",
            Evidence = Parser + ":41",
        };
        var first = Settle(null, "ProductFailure", [confirmation, omitted, confirmation]);
        var original = Assert.IsType<ReviewFindingRound>(first.FindingRound);
        Assert.Empty(original.Rechecks);
        Assert.Equal(2, original.OpenFindings.Count);
        var confirmationId = original.OpenFindings[0].Id!;
        var omittedId = original.OpenFindings[1].Id!;

        var recurrence = confirmation with { Evidence = "backend/OperatorBatchService.cs:102" };
        var next = Settle(original, "ProductFailure", [recurrence, related]);
        var round = next.FindingRound!;
        Assert.Equal(
            [new(confirmationId, "still-present", recurrence.Evidence), new ReviewFindingRecheck(omittedId, "not-rechecked") { Reason = "No model answer" }],
            round.Rechecks);
        var newId = Assert.Single(round.OpenFindings, item => item.Violation == related.Violation).Id!;
        Assert.Equal(3, round.OpenFindings.Select(item => item.Id).Distinct().Count());

        var settled = Settle(round, "Pass", [], [new(confirmationId, "addressed", "backend/OperatorBatchService.cs:103 Finalization ran after audit failure."),
            new(newId, "withdrawn", Parser + ":44 The full diagnostic was captured before the sibling heading.")]);
        Assert.Equal(omittedId, Assert.Single(settled.FindingRound!.OpenFindings).Id);
        Assert.Equal(["addressed", "not-rechecked", "withdrawn"],
            settled.FindingRound.Rechecks.Select(item => item.Disposition));

        // The engine reissues the two current blockers, leaving the omitted claim open.
        var facts = StageDecisionPolicy.Facts("card", 0,
            new StagePayload(ReviewOutcome: "ProductFailure", ReviewAttemptId: "review-2", Verdicts: next.Verdicts));
        var followUp = AgentStudio.OrchestrationDecisions.ReviewFollowUpPolicy.Decide(facts.Review.Findings, 0, 0);
        var prompt = ReviewFindingRoundPrompt.Build(followUp.Findings, "review-2", true);
        Assert.Equal([confirmationId, newId], ReviewFindingRoundPrompt.RoutedFindingIds(prompt));
        Assert.DoesNotContain(omittedId, prompt);
    }

    [Fact]
    public void Skill_findings_are_read_for_every_aspect_and_leave_findings_without_skill_id_unchanged()
    {
        const string plain = """REVIEW_FINDING {"subject":"backend/X.cs Save","contract":"Writes are atomic","violation":"Torn write","evidence":"backend/X.cs:12"}""";
        const string skill = """REVIEW_FINDING {"subject":"backend/X.cs Save","contract":"Writes are atomic","violation":"Skill advises direct writes","evidence":"backend/X.cs:12","skillId":"studio/dotnet","skillSection":" Durable writes "}""";
        const string invalid = """REVIEW_FINDING {"subject":"s","contract":"c","violation":"v","evidence":"e","skillId":"Not A Skill"}""";
        var verdict = new ReviewVerdictDto("code-quality", "block", "", "Blocked.", "backend/X.cs:12", "none");

        var before = ReviewFindingIdentity.ReadReply(verdict, plain);
        Assert.Null(before.SkillFindings);
        var claim = Assert.Single(before.FindingClaims!);
        Assert.Null(claim.SkillId);
        Assert.DoesNotContain("skillId", System.Text.Json.JsonSerializer.Serialize(before));

        var withSkill = ReviewFindingIdentity.ReadReply(verdict, string.Join('\n', plain, skill, invalid, skill));
        Assert.Equal(4, withSkill.FindingClaims!.Count);
        var found = Assert.Single(withSkill.SkillFindings!);
        Assert.Equal(("studio/dotnet", "Durable writes", "Skill advises direct writes"),
            (found.SkillId, found.SkillSection, found.Violation));

        // Visual review has no finding claims, but its skill findings still reach the owner role.
        var visual = ReviewFindingIdentity.ReadReply(verdict with { Aspect = "visual-review" }, skill);
        Assert.Null(visual.FindingClaims);
        Assert.Single(visual.SkillFindings!);
        Assert.Null(ReviewFindingIdentity.ReadReply(verdict with { Aspect = "visual-review" }, plain).SkillFindings);
    }

    [Theory]
    [InlineData("ProductFailure", "Parser still selects the wrong test.", false)]
    [InlineData("ProductFailure", Parser, false)]
    [InlineData("ProductFailure", Parser + " was inspected.", false)]
    [InlineData("ProductFailure", "runner/OtherParser.cs:41", false)]
    [InlineData("ProductFailure", "backend/OperatorBatchService.cs:41", false)]
    [InlineData("Pass", Parser + ":41", false)]
    [InlineData("ProductFailure", Parser + ":41", true)]
    [InlineData("ProductFailure", Parser + "#L41-L45", true)]
    [InlineData("ProductFailure", Parser + " @@ -40,3 +41,5 @@", true)]
    public void Explicit_recurrence_requires_a_block_with_a_location_on_the_prior_cited_file(
        string outcome, string evidence, bool confirmed)
    {
        var claim = new ReviewFindingClaim(Parser, "Preserve failed test identity.", "Wrong test selected.", Parser + ":30");
        var first = Settle(null, "ProductFailure", [claim]).FindingRound!;
        var original = Assert.Single(first.OpenFindings);

        var next = Settle(first, outcome, [], [new(original.Id!, "still-present", evidence)]);

        var round = Assert.IsType<ReviewFindingRound>(next.FindingRound);
        var verdict = Assert.Single(next.Verdicts);
        if (confirmed)
        {
            var recurrence = original with { Evidence = evidence };
            Assert.Equal(new ReviewFindingRecheck(original.Id!, "still-present", evidence), Assert.Single(round.Rechecks));
            Assert.Equal(recurrence, Assert.Single(round.OpenFindings));
            Assert.Equal(recurrence, Assert.Single(verdict.FindingClaims!));
        }
        else
        {
            Assert.Equal(new ReviewFindingRecheck(original.Id!, "not-rechecked") { Reason = "No model answer" }, Assert.Single(round.Rechecks));
            Assert.Equal(original, Assert.Single(round.OpenFindings));
            if (outcome == "Pass")
                Assert.Null(verdict.FindingClaims);
            else
                Assert.Empty(verdict.FindingClaims!);
        }
    }

    [Fact]
    public void Legacy_block_without_structured_claims_keeps_aspect_level_routing()
    {
        var report = Report("ProductFailure", null, null);
        var settled = ReviewFindingIdentity.Record(report, "card", null, report.Outcome);
        var verdict = Assert.Single(settled.Verdicts);
        Assert.Null(verdict.FindingClaims);
        var decision = StageDecisionPolicy.Review("card", 0, new StagePayload(
            ReviewOutcome: report.Outcome, ReviewAttemptId: "review-1", Verdicts: settled.Verdicts));
        Assert.Equal(TransitionAction.FindingRound, decision.Transition!.Action);
        Assert.Null(Assert.Single(decision.Transition.Findings).FindingId);
    }

    [Fact]
    public void A_bare_block_with_an_open_finding_does_not_start_a_round()
    {
        var claim = new ReviewFindingClaim(Parser, "Preserve failed test identity.", "Wrong test selected.", Parser + ":30");
        var first = Settle(null, "ProductFailure", [claim]).FindingRound!;
        var prior = Assert.Single(first.OpenFindings);
        var report = Report("ProductFailure", null, null);

        var settled = ReviewFindingIdentity.Record(report, "card", first, report.Outcome);
        var decision = StageDecisionPolicy.Review("card", 1, new StagePayload(
            ReviewOutcome: settled.Outcome, ReviewAttemptId: "review-2", Verdicts: settled.Verdicts));

        Assert.Equal(TransitionAction.HumanReview, decision.Transition!.Action);
        Assert.Empty(decision.Transition.Findings);
        Assert.Equal(prior, Assert.Single(settled.FindingRound!.OpenFindings));
        Assert.Equal(new ReviewFindingRecheck(prior.Id!, "not-rechecked") { Reason = "No model answer" }, Assert.Single(settled.FindingRound.Rechecks));
    }

    [Theory]
    [InlineData(Parser)]
    [InlineData("backend/OperatorBatchService.cs:41")]
    public void A_repeated_claim_without_a_matching_location_leaves_the_prior_id_unrouted(string evidence)
    {
        var claim = new ReviewFindingClaim(Parser, "Preserve failed test identity.", "Wrong test selected.", Parser + ":30");
        var first = Settle(null, "ProductFailure", [claim]).FindingRound!;
        var prior = Assert.Single(first.OpenFindings);
        var related = claim with { Violation = "A diagnostic boundary drops output.", Evidence = Parser + ":45" };

        var next = Settle(first, "ProductFailure", [claim with { Evidence = evidence }, related]);

        Assert.Equal(new ReviewFindingRecheck(prior.Id!, "not-rechecked") { Reason = "No model answer" }, Assert.Single(next.FindingRound!.Rechecks));
        Assert.Contains(prior, next.FindingRound.OpenFindings);
        var routed = ReviewFollowUpFinding.FromVerdict(Assert.Single(next.Verdicts)).ToArray();
        Assert.Equal(related.Violation, Assert.Single(routed).Summary);
        Assert.DoesNotContain(routed, item => item.FindingId == prior.Id);
    }

    [Fact]
    public void Carried_over_verdict_and_infra_report_cannot_close_an_open_finding()
    {
        var claim = new ReviewFindingClaim(Parser, "Preserve failed test identity.", "Wrong test selected.", Parser + ":30");
        var first = Settle(null, "ProductFailure", [claim]).FindingRound!;
        var id = Assert.Single(first.OpenFindings).Id!;
        var report = Report("Pass", [], [new(id, "addressed", "Parser now selects the right test.")]);
        var carried = report with { Verdicts = [report.Verdicts[0] with { CarriedOverFrom = "review-1" }] };

        var settled = ReviewFindingIdentity.Record(carried, "card", first, "Pass");
        Assert.Equal(new ReviewFindingRecheck(id, "not-rechecked") { Reason = "No model answer" }, Assert.Single(settled.FindingRound!.Rechecks));
        Assert.Null(ReviewFindingIdentity.Record(report, "card", first, "ReviewInfra").FindingRound);
    }

    [Theory]
    [InlineData("Pass", "addressed", "The previous claim was not verified.")]
    [InlineData("Pass", "withdrawn", "The previous claim was not verified.")]
    [InlineData("Pass", "addressed", "I did not perform the recheck.")]
    [InlineData("ProductFailure", "still-present", Parser + ":41 was not rechecked.")]
    [InlineData("ProductFailure", "still-present", Parser + ":41. I did not perform the recheck.")]
    public void An_explicitly_unperformed_structured_recheck_keeps_the_finding_open(
        string outcome, string disposition, string evidence)
    {
        var claim = new ReviewFindingClaim(Parser, "Preserve failed test identity.", "Wrong test selected.", Parser + ":30");
        var first = Settle(null, "ProductFailure", [claim]).FindingRound!;
        var prior = Assert.Single(first.OpenFindings);

        var next = Settle(first, outcome, [], [new(prior.Id!, disposition, evidence)]);

        Assert.Equal(prior, Assert.Single(next.FindingRound!.OpenFindings));
        Assert.Equal(new ReviewFindingRecheck(prior.Id!, "not-rechecked") { Reason = "No model answer" }, Assert.Single(next.FindingRound.Rechecks));
        if (outcome == "ProductFailure") Assert.Empty(Assert.Single(next.Verdicts).FindingClaims!);
    }

    [Theory]
    [InlineData("Finalization now runs after audit failure.", false)]
    [InlineData("runner/Unrelated.cs:42 Finalization now runs.", false)]
    [InlineData(Parser + ":50 The parser now preserves the test identity.", true)]
    public void Closing_a_finding_requires_a_location_in_the_reviewed_source(string evidence, bool closed)
    {
        var claim = new ReviewFindingClaim(Parser, "Preserve test identity.", "Wrong test selected.", Parser + ":30");
        var first = Settle(null, "ProductFailure", [claim]).FindingRound!;
        var id = Assert.Single(first.OpenFindings).Id!;
        var next = Settle(first, "Pass", [], [new(id, "addressed", evidence)]);
        Assert.Equal(closed, next.FindingRound!.OpenFindings.Count == 0);
        Assert.Equal(closed ? "addressed" : "not-rechecked", Assert.Single(next.FindingRound.Rechecks).Disposition);
    }

    [Theory]
    [InlineData(true, "block")]
    [InlineData(false, "concerns")]
    public void Confirmed_old_defect_binds_only_to_its_own_open_claim_at_admission(bool same, string status)
    {
        var claim = new ReviewFindingClaim(Parser, "Preserve failed test identity.", "Wrong test selected.", Parser + ":30");
        var first = Settle(null, "ProductFailure", [claim]).FindingRound!;
        var prior = Assert.Single(first.OpenFindings);
        var finder = prior with { Evidence = Parser + ":41", Violation = same ? prior.Violation : "A different defect." };
        var report = Report("ProductFailure", [], null);
        var checkedVerdict = report.Verdicts[0] with
        {
            FindingVerification = new("block", "quality-confirmed", "Original reader still skips the first row.",
                finder.Evidence, "Required header", null, [new(finder, "confirmed", Parser + ":42",
                    "The first row still loses its assertion.", "concern")]),
        };
        var verdict = ReviewFindingVerificationPolicy.Settle(checkedVerdict, ["other.cs"], true, first.OpenFindings);
        verdict = ReviewDiffEvidencePolicy.Normalize(ReviewFindingIdentity.BindPriorCitation(verdict, first.OpenFindings), ["other.cs"]);
        Assert.Equal(status, verdict.Status);
        var recorded = ReviewFindingIdentity.Record(report with
        {
            Workspace = report.Workspace with { ChangedPaths = ["other.cs"] },
            Verdicts = [verdict],
        }, "card", first, report.Outcome);
        Assert.Equal(same ? "still-present" : "not-rechecked", Assert.Single(recorded.FindingRound!.Rechecks).Disposition);
    }

    private static ReviewReportRequest Settle(ReviewFindingRound? previous, string outcome,
        IReadOnlyList<ReviewFindingClaim> claims, IReadOnlyList<ReviewFindingRecheck>? rechecks = null)
        => ReviewFindingIdentity.Record(Report(outcome, claims, rechecks), "card", previous, outcome);

    private static ReviewReportRequest Report(string outcome, IReadOnlyList<ReviewFindingClaim>? claims,
        IReadOnlyList<ReviewFindingRecheck>? rechecks)
        => new("reviewer", "instance", "lease", 1, "report", outcome, null, null,
            new("repo", "head", "head", "tree", false, false, "folder", "namespace",
                ChangedPaths: [Parser, "backend/OperatorBatchService.cs"]),
            new("host", "reviewer", "instance", "os", "arch", "runtime",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], [new ReviewVerdictDto("code-quality", outcome == "Pass" ? "pass" : "block",
                "RemoteAspectVerdict", "Inspected delivery.", Parser, "Preserve assertion boundaries.")
            {
                FindingClaims = claims,
                FindingRechecks = rechecks,
            }]);
}
