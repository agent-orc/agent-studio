using System.Threading.Channels;

namespace AgentStudio.MorningRound;

/// <summary>Wakes the preparation of sound. Waking never waits and never fails; several calls before a pass count as one.</summary>
internal sealed class RoundSpeechSignal
{
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    internal void Wake() => _wake.Writer.TryWrite(true);

    internal async Task WaitAsync(CancellationToken ct) => await _wake.Reader.ReadAsync(ct);
}

/// <summary>Runs a pass at start, after a stored text, and every ten minutes for a new key, limit or month.</summary>
internal sealed class RoundSpeechWorker(RoundSpeechService speech, RoundSpeechSignal signal, TaskScannerService scanner,
    TimeProvider clock, ILogger<RoundSpeechWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try
        {
            await scanner.WaitForFirstPublicationAsync(stoppingToken);
            var wake = signal.WaitAsync(stoppingToken);
            while (true)
            {
                try { await speech.PrepareAsync(stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "morning-round-speech-pass-failed");
                }
                await Task.WhenAny(wake, Task.Delay(Interval, clock, stoppingToken));
                stoppingToken.ThrowIfCancellationRequested();
                if (wake.IsCompleted) wake = signal.WaitAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException exception) when (stoppingToken.IsCancellationRequested)
        {
            SilentCatch.Note(exception, "RoundSpeechWorker: graceful shutdown");
        }
    }
}
