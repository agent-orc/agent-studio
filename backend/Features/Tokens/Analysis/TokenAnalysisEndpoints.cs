using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Cli;
using AgentStudio.Shared;

namespace AgentStudio.Tokens;

/// <summary>
/// Read surface of the card-centric token analysis (AGT-3267):
/// <list type="bullet">
///   <item><c>GET /api/workspace/tokens/analysis?days=&amp;project=&amp;workspaceId=</c>:
///   every visible card with usage in range, its usage cube, project usage
///   outside cards, and the quota windows with tokens per quota point.</item>
///   <item><c>GET /api/projects/{project}/token-usage/analysis/cards/{jobId}</c>:
///   the drill-down timeline of one card.</item>
///   <item><c>GET /api/projects/{project}/token-usage/analysis/cards/{jobId}/cost</c>:
///   the cost of one card with its parts, records, and the finished cards near it.</item>
/// </list>
/// Visibility, not enforcement: nothing here influences scheduling.
/// </summary>
public static class TokenAnalysisEndpoints
{
    public static void MapTokenAnalysisEndpoints(this WebApplication app)
    {
        app.MapGet("/api/workspace/tokens/subscription-week", (HttpContext context, string cli,
            string? subscriptionKey, string? workspaceId, WorkspaceRegistry workspaces,
            ProjectRegistry registry, QuotaService quota, TokenAnalysisService analysis) =>
        {
            if (cli is not ("claude" or "codex"))
                return Results.BadRequest(new { error = "A supported CLI is required." });
            var workspace = string.IsNullOrWhiteSpace(workspaceId)
                ? workspaces.List().FirstOrDefault(item => item.IsDefault) ?? workspaces.List().FirstOrDefault()
                : workspaces.Find(workspaceId);
            if (workspace is null) return Results.NotFound(new { error = "Unknown workspace." });
            var human = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal;
            var visible = registry.List().Where(record => !record.Archived
                    && string.Equals(record.WorkspaceId, workspace.Id, StringComparison.OrdinalIgnoreCase))
                .Where(record => human is null || ProjectAccessAuthorization.Allows(human.User, record.Id, registry))
                .ToList();
            if (human is not null && !ProjectAccessAuthorization.HasUnrestrictedProjectAccess(human.User)
                && visible.Count == 0) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var accounts = quota.GetCached().Snapshots
                .Where(snapshot => string.Equals(snapshot.CliType, cli, StringComparison.OrdinalIgnoreCase)).ToList();
            var account = accounts.FirstOrDefault(snapshot => string.Equals(snapshot.SubscriptionKey,
                subscriptionKey, StringComparison.Ordinal)) ?? (accounts.Count == 1 ? accounts[0] : null);
            if (account is null) return Results.NotFound(new { error = "No matching CLI subscription was reported." });
            var weeklyWindows = account.Windows.Where(window =>
                QuotaForecastPolicy.Classify(window.Label) == QuotaWindowKind.Weekly
                && !window.Label.Contains("spark", StringComparison.OrdinalIgnoreCase)).ToList();
            var weekly = weeklyWindows.FirstOrDefault(window => window.Label.Contains("all", StringComparison.OrdinalIgnoreCase))
                ?? weeklyWindows.FirstOrDefault();
            var sources = visible.Select(record => new TokenAnalysisProjectSource(record.Id,
                record.DisplayName, record.StorageLocation)).ToList();
            return Results.Ok(analysis.SubscriptionWeek(cli, account.SubscriptionKey, weekly,
                account.FetchedAt, sources, accounts.Count > 1,
                human is null || ProjectAccessAuthorization.HasUnrestrictedProjectAccess(human.User)));
        });

        app.MapGet("/api/workspace/tokens/analysis", (HttpContext context, int? days, string? project,
            string? workspaceId, WorkspaceRegistry workspaces, ProjectRegistry registry,
            TokenAnalysisService analysis) =>
        {
            var workspace = string.IsNullOrWhiteSpace(workspaceId)
                ? workspaces.List().FirstOrDefault(item => item.IsDefault) ?? workspaces.List().FirstOrDefault()
                : workspaces.Find(workspaceId);
            if (workspace is null) return Results.NotFound(new { error = "Unknown workspace." });
            var human = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal;
            var visible = registry.List()
                .Where(record => !record.Archived
                    && string.Equals(record.WorkspaceId, workspace.Id, StringComparison.OrdinalIgnoreCase))
                .Where(record => human is null || ProjectAccessAuthorization.Allows(human.User, record.Id, registry))
                .ToList();
            if (human is not null && !ProjectAccessAuthorization.HasUnrestrictedProjectAccess(human.User)
                && visible.Count == 0)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!string.IsNullOrWhiteSpace(project))
            {
                visible = visible.Where(record => Names(record, project!)).ToList();
                if (visible.Count == 0) return Results.NotFound(new { error = $"Unknown project '{project}'" });
            }
            var sources = visible
                .Select(record => new TokenAnalysisProjectSource(record.Id, record.DisplayName, record.StorageLocation))
                .ToList();
            return Results.Ok(analysis.Analyze(sources, days));
        });

