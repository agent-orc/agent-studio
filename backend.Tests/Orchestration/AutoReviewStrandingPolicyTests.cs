using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Watcher;
using Xunit;

namespace AgentStudio.Tests;

public sealed class AutoReviewStrandingPolicyTests
{
    private static AutoReviewStrandingFacts Stranded() => new(
        TimeSpan.FromMinutes(31), TimeSpan.FromMinutes(30), false, false,
        false, false, false, false, true, false, false);

    [Fact]
    public void Host_capacity_hold_keeps_pending_review_out_of_stranding_escalation()
        => Assert.Equal(AutoReviewStrandingAction.Leave,
            AutoReviewStrandingPolicy.Decide(Stranded() with { HostCapacityHeld = true }));

    /// <summary>AGT-4693: a delivery waiting in the integration lane owns its card.</summary>
    [Fact]
    public void Queued_delivery_integration_owns_a_settled_review_card()
    {
        var settled = Stranded() with { HasReview = true, PassedReview = true };
        Assert.Equal(AutoReviewStrandingAction.Leave,
            AutoReviewStrandingPolicy.Decide(settled with { QueuedIntegration = true }));
        Assert.Equal(AutoReviewStrandingAction.ReenterBatch, AutoReviewStrandingPolicy.Decide(settled));
        Assert.Equal(AutoReviewStrandingAction.IntegratePerTask, AutoReviewStrandingPolicy.RouteBatch(
            AutoReviewStrandingPolicy.Decide(settled), settled, new AutoReviewBatchRouteFacts(false)));
    }

    [Fact]
    public void Gate_host_wait_escalates_after_threshold_even_for_a_passed_review()
    {
        var waiting = Stranded() with { GateHostWait = true, HasReview = true };
        Assert.Equal(AutoReviewStrandingAction.Escalate, AutoReviewStrandingPolicy.Decide(waiting));
        Assert.Equal(AutoReviewStrandingAction.Leave, AutoReviewStrandingPolicy.Decide(
            waiting with { WithoutOwner = TimeSpan.FromMinutes(29) }));
        var passed = waiting with { PassedReview = true };
        Assert.Equal(AutoReviewStrandingAction.Escalate, AutoReviewStrandingPolicy.RouteBatch(
            AutoReviewStrandingPolicy.Decide(passed), passed, new AutoReviewBatchRouteFacts(false)));
    }

    [Fact]
    public void Report_waits_for_model_host_then_restarts_review_when_capability_returns()
    {
        var waiting = Stranded() with
        {
            ReportOnly = true,
            StartedStepBefore = true,
            HostCapabilityWait = true,
        };
        Assert.Equal(AutoReviewStrandingAction.Leave,
            AutoReviewStrandingPolicy.Decide(waiting));
        Assert.Equal(AutoReviewStrandingAction.StartStep,
            AutoReviewStrandingPolicy.Decide(waiting with { HostCapabilityAvailable = true }));
    }

    [Fact]
    public void Older_run_review_cannot_reenter_batch_for_a_new_delivery()
    {
        const string oldSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string newSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var now = new DateTime(2026, 11, 5, 12, 0, 0, DateTimeKind.Utc);
        var run = new RunAttemptDto("run-new", "AGT-1", "project", null,
            AttemptLifecycleState.Completed, null, 1, 1, now, now,
            newSha, "done", null, [],
            new AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope(
                "project", "run-new", oldSha, newSha, "refs/results/new", null, "digest"));
        var subject = new ReviewSubjectDto("subject", "project", oldSha, "run-old",
            "requirements", "policy", [], now);
        var review = new ReviewAttemptDto("review-old", "AGT-1", "project", "run-old",
            null, subject, AttemptLifecycleState.Completed, null, 1, 1, now,
            now, ReviewTerminalOutcome.Pass, null, oldSha, null, []);

        var currentReview = AutoReviewStrandingWatchdog.ReviewForCurrentDelivery(review, run);

        Assert.Null(currentReview);
        Assert.Equal(AutoReviewStrandingAction.StartStep,
            AutoReviewStrandingPolicy.Decide(Stranded() with
            {
                HasReview = currentReview is not null,
                PassedReview = currentReview?.Outcome == ReviewTerminalOutcome.Pass,
            }));
        Assert.NotNull(AutoReviewStrandingWatchdog.ReviewForCurrentDelivery(
            review with { SourceRunAttemptId = run.AttemptId,
                Subject = subject with { SourceRunAttemptId = run.AttemptId, ExpectedResultSha = newSha },
                TestedResultSha = newSha }, run));
        Assert.Null(AutoReviewStrandingWatchdog.ReviewForCurrentDelivery(
            review with { SourceRunAttemptId = run.AttemptId,
                Subject = subject with { SourceRunAttemptId = run.AttemptId } }, run));
        Assert.Null(AutoReviewStrandingWatchdog.ReviewForCurrentDelivery(
            review with { SourceRunAttemptId = run.AttemptId,
                Subject = subject with { SourceRunAttemptId = run.AttemptId, ExpectedResultSha = newSha } }, run));
    }

