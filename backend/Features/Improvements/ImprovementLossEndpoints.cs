namespace AgentStudio.Improvements;

/// <summary>
/// <c>GET /api/projects/{projectName}/improvements/losses[?day=YYYY-MM-DD]</c>:
/// the stored list "where the time goes" of a day, or the newest one. The
/// route reads only the stored file. <c>GET /api/projects/{projectName}/improvements</c>
/// lists the cards that name a loss (AGT-5422). <c>.../improvements/missed-faults</c>
/// counts why the tests of a causing card did not find a fault (AGT-5584). See <c>docs/operations/improvements.md</c>.
/// </summary>
public static class ImprovementLossEndpoints
{
    public static void MapImprovementLossEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/improvements/losses", (
            string projectName,
            string? day,
            ImprovementLossStore store,
            ProjectRegistry projects,
            TaskScannerService scanner) =>
        {
            DateOnly? selected = null;
            if (!string.IsNullOrWhiteSpace(day))
            {
                if (!ImprovementLossStore.TryParseDay(day, out var parsed))
                    return Results.BadRequest(new { error = $"Invalid day '{day}'. Use YYYY-MM-DD." });
                selected = parsed;
            }
            if (Resolve(projectName, projects, scanner) is not { } project)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var list = selected is { } value ? store.Read(project.Id, value) : store.ReadNewest(project.Id);
            return Results.Ok(list ?? ImprovementLossList.Empty);
        });

        app.MapGet("/api/projects/{projectName}/improvements/missed-faults", (
            string projectName,
            ImprovementMissedFaultService faults,
            ProjectRegistry projects,
            TaskScannerService scanner) => Resolve(projectName, projects, scanner) is { } project
                ? Results.Ok(faults.Read(project.Id))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));

        app.MapGet("/api/projects/{projectName}/improvements", (
            string projectName,
            ImprovementEffectService effects,
            ProjectRegistry projects,
            TaskScannerService scanner) => Resolve(projectName, projects, scanner) is { } project
                ? Results.Ok(effects.List(project))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));
    }

    /// <summary>The same handles as the cycle-time routes: registry id, name, short code or watch-path name.</summary>
    private static ProjectRecord? Resolve(string handle, ProjectRegistry projects, TaskScannerService scanner)
        => projects.FindByIdOrDisplayName(handle) ?? projects.FindByShortCode(handle)
            ?? projects.FindByStorageLocation(ProjectCycleTimeService.ResolveWatchPath(scanner, projects, handle)?.Path);
}
