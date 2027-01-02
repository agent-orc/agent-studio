using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Gates;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5573: the real gate worker and the real keeper with a stand-in for
/// <c>scripts/quick-warm.sh</c>, whose running build is a sleeping process. The
/// script itself is tested in <c>scripts/quick-warm.test.py</c>.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class QuickWarmCopyTests : IDisposable
{
    private const string WarmScript = """
        set -e
        repo=$PWD
        cd "$QUICK_WARM_DIR" 2>/dev/null || { [ "$1" = start ] || exit 0; }
        case $1 in
          start)
            here=$(cd "$(dirname "$0")" && pwd)
            mkdir -p "$QUICK_WARM_DIR/bin"; cd "$QUICK_WARM_DIR"
            cp "$here"/* bin/
            git -C "$repo" show "$2:frontend/package-lock.json" > lock
            setsid sleep 600 >/dev/null 2>&1 & echo $! > pid
            echo "$2" > ready ;;
          build)
            git -C "$repo" show "$2:frontend/package-lock.json" | cmp -s - lock || exit 4
            echo "$2" > ready ;;
          status) if [ -e pid ] && kill -0 "$(cat pid)"; then echo ready; else echo stopped; fi ;;
          stop) if [ -e pid ]; then kill -9 "$(cat pid)" || true; fi; rm -f ready pid ;;
        esac
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("quick-warm-").FullName;
    private readonly CancellationTokenSource _end = new();
    private readonly List<Task> _keepers = [];
    private readonly List<string> _log = [];
    private long _usedBytes;

    private string Repository => Path.Combine(_root, "repo");
    private string WarmRoot => Path.Combine(_root, "warm");
    private string Ready => Path.Combine(QuickWarmCopy.DirectoryOf(WarmRoot), "ready");

    public QuickWarmCopyTests()
    {
        Run("git", "init", "-q", Repository);
        Write("scripts/quick-warm.sh", WarmScript);
        Write("scripts/quick-warm.mjs", "// stand-in\n");
        Write(QuickCheckRuns.Script, "echo \"warm=[${QUICK_WARM_DIR:-}]\"\n");
        Write("frontend/package-lock.json", "{}\n");
    }

    public void Dispose()
    {
        _end.Cancel();
        Task.WhenAll(_keepers).Wait(TimeSpan.FromSeconds(30));
        _end.Dispose();
        TestTempRoot.TryDelete(_root);
    }

    [Fact]
    public async Task Without_the_setting_there_is_no_copy()
    {
        Assert.Null(Environment.GetEnvironmentVariable(QuickWarmCopy.SettingVariable));
        Assert.False(QuickWarmCopy.ForThisHost().Enabled);
        Commit("live");

        Assert.Equal("", await CheckAsync(Commit("quick"), enabled: false));

        Assert.Empty(_keepers);
        Assert.False(Directory.Exists(WarmRoot));
    }

    [Fact]
    public async Task Start_reads_the_live_commit_even_when_OLDPWD_names_another_repository()
    {
        // Set OLDPWD only in the start process so parallel tests keep their own environment.
        Write("scripts/quick-warm.sh", """
            if [ "$1" = start ]; then
              export OLDPWD="$(dirname "$0")"
              git init -q "$OLDPWD"
            fi

            """ + WarmScript);

        await StartCopyAsync();
    }

    [Fact]
    public async Task A_check_starts_the_copy_at_the_live_commit_and_the_next_check_uses_and_moves_it()
    {
        var live = Commit("live");
        Assert.Equal("", await CheckAsync(Commit("quick one")));
        await WaitForAsync(() => ReadyCommit() == live);
        var pid = Pid();

        var nextLive = Commit("next live");
        Assert.Equal(QuickWarmCopy.DirectoryOf(WarmRoot), await CheckAsync(Commit("quick two")));

        await WaitForAsync(() => ReadyCommit() == nextLive);
        Assert.Single(_keepers);
        Assert.Equal(pid, Pid());
    }

    [Fact]
    public async Task One_host_keeps_one_copy_also_for_another_folder_or_project()
    {
        var live = await StartCopyAsync();
        Assert.Equal("", await CheckAsync(Commit("other project"), project: "other"));
        Assert.Equal(live, ReadyCommit());

        var second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        File.Copy(Path.Combine(WarmRoot, "target.json"), Path.Combine(second, "target.json"));
        await new QuickWarmKeeper(second, Memory(), Log) { AdmissionLimit = TimeSpan.FromSeconds(1) }.RunAsync(_end.Token);

        Assert.False(Directory.Exists(QuickWarmCopy.DirectoryOf(second)));
        Assert.Contains(_log, line => line.Contains("too little free memory", StringComparison.Ordinal));
        Assert.Single(_keepers);
    }

    [Fact]
    public async Task The_copy_reserves_5_GiB_and_leaves_when_a_gate_needs_them()
    {
        await StartCopyAsync();
        var pid = Pid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // The host admits 9 GiB, so 4 GiB are free beside the copy.
        using (await AcquireAsync(4, deadline.Token))
        {
            await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
            Assert.True(Alive(pid));
        }

        using var gate = await AcquireAsync(5, deadline.Token);

        Assert.False(Alive(pid));
        await Task.WhenAll(_keepers).WaitAsync(deadline.Token);
        Assert.False(File.Exists(Ready));
    }

    [Fact]
    public async Task A_gate_that_waits_for_other_gates_does_not_stop_the_copy()
    {
        await StartCopyAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var running = await AcquireAsync(4, deadline.Token);
        using var waiting = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AcquireAsync(6, waiting.Token));

        Assert.True(Alive(Pid()));
    }

    [Fact]
    public async Task The_copy_stops_when_the_host_uses_too_much_memory()
    {
        await StartCopyAsync();
        var pid = Pid();

        Interlocked.Exchange(ref _usedBytes, 10 * GateHostMemory.GiB);

        await Task.WhenAll(_keepers).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(Alive(pid));
    }

    [Fact]
    public async Task A_drained_host_stops_the_copy()
    {
        await StartCopyAsync();
        var pid = Pid();
        var store = new PullGateStore(Path.Combine(_root, "pull"), new FakeTimeProvider());
        Assert.False(store.Register("gate-a", "gate-a").Drained);
        using var fence = store.TryFenceHostClaims("gate-a");
        Assert.NotNull(fence);

        using var client = new HttpClient(new RegistrationHandler(() => store.Register("gate-a", "gate-a")))
        { BaseAddress = new Uri("http://studio.example/") };
        using var shutdown = new CancellationTokenSource();
        await PullGateDaemon.PollAsync(client, "gate-a", (_, _) => Task.CompletedTask,
            (_, _) => { shutdown.Cancel(); return Task.CompletedTask; }, _ => { }, shutdown.Token, drained: Copy().RequestStop);

        await Task.WhenAll(_keepers).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(Alive(pid));
    }

    [Fact]
    public async Task Turning_the_setting_off_stops_the_copy_with_the_next_run()
    {
        await StartCopyAsync();
        var pid = Pid();

        Assert.Equal("", await CheckAsync(Commit("quick without the setting"), enabled: false));

        await Task.WhenAll(_keepers).WaitAsync(TimeSpan.FromSeconds(30));
        // The stand-in returns after kill -9 while the host still has to end the
        // process. The real script waits for that itself. Nothing else ends the
        // process within this limit: it sleeps for 600 seconds.
        await WaitForAsync(() => !Alive(pid));
        Assert.False(Alive(pid));
    }

    [Fact]
    public async Task A_changed_lock_file_replaces_the_copy()
    {
        await StartCopyAsync();
        var pid = Pid();
        Write("frontend/package-lock.json", "{ \"changed\": true }\n");
        var live = Commit("live with other packages");

        await CheckAsync(Commit("quick"));

        await WaitForAsync(() => ReadyCommit() == live);
        Assert.False(Alive(pid));
        Assert.True(Alive(Pid()));
        Assert.Single(_keepers);
    }

    [Fact]
    public async Task The_keeper_process_drops_the_files_and_the_session_of_the_worker()
    {
        Directory.CreateDirectory(WarmRoot);
        // As flock does it: the file of the run lock is open in every child.
        Run("bash", "-c", "exec 7>\"$1/run.lock\"; bash -c \"$2\" quick-warm \"$1/keeper.log\" "
            + "bash -c 'for file in 0 1 2 7; do readlink /proc/$$/fd/$file || echo closed; done'", "test", WarmRoot, QuickWarmCopy.DetachScript);
        var log = QuickWarmCopy.LogOf(WarmRoot);
        Assert.Equal(["/dev/null", log, log, "closed"], File.ReadAllLines(log));

        File.Delete(log);
        QuickWarmCopy.Launch(WarmRoot, ["bash", "-c", "echo $(ps -o sid= -p $$) $$"]);
        await WaitForAsync(() => File.Exists(log) && File.ReadAllText(log).EndsWith('\n'));
        var ids = File.ReadAllText(log).Trim().Split(' ');
        Assert.Equal(ids[1], ids[0]);
    }

    private async Task<string> StartCopyAsync()
    {
        var live = Commit("live");
        await CheckAsync(Commit("quick"));
        await WaitForAsync(() => ReadyCommit() == live);
        return live;
    }

    private QuickWarmCopy Copy(bool enabled = true) => new(WarmRoot, enabled,
        root => _keepers.Add(Task.Run(() => new QuickWarmKeeper(root, Memory(), Log).RunAsync(_end.Token))));

    private void Log(string line) { lock (_log) _log.Add(line); }

    private GateHostMemory Memory() => new(Path.Combine(_root, "memory"), 10 * GateHostMemory.GiB,
        [new GateHostMemory.Cgroup("/gate", 10 * GateHostMemory.GiB, false)],
        path => path == "/gate/memory.current" ? [Interlocked.Read(ref _usedBytes).ToString(CultureInfo.InvariantCulture)]
            : File.Exists(path) ? File.ReadAllLines(path) : []);

    private Task<GateHostMemory.Lease> AcquireAsync(int gib, CancellationToken ct)
        => Memory().AcquireAsync("studio", "build", null, new ProjectStageResources(gib * GateHostMemory.GiB), ct);

    /// <summary>Runs one short check in the real worker. Returns the QUICK_WARM_DIR its script saw.</summary>
    private async Task<string> CheckAsync(string commit, bool enabled = true, string project = "studio")
    {
        var minute = TimeSpan.FromMinutes(1);
        var directory = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        var request = new BuildTestGateRequest(Repository, commit, "test")
        {
            RunKind = QuickCheckRuns.Kind, GateId = QuickCheckRuns.Kind, Project = project, InfrastructureTimeout = minute,
        };
        var (bundle, digest) = await PullGateTransport.PrepareBundleAsync(request, directory, minute, CancellationToken.None);
        if (Path.GetFileName(bundle) != "source.bundle") File.Move(bundle, Path.Combine(directory, "source.bundle"));
        var invocation = PullGateTransport.Invocation(request, Path.GetFileName(directory), digest, minute, null, null,
            PostStepMode.Fail, minute, TimeSpan.FromMinutes(3));
        invocation = invocation with { CachePath = Path.Combine(_root, "cache", invocation.SourceCacheKey!) };
        var path = Path.Combine(directory, "request.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(invocation, RemoteBuildTestGateRunner.Json));

        Assert.Equal(0, await RemoteGateWorker.RunAsync(path, quickWarm: Copy(enabled),
            runnerFactory: logger => new BuildTestGateRunner(logger, BuildTestMachineGateMode.BypassForHermeticTest,
                Path.Combine(_root, "preparation-cache")) { HostMemory = Memory() }));

        var response = JsonSerializer.Deserialize<RemoteGateResponse>(
            await File.ReadAllTextAsync(Path.Combine(directory, "response.json")), RemoteBuildTestGateRunner.Json)!;
        Assert.True(response.Result.Verdict == BuildTestGateVerdict.Ok, response.Result.Reason + "\n" + response.Result.Output);
        var output = Assert.Single(response.Result.Processes).StandardOutput;
        return output.Split("warm=[")[1].Split(']')[0];
    }

    private string? ReadyCommit()
    {
        try { return File.ReadAllText(Ready).Trim(); }
        catch (IOException) { return null; }
    }

    private int Pid() => int.Parse(File.ReadAllText(Path.Combine(QuickWarmCopy.DirectoryOf(WarmRoot), "pid")), CultureInfo.InvariantCulture);

    private async Task WaitForAsync(Func<bool> reached)
    {
        for (var attempt = 0; attempt < 600 && !reached(); attempt++) await Task.Delay(50);
        lock (_log) Assert.True(reached(), string.Join('\n', _log));
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(Repository, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Commit(string text)
    {
        Write("subject.txt", text);
        Run("git", "-C", Repository, "add", ".");
        Run("git", "-C", Repository, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "-qm", text);
        return Run("git", "-C", Repository, "rev-parse", "HEAD").Trim();
    }

    /// <summary>A killed process can stay as a zombie until its parent reads it.</summary>
    private static bool Alive(int pid)
    {
        try { return File.ReadAllText($"/proc/{pid}/stat").Split(") ")[^1][0] != 'Z'; }
        catch (IOException) { return false; }
    }

    private static string Run(string fileName, params string[] arguments)
    {
        var start = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new IOException($"{fileName} exited {process.ExitCode}: {error.Result}");
    }

    private sealed class RegistrationHandler(Func<PullGateHost> register) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/register", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(register()) }
                : new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
