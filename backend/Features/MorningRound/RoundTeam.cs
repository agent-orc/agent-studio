using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>The six roles of the round and the member that holds each of them in a project.</summary>
internal static class RoundTeam
{
    internal const string ChiefOfStaff = "chief-of-staff";
    internal const string ReleaseManager = "release-manager";
    internal const string DeploymentHosting = "deployment-hosting";
    internal const string QualityLead = "quality-lead";
    internal const string ReviewLead = "review-lead";
    internal const string CostController = "cost-controller";

    /// <summary>The order of the page, with the chief of staff first.</summary>
    internal static readonly IReadOnlyList<string> Roles =
        [ChiefOfStaff, ReleaseManager, DeploymentHosting, QualityLead, ReviewLead, CostController];

    internal static string RoleOf(TeamMemberActivationV1 member) => member.RoleId ?? member.TeamMemberId;

    internal static string InstanceOf(TeamMemberActivationV1 member) => member.InstanceId ?? member.TeamMemberId;

    /// <summary>A member in its first report period (<c>shadow</c>) already works and reports.</summary>
    internal static bool Works(TeamMemberActivationV1 member) => member.State is TeamMemberStates.Active or TeamMemberStates.Shadow;

    /// <summary>The working member of the role that is placed in the project, else the one placed in the workspace; as on the page.</summary>
    internal static TeamMemberActivationV1? MemberOf(string roleId, string projectId, IReadOnlyList<TeamMemberActivationV1> instances)
    {
        var working = instances.Where(member => RoleOf(member) == roleId && Works(member)).ToArray();
        return working.FirstOrDefault(member => member.Place is { Kind: TeamMemberPlaces.Project } place && place.Id == projectId)
            ?? working.FirstOrDefault(member => member.Place is null or { Kind: TeamMemberPlaces.Workspace });
    }

    /// <summary>The staffed members in the order of <see cref="Roles"/>.</summary>
    internal static IReadOnlyList<TeamMemberActivationV1> Members(string projectId, IReadOnlyList<TeamMemberActivationV1> instances)
        => Roles.Select(role => MemberOf(role, projectId, instances)).OfType<TeamMemberActivationV1>().ToArray();
}
