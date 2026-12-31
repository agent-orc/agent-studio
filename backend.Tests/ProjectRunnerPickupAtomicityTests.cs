using System.Diagnostics;
using System.Text.Json;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using AgentStudio.TestSupport;
using AgentStudio.TaskServer.Contracts;
using Xunit;
using EffortDial = TokenEconomy.EffortDial;
using DialCli = TokenEconomy.DialCli;

namespace AgentStudio.Tests;

public sealed class ProjectRunnerPickupAtomicityTests : IAsyncLifetime
{
    private const string ProjectName = "demo";
    // One limit for every wait. A wait ends as soon as the state is reached, so only a failure takes this long.
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(60);
    private readonly string _workspaceRoot;
    private readonly string _watchPath;
    private ProjectRunner? _runner;

    public ProjectRunnerPickupAtomicityTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), "atp-pickup-atomicity-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspaceRoot, "projects", ProjectName);
        Directory.CreateDirectory(_workspaceRoot);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_watchPath, state));
        InitializeGitRepository();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        try
        {
            // OnFinished schedules post-processing that can still move the card and remove its worktree.
            if (_runner is not null) await WaitUntilAsync(() => !_runner.HasPendingCardWork);
        }
        finally
        {
            // Git marks its objects read-only on Windows.
            Assert.True(TestTempRoot.TryDelete(_workspaceRoot), $"Failed to remove {_workspaceRoot}");
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stylesheet_delivery_adds_one_same_session_turn_before_review()
    {
        const string job = "skill-extension";
        const string session = "cba0721e-3bec-4d09-8f25-71886ee2ce10";
        WriteJob(TaskStates.Ready, job);
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Ready, job, "prompt.md"),
            "Update backend/Tasks/Delivery.cs and verify the result.");
        var launches = new System.Collections.Concurrent.ConcurrentQueue<(string Prompt, string? Session, bool Resume)>();
        var cli = new ImmediateFinishCliService(finishedStatus: RunStatuses.Completed)
        {
            CapturedSession = session,
            BeforeFinish = (prompt, cwd, inputSession, resume) =>
            {
                launches.Enqueue((prompt, inputSession, resume));
                if (resume) return;
                var frontend = Directory.CreateDirectory(Path.Combine(cwd, "frontend", "src"));
                File.WriteAllText(Path.Combine(frontend.FullName, "delivery.scss"), ".delivery { display: grid; }");
            },
        };
        cli.AllowStartReturn.TrySetResult();
        var enrichment = new PromptEnrichmentService(TokenTestServices.Pricing(),
            NullLogger<PromptEnrichmentService>.Instance);
        var runner = BuildRunner(cli, promptEnrichment: enrichment);

        var outcome = await runner.StartJobManualAsync(job, CancellationToken.None);
        Assert.NotNull(outcome.Execution);
        using var deadline = new CancellationTokenSource(WaitLimit);
        // The execution slot is released before finalization moves the job to review.
        var reviewFolder = Path.Combine(_watchPath, TaskStates.AutoReview, job);
        while (!Directory.Exists(reviewFolder) || runner.HasPendingCardWork)
            await Task.Delay(20, deadline.Token);

        var revisionPath = Directory.EnumerateFiles(reviewFolder, "skill-selection-*-r2.json", SearchOption.AllDirectories)
            .Single();
        var turns = launches.ToArray();
        Assert.Equal(2, turns.Length);
        Assert.Contains("TASKBOARD-SKILL-STUDIO-DOTNET", turns[0].Prompt);
        Assert.DoesNotContain("TASKBOARD-SKILL-STUDIO-ANGULAR", turns[0].Prompt);
        Assert.Equal(session, turns[1].Session);
        Assert.True(turns[1].Resume);
        Assert.Contains("Check the current task diff", turns[1].Prompt);
        Assert.Contains("TASKBOARD-SKILL-STUDIO-ANGULAR", turns[1].Prompt);
        Assert.Contains("TASKBOARD-SKILL-STUDIO-DESIGN", turns[1].Prompt);
        using var revision = JsonDocument.Parse(File.ReadAllText(revisionPath));
        Assert.Equal(2, revision.RootElement.GetProperty("revision").GetInt32());
        var candidates = revision.RootElement.GetProperty("candidates").EnumerateArray().ToArray();
        Assert.Equal(new[]
        {
            ("studio/angular", "extension"),
            ("studio/design", "extension"),
            ("studio/dotnet", "included"),
        }, candidates.Select(candidate => (SkillId: candidate.GetProperty("skillId").GetString(),
                Reason: candidate.GetProperty("reason").GetString()))
            .OrderBy(candidate => candidate.SkillId, StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Extension_that_changes_a_stylesheet_gets_a_second_same_session_turn()
    {
        const string job = "skill-second-extension";
        const string session = "cba0721e-3bec-4d09-8f25-71886ee2ce10";
        WriteJob(TaskStates.Ready, job);
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Ready, job, "prompt.md"), "Finish the requested work.");
        var launches = new System.Collections.Concurrent.ConcurrentQueue<(string Prompt, string? Session)>();
        var cli = new ImmediateFinishCliService(finishedStatus: RunStatuses.Completed)
        {
            CapturedSession = session,
            BeforeFinish = (prompt, cwd, inputSession, _) =>
            {
                launches.Enqueue((prompt, inputSession));
                var file = launches.Count switch
                {
                    1 => Path.Combine(cwd, "backend", "Delivery.cs"),
                    2 => Path.Combine(cwd, "frontend", "src", "delivery.scss"),
                    _ => null,
                };
                if (file is null) return;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, "// changed");
            },
        };
        cli.AllowStartReturn.TrySetResult();
        var runner = BuildRunner(cli, promptEnrichment: new PromptEnrichmentService(TokenTestServices.Pricing(),
            NullLogger<PromptEnrichmentService>.Instance));

        var outcome = await runner.StartJobManualAsync(job, CancellationToken.None);
        Assert.NotNull(outcome.Execution);
        using var deadline = new CancellationTokenSource(WaitLimit);
        while (launches.IsEmpty || runner.HasPendingCardWork) await Task.Delay(20, deadline.Token);

        var turns = launches.ToArray();
        Assert.Equal(3, turns.Length);
        Assert.Contains("TASKBOARD-SKILL-STUDIO-DOTNET", turns[1].Prompt);
        Assert.Contains("TASKBOARD-SKILL-STUDIO-DESIGN", turns[2].Prompt);
        Assert.DoesNotContain("TASKBOARD-SKILL-STUDIO-DOTNET", turns[2].Prompt);
        Assert.Equal([session, session], turns.Skip(1).Select(turn => turn.Session));
        var receipts = Directory.EnumerateFiles(_watchPath, "skill-selection-*.json", SearchOption.AllDirectories)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).Select(name => name![^7..^5]);
        Assert.Equal(["r1", "r2", "r3"], receipts);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fast_forwarded_frontend_files_extend_the_run_only_when_it_changed_one_itself(bool ownFrontendChange)
    {
        const string job = "skill-fast-forward";
        const string foreign = "frontend/src/foreign.scss";
        // The integration branch the worktree knows is one commit ahead of the run base.
        RunGit("checkout", "-q", "-b", "newer");
        Directory.CreateDirectory(Path.Combine(_watchPath, "frontend", "src"));
        File.WriteAllText(Path.Combine(_watchPath, foreign), ".foreign { display: grid; }");
        RunGit("add", foreign);
        RunGit("commit", "-q", "-m", "foreign card");
        RunGit("update-ref", "refs/remotes/origin/develop", "newer");
        RunGit("checkout", "-q", "develop");
        WriteJob(TaskStates.Ready, job);
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Ready, job, "prompt.md"),
            "Update backend/Tasks/Delivery.cs and verify the result.");
        var prompts = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var fastForwarded = false;
        var cli = new ImmediateFinishCliService(finishedStatus: RunStatuses.Completed)
        {
            CapturedSession = "5b0f1c52-8f0e-4b0c-9f0e-0d6f3c1f7a11",
            BeforeFinish = (prompt, cwd, _, resume) =>
            {
                prompts.Enqueue(prompt);
                if (resume) return;
                RunGit("-C", cwd, "merge", "-q", "--ff-only", "refs/remotes/origin/develop");
                fastForwarded = File.Exists(Path.Combine(cwd, foreign));
                Directory.CreateDirectory(Path.Combine(cwd, "backend"));
                File.WriteAllText(Path.Combine(cwd, "backend", "Delivery.cs"), "// own");
                if (ownFrontendChange) File.WriteAllText(Path.Combine(cwd, foreign), ".own { display: grid; }");
            },
        };
        cli.AllowStartReturn.TrySetResult();
        var runner = BuildRunner(cli, promptEnrichment: new PromptEnrichmentService(TokenTestServices.Pricing(),
            NullLogger<PromptEnrichmentService>.Instance));

        var outcome = await runner.StartJobManualAsync(job, CancellationToken.None);
        Assert.NotNull(outcome.Execution);
        using var deadline = new CancellationTokenSource(WaitLimit);
        while (prompts.IsEmpty || runner.HasPendingCardWork)
            await Task.Delay(20, deadline.Token);

        Assert.True(fastForwarded);
        Assert.Equal(ownFrontendChange ? 2 : 1, prompts.Count);
        Assert.Equal(ownFrontendChange, prompts.Last().Contains("TASKBOARD-SKILL-STUDIO-ANGULAR", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("manual", TaskModes.Coding)]
    [InlineData("continue", TaskModes.Coding)]
    [InlineData("auto", TaskModes.Coding)]
    [InlineData("manual", TaskModes.Concept)]
    public async Task DefaultAdmission_RejectsCodingBeforePreparationOrLaneMutation(string entryPoint, string taskMode)
    {
        WritePreparationContract();
        WriteJob(TaskStates.Ready, "remote-only");
        var taskPath = Path.Combine(_watchPath, TaskStates.Ready, "remote-only", "task.json");
        var task = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(taskPath))!;
        task["mode"] = taskMode;
        File.WriteAllText(taskPath, task.ToJsonString());
        var cli = new FailingCliService();
        var logger = new CapturingLogger<ProjectRunner>();
        TaskScannerService? scanner = null;
        var runner = BuildRunner(cli, logger: logger, allowLocalCoding: false,
            scannerObserver: observed => scanner = observed);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, "remote-only");
        var originalTask = File.ReadAllText(Path.Combine(readyFolder, "task.json"));

        if (entryPoint == "auto")
        {
            runner.SetMode("auto-continuous");
            await runner.TickAsync(CancellationToken.None);
            await runner.TickAsync(CancellationToken.None);
            Assert.Contains("local agent execution is disabled", runner.GetStatus().LastPickReason);
            Assert.Single(logger.Entries.Where(entry => entry.Any(item =>
                item.Key == "{OriginalFormat}"
                && item.Value?.ToString()?.Contains("auto-pickup-rejected", StringComparison.Ordinal) == true)));

            var reentered = System.Text.Json.Nodes.JsonNode.Parse(originalTask)!;
            // Derived from the scanned lane entry so the re-entry stays clock-independent.
            var firstEntry = scanner!.FindJob("remote-only")!.EnteredLaneAt;
            reentered["enteredLaneAt"] = firstEntry.ToUniversalTime().AddMinutes(1).ToString("O");
            originalTask = reentered.ToJsonString();
            File.WriteAllText(taskPath, originalTask);
            scanner!.InvalidateCache();
            await runner.TickAsync(CancellationToken.None);
            Assert.Equal(2, logger.Entries.Count(entry => entry.Any(item =>
                item.Key == "{OriginalFormat}"
                && item.Value?.ToString()?.Contains("auto-pickup-rejected", StringComparison.Ordinal) == true)));
        }
        else
        {
            var outcome = entryPoint == "manual"
                ? await runner.StartJobManualAsync("remote-only", CancellationToken.None)
                : await runner.ContinueJobAsync("remote-only", "continue", null, CancellationToken.None);
            Assert.Equal(RunRejectReason.RemoteExecutionRequired, outcome.Rejection?.Reason);
            Assert.Contains(RemoteExecutionRequirement.Code, outcome.Rejection!.Message);
        }

        Assert.False(cli.StartCalled);
        Assert.True(Directory.Exists(readyFolder));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "remote-only")));
        Assert.Equal(originalTask, File.ReadAllText(Path.Combine(readyFolder, "task.json")));
        Assert.False(File.Exists(Path.Combine(readyFolder, PickupLockFile.LockFileName)));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, ".git", "worktrees")));
        Assert.Equal(0, runner.GetStatus().OccupiedSlots);
    }

    [Theory]
    [InlineData(TaskModes.Planning, "manual")]
    [InlineData(TaskModes.Research, "continue")]
    [InlineData(TaskModes.Research, "auto")]
    public async Task NetworkedAdmission_RejectsReadOnlyModesEvenWhenLocalCodingPolicyAllowsThem(
        string mode, string entryPoint)
    {
        WritePreparationContract();
        WriteJob(TaskStates.Ready, "remote-only");
        var taskPath = Path.Combine(_watchPath, TaskStates.Ready, "remote-only", "task.json");
        var task = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(taskPath))!;
        task["mode"] = mode;
        File.WriteAllText(taskPath, task.ToJsonString());
        var cli = new FailingCliService();
        var runner = BuildRunner(cli, networked: true);

        if (entryPoint == "auto")
        {
            runner.SetMode("auto-continuous");
            await runner.TickAsync(CancellationToken.None);
            Assert.Contains("local agent execution is disabled", runner.GetStatus().LastPickReason);
        }
        else
        {
            var outcome = entryPoint == "manual"
                ? await runner.StartJobManualAsync("remote-only", CancellationToken.None)
                : await runner.ContinueJobAsync("remote-only", "continue", null, CancellationToken.None);
            Assert.Equal(RunRejectReason.RemoteExecutionRequired, outcome.Rejection?.Reason);
        }
        Assert.False(cli.StartCalled);
        Assert.True(File.Exists(taskPath));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("continue")]
    public async Task NetworkedDirectRun_UsesRemotePlacementWithoutStartingHostCli(string entryPoint)
    {
        WritePreparationContract();
        WriteJob(TaskStates.Ready, "remote-only");
        var cli = new FailingCliService();
        var runner = BuildRunner(cli, networked: true, executionRunner: "agent-runner-01");

        var outcome = entryPoint == "manual"
            ? await runner.StartJobManualAsync("remote-only", CancellationToken.None)
            : await runner.ContinueJobAsync("remote-only", "continue", null, CancellationToken.None);

        Assert.Equal(RunRejectReason.RemoteExecutionRequired, outcome.Rejection?.Reason);
        Assert.Contains("dispatch its agent run to that runner", outcome.Rejection!.Message);
        Assert.False(cli.StartCalled);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task ConcurrentStarts_LateModelAdmissionCannotTakeAnOccupiedSlot()
    {
        WriteJob(TaskStates.Ready, "slow", model: "claude-opus-5-5", modelExplicit: true);
        WriteJob(TaskStates.Ready, "fast");
        var catalog = new TaskCompletionSource<CliModelCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = new List<string>();
        var cli = new ImmediateFinishCliService(finishImmediately: false)
        {
            Catalogue = catalog.Task,
            OnLaunch = (id, _) => launches.Add(id),
        };
        var runner = BuildRunner(cli);
        Assert.Equal(1, runner.GetStatus().MaxParallelism);

        var slow = runner.StartJobManualAsync("slow", CancellationToken.None);
        Assert.False(slow.IsCompleted);
        try
        {
            var fast = await runner.StartJobManualAsync("fast", CancellationToken.None);
            Assert.NotNull(fast.Execution);
            catalog.SetResult(ClaudeModelDiscovery.FallbackCatalog(includeVersionGated: true));
            var late = await slow.WaitAsync(WaitLimit);

            Assert.Equal(RunRejectReason.ProjectBusy, late.Rejection?.Reason);
            Assert.Equal(["fast"], launches);
            Assert.Equal(1, runner.ActiveRunCount);
            Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "slow")));
        }
        finally
        {
            catalog.TrySetCanceled();
            if (cli.HasHeldRun) cli.CompleteHeldRun();
        }
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task AutoPickup_CardReturnedToPreparationDuringSelectionStaysThere()
    {
        const string slug = "lane-change";
        WriteJob(TaskStates.Ready, slug);
        TaskScannerService? scanner = null;
        var cli = new FailingCliService();
        var selection = new FloorInspectingSelection
        {
            OnFirstSelection = () =>
            {
                var states = new TaskStateMachine(scanner!, NullLogger<TaskStateMachine>.Instance);
                var move = states.MoveJob(slug, TaskStates.Preparation, _watchPath);
                Assert.Equal(MoveJobStatus.Success, move.Status);
            },
        };
        var runner = BuildRunner(cli, scannerObserver: value => scanner = value, modelSelection: selection);
        runner.SetMode("auto-continuous");

        await runner.TickAsync(CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Preparation, slug)));
        Assert.False(cli.StartCalled);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task AutoPickup_RefusedClaimRestoresQueuedFollowUp()
    {
        const string slug = "claim-refused";
        WriteJob(TaskStates.Ready, slug);
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        var queued = Path.Combine(folder, "pending-intent.json");
        var saved = JsonSerializer.Serialize(new PendingIntent
        {
            Prompt = "Keep the approved branch.",
            Mode = ContinueModes.Steer,
            SavedAt = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc),
            SavedReason = FollowUpQueueReasons.ProjectBusy,
        });
        File.WriteAllText(queued, saved);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance);
        var local = new LocalRunClaimAdapter(leases,
            new RunnerIdentity("local-runner", "local", "host", "backend", "token", "1"), NullLogger.Instance);
        TaskScannerService? scanner = null;
        var cli = new FailingCliService();
        var runner = BuildRunner(cli, localRunClaims: local, scannerObserver: value => scanner = value);
        var key = TaskIdentity.AuthorityKey(scanner!.FindJob(slug)!);
        Assert.True(leases.TryAcquire(new RunLeaseAcquireRequest(key, "other", "other", "host", 1, "stable")).Granted);
        runner.SetMode("auto-continuous");

        await runner.TickAsync(CancellationToken.None);

        Assert.False(cli.StartCalled);
        Assert.True(Directory.Exists(folder));
        Assert.False(File.Exists(Path.Combine(folder, PickupLockFile.LockFileName)));
        Assert.True(File.Exists(queued));
        Assert.Equal(saved, File.ReadAllText(queued));
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.consumed.json")));
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task ThrownLaunch_AppliesDeferredModeWhenTheSlotIsReleased()
    {
        WriteJob(TaskStates.Ready, "throw");
        var cli = new ImmediateFinishCliService
        {
            OnLaunch = (_, _) =>
            {
                _runner!.RequestModeChange("manual");
                throw new InvalidOperationException("Launch interrupted");
            },
        };
        var runner = BuildRunner(cli);
        runner.SetMode("auto-continuous");

        var result = await runner.StartJobManualAsync("throw", CancellationToken.None);

        Assert.Equal(RunRejectReason.CliUnavailable, result.Rejection?.Reason);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "throw")));
        var status = runner.GetStatus();
        Assert.Equal(0, status.OccupiedSlots);
        Assert.Equal("manual", status.Mode);
        Assert.Null(status.PendingMode);
    }

    [Fact]
    public async Task AutoPickupSpawnFailure_RevertsReady_RemovesLock_AndFreesSlot()
    {
        WriteJob(TaskStates.Ready, "job-a");
        var cli = new FailingCliService();
        var runner = BuildRunner(cli);
        runner.SetMode("auto-continuous");

        await runner.TickAsync(CancellationToken.None);

        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, "job-a");
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, "job-a");
        Assert.True(cli.StartCalled, "the fake CLI should have reached the spawn boundary");
        Assert.True(cli.PickupLockExistedAtStart,
            "the pickup lock must be stamped on the actual 3-progress folder before StartAsync is called");
        Assert.True(Directory.Exists(readyFolder), "failed spawn must return the task to 2-ready immediately");
        Assert.False(Directory.Exists(progressFolder), "failed spawn must not leave a zombie in 3-progress");
        Assert.False(File.Exists(Path.Combine(readyFolder, PickupLockFile.LockFileName)),
            "the pickup lock must be removed when the run never starts");
        Assert.Equal(0, runner.GetStatus().OccupiedSlots);

        Assert.False(File.Exists(Path.Combine(readyFolder, "logs", "session-events.jsonl")),
            "a rejected spawn must not create a historical run boundary");
        var timelinePath = Path.Combine(readyFolder, "logs", "timeline.jsonl");
        Assert.False(File.Exists(timelinePath)
            && File.ReadAllText(timelinePath).Contains(TimelineEventKinds.AgentRunStarted, StringComparison.Ordinal),
            "agent_run_started must be durable only after process confirmation");

        var cliOutput = Path.Combine(readyFolder, "logs", "cli-output.log");
        Assert.True(File.Exists(cliOutput), "spawn failures should leave a diagnostic in cli-output.log");
        Assert.Contains("spawn failed", File.ReadAllText(cliOutput), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CodingRun_HandsThePreparationCacheBindingToTheCliLaunch()
    {
        // TE-52: the coding run's agent runs this repository's own build, test
        // and lint commands, so the cache folders repository preparation restored
        // into must be part of the CLI launch environment.
        WritePreparationContract();
        WriteJob(TaskStates.Ready, "job-prepared");
        var cli = new FailingCliService();
        var runner = BuildRunner(cli);
        runner.SetMode("auto-continuous");

        await runner.TickAsync(CancellationToken.None);

        Assert.True(cli.StartCalled, "the fake CLI should have reached the spawn boundary");
        Assert.NotNull(cli.EnvironmentAtStart);
        Assert.Contains("NUGET_PACKAGES", cli.EnvironmentAtStart!.Keys);
        Assert.Contains("xunit.analyzers/1.4.0/xunit.analyzers.nupkg", cli.PackagesVisibleAtStart);
        // Freeing the slot releases the per-run copy; the shared entries remain.
        Assert.False(Directory.Exists(cli.EnvironmentAtStart["NUGET_PACKAGES"]));
    }


    [Fact]
    public async Task AutoPickupUnsupportedPinnedModel_StaysReady_RecordsReason_AndDoesNotSpawn()
    {
        WriteJob(
            TaskStates.Ready,
            "job-unsupported-model",
            model: "claude-opus-5-5",
            modelExplicit: true);
        var cli = new FailingCliService(installedVersion: "2.1.270 (Claude Code)");
        var runner = BuildRunner(cli);
        runner.SetMode("auto-continuous");

        await runner.TickAsync(CancellationToken.None);

        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, "job-unsupported-model");
        Assert.False(cli.StartCalled, "model admission must reject before the CLI spawn boundary");
        Assert.True(Directory.Exists(readyFolder));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "job-unsupported-model")));
        Assert.Equal(0, runner.GetStatus().OccupiedSlots);

        using var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(readyFolder, "task.json")));
        var rejection = taskJson.RootElement.GetProperty(RemoteDispatchRejectionStore.FieldName);
        Assert.Equal(ModelPinAdmissionPolicy.RejectionCode, rejection.GetProperty("code").GetString());
        Assert.Equal(
            "model unsupported by installed CLI 2.1.270 (minimum 2.1.281)",
            rejection.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AutoPickupUnsupportedFallbackModel_StaysReady_AndDoesNotSpawn()
    {
        WriteJob(TaskStates.Ready, "job-unsupported-fallback",
            model: "claude-haiku-4-5", modelExplicit: false);
        var cli = new FailingCliService(installedVersion: "2.1.270 (Claude Code)");
        var runner = BuildRunner(cli, modelSelection: new UnsupportedFallbackSelection());
        runner.SetMode("auto-continuous");

        await runner.TickAsync(CancellationToken.None);

        Assert.False(cli.StartCalled);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, "job-unsupported-fallback");
        Assert.True(Directory.Exists(readyFolder));
        using var taskJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(readyFolder, "task.json")));
        Assert.Equal(ModelPinAdmissionPolicy.RejectionCode,
            taskJson.RootElement.GetProperty(RemoteDispatchRejectionStore.FieldName)
                .GetProperty("code").GetString());
    }

    [Theory, Trait("Category", "MachineBound")]
    [MemberData(nameof(ModelQualificationTests.FreshCards), MemberType = typeof(ModelQualificationTests))]
    public async Task Local_spawn_replaces_the_stored_preview(string cli, string type, string mode,
        string title, string workClass, string condition, bool large)
    {
        const string slug = "waiting";
        WriteJob(TaskStates.Ready, slug, cliType: cli, model: cli == "codex" ? "gpt-6-sol" : "claude-sonnet-5");
        var path = Path.Combine(_watchPath, TaskStates.Ready, slug, "task.json");
        var card = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        card["thinkingLevelExplicit"] = false;
        card["thinkingLevel"] = "max";
        card["taskType"] = type;
        card["title"] = title;
        card["mode"] = mode;
        card["estimatedSize"] = large ? "large" : "small";
        File.WriteAllText(path, card.ToJsonString());

        var qualification = new ModelQualificationService(new ModelRoutingPolicyRegistry(), new FixedRoutingMode(),
            new JsonlAppender(), NullLogger<ModelQualificationService>.Instance);
        var host = new FailingCliService(installedVersion: "2.1.400")
        {
            CliType = cli,
            Catalogue = cli == CliTypes.Claude ? ClaudeModelDiscovery.FallbackCatalog(includeVersionGated: true)
                : CodexModelDiscovery.FallbackCatalog("ready"),
        };
        var runner = BuildRunner(host, modelSelection: new FloorInspectingSelection(), modelQualification: qualification);
        var attempt = await runner.StartJobManualAsync(slug, CancellationToken.None);

        var provider = cli == CliTypes.Codex ? DialCli.Codex : DialCli.Claude;
        var dial = EffortDial.Default;
        var pick = dial.Pick(50, workClass, provider, condition.Length == 0 ? [] : [condition]);
        var rung = large ? dial.Escalate(workClass, provider, pick.Rung.Id)! : pick.Rung;
        Assert.True(host.StartCalled, $"{attempt.Rejection?.Reason}: {attempt.Rejection?.Message}");
        Assert.Equal((rung.ModelId, rung.Effort.ToString().ToLowerInvariant()), host.LaunchRoute);
        var receipt = Directory.EnumerateFiles(_watchPath, ModelQualificationService.LogFileName, SearchOption.AllDirectories);
        using var record = JsonDocument.Parse(Assert.Single(File.ReadAllLines(Assert.Single(receipt))));
        Assert.Equal(rung.Id, record.RootElement.GetProperty("dial").GetProperty("rungId").GetString());
        Assert.Equal(rung.ModelId, record.RootElement.GetProperty("selectedModel").GetString());
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task Local_catalogue_start_admits_and_records_the_new_model()
    {
        const string slug = "catalogue";
        WriteJob(TaskStates.Ready, slug, cliType: CliTypes.Gemini, model: ModelIds.Gemini25Pro);
        var host = new FailingCliService { CliType = CliTypes.Gemini };
        var qualification = new ModelQualificationService(new ModelRoutingPolicyRegistry(), new FixedRoutingMode(),
            new JsonlAppender(), NullLogger<ModelQualificationService>.Instance);
        var runner = BuildRunner(host, modelSelection: new FloorInspectingSelection(), modelQualification: qualification);
        var attempt = await runner.StartJobManualAsync(slug, CancellationToken.None);

        Assert.True(host.StartCalled, $"{attempt.Rejection?.Reason}: {attempt.Rejection?.Message}");
        Assert.Equal(ModelIds.Gemini25Flash, host.LaunchRoute.Model);
        var receipt = Directory.EnumerateFiles(_watchPath, ModelQualificationService.LogFileName, SearchOption.AllDirectories);
        using var record = JsonDocument.Parse(Assert.Single(File.ReadAllLines(Assert.Single(receipt))));
        Assert.Equal("policy", record.RootElement.GetProperty("selectionSource").GetString());
        Assert.Equal(host.LaunchRoute.Model, record.RootElement.GetProperty("selectedModel").GetString());
    }

    [Fact]
    public void Local_fallback_selection_receives_the_cards_hard_correctness_floor()
    {
        WriteJob(TaskStates.Ready, "job-critical-fallback", model: "gpt-6-sol");
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Ready,
            "job-critical-fallback", "prompt.md"), "Prevent data-loss in a concurrent state machine.");
        var policy = new ModelRoutingPolicyRegistry();
        var qualification = new ModelQualificationService(policy, new FixedRoutingMode(),
            new JsonlAppender(), NullLogger<ModelQualificationService>.Instance);
        var selection = new FloorInspectingSelection();
        TaskScannerService? scanner = null;
        var runner = BuildRunner(new FailingCliService(), modelSelection: selection,
            modelQualification: qualification, scannerObserver: found => scanner = found);
        var info = scanner!.FindJob("job-critical-fallback")!;

        var method = typeof(ProjectRunner).GetMethod("PlanQuotaAdmission",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        _ = method.Invoke(runner, [info]);

        Assert.Equal("sol-high", selection.Floor?.Id);
    }

    [Fact]
    public async Task ImmediateCliFinish_WaitsForDurableStartHandshakeBeforeFinalization()
    {
        const string job = "job-fast-finish";
        WriteJob(TaskStates.Ready, job);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, job);
        var firstRead = new TaskCompletionSource<List<SessionEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new ImmediateFinishCliService
        {
            // Capture what was durable when finalization began. Waiting for TickAsync
            // before reading could hide a late start write or an early closeout.
            BeforeFirstOutputRead = () =>
            {
                try
                {
                    firstRead.SetResult(TaskSessionLog.ReadSessionEventsInFolder(progressFolder, requireComplete: true));
                }
                catch (Exception ex)
                {
                    firstRead.SetException(ex);
                }
            },
        };
        TaskScannerService? scanner = null;
        var runner = BuildRunner(cli, scannerObserver: value => scanner = value);
        runner.SetMode("auto-continuous");

        var tick = runner.TickAsync(CancellationToken.None);
        try
        {
            await cli.FinishRaised.Task.WaitAsync(WaitLimit);

            // Give the queued finalizer a chance to run while StartAsync is suspended.
            await Task.WhenAny(firstRead.Task, Task.Delay(200));
            Assert.False(firstRead.Task.IsCompleted, "finalization began before StartAsync returned");
            Assert.Equal(1, runner.GetStatus().OccupiedSlots);
            Assert.True(Directory.Exists(progressFolder));
            Assert.False(File.Exists(TaskPaths.SessionEventsLog(progressFolder)));
        }
        finally
        {
            cli.AllowStartReturn.TrySetResult();
            await tick.WaitAsync(WaitLimit);
        }

        var started = Assert.Single(await firstRead.Task.WaitAsync(WaitLimit));
        Assert.Equal("start", started.Kind);
        Assert.Null(started.FinishedAt);
        Assert.Equal(0, runner.GetStatus().OccupiedSlots);

        // Finalization can move the task and its session log out of Progress.
        await WaitUntilAsync(() => !runner.HasPendingCardWork);
        scanner!.InvalidateCache();
        var settled = scanner.FindJob(job)!.FolderPath;
        var line = Assert.Single(File.ReadLines(TaskPaths.SessionEventsLog(settled)));
        var recorded = JsonSerializer.Deserialize<SessionEvent>(line, TaskJsonFile.ReadOpts);
        Assert.NotNull(recorded);
        Assert.NotNull(recorded.FinishedAt);
        Assert.Equal(started.Ts, recorded.Ts);
        Assert.Equal(RunStatuses.Stopped, recorded.Status);
        Assert.Equal(TerminalRunOutcomeKinds.Interrupted, recorded.Result);
        Assert.Equal(-1, recorded.ExitCode);
        Assert.Equal(0.01, recorded.DurationSeconds);
    }

    [Fact]
    public async Task Stop_after_core_process_exits_skips_review_finalization()
    {
        WriteJob(TaskStates.Ready, "job-stop-between-steps");
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        Func<DateTime> now = () => clock.GetUtcNow().UtcDateTime;
        var authority = new AttemptAuthorityService(
            NullLogger<AttemptAuthorityService>.Instance, now);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, now);
        var stops = new RemoteRunStopRequestStore(now);
        var local = new LocalRunClaimAdapter(leases,
            new RunnerIdentity("local-runner", "local", "host", "backend", "token", "1"),
            NullLogger.Instance, stops);
        TaskScannerService? scanner = null;
        string? authorityKey = null;
        var stopRecorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new ImmediateFinishCliService(
            finishedStatus: RunStatuses.Completed,
            now: now,
            onUsage: () =>
            {
                var lease = leases.Peek(authorityKey!).Lease!;
                stops.Record(lease.TaskKey, RemoteRunStopReasons.User,
                    lease.AttemptId, "operator", lease.FencingToken, "post-core-stop");
                stopRecorded.TrySetResult();
            });
        var runner = BuildRunner(cli, localRunClaims: local,
            scannerObserver: observed => scanner = observed);
        authorityKey = TaskIdentity.AuthorityKey(scanner!.FindJob("job-stop-between-steps")!);

        var start = runner.StartJobManualAsync("job-stop-between-steps", CancellationToken.None);
        await cli.FinishRaised.Task.WaitAsync(WaitLimit);
        cli.AllowStartReturn.TrySetResult();
        await start.WaitAsync(WaitLimit);
        await stopRecorded.Task.WaitAsync(WaitLimit);
        await WaitUntilAsync(() => leases.Peek(authorityKey).Outcome == "Free");

        Assert.Equal("stopped", authority.GetTaskProjection(authorityKey)
            .CurrentRunAttempt?.TerminalOutcome);
        Assert.Equal("settled", stops.GetReceipt("post-core-stop")?.TerminalReason);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "job-stop-between-steps")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "job-stop-between-steps")));
        Assert.False(File.Exists(Path.Combine(_watchPath, TaskStates.Progress,
            "job-stop-between-steps", CompletionMarker.FileName)));
    }

    [Fact]
    public async Task Stop_waiting_for_cli_launch_gate_prevents_next_pipeline_step()
    {
        WriteJob(TaskStates.Ready, "job-stop-during-launch");
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        Func<DateTime> now = () => clock.GetUtcNow().UtcDateTime;
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance, now);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, now);
        var stops = new RemoteRunStopRequestStore(now);
        var local = new LocalRunClaimAdapter(leases,
            new RunnerIdentity("local-runner", "local", "host", "backend", "token", "1"),
            NullLogger.Instance, stops);
        TaskScannerService? scanner = null;
        var cli = new ImmediateFinishCliService(finishedStatus: RunStatuses.Completed, now: now);
        var runner = BuildRunner(cli, localRunClaims: local,
            scannerObserver: observed => scanner = observed);
        var key = TaskIdentity.AuthorityKey(scanner!.FindJob("job-stop-during-launch")!);

        var start = runner.StartJobManualAsync("job-stop-during-launch", CancellationToken.None);
        await cli.FinishRaised.Task.WaitAsync(WaitLimit);
        var gate = leases.LocalStopGate(key);
        var stopAdmission = gate.WaitAsync();
        Assert.False(stopAdmission.IsCompleted,
            "the stop endpoint must wait until CLI launch has crossed its process boundary");
        cli.AllowStartReturn.TrySetResult();
        await stopAdmission.WaitAsync(WaitLimit);
        try
        {
            var lease = leases.Peek(key).Lease!;
            stops.Record(key, RemoteRunStopReasons.User, lease.AttemptId,
                "operator", lease.FencingToken, "launch-boundary-stop");
        }
        finally { gate.Release(); }
        await start.WaitAsync(WaitLimit);
        await WaitUntilAsync(() => leases.Peek(key).Outcome == "Free");

        Assert.Equal("stopped", authority.GetTaskProjection(key).CurrentRunAttempt?.TerminalOutcome);
        Assert.Equal("settled", stops.GetReceipt("launch-boundary-stop")?.TerminalReason);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "job-stop-during-launch")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "job-stop-during-launch")));
    }

    [Fact]
    public async Task Stop_accepted_during_visual_qa_prevents_human_review_move()
    {
        WriteJob(TaskStates.Ready, "job-ui-stop");
        var ready = Path.Combine(_watchPath, TaskStates.Ready, "job-ui-stop");
        var task = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(ready, "task.json")))!;
        task["title"] = "UI change";
        File.WriteAllText(Path.Combine(ready, "task.json"), task.ToJsonString());
        var evidence = UiIterationGate.IterationDirectory(ready, 1);
        Directory.CreateDirectory(evidence);
        File.WriteAllBytes(Path.Combine(evidence, "capture.png"), [1]);
        File.WriteAllText(Path.Combine(evidence, UiIterationGate.ChangeDescriptionFileName), "Updated the UI.");

        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2026, 10, 16, 12, 0, 0, TimeSpan.Zero));
        Func<DateTime> now = () => clock.GetUtcNow().UtcDateTime;
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance, now);
        var leases = new RunLeaseService(NullLogger<RunLeaseService>.Instance, authority, now);
        var stops = new RemoteRunStopRequestStore(now);
        var local = new LocalRunClaimAdapter(leases,
            new RunnerIdentity("local-runner", "local", "host", "backend", "token", "1"),
            NullLogger.Instance, stops);
        var visualQa = new PausedVisualQaService();
        TaskScannerService? scanner = null;
        var cli = new ImmediateFinishCliService(finishedStatus: RunStatuses.Completed, now: now);
        var runner = BuildRunner(cli, localRunClaims: local, visualQa: visualQa,
            scannerObserver: observed => scanner = observed);
        var key = TaskIdentity.AuthorityKey(scanner!.FindJob("job-ui-stop")!);

        var start = runner.StartJobManualAsync("job-ui-stop", CancellationToken.None);
        await cli.FinishRaised.Task.WaitAsync(WaitLimit);
        cli.AllowStartReturn.TrySetResult();
        await start.WaitAsync(WaitLimit);
        await visualQa.Entered.Task.WaitAsync(WaitLimit);
        var lease = leases.Peek(key).Lease!;
        stops.Record(key, RemoteRunStopReasons.User, lease.AttemptId,
            "operator", lease.FencingToken, "visual-qa-stop");
        visualQa.AllowReturn.TrySetResult();
        await WaitUntilAsync(() => leases.Peek(key).Outcome == "Free");

        Assert.Equal("stopped", authority.GetTaskProjection(key).CurrentRunAttempt?.TerminalOutcome);
        Assert.Equal("settled", stops.GetReceipt("visual-qa-stop")?.TerminalReason);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "job-ui-stop")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "job-ui-stop")));
        Assert.False(File.Exists(Path.Combine(_watchPath, TaskStates.Progress,
            "job-ui-stop", CompletionMarker.FileName)));
    }

    [Fact]
    public async Task LocalConfirmedStart_ReportsFailedFollowUpAcknowledgement_AndKeepsRecoverableStash()
    {
        const string slug = "follow-up-ack-failure";
        WriteJob(TaskStates.Ready, slug);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        const string prompt = "Use the approved branch.";
        File.WriteAllText(Path.Combine(readyFolder, "pending-intent.json"), JsonSerializer.Serialize(new PendingIntent
        {
            Prompt = prompt,
            Mode = ContinueModes.Steer,
            SavedAt = DateTime.UtcNow.AddMinutes(-1),
            SavedReason = FollowUpQueueReasons.ProjectBusy,
        }));
        var timelinePath = TaskPaths.TimelineLog(readyFolder);
        Directory.CreateDirectory(Path.GetDirectoryName(timelinePath)!);
        Directory.CreateDirectory(timelinePath); // A directory at the file path makes both receipt attempts fail.

        var logger = new CapturingLogger<ProjectRunner>();
        var runner = BuildRunner(new ImmediateFinishCliService(finishImmediately: false), logger: logger);
        runner.SetMode("auto-continuous");

        await runner.TickAsync(CancellationToken.None);

        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, slug);
        Assert.True(File.Exists(Path.Combine(progressFolder, "pending-intent.consumed.json")));
        Assert.False(File.Exists(Path.Combine(progressFolder, "pending-intent.json")));
        Assert.Contains(logger.Entries, entry => entry.Any(item =>
            item.Key == "{OriginalFormat}"
            && item.Value?.ToString()?.Contains("pending-intent-acknowledgement-failed", StringComparison.Ordinal) == true));
        var start = Assert.Single(File.ReadLines(TaskPaths.SessionEventsLog(progressFolder)));
        Assert.Contains(AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(prompt), start, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProviderLimit_HoldsWithoutEscalation_ThenProbeResumesSameCard()
    {
        WriteJob(TaskStates.Ready, "job-provider-limit");
        var cli = new ProviderLimitCliService();
        var registry = new ProviderLimitRegistry();
        var runner = BuildRunner(cli, providerLimits: registry, quotaProbes: [new HealthyQuotaProbe()]);
        runner.SetMode("auto-continuous");

        await runner.TickAsync(CancellationToken.None);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, "job-provider-limit");
        await WaitUntilAsync(() =>
            File.Exists(Path.Combine(progressFolder, QuotaWaitMarker.FileName))
            && runner.GetStatus().OccupiedSlots == 0);

        Assert.True(Directory.Exists(progressFolder));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "job-provider-limit")));
        Assert.False(File.Exists(Path.Combine(_workspaceRoot, "logs", "pickup-failures.jsonl")));
        Assert.False(runner.ProviderClaimsAllowedForTest("claude", DateTime.UtcNow));
        Assert.True(runner.ProviderClaimsAllowedForTest("codex", DateTime.UtcNow));

        // The simulated response reports a near-future reset. Once due, this
        // tick starts the single coalesced recovery probe without admitting
        // Claude on the strength of the timestamp alone.
        var resetAt = Assert.Single(registry.Active(DateTime.UtcNow)).LimitedUntil;
        var untilReset = resetAt - DateTime.UtcNow + TimeSpan.FromMilliseconds(100);
        if (untilReset > TimeSpan.Zero) await Task.Delay(untilReset);
        var recoveryDeadline = DateTime.UtcNow + WaitLimit;
        while (!runner.ProviderClaimsAllowedForTest("claude", DateTime.UtcNow)
               && DateTime.UtcNow < recoveryDeadline)
        {
            await runner.TickAsync(CancellationToken.None);
            await Task.Delay(20);
        }
        Assert.True(runner.ProviderClaimsAllowedForTest("claude", DateTime.UtcNow));

        // Normal scheduler ticks resume the same Progress card after the
        // durable marker projection observes that recovery.
        var resumeDeadline = DateTime.UtcNow + WaitLimit;
        while (cli.StartCount < 2 && DateTime.UtcNow < resumeDeadline)
        {
            await runner.TickAsync(CancellationToken.None);
            await Task.Delay(20);
        }
        await WaitUntilAsync(() => !runner.HasPendingCardWork);
        Assert.Equal(2, cli.StartCount);
    }

    [Fact]
    public async Task ProviderLimit_ClaudeCircuitStillAdmitsCodexCard()
    {
        WriteJob(TaskStates.Ready, "job-codex", cliType: CliTypes.Codex);
        var cli = new ImmediateFinishCliService();
        var registry = new ProviderLimitRegistry();
        registry.Record(new ProviderLimitStatus(
            CliTypes.Claude,
            DateTime.UtcNow,
            DateTime.UtcNow.AddHours(1),
            "claude: limited until reset",
            ResetTimeReported: true));
        var runner = BuildRunner(cli, providerLimits: registry);
        runner.SetMode("auto-continuous");
        cli.AllowStartReturn.SetResult();

        await runner.TickAsync(CancellationToken.None);
        await cli.FinishRaised.Task.WaitAsync(WaitLimit);
        await WaitUntilAsync(() => !runner.HasPendingCardWork);

        Assert.True(runner.ProviderClaimsAllowedForTest(CliTypes.Codex, DateTime.UtcNow));
    }

    private void WriteJob(
        string state,
        string slug,
        int order = 1,
        string cliType = CliTypes.Claude,
        string? model = null,
        bool modelExplicit = false)
    {
        var dir = Path.Combine(_watchPath, state, slug);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "prompt.md"), "Do the task.");
        File.WriteAllText(
            Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug}\",\"state\":\"{state}\",\"order\":{order}," +
            $"\"agent\":\"claude\",\"cliType\":\"{cliType}\",\"model\":{JsonSerializer.Serialize(model)}," +
            $"\"modelExplicit\":{modelExplicit.ToString().ToLowerInvariant()},\"ownerClientId\":\"local-default\"}}");
    }

    /// <summary>
    /// Gives the fixture repository a repository preparation contract whose
    /// prepare restores one package into the executor-owned NuGet folder, the
    /// minimal stand-in for `dotnet restore`.
    /// </summary>
    private void WritePreparationContract()
    {
        WriteRepositoryFile("packages.lock.json", "{\"version\":1,\"dependencies\":{}}");
        WriteRepositoryFile(".agent-studio/project.yml", """
            schemaVersion: 1
            stack: [dotnet]
            toolVersions:
            commands:
              prepare: .agent-studio/prepare
              build:
              test:
              lint:
            testSuites:
            cachePaths: [bin]
            capabilities: [linux]
            environment:
              CI: "true"
            """);
        WriteRepositoryFile(".agent-studio/prepare", """
            #!/bin/sh
            set -eu
            mkdir -p "$NUGET_PACKAGES/xunit.analyzers/1.4.0"
            printf nupkg > "$NUGET_PACKAGES/xunit.analyzers/1.4.0/xunit.analyzers.nupkg"
            printf metadata > "$NUGET_PACKAGES/xunit.analyzers/1.4.0/.nupkg.metadata"
            """);
        RunGit("add", "packages.lock.json", ".agent-studio");
        RunGit("commit", "-q", "-m", "chore: repository preparation contract");
    }

    private void WriteRepositoryFile(string relative, string content)
    {
        var path = Path.Combine(_watchPath, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void InitializeGitRepository()
    {
        RunGit("init", "-q", "-b", "main");
        RunGit("config", "user.email", "test@example.invalid");
        RunGit("config", "user.name", "Pickup Atomicity Test");
        File.WriteAllText(Path.Combine(_watchPath, "README.md"), "test repository");
        RunGit("add", "README.md");
        RunGit("commit", "-q", "-m", "seed");
        RunGit("checkout", "-q", "-b", "develop");
    }

    private void RunGit(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _watchPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("git did not start");
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(stderr), stderr);
    }

    private ProjectRunner BuildRunner(
        ICliExecutionService cli,
        ProviderLimitRegistry? providerLimits = null,
        IReadOnlyList<IQuotaProbe>? quotaProbes = null,
        Microsoft.Extensions.Logging.ILogger<ProjectRunner>? logger = null,
        bool allowLocalCoding = true,
        Action<TaskScannerService>? scannerObserver = null,
        LocalRunClaimAdapter? localRunClaims = null,
        IVisualQaService? visualQa = null,
        bool networked = false,
        string? executionRunner = null,
        IModelSelectionService? modelSelection = null,
        ModelQualificationService? modelQualification = null,
        PromptEnrichmentService? promptEnrichment = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = ProjectName,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
                ["WatchPaths:0:RepositoryPath"] = _watchPath,
                ["TaskRepository"] = _workspaceRoot
            })
            .Build();

        var entry = new WatchPathEntry
        {
            Name = ProjectName,
            Path = _watchPath,
            RootPath = _watchPath,
            RepositoryPath = _watchPath
        };

        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        scannerObserver?.Invoke(scanner);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance,
            timeline);
        var sessions = new TaskSessionLog(scanner, NullLogger<TaskSessionLog>.Instance);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        if (executionRunner is not null) settings.SetExecutionRunner(ProjectName, executionRunner);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config, prompts);
        var transitions = new TaskTransitionService(scanner, states, mutations, git, settings, NullLogger<TaskTransitionService>.Instance);
        var chatLog = new OrchestratorChatLog(NullLogger<OrchestratorChatLog>.Instance);
        var orchestratorLog = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var indexCache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config);
        scanner.SetIndexCache(indexCache);
        var taskAccess = new AgentStudio.TaskAccess.TaskAccessService(
            scanner, mutations, states, transitions, indexCache,
            NullLogger<AgentStudio.TaskAccess.TaskAccessService>.Instance);

        var router = new CliRouter(cli);
        var claude = GenericCliExecutionService.ForClaude(NullLogger<GenericCliExecutionService>.Instance, config);
        var orchestratorRunner = new OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance);
        var orchestratorSessions = new OrchestratorSessionStore(NullLogger<OrchestratorSessionStore>.Instance);
        var quotaCacheStore = new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance);
        var quotaService = new QuotaService(
            NullLogger<QuotaService>.Instance,
            quotaProbes ?? Array.Empty<IQuotaProbe>(),
            config,
            quotaCacheStore);
        var quotaCaps = new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config);
        var pickupFailures = new PickupFailureLog(config, NullLogger<PickupFailureLog>.Instance);
        var infraHaltLog = new InfraHaltLog(config, NullLogger<InfraHaltLog>.Instance);
        var infraBreaker = new CrossSlugInfraCircuitBreaker(config, NullLogger<CrossSlugInfraCircuitBreaker>.Instance, infraHaltLog);
        var pickupLock = new PickupLockFile(NullLogger<PickupLockFile>.Instance);
        var pickupLockOwner = new PickupLockOwner
        {
            Pid = Environment.ProcessId,
            Hostname = Environment.MachineName,
            Role = RunnerRoles.Orchestrator,
            BackendName = "test",
            BackendPort = 0
        };
        var dispatchRejections = new RemoteDispatchRejectionStore(
            NullLogger<RemoteDispatchRejectionStore>.Instance,
            scanner);

        _runner = new ProjectRunner(
            ProjectName, entry,
            logger ?? NullLogger<ProjectRunner>.Instance,
            scanner, states, sessions, router,
            summary, prompts, transitions, chatLog, mutations,
            orchestratorLog, orchestratorRunner, orchestratorSessions,
            settings, quotaService, quotaCaps, git, pickupFailures, infraBreaker, taskAccess,
            bus: null,
            pickupLock: pickupLock,
            pickupLockOwner: pickupLockOwner,
            timeline: timeline,
            providerLimits: providerLimits,
            dispatchRejections: dispatchRejections,
            localCodingAdmission: allowLocalCoding ? AllowLocalCodingForTests.Instance : null,
            localRunClaims: localRunClaims,
            visualQa: visualQa,
            networked: networked,
            modelQualification: modelQualification,
            modelSelection: modelSelection,
            promptEnrichment: promptEnrichment);
        return _runner;
    }

    private sealed class FixedRoutingMode : IModelRoutingModeProvider
    {
        public bool EconomyMode => false;
    }

    internal sealed class FloorInspectingSelection : IModelSelectionService
    {
        public Action? OnFirstSelection { get; set; }
        public ModelRoutingTier? Floor { get; private set; }
        public bool IsOperatorSwitchActive(string? cliType) => false;
        public ModelSelectionDecision Select(ModelSelectionCall call)
        {
            OnFirstSelection?.Invoke();
            OnFirstSelection = null;
            Floor = call.CorrectnessFloor?.Invoke();
            var route = new SelectionRoute(call.Request.Pins.CliType ?? CliTypes.Claude,
                call.Request.Pins.Model, call.Request.Pins.ThinkingLevel);
            var result = new SelectionResult
            {
                Outcome = SelectionOutcome.Primary,
                Primary = route,
                Route = route,
                Rule = SelectionRules.Pin,
                Reason = "launch",
            };
            return new ModelSelectionDecision(result, QuotaAdmissionPlan.From(result));
        }
    }

    private sealed class UnsupportedFallbackSelection : IModelSelectionService
    {
        public bool IsOperatorSwitchActive(string? cliType) => false;

        public ModelSelectionDecision Select(ModelSelectionCall call)
        {
            var result = new SelectionResult
            {
                Outcome = SelectionOutcome.Fallback,
                Primary = new SelectionRoute(CliTypes.Claude, "claude-haiku-4-5", null),
                Route = new SelectionRoute(CliTypes.Claude, "claude-opus-5-5", "high"),
                Rule = SelectionRules.QuotaCap,
                Reason = "quota fallback",
            };
            return new ModelSelectionDecision(result, QuotaAdmissionPlan.From(result));
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(predicate(), "condition was not reached before the test deadline");
    }

    private sealed class FailingCliService : ICliExecutionService
    {
        private readonly bool _throwOnStart;
        private readonly string _installedVersion;

        public FailingCliService(bool throwOnStart = false, string installedVersion = "test")
        {
            _throwOnStart = throwOnStart;
            _installedVersion = installedVersion;
        }

        public string CliType { get; init; } = CliTypes.Claude;
        public CliModelCatalog? Catalogue { get; init; }
        public (string? Model, string? Thinking) LaunchRoute { get; private set; }
        public bool StartCalled { get; private set; }
        public bool PickupLockExistedAtStart { get; private set; }

        /// <summary>Preparation cache binding this launch was handed (TE-52).</summary>
        public IReadOnlyDictionary<string, string>? EnvironmentAtStart { get; private set; }

        /// <summary>
        /// Files visible under the bound NuGet folder at launch time. Captured
        /// here because the run releases its per-run folder as soon as the slot
        /// is freed, which for a rejected spawn is immediately.
        /// </summary>
        public IReadOnlyList<string> PackagesVisibleAtStart { get; private set; } = [];

        public string GetCliPath() => "fake-claude";
        public bool IsAvailable() => true;
        public (bool Available, string? Version, string Path) TestCliPath(string? path = null) =>
            (true, _installedVersion, path ?? GetCliPath());

        public Task<(CliExecution? Execution, string? Error)> StartAsync(
            string jobId,
            string jobKey,
            string prompt,
            string workingDirectory,
            string? sessionName = null,
            bool resumeSession = false,
            string? model = null,
            string? thinkingLevel = null,
            string? jobFolderPath = null,
            string? permissionMode = null,
            string? contextMode = null,
            IReadOnlyDictionary<string, string>? environment = null,
            CancellationToken ct = default,
            string? webAccess = null)
        {
            StartCalled = true;
            LaunchRoute = (model, thinkingLevel);
            EnvironmentAtStart = environment;
            PackagesVisibleAtStart = environment is not null
                                     && environment.TryGetValue("NUGET_PACKAGES", out var packages)
                                     && Directory.Exists(packages)
                ? Directory.EnumerateFiles(packages, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(packages, path).Replace('\\', '/'))
                    .ToArray()
                : [];
            PickupLockExistedAtStart = !string.IsNullOrWhiteSpace(jobFolderPath)
                && File.Exists(Path.Combine(jobFolderPath, PickupLockFile.LockFileName));
            if (_throwOnStart) throw new InvalidOperationException("injected admission fault");
            return Task.FromResult<(CliExecution?, string?)>((null, "fake spawn failure"));
        }

        public bool Stop(string jobKey, RunStopReason reason = RunStopReason.UserStop) => false;
        public bool SendInput(string jobKey, string input) => false;
        public List<CliOutputLine> GetOutput(string jobKey) => [];
        public void DiscardPersistedOutput(string jobKey) { }
        public void ReleaseOutputResources(string jobKey) { }
        public CliExecution? GetExecution(string jobKey) => null;
        public SessionUsage? GetLastUsage(string jobKey) => null;
        public bool IsRunningForProject(string rootPath) => false;
        public DateTime? GetLastStreamedAt(string jobKey) => null;
        public WatchdogState GetWatchdogState(string jobKey) => WatchdogState.Healthy;
        public void SetWatchdogState(string jobKey, WatchdogState state) { }
        public void ReattachOnStartup() { }
        public Task<CliModelCatalog> GetModelCatalogAsync(bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult(Catalogue ?? new CliModelCatalog { Models = [], Source = "fake", FetchedAt = DateTime.UtcNow });
        public bool IsCompatibleSessionName(string? sessionName) => true;

        public event Action<string, CliOutputLine>? OnOutput;
        public event Action<string, CliExecution>? OnStarted;
        public event Action<string, CliExecution>? OnFinished;
        public event Action<string, CliRunEvent>? OnRunEvent;
    }

    private sealed class PausedVisualQaService : IVisualQaService
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowReturn { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<VisualQaResult> RunAsync(VisualQaRequest request, CancellationToken ct)
        {
            Entered.TrySetResult();
            await AllowReturn.Task.WaitAsync(ct);
            return VisualQaResult.NotApplicable;
        }
    }

    internal sealed class ImmediateFinishCliService : ICliExecutionService
    {
        private readonly bool _finishImmediately;
        private readonly string _finishedStatus;
        private readonly Func<DateTime> _now;
        private readonly Action? _onUsage;
        public ImmediateFinishCliService(bool finishImmediately = true,
            string finishedStatus = RunStatuses.Stopped, Func<DateTime>? now = null, Action? onUsage = null)
        {
            _finishImmediately = finishImmediately;
            _finishedStatus = finishedStatus;
            _now = now ?? (() => DateTime.UtcNow);
            _onUsage = onUsage;
        }
        public string CliType => CliTypes.Claude;
        public TaskCompletionSource FinishRaised { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowStartReturn { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? BeforeFirstOutputRead { get; init; }
        public string? CapturedSession { get; init; }
        public Action<string, string, string?, bool>? BeforeFinish { get; init; }
        public Action<string, string>? OnLaunch { get; init; }
        public Task<CliModelCatalog>? Catalogue { get; init; }
        private CliExecution? _heldExecution;
        public bool HasHeldRun => _heldExecution is not null;

        public void CompleteHeldRun()
        {
            var execution = Interlocked.Exchange(ref _heldExecution, null)
                ?? throw new InvalidOperationException("No held run.");
            OnFinished?.Invoke(execution.TaskKey, execution with
            {
                Status = _finishedStatus,
                ExitCode = 0,
                DurationSeconds = 1,
                RunOutcome = TerminalRunOutcomeKinds.Success
            });
        }

        public string? GetCapturedSessionId(string jobKey) => CapturedSession;
        private int _outputReads;

        public string GetCliPath() => "fake-claude";
        public bool IsAvailable() => true;
        public (bool Available, string? Version, string Path) TestCliPath(string? path = null)
            => (true, Catalogue is null ? "test" : "2.1.400", path ?? GetCliPath());

        public async Task<(CliExecution? Execution, string? Error)> StartAsync(
            string jobId,
            string jobKey,
            string prompt,
            string workingDirectory,
            string? sessionName = null,
            bool resumeSession = false,
            string? model = null,
            string? thinkingLevel = null,
            string? jobFolderPath = null,
            string? permissionMode = null,
            string? contextMode = null,
            IReadOnlyDictionary<string, string>? environment = null,
            CancellationToken ct = default,
            string? webAccess = null)
        {
            var started = new CliExecution
            {
                JobId = jobId,
                TaskKey = jobKey,
                ProcessId = Environment.ProcessId,
                StartedAt = _now(),
                Status = RunStatuses.Running,
                Model = model,
                ThinkingLevel = thinkingLevel,
            };
            OnStarted?.Invoke(jobKey, started);
            OnLaunch?.Invoke(jobId, workingDirectory);
            if (!_finishImmediately)
            {
                if (OnLaunch is not null) _heldExecution = started;
                return (started, null);
            }
            BeforeFinish?.Invoke(prompt, workingDirectory, sessionName, resumeSession);
            OnFinished?.Invoke(jobKey, started with
            {
                Status = _finishedStatus,
                ExitCode = _finishedStatus == RunStatuses.Completed ? 0 : -1,
                DurationSeconds = 0.01,
                RunOutcome = _finishedStatus == RunStatuses.Stopped
                    ? TerminalRunOutcomeKinds.Interrupted : TerminalRunOutcomeKinds.Success,
            });
            FinishRaised.TrySetResult();
            await AllowStartReturn.Task.WaitAsync(ct);
            return (started, null);
        }

        public bool Stop(string jobKey, RunStopReason reason = RunStopReason.UserStop) => false;
        public bool SendInput(string jobKey, string input) => false;
        public List<CliOutputLine> GetOutput(string jobKey)
        {
            if (Interlocked.Exchange(ref _outputReads, 1) == 0)
                BeforeFirstOutputRead?.Invoke();
            return _finishedStatus == RunStatuses.Completed
                ? [new CliOutputLine { Timestamp = _now(), Stream = "stdout", Text = "[[TASK_DONE]]" }]
                : [];
        }
        public void DiscardPersistedOutput(string jobKey) { }
        public void ReleaseOutputResources(string jobKey) { }
        public CliExecution? GetExecution(string jobKey) => _heldExecution?.TaskKey == jobKey ? _heldExecution : null;
        public SessionUsage? GetLastUsage(string jobKey)
        {
            _onUsage?.Invoke();
            return null;
        }
        public bool IsRunningForProject(string rootPath) => false;
        public DateTime? GetLastStreamedAt(string jobKey) => null;
        public WatchdogState GetWatchdogState(string jobKey) => WatchdogState.Healthy;
        public void SetWatchdogState(string jobKey, WatchdogState state) { }
        public void ReattachOnStartup() { }
        public Task<CliModelCatalog> GetModelCatalogAsync(bool forceRefresh = false, CancellationToken ct = default)
            => Catalogue ?? Task.FromResult(new CliModelCatalog { Models = [], Source = "fake", FetchedAt = DateTime.UtcNow });
        public bool IsCompatibleSessionName(string? sessionName) => true;

        public event Action<string, CliOutputLine>? OnOutput;
        public event Action<string, CliExecution>? OnStarted;
        public event Action<string, CliExecution>? OnFinished;
        public event Action<string, CliRunEvent>? OnRunEvent;
    }

    private sealed class ProviderLimitCliService : ICliExecutionService
    {
        private readonly Dictionary<string, List<CliOutputLine>> _output = new(StringComparer.Ordinal);

        public string CliType => CliTypes.Claude;
        public int StartCount { get; private set; }
        public string GetCliPath() => "fake-claude";
        public bool IsAvailable() => true;
        public (bool Available, string? Version, string Path) TestCliPath(string? path = null)
            => (true, "test", path ?? GetCliPath());

        public Task<(CliExecution? Execution, string? Error)> StartAsync(
            string jobId,
            string jobKey,
            string prompt,
            string workingDirectory,
            string? sessionName = null,
            bool resumeSession = false,
            string? model = null,
            string? thinkingLevel = null,
            string? jobFolderPath = null,
            string? permissionMode = null,
            string? contextMode = null,
            IReadOnlyDictionary<string, string>? environment = null,
            CancellationToken ct = default,
            string? webAccess = null)
        {
            StartCount++;
            var started = new CliExecution
            {
                JobId = jobId,
                TaskKey = jobKey,
                ProcessId = Environment.ProcessId,
                StartedAt = DateTime.UtcNow,
                Status = RunStatuses.Running,
            };
            OnStarted?.Invoke(jobKey, started);
            var text = StartCount == 1
                ? $"You've hit your session limit (resetsAt={DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeSeconds()})"
                : "[[TASK_DONE]]";
            var line = new CliOutputLine { Timestamp = DateTime.UtcNow, Stream = "stderr", Text = text };
            _output[jobKey] = [line];
            OnOutput?.Invoke(jobKey, line);
            OnFinished?.Invoke(jobKey, started with
            {
                Status = StartCount == 1 ? RunStatuses.Failed : RunStatuses.Completed,
                ExitCode = StartCount == 1 ? 1 : 0,
                DurationSeconds = 0.01,
                RunOutcome = StartCount == 1 ? TerminalRunOutcomeKinds.Failed : TerminalRunOutcomeKinds.Success,
            });
            return Task.FromResult<(CliExecution?, string?)>((started, null));
        }

        public bool Stop(string jobKey, RunStopReason reason = RunStopReason.UserStop) => false;
        public bool SendInput(string jobKey, string input) => false;
        public List<CliOutputLine> GetOutput(string jobKey)
            => _output.TryGetValue(jobKey, out var output) ? output : [];
        public void DiscardPersistedOutput(string jobKey) { }
        public void ReleaseOutputResources(string jobKey) { }
        public CliExecution? GetExecution(string jobKey) => null;
        public SessionUsage? GetLastUsage(string jobKey) => null;
        public bool IsRunningForProject(string rootPath) => false;
        public DateTime? GetLastStreamedAt(string jobKey) => null;
        public WatchdogState GetWatchdogState(string jobKey) => WatchdogState.Healthy;
        public void SetWatchdogState(string jobKey, WatchdogState state) { }
        public void ReattachOnStartup() { }
        public Task<CliModelCatalog> GetModelCatalogAsync(bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult(new CliModelCatalog { Models = [], Source = "fake", FetchedAt = DateTime.UtcNow });
        public bool IsCompatibleSessionName(string? sessionName) => true;

        public event Action<string, CliOutputLine>? OnOutput;
        public event Action<string, CliExecution>? OnStarted;
        public event Action<string, CliExecution>? OnFinished;
        public event Action<string, CliRunEvent>? OnRunEvent;
    }

    private sealed class HealthyQuotaProbe : IQuotaProbe
    {
        public string CliType => CliTypes.Claude;

        public Task<QuotaSnapshot> ProbeAsync(CancellationToken ct) => Task.FromResult(new QuotaSnapshot
        {
            CliType = CliTypes.Claude,
            FetchedAt = DateTime.UtcNow,
            Windows =
            [
                new QuotaWindow
                {
                    Label = "five-hour",
                    UsedPct = 0,
                    ResetAt = DateTime.UtcNow.AddHours(5),
                },
            ],
            Source = "simulated-recovery",
        });
    }
}
