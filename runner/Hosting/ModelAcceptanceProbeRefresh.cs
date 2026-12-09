namespace AgentRunner;

/// <summary>Keeps the background refresh owned by the daemon until probe teardown finishes.</summary>
internal sealed class ModelAcceptanceProbeRefresh(
    Func<CancellationToken, Task> refresh, Action<string> log, CancellationToken shutdown) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
    private Task _running = Task.CompletedTask;

    internal ModelAcceptanceProbeRefresh(RunnerOptions options, Action<string> log, CancellationToken shutdown)
        : this(ct => RunnerModelAcceptanceProbe.Shared.RefreshAsync(RunnerCapabilityProbe.ModelCandidates(options), ct),
            log, shutdown)
    {
    }

    internal void Start()
    {
        if (!_running.IsCompleted || _stop.IsCancellationRequested) return;
        _running = Task.Run(async () =>
        {
            try { await refresh(_stop.Token); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception exception) { log($"model acceptance probe failed: {exception.Message}"); }
        });
    }

    public async ValueTask DisposeAsync()
    {
        using (_stop)
        {
            await _stop.CancelAsync();
            await _running;
        }
    }
}
