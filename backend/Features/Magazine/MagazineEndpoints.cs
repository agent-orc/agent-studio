using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using Microsoft.AspNetCore.Http.Features;

namespace AgentStudio.Magazine;

/// <summary>
/// The magazine API (MAG-1): summaries the agents keep up to date, one
/// magazine for the installation, one per workspace and one per project.
/// Bodies are Markdown text served inside JSON; Studio never renders them
/// as HTML on the server. Every write is audited on the operator stream.
/// </summary>
public static class MagazineEndpoints
{
    internal const string ReadStateSuffix = "read-state";
    internal const string ReadStatePath = "/api/magazine/{scope}/{slug}/" + ReadStateSuffix;
    internal sealed record ReadAcknowledgement(int Revision);

    /// <summary>
    /// Largest PUT request. A 256 KiB body can grow when JSON escapes it;
    /// anything larger is refused before it is read.
    /// </summary>
    public const long MaxRequestBytes = 2L * 1024 * 1024;

    public static void MapMagazineEndpoints(this WebApplication app)
    {
        app.MapGet("/api/magazine", (HttpContext context, string? scope, bool? includeArchived, bool? includeReadState,
            MagazineStore store, MagazineReadStateStore readState, ProjectRegistry projects, WorkspaceRegistry workspaces) =>
        {
            var resolved = MagazineAccess.Resolve(context, scope, IamPermissions.MagazineRead, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            var canonical = resolved.Scope!;
            var articles = store.List(canonical, includeArchived == true)
                .Where(article => CanReadInstallationIssue(context, canonical, article.Slug))
                .Where(article => article.UsageProjects is not { } members
                    || ModelCallUsageReportEndpoints.Allows(context, members, projects)).ToArray();
            if (includeReadState != true) return Results.Ok(new { scope = canonical.ToString(), articles });
            return WithReaderStorage(context, () =>
            {
                var revisions = readState.Reader(context) is { } reader ? readState.Read(reader, canonical) : [];
                var seen = articles.Where(article => revisions.ContainsKey(article.Slug))
                    .ToDictionary(article => article.Slug, article => revisions[article.Slug], StringComparer.Ordinal);
                return Results.Ok(new { scope = canonical.ToString(), articles, readState = seen });
            });
        }).WithMetadata(new MagazineReadRoute()).RequirePermission(IamPermissions.MagazineRead);

        app.MapPost(ReadStatePath, (HttpContext context, string scope, string slug, ReadAcknowledgement request,
            MagazineStore store, MagazineReadStateStore readState, ProjectRegistry projects, WorkspaceRegistry workspaces) =>
        {
            var resolved = MagazineAccess.Resolve(context, scope, IamPermissions.MagazineRead, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            if (!CanReadInstallationIssue(context, resolved.Scope!, slug)) return InstallationIssueDenied();
            if (readState.Reader(context) is not { } reader)
                return Error(StatusCodes.Status403Forbidden, "magazine-reader-required", "Sign in as a person to record a read.");
            if (request.Revision < 1)
                return Error(StatusCodes.Status400BadRequest, "magazine-revision-invalid", "The revision must be positive.");

            return Guarded(() =>
            {
                var canonical = resolved.Scope!;
                var usage = ModelCallUsagePeriod.ReservedSlug(slug) ? store.GetUsageIssue(canonical, slug, request.Revision) : null;
                if (usage is { } report &&
                    !ModelCallUsageReportEndpoints.Allows(context, report.Snapshot.Projects.Select(project => project.Id), projects))
                    return ModelCallUsageReportEndpoints.Denied();
                var article = usage?.Article ?? store.Get(canonical, slug, request.Revision);
                if (article is null) return NotFound(request.Revision);
                return WithReaderStorage(context, () => Results.Ok(new
                {
                    revision = readState.Acknowledge(reader, canonical, article.Slug, article.Revision),
                }));
            });
        }).WithMetadata(new MagazineReadRoute());

        app.MapPost("/api/magazine/owner-notifications", (HttpContext context, MagazineOwnerNotifications.SyncRequest request,
            MagazineOwnerNotifications notifications, ILogger<MagazineOwnerNotifications> logger) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
                || context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
                || access.TaskServerRole() != StudioRoles.Owner)
                return Error(StatusCodes.Status403Forbidden, "magazine-owner-required", "Sign in as an owner to receive notices.");
            if (!MagazineOwnerNotifications.IsValid(request))
                return Error(StatusCodes.Status400BadRequest, "magazine-notification-request-invalid",
                    "Provide a client ID and a bounded list of notification acknowledgements.");

            try
            {
                return Results.Ok(new { notices = notifications.Sync(context, human.Session.UserId, request) });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(exception, "Magazine owner notifications are unavailable.");
                return Error(StatusCodes.Status503ServiceUnavailable, "magazine-notifications-unavailable",
                    "Magazine notifications are temporarily unavailable.");
            }
        }).WithMetadata(new MagazineReadRoute()).RequirePermission(IamPermissions.MagazineRead);

        app.MapGet("/api/magazine/{scope}/{slug}", async (HttpContext context, string scope, string slug, int? revision,
            MagazineStore store, ProjectRegistry projects, WorkspaceRegistry workspaces, CancellationToken ct) =>
        {
            var resolved = MagazineAccess.Resolve(context, scope, IamPermissions.MagazineRead, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            if (!CanReadInstallationIssue(context, resolved.Scope!, slug)) return InstallationIssueDenied();
            if (ModelCallUsagePeriod.ReservedSlug(slug) &&
                store.GetUsageIssue(resolved.Scope!, slug, revision) is { } usage)
            {
                if (!ModelCallUsageReportEndpoints.Allows(context, usage.Snapshot.Projects.Select(project => project.Id), projects))
                    return ModelCallUsageReportEndpoints.Denied();
                var reports = context.RequestServices.GetRequiredService<ModelCallUsageReports>();
                if (await reports.ReadRefusalAsync(usage.Snapshot, ct) is { } sourceRefusal) return sourceRefusal;
                context.Response.Headers.CacheControl = "no-store";
                SetEtag(context, usage.Article.CurrentRevision);
                return Results.Ok(usage.Article);
            }
            if (resolved.Scope!.Kind == MagazineScopeKind.Installation && InstallationEdition.Reserved(slug))
                context.Response.Headers.CacheControl = "no-store";
            return Guarded(() =>
            {
                var article = store.Get(resolved.Scope!, slug, revision);
                if (article is null) return NotFound(revision);
                SetEtag(context, article.CurrentRevision);
                return Results.Ok(article);
            });
        }).WithMetadata(new MagazineReadRoute()).RequirePermission(IamPermissions.MagazineRead);

        app.MapGet("/api/magazine/{scope}/{slug}/history", (HttpContext context, string scope, string slug,
            MagazineStore store, ProjectRegistry projects, WorkspaceRegistry workspaces) =>
        {
            var resolved = MagazineAccess.Resolve(context, scope, IamPermissions.MagazineRead, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            if (!CanReadInstallationIssue(context, resolved.Scope!, slug)) return InstallationIssueDenied();
            var currentUsage = ModelCallUsagePeriod.ReservedSlug(slug) ? store.GetUsageIssue(resolved.Scope!, slug) : null;
            if (currentUsage is { } usage &&
                !ModelCallUsageReportEndpoints.Allows(context, usage.Snapshot.Projects.Select(project => project.Id), projects))
                return ModelCallUsageReportEndpoints.Denied();
            return Guarded(() =>
            {
                var revisions = store.History(resolved.Scope!, slug, includeUsageReports: currentUsage is not null);
                if (revisions is null || revisions.Count == 0) return NotFound(null);
                if (currentUsage is not null)
                    revisions = revisions.Where(item => store.GetUsageIssue(resolved.Scope!, slug, item.Revision) is { } snapshot
                        && ModelCallUsageReportEndpoints.Allows(context, snapshot.Snapshot.Projects.Select(project => project.Id), projects))
                        .Select(item => item with { BodyBytes = 0 }).ToArray();
                if (revisions.Count == 0) return NotFound(null);
                SetEtag(context, revisions[0].Revision);
                return Results.Ok(new
                {
                    scope = resolved.Scope!.ToString(), slug, currentRevision = revisions[0].Revision, revisions,
                });
            });
        }).WithMetadata(new MagazineReadRoute()).RequirePermission(IamPermissions.MagazineRead);

        app.MapGet("/api/magazine/installation/{slug}/issue-evidence", (HttpContext context, string slug, int? revision,
            MagazineStore store, ProjectRegistry projects, WorkspaceRegistry workspaces) =>
        {
            var resolved = MagazineAccess.Resolve(context, "installation", IamPermissions.MagazineRead, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            if (!CanReadInstallationIssue(context, resolved.Scope!, slug)) return InstallationIssueDenied();
            context.Response.Headers.CacheControl = "no-store";
            return Guarded(() => store.GetInstallationIssue(slug, revision) is { } issue
                ? Results.Ok(issue) : NotFound(revision));
        }).WithMetadata(new MagazineReadRoute()).RequirePermission(IamPermissions.MagazineRead);

        app.MapPut("/api/magazine/{scope}/{slug}", async (HttpContext context, string scope, string slug,
            MagazineStore store, ProjectRegistry projects, WorkspaceRegistry workspaces, ControlPlaneAuditLog audit,
            CancellationToken ct) =>
        {
            var resolved = MagazineAccess.Resolve(context, scope, IamPermissions.MagazineWrite, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            if (!TryParseIfMatch(context.Request.Headers.IfMatch.ToString(), out var expected))
                return Error(StatusCodes.Status400BadRequest, "if-match-invalid",
                    "If-Match carries the article's current revision, for example \"3\".");
            var (request, readRefusal) = await ReadUpsertAsync(context, ct);
            if (readRefusal is not null) return readRefusal;
            var actor = OperatorEndpoints.Actor(context);
            return Guarded(() =>
            {
                var (article, created) = store.Upsert(resolved.Scope!, slug, request!, actor, expected);
                audit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, actor,
                    "magazine.article.upsert", created ? "created" : "updated", Target(article),
                    Details: new
                    {
                        article.Scope, article.Slug, article.Revision, article.Kind,
                        bodyBytes = System.Text.Encoding.UTF8.GetByteCount(article.Body),
                    }));
                SetEtag(context, article.Revision);
                return created
                    ? Results.Created($"/api/magazine/{Uri.EscapeDataString(article.Scope)}/{article.Slug}", article)
                    : Results.Ok(article);
            });
        }).RequirePermission(IamPermissions.MagazineWrite);

        app.MapPost("/api/magazine/{scope}/{slug}/pin", (HttpContext context, string scope, string slug,
            MagazineFlagRequest? request, MagazineStore store, ProjectRegistry projects, WorkspaceRegistry workspaces,
            ControlPlaneAuditLog audit) =>
        {
            var resolved = MagazineAccess.Resolve(context, scope, IamPermissions.MagazineWrite, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            if (!CanReadInstallationIssue(context, resolved.Scope!, slug)) return InstallationIssueDenied();
            if (ModelCallUsagePeriod.ReservedSlug(slug) &&
                store.GetUsageIssue(resolved.Scope!, slug) is { } usage &&
                !ModelCallUsageReportEndpoints.Allows(context, usage.Snapshot.Projects.Select(project => project.Id), projects))
                return ModelCallUsageReportEndpoints.Denied();
            var pinned = request?.Pinned ?? true;
            return Guarded(() => Flag(context, audit, store.SetPinned(resolved.Scope!, slug, pinned),
                pinned ? "magazine.article.pin" : "magazine.article.unpin"));
        }).RequirePermission(IamPermissions.MagazineWrite);

        app.MapPost("/api/magazine/{scope}/{slug}/archive", (HttpContext context, string scope, string slug,
            MagazineFlagRequest? request, MagazineStore store, ProjectRegistry projects, WorkspaceRegistry workspaces,
            ControlPlaneAuditLog audit) =>
        {
            var resolved = MagazineAccess.Resolve(context, scope, IamPermissions.MagazineWrite, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            if (!CanReadInstallationIssue(context, resolved.Scope!, slug)) return InstallationIssueDenied();
            if (ModelCallUsagePeriod.ReservedSlug(slug) &&
                store.GetUsageIssue(resolved.Scope!, slug) is { } usage &&
                !ModelCallUsageReportEndpoints.Allows(context, usage.Snapshot.Projects.Select(project => project.Id), projects))
                return ModelCallUsageReportEndpoints.Denied();
            var archived = request?.Archived ?? true;
            return Guarded(() => Flag(context, audit, store.SetArchived(resolved.Scope!, slug, archived),
                archived ? "magazine.article.archive" : "magazine.article.restore"));
        }).RequirePermission(IamPermissions.MagazineWrite);
    }

    private static IResult Flag(HttpContext context, ControlPlaneAuditLog audit, MagazineArticleSummary? article, string operation)
    {
        if (article is null) return NotFound(null);
        audit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, OperatorEndpoints.Actor(context),
            operation, "success", $"{article.Scope}/{article.Slug}",
            Details: new { article.Scope, article.Slug, article.Pinned, article.ArchivedAt }));
        SetEtag(context, article.Revision);
        return Results.Ok(article);
    }

    private static async Task<(MagazineUpsertRequest? Request, IResult? Refusal)> ReadUpsertAsync(
        HttpContext context, CancellationToken ct)
    {
        if (context.Request.ContentLength is > MaxRequestBytes)
            return (null, Error(StatusCodes.Status413PayloadTooLarge, "magazine-body-too-large",
                $"The request has {context.Request.ContentLength} bytes; an article body holds at most {MagazineLimits.MaxBodyBytes} bytes (256 KiB)."));
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxRequestBytes;
        try
        {
            var request = await context.Request.ReadFromJsonAsync<MagazineUpsertRequest>(ct);
            return request is null
                ? (null, Error(StatusCodes.Status400BadRequest, "magazine-request-invalid", "The request body is a JSON article."))
                : (request, null);
        }
        catch (JsonException)
        {
            return (null, Error(StatusCodes.Status400BadRequest, "magazine-request-invalid", "The request body is not a valid JSON article."));
        }
        catch (InvalidOperationException)
        {
            return (null, Error(StatusCodes.Status415UnsupportedMediaType, "magazine-request-invalid", "Send the article as application/json."));
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, Error(StatusCodes.Status413PayloadTooLarge, "magazine-body-too-large",
                $"An article body holds at most {MagazineLimits.MaxBodyBytes} bytes (256 KiB)."));
        }
    }

    internal static bool CanReadInstallationIssue(HttpContext context, MagazineScope scope, string slug)
        => scope.Kind != MagazineScopeKind.Installation || !InstallationEdition.Reserved(slug)
            || context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is
                HumanPrincipal { User.Role: StudioRoles.Owner, Session.SecondFactorEnrollmentOnly: false }
            && context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
            && access.Allows(IamPermissions.MagazineRead, PermissionTarget.WorkspaceWide);

    private static IResult InstallationIssueDenied()
        => Error(StatusCodes.Status403Forbidden, "installation-issue-owner-required",
            "Sign in as an Owner with installation Magazine access.");

    /// <summary>
    /// Reads <c>If-Match</c>: absent is null, otherwise one revision number,
    /// quoted or bare, optionally weak (<c>W/"3"</c>).
    /// </summary>
    internal static bool TryParseIfMatch(string? header, out int? revision)
    {
        revision = null;
        var text = header?.Trim();
        if (string.IsNullOrEmpty(text)) return true;
        if (text.StartsWith("W/", StringComparison.Ordinal)) text = text[2..];
        text = text.Trim('"');
        if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            && value >= 0)
        {
            revision = value;
            return true;
        }
        return false;
    }

