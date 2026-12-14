using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal static class TeamDefinitionEndpoints
{
    private const string Suffix = "/team/resolve";
    private const string ProjectPrefix = "/api/projects/";
    private const string WorkspacePrefix = "/api/workspaces/";

    internal sealed record Request(string? MemberId, string? DecisionKind);

    internal static void MapTeamDefinitionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(ProjectPrefix + "{projectName}" + Suffix,
            (string projectName, Request request, ProjectRegistry projects, TeamDefinitionReader reader, ILogger<TeamDefinitionReader> logger) =>
                (projects.FindByIdOrDisplayName(projectName) ?? projects.FindByShortCode(projectName)) is { } project
                    ? Resolve(new(project.WorkspaceId, project.Id), request, reader, logger)
                    : Results.NotFound(new { error = "project-not-found" }))
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapPost(WorkspacePrefix + "{workspaceId}" + Suffix,
            (string workspaceId, Request request, WorkspaceRegistry workspaces, TeamDefinitionReader reader, ILogger<TeamDefinitionReader> logger) =>
                workspaces.Find(workspaceId) is { } workspace
                    ? Resolve(new(workspace.Id), request, reader, logger)
                    : Results.NotFound(new { error = "workspace-not-found" }))
            .RequirePermission(IamPermissions.WorkspaceRead);
    }

    internal static bool IsProjectResolution(string path) => Matches(path, ProjectPrefix);
    internal static bool IsWorkspaceResolution(string path) => Matches(path, WorkspacePrefix);

    private static bool Matches(string path, string prefix) =>
        path.Length > prefix.Length + Suffix.Length
        && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && path.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)
        && !path.AsSpan(prefix.Length, path.Length - prefix.Length - Suffix.Length).Contains('/');

    private static IResult Resolve(TeamScope scope, Request request, TeamDefinitionReader reader, ILogger<TeamDefinitionReader> logger)
        => AccessSecurityEndpoints.Execute(() =>
        {
            try
            {
                return Results.Ok(reader.Resolve(scope, request.MemberId ?? "", request.DecisionKind ?? "", refreshRemote: true));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Could not read the Studio data team definition for {Workspace} {Project}.",
                    scope.WorkspaceId, scope.ProjectId);
                return Results.Problem("The Studio data repository could not supply the team definition.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
}
