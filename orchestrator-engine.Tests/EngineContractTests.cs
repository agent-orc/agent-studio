extern alias TaskServerAssembly;

using AgentStudio.CliHosting;
using AgentStudio.OrchestratorEngine;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;
using TaskServerProgram = TaskServerAssembly::Program;

namespace OrchestratorEngine.Tests;

public sealed class EngineContractTests
{
    [Fact]
    public async Task Engine_startup_against_an_older_task_server_protocol_refuses_with_a_typed_feed_event()
    {
        using var directory = new TempDirectory();
        await using var server = new ProtocolApiFactory(directory.Path);
        using var http = server.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "engine-protocol-test");
        using var engine = new EngineTaskServerClient(http,
            protocolVersion: TaskServerProtocol.Current + 1);

        await Assert.ThrowsAsync<EngineProtocolException>(() => engine.EnsureCompatibleAsync(CancellationToken.None));
        var feed = await server.Services.GetRequiredService<TaskServerStore>()
            .GetOrchestratorFeedAsync(20, CancellationToken.None);
        Assert.Contains(feed.Entries, item => item.Kind == "protocol.startup-refused"
            && item.Text.Contains("task-server-protocol-older", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Engine_refuses_a_task_server_with_an_older_current_protocol()
    {
        var server = new ProtocolRangeDto(TaskServerProtocol.Current - 1, 1, TaskServerProtocol.Current - 1,
            "1.0.0", "server-1", [TaskServerProtocol.EngineClientKind]);
        using var http = new HttpClient(new CaptureHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new ProtocolCompatibilityResponse(true, server)),
        }))) { BaseAddress = new Uri("http://localhost") };
        using var client = new EngineTaskServerClient(http);

        await Assert.ThrowsAsync<EngineProtocolException>(() => client.EnsureCompatibleAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Engine_file_credential_reloads_on_an_existing_client()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "engine-rotation.token");
        File.WriteAllText(path, "generation-one");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var observed = new List<string?>();
        var observedProof = new List<string?>();
        using var http = new HttpClient(new EngineCredentialReloadHandler(path,
            new CaptureHandler(request =>
            {
                observed.Add(request.Headers.Authorization?.Parameter);
                observedProof.Add(request.Headers.TryGetValues("X-Principal-Consumer-Proof", out var values)
                    ? values.Single() : null);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            })));
        await http.GetAsync("https://task-server.example/first");
        File.WriteAllText(path, "generation-two");
        File.WriteAllText(path + ".consumer-proof", "engine\n" + new string('b', 64) + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path + ".consumer-proof", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await http.GetAsync("https://task-server.example/second");
        Assert.Equal(["generation-one", "generation-two"], observed);
        Assert.Equal([null, new string('b', 64)], observedProof);
    }

    [Fact]
    public async Task Engine_claim_uses_numeric_stage_values_expected_by_task_server()
    {
        string? requestJson = null;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            requestJson = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"empty\"}"),
            };
        })) { BaseAddress = new Uri("http://localhost") };
        using var client = new EngineTaskServerClient(http);

        await client.ClaimAsync(
            new OrchestrationClaimRequest("engine", "instance", [OrchestrationStage.ReviewDecision]),
            CancellationToken.None);

        using var body = JsonDocument.Parse(requestJson!);
        Assert.Equal(0, body.RootElement.GetProperty("supportedStages")[0].GetInt32());
    }

    [Fact]
    public async Task Engine_logs_an_applying_receipt_as_submitted_and_does_not_release_its_lease()
    {
        var now = new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc);
        var run = new OrchestrationRunDto("orch_wait", "project", "card", 1, "leased",
            OrchestrationStage.ReviewDecision, "{}", 0, now, now, null);
        var server = new ProtocolRangeDto(TaskServerProtocol.Current, 1, TaskServerProtocol.Current,
            "1.0.0", "server-1", [TaskServerProtocol.EngineClientKind]);
        var requests = new ConcurrentQueue<string>();
        var claims = 0;
        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Enqueue(path);
            if (path.EndsWith("/compatibility", StringComparison.Ordinal))
                return Reply(new ProtocolCompatibilityResponse(true, server));
            if (path.EndsWith("/claims", StringComparison.Ordinal))
            {
                var claim = (await request.Content!.ReadFromJsonAsync<OrchestrationClaimRequest>())!;
                if (claim.SupportedStages.Single() == OrchestrationStage.ReviewDecision
                    && Interlocked.Increment(ref claims) == 1)
                    return Reply(new OrchestrationClaimResponse("claimed", run,
                        new("lease", run.RunId, claim.EngineId, claim.InstanceId, 1, now, now.AddMinutes(2), "active")));
                return Reply(new OrchestrationClaimResponse("empty"));
            }
            if (path.EndsWith("/stages/complete", StringComparison.Ordinal))
                return Reply(run with { Status = "applying" });
            return new HttpResponseMessage(HttpStatusCode.Conflict);
        })) { BaseAddress = new Uri("http://localhost") };
        using var client = new EngineTaskServerClient(http);
        var log = new SubmissionLogger();
        using var service = new OrchestratorEngineService(
            new EngineOptions { ServerUrl = "http://localhost", ClientId = "engine", ReviewConcurrency = 1 },
            client, Enum.GetValues<OrchestrationStage>().Select(stage => new FixedDecision(stage)), log);
        await service.StartAsync(default);
        try
        {
            var message = await log.Submitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("status=applying", message);
            Assert.DoesNotContain(requests, path => path.EndsWith("/lease/release", StringComparison.Ordinal));
        }
        finally
        {
            await service.StopAsync(default);
        }
        Assert.DoesNotContain(log.Levels, level => level >= LogLevel.Warning);

        static HttpResponseMessage Reply<T>(T response) => new(HttpStatusCode.OK)
            { Content = JsonContent.Create(response) };
    }

    [Fact]
    public async Task Worker_rollout_drains_a_late_engine_claim_through_completion_retry()
    {
        using var temp = new TempDirectory();
        var now = new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc);
        var run = new OrchestrationRunDto("orch_late", "project", "card", 1, "leased",
            OrchestrationStage.ReviewDecision, "{}", 0, now, now, null);
        var server = new ProtocolRangeDto(TaskServerProtocol.Current, 1, TaskServerProtocol.Current,
            "1.0.0", "server-1", [TaskServerProtocol.EngineClientKind]);
        var oldClaimSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returnOldClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newClaimSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeRequests = new ConcurrentQueue<CompleteOrchestrationStageRequest>();
        var confirmCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldReviewClaims = 0;
        var releases = 0;

        using var http = new HttpClient(new CaptureHandler(async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/compatibility", StringComparison.Ordinal))
                return Reply(new ProtocolCompatibilityResponse(true, server));
            if (path.EndsWith("/claims", StringComparison.Ordinal))
            {
                var claim = (await request.Content!.ReadFromJsonAsync<OrchestrationClaimRequest>())!;
                if (claim.EngineId == "candidate")
                    newClaimSent.TrySetResult();
                if (claim.EngineId == "previous" && claim.SupportedStages.Single() == OrchestrationStage.ReviewDecision
                    && Interlocked.Increment(ref oldReviewClaims) == 1)
                {
                    oldClaimSent.TrySetResult();
                    await returnOldClaim.Task;
                    return Reply(new OrchestrationClaimResponse("claimed", run,
                        new("lease", run.RunId, claim.EngineId, claim.InstanceId, 3, now, now.AddMinutes(2), "active")));
                }
                return Reply(new OrchestrationClaimResponse("empty"));
            }
            if (path.EndsWith("/stages/complete", StringComparison.Ordinal))
            {
                completeRequests.Enqueue((await request.Content!.ReadFromJsonAsync<CompleteOrchestrationStageRequest>())!);
                if (completeRequests.Count == 1)
                    return new HttpResponseMessage(HttpStatusCode.BadGateway);
                await confirmCompletion.Task;
                return Reply(run with { Status = "applying" });
            }
            Interlocked.Increment(ref releases);
            return new HttpResponseMessage(HttpStatusCode.Conflict);
        })) { BaseAddress = new Uri("http://localhost") };
        using var client = new EngineTaskServerClient(http);
        var candidateRoot = Path.Combine(temp.Path, "candidate");
        var previousRoot = Path.Combine(temp.Path, "previous");
        Directory.CreateDirectory(candidateRoot);
        File.WriteAllText(HostRoleDrainControl.RequestPath(candidateRoot, "engine"),
            """{"id":"canary","requestedAtUtc":"2026-11-27T00:00:00Z","standby":true}""");

        using var oldEngine = Engine("previous", previousRoot);
        using var newEngine = Engine("candidate", candidateRoot);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await oldEngine.StartAsync(timeout.Token);
        await newEngine.StartAsync(timeout.Token);
        try
        {
            await oldClaimSent.Task.WaitAsync(timeout.Token);
            await UntilAsync(() => HostRoleDrainControl.ReadAcknowledgement(candidateRoot, "engine")?.Id == "canary",
                timeout.Token);
            Assert.False(newClaimSent.Task.IsCompleted);

            var drain = HostRoleDrainControl.RequestDrain(previousRoot, "engine");
            HostRoleDrainControl.Clear(candidateRoot, "engine");
            await newClaimSent.Task.WaitAsync(timeout.Token);
            await UntilAsync(() => HostRoleDrainControl.ReadAcknowledgement(previousRoot, "engine")
                is { ActiveSlots: > 0 } ack && ack.Id == drain.Id, timeout.Token);

            returnOldClaim.TrySetResult();
            await UntilAsync(() => completeRequests.Count == 2, timeout.Token);
            Assert.True(HostRoleDrainControl.ReadAcknowledgement(previousRoot, "engine")!.ActiveSlots > 0);
            confirmCompletion.TrySetResult();
            await UntilAsync(() => HostRoleDrainControl.ReadAcknowledgement(previousRoot, "engine")
                is { ActiveSlots: 0 } ack && ack.Id == drain.Id, timeout.Token);
            Assert.Equal(1, oldReviewClaims);
            Assert.Equal(0, releases);
            Assert.Equal(completeRequests.First(), completeRequests.Last());
        }
        finally
        {
            returnOldClaim.TrySetResult();
            confirmCompletion.TrySetResult();
            await oldEngine.StopAsync(timeout.Token);
            await newEngine.StopAsync(timeout.Token);
        }

        OrchestratorEngineService Engine(string id, string controlDirectory) => new(
            new EngineOptions { ServerUrl = "http://localhost", ClientId = id, ReviewConcurrency = 1,
                PollSeconds = 1, ControlDirectory = controlDirectory },
            client, Enum.GetValues<OrchestrationStage>().Select(stage => new FixedDecision(stage)),
            new SubmissionLogger());

        static HttpResponseMessage Reply<T>(T response) => new(HttpStatusCode.OK)
            { Content = JsonContent.Create(response) };

        static async Task UntilAsync(Func<bool> condition, CancellationToken ct)
        {
            while (!condition()) await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
        }
    }

    private sealed class FixedDecision(OrchestrationStage stage) : IOrchestrationStageHandler
    {
        public OrchestrationStage Stage => stage;
        public Task<OrchestrationStageDecision> ExecuteAsync(OrchestrationRunDto run, CancellationToken ct)
            => Task.FromResult(new OrchestrationStageDecision(OrchestrationAction.Continue, "{}"));
    }

    private sealed class SubmissionLogger : ILogger<OrchestratorEngineService>
    {
        public TaskCompletionSource<string> Submitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<LogLevel> Levels { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Levels.Enqueue(logLevel);
            var message = formatter(state, exception);
            if (message.StartsWith("orchestration decision submitted;", StringComparison.Ordinal))
                Submitted.TrySetResult(message);
        }
    }

    [Fact]
    [Trait("Category", "Guard")]
    public async Task Decision_plane_uses_studio_while_stage_claims_use_task_server()
    {
        var taskServerPaths = new List<string>();
        var studioPaths = new List<string>();
        using var taskServer = new HttpClient(new CaptureHandler(request =>
        {
            taskServerPaths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"status\":\"empty\"}") });
        })) { BaseAddress = new Uri("http://task-server.test") };
        using var studio = new HttpClient(new CaptureHandler(request =>
        {
            studioPaths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("[\"capacity:host-1:sample\"]") });
        })) { BaseAddress = new Uri("http://studio.test") };
        using var client = new EngineTaskServerClient(taskServer, studio);

        Assert.Equal(["capacity:host-1:sample"],
            await client.GetPendingDecisionGroundsAsync(10, CancellationToken.None));
        await client.ClaimAsync(new OrchestrationClaimRequest("engine", "instance",
            [OrchestrationStage.ReviewDecision]), CancellationToken.None);
        Assert.Equal(["/api/v1/orchestration/decision-grounds/pending"], studioPaths);
        Assert.Equal(["/api/v1/orchestration/claims"], taskServerPaths);
    }

    [Fact]
    public void Studio_decision_credential_overrides_task_server_credential_file()
    {
        var options = new EngineOptions
        {
            ServerUrl = "https://task-server.test",
            ClientId = "engine-a",
            ClientCredentialFile = "task-server-credential-file",
            DecisionPlaneUrl = "https://studio.test",
            DecisionPlaneClientCredential = "studio-engine-secret",
        };
        using var client = EngineTaskServerClient.CreateHttpClient(options, decisionPlane: true);
        Assert.Equal("https://studio.test/", client.BaseAddress?.ToString());
        Assert.Equal("studio-engine-secret", client.DefaultRequestHeaders.Authorization?.Parameter);
    }

    [Fact]
    public void Decision_plane_client_never_carries_the_task_server_credential()
    {
        var options = new EngineOptions
        {
            ServerUrl = "https://task-server.test",
            ClientId = "engine-a",
            ClientCredential = "task-server-secret",
            DecisionPlaneUrl = "http://127.0.0.1:5000",
        };
        using var client = EngineTaskServerClient.CreateHttpClient(options, decisionPlane: true);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public void Separate_decision_plane_requires_its_own_credential_even_on_loopback()
    {
        var values = new Dictionary<string, string?>
        {
            ["SERVER_URL"] = "https://tasks.example.test",
            ["CLIENT_ID"] = "engine-a",
            ["CLIENT_CREDENTIAL"] = "task-server-secret",
            ["DECISION_PLANE_URL"] = "https://studio.example.test",
        };
        var error = Assert.Throws<ArgumentException>(() => EngineOptions.Parse(key => values.GetValueOrDefault(key)));
        Assert.Contains("DECISION_PLANE_CLIENT_CREDENTIAL", error.Message);
        values["DECISION_PLANE_URL"] = "https://tasks.example.test/";
        Assert.Null(EngineOptions.Parse(key => values.GetValueOrDefault(key)).DecisionPlaneUrl);
        // Studio's decision routes always require an engine bearer, so loopback needs one too.
        values["DECISION_PLANE_URL"] = "http://127.0.0.1:5000";
        Assert.Contains("DECISION_PLANE_CLIENT_CREDENTIAL", Assert.Throws<ArgumentException>(
            () => EngineOptions.Parse(key => values.GetValueOrDefault(key))).Message);
        values["DECISION_PLANE_CLIENT_CREDENTIAL"] = "studio-engine-secret";
        var loopback = EngineOptions.Parse(key => values.GetValueOrDefault(key));
        Assert.Equal("http://127.0.0.1:5000", loopback.DecisionPlaneUrl);
        Assert.Equal("studio-engine-secret", loopback.DecisionPlaneClientCredential);
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    [Fact]
    public void Engine_env_contract_resolves_identity_credential_and_stage_caps()
    {
        var values = new Dictionary<string, string?>
        {
            ["SERVER_URL"] = "https://tasks.example.test",
            ["CLIENT_ID"] = "engine-a",
            ["CLIENT_CREDENTIAL"] = "secret",
            ["REVIEW_CONCURRENCY"] = "7",
            ["COUNCIL_CONCURRENCY"] = "6",
            ["POST_PROCESSING_CONCURRENCY"] = "5",
            ["GATE_DISPATCH_CONCURRENCY"] = "3",
            ["COMPLETION_JUDGE_CONCURRENCY"] = "2",
        };

        var options = EngineOptions.Parse(key => values.GetValueOrDefault(key));

        Assert.Equal("https://tasks.example.test", options.ServerUrl);
        Assert.Equal("engine-a", options.ClientId);
        Assert.Equal("secret", options.ClientCredential);
        Assert.Equal(7, options.ReviewConcurrency);
        Assert.Equal(6, options.CouncilConcurrency);
        Assert.Equal(5, options.PostProcessingConcurrency);
        Assert.Equal(3, options.GateDispatchConcurrency);
        Assert.Equal(2, options.CompletionJudgeConcurrency);
        Assert.False(options.RemotePostBuildTestEnabled);
        values["REMOTE_POST_BUILD_TEST_GATE_ENABLED"] = "1";
        Assert.True(EngineOptions.Parse(key => values.GetValueOrDefault(key)).RemotePostBuildTestEnabled);
        values["DECISION_PLANE_URL"] = "https://studio.example.test/";
        values["DECISION_PLANE_CLIENT_CREDENTIAL"] = "studio-engine-secret";
        var split = EngineOptions.Parse(key => values.GetValueOrDefault(key));
        Assert.Equal("https://studio.example.test", split.DecisionPlaneUrl);
        Assert.Equal("studio-engine-secret", split.DecisionPlaneClientCredential);
    }

    [Fact]
    public void Non_loopback_server_requires_https_and_credential()
    {
        var insecure = new Dictionary<string, string?>
        {
            ["SERVER_URL"] = "http://tasks.example.test",
            ["CLIENT_ID"] = "engine-a",
            ["CLIENT_CREDENTIAL"] = "secret",
        };
        var anonymous = new Dictionary<string, string?>
        {
            ["SERVER_URL"] = "https://tasks.example.test",
            ["CLIENT_ID"] = "engine-a",
        };

        Assert.Contains("HTTPS", Assert.Throws<ArgumentException>(
            () => EngineOptions.Parse(key => insecure.GetValueOrDefault(key))).Message);
        Assert.Contains("CLIENT_CREDENTIAL", Assert.Throws<ArgumentException>(
            () => EngineOptions.Parse(key => anonymous.GetValueOrDefault(key))).Message);
    }

    [Fact]
    public void Engine_reads_owner_only_credential_file_and_rejects_exposed_or_ambiguous_input()
    {
        using var temp = new TempDirectory();
        var file = Path.Combine(temp.Path, "engine.token");
        File.WriteAllText(file, "file-secret\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var values = new Dictionary<string, string?>
        {
            ["SERVER_URL"] = "http://task-server:5071",
            ["CLIENT_ID"] = "engine-a",
            ["ENGINE_ALLOW_INSECURE_HTTP"] = "1",
            ["CLIENT_CREDENTIAL_FILE"] = file,
        };

        Assert.Equal("file-secret", EngineOptions.Parse(key => values.GetValueOrDefault(key)).ClientCredential);
        values["CLIENT_CREDENTIAL"] = "other-secret";
        Assert.Contains("only one", Assert.Throws<ArgumentException>(
            () => EngineOptions.Parse(key => values.GetValueOrDefault(key))).Message);
        values.Remove("CLIENT_CREDENTIAL");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.GroupRead);
            Assert.Contains("owner-readable", Assert.Throws<ArgumentException>(
                () => EngineOptions.Parse(key => values.GetValueOrDefault(key))).Message);
        }
    }

    [Fact]
    public void Insecure_http_requires_explicit_opt_in_and_never_admits_another_scheme()
    {
        var values = new Dictionary<string, string?>
        {
            ["SERVER_URL"] = "http://task-server:5071",
            ["CLIENT_ID"] = "engine-a",
            ["CLIENT_CREDENTIAL"] = "secret",
        };

        var refused = Assert.Throws<ArgumentException>(
            () => EngineOptions.Parse(key => values.GetValueOrDefault(key)));
        Assert.Contains("ENGINE_ALLOW_INSECURE_HTTP", refused.Message, StringComparison.Ordinal);

        values["ENGINE_ALLOW_INSECURE_HTTP"] = "1";
        var allowed = EngineOptions.Parse(key => values.GetValueOrDefault(key));
        Assert.True(allowed.AllowInsecureHttp);
        Assert.Equal("http://task-server:5071", allowed.ServerUrl);

        values["SERVER_URL"] = "ftp://task-server:5071";
        Assert.Throws<ArgumentException>(
            () => EngineOptions.Parse(key => values.GetValueOrDefault(key)));
    }

    [Fact]
    public void Version_surface_contains_release_and_git_sha()
    {
        var repositoryVersion = File.ReadAllText(Path.Combine(RepositoryRoot(), "VERSION")).Trim();
        Assert.StartsWith($"orchestrator-engine {repositoryVersion} (", EngineVersion.Display);
        Assert.EndsWith(")", EngineVersion.Display);
    }

    [Fact]
    public async Task Flow_definition_is_server_data_and_all_five_engine_stages_reach_completion()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path, TimeProvider.System);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(
            new CreateWorkspaceRequest("Engine", "wsp-engine"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Engine", "ENG", "prj-engine"), "test", default);
        var task = await store.CreateTaskAsync(
            project.ProjectId,
            new CreateTaskRequest("Run engine flow", State: "4-auto-review", TaskId: "tsk-engine"),
            "test",
            default);
        // The five card flow stages; OperatorSweep is a periodic occurrence, not a flow step.
        OrchestrationStage[] stages =
        [
            OrchestrationStage.ReviewDecision,
            OrchestrationStage.Council,
            OrchestrationStage.PostProcessing,
            OrchestrationStage.GateDispatch,
            OrchestrationStage.CompletionJudge,
        ];
        var definition = await store.UpsertFlowDefinitionAsync(
            project.ProjectId,
            new UpsertFlowDefinitionRequest(null, stages),
            "test",
            default);
        var run = await store.CreateOrchestrationRunAsync(
            project.ProjectId,
            new CreateOrchestrationRunRequest(task.TaskId, """{"agentOutcome":"done"}""", "flow-1"),
            "test",
            default);

        Assert.Equal(1, definition.Version);
        foreach (var stage in stages)
        {
            var claim = await store.ClaimOrchestrationAsync(
                new OrchestrationClaimRequest("engine-a", "instance-a", [stage]),
                "engine-a",
                default);
            Assert.Equal("claimed", claim.Status);
            Assert.Equal(run.RunId, claim.Run!.RunId);
            var action = stage == OrchestrationStage.CompletionJudge
                ? OrchestrationAction.Complete
                : OrchestrationAction.Continue;
            run = await store.CompleteOrchestrationStageAsync(
                run.RunId,
                new CompleteOrchestrationStageRequest(
                    "engine-a",
                    "instance-a",
                    claim.Lease!.LeaseId,
                    claim.Lease.Fence,
                    stage,
                    action,
                    """{"ok":true}""",
                    $"settle-{stage}"),
                "engine-a",
                default);
        }

        Assert.Equal("completed", run.Status);
        Assert.Equal(5, run.StageResults!.Count);
        Assert.Equal("5-human-review", (await store.GetTaskAsync(
            project.ProjectId, task.TaskId, default))!.State);
    }

    [Fact]
    public async Task Engine_restart_reclaims_the_server_owned_run_after_lease_expiry()
    {
        using var temp = new TempDirectory();
        var clock = new AdjustableTimeProvider(new DateTimeOffset(2026, 7, 25, 10, 0, 0, TimeSpan.Zero));
        var store = Store(temp.Path, clock, minimumLeaseSeconds: 30, maximumLeaseSeconds: 60);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(
            new CreateWorkspaceRequest("Restart", "wsp-restart"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Restart", "RST", "prj-restart"), "test", default);
        var task = await store.CreateTaskAsync(
            project.ProjectId,
            new CreateTaskRequest("Survive restart", State: "4-auto-review", TaskId: "tsk-restart"),
            "test",
            default);
        await store.UpsertFlowDefinitionAsync(
            project.ProjectId,
            new UpsertFlowDefinitionRequest(null, [OrchestrationStage.ReviewDecision]),
            "test",
            default);
        var run = await store.CreateOrchestrationRunAsync(
            project.ProjectId,
            new CreateOrchestrationRunRequest(task.TaskId, "{}", "restart-1"),
            "test",
            default);
        var beforeRestart = await store.ClaimOrchestrationAsync(
            new OrchestrationClaimRequest(
                "engine-a", "process-1", [OrchestrationStage.ReviewDecision], 30),
            "engine-a",
            default);

        clock.Advance(TimeSpan.FromSeconds(31));
        var afterRestart = await store.ClaimOrchestrationAsync(
            new OrchestrationClaimRequest(
                "engine-a", "process-2", [OrchestrationStage.ReviewDecision], 30),
            "engine-a",
            default);

        Assert.Equal("claimed", afterRestart.Status);
        Assert.Equal(run.RunId, afterRestart.Run!.RunId);
        Assert.True(afterRestart.Lease!.Fence > beforeRestart.Lease!.Fence);
        var stale = await Assert.ThrowsAsync<TaskServerConflictException>(() =>
            store.CompleteOrchestrationStageAsync(
                run.RunId,
                new CompleteOrchestrationStageRequest(
                    "engine-a",
                    "process-1",
                    beforeRestart.Lease.LeaseId,
                    beforeRestart.Lease.Fence,
                    OrchestrationStage.ReviewDecision,
                    OrchestrationAction.Complete,
                    "{}",
                    "stale-completion"),
                "engine-a",
                default));
        Assert.Equal("stale-fence", stale.Code);
    }

    [Fact]
    public async Task Generic_orchestration_reissues_are_bounded_across_attempts()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path, TimeProvider.System);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(
            new CreateWorkspaceRequest("Reissue", "wsp-reissue"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(workspace.WorkspaceId, "Reissue", "REI", "prj-reissue"),
            "test",
            default);
        var task = await store.CreateTaskAsync(
            project.ProjectId,
            new CreateTaskRequest("Bound remote reissue", State: "4-auto-review", TaskId: "tsk-reissue"),
            "test",
            default);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            if (attempt > 1)
            {
                task = (await store.UpdateTaskAsync(
                    project.ProjectId,
                    task.TaskId,
                    new UpdateTaskRequest(null, null, "4-auto-review", task.Version),
                    "coding-run",
                    default))!;
            }

            var run = await store.CreateOrchestrationRunAsync(
                project.ProjectId,
                new CreateOrchestrationRunRequest(
                    task.TaskId,
                    """{"agentOutcome":"needs-input"}""",
                    $"review-{attempt}"),
                "review-executor",
                default);
            var claim = await store.ClaimOrchestrationAsync(
                new OrchestrationClaimRequest(
                    "engine-a", $"instance-{attempt}", [OrchestrationStage.ReviewDecision]),
                "engine-a",
                default);
            run = await store.CompleteOrchestrationStageAsync(
                run.RunId,
                new CompleteOrchestrationStageRequest(
                    "engine-a",
                    $"instance-{attempt}",
                    claim.Lease!.LeaseId,
                    claim.Lease.Fence,
                    OrchestrationStage.ReviewDecision,
                    OrchestrationAction.Reissue,
                    "{}",
                    $"reissue-{attempt}"),
                "engine-a",
                default);
            task = (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!;

            Assert.Equal(attempt, run.ReissueAttempts);
            if (attempt <= OrchestrationDefaults.MaxReissueAttempts)
            {
                Assert.Equal("reissued", run.Status);
                Assert.Equal("2-ready", task.State);
            }
            else
            {
                Assert.Equal("escalated", run.Status);
                Assert.Equal("5e-escalated", task.State);
            }
        }
    }

    [Fact]
    public async Task Task_version_change_supersedes_stale_decision_without_overwriting_the_operator()
    {
        using var temp = new TempDirectory();
        var store = Store(temp.Path, TimeProvider.System);
        await store.InitializeAsync();
        var workspace = await store.CreateWorkspaceAsync(
            new CreateWorkspaceRequest("Supersede", "wsp-supersede"), "test", default);
        var project = await store.CreateProjectAsync(
            new CreateProjectRequest(
                workspace.WorkspaceId, "Supersede", "SUP", "prj-supersede"),
            "test",
            default);
        var task = await store.CreateTaskAsync(
            project.ProjectId,
            new CreateTaskRequest(
                "Original review subject", State: "4-auto-review", TaskId: "tsk-supersede"),
            "test",
            default);
        var run = await store.CreateOrchestrationRunAsync(
            project.ProjectId,
            new CreateOrchestrationRunRequest(task.TaskId, "{}", "supersede-run"),
            "review-executor",
            default);
        task = (await store.UpdateTaskAsync(
            project.ProjectId,
            task.TaskId,
            new UpdateTaskRequest("Changed while decision was pending", null, null, task.Version),
            "operator",
            default))!;
        var claim = await store.ClaimOrchestrationAsync(
            new OrchestrationClaimRequest(
                "engine-a", "instance-a", [OrchestrationStage.ReviewDecision]),
            "engine-a",
            default);

        run = await store.CompleteOrchestrationStageAsync(
            run.RunId,
            new CompleteOrchestrationStageRequest(
                "engine-a",
                "instance-a",
                claim.Lease!.LeaseId,
                claim.Lease.Fence,
                OrchestrationStage.ReviewDecision,
                OrchestrationAction.Continue,
                "{}",
                "superseded-settlement"),
            "engine-a",
            default);

        Assert.Equal("superseded", run.Status);
        var preserved = (await store.GetTaskAsync(project.ProjectId, task.TaskId, default))!;
        Assert.Equal("4-auto-review", preserved.State);
        Assert.Equal("Changed while decision was pending", preserved.Title);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Engine_project_is_a_pure_contract_api_client()
    {
        var engineRoot = Path.Combine(RepositoryRoot(), "orchestrator-engine");
        var project = XDocument.Load(Path.Combine(engineRoot, "OrchestratorEngine.csproj"));
        string[] Includes(string element) => project.Descendants(element)
            .Select(item => ((string?)item.Attribute("Include") ?? "").Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal([
            "../cli-hosting/AgentStudio.CliHosting.csproj",
            "../contracts/TaskServer.Contracts/TaskServer.Contracts.csproj",
            "../orchestration-decisions/Orchestration.Decisions.csproj",
        ], Includes("ProjectReference"));
        // AGT-4440 uses the shared host outbox for outbound usage delivery.
        // Orchestration state remains behind the Task Server contract.
        Assert.Equal(["../cli-hosting/HostSources/ModelInvocationOutbox.cs"], Includes("Compile"));
        Assert.Equal(["Anthropic", "Microsoft.Data.Sqlite", "SQLitePCLRaw.lib.e_sqlite3"], Includes("PackageReference"));

        var sources = Directory.EnumerateFiles(engineRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        foreach (var source in sources)
        {
            var text = File.ReadAllText(source);
            Assert.DoesNotContain("TaskScanner", text);
            Assert.DoesNotContain("TaskServerStore", text);
            var relativePath = Path.GetRelativePath(engineRoot, source);
            // The publisher handles outbox exceptions. SQLite access lives in the shared outbox.
            if (relativePath == "EngineModelInvocationPublisher.cs")
                text = text.Replace("using Microsoft.Data.Sqlite;", "", StringComparison.Ordinal)
                    .Replace("SqliteException", "", StringComparison.Ordinal);
            Assert.DoesNotContain("Sqlite", text, StringComparison.OrdinalIgnoreCase);
            // EngineOptions reads owner-only credential files at startup.
            if (relativePath != "EngineOptions.cs")
                Assert.DoesNotContain("File.", text);
            Assert.DoesNotContain("Directory.", text);
        }
    }

    private static TaskServerStore Store(
        string path,
        TimeProvider clock,
        int minimumLeaseSeconds = 30,
        int maximumLeaseSeconds = 600)
        => new(
            Options.Create(new TaskServerOptions
            {
                DataDirectory = path,
                MinimumLeaseSeconds = minimumLeaseSeconds,
                MaximumLeaseSeconds = maximumLeaseSeconds,
            }),
            clock);

    private static string RepositoryRoot()
        => AgentStudio.TestSupport.RepositoryRoot.Find();

    private sealed class AdjustableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"orchestrator-engine-tests-{Guid.NewGuid():N}");

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class ProtocolApiFactory(string dataDirectory) : WebApplicationFactory<TaskServerProgram>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskServer:DataDirectory"] = dataDirectory,
                    ["TaskServer:ListenUrl"] = string.Empty,
                    ["TaskServer:RetentionSchedulerEnabled"] = "false",
                }));
        }
    }
}
