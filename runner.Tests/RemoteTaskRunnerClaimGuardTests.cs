using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RemoteTaskRunnerClaimGuardTests : IDisposable
{
    private readonly string _workDir = Path.Combine(
        Path.GetTempPath(), "agent-runner-claim-guard-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Gemini_workspace_write_claim_without_a_sandbox_releases_before_checkout()
    {
        if (!OperatingSystem.IsLinux()) return;
        Directory.CreateDirectory(_workDir);
        var agy = Path.Combine(_workDir, "agy");
        await File.WriteAllTextAsync(agy, """
            #!/bin/sh
            [ "$AGY_CLI_DISABLE_AUTO_UPDATE" = true ] || exit 91
            if [ "$1" = --version ]; then
                echo 1.5.30
                exit 0
            fi
            printf '%s\n' "$@" >> "$0.calls"
            printf '%s\n' '{"event":"result","result":{"status":"SUCCESS","response":"UNAVAILABLE"}}'
            """);
        File.SetUnixFileMode(agy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-test");
        var runner = new RemoteTaskRunner(new RunnerOptions
        {
            ServerUrl = "http://task-server", RunnerId = "runner-test", RunnerName = "runner-test",
            Hostname = "test-host", BackendName = "test", WorkDir = Path.Combine(_workDir, "work"),
            StateDir = Path.Combine(_workDir, "state"), BaseBranch = "main", AgyCliBin = agy,
        }, client, _ => { });
        var lease = new RunLeaseInfoDto(
            "QS-47", "runner-test", "runner-test", "test-host", 123, "test",
            "lease-4", 10, DateTime.UnixEpoch, DateTime.UnixEpoch.AddMinutes(2));
        var spec = new RunSpecDto(CliType: "gemini", PermissionMode: "workspace-write");

        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Equal(2, await runner.RunClaimedAsync(lease.TaskKey, lease, CancellationToken.None,
                projectId: "PROJ-016", repositoryUrl: "https://example.test/repo.git", runSpec: spec));

        Assert.Equal(2, handler.Releases.Count);
        Assert.All(handler.Releases, release => Assert.Equal("agy-sandbox-unavailable", release.Outcome));
        Assert.False(Directory.Exists(Path.Combine(_workDir, "work", "PROJ-016")));
        var calls = await File.ReadAllLinesAsync(agy + ".calls");
        Assert.Single(calls, line => line == "--sandbox");
    }

    [Fact]
    public async Task Project_claim_without_repository_url_is_released_before_clone_creation()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-test");
        var logs = new List<string>();
        var runner = new RemoteTaskRunner(new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            GitRemote = Path.Combine(_workDir, "fallback-fetch.git"),
            GitPushRemote = "git@github.com-agentstudio:agent-orc/agent-studio.git",
            WorkDir = _workDir,
            StateDir = Path.Combine(_workDir, "state"),
            BaseBranch = "main",
            ClaudeCliBin = "test",
        }, client, logs.Add);
        var lease = new RunLeaseInfoDto(
            "QS-42", "runner-test", "runner-test", "test-host", 123, "test",
            "lease-1", 7, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(2));

        var exitCode = await runner.RunClaimedAsync(
            "QS-42", lease, CancellationToken.None,
            projectId: "PROJ-016", repositoryUrl: null);

        Assert.Equal(2, exitCode);
        Assert.False(Directory.Exists(Path.Combine(_workDir, "PROJ-016")));
        Assert.Contains(logs, line => line ==
            "remote-runner-project-not-remote-capable projectId=PROJ-016 " +
            "task=QS-42 reason=repository-url-not-configured");
        Assert.Equal(["/api/runner/lease/release"], handler.Paths);
    }

    [Fact]
    public async Task Workstation_rejects_an_unapproved_local_source_before_creating_a_worker()
    {
        var allowed = Path.Combine(_workDir, "allowed");
        var denied = Path.Combine(_workDir, "denied");
        Directory.CreateDirectory(allowed);
        Directory.CreateDirectory(denied);
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-test");
        var logs = new List<string>();
        var runner = new RemoteTaskRunner(new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            IsWorkstation = true,
            WorkstationRepositoryRoots = [new WorkstationRepositoryRoot("local", allowed)],
            WorkDir = Path.Combine(_workDir, "work"),
            StateDir = Path.Combine(_workDir, "state"),
            BaseBranch = "main",
            ClaudeCliBin = "test",
        }, client, logs.Add);
        var lease = new RunLeaseInfoDto(
            "QS-43", "runner-test", "runner-test", "test-host", 123, "test",
            "lease-2", 8, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(2));

        var exitCode = await runner.RunClaimedAsync(
            "QS-43", lease, CancellationToken.None,
            projectId: "PROJ-016", repositoryUrl: denied);

        Assert.Equal(2, exitCode);
        Assert.Equal(["/api/runner/lease/release"], handler.Paths);
        Assert.Contains(logs, line => line.Contains("local-repository-root-not-authorized"));
        Assert.False(Directory.Exists(Path.Combine(_workDir, "work", "PROJ-016")));
    }

    [Fact]
    public async Task Workstation_rejects_a_missing_required_tool_before_creating_a_worker()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-test");
        var logs = new List<string>();
        var runner = new RemoteTaskRunner(new RunnerOptions
        {
            ServerUrl = "http://task-server",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            IsWorkstation = true,
            WorkstationRequiredTools = ["absent-workstation-tool-2940"],
            WorkDir = Path.Combine(_workDir, "work"),
            StateDir = Path.Combine(_workDir, "state"),
            BaseBranch = "main",
            ClaudeCliBin = "test",
        }, client, logs.Add);
        var lease = new RunLeaseInfoDto(
            "QS-44", "runner-test", "runner-test", "test-host", 123, "test",
            "lease-3", 9, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(2));

        var exitCode = await runner.RunClaimedAsync(
            "QS-44", lease, CancellationToken.None,
            projectId: "PROJ-016", repositoryUrl: "https://example.test/repo.git");

        Assert.Equal(2, exitCode);
        Assert.Equal(["/api/runner/lease/release"], handler.Paths);
        Assert.Contains(logs, line => line.Contains("workstation-tool-unavailable"));
        Assert.False(Directory.Exists(Path.Combine(_workDir, "work", "PROJ-016")));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Incompatible_continuation_releases_with_a_delivery_finding_before_launch()
    {
        var source = Path.Combine(_workDir, "repository");
        Directory.CreateDirectory(Path.Combine(source, ".agent-studio"));
        async Task<string> Git(params string[] args)
        {
            var result = await ProcessRunner.RunAsync("git", args, workingDirectory: source);
            Assert.True(result.Success, result.StdErr);
            return result.StdOut.Trim();
        }
        await Git("init", "-b", "main");
        await Git("config", "user.name", "Test");
        await Git("config", "user.email", "test@example.invalid");
        var definition = Path.Combine(source, ProjectPreparationPaths.Definition);
        File.WriteAllText(definition, "schemaVersion: 1\nstack: [shell]\ncommands:\n  prepare: .agent-studio/prepare\n");
        File.WriteAllText(Path.Combine(source, ProjectPreparationPaths.Script), "#!/bin/sh\nexit 99\n");
        await Git("add", ".");
        await Git("commit", "-m", "supported definition");
        await Git("checkout", "-b", "delivery");
        File.AppendAllText(definition, "futureStageResources: []\n");
        await Git("commit", "-am", "definition needs a newer reader");
        var delivery = await Git("rev-parse", "HEAD");
        await Git("checkout", "main");

        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-test");
        var logs = new List<string>();
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server", RunnerId = "runner-test", RunnerName = "runner-test",
            Hostname = "test-host", BackendName = "test", WorkDir = Path.Combine(_workDir, "work"),
            StateDir = Path.Combine(_workDir, "state"), BaseBranch = "main", ClaudeCliBin = "unused",
        };
        var state = new RunnerStateStore(options.StateDir);
        var runner = new RemoteTaskRunner(options, client, logs.Add, state);
        var lease = new RunLeaseInfoDto(
            "QS-45", "runner-test", "runner-test", "test-host", 123, "test",
            "lease-4", 10, DateTime.UnixEpoch, DateTime.MaxValue);

        var exit = await runner.RunClaimedAsync(lease.TaskKey, lease, CancellationToken.None,
            projectId: "PROJ-016", repositoryUrl: source, defaultBranch: "main",
            continuationBaseRef: "refs/heads/delivery", continuationBaseSha: delivery);

        Assert.True(exit == 1, string.Join(Environment.NewLine, logs));
        var release = Assert.Single(handler.Releases);
        Assert.Equal(ProjectDefinitionIssueText.Incompatibility, release.Outcome);
        Assert.Contains("futureStageResources (line 5) [unknown-field]", release.Detail);
        Assert.Contains(ProjectDefinitionIssueText.CompatibilityRecovery, release.Detail);
        Assert.DoesNotContain(logs, line => line.Contains("remote-claim-environment-failed"));
        Assert.Empty(state.LoadAll());
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Continue_round_hands_conflict_to_agent_without_running_repository_preparation()
    {
        PlatformGate.LinuxOnly("The prepare command uses a POSIX shell.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var source = Path.Combine(_workDir, "repository");
        Directory.CreateDirectory(Path.Combine(source, ".agent-studio"));

        async Task<string> GitIn(string directory, params string[] args)
        {
            var result = await ProcessRunner.RunAsync("git", args, workingDirectory: directory, ct: deadline.Token);
            Assert.True(result.Success, result.StdErr);
            return result.StdOut.Trim();
        }
        Task<string> Git(params string[] args) => GitIn(source, args);

        await Git("init", "-b", "main");
        await Git("config", "user.name", "Runner Test");
        await Git("config", "user.email", "runner@example.invalid");
        await File.WriteAllTextAsync(Path.Combine(source, ProjectPreparationPaths.Definition), """
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
            """, deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(source, ProjectPreparationPaths.Script), """
            #!/bin/sh
            touch prepare-started
            if grep -q '^<<<<<<< ' prepare-input.txt; then
                echo 'prepare read conflict markers' >&2
                exit 1
            fi
            """, deadline.Token);
        var input = Path.Combine(source, "prepare-input.txt");
        await File.WriteAllTextAsync(input, "original\n", deadline.Token);
        await Git("add", ".");
        await Git("commit", "-m", "Add preparation input");
        await Git("checkout", "-b", "delivery");
        await File.WriteAllTextAsync(input, "delivery\n", deadline.Token);
        await Git("commit", "-am", "Edit delivery input");
        var delivery = await Git("rev-parse", "HEAD");
        await Git("checkout", "main");
        await File.WriteAllTextAsync(input, "integration\n", deadline.Token);
        await Git("commit", "-am", "Edit integration input");
        var integration = await Git("rev-parse", "HEAD");

        var handler = new RecordingHandler { RefuseWorkerLaunch = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://task-server") };
        using var client = new TaskServerClient(http, "runner-test");
        var logs = new ConcurrentQueue<string>();
        var options = new RunnerOptions
        {
            ServerUrl = "http://task-server", RunnerId = "runner-test", RunnerName = "runner-test",
            Hostname = "test-host", BackendName = "test", WorkDir = Path.Combine(_workDir, "work"),
            StateDir = Path.Combine(_workDir, "state"), BaseBranch = "main",
            TtlSeconds = 120, HeartbeatSeconds = 30, ClaudeCliBin = "unused",
        };
        var runner = new RemoteTaskRunner(options, client, logs.Enqueue);
        var lease = new RunLeaseInfoDto(
            "QS-46", "runner-test", "runner-test", "test-host", 123, "test",
            "lease-5", 11, DateTime.UnixEpoch, DateTime.MaxValue, "continuation-conflict-attempt");

        var exit = await runner.RunClaimedAsync(lease.TaskKey, lease, deadline.Token,
            projectId: "PROJ-016", repositoryUrl: source, defaultBranch: "main",
            continuationBaseRef: "refs/heads/delivery", continuationBaseSha: delivery,
            continuationBaseReason: ContinuationBaseReasons.ContinueRoundResult);

        Assert.True(exit == 3, string.Join(Environment.NewLine, logs.Concat(handler.Releases.Select(r => r.Detail))));
        Assert.Equal("runner-launch-authority-rejected", Assert.Single(handler.Releases).Outcome);
        var checkout = Path.Combine(options.WorkDir, "PROJ-016", "worktrees", lease.TaskKey);
        Assert.False(File.Exists(Path.Combine(checkout, "prepare-started")));
        Assert.Equal(integration, await GitIn(checkout, "rev-parse", "MERGE_HEAD"));
        Assert.Equal("prepare-input.txt", await GitIn(checkout, "diff", "--name-only", "--diff-filter=U"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); }
        catch { /* best effort */ }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<RunLeaseReleaseRequest> Releases { get; } = [];
        public bool RefuseWorkerLaunch { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            lock (Paths) Paths.Add(path);
            if (path == "/api/runner/lease/release")
                Releases.Add((await request.Content!.ReadFromJsonAsync<RunLeaseReleaseRequest>(cancellationToken))!);
            if (path == "/api/runner/lease/renew" && RefuseWorkerLaunch
                && (await request.Content!.ReadFromJsonAsync<RunLeaseHeartbeatRequest>(cancellationToken))
                    ?.IdempotencyKey?.StartsWith("worker-launch:", StringComparison.Ordinal) == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"outcome":"InvalidState","granted":false}"""),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(path switch
                {
                    "/api/runner/artifacts/limits" => """{"maxRequestBodyBytes":1048576,"maxFileBytes":1048576,"maxTotalBytes":1048576}""",
                    "/api/runner/lease/renew" => """{"outcome":"Renewed","granted":true,"lease":null}""",
                    "/api/runner/logs" => """{"taskKey":"QS-46","appended":1}""",
                    "/api/tasks/QS-46/files/prompt.md" => "Continue the delivery.",
                    _ => """{"outcome":"Released","granted":false,"lease":null}""",
                }),
            };
        }
    }
}
