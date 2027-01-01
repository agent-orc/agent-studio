using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Security;
using static AgentStudio.TeamMembers.TeamDefinitionEditorEndpoints;

namespace AgentStudio.TeamMembers;

internal static class TeamTemplateEndpoints
{
    internal static void MapTeamTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/workspaces/{workspaceId}/team-templates").RequirePermission(IamPermissions.WorkspaceAdminister);
        group.MapPost("/list", (HttpContext context, TeamTemplateCatalog catalog) =>
            Execute(context, Resolve, (scope, _) => Results.Ok(catalog.List(scope.WorkspaceId))));
        group.MapPost("/place", (HttpContext context, JsonElement request, TeamTemplateCatalog catalog) =>
            Execute(context, Resolve, (scope, owner) => Publication(catalog.Place(scope.WorkspaceId, Read<TeamTemplatePlacement>(request), owner))));
        group.MapPost("/compare", (HttpContext context, JsonElement request, TeamTemplateCatalog catalog) =>
            Execute(context, Resolve, (scope, _) => Results.Ok(catalog.Compare(scope.WorkspaceId, Read<TeamTemplateCompare>(request)))));
    }

    private static TeamScope? Resolve(HttpContext context, IServiceProvider services) =>
        services.GetRequiredService<WorkspaceRegistry>().Find((string)context.Request.RouteValues["workspaceId"]!) is { } workspace
            ? new(workspace.Id) : null;
}
