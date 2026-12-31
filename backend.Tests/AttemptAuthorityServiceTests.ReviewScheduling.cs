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
    /// <summary>
    /// AGT-2762: a stale leased attempt at the queue head used to make
    /// ClaimNextReview answer LeaseExpired to the poller, which looped the
    /// daemon into a full re-registration instead of claiming the next
    /// queued task. It must instead requeue the stale attempt as a successor
    /// (linked, plan-less, classification LeaseExpired) and hand out the next
    /// claimable attempt in the same call.
    /// </summary>
    [Fact]
    public void ClaimNextReview_requeues_a_stale_lease_at_the_queue_head_and_hands_out_the_next_claimable_attempt()
    {
        var now = new DateTime(2026, 9, 8, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);

        var staleSource = service.AcquireRun(
            "AGT-STALE", "PROJ-1", null, "runner-a", "host-a", 60, "stale-run").RunAttempt!;
        SettleRunWithEnvelope(service, staleSource, new string('a', 40), "stale-run-complete");
        var staleReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-STALE", "PROJ-1", new string('a', 40), staleSource.AttemptId,
            "requirements", "policy", [], "stale-review-create")).ReviewAttempt!;
        staleReview = service.ClaimReview(
            staleReview.AttemptId, "reviewer-a", "review-host-a", 60, "stale-claim").ReviewAttempt!;

        now = now.AddSeconds(5);
        var freshSource = service.AcquireRun(
            "AGT-FRESH", "PROJ-1", null, "runner-b", "host-b", 60, "fresh-run").RunAttempt!;
        SettleRunWithEnvelope(service, freshSource, new string('b', 40), "fresh-run-complete");
        var freshReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-FRESH", "PROJ-1", new string('b', 40), freshSource.AttemptId,
            "requirements", "policy", [], "fresh-review-create")).ReviewAttempt!;

        // The stale lease expires; the fresh attempt is still unleased and
        // queued behind it (older CreatedAt).
        now = now.AddMinutes(2);

        var claimed = service.ClaimNextReview("reviewer-b", "review-host-b", "instance-b", 60);

        Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        Assert.Equal(freshReview.AttemptId, claimed.ReviewAttempt!.AttemptId);

        var requeued = service.GetReview(staleReview.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Failed, requeued.State);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, requeued.Outcome);
        Assert.Equal("LeaseExpired", requeued.FailureClassification);

        var projection = service.GetTaskProjection("AGT-STALE");
        var successor = projection.CurrentReviewAttempt!;
        Assert.NotEqual(staleReview.AttemptId, successor.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, successor.State);
        Assert.Null(successor.Subject.Plan);
    }

    [Fact]
    public async Task ClaimNextReview_bounds_renewed_worker_losses_across_restart_and_concurrent_polls()
    {
        var now = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (run, initial) = CreateReviewForLeaseRecovery(service);

        AttemptWriteResult Poll(string instance) =>
            service.ClaimNextReview("reviewer", "review-host", instance, 60);
        AttemptWriteReference Write(ReviewAttemptDto attempt, string key) =>
            new(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch, key);
        ReviewAttemptDto LoseWorker(ReviewAttemptDto attempt)
        {
            now = now.AddSeconds(30);
            var renewed = service.RenewReview(Write(attempt, "heartbeat"), "reviewer", 60);
            Assert.Equal(AttemptWriteStatus.Accepted, renewed.Status);
            now = now.AddSeconds(61);
            return renewed.ReviewAttempt!;
        }

        var initialLease = LoseWorker(Poll("first").ReviewAttempt!);
        Assert.Equal(initial.AttemptId, initialLease.AttemptId);
        var firstClaims = await Task.WhenAll(Task.Run(() => Poll("second")), Task.Run(() => Poll("other")));
        var firstSuccessor = Assert.Single(firstClaims.Where(claim => claim.Accepted)).ReviewAttempt!;
        Assert.Equal(initial.AttemptId, firstSuccessor.SourceReviewAttemptId);
        Assert.Equal(initial.Subject.SubjectId, firstSuccessor.Subject.SubjectId);
        Assert.Null(firstSuccessor.Subject.Plan);

        var firstSuccessorLease = LoseWorker(firstSuccessor);
        Assert.Equal(AttemptWriteStatus.NotFound, Poll("early").Status);
        var delayed = service.GetTaskProjection(initial.TaskKey).CurrentReviewAttempt!;
        Assert.Equal(firstSuccessor.AttemptId, delayed.SourceReviewAttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, delayed.State);

        service = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.NotFound, Poll("early-after-restart").Status);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ClaimReview(delayed.AttemptId, "reviewer", "review-host", 60, "direct-claim").Status);
        var due = now + AttemptAuthorityService.ReviewInfrastructureRetryBackoff[1];
        var backoff = service.ReadBoardReviewActivity()[initial.TaskKey].LeaseExpiryRecovery!;
        Assert.Equal(due, backoff.NextEligibleAt);
        Assert.Equal(firstSuccessorLease.Lease!.LastHeartbeat, backoff.LastHeartbeatAt);
        Assert.Equal("review authority", backoff.Owner);
        Assert.Null(service.ReadReviewQueue()[initial.TaskKey].Position);
        now = due;
        var laterClaims = await Task.WhenAll(Task.Run(() => Poll("last")), Task.Run(() => Poll("other")));
        var last = Assert.Single(laterClaims.Where(claim => claim.Accepted)).ReviewAttempt!;
        Assert.Equal(delayed.AttemptId, last.AttemptId);

        var lost = LoseWorker(last);
        Assert.Equal(AttemptWriteStatus.NotFound, Poll("over-budget").Status);
        service = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.NotFound, Poll("over-budget-after-restart").Status);
        Assert.Equal(AttemptWriteStatus.InvalidState, service.SettleReview(new SettleReviewAttemptRequest(
            Write(lost, "late"), initial.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass)).Status);
        Assert.Equal(AttemptWriteStatus.Superseded, service.SettleReview(new SettleReviewAttemptRequest(
            Write(initialLease, "late"), initial.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass)).Status);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ScheduleReviewInfrastructureRetry(last.AttemptId, "retry").Status);
        Assert.Equal(AttemptWriteStatus.InvalidState, service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            initial.TaskKey, initial.RepositoryId, initial.Subject.ExpectedResultSha, run.AttemptId,
            "updated-requirements", "policy", [], "recreate")).Status);
        var projection = service.GetTaskProjection(initial.TaskKey, includeArchived: true);
        Assert.Equal(last.AttemptId, projection.CurrentReviewAttempt!.AttemptId);
        Assert.Equal(3, projection.ReviewAttempts.Count);
        var held = projection.CurrentReviewAttempt.LeaseExpiryRecovery!;
        Assert.Equal("reviewer", held.ExecutorId);
        Assert.Equal("review-host", held.HostId);
        Assert.Equal(lost.Lease!.LastHeartbeat, held.LastHeartbeatAt);
        Assert.Equal(new[] { initial.AttemptId, firstSuccessor.AttemptId, last.AttemptId }, held.AttemptChain.ToArray());
        Assert.Equal("operator", held.Owner);
        Assert.Null(held.NextEligibleAt);
        var boardReview = service.ReadBoardReviewActivity()[initial.TaskKey];
        var cardQueue = TaskLiveStatusProjection.ReviewQueueFor(true, boardReview, null, null, null, now)!;
        Assert.Equal(TaskLiveQueueStates.Stalled, cardQueue.State);
        Assert.Contains("Last successful heartbeat at", cardQueue.Reason);
        Assert.Contains("Owner is operator", cardQueue.Reason);
        Assert.Contains(firstSuccessor.AttemptId, cardQueue.Reason);

        var replacementRun = service.AcquireRun(run.TaskKey, run.RepositoryId,
            run.AttemptId, "runner", "coding-host", 60, "replacement-run").RunAttempt!;
        SettleRunWithEnvelope(service, replacementRun, initial.Subject.ExpectedResultSha, "replacement-settle");
        var replacement = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            run.TaskKey, run.RepositoryId, initial.Subject.ExpectedResultSha, replacementRun.AttemptId,
            "requirements", "policy", [], "replacement-review")).ReviewAttempt!;
        Assert.Null(replacement.LeaseExpiryRecovery);
        Assert.Equal(replacement.AttemptId, Poll("replacement").AttemptId);
    }

    [Fact]
    public void Failed_claim_write_does_not_restart_the_review_stagnation_clock()
    {
        var now = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
        var writer = new BoardSnapshotWriter();
        var service = NewService(() => now, writer: writer);
        CreateReviewForLeaseRecovery(service);
        now = now.AddMinutes(10);
        writer.Fail = true;
        Assert.Throws<IOException>(() => service.ClaimNextReview("reviewer", "host", "instance", 60));
        var activity = service.ReadReviewClaimActivity();
        Assert.Equal(1, activity.PendingAttempts);
        Assert.Null(activity.LastClaimAt);

        writer.Fail = false;
        Assert.Equal(AttemptWriteStatus.Accepted, service.ClaimNextReview("reviewer", "host", "instance", 60).Status);
        Assert.Equal(now, service.ReadReviewClaimActivity().LastClaimAt);
    }

    [Fact]
    public void ClaimNextReview_failed_recovery_write_keeps_old_lease_until_retry_commits()
    {
        var now = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var writer = new BoardSnapshotWriter();
        var service = NewService(() => now, writer: writer);
        var (_, initial) = CreateReviewForLeaseRecovery(service);
        Assert.Equal(initial.AttemptId,
            service.ClaimNextReview("reviewer", "review-host", "first", 60).AttemptId);
        now = now.AddSeconds(61);
        writer.Fail = true;

        Assert.Throws<IOException>(() =>
            service.ClaimNextReview("reviewer", "review-host", "recovery", 60));
        Assert.Equal(AttemptLifecycleState.Leased, service.GetReview(initial.AttemptId)!.State);
        Assert.Null(service.ReadBoardReviewActivity()[initial.TaskKey].LeaseExpiryRecovery);

        writer.Fail = false;
        service = NewService(() => now, writer: writer);
        var successor = service.ClaimNextReview("reviewer", "review-host", "recovery", 60).ReviewAttempt!;
        Assert.Equal(initial.AttemptId, successor.SourceReviewAttemptId);
        Assert.Equal(2, service.GetTaskProjection(initial.TaskKey).ReviewAttempts.Count);
    }

    [Fact]
    public void ClaimNextReview_deferred_reservation_does_not_spend_recovery_budget()
    {
        var now = new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, initial) = CreateReviewForLeaseRecovery(service);
        for (var index = 0; index < 4; index++)
        {
            var reserved = service.ClaimNextReview("reviewer", "review-host", "instance", 60);
            Assert.Equal(initial.AttemptId, reserved.ReviewAttempt!.AttemptId);
            Assert.True(service.DeferReviewClaim(initial.AttemptId, "reviewer", "instance"));
            now = now.AddMinutes(2);
        }

        service = NewService(() => now);
        Assert.Equal(initial.AttemptId,
            service.ClaimNextReview("reviewer", "review-host", "instance", 60).AttemptId);
        now = now.AddMinutes(2);
        var successor = service.ClaimNextReview("reviewer", "review-host", "replacement", 60).ReviewAttempt!;
        Assert.Equal(initial.AttemptId, successor.SourceReviewAttemptId);
        Assert.Null(successor.LeaseExpiryRecovery!.LastHeartbeatAt);
        Assert.Equal(1, successor.LeaseExpiryRecovery.RetrySlotsSpent);
        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(successor.AttemptId, successor.LastFence, successor.AuthorityEpoch, "pass"),
            initial.Subject.ExpectedResultSha, ReviewTerminalOutcome.Pass)).Status);
        Assert.Equal(2, service.GetTaskProjection(initial.TaskKey).ReviewAttempts.Count);
    }

    private static (RunAttemptDto Run, ReviewAttemptDto Review) CreateReviewForLeaseRecovery(
        AttemptAuthorityService service)
    {
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "coding-host", 60, "run").RunAttempt!;
        var sha = new string('a', 40);
        SettleRunWithEnvelope(service, run, sha, "settle");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            run.TaskKey, run.RepositoryId, sha, run.AttemptId, "requirements", "policy", [], "review",
            Plan: new AgentStudio.TaskServer.Contracts.ReviewPlanDto([], []))).ReviewAttempt!;
        return (run, review);
    }

    [Fact]
    public void Quota_deferred_review_yields_queue_until_cooldown_expires()
    {
        var now = new DateTime(2026, 10, 22, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        foreach (var key in new[] { "AGT-ONE", "AGT-TWO" })
        {
            var run = service.AcquireRun(key, "PROJ-1", null, "runner", "host", 60,
                "run-" + key).RunAttempt!;
            SettleRunWithEnvelope(service, run, new string(key == "AGT-ONE" ? 'a' : 'b', 40),
                "complete-" + key);
            service.CreateReviewAttempt(new CreateReviewAttemptRequest(key, "PROJ-1",
                new string(key == "AGT-ONE" ? 'a' : 'b', 40), run.AttemptId,
                "requirements", "policy", [], "review-" + key));
            now = now.AddSeconds(1);
        }
        var first = service.ClaimNextReview("reviewer", "review-host", "instance", 60);
        Assert.Equal("AGT-ONE", first.ReviewAttempt!.TaskKey);
        Assert.True(service.DeferReviewClaim(first.ReviewAttempt.AttemptId,
            "reviewer", "instance"));
        var second = service.ClaimNextReview("reviewer", "review-host", "instance", 60);
        Assert.Equal("AGT-TWO", second.ReviewAttempt!.TaskKey);
        now = now.AddMinutes(1);
        var resumed = service.ClaimNextReview("reviewer", "review-host", "instance", 60);
        Assert.Equal("AGT-ONE", resumed.ReviewAttempt!.TaskKey);
    }

    [Fact]
    public void Urgent_review_claims_before_older_normal_review_and_survives_restart()
    {
        var now = new DateTime(2026, 10, 11, 10, 0, 0, DateTimeKind.Utc);
        var first = NewService(() => now);
        ReviewAttemptDto Create(string taskKey, char digit)
        {
            var run = first.AcquireRun(taskKey, "PROJ-1", null, "runner", "host", 60,
                $"run-{taskKey}").RunAttempt!;
            var sha = new string(digit, 40);
            SettleRunWithEnvelope(first, run, sha, $"settle-{taskKey}");
            return first.CreateReviewAttempt(new CreateReviewAttemptRequest(
                taskKey, "PROJ-1", sha, run.AttemptId, "requirements", "policy", [],
                $"review-{taskKey}")).ReviewAttempt!;
        }

        var older = Create("AGT-OLDER", 'a');
        now = now.AddMinutes(1);
        var newer = Create("AGT-NEWER", 'b');
        Assert.False(first.SetReviewPriority("AGT-NEWER", "high"));
        Assert.False(first.SetReviewPriority("AGT-NEWER", "urgent", () => false));
        Assert.True(first.SetReviewPriority("AGT-NEWER", "urgent"));
        Assert.Equal(1, first.ReadReviewQueue()["AGT-NEWER"].Position);
        Assert.Equal("AGT-NEWER", first.ReadReviewClaimActivity().OldestPendingTaskKey);
        Assert.Equal(older.CreatedAt, first.ReadReviewClaimActivity().OldestPendingCreatedAt);

        var restarted = NewService(() => now);
        Assert.Equal("urgent", restarted.ReadReviewQueue()["AGT-NEWER"].Priority);
        Assert.Equal(1, restarted.ReadReviewQueue()["AGT-NEWER"].Position);
        Assert.Equal(newer.AttemptId,
            restarted.ClaimNextReview("reviewer", "review-host", "instance", 60).ReviewAttempt!.AttemptId);
        Assert.Equal(older.AttemptId,
            restarted.ClaimNextReview("reviewer", "review-host", "instance", 60).ReviewAttempt!.AttemptId);
    }

    [Fact]
    public void Review_priority_set_before_attempt_creation_is_applied_after_restart()
    {
        var first = NewService();
        Assert.True(first.SetReviewPriority("AGT-LATER", "urgent"));
        var restarted = NewService();
        var run = restarted.AcquireRun("AGT-LATER", "PROJ-1", null, "runner", "host", 60,
            "run-later").RunAttempt!;
        var sha = new string('c', 40);
        SettleRunWithEnvelope(restarted, run, sha, "settle-later");
        restarted.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-LATER", "PROJ-1", sha, run.AttemptId,
            "requirements", "policy", [], "review-later"));

        Assert.Equal("urgent", restarted.ReadReviewQueue()["AGT-LATER"].Priority);
        Assert.Equal("AGT-LATER",
            restarted.ClaimNextReview("reviewer", "review-host", "instance", 60).ReviewAttempt!.TaskKey);
    }

    [Fact]
    public void Review_priority_follows_infrastructure_retry_and_clears_after_verdict()
    {
        var service = NewService();
        var (run, first) = CompletedRunWithReview(service, "sha-a");
        Assert.True(service.SetReviewPriority("AGT-1", "urgent"));
        var claimed = service.ClaimReview(first.AttemptId, "reviewer", "host", 60, "claim-first").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "infra-failure"),
            "sha-a", ReviewTerminalOutcome.InfrastructureFailure));
        var retry = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId, "req", "policy", [],
            "retry-review", first.AttemptId)).ReviewAttempt!;
        Assert.Equal("urgent", service.ReadReviewQueue()["AGT-1"].Priority);
        Assert.True(service.SetReviewPriority("AGT-1", "normal"));
        Assert.Equal("normal", service.ReadReviewQueue()["AGT-1"].Priority);
        var leased = service.ClaimReview(retry.AttemptId, "reviewer", "host", 60, "claim-retry").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(leased.AttemptId, leased.LastFence, leased.AuthorityEpoch, "pass-review"),
            "sha-a", ReviewTerminalOutcome.Pass));
        Assert.Equal("normal", service.ReadReviewQueue()["AGT-1"].Priority);
        Assert.Equal("normal", NewService().ReadReviewQueue()["AGT-1"].Priority);
    }

    /// <summary>
    /// When nothing else is queued, ClaimNextReview's own successor becomes
    /// the next claimable attempt instead of returning NotFound.
    /// </summary>
    [Fact]
    public void ClaimNextReview_hands_out_its_own_requeued_successor_when_nothing_else_is_queued()
    {
        var now = new DateTime(2026, 9, 8, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-ONLY", "PROJ-1", null, "runner-a", "host-a", 60, "only-run").RunAttempt!;
        SettleRunWithEnvelope(service, run, new string('c', 40), "only-run-complete");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-ONLY", "PROJ-1", new string('c', 40), run.AttemptId,
            "requirements", "policy", [], "only-review-create")).ReviewAttempt!;
        service.ClaimReview(review.AttemptId, "reviewer-a", "review-host-a", 60, "only-claim");

        now = now.AddMinutes(2);
        var claimed = service.ClaimNextReview("reviewer-b", "review-host-b", "instance-b", 60);

        Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        Assert.NotEqual(review.AttemptId, claimed.ReviewAttempt!.AttemptId);
        Assert.Equal(review.AttemptId, claimed.ReviewAttempt.SourceReviewAttemptId);
    }

    private static void SettleRunWithEnvelope(
        AttemptAuthorityService service, RunAttemptDto run, string resultSha, string idempotencyKey)
    {
        var envelope = new AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope(
            run.RepositoryId, run.AttemptId,
            new string('0', 40), resultSha,
            "refs/agent-studio/results/" + run.AttemptId, null,
            new string('1', 64));
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, idempotencyKey),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = envelope,
            ResultEnvelopeDigest = AgentStudio.TaskServer.Contracts.ResultEnvelopeDigest.Compute(envelope),
        });
    }
}
