namespace AgentRunner;

/// <summary>
/// Memory pressure of one worker cgroup of this host. <paramref name="Worker"/>
/// is <c>&lt;unit&gt;/&lt;cgroup&gt;</c>.
/// </summary>
public sealed record WorkerMemoryPressure(string Worker, double SomeAvg10, bool Throttled);

/// <summary>
/// Samples the memory pressure of every worker cgroup on the host for the claim
/// gate (AGT-5623). Host pressure does not name its cause, and the throttled
/// worker can belong to the other role, so the units beside this one are read
/// too. Read only: each daemon changes limits of its own workers alone.
/// </summary>
internal sealed class WorkerPressureObserver : IAsyncDisposable
{
    private readonly Func<string?> _unitCgroup;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, (WorkerThrottleWindow Window, bool Throttled)> _workers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private DateTime _sampledAt;
    private Task _loop = Task.CompletedTask;

    internal WorkerPressureObserver(Func<string?> unitCgroup, TimeProvider? clock = null)
    {
        _unitCgroup = unitCgroup;
        _clock = clock ?? TimeProvider.System;
    }

    public static WorkerPressureObserver Start()
    {
        var observer = new WorkerPressureObserver(() => WorkerCgroup.DelegationRoot);
        if (WorkerCgroup.IsSupported) observer._loop = observer.RunAsync();
        return observer;
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                Sample();
                await Task.Delay(WorkerThrottleWindow.SampleInterval, _clock, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    internal void Sample()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            var found = WorkerDirectories();
            foreach (var gone in _workers.Keys.Except(found).ToArray()) _workers.Remove(gone);
            foreach (var directory in found)
            {
                if (WorkerCgroup.ReadMemory(directory) is not { } reading)
                {
                    _workers.Remove(directory);
                    continue;
                }
                var window = _workers.TryGetValue(directory, out var known) ? known.Window : new WorkerThrottleWindow();
                _workers[directory] = (window, window.Observe(now, reading));
            }
            _sampledAt = now;
        }
    }

    /// <summary>
    /// The pressure right now, with the throttling verdict of the last sample.
    /// A worker that ended since then is left out, and an old verdict is no verdict.
    /// </summary>
    public IReadOnlyList<WorkerMemoryPressure> Current()
    {
        lock (_gate)
        {
            var fresh = _clock.GetUtcNow().UtcDateTime - _sampledAt <= WorkerThrottleWindow.MaximumGap;
            return _workers
                .Select(worker => (worker.Key, worker.Value.Throttled, Reading: WorkerCgroup.ReadMemory(worker.Key)))
                .Where(worker => worker.Reading is not null)
                .Select(worker => new WorkerMemoryPressure(
                    $"{Path.GetFileName(Path.GetDirectoryName(worker.Key))}/{Path.GetFileName(worker.Key)}",
                    worker.Reading!.SomeAvg10, fresh && worker.Throttled))
                .ToArray();
        }
    }

    private IReadOnlyList<string> WorkerDirectories()
    {
        if (_unitCgroup() is not { } unit || Path.GetDirectoryName(unit) is not { } slice) return [];
        try
        {
            return Directory.EnumerateDirectories(slice, "*.service")
                .SelectMany(service => Workers(service)).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return Workers(unit); }

        // A unit that stops while it is listed has no workers left to report.
        static string[] Workers(string service)
        {
            try { return Directory.GetDirectories(service, WorkerCgroup.WorkerPrefix + "*"); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return []; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }
}
