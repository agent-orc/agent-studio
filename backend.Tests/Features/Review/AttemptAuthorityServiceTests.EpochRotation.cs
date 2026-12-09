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
    public void Authority_epoch_rotation_drains_active_attempts_and_uses_the_new_epoch_for_new_claims()
    {
        var service = NewService();
        var activeRun = service.AcquireRun(
            "AGT-RUN", "PROJ-1", null, "runner-a", "host-a", 60, "run-a").RunAttempt!;
        var reviewSource = service.AcquireRun(
            "AGT-REVIEW", "PROJ-1", null, "runner-b", "host-b", 60, "review-source").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                reviewSource.AttemptId,
                reviewSource.LastFence,
                reviewSource.AuthorityEpoch,
                "review-source-complete"),
            Outcome = "done",
            ResultSha = "sha-review",
        });
        var activeReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-REVIEW",
            "PROJ-1",
            "sha-review",
            reviewSource.AttemptId,
            "requirements",
            "policy",
            [],
            "review-create")).ReviewAttempt!;
        activeReview = service.ClaimReview(
            activeReview.AttemptId,
            "reviewer-a",
            "review-host-a",
            60,
            "review-claim").ReviewAttempt!;

        var pendingSource = service.AcquireRun(
            "AGT-PENDING-REVIEW", "PROJ-1", null, "runner-c", "host-c", 60, "pending-source").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                pendingSource.AttemptId,
                pendingSource.LastFence,
                pendingSource.AuthorityEpoch,
                "pending-source-complete"),
            Outcome = "done",
            ResultSha = "sha-pending",
        });
        var pendingReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-PENDING-REVIEW",
            "PROJ-1",
            "sha-pending",
            pendingSource.AttemptId,
            "requirements",
            "policy",
            [],
            "pending-review-create")).ReviewAttempt!;

        var epoch = service.RotateAuthorityEpoch("planned credential rotation");

        Assert.Equal(activeRun.AuthorityEpoch + 1, epoch);
        Assert.Equal(activeRun.AuthorityEpoch, service.GetRun(activeRun.AttemptId)!.AuthorityEpoch);
        Assert.Equal(activeReview.AuthorityEpoch, service.GetReview(activeReview.AttemptId)!.AuthorityEpoch);
        Assert.Equal(AttemptLifecycleState.Leased, service.GetRun(activeRun.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Leased, service.GetReview(activeReview.AttemptId)!.State);
        var leases = new RunLeaseService(
            NullLogger<RunLeaseService>.Instance,
            service);
        Assert.Equal("Held", leases.Peek(activeRun.TaskKey).Outcome);
        Assert.True(leases.IsCurrent(
            activeRun.TaskKey,
            activeRun.Lease!.LeaseId,
            activeRun.LastFence,
            activeRun.Lease.ExecutorId));
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            service.RenewRun(
                new AttemptWriteReference(
                    activeRun.AttemptId,
                    activeRun.LastFence,
                    activeRun.AuthorityEpoch,
                    "run-renew-after-rotation"),
                "runner-a",
                60).Status);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            service.RenewReview(
                new AttemptWriteReference(
                    activeReview.AttemptId,
                    activeReview.LastFence,
                    activeReview.AuthorityEpoch,
                    "review-renew-after-rotation"),
                "reviewer-a",
                60).Status);

        var blockedRunClaim = service.AcquireRun(
            "AGT-RUN", "PROJ-1", activeRun.AttemptId, "runner-d", "host-d", 60, "run-after-rotation");
        var blockedReviewClaim = service.ClaimReview(
            activeReview.AttemptId,
            "reviewer-b",
            "review-host-b",
            60,
            "review-claim-after-rotation");
        Assert.Equal(AttemptWriteStatus.InvalidState, blockedRunClaim.Status);
        Assert.Equal(AttemptWriteStatus.InvalidState, blockedReviewClaim.Status);

        var freshRun = service.AcquireRun(
            "AGT-FRESH", "PROJ-1", null, "runner-d", "host-d", 60, "fresh-run").RunAttempt!;
        var freshReviewClaim = service.ClaimReview(
            pendingReview.AttemptId,
            "reviewer-b",
            "review-host-b",
            60,
            "pending-review-claim").ReviewAttempt!;
        Assert.Equal(epoch, freshRun.AuthorityEpoch);
        Assert.Equal(epoch, freshReviewClaim.AuthorityEpoch);

        var completedRun = service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                activeRun.AttemptId,
                activeRun.LastFence,
                activeRun.AuthorityEpoch,
                "run-complete-after-rotation"),
            Outcome = "done",
            ResultSha = "sha-run",
        });
        var completedReview = service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                activeReview.AttemptId,
                activeReview.LastFence,
                activeReview.AuthorityEpoch,
                "review-complete-after-rotation"),
            "sha-review",
            ReviewTerminalOutcome.Pass));

        Assert.Equal(AttemptWriteStatus.Accepted, completedRun.Status);
        Assert.Equal(AttemptWriteStatus.Accepted, completedReview.Status);
        Assert.Equal(AttemptLifecycleState.Completed, completedRun.RunAttempt!.State);
        Assert.Equal(AttemptLifecycleState.Completed, completedReview.ReviewAttempt!.State);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            service.ReleaseRun(
                new AttemptWriteReference(
                    activeRun.AttemptId,
                    activeRun.LastFence,
                    activeRun.AuthorityEpoch,
                    "run-release-after-rotation"),
                "runner-a").Status);
        Assert.Equal(
            AttemptWriteStatus.AuthorityEpochMismatch,
            service.AcceptRunWrite(new AttemptWriteReference(
                freshRun.AttemptId,
                freshRun.LastFence,
                activeRun.AuthorityEpoch,
                "forged-old-epoch")).Status);
    }

    [Fact]
    public void Restart_preserves_draining_run_and_review_epochs_until_the_active_attempts_settle()
    {
        var now = new DateTime(2026, 7, 31, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var draining = service.AcquireRun(
            "AGT-DRAINING", "PROJ-1", null, "runner-a", "host-a", 60, "run-a").RunAttempt!;
        var reviewSource = service.AcquireRun(
            "AGT-DRAINING-REVIEW", "PROJ-1", null, "runner-b", "host-b", 60, "review-source").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                reviewSource.AttemptId,
                reviewSource.LastFence,
                reviewSource.AuthorityEpoch,
                "review-source-complete"),
            Outcome = "done",
            ResultSha = "sha-review",
        });
        var drainingReview = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-DRAINING-REVIEW",
            "PROJ-1",
            "sha-review",
            reviewSource.AttemptId,
            "requirements",
            "policy",
            [],
            "review-create")).ReviewAttempt!;
        drainingReview = service.ClaimReview(
            drainingReview.AttemptId,
            "reviewer-a",
            "review-host-a",
            60,
            "review-claim").ReviewAttempt!;
        var currentEpoch = service.RotateAuthorityEpoch("planned restart");

        var restarted = NewService(() => now);

        Assert.Equal(currentEpoch, restarted.AuthorityEpoch);
        Assert.Equal(AttemptLifecycleState.Leased, restarted.GetRun(draining.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Leased, restarted.GetReview(drainingReview.AttemptId)!.State);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            restarted.RenewRun(
                new AttemptWriteReference(
                    draining.AttemptId,
                    draining.LastFence,
                    draining.AuthorityEpoch,
                    "renew-after-restart"),
                "runner-a",
                60).Status);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            restarted.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    draining.AttemptId,
                    draining.LastFence,
                    draining.AuthorityEpoch,
                    "settle-after-restart"),
                Outcome = "done",
                ResultSha = "sha-drained",
            }).Status);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            restarted.RenewReview(
                new AttemptWriteReference(
                    drainingReview.AttemptId,
                    drainingReview.LastFence,
                    drainingReview.AuthorityEpoch,
                    "review-renew-after-restart"),
                "reviewer-a",
                60).Status);
        Assert.Equal(
            AttemptWriteStatus.Accepted,
            restarted.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    drainingReview.AttemptId,
                    drainingReview.LastFence,
                    drainingReview.AuthorityEpoch,
                    "review-settle-after-restart"),
                "sha-review",
                ReviewTerminalOutcome.Pass)).Status);

        var fresh = restarted.AcquireRun(
            "AGT-FRESH", "PROJ-1", null, "runner-b", "host-b", 60, "run-b").RunAttempt!;
        Assert.Equal(currentEpoch, fresh.AuthorityEpoch);
    }

    [Fact]
    public void Expired_draining_lease_is_superseded_by_a_current_epoch_claim()
    {
        var now = new DateTime(2026, 7, 31, 10, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var draining = service.AcquireRun(
            "AGT-DRAINING", "PROJ-1", null, "runner-a", "host-a", 30, "run-a").RunAttempt!;
        var currentEpoch = service.RotateAuthorityEpoch("planned rotation");
        now = now.AddSeconds(31);

        var replacement = service.AcquireRun(
            "AGT-DRAINING",
            "PROJ-1",
            draining.AttemptId,
            "runner-b",
            "host-b",
            30,
            "run-b").RunAttempt!;

        var superseded = service.GetRun(draining.AttemptId)!;
        Assert.Equal(currentEpoch, replacement.AuthorityEpoch);
        Assert.True(replacement.LastFence > draining.LastFence);
        Assert.Equal(AttemptLifecycleState.Superseded, superseded.State);
        Assert.Equal(
            "draining authority epoch lease expired and a new executor took authority",
            superseded.TerminalReason);
    }
}
