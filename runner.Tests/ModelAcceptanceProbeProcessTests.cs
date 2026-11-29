using System.Diagnostics;
using AgentStudio.CliHosting;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ModelAcceptanceProbeProcessTests
{
    private const string Model = "fixture-model";

    [SkippableFact]
    public async Task Deadline_ends_stopped_cli_and_detached_child_and_expires_the_verdict()
    {
        PlatformGate.LinuxOnly("the fixture uses Linux sessions and process states");
        using var fixture = new ProbeFixture();
        var now = DateTimeOffset.UnixEpoch.AddHours(1);
        var launches = 0;
        var probe = new RunnerModelAcceptanceProbe();
        probe.Configure((provider, model, stop) => ++launches == 1
                ? fixture.RunAsync(provider, model, stop)
                : Task.FromResult(new ProcessResult(0, "OK", "")),
            _ => "login", () => now, timeout: TimeSpan.FromSeconds(3));

        var refresh = probe.RefreshAsync([("codex", Model)], CancellationToken.None);
        var pids = await fixture.WaitForStoppedProcessesAsync();
        await refresh.WaitAsync(TimeSpan.FromSeconds(12));
        await AssertEndedAsync(pids);

        var verdict = Assert.Single(probe.Snapshot("codex", [Model]));
        Assert.Equal("unknown", verdict.Status);
        Assert.Contains("no answer in time", verdict.Detail);
        Assert.Equal(now.AddMinutes(10).UtcDateTime, verdict.ExpiresAt);
        now = now.AddMinutes(9);
        await probe.RefreshAsync([("codex", Model)], CancellationToken.None);
        Assert.Equal(1, launches);
        now = now.AddMinutes(1);
        Assert.Null(Assert.Single(probe.Snapshot("codex", [Model])).ExpiresAt);
        await probe.RefreshAsync([("codex", Model)], CancellationToken.None);
        Assert.Equal(2, launches);
        Assert.Equal("ready", Assert.Single(probe.Snapshot("codex", [Model])).Status);
    }

    [SkippableFact]
    public async Task Daemon_shutdown_waits_for_probe_teardown_and_emits_no_timeout()
    {
        PlatformGate.LinuxOnly("the fixture uses Linux sessions and process states");
        using var fixture = new ProbeFixture();
        using var shutdown = new CancellationTokenSource();
        var probe = new RunnerModelAcceptanceProbe();
        probe.Configure(fixture.RunAsync, _ => "login");
        var refresh = new ModelAcceptanceProbeRefresh(
            ct => probe.RefreshAsync([("codex", Model)], ct), _ => { }, shutdown.Token);
        int[] pids;
        await using (refresh)
        {
            refresh.Start();
            pids = await fixture.WaitForStoppedProcessesAsync();
            shutdown.Cancel();
        }

        await AssertEndedAsync(pids);
        var verdict = Assert.Single(probe.Snapshot("codex", [Model]));
        Assert.Null(verdict.CredentialObservedAt);
        Assert.Null(verdict.ExpiresAt);
    }

    [SkippableFact]
    public async Task Startup_reaps_stopped_legacy_workspace_process_and_preserves_other_role()
    {
        PlatformGate.LinuxOnly("the sweep reads Linux cgroup and cwd information");
        using var fixture = new ProbeFixture();
        using var legacy = StartStoppedProcess(Path.Combine(fixture.ProbeRoot, "workspace"));
        using var review = StartStoppedProcess(Path.Combine(fixture.ProbeRoot, "review", "workspace"));
        try
        {
            await WaitForAsync(() => IsStopped(legacy.Id) && IsStopped(review.Id));
            ModelAcceptanceProbeProcess.SweepAbandoned([fixture.ProbeRoot], "coding", _ => { });
            await legacy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(137, legacy.ExitCode);
            Assert.True(IsStopped(review.Id));

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var cleanup = await ProcessRunner.RunAsync("dotnet",
                [typeof(RunnerOptions).Assembly.Location, "model-probe-cleanup", "--help"],
                environment: new Dictionary<string, string?>
                {
                    [TaskCleanContextStore.RootOverrideEnvironmentVariable] = fixture.CleanRoot,
                },
                ct: deadline.Token);
            Assert.True(cleanup.Success, cleanup.StdErr);
            await review.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(137, review.ExitCode);
        }
        finally
        {
            foreach (var process in new[] { legacy, review })
                if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static Process StartStoppedProcess(string cwd)
    {
        Directory.CreateDirectory(cwd);
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = cwd, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("kill -STOP \"$$\"; exec sleep 300");
        return Process.Start(start)!;
    }

    private static Task AssertEndedAsync(int[] pids)
        => WaitForAsync(() => pids.All(pid => ReadState(pid) is null or 'Z' or 'X'));

    private static bool IsStopped(int pid) => ReadState(pid) == 'T';

    private static char? ReadState(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[stat.LastIndexOf(')') + 2];
        }
        catch (IOException) { return null; }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(20, deadline.Token);
    }

    private sealed class ProbeFixture : IDisposable
    {
        private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("model-acceptance-test-");
        private readonly RunnerOptions _options;
        private readonly ProviderAuthProbeContexts _contexts;
        private readonly List<int> _pids = [];

        internal ProbeFixture()
        {
            var home = Path.Combine(_temp.FullName, "home");
            CleanRoot = Path.Combine(_temp.FullName, "clean-context");
            Directory.CreateDirectory(home);
            ProbeRoot = Path.Combine(TaskCleanContextStore.ResolveTaskHome(
                CleanRoot, "codex", ProviderAuthProbe.CleanContextIdentity), ".model-acceptance-probe");
            _contexts = new ProviderAuthProbeContexts(provider => TaskCleanContextStore.Acquire(
                provider, ProviderAuthProbe.CleanContextIdentity, userHome: home, rootOverride: CleanRoot), _ => { });
            var codex = Path.Combine(_temp.FullName, "codex");
            File.WriteAllText(codex,
                """
                #!/bin/sh
                echo "$$" > cli.pid
                setsid /bin/sh -c 'echo "$$" > "$1"; cd /; kill -STOP "$$"; exec sleep 300' fixture "$PWD/child.pid" &
                kill -STOP "$$"
                wait
                """);
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(codex, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            _options = new RunnerOptions
            {
                ServerUrl = "http://127.0.0.1:5031", RunnerId = "runner-test",
                RunnerName = "runner-test", Hostname = "host-test", BackendName = "test",
                Role = "coding", WorkDir = _temp.FullName, BaseBranch = "main", CodexCliBin = codex,
            };
        }

        internal string ProbeRoot { get; }
        internal string CleanRoot { get; }

        internal Task<ProcessResult> RunAsync(string provider, string model, CancellationToken stop)
            => ModelAcceptanceProbeProcess.RunAsync(_options, _contexts, provider, model, stop);

        internal async Task<int[]> WaitForStoppedProcessesAsync()
        {
            foreach (var file in new[] { "cli.pid", "child.pid" })
            {
                var path = Path.Combine(ProbeRoot, "coding", "workspace", file);
                var pid = 0;
                await WaitForAsync(() => File.Exists(path) && int.TryParse(File.ReadAllText(path), out pid));
                _pids.Add(pid);
                await WaitForAsync(() => IsStopped(pid));
            }
            return _pids.ToArray();
        }

        public void Dispose()
        {
            foreach (var pid in _pids.Where(pid => ReadState(pid) is 'T'))
                ProcessSignalGuard.TryKillTree(pid, "model-acceptance-probe-test");
            _temp.Delete(recursive: true);
        }
    }
}
