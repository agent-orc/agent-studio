namespace AgentStudio.DecisionRecords;

/// <summary>
/// AGT-4980: the Organisation department of each team watches its team's change records (owner
/// decisions E58, E59). It writes the expected effect after a change, a verdict once the window
/// closes, and on the outcome "worse" a revert proposal to whoever made the change.
/// </summary>
public static class StudioChangeWatch
{
    /// <summary>Step kind of the expected effect on a change or team-change record.</summary>
    public const string ExpectedEffectKind = "expected-effect";
    /// <summary>Step kind of the verdict on a change or team-change record.</summary>
    public const string VerdictKind = "change-verdict";
    /// <summary>First step kind of a revert proposal record.</summary>
    public const string RevertProposalKind = "revert-proposal";
    /// <summary>Step kind of the addressee's answer to a revert proposal.</summary>
    public const string RevertDecisionKind = "revert-decision";

    /// <summary>Event queued in the same transaction as a new change or team-change record.</summary>
    internal const string ChangeEvent = "change";
    /// <summary>Event queued when the effect window of a change closes.</summary>
    internal const string WindowClosedEvent = "window-closed";

    /// <summary>An expectation written more than this after its change is marked as written after the change.</summary>
    internal static readonly TimeSpan LateExpectation = TimeSpan.FromDays(1);

    internal static string RevertSource(string changeDecisionId) =>
        StudioDecisionWriter.Source(RevertProposalKind, changeDecisionId);
}

/// <summary>What the department recommends in a verdict.</summary>
public static class StudioChangeRecommendations
{
    public const string Keep = "keep";
    public const string WatchLonger = "watch-longer";
    public const string Revert = "revert";
}

/// <summary>The one action a revert proposal offers.</summary>
public static class StudioRevertActions
{
    /// <summary>The undo of a team change (AGT-4971): hire, retirement or team edit.</summary>
    public const string UndoTeamChange = "undo-team-change";
    /// <summary>Make the version before the change current again through the object's own save.</summary>
    public const string RestoreVersion = "restore-version";
}

/// <summary>One figure the department expects to move: <c>better</c>, <c>worse</c> or <c>unchanged</c>.</summary>
public sealed record StudioExpectedFigure(string Figure, string Label, string Direction, string Reason);

/// <summary>
/// The expected effect of a change, written by the Organisation department of <c>Team</c> in its
/// next run after the change. <c>WrittenAfterChange</c> marks an expectation written more than one
/// day after the change was saved.
/// </summary>
public sealed record StudioExpectedEffect(string Team, string Author, IReadOnlyList<StudioExpectedFigure> Figures,
    string Reason, DateTime WrittenAtUtc, bool WrittenAfterChange);

/// <summary>One expected figure against its measured movement: <c>met</c>, <c>missed</c> or <c>unknown</c>.</summary>
public sealed record StudioVerdictComparison(string Figure, string Label, string Expected, string Movement, string Result);

/// <summary>
/// The department's verdict after the window closed: outcome, comparison with its expected effect,
/// what else changed in the window and one recommendation.
/// </summary>
public sealed record StudioChangeVerdict(string Team, string Author, string Outcome,
    IReadOnlyList<StudioVerdictComparison> Comparison, IReadOnlyList<StudioEffectOverlap> AlsoChanged,
    string Recommendation, string Reason, DateTime WrittenAtUtc)
{
    /// <summary>The open revert proposal written with a verdict of outcome "worse".</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RevertProposalId { get; init; }
}

/// <summary>
/// The first step of a revert proposal record. <c>AddresseeKind</c> is <c>owner</c> or
/// <c>team-member</c> (the team top holding <c>team.edit</c>); only the addressee decides.
/// </summary>
public sealed record StudioRevertProposal(string ChangeDecisionId, string ObjectKind, string ObjectId,
    string? RestoreVersion, string Action, string AddresseeKind, string Addressee, string Team, string Outcome,
    IReadOnlyList<StudioEffectFigure> Figures);

/// <summary>A verdict as the magazine section "Changes and effects" lists it.</summary>
public sealed record StudioVerdictSummary(string Recommendation, string Reason, string? RevertProposalId);

internal sealed record ChangeWatchEvent(string DecisionId, string Kind, DateTime QueuedAtUtc);

internal sealed record RevertDecisionRequest(string? Choice, string? Reason);

/// <summary>AGT-5592: the optional comment of the Owner; the call also works without a body.</summary>
internal sealed record ApproveTeamHireRequest(string? Reason);
