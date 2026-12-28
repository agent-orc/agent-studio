using AgentStudio.TeamMembers;

namespace AgentStudio.Goals;

/// <summary>Who could answer for a goal. The service passes only members that are present: neither inactive nor retired.</summary>
public sealed record GoalResponsibleFacts(TeamMemberActivationV1? Lead, TeamMemberActivationV1? Owner)
{
    /// <summary>The goal names the Owner, not a team member, as its owner.</summary>
    public bool HeldByOwner { get; init; }
    public string? LeadRole { get; init; }
    /// <summary>The role of the owner reference, known also when its member left.</summary>
    public string? OwnerRole { get; init; }
}

/// <summary>The one member that answers for a goal, and the start that needs one (AGT-5559).</summary>
public static class GoalResponsiblePolicy
{
    public static GoalResponsible Decide(GoalResponsibleFacts facts)
    {
        if ((facts.Lead ?? facts.Owner) is { } member)
            return new(member.Handle, member.DisplayName, member.RoleId, true) { InstanceId = member.InstanceId };
        return facts.HeldByOwner
            ? new(GoalService.OwnerReference, "Owner", null, true)
            : new(null, null, facts.LeadRole ?? facts.OwnerRole, false);
    }

    /// <summary>Only the move to active asks: an Outcome that is active already keeps running when its member leaves.</summary>
    public static bool RefusesMove(string type, string to, GoalResponsible responsible) =>
        type == GoalContracts.Outcome && to == "active" && !responsible.Filled;
}
