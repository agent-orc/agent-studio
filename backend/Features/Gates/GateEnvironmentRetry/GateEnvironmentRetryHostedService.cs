namespace AgentStudio.Gates;

/// <summary>
/// Drives the bounded gate-environment ladder (AGT-2824) on a fixed cadence.
/// The cadence is deliberately shorter than the shortest rung: the rungs are
/// due instants derived from durable receipts, so a short sweep only decides
/// them punctually, it never shortens or multiplies them.
/// </summary>
public sealed class GateEnvironmentRetryHostedService : BackgroundService
{
    private readonly TaskScannerService _scanner;
    private readonly GateEnvironmentRetryService _retries;
    private readonly ILogger<GateEnvironmentRetryHostedService> _logger;
    private readonly GateHostOutageMonitor? _hostHealth;

    public GateEnvironmentRetryHostedService(
        TaskScannerService scanner,
        GateEnvironmentRetryService retries,
        ILogger<GateEnvironmentRetryHostedService> logger, GateHostOutageMonitor? hostHealth = null)
    {
        _scanner = scanner;
        _retries = retries;
        _logger = logger;
        _hostHealth = hostHealth;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Keep the first sweep off the host startup path; a replay spawns Git
        // and a build gate.
        await Task.Yield();
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        var options = _retries.Options;
        // Disabled retries keep the sweep: it ends the waits for the gate host
        // whose replay is now refused (AGT-5438) and replays nothing.
        if (!options.Enabled)
            _logger.LogInformation("gate-environment-retry is disabled by configuration; only gate host waits are settled");

        // An outage ending wakes the same serialized sweep immediately. The
        // periodic fallback also covers waits persisted during a restart.
        var wake = System.Threading.Channels.Channel.CreateBounded<bool>(1);
        void OnOutageEnded(GateHostOutageEnded _) => wake.Writer.TryWrite(true);
        if (_hostHealth is not null) _hostHealth.Ended += OnOutageEnded;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await _retries.RunOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "gate-environment-retry sweep failed");
                }

                using var delay = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                delay.CancelAfter(options.SweepInterval);
                try { await wake.Reader.ReadAsync(delay.Token); }
                catch (OperationCanceledException) when (delay.IsCancellationRequested) { continue; }
            }
        }
        finally
        {
            if (_hostHealth is not null) _hostHealth.Ended -= OnOutageEnded;
        }
    }
}
