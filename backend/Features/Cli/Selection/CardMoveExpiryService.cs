namespace AgentStudio.Cli;

/// <summary>Reconcile expired moves and their timeline receipts after reset or restart.</summary>
internal sealed class CardMoveExpiryService(CardMoveService moves, TimeProvider clock,
    ILogger<CardMoveExpiryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try { moves.Active(); }
            catch (Exception ex) { logger.LogError(ex, "Card move reconciliation failed"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
