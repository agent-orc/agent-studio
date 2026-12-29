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
    {
        if (!OperatingSystem.IsLinux()) return null;
        relative ??= WorkerCgroup.ReadSelfCgroupRelativePath();
        if (string.IsNullOrEmpty(relative) || relative.Split('/').Contains("..")) return null;
        var path = Path.Combine(mount ?? WorkerCgroup.DefaultMountRoot, relative.TrimStart('/'));
        var limit = TestCommandEnvelope.MemoryLimitBytes(path);
        var hasProcessList = File.Exists(Path.Combine(path, "cgroup.procs"));
        return PostMergeSchedulingPolicy.ContainerEligible(delegated, dedicated, limit, hasProcessList)
            ? new(path) : null;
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

    /// <summary>Use the shared process list only for discovery. A pidfd and a
    /// command-local marker or the isolated session prove ownership before signalling.</summary>
    internal void Reap(Guid commandId, int session, Action<string> log)
    {
        var marker = TestEnvelope.CompilationId + "=" + commandId.ToString("N");
        bool Owned(string proc)
        {
            try
            {
                var stat = File.ReadAllText(Path.Combine(proc, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                if (fields[0] == "Z") return false;
                if (session > 1 && int.TryParse(fields[3], out var sid) && sid == session) return true;
                return File.ReadAllText(Path.Combine(proc, "environ")).Split('\0').Contains(marker);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        }

        var until = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var found = false;
            foreach (var line in File.ReadLines(Path.Combine(directory, "cgroup.procs")))
            {
                if (!int.TryParse(line, out var pid) || pid <= 1 || pid == Environment.ProcessId || !Owned($"/proc/{pid}"))
                    continue;
                found = true;
                ProcessSignalGuard.TryKillLinuxProcess(pid, Owned, "post-merge-container", log);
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
