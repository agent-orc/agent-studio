using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public enum TransitionAction
{
    CreateReview, FindingRound, ConcernRound, AcceptAndIntegrate, DeferToBatch,
    HumanReview, Escalate, ReviewInfrastructureRetry, DegradeWithFollowUp,
    SweepIgnore, SweepHold, SweepRound, SweepWaitForPerson, SalvageContinuation,
    ReturnToReady, Continue, Halt, IntegrationConflictRound,
}

public enum DecisionUnion { Continue, Retry, Halt, Ask, Prepare, Defer, Adapt }
public enum DecisionAuthority { Automatic, Operator, VerifiedDelivery, LinkedFollowUp }

public sealed record CardFacts(string Key, string State);
public sealed record ContinuationBase(string ResultRef, string ResultSha, string AttemptId);
public sealed record AttemptFacts(string Id, bool HasSettledEnvelope, ContinuationBase? ReviewedDelivery = null);
public sealed record ReviewFacts(string Outcome, IReadOnlyList<ReviewFollowUpFinding> Findings,
    ReviewPlanDto? Plan = null, IReadOnlyList<ReviewVerdictDto>? Verdicts = null,
    string? FailureClassification = null, string? Summary = null,
    ReviewDiagnosisRepeatDecision? DiagnosisRepeat = null);
public sealed record DecisionSettings(int MaximumRounds = 4, int MaximumConcernRounds = 0,
    int MaximumDeliveredRounds = 4, int ConsecutiveBlockRounds = 2, int MaximumReissues = 2);
public sealed record TimelineCounters(int AutomaticRounds = 0, int ConcernRounds = 0, int Reissues = 0);
public sealed record GateBatchFacts(bool DeferredToBatch = false, bool InfrastructureRetryAvailable = false,
    bool AspectRetryExhausted = false, bool InterventionActive = false, bool ProbeFailed = false);
public sealed record TransitionFacts(CardFacts Card, AttemptFacts Attempt, ReviewFacts Review,
    DecisionSettings Settings, TimelineCounters Counters, GateBatchFacts Gate,
    ReviewRoundBudgetLedger? DeliveredRounds = null, bool AcceptedReplay = false);
public sealed record DecisionReceipt(string Rule, string CardKey, string AttemptId,
    int RoundsUsed, int RoundsAllowed, IReadOnlyList<string> Aspects);
public sealed record CandidateAction(TransitionAction Action, DecisionUnion Union, DecisionAuthority AuthorityFloor);
public sealed record TransitionDecision(TransitionAction Action, string Reason, DecisionReceipt Receipt,
    IReadOnlyList<CandidateAction> Candidates, IReadOnlyList<ReviewFollowUpFinding> Findings,
    ContinuationBase? ContinuationBase = null, bool RequiresLinkedFollowUp = false,
    string? LinkedFollowUpLane = null);

/// <summary>Deterministic fallback and candidate constraints for AGT-W73. No boundary access.</summary>
public static class TransitionDecisionPolicy
{
    public const string LinkedFollowUpLane = TaskStates.Ready;

