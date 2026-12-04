using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.Magazine;

internal static class ModelCallUsageReportEndpoints
{
    internal static void MapModelCallUsageReportEndpoints(this WebApplication app)
    {
        app.MapGet("/api/workspace/model-calls/reports", async (HttpContext context, string? period, DateOnly? date,
            string? workspaceId, string? project, int? revision, WorkspaceRegistry workspaces, ProjectRegistry projects,
            MagazineStore store, ModelCallUsageReports reports, CancellationToken ct) =>
        {
            if (period is not ("day" or "week") || date is not { Year: >= 1970 and < 9999 } requested || revision is < 1)
                return MagazineEndpoints.Error(400, "model-usage-report-invalid",
                    "Choose day or week, a calendar date, and an optional positive revision.");

            var workspace = string.IsNullOrWhiteSpace(workspaceId)
                ? workspaces.List().FirstOrDefault(item => item.IsDefault) ?? workspaces.List().FirstOrDefault()
                : workspaces.Find(workspaceId);
            if (workspace is null) return Results.NotFound();

            var resolved = MagazineAccess.Resolve(context, project is null ? "workspace:" + workspace.Id : "project:" + project,
                IamPermissions.MagazineRead, projects, workspaces);
            if (resolved.Refusal is { } refusal) return refusal;
            var scope = resolved.Scope!;
            if (project is not null && !string.Equals(projects.FindById(scope.Id!)?.WorkspaceId, workspace.Id, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound();

            // Weekly addressing accepts any date in the same ISO week. The
            // stored period supplies the original calendar and cutoffs.
            var slug = ModelCallUsagePeriod.For(period, requested, TimeZoneInfo.Utc).Slug;
            if (store.GetUsageIssue(scope, slug, revision) is not { } issue ||
                !string.Equals(issue.Snapshot.Workspace, workspace.Id, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound();
            if (!Allows(context, issue.Snapshot.Projects.Select(item => item.Id), projects))
                return Denied();
            if (await reports.ReadRefusalAsync(issue.Snapshot, ct) is { } sourceRefusal) return sourceRefusal;

            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                issue.Article.Scope, issue.Article.Slug, issue.Article.Revision, issue.Article.CurrentRevision,
                magazineUrl = $"/api/magazine/{Uri.EscapeDataString(issue.Article.Scope)}/{slug}?revision={issue.Article.Revision}",
                report = issue.Snapshot,
                hotspots = issue.Snapshot.Projects.Where(item => item.Query is not null)
                    .Select(item => new { project = item.Id, waiting = ModelCallUsageArticle.WaitingHotspot(item.Query!, issue.Snapshot.Period) })
                    .Where(item => item.waiting is not null),
            });
        }).WithMetadata(new MagazineReadRoute()).RequirePermission(IamPermissions.MagazineRead);
    }

    internal static bool Allows(HttpContext context, IEnumerable<string> members, ProjectRegistry projects)
    {
        var access = context.Items[AccessSecurityMiddleware.RequestAccessItem] as RequestAccess;
        return members.All(project => project.Length == 0 ? access is null || access.TaskServerRole() == StudioRoles.Owner
            : projects.FindById(project) is not null && (access is null || !access.IsProductRoleIn(project)
                && access.AllowsProject(IamPermissions.ProjectRead, project)
                && access.AllowsProject(IamPermissions.MagazineRead, project)));
    }

    internal static IResult Denied() => MagazineEndpoints.Error(403, "model-usage-report-denied",
        "Access to the report's projects is required.");
}
