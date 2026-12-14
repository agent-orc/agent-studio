namespace AgentStudio.TeamMembers;

/// <summary>
/// Sweeps the Chronicler every five minutes (AGT-5025). A project without an active
/// Chronicler costs one activation read per sweep and no model call.
/// </summary>
internal sealed class ChroniclerWorker(Chronicler chronicler, TimeProvider clock, ILogger<ChroniclerWorker> logger)
    : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await chronicler.SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "chronicler-sweep-failed");
            }
        }
    }
}
