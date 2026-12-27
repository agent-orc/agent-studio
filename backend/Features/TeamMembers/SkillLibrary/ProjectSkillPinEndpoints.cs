using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5258: a project's pin of one skill. Reading needs <c>project.read</c>; setting and removing
/// need <c>project.settings.write</c>. A skill id has the form <c>namespace/name</c>, so the route
/// takes both parts.
/// </summary>
internal static class ProjectSkillPinEndpoints
{
    internal static void MapProjectSkillPinEndpoints(this IEndpointRouteBuilder app)
    {
        var pin = app.MapGroup("/api/projects/{projectId}/skill-pins/{skillNamespace}/{skillName}")
            .RequirePermissions(IamPermissions.ProjectRead, IamPermissions.ProjectSettingsWrite);
        pin.MapGet("", (string projectId, string skillNamespace, string skillName, ProjectRegistry projects,
            ProjectSkillPinService pins) =>
        {
            if (projects.FindByIdOrDisplayName(projectId) is not { } project) return UnknownProject();
            return pins.Find(project.Id, skillNamespace + "/" + skillName) is { } found
                ? Results.Ok(found)
                : Results.NotFound(new { error = "no-skill-pin", message = "The project does not pin this skill." });
        });
        pin.MapPut("", (string projectId, string skillNamespace, string skillName, SetSkillPinRequest? request,
            HttpContext context, ProjectRegistry projects, ProjectSkillPinService pins) =>
        {
            if (projects.FindByIdOrDisplayName(projectId) is not { } project) return UnknownProject();
            var change = pins.Set(project.Id, skillNamespace + "/" + skillName, request ?? new(null, null),
                AgentStudio.Tasks.TaskCrudEndpoints.OperatorActor(context));
            return change.Pin is { } stored
                ? Results.Ok(stored)
                : Results.BadRequest(new { error = change.Error, message = change.Message });
        });
        // Removing an absent pin succeeds too, so a repeated request after a restart is harmless.
        pin.MapDelete("", (string projectId, string skillNamespace, string skillName, ProjectRegistry projects,
            ProjectSkillPinService pins) =>
        {
            if (projects.FindByIdOrDisplayName(projectId) is not { } project) return UnknownProject();
            pins.Remove(project.Id, skillNamespace + "/" + skillName);
            return Results.NoContent();
        });
    }

    private static IResult UnknownProject() =>
        Results.NotFound(new { error = "unknown-project", message = "The project does not exist." });
}
