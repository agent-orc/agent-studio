namespace AgentStudio.Runner;

/// <summary>
/// The facts <see cref="PickupHoldPolicy"/> needs, gathered by the caller. The
/// policy itself performs no lookups so it stays a pure decision matrix that is
/// unit-testable without a runner, a scanner, or a web host.
/// </summary>
/// <param name="Task">The card sitting in a pickup lane.</param>
/// <param name="WaitsOn">Its waits-on status, or null when it has no dependsOn edges.</param>
/// <param name="IntakeEnabled">Whether the project runs the orchestrator-intake gate.</param>
/// <param name="CrashBackoffUntilUtc">Armed rapid-crash cooldown deadline, when any.</param>
/// <param name="Rejection">Latest runner refusal for the current lane stay, when any.</param>
/// <param name="NowUtc">Read-time clock, for the age.</param>
/// <param name="GoalPickup">AGT-5281: the decision library's answer for the card's goal, when the host read one.</param>
/// <param name="RunnerBinding">AGT-5675: set when no assigned live runner is allowed to work in the project.</param>
public readonly record struct PickupHoldFacts(
    TaskInfo Task,
    WaitsOnStatus? WaitsOn,
    bool IntakeEnabled,
    DateTime? CrashBackoffUntilUtc,
    RemoteDispatchRejection? Rejection,
    DateTime NowUtc,
    string? ExecutionLocation = null,
    bool AllowsLocalCoding = false,
    string? SuggestedRemoteRunnerId = null,
    bool DenyAllLocalRuns = false,
    AgentStudio.OrchestrationDecisions.GoalPickupDecision? GoalPickup = null,
    RunnerBindingBlock? RunnerBinding = null);

/// <summary>
/// Pure policy: is this card held in its pickup lane, and by what.
///
/// <para>The check order mirrors <c>ProjectRunner.IsReadyPickupCandidate</c>
/// exactly, so the mechanism the card names is the one that actually decided the
/// skip. The dispatch rejection is checked last on purpose: a card the local gate
/// already refuses was never offered to a runner, so a stale refusal from an
/// earlier tick must not outrank the gate that is doing the holding now.</para>
/// </summary>
public static class PickupHoldPolicy
{
    /// <summary>
    /// AGT-3709: a host that reports the model unavailable is the same wait as
    /// one that has not accepted it yet; both name the host-capability hold.
    /// </summary>
    private const string HostModelUnavailableCode = "host-model-unavailable";
    public static readonly TimeSpan DefaultStalledThreshold = TimeSpan.FromMinutes(30);
    /// <summary>
    /// The lanes a card can claim to be queued in. <c>3-progress</c> is
    /// deliberately absent: a card there has been picked up, so "queued but
    /// unpickable" is not a state it can be in.
    /// </summary>
    public static bool IsPickupLane(string? state) =>
        string.Equals(state, TaskStates.Ready, StringComparison.Ordinal);

    /// <summary>
    /// Returns the hold on <paramref name="facts"/>, or null when the card is
    /// genuinely pickup-eligible and its lane position is honest.
    /// </summary>
    public static PickupHoldStatus? Evaluate(PickupHoldFacts facts)
    {
        var task = facts.Task;
        if (task is null || !IsPickupLane(task.State)) return null;

        var laneEntry = task.EnteredLaneAt == default ? task.CreatedAt : task.EnteredLaneAt;

        if (!AgentTypes.IsAutoPickupEligible(task.Agent))
            return Hold(
                PickupHoldMechanisms.PickupPolicy,
                "This card is assigned to a human agent, so the runner never auto-picks it.",
                laneEntry, facts.NowUtc, unsatisfiable: false,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.AssignAgent,
                    "Assign a CLI agent",
                    "Change the card's agent from human to a CLI agent so the runner can pick it up.",
                    Action: RemedyAction.Api(RemedyApiActions.SetCliType, task.ProjectName)));

