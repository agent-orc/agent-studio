using AgentStudio.Host;

namespace AgentStudio.Operator;

/// <summary>
/// Stores the readings of every machine per day (AGT-5591). A machine that fails keeps its days and the
/// others go on. Days before the first pass stay empty.
/// </summary>
internal sealed class ServerHistoryCollector(ServersBriefReader reader, ServerBackupSource backups, ServerHistoryStore store,
    ILogger<ServerHistoryCollector> logger)
{
    internal async Task RefreshAsync(CancellationToken ct)
    {
        backups.Read(fresh: true);
        var (now, machines, _) = await reader.MachinesAsync(ct);
        foreach (var machine in machines)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                store.Save(machine.Id, ServersBriefRules.Add(store.Load(machine.Id), ServersBriefReader.Reading(machine, now),
                    ServerSources.HoldOf(machine, now) is { Since: null }, now));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "server-history failed server={Server}; the next pass repeats it", machine.Id);
            }
        }
    }
}

/// <summary>Repeats <see cref="ServerHistoryCollector.RefreshAsync"/> every five minutes.</summary>
internal sealed class ServerHistoryWorker(ServerHistoryCollector collector, IConfiguration configuration, TimeProvider clock,
    ILogger<ServerHistoryWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // With a separate Task Server this server does not serve the brief.
        if (TaskServerPlaneProxy.IsConfigured(configuration)) return;
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await collector.RefreshAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "server-history pass failed; the next pass repeats it");
            }
            // A cancelled wait ends the service, as the host expects.
            await Task.Delay(Interval, clock, stoppingToken);
        }
    }
}
