namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5416: why a claim passed over an admitted session. A condition that cannot change any more for
/// this session ends it; any other condition leaves it admitted until the claim window closes.
/// </summary>
internal static class TeamMemberClaimSkip
{
    internal const string MemberNotRunning = "member-not-running";
    internal const string MemberVersionChanged = "member-version-changed";
    internal const string NoProjectInScope = "no-project-in-scope";
    internal const string InvestigationNotAllowed = "investigation-not-allowed";
    internal const string GoalNotOpen = "goal-not-open";
    /// <summary>Set by the sweep, or by a claim that sees the new lead first.</summary>
    internal const string GoalLeadChanged = "goal-lead-changed";

    internal const string MemberNotOnboarded = "member-not-onboarded";
    internal const string NoModelRoute = "no-model-route";
    internal const string CardPlanningNotSupported = "card-planning-not-supported";
    internal const string FleetDiagnosisNotSupported = "fleet-diagnosis-not-supported";
    internal const string DesignWalkNotSupported = "design-walk-not-supported";
    internal const string DesignWalkMaterialMissing = "design-walk-material-missing";
    /// <summary>The goal store could not be read, so nothing is known about the goal.</summary>
    internal const string GoalNotReadable = "goal-not-readable";
    /// <summary>The figures of a morning round session are still being collected.</summary>
    internal const string RoundGroundsPending = "round-grounds-pending";

    /// <summary>The log entry kind of a recorded skip.</summary>
    internal const string LogKind = "no-call";

    internal static bool EndsSession(string code) => code is MemberNotRunning or MemberVersionChanged
        or NoProjectInScope or InvestigationNotAllowed or GoalNotOpen or GoalLeadChanged;

    internal static bool IsCode(string? reason) => reason is not null && (EndsSession(reason)
        || reason is MemberNotOnboarded or NoModelRoute or CardPlanningNotSupported or FleetDiagnosisNotSupported
            or DesignWalkNotSupported or DesignWalkMaterialMissing or GoalNotReadable or RoundGroundsPending);

    /// <summary>The member's own state, checked before anything the host offers.</summary>
    internal static string? Member(TeamMemberActivationV1? activation, TeamMemberOccurrenceReceipt receipt) =>
        activation is not { State: TeamMemberStates.Active or TeamMemberStates.Shadow } ? MemberNotRunning
        : activation.DescriptorRevision != receipt.DescriptorRevision ? MemberVersionChanged
        : activation.Hiring is { Onboarded: false } ? MemberNotOnboarded : null;
}
