using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>A coding daemon and its checks inherit the same read-only cgroup v2 boundary.</summary>
internal sealed class PostMergeContainer(string directory)
{
    internal string DirectoryPath => directory;
    private readonly object _gate = new();
    private int _claims;
    private bool _checking;

    internal static PostMergeContainer? Detect(bool delegated, bool dedicated, string? mount = null, string? relative = null)
        => Detect(delegated, dedicated, out _, mount, relative);

    internal static PostMergeContainer? Detect(bool delegated, bool dedicated, out string? refusal,
        string? mount = null, string? relative = null)
    {
        refusal = null;
        if (!OperatingSystem.IsLinux()) return null;
        relative ??= WorkerCgroup.ReadSelfCgroupRelativePath();
        if (string.IsNullOrEmpty(relative) || relative.Split('/').Contains("..")) return null;
        var path = Path.Combine(mount ?? WorkerCgroup.DefaultMountRoot, relative.TrimStart('/'));
        var limit = TestCommandEnvelope.MemoryLimitBytes(path);
        var processList = File.Exists(Path.Combine(path, "cgroup.procs"));
        if (!PostMergeSchedulingPolicy.ContainerEligible(delegated, dedicated, limit, processList))
        {
            if (!processList && dedicated && !delegated) refusal = "Container cleanup requires cgroup.procs.";
            return null;
        }
        var container = new PostMergeContainer(path);
        try
        {
            if (mount is null && !File.ReadLines("/proc/self/mountinfo").Any(line =>
                line.Contains(" /sys/fs/cgroup ro,", StringComparison.Ordinal)
                && line.Contains(" - cgroup2 ", StringComparison.Ordinal)))
                refusal = "Container cleanup requires a read-only cgroup v2 mount.";
            else
                container.Snapshot();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            refusal = $"Container cleanup requires a readable cgroup.procs and process identities: {error.Message}";
        }
        return refusal is null ? container : null;
    }

    private sealed record Refused(string Project, string Reason);
    private volatile Refused? _refusal;
    internal string? RefusedProject => _refusal?.Project;
    internal string? PlanRefusal => _refusal?.Reason;

    internal string? CheckPlan(string project, IReadOnlyList<ProjectExecutionStage> stages)
    {
        var limit = TestCommandEnvelope.MemoryLimitBytes(directory);
        var reason = PostMergeSchedulingPolicy.ContainerSizingRefusal(limit, stages, WorkerResourceEnvelope.FullSuiteFallbackBytes);
        if (reason is null)
        {
            if (RefusedProject == project) _refusal = null;
            return null;
        }
        _refusal = new(project, reason);
        return reason;
    }

    // Cover the claim RPC through publication of its occupied slot. A sample alone
    // misses a claim that is still in flight when the scheduler checks capacity.
    internal IDisposable? TryClaimCoding(Action? publishOccupancy = null)
    {
        lock (_gate)
        {
            if (_checking) return null;
            _claims++;
            return new Lease(() =>
            {
                try { publishOccupancy?.Invoke(); }
                finally { lock (_gate) _claims--; }
            });
        }
    }

    internal IDisposable? TryStartCheck(Func<int> codingSlots)
    {
        lock (_gate)
        {
            if (!PostMergeSchedulingPolicy.ContainerIdle(codingSlots(), _checking, _claims)) return null;
            _checking = true;
            return new Lease(() => { lock (_gate) _checking = false; });
        }
    }

    // A read-only process leaf fixes membership across fork, exec and setsid.
    // Preserve the daemon and the processes already present before command launch.
    internal Dictionary<int, long> Snapshot()
    {
        var before = new Dictionary<int, long>();
        foreach (var pid in Members())
            if (Identity($"/proc/{pid}") is { } process)
                before[pid] = process.Start;
        if (!before.ContainsKey(Environment.ProcessId))
            throw new IOException("The runner is missing from its container process list.");
        return before;
    }

    private IEnumerable<int> Members()
    {
        foreach (var line in File.ReadLines(Path.Combine(directory, "cgroup.procs")))
        {
            if (!int.TryParse(line, out var pid) || pid <= 0)
                throw new IOException("Container process IDs must be visible in the runner PID namespace.");
            yield return pid;
        }
    }

    internal readonly record struct ProcessIdentity(long Start, int Parent, int Session)
    {
        // Detached descendants are adopted by the container init or the runner.
        // Preserve pre-existing identities even if they now match the session.
        internal bool BelongsToCommand(long? previousStart, int runnerPid, int commandSession)
            => Start != previousStart && (Parent == 1 || Parent == runnerPid
                || commandSession > 1 && Session == commandSession);
    }

    private static ProcessIdentity? Identity(string proc)
    {
        try
        {
            var stat = File.ReadAllText(Path.Combine(proc, "stat"));
            // Fields 4, 6 and 22 follow the parenthesized name, which may contain spaces and ')'.
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            if (fields.Length < 20 || !long.TryParse(fields[19], out var start)
                || !int.TryParse(fields[1], out var parent) || !int.TryParse(fields[3], out var session))
                throw new IOException("Container process identity is incomplete.");
            return fields[0] is "Z" or "X" ? null : new ProcessIdentity(start, parent, session);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal void Reap(Guid commandId, int session, IReadOnlyDictionary<int, long>? before, Action<string> log)
    {
        var marker = TestEnvelope.CompilationId + "=" + commandId.ToString("N");
        bool Owned(string proc, int pid, ProcessIdentity process)
        {
            if (before is not null)
            {
                long? previous = before.TryGetValue(pid, out var start) ? start : null;
                return process.BelongsToCommand(previous, Environment.ProcessId, session);
            }
            // Journals from before process snapshots only carry the compilation ID.
            try { return File.ReadAllText(Path.Combine(proc, "environ")).Split('\0').Contains(marker); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }

        var until = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var found = false;
            foreach (var pid in Members())
            {
                if (pid <= 1 || pid == Environment.ProcessId) continue;
                var proc = $"/proc/{pid}";
                if (Identity(proc) is not { } process || !Owned(proc, pid, process)) continue;
                found = true;
                // The PID may have been reused between enumeration and opening the descriptor.
                ProcessSignalGuard.TryKillLinuxProcess(pid, handle => Identity(handle) is { } current
                    && current.Start == process.Start && Owned(handle, pid, current), "post-merge-container", log);
            }
            if (!found) return;
            if (until.Elapsed >= TimeSpan.FromSeconds(5))
                throw new IOException("Container test command still has live child processes.");
            Thread.Sleep(20);
        }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
