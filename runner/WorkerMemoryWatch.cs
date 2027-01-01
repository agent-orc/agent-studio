using System.Globalization;
using System.Text.Json;

namespace AgentRunner;

/// <summary>
/// What a worker saw of its own memory limit (AGT-4234): the enforced
/// <c>memory.max</c>, how many processes the kernel killed at it, and the
/// command line of the last one. Carried on <c>result.json</c> and in
/// <see cref="WorkerMemoryLimitNotice.FileName"/> so a daemon can name the
/// cause after the worker's cgroup is gone.
/// </summary>
internal sealed record WorkerMemoryLimitEvidence(long LimitBytes, long OomKills, string? Command)
{
    public string Sentence() => WorkerMemoryLimitNotice.Sentence(Command, LimitBytes);
}

/// <summary>The plain sentence the agent and the run log get when the memory limit stopped a command.</summary>
internal static class WorkerMemoryLimitNotice
{
    public const string FileName = "memory-limit.json";

    /// <summary>
    /// Keeps the whole sentence below the 300 characters the lost-worker
    /// continuation carries into the next round's prompt.
    /// </summary>
    public const int MaxCommandLength = 100;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Sentence(string? command, long limitBytes)
    {
        var subject = string.IsNullOrWhiteSpace(command) ? "a command" : $"'{Shorten(command)}'";
        return $"The worker memory limit of {WorkerResourceEnvelope.FormatBytes(limitBytes)} stopped {subject}: "
            + "the kernel killed it inside this worker. Run a narrower test selection, "
            + "for example one test class with a filter, instead of the whole suite.";
    }

    internal static string Shorten(string command)
    {
        var flat = command.Replace('\r', ' ').Replace('\n', ' ').Replace('\'', '"').Trim();
        return flat.Length <= MaxCommandLength ? flat : flat[..(MaxCommandLength - 3)] + "...";
    }

