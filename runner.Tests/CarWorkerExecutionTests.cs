using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunner;
using AgentStudio.CliHosting;
using AgentStudio.TestSupport;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.RunnerWire;
using CodingAgentRunner.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// T1 (AGT-2370) — the CAR execution engine inside the worker, driven against
/// the recorded parity fixtures (<c>testdata/cli-fixtures/streams</c>) through
/// the injected <see cref="ICliProcessSpawner"/> seam. The spawner swaps only the
/// launch (node + fake-cli.mjs replaying the fixture); everything else is the
/// production path: descriptor argv, permission injection, clean-context env,
/// stdin prompt transport, bounded tails, typed event trace, timeout.
///
/// <para>The core claim is <b>byte parity</b>: for every recorded fixture, the
/// stdout/stderr/exit-code triple the CAR path hands to classification equals
/// the recording — and therefore every verdict the level-1 suite
/// (<see cref="ParityFixtureTests"/>) pins holds on the CAR path too. The named
/// pins (P1, P5 incl. the plaintext no-sentinel protection) are asserted
/// explicitly on top.</para>
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class CarWorkerExecutionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "car-worker-tests", Guid.NewGuid().ToString("N"));

    public static TheoryData<string> AllStreamFixtures()
    {
        var data = new TheoryData<string>();
        foreach (var file in CliCaptureFixtureLocator.AllRelativePaths(RepoRoot()))
            data.Add(file);
        return data;
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [InlineData(true, false, 2, true)]
    [InlineData(false, false, 1, false)]
    [InlineData(true, true, 2, true)]
    public async Task Codex_auth_failure_retries_once_only_after_refresh(
        bool renewed, bool renewAgain, int starts, bool valid)
    {
        if (NodeMissing()) return;
        var userHome = Path.Combine(_root, "fixture-user");
        var home = Directory.CreateDirectory(Path.Combine(userHome, ".codex")).FullName;
        var auth = Path.Combine(home, "auth.json");
        var placeholder = Guid.NewGuid().ToString("N");
        var replacement = Guid.NewGuid().ToString("N");
        File.WriteAllText(auth, placeholder);
        var pool = ProviderProcessAdmission.ForHost(userHome);
        var failure = Path.Combine(_root, "failed.fixture");
        File.WriteAllText(failure, "#! {\"exitCode\":1}\n!stderr refresh_token_reused\n");
        var success = Fixture.Load("p1-happy-done.codex.fixture").Path;
        var attempts = 0;
        var spawner = new FixtureSpawner(success, start =>
        {
            attempts++;
            var link = Path.Combine(start.Environment["CODEX_HOME"]!, "auth.json");
            Assert.Equal(auth, new FileInfo(link).LinkTarget);
            if (attempts > 1)
            {
                Assert.Equal(replacement, File.ReadAllText(link));
                if (!renewAgain) return success;
            }
            if (renewed)
            {
                File.WriteAllText(auth + ".next", attempts == 1 ? replacement : Guid.NewGuid().ToString("N"));
                File.Move(auth + ".next", auth, overwrite: true);
            }
            return failure;
        });
        var worker = Directory.CreateDirectory(Path.Combine(_root, "auth-worker")).FullName;
        var messages = new List<string>();
        var run = await CarWorkerExecution.RunAsync(
            new DetachedJobSpec("node", [], worker, "test", worker, 20, "codex", RunId: "auth"),
            worker, (_, line) => { lock (messages) messages.Add(line); },
            options => options with { CodexPath = "node", Spawner = spawner },
            cleanContextRoot: Path.Combine(_root, "auth-contexts"), cleanContextUserHome: userHome,
            processAdmission: pool);

        Assert.Equal(starts, attempts);
        Assert.Equal(valid, pool.CodexInventory().Single().SignedIn);
        Assert.Equal(renewed && !renewAgain, run.Result.ExitCode == 0);
        Assert.Contains(messages, line => line.Contains("Codex sign-in 1: credential " + (renewed ? "renewed" : "unchanged")));
        Assert.DoesNotContain(messages, line => line.Contains(placeholder) || line.Contains(replacement) || line.Contains(File.ReadAllText(auth)));
    }

    [Fact]
    public async Task ConcurrentHeavyCodexWorkersUseDifferentSignIns()
    {
        if (NodeMissing()) return;
        var userHome = Path.Combine(_root, "pool-user");
        var source = Directory.CreateDirectory(Path.Combine(userHome, ".codex")).FullName;
        File.WriteAllText(Path.Combine(source, "auth.json"), "{\"entry\":1}");
        var pool = ProviderProcessAdmission.ForHost(userHome);
        using (var added = pool.ReserveCodexSignIn(0)!)
            File.WriteAllText(Path.Combine(added.SourceHome!, "auth.json"), "{\"entry\":2}");
        var fixture = Fixture.Load("p1-happy-done.codex.fixture");
        var firstSpawner = new FixtureSpawner(fixture.Path);
        var secondSpawner = new FixtureSpawner(fixture.Path);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var first = Start("first", firstSpawner);
        var second = Start("second", secondSpawner);
        var results = await Task.WhenAll(first, second);
        Assert.All(results, result => Assert.False(result.LaunchFailed));
        var firstHome = firstSpawner.Environment!["CODEX_HOME"];
        var secondHome = secondSpawner.Environment!["CODEX_HOME"];
        Assert.NotEqual(firstHome, secondHome);
        Assert.Equal("{\"entry\":1}", File.ReadAllText(Path.Combine(firstHome, "auth.json")));
        Assert.Equal("{\"entry\":2}", File.ReadAllText(Path.Combine(secondHome, "auth.json")));

        Task<(ProcessResult Result, bool TimedOut, bool LaunchFailed)> Start(string name, FixtureSpawner spawner)
        {
            var worker = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            return CarWorkerExecution.RunAsync(new DetachedJobSpec("node", [], worker, "test", worker,
                    20, "codex", RunId: name), worker, (_, _) => { },
                options => options with { CodexPath = "node", Spawner = spawner,
                    EnvironmentOverrides = new Dictionary<string, string> { ["FAKE_CLI_DELAY_MS"] = "1000" } },
                cleanContextRoot: Path.Combine(_root, "pool-contexts"), cleanContextUserHome: userHome,
                unattendedCoding: true, stopToken: deadline.Token, processAdmission: pool);
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task A_review_aspect_waits_through_the_card_deadline_and_launches_on_codex()
    {
        if (NodeMissing()) return;
        var userHome = Path.Combine(_root, "review-user");
        var home = Directory.CreateDirectory(Path.Combine(userHome, ".codex")).FullName;
        File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
        var clock = new FakeTimeProvider();
        var pool = new ProviderProcessAdmission(home, Path.Combine(userHome, ".claude"), clock, codexLimit: 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var busy = await pool.AcquireAsync("codex", true, null, deadline.Token);
        var worker = Directory.CreateDirectory(Path.Combine(_root, "review-worker")).FullName;
        var fixture = Fixture.Load("p1-happy-done.codex.fixture").Path;
        var spawner = new FixtureSpawner(fixture, _ =>
        {
            Assert.Equal((1, 0), ReviewCodexActivity.Read(worker));
            return fixture;
        });
        var activity = new ReviewCodexActivity(worker, _ => { });
        activity.Start();
        var launch = CarWorkerExecution.RunAsync(new DetachedJobSpec("node", [], worker, "review", worker,
                20, "codex", RunId: "aspect"), worker, (_, _) => { },
            options => options with { CodexPath = "node", Spawner = spawner },
            cleanContextRoot: Path.Combine(_root, "review-contexts"), cleanContextUserHome: userHome,
            stopToken: deadline.Token, processAdmission: pool, reviewActivity: activity);

        Assert.Equal((1, 1), ReviewCodexActivity.Read(worker));
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.False(launch.IsCompleted);
        Assert.Null(spawner.Spawned);
        busy.Dispose();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        Assert.True((await launch).Result.Success);
        Assert.NotEmpty(spawner.Environment!["CODEX_HOME"]!);
        Assert.Equal((0, 0), ReviewCodexActivity.Read(worker));
    }

    // AGT-5481: the worker tells its daemon about the wait, ends it after the
    // limit without an agent process, and records the admission otherwise.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_worker_that_waits_for_a_sign_in_reports_the_wait_and_ends_after_ten_minutes(bool expires)
    {
        if (NodeMissing()) return;
        var userHome = Path.Combine(_root, "wait-user");
        var codexHome = Directory.CreateDirectory(Path.Combine(userHome, ".codex")).FullName;
        File.WriteAllText(Path.Combine(codexHome, "auth.json"), "{}");
        var clock = new FakeTimeProvider();
        var pool = new ProviderProcessAdmission(codexHome, Path.Combine(userHome, ".claude"), clock, codexLimit: 1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var busy = await pool.AcquireAsync("codex", true, null, deadline.Token);
        var worker = Directory.CreateDirectory(Path.Combine(_root, "waiting-worker")).FullName;
        var spawner = new FixtureSpawner(Fixture.Load("p1-happy-done.codex.fixture").Path);

        var run = CarWorkerExecution.RunAsync(new DetachedJobSpec("node", [], worker, "test", worker,
                20, "codex", RunId: "waiting", SignInWaitLimitSeconds: 600), worker, (_, _) => { },
            options => options with { CodexPath = "node", Spawner = spawner },
            cleanContextRoot: Path.Combine(_root, "wait-contexts"), cleanContextUserHome: userHome,
            unattendedCoding: true, stopToken: deadline.Token, processAdmission: pool);

        while (ProviderAdmissionState.Read(worker) is null) await Task.Delay(10, deadline.Token);
        var wait = ProviderAdmissionState.Read(worker)!.Wait!;
        Assert.Equal(RunCapacityWaitReasons.CodexSignInBusy, wait.Reason);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, wait.SinceUtc);
        clock.Advance(TimeSpan.FromMinutes(9));
        await Task.Delay(50, deadline.Token);
        Assert.False(run.IsCompleted);
        if (!expires) busy.Dispose();
        while (!run.IsCompleted)
        {
            clock.Advance(expires ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(250));
            await Task.Delay(20, deadline.Token);
        }

        var result = (await run).Result;
        Assert.Equal(expires ? RunCapacityWaitReasons.Expired : null, result.RunnerFailureReason);
        Assert.Equal(expires, spawner.Spawned is null);
        Assert.Equal(expires, ProviderAdmissionState.Read(worker)!.Wait is not null);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("max")]
    [Trait("Category", "MachineBound")]
    public async Task Fable52ExplicitEffort_ReachesTheWorkerEnvironment(string level)
    {
        if (NodeMissing()) return;
        var run = await RunFixtureAsync(Fixture.Load("p1-happy-done.claude.fixture"),
            model: "claude-fable-5-2", thinkingLevel: level);
        Assert.False(run.LaunchFailed);
        Assert.Equal(level, run.SpawnedEnvironment!["CLAUDE_CODE_EFFORT_LEVEL"]);
        Assert.Contains("claude-fable-5-2", run.SpawnedArgv!);
    }

    [Theory]
    [MemberData(nameof(AllStreamFixtures))]
    public async Task Every_fixture_reaches_classification_byte_identical_through_the_car_engine(string fixtureName)
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load(fixtureName);
        var run = await RunFixtureAsync(fixture);

        Assert.False(run.TimedOut);
        Assert.False(run.LaunchFailed);
        Assert.Equal(fixture.ExitCode, run.Result.ExitCode);
        Assert.Equal(Normalize(fixture.StdOut), Normalize(run.Result.StdOut));
        Assert.Equal(Normalize(fixture.StdErr), Normalize(run.Result.StdErr));

        // Byte parity implies verdict parity; assert it end to end anyway so a
        // future change to the classification stack cannot decouple the two.
        var recorded = SentinelScanner.Scan(fixture.StdOut);
        var driven = SentinelScanner.Scan(run.Result.StdOut);
        Assert.Equal(recorded.Kind, driven.Kind);
        Assert.Equal(recorded.TargetState, driven.TargetState);
        Assert.Equal(
            Classify(fixture.StdOut, fixture.StdErr, fixture.ExitCode).Outcome,
            Classify(run.Result.StdOut, run.Result.StdErr, run.Result.ExitCode).Outcome);

        var novelty = run.Shipped
            .Where(line => line.Stream == "system"
                           && line.Text.StartsWith(
                               ProtocolNoveltyTelemetry.MarkerPrefix,
                               StringComparison.Ordinal))
            .ToList();
        if (string.Equals(fixture.Scenario, "P23", StringComparison.Ordinal))
            Assert.Single(novelty);
        else
            Assert.Empty(novelty);
    }

    [Fact]
    public async Task P1_done_still_reads_done_and_P5_plaintext_still_refuses_auto_review_on_the_car_engine()
    {
        if (NodeMissing()) return;

        var done = await RunFixtureAsync(Fixture.Load("p1-happy-done.claude.fixture"));
        Assert.Equal(RunOutcomeKind.Done, SentinelScanner.Scan(done.Result.StdOut).Kind);
        Assert.Equal("4-auto-review", SentinelScanner.Scan(done.Result.StdOut).TargetState);

        // The P5 pin this migration must not silently move: a substantial reply
        // without a terminal sentinel in PLAINTEXT stays inconclusive and goes to
        // human review - the form change to stream-json must not promote it.
        var plain = await RunFixtureAsync(Fixture.Load("p5-no-sentinel.plaintext.fixture"));
        Assert.Equal(RunOutcomeKind.Unknown, SentinelScanner.Scan(plain.Result.StdOut).Kind);
        Assert.Equal("5-human-review", SentinelScanner.Scan(plain.Result.StdOut).TargetState);
        var decision = Classify(plain.Result.StdOut, plain.Result.StdErr, plain.Result.ExitCode);
        Assert.Equal(ExecutionOutcomeKind.ProtocolInconclusive, decision.Outcome);
        Assert.Equal(ExecutionRecoveryAction.AskForHumanInput, decision.RecoveryAction);
    }

    [Fact]
    public async Task Permission_and_clean_context_jumps_are_injected_and_the_prompt_travels_on_stdin()
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load("p1-happy-done.claude.fixture");
        const string prompt = "Refactor the parser and end with the sentinel.";
        var baseline = await RunFixtureAsync(fixture, prompt: prompt, unattendedCoding: false);
        var run = await RunFixtureAsync(fixture, prompt: prompt);

        // T1 jump 1 - permission injection: no permissionMode on the spec means
        // YOLO, where the legacy remote spawn injected nothing at all.
        Assert.NotNull(run.SpawnedArgv);
        Assert.Equal(baseline.SpawnedArgv!.ToArray(), run.SpawnedArgv!.ToArray());
        Assert.Contains("--dangerously-skip-permissions", run.SpawnedArgv!);
        Assert.Contains("--output-format", run.SpawnedArgv!);
        Assert.Contains("stream-json", run.SpawnedArgv!);

        // T1 jump 2 - clean context: the CLI gets a task-stable config home
        // from the same store used by local execution. CAR receives it as a
        // shared home and must not compose a second process-temp directory.
        Assert.True(run.SpawnedEnvironment!.TryGetValue("CLAUDE_CONFIG_DIR", out var configDir));
        Assert.False(string.IsNullOrWhiteSpace(configDir));
        Assert.StartsWith(
            Path.Combine(_root, "clean-context"),
            configDir!,
            StringComparison.Ordinal);

        // CAR-A keeps the remote prompt transport: stdin, never the argv.
        Assert.DoesNotContain(prompt, run.SpawnedArgv!);
        Assert.NotNull(run.Capture);
        Assert.Equal(prompt.Length, run.Capture!.RootElement.GetProperty("stdinChars").GetInt32());

        // The results contract every remote agent relies on.
        Assert.Equal(
            run.ResultsDirectory,
            run.SpawnedEnvironment!["JOB_RESULTS_DIR"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clean_context_admits_the_process_environment_claude_token_only_when_provisioned(
        bool tokenProvisioned)
    {
        if (NodeMissing()) return;
        const string dummyToken = "dummy-claude-setup-token-for-unit-test";
        using var environment = new EnvironmentVariableScope(
            ProviderAuthEnvironment.ClaudeCodeOAuthToken,
            tokenProvisioned ? dummyToken : null);

        var run = await RunFixtureAsync(Fixture.Load("p1-happy-done.claude.fixture"));

        Assert.NotNull(run.SpawnedEnvironment);
        if (tokenProvisioned)
        {
            Assert.True(
                string.Equals(
                    dummyToken,
                    run.SpawnedEnvironment![ProviderAuthEnvironment.ClaudeCodeOAuthToken],
                    StringComparison.Ordinal),
                "The spawned Claude process did not receive the arranged setup token.");
        }
        else
        {
            Assert.DoesNotContain(
                ProviderAuthEnvironment.ClaudeCodeOAuthToken,
                run.SpawnedEnvironment!.Keys);
        }
    }

    [Fact]
    public async Task Same_task_reuses_its_remote_clean_home_while_other_tasks_stay_isolated()
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load("p1-happy-done.codex.fixture");

        var first = await RunFixtureAsync(fixture, cleanContextKey: "AGT-2525");
        var continued = await RunFixtureAsync(fixture, cleanContextKey: "AGT-2525");
        var otherTask = await RunFixtureAsync(fixture, cleanContextKey: "AGT-2526");

        var firstHome = first.SpawnedEnvironment!["CODEX_HOME"];
        Assert.Equal(firstHome, continued.SpawnedEnvironment!["CODEX_HOME"]);
        Assert.NotEqual(firstHome, otherTask.SpawnedEnvironment!["CODEX_HOME"]);
        Assert.Contains(continued.Shipped, line => line.Text.Contains("clean-context reused", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("before-decision")]
    [InlineData("before-launch")]
    [InlineData("kept")]
    public async Task A_mechanical_round_uses_the_prompt_matching_the_acquired_session(string eviction)
    {
        if (!OperatingSystem.IsLinux() || NodeMissing()) return;
        const string key = "AGT-4349";
        const string session = "019dee65-7a9b-7843-bfd9-06e555fff02b";
        const string fullPrompt = "Complete the card using the recorded delivery and verification plan.";
        var fixture = Fixture.Load("p1-happy-done.codex.fixture");
        var root = Path.Combine(_root, "clean-context");
        var start = new DateTimeOffset(2026, 11, 28, 3, 10, 0, TimeSpan.Zero);
        using var previous = TaskCleanContextStore.Acquire("codex", key, Path.Combine(_root, "user"),
            root, nowUtc: start);
        var home = previous.HomePath;
        File.WriteAllText(Path.Combine(home, $"rollout-{session}.jsonl"), "{}");
        var sweep = new RunnerCleanContexts(root, () => [], _ => { });
        void Evict()
        {
            sweep.Sweep(start.AddDays(TaskCleanContextStore.DefaultRetentionDays + 1), default);
            Assert.False(Directory.Exists(home));
        }

        var options = new RunnerOptions { WorkDir = _root, ServerUrl = "http://test", RunnerId = "runner",
            RunnerName = "runner", Hostname = "host", BackendName = "test", BaseBranch = "main" };
        var origin = RepoRoot();
        var head = await ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], origin);
        Assert.True(head.Success, head.StdErr);
        var sha = head.StdOut.Trim();
        var workspace = new GitWorkspace(options, key, _ => { }, gitRemote: origin, restoredBaseSha: sha);
        Directory.CreateDirectory(workspace.RepoPath);
        var init = await ProcessRunner.RunAsync("git", ["init"], workspace.RepoPath);
        Assert.True(init.Success, init.StdErr);
        var remote = await ProcessRunner.RunAsync("git", ["remote", "add", "origin", origin], workspace.RepoPath);
        Assert.True(remote.Success, remote.StdErr);
        var state = new RunnerStateStore(Path.Combine(_root, "state"));
        var slot = state.Create(key, new RunLeaseInfoDto(key, "runner", "runner", "host", 0, "test",
            "lease", 1, start.UtcDateTime, start.AddMinutes(5).UtcDateTime), workspace.RepoPath) with
        {
            MechanicalDelta = new(sha, "HEAD", sha, [], "recover", "verify"),
            PreviousSession = new("attempt-1", key, "codex", workspace.RepositoryUrl!,
                workspace.RepoPath, workspace.WorkBranch, "HEAD", sha,
                "host|" + home, null, session, "fresh-run", null, false, 0, 100, 20, 0, 120, 60, start.UtcDateTime),
        };
        if (eviction == "before-decision") Evict();
        var decision = await MechanicalSessionContinuation.DecideAsync(slot, workspace, "codex",
            "clean", "host", default, root);
        Assert.Equal(eviction == "before-decision" ? "clean-context-mismatch" : null, decision.Reason);
        Assert.Equal(eviction == "before-decision" ? null : session, decision.SessionId);
        if (eviction == "before-launch") Evict();

        var tokenCeiling = eviction == "before-launch" ? 1L : MechanicalSessionResumePolicy.TokenCeiling;
        var round = await RunFixtureAsync(fixture, prompt: fullPrompt, cleanContextKey: key,
            resumeSessionId: decision.SessionId, workingDirectory: workspace.RepoPath,
            mechanicalResume: decision.DeltaPrompt is null ? null : new(decision.DeltaPrompt, eviction == "before-launch" ? 0 : 30),
            tokenCeiling: decision.SessionId is null ? null : tokenCeiling);
        Assert.True(round.Result.Success);
        Assert.False(round.LaunchFailed);
        Assert.False(round.TimedOut);
        Assert.Contains("[[TASK_DONE]]", round.Result.StdOut);
        var reusedSession = eviction == "kept";
        Assert.Equal(reusedSession, round.SpawnedArgv!.Contains("resume"));
        Assert.Equal(reusedSession, round.SpawnedArgv!.Contains(session));
        var expectedPrompt = reusedSession ? decision.DeltaPrompt! : fullPrompt;
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(expectedPrompt)));
        Assert.Equal(expectedHash, round.Capture!.RootElement.GetProperty("stdinSha256").GetString());
        Assert.Equal(eviction == "before-launch" ? MechanicalContextFallback.FreshSession : MechanicalContextFallback.None,
            round.ContextFallback);
        Assert.True(Directory.Exists(home));
        Assert.Equal(reusedSession, File.Exists(Path.Combine(home, $"rollout-{session}.jsonl")));
    }

    [Fact]
    public async Task A_legacy_mechanical_spec_with_a_missing_session_requests_a_fresh_claim()
    {
        var round = await RunFixtureAsync(Fixture.Load("p1-happy-done.codex.fixture"),
            resumeSessionId: "missing", tokenCeiling: MechanicalSessionResumePolicy.TokenCeiling);

        Assert.Equal(MechanicalContextFallback.RequiresFreshClaim, round.ContextFallback);
        Assert.Null(round.SpawnedArgv);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Follow_up_in_the_same_worktree_resumes_the_Codex_session()
    {
        if (NodeMissing()) return;
        const string sessionId = "019dee65-7a9b-7843-bfd9-06e555fff02b";
        var fixture = Fixture.Load("p1-happy-done.codex.fixture");
        var worktree = Path.Combine(_root, "same-worktree");
        var first = await RunFixtureAsync(fixture, cleanContextKey: "AGT-3970",
            workingDirectory: worktree);
        const string delta = "Resolve the named integration conflict and run the focused checks.";

        var continued = await RunFixtureAsync(fixture, cleanContextKey: "AGT-3970",
            workingDirectory: worktree, resumeSessionId: sessionId, prompt: delta,
            model: "gpt-6-sol", thinkingLevel: "low");

        Assert.False(continued.LaunchFailed);
        Assert.Equal(first.SpawnedEnvironment!["CODEX_HOME"], continued.SpawnedEnvironment!["CODEX_HOME"]);
        var argv = continued.SpawnedArgv!.ToList();
        var resumeIndex = argv.IndexOf("resume");
        Assert.True(argv.IndexOf("exec") >= 0 && argv.IndexOf("exec") < resumeIndex);
        AssertUnattendedCodexArguments(argv);
        Assert.Contains(sessionId, argv.Skip(resumeIndex + 1));
        Assert.Contains(argv, argument => argument.Contains("model_reasoning_effort", StringComparison.Ordinal)
            && argument.Contains("low", StringComparison.Ordinal));
        Assert.Equal(delta.Length, continued.Capture!.RootElement.GetProperty("stdinChars").GetInt32());
    }

    [Fact]
    public async Task Read_only_permission_and_shared_context_from_the_spec_reach_the_argv_and_environment()
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load("p1-happy-done.claude.fixture");
        var run = await RunFixtureAsync(
            fixture,
            permissionMode: "read-only",
            contextMode: "shared");

        Assert.Contains("--permission-mode", run.SpawnedArgv!);
        Assert.Contains("plan", run.SpawnedArgv!);
        Assert.DoesNotContain("--dangerously-skip-permissions", run.SpawnedArgv!);
        // Shared context injects no task-isolated config home. The spawn
        // environment also carries what the test host inherited, so a host that
        // runs inside a Claude session (CLAUDE_CONFIG_DIR set) must see exactly
        // its own value passed through, not a clean-context directory.
        Assert.Equal(
            Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
            run.SpawnedEnvironment!.GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    [Fact]
    public async Task Codex_spec_uses_the_codex_descriptor_with_full_access_sandbox()
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load("p1-happy-done.codex.fixture");
        var run = await RunFixtureAsync(fixture);

        AssertUnattendedCodexArguments(run.SpawnedArgv!);
        Assert.Contains("--experimental-json", run.SpawnedArgv!);
        Assert.Contains("--sandbox", run.SpawnedArgv!);
        Assert.Contains("danger-full-access", run.SpawnedArgv!);
        Assert.Equal("-", run.SpawnedArgv![^1]); // prompt on stdin
        Assert.Equal(fixture.ExitCode, run.Result.ExitCode);
    }

    [Fact]
    public async Task Non_coding_Codex_launch_keeps_its_descriptor_arguments()
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load("p1-happy-done.codex.fixture");
        var run = await RunFixtureAsync(fixture, unattendedCoding: false);

        // Only the clean-home plugin settings precede the descriptor arguments.
        Assert.Equal(["-c", "features.plugins=false", "-c", "features.apps=false"], run.SpawnedArgv!.Take(4));
        Assert.Equal("exec", run.SpawnedArgv![4]);
        Assert.DoesNotContain(run.SpawnedArgv!, arg => arg.StartsWith("developer_instructions=", StringComparison.Ordinal));
        Assert.DoesNotContain("background_terminal_max_timeout=300000", run.SpawnedArgv!);
        Assert.DoesNotContain("approval_policy=\"never\"", run.SpawnedArgv!);
        Assert.DoesNotContain("features.image_generation=false", run.SpawnedArgv!);
        Assert.DoesNotContain("web_search=\"disabled\"", run.SpawnedArgv!);
    }

    [Fact]
    public async Task Shared_context_Codex_launch_keeps_the_native_plugin_settings()
    {
        if (NodeMissing()) return;
        var run = await RunFixtureAsync(Fixture.Load("p1-happy-done.codex.fixture"),
            contextMode: CodingAgentRunner.Model.CliContextModes.Shared, unattendedCoding: false);

        Assert.Equal("exec", run.SpawnedArgv![0]);
        Assert.DoesNotContain("features.plugins=false", run.SpawnedArgv!);
        Assert.DoesNotContain("features.apps=false", run.SpawnedArgv!);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Unattended_Codex_restores_only_the_opted_in_tool_groups(bool image, bool web)
    {
        if (NodeMissing()) return;
        var run = await RunFixtureAsync(Fixture.Load("p1-happy-done.codex.fixture"),
            codexImageEnabled: image, codexWebEnabled: web);

        AssertUnattendedCodexArguments(run.SpawnedArgv!, image, web);
        Assert.Equal(0, run.Result.ExitCode);
    }

    [Theory]
    [InlineData("coding", false, RunWebAccess.NoWeb)]
    [InlineData("research", false, RunWebAccess.NoWeb)]
    [InlineData("coding", true, RunWebAccess.MayChangeFiles)]
    [InlineData("research", true, RunWebAccess.ReadOnly)]
    public async Task Claude_launch_arguments_follow_the_web_access_of_the_card(string mode, bool allowWebAccess, string level)
    {
        if (NodeMissing()) return;
        var run = await RunFixtureAsync(Fixture.Load("p1-happy-done.claude.fixture"),
            webAccess: RunWebAccess.Decide("claude", mode, allowWebAccess));

        var argv = run.SpawnedArgv!.ToList();
        Assert.Contains(("system", $"[runner] web access: {level}"), run.Shipped);
        Assert.Equal(level == RunWebAccess.NoWeb, argv.Contains("--disallowedTools"));
        Assert.Equal(level != RunWebAccess.ReadOnly, argv.Contains("--dangerously-skip-permissions"));
        if (level == RunWebAccess.NoWeb)
            Assert.Equal("WebSearch,WebFetch", argv[argv.IndexOf("--disallowedTools") + 1]);
        if (level == RunWebAccess.ReadOnly)
        {
            Assert.Equal("Read,Grep,Glob,Write,Edit,WebSearch,WebFetch", argv[argv.IndexOf("--tools") + 1]);
            Assert.Equal($"WebSearch,WebFetch,Edit(/{run.ResultsDirectory}/**)", argv[argv.IndexOf("--allowedTools") + 1]);
            Assert.Equal("dontAsk", argv[argv.IndexOf("--permission-mode") + 1]);
            Assert.Equal("", argv[argv.IndexOf("--setting-sources") + 1]);
            Assert.Contains("--strict-mcp-config", argv);
            Assert.DoesNotContain("plan", argv);
        }
        else
        {
            Assert.DoesNotContain("--tools", argv);
            Assert.DoesNotContain("--allowedTools", argv);
        }
        Assert.EndsWith("worktree", run.SpawnedWorkingDirectory);
        Assert.Equal(0, run.Result.ExitCode);
    }

    [Theory]
    [InlineData("coding", false, RunWebAccess.NoWeb)]
    [InlineData("research", false, RunWebAccess.NoWeb)]
    [InlineData("coding", true, RunWebAccess.MayChangeFiles)]
    [InlineData("research", true, RunWebAccess.ReadOnly)]
    public async Task Codex_launch_arguments_follow_the_web_access_of_the_card(string mode, bool allowWebAccess, string level)
    {
        if (NodeMissing()) return;
        var decided = RunWebAccess.Decide("codex", mode, allowWebAccess);
        var run = await RunFixtureAsync(Fixture.Load("p1-happy-done.codex.fixture"),
            codexWebEnabled: decided != RunWebAccess.NoWeb, webAccess: decided);

        var argv = run.SpawnedArgv!.ToList();
        Assert.Contains(("system", $"[runner] web access: {level}"), run.Shipped);
        Assert.Equal(level == RunWebAccess.NoWeb ? 1 : 0, argv.Count(argument => argument == "web_search=\"disabled\""));
        var readOnly = level == RunWebAccess.ReadOnly;
        Assert.Equal(readOnly ? "workspace-write" : "danger-full-access", argv[argv.IndexOf("--sandbox") + 1]);
        Assert.Equal(readOnly, argv.Contains("sandbox_workspace_write.network_access=false"));
        Assert.Equal(readOnly, argv.Contains("sandbox_workspace_write.exclude_slash_tmp=true"));
        Assert.Equal(readOnly, argv.Contains("--ignore-user-config"));
        // Codex may write its working directory, so only the results folder may be one.
        if (readOnly) Assert.Equal(run.ResultsDirectory, run.SpawnedWorkingDirectory);
        else Assert.EndsWith("worktree", run.SpawnedWorkingDirectory);
        Assert.Equal(0, run.Result.ExitCode);
    }

    [Fact]
    public async Task Claude_worker_refuses_to_start_when_the_launch_carries_unexpected_tool_flags()
    {
        if (NodeMissing()) return;
        var started = false;
        var spawner = new CarWorkerExecution.CodingWorkerSpawner("claude", beforeSpawn: _ => started = true,
            unattendedCoding: true, webAccess: RunWebAccess.NoWeb, resultsDirectory: _root);
        var start = new ProcessStartInfo("node");
        foreach (var argument in new[] { "-p", "--dangerously-skip-permissions", "--allowedTools", "WebFetch" })
            start.ArgumentList.Add(argument);

        var error = Assert.Throws<InvalidOperationException>(() => spawner.Spawn(start));

        Assert.Contains("--allowedTools", error.Message);
        Assert.False(started);

        // The level itself is checked too: an unknown one ends as a failed launch with the reason.
        var run = await RunFixtureAsync(Fixture.Load("p1-happy-done.claude.fixture"), webAccess: "web, unknown");
        Assert.Null(run.SpawnedArgv);
        Assert.True(run.LaunchFailed);
        Assert.Contains("cannot be enforced for claude", run.Result.StdErr);
    }

    private static void AssertUnattendedCodexArguments(
        IReadOnlyList<string> argv, bool image = false, bool web = false)
    {
        Assert.Equal("-c", argv[0]);
        Assert.StartsWith("developer_instructions=\"This coding session runs unattended.", argv[1]);
        Assert.Contains("Nobody can be reached while a command runs.", argv[1]);
        Assert.Contains("Waiting for many minutes inside that script is expected.", argv[1]);
        Assert.Contains("Do not use separate sleep, wait, or empty write_stdin calls", argv[1]);
        Assert.Equal("-c", argv[2]);
        Assert.Equal("background_terminal_max_timeout=300000", argv[3]);
        Assert.Equal("-c", argv[4]);
        Assert.Equal("approval_policy=\"never\"", argv[5]);
        var expectedOverrides = new List<string>();
        if (!image) expectedOverrides.AddRange(["-c", "features.image_generation=false"]);
        if (!web) expectedOverrides.AddRange(["-c", "web_search=\"disabled\""]);
        expectedOverrides.AddRange(["-c", "features.plugins=false", "-c", "features.apps=false"]);
        Assert.Equal(expectedOverrides, argv.Skip(6).TakeWhile(arg => arg != "exec"));
        Assert.Equal("exec", argv[6 + expectedOverrides.Count]);
        Assert.DoesNotContain(argv, arg => arg.StartsWith("model_instructions_file=", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Car_production_spawner_distinguishes_sigkill_from_voluntary_exit_137()
    {
        PlatformGate.LinuxOnly("the production signal record uses Bash child wait status");
        const string refusal = "usage limit reached; resets at 2099-09-19T12:40:00Z";
        Directory.CreateDirectory(_root);
        var cliPath = Path.Combine(_root, "fake-claude");
        ExecutableScript.Write(
            cliPath,
            $$"""
              #!/bin/bash
              if [[ "$1" == "--version" ]]; then
                printf '1.0.0\n'
                exit 0
              fi
              printf '%s\n' '{{refusal}}' >&2
              if [[ "$FAKE_TERMINATION" == "sigkill" ]]; then
                exec /bin/kill -KILL $$
              fi
              exit 137
              """);

        async Task<ProcessResult> RunAsync(string mode)
        {
            var workerDirectory = Path.Combine(_root, mode);
            var worktree = Path.Combine(workerDirectory, "worktree");
            var results = Path.Combine(workerDirectory, "results");
            Directory.CreateDirectory(worktree);
            Directory.CreateDirectory(results);
            var spec = new DetachedJobSpec(
                cliPath,
                [],
                worktree,
                "prompt",
                results,
                TimeoutSeconds: 10,
                CliType: "claude",
                ContextMode: "shared",
                RunId: $"car-{mode}");
            var (result, timedOut, launchFailed) = await CarWorkerExecution.RunAsync(
                spec,
                workerDirectory,
                (_, _) => { },
                options => options with
                {
                    ClaudePath = cliPath,
                    EnvironmentOverrides = new Dictionary<string, string>
                    {
                        ["FAKE_TERMINATION"] = mode,
                    },
                },
                cleanContextUserHome: Path.Combine(_root, "user"));
            Assert.False(timedOut);
            Assert.False(launchFailed);
            return result;
        }

        var killed = await RunAsync("sigkill");
        var voluntary = await RunAsync("exit137");
        Assert.Equal(137, killed.ExitCode);
        Assert.Equal(9, killed.Signal);
        Assert.Equal(137, voluntary.ExitCode);
        Assert.Null(voluntary.Signal);

        var probe = new ProviderAuthProbe(
            launcher: (_, _, _) => Task.FromResult(new ProcessResult(0, "Logged in", string.Empty)),
            executableExists: _ => true,
            credentialFreshness: _ => new ProviderCredentialFreshness(
                null,
                null,
                "Credential metadata fixture has no expiry."));
        await probe.RefreshAsync("claude", CancellationToken.None);
        var afterKilled = RemoteTaskRunner.RecordProviderProcessResult(
            probe,
            "claude",
            killed,
            new ExecutionRawFacts(
                "car-sigkill",
                ExecutionAttemptKind.Coding,
                StdErr: killed.StdErr,
                ExitCode: killed.ExitCode,
                Signal: killed.Signal,
                DurableOutputState: DurableOutputState.LocalOnly),
            evidenceId: "car-sigkill");
        Assert.Equal(ProviderAuthProbe.Ready, afterKilled.Status);

        var afterVoluntary = RemoteTaskRunner.RecordProviderProcessResult(
            probe,
            "claude",
            voluntary,
            new ExecutionRawFacts(
                "car-exit-137",
                ExecutionAttemptKind.Coding,
                StdErr: voluntary.StdErr,
                ExitCode: voluntary.ExitCode,
                Signal: voluntary.Signal,
                DurableOutputState: DurableOutputState.LocalOnly),
            evidenceId: "car-exit-137");

        Assert.Equal(ProviderAuthProbe.Limited, afterVoluntary.Status);
        Assert.Equal("car-exit-137", afterVoluntary.EvidenceId);
    }

    [Fact]
    public async Task Car_worker_starts_without_CultureNotFoundException_under_invariant_globalization()
    {
        if (NodeMissing()) return;
        var modeProbe = Assert.Throws<CultureNotFoundException>(
            () => CultureInfo.GetCultureInfo("en-US"));
        Assert.Contains("invariant culture", modeProbe.Message, StringComparison.OrdinalIgnoreCase);

        var exception = await Record.ExceptionAsync(async () =>
        {
            var fixture = Fixture.Load("p1-happy-done.codex.fixture");
            var run = await RunFixtureAsync(fixture);
            Assert.Equal(fixture.ExitCode, run.Result.ExitCode);
        });

        Assert.False(
            exception is CultureNotFoundException,
            $"CAR attempted to construct a named culture in invariant mode: {exception}");
        Assert.Null(exception);
    }

    [Fact]
    public async Task Timeout_produces_the_legacy_result_shape_and_no_surviving_cli_process()
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load("p1-happy-done.claude.fixture");
        var run = await RunFixtureAsync(
            fixture,
            timeoutSeconds: 2,
            extraEnvironment: new Dictionary<string, string> { ["FAKE_CLI_DELAY_MS"] = "30000" });

        Assert.True(run.TimedOut);
        Assert.Equal(124, run.Result.ExitCode);
        Assert.Equal(string.Empty, run.Result.StdOut);
        Assert.Equal("Runner timeout", run.Result.StdErr);
        Assert.Contains(run.Shipped, line => line.Text.Contains("exceeded 2s timeout"));

        Assert.NotNull(run.SpawnedProcess);
        Assert.True(
            run.SpawnedProcess!.WaitForExit(10_000),
            "the fake CLI process must be killed with the timeout, not orphaned");
    }

    [Fact]
    public async Task A_caller_deadline_stops_the_cli_before_the_run_timeout()
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load("p1-happy-done.claude.fixture");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var watch = Stopwatch.StartNew();
        var run = await RunFixtureAsync(
            fixture,
            timeoutSeconds: 120,
            extraEnvironment: new Dictionary<string, string> { ["FAKE_CLI_DELAY_MS"] = "60000" },
            stopToken: deadline.Token);

        Assert.True(run.TimedOut);
        Assert.Equal("Runner timeout", run.Result.StdErr);
        Assert.Contains(run.Shipped, line => line.Text.Contains("caller deadline expired"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30),
            $"the caller deadline must stop the CLI, not the 120s run timeout ({watch.Elapsed})");
        Assert.NotNull(run.SpawnedProcess);
        Assert.True(
            run.SpawnedProcess!.WaitForExit(10_000),
            "the fake CLI process must be killed with the caller deadline, not orphaned");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [Trait("Measurement", "true")]
    public async Task Provider_host_flight_deadline_stops_car_cli_and_releases_lock()
    {
        if (NodeMissing()) return;
        var worker = Path.Combine(_root, "provider-flight-worker");
        var workspace = Path.Combine(worker, "worktree");
        var results = Path.Combine(worker, "results");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(results);
        var lockPath = Path.Combine(_root, ".provider-real-probe.lock");
        var spawner = new FixtureSpawner(Fixture.Load("p1-happy-done.claude.fixture").Path);
        var spec = new DetachedJobSpec(
            "unused-by-the-car-engine", [], workspace, "Reply with OK.", results,
            TimeoutSeconds: 120, CliType: "claude", RunId: "provider-flight-car");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProviderRealRequestHostFlight.RunAsync(
                lockPath,
                stop => CarWorkerExecution.RunAsync(
                    spec, worker, (_, _) => { },
                    options => options with
                    {
                        ClaudePath = "node",
                        Spawner = spawner,
                        EnvironmentOverrides = new Dictionary<string, string>
                        {
                            ["FAKE_CLI_DELAY_MS"] = "60000",
                        },
                    },
                    cleanContextRoot: Path.Combine(_root, "clean-context"),
                    cleanContextUserHome: Path.Combine(_root, "user"),
                    stopToken: stop),
                deadline.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5),
            $"the caller must return near its 1s deadline ({watch.Elapsed})");
        Assert.NotNull(spawner.Spawned);
        Assert.True(spawner.Spawned!.WaitForExit(10_000),
            "the CAR CLI must exit after the caller deadline");

        var acquireWatch = Stopwatch.StartNew();
        ProcessResult second;
        do
        {
            second = await ProviderRealRequestHostFlight.RunAsync(
                lockPath,
                _ => Task.FromResult((new ProcessResult(0, "OK", ""), false, false)),
                CancellationToken.None);
            if (second.StdErr != ProviderRealRequestHostFlight.InProgress) break;
            await Task.Delay(20);
        } while (acquireWatch.Elapsed < TimeSpan.FromSeconds(35));
        Assert.Equal(0, second.ExitCode);
    }

    [Fact]
    public async Task Claude_device_login_candidate_reaches_a_real_request_child_before_acceptance()
    {
        if (OperatingSystem.IsWindows() || NodeMissing()) return;
        Directory.CreateDirectory(_root);
        var candidate = "sk-ant-" + new string('c', 32);
        var previous = Environment.GetEnvironmentVariable(ProviderAuthEnvironment.ClaudeCodeOAuthToken);
        var cli = Path.Combine(_root, "fake-claude-login");
        ExecutableScript.Write(cli,
            $"#!/bin/sh\nprintf '%s\\n' 'https://claude.ai/oauth/authorize' '{candidate}'\n");
        var worker = Path.Combine(_root, "candidate-worker");
        var workspace = Path.Combine(worker, "worktree");
        var results = Path.Combine(worker, "results");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(results);
        var spawner = new FixtureSpawner(Fixture.Load("p1-happy-done.claude.fixture").Path);
        var realRequests = 0;
        var probe = new ProviderAuthProbe();
        probe.UseRealRequest(async (_, _, ct) =>
        {
            realRequests++;
            var (result, _, _) = await CarWorkerExecution.RunAsync(
                new DetachedJobSpec("node", [], workspace, "Reply with OK.", results,
                    TimeoutSeconds: 20, CliType: "claude", RunId: "candidate-real-request"),
                worker, (_, _) => { },
                options => options with { ClaudePath = "node", Spawner = spawner },
                cleanContextRoot: Path.Combine(_root, "clean-context"),
                cleanContextUserHome: Path.Combine(_root, "user"), stopToken: ct);
            return result;
        }, null!);
        try
        {
            Environment.SetEnvironmentVariable(ProviderAuthEnvironment.ClaudeCodeOAuthToken, "previous-token");
            var store = DeviceLoginExecutor.ClaudeTokenPath(_root);
            var result = await new DeviceLoginExecutor(cli, store, provider: "claude", authProbe: probe)
                .RunAsync((_, _) => Task.CompletedTask, CancellationToken.None);
            Assert.Equal("completed", result.Result);
            Assert.Equal(1, realRequests);
            Assert.NotNull(spawner.Spawned);
            Assert.Equal(candidate, spawner.Environment?[ProviderAuthEnvironment.ClaudeCodeOAuthToken]);
            Assert.Equal(candidate, (await File.ReadAllTextAsync(store)).Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProviderAuthEnvironment.ClaudeCodeOAuthToken, previous);
        }
    }

    [Fact]
    public async Task Launch_failure_is_preserved_as_an_explicit_pre_agent_fact()
    {
        var workerDirectory = Path.Combine(_root, "launch-failure");
        var workingDirectory = Path.Combine(workerDirectory, "worktree");
        var resultsDirectory = Path.Combine(workerDirectory, "results");
        Directory.CreateDirectory(workingDirectory);
        Directory.CreateDirectory(resultsDirectory);
        var shipped = new List<(string Stream, string Text)>();
        var spec = new DetachedJobSpec(
            FileName: "missing-cli",
            Arguments: [],
            WorkingDirectory: workingDirectory,
            Prompt: "prompt",
            ResultsDirectory: resultsDirectory,
            TimeoutSeconds: 30,
            CliType: "claude",
            RunId: "car-launch-failure");

        var (result, timedOut, launchFailed) = await CarWorkerExecution.RunAsync(
            spec,
            workerDirectory,
            (stream, text) => shipped.Add((stream, text)),
            options => options with
            {
                ClaudePath = Path.Combine(_root, "missing-cli"),
            },
            cleanContextRoot: Path.Combine(_root, "clean-context"),
            cleanContextUserHome: Path.Combine(_root, "user"));

        Assert.Equal(125, result.ExitCode);
        Assert.False(timedOut);
        Assert.True(
            launchFailed,
            $"Expected a launch failure. stdout={result.StdOut}; stderr={result.StdErr}; " +
            $"events={string.Join(" | ", shipped.Select(line => $"{line.Stream}:{line.Text}"))}");
        Assert.Contains(shipped, line =>
            line.Text.Contains("failed to start claude", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_typed_event_trace_is_written_and_ends_with_RunEnded()
    {
        if (NodeMissing()) return;
        var fixture = Fixture.Load("p1-happy-done.claude.fixture");
        var run = await RunFixtureAsync(fixture);

        var eventsPath = Path.Combine(run.WorkerDirectory, "events.jsonl");
        Assert.True(File.Exists(eventsPath));
        var lines = File.ReadAllLines(eventsPath).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        Assert.NotEmpty(lines);
        using var last = JsonDocument.Parse(lines[^1]);
        Assert.Equal("RunEnded", last.RootElement.GetProperty("type").GetString());
        Assert.Contains(lines, line => line.Contains("\"type\":\"TurnCompleted\""));
    }

    [Theory]
    [InlineData("claude/2.1.202/p23-unknown-frame.claude.fixture", "future.protocol.frame")]
    [InlineData("codex/0.144.1/p23-unknown-frame.codex.fixture", "item.completed/future_widget")]
    public async Task Unknown_frames_emit_scrubbed_typed_drift_telemetry_without_changing_the_outcome(
        string fixtureName,
        string expectedFrameType)
    {
        if (NodeMissing()) return;
        var run = await RunFixtureAsync(Fixture.Load(fixtureName));

        var markerLine = Assert.Single(run.Shipped, line =>
            line.Stream == "system"
            && line.Text.StartsWith(ProtocolNoveltyTelemetry.MarkerPrefix, StringComparison.Ordinal));
        Assert.True(ProtocolNoveltyTelemetry.TryParseMarker(markerLine.Text, out var telemetry));
        Assert.Equal(expectedFrameType, telemetry.FrameType);
        Assert.Equal(1, telemetry.Occurrence);
        Assert.Equal(1, telemetry.TotalUnknownFrames);
        Assert.DoesNotContain("must-not-leave-worker", markerLine.Text, StringComparison.Ordinal);
        Assert.Equal(
            ExecutionOutcomeKind.SuccessfulCompletion,
            Classify(run.Result.StdOut, run.Result.StdErr, run.Result.ExitCode).Outcome);

        Assert.Equal(
            LifecycleEventKinds.ProtocolUnknownFrame,
            TaskServerClient.ClassifyV1Event(
                new CliOutputLine(DateTime.UtcNow, markerLine.Stream, markerLine.Text)));
    }

    // ── harness ─────────────────────────────────────────────────────────

    private sealed record FixtureRun(
        ProcessResult Result,
        bool TimedOut,
        bool LaunchFailed,
        string WorkerDirectory,
        string ResultsDirectory,
        IReadOnlyList<(string Stream, string Text)> ShippedRaw,
        IReadOnlyList<string>? SpawnedArgv,
        string? SpawnedWorkingDirectory,
        IReadOnlyDictionary<string, string>? SpawnedEnvironment,
        Process? SpawnedProcess,
        JsonDocument? Capture,
        MechanicalContextFallback ContextFallback)
    {
        public IReadOnlyList<(string Stream, string Text)> Shipped => ShippedRaw;
    }

    private async Task<FixtureRun> RunFixtureAsync(
        Fixture fixture,
        string prompt = "do the recorded thing",
        string? permissionMode = null,
        string? contextMode = null,
        int timeoutSeconds = 120,
        IReadOnlyDictionary<string, string>? extraEnvironment = null,
        string? cleanContextKey = null,
        CancellationToken stopToken = default,
        string? model = null, string? thinkingLevel = null,
        string? resumeSessionId = null, string? workingDirectory = null,
        bool unattendedCoding = true,
        DetachedMechanicalResume? mechanicalResume = null, long? tokenCeiling = null,
        bool codexImageEnabled = false, bool codexWebEnabled = false, string? webAccess = null)
    {
        var workerDirectory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        workingDirectory ??= Path.Combine(workerDirectory, "worktree");
        var resultsDirectory = Path.Combine(workerDirectory, "results");
        Directory.CreateDirectory(workingDirectory);
        Directory.CreateDirectory(resultsDirectory);
        var capturePath = Path.Combine(workerDirectory, "capture.json");

        var spec = new DetachedJobSpec(
            FileName: "unused-by-the-car-engine",
            Arguments: [],
            WorkingDirectory: workingDirectory,
            Prompt: prompt,
            ResultsDirectory: resultsDirectory,
            TimeoutSeconds: timeoutSeconds,
            CliType: fixture.Cli,
            Model: model, ThinkingLevel: thinkingLevel,
            PermissionMode: permissionMode,
            ContextMode: contextMode,
            RunId: $"car-parity-{Guid.NewGuid():N}",
            ResumeSessionId: resumeSessionId,
            CleanContextKey: cleanContextKey,
            TokenCeiling: tokenCeiling,
            MechanicalResume: mechanicalResume,
            CodexImageEnabled: codexImageEnabled,
            CodexWebEnabled: codexWebEnabled,
            WebAccess: webAccess);

        var spawner = new FixtureSpawner(fixture.Path);
        var shipped = new List<(string, string)>();
        var environment = new Dictionary<string, string> { ["FAKE_CLI_CAPTURE"] = capturePath };
        if (extraEnvironment is not null)
            foreach (var kv in extraEnvironment) environment[kv.Key] = kv.Value;

        var contextFallback = MechanicalContextFallback.None;
        var (result, timedOut, launchFailed) = await CarWorkerExecution.RunAsync(
            spec,
            workerDirectory,
            (stream, text) => { lock (shipped) shipped.Add((stream, text)); },
            options => options with
            {
                // node --version satisfies the claude pre-spawn health probe; the
                // spawner then replaces the launch with the fixture replay.
                ClaudePath = "node",
                CodexPath = "node",
                Spawner = spawner,
                EnvironmentOverrides = environment,
            },
            cleanContextRoot: Path.Combine(_root, "clean-context"),
            stopToken: stopToken,
            unattendedCoding: unattendedCoding,
            cleanContextUserHome: Path.Combine(_root, "user"),
            onContextFallback: fallback => contextFallback = fallback);

        JsonDocument? capture = null;
        if (File.Exists(capturePath))
            capture = JsonDocument.Parse(await File.ReadAllTextAsync(capturePath));

        return new FixtureRun(
            result,
            timedOut,
            launchFailed,
            workerDirectory,
            resultsDirectory,
            shipped,
            spawner.Argv,
            spawner.WorkingDirectory,
            spawner.Environment,
            spawner.Spawned,
            capture,
            contextFallback);
    }

    /// <summary>
    /// Records the fully prepared production launch (argv, environment) and then
    /// starts <c>node fake-cli.mjs &lt;fixture&gt;</c> in its place - the
    /// injection seam the migration plan calls V1.
    /// </summary>
    private sealed class FixtureSpawner(string fixturePath, Func<ProcessStartInfo, string>? selectFixture = null) : ICliProcessSpawner
    {
        public IReadOnlyList<string>? Argv { get; private set; }
        public string? WorkingDirectory { get; private set; }
        public IReadOnlyDictionary<string, string>? Environment { get; private set; }
        public Process? Spawned { get; private set; }

        public CliSpawn Spawn(ProcessStartInfo startInfo)
        {
            Argv = startInfo.ArgumentList.ToList();
            WorkingDirectory = startInfo.WorkingDirectory;
            Environment = startInfo.Environment
                .Where(kv => kv.Value is not null)
                .ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.OrdinalIgnoreCase);

            startInfo.FileName = "node";
            startInfo.ArgumentList.Clear();
            startInfo.ArgumentList.Add(FakeCliPath());
            startInfo.ArgumentList.Add(selectFixture?.Invoke(startInfo) ?? fixturePath);

            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.Start();
            Spawned = process;
            return new CliSpawn(
                process,
                startInfo.RedirectStandardInput ? process.StandardInput.BaseStream : Stream.Null,
                process.StandardOutput,
                process.StandardError);
        }
    }

    private static ExecutionOutcomeDecision Classify(string stdOut, string stdErr, int exitCode)
    {
        var provider = ProviderOutputEvidenceExtractor.Extract(stdOut);
        return ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(
            "attempt-car-parity",
            ExecutionAttemptKind.Coding,
            provider.TerminalEvent,
            provider.FinalAssistantOutput,
            stdOut,
            stdErr,
            exitCode,
            Signal: null,
            SessionState: string.IsNullOrWhiteSpace(provider.SessionId)
                ? ExecutionSessionState.Unsupported
                : ExecutionSessionState.Active,
            SessionId: provider.SessionId,
            DurableOutputState: DurableOutputState.LocalOnly,
            DurableOutputReference: "/srv/agent-host/worktrees/AGT-2370"));
    }

    /// <summary>Trailing-newline-insensitive comparison: the bounded buffer re-adds one per line.</summary>
    private static string Normalize(string text) => text.Replace("\r\n", "\n").TrimEnd('\n');

    private static bool NodeMissing()
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo
            {
                FileName = "node",
                ArgumentList = { "--version" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (probe is null) return true;
            probe.WaitForExit(8000);
            return probe.ExitCode != 0;
        }
        catch
        {
            return true;
        }
    }

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _original;

        public EnvironmentVariableScope(string name, string? value)
        {
            _name = name;
            _original = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _original);
    }

    private sealed record Fixture(
        string Path,
        string Scenario,
        string Cli,
        string Form,
        int ExitCode,
        string StdOut,
        string StdErr)
    {
        public static Fixture Load(string name)
        {
            var path = CliCaptureFixtureLocator.Resolve(RepoRoot(), name);
            Assert.True(File.Exists(path), $"fixture not found: {path}");

            JsonElement meta = default;
            var seenMeta = false;
            var stdout = new List<string>();
            var stderr = new List<string>();
            foreach (var line in File.ReadAllText(path).Replace("\r\n", "\n").Split('\n'))
            {
                if (line.Length == 0) continue;
                if (line.StartsWith("#!", StringComparison.Ordinal))
                {
                    meta = JsonDocument.Parse(line[2..].Trim()).RootElement.Clone();
                    seenMeta = true;
                    continue;
                }
                if (line.StartsWith('#')) continue;
                Assert.True(seenMeta, $"fixture {name} does not open with a '#!' metadata line");
                if (line.StartsWith("@delay ", StringComparison.Ordinal)) continue;
                if (line.StartsWith("!stderr ", StringComparison.Ordinal)) { stderr.Add(line[8..]); continue; }
                stdout.Add(line);
            }

            return new Fixture(
                path,
                meta.GetProperty("scenario").GetString()!,
                meta.GetProperty("cli").GetString()!,
                meta.GetProperty("form").GetString()!,
                meta.TryGetProperty("exitCode", out var exit) ? exit.GetInt32() : 0,
                string.Join('\n', stdout),
                string.Join('\n', stderr));
        }
    }

    private static string FakeCliPath()
        => Path.Combine(RepoRoot(), "testdata", "cli-fixtures", "fake-cli.mjs");

    private static string RepoRoot([CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(sourceFile), AppContext.BaseDirectory })
        {
            var current = start;
            while (!string.IsNullOrEmpty(current))
            {
                if (File.Exists(Path.Combine(current, "agent-taskboard.sln"))) return current;
                current = Path.GetDirectoryName(current);
            }
        }

        throw new InvalidOperationException(
            "agent-taskboard.sln not found above the CAR parity test source file or the test base directory.");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch { /* a killed fake CLI may still be unwinding */ }
    }
}
