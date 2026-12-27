namespace AgentStudio.Improvements;

/// <summary>Reads the reports of the two weeks and hands them to <see cref="ImprovementLossBuilder"/>. Starts no session and changes no card.</summary>
public class ImprovementLossService(
    ProjectCycleTimeService cycleTime,
    ProjectRunTimeService runTime,
    RunTimeStore attempts,
    TaskScannerService scanner,
    TimelineLog timeline,
    ILogger<ImprovementLossService> logger)
{
    private const string Window = "7d";

    /// <summary>The list of the seven UTC days before <paramref name="day"/>; null when the project has no readable task storage.</summary>
    public virtual ImprovementLossList? Compute(ProjectRecord project, DateOnly day, DateTime computedAt)
    {
        var until = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var current = Read(project, until);
        return current is null ? null
            : ImprovementLossBuilder.Build(project.Id, project.DisplayName, day, computedAt, current, Read(project, until.AddDays(-7)));
    }

    private ImprovementLossInput? Read(ProjectRecord project, DateTime until)
    {
        var cycle = cycleTime.Build(project.Id, Window, detail: ProjectCycleTimeService.TransitionsDetail, untilUtc: until);
        var run = cycle is null ? null : runTime.Build(project.Id, Window, until);
        return cycle is null || run is null ? null
            : new ImprovementLossInput(cycle, run, ExtraRounds(project, until.AddDays(-7), until));
    }

    private IReadOnlyList<ImprovementExtraRound> ExtraRounds(ProjectRecord project, DateTime since, DateTime until)
    {
        var folders = scanner.ScanAllJobsWithArchive()
            .Where(t => WatchPathComparison.PathsEqual(t.WatchPath, project.StorageLocation) && !string.IsNullOrWhiteSpace(t.FolderPath))
            .GroupBy(t => string.IsNullOrWhiteSpace(t.Key) ? t.TaskKey : t.Key!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().FolderPath, StringComparer.OrdinalIgnoreCase);
        var ofProject = attempts.Read(null, until)
            .Where(a => WatchPathComparison.PathsEqual(a.WatchPath, project.StorageLocation));
        return ImprovementExtraRounds.Find(ofProject, since, until,
            card => folders.TryGetValue(card, out var folder) ? Events(card, folder) : []);
    }

    private IReadOnlyList<TimelineEvent> Events(string card, string folder)
    {
        try
        {
            return timeline.ReadHistory(folder, ImprovementExtraRounds.IsTrigger).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // As in the cycle-time report: one unreadable card must not cost the project its list.
            logger.LogWarning(ex, "improvement-losses-timeline-read-failed task={TaskKey}", card);
            return [];
        }
    }
}
