namespace AgentRunner;

/// <summary>Gives in-flight claims time to return authority after admission has closed.</summary>
internal sealed class DaemonClaimAcknowledgement : IDisposable
{
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(3);
    private readonly CancellationTokenSource _deadline = new();
    private readonly CancellationTokenRegistration _registration;
    private readonly Action<string> _log;

    public DaemonClaimAcknowledgement(CancellationToken shutdown, Action<string> log)
    {
        _log = log;
        _registration = shutdown.Register(() => _deadline.CancelAfter(ShutdownGrace));
    }

    public CancellationToken Token => _deadline.Token;

    public async Task<T> WaitAsync<T>(string operation, Func<CancellationToken, Task<T>> request)
    {
        try { return await request(Token); }
        catch (OperationCanceledException) when (_deadline.IsCancellationRequested)
        {
            _log($"shutdown skipped waiting for {operation} acknowledgement; Task Server retains lease authority");
            throw;
        }
    }

    public void Dispose()
    {
        _registration.Dispose();
        _deadline.Dispose();
    }
}
