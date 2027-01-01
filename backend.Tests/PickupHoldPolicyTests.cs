using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2818 - direct matrix over <see cref="PickupHoldPolicy"/>. The policy is
/// the sentence a card in a pickup lane gets to say about itself, so every
/// mechanism the runner admission gate can skip on has a row here, including the
/// precedence between them: the check order mirrors
/// <c>ProjectRunner.IsReadyPickupCandidate</c>, and a card held by two things at
/// once must name the one that actually decided the skip.
/// </summary>
public class PickupHoldPolicyTests
{
    private static readonly DateTime Now = new(2026, 9, 14, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MonthAgo = Now.AddDays(-34);

    [Theory]
    [InlineData("local", false, false, TaskModes.Coding, true)]
    [InlineData("local", false, false, TaskModes.Research, false)]
    [InlineData("local", false, true, TaskModes.Research, true)]
    [InlineData("local", false, true, TaskModes.Planning, true)]
    [InlineData("remote-01", false, true, TaskModes.Coding, false)]
    [InlineData("local", true, false, TaskModes.Coding, false)]
    public void PlacementHold_MatchesLocalCodingAdmission(
        string location, bool admitted, bool networked, string mode, bool expectedHold)
    {
        var card = Card() with { Mode = mode };
        var hold = PickupHoldPolicy.Evaluate(new PickupHoldFacts(
            card, null, false, null, null, Now, location, admitted, "remote-01", networked));

        Assert.Equal(expectedHold, hold is not null);
        if (!expectedHold) return;
        Assert.Equal(PickupHoldMechanisms.ExecutionPlacement, hold!.Mechanism);
        Assert.Equal(PickupHoldClassifications.Unsatisfiable, hold.Classification);
        Assert.Contains("app", hold.Reason);
        Assert.Contains("local", hold.Reason);
        Assert.Equal(PickupHoldResolutionKinds.RouteToRemoteRunner, Assert.Single(hold.Resolutions).Kind);
        Assert.DoesNotContain("/api/", hold.Resolutions[0].Detail);
        Assert.Equal("remote-01", hold.Resolutions[0].TargetKey);
        Assert.Contains("Project Settings", hold.Resolutions[0].Detail);
        Assert.Equal(RemedyAction.Setting(ProjectSettingKeys.ExecutionRunner, "app"), hold.Resolutions[0].Action);
    }

    [Fact]
    public void PickupEligibleCard_IsNotHeld()
    {
        Assert.Null(Evaluate(Card()));
    }

    [Fact]
    public void OperatorPark_HoldsTheCardInReadyFromThePark_AheadOfARecordedRefusal()
    {
        // AGT-4782: the park, not an older refusal, is what keeps the card out of dispatch.
        var parkedAt = Now.AddHours(-2);
        var card = Card() with { OperatorPark = new OperatorPark
            { Reason = "Hold until AGT-4774 lands.", ParkedAt = parkedAt, ParkedBy = "service-account:operator" } };
        var hold = Evaluate(card, rejection: new RemoteDispatchRejection { Code = "capability-mismatch", RejectedAtUtc = Now });

        Assert.NotNull(hold);
        Assert.Equal(PickupHoldMechanisms.OperatorPark, hold!.Mechanism);
        Assert.Contains("Hold until AGT-4774 lands.", hold.Reason);
        Assert.Contains("service-account:operator", hold.Reason);
        Assert.Equal(parkedAt, hold.SinceUtc);
        Assert.False(hold.Unsatisfiable);
        Assert.Null(Evaluate(card with { State = TaskStates.Backlog }));
    }

    [Fact]
    public void GoalPaused_HoldsTheCardWithTheGoalKey_AheadOfARecordedRefusal()
    {
        // AGT-5281: the decision library refused the card because its Outcome is paused.
        var pausedAt = new DateTimeOffset(Now.AddHours(-3));
        var card = Card() with { Goal = new TaskGoalLink("AGT-G7") };
        var held = AgentStudio.OrchestrationDecisions.GoalPausePickupPolicy.Decide(new(
            card.Key!, card.Goal.Key, true, [new("AGT-G7", pausedAt, new DateOnly(2027, 1, 15))]));
        var hold = PickupHoldPolicy.Evaluate(new PickupHoldFacts(
            card, null, false, null, new RemoteDispatchRejection { Code = "capability-mismatch", RejectedAtUtc = Now },
            Now, GoalPickup: held));

        Assert.NotNull(hold);
        Assert.Equal(PickupHoldMechanisms.GoalPaused, hold!.Mechanism);
        Assert.Equal("goal-paused", hold.Mechanism);
        Assert.Contains("AGT-G7", hold.Reason);
        Assert.Contains("paused", hold.Reason);
        Assert.Contains("2027-01-15", hold.Reason);
        Assert.Equal(pausedAt.UtcDateTime, hold.SinceUtc);
        Assert.False(hold.Unsatisfiable);

        // A card that reached Ready after the pause is dated from its lane entry.
        var later = Card(enteredLaneAt: Now.AddHours(-1)) with { Goal = card.Goal };
        Assert.Equal(Now.AddHours(-1), PickupHoldPolicy.Evaluate(
            new PickupHoldFacts(later, null, false, null, null, Now, GoalPickup: held))!.SinceUtc);

        // An admitting decision leaves the card unheld.
        var resumed = AgentStudio.OrchestrationDecisions.GoalPausePickupPolicy.Decide(new(card.Key!, "AGT-G7", true, []));
        Assert.Null(PickupHoldPolicy.Evaluate(new PickupHoldFacts(card, null, false, null, null, Now, GoalPickup: resumed)));
    }

    [Fact]
    public void MissingHostCapabilityHasItsOwnHoldClassificationAndNamesTheKey()
    {
        var hold = Evaluate(Card(), rejection: new RemoteDispatchRejection
        {
            Code = "host-capability-missing",
            RunnerId = "runner-1",
            RunnerName = "agent-runner-01",
            Reason = "Host capability missing on agent-runner-01: model-acceptance:codex:gpt-6-sol.",
            RejectedAtUtc = Now.AddMinutes(-12),
        });
        Assert.Equal(PickupHoldMechanisms.HostCapabilityMissing, hold!.Mechanism);
        Assert.Contains("agent-runner-01", hold.Reason);
        Assert.Contains("model-acceptance:codex:gpt-6-sol", hold.Reason);
        Assert.DoesNotContain("reset", hold.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HostModelUnavailable_NamesTheHostCapabilityHold()
    {
        var hold = Evaluate(Card(), rejection: new RemoteDispatchRejection
        {
            Code = "host-model-unavailable",
            RunnerId = "runner-1",
            RunnerName = "agent-runner-01",
            Reason = "Host model unavailable on agent-runner-01: model-acceptance:claude:claude-opus-5.",
            RejectedAtUtc = Now.AddMinutes(-9),
        });
        Assert.Equal(PickupHoldMechanisms.HostCapabilityMissing, hold!.Mechanism);
        Assert.Contains("model-acceptance:claude:claude-opus-5", hold.Reason);
    }

    [Fact]
    public void CardOutsideAPickupLane_IsNotHeld()
    {
        // 3-progress has been picked up; "queued but unpickable" is not a state
        // it can be in, and claiming one there would contradict the lane.
        Assert.Null(Evaluate(Card(state: TaskStates.Progress)));
        Assert.Null(Evaluate(Card(state: TaskStates.HumanReview)));
        Assert.Null(Evaluate(Card(state: TaskStates.Backlog)));
    }

    // Case 1 of the reported incident: AGT-2373 waiting on an archived AGT-2372.
    [Fact]
    public void ArchivedReleaseGate_IsADependencyGateHold_ThatCanNeverOpen()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(Item(
            key: "AGT-2372",
            fulfilled: false,
            releaseGate: true,
            waitingForRelease: true,
            unsatisfiable: true,
            unsatisfiableReason: WaitsOnEvaluator.ArchivedGateReason("AGT-2372"))));

        Assert.NotNull(hold);
        Assert.Equal(PickupHoldMechanisms.DependencyGate, hold!.Mechanism);
        Assert.True(hold.Unsatisfiable);
        Assert.Contains("AGT-2372", hold.Reason, StringComparison.Ordinal);
        Assert.Contains("archived", hold.Reason, StringComparison.OrdinalIgnoreCase);
        // The hold is as old as the lane stay, which is the number the operator
        // was missing: a month of standstill read as "queued".
        Assert.Equal(MonthAgo, hold.SinceUtc);
        Assert.Equal(34 * 86400, hold.HeldForSeconds);

        // Exactly the three explicit decisions, offered and never taken automatically.
        Assert.Equal(PickupHoldClassifications.Unsatisfiable, hold.Classification);
        Assert.Equal(
            new[] { PickupHoldResolutionKinds.DropDependency, PickupHoldResolutionKinds.RepointDependency, PickupHoldResolutionKinds.ArchiveWaitingCard },
            hold.Resolutions.Select(resolution => resolution.Kind).ToArray());
        Assert.All(hold.Resolutions, resolution => Assert.Equal("AGT-2372", resolution.TargetKey));
    }

    [Fact]
    public void CompletedButUnreleasedGate_IsAWait_NotAConfigurationError()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(Item(
            key: "LIB-1", fulfilled: false, releaseGate: true, waitingForRelease: true)));

