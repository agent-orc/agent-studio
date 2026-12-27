using AgentStudio.TeamMembers;

namespace AgentStudio.Improvements;

/// <summary>
/// Stores the list of each project once per day, one project after the other,
/// from 04:00 in the time zone of the project's workspace. Every sweep asks the
/// store what is missing, so a restart or a failed project is caught up and a
/// stored day is never computed again. A file that cannot be opened is left
/// alone; the store logs it and the next sweep looks again. Once the list of the
/// day is stored it closes the improvement checks of the project (AGT-5422).
/// </summary>
public sealed class ImprovementLossRecorder(
    ImprovementLossService losses,
    ImprovementLossStore store,
    ImprovementEffectService effects,
    ProjectRegistry projects,
    WorkspaceSettingsService settings,
    TimeProvider clock,
    ILogger<ImprovementLossRecorder> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartsAt = TimeSpan.FromHours(4);
    // In memory only: a run closes nothing twice, so one more run after a restart is harmless.
    private readonly Dictionary<string, DateOnly> _effectsRun = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                // The reports are synchronous and can take seconds; keep them off the startup path.
                await Task.Run(() => Sweep(stoppingToken), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "improvement-losses-sweep-failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Stores every list that is due and missing; returns how many it stored.</summary>
    internal int Sweep(CancellationToken ct)
    {
        var stored = 0;
        foreach (var project in projects.List().Where(p => !p.Archived).OrderBy(p => p.Id, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var now = clock.GetUtcNow();
                if (DueDay(now, TeamMemberSchedulingService.WorkspaceZone(settings, project.WorkspaceId)) is not { } day)
                    continue;
                var existing = store.Read(project.Id, day, out var inaccessible);
                if (inaccessible) continue;
                if (existing is null)
                {
                    if (losses.Compute(project, day) is not { } list) continue;
                    store.Write(project.Id, list);
                    stored++;
                    logger.LogInformation("improvement-losses-stored project={ProjectId} day={Day:yyyy-MM-dd} losses={Losses}",
                        project.Id, day, list.Losses.Count);
                }
                if ((!_effectsRun.TryGetValue(project.Id, out var last) || last != day) && effects.Run(project))
                    _effectsRun[project.Id] = day;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "improvement-losses-failed project={ProjectId}; the next sweep tries again", project.Id);
            }
        }
        return stored;
    }

    /// <summary>
    /// The day whose list is due, or null before 04:00 local time. It is the UTC
    /// day at 04:00 local time: east of UTC+4 the local date starts before its
    /// UTC day does, and its window would still be open.
    /// </summary>
    internal static DateOnly? DueDay(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        if (local.TimeOfDay < StartsAt) return null;
        var start = local.Date + StartsAt;
        return DateOnly.FromDateTime(new DateTimeOffset(start, zone.GetUtcOffset(start)).UtcDateTime);
    }
}
