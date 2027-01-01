using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>
/// Design walks of a project for the Progress view (AGT-5057): the list and
/// the captures it links. Both read stored reports, proposal items and the
/// published capture bundle; neither starts a capture.
/// </summary>
internal static class DesignWalkEndpoints
{
    private const string Prefix = "/api/projects/{projectName}/design-walks";

    internal static void MapDesignWalkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Prefix, (string projectName, DesignWalkHistory walks) =>
            walks.List(projectName) is { } list ? Results.Ok(list)
                : Results.Json(new { error = "project-not-found", message = $"Project '{projectName}' does not exist." },
                    statusCode: StatusCodes.Status404NotFound))
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapGet(Prefix + "/{walkId}/captures/{file}", (string projectName, string walkId, string file, DesignWalkHistory walks) =>
            walks.CaptureFile(projectName, walkId, file) is { } path ? Results.File(path, "image/png") : Results.NotFound())
            .RequirePermission(IamPermissions.ProjectRead);
    }
}
