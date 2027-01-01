using System.Text.Json;
using AgentStudio.Magazine;
using AgentStudio.Goals;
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
            OperatorCoordinationStore store, ProjectRegistry projects, GoalService goals, CancellationToken ct) =>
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
            if (request.GoalKeys is { Count: > 0 } keys &&
                (request.Kind?.Trim().ToLowerInvariant() != "decided" ||
                    !goals.ValidDecisionGoals(request.Project.Trim(), keys)))
                return Results.BadRequest(new { error = "Goal keys must name goals of the project of a decision." });
            try { return Results.Ok(await store.AppendAsync(OperatorEndpoints.Actor(context), request, ct)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        }).RequirePermission(IamPermissions.ProjectCardsWrite);

        app.MapGet("/api/operator/log", ReadLog)
            .WithMetadata(new OperatorJournalRoute()).RequirePermission(IamPermissions.ProjectRead);
        app.MapPost("/api/operator/log/article", AttachArticle)
            .WithMetadata(new OperatorJournalRoute()).RequirePermission(IamPermissions.ProjectCardsWrite);
    }

    private static async Task<IResult> ReadLog(HttpContext context, string? project, long? after, string? kind,
        OperatorCoordinationStore store, DecisionDeskJournal journal, ProjectRegistry projects, WorkspaceRegistry workspaces,
        CancellationToken ct)
    {
        if (after is < 0) return Results.BadRequest(new { error = "invalid-cursor" });
        if (kind is not (null or "observed" or "decided" or "did" or "handoff"))
            return Results.BadRequest(new { error = "invalid-kind" });
        if (project is not null && project != "*"
            && !ProjectAccessAuthorization.AllowsTasks(context, [project], IamPermissions.ProjectRead, projects))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        context.Response.Headers.CacheControl = "no-store";
        var registered = projects.FindByIdOrDisplayName(project) ?? projects.FindByShortCode(project);
        if (kind == "decided" && after is null or 0) await journal.RecoverAsync(context, registered?.Id ?? project, ct);
        var page = await store.ReadAsync(project, after ?? 0, ct, registered, kind);
        var entries = page.Where(entry => entry.Project == "*"
                ? context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal { User.Role: StudioRoles.Owner }
                : ProjectAccessAuthorization.AllowsTasks(context, [entry.Project], IamPermissions.ProjectRead, projects))
            .Select(entry => entry.Article is { } article
                && (MagazineAccess.Resolve(context, article.Scope, IamPermissions.MagazineRead, projects, workspaces).Scope is not { } scope
                    || !MagazineEndpoints.CanReadInstallationIssue(context, scope, article.Slug))
                    ? entry with { Article = null, ArticleRestricted = true }
                    : entry).ToArray();
        return Results.Ok(new { entries, cursor = page.LastOrDefault()?.Cursor ?? after ?? 0 });
    }

    internal sealed record ArticleRequest(string? Project, string? Scope, string? Slug, int Revision,
        IReadOnlyList<string>? ReceiptIds, IReadOnlyList<long>? Cursors);

    private static async Task<IResult> AttachArticle(HttpContext context, ArticleRequest request,
        OperatorCoordinationStore store, DecisionDeskJournal journal, ProjectRegistry projects, WorkspaceRegistry workspaces,
        MagazineStore magazine, ILogger<OperatorCoordinationStore> logger, CancellationToken ct)
    {
        var targets = new OperatorJournalTargets(request.ReceiptIds ?? [], request.Cursors ?? []);
        if (string.IsNullOrWhiteSpace(request.Project) || request.Revision < 1
            || request.Slug is null || !MagazineLimits.SlugPattern().IsMatch(request.Slug)
            || targets.ReceiptIds.Count + targets.Cursors.Count is < 1 or > 50
            || targets.ReceiptIds.Any(id => id is null || id.Length != 64 || !id.All(Uri.IsHexDigit))
            || targets.Cursors.Any(cursor => cursor <= 0))
            return Results.BadRequest(new { error = "invalid-article-attachment" });
        if (!CanWrite(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);

        var project = projects.FindByIdOrDisplayName(request.Project) ?? projects.FindByShortCode(request.Project);
        if (request.Project == "*")
        {
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal { User.Role: StudioRoles.Owner })
                return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        else
        {
            if (!ProjectAccessAuthorization.AllowsTasks(context, [request.Project], IamPermissions.ProjectCardsWrite, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (project is null) return Results.NotFound(new { error = "project-not-found" });
        }

        var resolved = MagazineAccess.Resolve(context, request.Scope, IamPermissions.MagazineRead, projects, workspaces);
        if (resolved.Refusal is { } refusal) return refusal;
        var scope = resolved.Scope!;
        if (scope.Kind != MagazineScopeKind.Installation && (project is null
            || scope.Id != (scope.Kind == MagazineScopeKind.Project ? project.Id : project.WorkspaceId)))
            return Results.NotFound(new { error = "magazine-revision-not-found" });
        if (!MagazineEndpoints.CanReadInstallationIssue(context, scope, request.Slug))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (magazine.Get(scope, request.Slug, request.Revision) is not { } article)
            return Results.NotFound(new { error = "magazine-revision-not-found" });

        await journal.RecoverAsync(context, project?.Id ?? "*", ct);
        var reference = new OperatorJournalArticle(article.Scope, article.Slug, article.Revision);
        try
        {
            return (await store.AttachArticleAsync(project, targets, reference, ct)) switch
            {
                OperatorJournalAttachmentResult.Attached => Results.Ok(reference),
                OperatorJournalAttachmentResult.Missing => Results.NotFound(new { error = "decision-journal-entry-not-found" }),
                _ => Results.Conflict(new { error = "decision-journal-article-already-attached" }),
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException or JsonException)
        {
            logger.LogWarning(exception, "Could not attach a Magazine revision to the decision journal");
            return Results.Json(new { error = "decision-journal-unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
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

internal sealed class OperatorJournalRoute;
