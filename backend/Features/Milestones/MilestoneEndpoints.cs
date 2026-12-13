using AgentStudio.Security;

namespace AgentStudio.Milestones;

/// <summary>
/// Milestones of a project (AGT-5024). The Chronicler (AGT-5025) proposes
/// them and the team lead confirms or rejects them; the Progress view
/// (AGT-5026) lists them. The list reads stored comparisons only and starts no git.
/// </summary>
internal static class MilestoneEndpoints
{
    private const string Prefix = "/api/projects/{projectName}/milestones";

    internal static void MapMilestoneEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Prefix, (string projectName, MilestoneService milestones) =>
            milestones.List(projectName) is { } list
                ? Results.Ok(list)
                : Results.NotFound(new { error = "project-not-found", message = $"Project '{projectName}' does not exist." }))
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapPost(Prefix, (string projectName, MilestoneProposal? body, MilestoneService milestones) =>
            Respond(milestones.Propose(projectName, body)))
            .RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost(Prefix + "/{id}/confirm", (string projectName, string id, MilestoneDecisionRequest? body,
            HttpContext context, MilestoneService milestones) =>
            Respond(milestones.Confirm(context, projectName, id, body)))
            .RequirePermission(IamPermissions.ProjectCardsReview);

        app.MapPost(Prefix + "/{id}/reject", (string projectName, string id, MilestoneDecisionRequest? body,
            HttpContext context, MilestoneService milestones) =>
            Respond(milestones.Reject(context, projectName, id, body)))
            .RequirePermission(IamPermissions.ProjectCardsReview);
    }

    private static IResult Respond(MilestoneResult result) => result switch
    {
        { Error: { } error } => Results.Json(new { error, message = result.Message }, statusCode: result.Status),
        { Status: 201, Milestone: { } created } => Results.Json(created, statusCode: StatusCodes.Status201Created),
        _ => Results.Ok(result.Milestone),
    };
}
