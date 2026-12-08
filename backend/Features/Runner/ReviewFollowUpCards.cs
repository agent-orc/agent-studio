using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Card text of the linked review follow-ups (<c>review-concern-follow-up</c>,
/// <c>review-budget-follow-up</c>) in the shared <see cref="CardBrief"/> form.
/// The local review orchestrator and the remote review plane build the same card.
/// </summary>
internal static class ReviewFollowUpCards
{
    public static CardBrief Concerns(string sourceKey, string reviewAttemptId, IReadOnlyList<ReviewFollowUpFinding> findings) => new(
        Summary: $"Review {reviewAttemptId} found actionable concerns in {sourceKey} after the card had been accepted or integrated. "
            + $"This linked follow-up fixes exactly those concerns. The accepted delivery of {sourceKey} is not reopened.",
        Goal: $"Fix the actionable review concerns that review {reviewAttemptId} found in {sourceKey}.",
        Why: $"Source card: {sourceKey}. The source was already accepted or integrated, so do not reopen or rewrite its accepted delivery.\n\n"
            + ReviewFindingDataBlock.RenderAspectFindings(findings),
        Do: "Fix exactly the actionable concerns under Why and nothing else. Preserve unrelated behavior. "
            + "Run the relevant deterministic verification, then end with [[TASK_DONE]].",
        NotInThisCard: $"Reopening or rewriting the accepted delivery of {sourceKey}, and any change unrelated to the concerns.",
        Acceptance: "- Each concern under Why is fixed or answered with evidence.\n- The relevant deterministic verification passes.");

    public static CardBrief Budget(string sourceKey, ReviewRoundBudgetDecision budget, string findings) => new(
        Summary: $"Review round {budget.RoundNumber} of {budget.MaximumRounds} spent the review budget of {sourceKey} at {budget.SpentBy}. "
            + "This linked follow-up addresses the findings that were still open. "
            + "Later review attempts of the source append their open findings to this card.",
        Goal: $"Address the review findings of {sourceKey} that remained open when its review budget was spent.",
        Why: $"Review round {budget.RoundNumber} of {budget.MaximumRounds} spent the source card's budget at {budget.SpentBy}. "
            + $"Source card: {sourceKey}.\n\n{findings}",
        Do: "Address the open findings under Why in this follow-up.",
        NotInThisCard: $"Reopening the delivery of {sourceKey}; findings that already passed review.",
        Acceptance: "- Each finding under Why is resolved or answered with evidence.\n- The relevant deterministic verification passes.");
}
