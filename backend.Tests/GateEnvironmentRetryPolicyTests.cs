using AgentStudio.Pipeline;
using AgentStudio.Shared;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2824: a gate environment failure rolls the merge back and tells the
/// operator the integration "will be retried". Nothing retried it. These tests
/// pin the pure schedule behind that promise: which cards are eligible, when
/// each rung is due, and where the ladder stops.
/// </summary>
public sealed class GateEnvironmentRetryPolicyTests
{
    private static readonly DateTimeOffset Failed =
        new(2026, 9, 15, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void InconclusiveGateEvidenceHasOneAutomaticReplayAndAllowsAnOperatorRetry()
    {
        var facts = HostFacts() with { IsGateEnvironmentFailure = false, GateEvidenceFailure = true };
        var first = GateEnvironmentRetryPolicy.Decide(facts);
        Assert.Equal(GateEnvironmentRetryAction.Retry, first.Action);
        Assert.Equal(1, first.MaxAttempts);

        var spent = facts with { EvidenceReplaySpent = true, GateEvidenceParked = true };
        Assert.Equal(GateEnvironmentRetryAction.Ignore, GateEnvironmentRetryPolicy.Decide(spent).Action);
        Assert.Null(GateEnvironmentRetryPolicy.OperatorReplayRefusal(spent with { OperatorRequest = true }));
        Assert.Equal(GateEnvironmentRetryReasons.NoPassedReview,
            GateEnvironmentRetryPolicy.OperatorReplayRefusal(spent with { ReviewPassed = false, OperatorRequest = true }));
        Assert.Equal(GateEnvironmentRetryReasons.HumanHold,
            GateEnvironmentRetryPolicy.OperatorReplayRefusal(spent with { HumanHold = true, OperatorRequest = true }));
    }

    /// <summary>AGT-5438: which refusals end the wait for the gate host.</summary>
    [Theory]
    [InlineData(GateEnvironmentRetryReasons.AcceptanceIntegrationInFlight, GateReplayRefusalKind.CanChange)]
    [InlineData(GateEnvironmentRetryReasons.HostQuarantined, GateReplayRefusalKind.CanChange)]
    [InlineData("review-admission-pending", GateReplayRefusalKind.CanChange)]
    [InlineData(GateEnvironmentRetryReasons.Disabled, GateReplayRefusalKind.Final)]
    [InlineData(GateEnvironmentRetryReasons.HumanHold, GateReplayRefusalKind.Final)]
    [InlineData(GateEnvironmentRetryReasons.OutsideLanes, GateReplayRefusalKind.Final)]
    [InlineData(GateEnvironmentRetryReasons.NoCodeDelivery, GateReplayRefusalKind.Final)]
    [InlineData(GateEnvironmentRetryReasons.NotAGateEnvironmentFailure, GateReplayRefusalKind.Final)]
    [InlineData(GateEnvironmentRetryReasons.NoPassedReview, GateReplayRefusalKind.Final)]
    [InlineData("review-admission-obsolete", GateReplayRefusalKind.Final)]
    [InlineData("review-admission-refused", GateReplayRefusalKind.Final)]
    [InlineData("review-admission-missing", GateReplayRefusalKind.Final)]
    [InlineData("review-admission-settlement-unavailable", GateReplayRefusalKind.Final)]
    [InlineData("review-admission-follow-up-pending", GateReplayRefusalKind.Final)]
    [InlineData("review-admission-unreadable", GateReplayRefusalKind.Final)]
    [InlineData("a-code-nobody-knows", GateReplayRefusalKind.Final)]
    public void RefusalKind_SplitsEveryReplayRefusal(string code, GateReplayRefusalKind expected)
        => Assert.Equal(expected, GateEnvironmentRetryPolicy.RefusalKind(code));

    [Fact]
    public void RunBudgetStopIsNotReplayedOnAnUnchangedSubject_AndGetsOneAttemptAfterAChange()
    {
        var stop = HostFacts() with { RunBudgetStop = true };

        var unchanged = GateEnvironmentRetryPolicy.Decide(stop);
        Assert.Equal(GateEnvironmentRetryAction.Ignore, unchanged.Action);
        Assert.Equal(GateEnvironmentRetryReasons.RunBudgetUnchanged, unchanged.Reason);

        var changed = GateEnvironmentRetryPolicy.Decide(stop with { RunBudgetSubjectChanged = true });
        Assert.Equal(GateEnvironmentRetryAction.Retry, changed.Action);
        Assert.Equal(GateEnvironmentRetryReasons.RunBudgetSubjectChanged, changed.Reason);
        Assert.Equal(1, changed.MaxAttempts);

        Assert.Equal(GateEnvironmentRetryAction.Ignore, GateEnvironmentRetryPolicy.Decide(
            stop with { RunBudgetSubjectChanged = true, AttemptsSpent = 1 }).Action);
        // The operator's Retry integration stays available for its one attempt.
        Assert.Null(GateEnvironmentRetryPolicy.OperatorReplayRefusal(stop with { OperatorRequest = true }));
    }

    [Fact]
    public void ChangedDeliveryDoesNotReplenishTheHostFingerprintBudget()
    {
        var facts = HostFacts() with { AttemptsSpent = 0, HostAttemptsSpent = 3 };
        Assert.Equal(GateEnvironmentRetryAction.Park, GateEnvironmentRetryPolicy.Decide(facts).Action);
    }

    [Fact]
    public void SuccessfulHostRepairWakesEachHeldDeliveryOnlyOnce()
    {
        var facts = HostFacts() with { HostQuarantined = true, HostRepairSucceeded = true };
        Assert.Equal(GateEnvironmentRetryReasons.HostRecovered, GateEnvironmentRetryPolicy.Decide(facts).Reason);
        Assert.Equal(GateEnvironmentRetryAction.Park,
            GateEnvironmentRetryPolicy.Decide(facts with { HostRecoverySpent = true }).Action);
        Assert.Equal(GateEnvironmentRetryReasons.HostQuarantined,
            GateEnvironmentRetryPolicy.OperatorReplayRefusal(facts with { HostRecoverySpent = true, OperatorRequest = true }));
    }

    [Fact]
    public void ReleasedHostWakesAnUnspentHeldDeliveryButSkipsAnAlreadyReplayedOne()
    {
        var facts = HostFacts() with { HostRepairSucceeded = true };
        Assert.Equal(GateEnvironmentRetryReasons.HostRecovered, GateEnvironmentRetryPolicy.Decide(facts).Reason);
        Assert.Equal(GateEnvironmentRetryAction.Ignore,
            GateEnvironmentRetryPolicy.Decide(facts with { HostRecoverySpent = true }).Action);
        Assert.Equal(GateEnvironmentRetryReasons.Due,
            GateEnvironmentRetryPolicy.Decide(facts with { HostRepairSucceeded = false }).Reason);
    }

    [Fact]
    public void HostRepairCannotReleaseHumanHoldOrTransportProbeOwnership()
    {
        var facts = HostFacts() with { HostQuarantined = true, HostRepairSucceeded = true };
        Assert.Equal(GateEnvironmentRetryReasons.HumanHold,
            GateEnvironmentRetryPolicy.Decide(facts with { HumanHold = true }).Reason);
        Assert.Equal(GateEnvironmentRetryReasons.TransportAwaitsGateHost,
            GateEnvironmentRetryPolicy.Decide(facts with { TransportFailure = true }).Reason);
    }

    [Fact]
    public void QuarantinedHostRelocatesOnceWithoutRenewingItsBudget()
    {
        var facts = HostFacts() with
        {
            HostAttemptsSpent = 3, HostQuarantined = true, HostRelocationAvailable = true,
        };
        var decision = GateEnvironmentRetryPolicy.Decide(facts);
        Assert.Equal(GateEnvironmentRetryAction.Retry, decision.Action);
        Assert.Equal(GateEnvironmentRetryReasons.HostRelocation, decision.Reason);
        Assert.Equal(3, decision.AttemptsSpent);
        Assert.Null(GateEnvironmentRetryPolicy.OperatorReplayRefusal(facts with { OperatorRequest = true }));
        Assert.Equal(GateEnvironmentRetryAction.Park,
            GateEnvironmentRetryPolicy.Decide(facts with { HostRelocationSpent = true }).Action);
        Assert.Equal(GateEnvironmentRetryReasons.HostQuarantined,
            GateEnvironmentRetryPolicy.OperatorReplayRefusal(facts with { OperatorRequest = true, HostRelocationSpent = true }));
        Assert.Equal(GateEnvironmentRetryReasons.HumanHold,
            GateEnvironmentRetryPolicy.Decide(facts with { HumanHold = true }).Reason);
        Assert.Equal(GateEnvironmentRetryReasons.TransportAwaitsGateHost,
            GateEnvironmentRetryPolicy.Decide(facts with { TransportFailure = true }).Reason);
    }

    private static GateEnvironmentRetryFacts HostFacts() => new(
        true, true, true, false, true, true, 0,
        [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(45)],
        null, Failed, Failed.AddDays(1));

    [Fact]
    public void Decide_FirstRungIsDueFiveMinutesAfterTheGateEnvironmentFailure()
    {
        var tooEarly = Decide(now: Failed.AddMinutes(4).AddSeconds(59));
        Assert.Equal(GateEnvironmentRetryAction.Wait, tooEarly.Action);
        Assert.Equal("gate-environment-backoff", tooEarly.Reason);
        Assert.Equal(TimeSpan.FromSeconds(1), tooEarly.Wait);
        Assert.Equal(Failed.AddMinutes(5), tooEarly.DueAt);

        var due = Decide(now: Failed.AddMinutes(5));
        Assert.Equal(GateEnvironmentRetryAction.Retry, due.Action);
        Assert.Equal(0, due.AttemptsSpent);
        Assert.Equal(3, due.MaxAttempts);
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 15)]
    [InlineData(2, 45)]
    public void Decide_LadderRungsFollowTheBoundedBackoff(int spent, int minutes)
    {
        var lastAttempt = Failed.AddHours(1);
        var anchor = spent == 0 ? Failed : lastAttempt;

        var waiting = Decide(
            attemptsSpent: spent,
            lastAttemptAt: spent == 0 ? null : lastAttempt,
            now: anchor.AddMinutes(minutes).AddSeconds(-1));
        Assert.Equal(GateEnvironmentRetryAction.Wait, waiting.Action);

        var due = Decide(
            attemptsSpent: spent,
            lastAttemptAt: spent == 0 ? null : lastAttempt,
            now: anchor.AddMinutes(minutes));
        Assert.Equal(GateEnvironmentRetryAction.Retry, due.Action);
        Assert.Equal(spent, due.AttemptsSpent);
    }

