using System.Net;
using System.Net.Http.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class RemoteTaskRunnerClaimGuardTests : IDisposable
{
    private readonly string _workDir = Path.Combine(
        Path.GetTempPath(), "agent-runner-claim-guard-" + Guid.NewGuid().ToString("N"));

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

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); }
        catch { /* best effort */ }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<RunLeaseReleaseRequest> Releases { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            lock (Paths) Paths.Add(path);
            if (path == "/api/runner/lease/release")
                Releases.Add((await request.Content!.ReadFromJsonAsync<RunLeaseReleaseRequest>(cancellationToken))!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(path switch
                {
                    "/api/runner/artifacts/limits" => """{"maxRequestBodyBytes":1048576,"maxFileBytes":1048576,"maxTotalBytes":1048576}""",
                    "/api/runner/lease/renew" => """{"outcome":"Renewed","granted":true,"lease":null}""",
                    _ => """{"outcome":"Released","granted":false,"lease":null}""",
                }),
            };
        }
    }
}
