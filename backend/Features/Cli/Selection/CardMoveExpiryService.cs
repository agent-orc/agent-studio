namespace AgentStudio.Cli;

/// <summary>
/// Reconcile expired distribution moves and their receipts after reset or restart: card moves
/// (AGT-5243), review step moves and reset-tail allowances (AGT-5244). The first pass runs at start.
/// </summary>
internal sealed class CardMoveExpiryService(CardMoveService moves, StepMoveService steps,
    ResetTailAllowanceService allowances, TimeProvider clock, ILogger<CardMoveExpiryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try { moves.Active(); }
            catch (Exception ex) { logger.LogError(ex, "Card move reconciliation failed"); }
            try { steps.Reconcile(); }
            catch (Exception ex) { logger.LogError(ex, "Step move reconciliation failed"); }
            try { allowances.Reconcile(); }
            catch (Exception ex) { logger.LogError(ex, "Tail allowance reconciliation failed"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
