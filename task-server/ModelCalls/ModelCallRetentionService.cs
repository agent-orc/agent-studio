using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

internal sealed class ModelCallRetentionService(
    ModelCallStore ledger, TimeProvider clock, IOptions<TaskServerOptions> options,
    ILogger<ModelCallRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                for (var batch = 0; batch < 20 && await ledger.ExpireAsync(options.Value.ModelCallDetailRetentionDays, stoppingToken); batch++)
                    await Task.Yield();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Model call retention failed and will retry at the next interval.");
            }
        }
    }
}
