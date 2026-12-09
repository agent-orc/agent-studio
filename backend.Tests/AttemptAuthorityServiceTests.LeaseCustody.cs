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
    [Fact]
    public void Deferred_review_claim_waits_across_hosts_and_restart_before_a_new_fence()
    {
        var now = DateTime.UnixEpoch;
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(
            review.AttemptId,
            "reviewer",
            "host",
            60,
            "v1-review-claim:reviewer:instance-a:" + review.AttemptId,
            "instance-a").ReviewAttempt!;

        Assert.True(service.DeferReviewClaim(review.AttemptId, "reviewer", "instance-a"));
        var deferred = service.GetReview(review.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Pending, deferred.State);
        Assert.Null(deferred.Lease);

        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ClaimReview(review.AttemptId, "other", "host-b", 60, "another-claim").Status);
        service = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ClaimReview(review.AttemptId, "third", "host-c", 60, "restart-claim").Status);
        service = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.NotFound,
            service.ClaimNextReview("other", "host-b", "instance-b", 60).Status);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            service.ClaimReview(review.AttemptId, "other", "host-b", 60, "other").Status);
        now = now.AddMinutes(1);
        var reclaimed = service.ClaimReview(
            review.AttemptId,
            "reviewer",
            "host",
            60,
            "v1-review-claim:reviewer:instance-a:" + review.AttemptId,
            "instance-a").ReviewAttempt!;
        Assert.Equal(review.AttemptId, reclaimed.AttemptId);
        Assert.True(reclaimed.LastFence > claimed.LastFence);
    }

    [Fact]
    public void Terminal_custody_survives_expiry_and_projection_interruption()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var authority = NewService(() => now);
        var run = authority.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 60, "claim").RunAttempt!;
        var write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "reserve-completion");
        now = now.AddMinutes(5);
        Assert.Equal(AttemptWriteStatus.StaleFence, authority.RenewRun(
            write with { Fence = write.Fence + 1 }, "runner-a", 60, run.Lease!.LeaseId,
            expectedTaskKey: run.TaskKey, finalizing: true).Status);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.RenewRun(
            write, "runner-a", 60, run.Lease!.LeaseId,
            expectedTaskKey: run.TaskKey, finalizing: true).Status);

        now = now.AddMinutes(5);
        authority = NewService(() => now);
        Assert.True(authority.GetRun(run.AttemptId)!.CompletionPending);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            authority.AcquireRun(run.TaskKey, run.RepositoryId, null, "runner-b", "host-b", 60, "replacement").Status);
        Assert.True(new RunLeaseService(Microsoft.Extensions.Logging.Abstractions.NullLogger<RunLeaseService>.Instance,
            authority, () => now).IsCompletionPending(run.TaskKey));
        var completion = new SettleRunAttemptRequest
        {
            Write = write with { IdempotencyKey = "completion" },
            Outcome = "done",
            ResultSha = new string('a', 40),
            ExecutorId = "runner-a",
            LeaseId = run.Lease.LeaseId,
            ExpectedTaskKey = run.TaskKey,
            RequiresCompletionReceipt = true,
        };
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(completion).Status);

        authority = NewService(() => now);
        Assert.Equal(AttemptWriteStatus.InvalidState,
            authority.AcquireRun(run.TaskKey, run.RepositoryId, null, "runner-b", "host-b", 60, "replacement").Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, authority.SettleRun(completion).Status);
        var receipt = new RemoteRunCompletionResponse(run.TaskKey, "done", TaskStates.AutoReview, RunAttemptId: run.AttemptId);
        authority.RecordRemoteCompletionReceipt(run.AttemptId, receipt);
        authority = NewService(() => now);
        Assert.Equal(receipt, authority.SettleRun(completion).RunAttempt?.CompletionReceipt);
        Assert.False(authority.GetRun(run.AttemptId)!.CompletionPending);

        var next = authority.AcquireRun(run.TaskKey, run.RepositoryId, null, "runner-b", "host-b", 60, "replacement").RunAttempt!;
        var nextWrite = new AttemptWriteReference(next.AttemptId, next.LastFence, next.AuthorityEpoch, "next-finalization");
        Assert.Equal(AttemptWriteStatus.Accepted, authority.RenewRun(
            nextWrite, "runner-b", 60, next.Lease!.LeaseId, expectedTaskKey: next.TaskKey, finalizing: true).Status);
        Assert.True(authority.RevokeRunForOperatorMove(next.TaskKey, next.AttemptId, "Operator revoked the attempt."));
        Assert.Equal(AttemptWriteStatus.Accepted,
            authority.AcquireRun(run.TaskKey, run.RepositoryId, null, "runner-c", "host-c", 60, "after-revoke").Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failed_completion_receipt_write_keeps_custody_until_a_durable_retry(bool useJournal)
    {
        if (OperatingSystem.IsWindows()) return;

        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var authority = NewService(() => now, writer: useJournal ? null : new ControllableAtomicJsonFileWriter());
        var run = authority.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 60, "claim").RunAttempt!;
        var completion = new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "completion"),
            Outcome = "done",
            ResultSha = new string('a', 40),
            ExecutorId = "runner-a",
            LeaseId = run.Lease!.LeaseId,
            ExpectedTaskKey = run.TaskKey,
            RequiresCompletionReceipt = true,
        };
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(completion).Status);
        authority.CheckpointForMigration();

        var receipt = new RemoteRunCompletionResponse(run.TaskKey, "done", TaskStates.AutoReview, RunAttemptId: run.AttemptId);
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(_ => 42, _ =>
        {
            Marshal.SetLastPInvokeError(5);
            return -1;
        }, _ => { }))
        {
            for (var retry = 0; retry < 2; retry++)
            {
                Assert.Throws<DirectoryDurabilityException>(() =>
                    authority.RecordRemoteCompletionReceipt(run.AttemptId, receipt));
                var replay = authority.SettleRun(completion);
                Assert.Equal(AttemptWriteStatus.Duplicate, replay.Status);
                Assert.Null(replay.RunAttempt!.CompletionReceipt);
                Assert.True(replay.RunAttempt.CompletionPending);
            }
        }

        authority.RecordRemoteCompletionReceipt(run.AttemptId, receipt);
        var restarted = NewService(() => now).SettleRun(completion);
        Assert.Equal(AttemptWriteStatus.Duplicate, restarted.Status);
        Assert.Equal(receipt, restarted.RunAttempt!.CompletionReceipt);
        Assert.False(restarted.RunAttempt.CompletionPending);
    }

    [Fact]
    public void Refusing_executors_yield_to_a_capable_peer_after_the_shared_cooldown()
    {
        var now = DateTime.UnixEpoch;
        var service = NewService(() => now);
        var sha = new string('a', 40);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "coding-host", 60, "run").RunAttempt!;
        SettleRunWithEnvelope(service, run, sha, "complete");
        var review = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            run.TaskKey, "PROJ-1", sha, run.AttemptId, "requirements", "policy", [], "review")).ReviewAttempt!;
        AttemptWriteResult Poll(string executor, string instance) =>
            service.ClaimNextReview(executor, "shared-host", instance, 120);

        foreach (var executor in new[] { "first", "second" })
        {
            var claim = Poll(executor, "original");
            Assert.Equal(AttemptWriteStatus.Accepted, claim.Status);
            Assert.True(service.DeferReviewClaim(review.AttemptId, executor, "original",
                claim.ReviewAttempt!.LastFence));
            Assert.Equal(AttemptWriteStatus.NotFound, Poll("capable", "ready").Status);
            now = now.AddSeconds(5);
        }

        service = NewService(() => now);
        foreach (var executor in new[] { "first", "second" })
        {
            Assert.Equal(AttemptWriteStatus.NotFound, Poll(executor, "restarted").Status);
            Assert.Equal(AttemptWriteStatus.InvalidState,
                service.ClaimReview(review.AttemptId, executor, "shared-host", 120, "direct").Status);
        }
        var accepted = Poll("capable", "ready");
        Assert.Equal(AttemptWriteStatus.Accepted, accepted.Status);
        Assert.Equal(review.AttemptId, accepted.ReviewAttempt!.AttemptId);
    }

    [Fact]
    public void Completion_replay_stays_duplicate_after_the_key_bound_trims_a_long_run()
    {
        // AGT-4774: AGT-4745 shipped logs every few seconds. The trim kept the
        // last keys in HashSet order, a reused free slot put the settle key
        // first, and every completion replay failed as "no longer has write
        // authority" while the completion stayed pending.
        var now = new DateTime(2026, 12, 6, 22, 10, 49, DateTimeKind.Utc);
        var service = NewService(() => now);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 600, "claim-1").RunAttempt!;
        AttemptWriteReference Write(string key) => new(run.AttemptId, run.LastFence, run.AuthorityEpoch, key);
        for (var index = 0; index < 60; index++)
            Assert.True(service.AcceptRunWrite(Write($"log-{index}")).Accepted);
        var completion = new SettleRunAttemptRequest
        {
            Write = Write("completion:done"),
            Outcome = "failed",
            ExecutorId = "runner-a",
            RequiresCompletionReceipt = true,
        };

        Assert.Equal(AttemptWriteStatus.Accepted, service.SettleRun(completion).Status);
        var pending = service.GetTaskProjection("AGT-1").CurrentRunAttempt!;
        Assert.True(pending.CompletionPending);
        Assert.Equal(now, pending.CompletionPendingSince);
        Assert.Equal(AttemptWriteStatus.Duplicate, service.SettleRun(completion).Status);
        for (var index = 60; index < 120; index++)
            service.ReleaseRun(Write($"cleanup-{index}"), "runner-a");
        Assert.Equal(AttemptWriteStatus.Duplicate, service.SettleRun(completion).Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, NewService(() => now).SettleRun(completion).Status);
    }

    [Fact]
    public void Restart_preserves_attempt_lease_expiry_fence_epoch_and_review_subject()
    {
        var now = new DateTime(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
        var first = NewService(() => now);
        var run = first.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 120, "claim-1");
        Assert.Equal(AttemptWriteStatus.Accepted, run.Status);
        var settled = first.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.RunAttempt!.AttemptId,
                run.RunAttempt.LastFence,
                run.RunAttempt.AuthorityEpoch,
                "completion-1"),
            Outcome = "done",
            ResultSha = "589c462f",
        });
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
        var cleanupReference = new AttemptWriteReference(
            run.RunAttempt.AttemptId, run.RunAttempt.LastFence, run.RunAttempt.AuthorityEpoch, "cleanup-1");
        Assert.Equal(AttemptWriteStatus.Accepted, first.ReleaseRun(cleanupReference, "runner-a").Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, first.ReleaseRun(cleanupReference, "runner-a").Status);
        var review = first.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "589c462f", run.RunAttempt.AttemptId,
            "requirements-hash", "policy-hash", ["artifact:abc"], "review-create-1"));
        var reviewLease = first.ClaimReview(
            review.ReviewAttempt!.AttemptId, "reviewer", "review-host", 120, "review-claim-1").ReviewAttempt!;

        var restarted = NewService(() => now.AddSeconds(30));
        var projection = restarted.GetTaskProjection("agt-1");

        Assert.Equal(run.RunAttempt.AttemptId, projection.CurrentRunAttempt!.AttemptId);
        Assert.Equal(run.RunAttempt.LastFence, projection.CurrentRunAttempt.LastFence);
        Assert.Equal(run.RunAttempt.AuthorityEpoch, projection.AuthorityEpoch);
        Assert.Equal(AttemptLifecycleState.Completed, projection.CurrentRunAttempt.State);
        Assert.Equal("runner-a", projection.CurrentRunAttempt.Lease!.ExecutorId);
        Assert.Equal("host-a", projection.CurrentRunAttempt.Lease.HostId);
        Assert.Equal("589c462f", projection.CurrentReviewSubject!.ExpectedResultSha);
        Assert.Equal("host-a", projection.CurrentReviewSubject.CodingHostId);
        Assert.Equal(review.ReviewAttempt!.AttemptId, projection.CurrentReviewAttempt!.AttemptId);
        Assert.Equal(reviewLease.LastFence, projection.CurrentReviewAttempt.LastFence);
        Assert.Equal(reviewLease.Lease!.ExpiresAt, projection.CurrentReviewAttempt.Lease!.ExpiresAt);
        Assert.Equal(AttemptWriteStatus.Duplicate, restarted.ClaimReview(
            review.ReviewAttempt.AttemptId, "reviewer", "review-host", 120, "review-claim-1").Status);

        var next = restarted.AcquireRun(
            "agt-1", "PROJ-1", run.RunAttempt.AttemptId, "runner-b", "host-b", 120, "claim-2").RunAttempt!;
        Assert.True(next.LastFence > reviewLease.LastFence);
    }

    [Fact]
    public void Registration_re_adopts_expired_coding_and_review_leases_without_changing_fences()
    {
        var now = new DateTime(2026, 8, 11, 20, 0, 0, DateTimeKind.Utc);
        var first = NewService(() => now);
        var run = first.AcquireRun(
            "AGT-1", "PROJ-1", null, "coding-runner", "host-a", 30, "coding-claim",
            clientId: "coding-runner", leaseInstanceId: "coding-instance").RunAttempt!;
        var completed = first.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, "coding-complete"),
            Outcome = "done",
            ResultSha = "sha-a",
        });
        Assert.True(completed.Accepted);
        var review = first.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-a", run.AttemptId,
            "requirements", "policy", [], "review-create")).ReviewAttempt!;
        var claimedReview = first.ClaimReview(
            review.AttemptId,
            "review-runner",
            "host-a",
            30,
            "review-claim",
            "review-instance").ReviewAttempt!;

        var coding = first.AcquireRun(
            "AGT-2", "PROJ-1", null, "coding-runner", "host-a", 30, "coding-claim-2",
            clientId: "coding-runner", leaseInstanceId: "coding-instance").RunAttempt!;
        now = now.AddMinutes(2);
        var restarted = NewService(() => now);

        var codingAdoption = Assert.Single(restarted.ReAdoptRunnerAttempts(
            "coding-runner",
            "host-a",
            "coding-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Coding,
                coding.AttemptId,
                coding.TaskKey,
                coding.Lease!.LeaseId,
                coding.LastFence,
                coding.AuthorityEpoch,
                "coding-instance")],
            120));
        var reviewAdoption = Assert.Single(restarted.ReAdoptRunnerAttempts(
            "review-runner",
            "host-a",
            "replacement-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Review,
                claimedReview.AttemptId,
                claimedReview.TaskKey,
                claimedReview.Lease!.LeaseId,
                claimedReview.LastFence,
                claimedReview.AuthorityEpoch,
                "review-instance")],
            120));

        Assert.Equal("adopted", codingAdoption.Status);
        Assert.Equal("adopted", reviewAdoption.Status);
        Assert.Equal(coding.LastFence, restarted.GetRun(coding.AttemptId)!.LastFence);
        Assert.Equal(claimedReview.LastFence, restarted.GetReview(claimedReview.AttemptId)!.LastFence);
        Assert.True(restarted.GetRun(coding.AttemptId)!.Lease!.ExpiresAt > now);
        Assert.True(restarted.GetReview(claimedReview.AttemptId)!.Lease!.ExpiresAt > now);

        Assert.Equal(AttemptWriteStatus.Accepted, restarted.SettleReview(
            new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    claimedReview.AttemptId,
                    claimedReview.LastFence,
                    claimedReview.AuthorityEpoch,
                    "report-after-restart"),
                "sha-a",
                ReviewTerminalOutcome.Pass)).Status);
        Assert.Equal(AttemptWriteStatus.Accepted, restarted.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                coding.AttemptId,
                coding.LastFence,
                coding.AuthorityEpoch,
                "coding-report-after-restart"),
            Outcome = "done",
            ResultSha = "sha-b",
        }).Status);
    }

    [Fact]
    public void Registration_cannot_re_adopt_a_stale_fence_or_wrong_lease_instance()
    {
        var now = new DateTime(2026, 8, 11, 20, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(
            review.AttemptId,
            "review-runner",
            "host-a",
            30,
            "review-claim",
            "review-instance").ReviewAttempt!;
        var coding = service.AcquireRun(
            "AGT-2", "PROJ-1", null, "coding-runner", "host-a", 30, "coding-claim",
            clientId: "coding-runner", leaseInstanceId: "coding-instance").RunAttempt!;
        now = now.AddMinutes(2);

        var staleFence = Assert.Single(service.ReAdoptRunnerAttempts(
            "review-runner",
            "host-a",
            "review-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Review,
                claimed.AttemptId,
                claimed.TaskKey,
                claimed.Lease!.LeaseId,
                claimed.LastFence + 1,
                claimed.AuthorityEpoch,
                "review-instance")],
            120));
        var wrongLeaseInstance = Assert.Single(service.ReAdoptRunnerAttempts(
            "review-runner",
            "host-a",
            "replacement-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Review,
                claimed.AttemptId,
                claimed.TaskKey,
                claimed.Lease!.LeaseId,
                claimed.LastFence,
                claimed.AuthorityEpoch,
                "wrong-lease-instance")],
            120));
        var wrongCodingLeaseInstance = Assert.Single(service.ReAdoptRunnerAttempts(
            "coding-runner",
            "host-a",
            "replacement-instance",
            [new AgentStudio.TaskServer.Contracts.RunnerActiveAttempt(
                AgentStudio.TaskServer.Contracts.RunnerAttemptKinds.Coding,
                coding.AttemptId,
                coding.TaskKey,
                coding.Lease!.LeaseId,
                coding.LastFence,
                coding.AuthorityEpoch,
                "wrong-lease-instance")],
            120));

        Assert.Equal("stale-authority", staleFence.Status);
        Assert.Equal("stale-authority", wrongLeaseInstance.Status);
        Assert.Equal("stale-authority", wrongCodingLeaseInstance.Status);
        Assert.True(service.GetReview(claimed.AttemptId)!.Lease!.ExpiresAt <= now);
        Assert.True(service.GetRun(coding.AttemptId)!.Lease!.ExpiresAt <= now);
    }

    [Fact]
    public void Takeover_raises_persisted_fence_and_rejects_stale_or_duplicate_writes_deterministically()
    {
        var now = new DateTime(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var a = service.AcquireRun("AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "claim-a").RunAttempt!;
        now = now.AddSeconds(31);
        var b = service.AcquireRun("AGT-1", "PROJ-1", a.AttemptId, "runner-b", "host-b", 30, "claim-b").RunAttempt!;

        var stale = service.AcceptRunWrite(new AttemptWriteReference(a.AttemptId, a.LastFence, a.AuthorityEpoch, "log-a"));
        var accepted = service.AcceptRunWrite(new AttemptWriteReference(b.AttemptId, b.LastFence, b.AuthorityEpoch, "log-b"));
        var duplicate = service.AcceptRunWrite(new AttemptWriteReference(b.AttemptId, b.LastFence, b.AuthorityEpoch, "log-b"));

        Assert.True(b.LastFence > a.LastFence);
        Assert.Equal(AttemptWriteStatus.Superseded, stale.Status);
        Assert.Equal(AttemptWriteStatus.Accepted, accepted.Status);
        Assert.Equal(AttemptWriteStatus.Duplicate, duplicate.Status);
    }

    [Fact]
    public void Replayed_acquire_after_takeover_cannot_restore_superseded_authority()
    {
        var now = new DateTime(2026, 7, 20, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var first = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "claim-a").RunAttempt!;
        now = now.AddSeconds(31);
        var replacement = service.AcquireRun(
            "AGT-1", "PROJ-1", first.AttemptId, "runner-b", "host-b", 30, "claim-b");

        var replay = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "claim-a");

        Assert.Equal(AttemptWriteStatus.Accepted, replacement.Status);
        Assert.Equal(AttemptWriteStatus.Superseded, replay.Status);
        Assert.Equal(first.AttemptId, replay.AttemptId);
        Assert.Equal(replacement.AttemptId, service.GetTaskProjection("AGT-1").CurrentRunAttempt!.AttemptId);
    }

    [Fact]
    public void Live_run_cannot_be_renewed_by_reacquiring_with_only_the_same_executor_identity()
    {
        var now = new DateTime(2026, 7, 21, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var first = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 30, "claim-a").RunAttempt!;
        var originalExpiry = first.Lease!.ExpiresAt;
        now = now.AddSeconds(10);

        var reacquire = service.AcquireRun(
            "AGT-1", "PROJ-1", null, "runner-a", "host-a", 120, "claim-b");

        Assert.Equal(AttemptWriteStatus.InvalidState, reacquire.Status);
        Assert.Equal(first.AttemptId, reacquire.AttemptId);
        Assert.Equal(originalExpiry, service.GetRun(first.AttemptId)!.Lease!.ExpiresAt);
    }
}
