namespace AgentStudio.Projects.CycleTime.RunTime;

/// <summary>
/// Read side of the run-time report. A request resolves the project, reads the
/// stored breakdowns of the window from <see cref="RunTimeStore"/> and
/// aggregates them; it never opens a task folder or a log file.
/// </summary>
public sealed class ProjectRunTimeService(
    RunTimeStore store,
    TaskScannerService scanner,
    RunTimeRecorder recorder,
    AgentStudio.Registry.ProjectRegistry? projects = null,
    ProjectCycleTimeService? cycleTime = null)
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

    /// <summary>
    /// Builds per card by stage and each completed card's run time next to its
    /// waits. The cards and their waits are the cycle-time report of the same
    /// window (its memoised read model); run time and builds come from the
    /// stored breakdowns. Null when the project is unknown.
    /// </summary>
    public ProjectRunTimeCardsResponse? BuildCards(string projectHandle, string? window, DateTime? untilUtc = null)
    {
        if (cycleTime is null) throw new InvalidOperationException("The cycle-time read model is not registered.");
        var until = (untilUtc ?? DateTime.UtcNow).ToUniversalTime();
        var cycle = cycleTime.Build(projectHandle, window, until, ProjectCycleTimeService.TransitionsDetail);
        var entry = cycle is null ? null : Resolve(projectHandle);
        if (cycle is null || entry is null) return null;
        var cards = cycle.Tasks.Where(t => t.Stages is not null).ToList();
        var earliest = cards.Count == 0 ? until : cards.Min(t => t.Flow?.Start ?? t.CreatedAt);
        var rows = store.Read(earliest, until.AddMinutes(5))
            .Where(r => WatchPathComparison.PathsEqual(r.WatchPath, entry.Path))
            .ToList();
        return RunTimeCardReport.Build(cycle, until, rows);
    }

    /// <summary>
    /// AGT-4771: the newest <paramref name="limit"/> accepted documentation-only
    /// cards of the window, optionally only those completed at or after
    /// <paramref name="completedSince"/>, with their waits and run time. Same
    /// memoised read model as <see cref="BuildCards"/>; reads no log and no Git.
    /// Null when the project is unknown.
    /// </summary>
    public ProjectRunTimeDocsOnlyResponse? BuildDocsOnly(string projectHandle, string? window, DateTime? untilUtc = null,
        DateTime? completedSince = null, int? limit = null)
    {
        if (cycleTime is null) throw new InvalidOperationException("The cycle-time read model is not registered.");
        var until = (untilUtc ?? DateTime.UtcNow).ToUniversalTime();
        var cycle = cycleTime.Build(projectHandle, window, until, ProjectCycleTimeService.TransitionsDetail);
        var entry = cycle is null ? null : Resolve(projectHandle);
        if (cycle is null || entry is null) return null;
        var since = completedSince?.ToUniversalTime();
        var cards = cycle.Tasks.Where(t => t.Stages is not null && (since is null || t.CompletedAt >= since.Value)).ToList();
        var earliest = cards.Count == 0 ? until : cards.Min(t => t.Flow?.Start ?? t.CreatedAt);
        var rows = store.Read(earliest, until.AddMinutes(5))
            .Where(r => WatchPathComparison.PathsEqual(r.WatchPath, entry.Path))
            .ToList();
        return RunTimeDocsOnlyReport.Build(cycle, until, rows, since,
            Math.Clamp(limit ?? RunTimeDocsOnlyReport.DefaultLimit, 1, RunTimeDocsOnlyReport.MaxLimit));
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
