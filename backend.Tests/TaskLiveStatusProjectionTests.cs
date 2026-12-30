using System.Collections.Immutable;
using System.Globalization;

using AgentStudio.Cli;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Tasks;

using Xunit;

namespace AgentStudio.Tests;

public sealed class TaskLiveStatusProjectionTests
{
    private static readonly DateTime Now = new(2026, 7, 24, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Build_UsesCurrentAttemptRunningStepAndItsRecordedPromptProvenance()
    {
        var pipeline = Pipeline();
        var execution = new PipelineExecutionRecord
        {
            Attempt = 3,
            StartedAt = Now.AddMinutes(-2),
            Steps =
            [
                Step("core", PipelineStepStatus.Passed, Now.AddMinutes(-2), Now.AddMinutes(-1)),
                Step("aspect-tests", PipelineStepStatus.Running, Now.AddSeconds(-40)),
                Step("grade", PipelineStepStatus.Pending),
                Step("gate", PipelineStepStatus.Pending),
                Step("merge", PipelineStepStatus.Pending),
            ],
        };
        var prompts = new[]
        {
            new StepPromptEntry
            {
                At = Now.AddSeconds(-40),
                StepId = "aspect-tests",
                Cli = "codex",
                Model = "gpt-5.4-mini",
            },
        };

        var result = TaskLiveStatusProjection.Build(
            Job(), pipeline, execution, new ProjectSettings(), () => prompts, queue: null);

        Assert.Equal(3, result.Attempt);
        Assert.Equal("aspect-tests", result.ActiveStep?.StepId);
        Assert.Equal("Tests and evidence", result.ActiveStep?.DisplayName);
        Assert.Equal("codex", result.ActiveStep?.CliType);
        Assert.Equal("gpt-5.4-mini", result.ActiveStep?.Model);
        Assert.Equal(new[] { "Grade", "Gate", "Merge" }, result.NextSteps.Select(step => step.DisplayName));
    }

    [Fact]
    public void Build_NeverPromotesRunningStepFromPreviousAttemptIntoLiveStatus()
    {
        var previous = new PipelineExecutionRecord
        {
            Attempt = 6,
            StartedAt = Now.AddHours(-1),
            Steps = [Step("aspect-tests", PipelineStepStatus.Running, Now.AddHours(-1))],
        };
        var current = new PipelineExecutionRecord
        {
            Attempt = 7,
            StartedAt = Now.AddMinutes(-12),
            Steps =
            [
                Step("core", PipelineStepStatus.Passed, Now.AddMinutes(-12), Now.AddMinutes(-11)),
                Step("aspect-tests", PipelineStepStatus.Pending),
                Step("grade", PipelineStepStatus.Pending),
            ],
            PreviousAttempts = [previous],
        };

        var result = TaskLiveStatusProjection.Build(
            Job(), Pipeline(), current, new ProjectSettings(), () => [], queue: null);

        Assert.Equal(7, result.Attempt);
        Assert.Null(result.ActiveStep);
        Assert.Equal("Tests and evidence", result.NextSteps[0].DisplayName);
    }

    [Fact]
    public void Build_ReadyTaskTreatsExistingRootAsPreviousAndPreviewsFreshChain()
    {
        var completed = new PipelineExecutionRecord
        {
            Attempt = 4,
            StartedAt = Now.AddMinutes(-8),
            CompletedAt = Now.AddMinutes(-1),
            Steps =
            [
                Step("core", PipelineStepStatus.Passed, Now.AddMinutes(-8), Now.AddMinutes(-6)),
                Step("aspect-tests", PipelineStepStatus.Passed, Now.AddMinutes(-6), Now.AddMinutes(-5)),
                Step("grade", PipelineStepStatus.Passed, Now.AddMinutes(-5), Now.AddMinutes(-4)),
            ],
        };
        var ready = Job() with { State = TaskStates.Ready };

        var result = TaskLiveStatusProjection.Build(
            ready,
            Pipeline(),
            completed,
            new ProjectSettings(),
            () => [],
            new TaskLiveQueue { Kind = "runner", Position = 2 });

        Assert.Equal(5, result.Attempt);
        Assert.Null(result.ActiveStep);
        Assert.Equal("runner", result.Queue?.Kind);
        Assert.Equal(new[] { "Agent execution", "Tests and evidence", "Grade" },
            result.NextSteps.Select(step => step.DisplayName));
    }

    [Fact]
    public void Build_AutoReviewDoesNotListFinishedCoreStepAsNext()
    {
        var result = TaskLiveStatusProjection.Build(
            Job() with { Mode = TaskModes.Concept }, Pipeline(),
            new PipelineExecutionRecord { Attempt = 1, Steps = [] },
            new ProjectSettings(), () => [], queue: null);

        Assert.DoesNotContain(result.NextSteps, step => step.StepId == "core");
        Assert.Equal("Tests and evidence", result.NextSteps[0].DisplayName);
    }

    [Fact]
    public void ReviewQueue_HostSaturationExplainsHoldInsteadOfQueuePosition()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Pending, null, "normal", Now.AddMinutes(-11), "review_1");
        var host = new AgentStudio.TaskServer.Contracts.HostTelemetrySnapshotDto(
            Now, null, 38.4, null, null, null, null, null, null, null, null, 1, 0)
        {
            ReviewPlane = new AgentStudio.TaskServer.Contracts.ReviewPlaneBudgetDto(
                Now, "max", 12, null, 12, 2.4, 480, 3, null, 0, false),
        };
        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", 1), null, null, Now, host)!;

