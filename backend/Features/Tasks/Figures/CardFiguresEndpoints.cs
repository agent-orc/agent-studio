using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>Read-side HTTP surface of <see cref="CardFiguresResponse"/> (AGT-5867).</summary>
public static class CardFiguresEndpoints
{
    public static void MapCardFiguresEndpoints(this RouteGroupBuilder group)
    {
        // GET /api/tasks/{jobId}/figures answers 202 with state "warming" while Git facts are missing.
        group.MapGet("/{jobId}/figures", (string jobId, string? project, string? watchPath, HttpContext context,
            TaskScannerService scanner, ProjectRegistry projects, CardFiguresReader figures,
            TaskListGitProjectionCache snapshots, TaskIntegrationStatusService integrationStatus,
            ProjectSettingsService projectSettings) =>
        {
            var card = scanner.FindJob(jobId, ResolveWatchPath(projects, project, watchPath));
            if (card is null || projects.FindByStorageLocation(card.WatchPath) is not { } owner)
                return Results.NotFound(new { error = $"No job '{jobId}'" });
            var integration = TaskDetailResources.IntegrationOf(snapshots.ReadCacheOnly([card]), card, resident: true,
                integrationStatus, projectSettings);
            var (response, facts, warming) = figures.Read(card, owner.Id, integration,
                withCost: !ContributorAccessPolicy.IsProductSession(context));
            return warming ? GitFactsResults.Warming(response, facts) : GitFactsResults.Ok(response, facts);
        });
    }
}
