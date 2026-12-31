using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ReviewSlotReconcilerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        $"review-slot-reconciler-tests-{Guid.NewGuid():N}");

    [Fact]
    public void Failed_slot_publish_removes_the_temporary_file_and_allows_retry()
    {
        var now = DateTime.UnixEpoch;
        var state = new ReviewStateStore(_root);
        var slot = state.Create(Claim("review-write", now, now.AddHours(1)), Workspace("review-write"));
        var path = Assert.Single(Directory.GetFiles(state.Root, "*.review-slot.json"));
        // Force the final move to fail after the temporary file has been flushed.
        File.Delete(path);
        Directory.CreateDirectory(path);
        var update = slot with { Phase = "running" };
        var error = Record.Exception(() => state.Save(update));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Empty(Directory.GetFiles(state.Root, "*.tmp"));

        Directory.Delete(path);
        state.Save(update);
        Assert.Equal("running", Assert.Single(new ReviewStateStore(_root).LoadAll()).Phase);
    }

    [Fact]
    public async Task Restart_with_mixed_live_and_stale_records_counts_only_the_live_worker()
    {
        var now = DateTime.UtcNow;
        var state = new ReviewStateStore(_root);
        var live = state.Save(state.Create(
            Claim("review-live", now, now.AddHours(1)),
            Workspace("review-live")) with
        {
            ProcessId = 101,
            ProcessStartedAtUtc = now.AddMinutes(-5),
            Phase = "running",
        });
        var stale = state.Save(state.Create(
            Claim("review-stale", now, now.AddHours(1)),
            Workspace("review-stale")) with
        {
            ProcessId = 202,
            ProcessStartedAtUtc = now.AddMinutes(-5),
            Phase = "running",
        });
        var reconciler = new ReviewSlotReconciler(
            state,
            (attemptId, _) => Task.FromResult<ReviewAttemptDto?>(
                attemptId == stale.AttemptId
                    ? stale.Claim.Attempt! with { Status = "cleaned", CleanedAt = now }
                    : null),
            slot => new ReviewProcessObservation(
                slot.AttemptId == live.AttemptId,
                slot.AttemptId == live.AttemptId
                    ? "live fixture process"
                    : "fixture process exited"));

        var result = await reconciler.ReconcileAsync(
            new HashSet<string>(StringComparer.Ordinal),
            now,
            CancellationToken.None);

        var continuation = Assert.Single(result.Continuations);
        Assert.Equal(live.AttemptId, continuation.Slot.AttemptId);
        Assert.Equal(ReviewSlotContinuationKind.Reattach, continuation.Kind);
        Assert.Equal(1, result.Purged);
        Assert.Equal(0, result.Deferred);
        Assert.Equal(live.AttemptId, Assert.Single(state.LoadAll()).AttemptId);
        Assert.Equal(
            "review-slot-reconciliation scope=startup scanned=2 recovered=1 purged=1 deferred=0",
            result.JournalLine("startup"));
    }

    [Theory]
    [InlineData(false, "report-accepted")]
    [InlineData(true, "running")]
    public async Task Process_unknown_physical_review_retains_its_cleanup_or_result(bool hasResult, string expectedPhase)
    {
        var now = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);
        var state = new ReviewStateStore(_root);
        var claim = Claim("review-reserved", now.AddDays(-2), now.AddHours(-1)) with
        {
            PhysicalGrant = new("physical", 7, 4, new(2L << 30, 512)),
        };
        var slot = state.Save(state.Create(claim, Workspace("review-reserved")) with
        {
            Phase = "running",
            CreatedAtUtc = now.AddDays(-2),
        });
        var reconciler = new ReviewSlotReconciler(state,
            (_, _) => Task.FromResult<ReviewAttemptDto?>(slot.Claim.Attempt! with { Status = "process-unknown" }),
            _ => new ReviewProcessObservation(false, "worker identity unavailable"), _ => hasResult);
        var result = await reconciler.ReconcileAsync(new HashSet<string>(), utcNow: now, shutdown: default);

        var continuation = Assert.Single(result.Continuations);
        Assert.Equal(ReviewSlotContinuationKind.Reattach, continuation.Kind);
        Assert.Equal(expectedPhase, continuation.Slot.Phase);
        Assert.Equal(claim.PhysicalGrant, Assert.Single(state.LoadAll()).Claim.PhysicalGrant);
    }

    [Fact]
    public async Task Crash_then_restart_purges_a_dead_worker_without_server_authority()
    {
        var now = DateTime.UtcNow;
        var state = new ReviewStateStore(_root);
        state.Save(state.Create(
            Claim("review-crashed", now, now.AddHours(1)),
            Workspace("review-crashed")) with
        {
            ProcessId = 303,
            ProcessStartedAtUtc = now.AddMinutes(-1),
            Phase = "running",
        });
        var reconciler = new ReviewSlotReconciler(
            state,
            (_, _) => Task.FromResult<ReviewAttemptDto?>(null),
            _ => new ReviewProcessObservation(false, "worker crashed"));

        var result = await reconciler.ReconcileAsync(
            new HashSet<string>(StringComparer.Ordinal),
            now,
            CancellationToken.None);

        Assert.Empty(result.Continuations);
        Assert.Equal(1, result.Purged);
        Assert.Equal(0, result.AgedPurged);
        Assert.Empty(state.LoadAll());
    }

    [Fact]
    public async Task Unexpired_matching_server_lease_relaunches_without_a_live_worker()
    {
        // AGT-3647: a daemon or container restart ended the worker, not the
        // review. The attempt continues on this host instead of ExecutorRestarted.
        var now = DateTime.UtcNow;
        var state = new ReviewStateStore(_root);
        var slot = state.Save(state.Create(
            Claim("review-leased", now, now.AddHours(1)),
            Workspace("review-leased")) with
        {
            Phase = "running",
        });
        var reconciler = new ReviewSlotReconciler(
            state,
            (_, _) => Task.FromResult<ReviewAttemptDto?>(slot.Claim.Attempt),
            _ => new ReviewProcessObservation(false, "worker exited without a result"));

        var result = await reconciler.ReconcileAsync(
            new HashSet<string>(StringComparer.Ordinal),
            now,
            CancellationToken.None);

        var continuation = Assert.Single(result.Continuations);
        Assert.Equal(ReviewSlotContinuationKind.Relaunch, continuation.Kind);
        Assert.Equal(0, result.Purged);
        Assert.Single(state.LoadAll());

        // A worker that already died after its relaunches is settled as lost.
        state.Save(slot with { WorkerRelaunches = DurableReviewProcess.MaximumWorkerRelaunches });
        var spent = await reconciler.ReconcileAsync(
            new HashSet<string>(StringComparer.Ordinal),
            now,
            CancellationToken.None);

        Assert.Equal(ReviewSlotContinuationKind.SettleNonAdoptable, Assert.Single(spent.Continuations).Kind);
        Assert.Single(state.LoadAll());
    }

    [Fact]
    public async Task Dormant_record_older_than_the_safety_limit_is_purged_without_server_lookup()
    {
        var now = DateTime.UtcNow;
        var createdAt = now - ReviewSlotReconciler.MaximumDormantAge - TimeSpan.FromMinutes(1);
        var state = new ReviewStateStore(_root);
        state.Save(state.Create(
            Claim("review-aged", createdAt, now.AddHours(1)),
            Workspace("review-aged")) with
        {
            Phase = "report-pending",
            CreatedAtUtc = createdAt,
        });
        var lookups = 0;
        var reconciler = new ReviewSlotReconciler(
            state,
            (_, _) =>
            {
                lookups++;
                return Task.FromResult<ReviewAttemptDto?>(null);
            },
            _ => new ReviewProcessObservation(false, "no live worker"));

        var result = await reconciler.ReconcileAsync(
            new HashSet<string>(StringComparer.Ordinal),
            now,
            CancellationToken.None);

        Assert.Equal(1, result.Purged);
        Assert.Equal(1, result.AgedPurged);
        Assert.Equal(0, lookups);
        Assert.Empty(state.LoadAll());
        Assert.Equal(
            "review-slot-aging scope=periodic purged=1 thresholdHours=24",
            result.AgingJournalLine("periodic", ReviewSlotReconciler.MaximumDormantAge));
    }

    [Theory]
    [InlineData(true, false, false, null, ReviewSlotRecoveryAction.Reattach)]
    [InlineData(false, true, false, true, ReviewSlotRecoveryAction.Reattach)]
    [InlineData(false, false, false, true, ReviewSlotRecoveryAction.SettleNonAdoptable)]
    [InlineData(false, true, false, false, ReviewSlotRecoveryAction.PurgeInvalidAuthority)]
    [InlineData(false, true, true, true, ReviewSlotRecoveryAction.PurgeAged)]
    [InlineData(false, true, false, null, ReviewSlotRecoveryAction.Defer)]
    internal void Recovery_policy_keeps_only_proven_process_or_lease_authority(
        bool processLive,
        bool hasDurableResult,
        bool aged,
        bool? leaseValid,
        ReviewSlotRecoveryAction expected)
    {
        Assert.Equal(
            expected,
            ReviewSlotRecoveryPolicy.Decide(
                processLive,
                hasDurableResult,
                aged,
                leaseValid));
    }

    [Theory]
    [InlineData(false, false, true, true, ReviewSlotRecoveryAction.Relaunch)]
    [InlineData(false, false, true, false, ReviewSlotRecoveryAction.SettleNonAdoptable)]
    [InlineData(false, true, true, true, ReviewSlotRecoveryAction.Reattach)]
    [InlineData(false, false, false, true, ReviewSlotRecoveryAction.PurgeInvalidAuthority)]
    [InlineData(true, false, true, true, ReviewSlotRecoveryAction.Reattach)]
    internal void Dead_worker_under_a_valid_lease_relaunches_while_its_budget_lasts(
        bool processLive,
        bool hasDurableResult,
        bool leaseValid,
        bool relaunchable,
        ReviewSlotRecoveryAction expected)
    {
        Assert.Equal(
            expected,
            ReviewSlotRecoveryPolicy.Decide(processLive, hasDurableResult, false, leaseValid, relaunchable));
    }

    [Theory]
    [InlineData("leased", 7, "review-runner", "review-host", 60, true)]
    [InlineData("cleaned", 7, "review-runner", "review-host", 60, false)]
    [InlineData("leased", 8, "review-runner", "review-host", 60, false)]
    [InlineData("leased", 7, "other-runner", "review-host", 60, false)]
    [InlineData("leased", 7, "review-runner", "other-host", 60, false)]
    [InlineData("leased", 7, "review-runner", "review-host", -1, false)]
    internal void Lease_match_requires_exact_unexpired_server_authority(
        string status,
        long fence,
        string executorId,
        string hostId,
        int expiresInMinutes,
        bool expected)
    {
        var now = DateTime.UtcNow;
        var claim = Claim("review-authority", now, now.AddMinutes(expiresInMinutes));
        var state = new ReviewStateStore(_root);
        var slot = state.Create(claim, Workspace("review-authority"));
        var serverAttempt = claim.Attempt! with
        {
            Status = status,
            Fence = fence,
            ExecutorId = executorId,
            HostId = hostId,
        };

        Assert.Equal(
            expected,
            ReviewSlotRecoveryPolicy.LeaseMatches(
                slot,
                serverAttempt,
                now,
                out _));
    }

    public void Dispose()
    {
        ResilientDirectory.TryDelete(_root);
    }

    private string Workspace(string attemptId)
        => Path.Combine(_root, "work", attemptId, "repository");

    private static ReviewClaimResponse Claim(
        string attemptId,
        DateTime createdAt,
        DateTime expiresAt)
    {
        var subjectId = $"subject-{attemptId}";
        var attempt = new ReviewAttemptDto(
            attemptId,
            subjectId,
            "AGT-2650",
            1,
            "leased",
            "review-runner",
            "review-host",
            7,
            createdAt,
            null,
            null,
            null,
            null);
        var subject = new ReviewSubjectDto(
            subjectId,
            "AGT-2650",
            "run-1",
            "example/repository",
            null,
            new string('a', 40),
            null,
            "bundle",
            new string('b', 64),
            "coding-host",
            "policy-v1",
            new ReviewPlanDto([], []),
            createdAt);
        var lease = new ReviewLeaseDto(
            $"lease-{attemptId}",
            attemptId,
            subjectId,
            "review-runner",
            "instance-1",
            "review-host",
            7,
            createdAt,
            expiresAt,
            "active",
            $"resource-{attemptId}",
            25000,
            11);
        return new ReviewClaimResponse("claimed", attempt, subject, lease);
    }
}
