using AgentStudio.Pipeline;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2827: a project build-profile or review pipeline-step edit must reach a
/// ReviewAttempt still queued (Pending, unclaimed) for that project before an
/// executor can claim its plan frozen at creation. A claimed (Leased) attempt
/// already handed its plan to an executor and must keep it. This is the
/// incident QS-103 hit: a corrected build profile never took effect because
/// the queued attempt's command was already frozen from before the fix.
/// </summary>
public sealed class ReviewAttemptReplanServiceTests : IDisposable
{
    private static readonly DateTime FixedUtc = new(2026, 10, 11, 12, 0, 0, DateTimeKind.Utc);
    private readonly TaskLanePipelineFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public void ReplanQueuedReviewAttempts_rewrites_the_plan_of_a_still_queued_attempt_and_records_the_timeline_event()
    {
        const string id = "replan-queued";
        const string key = "AGT-REPLAN-QUEUED";
        _fixture.SeedTask(TaskStates.AutoReview, id, key: key);
        var authority = _fixture.CreateAttemptAuthority(() => FixedUtc);
        var review = CreateOpenReviewAttempt(authority, key, "queued");
        var lifecycle = _fixture.CreateReviewAttemptLifecycle(authority);

        var freshPlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], BuildProfileFingerprint: "corrected-profile");
        var replanned = lifecycle.ReplanQueuedReviewAttempts(
            TaskLanePipelineFixture.Project,
            task =>
            {
                Assert.Equal(id, task.Id);
                return freshPlan;
            });

        var updated = Assert.Single(replanned);
        Assert.Equal(review.AttemptId, updated.AttemptId);
        Assert.Same(freshPlan, authority.GetReview(review.AttemptId)!.Subject.Plan);

        var task = _fixture.Scanner.FindJob(id, _fixture.WatchPath)!;
        var replanEvent = Assert.Single(
            _fixture.Timeline.ReadAll(task.FolderPath),
            item => item.Kind == TimelineEventKinds.ReviewAttemptReplanned && item.RunId == review.AttemptId);
        Assert.Equal(review.AttemptId, replanEvent.Details!["attemptId"]);
    }

    [Fact]
    public void ReplanQueuedReviewAttempts_leaves_a_claimed_attempts_plan_and_timeline_untouched()
    {
        const string id = "replan-claimed";
        const string key = "AGT-REPLAN-CLAIMED";
        _fixture.SeedTask(TaskStates.AutoReview, id, key: key);
        var authority = _fixture.CreateAttemptAuthority(() => FixedUtc);
        var review = CreateOpenReviewAttempt(authority, key, "claimed");
        var lifecycle = _fixture.CreateReviewAttemptLifecycle(authority);
        var claimed = authority.ClaimReview(review.AttemptId, "reviewer", "review-host", 60, "review-claim").ReviewAttempt!;
        var originalPlan = claimed.Subject.Plan;

        var freshPlan = new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
            [], [], BuildProfileFingerprint: "corrected-profile");
        var replanned = lifecycle.ReplanQueuedReviewAttempts(
            TaskLanePipelineFixture.Project,
            _ => freshPlan);

        Assert.Empty(replanned);
        Assert.Same(originalPlan, authority.GetReview(review.AttemptId)!.Subject.Plan);
        var task = _fixture.Scanner.FindJob(id, _fixture.WatchPath)!;
        Assert.DoesNotContain(
            _fixture.Timeline.ReadAll(task.FolderPath),
            item => item.Kind == TimelineEventKinds.ReviewAttemptReplanned);
    }

    [Fact]
    public void ReplanQueuedReviewAttempts_ignores_queued_attempts_from_a_different_project()
    {
        const string id = "replan-other-project";
        const string key = "AGT-REPLAN-OTHER-PROJECT";
        _fixture.SeedTask(TaskStates.AutoReview, id, key: key);
        var authority = _fixture.CreateAttemptAuthority(() => FixedUtc);
        CreateOpenReviewAttempt(authority, key, "other-project");
        var lifecycle = _fixture.CreateReviewAttemptLifecycle(authority);

        var replanned = lifecycle.ReplanQueuedReviewAttempts(
            "a-different-project",
            _ => throw new InvalidOperationException("must not build a plan for a task outside the project"));

        Assert.Empty(replanned);
    }

    [Fact]
    public async Task Slow_plan_build_does_not_hold_the_review_claim_lock()
    {
        const string id = "replan-concurrent";
        const string key = "AGT-REPLAN-CONCURRENT";
        _fixture.SeedTask(TaskStates.AutoReview, id, key: key);
        var authority = _fixture.CreateAttemptAuthority(() => FixedUtc);
        var review = CreateOpenReviewAttempt(authority, key, "concurrent");
        var lifecycle = _fixture.CreateReviewAttemptLifecycle(authority);
        var original = review.Subject.Plan;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        var replan = Task.Run(() => lifecycle.ReplanQueuedReviewAttempts(
            TaskLanePipelineFixture.Project, (_, _) =>
            {
                entered.TrySetResult();
                release.Wait();
                return new AgentStudio.TaskServer.Contracts.ReviewPlanDto(
                    [], [], BuildProfileFingerprint: "late-profile");
            }));
        try
        {
            await entered.Task;
            var claimed = await Task.Run(() => lifecycle.ClaimReview(
                review.AttemptId, "reviewer", "review-host", 60, "concurrent-claim"));
            Assert.Equal(AttemptWriteStatus.Accepted, claimed.Status);
        }
        finally { release.Set(); }
        Assert.Empty(await replan);
        Assert.Same(original, authority.GetReview(review.AttemptId)!.Subject.Plan);
    }

    /// <summary>
    /// AGT-4655 (research AGT-4644): 685 re-planned events in 48 hours, 75 on
    /// one card and four within three minutes on another. A settings save that
    /// rebuilds the plan the attempt already holds must not count as a re-plan,
    /// and a repeated save of one change re-plans at most once.
    /// </summary>
    [Fact]
    public void Settings_change_that_keeps_the_plan_digest_records_no_replanned_event()
    {
        const string id = "replan-same-digest";
        const string key = "AGT-REPLAN-SAME-DIGEST";
        _fixture.SeedTask(TaskStates.AutoReview, id, key: key);
        var authority = _fixture.CreateAttemptAuthority(() => FixedUtc);
        var review = CreateOpenReviewAttempt(authority, key, "same-digest", ProfilePlan("profile-a"));
        var lifecycle = _fixture.CreateReviewAttemptLifecycle(authority);
        var original = authority.GetReview(review.AttemptId)!.Subject.Plan;

        // A fresh instance with equal content, as a settings save rebuilds it.
        Assert.Empty(lifecycle.ReplanQueuedReviewAttempts(TaskLanePipelineFixture.Project, _ => ProfilePlan("profile-a")));
        Assert.Same(original, authority.GetReview(review.AttemptId)!.Subject.Plan);
        Assert.Equal(0, ReplannedEvents(id));

        // A change that alters the plan re-plans once; saving it again does not.
        Assert.Single(lifecycle.ReplanQueuedReviewAttempts(TaskLanePipelineFixture.Project, _ => ProfilePlan("profile-b")));
        Assert.Empty(lifecycle.ReplanQueuedReviewAttempts(TaskLanePipelineFixture.Project, _ => ProfilePlan("profile-b")));
        Assert.Equal("profile-b", authority.GetReview(review.AttemptId)!.Subject.Plan!.BuildProfileFingerprint);
        Assert.Equal(1, ReplannedEvents(id));
    }

    [Fact]
    public void Validated_unchanged_plan_clears_the_reader_hold_and_preserves_retry_history()
    {
        const string key = "AGT-REPLAN-READER-HOLD";
        _fixture.SeedTask(TaskStates.AutoReview, "replan-reader-hold", key: key);
        var authority = _fixture.CreateAttemptAuthority(() => FixedUtc);
        var review = CreateOpenReviewAttempt(authority, key, "reader-hold", ProfilePlan("profile-a"));
        var recorded = authority.RecordPlanFailure(review.AttemptId, "plan preparation failed");
        Assert.NotNull(recorded);
        review = authority.GetReview(review.AttemptId)!;
        Assert.True(authority.HoldReviewPlan(review,
            new ReviewPlanReaderIncompatibleException(1, "inventory-revision", "required-selector")));
        var held = authority.GetReview(review.AttemptId)!;
        Assert.NotNull(held.PlanReaderHold);

        var result = authority.ReplanPendingReview(held, ProfilePlan("profile-a"), planReaderValidated: true);

        Assert.Equal(AttemptWriteStatus.Duplicate, result.Status);
        Assert.Null(authority.GetReview(review.AttemptId)!.PlanReaderHold);
        Assert.Same(held.Subject.Plan, authority.GetReview(review.AttemptId)!.Subject.Plan);
        Assert.Equal(recorded, authority.PlanFailure(review.AttemptId));
    }

    /// <summary>
    /// AGT-4655: replay of the AGT-4430 timeline. Every poll rebuilt the same
    /// plan before the claim (a skew-pinned or settings-driven rebuild), and
    /// every claim failed at hand-out with the same JSON exception. The rebuild
    /// used to clear the recorded plan failure, so the attempt was offered again
    /// after each backoff. Now the third identical hand-out failure holds it
    /// with a typed cause and no later poll claims it.
    /// </summary>
    [Fact]
    public void Replayed_handout_failures_with_unchanged_rebuilds_stop_after_three_claims()
    {
        const string id = "handout-replay";
        const string key = "AGT-HANDOUT-REPLAY";
        const string error = "The JSON value could not be converted to System.String[]. Path: $[0].requiredClasses";
        _fixture.SeedTask(TaskStates.AutoReview, id, key: key);
        var now = FixedUtc;
        var authority = _fixture.CreateAttemptAuthority(() => now);
        var review = CreateOpenReviewAttempt(authority, key, "handout-replay", ProfilePlan("profile-a"));
        // Past the result-envelope grace, so the attempt is claimable from the first poll.
        now = now.AddMinutes(20);

        var claims = 0;
        for (var poll = 0; poll < 12; poll++)
        {
            Assert.True(authority.ReplanPendingReview(review.AttemptId, ProfilePlan("profile-a")).Accepted);
            var claimed = authority.ClaimNextReview("reviewer", "review-host", "review-instance", 60);
            if (claimed.Status == AttemptWriteStatus.Accepted)
            {
                claims++;
                Assert.True(authority.DeferReviewClaim(review.AttemptId, "reviewer", "review-instance",
                    claimed.ReviewAttempt!.LastFence, planError: error));
            }
            else Assert.Equal(AttemptWriteStatus.NotFound, claimed.Status);
            now = now.AddMinutes(10);
        }

        Assert.Equal(3, claims);
        var held = authority.PlanFailure(review.AttemptId)!;
        Assert.Null(held.RetryAtUtc);
        Assert.Equal(3, held.Count);
        Assert.Equal(AgentStudio.OrchestrationDecisions.ReviewPlanFailure.HandOutStage, held.Stage);
        Assert.Equal(error, held.Reason);
        Assert.Equal(AttemptLifecycleState.Pending, authority.GetReview(review.AttemptId)!.State);
        Assert.Contains("review-handout-failed", ReviewInfrastructureRetryScheduler.HeldPlanFailureSummary(
            review.AttemptId, held));
    }

    private static AgentStudio.TaskServer.Contracts.ReviewPlanDto ProfilePlan(string fingerprint)
        => new([new AgentStudio.TaskServer.Contracts.ReviewCommandDto("build", "build", "dotnet", ["build"])],
            ["build"], BuildProfileFingerprint: fingerprint);

    private int ReplannedEvents(string id)
        => _fixture.Timeline.ReadAll(_fixture.Scanner.FindJob(id, _fixture.WatchPath)!.FolderPath)
            .Count(item => item.Kind == TimelineEventKinds.ReviewAttemptReplanned);

    private static ReviewAttemptDto CreateOpenReviewAttempt(
        AttemptAuthorityService authority,
        string taskKey,
        string suffix,
        AgentStudio.TaskServer.Contracts.ReviewPlanDto? plan = null)
    {
        var run = authority.AcquireRun(
            taskKey, "PROJ-002", null, "runner-a", "host-a", 60, $"run-claim-{suffix}").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, $"run-complete-{suffix}"),
            Outcome = "done",
            ResultSha = $"sha-{suffix}",
        });
        return authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "PROJ-002", $"sha-{suffix}", run.AttemptId, "requirements", "policy", [],
            $"review-create-{suffix}", Plan: plan)).ReviewAttempt!;
    }
}
