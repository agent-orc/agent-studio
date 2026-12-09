using AgentStudio.Security;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Runs the one-time audit-log seed once the host serves, then flushes the
/// route counts every minute and once more on shutdown (AGT-4739). A failed
/// seed leaves no partial counts and runs again on the next start.
/// </summary>
public sealed class RouteUsageService(
    RouteUsageStore store,
    RouteTemplateResolver resolver,
    ControlPlaneAuditLog audit,
    IHostApplicationLifetime lifetime,
    TimeProvider clock,
    ILogger<RouteUsageService> logger) : BackgroundService
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await WaitForStartAsync(stoppingToken);
            Seed();
            using var timer = new PeriodicTimer(FlushInterval, clock);
            while (await timer.WaitForNextTickAsync(stoppingToken)) store.Flush();
        }
        catch (OperationCanceledException error) when (stoppingToken.IsCancellationRequested)
        {
            SilentCatch.Note(error, "RouteUsageService: stopped during shutdown");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        store.Flush();
    }

    /// <summary>Imports the audit log entries before the counter started, once per installation.</summary>
    public void Seed()
    {
        if (store.Seed is not null) return;
        try
        {
            var (info, calls) = RouteUsageAuditSeed.Read(audit.FilePath, resolver, store.CountingSince, clock.GetUtcNow().UtcDateTime);
            if (store.ApplySeed(info, calls))
                logger.LogInformation("route_usage_seeded entries={Entries} matched={Matched} unmatched={Unmatched} earliest={Earliest}",
                    info.Entries, info.Matched, info.Unmatched, info.EarliestAt);
            store.Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "route_usage_seed_failed path={Path}", audit.FilePath);
        }
    }

    private async Task WaitForStartAsync(CancellationToken stoppingToken)
    {
        if (lifetime.ApplicationStarted.IsCancellationRequested) return;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        using var onStopping = stoppingToken.Register(() => started.TrySetCanceled(stoppingToken));
        await started.Task;
    }
}
