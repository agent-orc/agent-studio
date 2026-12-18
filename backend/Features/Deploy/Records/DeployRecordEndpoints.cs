using AgentStudio.Operator;

namespace AgentStudio.Deploy;

public static class DeployRecordEndpoints
{
    public const string Path = "/api/operations/deploy-records";

    public static void MapDeployRecordEndpoints(this WebApplication app)
    {
        app.MapPost(Path, (DeployRecordReport report, HttpContext context, DeployRecordStore store) =>
            Respond(store.Upsert(report, OperatorEndpoints.Actor(context))));
        app.MapPost("/api/projects/{projectName}/deploy/records", (string projectName, DeployRecordReport report,
            HttpContext context, DeployRecordStore store, AgentStudio.Security.AccessSecurityStore security, InstanceDeployService instance) =>
        {
            if (context.Items[AgentStudio.Security.AccessSecurityMiddleware.ServiceAccountPrincipalItem]
                is AgentStudio.Security.ServiceAccountPrincipal { Origin: AgentStudio.Security.ServiceAccountOrigins.TeamMember } account
                && !security.HasLiveTeamMemberGrant(account.TeamMemberWorkspaceId!, account.TeamMemberId!, "deploy.record"))
                return Results.StatusCode(403);
            if (string.IsNullOrWhiteSpace(report.EnvironmentId))
                return Results.BadRequest(new { error = "environmentId is required." });
            if (report.EnvironmentId == InstanceDeployService.EnvironmentId)
            {
                if (!instance.IsSource(projectName)) return Results.NotFound();
                return Respond(store.Upsert(report with { Project = null, EnvironmentId = null }, OperatorEndpoints.Actor(context)));
            }
            return Respond(store.Upsert(report with { Project = projectName }, OperatorEndpoints.Actor(context)));
        });
        app.MapPost(Path + "/import", (DeployRecordReport[] reports, HttpContext context, DeployRecordStore store) =>
            Respond(store.Import(reports, OperatorEndpoints.Actor(context))));
        app.MapGet(Path, (int? offset, int? limit, DeployRecordStore store) =>
            offset < 0 || limit is < 1 or > 100
                ? Results.BadRequest(new { error = "Use a nonnegative offset and a limit from 1 to 100." })
                : Results.Ok(store.Page(offset ?? 0, limit ?? 25)));
    }

    private static IResult Respond<T>(DeployOutcome<T> outcome) => outcome.Kind switch
    {
        DeployOutcomeKind.Ok => Results.Ok(outcome.Value),
        DeployOutcomeKind.Invalid => Results.BadRequest(new { error = outcome.Error }),
        _ => Results.Conflict(new { error = outcome.Error }),
    };
}
