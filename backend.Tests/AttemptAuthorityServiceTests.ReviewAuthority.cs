using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

// clock-independent: Dated authority scenarios inject their clock through the shared NewService fixture.

public sealed partial class AttemptAuthorityServiceTests
{
    [Theory]
    [InlineData("host-b", null, null)]
    [InlineData("host-a", "one", "two")]
    public void A_live_claim_replay_after_restart_requires_the_original_host_and_instance(
        string otherHost, string? firstInstance, string? otherInstance)
    {
        var now = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var first = service.ClaimReview(review.AttemptId, "reviewer", "host-a", 120, "shared-key", firstInstance);
        Assert.Equal(AttemptWriteStatus.Accepted, first.Status);
        service = NewService(() => now);

        var other = service.ClaimReview(review.AttemptId, "reviewer", otherHost, 120, "shared-key", otherInstance);
        Assert.Equal(AttemptWriteStatus.StaleFence, other.Status);
        var replay = service.ClaimReview(review.AttemptId, "reviewer", "host-a", 120, "shared-key", firstInstance);
        Assert.Equal(AttemptWriteStatus.Duplicate, replay.Status);
        Assert.Equal(first.ReviewAttempt!.Lease!.LeaseId, replay.ReviewAttempt!.Lease!.LeaseId);
    }

