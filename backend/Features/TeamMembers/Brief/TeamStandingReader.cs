using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>Collects what <see cref="TeamStandingPolicy"/> needs to know about the team of a workspace.</summary>
internal sealed class TeamStandingReader(TeamMemberActivationStore activations, AccessSecurityStore security, ProjectRegistry projects)
{
    /// <summary>
    /// The members of the team with their facts. A former member does not work any more, and neither
    /// does the member of an archived project; both are left out.
    /// </summary>
    internal (IReadOnlyList<TeamMemberActivationV1> Members, IReadOnlyList<TeamMemberStandingFacts> Facts) Facts(
        string workspaceId, DateTime now)
    {
        var open = OpenProjects(workspaceId);
        var members = activations.Instances(workspaceId).Where(member => member.InstanceId is not null
            && member.State is not (TeamMemberStates.Inactive or TeamMemberStates.Retired)
            && (member.Place?.Kind != TeamMemberPlaces.Project || open.Any(project => project.Id == member.Place.Id))).ToArray();
        var permissions = security.TeamMemberPermissions(workspaceId, now);
        return (members, members.Select(member => new TeamMemberStandingFacts(member.InstanceId!,
            member.State, StateSince(member), member.Hiring is not { Onboarded: false }, NeedsPermission(member),
            permissions.GetValueOrDefault(member.InstanceId!))).ToArray());
    }

    internal IReadOnlyList<ProjectRecord> OpenProjects(string workspaceId)
        => projects.List().Where(project => !project.Archived
            && string.Equals(project.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase)).ToArray();

    internal static string Name(TeamMemberActivationV1 member) => member.Name ?? member.DisplayName ?? member.Descriptor.Title;

    /// <summary>The start of the current state: a pause, or the last change into running.</summary>
    private static DateTime StateSince(TeamMemberActivationV1 member)
        => member is { State: TeamMemberStates.Paused, PausedAt: { } paused } ? paused
            : member.History.LastOrDefault(change => change.Action is "activate" or "resume")?.At ?? member.ActivatedAt;

    /// <summary>A member whose every operation is observation or dispatch never gets a standing grant.</summary>
    private static bool NeedsPermission(TeamMemberActivationV1 member)
        => member.Operations.Any(AccessSecurityStore.NeedsTeamMemberGrant);
}