    public static TransitionDecision Decide(TransitionFacts facts)
    {
        // An uncited block is not an actionable finding. The former Council loop
        // skipped it before deciding whether to reissue the reviewed delivery.
        var findings = ReviewFindingMergePolicy.Merge(facts.Review.Findings.Where(item =>
            !ReviewRoundBudgetPolicy.IsUnsupportedBlock(item.Classification)));
        var verdicts = (facts.Review.Verdicts ?? []).Where(item =>
            !ReviewRoundBudgetPolicy.IsUnsupportedBlock(item.Classification)).ToArray();
        var review = ReviewBudgetPolicy.Decide(new ReviewBudgetFacts(
            facts.Review.Outcome, findings, facts.Counters.ConcernRounds,
            facts.Settings.MaximumConcernRounds,
            new(facts.Counters.AutomaticRounds, facts.Settings.MaximumRounds),
            facts.DeliveredRounds ?? ReviewRoundBudgetLedger.Empty, facts.Attempt.Id,
            facts.Settings.MaximumDeliveredRounds, facts.Settings.ConsecutiveBlockRounds,
            facts.Counters.Reissues, facts.Settings.MaximumReissues, facts.AcceptedReplay));
        TransitionAction action;
        string reason;
        var roundsUsed = facts.Counters.AutomaticRounds;
        var roundsAllowed = facts.Settings.MaximumRounds;
        if (facts.AcceptedReplay || facts.Card.State != TaskStates.AutoReview)
        {
            action = TransitionAction.Halt;
            reason = "The review is already applied or the card has left Auto Review.";
        }
        else if (string.Equals(facts.Review.Outcome, ReviewOutcomeKinds.ReviewInfra, StringComparison.OrdinalIgnoreCase))
        {
            if (facts.Review.DiagnosisRepeat is { } repeated)
                return Create(repeated.TaskState == TaskStates.Ready
                        ? TransitionAction.FindingRound : TransitionAction.Escalate,
                    repeated.Summary, facts.Card.Key, facts.Attempt.Id, roundsUsed, roundsAllowed,
                    continuationBase: facts.Attempt.ReviewedDelivery);

            action = RetryInfrastructure(facts.Gate.InfrastructureRetryAvailable,
                facts.Gate.AspectRetryExhausted, facts.Gate.InterventionActive, facts.Gate.ProbeFailed,
                ReviewReportDiagnosisPolicy.RetriesOnUnchangedSubject(facts.Review.FailureClassification),
                facts.Review.FailureClassification)
                ? TransitionAction.ReviewInfrastructureRetry : TransitionAction.Escalate;
            reason = facts.Review.FailureClassification == ReviewCheckoutReadPolicy.FailureClassification
                && !string.IsNullOrWhiteSpace(facts.Review.Summary)
                ? facts.Review.Summary
                : "Review infrastructure requires a bounded retry or operator intervention.";
        }
        else if (facts.Review.Outcome == ReviewOutcomeKinds.DeliveryMergeConflict)
        {
            action = TransitionAction.IntegrationConflictRound;
            reason = facts.Review.Summary ?? "The delivery conflicts with the integration branch.";
        }
        else if (string.Equals(facts.Review.Outcome,
                     ReviewOutcomeKinds.DeliveryPredatesReviewPlan, StringComparison.OrdinalIgnoreCase))
        {
            action = facts.Attempt.ReviewedDelivery is null
                ? TransitionAction.HumanReview : TransitionAction.FindingRound;
            reason = facts.Attempt.ReviewedDelivery is null
                ? "The delivery predates the review plan and has no result ref for an automatic merge round."
                : facts.Review.Summary
                  ?? "The delivery predates the review plan; merge the target branch into the full result ref and review again.";
        }
        else if (IsDeferredAcceptance(facts.Gate.DeferredToBatch, facts.Review.Outcome))
        {
            action = TransitionAction.DeferToBatch;
            reason = "The batch gate owns full verification and integration.";
        }
        else if (review.Escalate && string.Equals(facts.Review.Plan?.TaskMode, "concept", StringComparison.OrdinalIgnoreCase))
        {
            // AGT-5018 (owner decision E3): a repeated concept review block is a concept
            // review result. The concept waits for its concept review in Human review.
            action = TransitionAction.HumanReview;
            reason = "The concept review keeps blocking. The concept waits for its concept review in Human review.";
        }
        else if (review.Escalate)
        {
            action = TransitionAction.Escalate;
            reason = "The review requires operator attention for a repeated finding or an open test block.";
        }
        else if (review.ShouldDegrade)
        {
            action = TransitionAction.DegradeWithFollowUp;
            reason = "Move the findings to a linked follow-up before acceptance.";
            if (review.RoundBudget.Exhaustion is { } exhaustion)
            {
                (roundsUsed, roundsAllowed) = (exhaustion.Used, exhaustion.Allowed);
                reason = $"The review used {roundsUsed} of {roundsAllowed} {exhaustion.Unit}. {reason}";
            }
        }
        else if (OpensFindingRound(facts.Review.Outcome, review.FollowUp.Action))
        {
            action = TransitionAction.FindingRound;
            reason = review.FollowUp.Reason;
        }
        else if (review.FollowUp.Action == ReviewFollowUpAction.ReviewConcernRound
                 && string.Equals(facts.Review.Outcome, ReviewOutcomeKinds.Pass, StringComparison.OrdinalIgnoreCase))
        {
            action = TransitionAction.ConcernRound;
            reason = review.FollowUp.Reason;
        }
        else
        {
            var integration = RemoteDeliveryIntegrationPolicy.Decide(facts.Attempt.HasSettledEnvelope,
                facts.Review.Outcome, facts.Review.Plan, verdicts);
            action = integration.ShouldIntegrate ? TransitionAction.AcceptAndIntegrate : TransitionAction.HumanReview;
            reason = integration.Reason;
        }
        return Create(action, reason, facts.Card.Key, facts.Attempt.Id,
            roundsUsed, roundsAllowed,
            action == TransitionAction.DegradeWithFollowUp
                ? findings.Where(item => review.RoundBudget.DegradedAspects.Contains(
                    item.Aspect, StringComparer.OrdinalIgnoreCase)).ToArray()
                : review.FollowUp.Findings, facts.Attempt.ReviewedDelivery);
    }