    [Fact]
    public void Decide_AfterTheLastRung_Parks()
    {
        var decision = Decide(
            attemptsSpent: 3,
            lastAttemptAt: Failed.AddHours(2),
            now: Failed.AddDays(1));

        Assert.Equal(GateEnvironmentRetryAction.Park, decision.Action);
        Assert.Equal("gate-environment-retry-budget-exhausted", decision.Reason);
        Assert.Equal(3, decision.AttemptsSpent);
        Assert.Null(decision.DueAt);
    }

    [Fact]
    public void Decide_WithoutAPassedReviewForTheDeliverySha_IsIgnored()
    {
        // Replaying an integration reuses a review verdict. Without one there is
        // nothing to reuse, and the replay would integrate unreviewed work.
        var decision = Decide(reviewPassed: false, now: Failed.AddHours(1));

        Assert.Equal(GateEnvironmentRetryAction.Ignore, decision.Action);
        Assert.Equal("no-passed-review-for-delivery-sha", decision.Reason);
    }

    [Theory]
    [InlineData(AcceptedIntegrationFailureCodes.MergeConflict)]
    [InlineData(AcceptedIntegrationFailureCodes.BuildGateFailed)]
    [InlineData(AcceptedIntegrationFailureCodes.IntegrationPushBlocked)]
    public void Decide_ForAnyOtherFailureCode_IsIgnored(string code)
    {
        // Those codes describe the delivery or the push, not the gate host. They
        // have their own owners (rebase recovery, the acceptance rail, the push
        // backstop) and must not also be replayed here.
        var decision = Decide(failureCode: code, now: Failed.AddHours(1));

        Assert.Equal(GateEnvironmentRetryAction.Ignore, decision.Action);
        Assert.Equal("not-a-gate-environment-failure", decision.Reason);
    }

