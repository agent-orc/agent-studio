using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.DecisionRecords;

/// <summary>
/// <c>GET /api/versions/{kind}/{id}/{version}</c> (AGT-4975): the content of one listed
/// version, or "not retained" for model and platform. Permissions follow the decision
/// record routes: project read on the route, the object's project or workspace in the handler.
/// </summary>
internal static class StudioVersionEndpoints
{
    private const string Prefix = "/api/versions";

    internal static bool Owns(string path) => path.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);

    internal static void MapStudioVersionEndpoints(this IEndpointRouteBuilder app)
    {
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
            _ => null,
        };
        var workspaceBound = kind is StudioVersionKinds.Team or StudioVersionKinds.TeamMember or StudioVersionKinds.OwnerPreference;
        if (project is not null) return StudioDecisionEndpoints.CanReadProject(context, project, projects);
        return !workspaceBound || StudioDecisionEndpoints.CanReadProject(context, null, projects);
    }
}
