using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Gates;
using AgentStudio.Pipeline;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5566: the real gate worker runs a stand-in script. The SSH way runs its
/// remote commands in a local folder, the pull way copies files as the gate
/// daemon does. Each test starts Git and shell processes, hence MachineBound.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class QuickCheckTransportTests : IDisposable
{
    private const string Host = "gate-a";
    private static readonly string[] Kinds = [QuickCheckRuns.Kind];

    /// <summary>Writes the site, two pictures (24 bytes of PNG header each) and the report.</summary>
    private const string PassingScript = """
        test -d "$QUICK_OUTPUT_DIR" && test -z "$(ls -A "$QUICK_OUTPUT_DIR")" || exit 2
        echo "quick-check: build"
        mkdir -p "$QUICK_OUTPUT_DIR/site" "$QUICK_OUTPUT_DIR/pages"
        cp subject.txt "$QUICK_OUTPUT_DIR/site/index.html"
        echo "quick-check: pages"
        printf '\211PNG\r\n\032\n\0\0\0\015IHDR\0\0\005\240\0\0\003\204' > "$QUICK_OUTPUT_DIR/pages/board-1440.png"
        printf '\211PNG\r\n\032\n\0\0\0\015IHDR\0\0\001\206\0\0\003\114' > "$QUICK_OUTPUT_DIR/pages/board-390.png"
        ln -s /etc/hostname "$QUICK_OUTPUT_DIR/pages/link.png"
        printf '{"steps":[{"name":"build","result":"passed","durationMs":1200},{"name":"pages","result":"passed","durationMs":300}]}' > "$QUICK_OUTPUT_DIR/result.json"
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "quick-check-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-12-28T10:00:00Z"));
    private readonly List<string> _ssh = [];
    private int _launches;
    private bool _oldWorker;
    private Func<string, bool> _unreachable = _ => false;
    private Task _worker = Task.CompletedTask;
    private string Repository => Path.Combine(_root, "repo");
    private string RemoteRoot => Path.Combine(_root, "gate-host");

    public void Dispose() => TestTempRoot.TryDelete(_root);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_ways_store_the_site_the_pictures_and_the_report_in_one_place(bool pullWay)
    {
        var commit = CommitScript(PassingScript);
        var pull = Pull();
        if (pullWay) pull.Register(Host, Host, runKinds: Kinds);
        var outputs = Outputs();
        var offered = new List<string>();

        var pending = Transport(pull, outputs).RunAsync(Request(commit), null, offered.Add, CancellationToken.None);
        if (pullWay) await ServePullAsync(pull, pending);
        var outcome = await PumpAsync(pending);

        Assert.True(outcome.Result?.Verdict == BuildTestGateVerdict.Ok, outcome.Result?.Reason + "\n" + outcome.Result?.Output);
        Assert.Equal(outcome.RunId, Assert.Single(offered));
        Assert.Equal(pullWay ? 0 : 1, _launches);
        var files = outputs.Read(outcome.RunId!);
        Assert.Equal([new("build", "passed", 1200), new("pages", "passed", 300)], files.Steps!);
        Assert.Equal([new("board-1440.png", 1440), new("board-390.png", 390)], files.Pictures);
        var site = outputs.Open(outcome.RunId!, QuickCheckRuns.SiteFile)!;
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(site))), files.SiteSha256);
        Assert.Contains("index.html", Run("tar", ["-tzf", site], _root));
        Assert.True(QuickCheckPolicy.Decide(commit, outcome, files).Green);
    }

    [Fact]
    public async Task The_worker_stops_a_script_that_exceeds_the_limit()
    {
        var commit = CommitScript("""
            echo "quick-check: build"
            sleep 600 &
            echo "child $!"
            wait
            """);
        var directory = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        var request = new BuildTestGateRequest(Repository, commit, "test")
        {
            RunKind = QuickCheckRuns.Kind, GateId = QuickCheckRuns.Kind, InfrastructureTimeout = TimeSpan.FromMinutes(1),
        };
        var (bundle, digest) = await PullGateTransport.PrepareBundleAsync(request, directory, TimeSpan.FromMinutes(1),
            CancellationToken.None);
        if (Path.GetFileName(bundle) != "source.bundle") File.Move(bundle, Path.Combine(directory, "source.bundle"));
        await File.WriteAllTextAsync(Path.Combine(directory, "request.json"), JsonSerializer.Serialize(
            PullGateTransport.Invocation(request, Path.GetFileName(directory), digest, TimeSpan.FromMinutes(1), null, null,
                PostStepMode.Fail, TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(2)), RemoteBuildTestGateRunner.Json));

        var response = await RunWorkerAsync(directory).WaitAsync(TimeSpan.FromSeconds(60));

        var script = Assert.Single(response.Result.Processes);
        Assert.True(script.TimedOut);
        var verdict = QuickCheckPolicy.Decide(commit, new(QuickCheckEnd.Finished, response.RunId, response.Result),
            QuickCheckFiles.None);
        Assert.Equal(new("The short check did not finish within 10 minutes.", "build"), verdict);
        var child = int.Parse(script.StandardOutput.Split("child ")[1].Split('\n')[0]);
        for (var attempt = 0; attempt < 50 && Alive(child); attempt++) await Task.Delay(100);
        Assert.False(Alive(child));
    }

    [Fact]
    public async Task An_older_worker_over_SSH_gets_no_run()
    {
        var commit = CommitScript(PassingScript);
        _oldWorker = true;

        var outcome = await PumpAsync(Transport(Pull(), Outputs()).RunAsync(Request(commit), null,
            _ => Assert.Fail("No run may be recorded."), CancellationToken.None));

        Assert.Equal(QuickCheckEnd.HostTooOld, outcome.End);
        Assert.Equal("The gate host is too old for short checks.",
            QuickCheckPolicy.Decide(commit, outcome, QuickCheckFiles.None).Reason);
        Assert.Contains(QuickCheckRuns.KindsProbe, Assert.Single(_ssh));
    }

    [Fact]
    public async Task A_restarted_Studio_reads_the_worker_it_started_over_SSH()
    {
        var commit = CommitScript(PassingScript);
        var request = Request(commit);
        string? runId = null;
        using (var firstStudio = new CancellationTokenSource())
        {
            var first = Transport(Pull(), Outputs()).RunAsync(request, null, id => runId = id, firstStudio.Token);
            while (_launches == 0 && !first.IsCompleted) await Task.Delay(10);
            await firstStudio.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PumpAsync(first));
        }

        var outcome = await PumpAsync(Transport(Pull(), Outputs()).RunAsync(request, runId,
            _ => Assert.Fail("No second run may be recorded."), CancellationToken.None));

        Assert.Equal(runId, outcome.RunId);
        Assert.Equal(BuildTestGateVerdict.Ok, outcome.Result?.Verdict);
        Assert.Equal(1, _launches);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unreachable_host_is_silent_after_the_start_and_no_gate_host_before_it(bool started)
    {
        var commit = CommitScript(PassingScript);
        _unreachable = _ => !started || _launches > 0;

        var outcome = await PumpAsync(Transport(Pull(), Outputs()).RunAsync(Request(commit), null, _ => { },
            CancellationToken.None), TimeSpan.FromSeconds(10));

        Assert.Equal(started ? QuickCheckEnd.HostSilent : QuickCheckEnd.NoGateHost, outcome.End);
        Assert.Equal(started ? 1 : 0, _launches);
        Assert.Equal(started, outcome.RunId is not null);
        await _worker;
    }

    [Fact]
    public async Task An_empty_affected_selection_is_a_red_check_with_a_reason()
    {
        CommitScript(PassingScript);
        var folder = Directory.CreateDirectory(Path.Combine(Repository, "backend", "Features", "Board"));
        File.WriteAllText(Path.Combine(folder.FullName, "Title.cs"), "class Title { }");
        var commit = CommitScript(PassingScript);
        var outputs = Outputs();
        var outcome = await PumpAsync(Transport(Pull(), outputs).RunAsync(Request(commit), null,
            _ => { }, CancellationToken.None));

        var result = Assert.IsType<BuildTestGateResult>(outcome.Result);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.False(result.IsInfrastructureFailure);
        var verdict = QuickCheckPolicy.Decide(commit, outcome, outputs.Read(outcome.RunId!));
        Assert.False(verdict.Green);
        Assert.Equal("affected", verdict.FailedStep);
        Assert.Contains("no affected tests", verdict.Reason);
    }

    private string CommitScript(string script)
    {
        Directory.CreateDirectory(Path.Combine(Repository, "scripts"));
        Run("git", ["init", "-q", Repository], _root);
        File.WriteAllText(Path.Combine(Repository, "subject.txt"), "exact subject");
        File.WriteAllText(Path.Combine(Repository, QuickCheckRuns.Script), script);
        Run("git", ["add", "."], Repository);
        Run("git", ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-qm", "quick commit"], Repository);
        return Run("git", ["rev-parse", "HEAD"], Repository).Trim();
    }

    private QuickCheckRequest Request(string commit) => new("demo", Repository, commit, _clock.GetUtcNow());

    private QuickCheckOutputStore Outputs() => new(Path.Combine(_root, "outputs"));

    private PullGateStore Pull() => new(Path.Combine(_root, "pull"), _clock);

    private QuickCheckTransport Transport(PullGateStore pull, QuickCheckOutputStore outputs)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteGate:SshHost"] = Host, ["RemoteGate:WorkerPath"] = "/opt/gate/worker.dll", ["RemoteGate:Root"] = RemoteRoot,
        }).Build();
        var registry = new RemoteGateRunRegistry(Path.Combine(_root, "runs"), _clock, new string('a', 32), new string('b', 32));
        var ssh = new RemoteGateTransport(configuration, NullLogger<RemoteGateTransport>.Instance, _clock,
            Path.Combine(_root, "local"), path => Directory.Delete(path, recursive: true), new GateSlotUsageTracker(clock: _clock),
            runProcess: RunTransportProcess, runRegistry: registry, ownerIsAlive: _ => true,
            durations: new GateDurationHistory(Path.Combine(_root, "history.json")));
        return new(pull, ssh, outputs, configuration, _clock, NullLogger<QuickCheckTransport>.Instance);
    }

    /// <summary>The gate host behind SSH: its commands run here, only the worker process is this one.</summary>
    private Task RunTransportProcess(string fileName, IReadOnlyList<string> args, string cwd, TimeSpan timeout,
        CancellationToken ct, Action<string>? output)
    {
        ct.ThrowIfCancellationRequested();
        var text = "";
        if (fileName == "git") text = Run("git", args, cwd);
        else if (_unreachable(args[^1])) throw new IOException(fileName + " exited 255: connection refused");
        else if (fileName == "scp")
            Run("cp", ["-r", .. args.TakeLast(2).Select(path => path.Replace(Host + ":", ""))], cwd);
        else
        {
            var command = args[^1];
            _ssh.Add(command);
            if (command.Contains(QuickCheckRuns.KindsProbe, StringComparison.Ordinal))
                text = _oldWorker ? "" : QuickCheckRuns.KindLine + QuickCheckRuns.Kind;
            else if (command.Contains(RemoteGateWorker.SourceProbePrefix, StringComparison.Ordinal)) text = "CACHE_PROBE_UNAVAILABLE";
            else if (command.Contains("nohup flock", StringComparison.Ordinal))
            {
                _launches++;
                var directory = Assert.Single(Directory.GetDirectories(RemoteRoot),
                    path => File.Exists(Path.Combine(path, "request.json")));
                _worker = Task.Run(() => RunWorkerAsync(directory), CancellationToken.None);
            }
            else text = Run("bash", ["-c", command], cwd);
        }
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries)) output?.Invoke(line);
        return Task.CompletedTask;
    }

    private async Task<RemoteGateResponse> RunWorkerAsync(string directory)
    {
        Assert.Equal(0, await RemoteGateWorker.RunAsync(Path.Combine(directory, "request.json"),
            runnerFactory: logger => new BuildTestGateRunner(logger, BuildTestMachineGateMode.BypassForHermeticTest,
                Path.Combine(_root, "preparation-cache"))
            {
                HostMemory = new GateHostMemory(Path.Combine(_root, "memory"), 10 * GateHostMemory.GiB, [], _ => []),
            }));
        return JsonSerializer.Deserialize<RemoteGateResponse>(
            await File.ReadAllTextAsync(Path.Combine(directory, "response.json")), RemoteBuildTestGateRunner.Json)!;
    }

    private async Task ServePullAsync(PullGateStore pull, Task pending)
    {
        PullGateClaim? claim;
        while ((claim = pull.Claim(Host, runKinds: Kinds)) is null)
        {
            Assert.False(pending.IsCompleted);
            await Task.Delay(10);
        }
        var directory = Directory.CreateDirectory(Path.Combine(_root, claim.RunId)).FullName;
        foreach (var name in new[] { "request.json", "source.bundle" })
            File.Copy(pull.FileForLease(Host, claim.RunId, claim.Lease, name), Path.Combine(directory, name));
        var response = await RunWorkerAsync(directory);
        foreach (var file in Directory.GetFiles(Path.Combine(directory, "artifacts")))
        {
            await using var input = File.OpenRead(file);
            pull.UploadArtifact(Host, claim.RunId, claim.Lease, Path.GetFileName(file), input);
        }
        pull.Complete(Host, claim.RunId, claim.Lease, response);
    }

    private async Task<QuickCheckOutcome> PumpAsync(Task<QuickCheckOutcome> pending, TimeSpan? step = null)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!pending.IsCompleted)
        {
            deadline.Token.ThrowIfCancellationRequested();
            _clock.Advance(step ?? TimeSpan.FromSeconds(1));
            await Task.WhenAny(pending, Task.Delay(20));
        }
        return await pending;
    }

    private static bool Alive(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static string Run(string fileName, IReadOnlyList<string> arguments, string cwd)
    {
        var start = new ProcessStartInfo(fileName) { WorkingDirectory = cwd,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : throw new IOException($"{fileName} exited {process.ExitCode}: {error.Result}");
    }
}
