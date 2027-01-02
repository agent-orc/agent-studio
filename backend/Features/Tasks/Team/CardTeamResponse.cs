using AgentStudio.Review;

namespace AgentStudio.Tasks;

/// <summary>
/// What the team says about one card (AGT-5870), <c>GET /api/tasks/{jobId}/team</c>: a statement per
/// staffed role, what proves each acceptance condition, and what every review round checked. Built
/// from stored facts without a model call.
/// </summary>
/// <param name="Revision">Changes when a shown value changes.</param>
/// <param name="Recommendation">The verdict of the review lead on this delivery; null without one.</param>
/// <param name="MayCheck">Whether the caller may answer an objection, which needs the right to accept the card.</param>
public sealed record CardTeamResponse(string Revision, IReadOnlyList<CardStatement> Statements,
    CardTeamRecommendation? Recommendation, CardConditions Conditions, IReadOnlyList<CardReviewRound> Rounds, bool MayCheck);

/// <summary>Values of <see cref="CardStatement.State"/>.</summary>
public static class CardStatementStates
{
    public const string Fits = "fits";
    public const string Objection = "objection";
    public const string DoesNotFit = "does-not-fit";
    public const string Waits = "waits";
}

/// <param name="RoleId">The role, such as <c>quality-lead</c>.</param>
/// <param name="Role">The title of the role. The review role is named "Review" in the team; here its holder is the "Review lead", as in the chat.</param>
/// <param name="MemberId">The instance that the chat and the picture address.</param>
/// <param name="PortraitUrl">The picture the team file gives the member; null without one.</param>
/// <param name="State">A <see cref="CardStatementStates"/> value.</param>
/// <param name="Objections">How many objections <see cref="CardStatementStates.Objection"/> counts, else 0.</param>
/// <param name="Headline">One sentence of at most <see cref="CardStatementPolicy.HeadlineLimit"/> characters.</param>
/// <param name="Revision">Changes when this statement changes.</param>
public sealed record CardStatement(string RoleId, string Role, string MemberId, string Name, string? PortraitUrl, string State, int Objections,
    string Headline, string Text, CardStatementSource Source, string Revision);

/// <param name="Label">The record the statement is built from, such as <c>Review round 3, Requirements and Look</c>.</param>
/// <param name="At">When that record was written; null when none tells.</param>
public sealed record CardStatementSource(string Label, DateTimeOffset? At);

/// <param name="Choice"><c>accept</c> or <c>reject</c>.</param>
public sealed record CardTeamRecommendation(string MemberId, string Name, string Choice, DateTimeOffset At);

/// <summary>The acceptance conditions of the brief as the latest review of the delivery answered them.</summary>
/// <param name="Recorded">False when no review answered them: before the first review, or when the review is older than the list.</param>
/// <param name="AttemptId">The attempt with the answers; null when they are not recorded.</param>
public sealed record CardConditions(bool Recorded, string? AttemptId, int? Round, DateTimeOffset? At, IReadOnlyList<CardCondition> Items)
{
    internal int Unresolved => Items.Count(item => item.Objects);
}

/// <param name="State">A <see cref="AgentStudio.TaskServer.Contracts.ReviewConditionStates"/> value as the review left it; null when not recorded.</param>
/// <param name="Kind">A <see cref="AgentStudio.TaskServer.Contracts.ReviewProofKinds"/> value.</param>
/// <param name="Reason">Why Studio set the condition to open.</param>
/// <param name="Check">The later check that resolved the objection. The entry of the review stays as it was.</param>
public sealed record CardCondition(int Number, string Text, string? State, string? Proof, string? Kind, string? Reference,
    string? Reason, CardConditionCheck? Check)
{
    internal bool Objects => State is not null and not AgentStudio.TaskServer.Contracts.ReviewConditionStates.Proven && Check is null;
}

/// <param name="By">The name of the person or member that checked the condition.</param>
public sealed record CardConditionCheck(string By, DateTimeOffset At, string Reason);

/// <summary>Values of <see cref="CardReviewRound.Result"/>.</summary>
public static class CardReviewResults
{
    public const string Passed = "passed";
    public const string Remarks = "remarks";
    public const string Failed = "failed";
    public const string CouldNotRun = "could-not-run";
}

/// <param name="Number">The same number as on the Tests tab.</param>
/// <param name="Result">A <see cref="CardReviewResults"/> value.</param>
/// <param name="Summary">What the round itself reports, null when it says nothing.</param>
public sealed record CardReviewRound(int Number, string AttemptId, string Result, DateTimeOffset FinishedAt, string? Machine,
    string? Summary, IReadOnlyList<CardReviewAspect> Aspects);

/// <summary>Values of <see cref="CardReviewAspect.Topic"/>, in the order of the rows.</summary>
public static class CardReviewTopics
{
    public const string Requirements = "requirements";
    public const string Code = "code";
    public const string Documentation = "documentation";
    public const string Tests = "tests";
    public const string Look = "look";
    /// <summary>A check outside the five rows, such as build and tests. Listed only when it did not pass.</summary>
    public const string Checks = "checks";

    internal static string? Of(string aspect) => aspect.ToLowerInvariant() switch
    {
        "requirement-fit" or "concept-fit" => Requirements,
        "code-quality" => Code,
        "documentation-impact" or "documentation-fit" => Documentation,
        "tests-and-evidence" => Tests,
        "visual-review" => Look,
        _ => null,
    };
}

/// <param name="Aspect">The id of the review aspect.</param>
/// <param name="State"><c>passed</c>, <c>remarks</c> or <c>failed</c>, from <see cref="CardReviewResults"/>; null when it did not apply.</param>
/// <param name="CarriedOver">The round took the verdict from an earlier one.</param>
public sealed record CardReviewAspect(string Topic, string Aspect, string? State, string Summary, bool CarriedOver);

/// <param name="AttemptId">The attempt whose answer the caller saw.</param>
public sealed record CheckConditionRequest(string? AttemptId, int Number, string? Reason);