    private static IResult Guarded(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (MagazineException exception)
        {
            return Results.Json(new
            {
                error = exception.Code, message = exception.Message, currentRevision = exception.CurrentRevision,
            }, statusCode: exception.Status);
        }
    }

    private static string Target(MagazineArticle article) => $"{article.Scope}/{article.Slug}@{article.Revision}";

    private static void SetEtag(HttpContext context, int revision)
        => context.Response.Headers.ETag = $"\"{revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"";

    private static IResult WithReaderStorage(HttpContext context, Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            context.RequestServices.GetRequiredService<ILogger<MagazineReadStateStore>>()
                .LogWarning(exception, "Magazine reader state is unavailable.");
            return Error(StatusCodes.Status503ServiceUnavailable, "magazine-read-state-unavailable",
                "Magazine reader state is temporarily unavailable.");
        }
    }

    private static IResult NotFound(int? revision) => revision is null
        ? Error(StatusCodes.Status404NotFound, "magazine-article-not-found", "No article has this slug in this magazine.")
        : Error(StatusCodes.Status404NotFound, "magazine-revision-not-found", $"The article has no revision {revision}.");

    internal static IResult Error(int status, string code, string message)
        => Results.Json(new { error = code, message }, statusCode: status);
}

/// <summary>
/// Who reads and writes which magazine. The access middleware already
/// checked the route permission and, for <c>project:</c> routes, the project;
/// this repeats the project check and decides the installation and workspace
/// magazines, which the middleware defers here:
/// <list type="bullet">
/// <item>a project's magazine needs the permission in that project;</item>
/// <item>a workspace's magazine is readable where one of its projects is,
/// and writable only with a workspace binding;</item>
/// <item>the installation's magazine needs a workspace binding.</item>
/// </list>
/// Without a captured <see cref="RequestAccess"/> (local profile) the local
/// operator reads and writes every scope.
/// </summary>
public static class MagazineAccess
{
    public sealed record Resolution(MagazineScope? Scope, IResult? Refusal);

