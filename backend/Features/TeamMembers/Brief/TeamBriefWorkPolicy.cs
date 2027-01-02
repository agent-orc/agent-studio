using AgentStudio.Milestones;

namespace AgentStudio.TeamMembers;

/// <summary>The decisions of the Work tab (AGT-5418) over plain facts; <see cref="TeamBriefReadModel"/> reads the facts.</summary>
internal static class TeamBriefWorkPolicy
{
    /// <summary>What became of a proposed milestone.</summary>
    internal static string MilestoneOutcome(string state) => state switch
    {
        MilestoneStates.Proposed => TeamBriefOutcomes.WaitsForYou,
        MilestoneStates.Confirmed => TeamBriefOutcomes.Accepted,
        _ => TeamBriefOutcomes.Rejected,
    };

    /// <summary>What became of the proposals of one session: an open one first, then an accepted, then a rejected one.</summary>
    internal static string ProposalOutcome(IReadOnlyCollection<string> states)
        => states.Any(TeamMemberItemStates.IsDecidable) ? TeamBriefOutcomes.WaitsForYou
            : states.Any(state => state is "accepted" or "changed" or "resolved") ? TeamBriefOutcomes.Accepted
            : states.Contains("rejected") ? TeamBriefOutcomes.Rejected : TeamBriefOutcomes.NothingToDo;

    /// <summary>Why a session failed, as a sentence of the shared table; its neutral text speaks of a session that waits.</summary>
    internal static string FailureReason(string? reason)
        => reason is not null && TeamMemberRunReasons.Describes(reason)
            ? TeamMemberRunReasons.Text(reason) : "The session ended with an error.";

    /// <summary>The kind of a session; <paramref name="rhythm"/> is the report period of its member.</summary>
    internal static string Kind(string? cause, bool retry, TimeSpan? rhythm)
        => retry ? TeamBriefSessionKinds.SecondTry
            : cause == TeamMemberSchedulingService.ManualRunTrigger ? TeamBriefSessionKinds.Asked
            : GoalOccurrence.IsGoal(cause) ? TeamBriefSessionKinds.GoalCheck
            : TeamMemberSchedulingService.IsBaseRhythm(cause) && rhythm == TimeSpan.FromDays(7)
                ? TeamBriefSessionKinds.WeeklyLook : TeamBriefSessionKinds.RegularLook;

    /// <summary>
    /// The next session about the subject of a failed one (<paramref name="goal"/>, or null for the member's own look).
    /// Null when a later session succeeded, because that was the next try, or when none is planned.
    /// </summary>
    internal static DateTime? NextTry(DateTime failedAt, string? goal, IEnumerable<TeamMemberOccurrenceReceipt> sessions,
        IEnumerable<TeamMemberPlannedSession> planned)
        => sessions.Any(later => later.State == TeamMemberOccurrenceStates.Completed && later.FinishedAtUtc > failedAt
                && !RoundOccurrence.IsRound(later.WakeCause) && GoalOccurrence.Target(later) == goal) ? null
            : planned.Where(session => session.Target == goal).Select(session => (DateTime?)session.AtUtc).Min();
}
