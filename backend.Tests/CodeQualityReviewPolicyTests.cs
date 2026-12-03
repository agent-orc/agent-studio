using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public class CodeQualityReviewPolicyTests
{
    private const string Runbook = "docs/operations/setup/linux-runner-host.md";
    private const string Parser = "runner/ReviewTestFailureAttribution.cs";
    private const string Prompt = CodeQualityReviewPolicy.ProtocolHeading;

    private static readonly ReviewVerdictDto Migration = new(
        "code-quality", "block", CodeQualityReviewPolicy.Confirmed,
        "The migration can enable the launcher after release verification fails.",
        Runbook + " migration step 3",
        "The migration shell block lacks a failure gate between release verification and hardening.");

    private static readonly ReviewVerdictDto SiblingClaim = new(
        "code-quality", "block", CodeQualityReviewPolicy.Confirmed,
        "A passing sibling's output can invalidate a matching assertion fingerprint.",
        Parser + " AssertionFingerprint",
        "The Passed and Skipped heading branch can consume sibling output.");

    [Fact]
    public void Runbook_block_remains_actionable_even_with_a_redundant_argument_suggestion()
    {
        var suggestion = new ReviewVerdictDto("code-quality", "concerns",
            CodeQualityReviewPolicy.Advisory,
            "deploy/agent-host/agent-runner-deploy checks the same release path twice.",
            "deploy/agent-host/agent-runner-deploy guard invocation",
            "Remove the redundant argument when convenient.");

        var advisory = Settle(suggestion, Prompt, ["deploy/agent-host/agent-runner-deploy"]);
        Assert.False(Decide(advisory).StartsCodingRound);
        var decision = Decide(Settle(Migration, Prompt, [Runbook]), advisory);
        Assert.Equal(ReviewFollowUpAction.ReviewFindingRound, decision.Action);
        Assert.Equal(Migration.Summary, Assert.Single(decision.Findings).Summary);
    }

    [Theory]
    [InlineData("block", CodeQualityReviewPolicy.Confirmed)]
    [InlineData("concerns", CodeQualityReviewPolicy.Uncorroborated)]
    public void Dropped_or_unconfirmed_parser_claim_stays_visible_without_another_coding_round(
        string status, string classification)
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "agt-4326-round-3", SiblingClaim);
        var candidate = SiblingClaim with { Status = status, Classification = classification };
        var settled = Settle(candidate, prompt, [Parser]);
        Assert.Equal("concerns", settled.Status);
        Assert.Equal(CodeQualityReviewPolicy.Uncorroborated, settled.Classification);
        Assert.Equal(SiblingClaim.EvidenceChecked, settled.EvidenceChecked);
        Assert.Equal(SiblingClaim.Missing, settled.Missing);
        Assert.False(Decide(settled).StartsCodingRound);
        Assert.Contains(SiblingClaim.Missing!, prompt);
    }

    [Theory]
    [InlineData("pass", "RemoteAspectVerdict")]
    [InlineData("pass", CodeQualityReviewPolicy.Advisory)]
    [InlineData("concerns", CodeQualityReviewPolicy.Uncorroborated)]
    [InlineData("block", CodeQualityReviewPolicy.Rechecked)]
    public void Omitted_parser_claim_retains_the_prior_attempt_finding_and_evidence(
        string status, string classification)
    {
        const string attempt = "agt-4326-round-3";
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, attempt, SiblingClaim);
        var candidate = new ReviewVerdictDto("code-quality", status, classification,
            "The remaining changes look sound.", "none", "none");

        var settled = Settle(candidate, prompt, [Parser]);

        Assert.Equal("concerns", settled.Status);
        Assert.Contains(candidate.Summary, settled.Summary);
        Assert.Contains(attempt, settled.Summary);
        Assert.Contains(SiblingClaim.Summary, settled.Summary);
        Assert.Equal(SiblingClaim.EvidenceChecked, settled.EvidenceChecked);
        Assert.Equal(SiblingClaim.Missing, settled.Missing);
        Assert.False(Decide(settled).StartsCodingRound);
        Assert.Equal(settled, Settle(settled, prompt, [Parser]));
    }

    [Theory]
    [InlineData("block", Runbook + " migration step 3")]
    [InlineData("pass", Runbook + " migration step 3")]
    [InlineData("block", Parser + " UnrelatedMethod")]
    [InlineData("pass", Parser + " UnrelatedMethod")]
    public void An_unrelated_citation_cannot_clear_or_reopen_the_previous_claim(string status, string evidence)
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "agt-4326-round-3", SiblingClaim);
        var candidate = Migration with
        {
            Status = status,
            Classification = CodeQualityReviewPolicy.Rechecked,
            EvidenceChecked = evidence,
        };
        var settled = Settle(candidate, prompt, [Runbook, Parser]);

        Assert.Equal("concerns", settled.Status);
        Assert.Equal(CodeQualityReviewPolicy.Uncorroborated, settled.Classification);
        Assert.Equal(candidate.EvidenceChecked, settled.EvidenceChecked);
        Assert.Contains(SiblingClaim.EvidenceChecked!, settled.Summary);
        Assert.Contains(SiblingClaim.Missing!, settled.Summary);
        Assert.False(Decide(settled).StartsCodingRound);
    }

    [Theory]
    [InlineData("block", ReviewFollowUpAction.ReviewFindingRound)]
    [InlineData("pass", ReviewFollowUpAction.Accept)]
    public void Same_contract_recheck_records_the_citation_and_disposition(
        string status, ReviewFollowUpAction expectedAction)
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "previous-review", Migration);
        var candidate = Migration with
        {
            Status = status,
            Classification = CodeQualityReviewPolicy.Rechecked,
            Summary = status == "pass"
                ? "Forced verification failure exits before the launcher is enabled."
                : Migration.Summary,
            Missing = status == "pass" ? "none" : Migration.Missing,
        };

        var settled = Settle(candidate, prompt, [Runbook]);

        Assert.Equal(status, settled.Status);
        Assert.Equal(CodeQualityReviewPolicy.Rechecked, settled.Classification);
        Assert.Equal(Migration.EvidenceChecked, settled.EvidenceChecked);
        Assert.Equal(expectedAction, Decide(settled).Action);
    }

    [Theory]
    [InlineData("pass", "The previous contract was not rechecked.")]
    [InlineData("block", "I did not recheck the previous contract.")]
    [InlineData("pass", "The recheck was skipped.")]
    [InlineData("block", "Recheck not performed.")]
    [InlineData("pass", "I did not verify the prior contract.")]
    [InlineData("pass", "I did not perform the recheck.")]
    [InlineData("block", "We did not perform the recheck.")]
    public void An_explicitly_unperformed_same_contract_recheck_preserves_the_finding(string status, string summary)
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "previous-review", SiblingClaim);
        var candidate = SiblingClaim with { Status = status, Classification = CodeQualityReviewPolicy.Rechecked, Summary = summary };

        var settled = Settle(candidate, prompt, [Parser]);

        Assert.Equal("concerns", settled.Status);
        Assert.Contains(SiblingClaim.Summary, settled.Summary);
        Assert.False(Decide(settled).StartsCodingRound);
    }

    [Fact]
    public void A_recheck_can_observe_a_missing_verification_in_the_delivery()
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "previous-review", Migration);
        var candidate = Migration with
        {
            Classification = CodeQualityReviewPolicy.Rechecked,
            Summary = "The runner did not verify the release before starting the launcher.",
        };

        Assert.True(Decide(Settle(candidate, prompt, [Runbook])).StartsCodingRound);
    }

    [Theory]
    [InlineData(Parser + " AssertionFingerprint passing sibling branch", false)]
    [InlineData(Parser + " AssertionFingerprint passing sibling branch", true)]
    [InlineData(Parser + " in the passing sibling branch of AssertionFingerprint", true)]
    [InlineData("`" + Parser + "`: `AssertionFingerprint`", true)]
    public void Relabeling_the_previous_claim_as_independent_keeps_it_advisory(
        string evidence, bool includePriorRecheck)
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "agt-4326-round-3", SiblingClaim);
        var candidate = SiblingClaim with
        {
            Classification = CodeQualityReviewPolicy.Independent,
            EvidenceChecked = evidence,
            Summary = "A passing sibling can contaminate the selected fingerprint.",
            PreviousEvidenceChecked = includePriorRecheck ? SiblingClaim.EvidenceChecked : null,
            PreviousRecheck = includePriorRecheck
                ? "The recorded assertion fingerprint excludes the passing sibling output."
                : null,
        };

        var settled = Settle(candidate, prompt, [Parser]);

        Assert.Equal("concerns", settled.Status);
        Assert.Equal(CodeQualityReviewPolicy.Uncorroborated, settled.Classification);
        Assert.Contains(SiblingClaim.EvidenceChecked!, settled.Summary);
        Assert.Contains(SiblingClaim.Missing!, settled.Summary);
        Assert.False(Decide(settled).StartsCodingRound);
        Assert.Equal(settled, Settle(settled, prompt, [Parser]));
    }

    [Theory]
    [InlineData(Runbook, Runbook + " migration step 3")]
    [InlineData(Parser, Parser + " AssertionFingerprintWriter")]
    [InlineData("other/" + Parser, "other/" + Parser + " AssertionFingerprint")]
    public void Different_confirmed_regression_can_block_with_a_recorded_recheck_of_the_previous_claim(
        string path, string evidence)
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "previous-review", SiblingClaim);
        var candidate = DifferentBlockAfterRecheck() with { EvidenceChecked = evidence };
        var settled = Settle(candidate, prompt, [path]);

        Assert.Equal(ReviewFollowUpAction.ReviewFindingRound, Decide(settled).Action);
        Assert.Equal(CodeQualityReviewPolicy.Independent, settled.Classification);
        Assert.Equal(SiblingClaim.EvidenceChecked, settled.PreviousEvidenceChecked);
        Assert.Equal(DifferentBlockAfterRecheck().PreviousRecheck, settled.PreviousRecheck);
        Assert.Equal(evidence, settled.EvidenceChecked);
    }

    [Theory]
    [InlineData(null, "The assertion fingerprint excludes the passing sibling output.")]
    [InlineData(Parser + " OtherSymbol", "The assertion fingerprint excludes the passing sibling output.")]
    [InlineData(Parser + " AssertionFingerprint", "none")]
    [InlineData(Parser + " AssertionFingerprint", "I couldn't recheck the assertion fingerprint.")]
    [InlineData(Parser + " AssertionFingerprint", "I didn't perform the recheck.")]
    [InlineData(Parser + " AssertionFingerprint", "Not rechecked")]
    public void A_different_defect_needs_the_exact_prior_citation_and_current_observation(
        string? priorEvidence, string observation)
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "parser-review", SiblingClaim);
        var candidate = DifferentBlockAfterRecheck() with
        {
            PreviousEvidenceChecked = priorEvidence,
            PreviousRecheck = observation,
        };

        var settled = Settle(candidate, prompt, [Runbook]);

        Assert.Equal(CodeQualityReviewPolicy.Uncorroborated, settled.Classification);
        Assert.Contains(SiblingClaim.EvidenceChecked!, settled.Summary);
        Assert.False(Decide(settled).StartsCodingRound);
    }

    [Fact]
    public void A_block_using_the_prior_citation_must_use_the_same_contract_route()
    {
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "parser-review", SiblingClaim);
        var candidate = DifferentBlockAfterRecheck() with { EvidenceChecked = SiblingClaim.EvidenceChecked };

        Assert.False(Decide(Settle(candidate, prompt, [Parser])).StartsCodingRound);
    }

    [Theory]
    [InlineData(Parser + " passing sibling branch AssertionFingerprint", Parser + " AssertionFingerprint", false)]
    [InlineData(Parser + " AssertionFingerprint", Parser + " in the passing sibling branch, at AssertionFingerprint", false)]
    [InlineData(Parser + " in the passing sibling branch, at AssertionFingerprint", Parser + " AssertionFingerprint", false)]
    [InlineData(Parser + " AssertionFingerprint", Parser + "\tAssertionFingerprint", false)]
    [InlineData(Parser + ":42", Parser + " #L42", false)]
    [InlineData(Parser + ":42", Parser + ":167, " + Runbook + ":42", true)]
    [InlineData(Parser + ":42", Runbook + ":42, " + Parser + ":167", true)]
    [InlineData(Parser + " AssertionFingerprint", Parser + " DifferentSymbol, " + Runbook + " AssertionFingerprint", true)]
    public void Independent_citations_are_compared_at_each_path_and_location(
        string previousEvidence, string evidence, bool startsCodingRound)
    {
        var previous = SiblingClaim with { EvidenceChecked = previousEvidence };
        var prompt = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "previous-review", previous);
        var candidate = DifferentBlockAfterRecheck() with
        {
            EvidenceChecked = evidence,
            PreviousEvidenceChecked = previousEvidence,
        };

        Assert.Equal(startsCodingRound, Decide(Settle(candidate, prompt, [Parser, Runbook])).StartsCodingRound);
    }

    [Fact]
    public void Next_recheck_uses_the_independent_blocker_citation_after_an_older_claim_was_preserved()
    {
        var first = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "parser-review", SiblingClaim);
        var independent = Settle(DifferentBlockAfterRecheck(), first, [Runbook]);
        var second = CodeQualityReviewPolicy.WithPreviousFinding(Prompt, "migration-review", independent);

        var rechecked = Settle(Migration with { Classification = CodeQualityReviewPolicy.Rechecked }, second, [Runbook]);

        Assert.Equal(CodeQualityReviewPolicy.Rechecked, rechecked.Classification);
        Assert.True(Decide(rechecked).StartsCodingRound);
    }

    [Theory]
    [InlineData(null, "Exact contract", "The launch proceeds after verification fails.", ReviewVerdictCitationPolicy.BlockWithoutCitation)]
    [InlineData(Runbook, "none", "The launch proceeds after verification fails.", ReviewVerdictCitationPolicy.BlockWithoutCitation)]
    [InlineData(Runbook, "Exact contract", "none", CodeQualityReviewPolicy.Uncorroborated)]
    [InlineData("other.md", "Exact contract", "The launch proceeds after verification fails.", ReviewDiffEvidencePolicy.ConcernClassification)]
    public void Evidence_gaps_are_advisory_even_with_a_behavioral_claim(
        string? evidence, string gap, string consequence, string expectedClassification)
    {
        var settled = Settle(Migration with
        {
            EvidenceChecked = evidence,
            Missing = gap,
            Summary = consequence,
        }, Prompt, [Runbook]);

        Assert.Equal(expectedClassification, settled.Classification);
        Assert.False(Decide(settled).StartsCodingRound);
        Assert.Equal(evidence, settled.EvidenceChecked);
    }

    [Theory]
    [InlineData("A retry in src/delivery.cs marks an unpersisted receipt complete.", "The retry must remain pending on failure.")]
    [InlineData("Callers of src/delivery.cs still enter the old path and skip the new central behavior.", "The new implementation has no caller.")]
    [InlineData("Existing receipts in src/delivery.cs cannot load after restart.", "The reader rejects the mandatory legacy receipt format.")]
    public void A_confirmed_consequence_on_the_shipped_path_still_blocks(string summary, string gap)
    {
        var candidate = Migration with { Summary = summary, EvidenceChecked = "src/delivery.cs", Missing = gap };
        Assert.Equal(ReviewFollowUpAction.ReviewFindingRound, Decide(Settle(candidate, Prompt, ["src/delivery.cs"])).Action);
    }

    [Fact]
    public void Current_report_admission_downgrades_an_implicit_block_and_is_stable_on_retry()
    {
        var verdict = Migration with { Classification = "RemoteAspectVerdict" };
        var request = new ReviewReportRequest(
            "executor", "instance", "lease", 1, "report", "ProductFailure", "ReviewFinding",
            verdict.Summary, null!, null!, [], [], [verdict]);
        var plan = new ReviewPlanDto(
            [new ReviewCommandDto("aspect-code-quality", verdict.Aspect, "claude", [],
                ExecutionKind: ReviewCommandKinds.AgentAspect, Prompt: Prompt)],
            [verdict.Aspect]);

        var normalized = ReviewVerdictCitationPolicy.NormalizeReport(request, plan.RequiredAspects, plan);
        Assert.Equal("Pass", normalized.Outcome);
        Assert.Equal(CodeQualityReviewPolicy.Uncorroborated, normalized.FailureClassification);
        Assert.False(Decide(Assert.Single(normalized.Verdicts)).StartsCodingRound);
        var retry = ReviewVerdictCitationPolicy.NormalizeReport(normalized, plan.RequiredAspects, plan);
        Assert.Equal(normalized.Outcome, retry.Outcome);
        Assert.Equal(normalized.FailureClassification, retry.FailureClassification);
        Assert.Equal(Assert.Single(normalized.Verdicts), Assert.Single(retry.Verdicts));

        var legacy = ReviewVerdictCitationPolicy.NormalizeReport(request, plan.RequiredAspects);
        Assert.Equal("ProductFailure", legacy.Outcome);
        Assert.Equal(verdict, Assert.Single(legacy.Verdicts));
    }

    [Fact]
    public void Evidence_downgrade_replay_reduces_two_eligible_concern_rounds_to_zero()
    {
        var uncited = Settle(Migration with { EvidenceChecked = null }, Prompt, [Runbook]);
        var unconfirmed = Settle(SiblingClaim with
        {
            Status = "concerns",
            Classification = CodeQualityReviewPolicy.Uncorroborated,
            Summary = $"The parser in {Parser} fails when passing sibling output follows the assertion.",
        }, Prompt, [Parser]);

        // The previous classifier used the finding text alone for these concerns.
        ReviewVerdictDto[] concerns = [
            uncited with { Missing = $"The shell block in {Runbook} fails to stop before hardening." },
            unconfirmed,
        ];
        Assert.Equal(2, concerns.Count(concern =>
            Decide(concern with { Classification = "RemoteAspectVerdict" }).Action == ReviewFollowUpAction.ReviewConcernRound));
        Assert.Equal(0, concerns.Count(concern => Decide(concern).StartsCodingRound));
    }

    private static ReviewVerdictDto Settle(ReviewVerdictDto verdict, string prompt, string[] paths)
    {
        verdict = CodeQualityReviewPolicy.Normalize(verdict, prompt);
        return ReviewDiffEvidencePolicy.Normalize(verdict, paths);
    }

    private static ReviewVerdictDto DifferentBlockAfterRecheck() => Migration with
    {
        Classification = CodeQualityReviewPolicy.Independent,
        PreviousEvidenceChecked = SiblingClaim.EvidenceChecked,
        PreviousRecheck = "The assertion fingerprint excludes the passing sibling output.",
    };

    private static ReviewFollowUpDecision Decide(params ReviewVerdictDto[] verdicts)
        => ReviewFollowUpPolicy.Decide(verdicts.Select(verdict =>
            new ReviewFollowUpFinding(verdict.Aspect, verdict.Status, verdict.Summary,
                verdict.EvidenceChecked, verdict.Missing, verdict.Classification)), 0, 1);
}
