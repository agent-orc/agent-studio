using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using AgentStudio.TestSupport.Scenario;
using Xunit;
using static AgentStudio.TestSupport.BuiltProcessLauncher;
using static AgentStudio.TestSupport.ProcessWaiters;

namespace TaskServer.Tests;

/// <summary>
/// Drives the deployment regression scenario's `inproc` target: boots Task
/// Server and a real runner as sibling processes (the same pattern as
/// <see cref="TopologyTests"/>), then executes each step id from
/// <c>testsupport/scenario/steps.json</c> against them. One instance is used
/// for one full scenario run (smoke or full); steps mutate shared state as
/// they go, exactly like a real deployment rehearsal would.
/// </summary>
public sealed partial class ScenarioContext : IDisposable
{
    private const string CodingRunnerId = "scenario-coding-runner";
    private const string CodingHostId = "scenario-coding-host";
    private const string ReviewExecutorId = "scenario-review-executor";
    private const string ReviewHostId = "scenario-review-host";
    private const string OrchestrationEngineId = "scenario-orchestration-engine";
    private const string LegacyRunnerId = "scenario-legacy-runner";
    private const string LegacyHostId = "scenario-legacy-host";
    private const string LegacyProjectName = "scenario-legacy";
    private const string LegacyTaskFolder = "SCN-LEGACY-1";
    private const string LegacyHarnessClientId = "scenario-harness";

    private readonly string _root;
    private readonly ScenarioFixture _fixture;
    private readonly string _target;
    private readonly List<IDisposable> _disposables = [];
    private readonly List<Action> _cleanup = [];
    private readonly List<string> _ownedDockerContainers = [];

    private string _serverUrl = "";
    private string _studioBffUrl = "";
    private ManagedProcess _server = null!;
    private HttpClient _serverClient = null!;
    private string? _reviewCredential;
    private HttpClient? _engineClient;
    private string _dataDirectory = "";
    private string _bareRepositoryPath = "";
    private string _runnerCredential = "";
    private string _composeProject = "";
    private string _composeFile = "";
    private string _composeOverrideFile = "";
    private string _composeHostDirectory = "";
    private string _taskServerImage = "";
    private ManagedProcess? _runner;
    private string _fakeCliReleaseFile = "";
    private string _fakeCliPath = "";
    private ProjectDto _project = null!;
    private TaskDto _task = null!;
    private RunDto _codingRun = null!;
    private BackupResult _backupResult = null!;
    private string _backupLocalPath = "";

    private bool IsCompose => string.Equals(_target, "compose", StringComparison.Ordinal);

    private ScenarioContext(string root, ScenarioFixture fixture, string target)
    {
        _root = root;
        _fixture = fixture;
        _target = target;
    }

    public static async Task<ScenarioContext> CreateAsync(string root, ScenarioFixture fixture, string target = "inproc")
    {
        var context = new ScenarioContext(root, fixture, target);
        if (context.IsCompose)
            await context.ConnectToComposeAsync();
        else
            await context.StartServerAsync();
        return context;
    }

    public Task<string?> ExecuteAsync(string stepId) => stepId switch
    {
        "bootstrap-principals" => BootstrapPrincipalsAsync(),
        "register-runner" => RegisterRunnerAsync(),
        "create-task" => CreateTaskAsync(),
        "claim-task" => ClaimTaskAsync(),
        "run-coding-attempt" => RunCodingAttemptAsync(),
        "run-coding-attempt-legacy-plane" => RunLegacyPlaneCodingAttemptAsync(),
        "auto-review" => AutoReviewAsync(),
        "orchestrator-chat-turn" => OrchestratorChatTurnAsync(),
        "backup" => BackupAsync(),
        "restore-into-empty-store" => RestoreIntoEmptyStoreAsync(),
        _ => throw new NotSupportedException($"No scenario step handler is registered for '{stepId}'."),
    };

    private async Task StartServerAsync()
    {
        var data = NewTempDirectory();
        _dataDirectory = data;
        var repository = NewTempDirectory();
        _bareRepositoryPath = await SeedRepositoryAsync(repository);

        _serverUrl = $"http://127.0.0.1:{FreePort()}";
        _server = StartBuilt(
            _root,
            "task-server",
            "task-server.dll",
            "--urls", _serverUrl,
            "--TaskServer:DataDirectory", _dataDirectory,
            "--TaskServer:MinimumLeaseSeconds", "5",
            "--TaskServer:MaximumLeaseSeconds", "30");
        _disposables.Add(_server);
        await WaitForHttpAsync(_serverUrl + "/readyz", _server);
        _serverClient = ProtocolClient(_serverUrl);
        _disposables.Add(_serverClient);
    }

    private async Task ConnectToComposeAsync()
    {
        _serverUrl = RequiredEnvironment("SCENARIO_TARGET_URL").TrimEnd('/');
        _studioBffUrl = RequiredEnvironment("SCENARIO_STUDIO_BFF_URL").TrimEnd('/');
        _composeProject = RequiredEnvironment("SCENARIO_COMPOSE_PROJECT");
        _composeFile = RequiredEnvironment("SCENARIO_COMPOSE_FILE");
        _composeOverrideFile = RequiredEnvironment("SCENARIO_COMPOSE_OVERRIDE_FILE");
        _composeHostDirectory = RequiredEnvironment("SCENARIO_HOST_DIR");
        _taskServerImage = RequiredEnvironment("SCENARIO_TASK_SERVER_IMAGE");
        Directory.CreateDirectory(_composeHostDirectory);
        _bareRepositoryPath = await SeedRepositoryAsync(_composeHostDirectory);
        _fakeCliReleaseFile = Path.Combine(_composeHostDirectory, "release");

        _server = StartProcess(
            "docker",
            ComposeArguments("logs", "--no-color", "--follow", "task-server", "studio-bff"),
            _root);
        _disposables.Add(_server);
        await WaitForHttpAsync(_serverUrl + "/readyz", _server);
        await WaitForHttpAsync(_studioBffUrl + "/healthz", _server);
        _serverClient = ProtocolClient(_serverUrl, RequiredEnvironment("SCENARIO_TARGET_TOKEN"));
        _disposables.Add(_serverClient);
    }

