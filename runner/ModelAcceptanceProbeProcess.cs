using System.Diagnostics;
using AgentStudio.CliHosting;
using CodingAgentRunner.Model;

namespace AgentRunner;

/// <summary>Owns the short-lived CLI launched inside the daemon for model acceptance.</summary>
internal sealed class ModelAcceptanceProbeProcess : IDisposable
{
    private const string DirectoryName = ".model-acceptance-probe";
    private const string ProcessMarker = "AGENT_RUNNER_MODEL_PROBE";
    private const int SigKill = 9;
    private const string DeletedCwd = " (deleted)";

    private readonly string _marker;
    private readonly CancellationToken _stop;
    private readonly CancellationTokenRegistration _registration;
    private int _pid;

    private ModelAcceptanceProbeProcess(string roleRoot, CancellationToken stop)
    {
        _marker = Path.Combine(roleRoot, Guid.NewGuid().ToString("N"));
        _stop = stop;
        _registration = stop.Register(Stop);
    }

    internal static async Task<ProcessResult> RunAsync(
        RunnerOptions options, ProviderAuthProbeContexts contexts, string provider, string model, CancellationToken ct)
    {
        using var context = contexts.Acquire(provider);
        if (context is null) return new ProcessResult(1, "", "probe isolation unavailable");
        var selection = CliSelection.Resolve(options, new RunSpecDto(CliType: provider, Model: model));
        var root = Path.Combine(context.HomePath, DirectoryName, options.Role);
        return await ProviderRealRequestHostFlight.RunAsync(
            Path.Combine(context.HomePath, ".provider-real-probe.lock"),
            async deadline =>
            {
                var workspace = Path.Combine(root, "workspace");
                var worker = Path.Combine(root, model, "worker");
                Directory.CreateDirectory(workspace);
                Directory.CreateDirectory(worker);
                if (!Directory.Exists(Path.Combine(workspace, ".git")))
                {
                    var init = await ProcessRunner.RunAsync("git", ["init", "-q"],
                        workingDirectory: workspace, ct: deadline);
                    if (!init.Success)
                        return (new ProcessResult(1, "", "probe workspace unavailable"), false, false);
                }

                using var process = OperatingSystem.IsLinux() ? new ModelAcceptanceProbeProcess(root, deadline) : null;
                deadline.ThrowIfCancellationRequested();
                var run = await CarWorkerExecution.RunAsync(
                    new DetachedJobSpec(
                        selection.FileName, [], workspace, "Reply OK.", worker, options.ModelAcceptanceProbeTimeoutSeconds,
                        selection.CliType, model, selection.ThinkingLevel,
                        CliPermissionModes.ReadOnly, CliContextModes.Clean,
                        RunId: ProviderAuthProbe.CleanContextIdentity,
                        CleanContextKey: ProviderAuthProbe.CleanContextIdentity),
                    worker, (_, _) => { }, stopToken: deadline,
                    prepareLinuxProcess: process is null ? null : process.Prepare,
                    onLinuxProcessStarted: process is null ? null : process.Started,
                    borrowedCleanContext: context);
                deadline.ThrowIfCancellationRequested();
                if (run.TimedOut) throw new TimeoutException();
                return run;
            }, ct, awaitTeardown: true);
    }

    private void Prepare(ProcessStartInfo start)
    {
        _stop.ThrowIfCancellationRequested();
        ProcessRunner.IsolateLinuxProcessGroup(start);
        start.Environment[ProcessMarker] = _marker;
    }

    private void Started(int pid)
    {
        Volatile.Write(ref _pid, pid);
        if (_stop.IsCancellationRequested) Stop();
    }

    private void Stop()
    {
        var pid = Volatile.Read(ref _pid);
        if (pid == 0) return;
        // setsid may not have run yet when cancellation arrives during spawn.
        if (!ProcessSignalGuard.TrySignalProcessGroup(pid, SigKill, "model-acceptance-probe"))
            ProcessSignalGuard.TryKillTree(pid, "model-acceptance-probe");
        ReapMarkedChildren();
    }

    public void Dispose()
    {
        _registration.Dispose();
        if (Volatile.Read(ref _pid) != 0) ReapMarkedChildren();
    }

    private void ReapMarkedChildren()
    {
        // Also reach helpers which created their own session or changed cwd.
        // Only the children of this invocation inherit this exact marker.
        Reap(null, [], null, marker => marker == _marker, _ => { });
    }

    internal static void SweepAbandoned(string? role, Action<string> log)
    {
        if (!OperatingSystem.IsLinux()) return;
        var cleanRoot = TaskCleanContextStore.ResolveRoot();
        var roots = new[] { CliSelection.CodexCli, CliSelection.ClaudeCli }.Select(provider =>
            Path.Combine(TaskCleanContextStore.ResolveTaskHome(
                cleanRoot, provider, ProviderAuthProbe.CleanContextIdentity), DirectoryName)).ToArray();
        SweepAbandoned(roots, role, log);
    }

    internal static void SweepAbandoned(string[] roots, string? role, Action<string> log)
    {
        if (!OperatingSystem.IsLinux()) return;
        var unit = ReadUnit(Environment.ProcessId);
        if (unit is null) return;
        var roleRoots = role is null ? roots : roots.Select(root => Path.Combine(root, role)).ToArray();
        Reap(unit, roleRoots,
            role is null ? null : roots.Select(root => Path.Combine(root, "workspace")).ToArray(),
            marker => roleRoots.Any(root => IsWithin(marker, root)), log);
    }

    private static void Reap(string? unit, string[] roots, string[]? legacyWorkspaces,
        Func<string, bool> matchesMarker, Action<string> log)
    {
        foreach (var proc in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(proc), out var pid) || pid <= 1 || pid == Environment.ProcessId)
                continue;
            try
            {
                if (unit is not null && ReadUnit(pid) != unit) continue;
                using var process = Process.GetProcessById(pid);
                var started = process.StartTime.ToUniversalTime();
                var cwd = roots.Length > 0 ? new DirectoryInfo(Path.Combine(proc, "cwd")).LinkTarget : null;
                if (cwd?.EndsWith(DeletedCwd, StringComparison.Ordinal) == true)
                    cwd = cwd[..^DeletedCwd.Length];
                var inProbeFolder = cwd is not null && (roots.Any(root => IsWithin(cwd, root))
                    || legacyWorkspaces?.Any(root => IsWithin(cwd, root)) == true);
                if (!inProbeFolder)
                {
                    var prefix = ProcessMarker + "=";
                    var environment = File.ReadAllText(Path.Combine(proc, "environ"));
                    if (!environment.Split('\0').Any(value =>
                            value.StartsWith(prefix, StringComparison.Ordinal) && matchesMarker(value[prefix.Length..])))
                        continue;
                }
                if (ProcessSignalGuard.TryKillTree(pid, "model-acceptance-probe-cleanup", started, log))
                    log($"model acceptance probe cleanup signalled pid={pid}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process may have exited or belong to another user.
            }
        }
    }

    private static bool IsWithin(string path, string root)
        => path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string? ReadUnit(int pid)
    {
        var path = File.ReadLines($"/proc/{pid}/cgroup")
            .FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal))?[3..];
        if (path is null) return null;
        var segments = path.Split('/');
        var service = Array.FindLastIndex(segments, segment => segment.EndsWith(".service", StringComparison.Ordinal));
        return service < 0 ? path : string.Join('/', segments, 0, service + 1);
    }
}
