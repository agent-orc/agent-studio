namespace AgentStudio.DailyUpdate;

/// <summary>Looks every minute whether the update of today is due, and speaks what has no sound yet.</summary>
internal sealed class DailyUpdateWorker(DailyUpdateService updates, TaskScannerService scanner, TimeProvider clock,
    ILogger<DailyUpdateWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            await scanner.WaitForFirstPublicationAsync(stoppingToken);
            while (true)
            {
                try { await updates.PrepareAsync(stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "daily-update-pass-failed");
                }
                await Task.Delay(Interval, clock, stoppingToken);
            }
        }
        catch (OperationCanceledException exception) when (stoppingToken.IsCancellationRequested)
        {
            SilentCatch.Note(exception, "DailyUpdateWorker: graceful shutdown");
        }
    }
}
