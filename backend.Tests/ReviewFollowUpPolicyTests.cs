using AgentStudio.TaskServer.Contracts;
using AgentStudio.Review;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the fixed date only groups explicit metric rows and is never compared with now.

public class ReviewFollowUpPolicyTests
{
    [Fact]
    public void Replaying_a_failed_start_refunds_only_the_unstarted_round()
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.True(ReviewConcernRoundStore.TryConsume(folder, 2, "first", ["quality"], out _));
            ReviewConcernRoundStore.MarkReviewed(folder, 1, true);
            Assert.True(ReviewConcernRoundStore.TryConsume(folder, 2, "last", ["quality"], out _));
            Assert.False(ReviewConcernRoundStore.TryConsume(folder, 2, "extra", ["quality"], out _));

            ReviewConcernRoundStore.RollBackUnstartedRound(folder, "last");
            ReviewConcernRoundStore.RollBackUnstartedRound(folder, "last");

            Assert.True(ReviewConcernRoundStore.TryConsume(folder, 2, "retry", ["quality"], out var retry));
            Assert.Equal(2, retry.Used);
            Assert.False(ReviewConcernRoundStore.TryConsume(folder, 2, "extra", ["quality"], out _));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Late_concern_cannot_recreate_the_card_after_a_lane_move()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "review")).FullName;
            var moved = Path.Combine(root, "ready");
            Assert.True(ReviewConcernRoundStore.TryConsume(folder, 1, "first", ["quality"], out _));
            Directory.Move(folder, moved);

            Assert.Throws<DirectoryNotFoundException>(() =>
                ReviewConcernRoundStore.TryConsume(folder, 1, "late", ["quality"], out _));
            Assert.False(Directory.Exists(folder));
            Assert.Equal("first", ReviewConcernRoundStore.Read(moved)?.ReviewAttemptId);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Concern_then_pass_policy_consumes_one_round()
    {
        var folder = Path.Combine(Path.GetTempPath(), "review-concern-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var reviewer = new Queue<IReadOnlyList<ReviewFollowUpFinding>>([
                [new("code-quality", "concerns", "Dead assertion in backend.Tests/FooTests.cs.", Finding: "Remove the dead assertion.")],
                [new("code-quality", "pass", "The dead assertion is gone.")],
            ]);

            var first = ReviewFollowUpPolicy.Decide(reviewer.Dequeue(), 0, 1);
            Assert.Equal(ReviewFollowUpAction.ReviewConcernRound, first.Action);
            Assert.True(ReviewConcernRoundStore.TryConsume(
                folder,
                1,
                "review-first",
                first.Findings.Select(finding => finding.Aspect),
                out var round));
            Assert.Equal(1, round.Used);

            var second = ReviewFollowUpPolicy.Decide(reviewer.Dequeue(), round.Used, round.Maximum);
            Assert.Equal(ReviewFollowUpAction.Accept, second.Action);
            ReviewConcernRoundStore.MarkReviewed(folder, fixRunIndex: 2, stillOpen: false);
            var settled = Assert.IsType<ReviewConcernRoundLedger>(ReviewConcernRoundStore.Read(folder));
            Assert.Equal(2, settled.FixRunIndex);
            Assert.False(settled.StillOpen);
            Assert.Empty(reviewer);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Actionable_concern_starts_exactly_one_default_round()
    {
        var finding = new ReviewFollowUpFinding(
            "code-quality", "concerns", "Dead assertion in backend.Tests/FooTests.cs.",
            "backend.Tests/FooTests.cs", "Remove the no-op assertion.");

        Assert.Equal(
            ReviewFollowUpAction.ReviewConcernRound,
            ReviewFollowUpPolicy.Decide([finding], concernRoundsUsed: 0, maxConcernRounds: 1).Action);
        Assert.Equal(
            ReviewFollowUpAction.Accept,
            ReviewFollowUpPolicy.Decide([finding], concernRoundsUsed: 1, maxConcernRounds: 1).Action);
    }

    [Theory]
    [InlineData("The format-3 replay compares the bounded hash with the full hash in ReplayReceipt.cs, causing a false conflict on retry.", "Use the same digest for retry comparison.")]
    [InlineData("ReplayReceipt.cs compares the bounded report hash with the full hash.", "Use the same digest for retry comparison.")]
    [InlineData("`GateRunLedger.Append` is unguarded in the gate path.", "A ledger write error must not fail the gate.")]
    [InlineData("`RecordFirstCandidate` is unguarded.", "A validation error must not break the batch verdict.")]
    [InlineData("The plain Dictionary in CandidateTracker.cs is used across threads without its lock.", "Synchronize the shared access.")]
    [InlineData("ReleaseIndex.cs runs a full job scan and Git processes under the deploy lock on every request.", "Move the scan outside the lock.")]
    [InlineData("BoardLoader.cs reads every round file per card.", "Avoid the unbounded board scan.")]
    [InlineData("RecordFirstCandidate is unguarded in validation.", "A validation error breaks the batch verdict.")]
    [InlineData("The required status.md deliverable is absent.", "Add the missing report.")]
    [InlineData("Foo.cs fails formatting and throws on retry.", "Handle the timeout error.")]
    public void Concrete_behavioral_concern_opens_one_bounded_fix_round(string summary, string missing)
    {
        var finding = new ReviewFollowUpFinding("code-quality", "concerns", summary,
            EvidenceChecked: "reviewed result", Finding: missing);

        Assert.True(ReviewFollowUpPolicy.IsActionableConcern(finding));
        Assert.Equal(ReviewConcernActionability.Actionable, ReviewFollowUpPolicy.Classify(finding));
        Assert.Equal(ReviewFollowUpAction.ReviewConcernRound,
            ReviewFollowUpPolicy.Decide([finding], 0, 1).Action);
        Assert.Equal(ReviewFollowUpAction.Accept,
            ReviewFollowUpPolicy.Decide([finding], 1, 1).Action);
    }

    [Theory]
    [InlineData("Foo.cs has a style concern.", "Use a shorter name.")]
    [InlineData("Foo.cs fails the naming convention.", "Use the approved name.")]
    [InlineData("Foo.cs duplicates a helper without a behavior change.", "Remove the duplicate helper.")]
    [InlineData("Foo.cs repeats the same formatting on every line.", "Tidy the formatting.")]
    [InlineData("`CalculateTotal` duplicates a helper.", "Refactor the duplication.")]
    [InlineData("The retry path fails on a ledger error.", "Handle the exception.")]
    [InlineData("Naming could be cleaner.", "none")]
    public void Advisory_concern_stays_on_acceptance_path(string summary, string missing)
    {
        var finding = new ReviewFollowUpFinding("code-quality", "concerns", summary,
            EvidenceChecked: "Foo.cs", Finding: missing);

        Assert.False(ReviewFollowUpPolicy.IsActionableConcern(finding));
        Assert.Equal(ReviewConcernActionability.Advisory, ReviewFollowUpPolicy.Classify(finding));
        Assert.Equal(ReviewFollowUpAction.Accept,
            ReviewFollowUpPolicy.Decide([finding], 0, 1).Action);
    }

    [Fact]
    public void Deferred_batch_admission_waits_for_actionable_concern_fix()
    {
        var actionable = ReviewFollowUpPolicy.Decide([
            new ReviewFollowUpFinding("code-quality", "concerns",
                "Ledger.cs fails when Append throws.", Finding: "Guard the ledger write.")], 0, 1);
        var advisory = ReviewFollowUpPolicy.Decide([
            new ReviewFollowUpFinding("code-quality", "concerns",
                "Ledger.cs could use a shorter name.")], 0, 1);

        Assert.Equal(new ReviewPreAdmissionDecision(true, false),
            ReviewPreAdmissionPolicy.Decide(true, actionable.Action));
        Assert.Equal(new ReviewPreAdmissionDecision(false, true),
            ReviewPreAdmissionPolicy.Decide(true, advisory.Action));
        Assert.Equal(new ReviewPreAdmissionDecision(false, true),
            ReviewPreAdmissionPolicy.Decide(true,
                ReviewFollowUpPolicy.Decide(actionable.Findings, 1, 1).Action));
    }

    [Fact]
    public void Daily_counts_keep_actionable_and_advisory_develop_totals_separate()
    {
        var day = new DateOnly(2026, 11, 4);
        var daily = ReviewConcernMetrics.Summarize([
            new(day, "CARD-1", "review-1", "code-quality", true, true),
            new(day, "CARD-2", "review-2", "code-quality", true, false),
            new(day, "CARD-3", "review-3", "documentation-impact", false, true),
        ]);

        Assert.Equal(new ReviewConcernDailyCount(day, 2, 1, 1, 1), Assert.Single(daily));
    }

    [Fact]
    public void Concern_that_lists_read_files_but_names_no_gap_does_not_start_a_round()
    {
        var finding = new ReviewFollowUpFinding(
            "code-quality", "concerns", "Pricing and gating changes are correct",
            "ModelPriceCatalog.cs, ModelPrice.cs", "none");

        Assert.False(ReviewFollowUpPolicy.IsActionableConcern(finding));
        Assert.Equal(
            ReviewFollowUpAction.Accept,
            ReviewFollowUpPolicy.Decide([finding], concernRoundsUsed: 0, maxConcernRounds: 1).Action);
    }

    [Fact]
    public void Setting_zero_disables_concern_round()
        => Assert.Equal(
            ReviewFollowUpAction.Accept,
            ReviewFollowUpPolicy.Decide(
                [new("code-quality", "concerns", "Finding: dead code.", Finding: "Dead code remains.")],
                concernRoundsUsed: 0,
                maxConcernRounds: 0).Action);

    [Fact]
    public void Concern_without_a_file_or_named_finding_does_not_start_a_round()
        => Assert.Equal(
            ReviewFollowUpAction.Accept,
            ReviewFollowUpPolicy.Decide(
                [new("code-quality", "concerns", "The change could be cleaner.")],
                concernRoundsUsed: 0,
                maxConcernRounds: 1).Action);

    [Theory]
    [InlineData("Infra crash recovery loses pending state")]
    [InlineData("The product returns no parseable verdict when input is valid")]
    public void Product_block_with_infrastructure_words_starts_coding_round(string summary)
    {
        var decision = ReviewFollowUpPolicy.Decide(
            [new("code-quality", "block", summary, Classification: "RemoteAspectVerdict")], 0, 1);

        Assert.Equal(ReviewFollowUpAction.ReviewFindingRound, decision.Action);
        Assert.True(decision.StartsCodingRound);
        Assert.Equal(summary, Assert.Single(decision.Findings).Summary);
    }

    [Theory]
    [InlineData("review:unparseable", false)]
    [InlineData("ReviewInfra", false)]
    [InlineData(null, true)]
    public void Explicit_infrastructure_marker_retries_without_summary_keywords(
        string? classification, bool infrastructureFailure)
    {
        var decision = ReviewFollowUpPolicy.Decide(
            [new("code-quality", "concerns", "Reviewer unavailable.",
                Classification: classification, InfrastructureFailure: infrastructureFailure)], 0, 1);

        Assert.Equal(ReviewFollowUpAction.RetryAspect, decision.Action);
        Assert.False(decision.StartsCodingRound);
    }

    [Fact]
    public void Unparseable_verdict_is_infrastructure_not_a_concern_round()
        => Assert.Equal(
            ReviewFollowUpAction.RetryAspect,
            ReviewFollowUpPolicy.Decide(
                [new("code-quality", "concerns", "Aspect runner produced no parseable verdict.", Classification: "review:unparseable")],
                concernRoundsUsed: 0,
                maxConcernRounds: 1).Action);

    [Fact]
    public void Mixed_block_and_unparseable_verdict_prioritizes_review_infrastructure()
    {
        var decision = ReviewFollowUpPolicy.Decide(
            [
                new("requirement-fit", "block", "A real product finding.", Finding: "Fix the contract."),
                new("code-quality", "concerns", "No parseable verdict.", Classification: "review:unparseable"),
            ],
            concernRoundsUsed: 0,
            maxConcernRounds: 1);

        Assert.Equal(ReviewGrade.ProductFailure, decision.Grade);
        Assert.Equal(ReviewFollowUpAction.RetryAspect, decision.Action);
        Assert.Equal("code-quality", Assert.Single(decision.Findings).Aspect);
        Assert.Contains("code-quality", decision.Reason);
    }

    [Fact]
    public void Local_consumer_marks_retry_aspect_exhaustion_as_infrastructure()
    {
        var verdict = new AspectVerdict(
            "code-quality",
            AspectStatus.Concerns,
            "Aspect runner produced no parseable verdict.",
            "body",
            "review:unparseable");
        var decision = ReviewFollowUpPolicy.Decide(
            [new("code-quality", "concerns", verdict.Summary, Classification: verdict.ConcernTagId)],
            0,
            1);

        var exhausted = ReviewDecisionOrchestrator.MarkRetryAspectAsInfrastructure(
            AspectRunReport.From([verdict]),
            decision);

        Assert.True(exhausted.HasInfraFailure);
        Assert.True(Assert.Single(exhausted.Verdicts).IsInfraFailure);
    }

    [Fact]
    public void Local_consumer_preserves_a_block_while_marking_only_the_unparseable_aspect_as_infrastructure()
    {
        var block = new AspectVerdict("requirement-fit", AspectStatus.Block, "Contract mismatch.", "body", "requirement:block");
        var unparseable = new AspectVerdict("code-quality", AspectStatus.Concerns, "No parseable verdict.", "body", "review:unparseable");
        var decision = ReviewFollowUpPolicy.Decide(
            [
                new(block.Aspect, "block", block.Summary, Classification: block.ConcernTagId),
                new(unparseable.Aspect, "concerns", unparseable.Summary, Classification: unparseable.ConcernTagId),
            ], 0, 1);

        var report = ReviewDecisionOrchestrator.MarkRetryAspectAsInfrastructure(
            AspectRunReport.From([block, unparseable]), decision);

        Assert.True(report.HasInfraFailure);
        Assert.False(report.Verdicts.Single(item => item.Aspect == "requirement-fit").IsInfraFailure);
        Assert.True(report.Verdicts.Single(item => item.Aspect == "code-quality").IsInfraFailure);
    }

    [Fact]
    public void Remote_consumer_classifies_retry_aspect_exhaustion_as_review_infrastructure()
    {
        var request = new ReviewReportRequest(
            "reviewer",
            "instance",
            "lease",
            1,
            "report",
            "Pass",
            null,
            "concern",
            null!,
            null!,
            [],
            [],
            []);
        var decision = ReviewFollowUpPolicy.Decide(
            [new("code-quality", "concerns", "No parseable verdict.", Classification: "review:unparseable")],
            0,
            1);

        var classified = V1ReviewPlaneEndpoints.ClassifyRetryAspectExhaustion(request, decision);

        Assert.Equal("ReviewInfra", classified.Outcome);
        Assert.Equal("AspectVerdictUnparseable", classified.FailureClassification);
        Assert.Equal(decision.Reason, classified.Summary);
    }

    [Fact]
    public void Remote_consumer_classifies_mixed_block_and_unparseable_as_review_infrastructure()
    {
        var request = new ReviewReportRequest(
            "reviewer", "instance", "lease", 1, "report", "ProductFailure", null,
            "A product finding also exists.", null!, null!, [], [], []);
        var decision = ReviewFollowUpPolicy.Decide(
            [
                new("requirement-fit", "block", "Contract mismatch."),
                new("code-quality", "concerns", "No parseable verdict.", Classification: "review:unparseable"),
            ], 0, 1);

        var classified = V1ReviewPlaneEndpoints.ClassifyRetryAspectExhaustion(request, decision);

        Assert.Equal("ReviewInfra", classified.Outcome);
        Assert.Equal("AspectVerdictUnparseable", classified.FailureClassification);
        Assert.Contains("code-quality", classified.Summary);
    }

    [Fact]
    public void Block_path_remains_a_finding_round()
        => Assert.Equal(
            ReviewFollowUpAction.ReviewFindingRound,
            ReviewFollowUpPolicy.Decide(
                [new("tests-and-evidence", "block", "Required test fails.", Finding: "FooTests fails.")],
                concernRoundsUsed: 99,
                maxConcernRounds: 0).Action);

    [Fact]
    public void Finding_round_context_does_not_consume_the_concern_budget()
    {
        var folder = Path.Combine(Path.GetTempPath(), "review-finding-flow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var ledger = ReviewConcernRoundStore.RecordFinding(
                folder,
                maximumConcernRounds: 1,
                reviewAttemptId: "review-blocked",
                aspectIds: ["code-quality"],
                reviewedResultSha: "result-a",
                reviewedIntegrationTipSha: "integration-a",
                previousVerdicts: [new ReviewVerdictDto("code-quality", "block", "quality:concerns", "Dead code", "backend/Foo.cs", "Remove it")]);

            Assert.Equal(RunTriggers.ReviewFinding, ledger.RoundKind);
            Assert.Equal(0, ledger.Used);
            Assert.True(ReviewConcernRoundStore.TryConsume(
                folder,
                1,
                "review-concern",
                ["requirement-fit"],
                out var concern));
            Assert.Equal(1, concern.Used);
            Assert.Equal(RunTriggers.ReviewConcern, concern.RoundKind);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Scoped_review_carries_unaffected_aspects_and_reruns_required_cases()
    {
        var decisions = ScopedReviewPolicy.Plan(new ScopedReviewFacts(
            Enabled: true,
            ReviewedTreeIdentityMatches: true,
            DeltaFileCount: 2,
            MaximumDeltaFiles: 20,
            ChangedFiles: ["backend/Foo.cs", "contracts/api.schema.json"],
            RemovedFiles: ["frontend/src/app/foo.spec.ts"],
            PreviousAspects:
            [
                new("code-quality", "concerns", ["backend/Foo.cs"], RaisedFinding: true),
                new("requirement-fit", "pass", ["README.md"], RaisedFinding: false),
                new("documentation-impact", "pass", ["docs/start/README.md"], RaisedFinding: false),
                new("tests-and-evidence", "pass", ["backend.Tests/Bar.cs"], RaisedFinding: false),
            ]));

        Assert.True(decisions.Single(item => item.Aspect == "code-quality").Run);
        Assert.False(decisions.Single(item => item.Aspect == "requirement-fit").Run);
        Assert.True(decisions.Single(item => item.Aspect == "documentation-impact").Run);
        Assert.True(decisions.Single(item => item.Aspect == "tests-and-evidence").Run);
    }

    [Theory]
    [InlineData(false, true, 1, 20)]
    [InlineData(true, false, 1, 20)]
    [InlineData(true, true, 21, 20)]
    public void Scoped_review_falls_back_to_full_review(
        bool enabled, bool identityMatches, int delta, int bound)
    {
        var decisions = ScopedReviewPolicy.Plan(new ScopedReviewFacts(
            enabled, identityMatches, delta, bound,
            ["backend/Foo.cs"], [],
            [new("requirement-fit", "pass", ["README.md"], false)]));

        Assert.True(Assert.Single(decisions).Run);
    }
}
