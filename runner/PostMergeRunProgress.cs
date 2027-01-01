namespace AgentRunner;

/// <summary>One checkout owner's progress, shared with its read-only observer.</summary>
internal sealed class PostMergeRunProgress(string runId, TimeProvider clock, Action<string> log)
{
    private long _startedTicks = clock.GetUtcNow().UtcTicks;
    private long _stepTicks = clock.GetUtcNow().UtcTicks;
    private string _step = "checkout preparation";
    private string _runId = runId;
    private string? _interruptionReason;
    public string? InterruptionReason => Volatile.Read(ref _interruptionReason);
    public void Interrupt(string reason) => Volatile.Write(ref _interruptionReason, reason);

    public string RunId => Volatile.Read(ref _runId);

    public void SetRun(string id, DateTimeOffset? startedAt = null)
    {
        Volatile.Write(ref _runId, id);
        if (startedAt is { } at) Volatile.Write(ref _startedTicks, at.UtcTicks);
    }

    public void Step(string step)
    {
        Volatile.Write(ref _stepTicks, clock.GetUtcNow().UtcTicks);
        Volatile.Write(ref _step, step);
        log(Describe());
    }

    public string Describe()
    {
        var now = clock.GetUtcNow().UtcTicks;
        var age = TimeSpan.FromTicks(Math.Max(0, now - Volatile.Read(ref _startedTicks)));
        var stepAge = TimeSpan.FromTicks(Math.Max(0, now - Volatile.Read(ref _stepTicks)));
        return $"post-merge run {RunId}, step {Volatile.Read(ref _step)}, age {age:dd\\.hh\\:mm\\:ss}, step age {stepAge:dd\\.hh\\:mm\\:ss}";
    }
}

/// <summary>Bound waits at external boundaries, including transports that ignore cancellation.</summary>
internal static class PostMergeDeadline
{
    public static readonly TimeSpan RequestLimit = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan GitLimit = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan CommandLimit = TimeSpan.FromHours(2);
    public static readonly TimeSpan WindowRunLimit = TimeSpan.FromHours(3);
    public static readonly TimeSpan NightlyRunLimit = TimeSpan.FromHours(12);

    /// <summary>
    /// AGT-5237: how long a test command may keep collecting output after its main
    /// process exited. A descendant that inherited the redirected output (an orphaned
    /// test host or server) otherwise holds the step until <see cref="CommandLimit"/>.
    /// </summary>
    public static readonly TimeSpan OutputDrainAfterExit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// AGT-5237: how long past its run limit a run may take to stop cooperatively
    /// before the run ends without the step that ignores cancellation.
    /// </summary>
    public static readonly TimeSpan RunStopGrace = TimeSpan.FromMinutes(2);

    public static TimeSpan RunLimit(string mode) => mode == "nightly" ? NightlyRunLimit : WindowRunLimit;

    public static async Task<T> RequestAsync<T>(Func<CancellationToken, Task<T>> request,
        TimeProvider clock, CancellationToken ct, TimeSpan? limit = null)
    {
        using var timer = new CancellationTokenSource(limit ?? RequestLimit, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        var pending = request(stop.Token);
        try { return await pending.WaitAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // A late response cannot be applied by this owner. Dispose it and observe any fault.
            _ = pending.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully && completed.Result is IDisposable response) response.Dispose();
                else _ = completed.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (timer.IsCancellationRequested && !ct.IsCancellationRequested)
                throw new TimeoutException("Post-merge request exceeded its time limit.");
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Post-merge request was cancelled by the transport."); }
    }
}