        Assert.NotNull(hold);
        Assert.Equal(PickupHoldMechanisms.DependencyGate, hold!.Mechanism);
        Assert.False(hold.Unsatisfiable);
        Assert.Contains("no explicit release", hold.Reason, StringComparison.Ordinal);
        Assert.Equal(
            new[] { PickupHoldResolutionKinds.ReleaseTarget, PickupHoldResolutionKinds.DropReleaseGate },
            hold.Resolutions.Select(resolution => resolution.Kind).ToArray());
    }

    [Fact]
    public void OpenTarget_NamesTheTargetLane_AndSaysTheGateOpensByItself()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(Item(
            key: "LIB-1", fulfilled: false, targetState: TaskStates.Progress)));

        Assert.NotNull(hold);
        Assert.False(hold!.Unsatisfiable);
        Assert.Equal(PickupHoldClassifications.SatisfiableSoon, hold.Classification);
        Assert.Contains(TaskStates.Progress, hold.Reason, StringComparison.Ordinal);
        Assert.Equal(
            PickupHoldResolutionKinds.AwaitTarget,
            Assert.Single(hold.Resolutions).Kind);
    }

    [Fact]
    public void ReadyHold_NamesTheSelectedDependencyRule()
    {
        var delivery = Evaluate(Card(), waitsOn: WaitsOn(Item(
            key: "LIB-1", fulfilled: false, targetState: TaskStates.HumanReview)));
        var completion = Evaluate(Card(), waitsOn: WaitsOn(Item(
            key: "LIB-2", fulfilled: false, targetState: TaskStates.HumanReview,
            requiresCompletion: true)));

        Assert.Contains("current delivery is integrated", delivery!.Reason, StringComparison.Ordinal);
        Assert.Contains("requires predecessor completion", completion!.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownTarget_SaysTheKeyDoesNotExist()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(Item(key: "GHOST-9", fulfilled: false, resolved: false)));

        Assert.NotNull(hold);
        Assert.Contains("does not exist", hold!.Reason, StringComparison.Ordinal);
        Assert.Equal(PickupHoldClassifications.Unsatisfiable, hold.Classification);
        Assert.Equal(3, hold.Resolutions.Count);
    }

    [Fact]
    public void EscalatedPrerequisite_IsStalled()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(Item(
            key: "AGT-2736", fulfilled: false, targetState: TaskStates.Escalated)));

        Assert.Equal(PickupHoldClassifications.Stalled, hold!.Classification);
        Assert.Contains("AGT-2736", hold.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AutoReviewWithoutActiveAttemptPastTimeout_IsStalled()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(Item(
            key: "AGT-2803", fulfilled: false, targetState: TaskStates.AutoReview,
            targetEnteredLaneAt: Now.AddHours(-2), targetHasActiveReviewAttempt: false)));

        Assert.Equal(PickupHoldClassifications.Stalled, hold!.Classification);
    }

    [Fact]
    public void AutoReviewWithActiveAttempt_IsSatisfiableSoon()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(Item(
            key: "AGT-2803", fulfilled: false, targetState: TaskStates.AutoReview,
            targetEnteredLaneAt: Now.AddHours(-2), targetHasActiveReviewAttempt: true)));

        Assert.Equal(PickupHoldClassifications.SatisfiableSoon, hold!.Classification);
    }

    [Fact]
    public void RunningAndArchivedDependencies_UseUnsatisfiableArchivedTarget()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(
            Item(key: "RUN-1", fulfilled: false, targetState: TaskStates.Progress),
            Item(
                key: "ARCH-1", fulfilled: false, releaseGate: true,
                waitingForRelease: true, unsatisfiable: true,
                unsatisfiableReason: WaitsOnEvaluator.ArchivedGateReason("ARCH-1"))));

        Assert.Equal(PickupHoldClassifications.Unsatisfiable, hold!.Classification);
        Assert.True(hold.Unsatisfiable);
        Assert.Equal("ARCH-1", hold.AttentionTargetKey);
        Assert.Contains("ARCH-1", hold.Reason, StringComparison.Ordinal);
        Assert.Contains("RUN-1 (satisfiable-soon)", hold.Reason, StringComparison.Ordinal);
        Assert.All(hold.Resolutions, resolution => Assert.Equal("ARCH-1", resolution.TargetKey));
    }

    [Fact]
    public void ActiveReviewAndEscalatedDependencies_UseStalledEscalatedTarget()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(
            Item(
                key: "REVIEW-1", fulfilled: false, targetState: TaskStates.AutoReview,
                targetEnteredLaneAt: Now.AddHours(-2), targetHasActiveReviewAttempt: true),
            Item(key: "ESC-1", fulfilled: false, targetState: TaskStates.Escalated)));

        Assert.Equal(PickupHoldClassifications.Stalled, hold!.Classification);
        Assert.False(hold.Unsatisfiable);
        Assert.Equal("ESC-1", hold.AttentionTargetKey);
        Assert.Contains("ESC-1", hold.Reason, StringComparison.Ordinal);
        Assert.Contains("REVIEW-1 (satisfiable-soon)", hold.Reason, StringComparison.Ordinal);
        Assert.Contains("ESC-1", hold.AttentionReason, StringComparison.Ordinal);
    }

    [Fact]
    public void AllSatisfiableDependencies_RemainSatisfiableSoonAndListTheOthers()
    {
        var hold = Evaluate(Card(), waitsOn: WaitsOn(
            Item(key: "RUN-2", fulfilled: false, targetState: TaskStates.Progress),
            Item(
                key: "REVIEW-2", fulfilled: false, targetState: TaskStates.AutoReview,
                targetEnteredLaneAt: Now.AddHours(-2), targetHasActiveReviewAttempt: true)));

        Assert.Equal(PickupHoldClassifications.SatisfiableSoon, hold!.Classification);
        Assert.False(hold.Unsatisfiable);
        Assert.Equal("REVIEW-2", hold.AttentionTargetKey);
        Assert.Contains("RUN-2 (satisfiable-soon)", hold.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DependencyClassification_DoesNotDependOnWaitsOnOrder()
    {
        var running = Item(key: "RUN-1", fulfilled: false, targetState: TaskStates.Progress);
        var archived = Item(
            key: "ARCH-1", fulfilled: false, releaseGate: true,
            waitingForRelease: true, unsatisfiable: true,
            unsatisfiableReason: WaitsOnEvaluator.ArchivedGateReason("ARCH-1"));

        var forward = Evaluate(Card(), waitsOn: WaitsOn(running, archived));
        var reverse = Evaluate(Card(), waitsOn: WaitsOn(archived, running));

        Assert.Equal(forward!.Classification, reverse!.Classification);
        Assert.Equal(forward.AttentionTargetKey, reverse.AttentionTargetKey);
        Assert.Equal(forward.Reason, reverse.Reason);
        Assert.Equal(forward.Resolutions, reverse.Resolutions);
    }

    [Fact]
    public void DependencyCycle_OffersExactlyItsThreeEdges_AndKeepsUnrelatedDecisionSeparate()
    {
        var unrelated = Item(
            key: "ARCH-9", fulfilled: false, releaseGate: true,
            waitingForRelease: true, unsatisfiable: true,
            unsatisfiableReason: WaitsOnEvaluator.ArchivedGateReason("ARCH-9"));
        var status = new WaitsOnStatus
        {
            Items = [Item(key: "APP-2", fulfilled: false), unrelated],
            Blocked = true,
            CycleDetected = true,
            CyclePath = ["APP-1", "APP-2", "APP-3", "APP-1"],
            UnsatisfiableGate = true,
        };

        var hold = Evaluate(Card(), waitsOn: status);

        Assert.NotNull(hold);
        Assert.Equal(PickupHoldMechanisms.DependencyGate, hold!.Mechanism);
        Assert.True(hold.Unsatisfiable);
        Assert.Contains("cycle", hold.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            new[]
            {
                PickupHoldResolutionKinds.DropCycleEdge,
                PickupHoldResolutionKinds.DropCycleEdge,
                PickupHoldResolutionKinds.DropCycleEdge,
            },
            hold.Resolutions.Select(resolution => resolution.Kind).ToArray());
        Assert.Equal(
            new[] { "APP-1->APP-2", "APP-2->APP-3", "APP-3->APP-1" },
            hold.Resolutions.Select(resolution => $"{resolution.SourceKey}->{resolution.TargetKey}").ToArray());
        Assert.DoesNotContain(hold.Resolutions, resolution => resolution.TargetKey == "ARCH-9");

        var afterCycleBreak = Evaluate(Card(), waitsOn: status with
        {
            CycleDetected = false,
            CyclePath = [],
        });

        Assert.Equal(PickupHoldClassifications.Unsatisfiable, afterCycleBreak!.Classification);
        Assert.Contains("ARCH-9", afterCycleBreak.Reason, StringComparison.Ordinal);
        Assert.All(afterCycleBreak.Resolutions, resolution => Assert.Equal("ARCH-9", resolution.TargetKey));
    }

    [Fact]
    public void FulfilledDependencies_DoNotHoldTheCard()
    {
        var status = new WaitsOnStatus { Items = [Item(key: "LIB-1", fulfilled: true)], Blocked = false };

        Assert.Null(Evaluate(Card(), waitsOn: status));
    }

    // Case 2 of the reported incident: AGT-2738 refused by agent-runner-01.
    [Fact]
    public void DispatchRejection_NamesRunnerCodeReasonAndWhen()
    {
        var rejectedAt = new DateTime(2026, 9, 6, 19, 47, 45, DateTimeKind.Utc);
        var hold = Evaluate(Card(), rejection: new RemoteDispatchRejection
        {
            Code = "capability-mismatch",
            RunnerId = "agent-runner-01",
            RunnerName = "agent-runner-01",
            Reason = "Required capability 'task-server:connectivity' is advertised as unavailable.",
            RejectedAtUtc = rejectedAt,
        });

        Assert.NotNull(hold);
        Assert.Equal(PickupHoldMechanisms.DispatchRejection, hold!.Mechanism);
        Assert.False(hold.Unsatisfiable);
        Assert.Contains("agent-runner-01", hold.Reason, StringComparison.Ordinal);
        Assert.Contains("capability-mismatch", hold.Reason, StringComparison.Ordinal);
        Assert.Contains("task-server:connectivity", hold.Reason, StringComparison.Ordinal);
        // The hold is dated from the refusal, not from the lane entry: that is
        // the moment the card stopped being pickable.
        Assert.Equal(rejectedAt, hold.SinceUtc);
        Assert.Equal(
            new[] { PickupHoldResolutionKinds.RestoreRunnerCapability, PickupHoldResolutionKinds.RetryDispatch },
            hold.Resolutions.Select(resolution => resolution.Kind).ToArray());
    }

    // AGT-4692: a quota-admission skip is a wait for the provider quota, not a
    // refusal that asks the operator to restore a runner capability.
    [Fact]
    public void QuotaAdmissionSkip_IsAQuotaWaitNamingTheProvider()
    {
        var rejectedAt = new DateTime(2026, 12, 1, 18, 56, 0, DateTimeKind.Utc);
        var hold = Evaluate(Card(), rejection: new RemoteDispatchRejection
        {
            Code = RemoteDispatchRejection.QuotaAdmissionCode,
            RunnerId = "runner_d9a38223",
            RunnerName = "runner_d9a38223",
            Reason = "waiting: no accepted fallback on the claiming host (codex Weekly projected to reach the 99% cap before reset (now 39%))",
            RejectedAtUtc = rejectedAt,
            QuotaCliType = "codex",
            QuotaWindow = "Weekly",
        });

        Assert.NotNull(hold);
        Assert.Equal(PickupHoldMechanisms.QuotaWait, hold!.Mechanism);
        Assert.False(hold.Unsatisfiable);
        Assert.StartsWith("Waiting for Codex quota (Weekly): runner runner_d9a38223", hold.Reason, StringComparison.Ordinal);
        Assert.Contains("keeps its queue position", hold.Reason, StringComparison.Ordinal);
        Assert.Equal(rejectedAt, hold.SinceUtc);
        Assert.Equal(new[] { PickupHoldResolutionKinds.RetryDispatch },
            hold.Resolutions.Select(resolution => resolution.Kind).ToArray());
    }

    // AGT-5481: a busy sign-in is a wait with its own text, not a refusal to repair.
    [Theory]
    [InlineData(RemoteDispatchRejection.CodexSignInBusyCode)]
    [InlineData(RemoteDispatchRejection.CodexSignInRequiredCode)]
    public void SignInSkip_IsAWaitWithTheRecordedReason(string code)
    {
        var hold = Evaluate(Card(), rejection: new RemoteDispatchRejection
        {
            Code = code,
            RunnerName = "r1",
            Reason = "All places for Codex sign-ins on the connected hosts are in use.",
            RejectedAtUtc = Now,
        });

        Assert.Equal(PickupHoldMechanisms.SignInWait, hold!.Mechanism);
        Assert.Equal("All places for Codex sign-ins on the connected hosts are in use.", hold.Reason);
        Assert.False(hold.Unsatisfiable);
        Assert.Empty(hold.Resolutions);
    }

    // AGT-3840: "Open Execution Hosts" led to a list that showed the refusing
    // host Online without the capability it lacked. The way out names both.
    [Fact]
    public void CapabilityRefusal_WayOut_OpensTheRefusingHostAndItsCapability()
    {
        var hold = Evaluate(Card(), rejection: new RemoteDispatchRejection
        {
            Code = "capability-mismatch",
            RunnerId = "kori-review-01-runner",
            RunnerName = "kori-review-01",
            Reason = "Required capability 'provider-auth:codex' is held for indeterminate.",
            RejectedAtUtc = Now.AddMinutes(-20),
            Capability = "provider-auth:codex",
        });

        var restore = Assert.Single(hold!.Resolutions,
            resolution => resolution.Kind == PickupHoldResolutionKinds.RestoreRunnerCapability);
        Assert.Equal(RemedyActionKinds.Route, restore.Action!.Kind);
        Assert.Equal(RemedyRoutes.ExecutionHosts, restore.Action.Target);
        Assert.Equal("kori-review-01-runner", restore.Action.HostId);
        Assert.Equal("provider-auth:codex", restore.Action.Capability);
    }

    [Fact]
    public void Limited_dispatch_hold_preserves_reset_and_run_evidence()
    {
        var hold = Evaluate(Card(), rejection: new RemoteDispatchRejection
        {
            Code = "capability-mismatch",
            RunnerName = "agent-runner-01",
            Reason = "Required capability 'provider-auth:claude' is limited until 12:40 UTC " +
                     "(evidence: run run-2870, 'usage limit reached; resets at 12:40').",
            RejectedAtUtc = new DateTime(2026, 9, 18, 10, 6, 0, DateTimeKind.Utc),
        });

        Assert.Contains("limited until 12:40 UTC", hold!.Reason, StringComparison.Ordinal);
        Assert.Contains("evidence: run run-2870", hold.Reason, StringComparison.Ordinal);
        Assert.Contains("usage limit reached", hold.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Capability_mismatch_requests_only_named_provider_auth_reprobe()
    {
        var requested = LeaseEndpoints.ProviderAuthReprobeRequest(
            eligible: false,
            ["executor:coding", "provider-auth:claude", "provider-auth:claude"]);

        Assert.Equal(["provider-auth:claude"], requested);
        Assert.Null(LeaseEndpoints.ProviderAuthReprobeRequest(
            eligible: true,
            ["provider-auth:claude"]));
    }

    [Fact]
    public void DependencyGate_OutranksAStaleDispatchRejection()
    {
        // A card the local gate already refuses was never offered to a runner,
        // so a leftover refusal must not claim to be what is holding it.
        var hold = Evaluate(
            Card(),
            waitsOn: WaitsOn(Item(key: "LIB-1", fulfilled: false, targetState: TaskStates.Ready)),
            rejection: new RemoteDispatchRejection { Code = "capability-mismatch", RunnerName = "r1" });

        Assert.Equal(PickupHoldMechanisms.DependencyGate, hold!.Mechanism);
    }

    [Fact]
    public void HumanAgent_IsAPickupPolicyHold()
    {
        var hold = Evaluate(Card(agent: AgentTypes.Human));

        Assert.Equal(PickupHoldMechanisms.PickupPolicy, hold!.Mechanism);
        Assert.Contains("human", hold.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PickupHoldResolutionKinds.AssignAgent, Assert.Single(hold.Resolutions).Kind);
    }

    [Fact]
    public void HumanDecisionMarker_IsAPickupPolicyHold()
    {
        var hold = Evaluate(Card(id: TaskSlugs.HumanDecisionNeededPrefix + "pick-a-column"));

        Assert.Equal(PickupHoldMechanisms.PickupPolicy, hold!.Mechanism);
        Assert.Equal(PickupHoldResolutionKinds.DecideEscalation, Assert.Single(hold.Resolutions).Kind);
    }

    [Fact]
    public void FixtureCard_IsAPickupPolicyHold_WithNoWayOutToOffer()
    {
        var hold = Evaluate(Card(fixture: true));

        Assert.Equal(PickupHoldMechanisms.PickupPolicy, hold!.Mechanism);
        Assert.Empty(hold.Resolutions);
    }

    [Fact]
    public void IntakeEnabledAndNotPassed_IsAPickupPolicyHold()
    {
        var hold = Evaluate(Card(phase: "intake-blocked"), intakeEnabled: true);

        Assert.Equal(PickupHoldMechanisms.PickupPolicy, hold!.Mechanism);
        Assert.Contains("intake", hold.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("intake-blocked", hold.Reason, StringComparison.Ordinal);
        Assert.Equal(PickupHoldResolutionKinds.PassIntake, Assert.Single(hold.Resolutions).Kind);
    }

    [Fact]
    public void IntakePassed_DoesNotHoldTheCard()
    {
        Assert.Null(Evaluate(Card(phase: LifecyclePhases.IntakePassed), intakeEnabled: true));
    }

    [Fact]
    public void IntakeDisabled_DoesNotHoldAnUnpassedCard()
    {
        Assert.Null(Evaluate(Card(phase: "human-ready"), intakeEnabled: false));
    }

    [Fact]
    public void ArmedCrashBackoff_IsACooldownHold_ThatExpiresByItself()
    {
        var hold = Evaluate(Card(), crashBackoffUntil: Now.AddMinutes(4));

        Assert.Equal(PickupHoldMechanisms.CrashBackoff, hold!.Mechanism);
        Assert.False(hold.Unsatisfiable);
        Assert.Equal(PickupHoldResolutionKinds.WaitOutBackoff, Assert.Single(hold.Resolutions).Kind);
    }

    [Fact]
    public void ExpiredCrashBackoff_DoesNotHoldTheCard()
    {
        Assert.Null(Evaluate(Card(), crashBackoffUntil: Now.AddMinutes(-1)));
    }

    [Fact]
    public void HoldAge_FallsBackToCreationWhenTheLaneStampIsMissing()
    {
        // Legacy cards that predate enteredLaneAt must still age visibly rather
        // than reporting a hold that started at the Unix epoch.
        var card = Card(enteredLaneAt: DateTime.MinValue) with { CreatedAt = Now.AddDays(-3) };

        var hold = Evaluate(card, waitsOn: WaitsOn(Item(key: "LIB-1", fulfilled: false)));

        Assert.Equal(3 * 86400, hold!.HeldForSeconds);
    }

    [Fact]
    public void MissingRunnerBinding_HoldsTheCard_AheadOfAnOlderRefusal_AndSaysTheSameEverywhere()
    {
        var card = Card() with
        {
            RemoteDispatchRejection = new RemoteDispatchRejection
            {
                Code = "host-disk-pressure", Reason = "disk pressure on the run host", RejectedAtUtc = Now.AddHours(-1),
            },
            LiveStatus = new TaskLiveStatus { Queue = new TaskLiveQueue { Kind = "runner", Position = 1 } },
        };

        var hold = Evaluate(card, rejection: card.RemoteDispatchRejection, binding: Binding);
        var shown = AgentStudio.Tasks.CardWaitingReason.Attach(card with { PickupHold = hold });

        Assert.Equal(PickupHoldMechanisms.RunnerProjectBinding, hold!.Mechanism);
        Assert.True(hold.Unsatisfiable);
        Assert.Equal(MonthAgo, hold.SinceUtc);
        Assert.Equal(Binding.Reason, hold.Reason);
        Assert.Equal(hold.Reason, shown.WaitingReason);
        Assert.Equal((hold.Mechanism, hold.Reason), (shown.LiveStatus!.Queue!.ReasonCode, shown.LiveStatus.Queue.Reason));
    }

    [Fact]
    public void MissingRunnerBinding_DoesNotHideAnOpenDependency()
        => Assert.Equal(PickupHoldMechanisms.DependencyGate,
            Evaluate(Card(), waitsOn: WaitsOn(Item(key: "LIB-1", fulfilled: false)), binding: Binding)!.Mechanism);

    /// <summary>
    /// AGT-3580: every way out the policy can emit carries the typed action the
    /// UI renders as a button or a link, and no detail is an HTTP request. The
    /// expected map pins kind to action, so a new kind needs a deliberate entry.
    /// </summary>
    [Fact]
    public void EveryResolutionKind_CarriesItsTypedAction_AndNoHttpDetail()
    {
        var rejection = new RemoteDispatchRejection
        {
            Code = "capability-mismatch", RunnerId = "runner-1", RunnerName = "agent-runner-01",
            Reason = "missing", RejectedAtUtc = Now.AddHours(-1),
        };
        var holds = new[]
        {
            Evaluate(Card(agent: AgentTypes.Human)),
            Evaluate(Card(id: TaskSlugs.HumanDecisionNeededPrefix + "pick")),
            Evaluate(Card(), crashBackoffUntil: Now.AddMinutes(4)),
            Evaluate(Card(phase: "intake-blocked"), intakeEnabled: true),
            Evaluate(Card(), waitsOn: WaitsOn(Item(key: "ARCH-9", fulfilled: false, releaseGate: true,
                waitingForRelease: true, unsatisfiable: true))),
            Evaluate(Card(), waitsOn: WaitsOn(Item(key: "LIB-2", fulfilled: false, releaseGate: true,
                waitingForRelease: true, targetState: TaskStates.Completed))),
            Evaluate(Card(), waitsOn: WaitsOn(Item(key: "LIB-1", fulfilled: false, targetState: TaskStates.Progress))),
            Evaluate(Card(), waitsOn: new WaitsOnStatus
            {
                Items = [Item(key: "APP-2", fulfilled: false)], Blocked = true,
                CycleDetected = true, CyclePath = ["APP-1", "APP-2", "APP-1"],
            }),
            Evaluate(Card(), rejection: rejection),
            PickupHoldPolicy.Evaluate(new PickupHoldFacts(
                Card(), null, false, null, null, Now, ExecutionLocations.Local, false, "remote-01", true)),
            Evaluate(Card(), binding: Binding),
        };
        var resolutions = holds.SelectMany(hold => hold!.Resolutions).ToArray();
        var expected = new Dictionary<string, RemedyAction>
        {
            [PickupHoldResolutionKinds.AssignAgent] = RemedyAction.Api(RemedyApiActions.SetCliType, "app"),
            [PickupHoldResolutionKinds.DecideEscalation] = RemedyAction.Api(RemedyApiActions.MoveToEscalated, "app"),
            [PickupHoldResolutionKinds.WaitOutBackoff] = RemedyAction.Api(RemedyApiActions.StartRun, "app"),
            [PickupHoldResolutionKinds.PassIntake] = RemedyAction.Api(RemedyApiActions.RunIntake, "app"),
            [PickupHoldResolutionKinds.DropDependency] = RemedyAction.Api(RemedyApiActions.EditWaitsOn, "app"),
            [PickupHoldResolutionKinds.RepointDependency] = RemedyAction.Api(RemedyApiActions.EditWaitsOn, "app"),
            [PickupHoldResolutionKinds.ArchiveWaitingCard] = RemedyAction.Api(RemedyApiActions.ArchiveTask, "app"),
            [PickupHoldResolutionKinds.ReleaseTarget] = RemedyAction.Api(RemedyApiActions.ReleaseTask, "app", "LIB-2"),
            [PickupHoldResolutionKinds.DropReleaseGate] = RemedyAction.Api(RemedyApiActions.EditWaitsOn, "app"),
            [PickupHoldResolutionKinds.AwaitTarget] = RemedyAction.Route(RemedyRoutes.Task, "app", "LIB-1"),
            // The cycle edge's own source; the per-edge key is checked below.
            [PickupHoldResolutionKinds.DropCycleEdge] = RemedyAction.Api(RemedyApiActions.EditWaitsOn, "app"),
            [PickupHoldResolutionKinds.RestoreRunnerCapability] = RemedyAction.ExecutionHost("runner-1", null, "app"),
            [PickupHoldResolutionKinds.RetryDispatch] = RemedyAction.Api(RemedyApiActions.ClearDispatchRejection, "app"),
            [PickupHoldResolutionKinds.RouteToRemoteRunner] = RemedyAction.Setting(ProjectSettingKeys.ExecutionRunner, "app"),
            [PickupHoldResolutionKinds.AllowRunnerProject] = RemedyAction.RunnerAccess("runner-1", "app"),
        };
        var declared = typeof(PickupHoldResolutionKinds)
            .GetFields().Select(field => (string)field.GetValue(null)!).ToHashSet();

        Assert.Equal(declared.OrderBy(kind => kind), expected.Keys.OrderBy(kind => kind));
        Assert.Equal(declared.OrderBy(kind => kind), resolutions.Select(item => item.Kind).Distinct().OrderBy(kind => kind));
        Assert.All(resolutions, resolution =>
        {
            Assert.Equal(
                resolution.Kind == PickupHoldResolutionKinds.DropCycleEdge
                    ? expected[resolution.Kind] with { TaskKey = resolution.SourceKey }
                    : expected[resolution.Kind],
                resolution.Action);
            Assert.DoesNotMatch(@"^(GET|PUT|POST|PATCH|DELETE)\b", resolution.Label);
            Assert.DoesNotMatch(@"^(GET|PUT|POST|PATCH|DELETE)\b", resolution.Detail);
            Assert.DoesNotContain("/api/", resolution.Detail);
        });
    }

    private static PickupHoldStatus? Evaluate(
        TaskInfo card,
        WaitsOnStatus? waitsOn = null,
        bool intakeEnabled = false,
        DateTime? crashBackoffUntil = null,
        RemoteDispatchRejection? rejection = null,
        RunnerBindingBlock? binding = null)
        => PickupHoldPolicy.Evaluate(new PickupHoldFacts(
            card, waitsOn, intakeEnabled, crashBackoffUntil, rejection, Now, RunnerBinding: binding));

    private static readonly RunnerBindingBlock Binding = new("app", [new("runner-1", "hosting-01-coding")]);

    private static TaskInfo Card(
        string id = "consumer",
        string state = TaskStates.Ready,
        string agent = AgentTypes.Claude,
        string kind = TaskKinds.Task,
        string? phase = null,
        bool fixture = false,
        DateTime? enteredLaneAt = null) => new()
    {
        Id = id,
        Key = "APP-1",
        Title = "Consumer",
        State = state,
        Agent = agent,
        Kind = kind,
        Phase = phase,
        Fixture = fixture,
        ProjectName = "app",
        WatchPath = "/ws/app",
        EnteredLaneAt = enteredLaneAt ?? MonthAgo,
        CreatedAt = MonthAgo,
    };

    private static WaitsOnStatus WaitsOn(params WaitsOnItem[] items) => new()
    {
        Items = [.. items],
        Blocked = items.Any(item => !item.Fulfilled),
        UnsatisfiableGate = items.Any(item => item.Unsatisfiable),
    };

    private static WaitsOnItem Item(
        string key,
        bool fulfilled,
        bool resolved = true,
        bool releaseGate = false,
        bool waitingForRelease = false,
        bool unsatisfiable = false,
        string unsatisfiableReason = "",
        string? targetState = null,
        DateTime? targetEnteredLaneAt = null,
        bool targetHasActiveReviewAttempt = false,
        bool requiresCompletion = false) => new()
    {
        Key = key,
        Resolved = resolved,
        Fulfilled = fulfilled,
        ReleaseGate = releaseGate,
        RequiresCompletion = requiresCompletion,
        WaitingForRelease = waitingForRelease,
        Unsatisfiable = unsatisfiable,
        UnsatisfiableReason = unsatisfiableReason,
        TargetState = targetState,
        TargetEnteredLaneAt = targetEnteredLaneAt,
        TargetHasActiveReviewAttempt = targetHasActiveReviewAttempt,
    };
}
