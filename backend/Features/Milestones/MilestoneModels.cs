namespace AgentStudio.Milestones;

/// <summary>Where a milestone comes from (owner decision E9 of 13 December 2026).</summary>
public static class MilestoneSourceKinds
{
    public const string Release = "release";
    public const string Concept = "concept";
    public const string Goal = "goal";

    public static readonly IReadOnlyList<string> All = [Release, Concept, Goal];
}

/// <summary>What a milestone is about, set by the proposer (owner prototype update of 13 December 2026).</summary>
public static class MilestoneCategories
{
    public const string Ui = "ui";
    public const string Ops = "ops";
    public const string Governance = "governance";
    public const string Chat = "chat";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Ui, Ops, Governance, Chat, Other];
}

/// <summary>The <c>filter</c> values of <c>GET /api/projects/{projectName}/milestones</c>.</summary>
public static class MilestoneFilters
{
    /// <summary>Milestones the caller has not marked as seen.</summary>
    public const string Unread = "unread";
    /// <summary>Milestones confirmed by a team member, not by the owner.</summary>
    public const string Autonomous = "autonomous";
    public const string Ui = MilestoneCategories.Ui;
    public const string Ops = MilestoneCategories.Ops;

    public static readonly IReadOnlyList<string> All = [Unread, Autonomous, Ui, Ops];
}

/// <summary>Who decided a decision record: the owner, a team member, an operator account or the engine.</summary>
public static class MilestoneDeciderKinds
{
    public const string Owner = "owner";
    public const string TeamMember = "team-member";
    public const string Operator = "operator";
    public const string Engine = "engine";
}

public static class MilestoneCourseCorrectionStates
{
    public const string Open = "open";
    public const string Answered = "answered";
}

/// <summary>How a decision record is linked to a milestone.</summary>
public static class MilestoneDecisionRelations
{
    /// <summary>The record that confirmed or rejected the milestone.</summary>
    public const string Decision = "decision";
    /// <summary>A record of a card completed between the previous confirmed milestone and this one.</summary>
    public const string Card = "card";
    /// <summary>The record written for a course correction of the milestone.</summary>
    public const string CourseCorrection = "course-correction";
}

public static class MilestoneStates
{
    public const string Proposed = "proposed";
    public const string Confirmed = "confirmed";
    public const string Rejected = "rejected";
}

/// <summary>How the code comparison of a milestone came out.</summary>
public static class MilestoneCodeChangeStates
{
    /// <summary>Compared with the commit of the previous confirmed milestone.</summary>
    public const string Compared = "compared";
    /// <summary>The project had no confirmed milestone yet, so there is nothing to compare with.</summary>
    public const string FirstMilestone = "first-milestone";
    /// <summary>Git could not compare the two commits, for example because the earlier one is gone.</summary>
    public const string Unavailable = "unavailable";
}

/// <summary>
/// One milestone of a project (AGT-5024): a point of the development with its
/// source, commit, proposer and decision, and the code and UI comparison with
/// the previous confirmed milestone, both computed once when it was proposed.
/// </summary>
public sealed record Milestone(
    string Id,
    string Project,
    string Name,
    string SourceKind,
    string SourceRef,
    string Commit,
    string? Story,
    string ProposedBy,
    string State,
    string? DecisionRecordKey,
    DateTime CreatedAt,
    DateTime? DecidedAt,
    MilestoneCodeChange CodeChange,
    MilestoneUiChange UiChange)
{
    /// <summary>One of <see cref="MilestoneCategories"/>; set by the proposer.</summary>
    public string Category { get; init; } = MilestoneCategories.Other;
    /// <summary>The decider of the confirming or rejecting decision record, and the reason given.</summary>
    public string? DecidedBy { get; init; }
    /// <summary>One of <see cref="MilestoneDeciderKinds"/> for <see cref="DecidedBy"/>.</summary>
    public string? DecidedByKind { get; init; }
    /// <summary>A second decider on the confirming decision record, when it has one.</summary>
    public MilestoneSecondOpinion? SecondOpinion { get; init; }
    public string? DecisionReason { get; init; }
    /// <summary>The reason of the confirming decision; null unless the milestone is confirmed.</summary>
    public string? Pitch { get; init; }
    /// <summary>The previous confirmed milestone both comparisons start from; null for the first one.</summary>
    public string? PreviousMilestoneId { get; init; }
    /// <summary>Decision records linked to the milestone, each with its choice.</summary>
    public IReadOnlyList<MilestoneDecisionLink> Decisions { get; init; } = [];
    /// <summary>The users who marked the milestone as seen, in the order they did.</summary>
    public IReadOnlyList<string> SeenBy { get; init; } = [];
    public IReadOnlyList<MilestoneCourseCorrection> CourseCorrections { get; init; } = [];
    /// <summary>Token usage of the cards completed since the previous confirmed milestone, summed when proposed.</summary>
    public MilestoneUsage Usage { get; init; } = MilestoneUsage.None;
}

/// <summary>A second decider on the confirming decision record and its verdict.</summary>
public sealed record MilestoneSecondOpinion(string By, string Kind, string Verdict);

/// <summary>A decision record linked to a milestone, with its choice (null while the record is open).</summary>
public sealed record MilestoneDecisionLink(string Key, string? Choice, string? DecidedBy, string DecidedByKind,
    string Relation, string? CardKey = null);

