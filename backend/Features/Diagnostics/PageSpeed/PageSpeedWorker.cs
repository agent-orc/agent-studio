using AgentStudio.Management;

namespace AgentStudio.Diagnostics;

/// <summary>Looks once a minute for a deploy without a measurement. It never holds or changes a deploy.</summary>
internal sealed class PageSpeedWorker(PageSpeedService pages, BackupWritePause backupPause, TimeProvider time,
    ILogger<PageSpeedWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await pages.RunAsync(ct => backupPause.EnterAsync(TimeSpan.Zero, ct), stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "The page speed measurement could not finish; the next pass tries again.");
            }
        }
    }
}
