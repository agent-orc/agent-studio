using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Review;

/// <summary>Read-side HTTP surface of <see cref="CardStructureResponse"/> (AGT-5862).</summary>
public static class CardStructureEndpoints
{
    public static void MapCardStructureEndpoints(this RouteGroupBuilder group)
    {
        // GET /api/tasks/{jobId}/code-structure answers 202 with state "warming" while Git facts are missing.
        group.MapGet("/{jobId}/code-structure", (string jobId, string? project, string? watchPath,
            AgentStudio.Tasks.TaskScannerService scanner, CardStructureReader reader,
            AgentStudio.Registry.ProjectRegistry projectRegistry) =>
        {
            var card = scanner.FindJob(jobId, ResolveWatchPath(projectRegistry, project, watchPath));
            if (card is null) return Results.NotFound(new { error = $"No job '{jobId}'" });
            var (view, facts) = reader.Read(card);
            return view is null
                ? GitFactsResults.Warming(CardStructureResponse.Empty(CardTestDeliveryStates.None), facts)
                : GitFactsResults.Ok(view, facts);
        });
    }
}