/// <summary>An owner's course correction of a milestone; the team lead answers it on a later card.</summary>
public sealed record MilestoneCourseCorrection(string Id, string Text, string Author, DateTime At, string State,
    string DecisionRecordKey);

/// <summary>Tokens and list-price cost of a model, summed over calls.</summary>
public sealed record MilestoneModelUsage(string Model, long Tokens, decimal Cost);

/// <summary>
/// Token usage summed over the cards completed between the previous confirmed
/// milestone and the proposal. <see cref="AllPriced"/> is false when a call
/// had no catalog price, so <see cref="Cost"/> is a lower bound.
/// </summary>
public sealed record MilestoneUsage(int Cards, long Tokens, decimal Cost, bool AllPriced,
    IReadOnlyList<MilestoneModelUsage> Models)
{
    public static MilestoneUsage None { get; } = new(0, 0, 0m, true, []);
}

/// <summary>
/// Files changed and lines added and removed per area between
/// <see cref="FromCommit"/> and the milestone commit. <see cref="Areas"/> is
/// empty when <see cref="State"/> is not <see cref="MilestoneCodeChangeStates.Compared"/>;
/// <see cref="Note"/> then says why.
/// </summary>
public sealed record MilestoneCodeChange(
    string State,
    string? FromMilestoneId,
    string? FromCommit,
    string? Note,
    IReadOnlyList<MilestoneAreaChange> Areas)
{
    public int FilesChanged { get; init; }
    public int LinesAdded { get; init; }
    public int LinesRemoved { get; init; }
    /// <summary>The changed files that are tests, and their lines; see <see cref="MilestoneComparison.IsTestPath"/>.</summary>
    public int TestFilesChanged { get; init; }
    public int TestLinesAdded { get; init; }
    public int TestLinesRemoved { get; init; }
    /// <summary>Up to <see cref="MilestoneComparison.TopFileLimit"/> files with the most changed lines.</summary>
    public IReadOnlyList<MilestoneFileChange> TopFiles { get; init; } = [];
}

public sealed record MilestoneAreaChange(string Area, int FilesChanged, int LinesAdded, int LinesRemoved);

public sealed record MilestoneFileChange(string Path, int LinesAdded, int LinesRemoved);

/// <summary>The views with screenshots between the two milestones; <see cref="ViewsChanged"/> counts them.</summary>
public sealed record MilestoneUiChange(int ViewsChanged, IReadOnlyList<MilestoneViewChange> Views)
{
    public static MilestoneUiChange Of(IReadOnlyList<MilestoneViewChange> views) => new(views.Count, views);
}

/// <summary>
/// The earliest (before) and latest (after) screenshot of one view taken by
/// cards between the two milestones, and the Studio route when a screenshot names one.
/// </summary>
public sealed record MilestoneViewChange(string View, MilestoneScreenshot Before, MilestoneScreenshot After)
{
    public string? Route { get; init; }
}

public sealed record MilestoneScreenshot(string CardKey, DateTime TakenAt, string RelativePath, string Url, string Caption);

/// <summary>Body of <c>POST /api/projects/{projectName}/milestones</c>.</summary>
public sealed record MilestoneProposal(
    string? Name,
    string? SourceKind,
    string? SourceRef,
    string? Commit,
    string? Story,
    string? ProposedBy,
    string? Category = null);

/// <summary>
/// Body of <c>POST .../milestones/{id}/confirm</c> and <c>.../reject</c>. The
/// decider defaults to the calling principal; a team member that acts through
/// a service account names itself.
/// </summary>
public sealed record MilestoneDecisionRequest(string? Reason, string? DecidedBy = null,
    MilestoneSecondOpinionRequest? SecondOpinion = null);

/// <summary>A second opinion the confirming caller hands over; it is written as a second decider on the decision record.</summary>
public sealed record MilestoneSecondOpinionRequest(string? By, string? Verdict);

/// <summary>Body of <c>POST .../milestones/{id}/course-corrections</c>.</summary>
public sealed record MilestoneCourseCorrectionRequest(string? Text);

/// <summary>Answer of <c>GET /api/projects/{projectName}/milestones</c>.</summary>
public sealed record MilestoneList(IReadOnlyList<Milestone> Milestones, MilestoneSummary Summary, IReadOnlyList<MilestoneDay> Days);

/// <summary>
/// The Progress view's head numbers. <see cref="UnreadCount"/>,
/// <see cref="OpenCourseCorrections"/> and the autonomy numbers cover every
/// milestone of the project; <see cref="CodeChangeByArea"/> covers the listed ones.
/// </summary>
public sealed record MilestoneSummary(
    int UnreadCount,
    IReadOnlyList<MilestoneOpenCourseCorrection> OpenCourseCorrections,
    decimal? AutonomyShare,
    int TeamMemberDecisions,
    int OwnerDecisions,
    IReadOnlyList<MilestoneAreaChange> CodeChangeByArea);

public sealed record MilestoneOpenCourseCorrection(string MilestoneId, string Id, string Text, string Author, DateTime At,
    string DecisionRecordKey);

/// <summary>One UTC calendar day of the listed milestones, by their <c>createdAt</c>.</summary>
public sealed record MilestoneDay(string Date, int MilestoneCount, int LinesAdded, int LinesRemoved, int ViewsChanged,
    long Tokens, decimal Cost, IReadOnlyList<MilestoneModelUsage> Models);
