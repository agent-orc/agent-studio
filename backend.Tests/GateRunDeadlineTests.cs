using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5317: a gate run has one deadline from slot acquisition that covers
/// checkout, preparation, verification, the baseline run and the clean repeat.
/// At the deadline the process tree ends, a result names the phase and the
/// finished stages, and the remote worker's outer limit follows that deadline.
/// </summary>
public sealed class GateRunDeadlineTests : IDisposable
{
    private static readonly string Sha = new('1', 40);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gate-run-deadline-" + Guid.NewGuid().ToString("N"));
    private string Repository => Path.Combine(_root, "repo");
    private string Pids => Path.Combine(_root, "pids.txt");

    public GateRunDeadlineTests() => Directory.CreateDirectory(Repository);

    public void Dispose()
    {
        foreach (var pid in ReadPids())
        {
            try { using var process = Process.GetProcessById(pid); process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* already gone */ }
        }
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    [Fact]
    public void A_stage_budget_never_reaches_past_the_run_deadline()
    {
        Assert.Equal(TimeSpan.FromSeconds(1500),
            GateRunDeadlinePolicy.StageBudget(TimeSpan.FromSeconds(1500), TimeSpan.MaxValue));
        Assert.Equal(TimeSpan.FromSeconds(1380),
            GateRunDeadlinePolicy.StageBudget(TimeSpan.FromSeconds(1500), TimeSpan.FromSeconds(1380)));
        Assert.Equal(TimeSpan.Zero,
            GateRunDeadlinePolicy.StageBudget(TimeSpan.FromSeconds(1500), TimeSpan.FromSeconds(-4)));
        Assert.True(GateRunDeadlinePolicy.MayStartDiagnosis(TimeSpan.FromSeconds(1)));
        Assert.False(GateRunDeadlinePolicy.MayStartDiagnosis(TimeSpan.Zero));
        Assert.False(GateRunDeadlinePolicy.MayStartDiagnosis(TimeSpan.FromSeconds(-1)));
    }

    [Theory]
    [InlineData(1500, 1620)]
    [InlineData(3660, 3780)]
    public void The_outer_limit_follows_the_worker_deadline_plus_two_minutes(int deadlineSeconds, int outerSeconds)
    {
        Assert.Equal(outerSeconds, GateRunDeadlinePolicy.WorkerOuterLimitSeconds(deadlineSeconds));
        var command = RemoteGateTransport.WorkerCommand("/srv/gates/" + new string('c', 32), deadlineSeconds,
            new RemoteGateOptions("gate-a", "/opt/gate/worker.dll", "/srv/gates", 4, 2));
        Assert.Contains($" timeout --signal=TERM --kill-after=20s {outerSeconds}s ", command);
        Assert.EndsWith("--remote-build-test-gate-worker '/srv/gates/" + new string('c', 32) + "/request.json'", command);
    }

    [Fact]
    public void The_backstop_keeps_a_passed_verdict_and_turns_anything_else_into_a_named_timeout()
    {
        var evidence = new GateRunDeadlineEvidence(1_500_000, 1_530_000, GateRunPhases.DiagnosisBaseline,
            "sh build", [new("sh build", GateRunPhases.Verification, 900_000, "failed")]);
        var passed = new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 1, "", "passed", true, false);
        Assert.Equal(BuildTestGateVerdict.Ok, GateRunDeadlinePolicy.AtBackstop(passed, evidence).Verdict);

        var cut = GateRunDeadlinePolicy.AtBackstop(null, evidence);
        Assert.Equal(BuildTestGateVerdict.Fail, cut.Verdict);
        Assert.Equal(BuildTestGateFailureKind.Timeout, cut.FailureKind);
        Assert.Equal("gate-run-deadline", cut.ViolatedBudget!.Name);
        Assert.Equal(GateRunPhases.DiagnosisBaseline, cut.ViolatedBudget.Phase);
        Assert.Contains("run deadline of 1500s reached after 1530s in phase diagnosis-baseline (running `sh build`)", cut.Reason);
        Assert.Contains("finished stages: `sh build` failed 900s", cut.Reason);
        Assert.Same(evidence, cut.RunDeadline);
    }

