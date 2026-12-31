using System.Text.Json;

namespace AgentRunner;

/// <summary>
/// The detached worker owns the clock, so a daemon outage does not create a sampling gap.
/// Publish before the result, including for jobs shorter than one interval.
/// </summary>
internal sealed class WorkerProcessAccounting : IAsyncDisposable
{
    private readonly string _directory;
    private readonly WorkerAttachment _attachment;
    private readonly ProcessTreeUsage _tree = new(Environment.ProcessId);
    private readonly PeriodicTimer _timer = new(TimeSpan.FromSeconds(5));
    private readonly Task _loop;
    private bool _completed;

    private WorkerProcessAccounting(string directory, WorkerAttachment attachment)
    {
        _attachment = attachment;
        _directory = directory;
        _loop = RunAsync();
    }

    internal static WorkerProcessAccounting? Start(string directory)
    {
        if (!OperatingSystem.IsLinux()) return null;
        var attachment = WorkerCgroup.ReadWorkerAttachment(directory, Environment.ProcessId);
        return attachment == WorkerAttachment.Verified ? null : new(directory, attachment);
    }

    private async Task RunAsync()
    {
        do
        {
            Sample();
        } while (await _timer.WaitForNextTickAsync());
    }

    private void Sample()
    {
        if (_tree.Sample() is { } usage)
            Save(_directory, Environment.ProcessId, new(_attachment, usage));
    }

    public async ValueTask DisposeAsync()
    {
        if (_completed) return;
        _timer.Dispose();
        await _loop;
        Sample();
        _completed = true;
    }

    private static string PathFor(string directory, int pid) => Path.Combine(directory, $"worker-usage-{pid}.json");

    internal static void Save(string directory, int pid, WorkerEnvelopeObservation observation)
    {
        if (pid <= 0) return;
        try
        {
            DurableRunOutbox.WriteAtomic(PathFor(directory, pid), JsonSerializer.Serialize(observation));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Worker accounting checkpoint unavailable: {ex.Message}");
        }
    }

    internal static WorkerEnvelopeObservation? Read(string directory, int? pid)
    {
        if (pid is not > 0) return null;
        try
        {
            var path = PathFor(directory, pid.Value);
            if (!File.Exists(path)) return null;
            var checkpoint = JsonSerializer.Deserialize<WorkerEnvelopeObservation>(File.ReadAllText(path));
            return checkpoint?.Usage is { Method: "process-tree" or "cgroup" } ? checkpoint : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>One worker lifetime. A snapshot is cumulative, so only the
/// peak across observations survives forks, waits and process exits.</summary>
internal sealed class ProcessTreeUsage(int rootPid)
{
    private readonly Dictionary<int, long> _seen = [];
    private Dictionary<(int Pid, long Start), long> _orphans = [];
    private long _retiredTicks;
    private long _peakBytes;
    private long _cpuTicks;

    internal WorkerResourceUsage? Sample()
    {
        try
        {
            return Sample(ProcessTreeCpu.Snapshot(), ReadPss);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal WorkerResourceUsage? Sample(IReadOnlyDictionary<int, ProcessTreeCpu.Stat> processes, Func<int, long?> readPss)
    {
        if (!processes.ContainsKey(rootPid)) return null;
        var children = processes.ToLookup(pair => pair.Value.Parent, pair => pair.Key);
        var members = new HashSet<int>();
        var pending = new Queue<int>();
        pending.Enqueue(rootPid);
        // Keep a previously seen process after reparenting, but never follow a reused PID.
        var detached = new Dictionary<(int Pid, long Start), long>();
        foreach (var (pid, start) in _seen)
        {
            if (pid == rootPid || !processes.TryGetValue(pid, out var stat) || stat.StartTicks != start)
                continue;
            if (processes.TryGetValue(stat.Parent, out var parent)
                && _seen.TryGetValue(stat.Parent, out var parentStart) && parentStart == parent.StartTicks)
                continue;
            detached[(pid, start)] = stat.CpuTicks;
            pending.Enqueue(pid);
        }

        var bytes = 0L;
        var ticks = 0L;
        _seen.Clear();
        while (pending.TryDequeue(out var pid))
        {
            if (!members.Add(pid)) continue;
            var stat = processes[pid];
            _seen[pid] = stat.StartTicks;
            ticks += stat.CpuTicks;
            bytes += readPss(pid) ?? stat.ResidentPages * Environment.SystemPageSize;
            foreach (var child in children[pid]) pending.Enqueue(child);
        }

        // Reaped descendants move into their parent's counters. Init's children
        // never move into the worker, so retain their last sampled CPU on exit.
        foreach (var (identity, previous) in _orphans)
            if (!detached.ContainsKey(identity)) _retiredTicks += previous;
        _orphans = detached;
        _cpuTicks = Math.Max(_cpuTicks, _retiredTicks + ticks);
        _peakBytes = Math.Max(_peakBytes, bytes);
        return new((double)_cpuTicks / ProcessTreeCpu.TicksPerSecond, WorkerResourceUsage.UnknownTasks,
            MemoryPeakBytes: _peakBytes, Method: "process-tree");
    }

    private static long? ReadPss(int pid)
    {
        try
        {
            return AgentStudio.Pipeline.LinuxProcessMemory.ReadPssBytes("/proc", pid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