    public static TransitionDecision Create(TransitionAction action, string reason, string cardKey,
        string attemptId, int roundsUsed, int roundsAllowed,
        IReadOnlyList<ReviewFollowUpFinding>? findings = null, ContinuationBase? continuationBase = null)
    {
        var items = findings ?? [];
        return new(action, reason,
            new(action.ToString(), cardKey, attemptId, roundsUsed, roundsAllowed,
                items.Select(item => item.Aspect).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()),
            [new(action, Union(action), Floor(action))], items,
            action is TransitionAction.FindingRound or TransitionAction.ConcernRound
                or TransitionAction.SalvageContinuation ? continuationBase : null,
            action == TransitionAction.DegradeWithFollowUp,
            action == TransitionAction.DegradeWithFollowUp ? LinkedFollowUpLane : null);
    }

    public static DecisionUnion Union(TransitionAction action) => action switch
    {
        TransitionAction.CreateReview => DecisionUnion.Prepare,
        TransitionAction.FindingRound or TransitionAction.ConcernRound or TransitionAction.SweepRound
            or TransitionAction.SalvageContinuation or TransitionAction.IntegrationConflictRound => DecisionUnion.Adapt,
        TransitionAction.ReviewInfrastructureRetry or TransitionAction.ReturnToReady => DecisionUnion.Retry,
        TransitionAction.DeferToBatch or TransitionAction.SweepHold => DecisionUnion.Defer,
        TransitionAction.HumanReview or TransitionAction.Escalate or TransitionAction.SweepWaitForPerson => DecisionUnion.Ask,
        TransitionAction.Halt or TransitionAction.SweepIgnore => DecisionUnion.Halt,
        _ => DecisionUnion.Continue,
    };

    public static DecisionAuthority Floor(TransitionAction action) => action switch
    {
        TransitionAction.AcceptAndIntegrate => DecisionAuthority.VerifiedDelivery,
        TransitionAction.DegradeWithFollowUp => DecisionAuthority.LinkedFollowUp,
        TransitionAction.Escalate or TransitionAction.HumanReview or TransitionAction.SweepWaitForPerson
            => DecisionAuthority.Operator,
        _ => DecisionAuthority.Automatic,
    };

