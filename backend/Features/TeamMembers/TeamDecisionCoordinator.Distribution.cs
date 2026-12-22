using AgentStudio.Cli;
using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.TeamMembers;

/// <summary>
/// A team member's typed proposal of kind <c>distribution.plan</c> (AGT-5247): the round it answers and an
/// ordered list of allowed move ids, each with a one-sentence reason.
/// </summary>
public sealed record TeamDistributionPlanProposal(string RoundId, IReadOnlyList<DistributionPlanMove?>? Moves);

/// <summary>
/// The coordinator's answer to a <c>distribution.plan</c>. <see cref="Error"/> is null when the round applied
/// the plan; <see cref="RejectedIds"/> names the move ids outside the round's allowed set.
/// </summary>
internal sealed record TeamDistributionPlanResult(string? Error, IReadOnlyList<string> RejectedIds, DistributionRound? Round)
{
    internal bool Applied => Error is null;
}

public sealed partial class TeamDecisionCoordinator
{
    internal const string DistributionPlanNotGranted = "distribution-plan-not-granted";
    internal const string DistributionMemberShadow = "member-shadow";

    /// <summary>
    /// Routes a Quota steward's <c>distribution.plan</c> to the round it names. The member must be the
    /// Quota steward holding <see cref="QuotaStewardRole.Apply"/>; the round checks every move id against
    /// its allowed set and rejects the plan when one is outside it. A steward in its shadow period only
    /// records what it would have chosen; <paramref name="shadowPeriod"/> marks an occurrence inside the
    /// activation's shadow period. The caller has checked the member's live principal and the kill switch.
    /// </summary>
    internal TeamDistributionPlanResult ProposeDistributionPlan(TeamMemberActivationV1 member, TeamDistributionPlanProposal proposal,
        bool shadowPeriod = false)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(proposal);
        if (rounds is null) return new("distribution-rounds-unavailable", [], null);
        if (!QuotaStewardRole.Is(member) || member.State is not (TeamMemberStates.Active or TeamMemberStates.Shadow)
            || !member.Operations.Contains(QuotaStewardRole.Apply, StringComparer.Ordinal))
            return new(DistributionPlanNotGranted, [], null);
        var result = rounds().ApplyMemberPlan(proposal.RoundId, member.InstanceId ?? member.TeamMemberId, proposal.RoundId,
            proposal.Moves, shadow: shadowPeriod || member.State == TeamMemberStates.Shadow);
        return new(result.Error, result.RejectedIds, result.Round);
    }
}
