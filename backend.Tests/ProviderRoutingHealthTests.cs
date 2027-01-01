extern alias TaskServerAssembly;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Cli;
using AgentStudio.Host;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StandaloneTaskServer = TaskServerAssembly::AgentStudio.TaskServer;
using TaskServerProgram = TaskServerAssembly::Program;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: circuit time is injected and advanced explicitly.
public sealed class ProviderRoutingHealthTests : IDisposable
{
    private const string RejectedSignIn = "Invalid API key. Please run /login";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "provider-health-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Error_rate_holds_only_the_failing_provider_and_expires_for_a_recovery_attempt()
    {
        var clock = new Clock();
        var health = new ProviderRoutingHealth(clock);
        for (var i = 0; i < 4; i++) health.Observe("claude", ProviderCallCauses.ProviderUnavailable);
        Assert.Null(health.UnavailableReason("claude"));
        health.Observe("claude", ProviderCallCauses.ProviderUnavailable);
        Assert.Contains("error rate", health.UnavailableReason("claude"));
        Assert.Null(health.UnavailableReason("codex"));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(health.UnavailableReason("claude"));
        health.Observe("claude", ProviderCallCauses.Completed);
        Assert.Null(health.UnavailableReason("claude"));
    }

    [Fact]
    public async Task Failed_short_versions_reach_the_ledger_but_not_provider_health()
    {
        var health = new ProviderRoutingHealth(new Clock());
        var (registry, ledger) = Dispatch(health, _ => false);
        for (var call = 0; call < 10; call++)
            Assert.False((await RunAsync(registry, RuntimePromptService.CardShortVersion)).Ok);

        Assert.Null(health.UnavailableReason("claude"));
        var executions = ledger.Query().Events.Where(entry => entry.Kind == "executed").ToList();
        Assert.Equal(10, executions.Count);
        Assert.All(executions, entry => Assert.Equal((true, ProviderCallCauses.SignInRejected),
            (entry.ProviderFailure, entry.Cause)));
    }

    [Fact]
    public async Task Five_calls_with_a_rejected_sign_in_block_the_provider()
    {
        var health = new ProviderRoutingHealth(new Clock());
        var (registry, _) = Dispatch(health, _ => false);
        for (var call = 0; call < 5; call++)
        {
            Assert.Null(health.UnavailableReason("claude"));
            await RunAsync(registry, RuntimePromptService.SummaryProtocol);
        }
        Assert.Contains("error rate", health.UnavailableReason("claude"));
    }

    [Theory]
    [InlineData(RuntimePromptService.CardShortVersion, true)]
    [InlineData(RuntimePromptService.SummaryProtocol, false)]
    public async Task A_successful_short_version_does_not_lift_a_block_that_opened_during_the_call(
        string template, bool staysBlocked)
    {
        var health = new ProviderRoutingHealth(new Clock());
        var (registry, _) = Dispatch(health, _ =>
        {
            for (var failure = 0; failure < 5; failure++) health.Observe("claude", ProviderCallCauses.NoConnection);
            return true;
        });

        Assert.True((await RunAsync(registry, template)).Ok);

        Assert.Equal(staysBlocked, health.UnavailableReason("claude") is not null);
    }

    [Theory]
    [InlineData(OneShotJobErrors.OutputTokenLimit, ProviderCallCauses.OutputLimitReached)]
    [InlineData("Injected failure.", ProviderCallCauses.Unknown)]
    public async Task Ten_tag_calls_without_a_usable_answer_leave_the_provider_open(string error, string cause)
    {
        var health = new ProviderRoutingHealth(new Clock());
        var (registry, ledger) = Dispatch(health, _ => false, error);
        for (var call = 0; call < 10; call++)
            Assert.False((await RunAsync(registry, "auto-tag.md")).Ok);

        Assert.Null(health.UnavailableReason("claude"));
        var executions = ledger.Query().Events.Where(entry => entry.Kind == "executed").ToList();
        Assert.Equal(10, executions.Count);
        Assert.All(executions, entry => Assert.Equal((false, cause), (entry.ProviderFailure, entry.Cause)));
    }