    private string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "scenario-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        _cleanup.Add(() =>
        {
            try { Directory.Delete(path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        });
        return path;
    }

    private async Task<string> SeedRepositoryAsync(string directory)
    {
        var bare = Path.Combine(directory, "origin.git");
        var seed = Path.Combine(directory, "seed");
        await RunAsync("git", ["init", "--bare", "-b", _fixture.Repository.DefaultBranch, bare], directory);
        await RunAsync("git", ["init", "-b", _fixture.Repository.DefaultBranch, seed], directory);
        foreach (var file in _fixture.Repository.SeedFiles)
        {
            var path = Path.Combine(seed, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, file.Content);
            if (file.Executable && OperatingSystem.IsLinux())
                File.SetUnixFileMode(
                    path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        await RunAsync("git", ["-c", "user.name=Scenario Harness", "-c", "user.email=scenario@example.invalid", "add", "."], seed);
        await RunAsync("git", ["-c", "user.name=Scenario Harness", "-c", "user.email=scenario@example.invalid", "commit", "-m", "seed fixture"], seed);
        await RunAsync("git", ["remote", "add", "origin", bare], seed);
        await RunAsync("git", ["push", "-u", "origin", _fixture.Repository.DefaultBranch], seed);
        await RunAsync("git", ["symbolic-ref", "HEAD", $"refs/heads/{_fixture.Repository.DefaultBranch}"], bare);
        return bare;
    }

    /// <summary>Counts commits reachable from any ref, not just the default branch: the runner checks out its own per-task branch (`runner/&lt;runner-id&gt;/&lt;task-key&gt;`) rather than pushing straight to the fixture's default branch.</summary>
    private async Task<int> CountCommitsAsync(string repositoryPath)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = repositoryPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("rev-list");
        start.ArgumentList.Add("--count");
        start.ArgumentList.Add("--all");
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? int.Parse(stdout.Trim()) : 0;
    }

    private async Task<string?> BootstrapPrincipalsAsync()
    {
        // Both topologies issue the review executor its own principal exactly
        // once; only the coding principal's origin differs.
        var reviewCredential = await ReadAsync<IssuedPrincipalCredential>(
            await _serverClient.PostAsJsonAsync(
                "/api/v1/management/principals",
                new CreatePrincipalRequest(
                    $"runner:{ReviewExecutorId}",
                    TaskServerPrincipalKinds.Runner,
                    [TaskServerScopes.TasksRead, TaskServerScopes.RunsWrite,
                        TaskServerScopes.ReviewsClaim, TaskServerScopes.ReviewsWrite, TaskServerScopes.EventsWrite],
                    RunnerId: ReviewExecutorId)));
        _reviewCredential = reviewCredential.Credential;

        if (IsCompose)
        {
            var principals = await _serverClient.GetFromJsonAsync<List<PrincipalDto>>(
                "/api/v1/management/principals");
            Assert.NotNull(principals);
            var principal = Assert.Single(
                principals,
                candidate => candidate.PrincipalId == $"runner:{CodingRunnerId}");
            Assert.Equal(TaskServerPrincipalKinds.Runner, principal.Kind);
            Assert.Equal(CodingRunnerId, principal.RunnerId);

            _engineClient = ProtocolClient(_serverUrl, RequiredEnvironment("SCENARIO_ENGINE_TOKEN"));
            _disposables.Add(_engineClient);
            return $"bootstrapped coding, review-executor, and engine principals; Studio BFF is healthy";
        }

        var owner = await ReadAsync<StudioOwnerBootstrapSessionDto>(
            await _serverClient.PostAsJsonAsync("/api/v1/studio/auth/bootstrap",
                new StudioBootstrapRequest("scenario-owner", "fixture owner password " + Guid.NewGuid().ToString("N"))));
        using var ownerClient = ProtocolClient(_serverUrl);
        ownerClient.DefaultRequestHeaders.Add("X-Studio-Session-Token", owner.SessionToken);
        var code = await StudioFactorTestHelper.EnrollTotpAsync(ownerClient);
        (await ownerClient.PostAsJsonAsync("/api/v1/studio/auth/step-up", new StudioStepUpRequest(code)))
            .EnsureSuccessStatusCode();
        var credential = await ReadAsync<IssuedPrincipalCredential>(
            await ownerClient.PostAsJsonAsync("/api/v1/management/principals",
                new CreatePrincipalRequest($"runner:{CodingRunnerId}", TaskServerPrincipalKinds.Runner,
                    RunnerId: CodingRunnerId, HostId: CodingHostId)));
        _runnerCredential = credential.Credential
            ?? throw new InvalidOperationException("The isolated Task Server returned no coding credential.");
        return $"issued separate coding and review credentials for {CodingRunnerId} and {ReviewExecutorId}";
    }

    private async Task<string?> RegisterRunnerAsync()
    {
        if (IsCompose)
        {
            var containerName = $"{_composeProject}-scenario-runner";
            _ownedDockerContainers.Add(containerName);
            _runner = StartProcess(
                "docker",
                ComposeArguments(
                    "run", "--rm", "--no-deps", "--name", containerName,
                    "agent-host-distributed"),
                _root);
        }
        else
        {
            var runnerWork = NewTempDirectory();
            var fixtureDirectory = NewTempDirectory();
            _fakeCliReleaseFile = Path.Combine(fixtureDirectory, "release");
            _fakeCliPath = await CreateFakeCodingCliAsync(fixtureDirectory);

            _runner = StartBuilt(
                _root,
                "runner",
                "agent-host.dll",
                new Dictionary<string, string?>(RunnerProcessFixture.EnvironmentFor(fixtureDirectory))
                {
                    ["RUNNER_AUTH_TOKEN"] = _runnerCredential,
                    ["CLAUDE_CODE_OAUTH_TOKEN"] = $"fixture.{Guid.NewGuid():N}",
                    ["RUNNER_HEARTBEAT_SECONDS"] = "5",
                    ["RUNNER_RUN_TIMEOUT_SECONDS"] = ScenarioExecutionBudgets.CodingRunTimeoutSeconds
                        .ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
                "--poll",
                "--server", _serverUrl,
                "--runner-id", CodingRunnerId,
                "--runner-name", CodingRunnerId,
                "--hostname", CodingHostId,
                "--git-remote", _bareRepositoryPath,
                "--branch", _fixture.Repository.DefaultBranch,
                "--workdir", runnerWork,
                "--claude-cli", _fakeCliPath,
                "--ttl", "15",
                "--max-parallelism", "1",
                "--poll-seconds", "1");
        }
        _disposables.Add(_runner);

        await WaitForConditionAsync(
            async () =>
            {
                var runners = await _serverClient.GetFromJsonAsync<List<RunnerCapabilitySnapshotDto>>("/api/v1/management/remote-hosts");
                return runners?.Any(runner => runner.RunnerId == CodingRunnerId) == true;
            },
            _runner,
            DefaultReadinessTimeout,
            $"runner '{CodingRunnerId}' registered");
        return $"runner '{CodingRunnerId}' is registered";
    }

    private async Task<string?> CreateTaskAsync()
    {
        var workspace = await PostAsync<CreateWorkspaceRequest, WorkspaceDto>(
            "/api/v1/workspaces",
            new CreateWorkspaceRequest(_fixture.Project.WorkspaceName));
        _project = await PostAsync<CreateProjectRequest, ProjectDto>(
            "/api/v1/projects",
            new CreateProjectRequest(workspace.WorkspaceId, _fixture.Project.ProjectName, _fixture.Project.TaskKeyPrefix));
        _task = await PostAsync<CreateTaskRequest, TaskDto>(
            $"/api/v1/projects/{_project.ProjectId}/tasks",
            new CreateTaskRequest(_fixture.Task.Title, _fixture.Task.Body, _fixture.Task.InitialState));
        return $"task {_task.TaskKey} created in state {_task.State}";
    }

    private async Task<string?> ClaimTaskAsync()
    {
        await WaitForAuditCountAsync(_serverClient, "work.permit.accepted", 1, _runner!, TimeSpan.FromSeconds(20));
        var history = await _serverClient.GetFromJsonAsync<TaskHistoryDto>(
            $"/api/v1/projects/{_project.ProjectId}/tasks/{_task.TaskKey}/history");
        Assert.NotNull(history);
        _codingRun = Assert.Single(history.Runs);
        return $"run {_codingRun.RunId} claimed under fence {_codingRun.Fence}";
    }

    private async Task<string?> RunCodingAttemptAsync()
    {
        var beforeCommits = await CountCommitsAsync(_bareRepositoryPath);
        if (IsCompose)
        {
            // Keep the Studio process down for the entire runner completion and
            // review orchestration. Task Server remains the sole authority.
            await RunDockerComposeAsync("stop", "studio-bff");
            using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            await Assert.ThrowsAnyAsync<Exception>(() => probe.GetAsync(_studioBffUrl + "/healthz"));
        }
        await File.WriteAllTextAsync(_fakeCliReleaseFile, "continue");
        await WaitForAuditCountAsync(_serverClient, "run.completed", 1, _runner!,
            ScenarioExecutionBudgets.CodingCompletionTimeout);
        await WaitForTaskStateAsync(
            _serverClient, _project.ProjectId, _task.TaskKey, "4-auto-review", _runner!, TimeSpan.FromSeconds(20));

        var history = await _serverClient.GetFromJsonAsync<TaskHistoryDto>(
            $"/api/v1/projects/{_project.ProjectId}/tasks/{_task.TaskKey}/history");
        Assert.NotNull(history);
        _codingRun = Assert.Single(history.Runs);
        Assert.False(string.IsNullOrWhiteSpace(_codingRun.ResultSha), $"The coding attempt recorded no result commit.{Environment.NewLine}{_runner}");
        // Review requires the completed run's bounded result evidence and its
        // generated result document to be available from the same authority.
        await WaitForConditionAsync(
            async () =>
            {
                var latest = await _serverClient.GetFromJsonAsync<TaskHistoryDto>(
                    $"/api/v1/projects/{_project.ProjectId}/tasks/{_task.TaskKey}/history");
                return latest?.Artifacts.Any(artifact =>
                    artifact.Name.Contains("scenario-run-log", StringComparison.Ordinal)) == true
                    && latest.ResultFinalization?.Status == ResultFinalizationStatus.Ready;
            },
            _runner!,
            TimeSpan.FromSeconds(30),
            "the scenario-run-log result artifact and finalization are ready");
        history = await _serverClient.GetFromJsonAsync<TaskHistoryDto>(
            $"/api/v1/projects/{_project.ProjectId}/tasks/{_task.TaskKey}/history");
        Assert.NotNull(history);
        Assert.Contains(history.Artifacts, artifact => artifact.Name.Contains("scenario-run-log", StringComparison.Ordinal));
        Assert.Equal(ResultFinalizationStatus.Ready, history.ResultFinalization?.Status);
        Assert.Contains(history.Artifacts, artifact => artifact.Name == "status.md");
        await WaitForConditionAsync(
            () => Task.FromResult(_runner!.OutputLines.Any(line =>
                line.Contains("ResultDocumentStatus=generated", StringComparison.Ordinal))),
            _runner!,
            TimeSpan.FromSeconds(10),
            "the runner logged generated result-document status");
        var runnerLines = _runner!.OutputLines;
        Assert.DoesNotContain(runnerLines, line =>
            line.Contains("Result finalization failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Result document upload failed", StringComparison.OrdinalIgnoreCase));

        var afterCommits = await CountCommitsAsync(_bareRepositoryPath);
        Assert.True(afterCommits > beforeCommits, "The coding attempt did not push a new commit to the seeded repository.");

        return $"task reached 4-auto-review with Studio disconnected; {afterCommits - beforeCommits} new commit(s) pushed to run {_codingRun.RunId}";
    }

    /// <summary>
    /// AGT-2985: the coding attempt again, on the legacy runner plane the
    /// production fleet uses. The backend monolith serves that plane
    /// (<c>/api/runner/claim</c>, <c>/api/runner/completion</c>); the claim
    /// carries no run id, so this is the plane where the runner's slot id and the
    /// server's fenced attempt id can drift (0.9.3 rejected every completion).
    /// The backend, a second real runner, and a smart-HTTP fixture repository
    /// run as sibling processes on the host for every target: neither the
    /// monolith nor its runner is part of the distributed Compose stack.
    /// </summary>
    private async Task<string?> RunLegacyPlaneCodingAttemptAsync()
    {
        var legacyRoot = NewTempDirectory();
        var bare = await SeedRepositoryAsync(legacyRoot);
        var checkout = Path.Combine(legacyRoot, "seed");
        using var repository = new GitSmartHttpServer(legacyRoot);
        var repositoryUrl = repository.UrlFor(Path.GetFileName(bare));

        var watchPath = Path.Combine(legacyRoot, "workspace", "projects", LegacyProjectName);
        SeedLegacyTask(watchPath);
        var backendHome = Path.Combine(legacyRoot, "backend-home");
        Directory.CreateDirectory(backendHome);
        var backendUrl = $"http://127.0.0.1:{FreePort()}";
        using var backend = StartBuiltIn(
            _root,
            backendHome,
            "backend",
            "OrchestratorApi.dll",
            null,
            "--urls", backendUrl,
            "--Quota:Mode", "fixture-empty",
            "--TaskRepository", Path.Combine(legacyRoot, "workspace"),
            "--WatchPaths:0:Name", LegacyProjectName,
            "--WatchPaths:0:Path", watchPath,
            "--WatchPaths:0:RootPath", checkout,
            "--WatchPaths:0:RepositoryPath", checkout,
            "--ReviewDecisionOrchestrator:Enabled", "false");
        await WaitForHttpAsync(backendUrl + "/healthz", backend);
        using var backendClient = new HttpClient { BaseAddress = new Uri(backendUrl), Timeout = TimeSpan.FromSeconds(10) };
        (await ReadJsonAsync(await backendClient.PostAsJsonAsync(
            "/api/clients/register", new { displayName = LegacyHarnessClientId, kind = "service" }))).Dispose();
        backendClient.DefaultRequestHeaders.Add("X-Client-Id", LegacyHarnessClientId);

        using var projects = await ReadJsonAsync(await backendClient.GetAsync("/api/projects"));
        var projectId = projects.RootElement.EnumerateArray()
            .Single(project => project.GetProperty("displayName").GetString() == LegacyProjectName)
            .GetProperty("id").GetString()!;
        (await ReadJsonAsync(await backendClient.PostAsJsonAsync(
            $"/api/projects/{projectId}/urls", new { label = "repo", url = repositoryUrl }))).Dispose();
        (await ReadJsonAsync(await backendClient.PutAsJsonAsync(
            $"/api/projects/{LegacyProjectName}/integration-branch",
            new { branch = _fixture.Repository.DefaultBranch }))).Dispose();

        var releaseFile = Path.Combine(legacyRoot, "release");
        var fakeCli = await CreateFakeCodingCliAsync(legacyRoot);
        using var runner = StartBuilt(
            _root,
            "runner",
            "agent-host.dll",
            new Dictionary<string, string?>(RunnerProcessFixture.EnvironmentFor(legacyRoot))
            {
                ["RUNNER_HEARTBEAT_SECONDS"] = "5",
                ["RUNNER_RUN_TIMEOUT_SECONDS"] = "45",
                ["CLAUDE_CODE_OAUTH_TOKEN"] = $"fixture.{Guid.NewGuid():N}",
            },
            "--poll",
            "--server", backendUrl,
            "--runner-id", LegacyRunnerId,
            "--runner-name", LegacyRunnerId,
            "--hostname", LegacyHostId,
            "--git-remote", repositoryUrl,
            "--branch", _fixture.Repository.DefaultBranch,
            "--workdir", Path.Combine(legacyRoot, "runner-work"),
            "--claude-cli", fakeCli,
            "--ttl", "15",
            "--max-parallelism", "1",
            "--poll-seconds", "1");

        // The project names its execution runner only once that runner has
        // registered its host identity.
        await WaitForConditionAsync(
            async () => (await backendClient.GetAsync($"/api/clients/{LegacyRunnerId}")).IsSuccessStatusCode,
            runner,
            TimeSpan.FromSeconds(30),
            $"legacy runner '{LegacyRunnerId}' registered with the backend");
        (await ReadJsonAsync(await backendClient.PutAsJsonAsync(
            $"/api/projects/{LegacyProjectName}/execution-runner",
            new { executionRunner = LegacyRunnerId, remoteExecutionEnabled = true }))).Dispose();

        await WaitForConditionAsync(
            () => Task.FromResult(Directory.Exists(Path.Combine(watchPath, "3-progress", LegacyTaskFolder))),
            runner,
            TimeSpan.FromSeconds(30),
            "the legacy runner claimed the task over /api/runner/claim");
        var beforeCommits = await CountCommitsAsync(bare);
        await File.WriteAllTextAsync(releaseFile, "continue");
        var completed = Path.Combine(watchPath, "4-auto-review", LegacyTaskFolder);
        await WaitForConditionAsync(
            () =>
            {
                // The 0.9.3 incident: fail on the rejection itself instead of
                // waiting out the deadline for a lane move that cannot come.
                var rejected = runner.OutputLines.FirstOrDefault(line =>
                    line.Contains("Session continuation evidence does not match", StringComparison.Ordinal));
                Assert.True(rejected is null, $"The backend rejected the legacy-plane completion: {rejected}");
                // The backend moves the folder while it answers; the runner logs
                // the accepted response only afterwards.
                return Task.FromResult(Directory.Exists(completed) && runner.OutputLines.Any(line =>
                    line.Contains("remote-runner-completion recorded: outcome Done, state 4-auto-review", StringComparison.Ordinal)));
            },
            runner,
            TimeSpan.FromSeconds(60),
            "the legacy-plane completion was accepted and the task reached 4-auto-review");

        // The continuation evidence travelled with the completion and names the
        // attempt the server fenced, which on this plane is not the lease id.
        var ledgerLine = Assert.Single(await File.ReadAllLinesAsync(
            Path.Combine(completed, "session-continuation-ledger.jsonl")));
        using var ledger = JsonDocument.Parse(ledgerLine);
        var evidenceAttemptId = ledger.RootElement.GetProperty("attemptId").GetString();
        var taskKey = ledger.RootElement.GetProperty("taskKey").GetString()!;
        using var attempts = await ReadJsonAsync(await backendClient.GetAsync($"/api/attempts/tasks/{taskKey}"));
        var run = attempts.RootElement.GetProperty("currentRunAttempt");
        Assert.Equal("completed", run.GetProperty("state").GetString());
        Assert.Equal(run.GetProperty("attemptId").GetString(), evidenceAttemptId);
        Assert.NotEqual(run.GetProperty("lease").GetProperty("leaseId").GetString(), evidenceAttemptId);

        var afterCommits = await CountCommitsAsync(bare);
        Assert.True(afterCommits > beforeCommits, "The legacy-plane coding attempt did not push a new commit.");
        return $"legacy plane: {taskKey} reached 4-auto-review; completion accepted with continuation evidence for {evidenceAttemptId}";
    }

    private void SeedLegacyTask(string watchPath)
    {
        foreach (var lane in new[]
                 {
                     "0-backlog", "1-refining", "2-ready", "3-progress", "4-auto-review",
                     "5-human-review", "6-completed", "7-archive", "8-escalated",
                 })
            Directory.CreateDirectory(Path.Combine(watchPath, lane));
        var task = Path.Combine(watchPath, "2-ready", LegacyTaskFolder);
        Directory.CreateDirectory(task);
        File.WriteAllText(Path.Combine(task, "task.json"), JsonSerializer.Serialize(new
        {
            id = LegacyTaskFolder,
            title = _fixture.Task.Title,
            state = "2-ready",
            order = 1,
            agent = "claude",
            kind = "task",
            cliType = "claude",
            enteredLaneAt = _task.CreatedAt,
        }));
        File.WriteAllText(Path.Combine(task, "prompt.md"), _fixture.Task.Body);
        File.WriteAllText(Path.Combine(task, "status.md"), "Result: pending.");
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response)
    {
        var detail = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri} returned {(int)response.StatusCode}: {detail}");
        return JsonDocument.Parse(detail.Length == 0 ? "null" : detail);
    }

    private async Task<string?> AutoReviewAsync()
    {
        var reviewTask = _task;
        var reviewRun = _codingRun;
        var reviewResultRef = FencedGitRefs.ImmutableResult(
            reviewRun.RunId, reviewRun.Fence!.Value, reviewRun.ResultSha!);

        var plan = CanaryReviewPlan();
        var subjectResponse = await _serverClient.PostAsJsonAsync(
            "/api/v1/reviews/subjects",
            new CreateReviewSubjectRequest(
                reviewTask.TaskId,
                reviewRun.RunId,
                reviewRun.RepositoryId!,
                _bareRepositoryPath,
                reviewRun.ResultSha!,
                reviewResultRef,
                null,
                null,
                CodingHostId,
                "scenario-policy-v1",
                plan,
                $"scenario-review-subject:{reviewTask.TaskId}"));
        var subject = await ReadAsync<ReviewSubjectDto>(subjectResponse);

        var reviewed = await ExecuteCanaryReviewAsync(subject);
        await PublishCanaryAsync(subject, reviewed);

        await SettleOrchestrationAsync(reviewTask);

        await WaitForTaskStateAsync(
            _serverClient, reviewTask.ProjectId, reviewTask.TaskKey, "5-human-review", _runner!, TimeSpan.FromSeconds(20));
        if (IsCompose)
        {
            await RunDockerComposeAsync("start", "studio-bff");
            var binding = (await RunDockerComposeAsync("port", "studio-bff", "5072")).Trim();
            _studioBffUrl = $"http://127.0.0.1:{binding[(binding.LastIndexOf(':') + 1)..]}";
            await WaitForHttpAsync(_studioBffUrl + "/healthz", _server);
        }
        return $"subject {subject.SubjectId} reviewed coding run {reviewRun.RunId}; review={reviewed.AttemptId} Pass; provider={LiveProviderReview}; canonical=refs/heads/main sha={reviewRun.ResultSha}; supervised publication verified while Studio was detached";
    }

    private async Task SettleOrchestrationAsync(TaskDto task)
    {
        var engineClient = _engineClient ?? _serverClient;
        if (IsCompose)
        {
            OrchestrationRunDto? completed = null;
            await WaitForConditionAsync(
                async () =>
                {
                    var runs = await engineClient.GetFromJsonAsync<List<OrchestrationRunDto>>(
                        $"/api/v1/orchestration/runs?projectId={task.ProjectId}");
                    completed = runs?.FirstOrDefault(candidate =>
                        candidate.TaskId == task.TaskId && candidate.Status == "completed");
                    return completed is not null;
                },
                _runner!,
                TimeSpan.FromSeconds(40),
                "the real Engine completed the reviewed task while Studio BFF was stopped");
            Assert.Contains(completed!.StageResults!, result =>
                result.Stage == OrchestrationStage.PostProcessing);
            return;
        }
        OrchestrationRunDto? run = null;
        await WaitForConditionAsync(
            async () =>
            {
                var runs = await engineClient.GetFromJsonAsync<List<OrchestrationRunDto>>(
                    $"/api/v1/orchestration/runs?projectId={task.ProjectId}&status=pending");
                run = runs?.FirstOrDefault(candidate => candidate.TaskId == task.TaskId);
                return run is not null;
            },
            _runner!,
            TimeSpan.FromSeconds(15),
            "orchestration run queued for the reviewed task");

        while (run!.Status == "pending")
        {
            var claimResponse = await engineClient.PostAsJsonAsync(
                "/api/v1/orchestration/claims",
                new OrchestrationClaimRequest(OrchestrationEngineId, "engine-instance-a", [run.CurrentStage]));
            var claim = await ReadAsync<OrchestrationClaimResponse>(claimResponse);
            Assert.Equal("claimed", claim.Status);
            var lease = claim.Lease!;
            var action = run.CurrentStage == OrchestrationStage.CompletionJudge
                ? OrchestrationAction.Complete
                : OrchestrationAction.Continue;
            var completeResponse = await engineClient.PostAsJsonAsync(
                $"/api/v1/orchestration/runs/{run.RunId}/stages/complete",
                new CompleteOrchestrationStageRequest(
                    OrchestrationEngineId,
                    "engine-instance-a",
                    lease.LeaseId,
                    lease.Fence,
                    run.CurrentStage,
                    action,
                    "{}",
                    $"scenario-settle:{run.RunId}:{run.CurrentStage}"));
            run = await ReadAsync<OrchestrationRunDto>(completeResponse);
        }
    }

    private async Task<string?> OrchestratorChatTurnAsync()
    {
        await PutAsync($"/api/v1/orchestrator-contexts/projects/{_project.ProjectId}/tasks/{_task.TaskKey}", new { });

        var userTurn = new OrchestratorContextTurnDto(
            $"turn-{Guid.NewGuid():N}",
            _codingRun.FinishedAt ?? _task.UpdatedAt,
            "user",
            "What is the state of the fixture task?");
        await ReadAsync<OrchestratorContextTurnDto>(await _serverClient.PostAsJsonAsync(
            $"/api/v1/orchestrator-contexts/projects/{_project.ProjectId}/tasks/{_task.TaskKey}/turns",
            new AppendOrchestratorContextTurnRequest(userTurn)));

        // The context receipt records what the orchestrator actually included
        // (token budget, sources) while composing its reply to a specific prior
        // user turn; it rides on the following assistant turn, not the user turn
        // it explains.
        var receipt = new OrchestratorContextReceiptDto(
            $"receipt-{Guid.NewGuid():N}",
            userTurn.TurnId,
            $"{_project.ProjectId}/{_task.TaskKey}",
            _codingRun.FinishedAt ?? _task.UpdatedAt,
            new OrchestratorContextBudgetReceiptDto(8000, 12000, 16000, 4200),
            [new OrchestratorContextSourceReceiptDto("task-body", "task", null, null, "fresh", 512, 128, "included")]);
        var assistantTurn = new OrchestratorContextTurnDto(
            $"turn-{Guid.NewGuid():N}",
            _codingRun.FinishedAt ?? _task.UpdatedAt,
            "orchestrator",
            "The fixture task is in 4-auto-review after its coding attempt completed.",
            Receipt: receipt);
        await ReadAsync<OrchestratorContextTurnDto>(await _serverClient.PostAsJsonAsync(
            $"/api/v1/orchestrator-contexts/projects/{_project.ProjectId}/tasks/{_task.TaskKey}/turns",
            new AppendOrchestratorContextTurnRequest(assistantTurn)));

        var transcript = await _serverClient.GetFromJsonAsync<OrchestratorContextTranscriptResponse>(
            $"/api/v1/orchestrator-contexts/projects/{_project.ProjectId}/tasks/{_task.TaskKey}/turns");
        Assert.NotNull(transcript);
        var readBack = Assert.Single(transcript.Turns, item => item.TurnId == assistantTurn.TurnId);
        Assert.NotNull(readBack.Receipt);
        Assert.True(readBack.Receipt!.Budget.EstimatedIncludedTokens > 0);
        Assert.NotEmpty(readBack.Receipt.Sources);
        return $"turn {readBack.TurnId} recorded with a context receipt ({readBack.Receipt.Sources.Count} source(s))";
    }

    private async Task<string?> BackupAsync()
    {
        var response = await _serverClient.PostAsJsonAsync("/api/v1/management/backups", new BackupRequest("scenario"));
        _backupResult = await ReadAsync<BackupResult>(response);
        Assert.Equal(64, _backupResult.Sha256.Length);
        if (IsCompose)
        {
            var copyDirectory = NewTempDirectory();
            _backupLocalPath = Path.Combine(copyDirectory, Path.GetFileName(_backupResult.Path));
            await RunAsync(
                "docker",
                ComposeArguments("cp", $"task-server:{_backupResult.Path}", _backupLocalPath),
                _root);
            Assert.True(File.Exists(_backupLocalPath));
        }
        else
        {
            Assert.True(File.Exists(_backupResult.Path));
            _backupLocalPath = _backupResult.Path;
        }
        return $"backup {_backupResult.BackupId} sha256={_backupResult.Sha256[..12]}...";
    }

    private async Task<string?> RestoreIntoEmptyStoreAsync()
    {
        if (IsCompose)
            return await RestoreComposeBackupAsync();

        var targetData = NewTempDirectory();
        var targetUrl = $"http://127.0.0.1:{FreePort()}";
        using var target = StartBuilt(
            _root,
            "task-server",
            "task-server.dll",
            "--urls", targetUrl,
            "--TaskServer:DataDirectory", targetData);
        await WaitForHttpAsync(targetUrl + "/readyz", target);
        using var targetClient = ProtocolClient(targetUrl);

        var backupsDirectory = Path.Combine(targetData, "backups");
        Directory.CreateDirectory(backupsDirectory);
        File.Copy(_backupResult.Path, Path.Combine(backupsDirectory, Path.GetFileName(_backupResult.Path)));

        var modeResponse = await targetClient.PutAsJsonAsync(
            "/api/v1/management/mode",
            new ChangeModeRequest(TaskServerMode.Maintenance, "scenario restore rehearsal"));
        modeResponse.EnsureSuccessStatusCode();

        var restoreResponse = await targetClient.PostAsJsonAsync(
            "/api/v1/management/restore",
            new RestoreRequest(_backupResult.BackupId));
        var restore = await ReadAsync<RestoreResult>(restoreResponse);
        Assert.True(restore.Restored, restore.Message);
        Assert.Equal(_backupResult.Sha256, restore.Sha256);
        return $"restored into empty store; inventory hash equal ({restore.Sha256[..12]}...)";
    }

    private async Task<string?> RestoreComposeBackupAsync()
    {
        const string restoreToken = "scenario-restore-studio-token-00000000000000000000";
        var targetData = NewTempDirectory();
        var backupsDirectory = Path.Combine(targetData, "backup");
        Directory.CreateDirectory(backupsDirectory);
        File.Copy(_backupLocalPath, Path.Combine(backupsDirectory, Path.GetFileName(_backupLocalPath)));

        var port = FreePort();
        var targetUrl = $"http://127.0.0.1:{port}";
        var containerName = $"{_composeProject}-scenario-restore";
        _ownedDockerContainers.Add(containerName);
        using var target = StartProcess(
            "docker",
            [
                "run", "--rm", "--name", containerName,
                "--user", $"{RequiredEnvironment("SCENARIO_UID")}:{RequiredEnvironment("SCENARIO_GID")}",
                "--publish", $"127.0.0.1:{port}:5071",
                "--volume", $"{targetData}:/var/lib/agent-orchestrator",
                "--env", "HOME=/var/lib/agent-orchestrator",
                "--env", "LISTEN_URL=http://0.0.0.0:5071",
                "--env", "STORE_PATH=/var/lib/agent-orchestrator/store",
                "--env", "BACKUP_PATH=/var/lib/agent-orchestrator/backup",
                "--env", "AUTH=bearer",
                "--env", $"STUDIO_AUTH_TOKEN={restoreToken}",
                _taskServerImage,
            ],
            _root);
        await WaitForHttpAsync(targetUrl + "/readyz", target);
        using var targetClient = ProtocolClient(targetUrl, restoreToken);

        var modeResponse = await targetClient.PutAsJsonAsync(
            "/api/v1/management/mode",
            new ChangeModeRequest(TaskServerMode.Maintenance, "scenario restore rehearsal"));
        modeResponse.EnsureSuccessStatusCode();

        var restoreResponse = await targetClient.PostAsJsonAsync(
            "/api/v1/management/restore",
            new RestoreRequest(_backupResult.BackupId));
        var restore = await ReadAsync<RestoreResult>(restoreResponse);
        Assert.True(restore.Restored, restore.Message);
        Assert.Equal(_backupResult.Sha256, restore.Sha256);
        return $"restored through a second Task Server container; inventory hash equal ({restore.Sha256[..12]}...)";
    }

    private async Task<string> CreateFakeCodingCliAsync(string directory)
    {
        // The runner takes the provider from the file name. A provider whose
        // sign-in it cannot check is not offered work over /api/runner/claim.
        // It has its own directory because the runner environment uses
        // "<fixture>/claude" as the provider's configuration directory.
        var path = Path.Combine(directory, "bin", "claude");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, $$$$"""
            #!/bin/sh
            set -eu
            if [ "${1:-}" = "--version" ]; then
              printf '{{{{ClaudeCliRelease.Release56MinimumVersion}}}} (Claude Code)\n'
              exit 0
            fi
            if [ "${1:-}" = "auth" ]; then
              printf 'Logged in\n'
              exit 0
            fi
            # The daemon also sends short requests to check the sign-in and each configured model.
            case "${JOB_RESULTS_DIR:-}" in
              */.model-acceptance-probe/*)
                # Version-gated Claude routes require observed usage for the requested model.
                while [ "$#" -gt 0 ] && [ "$1" != "--model" ]; do shift; done
                printf '{"type":"result","result":"OK","modelUsage":{"%s":{"inputTokens":1,"outputTokens":1}}}\n' "$2"
                exit 0 ;;
              ""|*/.provider-real-probe/*) printf 'OK\n'; exit 0 ;;
            esac
            while [ ! -f "$(dirname "$0")/../release" ]; do
              sleep 0.05
            done
            passing_status=0
            failing_status=0
            sh tests/known-passing.sh || passing_status=$?
            sh tests/known-failing.sh || failing_status=$?
            {
              printf 'known-passing.sh exit=%s\n' "$passing_status"
              printf 'known-failing.sh exit=%s\n' "$failing_status"
            } > scenario-run-log.txt
            git add scenario-run-log.txt
            git -c user.name="Scenario Agent" -c user.email=scenario-agent@example.invalid commit -m "scenario: record fixture check results" --quiet
            git push origin HEAD --quiet
            mkdir -p "$JOB_RESULTS_DIR"
            cp scenario-run-log.txt "$JOB_RESULTS_DIR/scenario-run-log.txt"
            printf '{"type":"agent_message","text":"ran known-passing.sh (exit %s) and known-failing.sh (exit %s)"}\n' "$passing_status" "$failing_status"
            printf '{"type":"tool","name":"scenario-fixture-tests"}\n'
            printf '[[TASK_DONE]]\n'
            """);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private async Task<TResponse> ReadAsync<TResponse>(HttpResponseMessage response)
    {
        var detail = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.RequestUri} returned {(int)response.StatusCode}: {detail}");
        return JsonSerializer.Deserialize<TResponse>(detail, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest request)
        => await ReadAsync<TResponse>(await _serverClient.PostAsJsonAsync(path, request));

    private async Task PutAsync<TRequest>(string path, TRequest request)
        => await PutAsync(_serverClient, path, request);

    private static async Task PutAsync<TRequest>(HttpClient client, string path, TRequest request)
    {
        var response = await client.PutAsJsonAsync(path, request);
        var detail = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{path} returned {(int)response.StatusCode}: {detail}");
    }

    private static HttpClient ProtocolClient(string baseUrl, string? bearerToken = null)
    {
        var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
        client.DefaultRequestHeaders.Add(TaskServerProtocol.ClientVersionHeaderName, "scenario-harness");
        if (!string.IsNullOrWhiteSpace(bearerToken))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return client;
    }

    private string[] ComposeArguments(params string[] command)
        => [
            "compose",
            "--project-name", _composeProject,
            "--file", _composeFile,
            "--file", _composeOverrideFile,
            .. command,
        ];

    private async Task<string> RunDockerComposeAsync(params string[] command)
    {
        var start = new System.Diagnostics.ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in ComposeArguments(command))
            start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0,
            $"docker compose {string.Join(' ', command)} exited {process.ExitCode}: {output} {error}");
        return output;
    }

    private static string RequiredEnvironment(string name)
        => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"{name} is required for the compose scenario target.");

    private static async Task WaitForAuditCountAsync(
        HttpClient client, string action, int expected, ManagedProcess process, TimeSpan timeout)
    {
        await WaitForConditionAsync(
            async () =>
            {
                var records = await client.GetFromJsonAsync<List<AuditRecordDto>>("/api/v1/management/audit");
                return records?.Count(record => record.Action == action) >= expected;
            },
            process,
            timeout,
            $"audit action '{action}' observed {expected} time(s)");
    }

    private static async Task WaitForTaskStateAsync(
        HttpClient client, string projectId, string taskKey, string expected, ManagedProcess process, TimeSpan timeout)
    {
        await WaitForConditionAsync(
            async () =>
            {
                var task = await client.GetFromJsonAsync<TaskDto>($"/api/v1/projects/{projectId}/tasks/{taskKey}");
                return task?.State == expected;
            },
            process,
            timeout,
            $"task '{taskKey}' reached state '{expected}'");
    }

    public void Dispose()
    {
        foreach (var containerName in _ownedDockerContainers)
            TryRemoveContainer(containerName);
        foreach (var disposable in _disposables) disposable.Dispose();
        foreach (var cleanup in _cleanup) cleanup();
    }

    private static void TryRemoveContainer(string containerName)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("docker")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add("container");
            start.ArgumentList.Add("rm");
            start.ArgumentList.Add("--force");
            start.ArgumentList.Add(containerName);
            using var process = System.Diagnostics.Process.Start(start);
            process?.WaitForExit(5_000);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
