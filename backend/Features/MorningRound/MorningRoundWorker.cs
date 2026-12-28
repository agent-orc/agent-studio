namespace AgentStudio.MorningRound;

/// <summary>Steps the morning rounds: at a fixed interval, and at once when a person starts one.</summary>
internal sealed class MorningRoundWorker(MorningRoundRuns runs, TimeProvider clock, ILogger<MorningRoundWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await runs.StepAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "morning-round-pass-failed; the next one repeats it");
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var timer = Task.Delay(Interval, clock, wait.Token);
            await Task.WhenAny(timer, runs.Started.WaitToReadAsync(wait.Token).AsTask());
            await wait.CancelAsync();
            while (runs.Started.TryRead(out _)) { }
        }
    }
}