    [Fact]
    public void A_call_that_is_no_outage_is_not_a_success_either()
    {
        var health = new ProviderRoutingHealth(new Clock());
        for (var call = 0; call < 4; call++) health.Observe("claude", ProviderCallCauses.LimitReached);
        for (var call = 0; call < 10; call++) health.Observe("claude", ProviderCallCauses.OutputLimitReached);
        Assert.Null(health.UnavailableReason("claude"));
        health.Observe("claude", ProviderCallCauses.LimitReached);
        Assert.NotNull(health.UnavailableReason("claude"));

        // Neither does it lift the open block.
        health.Observe("claude", ProviderCallCauses.Stopped);
        Assert.NotNull(health.UnavailableReason("claude"));
    }

    [Fact]
    public void Opening_a_block_writes_one_log_line_with_the_provider_and_the_causes()
    {
        var log = new LineLog();
        var health = new ProviderRoutingHealth(new Clock(), log);
        for (var call = 0; call < 3; call++) health.Observe("claude", ProviderCallCauses.SignInRejected);
        health.Observe("claude", ProviderCallCauses.Completed);
        Assert.Empty(log.Lines);
        health.Observe("claude", ProviderCallCauses.TimedOut);

        var line = Assert.Single(log.Lines);
        Assert.Contains("provider=claude", line);
        Assert.Contains("causes=sign-in-rejected=3, timed-out=1", line);
    }

    [Theory]
    [InlineData(RunStatuses.Completed, 0, null, ProviderCallCauses.Completed)]
    [InlineData(RunStatuses.Stopped, 143, null, ProviderCallCauses.Stopped)]
    [InlineData(RunStatuses.Failed, 1, "API Error: Claude's response exceeded the 32000 output token maximum.", ProviderCallCauses.OutputLimitReached)]
    [InlineData(RunStatuses.Failed, 1, "  curl: (7) connection refused", ProviderCallCauses.Unknown)]
    [InlineData(RunStatuses.Failed, 1, null, ProviderCallCauses.Unknown)]
    [InlineData(RunStatuses.Failed, 1, RejectedSignIn, ProviderCallCauses.SignInRejected)]
    public void A_local_coding_run_reports_the_cause_its_output_shows(
        string status, int exitCode, string? stderr, string expected)
    {
        CliOutputLine[] output = stderr is null ? [] : [new() { Stream = "stderr", Text = stderr }];

        Assert.Equal(expected, AgentStudio.Runner.ProjectRunner.ExecutionCause("claude",
            new() { Status = status, ExitCode = exitCode }, output));
    }

    private static Task<CliOneShotResult> RunAsync(CliOneShotRegistry registry, string template)
        => registry.Require("claude").RunAsync(new("claude", ModelIds.ClaudeSonnet5, "bounded prompt")
            { Source = "result-summary", TemplateRef = template });

