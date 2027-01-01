using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Milestones;

/// <summary>
/// Milestones of a project (AGT-5024). The Chronicler (AGT-5025) proposes
/// them and the team lead confirms or rejects them; the Progress view
/// (AGT-5026) lists them, marks them seen and sends course corrections. The
/// list reads stored milestones only and starts no git.
/// </summary>
internal static class MilestoneEndpoints
{
    private const string Prefix = "/api/projects/{projectName}/milestones";

    internal static void MapMilestoneEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Prefix, (string projectName, string? filter, HttpContext context, MilestoneService milestones) =>
            milestones.List(projectName, filter, Caller(context)) switch
            {
                { Error: { } error } result => Results.Json(new { error, message = result.Message }, statusCode: result.Status),
                var result => Results.Ok(result.List),
            })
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

        app.MapPost(Prefix + "/{id}/seen", (string projectName, string id, HttpContext context, MilestoneService milestones) =>
            Respond(milestones.MarkSeen(projectName, id, Caller(context))))
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapPost(Prefix + "/{id}/course-corrections", (string projectName, string id,
            MilestoneCourseCorrectionRequest? body, HttpContext context, MilestoneService milestones) =>
            Respond(milestones.CorrectCourse(projectName, id, body, Caller(context))))
            .RequirePermission(IamPermissions.ProjectCardsReview);
    }

    /// <summary>The calling user: the service account actor, the signed-in person or the local operator session.</summary>
    private static string Caller(HttpContext context) => TaskCrudEndpoints.OperatorActor(context);

    private static IResult Respond(MilestoneResult result) => result switch
    {
        { Error: { } error } => Results.Json(new { error, message = result.Message }, statusCode: result.Status),
        { Status: 201, Milestone: { } created } => Results.Json(created, statusCode: StatusCodes.Status201Created),
        _ => Results.Ok(result.Milestone),
    };
}