    public static WorkerMemoryLimitEvidence? Read(string workerDirectory)
    {
        try
        {
            var path = Path.Combine(workerDirectory, FileName);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<WorkerMemoryLimitEvidence>(File.ReadAllText(path), Json)
                : null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static void Write(string workerDirectory, WorkerMemoryLimitEvidence evidence)
    {
        var path = Path.Combine(workerDirectory, FileName);
        var temporary = path + $".{Environment.ProcessId}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(evidence, Json));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>
/// Runs inside a detached worker and watches the worker's own cgroup
/// (AGT-4234). <c>memory.max</c> makes the kernel kill one process inside the
/// worker, usually the largest test host, while the agent keeps running and
/// only sees a killed command. The kernel does not say which process it chose,
/// so the watch keeps the previous poll's process list of the cgroup and names
/// the largest process that vanished when <c>memory.events oom_kill</c> rose.
/// It writes the sentence into the run log and the notice file, and hands the
/// evidence to <c>result.json</c> when the worker ends.
/// </summary>
internal sealed class WorkerMemoryWatch : IAsyncDisposable
{
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);
    private const int MaxTrackedProcesses = 1024;

    private readonly string _cgroup;
    private readonly string _workerDirectory;
    private readonly Action<string, string> _append;
    private readonly long _baseline;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private Dictionary<int, (string Command, long RssBytes)> _processes = [];
    private long _seen;
    private string? _command;

    private WorkerMemoryWatch(string cgroup, long limitBytes, string workerDirectory, Action<string, string> append)
    {
        _cgroup = cgroup;
        LimitBytes = limitBytes;
        _workerDirectory = workerDirectory;
        _append = append;
        _baseline = ReadOomKills(cgroup) ?? 0;
        _seen = _baseline;
        _processes = SnapshotProcesses(cgroup);
    }

    /// <summary>The limit in force at the last kill; the daemon may raise it while the worker runs (AGT-5623).</summary>
    internal long LimitBytes { get; private set; }

    /// <summary>
    /// Starts watching the worker cgroup this process runs in, or returns null
    /// when it runs without an enforced memory limit (no envelope, or a host
    /// without memory control): there is nothing the kernel would kill at.
    /// </summary>
    public static WorkerMemoryWatch? Start(
        string workerDirectory,
        Action<string, string> append,
        string? cgroupDirectory = null,
        TimeSpan? interval = null)
    {
        var cgroup = cgroupDirectory ?? OwnWorkerCgroup();
        if (cgroup is null || ReadLong(Path.Combine(cgroup, "memory.max")) is not { } limit || limit <= 0) return null;
        var watch = new WorkerMemoryWatch(cgroup, limit, workerDirectory, append);
        if (interval != Timeout.InfiniteTimeSpan)
            watch._loop = watch.RunAsync(interval ?? DefaultInterval);
        return watch;
    }

    private async Task RunAsync(TimeSpan interval)
    {
        try
        {
            while (true)
            {
                await Task.Delay(interval, _stop.Token);
                Poll();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    /// <summary>One observation: record new kills, then remember the current process list.</summary>
    internal void Poll()
    {
        lock (_gate)
        {
            var kills = ReadOomKills(_cgroup);
            var current = SnapshotProcesses(_cgroup);
            if (kills is { } count && count > _seen)
            {
                var victim = _processes
                    .Where(entry => !current.ContainsKey(entry.Key))
                    .OrderByDescending(entry => entry.Value.RssBytes)
                    .Select(entry => (Pid: entry.Key, entry.Value.Command))
                    .FirstOrDefault();
                _command = victim.Command is { Length: > 0 } command ? command : _command;
                _seen = count;
                if (ReadLong(Path.Combine(_cgroup, "memory.max")) is { } limit and > 0) LimitBytes = limit;
                var evidence = Evidence()!;
                _append("system", string.Create(CultureInfo.InvariantCulture,
                    $"[runner] worker-memory-limit oomKills={evidence.OomKills} memoryMax={LimitBytes} " +
                    $"pid={(victim.Pid > 0 ? victim.Pid.ToString(CultureInfo.InvariantCulture) : "unknown")} " +
                    $"{evidence.Sentence()}"));
                try { WorkerMemoryLimitNotice.Write(_workerDirectory, evidence); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _append("system", $"[runner] worker memory limit notice not written: {exception.Message}");
                }
            }
            _processes = current;
        }
    }

    /// <summary>The kills observed since this watch started, or null when there were none.</summary>
    public WorkerMemoryLimitEvidence? Evidence()
    {
        lock (_gate)
            return _seen > _baseline ? new(LimitBytes, _seen - _baseline, _command) : null;
    }

    /// <summary>Stops the loop and takes one last observation, so a kill just before the end still counts.</summary>
    public async Task<WorkerMemoryLimitEvidence?> StopAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        Poll();
        return Evidence();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested) await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }

    /// <summary>The <c>worker-*</c> cgroup this process was attached to, or null outside one.</summary>
    private static string? OwnWorkerCgroup()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var relative = File.ReadLines("/proc/self/cgroup")
                .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal))?[3..].Trim();
            if (string.IsNullOrEmpty(relative)) return null;
            var directory = Path.GetFullPath(Path.Combine(WorkerCgroup.DefaultMountRoot, relative.TrimStart('/')));
            return Path.GetFileName(directory).StartsWith(WorkerCgroup.WorkerPrefix, StringComparison.Ordinal)
                ? directory : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    private static long? ReadOomKills(string cgroup)
    {
        try
        {
            var path = Path.Combine(cgroup, "memory.events");
            if (!File.Exists(path)) return null;
            foreach (var line in File.ReadLines(path))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0] == "oom_kill"
                    && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
                    return value;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static long? ReadLong(string path)
    {
        try
        {
            return File.Exists(path)
                && long.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Pid to command line and resident size of every process in the cgroup, from <c>/proc</c>.</summary>
    private static Dictionary<int, (string Command, long RssBytes)> SnapshotProcesses(string cgroup)
    {
        var processes = new Dictionary<int, (string, long)>();
        try
        {
            var procs = Path.Combine(cgroup, "cgroup.procs");
            if (!File.Exists(procs)) return processes;
            foreach (var line in File.ReadLines(procs).Take(MaxTrackedProcesses))
            {
                if (!int.TryParse(line.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
                    continue;
                processes[pid] = (ReadCommand(pid), ReadRss(pid));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return processes;
    }

    internal static string ReadCommand(int pid)
    {
        try
        {
            var raw = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/cmdline");
            return WorkerMemoryLimitNotice.Shorten(raw.Replace('\0', ' '));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    internal static long ReadRss(int pid)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/status"))
            {
                if (!line.StartsWith("VmRSS:", StringComparison.Ordinal)) continue;
                var value = line["VmRSS:".Length..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return value.Length > 0 && long.TryParse(value[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb)
                    ? kb * 1024 : 0;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return 0;
    }
}
