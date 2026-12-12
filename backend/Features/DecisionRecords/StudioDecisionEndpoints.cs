using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.DecisionRecords;

internal static class StudioDecisionEndpoints
{
    private const string Prefix = "/api/decision-records";

    internal static bool Owns(string path) => path.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);

    internal static void MapStudioDecisionEndpoints(this IEndpointRouteBuilder app)
    {
        var records = app.MapGroup(Prefix);
        records.MapGet("/citations", (string kind, string key, string? project, HttpContext context,
            StudioDecisionStore store, ProjectRegistry projects) =>
        {
            if (kind is not ("document" or "rule" or "note") || string.IsNullOrWhiteSpace(key)
                || (kind != "note" && string.IsNullOrWhiteSpace(project))
                || (project is not null && string.IsNullOrWhiteSpace(project)))
                return Results.BadRequest(new { error = "invalid-decision-source" });
            if (project is not null && !CanReadProject(context, store.ProjectKey(project), projects))
                return Results.NotFound();
            return Results.Ok(store.ListCiting(kind, key, project)
                .Where(record => CanRead(context, record, projects))
                .Select(record => new { record.Id, record.Question }));
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/{id}/cost", async (string id, HttpContext context, StudioDecisionStore store,
            ProjectRegistry projects, StudioDecisionCostService costs, CancellationToken ct) =>
        {
            if (store.Read(id) is not { } record || !CanRead(context, record, projects))
                return Results.NotFound();
            var cost = await costs.ReadAsync(record, project => CanReadProject(context, project, projects), ct);
            return cost is null ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Ok(cost);
        }).RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/{id}", (string id, HttpContext context, StudioDecisionStore store, ProjectRegistry projects) =>
            store.Read(id) is { } record && CanRead(context, record, projects)
                ? Results.Ok(record) : Results.NotFound())
            .RequirePermission(IamPermissions.ProjectRead);

        records.MapGet("/", (string place, string key, string? entryId, string? project, HttpContext context, StudioDecisionStore store, ProjectRegistry projects) =>
            place is not ("card" or "team-member" or "document" or "dossier") || string.IsNullOrWhiteSpace(key)
                || entryId is not null && (place != "dossier" || string.IsNullOrWhiteSpace(entryId))
                || project is not null && (place != "dossier" || string.IsNullOrWhiteSpace(project))
                ? Results.BadRequest(new { error = "invalid-decision-place" })
                : Results.Ok(store.List(place, key, entryId, project).Where(record => CanRead(context, record, projects))))
            .RequirePermission(IamPermissions.ProjectRead);
    }

    internal static string? ResolveTrigger(HttpContext context, string? id)
    {
        if (id is null) return null;
        var store = context.RequestServices.GetRequiredService<StudioDecisionStore>();
        var projects = context.RequestServices.GetRequiredService<ProjectRegistry>();
        return store.Read(id) is { } record && CanRead(context, record, projects) ? record.Id : null;
    }

    private static bool CanRead(HttpContext context, StudioDecisionRecord record, ProjectRegistry projects)
        => CanReadProject(context, record.Project, projects);

    private static bool CanReadProject(HttpContext context, string? project, ProjectRegistry projects)
    {
        if (context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access)
            return project is not null
                ? access.AllowsProject(IamPermissions.ProjectRead, project)
                : access.Allows(IamPermissions.WorkspaceRead, PermissionTarget.WorkspaceWide);

        return ProjectAccessAuthorization.ShowsProject(context, project, projects);
    }
}
