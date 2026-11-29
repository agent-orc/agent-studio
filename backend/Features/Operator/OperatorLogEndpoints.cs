using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;
using AgentStudio.TaskServer;

namespace AgentStudio.Operator;

public static class OperatorLogEndpoints
{
    public static void MapOperatorLogEndpoints(this WebApplication app)
    {
        var cases = app.MapGroup("/api/projects/{project}/operator-cases").WithMetadata(new OperatorCaseRoute());
        cases.MapGet("", (HttpContext context, string project, string? family, string? provenance) =>
            DispatchCaseAsync(context, new(project, "list", Family: family, Provenance: provenance)))
            .RequirePermission(IamPermissions.ProjectRead);
        cases.MapGet("/export", (HttpContext context, string project, string? family, string? provenance) =>
            DispatchCaseAsync(context, new(project, "export", Family: family, Provenance: provenance)))
            .RequirePermission(IamPermissions.ProjectRead);
        cases.MapGet("/{caseId:guid}", (HttpContext context, string project, Guid caseId) =>
            DispatchCaseAsync(context, new(project, "read", caseId))).RequirePermission(IamPermissions.ProjectRead);
        cases.MapPost("", (HttpContext context, string project, JsonElement body) =>
            DispatchCaseAsync(context, new(project, "create", Body: body))).RequirePermission(IamPermissions.ProjectCardsWrite);
        cases.MapPost("/{caseId:guid}/revisions", (HttpContext context, string project, Guid caseId, JsonElement body) =>
            DispatchCaseAsync(context, new(project, "revisions", caseId, body))).RequirePermission(IamPermissions.ProjectCardsWrite);
        cases.MapPost("/{caseId:guid}/reviews", (HttpContext context, string project, Guid caseId, JsonElement body) =>
            DispatchCaseAsync(context, new(project, "reviews", caseId, body))).RequirePermission(IamPermissions.ProjectCardsReview);
        cases.MapPost("/{caseId:guid}/hold", (HttpContext context, string project, Guid caseId, JsonElement body) =>
            DispatchCaseAsync(context, new(project, "hold", caseId, body))).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapPost("/api/operator/log", async (HttpContext context, OperatorLogRequest request,
            OperatorCoordinationStore store, ProjectRegistry projects, CancellationToken ct) =>
        {
            if (!CanWrite(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (string.IsNullOrWhiteSpace(request.Project))
                return Results.BadRequest(new { error = "project-required" });
            if (request.Project != "*" && !ProjectAccessAuthorization.AllowsTasks(context, [request.Project],
                    IamPermissions.ProjectCardsWrite, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request.Project == "*" && context.Items[AccessSecurityMiddleware.HumanPrincipalItem]
                    is not HumanPrincipal { User.Role: StudioRoles.Owner })
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try { return Results.Ok(await store.AppendAsync(OperatorEndpoints.Actor(context), request, ct)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        }).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapGet("/api/operator/log", async (HttpContext context, string? project, long? after,
            OperatorCoordinationStore store, ProjectRegistry projects, CancellationToken ct) =>
        {
            if (after is < 0) return Results.BadRequest(new { error = "invalid-cursor" });
            if (project is not null && project != "*"
                && !ProjectAccessAuthorization.AllowsTasks(context, [project],
                    IamPermissions.ProjectRead, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var canonical = projects.FindByIdOrDisplayName(project)?.Id;
            var entries = (await store.ReadAsync(project, after ?? 0, ct, canonical))
                .Where(entry => entry.Project == "*"
                    ? context.Items[AccessSecurityMiddleware.HumanPrincipalItem]
                        is HumanPrincipal { User.Role: StudioRoles.Owner }
                    : ProjectAccessAuthorization.AllowsTasks(context, [entry.Project],
                        IamPermissions.ProjectRead, projects)).ToArray();
            return Results.Ok(new { entries, cursor = entries.LastOrDefault()?.Cursor ?? after ?? 0 });
        }).RequirePermission(IamPermissions.ProjectRead);
    }

    private static async Task<IResult> DispatchCaseAsync(HttpContext context, OperatorCaseRequest request)
    {
        context.Response.Headers.CacheControl = "no-store";
        var projects = context.RequestServices.GetRequiredService<ProjectRegistry>();
        var permission = CasePermission(request.Operation);
        if (request.Project is "*" or TaskServerStore.UnscopedProjectToken)
            return Results.BadRequest(new { error = "project-required" });
        if (!ProjectAccessAuthorization.AllowsTasks(context, [request.Project], permission, projects))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var human = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal;
        var account = context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] as ServiceAccountPrincipal;
        var owner = account is null && (human is null || human.User.Role == StudioRoles.Owner);
        if (request.Operation == "hold" && !owner)
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var project = projects.FindByIdOrDisplayName(request.Project) ?? projects.FindByShortCode(request.Project);
        var store = context.RequestServices.GetRequiredService<OperatorCoordinationStore>();
        if (project is null && !store.UsesTaskServer) return Results.NotFound(new { error = "project-not-found" });
        var identity = store.UsesTaskServer
            ? projects.FindByShortCode(request.Project)?.DisplayName ?? request.Project
            : project!.Id;
        return await store.DispatchCaseAsync(
            request, project?.WorkspaceId ?? "", identity, OperatorEndpoints.Actor(context), owner, context.RequestAborted);
    }

    private static string CasePermission(string operation) => operation switch
    {
        "list" or "export" or "read" => IamPermissions.ProjectRead,
        "reviews" => IamPermissions.ProjectCardsReview,
        _ => IamPermissions.ProjectCardsWrite,
    };

    private static bool CanWrite(HttpContext context)
        => context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal
            || context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                && human.User.Role == StudioRoles.Owner
            || context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is null
                && context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is null;
}

internal sealed class OperatorCaseRoute;