        if (task.Fixture)
            return Hold(
                PickupHoldMechanisms.PickupPolicy,
                "This card is a fixture, which exists for tests and is never executed.",
                laneEntry, facts.NowUtc, unsatisfiable: false);

        // Dated from the park: the card stopped being pickable then, in its lane.
        if (task.OperatorPark is { } park)
            return Hold(
                PickupHoldMechanisms.OperatorPark,
                $"Parked by {Describe(park.ParkedBy)}: {park.Reason}. No runner takes the card until it is unparked.",
                park.ParkedAt == default ? laneEntry : park.ParkedAt, facts.NowUtc, unsatisfiable: false);

        // AGT-5281: the decision library decided the hold; dated from the pause, or
        // from the lane entry when the card reached Ready after the pause.
        if (facts.GoalPickup is { Admit: false, Goal: { } goal })
            return Hold(
                PickupHoldMechanisms.GoalPaused,
                $"Outcome {goal.GoalKey} is paused, so its Ready cards wait; running cards finish."
                    + (goal.PausedUntil is { } resumeOn ? $" The owner plans to resume it on {resumeOn:yyyy-MM-dd}." : "")
                    + " The card is picked up when the goal is active again.",
                goal.PausedAt is { } pausedAt && pausedAt.UtcDateTime > laneEntry ? pausedAt.UtcDateTime : laneEntry,
                facts.NowUtc, unsatisfiable: false);

