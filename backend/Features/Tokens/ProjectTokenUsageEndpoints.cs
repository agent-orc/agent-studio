

namespace AgentStudio.Tokens;

/// <summary>
/// Read surface for the project Token Usage panel (slice 8 of the
/// quality-system mockup, docs/mockups/quality-system/, "Token Usage"
/// surface). Four routes that all read the same project's
/// canonical token aggregation surface:
///
/// <list type="bullet">
///   <item>Summary: lifetime + rolling 24h / 7d totals plus the Job / Supporting
///   / Orchestrator category split (taxonomy.md vocabulary).</item>
///   <item>Heatmap: rows = jobs (most expensive first), columns = days.</item>
///   <item>Expensive jobs: top N jobs by total tokens.</item>
///   <item>Job detail: per-run breakdown with deltas for one job.</item>
/// </list>
///
/// Visibility, not enforcement (Critical Boundaries): these endpoints read a
/// deduplicated union of historical bus telemetry and durable task token
/// receipts. Benchmark runs use the same summary to apply their explicit run limit.
/// </summary>
public static class ProjectTokenUsageEndpoints
{
    public static void MapProjectTokenUsageEndpoints(this WebApplication app)
    {
        app.MapUsageReaderEndpoints();
        app.MapGet("/api/projects/{projectName}/token-usage/by-phase", (
            string projectName, HttpContext context, TaskScannerService scanner, ProjectTokenLedger ledger,
            AgentStudio.Registry.ProjectRegistry projects, ITokenPricing pricing) =>
        {
            var project = context.Items[typeof(AgentStudio.Security.UsageReaderToken)] is AgentStudio.Security.UsageReaderToken token
                ? projects.FindById(token.Project) : projects.FindByIdOrDisplayName(projectName);
            if (project is null || project.Archived) return Results.NotFound(new { error = "unknown-project" });
            var entry = scanner.GetWatchPaths().FirstOrDefault(item =>
                WatchPathComparison.PathsEqual(item.Path, project.StorageLocation));
            if (entry is null) return Results.NotFound(new { error = "unknown-project" });
            // Historical bus folders use display names, including names used before a rename.
            // A shared or path-shaped name cannot establish an isolated ledger.
            if (!string.Equals(entry.Name, project.DisplayName, StringComparison.Ordinal)
                || entry.Name is "." or ".."
                || entry.Name.Contains('/') || entry.Name.Contains('\\')
                || Path.IsPathRooted(entry.Name)
                || string.Equals(entry.Name, AgentStudio.Bus.AgentMessageBusPaths.WorkspaceScope, StringComparison.OrdinalIgnoreCase)
                || projects.List().Any(other => other.Id != project.Id
                    && (string.Equals(other.DisplayName, entry.Name, StringComparison.OrdinalIgnoreCase)
                        || other.SecretDisplayNames.Contains(entry.Name, StringComparer.OrdinalIgnoreCase))))
                return Results.Json(new { error = "usage-project-ambiguous" }, statusCode: 403);
            var snapshot = ledger.LoadSnapshot(entry.Name, entry.Path);
            // A permanently deleted project can leave historical bus data under a reused name.
            var entries = snapshot.Entries.Where(call => call.Ts.ToUniversalTime() >= project.CreatedAt.ToUniversalTime()).ToArray();
            return Results.Ok(new { project = entry.Name, rows = ProjectUsageByPhase.Fold(pricing.Price(entries),
                scanner.ScanAutomationJobsWithArchive(entry.Path).GroupBy(job => job.Id)
                    .ToDictionary(group => group.Key, group => group.First())), freshness = snapshot.Freshness, disclaimer = TokenCostDisclaimer.Text });
        }).WithMetadata(new UsageReaderRoute());

        app.MapGet("/api/projects/{projectName}/token-usage/integration-conflict-rounds", (
            string projectName, DateOnly? day, TaskScannerService scanner, TimelineLog timeline, TimeProvider clock) =>
        {
            var entry = scanner.GetWatchPaths().FirstOrDefault(e =>
                string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var utcDay = day ?? DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            var cards = scanner.ScanAutomationJobsWithArchive(entry.Path);
            return Results.Ok(IntegrationConflictRoundCounts.Read(utcDay,
                cards.Select(card => timeline.ReadAll(card.FolderPath))));
        });

        app.MapGet("/api/projects/{projectName}/token-usage/summary", async (
            string projectName,
            TaskScannerService scanner,
            ITokenAggregator tokens, TokenEndpointReads reads, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e =>
                string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return await reads.ReadAsync("summary:" + entry.Name + "\n" + entry.Path,
                () => Task.FromResult<object>(tokens.ProjectSummary(entry.Name, entry.Path)), ct);
        });

        app.MapGet("/api/projects/{projectName}/token-usage/heatmap", (
            string projectName,
            int? days,
            TaskScannerService scanner,
            ITokenAggregator tokens) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e =>
                string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(tokens.ProjectHeatmap(projectName, entry.Path,
                days ?? ProjectTokenUsageFold.DefaultHeatmapDays));
        });

        app.MapGet("/api/projects/{projectName}/token-usage/expensive", (
            string projectName,
            int? limit,
            TaskScannerService scanner,
            ITokenAggregator tokens) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e =>
                string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var list = tokens.ProjectExpensiveJobs(projectName, entry.Path,
                limit ?? ProjectTokenJobFold.DefaultExpensiveLimit);
            return Results.Ok(new { project = projectName, jobs = list });
        });

        // Per-step-kind pipeline cost over time ("how it develops"): walks
        // the project's task folders, prices each pipeline-execution.json
        // through the single TokenPricing table, returns a per-day series
        // per step kind. Separate, cached path from the per-task Overview
        // poll (PipelineCostCalculator) so the poll never triggers a scan.
        app.MapGet("/api/projects/{projectName}/token-usage/pipeline-cost", (
            string projectName,
            int? days,
            TaskScannerService scanner,
            ProjectPipelineCostService pipelineCost) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e =>
                string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(pipelineCost.Build(projectName, entry.Path,
                days ?? ProjectPipelineCostService.DefaultDays));
        });

        app.MapGet("/api/projects/{projectName}/token-usage/job/{jobId}", (
            string projectName,
            string jobId,
            TaskScannerService scanner,
            ITokenAggregator tokens) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            if (string.IsNullOrWhiteSpace(jobId))
                return Results.BadRequest(new { error = "job id required" });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e =>
                string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var detail = tokens.ProjectJobDetail(projectName, entry.Path, jobId);
            if (detail is null)
                return Results.NotFound(new { error = $"No token activity recorded for job '{jobId}'." });
            return Results.Ok(detail);
        });
    }
}
