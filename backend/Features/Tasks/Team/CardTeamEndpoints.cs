using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>HTTP surface of <see cref="CardTeamResponse"/> and of the later checks of its conditions (AGT-5870).</summary>
public static class CardTeamEndpoints
{
    private const int ReasonLimit = 500;

    public static void MapCardTeamEndpoints(this RouteGroupBuilder group)
    {
        // GET /api/tasks/{jobId}/team
        group.MapGet("/{jobId}/team", (string jobId, string? project, string? watchPath, HttpContext context,
            TaskScannerService scanner, ProjectRegistry projects, CardTeamReader team, TaskListGitProjectionCache snapshots,
            TaskIntegrationStatusService integrationStatus, ProjectSettingsService projectSettings) =>
        {
            var card = scanner.FindJob(jobId, ResolveWatchPath(projects, project, watchPath));
            if (card is null || projects.FindByStorageLocation(card.WatchPath) is not { } owner)
                return Results.NotFound(new { error = $"No job '{jobId}'" });
            var integration = TaskDetailResources.IntegrationOf(snapshots.ReadCacheOnly([card]), card, resident: true,
                integrationStatus, projectSettings);
            return Results.Ok(team.Read(card, owner, integration, withCost: !ContributorAccessPolicy.IsProductSession(context),
                MayCheck(context, card, projects)));
        });

        // POST /api/tasks/{jobId}/conditions/check stores that a person with the right to accept answered an objection.
        group.MapPost("/{jobId}/conditions/check", (string jobId, string? project, string? watchPath, CheckConditionRequest body,
            HttpContext context, TaskScannerService scanner, ProjectRegistry projects, CardConditionStore conditions, TimeProvider clock) =>
        {
            var card = scanner.FindJob(jobId, ResolveWatchPath(projects, project, watchPath));
            if (card is null) return Results.NotFound(new { error = $"No job '{jobId}'" });
            if (!MayCheck(context, card, projects))
                return Results.Json(new { error = "Checking a condition needs the right to accept this card." }, statusCode: StatusCodes.Status403Forbidden);
            if (body.Reason?.Trim() is not { Length: > 0 and <= ReasonLimit } reason)
                return Results.BadRequest(new { error = $"Say in up to {ReasonLimit} characters why the condition holds." });
            var current = conditions.Read(card);
            if (current.AttemptId is null || current.AttemptId != body.AttemptId
                || current.Items.FirstOrDefault(item => item.Number == body.Number) is not { } condition)
                return Results.Conflict(new { error = "A newer review answered the conditions. Read them again." });
            if (!condition.Objects)
                return condition.Check is null
                    ? Results.Conflict(new { error = "The review already counts this condition as proven." })
                    : Results.Ok(current);
            var (actor, name) = Caller(context);
            return conditions.Check(card, current.AttemptId, condition, actor, name, reason, clock.GetUtcNow())
                ? Results.Ok(conditions.Read(card)) : Results.StatusCode(StatusCodes.Status500InternalServerError);
        });
    }

    /// <summary>The right to accept: to move the card, and for the Product role only out of Human Review.</summary>
    private static bool MayCheck(HttpContext context, TaskInfo card, ProjectRegistry projects)
        => ProjectAccessAuthorization.AllowsTasks(context, [card.ProjectName], IamPermissions.ProjectCardsWrite, projects)
            && (!ContributorAccessPolicy.IsProductSession(context) || card.State == TaskStates.HumanReview);

    private static (string Actor, string Name) Caller(HttpContext context)
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal account)
            return (account.ActorId, account.ActorId);
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
            return (TimelineActors.Human(human.User.Id), human.User.DisplayName);
        var client = context.Items["ClientId"] as string ?? "";
        return (TimelineActors.Human(client), client.Length > 0 ? client : "Operator");
    }
}