    /// <summary>Lane effect selected by the engine's typed action for one occurrence.</summary>
    public static string? TargetLane(TransitionAction? action, string? sourcePayloadTarget,
        OrchestrationAction stageAction) => action switch
    {
        TransitionAction.FindingRound or TransitionAction.ConcernRound
            or TransitionAction.ReturnToReady or TransitionAction.SalvageContinuation => TaskStates.Ready,
        TransitionAction.Escalate => TaskStates.Escalated,
        TransitionAction.HumanReview or TransitionAction.AcceptAndIntegrate
            or TransitionAction.DegradeWithFollowUp => TaskStates.HumanReview,
        TransitionAction.Halt or TransitionAction.SweepIgnore or TransitionAction.SweepHold
            or TransitionAction.DeferToBatch or TransitionAction.ReviewInfrastructureRetry
            or TransitionAction.IntegrationConflictRound => null,
        _ => sourcePayloadTarget ?? (stageAction is OrchestrationAction.Escalate or OrchestrationAction.Fail
            ? TaskStates.Escalated : null),
    };

    public static bool IsDeferredAcceptance(bool deferred, string outcome)
        => deferred && (string.Equals(outcome, ReviewOutcomeKinds.Pass, StringComparison.OrdinalIgnoreCase)
            || string.Equals(outcome, ReviewOutcomeKinds.IntegrationBranchDefect, StringComparison.OrdinalIgnoreCase));

    public static bool RetryInfrastructure(bool budgetAvailable, bool aspectRetryExhausted,
        bool interventionActive, bool probeFailed, bool diagnosisSupported, string? failureClassification = null)
        => string.Equals(failureClassification, "DiskFull", StringComparison.OrdinalIgnoreCase)
           || (budgetAvailable && !aspectRetryExhausted && !interventionActive && !probeFailed && diagnosisSupported);

    public static bool OpensFindingRound(string outcome, ReviewFollowUpAction action)
        => outcome is ReviewOutcomeKinds.Pass or ReviewOutcomeKinds.ProductFailure or ReviewOutcomeKinds.IntegrationBranchDefect
           && action == ReviewFollowUpAction.ReviewFindingRound;

    public static string CompletionLane(string outcome, bool providerRejected) => providerRejected
        ? TaskStates.Escalated : outcome.Trim().ToLowerInvariant() switch
        {
            CompletionOutcomeKinds.Done or CompletionOutcomeKinds.NoOp => TaskStates.AutoReview,
            CompletionOutcomeKinds.Blocked or CompletionOutcomeKinds.NeedsInput or CompletionOutcomeKinds.Unknown => TaskStates.Escalated,
            CompletionOutcomeKinds.EnvironmentFailure or CompletionOutcomeKinds.Stopped or CompletionOutcomeKinds.MechanicalFallback or CompletionOutcomeKinds.TransientFailure => TaskStates.Ready,
            _ => string.Empty,
        };

    /// <summary>
    /// AGT-5018 (owner decision E3): a concept run that delivered a result and then asks
    /// for input completes like Done. Its open questions are the Dossier's open decisions;
    /// the delivery goes through review and integration and waits in Human review for its
    /// concept review. Without a delivered result the report keeps its own outcome.
    /// </summary>
    public static string ConceptCompletionOutcome(string outcome, bool concept, bool delivered)
        => concept && delivered && string.Equals(outcome.Trim(), CompletionOutcomeKinds.NeedsInput,
            StringComparison.OrdinalIgnoreCase)
            ? CompletionOutcomeKinds.Done
            : outcome;

    public static bool CreateReview(string outcome, bool verifiedDelivery, bool reportOnly)
        => outcome is CompletionOutcomeKinds.Done or CompletionOutcomeKinds.NoOp && verifiedDelivery && !reportOnly;

    public static TransitionAction Salvage(string? outcome, bool hasCommit, int roundsUsed)
        => !string.Equals(outcome?.Trim(), CompletionOutcomeKinds.Unknown, StringComparison.OrdinalIgnoreCase)
            ? TransitionAction.Continue : hasCommit && Math.Max(0, roundsUsed) < 1
                ? TransitionAction.SalvageContinuation : TransitionAction.Escalate;
}
