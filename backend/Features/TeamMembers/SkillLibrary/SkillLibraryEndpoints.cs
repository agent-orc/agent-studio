using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5076: read-only Skill library routes of a workspace. The list answers every skill
/// package the installation delivers; the detail adds the cards whose runs recorded the
/// skill. A skill id has the form <c>namespace/name</c>, so the detail route takes both parts.
/// </summary>
internal static class SkillLibraryEndpoints
{
    internal static void MapSkillLibraryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/workspaces/{workspaceId}/skills").RequirePermission(IamPermissions.WorkspaceRead);
        group.MapGet("", (string workspaceId, WorkspaceRegistry workspaces, SkillLibraryService library) =>
            AccessSecurityEndpoints.Execute(() => workspaces.Find(workspaceId) is null
                ? UnknownWorkspace()
                : Results.Ok(library.List())));
        group.MapGet("/{skillNamespace}/{skillName}", (string workspaceId, string skillNamespace, string skillName,
            HttpContext context, WorkspaceRegistry workspaces, ProjectRegistry projects, SkillLibraryService library) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                if (workspaces.Find(workspaceId) is not { } workspace) return UnknownWorkspace();
                var detail = library.Detail(workspace.Id, skillNamespace + "/" + skillName,
                    project => ProjectAccessAuthorization.ShowsProject(context, project, projects));
                return detail is null
                    ? Results.NotFound(new { error = "unknown-skill", message = "This installation delivers no skill with that id." })
                    : Results.Ok(detail);
            }));
    }

    private static IResult UnknownWorkspace() =>
        Results.NotFound(new { error = "unknown-workspace", message = "The workspace does not exist." });
}
