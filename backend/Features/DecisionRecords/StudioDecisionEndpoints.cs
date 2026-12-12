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

    private static bool CanRead(HttpContext context, StudioDecisionRecord record, ProjectRegistry projects)
    {
        if (context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access)
            return record.Project is { } project
                ? access.AllowsProject(IamPermissions.ProjectRead, project)
                : access.Allows(IamPermissions.WorkspaceRead, PermissionTarget.WorkspaceWide);

        return ProjectAccessAuthorization.ShowsProject(context, record.Project, projects);
    }
}