    [Fact]
    public void Missing_review_step_is_started_after_threshold()
        => Assert.Equal(AutoReviewStrandingAction.StartStep,
            AutoReviewStrandingPolicy.Decide(Stranded()));

    [Fact]
    public void Current_delivery_infrastructure_failure_restarts_until_retry_limit()
    {
        var failed = Stranded() with { HasReview = true, InfrastructureFailure = true,
            InfrastructureRetryAvailable = true, StartedStepBefore = true };
        Assert.Equal(AutoReviewStrandingAction.Leave,
            AutoReviewStrandingPolicy.Decide(failed with { InfrastructureRetryScheduled = true }));
        Assert.Equal(AutoReviewStrandingAction.StartStep, AutoReviewStrandingPolicy.Decide(failed));
        Assert.Equal(AutoReviewStrandingAction.Escalate,
            AutoReviewStrandingPolicy.Decide(failed with { InfrastructureRetryAvailable = false }));
    }

    [Fact]
    public void Terminal_review_starts_a_new_ownerless_interval()
    {
        var now = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);
        var subject = new ReviewSubjectDto("subject", "repo", new string('a', 40), "run",
            "requirements", "policy", [], now.AddHours(-2));
        var review = new ReviewAttemptDto("review", "AGT-1", "repo", "run", null,
            subject, AttemptLifecycleState.Completed, null, 1, 1,
            now.AddHours(-2), now.AddSeconds(-30), ReviewTerminalOutcome.Pass,
            null, subject.ExpectedResultSha, "Review passed.", []);
        var elapsed = AutoReviewStrandingWatchdog.TimeWithoutOwner(now, now.AddHours(-2),
            null, review, null, null);
        Assert.Equal(TimeSpan.FromSeconds(30), elapsed);
        Assert.Equal(AutoReviewStrandingAction.Leave,
            AutoReviewStrandingPolicy.Decide(Stranded() with { WithoutOwner = elapsed }));
    }

    [Fact]
    public void Undo_does_not_reset_ownerless_age_when_the_delivery_has_not_changed()
    {
        var now = new DateTime(2026, 11, 15, 22, 45, 0, DateTimeKind.Utc);
        var ownerLostAt = now.AddMinutes(-18);
        var undoLaneEntry = now.AddSeconds(-30);
        Assert.Equal(TimeSpan.FromMinutes(18), AutoReviewStrandingWatchdog.TimeWithoutOwner(
            now, undoLaneEntry, null, null, null, null, ownerLostAt));
    }

    [Fact]
    public void Review_after_undo_restarts_ownerless_age_at_its_terminal_time()
    {
        var now = new DateTime(2026, 11, 15, 22, 45, 0, DateTimeKind.Utc);
        var ownerLostAt = now.AddMinutes(-18);
        var subject = new ReviewSubjectDto("subject", "repo", new string('a', 40), "run",
            "requirements", "policy", [], now.AddMinutes(-4));
        var review = new ReviewAttemptDto("review", "AGT-1", "repo", "run", null,
            subject, AttemptLifecycleState.Completed, null, 1, 1,
            now.AddMinutes(-4), now.AddMinutes(-3), ReviewTerminalOutcome.Pass,
            null, subject.ExpectedResultSha, "Review passed.", []);

        Assert.Equal(TimeSpan.FromMinutes(3), AutoReviewStrandingWatchdog.TimeWithoutOwner(
            now, now.AddMinutes(-5), null, review, null, null, ownerLostAt));
    }

    [Fact]
    public void Report_only_summary_failure_restarts_post_processing()
        => Assert.Equal(AutoReviewStrandingAction.StartStep,
            AutoReviewStrandingPolicy.Decide(Stranded() with { ReportOnly = true, HasCompletedRun = false }));

    [Fact]
    public void Passed_review_without_batch_entry_reenters_gate()
        => Assert.Equal(AutoReviewStrandingAction.ReenterBatch,
            AutoReviewStrandingPolicy.Decide(Stranded() with { HasReview = true, PassedReview = true }));

    /// <summary>
    /// AGT-3740: AGT-3243 passed a review that ran its own build and tests.
    /// Re-entering the batch hit BuildTestNotDeferred and escalated the card on
    /// every lane visit. Such a card takes the per-task route instead.
    /// </summary>
    [Fact]
    public void Passed_review_that_ran_its_own_build_tests_takes_the_per_task_route()
        => Assert.Equal(AutoReviewStrandingAction.IntegratePerTask,
            Route(Stranded() with { HasReview = true, PassedReview = true }, OwnBuildTests));

    [Fact]
    public void Passed_review_that_deferred_build_tests_keeps_the_batch_route()
        => Assert.Equal(AutoReviewStrandingAction.ReenterBatch,
            Route(Stranded() with { HasReview = true, PassedReview = true },
                new AutoReviewBatchRouteFacts(BuildTestDeferredToBatch: true)));

    [Fact]
    public void Per_task_route_is_not_reset_by_an_earlier_batch_reentry_of_the_same_visit()
        => Assert.Equal(AutoReviewStrandingAction.IntegratePerTask,
            Route(Stranded() with
            {
                HasReview = true, PassedReview = true,
                SinceLastIntervention = TimeSpan.FromMinutes(31), ReenteredBatchBefore = true,
            }, OwnBuildTests));

    [Fact]
    public void Per_task_route_that_did_not_hold_waits_a_threshold_then_escalates()
    {
        var facts = Stranded() with
        {
            HasReview = true, PassedReview = true, SinceLastIntervention = TimeSpan.FromMinutes(29),
        };
        var route = OwnBuildTests with { IntegratedPerTaskBefore = true };

        Assert.Equal(AutoReviewStrandingAction.Leave, Route(facts, route));
        Assert.Equal(AutoReviewStrandingAction.Escalate,
            Route(facts with { SinceLastIntervention = TimeSpan.FromMinutes(31) }, route));
    }

    [Fact]
    public void Batch_route_does_not_touch_a_card_without_a_passed_review()
    {
        Assert.Equal(AutoReviewStrandingAction.StartStep, Route(Stranded(), OwnBuildTests));
        Assert.Equal(AutoReviewStrandingAction.Escalate,
            Route(Stranded() with { HasReview = true }, OwnBuildTests));
        Assert.Equal(AutoReviewStrandingAction.StartStep,
            Route(Stranded() with { HasReview = true, PassedReview = true, ReportOnly = true }, OwnBuildTests));
    }

    [Theory]
    [InlineData("running-step")]
    [InlineData("running-review")]
    [InlineData("pending-batch")]
    [InlineData("queued-step")]
    public void Card_with_a_defined_next_step_is_left_alone_whatever_its_review_plan(string owner)
    {
        var passed = Stranded() with { HasReview = true, PassedReview = true };
        var facts = owner switch
        {
            "running-step" => passed with { RunningStep = true },
            "running-review" => passed with { ActiveReview = true },
            "pending-batch" => passed with { BatchMember = true },
            _ => passed with { QueuedStep = true },
        };

        Assert.Equal(AutoReviewStrandingAction.Leave, Route(facts, OwnBuildTests));
    }

    private static readonly AutoReviewBatchRouteFacts OwnBuildTests = new(BuildTestDeferredToBatch: false);

    private static AutoReviewStrandingAction Route(AutoReviewStrandingFacts facts, AutoReviewBatchRouteFacts route)
        => AutoReviewStrandingPolicy.RouteBatch(AutoReviewStrandingPolicy.Decide(facts), facts, route);

    [Theory]
    [InlineData(AutoReviewResumePolicy.Reasons.NoSettlementRecord, true)]
    [InlineData("review-settlement-repair-required", true)]
    [InlineData("delivery-resume-failed", false)]
    [InlineData("delivery-resume-exhausted", false)]
    [InlineData("engine-owned", false)]
    public void Only_a_review_without_a_usable_recorded_verdict_is_replanned(string resumeReason, bool replan)
        => Assert.Equal(replan, AutoReviewStrandingWatchdog.NeedsReplannedReview(resumeReason));

    [Fact]
    public void Only_review_of_current_run_and_result_can_resume_delivery()
    {
        const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var run = new RunAttemptDto("run-current", "AGT-1", "repo", null,
            AttemptLifecycleState.Completed, null, 1, 1, DateTime.UnixEpoch,
            DateTime.UnixEpoch, sha, "done", null, []);
        var subject = new ReviewSubjectDto("subject", "repo", sha, run.AttemptId,
            "requirements", "policy", [], DateTime.UnixEpoch);
        var review = new ReviewAttemptDto("review", "AGT-1", "repo", run.AttemptId,
            null, subject, AttemptLifecycleState.Completed, null, 1, 1,
            DateTime.UnixEpoch, DateTime.UnixEpoch, ReviewTerminalOutcome.Pass,
            null, sha, null, []);

        Assert.True(AutoReviewStrandingWatchdog.ReviewMatchesCurrentRun(review, run));
        Assert.False(AutoReviewStrandingWatchdog.ReviewMatchesCurrentRun(
            review with { SourceRunAttemptId = "run-older" }, run));
        Assert.False(AutoReviewStrandingWatchdog.ReviewMatchesCurrentRun(
            review with { Subject = subject with { SourceRunAttemptId = "run-older" } }, run));
        Assert.False(AutoReviewStrandingWatchdog.ReviewMatchesCurrentRun(
            review with { Subject = subject with { ExpectedResultSha = new string('b', 40) } }, run));
        Assert.False(AutoReviewStrandingWatchdog.ReviewMatchesCurrentRun(
            review with { TestedResultSha = new string('b', 40) }, run));
    }

    [Fact]
    public void Unrecoverable_card_escalates()
        => Assert.Equal(AutoReviewStrandingAction.Escalate,
            AutoReviewStrandingPolicy.Decide(Stranded() with { HasCompletedRun = false }));

    [Fact]
    public void Terminal_failed_review_without_owner_escalates()
        => Assert.Equal(AutoReviewStrandingAction.Escalate,
            AutoReviewStrandingPolicy.Decide(Stranded() with { HasReview = true }));

    [Theory]
    [InlineData(-59)]
    [InlineData(0)]
    [InlineData(30 * 60)]
    public void Scheduled_infrastructure_retry_owns_the_terminal_review_until_a_threshold_past_due(int overdueSeconds)
        => Assert.Equal(AutoReviewStrandingAction.Leave,
            AutoReviewStrandingPolicy.Decide(Stranded() with
            {
                HasReview = true, ScheduledRetryOverdue = TimeSpan.FromSeconds(overdueSeconds),
            }));

    [Fact]
    public void Scheduled_retry_that_never_fired_leaves_the_card_ownerless()
        => Assert.Equal(AutoReviewStrandingAction.Escalate,
            AutoReviewStrandingPolicy.Decide(Stranded() with
            {
                HasReview = true, ScheduledRetryOverdue = TimeSpan.FromMinutes(31),
            }));

    // AGT-3848 (S6-F2): the scheduler ticks every 15 seconds, so a retry that
    // stays overdue past the overdue limit has no owner, long before the threshold.
    [Theory]
    [InlineData(5 * 60, AutoReviewStrandingAction.Leave)]
    [InlineData(5 * 60 + 1, AutoReviewStrandingAction.Escalate)]
    public void Overdue_retry_owns_the_card_only_for_the_overdue_limit(int overdueSeconds,
        AutoReviewStrandingAction expected)
        => Assert.Equal(expected,
            AutoReviewStrandingPolicy.Decide(Stranded() with
            {
                WithoutOwner = TimeSpan.FromMinutes(6), HasReview = true,
                ScheduledRetryOverdue = TimeSpan.FromSeconds(overdueSeconds),
                ScheduledRetryOverdueLimit = TimeSpan.FromMinutes(5),
            }));

    [Fact]
    public void Overdue_limit_above_the_threshold_is_capped_at_the_threshold()
        => Assert.Equal(AutoReviewStrandingAction.Escalate,
            AutoReviewStrandingPolicy.Decide(Stranded() with
            {
                HasReview = true, ScheduledRetryOverdue = TimeSpan.FromMinutes(31),
                ScheduledRetryOverdueLimit = TimeSpan.FromHours(2),
            }));

    [Theory]
    [InlineData(0, AutoReviewStrandingAction.Leave)]
    [InlineData(30, AutoReviewStrandingAction.Leave)]
    [InlineData(31, AutoReviewStrandingAction.Escalate)]
    public void Undo_holds_an_ownerless_card_for_one_threshold_even_when_retry_scheduler_is_disabled(
        int minutesSinceUndo, AutoReviewStrandingAction expected)
        => Assert.Equal(expected, AutoReviewStrandingPolicy.Decide(Stranded() with
        {
            HasReview = true,
            ScheduledRetryOverdue = TimeSpan.FromHours(2),
            ScheduledRetryOverdueLimit = TimeSpan.FromMinutes(5),
            SinceUndo = TimeSpan.FromMinutes(minutesSinceUndo),
        }));

    [Fact]
    public void Cause_breaker_wait_owns_the_parked_card()
        => Assert.Equal(AutoReviewStrandingAction.Leave,
            AutoReviewStrandingPolicy.Decide(Stranded() with { HasReview = true, CauseBreakerWait = true }));

    [Fact]
    public void Escalation_reason_names_delivery_review_restart_and_retry_state()
    {
        var ended = new DateTime(2026, 11, 9, 1, 23, 0, DateTimeKind.Utc);
        var sha = new string('a', 40);
        var run = new RunAttemptDto("run-1", "AGT-1", "repo", null,
            AttemptLifecycleState.Completed, null, 1, 1, ended.AddMinutes(-10), ended,
            sha, "done", null, [],
            new AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope(
                "repo", "run-1", new string('b', 40), sha, "refs/results/one", null, "digest"));
        var subject = new ReviewSubjectDto("subject", "repo", sha, run.AttemptId,
            "requirements", "policy", [], ended);
        var review = new ReviewAttemptDto("review-1", "AGT-1", "repo", run.AttemptId,
            null, subject, AttemptLifecycleState.Failed, null, 1, 1,
            ended, ended.AddMinutes(4), ReviewTerminalOutcome.InfrastructureFailure,
            "ExecutorRestarted", null, "Review worker restarted.", []);

        var reason = AutoReviewStrandingWatchdog.ParkReason(Stranded() with
        {
            InfrastructureFailure = true,
            InfrastructureRetryAvailable = false,
        }, run, review, "Infrastructure retry limit reached.");

        Assert.Contains("Last run completed at 2026-11-09 01:23 UTC", reason);
        Assert.Contains("Last review ended as ExecutorRestarted at 2026-11-09 01:27 UTC", reason);
        Assert.Contains("Infrastructure retry budget is exhausted", reason);
    }

    [Fact]
    public void Successful_step_recovery_can_advance_to_batch_recovery_in_same_lane_visit()
    {
        var facts = Stranded() with { HasReview = true, PassedReview = true,
            SinceLastIntervention = TimeSpan.FromMinutes(31), StartedStepBefore = true };

        Assert.Equal(AutoReviewStrandingAction.ReenterBatch, AutoReviewStrandingPolicy.Decide(facts));
    }

    [Fact]
    public void Successful_intervention_gets_a_distinct_receipt_key_for_later_recovery()
    {
        const string prefix = "auto-review-stranding:project:AGT-1:123:";
        var first = AutoReviewStrandingWatchdog.NextWriteKey(prefix, []);
        var receipt = new StallInterventionRecord
        {
            Id = StallInterventionStore.IdFor(first), WriteKey = first,
            Subject = "auto-review:AGT-1", Kind = "auto-review-stranded",
            Host = "task-server", Action = AutoReviewStrandingAction.StartStep.ToString(),
            Autonomy = "A1", Disposition = "act", ReasonCode = "auto-review-no-owner",
            Status = StallInterventionStatuses.Verified,
        };

        Assert.NotEqual(first, AutoReviewStrandingWatchdog.NextWriteKey(prefix, [receipt]));
        Assert.Equal(prefix + "1", AutoReviewStrandingWatchdog.NextWriteKey(prefix, [receipt]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Successful_recovery_gets_a_follow_up_after_threshold_and_escalates_if_it_failed_to_hold(
        bool passedReview)
    {
        var facts = Stranded() with { HasReview = passedReview, PassedReview = passedReview,
            SinceLastIntervention = TimeSpan.FromMinutes(29),
            StartedStepBefore = !passedReview, ReenteredBatchBefore = passedReview };

        Assert.Equal(AutoReviewStrandingAction.Leave, AutoReviewStrandingPolicy.Decide(facts));
        Assert.Equal(AutoReviewStrandingAction.Escalate,
            AutoReviewStrandingPolicy.Decide(facts with { SinceLastIntervention = TimeSpan.FromMinutes(31) }));
    }

    [Theory]
    [InlineData(BatchPhase.Formed)]
    [InlineData(BatchPhase.Assembling)]
    [InlineData(BatchPhase.Assembled)]
    [InlineData(BatchPhase.Running)]
    [InlineData(BatchPhase.Green)]
    [InlineData(BatchPhase.Publishing)]
    public void Active_formed_or_gating_batch_owns_card(BatchPhase phase)
        => Assert.True(AutoReviewStrandingWatchdog.IsActiveBatchPhase(phase));

    [Theory]
    [InlineData(BatchPhase.Published)]
    [InlineData(BatchPhase.Red)]
    [InlineData(BatchPhase.Abandoned)]
    public void Settled_batch_does_not_own_card(BatchPhase phase)
        => Assert.False(AutoReviewStrandingWatchdog.IsActiveBatchPhase(phase));

    [Fact]
    public void Batch_formed_during_reentry_still_owns_recovered_card_after_pending_resolves()
    {
        var root = Path.Combine(Path.GetTempPath(), "auto-review-stranding-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new BatchGateStore(root);
            // clock-independent: these fixture timestamps are compared only with each other.
            var now = new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
            const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            var scope = new BatchGateScope("project", "repo", "develop", "full", "digest", "v1");
            var run = new RunAttemptDto("run-1", "card-1", "repo", null,
                AttemptLifecycleState.Completed, null, 1, 1, now.UtcDateTime, now.UtcDateTime,
                sha, "done", null, []);
            BatchGateSubject Subject(string key) => new(
                key, "project", "repo", "develop", "full", "digest", "v1",
                "refs/heads/agent-studio/results/one", sha, "run-1", 1, 1, sha,
                true, true, true, true, false, null, true, now, 0);
            var pending = store.Enqueue(new BatchGatePendingRecord("review-1", Subject("card-1"),
                root, root, root, "direct-merge", "task", now));
            Assert.True(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1", run, "review-1"));
            Assert.False(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1",
                run with { AttemptId = "run-2" }, "review-1"));
            Assert.False(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1",
                run with { ResultSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }, "review-1"));
            Assert.False(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1", run, "review-2"));

            var manifest = BatchGatePolicy.Form([pending.Subject,
                    Subject("card-2") with { EnqueueSequence = 2 },
                    Subject("card-3") with { EnqueueSequence = 3 },
                    Subject("card-4") with { EnqueueSequence = 4 }],
                scope, sha, new BatchGateFormationOptions(Enabled: true), now.AddMinutes(20)).Manifest!;
            store.CloseManifest(manifest);
            store.ResolvePending("review-1", "formed");

            Assert.Empty(store.ListPending());
            Assert.True(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1", run, "review-1"));
            Assert.False(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1",
                run with { AttemptId = "run-2" }, "review-2"));
            Assert.False(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1",
                run with { ResultSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" }, "review-1"));
            Assert.False(AutoReviewStrandingWatchdog.IsBatchMember(store, "other-project", "card-1", run, "review-1"));
            var batchFolder = store.BatchDirectory(manifest.BatchId);
            var stateFolder = Path.Combine(batchFolder, "state");
            Directory.Delete(stateFolder, recursive: true);
            File.Delete(Path.Combine(batchFolder, "phase.json"));
            Assert.True(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1", run, "review-1"));
            Directory.CreateDirectory(stateFolder);
            Assert.True(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1", run, "review-1"));
            BatchGateStates.Reach(store, new BatchGateState(manifest.BatchId, manifest.MembershipDigest,
                BatchPhase.Published, null, 0, now.AddMinutes(21)));
            Assert.False(AutoReviewStrandingWatchdog.IsBatchMember(store, "project", "card-1", run, "review-1"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("running-step")]
    [InlineData("running-review")]
    [InlineData("pending-batch")]
    [InlineData("formed-batch")]
    [InlineData("gating-batch")]
    [InlineData("queued-round")]
    [InlineData("queued-step")]
    [InlineData("within-threshold")]
    public void Owned_cards_are_not_intervened_on(string owner)
    {
        var facts = owner switch
        {
            "running-step" => Stranded() with { RunningStep = true },
            "running-review" => Stranded() with { ActiveReview = true },
            "pending-batch" or "formed-batch" or "gating-batch" => Stranded() with { BatchMember = true },
            "queued-round" => Stranded() with { QueuedRound = true },
            "queued-step" => Stranded() with { QueuedStep = true },
            _ => Stranded() with { WithoutOwner = TimeSpan.FromMinutes(30) },
        };
        Assert.Equal(AutoReviewStrandingAction.Leave, AutoReviewStrandingPolicy.Decide(facts));
    }
}