    [Fact]
    public void A_rejected_head_mismatch_stays_rejected_on_report_replay_after_restart()
    {
        var service = NewService();
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim").ReviewAttempt!;
        var report = new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "report"),
            "sha-b", ReviewTerminalOutcome.Pass);
        Assert.Equal(AttemptWriteStatus.SubjectMismatch, service.SettleReview(report).Status);

        var replay = NewService().SettleReview(report);
        Assert.Equal(AttemptWriteStatus.SubjectMismatch, replay.Status);
        Assert.Single(replay.ReviewAttempt!.Reports);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, replay.ReviewAttempt.Outcome);
    }

    [Fact]
    public void Report_at_lease_expiry_after_restart_leaves_the_attempt_available_for_takeover()
    {
        var now = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim").ReviewAttempt!;
        service = NewService(() => now);
        now = claimed.Lease!.ExpiresAt;
        var report = new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "report"),
            "sha-a", ReviewTerminalOutcome.Pass);
        Assert.Equal(AttemptWriteStatus.LeaseExpired, service.SettleReview(report).Status);
        Assert.Empty(service.GetReview(review.AttemptId)!.Reports);
        var takeover = service.ClaimReview(review.AttemptId, "peer", "other", 60, "takeover");
        Assert.Equal(AttemptWriteStatus.Accepted, takeover.Status);
        Assert.Equal(AttemptWriteStatus.StaleFence, service.SettleReview(report).Status);
    }

    [Fact]
    public void Infrastructure_retry_creates_new_review_attempt_for_same_subject_without_new_run()
    {
        var service = NewService();
        var (run, firstReview) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(firstReview.AttemptId, "reviewer-a", "host-a", 60, "claim-review-a").ReviewAttempt!;
        var renewed = service.RenewReview(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "renew-review-a"),
            "reviewer-a", 120).ReviewAttempt!;
        Assert.True(renewed.Lease!.ExpiresAt >= claimed.Lease!.ExpiresAt);
        var failed = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(renewed.AttemptId, renewed.LastFence, renewed.AuthorityEpoch, "settle-review-a"),
            "sha-a", ReviewTerminalOutcome.InfrastructureFailure, "worker-lost", "partition"));
        Assert.Equal(AttemptWriteStatus.Accepted, failed.Status);

        var retry = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "review-create-b", firstReview.AttemptId));
        var projection = service.GetTaskProjection("AGT-1");

        Assert.Equal(firstReview.Subject.SubjectId, retry.ReviewAttempt!.Subject.SubjectId);
        Assert.Equal(firstReview.AttemptId, retry.ReviewAttempt.SourceReviewAttemptId);
        Assert.Single(projection.RunAttempts);
        Assert.Equal(2, projection.ReviewAttempts.Count);
    }

    [Fact]
    public void Preparation_failure_retry_uses_rebuilt_plan_for_the_current_source()
    {
        var service = NewService();
        var run = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner", "host", 60, "run-create").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete"),
            Outcome = "done",
            ResultSha = "sha-a",
        });
        var stalePlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], Preparation:
            [
                new AgentStudio.TaskServer.Contracts.ReviewPreparationCommandDto(
                    "prepare-1", "bash", ["-lc", "npm ci"], "stale-salvage"),
            ]);
        var firstReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "review-create-a", Plan: stalePlan)).ReviewAttempt!;
        var claimed = service.ClaimReview(
            firstReview.AttemptId, "reviewer", "host", 60, "review-claim").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-settle"),
            "sha-a",
            ReviewTerminalOutcome.InfrastructureFailure,
            "PreparationFailed",
            "preparation directory is missing"));
        var rebuiltPlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto([], []);

        var retry = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "review-create-b", firstReview.AttemptId, Plan: rebuiltPlan)).ReviewAttempt!;

        Assert.Same(rebuiltPlan, retry.Subject.Plan);
        Assert.Empty(retry.Subject.Plan!.Preparation ?? []);
        Assert.NotEqual(firstReview.Subject.Plan, retry.Subject.Plan);
    }

    /// <summary>
    /// AGT-2827: a project build-profile or pipeline-step edit must reach a
    /// ReviewAttempt that is still queued (Pending, unclaimed) - the incident
    /// this closes had a corrected build profile never take effect because the
    /// queued attempt's plan had already been frozen at creation.
    /// </summary>
    [Fact]
    public void ReplanPendingReview_rewrites_a_still_queued_attempts_plan()
    {
        var service = NewService();
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "run-create").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete"),
            Outcome = "done",
            ResultSha = "sha-a",
        });
        var stalePlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], BuildProfileFingerprint: "stale-profile");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "review-create-a", Plan: stalePlan)).ReviewAttempt!;
        Assert.Equal(AttemptLifecycleState.Pending, review.State);
        Assert.Contains(review.AttemptId, service.ListPendingReviewAttempts().Select(r => r.AttemptId));

        var freshPlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], BuildProfileFingerprint: "corrected-profile");
        var replanned = service.ReplanPendingReview(review.AttemptId, freshPlan);

        Assert.Equal(AttemptWriteStatus.Accepted, replanned.Status);
        Assert.Same(freshPlan, replanned.ReviewAttempt!.Subject.Plan);
        Assert.Same(freshPlan, service.GetReview(review.AttemptId)!.Subject.Plan);
    }

    [Fact]
    public void ReplanPendingReview_leaves_a_claimed_attempts_frozen_plan_untouched()
    {
        var service = NewService();
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "review-claim").ReviewAttempt!;
        Assert.Equal(AttemptLifecycleState.Leased, claimed.State);
        Assert.DoesNotContain(claimed.AttemptId, service.ListPendingReviewAttempts().Select(r => r.AttemptId));

        var freshPlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], BuildProfileFingerprint: "corrected-profile");
        var result = service.ReplanPendingReview(claimed.AttemptId, freshPlan);

        Assert.Equal(AttemptWriteStatus.InvalidState, result.Status);
        Assert.NotSame(freshPlan, service.GetReview(claimed.AttemptId)!.Subject.Plan);
    }

    [Fact]
    public void Living_process_reclaim_of_its_own_dead_lease_keeps_answering_LeaseExpired()
    {
        var now = new DateTime(2026, 7, 28, 0, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var first = service.ClaimReview(
            review.AttemptId, "reviewer", "host", 30, "claim-crash").ReviewAttempt!;

        // Same delivery key = the claiming PROCESS is still alive (a restart
        // changes the instance id and thus the key) and its executor may still
        // be running. Minting a fresh fence here would double-execute the
        // review and discard the first run as StaleFence, so the claim keeps
        // bouncing with LeaseExpired; the daemon's in-flight dedup skips it.
        // A genuine crash takeover arrives with a NEW key and is covered by
        // Review_takeover_on_same_attempt_rejects_old_claim_and_renewal_replays.
        now = now.AddSeconds(31);
        var reclaimed = service.ClaimReview(review.AttemptId, "reviewer", "host", 30, "claim-crash");

        Assert.Equal(AttemptWriteStatus.LeaseExpired, reclaimed.Status);
        Assert.Equal(first.LastFence, reclaimed.ReviewAttempt!.LastFence);

        var takeover = service.ClaimReview(review.AttemptId, "reviewer", "host", 30, "claim-after-restart");
        Assert.Equal(AttemptWriteStatus.Accepted, takeover.Status);
        Assert.True(takeover.ReviewAttempt!.LastFence > first.LastFence);
    }

    [Fact]
    public void Review_takeover_on_same_attempt_rejects_old_claim_and_renewal_replays()
    {
        var now = new DateTime(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var first = service.ClaimReview(
            review.AttemptId, "reviewer", "host", 30, "claim-first").ReviewAttempt!;
        var renew = new AttemptWriteReference(
            first.AttemptId, first.LastFence, first.AuthorityEpoch, "renew-first");
        Assert.Equal(AttemptWriteStatus.Accepted, service.RenewReview(renew, "reviewer", 30).Status);
        Assert.Equal(AttemptWriteStatus.Duplicate,
            service.ClaimReview(review.AttemptId, "reviewer", "host", 30, "claim-first").Status);

        now = now.AddSeconds(31);
        var takeover = service.ClaimReview(
            review.AttemptId, "reviewer", "host", 30, "claim-second").ReviewAttempt!;
        var oldClaim = service.ClaimReview(
            review.AttemptId, "reviewer", "host", 30, "claim-first");
        var oldRenew = service.RenewReview(renew, "reviewer", 30);

        Assert.True(takeover.LastFence > first.LastFence);
        Assert.Equal(AttemptWriteStatus.StaleFence, oldClaim.Status);
        Assert.Equal(AttemptWriteStatus.StaleFence, oldRenew.Status);
    }

    [Fact]
    public void New_result_supersedes_old_review_and_late_report_is_retained_but_cannot_settle()
    {
        var service = NewService();
        var (_, oldReview) = CompletedRunWithReview(service, "sha-a");
        var oldClaim = service.ClaimReview(oldReview.AttemptId, "reviewer-a", "host-a", 60, "claim-old").ReviewAttempt!;
        var oldRenewWrite = new AttemptWriteReference(
            oldClaim.AttemptId, oldClaim.LastFence, oldClaim.AuthorityEpoch, "renew-old");
        Assert.Equal(AttemptWriteStatus.Accepted,
            service.RenewReview(oldRenewWrite, "reviewer-a", 60).Status);

        var runB = service.AcquireRun("AGT-1", "PROJ-1", oldReview.SourceRunAttemptId, "runner-b", "host-b", 60, "run-b").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                runB.AttemptId,
                runB.LastFence,
                runB.AuthorityEpoch,
                "complete-b"),
            Outcome = "done",
            ResultSha = "sha-b",
        });

        var replayedClaim = service.ClaimReview(
            oldReview.AttemptId, "reviewer-a", "host-a", 60, "claim-old");
        var replayedRenew = service.RenewReview(oldRenewWrite, "reviewer-a", 60);

        var replayedOldCompletion = service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                oldReview.SourceRunAttemptId,
                oldClaim.LastFence - 1,
                oldClaim.AuthorityEpoch,
                "run-complete"),
            Outcome = "done",
            ResultSha = "sha-a",
        });

        service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-b", runB.AttemptId, "req", "policy", [], "review-b"));

        var late = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(oldClaim.AttemptId, oldClaim.LastFence, oldClaim.AuthorityEpoch, "late-a"),
            "sha-a", ReviewTerminalOutcome.Pass));
        var lateCreate = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", oldReview.SourceRunAttemptId,
            "req", "policy", [], "late-review-a"));
        var projection = service.GetTaskProjection("AGT-1");

        Assert.Equal(AttemptWriteStatus.Superseded, late.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, replayedOldCompletion.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, lateCreate.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, replayedClaim.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, replayedRenew.Status);
        var historical = Assert.Single(projection.ReviewAttempts, x => x.AttemptId == oldReview.AttemptId);
        Assert.Equal(AttemptLifecycleState.Superseded, historical.State);
        var retainedReport = Assert.Single(historical.Reports);
        Assert.Equal("late-a", retainedReport.IdempotencyKey);
        Assert.Equal("sha-a", retainedReport.MaterializedResultSha);
        Assert.Equal(ReviewTerminalOutcome.Pass, retainedReport.Outcome);
        Assert.Equal(AttemptWriteStatus.Superseded, retainedReport.AuthorityStatus);
        Assert.Equal("sha-b", projection.CurrentReviewSubject!.ExpectedResultSha);
    }

    [Fact]
    public void Replayed_review_settlement_is_superseded_after_a_new_subject_becomes_current()
    {
        var service = NewService();
        var (_, reviewA) = CompletedRunWithReview(service, "sha-a");
        var claimA = service.ClaimReview(
            reviewA.AttemptId, "reviewer-a", "host-a", 60, "claim-a").ReviewAttempt!;
        var settlement = new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                claimA.AttemptId, claimA.LastFence, claimA.AuthorityEpoch, "settle-a"),
            "sha-a",
            ReviewTerminalOutcome.Pass);
        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleReview(settlement).Status);

        var runB = service.AcquireRun(
            "AGT-1", "PROJ-1", reviewA.SourceRunAttemptId,
            "runner-b", "host-b", 60, "run-b").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                runB.AttemptId,
                runB.LastFence,
                runB.AuthorityEpoch,
                "complete-b"),
            Outcome = "done",
            ResultSha = "sha-b",
        });
        service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-b", runB.AttemptId,
            "req", "policy", [], "review-b"));

        var replay = service.SettleReview(settlement);

        Assert.Equal(AttemptWriteStatus.Superseded, replay.Status);
        Assert.Equal(reviewA.AttemptId, replay.AttemptId);
        Assert.Equal("sha-b", service.GetTaskProjection("AGT-1").CurrentReviewSubject!.ExpectedResultSha);
    }

    [Fact]
    public void Daemon_generations_cannot_reuse_one_report_key_for_different_terminal_results()
    {
        var service = NewService();
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(
            review.AttemptId,
            "reviewer",
            "review-host",
            60,
            "claim-generation-one").ReviewAttempt!;
        var write = new AttemptWriteReference(
            claimed.AttemptId,
            claimed.LastFence,
            claimed.AuthorityEpoch,
            $"review-report:{claimed.AttemptId}:{claimed.LastFence}");

        var first = service.SettleReview(new SettleReviewAttemptRequest(
            write,
            "sha-a",
            ReviewTerminalOutcome.Pass,
            Reason: "generation one completed the adopted worker"));
        var conflicting = service.SettleReview(new SettleReviewAttemptRequest(
            write,
            "sha-a",
            ReviewTerminalOutcome.ProductFailure,
            Reason: "generation two tried a different terminal payload"));

        Assert.Equal(AttemptWriteStatus.Accepted, first.Status);
        Assert.Equal(AttemptWriteStatus.Invalid, conflicting.Status);
        Assert.Contains("different terminal payload", conflicting.Message, StringComparison.Ordinal);
        var terminal = service.GetReview(review.AttemptId)!;
        Assert.Equal(ReviewTerminalOutcome.Pass, terminal.Outcome);
        Assert.Single(terminal.Reports);
    }

    [Fact]
    public void Idempotency_keys_are_scoped_by_task_and_cannot_alias_another_attempt()
    {
        var service = NewService();

        var first = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 60, "same-key");
        var second = service.AcquireRun("AGT-2", "PROJ-1", null, "runner", "host", 60, "same-key");

        Assert.Equal(AttemptWriteStatus.Accepted, first.Status);
        Assert.Equal(AttemptWriteStatus.Accepted, second.Status);
        Assert.NotEqual(first.AttemptId, second.AttemptId);
        Assert.Equal("AGT-2", second.RunAttempt!.TaskKey);

        var write = new AttemptWriteReference(
            first.AttemptId, first.RunAttempt!.LastFence, first.RunAttempt.AuthorityEpoch, "same-key");
        Assert.Equal(AttemptWriteStatus.Accepted, service.AcceptRunWrite(write).Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, service.AcceptRunWrite(write).Status);
    }

    [Fact]
    public void Real_remote_completion_subject_fails_closed_when_materialized_sha_differs()
    {
        var service = NewService();
        var (_, review) = CompletedRunWithReview(service, "589c462f");
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "review-host", 60, "review-claim").ReviewAttempt!;

        var mismatch = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-result"),
            "61306343", ReviewTerminalOutcome.Pass));

        Assert.Equal(AttemptWriteStatus.SubjectMismatch, mismatch.Status);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, mismatch.ReviewAttempt!.Outcome);
        Assert.Equal("immutable-result-mismatch", mismatch.ReviewAttempt.FailureClassification);
        Assert.NotEqual(AttemptLifecycleState.Completed, mismatch.ReviewAttempt.State);
    }
}
