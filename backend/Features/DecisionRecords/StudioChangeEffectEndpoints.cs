using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// AGT-4978: <c>GET</c> and <c>POST /api/decision-records/{id}/effect</c>, the figures before and after a
/// watched change, its windows, what overlapped and the outcome. Permissions follow the decision record
/// routes: project read on the route, the record's project or workspace in the handler.
/// </summary>
internal static class StudioChangeEffectEndpoints
{
    internal static void MapStudioChangeEffectEndpoints(this IEndpointRouteBuilder app)
    {
        var records = app.MapGroup("/api/decision-records");

        // GET returns the stored measurement only; POST measures an open window first (it reads team
        // definitions from the data repository, which no GET route may do).
        records.MapGet("/{id}/effect", (string id, HttpContext context, StudioDecisionStore store, ProjectRegistry projects) =>
        {
            if (Change(id, context, store, projects) is not { } record) return Results.NotFound();
            return store.Effect(record.Id) is { } effect ? Results.Ok(effect)
                : Results.NotFound(new { error = "change-effect-not-measured", message = "The effect of this change is not measured yet." });
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapPost("/{id}/effect", async (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, ChangeEffectService effects, CancellationToken ct) =>
        {
            if (Change(id, context, store, projects) is not { } record) return Results.NotFound();
            try
            {
                return await effects.ReadAsync(record, ct) is { } effect ? Results.Ok(effect)
                    : Results.NotFound(new { error = "change-effect-unavailable", message = "This change has no measurable area." });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException)
            {
                // A failed measurement still shows the last stored one.
                return store.Effect(record.Id) is { } stored ? Results.Ok(stored)
                    : Results.Problem("The effect could not be measured.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequirePermission(IamPermissions.ProjectRead);
    }

    private static StudioDecisionRecord? Change(string id, HttpContext context, StudioDecisionStore store,
        ProjectRegistry projects) =>
        store.Read(id) is { } record && StudioDecisionEndpoints.CanReadProject(context, record.Project, projects)
            && StudioDecisionStore.Entry(record) is not null ? record : null;
}