    private (CliOneShotRegistry Registry, ModelSelectionLedger Ledger) Dispatch(
        ProviderRoutingHealth health, Func<CliOneShotRequest, bool> succeeds, string error = RejectedSignIn)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var ledger = new ModelSelectionLedger(config);
        var selection = new ModelSelectionService(
            new QuotaService(NullLogger<QuotaService>.Instance, [], config,
                new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance)),
            new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config),
            new CliQuotaFallbackService(config, NullLogger<CliQuotaFallbackService>.Instance),
            new CliQuotaWaitPolicyService(NullLogger<CliQuotaWaitPolicyService>.Instance, config),
            new AgentStudio.Projects.ProjectSettingsService(
                NullLogger<AgentStudio.Projects.ProjectSettingsService>.Instance, config),
            ledger: new LoggingModelSelectionLedger(
                NullLogger<LoggingModelSelectionLedger>.Instance, config, ledger: ledger),
            health: health);
        return (new CliOneShotRegistry([new ScriptedOneShot(request => ScriptedOneShot.Answer(succeeds(request), error: error))],
            modelSelection: selection), ledger);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Networked_routing_accepts_failure_samples_only_from_the_task_server(bool legacyRemoteConfiguration)
    {
        const string planPath = ModelRouteAuthorityPaths.Plan;
        const string eventsPath = "/api/model-selection/events";
        const string project = "routing-demo";
        const string executor = "coding";
        const string host = "coding-host";
        const string generation = "native-cli-store:100";
        var account = ProviderAccountDigest.Create("claude", "routing-fixture");
        var clock = new Clock(new DateTimeOffset(2030, 11, 4, 12, 0, 0, TimeSpan.Zero));
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var settings = new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Security:Profile"] = "networked",
            ["AllowedHosts"] = "studio.test",
            ["PublicDemo:Enabled"] = "false",
            ["Watcher:Enabled"] = "false",
            ["TaskServer:QuotaAdmissionBearerToken"] = secret,
        };
        Directory.CreateDirectory(_root);
        var serverOptions = Options.Create(new StandaloneTaskServer.TaskServerOptions
        {
            DataDirectory = Path.Combine(_root, "task-server"),
            QuotaAdmissionBaseUrl = "https://studio.test",
            QuotaAdmissionBearerToken = legacyRemoteConfiguration ? null : secret,
            ModelRouteAdmissionEnabled = true,
        });
        var remote = new TaskCompletionSource<TestServer>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (legacyRemoteConfiguration)
        {
            // Studio already has a persisted peer credential. Task Server's old startup
            // token differs from the credential Studio uses, as after principal rotation.
            var peerCredential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var installed = new StandaloneTaskServer.TaskServerStore(serverOptions, clock);
            await installed.InitializeAsync();
            await installed.EnsureBootstrapPrincipalAsync("studio-peer", TaskServerPrincipalKinds.Studio,
                peerCredential, null, default);
            settings["TaskServer:BaseUrl"] = "https://task-server.test";
            settings["TaskServer:AuthToken"] = peerCredential;
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var now = clock.GetUtcNow().UtcDateTime;
        new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance).Write([
            new QuotaSnapshot { CliType = "claude", SubscriptionKey = account, FetchedAt = now,
                Windows = [new() { Label = "Weekly", UsedPct = 10, ResetAt = now.AddDays(3) }] },
        ]);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings))
                .ConfigureTestServices(services =>
                {
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                    if (legacyRemoteConfiguration)
                    {
                        services.AddHttpClient(TaskServerPlaneProxy.ClientName)
                            .ConfigurePrimaryHttpMessageHandler(() => new RemoteHandler(remote.Task));
                        services.AddHttpClient(TaskServerPlaneProxy.ModelRoutingVerificationClientName,
                                client => client.Timeout = TimeSpan.FromSeconds(15))
                            .ConfigurePrimaryHttpMessageHandler(() => new RemoteHandler(remote.Task));
                    }
                }));
        var options = new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false };
        using var runner = factory.CreateClient(options);
        using var authority = factory.CreateClient(options);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var enrollment = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("reporter", [RunnerScopes.Events], null, null, ["other-project"])).Code);
        runner.DefaultRequestHeaders.Authorization = new("Bearer", enrollment.Secret);
        authority.DefaultRequestHeaders.Authorization = new("Bearer", ModelRouteAuthorityCredential.Derive(secret));
        var ledger = factory.Services.GetRequiredService<ModelSelectionLedger>();
        var health = factory.Services.GetRequiredService<ProviderRoutingHealth>();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        using var probe = await authority.GetAsync(planPath);
        Assert.Equal(HttpStatusCode.NoContent, probe.StatusCode);

        var route = new SelectionRoute("claude", null, null);
        var request = new SelectionRequest
        {
            Host = new("assigned-host"), ExecutorId = "assigned-executor", Project = project, TaskKey = "ROUTE-1",
            Pins = new(route.CliType, route.Model, route.ThinkingLevel), IsExplicitPin = true,
        };
        ModelRouteAdmissionRequest PlanRequest(string key) => new(request with { AttemptId = key }, [route], []);

        using var deniedPlan = await runner.PostAsJsonAsync(planPath, PlanRequest("unauthorized"));
        Assert.Equal(HttpStatusCode.Forbidden, deniedPlan.StatusCode);
        foreach (var entry in new[]
        {
            new ModelSelectionEvent { Kind = "waiting", Consumer = "coding", Project = project },
            new ModelSelectionEvent { Kind = "health-marked", Consumer = "coding", Host = "assigned-host" },
        })
        {
            using var denied = await runner.PostAsJsonAsync(eventsPath, entry);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        for (var index = 0; index < 5; index++)
        {
            var unissued = new ModelRouteAssignment("unknown-selection-" + index, "unknown-decision", "unissued-run",
                request.ExecutorId!, request.Host!.HostId!, project, request.TaskKey!, null, route);
            using var denied = await runner.PostAsJsonAsync(ModelRouteAuthorityPaths.Executions,
                new ModelRouteExecutionReport(unissued, true));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        Assert.Empty(ledger.Query().Events);
        Assert.Null(health.UnavailableReason("codex"));
        Assert.Null(health.UnavailableReason("claude"));

        async Task<SelectionResult> PlanAsync(string key)
        {
            using var response = await authority.PostAsJsonAsync(planPath, PlanRequest(key));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<SelectionResult>(json))!;
        }

        var planned = await PlanAsync("plan-only");
        Assert.True(planned.ShouldLaunch, planned.Reason);
        Assert.NotNull(planned.LedgerId);
        using var planOnly = await authority.PostAsJsonAsync(eventsPath, new ModelSelectionEvent
        {
            Kind = "executed", Consumer = "coding", ExecutionId = planned.LedgerId, ProviderFailure = true,
        });
        Assert.Equal(HttpStatusCode.Forbidden, planOnly.StatusCode);
        var wrongRoute = new ModelRouteAssignment(planned.LedgerId, "plan-only", "unissued-run",
            request.ExecutorId!, request.Host!.HostId!, project, request.TaskKey!, null, route with { CliType = "codex" });
        using var mismatch = await authority.PostAsJsonAsync(ModelRouteAuthorityPaths.Executions,
            new ModelRouteExecutionReport(wrongRoute, true));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);
        Assert.Empty(ledger.ExecutionUsage(clock.GetUtcNow(), new HashSet<string> { project }));

        var clients = new StudioClients(factory, options);
        await using var remoteFactory = new RemoteTaskServerFactory(serverOptions.Value, enrollment.Secret, clients, clock);
        remote.SetResult(remoteFactory.Server);
        var store = remoteFactory.Services.GetRequiredService<StandaloneTaskServer.TaskServerStore>();
        var admission = remoteFactory.Services.GetRequiredService<StandaloneTaskServer.HttpModelRouteAdmission>();
        var workspace = await store.CreateWorkspaceAsync(new AgentStudio.TaskServer.Contracts.CreateWorkspaceRequest("Routing"), "test", default);
        var cardProject = await store.CreateProjectAsync(new CreateProjectRequest(workspace.WorkspaceId, project, "ROUTE"),
            "test", default);
        await store.RegisterRunnerAsync(executor,
            new RegisterRunnerRequest(executor, host, executor, "1.0.0", TaskServerProtocol.Current,
                [ReviewCapabilities.CodingExecutor]), "test", default);
        await store.AdvertiseCapabilitiesAsync(new CapabilityAdvertisementRequest(executor, executor,
            CapabilityProtocol.CurrentSchemaVersion, now, 300, 1,
            [new(CapabilityProtocol.CodingExecutor, "executor"),
             new(CapabilityProtocol.ProviderAuthentication("claude"), "provider-auth",
                 CredentialGeneration: generation, EffectiveSource: "native-cli-store"),
             new(CapabilityProtocol.CliExecution("claude"), "cli-execution"),
             new(CapabilityProtocol.ModelAcceptance("claude", "claude-sonnet-5"), "model-acceptance")]), executor, default);
        var principal = await store.EnsureBootstrapPrincipalAsync(executor, TaskServerPrincipalKinds.Runner, null, executor, default);
        using var quotaClient = remoteFactory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://task-server.test"), HandleCookies = false });
        quotaClient.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
        quotaClient.DefaultRequestHeaders.Authorization = new("Bearer", principal!.Credential);
        using var quotaClaim = await quotaClient.PostAsJsonAsync($"/api/v1/runners/{executor}/quota/claim",
            new HostQuotaClaimRequest(executor, "claude", account, new(account, generation)));
        quotaClaim.EnsureSuccessStatusCode();

        // The first run reaches the output limit and is no outage. The next five are.
        for (var index = 0; index < 6; index++)
        {
            Assert.Null(health.UnavailableReason("claude"));
            await store.CreateTaskAsync(cardProject.ProjectId, new AgentStudio.TaskServer.Contracts.CreateTaskRequest($"Card {index}", "Fixture", "2-ready"),
                "test", default);
            Assert.Equal("empty", (await store.ClaimAsync(new ClaimRequest(executor, executor), executor, default)).Status);
            await admission.RefreshesIdle();
            var claim = await store.ClaimAsync(new ClaimRequest(executor, executor), executor, default);
            Assert.True(claim.Status == "claimed", claim.Message);
            Assert.NotNull(claim.ModelSelection?.LedgerId);
            Assert.Equal(account, claim.ModelSelection.AccountQuota?.Binding.SubscriptionKey);
            var runId = claim.Run!.RunId;
            var lease = claim.Lease!;
            var facts = ExecutionOutcomeAdapter.Classify(new ExecutionRawFacts(runId, ExecutionAttemptKind.Coding,
                ProviderTerminalEvent: index == 0 ? """{"type":"result","is_error":true,"stop_reason":"max_tokens"}""" : null,
                StdErr: index == 0 ? null : "API Error: Unable to connect to API (ECONNREFUSED)",
                ExitCode: 1, EffectiveCliType: "claude"));
            var completion = new CompleteRunRequest(executor, executor, lease.LeaseId, lease.Fence, facts.Outcome.ToString(),
                "Fixture failure", IdempotencyKey: runId, Sequence: 1, OutcomeDecision: facts);
            await store.CompleteRunAsync(runId, completion, executor, default);
            await store.CompleteRunAsync(runId, completion, executor, default);

            var receipt = Assert.Single(ledger.Query(eventId: "executed:" + claim.ModelSelection.LedgerId).Events);
            Assert.Equal(runId, receipt.AttemptId);
            Assert.Equal(index == 0 ? (false, ProviderCallCauses.OutputLimitReached) : (true, ProviderCallCauses.NoConnection),
                (receipt.ProviderFailure, receipt.Cause));
            Assert.Equal(host, receipt.Host);
            Assert.Equal(executor, receipt.ExecutorId);
            Assert.Equal(claim.Task!.TaskKey, receipt.TaskKey);
        }

        Assert.Contains("error rate", health.UnavailableReason("claude"));
        Assert.Null(health.UnavailableReason("codex"));
        Assert.False((await PlanAsync("next-decision")).ShouldLaunch);
        var usage = Assert.Single(ledger.ExecutionUsage(clock.GetUtcNow(), new HashSet<string> { project }));
        Assert.Equal("claude", usage.Provider);
        Assert.Equal(6, usage.Executions);
    }

    private sealed class StudioClients(WebApplicationFactory<Program> factory, WebApplicationFactoryClientOptions options)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => factory.CreateClient(options);
    }

    private sealed class RemoteTaskServerFactory(StandaloneTaskServer.TaskServerOptions options, string legacyToken,
        IHttpClientFactory studio, TimeProvider clock) : WebApplicationFactory<TaskServerProgram>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskServer:DataDirectory"] = options.DataDirectory,
                ["TaskServer:QuotaAdmissionBaseUrl"] = options.QuotaAdmissionBaseUrl,
                ["TaskServer:QuotaAdmissionBearerToken"] = options.QuotaAdmissionBearerToken,
                ["TaskServer:ModelRouteAdmissionEnabled"] = "true",
                ["TaskServer:ModelSelectionBearerToken"] = legacyToken,
                ["TaskServer:RequireHostProjectPolicy"] = "false",
                ["AUTH"] = "bearer",
                ["STUDIO_AUTH_TOKEN"] = Guid.NewGuid().ToString("N"),
                ["ENGINE_AUTH_TOKEN"] = Guid.NewGuid().ToString("N"),
            }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing")
                .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["AllowedHosts"] = "task-server.test" }))
                .ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.AddSingleton(clock);
                    services.AddSingleton(studio);
                });
        }
    }

    private sealed class RemoteHandler(Task<TestServer> remote) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var transport = new HttpMessageInvoker((await remote.WaitAsync(ct)).CreateHandler());
            return await transport.SendAsync(request, ct);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class LineLog : ILogger<ProviderRoutingHealth>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    private sealed class Clock(DateTimeOffset? start = null) : TimeProvider
    {
        private DateTimeOffset _now = start ?? DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
