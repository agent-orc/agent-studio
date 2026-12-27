using AgentStudio.Cli;
using AgentStudio.Registry;
using AgentStudio.Review;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The model a team member's next run would route to: the occurrence route selection as a preview,
/// against the hosts that accept team member runs now. It starts nothing and writes no selection receipt.
/// </summary>
internal sealed class TeamMemberPlannedModel(IModelSelectionService selection, ProjectRegistry projects,
    IConfiguration configuration, IHttpClientFactory clients, V1ReviewExecutorRegistry registry, TimeProvider time)
{
    internal async Task<ProfilePlannedModel?> ReadAsync(string workspace, TeamMemberActivationV1 member, CancellationToken ct)
    {
        var hosts = await CodexExecutionModelCatalogue.ReadHostsAsync(configuration, clients, registry, ct) ?? [];
        var now = time.GetUtcNow().UtcDateTime;
        var project = projects.List().FirstOrDefault(row => row.WorkspaceId == workspace && !row.Archived
            && TeamMemberGroundsPolicy.AllowsProject(member, row.Id, row.DisplayName));
        var result = TeamMemberSweepCoordinator.SelectOccurrenceRoute(selection, member, project?.DisplayName,
            (cli, model) => hosts.Any(host => CodexExecutionModelCatalogue.AcceptsTeamMemberModel(host, cli, model, now))).Result;
        return result.ShouldLaunch && result.Route.Model is { } model
            ? new(model, result.Route.ThinkingLevel ?? member.Descriptor.Model.Thinking) : null;
    }
}
