namespace AgentStudio.Projects;

/// <summary>
/// <c>GET /api/projects/{projectName}/cycle-time?window=1d|7d|30d|all[&amp;detail=transitions]</c>:
/// per-stage cycle-time aggregates (count, median, p90, max), the lane transition
/// summary (matrix, dwell, bounce causes, top loops), and the per-task rows
/// behind them; <c>detail=transitions</c> adds every task's transition list.
/// <c>GET /api/projects/{projectName}/cycle-time/tasks/{taskKey}</c>: one task
/// with its full transition list, independent of the window, and the division of its
/// time into building, review, waiting and waiting for a person. An open card answers
/// with <c>task: null</c> and its phases up to now. The project handle
/// accepts the watch-path name, the registry id (<c>PROJ-NNN</c>), or the short code.
/// <c>GET .../cycle-time/run-time?window=1d|7d|30d|all[&amp;until=ISO]</c>: where the
/// time inside coding runs, reviews and integration checks goes, aggregated from
/// stored breakdowns; <c>GET .../cycle-time/run-time/tasks/{taskKey}</c>: one card's
/// stored attempt breakdowns; <c>GET .../cycle-time/run-time/cards?window=..</c>: builds per
/// completed card by stage and each card's run time next to its cycle-time waits;
/// <c>GET .../cycle-time/run-time/docs-only?window=..&amp;limit=20[&amp;since=ISO][&amp;until=ISO]</c>:
/// the newest accepted documentation-only cards and where their time goes (AGT-4771);
/// <c>POST .../cycle-time/run-time/backfill?window=..&amp;recompute=true</c>:
/// computes the breakdowns missing for a window.
/// </summary>
public static class ProjectCycleTimeEndpoints
{
    public static void MapProjectCycleTimeEndpoints(this WebApplication app)
    {
        app.MapGet("/api/cycle-time/run-time/daily-use", (string? machine, string? kind, string? period,
            DailyUseStore daily, TimeProvider clock) =>
            DailyUseEndpoint.Read(daily, clock.GetUtcNow(), machine, kind, period));

        app.MapGet("/api/projects/{projectName}/cycle-time", (
            string projectName,
            string? window,
            string? detail,
            ProjectCycleTimeService cycleTime) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            if (!ProjectCycleTimeService.TryParseWindow(window, out _, out _))
                return Results.BadRequest(new { error = $"Invalid window '{window}'. Use 1d, 7d, 30d, or all." });
            if (!string.IsNullOrWhiteSpace(detail)
                && !string.Equals(detail.Trim(), ProjectCycleTimeService.TransitionsDetail, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"Invalid detail '{detail}'. Use transitions or omit." });

            var response = cycleTime.Build(projectName, window, detail: detail);
            return response is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(response);
        });

        app.MapGet("/api/projects/{projectName}/cycle-time/tasks/{taskKey}", (
            string projectName,
            string taskKey,
            ProjectCycleTimeService cycleTime) =>
        {
            if (string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(taskKey))
                return Results.BadRequest(new { error = "project and taskKey required" });

            var result = cycleTime.BuildTask(projectName, taskKey);
            if (result is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var (response, exclusion) = result.Value;
            return response is null
                ? Results.NotFound(new { error = $"Task '{taskKey}' has no cycle-time row", reason = exclusion })
                : Results.Ok(response);
        });

        app.MapGet("/api/projects/{projectName}/cycle-time/run-time", (
            string projectName,
            string? window,
            DateTime? until,
            ProjectRunTimeService runTime) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            if (!ProjectCycleTimeService.TryParseWindow(window, out _, out _))
                return Results.BadRequest(new { error = $"Invalid window '{window}'. Use 1d, 7d, 30d, or all." });
            var response = runTime.Build(projectName, window, until);
            return response is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(response);
        });

        app.MapGet("/api/projects/{projectName}/cycle-time/run-time/cards", (
            string projectName,
            string? window,
            DateTime? until,
            ProjectRunTimeService runTime) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            if (!ProjectCycleTimeService.TryParseWindow(window, out _, out _))
                return Results.BadRequest(new { error = $"Invalid window '{window}'. Use 1d, 7d, 30d, or all." });
            var response = runTime.BuildCards(projectName, window, until);
            return response is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(response);
        });

        app.MapGet("/api/projects/{projectName}/cycle-time/run-time/docs-only", (
            string projectName,
            string? window,
            DateTime? since,
            DateTime? until,
            int? limit,
            ProjectRunTimeService runTime) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            var effectiveWindow = string.IsNullOrWhiteSpace(window) ? "all" : window;
            if (!ProjectCycleTimeService.TryParseWindow(effectiveWindow, out _, out _))
                return Results.BadRequest(new { error = $"Invalid window '{window}'. Use 1d, 7d, 30d, or all." });
            if (limit is < 1 or > RunTimeDocsOnlyReport.MaxLimit)
                return Results.BadRequest(new { error = $"Invalid limit '{limit}'. Use 1 to {RunTimeDocsOnlyReport.MaxLimit}." });
            if (since is not null && until is not null && since.Value.ToUniversalTime() >= until.Value.ToUniversalTime())
                return Results.BadRequest(new { error = "since must be before until" });
            var response = runTime.BuildDocsOnly(projectName, effectiveWindow, until, since, limit);
            return response is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(response);
        });

        app.MapGet("/api/projects/{projectName}/cycle-time/run-time/tasks/{taskKey}", (
            string projectName,
            string taskKey,
            ProjectRunTimeService runTime) =>
        {
            if (string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(taskKey))
                return Results.BadRequest(new { error = "project and taskKey required" });
            var response = runTime.BuildTask(projectName, taskKey);
            return response is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(response);
        });

        app.MapPost("/api/projects/{projectName}/cycle-time/run-time/backfill", (
            string projectName,
            string? window,
            DateTime? until,
            bool? recompute,
            ProjectRunTimeService runTime) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            if (!ProjectCycleTimeService.TryParseWindow(window, out _, out _))
                return Results.BadRequest(new { error = $"Invalid window '{window}'. Use 1d, 7d, 30d, or all." });
            var result = runTime.Backfill(projectName, window, until, recompute ?? false);
            return result is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(result);
        });
    }
}