    [Theory]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.Archive)]
    public void Decide_OutsideTheDeliveredReviewLanes_IsIgnored(string state)
    {
        // Completed and Archive belong to the accepted-integration backstop;
        var decision = Decide(state: state, now: Failed.AddHours(1));

        Assert.Equal(GateEnvironmentRetryAction.Ignore, decision.Action);
        Assert.Equal("outside-retry-lanes", decision.Reason);
    }

    [Fact]
    public void Decide_ForACardThatExpectsNoBranch_IsIgnored()
    {
        var task = Task(TaskStates.HumanReview) with { NoBranchExpected = true };
        var decision = DecideFacts(
            task,
            Status(AcceptedIntegrationFailureCodes.GateEnvironmentFailure),
            reviewPassed: true,
            attemptsSpent: 0,
            lastAttemptAt: null,
            failedAt: Failed,
            GateEnvironmentRetryOptions.Default,
            Failed.AddHours(1));

        Assert.Equal(GateEnvironmentRetryAction.Ignore, decision.Action);
        Assert.Equal("no-code-delivery", decision.Reason);
    }

    [Fact]
    public void Decide_WhileAnAcceptanceTransactionIsIntegrating_IsIgnored()
    {
        // The accepted-integration backstop owns a card with phase=integrating.
        // Two owners would run two merges and spend a rung on the other's work.
        var task = Task(TaskStates.HumanReview) with { Phase = LifecyclePhases.Integrating };
        var decision = DecideFacts(
            task,
            Status(AcceptedIntegrationFailureCodes.GateEnvironmentFailure),
            reviewPassed: true,
            attemptsSpent: 0,
            lastAttemptAt: null,
            failedAt: Failed,
            GateEnvironmentRetryOptions.Default,
            Failed.AddHours(1));

        Assert.Equal(GateEnvironmentRetryAction.Ignore, decision.Action);
        Assert.Equal("acceptance-integration-in-flight", decision.Reason);
    }

    [Fact]
    public void Transport_failure_is_owned_by_gate_retry_not_integration_replay()
    {
        var status = Status(AcceptedIntegrationFailureCodes.GateEnvironmentFailure);
        status = status with { Failure = status.Failure! with { Reason = "Remote gate transport failure: ECONNRESET" } };
        var decision = DecideFacts(Task(TaskStates.AutoReview), status,
            reviewPassed: true, attemptsSpent: 0, lastAttemptAt: null, failedAt: Failed,
            GateEnvironmentRetryOptions.Default, Failed.AddHours(1));
        Assert.Equal(GateEnvironmentRetryAction.Ignore, decision.Action);
        Assert.Equal(GateEnvironmentRetryReasons.TransportAwaitsGateHost, decision.Reason);
    }

    [Fact]
    public void Transport_failure_is_a_gate_environment_failure_the_operator_may_replay()
    {
        // AGT-3792 (AGT-3403, 15 November 2026): the retry answered
        // not-a-gate-environment-failure because the ladder's exclusion of
        // transport failures also excluded them from the operator's retry.
        var status = Status(AcceptedIntegrationFailureCodes.GateEnvironmentFailure);
        status = status with
        {
            Failure = status.Failure! with
            {
                Reason = "The build gate blocked the merge into develop: Remote gate transport failure after "
                    + "bounded retries: ssh exited 255: ssh: connect to host 172.30.83.1 port 12222: Connection refused",
            },
        };
        var facts = GateEnvironmentRetryFactsReader.Facts(Task(TaskStates.Escalated), status,
            reviewPassed: true, attemptsSpent: 0, lastAttemptAt: null, failedAt: Failed,
            GateEnvironmentRetryOptions.Default, Failed.AddHours(1));

        Assert.True(facts.IsGateEnvironmentFailure);
        Assert.True(facts.TransportFailure);
        Assert.False(GateEnvironmentRetryFactsReader.IsGateEnvironmentFailure(status));
        Assert.Null(GateEnvironmentRetryPolicy.OperatorReplayRefusal(facts));
        Assert.Equal(GateEnvironmentRetryReasons.NoPassedReview,
            GateEnvironmentRetryPolicy.OperatorReplayRefusal(facts with { ReviewPassed = false }));
    }

    [Fact]
    public void Decide_WhenDisabled_IsIgnored()
    {
        var options = GateEnvironmentRetryOptions.Default with { Enabled = false };
        var decision = DecideFacts(
            Task(TaskStates.HumanReview),
            Status(AcceptedIntegrationFailureCodes.GateEnvironmentFailure),
            reviewPassed: true,
            attemptsSpent: 0,
            lastAttemptAt: null,
            failedAt: Failed,
            options,
            Failed.AddHours(1));

        Assert.Equal(GateEnvironmentRetryAction.Ignore, decision.Action);
        Assert.Equal("gate-environment-retry-disabled", decision.Reason);
    }

    [Fact]
    public void Decide_LegacyEvidenceWithoutATimestamp_IsDueImmediately()
    {
        // A missing anchor must not mean "never retry"; it means the evidence is
        // too old to schedule from.
        var decision = DecideFacts(
            Task(TaskStates.HumanReview),
            Status(AcceptedIntegrationFailureCodes.GateEnvironmentFailure),
            reviewPassed: true,
            attemptsSpent: 0,
            lastAttemptAt: null,
            failedAt: null,
            GateEnvironmentRetryOptions.Default,
            Failed);

        Assert.Equal(GateEnvironmentRetryAction.Retry, decision.Action);
        Assert.Equal("gate-environment-retry-due-without-anchor", decision.Reason);
    }

    [Fact]
    public void ParkedReason_NamesTheEnvironmentFailureAndTheCheapRecovery()
    {
        var reason = GateEnvironmentRetryPolicy.ParkedReason(
            3,
            "develop",
            "Tool 'node' version v24.18.0 does not match .nvmrc");

        Assert.Contains("Parked after 3 automatic gate-environment retries", reason, StringComparison.Ordinal);
        Assert.Contains("develop", reason, StringComparison.Ordinal);
        Assert.Contains("Tool 'node' version v24.18.0 does not match .nvmrc", reason, StringComparison.Ordinal);
        Assert.Contains("reusing its passed review", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Options_FromConfiguration_OverridesAndClampsTheLadder()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GateEnvironmentRetry:SweepIntervalSeconds"] = "1",
                ["GateEnvironmentRetry:BackoffMinutes:0"] = "2",
                ["GateEnvironmentRetry:BackoffMinutes:1"] = "99999",
            })
            .Build();

        var options = GateEnvironmentRetryOptions.FromConfiguration(configuration);

        Assert.True(options.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(10), options.SweepInterval);
        Assert.Equal(
            [TimeSpan.FromMinutes(2), TimeSpan.FromHours(24)],
            options.Backoff);
        Assert.Equal(2, options.MaxAttempts);
    }

    [Fact]
    public void Options_WithoutConfiguration_UsesTheDocumentedLadder()
    {
        var options = GateEnvironmentRetryOptions.FromConfiguration(
            new ConfigurationBuilder().Build());

        Assert.Equal(
            [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(45)],
            options.Backoff);
    }

    [Fact]
    public void Passed_review_parked_in_auto_review_uses_the_existing_ladder()
    {
        Assert.Equal(GateEnvironmentRetryAction.Wait, Decide(state: TaskStates.AutoReview).Action);
        Assert.Equal(GateEnvironmentRetryAction.Retry,
            Decide(state: TaskStates.AutoReview, now: Failed.AddMinutes(5)).Action);
        Assert.Equal(GateEnvironmentRetryAction.Park,
            Decide(state: TaskStates.AutoReview, attemptsSpent: 3, now: Failed.AddDays(1)).Action);
        Assert.Equal(GateEnvironmentRetryAction.Ignore,
            Decide(state: TaskStates.AutoReview, reviewPassed: false, now: Failed.AddDays(1)).Action);
    }

    [Fact]
    public void Long_retry_waits_from_its_failure_instead_of_immediately_spending_the_next_rung()
    {
        var finished = Failed.AddHours(1);
        var decision = Decide(attemptsSpent: 1, lastAttemptAt: Failed, failedAt: finished, now: finished);
        Assert.Equal(GateEnvironmentRetryAction.Wait, decision.Action);
        Assert.Equal(TimeSpan.FromMinutes(15), decision.Wait);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void A_gate_the_services_own_stop_interrupted_resumes_without_spending_a_rung(int spent)
    {
        // 2 November 2026: two planned restarts parked cards whose gates they had
        // interrupted. A stop says nothing about the gate host.
        var status = Status(AcceptedIntegrationFailureCodes.GateInterrupted) with
        {
            Failure = new TaskIntegrationFailure
            {
                Code = AcceptedIntegrationFailureCodes.GateInterrupted,
                Reason = "Gate cancelled: shutdown.",
            },
        };
        var result = DecideFacts(Task(TaskStates.AutoReview), status,
            reviewPassed: true, attemptsSpent: spent, lastAttemptAt: null, failedAt: Failed,
            GateEnvironmentRetryOptions.Default, now: Failed.AddHours(1));
        Assert.Equal(GateEnvironmentRetryAction.Retry, result.Action);
        Assert.Equal(0, result.AttemptsSpent);
        Assert.Equal(1, result.MaxAttempts);
    }

    /// <summary>
    /// AGT-4805: AGT-4791 was escalated because another card's runtime asset
    /// push held the develop handoff. A merge that only met that hold waits for
    /// it like a queued delivery: it never spends a rung and never parks.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void A_merge_another_deliverys_handoff_held_off_waits_without_spending_a_rung(int spent)
    {
        var status = Status(AcceptedIntegrationFailureCodes.GateInterrupted) with
        {
            Status = IntegrationStatuses.Pending,
            Failure = new TaskIntegrationFailure
            {
                Code = AcceptedIntegrationFailureCodes.GateInterrupted,
                Reason = MergeIntoDevelopRunner.HandoffHoldReasonPrefix
                    + " the develop ref is held by the integration handoff of owner merge-AGT-4733 (fence 1931).",
            },
        };
        Assert.True(GateEnvironmentRetryFactsReader.IsHandoffHold(status));
        Assert.False(GateEnvironmentRetryFactsReader.IsPersistentHostFailure(status));

        var waiting = DecideFacts(Task(TaskStates.AutoReview), status,
            reviewPassed: true, attemptsSpent: spent, lastAttemptAt: null, failedAt: Failed,
            GateEnvironmentRetryOptions.Default, now: Failed.AddMinutes(1));
        Assert.Equal(GateEnvironmentRetryAction.Wait, waiting.Action);
        var due = DecideFacts(Task(TaskStates.AutoReview), status,
            reviewPassed: true, attemptsSpent: spent, lastAttemptAt: null, failedAt: Failed,
            GateEnvironmentRetryOptions.Default, now: Failed.AddDays(1));
        Assert.Equal(GateEnvironmentRetryAction.Retry, due.Action);
        Assert.Equal(0, due.AttemptsSpent);
    }

    [Fact]
    public void A_crashed_gate_keeps_spending_the_ladder()
    {
        // Startup recovery words a gate whose process vanished without the
        // shutdown cancellation; that is a crash and stays charged.
        var status = Status(AcceptedIntegrationFailureCodes.GateInterrupted) with
        {
            Failure = new TaskIntegrationFailure
            {
                Code = AcceptedIntegrationFailureCodes.GateInterrupted,
                Reason = "Integration gate interrupted on develop.",
            },
        };
        var result = DecideFacts(Task(TaskStates.AutoReview), status,
            reviewPassed: true, attemptsSpent: 3, lastAttemptAt: null, failedAt: Failed,
            GateEnvironmentRetryOptions.Default, now: Failed.AddDays(1));
        Assert.Equal(GateEnvironmentRetryAction.Park, result.Action);
    }

    /// <summary>
    /// AGT-3695: a publication the lane lost is replayed by the same bounded
    /// ladder and the operator's Retry integration; other push refusals are not.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_publication_the_lane_lost_takes_the_ladder_and_other_push_refusals_do_not(
        bool replayAvailable, bool eligible)
    {
        var status = new TaskIntegrationStatus
        {
            Status = IntegrationStatuses.ConflictSkipped,
            IntegrationBranch = "develop",
            Failure = new TaskIntegrationFailure
            {
                Code = AcceptedIntegrationFailureCodes.IntegrationPushBlocked,
                Reason = "Publication stopped.",
                ReplayAvailable = replayAvailable,
            },
        };

        Assert.Equal(eligible, GateEnvironmentRetryFactsReader.IsGateEnvironmentFailure(status));
        Assert.Equal(eligible ? GateEnvironmentRetryAction.Retry : GateEnvironmentRetryAction.Ignore,
            DecideFacts(Task(TaskStates.AutoReview), status, true, 0, null, Failed,
                GateEnvironmentRetryOptions.Default, Failed.AddMinutes(5)).Action);
    }

    [Theory]
    [InlineData("Integration branch 'main' could not be fetched from origin: fatal: could not read Username for 'https://github.com': terminal prompts disabled")]
    [InlineData("Integration branch 'main' could not be fetched from origin: fatal: unable to access 'https://github.com/owner/private.git/': The requested URL returned error: 403")]
    public void A_refused_git_credential_takes_the_bounded_ladder_and_parks_only_when_it_is_spent(string reason)
    {
        var status = new TaskIntegrationStatus
        {
            Status = IntegrationStatuses.Pending,
            IntegrationBranch = "main",
            Failure = new TaskIntegrationFailure
            {
                Code = AcceptedIntegrationFailureCodes.GitCredentialUnavailable,
                Reason = reason,
            },
        };
        Assert.True(GateEnvironmentRetryFactsReader.IsGateEnvironmentFailure(status));

        Assert.Equal(GateEnvironmentRetryAction.Wait, DecideFacts(Task(TaskStates.AutoReview), status,
            true, 0, null, Failed, GateEnvironmentRetryOptions.Default, Failed).Action);
        Assert.Equal(GateEnvironmentRetryAction.Retry, DecideFacts(Task(TaskStates.AutoReview), status,
            true, 0, null, Failed, GateEnvironmentRetryOptions.Default, Failed.AddMinutes(5)).Action);
        Assert.Equal(GateEnvironmentRetryAction.Park, DecideFacts(Task(TaskStates.AutoReview), status,
            true, 3, null, Failed, GateEnvironmentRetryOptions.Default, Failed.AddDays(1)).Action);
    }

    private static GateEnvironmentRetryDecision Decide(
        string state = TaskStates.HumanReview,
        string failureCode = AcceptedIntegrationFailureCodes.GateEnvironmentFailure,
        bool reviewPassed = true,
        int attemptsSpent = 0,
        DateTimeOffset? lastAttemptAt = null,
        DateTimeOffset? failedAt = null,
        DateTimeOffset? now = null)
        => DecideFacts(
            Task(state),
            Status(failureCode),
            reviewPassed,
            attemptsSpent,
            lastAttemptAt,
            failedAt ?? Failed,
            GateEnvironmentRetryOptions.Default,
            now ?? Failed);

    private static TaskInfo Task(string state) => new()
    {
        Id = "gate-environment",
        Key = "AGT-2811",
        TaskKey = "fixture::gate-environment",
        State = state,
        Mode = TaskModes.Coding,
        ProjectName = "Fixture",
    };

    private static TaskIntegrationStatus Status(string failureCode) => new()
    {
        // CAC-18 keeps a gate environment failure Pending, never conflict-skipped.
        Status = failureCode == AcceptedIntegrationFailureCodes.GateEnvironmentFailure
            ? IntegrationStatuses.Pending
            : IntegrationStatuses.ConflictSkipped,
        IntegrationBranch = "develop",
        Failure = new TaskIntegrationFailure { Code = failureCode },
    };

    private static GateEnvironmentRetryDecision DecideFacts(
        TaskInfo task,
        TaskIntegrationStatus? status,
        bool reviewPassed,
        int attemptsSpent,
        DateTimeOffset? lastAttemptAt,
        DateTimeOffset? failedAt,
        GateEnvironmentRetryOptions options,
        DateTimeOffset now)
        => GateEnvironmentRetryPolicy.Decide(GateEnvironmentRetryFactsReader.Facts(
            task, status, reviewPassed, attemptsSpent, lastAttemptAt, failedAt, options, now));
}
