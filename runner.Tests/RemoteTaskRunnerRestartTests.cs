using System.Net;
using System.Text;
using System.Text.Json;
using AgentRunner;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed partial class RemoteTaskRunnerRestartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "remote-runner-reattach", Guid.NewGuid().ToString("N"));

    // AGT-4829: bounds every runner call of one test, so a wait that never
    // ends fails that test with its stack instead of hanging the test host.
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(60));

    [SkippableTheory]
    [InlineData("repair")]
    [InlineData("repair-committed")]
    [InlineData("refuse")]
    [InlineData("clean")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Workflow_delivery_feedback_is_bounded_and_only_clean_changes_are_published(string behavior)
    {
        PlatformGate.LinuxOnly("the fake CLI is a shell stub");
        using var credential = ProviderAuthEnvironment.UseCandidateClaudeToken($"fixture-{Guid.NewGuid():N}");
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var pushObserved = Path.Combine(_root, "push-observed");
        var hook = Path.Combine(origin, "hooks", "pre-receive");
        ExecutableScript.Write(hook, $"#!/bin/sh\ntouch '{pushObserved}'\n");
        var work = Path.Combine(_root, "runner-work");
        var state = Path.Combine(_root, "state");
        var stub = CarStubCli.Write(state, $$"""
            if [ -f "$JOB_RESULTS_DIR/first-turn" ]; then
                cat > "$JOB_RESULTS_DIR/feedback.txt"
                if [ '{{behavior}}' != refuse ]; then
                    rm .github/workflows/ci.yml
                    if [ '{{behavior}}' = repair-committed ]; then
                        git add -u .github/workflows/ci.yml
                        git -c user.name=Test -c user.email=test@example.invalid commit -m 'Remove workflow edit'
                    fi
                    printf '## Owner step\n\nProposed CI change.\n' > "$JOB_RESULTS_DIR/status.md"
                    printf 'delivery\n' > delivery.txt
                fi
            else
                touch "$JOB_RESULTS_DIR/first-turn"
                if [ '{{behavior}}' = clean ]; then
                    printf 'delivery\n' > delivery.txt
                else
                    mkdir -p .github/workflows
                    printf 'name: test\n' > .github/workflows/ci.yml
                    if [ '{{behavior}}' = repair-committed ]; then
                        git add .github/workflows/ci.yml
                        git -c user.name=Test -c user.email=test@example.invalid commit -m 'Workflow edit'
                    fi
                fi
            fi
            printf '%s\n' '[[TASK_DONE]]'
            """);
        var options = Options(work, state, origin, customCli: stub);
        var lease = Lease();
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        var results = Path.Combine(work, "tasks", GitWorkspace.SafeSegment(lease.TaskKey), "results");
        Directory.CreateDirectory(results);
        var store = new RunnerStateStore(state);
        var slot = store.Create(lease.TaskKey, lease, workspace.RepoPath);
        var process = DurableAgentProcess.Start(options, slot.WorkerDirectory, workspace.RepoPath, "Implement task", results);
        slot = store.Save(slot with
        {
            BaseSha = workspace.BaseSha,
            ProcessId = process.ProcessId,
            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
            Phase = "running",
        });
        var server = new RunnerApiHandler(lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var runner = new RemoteTaskRunner(options, client, _ => { }, store);

        var exit = await runner.ReattachAsync(slot, _deadline.Token);
        Assert.True(exit == (behavior == "refuse" ? 1 : 0), server.LogBodies.ToString());
        var feedback = Path.Combine(results, "feedback.txt");
        Assert.Equal(behavior != "clean", File.Exists(feedback));
        if (behavior != "clean")
        {
            Assert.Contains(".github/workflows/ci.yml", await File.ReadAllTextAsync(feedback));
            Assert.Contains("workflow delivery feedback", server.LogBodies.ToString());
            Assert.Contains(".github/workflows/ci.yml",
                await File.ReadAllTextAsync(Path.Combine(results, "workflow-delivery-feedback.md")));
        }
        if (behavior == "refuse")
        {
            Assert.Contains("Workflow delivery blocked", server.CompletionBodies.ToString());
            Assert.Contains(".github/workflows/ci.yml", server.CompletionBodies.ToString());
            Assert.Contains("Owner step", server.CompletionBodies.ToString());
            Assert.Contains("+name: test", await File.ReadAllTextAsync(Path.Combine(results, "workflow-owner-step.md")));
            var refs = await ProcessRunner.RunAsync("git", ["for-each-ref", "--format=%(refname)", "refs/heads/runner", "refs/heads/agent-studio"], origin);
            Assert.Empty(refs.StdOut.Trim());
            Assert.False(File.Exists(pushObserved));
        }
        else
        {
            var refs = await ProcessRunner.RunAsync("git", ["for-each-ref", "--format=%(refname)", "refs/heads/agent-studio/salvage"], origin);
            var delivered = Assert.Single(refs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            var diff = await ProcessRunner.RunAsync("git", ["diff", "--name-only", "main", delivered.Trim()], origin);
            Assert.True(diff.Success, diff.StdErr);
            Assert.Equal("delivery.txt", diff.StdOut.Trim());
            if (behavior.StartsWith("repair", StringComparison.Ordinal))
                Assert.Contains("Owner step", await File.ReadAllTextAsync(Path.Combine(results, "owner-step.md")));
        }
    }

    [SkippableTheory]
    [InlineData("claude", true, false, false)]
    [InlineData("codex", false, false, false)]
    [InlineData("claude", false, false, false)]
    [InlineData("codex", false, true, false)]
    [InlineData("codex", false, true, true)]
    [Trait("Category", "MachineBound")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Missed_stylesheet_skill_runs_one_extension_in_the_same_session_before_completion(
        string cli, bool sessionInResult, bool missingSession, bool optionalOverflow)
    {
        PlatformGate.LinuxOnly("the detached CLI is a shell stub");
        using var credential = ProviderAuthEnvironment.UseCandidateClaudeToken($"fixture-{Guid.NewGuid():N}");
        const string session = "cba0721e-3bec-4d09-8f25-71886ee2ce10";
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var work = Path.Combine(_root, "runner-work");
        var state = Path.Combine(_root, "state");
        var stub = CarStubCli.Write(state, """
            cat >/dev/null
            printf '%s\n' "$@" >> "$JOB_RESULTS_DIR/extension-arguments.txt"
            printf '%s\n' '[[TASK_DONE]]'
            """);
        var options = Options(work, state, origin, customCli: stub);
        var lease = Lease(attemptId: "rat-skills");
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        var source = Path.Combine(workspace.RepoPath, "frontend", "src");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "feature.scss"), ".feature { display: grid; }");
        var store = new RunnerStateStore(state);
        var slot = store.Create(lease.TaskKey, lease, workspace.RepoPath);
        var selection = new RunSkillSelection(
            new("selection-1", lease.TaskKey, slot.AttemptId, "coding", "developer", "revision-1",
                "forecast-1", workspace.BaseSha, "cited", 1,
                [new("studio/dotnet", "1.0.0", "dotnet-digest", optionalOverflow ? 2000 : 9, "included"),
                 new("studio/design", "1.0.0", "design-digest", optionalOverflow ? 4638 : 9, "excluded-trigger")]),
            [new("studio/dotnet", "Use the .NET conventions.", ["coding"], ["**/*.cs"]),
             new("studio/design", "Apply the Studio design rules.", ["coding"], ["frontend/src/**/*.scss"])])
        {
            RoleContent = optionalOverflow
                ? """{"skills":[{"id":"studio/design","kind":"task-procedure"}]}"""
                : null,
        };
        slot = store.Save(slot with
        {
            BaseSha = workspace.BaseSha,
            RunSpec = new(CliType: cli, ContextMode: "shared", SkillSelection: selection, RunTimeoutSeconds: 50),
            Phase = "running",
        });
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var sessionEvent = cli == "codex"
            ? $$"""{"type":"thread.started","thread_id":"{{session}}"}"""
            : $$"""{"type":"system","subtype":"init","session_id":"{{session}}"}""";
        var firstTurn = sessionInResult ? sessionEvent + "\n[[TASK_DONE]]" : "[[TASK_DONE]]";
        if (!missingSession)
            await File.WriteAllTextAsync(Path.Combine(slot.WorkerDirectory, "output.jsonl"),
                JsonSerializer.Serialize(new DetachedJobLogLine(1, lease.AcquiredAt, "stdout", sessionEvent), json) + "\n");
        await File.WriteAllTextAsync(Path.Combine(slot.WorkerDirectory, "result.json"),
            JsonSerializer.Serialize(new DetachedJobResult(0, firstTurn, "", false, lease.AcquiredAt), json));

        var server = new RunnerApiHandler(lease, taskPrompt: "Fixture skill delivery");
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var logs = new List<string>();
        var runner = new RemoteTaskRunner(options, client, logs.Add, store);

        // A real first turn leaves a task home for the same-session extension to reopen.
        var contextRoot = Path.Combine(_root, "contexts");
        using (var context = TaskCleanContextStore.Acquire(cli, lease.TaskKey,
            userHome: _root, rootOverride: contextRoot, runnerManaged: true))
        {
            Assert.False(context.Reused);
        }

        var previousRoot = Environment.GetEnvironmentVariable(TaskCleanContextStore.RootOverrideEnvironmentVariable);
        int exitCode;
        try
        {
            Environment.SetEnvironmentVariable(TaskCleanContextStore.RootOverrideEnvironmentVariable, contextRoot);
            exitCode = await runner.ReattachAsync(slot, _deadline.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable(TaskCleanContextStore.RootOverrideEnvironmentVariable, previousRoot);
        }
        Assert.True(exitCode == (missingSession && !optionalOverflow ? 1 : 0),
            $"Runner exit {exitCode}\n{string.Join("\n", logs)}\n{server.LogBodies}\nCompletion reason: {server.CompletionReason}");
        var results = Path.Combine(work, "tasks", GitWorkspace.SafeSegment(lease.TaskKey), "results");
        var delivered = Assert.Single(Directory.GetFiles(results, "skill-delivery-*-delivered.json"));
        var evidence = JsonSerializer.Deserialize<RunSkillDeliveryEvidence>(await File.ReadAllTextAsync(delivered), json)!;
        Assert.Equal("studio/dotnet", Assert.Single(evidence.Receipt.Candidates).SkillId);
        if (optionalOverflow)
        {
            Assert.Empty(Directory.GetFiles(results, "skill-delivery-*-failed.json"));
            Assert.False(File.Exists(Path.Combine(results, "extension-arguments.txt")));
            var receiptPath = Assert.Single(Directory.GetFiles(results, "skill-selection-*-r2.json"));
            var receipt = JsonSerializer.Deserialize<RunSkillReceipt>(await File.ReadAllTextAsync(receiptPath), json)!;
            Assert.Equal(RunSkillSelection.OmittedBudget,
                receipt.Candidates.Single(candidate => candidate.SkillId == "studio/design").Reason);
            Assert.Single(server.Paths, path => path == "/api/runner/completion");
            return;
        }
        if (missingSession)
        {
            var failed = Assert.Single(Directory.GetFiles(results, "skill-delivery-*-failed.json"));
            var failure = JsonSerializer.Deserialize<RunSkillDeliveryEvidence>(await File.ReadAllTextAsync(failed), json)!;
            Assert.Equal("studio/design", Assert.Single(failure.Receipt.Candidates).SkillId);
            Assert.False(File.Exists(Path.Combine(results, "extension-arguments.txt")));
            using var completion = JsonDocument.Parse(server.CompletionBodies.ToString());
            Assert.Equal("Blocked", completion.RootElement.GetProperty("outcome").GetString());
            Assert.Contains("skill-extension-session-missing", server.CompletionBodies.ToString());
            Assert.Contains("raw facts, slot input session, or captured session", server.CompletionBodies.ToString());
            Assert.StartsWith("skill-extension-session-missing", server.SkillDeliveryFailure);
            return;
        }
        var arguments = await File.ReadAllTextAsync(Path.Combine(results, "extension-arguments.txt"));
        var argv = arguments.Split('\n');
        var resumeIndex = Array.IndexOf(argv, cli == "codex" ? "resume" : "-r");
        Assert.True(resumeIndex >= 0);
        Assert.Contains(session, argv.Skip(resumeIndex + 1));
        Assert.Equal(1, arguments.Split(session, StringSplitOptions.None).Length - 1);
        var file = Assert.Single(Directory.GetFiles(results, "skill-selection-*-r2.json"));
        var revised = JsonSerializer.Deserialize<RunSkillReceipt>(await File.ReadAllTextAsync(file), json)!;
        Assert.Equal(selection.Receipt.SelectionId, revised.SelectionId);
        Assert.Equal("extension", revised.Candidates.Single(candidate => candidate.SkillId == "studio/design").Reason);
        Assert.Single(server.Paths, path => path == "/api/runner/completion");
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Result_push_recovery_replays_the_original_rejection_without_settling_the_unacknowledged_slot()
    {
        PlatformGate.LinuxOnly("the test remote rejects pushes with a POSIX Git hook");
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var options = Options(Path.Combine(_root, "runner-work"), Path.Combine(_root, "state"), origin);
        var lease = Lease(attemptId: "rat-rejected-push") with { AuthorityEpoch = 7 };
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "retained.txt"), "finished work");
        var hook = Path.Combine(origin, "hooks", "pre-receive");
        ExecutableScript.Write(hook, "#!/bin/sh\necho 'protected branch' >&2\nexit 1\n");

        var store = new RunnerStateStore(options.StateDir);
        var slot = store.Create(lease.TaskKey, lease, workspace.RepoPath);
        slot = store.Save(slot with { BaseSha = workspace.BaseSha, Phase = "running" });
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        await File.WriteAllTextAsync(Path.Combine(slot.WorkerDirectory, "result.json"),
            JsonSerializer.Serialize(new DetachedJobResult(0, "[[TASK_DONE]]", "", false, lease.AcquiredAt), json));
        foreach (var root in new[] { options.StateDir, options.WorkDir })
            await File.WriteAllTextAsync(Path.Combine(root, "result-push-outbox"), "Blocks directory creation.");

        var server = new RunnerApiHandler(lease) { RejectResultPushReceipt = true };
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var runner = new RemoteTaskRunner(options, client, _ => { }, store);

        Assert.Equal(1, await runner.ReattachAsync(slot, _deadline.Token));
        Assert.Equal(slot.AttemptId, Assert.Single(store.LoadAll()).AttemptId);
        Assert.True(Directory.Exists(workspace.RepoPath));
        Assert.DoesNotContain("/api/runner/completion", server.Paths);
        Assert.DoesNotContain("/api/runner/lease/release", server.Paths);
        var rejected = Assert.Single(server.ResultPushReceipts);
        Assert.Equal(slot.AttemptId, rejected.AttemptId);
        Assert.Equal(ResultPushRefusal.RemoteRejected, rejected.Refusal);
        Assert.Equal(ResultPushCustody.LocalWorktreeRetained, rejected.Custody);
        var head = await ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], workspace.RepoPath);
        Assert.True(head.Success, head.StdErr);
        Assert.Equal(head.StdOut.Trim(), rejected.LocalSha);
        Assert.StartsWith("refs/heads/agent-studio/salvage/", rejected.Ref);

        server.RejectResultPushReceipt = false;
        await new MonolithResultPushOutbox(options, client, _ => { }).ReplayAsync(_deadline.Token);
        await new MonolithResultPushOutbox(options, client, _ => { }).ReplayAsync(_deadline.Token);
        Assert.Equal(new[] { rejected, rejected }, server.ResultPushReceipts);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Restarted_runner_follows_fake_job_and_delivers_completion_without_a_zombie_lease()
    {
        var origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        await CreateOriginAsync(origin, seed);
        var work = Path.Combine(_root, "runner-work");
        var stateRoot = Path.Combine(_root, "state");
        var options = Options(work, stateRoot, origin, useCarStub: true);
        var lease = Lease();
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        var results = Path.Combine(work, "tasks", GitWorkspace.SafeSegment(lease.TaskKey), "results");
        Directory.CreateDirectory(results);

        var originalStore = new RunnerStateStore(stateRoot);
        var slot = originalStore.Create(lease.TaskKey, lease, workspace.RepoPath);
        var process = DurableAgentProcess.Start(
            options, slot.WorkerDirectory, workspace.RepoPath, "", results);
        originalStore.Save(slot with
        {
            ProcessId = process.ProcessId,
            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
            Phase = "running",
        });

        var replacementStore = new RunnerStateStore(stateRoot);
        var recovered = Assert.Single(replacementStore.LoadAll());
        Assert.True(DurableAgentProcess.VerifyLive(recovered, out var proof), proof);
        var server = new RunnerApiHandler(lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var replacement = new RemoteTaskRunner(options, client, _ => { }, replacementStore);

        var exitCode = await replacement.ReattachAsync(recovered, _deadline.Token);

        Assert.Equal(0, exitCode);
        Assert.Contains("/api/runner/lease/renew", server.Paths);
        Assert.Contains("/api/runner/logs", server.Paths);
        Assert.Contains("/api/runner/completion", server.Paths);
        Assert.Contains("/api/runner/lease/release", server.Paths);
        Assert.Contains("[[TASK_DONE]]", server.LogBodies.ToString());
        Assert.Empty(replacementStore.LoadAll());
        Assert.False(Directory.Exists(workspace.RepoPath));
    }

    [SkippableTheory]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [InlineData("salvage")]
    [InlineData("results")]
    public async Task Legacy_finalization_rechecks_unverified_publication_without_parking_or_releasing(string refKind)
    {
        PlatformGate.LinuxOnly("the fake remote uses an executable POSIX pre-receive hook");
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var work = Path.Combine(_root, "runner-work");
        var stateRoot = Path.Combine(_root, "state");
        var options = Options(work, stateRoot, origin);
        var lease = Lease(attemptId: "attempt-legacy-refusal");
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(workspace.RepoPath, "finished.txt"), "finished work");
        var results = Path.Combine(work, "tasks", GitWorkspace.SafeSegment(lease.TaskKey), "results");
        Directory.CreateDirectory(results);

        var store = new RunnerStateStore(stateRoot);
        var slot = store.Create(lease.TaskKey, lease, workspace.RepoPath);
        Directory.CreateDirectory(slot.WorkerDirectory);
        await File.WriteAllTextAsync(Path.Combine(slot.WorkerDirectory, "result.json"),
            System.Text.Json.JsonSerializer.Serialize(
                new DetachedJobResult(0, "[[TASK_DONE]]", "", false, lease.AcquiredAt),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        slot = store.Save(slot with
        {
            BaseSha = workspace.BaseSha,
            Phase = FinalizationRetryPolicy.Phase,
            FinalizationStage = FinalizationRetryPolicy.ResultReadyStage,
        });

        var hook = Path.Combine(origin, "hooks", "pre-receive");
        var refusedRefFile = Path.Combine(origin, "refused-ref");
        ExecutableScript.Write(hook, $$"""
            #!/bin/sh
            read old new ref
            case "$ref" in
              refs/heads/agent-studio/{{refKind}}/*)
                printf '%s:%s' "$new" "$ref" > refused-ref
                echo 'Temporary receiver failure' >&2
                exit 1 ;;
            esac
            exit 0
            """);

        var server = new RunnerApiHandler(lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var offlineOrigin = origin + ".offline";
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var runner = new RemoteTaskRunner(options, client, logs.Enqueue, store)
        {
            PushRecovery = new RepositoryPushRecovery(async (_, _) =>
            {
                if (Directory.Exists(offlineOrigin)) return;

                // Model a receiver that published the ref before the runner
                // could verify it, followed by an outage across two drives.
                var refspec = await File.ReadAllTextAsync(refusedRefFile);
                File.Delete(hook);
                await GitAsync(workspace.RepoPath, "push", origin, refspec);
                Directory.Move(origin, offlineOrigin);
            }),
        };

        Assert.Equal(5, await runner.ReattachAsync(slot, _deadline.Token));
        var deferred = Assert.Single(store.LoadAll());
        Assert.Equal(FinalizationRetryPolicy.Phase, deferred.Phase);
        Assert.Equal(1, deferred.Finalization?.Attempts);
        Assert.Equal(5, await runner.ReattachAsync(deferred, _deadline.Token));

        deferred = Assert.Single(store.LoadAll());
        Assert.Equal(slot.AttemptId, deferred.AttemptId);
        Assert.Equal(2, deferred.Finalization?.Attempts);
        Assert.True(Directory.Exists(workspace.RepoPath));
        Assert.DoesNotContain("/api/runner/completion", server.Paths);
        Assert.DoesNotContain("/api/runner/lease/release", server.Paths);

        Directory.Move(offlineOrigin, origin);
        Assert.Equal(0, await runner.ReattachAsync(deferred, _deadline.Token));
        Assert.Single(server.Paths, path => path == "/api/runner/completion");
        Assert.Single(server.Paths, path => path == "/api/runner/lease/release");
        Assert.Single(logs, line => line.StartsWith("worktree-push-refused ", StringComparison.Ordinal));
        using var completion = System.Text.Json.JsonDocument.Parse(server.CompletionBodies.ToString());
        Assert.Equal("Done", completion.RootElement.GetProperty("outcome").GetString());
        Assert.False(Directory.Exists(workspace.RepoPath));
        Assert.Empty(store.LoadAll());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Permission_failure_after_worker_start_does_not_release_as_results_preparation()
    {
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var work = Path.Combine(_root, "runner-work");
        var stateRoot = Path.Combine(_root, "state");
        var options = Options(work, stateRoot, origin);
        var lease = Lease();
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        var results = Path.Combine(work, "tasks", GitWorkspace.SafeSegment(lease.TaskKey), "results");
        Directory.CreateDirectory(results);

        var store = new RunnerStateStore(stateRoot);
        var slot = store.Create(lease.TaskKey, lease, workspace.RepoPath);
        var process = DurableAgentProcess.Start(
            options, slot.WorkerDirectory, workspace.RepoPath, "", results);
        slot = store.Save(slot with
        {
            ProcessId = process.ProcessId,
            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
            Phase = "running",
        });

        var server = new RunnerApiHandler(lease, unauthorizedOnCompletion: true);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var runner = new RemoteTaskRunner(options, client, _ => { }, store);

        // A reattached attempt whose handoff fails stays deliverable (AGT-4545): the
        // failure is scheduled for retry instead of leaving the runner.
        Assert.Equal(5, await runner.ReattachAsync(slot, _deadline.Token));

        Assert.Contains("/api/runner/completion", server.Paths);
        Assert.DoesNotContain("runner-results-handling-failed", server.ReleaseBodies.ToString());
        Assert.DoesNotContain("/api/runner/lease/release", server.Paths);
        var deferred = Assert.Single(store.LoadAll());
        Assert.Equal(FinalizationRetryPolicy.Phase, deferred.Phase);
        Assert.Contains("state journal denied after worker start", deferred.Finalization!.LastReason);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public async Task Restarted_runner_completes_with_the_base_sha_recorded_before_the_restart()
    {
        // Only the process that prepared the worktree observes its start commit.
        // A replacement daemon reattaches to a fresh GitWorkspace, so without the
        // persisted base SHA every completion after a daemon restart would carry
        // no Result-Envelope trio at all.
        var origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        await CreateOriginAsync(origin, seed);
        var work = Path.Combine(_root, "runner-work");
        var stateRoot = Path.Combine(_root, "state");
        var options = Options(work, stateRoot, origin, useCarStub: true);
        var lease = Lease(attemptId: "rat-reattach-envelope");
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        var baseSha = workspace.BaseSha;
        Assert.False(string.IsNullOrWhiteSpace(baseSha));
        var results = Path.Combine(work, "tasks", GitWorkspace.SafeSegment(lease.TaskKey), "results");
        Directory.CreateDirectory(results);

        var originalStore = new RunnerStateStore(stateRoot);
        var slot = originalStore.Create(lease.TaskKey, lease, workspace.RepoPath);
        Assert.Null(slot.BaseSha);
        var process = DurableAgentProcess.Start(
            options, slot.WorkerDirectory, workspace.RepoPath, "", results);
        originalStore.Save(slot with
        {
            ProcessId = process.ProcessId,
            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
            BaseSha = baseSha,
            Phase = "running",
        });

        var replacementStore = new RunnerStateStore(stateRoot);
        var recovered = Assert.Single(replacementStore.LoadAll());
        Assert.Equal(baseSha, recovered.BaseSha);
        var server = new RunnerApiHandler(lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var replacement = new RemoteTaskRunner(options, client, _ => { }, replacementStore);

        await replacement.ReattachAsync(recovered, _deadline.Token);

        // Deliberately no assertion on the run outcome: the envelope trio is
        // assembled from the workspace and teardown facts on every completion,
        // and only the base SHA is under test here.
        Assert.Contains("/api/runner/completion", server.Paths);
        using var completion = System.Text.Json.JsonDocument.Parse(server.CompletionBodies.ToString());
        Assert.Equal(baseSha, completion.RootElement.GetProperty("baseSha").GetString());
        Assert.False(
            string.IsNullOrWhiteSpace(completion.RootElement.GetProperty("immutableResultRef").GetString()),
            "the restored base SHA must complete the envelope trio, not stand alone");
    }

    [Fact]
    public void Persisted_slot_state_written_before_the_base_sha_field_still_loads()
    {
        // Persistence compatibility: a daemon upgraded mid-flight must keep
        // reading the slot files its predecessor wrote (no field -> null -> the
        // pre-fix behaviour), never fail startup on them.
        var stateRoot = Path.Combine(_root, "legacy-state");
        Directory.CreateDirectory(stateRoot);
        var lease = Lease();
        File.WriteAllText(
            Path.Combine(stateRoot, $"{GitWorkspace.SafeSegment(lease.TaskKey)}.slot.json"),
            $$"""
            {
              "taskKey": "{{lease.TaskKey}}",
              "attemptId": "{{lease.LeaseId}}",
              "lease": {{System.Text.Json.JsonSerializer.Serialize(lease, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))}},
              "runId": null,
              "leaseInstanceId": null,
              "projectId": null,
              "repositoryUrl": null,
              "defaultBranch": null,
              "taskKind": null,
              "worktreePath": "{{Path.Combine(_root, "legacy-worktree").Replace("\\", "\\\\")}}",
              "workerDirectory": "{{Path.Combine(stateRoot, "worker").Replace("\\", "\\\\")}}",
              "processId": null,
              "processStartedAtUtc": null,
              "lastOutputSequence": 0,
              "phase": "running",
              "updatedAtUtc": "2026-07-01T00:00:00Z"
            }
            """);

        var recovered = Assert.Single(new RunnerStateStore(stateRoot).LoadAll());

        Assert.Equal(lease.TaskKey, recovered.TaskKey);
        Assert.Null(recovered.BaseSha);
    }

    [Fact]
    public void Reattached_workspace_reports_the_restored_base_sha()
    {
        var options = Options(
            Path.Combine(_root, "runner-work"),
            Path.Combine(_root, "state"),
            Path.Combine(_root, "unused-origin.git"));

        Assert.Null(new GitWorkspace(options, "AGT-BASE", _ => { }).BaseSha);
        Assert.Equal(
            "0f1e2d3c4b5a69780f1e2d3c4b5a69780f1e2d3c",
            new GitWorkspace(
                options,
                "AGT-BASE",
                _ => { },
                restoredBaseSha: " 0f1e2d3c4b5a69780f1e2d3c4b5a69780f1e2d3c ").BaseSha);
    }

    [Fact]
    public async Task Restarted_runner_releases_a_dead_job_instead_of_adopting_its_lease()
    {
        var work = Path.Combine(_root, "runner-work");
        var stateRoot = Path.Combine(_root, "state");
        var worktree = Path.Combine(work, "dead-worktree");
        Directory.CreateDirectory(worktree);
        var options = Options(work, stateRoot, Path.Combine(_root, "unused-origin.git"));
        var lease = Lease();
        var originalStore = new RunnerStateStore(stateRoot);
        originalStore.Create(lease.TaskKey, lease, worktree);

        var replacementStore = new RunnerStateStore(stateRoot);
        var recovered = Assert.Single(replacementStore.LoadAll());
        Assert.False(DurableAgentProcess.VerifyLive(recovered, out var reason));
        Assert.Contains("no persisted process identity", reason);

        var server = new RunnerApiHandler(lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var replacement = new RemoteTaskRunner(options, client, _ => { }, replacementStore);

        var released = await replacement.ReleaseDeadAsync(recovered, reason).WaitAsync(_deadline.Token);

        Assert.True(released);
        Assert.Equal(["/api/runner/lease/release"], server.Paths);
        Assert.Empty(replacementStore.LoadAll());
    }

    [Fact]
    public async Task Restarted_runner_accepts_an_expired_dead_job_lease_as_already_released()
    {
        var work = Path.Combine(_root, "runner-work");
        var stateRoot = Path.Combine(_root, "state");
        var worktree = Path.Combine(work, "expired-dead-worktree");
        Directory.CreateDirectory(worktree);
        var options = Options(work, stateRoot, Path.Combine(_root, "unused-origin.git"));
        var lease = Lease();
        var originalStore = new RunnerStateStore(stateRoot);
        originalStore.Create(lease.TaskKey, lease, worktree);

        var replacementStore = new RunnerStateStore(stateRoot);
        var recovered = Assert.Single(replacementStore.LoadAll());
        var server = new RunnerApiHandler(lease, releaseOutcome: "Expired");
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var replacement = new RemoteTaskRunner(options, client, _ => { }, replacementStore);

        var released = await replacement.ReleaseDeadAsync(recovered, "lease expired during daemon downtime")
            .WaitAsync(_deadline.Token);

        Assert.True(released);
        Assert.Equal(["/api/runner/lease/release"], server.Paths);
        Assert.Empty(replacementStore.LoadAll());
    }

    [Fact]
    public async Task Finalization_redrive_answered_StaleToken_for_a_revoked_attempt_stops_and_releases_the_slot()
    {
        // AGT-5306: kori-coding redrove AGT-4996 more than 9800 times because the
        // finalization custody renewal of a revoked attempt answered StaleToken.
        var origin = Path.Combine(_root, "origin.git");
        await CreateOriginAsync(origin, Path.Combine(_root, "seed"));
        var work = Path.Combine(_root, "runner-work");
        var stateRoot = Path.Combine(_root, "state");
        var options = Options(work, stateRoot, origin);
        var lease = Lease(attemptId: "run_b0cfaee45dcd43da92b85346d9ce005a") with { AuthorityEpoch = 3 };
        var workspace = new GitWorkspace(options, lease.TaskKey, _ => { });
        await workspace.PrepareAsync(_deadline.Token);
        var store = new RunnerStateStore(stateRoot);
        var slot = store.Create(lease.TaskKey, lease, workspace.RepoPath);
        Directory.CreateDirectory(slot.WorkerDirectory);
        await File.WriteAllTextAsync(Path.Combine(slot.WorkerDirectory, "result.json"),
            JsonSerializer.Serialize(new DetachedJobResult(0, "[[TASK_DONE]]", "", false, lease.AcquiredAt),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        slot = store.Save(slot with
        {
            BaseSha = workspace.BaseSha,
            Phase = FinalizationRetryPolicy.Phase,
            FinalizationStage = FinalizationRetryPolicy.ResultReadyStage,
            Finalization = FinalizationRetryPolicy.Schedule(
                null, "HTTP 409: StaleToken", null, new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc)),
        });
        var server = new RunnerApiHandler(lease, renewRefusal: RemoteTaskRunner.StaleTokenOutcome);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var runner = new RemoteTaskRunner(options, client, logs.Enqueue, store);

        Assert.Equal(3, await runner.ReattachAsync(slot, _deadline.Token));

        Assert.Empty(store.LoadAll());
        Assert.Contains("/api/runner/lease/renew", server.Paths);
        Assert.DoesNotContain("/api/runner/completion", server.Paths);
        Assert.DoesNotContain(logs, line => line.StartsWith("coding-finalization-deferred ", StringComparison.Ordinal));
        Assert.Single(logs, line => line.StartsWith("coding-finalization-displaced ", StringComparison.Ordinal)
                                    && line.Contains($"attempt={lease.AttemptId}", StringComparison.Ordinal)
                                    && line.Contains("outcome=StaleToken", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deadline_exhausted_generation_is_released_with_the_honest_outcome()
    {
        var work = Path.Combine(_root, "runner-work");
        var stateRoot = Path.Combine(_root, "state");
        var worktree = Path.Combine(work, "deadline-worktree");
        Directory.CreateDirectory(worktree);
        var options = Options(work, stateRoot, Path.Combine(_root, "unused-origin.git"));
        var lease = Lease();
        var store = new RunnerStateStore(stateRoot);
        var slot = store.Create(lease.TaskKey, lease, worktree);
        slot = store.Save(slot with { Phase = "authority-deadline-exhausted" });
        var server = new RunnerApiHandler(lease);
        using var http = new HttpClient(server) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, options.RunnerId);
        var replacement = new RemoteTaskRunner(options, client, _ => { }, store);

        var released = await replacement.ReleaseDeadAsync(
            slot,
            "local autonomy deadline exhausted after generation death proof").WaitAsync(_deadline.Token);

        Assert.True(released);
        using var body = System.Text.Json.JsonDocument.Parse(server.ReleaseBodies.ToString());
        Assert.Equal(
            "authority-deadline-exhausted",
            body.RootElement.GetProperty("outcome").GetString());
        Assert.Empty(store.LoadAll());
    }

    private static RunnerOptions Options(string work, string stateRoot, string origin, bool useCarStub = false, string? customCli = null, bool liveProbe = false) => new()
    {
        ServerUrl = "http://task-server",
        RunnerId = "runner-restart-test",
        RunnerName = "runner-restart-test",
        Hostname = "test-host",
        BackendName = "test",
        GitRemote = origin,
        GitPushRemote = origin,
        WorkDir = work,
        StateDir = stateRoot,
        BaseBranch = "main",
        ClaudeCliBin = liveProbe ? "claude" : customCli ?? (useCarStub
            ? CarStubCli.Write(stateRoot, "sleep 1; printf 'reattached-output\\n[[TASK_DONE]]\\n'")
            : "claude-not-started"),
        CodexCliBin = liveProbe ? "codex" : customCli ?? "codex-not-started",
        TtlSeconds = liveProbe ? 600 : 120,
        HeartbeatSeconds = 30,
        RunTimeoutSeconds = liveProbe ? 180 : 10,
        HostMaxParallelism = 1,
        PollSeconds = 1,
    };

    private static RunLeaseInfoDto Lease(string? attemptId = null) => new(
        "AGT-REATTACH",
        "runner-restart-test",
        "runner-restart-test",
        "test-host",
        Environment.ProcessId,
        "test",
        "lease-reattach",
        7,
        DateTime.UtcNow,
        DateTime.UtcNow.AddMinutes(2),
        attemptId);

    private static async Task CreateOriginAsync(string origin, string seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(origin)!);
        await GitAsync(_root: Path.GetDirectoryName(origin)!, "init", "--bare", origin);
        await GitAsync(_root: Path.GetDirectoryName(seed)!, "init", seed);
        await GitAsync(seed, "config", "user.name", "Runner Test");
        await GitAsync(seed, "config", "user.email", "runner@example.invalid");
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed\n");
        await GitAsync(seed, "add", "README.md");
        await GitAsync(seed, "commit", "-m", "seed");
        await GitAsync(seed, "branch", "-M", "main");
        await GitAsync(seed, "remote", "add", "origin", origin);
        await GitAsync(seed, "push", "-u", "origin", "main");
        await GitAsync(origin, "symbolic-ref", "HEAD", "refs/heads/main");
    }

    private static async Task GitAsync(string _root, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, _root, ct: CancellationToken.None);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', args)} failed: {result.StdErr}");
    }

    private sealed class RunnerApiHandler(
        RunLeaseInfoDto lease,
        string releaseOutcome = "Released",
        bool unauthorizedOnCompletion = false,
        string? taskPrompt = null,
        string? renewRefusal = null) : HttpMessageHandler
    {
        private readonly object _gate = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> Paths { get; } = new();
        public StringBuilder LogBodies { get; } = new();
        public List<CliOutputLine> OutputLines { get; } = [];
        public string? ReleaseOutcome { get; private set; }
        public string? CompletionOutcome { get; private set; }
        public string? CompletionReason { get; private set; }
        public string? SkillDeliveryFailure { get; private set; }
        public StringBuilder CompletionBodies { get; } = new();
        public StringBuilder ReleaseBodies { get; } = new();
        public List<ResultPushReceipt> ResultPushReceipts { get; } = [];
        public bool RejectResultPushReceipt { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_gate)
            {
                Paths.Enqueue(path);
                if (path == "/api/runner/logs")
                {
                    LogBodies.Append(body);
                    if (taskPrompt is not null)
                    {
                        var ingest = JsonSerializer.Deserialize<LogIngestRequest>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                        if (ingest is not null) OutputLines.AddRange(ingest.Lines);
                    }
                }
                if (path == "/api/runner/completion")
                {
                    CompletionBodies.Append(body);
                    if (taskPrompt is not null)
                    {
                        using var completion = JsonDocument.Parse(body);
                        CompletionOutcome = completion.RootElement.GetProperty("outcome").GetString();
                        if (completion.RootElement.TryGetProperty("reason", out var reason))
                            CompletionReason = reason.GetString();
                        if (completion.RootElement.TryGetProperty("outcomeDecision", out var decision)
                            && decision.ValueKind == JsonValueKind.Object
                            && decision.TryGetProperty("rawFacts", out var facts)
                            && facts.ValueKind == JsonValueKind.Object
                            && facts.TryGetProperty("skillDeliveryFailure", out var failure))
                            SkillDeliveryFailure = failure.GetString();
                    }
                }
                if (path == "/api/runner/lease/release")
                {
                    ReleaseBodies.Append(body);
                    if (taskPrompt is not null) ReleaseOutcome = JsonSerializer.Deserialize<RunLeaseReleaseRequest>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))?.Outcome;
                }
            }

            if (unauthorizedOnCompletion && path == "/api/runner/completion")
                throw new UnauthorizedAccessException("state journal denied after worker start");

            if (path == "/api/runner/logs"
                && JsonSerializer.Deserialize<LogIngestRequest>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    ?.ResultPush is { } receipt)
            {
                lock (_gate) ResultPushReceipts.Add(receipt);
                return new HttpResponseMessage(RejectResultPushReceipt ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"message":"result push receipt"}""", Encoding.UTF8, "application/json"),
                };
            }

            var json = path switch
            {
                var promptPath when promptPath == $"/api/tasks/{lease.TaskKey}/files/prompt.md"
                    && taskPrompt is not null => taskPrompt,
                "/api/runner/artifacts/limits" => JsonSerializer.Serialize(new ArtifactTransferLimitsResponse(1_000_000, 1_000_000, 1_000_000),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                "/api/runner/lease/renew" when renewRefusal is not null => $$"""
                    {"outcome":"{{renewRefusal}}","granted":false,"message":"The operator revoked this run."}
                    """,
                "/api/runner/lease/renew" => $$"""
                    {"outcome":"Renewed","granted":true,"lease":{{LeaseJson(lease)}}}
                    """,
                "/api/runner/logs" => $$"""
                    {"taskKey":"{{lease.TaskKey}}","appended":2}
                    """,
                "/api/runner/artifacts" => $$"""
                    {"taskKey":"{{lease.TaskKey}}","uploaded":0,"files":[],"resultDocumentGenerated":true,"resultDocumentStatus":"generated"}
                    """,
                "/api/runner/completion" => $$"""
                    {"taskKey":"{{lease.TaskKey}}","outcome":"Done","targetState":"4-auto-review"}
                    """,
                "/api/runner/lease/release" => $$"""
                    {"outcome":"{{releaseOutcome}}","granted":false,"lease":{{LeaseJson(lease)}}}
                    """,
                _ => "{}",
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }

        private static string LeaseJson(RunLeaseInfoDto value)
            => System.Text.Json.JsonSerializer.Serialize(value, new System.Text.Json.JsonSerializerOptions(
                System.Text.Json.JsonSerializerDefaults.Web));
    }

    public void Dispose()
    {
        ResilientDirectory.TryDelete(_root);
        _deadline.Dispose();
    }
}
