using System.Text.Json;

namespace AgentStudio.Review;

/// <summary>
/// AGT-5490: the server's one place for decision OA-D5 (Dossier
/// operator-agent-level). An operator accepts a card only with green evidence
/// and no open decision; red, missing or disputed evidence and decision cards
/// stay with the Owner. <c>studio-op accept</c> reads the result, and keeps
/// <c>tools/studio-op/src/accept-policy.mjs</c> for a server without it. Both
/// run on <c>tools/studio-op/test/accept-policy-fixtures.json</c>.
/// Pure: it reads the card and its review projection and returns every reason.
/// </summary>
public static class AcceptanceHintPolicy
{
    private const string Passed = "passed";

    // Every card in Human Review carries a park marker: that is the acceptance
    // itself. Only these blocker types are a decision someone must make first.
    private static readonly HashSet<string> DecisionBlockers = new(StringComparer.Ordinal)
    {
        "human-decision-needed", "agent-needs-input", "needs-human-input", "steer-unanswered",
    };

    /// <summary>
    /// True when a docs-only evidence class could change the answer, so a list
    /// reads that class only for the cards that need it.
    /// </summary>
    public static bool NeedsEvidenceClass(ReviewAcceptanceHint hint)
        => hint.Evidence is not null && hint.Reasons.Any(reason => reason.Code == AcceptanceHintCodes.EvidenceMissing);

    public static ReviewAcceptanceHint Evaluate(TaskInfo card, ReviewProjectionView? projection)
    {
        ArgumentNullException.ThrowIfNull(card);
        var reasons = new List<AcceptanceHintReason>();
        void Refuse(string code, params AcceptanceHintFact[] facts)
            => reasons.Add(new(code, string.Join(' ', facts.Select(fact => fact.Detail)), facts));

        if (card.State != TaskStates.HumanReview)
            Refuse(AcceptanceHintCodes.NotInHumanReview, new AcceptanceHintFact(AcceptanceHintSources.Card,
                $"The card is in {card.State}; only a card in {TaskStates.HumanReview} can be accepted."));
        if (TaskKinds.IsDecision(card.Kind))
            Refuse(AcceptanceHintCodes.DecisionCard,
                new AcceptanceHintFact(AcceptanceHintSources.Card, "Decision cards stay with the Owner."));
        var decisions = OpenDecisions(card, projection).ToArray();
        if (decisions.Length > 0) Refuse(AcceptanceHintCodes.DecisionOpen, decisions);

        if (projection?.Attempts.FirstOrDefault() is not { } latest)
        {
            Refuse(AcceptanceHintCodes.EvidenceMissing,
                new AcceptanceHintFact(AcceptanceHintSources.ReviewOutcome, "No review attempt is recorded for this card."));
            return new(false, reasons, null);
        }

        var docsOnly = projection.AcceptanceEvidence is { Satisfied: true, EvidenceClass: DocsOnlyAcceptancePolicy.EvidenceClass } evidence
            && evidence.ReviewId == latest.AttemptId;
        var disputed = string.Equals(latest.Outcome, "concerns", StringComparison.OrdinalIgnoreCase);
        if (disputed)
            Refuse(AcceptanceHintCodes.EvidenceDisputed, new AcceptanceHintFact(AcceptanceHintSources.ReviewOutcome,
                $"The latest review ({latest.AttemptId}) reports concerns.", latest.Summary));
        var red = RedEvidence(card, projection, latest, disputed).ToArray();
        if (red.Length > 0) Refuse(AcceptanceHintCodes.EvidenceRed, red);
        else if (latest.BuildTestsResult != Passed && !docsOnly && !disputed)
            Refuse(AcceptanceHintCodes.EvidenceMissing, new AcceptanceHintFact(AcceptanceHintSources.BuildTests,
                $"Build and test evidence is not proven in {latest.AttemptId}.", latest.BuildTestsReason));

        return new(reasons.Count == 0, reasons, new AcceptanceHintEvidence(latest.AttemptId, latest.Plane, latest.Outcome,
            latest.BuildTestsResult, docsOnly ? DocsOnlyAcceptancePolicy.EvidenceClass : null, latest.SubjectSha, latest.ReportRef));
    }

    private static IEnumerable<AcceptanceHintFact> RedEvidence(
        TaskInfo card, ReviewProjectionView projection, ReviewAttempt latest, bool disputed)
    {
        if (!disputed && !string.Equals(latest.Outcome, "pass", StringComparison.OrdinalIgnoreCase))
            yield return new(AcceptanceHintSources.ReviewOutcome,
                $"The latest review ({latest.AttemptId}) has outcome {latest.Outcome ?? "none"}.", latest.Summary);
        if (latest.BuildTestsResult == "failed")
            yield return new(AcceptanceHintSources.BuildTests, $"Build and tests failed in {latest.AttemptId}.", latest.BuildTestsReason);
        foreach (var aspect in projection.BlockingAspects)
            yield return new(AcceptanceHintSources.ReviewAspect, $"Aspect {aspect.Aspect} blocks: {aspect.Reason}", aspect.Reason);
        if (projection.Delivery.Status == ReviewDeliveryStates.GateFailed)
            yield return new(AcceptanceHintSources.DeliveryGate,
                "The delivery gate failed" + Because(projection.Delivery.Reason), projection.Delivery.Reason);
        if (card.OrchestratorVerdict == "reissue")
            yield return new(AcceptanceHintSources.OrchestratorVerdict, "The orchestrator verdict is reissue.");
    }

    private static IEnumerable<AcceptanceHintFact> OpenDecisions(TaskInfo card, ReviewProjectionView? projection)
    {
        if (card.ParkedBlocker is { } blocker && DecisionBlockers.Contains(blocker.BlockerType))
            yield return new("parked-blocker", $"The card is parked on {blocker.BlockerType}" + Because(blocker.Reason), blocker.Reason);
        if (card.NeedsInput is { } input)
            yield return new("needs-input", $"The agent needs input: {input.FirstLine}.", input.FirstLine);
        // An escalation recorded on the timeline is disputed until the Owner resolves it.
        if (projection?.DecisionRequired is { Required: true, Source: "escalation-event" } pending)
            yield return new(pending.Source, $"A decision is pending ({pending.Source})" + Because(pending.Reason), pending.Reason);
        if (card.OrchestratorVerdict is "escalate" or "pending")
            yield return new(AcceptanceHintSources.OrchestratorVerdict, $"The orchestrator verdict is {card.OrchestratorVerdict}.");
        if (card.SteerPendingSince is { } since)
            yield return new("steer-pending",
                $"A steer has waited for an answer since {JsonSerializer.Serialize(since).Trim('"')}.");
    }

    private static string Because(string? reason) => string.IsNullOrEmpty(reason) ? "." : ": " + reason;
}
