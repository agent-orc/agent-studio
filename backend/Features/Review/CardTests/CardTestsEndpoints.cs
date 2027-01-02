using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Review;

/// <summary>Read-side HTTP surface of <see cref="CardTestsView"/> (AGT-5863).</summary>
public static class CardTestsEndpoints
{
    public static void MapCardTestsEndpoints(this RouteGroupBuilder group)
    {
        // GET /api/tasks/{jobId}/tests answers 202 with state "warming" while Git facts are missing.
        group.MapGet("/{jobId}/tests", (string jobId, string? project, string? watchPath,
            AgentStudio.Tasks.TaskScannerService scanner, CardTestsReader reader,
            AgentStudio.Registry.ProjectRegistry projectRegistry) =>
        {
            var card = scanner.FindJob(jobId, ResolveWatchPath(projectRegistry, project, watchPath));
            if (card is null) return Results.NotFound(new { error = $"No job '{jobId}'" });
            var (view, facts, warming) = reader.Read(card);
            return warming ? GitFactsResults.Warming(view, facts) : GitFactsResults.Ok(view, facts);
        });
    }
}
