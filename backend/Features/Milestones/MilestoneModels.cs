namespace AgentStudio.Milestones;

/// <summary>Where a milestone comes from (owner decision E9 of 13 December 2026).</summary>
public static class MilestoneSourceKinds
{
    public const string Release = "release";
    public const string Concept = "concept";
    public const string Goal = "goal";

    public static readonly IReadOnlyList<string> All = [Release, Concept, Goal];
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
    IReadOnlyList<MilestoneViewChange> UiChange)
{
    /// <summary>The team lead or operator who confirmed or rejected it, and the reason given.</summary>
    public string? DecidedBy { get; init; }
    public string? DecisionReason { get; init; }
    /// <summary>The previous confirmed milestone both comparisons start from; null for the first one.</summary>
    public string? PreviousMilestoneId { get; init; }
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
    IReadOnlyList<MilestoneAreaChange> Areas);

public sealed record MilestoneAreaChange(string Area, int FilesChanged, int LinesAdded, int LinesRemoved);

/// <summary>The earliest (before) and latest (after) screenshot of one view taken by cards between the two milestones.</summary>
public sealed record MilestoneViewChange(string View, MilestoneScreenshot Before, MilestoneScreenshot After);

public sealed record MilestoneScreenshot(string CardKey, DateTime TakenAt, string RelativePath, string Url, string Caption);

/// <summary>Body of <c>POST /api/projects/{projectName}/milestones</c>.</summary>
public sealed record MilestoneProposal(
    string? Name,
    string? SourceKind,
    string? SourceRef,
    string? Commit,
    string? Story,
    string? ProposedBy);

/// <summary>
/// Body of <c>POST .../milestones/{id}/confirm</c> and <c>.../reject</c>. The
/// decider defaults to the calling principal; a team member that acts through
/// a service account names itself.
/// </summary>
public sealed record MilestoneDecisionRequest(string? Reason, string? DecidedBy = null);
