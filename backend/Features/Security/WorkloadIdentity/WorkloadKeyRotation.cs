namespace AgentStudio.Security;

internal sealed class WorkloadKeyRotation(WorkloadIdentityOptions options, IWorkloadSigner signer, TimeProvider clock,
    ILogger<WorkloadKeyRotation> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Issuer is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        var unavailable = false;
        do
        {
            try
            {
                signer.GetPublicKeys();
                unavailable = false;
            }
            catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
            {
                if (!unavailable) logger.LogWarning("Workload identity signing keys are unavailable.");
                unavailable = true;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