        Assert.Null(queue.Position);
        Assert.Equal("Review host saturated: load/core 3.2 > 1.0", queue.Reason);
        var conceptQueue = TaskLiveStatusProjection.ReviewQueueFor(
            false, null, null, 1, null, Now, host)!;
        Assert.Null(conceptQueue.Position);
        Assert.Equal(queue.Reason, conceptQueue.Reason);

        var noSlots = host with
        {
            Load1 = 0,
            ReviewPlane = host.ReviewPlane! with { CurrentCeiling = 0 },
        };
        Assert.Contains("no review slots available", TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", 1), null, null, Now, noSlots)!.Reason);
    }

    // AGT-3840 (playthrough AGT-3649): a review the executor could not claim
    // because provider-auth:codex was missing read "Review host saturated:
    // load/core 2.0 > 1.0" for 20 minutes, while reviews under the same load
    // passed. The missing key and its host outrank the load.
    [Fact]
    public void ReviewQueue_UnclaimableRequirement_NamesKeyAndHost_AheadOfHostLoad()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Pending, null, "normal", Now.AddMinutes(-20), "review_codex");
        var saturated = new AgentStudio.TaskServer.Contracts.HostTelemetrySnapshotDto(
            Now, null, 24, null, null, null, null, null, null, null, null, 12, 0);
        var refusal = new ReviewUnclaimableObservation(
            "review_codex", "AGT-3649", "kori-review-01-runner", ["provider-auth:codex"],
            Now.AddMinutes(-1), AgentStudio.TaskServer.Contracts.ReviewClaimEmptyReasons.UnclaimablePlanRequirements);
        var holds = new[]
        {
            new AgentStudio.TaskServer.Contracts.HeldCapabilityDto(
                "provider-auth:codex",
                AgentStudio.TaskServer.Contracts.HeldCapabilityStates.Indeterminate,
                AgentStudio.TaskServer.Contracts.HeldCapabilityCauses.ProbeIndeterminate,
                "codex login status timed out after 30s", Now.AddMinutes(-2)),
        };
        var unclaimable = TaskLiveStatusProjection.ReviewUnclaimable(refusal, "kori-review-01", holds);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", 1), null, null, Now, saturated,
            unclaimable: unclaimable)!;

        Assert.Equal(TaskLiveQueueStates.Queued, queue.State);
        Assert.Null(queue.Position);
        Assert.DoesNotContain("saturated", queue.Reason, StringComparison.Ordinal);
        Assert.Equal(
            "Review cannot be claimed: kori-review-01-runner on host kori-review-01 lacks provider-auth:codex "
            + $"(probe indeterminate: codex login status timed out after 30s); seen {Utc(Now.AddMinutes(-1))}.",
            queue.Reason);
        Assert.Equal(["provider-auth:codex"], queue.Unclaimable!.Capabilities);
        Assert.Equal("kori-review-01-runner", queue.Unclaimable.ExecutorId);
        Assert.Equal("kori-review-01", queue.Unclaimable.HostId);
        Assert.Equal(AgentStudio.TaskServer.Contracts.HeldCapabilityCauses.ProbeIndeterminate, queue.Unclaimable.Cause);

        // Without a refusal the load still explains the wait.
        Assert.StartsWith("Review host saturated", TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", 1), null, null, Now, saturated)!.Reason);
    }

    [Fact]
    public void ReviewUnclaimable_UnregisteredKey_ReadsNotRegistered_AndQuotaDeferralIsNoCapability()
    {
        var refusal = new ReviewUnclaimableObservation(
            "review_codex", "AGT-3649", "kori-review-01-runner", ["provider-auth:codex"],
            Now, AgentStudio.TaskServer.Contracts.ReviewClaimEmptyReasons.UnclaimablePlanRequirements);
        var unclaimable = TaskLiveStatusProjection.ReviewUnclaimable(refusal, "kori-review-01-runner", [])!;
        Assert.Equal(AgentStudio.TaskServer.Contracts.HeldCapabilityCauses.NotRegistered, unclaimable.Cause);
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Pending, null, "normal", Now.AddMinutes(-20), "review_codex");
        Assert.Equal(
            $"Review cannot be claimed: kori-review-01-runner lacks provider-auth:codex (not registered); seen {Utc(Now)}.",
            TaskLiveStatusProjection.ReviewQueueFor(true, current, null, null, null, Now, unclaimable: unclaimable)!.Reason);

        // A quota deferral records its sentence where the keys go; it names no capability.
        var quota = refusal with
        {
            MissingCapabilities = ["Codex quota is exhausted until 21:00 UTC."],
            Reason = AgentStudio.TaskServer.Contracts.ReviewClaimEmptyReasons.QuotaDeferred,
        };
        Assert.Null(TaskLiveStatusProjection.ReviewUnclaimable(quota, "kori-review-01", []));
    }

    [Fact]
    public void ReviewUnclaimable_RefusalRecordedBeforeRecovery_RestoresQueuePosition()
    {
        var refusal = new ReviewUnclaimableObservation(
            "review_codex", "AGT-3649", "kori-review-01-runner", ["provider-auth:codex"],
            Now.AddMinutes(-1), AgentStudio.TaskServer.Contracts.ReviewClaimEmptyReasons.UnclaimablePlanRequirements);
        var registered = new HashSet<string>(["provider-auth:codex"], StringComparer.Ordinal);
        var admitted = new HashSet<string>(["provider-auth:codex"], StringComparer.Ordinal);
        var unclaimable = TaskLiveStatusProjection.ReviewUnclaimable(
            refusal, "kori-review-01", [], registered, admitted);
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Pending, null, "normal", Now.AddMinutes(-20), "review_codex");

        Assert.Null(unclaimable);
        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", 2), null, null, Now,
            unclaimable: unclaimable)!;
        Assert.Equal(2, queue.Position);
        Assert.Null(queue.Unclaimable);
    }

    [Fact]
    public void Queue_ReportsAndClearsExistingReviewSlotPosition()
    {
        var queue = new AgentStudio.Runner.AutoReviewPostProcessingQueue();
        var first = Request("one", Now);
        var second = Request("two", Now.AddSeconds(1));

        Assert.True(queue.Enqueue(first));
        Assert.True(queue.Enqueue(second));
        Assert.Equal(1, queue.PositionOf("demo", "one"));
        Assert.Equal(2, queue.PositionOf("demo", "two"));

        queue.MarkStarted(first);

        Assert.Null(queue.PositionOf("demo", "one"));
        Assert.Equal(1, queue.PositionOf("demo", "two"));
    }

    // AGT-3094: the registry names its first active executor; the lease names
    // the one actually reviewing. The card must say the latter.
    [Fact]
    public void ReviewQueue_LeasedReview_NamesTheLeaseHolder_NotTheRegistryDetail()
    {
        var acquired = Now.AddMinutes(-10);
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Leased, Now.AddMinutes(1), AttemptId: "review_eb2a0d3e",
            CreatedAt: Now.AddMinutes(-20), ExecutorId: "kori-review", AcquiredAt: acquired);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null,
            Wait(PostProcessingCardResult.AwaitingCanonicalReviewVerdict,
                "agent-runner-01-review is registered and active"),
            Now)!;

        Assert.Equal(TaskLiveQueueStates.Reviewing, queue.State);
        Assert.Equal("kori-review", queue.ExecutorId);
        Assert.Equal(acquired, queue.Since);
        Assert.Null(queue.Position);
        Assert.Equal($"reviewing on kori-review since {Utc(acquired)}", queue.Reason);
    }

    [Fact]
    public void ReviewQueue_PendingReview_ShowsTheAuthorityPosition()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Pending, null, "urgent", Now.AddMinutes(-11), "review_b5277308");

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("urgent", 1), null,
            Wait(PostProcessingCardResult.AwaitingCanonicalReviewVerdict,
                "agent-runner-01-review is registered and active"),
            Now)!;

        Assert.Equal(TaskLiveQueueStates.Queued, queue.State);
        Assert.Equal(1, queue.Position);
        Assert.Null(queue.Reason);
        Assert.Null(queue.ExecutorId);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void ReviewQueue_PendingSuccessor_KeepsRecoveryDetailsAcrossEligibility(int minutesSinceEligibility)
    {
        var heartbeat = Now.AddMinutes(-5);
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Pending, null, CreatedAt: Now.AddMinutes(-2), AttemptId: "review_successor",
            LeaseExpiryRecovery: new ReviewLeaseExpiryRecovery(
                "last-worker", "last-host", heartbeat, ["review_expired", "review_successor"],
                NextEligibleAt: Now, Owner: "review-authority", RetrySlotsSpent: 1));
        var queued = new ReviewQueueEntry("normal", minutesSinceEligibility >= 0 ? 2 : null);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, queued, null, null, Now.AddMinutes(minutesSinceEligibility))!;

        Assert.Equal(TaskLiveQueueStates.Queued, queue.State);
        Assert.Contains("last-host (last-worker)", queue.Reason);
        Assert.Contains("Last successful heartbeat at 2026-07-24 19:55 UTC.", queue.Reason);
        Assert.Contains("Successor eligible at 2026-07-24 20:00 UTC.", queue.Reason);
        Assert.Contains("Owner is review-authority.", queue.Reason);
        Assert.Contains("Attempt chain review_expired → review_successor.", queue.Reason);
        Assert.Null(queue.Position);
    }

    [Fact]
    public void ReviewQueue_PendingReviewWithoutAnyRegisteredExecutor_KeepsTheRegistrationWait()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Pending, null, CreatedAt: Now.AddMinutes(-5), AttemptId: "review_1");

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", 4), null,
            Wait(PostProcessingCardResult.AwaitingReviewExecutorRegistration, "no review executor is registered"),
            Now)!;

        Assert.Equal(TaskLiveQueueStates.Queued, queue.State);
        Assert.Equal(4, queue.Position);
        Assert.Equal("waiting for review executor: no review executor is registered", queue.Reason);
    }

    [Fact]
    public void ReviewQueue_LeaseThatRanOut_IsQueuedAgain()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Leased, Now.AddSeconds(-1), CreatedAt: Now.AddMinutes(-30),
            AttemptId: "review_1", ExecutorId: "kori-review", AcquiredAt: Now.AddMinutes(-20));

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", 2), null, null, Now)!;

        Assert.Equal(TaskLiveQueueStates.Queued, queue.State);
        Assert.Equal(2, queue.Position);
        Assert.Null(queue.ExecutorId);
        Assert.Null(queue.Reason);
    }

    [Fact]
    public void ReviewQueue_InfrastructureFailureWithAScheduledRetry_NamesTheRetry()
    {
        var due = Now.AddMinutes(3);
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Failed, null, CreatedAt: Now.AddMinutes(-10), AttemptId: "review_1",
            Outcome: ReviewTerminalOutcome.InfrastructureFailure, PendingInfrastructureRetryAt: due,
            FailureClassification: "SnapshotUnavailable", HostId: "agent-runner-01",
            TerminalAt: Now.AddMinutes(-1), PendingInfrastructureRetryNumber: 2);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null,
            Wait(PostProcessingCardResult.AwaitingCanonicalReviewVerdict, "agent-runner-01-review is registered and active"),
            Now)!;

        Assert.Equal(TaskLiveQueueStates.RetryScheduled, queue.State);
        Assert.Equal("infrastructureFailure", queue.Outcome);
        Assert.Equal(TaskLiveReviewLossCauses.Infrastructure, queue.Lost!.Cause);
        Assert.Equal("SnapshotUnavailable", queue.Lost.Classification);
        Assert.Equal(new TaskLiveReviewRetry
        {
            Number = 2, Budget = 2, DueAt = due, ParkAt = new DateTime(2026, 7, 24, 20, 9, 0, DateTimeKind.Utc),
        }, queue.Retry);
        Assert.Equal(
            $"Review lost: review infrastructure failed (SnapshotUnavailable) (agent-runner-01, {Utc(Now.AddMinutes(-1))}). "
            + $"Automatic retry 2 of 2 at {Utc(due)}.",
            queue.Reason);
    }

    // AGT-3690 (S5-F14): the playthrough killed the review host mid-review.
    // The card must name the restart, the host, when it happened, and which
    // automatic retry comes next, not only the outcome enum.
    [Fact]
    public void ReviewQueue_ReviewHostRestart_NamesTheHostTheTimeAndTheNextRetry()
    {
        // clock-independent: the projection reads the nowUtc passed below, never the wall clock.
        var lostAt = new DateTime(2026, 11, 10, 1, 27, 16, DateTimeKind.Utc);
        var due = lostAt.AddMinutes(1);
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Failed, null, CreatedAt: lostAt.AddMinutes(-1), AttemptId: "review_s5",
            ExecutorId: "first-run-review", AcquiredAt: lostAt.AddMinutes(-1),
            Outcome: ReviewTerminalOutcome.InfrastructureFailure, PendingInfrastructureRetryAt: due,
            FailureClassification: "ExecutorRestarted", HostId: "lab-review-host",
            TerminalAt: lostAt, PendingInfrastructureRetryNumber: 1);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null, null, lostAt.AddSeconds(5))!;

        Assert.Equal(TaskLiveQueueStates.RetryScheduled, queue.State);
        Assert.Equal(
            new TaskLiveReviewLoss
            {
                Cause = TaskLiveReviewLossCauses.HostRestarted,
                Classification = "ExecutorRestarted",
                HostId = "lab-review-host",
                ExecutorId = "first-run-review",
                At = lostAt,
            },
            queue.Lost);
        // Due 01:28:16, plus the 5 minute overdue limit and one 30 second watchdog tick, rounded up.
        Assert.Equal(new TaskLiveReviewRetry
        {
            Number = 1, Budget = 2, DueAt = due, ParkAt = new DateTime(2026, 11, 10, 1, 34, 0, DateTimeKind.Utc),
        }, queue.Retry);
        Assert.Equal(
            "Review lost: review host restarted (lab-review-host, 2026-11-10 01:27:16Z). "
            + "Automatic retry 1 of 2 at 2026-11-10 01:28:16Z.",
            queue.Reason);
    }

    // AGT-3848 (S6-F2): the authority keeps the retry scheduled after its due
    // time when no scheduler tick starts it; the reason no longer promises it.
    [Fact]
    public void ReviewQueue_RetryPastItsDueTime_ReadsOverdueAndNamesThePark()
    {
        var lostAt = new DateTime(2026, 11, 15, 23, 36, 0, DateTimeKind.Utc);
        var due = lostAt.AddMinutes(1);
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Failed, null, CreatedAt: lostAt.AddMinutes(-1), AttemptId: "review_s6",
            ExecutorId: "first-run-review", Outcome: ReviewTerminalOutcome.InfrastructureFailure,
            PendingInfrastructureRetryAt: due, FailureClassification: "ExecutorRestarted",
            HostId: "lab-review-host", TerminalAt: lostAt, PendingInfrastructureRetryNumber: 1);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null, null, due.AddSeconds(67),
            retryOverdueLimit: TimeSpan.FromMinutes(2))!;

        Assert.Equal(TaskLiveQueueStates.RetryScheduled, queue.State);
        Assert.Equal(new DateTime(2026, 11, 15, 23, 40, 0, DateTimeKind.Utc), queue.Retry!.ParkAt);
        Assert.Equal(
            "Review lost: review host restarted (lab-review-host, 2026-11-15 23:36:00Z). "
            + "Automatic retry 1 of 2 overdue since 2026-11-15 23:37:00Z; "
            + "parks for an operator decision by 2026-11-15 23:40:00Z.",
            queue.Reason);
    }

    // QS-123: the fourth infrastructure failure, retry budget spent, nothing
    // pending. That is not a wait for an executor.
    [Fact]
    public void ReviewQueue_InfrastructureFailureWithoutASuccessor_IsStalled()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Failed, null, CreatedAt: Now.AddDays(-1), AttemptId: "review_bf8f3b3d",
            Outcome: ReviewTerminalOutcome.InfrastructureFailure);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null,
            Wait(PostProcessingCardResult.AwaitingCanonicalReviewVerdict, "agent-runner-01-review is registered and active"),
            Now)!;

        Assert.Equal(TaskLiveQueueStates.Stalled, queue.State);
        Assert.Equal("infrastructureFailure", queue.Outcome);
        Assert.Null(queue.Retry);
        Assert.Equal(TaskLiveReviewLossCauses.Infrastructure, queue.Lost!.Cause);
        Assert.Equal(
            "Review lost: review infrastructure failed. No automatic retry is scheduled; operator decision needed.",
            queue.Reason);
    }

    [Fact]
    public void ReviewQueue_ReviewHostRestartWithoutARetry_IsStalledAndStillNamesTheRestart()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Failed, null, CreatedAt: Now.AddHours(-1), AttemptId: "review_last",
            ExecutorId: "first-run-review", Outcome: ReviewTerminalOutcome.InfrastructureFailure,
            FailureClassification: "ExecutorRestarted", HostId: "lab-review-host", TerminalAt: Now.AddMinutes(-2));

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null, null, Now)!;

        Assert.Equal(TaskLiveQueueStates.Stalled, queue.State);
        Assert.Equal(TaskLiveReviewLossCauses.HostRestarted, queue.Lost!.Cause);
        Assert.Equal(
            $"Review lost: review host restarted (lab-review-host, {Utc(Now.AddMinutes(-2))}). "
            + "No automatic retry is scheduled; operator decision needed.",
            queue.Reason);
    }

    [Fact]
    public void ReviewQueue_InconclusiveReviewWithoutASuccessor_KeepsTheOutcomeWording()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Failed, null, CreatedAt: Now.AddHours(-1), AttemptId: "review_inconclusive",
            Outcome: ReviewTerminalOutcome.Inconclusive);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null, null, Now)!;

        Assert.Equal(TaskLiveQueueStates.Stalled, queue.State);
        Assert.Null(queue.Lost);
        Assert.Equal("review ended (inconclusive); no new review attempt; operator decision needed", queue.Reason);
    }

    [Fact]
    public void ReviewQueue_NoCurrentReviewAttempt_IsStalled()
    {
        // A priority-only snapshot entry reads Completed but carries no attempt.
        var priorityOnly = new BoardReviewActivity(AttemptLifecycleState.Completed, null, "urgent");
        const string expected = "no review attempt for this delivery; operator decision needed";

        var missing = TaskLiveStatusProjection.ReviewQueueFor(true, null, null, null, null, Now)!;
        var withoutAttempt = TaskLiveStatusProjection.ReviewQueueFor(
            true, priorityOnly, new ReviewQueueEntry("urgent", null), null, null, Now)!;

        Assert.Equal(TaskLiveQueueStates.Stalled, missing.State);
        Assert.Equal(expected, missing.Reason);
        Assert.Equal(TaskLiveQueueStates.Stalled, withoutAttempt.State);
        Assert.Equal(expected, withoutAttempt.Reason);
    }

    [Theory]
    [InlineData("review_6", true, RemoteDeliverySettlementStage.IntegrationPending, true)]
    [InlineData("review_5", true, RemoteDeliverySettlementStage.IntegrationPending, false)]
    [InlineData("review_6", false, RemoteDeliverySettlementStage.IntegrationPending, false)]
    [InlineData("review_6", true, RemoteDeliverySettlementStage.IntegrationSettled, false)]
    public void ReviewQueue_ProductFailureUsesOnlyTheCurrentPendingIntegration(
        string attempt, bool shouldIntegrate, RemoteDeliverySettlementStage stage, bool waiting)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var review = new BoardReviewActivity(AttemptLifecycleState.Failed, null,
                AttemptId: "review_6", Outcome: ReviewTerminalOutcome.ProductFailure);
            RemoteDeliverySettlementStore.Write(folder.FullName, new RemoteDeliverySettlementRecord
            {
                ReviewAttemptId = attempt, ShouldIntegrate = shouldIntegrate, Stage = stage,
            });
            ReviewRoundBudgetStore.Record(folder.FullName, ReviewRoundBudgetLedger.Empty,
                new("review_5", [], [], FollowUpTaskKey: "AGT-OLD"));
            const string hold = "A held test covers backend/Features/Runner. Next check at 06:00 UTC.";
            var position = new DeliveryIntegrationQueuePosition(1, 1, [], null) { WaitReason = hold };
            TaskLiveQueue Project() => TaskLiveStatusProjection.ReviewQueueFor(true, review, null, null, null, Now,
                taskFolder: folder.FullName, integrationPosition: position)!;

            var line = Project();
            if (!waiting)
            {
                Assert.Equal(TaskLiveQueueStates.Stalled, line.State);
                Assert.Contains("operator decision needed", line.Reason);
                return;
            }

            Assert.Equal(TaskLiveQueueStates.Integration, line.State);
            Assert.Equal(hold, line.Reason);
            ReviewRoundBudgetStore.Record(folder.FullName, ReviewRoundBudgetLedger.Empty,
                new("review_6", [], [], FollowUpTaskKey: "AGT-5704"));
            var routed = Project();
            Assert.Equal(TaskLiveQueueStates.Integration, routed.State);
            Assert.Equal(hold + " Findings went to AGT-5704.", routed.Reason);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReviewQueue_ProductFailureWithoutSettlementNeedsAnOperatorDecision()
    {
        var review = new BoardReviewActivity(AttemptLifecycleState.Failed, null,
            AttemptId: "review_6", Outcome: ReviewTerminalOutcome.ProductFailure);
        var line = TaskLiveStatusProjection.ReviewQueueFor(true, review, null, null, null, Now)!;

        Assert.Equal(TaskLiveQueueStates.Stalled, line.State);
        Assert.Contains("operator decision needed", line.Reason);
    }

    [Fact]
    public void ReviewQueue_PassedReview_KeepsTheIntegrationWait()
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Completed, null, CreatedAt: Now.AddMinutes(-10), AttemptId: "review_1",
            Outcome: ReviewTerminalOutcome.Pass);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null,
            Wait(PostProcessingCardResult.AwaitingDeliveryIntegration, null), Now)!;

        Assert.Equal(TaskLiveQueueStates.Integration, queue.State);
        Assert.Equal("waiting for delivery integration", queue.Reason);
    }

    [Theory]
    [InlineData("delivery-resume-exhausted", "delivery resume stopped; operator action needed: lane write failed")]
    [InlineData("delivery-resume-backoff", "delivery resume will retry: lane write failed")]
    [InlineData(AutoReviewDeliveryResumeService.Reasons.IntegrationOwnedWait,
        "waiting for integration recovery: lane write failed")]
    public void ReviewQueue_PassedReview_ShowsTheSpecificResumeReason(string reason, string expected)
    {
        var current = new BoardReviewActivity(
            AttemptLifecycleState.Completed, null, CreatedAt: Now.AddMinutes(-10), AttemptId: "review_1",
            Outcome: ReviewTerminalOutcome.Pass);

        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            true, current, new ReviewQueueEntry("normal", null), null,
            Wait(reason, "lane write failed"), Now)!;

        Assert.Equal(TaskLiveQueueStates.Integration, queue.State);
        Assert.Equal(expected, queue.Reason);
    }

    [Fact]
    public void ReviewQueue_LegacyCard_FallsBackToTheLocalWaitState()
    {
        var queue = TaskLiveStatusProjection.ReviewQueueFor(
            false, null, null, null,
            Wait(PostProcessingCardResult.AwaitingCanonicalReviewVerdict, "agent-runner-01-review is registered and active"),
            Now)!;
        var slotted = TaskLiveStatusProjection.ReviewQueueFor(false, null, null, 2, null, Now)!;

        Assert.Equal(TaskLiveQueueStates.Queued, queue.State);
        Assert.Equal("waiting for review executor: agent-runner-01-review is registered and active", queue.Reason);
        Assert.Equal(2, slotted.Position);
        Assert.Null(TaskLiveStatusProjection.ReviewQueueFor(false, null, null, null, null, Now));
    }

    [Fact]
    public void ReviewQueue_LegacyIntegrationWait_IsNotAReviewWait()
    {
        var queue = TaskLiveStatusProjection.ReviewQueueFor(false, null, null, null,
            Wait(PostProcessingCardResult.AwaitingDeliveryIntegration, null), Now)!;
        Assert.Equal(TaskLiveQueueStates.Integration, queue.State);
    }

    [Fact]
    public void CanonicalAuthorityKey_UsesTheCardKey_AndSkipsReportOnlyModes()
    {
        var known = new BoardAuthoritySnapshot(
            ImmutableDictionary.Create<string, BoardReviewActivity>(StringComparer.OrdinalIgnoreCase),
            ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, "AGT-3039"));
        var keyed = Job() with { Key = "AGT-3039", TaskKey = "/workspace/demo::remote-review" };

        Assert.Equal("AGT-3039", TaskLiveStatusProjection.CanonicalAuthorityKey(keyed, known));
        Assert.Null(TaskLiveStatusProjection.CanonicalAuthorityKey(keyed with { Mode = TaskModes.Planning }, known));
        Assert.Null(TaskLiveStatusProjection.CanonicalAuthorityKey(keyed with { Key = "AGT-OTHER" }, known));
        Assert.Null(TaskLiveStatusProjection.CanonicalAuthorityKey(keyed, null));
    }

    private static AutoReviewQueueWaitState Wait(string reason, string? detail)
        => new(reason, detail, 3, Now.AddMinutes(5));

    private static string Utc(DateTime value)
        => value.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static TaskInfo Job() => new()
    {
        Id = "AGT-2315",
        TaskKey = "demo::AGT-2315",
        ProjectName = "demo",
        State = TaskStates.AutoReview,
        LastActivity = Now.AddSeconds(-20),
        CliType = "codex",
    };

    private static TaskPipeline Pipeline() => new()
    {
        Id = "test",
        DisplayName = "Test",
        Core =
        [
            Definition("core", "Agent execution", StepKind.Core),
        ],
        Post =
        [
            Definition("aspect-tests", "Tests and evidence", StepKind.Aspect),
            Definition("grade", "Grade", StepKind.Orchestrator),
            Definition("gate", "Gate", StepKind.Tool),
            Definition("merge", "Merge", StepKind.Tool),
        ],
    };

    private static PipelineStep Definition(string id, string name, StepKind kind) => new()
    {
        Id = id,
        DisplayName = name,
        Kind = kind,
        DefaultEnabled = true,
    };

    private static PipelineStepExecution Step(
        string id,
        PipelineStepStatus status,
        DateTime? started = null,
        DateTime? completed = null) => new()
    {
        StepId = id,
        Kind = id == "core" ? StepKind.Core : StepKind.Aspect,
        Status = status,
        StartedAt = started,
        CompletedAt = completed,
    };

    private static AgentStudio.Runner.AutoReviewPostProcessingRequest Request(string id, DateTime at) => new(
        ProjectName: "demo",
        JobId: id,
        WatchPath: "/workspace",
        EnqueuedAtUtc: at,
        Source: "test");
}
