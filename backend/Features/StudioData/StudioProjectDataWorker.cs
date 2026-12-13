using AgentStudio.Management;
using AgentStudio.Registry;

namespace AgentStudio.StudioData;

/// <summary>Migrates project goals and rules into the data repository and removes the copied legacy files.</summary>
internal sealed class StudioProjectDataWorker(ProjectRegistry projects, StudioProjectData data,
    BackupWritePause backupPause, TimeProvider time, ILogger<StudioProjectDataWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        do
        {
            using var admission = await backupPause.EnterAsync(TimeSpan.Zero, stoppingToken);
            if (admission is null) continue;
            try { data.Maintain(projects.List().Where(project => !project.Archived).ToArray()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Could not migrate project goals and rules into the Studio data repository.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
