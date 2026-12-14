using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

/// <summary>Who runs as Chronicler and who may decide on its proposals.</summary>
internal interface IChroniclerTeam
{
    /// <summary>The projects with an active Chronicler whose grant is live; none while the operator kill switch is set.</summary>
    IReadOnlyList<ChroniclerPlacement> Placements();

    /// <summary>An active team member of the workspace, or null.</summary>
    TeamMemberActivationV1? ActiveMember(string workspaceId, string memberId);
}

/// <summary>
/// Reads the Chronicler placements from the activations: one Chronicler per project, active
/// (not shadow), with a live grant for <see cref="ChroniclerRole.Operation"/> and a project
/// scope that covers the project. The owner activates the role; nothing here does.
/// </summary>
internal sealed class ChroniclerTeam(TeamMemberActivationStore activations, ProjectRegistry projects,
    TaskScannerService scanner, AccessSecurityStore security) : IChroniclerTeam
{
    public IReadOnlyList<ChroniclerPlacement> Placements()
    {
        if (security.OperatorKillRequested) return [];
        var watches = scanner.GetWatchPaths();
        var placements = new List<ChroniclerPlacement>();
        foreach (var workspace in projects.List().Where(project => !project.Archived).GroupBy(project => project.WorkspaceId))
        {
            var chroniclers = activations.Instances(workspace.Key)
                .Where(activation => ChroniclerRole.Is(activation) && activation.State == TeamMemberStates.Active
                    && activation.Steering is null && activation.Place?.Kind == TeamMemberPlaces.Project)
                .ToArray();
            foreach (var project in workspace)
            {
                var activation = chroniclers.FirstOrDefault(candidate => candidate.Place!.Id == project.Id
                    && TeamMemberGroundsPolicy.AllowsProject(candidate, project.Id, project.DisplayName)
                    && security.HasLiveTeamMemberGrant(workspace.Key, candidate.TeamMemberId, ChroniclerRole.Operation));
                var watch = watches.FirstOrDefault(entry => WatchPathComparison.PathsEqual(entry.Path, project.StorageLocation));
                if (activation is not null && watch is not null)
                    placements.Add(new(workspace.Key, project.Id, watch.Name, watch.Path, activation));
            }
        }
        return placements;
    }

    public TeamMemberActivationV1? ActiveMember(string workspaceId, string memberId) =>
        security.OperatorKillRequested ? null
            : activations.FindInstance(workspaceId, memberId) is { State: TeamMemberStates.Active, Steering: null } member
                ? member : null;
}
