using System.Text.Json.Serialization;
using AgentStudio.Review;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5490: why a finished, integrated card waits for the Owner. The Decisions
/// page and the phone show the same sentence. It grants nothing: the desk
/// acceptance routes keep their permission, evidence and step-up checks.
/// </summary>
public sealed record OwnerAcceptance(IReadOnlyList<string> Codes, string Sentence, bool Selectable)
{
    /// <summary>The card in short words; null when the card has nothing beyond its title.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShortVersion { get; init; }

    /// <summary>Null when no later green full check contains the delivery.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OwnerAcceptanceCheck? LaterCheck { get; init; }
}

public sealed record OwnerAcceptanceCheck(string Sentence, string RunId, string TipSha, DateTimeOffset FinishedAtUtc, string Href);

internal static class OwnerAcceptancePolicy
{
    internal const string OpenQuestion = "The card still has an open question.";
    internal const string DevelopRed = "The review failed because develop was red at that time, not because of this card.";
    internal const string MissingEvidence = "There is no proof that build and tests passed for this delivery.";
    internal const string LaterCheckGreen = "A later full check with this change was green.";
    private const int FindingLimit = 200;

    /// <summary>
    /// The row of one card, or null when the card is not in the group: its
    /// delivery is not integrated, or nothing in the hint needs the Owner.
    /// </summary>
    internal static OwnerAcceptance? Describe(TaskInfo card, CardAcceptanceFacts facts, string projectId)
    {
        // A concept that waits for its concept review has its own group (AGT-5018).
        if (facts.Hint.Acceptable || card.ConceptReview is not null
            || facts.Integration is not { Status: IntegrationStatuses.Integrated } integration) return null;
        var codes = facts.Hint.Reasons.Select(reason => reason.Code).ToArray();
        var open = codes.Contains(AcceptanceHintCodes.DecisionOpen) || codes.Contains(AcceptanceHintCodes.DecisionCard);
        var shortVersion = PlainReason.OfCard(card);
        return new(codes, open ? OpenQuestion : Sentence(facts.Hint), Selectable: !open)
        {
            ShortVersion = shortVersion == PlainReason.OfCard(card with { ShortVersion = null, Summary = null }) ? null : shortVersion,
            LaterCheck = LaterCheck(integration.FullCheck, facts, projectId),
        };
    }

    private static string Sentence(ReviewAcceptanceHint hint)
    {
        var develop = false;
        AcceptanceHintFact? problem = null;
        foreach (var reason in hint.Reasons.Where(reason => reason.Code != AcceptanceHintCodes.NotInHumanReview))
        foreach (var fact in reason.Facts)
        {
            if (IsDevelopRed(fact, hint.Evidence)) develop = true;
            // A named aspect says more than the outcome it caused.
            else if (reason.Code != AcceptanceHintCodes.EvidenceMissing && (problem is null || Rank(fact) < Rank(problem)))
                problem = fact;
        }
        if (problem is not null) return $"The last review found a problem: {Finding(problem, hint)}";
        return develop ? DevelopRed : MissingEvidence;
    }

    private static bool IsDevelopRed(AcceptanceHintFact fact, AcceptanceHintEvidence? evidence) => fact.Source switch
    {
        AcceptanceHintSources.ReviewOutcome => IntegrationBranchRedFinding.IsIntegrationBranchDefect(evidence?.Outcome),
        AcceptanceHintSources.BuildTests => evidence?.BuildTests == TaskScopedTestEvidenceReader.IntegrationRedResult,
        _ => false,
    };

    private static int Rank(AcceptanceHintFact fact) => fact.Source switch
    {
        AcceptanceHintSources.ReviewAspect => 0,
        AcceptanceHintSources.BuildTests => 1,
        AcceptanceHintSources.DeliveryGate => 2,
        AcceptanceHintSources.ReviewOutcome => 3,
        _ => 4,
    };

    private static string Finding(AcceptanceHintFact fact, ReviewAcceptanceHint hint)
    {
        var text = DecisionShortText.Sentence(fact.Finding, FindingLimit);
        if (text.Length == 0)
            text = fact.Source switch
            {
                AcceptanceHintSources.BuildTests => "build or tests failed",
                AcceptanceHintSources.DeliveryGate => "the delivery gate failed",
                AcceptanceHintSources.OrchestratorVerdict => "the review asked for another round",
                _ => hint.Reasons.Any(reason => reason.Code == AcceptanceHintCodes.EvidenceDisputed)
                    ? "it still has open concerns" : "the delivery did not pass",
            };
        return text[^1] is '.' or '!' or '?' or '…' ? text : text + ".";
    }

    /// <summary>
    /// A check that ended before the review is not later news about its finding,
    /// and a review without a recorded time cannot be compared. Without any
    /// review the check only has to contain the delivery.
    /// </summary>
    private static OwnerAcceptanceCheck? LaterCheck(TaskFullCheck? check, CardAcceptanceFacts facts, string projectId)
        => check is null || facts.Hint.Evidence is not null
            && !(facts.ReviewedAt is { } at && check.FinishedAtUtc.UtcDateTime > at.ToUniversalTime()) ? null
            : new(LaterCheckGreen, check.RunId, check.TipSha, check.FinishedAtUtc,
                $"/projects/{Uri.EscapeDataString(projectId)}/deploy?view=operations&afterMergeRun={Uri.EscapeDataString(check.RunId)}");
}
