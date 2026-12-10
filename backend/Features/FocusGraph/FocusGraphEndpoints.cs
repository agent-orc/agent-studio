using AgentStudio.Security;

namespace AgentStudio.FocusGraph;

internal static class FocusGraphEndpoints
{
    internal static void MapFocusGraphEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/focus-graph",
            async (string projectName, [AsParameters] FocusGraphQuery query, FocusGraphReader reader, CancellationToken ct) =>
            {
                if (!query.IsValid)
                    return Results.BadRequest(new { error = "Choose a supported depth, node budget, metric and date range." });
                var graph = await reader.ReadAsync(projectName, query, ct);
                return graph == null
                    ? Results.NotFound(new { error = "The project or graph object was not found." })
                    : Results.Ok(graph);
            }).RequirePermission(IamPermissions.ProjectRead);
    }
}
