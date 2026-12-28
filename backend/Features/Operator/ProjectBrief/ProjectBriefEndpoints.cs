using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

/// <param name="Id">The id of one number of the brief.</param>
/// <param name="Target">In the unit of that number.</param>
internal sealed record SetSuccessMeasureRequest(string? Id, double? Target);

internal sealed record SuccessMeasureResponse(string Project, string Id, double Target);

/// <summary>AGT-5589: how each project is doing in five stages, and the one number that measures its success.</summary>
internal static class ProjectBriefEndpoints
{
    internal const string BriefPath = "/api/operator/projects/brief";
    internal const string MeasurePath = "/api/projects/{projectName}/success-measure";

    internal static void MapProjectBriefEndpoints(this WebApplication app)
    {
        app.MapGet(BriefPath, (HttpContext context, ProjectBriefReader brief) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Bytes(brief.Read(context), "application/json; charset=utf-8");
        }).RequirePermission(IamPermissions.ProjectRead);

        app.MapPut(MeasurePath, (string projectName, SetSuccessMeasureRequest request, ProjectRegistry projects,
            ProjectSettingsService settings) =>
        {
            if (Find(projects, projectName) is not { } project) return Unknown();
            if (BriefNumbers.Find(request.Id) is not { } number)
                return Results.BadRequest(new { error = "unknown-number", message = "id must be the id of a number of the project brief." });
            if (request.Target is not { } target || !double.IsFinite(target) || target < 0
                || number.Unit == BriefNumbers.Percent && target > 100)
                return Results.BadRequest(new { error = "invalid-target",
                    message = $"target must be a number of {number.Unit} that is not negative; a percentage is at most 100." });
            settings.SetSuccessMeasure(project.DisplayName, new(number.Id, target));
            return Results.Ok(new SuccessMeasureResponse(project.Id, number.Id, target));
        }).RequirePermission(IamPermissions.ProjectSettingsWrite);

        app.MapDelete(MeasurePath, (string projectName, ProjectRegistry projects, ProjectSettingsService settings) =>
        {
            if (Find(projects, projectName) is not { } project) return Unknown();
            settings.SetSuccessMeasure(project.DisplayName, null);
            return Results.NoContent();
        }).RequirePermission(IamPermissions.ProjectSettingsWrite);
    }

    private static ProjectRecord? Find(ProjectRegistry projects, string handle)
        => (projects.FindByIdOrDisplayName(handle) ?? projects.FindByShortCode(handle)) is { Archived: false } project ? project : null;

    private static IResult Unknown() => Results.NotFound(new { error = "project-not-found" });
}
