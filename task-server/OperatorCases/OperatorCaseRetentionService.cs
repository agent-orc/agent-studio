namespace AgentStudio.TaskServer;

/// <summary>Compacts expired case detail and repairs any pending journal projection.</summary>
public sealed class OperatorCaseRetentionService(Func<OperatorCaseStore?> authority, TimeProvider clock,
    ILogger<OperatorCaseRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        do
        {
            try
            {
                authority()?.Sweep(stoppingToken);
            }
            catch (AggregateException exception)
            {
                logger.LogWarning("Operator case retention or journal projection remains pending for {CaseCount} cases",
                    exception.InnerExceptions.Count);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                logger.LogWarning("Operator case retention or journal projection failed: {ErrorType}", exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
