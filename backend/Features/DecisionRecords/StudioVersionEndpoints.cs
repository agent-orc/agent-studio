using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// <c>GET /api/versions/{kind}/{id}/{version}</c> (AGT-4975): the content of one listed
/// version, or "not retained" for model and platform. <c>GET /api/versions/history/{kind}/{id}</c>
/// (AGT-4976): the version history of one object with its change records. Permissions follow the decision
/// record routes: project read on the route, the object's project or workspace in the handler.
/// </summary>
internal static class StudioVersionEndpoints
{
    private const string Prefix = "/api/versions";

    internal static bool Owns(string path) => path.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);

    internal static void MapStudioVersionEndpoints(this IEndpointRouteBuilder app)
    {
        // AGT-4976: the version history of one object with its change records, newest first.
        app.MapGet(Prefix + "/history/{kind}/{**id}", (string kind, string id, HttpContext context,
            StudioVersionReader reader, ProjectRegistry projects) =>
        {
            if (!StudioVersionKinds.All.Contains(kind) || string.IsNullOrWhiteSpace(id))
                return Results.BadRequest(new { error = "invalid-version", message = "Name a version kind and id." });
            if (!CanRead(context, kind, id, projects)) return Results.NotFound();
            return reader.VersionHistory(kind, id) is { } history ? Results.Ok(history) : Results.NotFound();
        }).RequirePermission(IamPermissions.ProjectRead);

        app.MapGet(Prefix + "/runs/{**run}", (string run, HttpContext context,
            StudioDecisionStore store, ProjectRegistry projects) =>
        {
            var parts = run.Split(':', 4);
            if (parts.Length != 4 || parts[0] != "coding" || string.IsNullOrWhiteSpace(parts[1])
                || !StudioDecisionEndpoints.CanReadProject(context, store.ProjectKey(parts[1]), projects))
                return Results.NotFound();
            var versions = store.RunVersions(run);
            return versions.Count == 0 ? Results.NotFound()
                : Results.Ok(new StudioRunVersionsResponse(run, versions, store.CodingInput(run)));
        }).RequirePermission(IamPermissions.ProjectRead);

        // The id may hold slashes (an instruction path); the version never does.
        app.MapGet(Prefix + "/{kind}/{**rest}", (string kind, string rest, HttpContext context,
            StudioVersionReader reader, ProjectRegistry projects) =>
        {
            var split = rest.LastIndexOf('/');
            if (split <= 0 || split == rest.Length - 1 || !StudioVersionKinds.All.Contains(kind))
                return Results.BadRequest(new { error = "invalid-version", message = "Name a version kind, id and version." });
            var (id, version) = (rest[..split], rest[(split + 1)..]);
            if (!CanRead(context, kind, id, projects)) return Results.NotFound();
            return reader.Content(kind, id, version) is { } content ? Results.Ok(content) : Results.NotFound();
        }).RequirePermission(IamPermissions.ProjectRead);
    }

    /// <summary>Project-bound objects need that project; workspace-bound objects need workspace read.</summary>
    internal static bool CanRead(HttpContext context, string kind, string id, ProjectRegistry projects)
    {
        var project = kind switch
        {
            StudioVersionKinds.Team => StudioVersionIdentity.TeamScopeOf(id)?.ProjectId,
            StudioVersionKinds.Goal => id.Split(':', 2)[0],
            StudioVersionKinds.Rule => AgentStudio.StudioData.StudioProjectDataPaths.RuleProject(id),
            _ => null,
        };
        var workspaceBound = kind is StudioVersionKinds.Team or StudioVersionKinds.TeamMember or StudioVersionKinds.OwnerPreference;
        if (project is not null) return StudioDecisionEndpoints.CanReadProject(context, project, projects);
        return !workspaceBound || StudioDecisionEndpoints.CanReadProject(context, null, projects);
    }
}