    public static Resolution Resolve(HttpContext context, string? scopeText, string permission,
        ProjectRegistry projects, WorkspaceRegistry workspaces)
        => Resolve(scopeText, permission, projects, workspaces,
            context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess);

    internal static Resolution Resolve(string? scopeText, string permission,
        ProjectRegistry projects, WorkspaceRegistry workspaces, RequestAccess? access)
    {
        if (!MagazineScope.TryParse(scopeText, out var scope))
            return Refuse(StatusCodes.Status400BadRequest, "magazine-scope-invalid",
                "The scope is installation, workspace:<id> or project:<id>.");
        switch (scope.Kind)
        {
            case MagazineScopeKind.Project:
            {
                var project = projects.FindById(scope.Id!) ?? projects.FindByShortCode(scope.Id);
                if (project is null) return Refuse(StatusCodes.Status404NotFound, "magazine-scope-not-found", "No project has this id.");
                var canonical = scope.WithId(project.Id);
                if (permission == IamPermissions.MagazineWrite) return AuthorizeWrite(canonical, access);
                if (access is not null && !access.AllowsProject(permission, project.Id)) return Forbidden(permission);
                return new Resolution(canonical, null);
            }
            case MagazineScopeKind.Workspace:
            {
                workspaces.EnsureLoaded();
                var workspace = workspaces.Find(scope.Id!);
                if (workspace is null) return Refuse(StatusCodes.Status404NotFound, "magazine-scope-not-found", "No workspace has this id.");
                if (permission == IamPermissions.MagazineWrite) return AuthorizeWrite(scope.WithId(workspace.Id), access);
                if (access is not null && !access.Allows(permission, PermissionTarget.WorkspaceWide)
                    && (permission != IamPermissions.MagazineRead
                        || !projects.List().Any(project => !project.Archived
                            && string.Equals(project.WorkspaceId, workspace.Id, StringComparison.OrdinalIgnoreCase)
                            && access.AllowsProject(permission, project.Id))))
                    return Forbidden(permission);
                return new Resolution(scope.WithId(workspace.Id), null);
            }
            default:
                if (permission == IamPermissions.MagazineWrite) return AuthorizeWrite(MagazineScope.Installation, access);
                if (access is not null && !access.Allows(permission, PermissionTarget.WorkspaceWide)) return Forbidden(permission);
                return new Resolution(MagazineScope.Installation, null);
        }
    }

    /// <summary>Checks write access after the owning registry has resolved the audience.</summary>
    internal static Resolution AuthorizeWrite(HttpContext context, MagazineScope scope)
        => AuthorizeWrite(scope, context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess);

    private static Resolution AuthorizeWrite(MagazineScope scope, RequestAccess? access)
    {
        if (access is not null)
        {
            var allowed = scope.Kind == MagazineScopeKind.Project
                ? access.AllowsProject(IamPermissions.MagazineWrite, scope.Id)
                : access.Allows(IamPermissions.MagazineWrite, PermissionTarget.WorkspaceWide);
            if (!allowed) return Forbidden(IamPermissions.MagazineWrite);
        }
        return new Resolution(scope, null);
    }

    private static Resolution Forbidden(string permission) => Refuse(StatusCodes.Status403Forbidden, "magazine-scope-denied",
        $"No role binding grants '{permission}' for this magazine.");

    private static Resolution Refuse(int status, string code, string message)
        => new(null, MagazineEndpoints.Error(status, code, message));
}

internal sealed class MagazineReadRoute;