    [Fact]
    public void The_deadline_records_phases_finished_stages_and_its_one_extension()
    {
        var phases = new List<string>();
        using var deadline = new GateRunDeadline(CancellationToken.None, (phase, _) => phases.Add(phase));
        Assert.Equal(TimeSpan.MaxValue, deadline.Remaining);
        deadline.Arm(TimeSpan.FromMinutes(25));
        deadline.Arm(TimeSpan.FromMinutes(90));
        Assert.Equal(TimeSpan.FromMinutes(25), deadline.Limit);
        deadline.Extend(TimeSpan.FromMinutes(12.5));
        Assert.Equal(TimeSpan.FromMinutes(37.5), deadline.Limit);

        deadline.Enter(GateRunPhases.Verification);
        deadline.StageStarted("dotnet   test backend.Tests");
        deadline.StageEnded(new BuildTestGateProcessEvidence
        {
            Command = "dotnet test backend.Tests", Phase = "verification", ExitCode = 0,
            StartedAtUtc = DateTimeOffset.UnixEpoch, CompletedAtUtc = DateTimeOffset.UnixEpoch.AddSeconds(42),
        });
        deadline.Enter(GateRunPhases.DiagnosisCleanRepeat);
        deadline.StageStarted("sh build");

        var evidence = deadline.Evidence("diagnosis clean-repeat cut at run deadline");
        Assert.Equal([GateRunPhases.Verification, GateRunPhases.DiagnosisCleanRepeat], phases);
        Assert.Equal(GateRunPhases.DiagnosisCleanRepeat, evidence.Phase);
        Assert.Equal("sh build", evidence.RunningStage);
        var suite = Assert.Single(evidence.FinishedSuites);
        Assert.Equal(("dotnet test backend.Tests", 42_000L, "passed"), (suite.Command, suite.DurationMs, suite.Outcome));
        Assert.Equal("diagnosis clean-repeat cut at run deadline", evidence.DiagnosisCut);
    }

    [Fact]
    public void The_deadline_keeps_naming_a_stage_that_runs_on_after_its_parallel_sibling_ended()
    {
        using var deadline = new GateRunDeadline(CancellationToken.None);
        deadline.Arm(TimeSpan.FromMinutes(25));
        deadline.Enter(GateRunPhases.Verification);
        deadline.StageStarted("sh first");
        deadline.StageStarted("sh second");
        Assert.Equal("sh first, sh second", deadline.Evidence().RunningStage);

        deadline.StageEnded(new BuildTestGateProcessEvidence { Command = "sh second", Phase = "verification", ExitCode = 0 });
        Assert.Equal("sh first", deadline.Evidence().RunningStage);
        deadline.StageEnded(new BuildTestGateProcessEvidence { Command = "sh first", Phase = "verification", ExitCode = 0 });
        Assert.Null(deadline.Evidence().RunningStage);
    }

