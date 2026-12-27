using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.Cli;

/// <summary>Status values of a distribution round (AGT-5246).</summary>
public static class DistributionRoundStatus
{
    /// <summary>Not evaluated further: fewer than two providers have fresh readings. No decision record.</summary>
    public const string Skipped = "skipped";
    /// <summary>Saved; its decision record is not written yet.</summary>
    public const string Recording = "recording";
    /// <summary>A shadow round: recorded, nothing applied.</summary>
    public const string Recorded = "recorded";
    /// <summary>A team round: recorded, waiting up to 10 minutes for the team member's choice (AGT-5247).</summary>
    public const string AwaitingMember = "awaiting-member";
    /// <summary>Recorded; the chosen moves are being applied.</summary>
    public const string Applying = "applying";
    public const string Applied = "applied";
    public const string Undone = "undone";
}

/// <summary>The state of one provider window as the round read it.</summary>
public sealed record DistributionWindowState(string CliType, string? SubscriptionKey, string WindowLabel,
    DateTime? ResetAt, string State, int EffectiveCeiling, int MoveLimit);

/// <summary>
/// One chosen move of a round. <see cref="Project"/> is the card's project, or the project whose feed
/// records an allowance. <see cref="Result"/> is <c>applied</c> or the applier's refusal; null until
/// the applier answered. <see cref="Undo"/> is the outcome of a round undo. <see cref="AllowedId"/> is the
/// id of the move in the round's allowed set and <see cref="Reason"/> the team member's one-sentence
/// reason for choosing it (AGT-5247).
/// </summary>
public sealed record DistributionRoundMove(DistributionAction Action, string? Project, string? MoveId = null,
    string? Result = null, string? Undo = null, string? AllowedId = null, string? Reason = null)
{
    public const string AppliedResult = "applied";
    public const string FailedPrefix = "failed:";

    public bool IsApplied => Result == AppliedResult;
    public bool UndoFailed => Undo?.StartsWith(FailedPrefix, StringComparison.Ordinal) == true;
}

/// <summary>
/// What a team member reads about one allowed move (AGT-5247): its id, the card's or step's project, the
/// card title, and the card's provider fit with the fit table rule ids.
/// </summary>
public sealed record DistributionMoveNote(string MoveId, string? Project, string? Title = null, string? Fit = null,
    IReadOnlyList<string>? FitRuleIds = null);

/// <summary>The team member whose <c>distribution.plan</c> a team round applied, and when it arrived (AGT-5247).</summary>
public sealed record DistributionMemberChoice(string MemberId, DateTime At, IReadOnlyList<DistributionPlanMove> Moves);

/// <summary>
/// One distribution round (AGT-5246, QD-D6 option B): the readings and window states it used, the
/// allowed moves, the chosen moves with their outcome, the refused candidates with reason codes, the
/// mode and the rule revision. <see cref="Applies"/> is true in a mode that applies moves;
/// <see cref="Applied"/> turns true once every chosen move has an applier answer.
/// In <c>team</c> mode (AGT-5247) <see cref="RulePlan"/> keeps the rule-only plan next to the chosen
/// moves, <see cref="MoveNotes"/> what the member reads, <see cref="MemberDeadline"/> when the round
/// stops waiting, <see cref="Member"/> the member's accepted choice and <see cref="FallbackReason"/>
/// why the rule-only plan applied instead.
/// </summary>
public sealed record DistributionRound(string Id, DateTime At, string Trigger, string Mode, string Status,
    string RuleRevision, string Chooser, bool Applies, IReadOnlyList<QuotaOutlookWindow> Readings,
    IReadOnlyList<DistributionWindowState> Windows, IReadOnlyList<DistributionAction> AllowedMoves,
    IReadOnlyList<DistributionRefusal> RefusedCandidates, IReadOnlyList<DistributionRoundMove> ChosenMoves,
    string? SkipReason = null, int Repeats = 0, string? DecisionRecordId = null, bool Applied = false,
    DateTime? UndoneAt = null, string? UndoneBy = null, IReadOnlyList<DistributionRoundMove>? RulePlan = null,
    IReadOnlyList<DistributionMoveNote>? MoveNotes = null, DateTime? MemberDeadline = null,
    DistributionMemberChoice? Member = null, string? FallbackReason = null)
{
    /// <summary>The policy decision the round's appliers check each move against.</summary>
    public DistributionDecision Decision() =>
        new([], AllowedMoves, RefusedCandidates, ChosenMoves.Select(move => move.Action).ToArray());
}

/// <summary>Applies and undoes the chosen moves of a round through the AGT-5243 to AGT-5245 appliers.</summary>
public interface IDistributionMoveApplier
{
    DistributionRoundMove Apply(DistributionRound round, DistributionRoundMove move);

    DistributionRoundMove Undo(DistributionRoundMove move, string actor);
}

/// <summary>
/// The facts of one round. <see cref="CardProjects"/> maps a card key to its project;
/// <see cref="FeedProject"/> is the project whose operator feed records an allowance.
/// <see cref="CardTitles"/> maps a card key to its title for the team member's input (AGT-5247).
/// </summary>
public sealed record DistributionRoundInput(DistributionFacts Facts, IReadOnlyDictionary<string, string> CardProjects,
    string? FeedProject, IReadOnlyDictionary<string, string>? CardTitles = null);

/// <summary>Collects the facts of a round from the outlook, the Ready cards and the review step routes.</summary>
public interface IDistributionRoundInputs
{
    /// <summary>The quota outlook windows only; cheap enough for the minute tick.</summary>
    IReadOnlyList<QuotaOutlookWindow> Windows(DateTime now);

    DistributionRoundInput Collect(DateTime now);
}
