using System.Diagnostics;
using AgentStudio.CliHosting;
using CodingAgentRunner.Model;

namespace AgentRunner;

/// <summary>Owns the short-lived CLI launched inside the daemon for model acceptance.</summary>
internal sealed class ModelAcceptanceProbeProcess : IDisposable
{
    private const string DirectoryName = ".model-acceptance-probe";
    private const string ProcessMarker = "AGENT_RUNNER_MODEL_PROBE";
    private const string DeletedCwd = " (deleted)";

    private readonly string _marker;
    private readonly CancellationToken _stop;
    private readonly CancellationTokenRegistration _registration;
    private bool _started;

    private ModelAcceptanceProbeProcess(string roleRoot, CancellationToken stop)
    {
        _marker = Path.Combine(roleRoot, Guid.NewGuid().ToString("N"));
        _stop = stop;
        _registration = stop.Register(Stop);
    }

    internal static async Task<ProcessResult> RunAsync(
        RunnerOptions options, ProviderAuthProbeContexts contexts, string provider, string model, CancellationToken ct)
    {
        if (provider == CliSelection.GeminiCli)
            return await RunAgyAsync(options, model, ct);

        using var context = contexts.Acquire(provider);
        if (context is null) return new ProcessResult(1, "", "provider probe clean context or credential link unavailable");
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
                    var init = await ProcessRunner.InitializeGitRepositoryAsync(workspace, deadline);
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
                    stopLinuxProcess: process is null ? null : _ => process.Stop(),
                    borrowedCleanContext: context);
                deadline.ThrowIfCancellationRequested();
                if (run.TimedOut) throw new TimeoutException();
                return run;
            }, ct, awaitTeardown: true);
    }

    private static async Task<ProcessResult> RunAgyAsync(RunnerOptions options, string model, CancellationToken ct)
    {
        var selection = CliSelection.Resolve(options, new RunSpecDto(CliType: CliSelection.GeminiCli, Model: model));
        using var scratch = new TemporaryAgyProbeDirectory();
        var workspace = Directory.CreateDirectory(Path.Combine(scratch.Path, "workspace")).FullName;
        var worker = Directory.CreateDirectory(Path.Combine(scratch.Path, "worker")).FullName;
        var commit = await AgyReadOnlyCheckout.InitializeProbeAsync(workspace, ct);
        if (!commit.Success) return commit;

        using var process = OperatingSystem.IsLinux() ? new ModelAcceptanceProbeProcess(scratch.Path, ct) : null;
        var run = await CarWorkerExecution.RunAsync(
            new DetachedJobSpec(selection.FileName, [], workspace, "Reply OK.", worker,
                options.ModelAcceptanceProbeTimeoutSeconds, selection.CliType, model, selection.ThinkingLevel,
                CliPermissionModes.ReadOnly, CliContextModes.Shared),
            worker, (_, _) => { }, stopToken: ct,
            prepareLinuxProcess: process is null ? null : process.Prepare,
            onLinuxProcessStarted: process is null ? null : process.Started,
            stopLinuxProcess: process is null ? null : _ => process.Stop());
        ct.ThrowIfCancellationRequested();
        return run.Result;
    }

    private sealed class TemporaryAgyProbeDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("runner-model-acceptance-");
        public string Path => _root.FullName;
        public void Dispose() => _root.Delete(recursive: true);
    }

    private void Prepare(ProcessStartInfo start)
    {
        _stop.ThrowIfCancellationRequested();
        ProcessRunner.IsolateLinuxProcessGroup(start);
        start.Environment[ProcessMarker] = _marker;
    }

    private void Started()
    {
        Volatile.Write(ref _started, true);
        if (_stop.IsCancellationRequested) Stop();
    }

    private void Stop()
    {
        if (Volatile.Read(ref _started))
            Reap(null, [], null, marker => marker == _marker, null);
    }

    public void Dispose()
    {
        _registration.Dispose();
        Stop();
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
        var unit = ReadUnit("/proc/self");
        if (unit is null) return;
        var roleRoots = role is null ? roots : roots.Select(root => Path.Combine(root, role)).ToArray();
        Reap(unit, roleRoots,
            role is null ? null : roots.Select(root => Path.Combine(root, "workspace")).ToArray(),
            marker => roleRoots.Any(root => IsWithin(marker, root)), log);
    }

    private static void Reap(string? unit, string[] roots, string[]? legacyWorkspaces,
        Func<string, bool> matchesMarker, Action<string>? log)
    {
        bool OwnsProcess(string proc)
        {
            try
            {
                if (unit is not null && ReadUnit(proc) != unit) return false;
                var cwd = roots.Length > 0 ? new DirectoryInfo(Path.Combine(proc, "cwd")).LinkTarget : null;
                if (cwd?.EndsWith(DeletedCwd, StringComparison.Ordinal) == true)
                    cwd = cwd[..^DeletedCwd.Length];
                if (cwd is not null && (roots.Any(root => IsWithin(cwd, root))
                    || legacyWorkspaces?.Any(root => IsWithin(cwd, root)) == true)) return true;

                const string prefix = ProcessMarker + "=";
                var environment = File.ReadAllText(Path.Combine(proc, "environ"));
                return environment.Split('\0').Any(value =>
                    value.StartsWith(prefix, StringComparison.Ordinal) && matchesMarker(value[prefix.Length..]));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The process may have exited or belong to another user.
                return false;
            }
        }

        // Scan again after signalling parents in case a child forked during the first pass.
        for (var pass = 0; pass < 2; pass++)
        {
            var signalled = false;
            foreach (var proc in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(proc), out var pid) || pid <= 1 || pid == Environment.ProcessId)
                    continue;
                if (!ProcessSignalGuard.TryKillLinuxProcess(pid, OwnsProcess, "model-acceptance-probe-cleanup", log))
                    continue;
                signalled = true;
                log?.Invoke($"model acceptance probe cleanup signalled pid={pid}");
            }
            if (!signalled) break;
        }
    }

    private static bool IsWithin(string path, string root)
        => path == root || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string? ReadUnit(string proc)
    {
        var path = File.ReadLines(Path.Combine(proc, "cgroup"))
            .FirstOrDefault(line => line.StartsWith("0::", StringComparison.Ordinal))?[3..];
        if (path is null) return null;
        var segments = path.Split('/');
        var service = Array.FindLastIndex(segments, segment => segment.EndsWith(".service", StringComparison.Ordinal));
        return service < 0 ? path : string.Join('/', segments, 0, service + 1);
    }
}