    [Fact]
    public async Task A_suite_that_never_ends_returns_a_result_at_the_deadline_and_leaves_no_process()
    {
        if (!OperatingSystem.IsLinux()) return;
        // The escaped sleep leaves the process tree and keeps the output pipe
        // open, the way a reparented child holds a stage past its kill.
        var command = $"echo 'suite started'; echo $$ >> '{Pids}'; "
            + $"(setsid sh -c 'echo $$ >> \"{Pids}\"; exec sleep 600' &); "
            + $"sleep 600 & echo $! >> '{Pids}'; wait";
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"));

        // Before AGT-5317 the held pipe kept this run open until the process was killed from outside.
        var result = await runner.RunAsync(new BuildTestGateRequest(Repository, null, "test", RequireExactSubject: false),
            null, new BuildProfile { BuildCmds = [command] }, PostStepMode.Fail, TimeSpan.FromSeconds(3),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(90));

        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        // A used-up run budget keeps its existing classification.
        Assert.Equal(BuildTestGateFailureKind.Environment, result.FailureKind);
        Assert.Equal("gate-run", result.ViolatedBudget?.Name);
        var deadline = Assert.IsType<GateRunDeadlineEvidence>(result.RunDeadline);
        Assert.Equal(GateRunPhases.Verification, deadline.Phase);
        Assert.Equal(3_000, deadline.LimitMs);
        var suite = Assert.Single(deadline.FinishedSuites);
        Assert.StartsWith("echo 'suite started';", suite.Command);
        Assert.Equal("timed-out", suite.Outcome);
        Assert.Contains("run deadline of 3s reached", result.Reason);
        Assert.Contains("suite started", result.Output);
        Assert.Equal(3, ReadPids().Count);
        await AssertNoneAliveAsync(ReadPids());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_clean_repeat_that_would_pass_the_deadline_is_cut_and_reported_as_such()
    {
        if (!OperatingSystem.IsLinux()) return;
        Write(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [dotnet]
            commands:
              prepare: .agent-studio/prepare
              build:
                - sh .agent-studio/verify-build
              test:
              lint:
            """);
        Write(".agent-studio/prepare", "#!/bin/sh\ntrue\n");
        Write(".agent-studio/verify-build", "#!/bin/sh\nexit 0\n");
        Git("init");
        Git("config", "user.email", "gate-deadline@example.invalid");
        Git("config", "user.name", "Gate Deadline Test");
        Git("add", ".");
        Git("commit", "-m", "baseline");
        // The delivery fails at once; its clean repeat would run for ten minutes.
        Write(".agent-studio/verify-build", "#!/bin/sh\n"
            + "case \"$(pwd)\" in *clean-diagnostic-*)\n"
            + $"  echo $$ >> '{Pids}'\n"
            + $"  (setsid sh -c 'echo $$ >> \"{Pids}\"; exec sleep 600' &)\n"
            + "  exec sleep 600;;\n"
            + "esac\n"
            + "echo 'persistent failure' >&2\nexit 1\n");
        Git("add", ".");
        Git("commit", "-m", "candidate");
        var candidate = Git("rev-parse", "HEAD").Trim();
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "cache"));

        var result = await runner.RunAsync(new BuildTestGateRequest(Repository, candidate, "test-executor")
        {
            JobId = "AGT-gate-deadline",
        }, null, null, PostStepMode.Fail, TimeSpan.FromSeconds(30), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(180));

        // The cut came at the deadline: the backstop would have turned the run into a timeout.
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        // The delivery's own failure stands; the cut repeat is not read as red.
        Assert.Equal(BuildTestGateFailureKind.Code, result.FailureKind);
        Assert.Null(result.Diagnosis);
        Assert.Contains("persistent failure", result.Output);
        Assert.Contains("diagnosis clean-repeat cut at run deadline", result.Reason);
        var deadline = Assert.IsType<GateRunDeadlineEvidence>(result.RunDeadline);
        Assert.Equal("diagnosis clean-repeat cut at run deadline", deadline.DiagnosisCut);
        Assert.Equal(GateRunPhases.DiagnosisCleanRepeat, deadline.Phase);
        Assert.Contains(deadline.FinishedSuites, stage => stage.Phase == "verification" && stage.Outcome == "failed");
        Assert.Contains(deadline.FinishedSuites, stage => stage.Outcome == "cancelled");
        Assert.Equal(2, ReadPids().Count);
        await AssertNoneAliveAsync(ReadPids());
    }

    [Fact]
    public async Task A_result_the_worker_wrote_still_decides_when_the_outer_limit_ended_the_worker()
    {
        var commands = new List<string>();
        Task Run(string fileName, IReadOnlyList<string> args, string cwd, TimeSpan timeout,
            CancellationToken ct, Action<string>? output)
        {
            if (fileName == "scp" && args[^1] == "response.json")
                File.WriteAllText(Path.Combine(cwd, "response.json"), JsonSerializer.Serialize(
                    new RemoteGateResponse(1, Path.GetFileName(cwd), new string('0', 64), Passed()),
                    RemoteBuildTestGateRunner.Json));
            else if (fileName == "ssh" && args[^1].Contains(RemoteGateWorker.SourceProbePrefix, StringComparison.Ordinal))
                output?.Invoke("CACHE_WARM");
            else if (fileName == "ssh" && args[^1].Contains("--remote-build-test-gate-worker", StringComparison.Ordinal))
            {
                commands.Add(args[^1]);
                var runId = Path.GetFileName(cwd);
                output?.Invoke(RemoteGateWorker.PhaseLine(runId, GateRunPhases.Verification, 61_000));
                output?.Invoke(RemoteGateWorker.PhaseLine(runId, "result-written", 1_501_000));
                throw new IOException("ssh exited 124: ");
            }
            return Task.CompletedTask;
        }
        var log = new ListLogger();

        var result = await Transport(Run, log).RunAsync(new BuildTestGateRequest(_root, Sha, "test-executor"),
            [], null, PostStepMode.Fail, TimeSpan.FromSeconds(1500), CancellationToken.None);

        Assert.Equal(BuildTestGateVerdict.Ok, result.Verdict);
        Assert.Contains(log.Lines, line => line.StartsWith("remote_gate_worker_exit_after_result", StringComparison.Ordinal));
        Assert.Contains(log.Lines, line => line.StartsWith("remote_gate_worker_phase", StringComparison.Ordinal)
            && line.Contains("phase=verification", StringComparison.Ordinal)
            && line.Contains("worker_elapsed_ms=61000", StringComparison.Ordinal));
        Assert.Contains(log.Lines, line => line.Contains("phase=result-written", StringComparison.Ordinal));
        Assert.Single(commands);
    }

    [Fact]
    public async Task A_worker_that_ended_without_a_result_is_still_a_transport_failure()
    {
        Task Run(string fileName, IReadOnlyList<string> args, string cwd, TimeSpan timeout,
            CancellationToken ct, Action<string>? output)
        {
            if (fileName == "scp" && args[^1] == "response.json")
                throw new IOException("scp: response.json: No such file or directory");
            if (fileName == "ssh" && args[^1].Contains(RemoteGateWorker.SourceProbePrefix, StringComparison.Ordinal))
                output?.Invoke("CACHE_WARM");
            else if (fileName == "ssh" && args[^1].Contains("--remote-build-test-gate-worker", StringComparison.Ordinal))
                throw new IOException("ssh exited 124: ");
            return Task.CompletedTask;
        }

        var error = await Assert.ThrowsAsync<IOException>(() => Transport(Run, new ListLogger()).RunAsync(
            new BuildTestGateRequest(_root, Sha, "test-executor"), [], null, PostStepMode.Fail,
            TimeSpan.FromSeconds(1500), CancellationToken.None));
        Assert.Equal("ssh exited 124: ", error.Message);
    }

    private RemoteGateTransport Transport(
        Func<string, IReadOnlyList<string>, string, TimeSpan, CancellationToken, Action<string>?, Task> run,
        ILogger<RemoteGateTransport> logger)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-22T06:50:26Z"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RemoteGate:SshHost"] = "gate-a",
            ["RemoteGate:WorkerPath"] = "/opt/gate/worker.dll",
            ["RemoteGate:Root"] = "/srv/gates",
        }).Build();
        var registry = new RemoteGateRunRegistry(Path.Combine(_root, "runs"), clock, new string('a', 32), new string('b', 32));
        return new RemoteGateTransport(configuration, logger, clock, Path.Combine(_root, "local"), _ => { },
            new GateSlotUsageTracker(clock: clock), runProcess: run, runRegistry: registry, ownerIsAlive: _ => true,
            durations: new GateDurationHistory(Path.Combine(_root, "history.json")));
    }

    private static BuildTestGateResult Passed() => new(BuildTestGateVerdict.Ok, 0, 1, "", "passed", true, false)
    {
        ExpectedSha = Sha, TestedSha = Sha, GateId = PipelineCatalogue.BuildTestGateStepId,
    };

    private List<int> ReadPids()
        => File.Exists(Pids)
            ? File.ReadAllLines(Pids).Select(line => int.TryParse(line.Trim(), out var pid) ? pid : 0)
                .Where(pid => pid > 0).ToList()
            : [];

    private static async Task AssertNoneAliveAsync(IReadOnlyList<int> pids)
    {
        // SIGKILL is delivered asynchronously; give the kernel a bounded moment.
        for (var attempt = 0; attempt < 50 && pids.Any(Alive); attempt++)
            await Task.Delay(100);
        Assert.Empty(pids.Where(Alive));
    }

    private static bool Alive(int pid)
    {
        // A zombie has ended; only its parent has not collected it yet.
        try { return File.ReadAllText($"/proc/{pid}/stat").Split(") ", 2)[1][0] != 'Z'; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void Write(string relative, string value)
    {
        var path = Path.Combine(Repository, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value.ReplaceLineEndings("\n"));
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Repository, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output;
    }

    private sealed class ListLogger : ILogger<RemoteGateTransport>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception));
        }
    }
}
