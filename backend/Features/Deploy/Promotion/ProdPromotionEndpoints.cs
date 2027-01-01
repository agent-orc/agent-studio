using AgentStudio.DecisionRecords;
using AgentStudio.Security;

namespace AgentStudio.Deploy;

internal static class ProdPromotionEndpoints
{
    internal const string ReporterConfigKey = "ProdPromotion:ReporterTokenId";
    internal const string Path = "/api/instance/deploy/promotions";

    internal static void MapProdPromotionEndpoints(this WebApplication app)
    {
        app.MapPost(Path + "/{action}", async (string action, ProdPromotionRequest request, HttpContext context,
            AccessSecurityStore security, InstanceDeployService instance, ProdPromotionService service, CancellationToken ct) =>
        {
            if (Reporter(context, security) is null)
                return Results.Unauthorized();
            if (action is not ("propose" or "check") || !instance.IsSource(request.Project))
                return Results.NotFound();
            return Results.Ok(await service.DecideAsync(request, action == "propose", ct));
        }).RequirePermission(IamPermissions.Anonymous);

        app.MapPost(Path + "/record/{decisionId}", (string decisionId, DeployRecordReport report, HttpContext context,
            AccessSecurityStore security, StudioDecisionStore decisions, InstanceDeployService instance, DeployRecordStore records) =>
        {
            if (Reporter(context, security) is not { } reporter)
                return Results.Unauthorized();
            var decision = decisions.Read(decisionId);
            if (decision?.Timeline[0].ProdPromotion is not { } grounds || !instance.IsSource(grounds.Project)
                || grounds.Commit != report.ToCommit || report.Project is not null || report.EnvironmentId is not null)
                return Results.BadRequest(new { error = "promotion-record-mismatch" });
            if (report.EndedAtUtc is null && (decision.Choice != ProdPromotionPolicy.Approve
                    || decision.Status == StudioDecisionStatuses.Open)
                || report.Rollout?.PromotionDecisionId != decisionId)
                return Results.Conflict(new { error = "promotion-record-not-authorized" });
            var saved = records.RecordPromotion(report, reporter.Name);
            return saved.Kind == DeployOutcomeKind.Ok ? Results.Ok(saved.Value)
                : Results.Conflict(new { error = saved.Error });
        }).RequirePermission(IamPermissions.Anonymous);

        app.MapPost("/api/projects/{projectName}/deploy/prod-hold", (string projectName, HttpContext context,
            AccessSecurityStore security, InstanceDeployService instance, ProdPromotionService service) =>
        {
            if (StudioDecisionContext.Owner(context, security) is null)
                return Results.Json(new { error = "owner-required" }, statusCode: 403);
            if (!instance.IsSource(projectName) || !Enabled(context)) return Results.NotFound();
            return Results.Ok(service.EnsureHold(projectName));
        }).RequirePermission(IamPermissions.WorkspaceAdminister);
    }

    internal static bool Enabled(HttpContext context) => !string.IsNullOrWhiteSpace(
        context.RequestServices.GetRequiredService<IConfiguration>()[ReporterConfigKey]);

    private static DeployReporterPrincipal? Reporter(HttpContext context, AccessSecurityStore security) =>
        Enabled(context) && InstanceDeployEndpoints.Reporter(context, security) is { } reporter
        && reporter.TokenId == context.RequestServices.GetRequiredService<IConfiguration>()[ReporterConfigKey]
            ? reporter : null;

    internal static bool IsReporterRoute(string method, string path) =>
        HttpMethods.IsPost(method) && (path.Equals(Path + "/propose", StringComparison.OrdinalIgnoreCase)
            || path.Equals(Path + "/check", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Path + "/record/", StringComparison.OrdinalIgnoreCase)
                && !path[(Path.Length + "/record/".Length)..].Contains('/'));
}
