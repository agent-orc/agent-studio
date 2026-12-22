namespace AgentStudio.Cli;

/// <summary>
/// Opens the fit table proposals of the last finished month (AGT-5249). It checks every hour, so the
/// pass runs soon after a month ends and again after a restart; the decision sources keep it to one
/// record per rule, month and table revision.
/// </summary>
internal sealed class FitOutcomeHostedService(FitOutcomeService outcomes, TimeProvider clock,
    ILogger<FitOutcomeHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        do
        {
            try { outcomes.ProposeDue(); }
            catch (Exception ex) { logger.LogError(ex, "Fit outcome proposals failed"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
