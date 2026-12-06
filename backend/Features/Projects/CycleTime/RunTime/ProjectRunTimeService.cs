namespace AgentStudio.Projects;

/// <summary>
/// Read side of the run-time report. A request resolves the project, reads the
/// stored breakdowns of the window from <see cref="RunTimeStore"/> and
/// aggregates them; it never opens a task folder or a log file.
/// </summary>
public sealed class ProjectRunTimeService(
    RunTimeStore store,
    TaskScannerService scanner,
    RunTimeRecorder recorder,
    AgentStudio.Registry.ProjectRegistry? projects = null)
{
    public ProjectRunTimeResponse? Build(string projectHandle, string? window, DateTime? untilUtc = null, DateTime? nowUtc = null)
    {
        if (!ProjectCycleTimeService.TryParseWindow(window, out var normalized, out var span))
            throw new ArgumentException($"Invalid window '{window}'. Use 1d, 7d, 30d, or all.", nameof(window));
        var entry = Resolve(projectHandle);
        if (entry is null) return null;
        var now = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();
        var until = (untilUtc ?? now).ToUniversalTime();
        DateTime? since = span is null ? null : until - span.Value;
        var rows = store.Read(since, until)
            .Where(r => WatchPathComparison.PathsEqual(r.WatchPath, entry.Path))
            .ToList();
        return RunTimeReport.Build(entry.Name, normalized, now, since, until, rows);
    }

    /// <summary>Every stored attempt of one card, newest first; null when the project is unknown.</summary>
    public ProjectRunTimeTaskResponse? BuildTask(string projectHandle, string taskKey, DateTime? nowUtc = null)
    {
        var entry = Resolve(projectHandle);
        if (entry is null) return null;
        var key = (taskKey ?? string.Empty).Trim();
        // The card may be addressed by its key, task key or id; breakdowns carry the key.
        var task = scanner.ScanAllJobsWithArchive().FirstOrDefault(t =>
            WatchPathComparison.PathsEqual(t.WatchPath, entry.Path)
            && (string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.TaskKey, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Id, key, StringComparison.OrdinalIgnoreCase)));
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { key };
        if (task is not null)
        {
            if (!string.IsNullOrWhiteSpace(task.Key)) keys.Add(task.Key!);
            if (!string.IsNullOrWhiteSpace(task.TaskKey)) keys.Add(task.TaskKey);
        }
        var attempts = store.Read(null, DateTime.MaxValue.AddDays(-2))
            .Where(r => WatchPathComparison.PathsEqual(r.WatchPath, entry.Path) && keys.Contains(r.TaskKey))
            .OrderByDescending(r => r.StartedAt)
            .ToList();
        return new ProjectRunTimeTaskResponse(entry.Name, key, (nowUtc ?? DateTime.UtcNow).ToUniversalTime(), attempts);
    }

    /// <summary>Computes the missing breakdowns of the window; null when the project is unknown.</summary>
    public RunTimeBackfillResult? Backfill(string projectHandle, string? window, DateTime? untilUtc, bool recompute)
    {
        if (!ProjectCycleTimeService.TryParseWindow(window, out _, out var span))
            throw new ArgumentException($"Invalid window '{window}'. Use 1d, 7d, 30d, or all.", nameof(window));
        var entry = Resolve(projectHandle);
        if (entry is null) return null;
        var until = (untilUtc ?? DateTime.UtcNow).ToUniversalTime();
        var since = span is null ? DateTime.SpecifyKind(DateTime.MinValue.AddDays(2), DateTimeKind.Utc) : until - span.Value;
        return recorder.Backfill(entry, since, until, recompute);
    }

    private WatchPathEntry? Resolve(string handle) => ProjectCycleTimeService.ResolveWatchPath(scanner, projects, handle);
}
