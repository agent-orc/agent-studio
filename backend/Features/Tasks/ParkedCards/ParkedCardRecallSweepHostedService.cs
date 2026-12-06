namespace AgentStudio.Tasks;

/// <summary>
/// Runs the parked-card recall and recovery sweep on the authority host.
/// </summary>
public sealed class ParkedCardRecallSweepHostedService : BackgroundService
{
    public const int DefaultIntervalMinutes = 30;

    private readonly ParkedCardRecallSweep _sweep;
    private readonly IConfiguration _config;
    private readonly ILogger<ParkedCardRecallSweepHostedService> _logger;

    public ParkedCardRecallSweepHostedService(
        ParkedCardRecallSweep sweep,
        IConfiguration config,
        ILogger<ParkedCardRecallSweepHostedService> logger)
    {
        _sweep = sweep;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(ResolveInterval());

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await _sweep.RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Parked-card recall sweep failed");
            }
        }
    }

    private TimeSpan ResolveInterval()
    {
        var minutes = _config.GetValue<int?>("Supervisor:ParkedCardRecallSweepIntervalMinutes")
            ?? DefaultIntervalMinutes;
        return TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 24 * 60));
    }
}