        if (TaskSlugs.IsHumanDecisionNeeded(task.Id))
            return Hold(
                PickupHoldMechanisms.PickupPolicy,
                "This card is a human-decision marker, so the runner refuses to spawn a run for it.",
                laneEntry, facts.NowUtc, unsatisfiable: false,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.DecideEscalation,
                    "Decide it in the escalated lane",
                    "Move the card to the escalated lane and record the decision there.",
                    Action: RemedyAction.Api(RemedyApiActions.MoveToEscalated, task.ProjectName)));

        if (facts.CrashBackoffUntilUtc is { } until && until > facts.NowUtc)
            return Hold(
                PickupHoldMechanisms.CrashBackoff,
                $"The last run crashed immediately, so pickup is on cooldown until {until:u}.",
                laneEntry, facts.NowUtc, unsatisfiable: false,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.WaitOutBackoff,
                    "Wait out the cooldown",
                    "The cooldown expires on its own; start the run by hand if the crash cause is already fixed.",
                    Action: RemedyAction.Api(RemedyApiActions.StartRun, task.ProjectName)));

        if (facts.IntakeEnabled && task.Phase != LifecyclePhases.IntakePassed)
            return Hold(
                PickupHoldMechanisms.PickupPolicy,
                $"Project intake is enabled and this card has not passed it (phase: {Describe(task.Phase)}).",
                laneEntry, facts.NowUtc, unsatisfiable: false,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.PassIntake,
                    "Let intake pass the card",
                    "Run intake on the card now; if it still blocks, resolve what intake names or disable the intake gate for this project.",
                    Action: RemedyAction.Api(RemedyApiActions.RunIntake, task.ProjectName)));

        if (AgentStudio.Tasks.BriefCheckGate.Holds(task, facts.NowUtc) && task.BriefCheck is { } briefCheck)
            return Hold(
                PickupHoldMechanisms.BriefCheck,
                briefCheck.Status == AgentStudio.Shared.BriefCheckStatuses.Findings
                    ? "The brief check found problems; the card returns to Preparation."
                    : "The brief check reads the summary and brief before the run; the card runs anyway if the check fails or takes longer than five minutes.",
                briefCheck.UpdatedAt.ToUniversalTime(), facts.NowUtc, unsatisfiable: false);

        var dependency = DependencyHold(facts, laneEntry);
        if (dependency != null) return dependency;

        if (string.Equals(facts.ExecutionLocation, ExecutionLocations.Local, StringComparison.OrdinalIgnoreCase)
            && !facts.AllowsLocalCoding
            && (facts.DenyAllLocalRuns || AgentStudio.Runner.WorktreeRunPolicy.RequiresWorktree(task.Mode)))
        {
            return Hold(
                PickupHoldMechanisms.ExecutionPlacement,
                $"Project {task.ProjectName} is placed at local execution, but local agent execution is disabled on this orchestrator.",
                laneEntry, facts.NowUtc, unsatisfiable: true,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.RouteToRemoteRunner,
                    "Choose an execution runner",
                    "Open Project Settings and choose an available runner under Execution location.",
                    TargetKey: string.IsNullOrWhiteSpace(facts.SuggestedRemoteRunnerId) ? null : facts.SuggestedRemoteRunnerId,
                    Action: RemedyAction.Setting(ProjectSettingKeys.ExecutionRunner, task.ProjectName)));
        }

        // AGT-5675: the claim filters the project before it can refuse a card, so an
        // older refusal is not what holds this one. Only the Owner ends the hold.
        if (facts.RunnerBinding is { } binding)
            return Hold(
                PickupHoldMechanisms.RunnerProjectBinding,
                binding.Reason,
                laneEntry, facts.NowUtc, unsatisfiable: true,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.AllowRunnerProject,
                    $"Allow {binding.ProjectName} for {binding.Runners[0].Name}",
                    "Add the project in the Projects section of the runner's access page. A runner takes the card after that.",
                    Action: RemedyAction.RunnerAccess(binding.Runners[0].Id, binding.ProjectName)));

        // Dated from the refusal, not from the lane entry: that is the moment the
        // card stopped being pickable, and it is the number the operator needs.
        if (facts.Rejection is { IsQuotaWait: true } quota)
            return Hold(
                PickupHoldMechanisms.QuotaWait,
                $"Waiting for {QuotaSubject(quota)}: runner {Describe(quota.RunnerName, quota.RunnerId)} skipped this card on quota admission and it keeps its queue position ({quota.Reason})",
                quota.RejectedAtUtc, facts.NowUtc, unsatisfiable: false,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.RetryDispatch,
                    "Re-offer the card",
                    "Clears the recorded quota wait so the next claim evaluates the card again; the wait is recorded again while quota admission still answers Wait.",
                    Action: RemedyAction.Api(RemedyApiActions.ClearDispatchRejection, task.ProjectName)));

        // AGT-5481: a busy sign-in becomes free when a run ends, so nothing is offered to repair.
        if (facts.Rejection is { IsSignInWait: true } signIn)
            return Hold(PickupHoldMechanisms.SignInWait, signIn.Reason, signIn.RejectedAtUtc, facts.NowUtc,
                unsatisfiable: false);

        if (facts.Rejection is { Code: ClaudeParallelCap.Code } capped)
            return Hold(
                PickupHoldMechanisms.ClaudeParallelCap,
                $"Waiting for a free Claude slot: this card keeps its queue position ({capped.Reason})",
                capped.RejectedAtUtc, facts.NowUtc, unsatisfiable: false,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.RetryDispatch,
                    "Re-offer the card",
                    "Clears the recorded wait so the next claim evaluates the card again; the wait is recorded again while no Claude slot is free.",
                    Action: RemedyAction.Api(RemedyApiActions.ClearDispatchRejection, task.ProjectName)));

        if (facts.Rejection is { } rejection)
        {
            var reason = $"Runner {Describe(rejection.RunnerName, rejection.RunnerId)} refused this card ({rejection.Code}): {rejection.Reason}";
            var retry = new PickupHoldResolution(
                PickupHoldResolutionKinds.RetryDispatch,
                "Re-offer the card",
                "Clears the recorded refusal so the next dispatch tick offers the card again; a new refusal is recorded if the runner still refuses.",
                Action: RemedyAction.Api(RemedyApiActions.ClearDispatchRejection, task.ProjectName));
            if (rejection.Code == RemoteDispatchRejection.QuotaEvidenceMissingCode)
                return Hold(PickupHoldMechanisms.DispatchRejection, reason,
                    rejection.RejectedAtUtc, facts.NowUtc, unsatisfiable: false, retry);

            return Hold(
                rejection.Code is PickupHoldMechanisms.HostCapabilityMissing or HostModelUnavailableCode
                    ? PickupHoldMechanisms.HostCapabilityMissing
                    : PickupHoldMechanisms.DispatchRejection,
                reason,
                rejection.RejectedAtUtc, facts.NowUtc, unsatisfiable: false,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.RestoreRunnerCapability,
                    "Restore the runner capability",
                    $"Give {Describe(rejection.RunnerName, rejection.RunnerId)} what it reported missing, or route this project at a runner that has it.",
                    // AGT-3840: open the refusing runner and its missing key, not the host list.
                    Action: RemedyAction.ExecutionHost(rejection.RunnerId, rejection.Capability, task.ProjectName)),
                retry);
        }

        return null;
    }

    /// <summary>
    /// The dependency-gate branch. A cycle and an archived release gate are both
    /// configuration errors and are reported as unsatisfiable; everything else is
    /// an honest wait.
    /// </summary>
    private static PickupHoldStatus? DependencyHold(PickupHoldFacts facts, DateTime laneEntry)
    {
        var waitsOn = facts.WaitsOn;
        if (waitsOn == null || !waitsOn.Blocked) return null;

        if (waitsOn.CycleDetected)
            return Hold(
                PickupHoldMechanisms.DependencyGate,
                "This card's dependsOn chain forms a cycle, so no order of completions can ever fulfil it.",
                laneEntry, facts.NowUtc, unsatisfiable: true,
                CycleDecisions(facts.Task, waitsOn.CyclePath).ToArray());

        var openDependencies = waitsOn.Items
            .Where(item => !item.Fulfilled)
            .Select(item => new ClassifiedDependency(item, ClassifyDependency(item, facts.NowUtc)))
            .OrderByDescending(item => ClassificationRank(item.Classification))
            .ThenBy(item => item.Item.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (openDependencies.Count == 0) return null;

        var deciding = openDependencies[0];
        var open = deciding.Item;
        var reasonSuffix = OtherDependencyDetail(openDependencies.Skip(1));

        if (deciding.Classification == PickupHoldClassifications.Unsatisfiable)
        {
            var reason = open.Unsatisfiable
                ? open.UnsatisfiableReason.Length > 0
                    ? open.UnsatisfiableReason
                    : WaitsOnEvaluator.ArchivedGateReason(open.Key)
                : $"{open.Key} does not exist in the workspace, so nothing can fulfil this edge.";
            return Hold(
                PickupHoldMechanisms.DependencyGate,
                reason + reasonSuffix,
                laneEntry, facts.NowUtc, unsatisfiable: true,
                DependencyDecisions(facts.Task, open.Key).ToArray()) with
            {
                AttentionTargetKey = open.Key,
            };
        }

        if (open.WaitingForRelease)
            return Hold(
                PickupHoldMechanisms.DependencyGate,
                $"{open.Key} is terminal but carries no explicit release, and a release gate needs one.{reasonSuffix}",
                laneEntry, facts.NowUtc, unsatisfiable: false,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.ReleaseTarget,
                    $"Release {open.Key}",
                    "Releasing states that the validation this gate stands for no longer has to happen. Only an operator may decide that.",
                    open.Key,
                    Action: RemedyAction.Api(RemedyApiActions.ReleaseTask, facts.Task.ProjectName, open.Key)),
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.DropReleaseGate,
                    $"Drop the release gate on {open.Key}",
                    "Remove the release-gate edge from this card's dependencies and re-plan the card.",
                    open.Key,
                    Action: RemedyAction.Api(RemedyApiActions.EditWaitsOn, facts.Task.ProjectName))) with
            {
                AttentionTargetKey = open.Key,
            };

        var stalled = deciding.Classification == PickupHoldClassifications.Stalled;
        var completionRule = open.RequiresCompletion || open.ReleaseGate;
        var ruleDescription = open.ReleaseGate
            ? "This edge requires predecessor completion and explicit release"
            : completionRule
            ? "This edge requires predecessor completion"
            : "This edge opens when the predecessor completes or its current delivery is integrated into the target branch";
        var hold = HoldClassified(
                PickupHoldMechanisms.DependencyGate,
                $"{open.Key} is still in {Describe(open.TargetState)}. {ruleDescription}; the rule is not met yet.{reasonSuffix}",
                laneEntry, facts.NowUtc, unsatisfiable: false,
                deciding.Classification,
                new PickupHoldResolution(
                    PickupHoldResolutionKinds.AwaitTarget,
                    stalled ? $"Resolve {open.Key}'s blocker" : completionRule ? $"Finish {open.Key}" : $"Integrate {open.Key}'s delivery",
                    stalled
                        ? $"Open {open.Key} and resolve its parked or timed-out prerequisite state."
                        : open.ReleaseGate
                            ? "The gate opens when the predecessor reaches a terminal lane and carries explicit release."
                        : completionRule
                            ? "The gate opens when the predecessor reaches 6-completed or 7-archive."
                            : "The gate opens when the current delivery reaches the target branch or the predecessor completes.",
                    open.Key,
                    Action: RemedyAction.Route(RemedyRoutes.Task, facts.Task.ProjectName, open.Key)));
        return hold with
        {
            AttentionTargetKey = open.Key,
            AttentionReason = stalled
                ? StalledAttentionReason(open)
                : null,
            AttentionSinceUtc = stalled
                ? open.TargetBlockerSinceUtc ?? open.TargetEnteredLaneAt
                : null,
        };
    }

    private static string ClassifyDependency(WaitsOnItem target, DateTime now)
    {
        if (target.Unsatisfiable || !target.Resolved)
            return PickupHoldClassifications.Unsatisfiable;
        return IsStalled(target, now)
            ? PickupHoldClassifications.Stalled
            : PickupHoldClassifications.SatisfiableSoon;
    }

    private static int ClassificationRank(string classification) => classification switch
    {
        PickupHoldClassifications.Unsatisfiable => 3,
        PickupHoldClassifications.Stalled => 2,
        _ => 1,
    };

    private static string OtherDependencyDetail(IEnumerable<ClassifiedDependency> dependencies)
    {
        var others = dependencies
            .Select(dependency => $"{dependency.Item.Key} ({dependency.Classification})")
            .ToList();
        return others.Count == 0
            ? ""
            : $" Other open dependencies: {string.Join(", ", others)}.";
    }

    private sealed record ClassifiedDependency(WaitsOnItem Item, string Classification);

    private static bool IsStalled(WaitsOnItem target, DateTime now)
    {
        if (target.TargetParked || string.Equals(target.TargetState, TaskStates.Escalated, StringComparison.Ordinal))
            return true;
        if (!string.Equals(target.TargetState, TaskStates.AutoReview, StringComparison.Ordinal))
            return false;
        if (target.TargetHasActiveReviewAttempt) return false;
        var entered = target.TargetEnteredLaneAt;
        return entered is null || now - entered.Value.ToUniversalTime() >= DefaultStalledThreshold;
    }

    private static string StalledAttentionReason(WaitsOnItem target)
    {
        if (!string.IsNullOrWhiteSpace(target.TargetBlockerReason))
            return $"Waiting on {target.Key}: {target.TargetBlockerReason.Trim()}";
        var since = target.TargetEnteredLaneAt is { } entered ? $" since {entered.ToUniversalTime():u}" : "";
        if (string.Equals(target.TargetState, TaskStates.Escalated, StringComparison.Ordinal))
            return $"Waiting on {target.Key}: escalated{since}, operator decision.";
        return $"Waiting on {target.Key}: no active review attempt{since}.";
    }

    private static IEnumerable<PickupHoldResolution> DependencyDecisions(TaskInfo task, string? targetKey)
    {
        var editWaitsOn = RemedyAction.Api(RemedyApiActions.EditWaitsOn, task.ProjectName);
        yield return new PickupHoldResolution(
            PickupHoldResolutionKinds.DropDependency,
            "Drop the dependency",
            "Remove this waits-on edge. The platform never takes this decision automatically.",
            targetKey,
            Action: editWaitsOn);
        yield return new PickupHoldResolution(
            PickupHoldResolutionKinds.RepointDependency,
            "Point to a successor card",
            "Replace the edge with the stable key of the card that now owns the prerequisite.",
            targetKey,
            Action: editWaitsOn);
        yield return new PickupHoldResolution(
            PickupHoldResolutionKinds.ArchiveWaitingCard,
            "Archive this waiting card",
            "Close the waiting card without changing the prerequisite.",
            targetKey,
            Action: RemedyAction.Api(RemedyApiActions.ArchiveTask, task.ProjectName));
    }

    private static IEnumerable<PickupHoldResolution> CycleDecisions(TaskInfo task, IReadOnlyList<string> cyclePath)
    {
        for (var index = 0; index + 1 < cyclePath.Count; index++)
        {
            var source = cyclePath[index];
            var target = cyclePath[index + 1];
            yield return new PickupHoldResolution(
                PickupHoldResolutionKinds.DropCycleEdge,
                $"Drop {source} → {target}",
                $"Remove the waits-on edge from {source} to {target}, then re-evaluate the cycle.",
                target,
                source,
                RemedyAction.Api(RemedyApiActions.EditWaitsOn, task.ProjectName, source));
        }
    }

    private static PickupHoldStatus Hold(
        string mechanism,
        string reason,
        DateTime since,
        DateTime now,
        bool unsatisfiable,
        params PickupHoldResolution[] resolutions) =>
        HoldClassified(
            mechanism,
            reason,
            since,
            now,
            unsatisfiable,
            unsatisfiable ? PickupHoldClassifications.Unsatisfiable : PickupHoldClassifications.SatisfiableSoon,
            resolutions);

    private static PickupHoldStatus HoldClassified(
        string mechanism,
        string reason,
        DateTime since,
        DateTime now,
        bool unsatisfiable,
        string classification,
        params PickupHoldResolution[] resolutions) =>
        new()
        {
            Mechanism = mechanism,
            Reason = reason,
            SinceUtc = since,
            HeldForSeconds = Age(since, now),
            Unsatisfiable = unsatisfiable,
            Classification = classification,
            Resolutions = [.. resolutions],
        };

    private static long Age(DateTime since, DateTime now)
    {
        if (since == default) return 0;
        var seconds = (long)(now - since.ToUniversalTime()).TotalSeconds;
        return seconds < 0 ? 0 : seconds;
    }

    /// <summary><c>Codex quota (Weekly)</c>; a record without a provider says <c>provider quota</c>.</summary>
    private static string QuotaSubject(RemoteDispatchRejection rejection)
    {
        var cli = (rejection.QuotaCliType ?? "").Trim();
        var subject = cli.Length == 0 ? "provider quota" : $"{char.ToUpperInvariant(cli[0])}{cli[1..]} quota";
        return string.IsNullOrWhiteSpace(rejection.QuotaWindow) ? subject : $"{subject} ({rejection.QuotaWindow.Trim()})";
    }

    private static string Describe(string? value, string? fallback = null)
    {
        var text = (value ?? "").Trim();
        if (text.Length > 0) return text;
        var alternative = (fallback ?? "").Trim();
        return alternative.Length > 0 ? alternative : "unknown";
    }
}
