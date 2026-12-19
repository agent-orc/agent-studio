using AgentStudio.Goals;

namespace AgentStudio.TeamMembers;

internal sealed record HiringGap(string Kind, string Summary, string? RoleId, string? GoalProject = null);
internal sealed record HiringChoice(string Id, string Name);
internal sealed record HiringBrief(string Partner, HiringGap? Gap, HiringAnswers? Suggested,
    IReadOnlyList<HiringChoice> Roles, IReadOnlyList<HiringChoice> Places, IReadOnlyList<HiringChoice> Managers,
    double? SimilarLowUsd, double? SimilarHighUsd, IReadOnlyList<HiringProbation> Probations, IReadOnlyList<HiringPending> Pending);
internal sealed record HiringAnswers(string Focus, string RoleId, string PlaceId, string Autonomy,
    int RhythmDays, decimal WeeklyBudgetUsd, string ReportsTo, string Limits);
internal sealed record HiringCandidate(string Id, string Name, string Role, string Model, string Level,
    int RhythmDays, string Autonomy, int Thoroughness, double Speed, decimal WeeklyUsd,
    decimal? TrialUsd, string CostBasis, string CoverNote);
internal sealed record HiringShortlist(string Id, HiringAnswers Answers, IReadOnlyList<HiringCandidate> Candidates,
    string RoleRevision);
internal sealed record HiringPending(string Id, string Candidate, string Name);
internal sealed record HiringSelection(string Id, string Candidate, IReadOnlyList<string>? Rights = null, string? Reason = null);
internal sealed record HiringTrial(string State, decimal EstimatedUsd, string? Report = null, decimal? ActualUsd = null);
internal sealed record HiringResult(TeamEditorMember Member, string? Goal, TeamEditorState Team, string? DecisionId = null);
internal sealed record HiringPendingApproval(string DecisionId, string Status = "pending-owner");
internal sealed record HiringProbation(string Id, string Name, DateTime EarliestReviewUtc,
    string? ReportId, HiringAnswers Answers);
internal sealed record HiringReview(string MemberId, string ReportId, string Choice,
    string? Autonomy = null, int? RhythmDays = null, decimal? WeeklyBudgetUsd = null,
    string? ReportsTo = null, string? Limits = null);
internal sealed record HiringAdjustment(string Autonomy, int RhythmDays, decimal WeeklyBudgetUsd,
    string ReportsTo, string Limits, TeamMemberAllowanceOverrideV1 Allowance);

public sealed record TeamMemberHiring(string ShortlistId, string Candidate, string Focus, string Limits, string Model,
    string Level, int RhythmDays, decimal WeeklyBudgetUsd, string ReportsTo, string Autonomy,
    string? GoalProject, DateTime ReviewFromUtc, bool Onboarded = false, bool Kept = false,
    string? LastReviewedReport = null, string? DraftGoal = null, decimal? EstimatedWeeklyUsd = null,
    IReadOnlyList<string>? TeamRights = null, string? ChangeSource = null)
{
    internal bool IsShadow => !Kept;
    internal GoalDraftRequest Goal() => new(GoalProject, Focus, GoalContracts.Outcome,
        "Evidence of progress in the team member's regular report.", "Owner confirms the target after reviewing the draft.");

    internal TeamMemberDescriptorV1 Apply(TeamMemberDescriptorV1 descriptor)
    {
        var period = FormattableString.Invariant($"P{RhythmDays}D");
        return descriptor with
        {
            Cadence = descriptor.Cadence with { Report = period, Window = period, Days = null, Investigation = null },
            Model = descriptor.Model with { Thinking = Level },
        };
    }
}

public sealed record TeamMemberShadowEffect(string Kind, string Description);