        app.MapGet("/api/projects/{projectName}/token-usage/analysis/cards/{jobId}", (HttpContext context,
            string projectName, string jobId, TaskScannerService scanner, ProjectRegistry registry,
            TokenAnalysisService analysis) =>
        {
            if (CardSource(context, projectName, jobId, scanner, registry) is var (source, refusal) && source is null)
                return refusal!;
            var detail = analysis.CardDetail(source, jobId);
            return detail is null
                ? Results.NotFound(new { error = $"No token activity recorded for card '{jobId}'." })
                : Results.Ok(detail);
        });

        app.MapGet("/api/projects/{projectName}/token-usage/analysis/cards/{jobId}/cost", (HttpContext context,
            string projectName, string jobId, TaskScannerService scanner, ProjectRegistry registry,
            CardCostService costs, QuotaService quota) =>
        {
            if (CardSource(context, projectName, jobId, scanner, registry) is var (source, refusal) && source is null)
                return refusal!;
            var cost = costs.Read(source.Name, source.Path, jobId, CardCostFold.SubscriptionClis(quota.GetCached().Snapshots));
            return cost is null
                ? Results.NotFound(new { error = $"Unknown card '{jobId}'." })
                : Results.Ok(cost);
        });
    }

    /// <summary>The project of a card read, or the answer that refuses it.</summary>
    private static (TokenAnalysisProjectSource? Source, IResult? Refusal) CardSource(HttpContext context,
        string projectName, string jobId, TaskScannerService scanner, ProjectRegistry registry)
    {
        if (string.IsNullOrWhiteSpace(projectName))
            return (null, Results.BadRequest(new { error = "project required" }));
        if (string.IsNullOrWhiteSpace(jobId))
            return (null, Results.BadRequest(new { error = "job id required" }));
        var record = registry.List().FirstOrDefault(candidate => !candidate.Archived && Names(candidate, projectName));
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
            && (record is null || !ProjectAccessAuthorization.Allows(human.User, record.Id, registry)))
            return (null, Results.StatusCode(StatusCodes.Status403Forbidden));
        var entry = scanner.GetWatchPaths().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, record?.DisplayName ?? projectName, StringComparison.OrdinalIgnoreCase));
        if (record is null && entry is null)
            return (null, Results.NotFound(new { error = $"Unknown project '{projectName}'" }));
        return (record is not null
            ? new TokenAnalysisProjectSource(record.Id, record.DisplayName, record.StorageLocation)
            : new TokenAnalysisProjectSource(null, entry!.Name, entry.Path), null);
    }

    private static bool Names(ProjectRecord record, string name)
        => string.Equals(record.Id, name, StringComparison.OrdinalIgnoreCase)
           || string.Equals(record.DisplayName, name, StringComparison.OrdinalIgnoreCase);
}
