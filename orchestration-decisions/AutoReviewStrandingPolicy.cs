namespace AgentStudio.OrchestrationDecisions;

public enum AutoReviewStrandingAction
{
    Leave,
    StartStep,
    ReenterBatch,
    Escalate,

    /// <summary>
    /// AGT-3740: the passed review ran its own build and tests instead of
    /// deferring them to the batch gate, so batch admission refuses it. The
    /// card integrates through the per-task path with that review evidence,
    /// or, when no recorded verdict can admit it, gets a re-planned review.
    /// </summary>
    IntegratePerTask,
}

/// <param name="ScheduledRetryOverdue">
/// Time since the scheduled review infrastructure retry of the current review
/// came due, negative while its backoff runs, null when none is scheduled.
/// </param>
/// <param name="ScheduledRetryOverdueLimit">
/// How long an overdue scheduled retry still owns the card. The retry scheduler
/// ticks every few seconds, so a retry overdue past this limit has no owner and
/// parks well before <paramref name="Threshold"/> (AGT-3848). Null reads as
/// <paramref name="Threshold"/>.
/// </param>
/// <param name="CauseBreakerWait">
/// An open cause breaker holds the card for its release or runs it as the probe.
/// </param>
/// <param name="GateHostWait">
/// AGT-4694: the delivery's integration parked on a quarantined gate host and
/// no gate route can take it. The integrating phase it keeps is no owner, so
/// the card escalates once <paramref name="WithoutOwner"/>, measured from that
/// wait, passes <paramref name="Threshold"/>.
/// </param>
/// <param name="PassedReview">
/// The current review settled with an outcome that admits integration: Pass,
/// or IntegrationBranchDefect, whose red gate belongs to the branch and not to
/// the delivery (AGT-2819, AGT-4693).
/// </param>
/// <param name="QueuedIntegration">
/// The delivery integration lane holds a request for this card's delivery,
/// waiting or running (AGT-4693). That request owns the card.
/// </param>
public sealed record AutoReviewStrandingFacts(
    TimeSpan WithoutOwner, TimeSpan Threshold, bool RunningStep, bool ActiveReview,
    bool BatchMember, bool QueuedRound, bool QueuedStep, bool ReportOnly,
    bool HasCompletedRun, bool HasReview, bool PassedReview,
    TimeSpan? SinceLastIntervention = null, bool StartedStepBefore = false,
    bool ReenteredBatchBefore = false, TimeSpan? ScheduledRetryOverdue = null,
    bool CauseBreakerWait = false, bool InfrastructureFailure = false,
    bool InfrastructureRetryAvailable = false, bool InfrastructureRetryScheduled = false,
    bool HostCapacityHeld = false,
    bool HostCapabilityWait = false, bool HostCapabilityAvailable = false,
    TimeSpan? ScheduledRetryOverdueLimit = null,
    TimeSpan? SinceUndo = null,
    bool GateHostWait = false,
    bool QueuedIntegration = false);

/// <summary>Per-card liveness decision for Auto Review. All ownership facts are read before acting.</summary>
public static class AutoReviewStrandingPolicy
{
    /// <summary>
    /// AGT-3740: the batch route of a passed review, applied to the action
    /// <see cref="Decide"/> returned. Batch admission refuses a review that ran
    /// its own build and tests (<c>BuildTestNotDeferred</c>), so re-entering the
    /// batch was a dead end that escalated the card on every lane visit. Such a
    /// card takes the per-task route instead, once per lane visit, even after an
    /// earlier batch re-entry of the same visit.
    /// </summary>
    public static AutoReviewStrandingAction RouteBatch(AutoReviewStrandingAction decided,
        AutoReviewStrandingFacts facts, AutoReviewBatchRouteFacts route)
        => decided is AutoReviewStrandingAction.ReenterBatch or AutoReviewStrandingAction.Escalate
            && facts is { PassedReview: true, HasReview: true, ReportOnly: false, GateHostWait: false }
            && !route.BuildTestDeferredToBatch
                ? route.IntegratedPerTaskBefore ? AutoReviewStrandingAction.Escalate : AutoReviewStrandingAction.IntegratePerTask
                : decided;

    public static AutoReviewStrandingAction Decide(AutoReviewStrandingFacts facts)
    {
        // Undo is an explicit operator action. Give it a full threshold to
        // restore an owner even when a scheduled retry was already overdue.
        if (facts.SinceUndo is { } sinceUndo && sinceUndo <= facts.Threshold)
            return AutoReviewStrandingAction.Leave;
        if (facts.ScheduledRetryOverdue is { } overdue && overdue > RetryOverdueLimit(facts))
            return AutoReviewStrandingAction.Escalate;
        if (facts.WithoutOwner <= facts.Threshold
            || facts.SinceLastIntervention is { } elapsed && elapsed <= facts.Threshold
            || facts.RunningStep || facts.ActiveReview
            || facts.BatchMember || facts.QueuedRound || facts.QueuedStep || facts.QueuedIntegration
            || OwnedByScheduledRetry(facts) || facts.CauseBreakerWait
            || facts.InfrastructureRetryScheduled || facts.HostCapacityHeld
            || facts.HostCapabilityWait && !facts.HostCapabilityAvailable)
            return AutoReviewStrandingAction.Leave;
        // A gate-host wait has no recovery step of its own: the gate replay
        // already found no route, so the operator gets the card.
        if (facts.GateHostWait)
            return AutoReviewStrandingAction.Escalate;
        // A report review that waited for a model host gets a fresh step once
        // that capability appears, even if an earlier recovery started it.
        if (facts.ReportOnly && facts.HostCapabilityWait && facts.HostCapabilityAvailable)
            return AutoReviewStrandingAction.StartStep;
        if (facts.InfrastructureFailure)
            return facts.InfrastructureRetryAvailable
                ? AutoReviewStrandingAction.StartStep : AutoReviewStrandingAction.Escalate;
        if (facts.ReportOnly || facts.HasCompletedRun && !facts.HasReview)
            return facts.StartedStepBefore ? AutoReviewStrandingAction.Escalate : AutoReviewStrandingAction.StartStep;
        if (facts.PassedReview)
            return facts.ReenteredBatchBefore ? AutoReviewStrandingAction.Escalate : AutoReviewStrandingAction.ReenterBatch;
        return AutoReviewStrandingAction.Escalate;
    }

    /// <summary>
    /// The retry scheduler owns the card while the backoff runs and for the
    /// overdue limit after the retry came due. A retry that no tick fires within
    /// that time (scheduler disabled or failing) leaves the card ownerless.
    /// </summary>
    private static bool OwnedByScheduledRetry(AutoReviewStrandingFacts facts)
        => facts.ScheduledRetryOverdue is { } overdue && overdue <= RetryOverdueLimit(facts);

    private static TimeSpan RetryOverdueLimit(AutoReviewStrandingFacts facts)
        => facts.ScheduledRetryOverdueLimit is { } limit && limit < facts.Threshold ? limit : facts.Threshold;
}

/// <param name="BuildTestDeferredToBatch">
/// The passed review's frozen plan deferred build and tests to the batch gate.
/// False when the review ran them itself; such a card has no batch route.
/// </param>
/// <param name="IntegratedPerTaskBefore">An earlier intervention in this lane visit chose the per-task route.</param>
public sealed record AutoReviewBatchRouteFacts(bool BuildTestDeferredToBatch, bool IntegratedPerTaskBefore = false);
