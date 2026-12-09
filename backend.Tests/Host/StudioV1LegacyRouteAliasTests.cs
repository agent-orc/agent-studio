using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using System.Net.Http.Headers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2983 moved the Studio's core-attach calls onto their versioned Task
/// Server routes. The local monolith keeps serving exactly those method and
/// path shapes from its legacy handlers and leaves every other <c>/api/v1</c>
/// route to its v1 owner. With a standalone Task Server the legacy handlers are
/// closed, so the plane proxy forwards the versioned shapes and only the hub
/// alias stays local.
/// </summary>
public sealed class StudioV1LegacyRouteAliasTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "studio-v1-alias-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("GET", "/api/v1/studio/auth/status", "/api/auth/status", null)]
    [InlineData("POST", "/api/v1/studio/auth/bootstrap", "/api/auth/bootstrap", null)]
    [InlineData("POST", "/api/v1/studio/auth/login", "/api/auth/login", null)]
    [InlineData("POST", "/api/v1/studio/auth/invite/accept", "/api/auth/invite/accept", null)]
    [InlineData("GET", "/api/v1/studio/auth/invite/preview", "/api/auth/invite/preview", null)]
    [InlineData("POST", "/api/v1/studio/auth/logout", "/api/auth/logout", null)]
    [InlineData("POST", "/api/v1/studio/auth/change-password", "/api/auth/change-password", null)]
    [InlineData("GET", "/api/v1/studio/board", "/api/tasks/grouped", null)]
    [InlineData("GET", "/api/v1/runner/tasks/AGT-1/attachments/a.png", "/api/tasks/AGT-1/attachments/a.png", null)]
    [InlineData("POST", "/api/v1/studio/tasks", "/api/tasks", null)]
    [InlineData("PUT", "/api/v1/projects/-/tasks/AGT-1/magazine-deliverable", "/api/tasks/AGT-1/magazine-deliverable", null)]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/magazine-deliverable/preview", "/api/tasks/AGT-1/magazine-deliverable/preview", null)]
    [InlineData("GET", "/api/v1/workspaces", "/api/workspaces", null)]
    [InlineData("POST", "/api/v1/workspaces", "/api/workspaces", null)]
    [InlineData("GET", "/api/v1/projects", "/api/projects", null)]
    [InlineData("POST", "/api/v1/projects", "/api/projects", null)]
    [InlineData("GET", "/api/v1/projects/Agent Studio/tasks/AGT-1", "/api/tasks/AGT-1", "Agent Studio")]
    [InlineData("GET", "/api/v1/projects/-/tasks/AGT-1", "/api/tasks/AGT-1", null)]
    [InlineData("DELETE", "/api/v1/projects/-/tasks/AGT-1", "/api/tasks/AGT-1", null)]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/continue", "/api/tasks/AGT-1/continue", null)]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/preview-feedback", "/api/tasks/AGT-1/preview-feedback", null)]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/move", "/api/tasks/AGT-1/move", null)]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/move-to-top", "/api/tasks/AGT-1/move-to-top", null)]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/start", "/api/tasks/AGT-1/start", null)]
    [InlineData("PUT", "/api/v1/projects/-/tasks/AGT-1/state", "/api/tasks/AGT-1/state", null)]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/stop", "/api/tasks/AGT-1/stop", null)]
    [InlineData("GET", "/api/v1/studio/orchestrator/context/global", "/api/orchestrator/context/global", null)]
    [InlineData("GET", "/api/v1/studio/orchestrator/context/project:PROJ", "/api/orchestrator/context/project:PROJ", null)]
    [InlineData("GET", "/api/v1/studio/orchestrator/context/task:PROJ/AGT-1", "/api/orchestrator/context/task:PROJ/AGT-1", null)]
    [InlineData("POST", "/api/v1/studio/orchestrator/context/global/refresh", "/api/orchestrator/context/global/refresh", null)]
    [InlineData("POST", "/api/v1/studio/orchestrator/context/project:PROJ/refresh", "/api/orchestrator/context/project:PROJ/refresh", null)]
    [InlineData("POST", "/api/v1/studio/orchestrator/context/task:PROJ/AGT-1/refresh", "/api/orchestrator/context/task:PROJ/AGT-1/refresh", null)]
    [InlineData("GET", "/api/v1/studio/orchestrator/sessions", "/api/orchestrator/sessions", null)]
    [InlineData("POST", "/api/v1/studio/orchestrator/sessions/workbench:PROJ/wb-1/turns", "/api/orchestrator/sessions/workbench:PROJ/wb-1/turns", null)]
    [InlineData("POST", "/api/v1/studio/orchestrator/sessions/archive", "/api/orchestrator/sessions/archive", null)]
    [InlineData("GET", "/api/v1/studio/runner/status", "/api/runner/status", null)]
    [InlineData("GET", "/api/v1/studio/runner/PROJ/orchestrator-chat", "/api/runner/PROJ/orchestrator-chat", null)]
    [InlineData("POST", "/api/v1/studio/runner/PROJ/orchestrator-chat", "/api/runner/PROJ/orchestrator-chat", null)]
    [InlineData("GET", "/api/v1/studio/runner/PROJ/orchestrator-chat/attachments/a.png", "/api/runner/PROJ/orchestrator-chat/attachments/a.png", null)]
    [InlineData("GET", "/hubs/v1/studio", "/hubs/jobs", null)]
    [InlineData("POST", "/hubs/v1/studio/negotiate", "/hubs/jobs/negotiate", null)]
    public void Core_attach_shapes_resolve_to_their_legacy_handler(string method, string path, string legacy, string? project)
    {
        var target = StudioV1LegacyRouteAlias.Resolve(method, path);

        Assert.NotNull(target);
        Assert.Equal(legacy, target.Value.Path);
        Assert.Equal(project, target.Value.Project);
    }

    [Theory]
    [InlineData("GET", "/api/v1/management/status")]
    [InlineData("GET", "/api/v1/protocol")]
    [InlineData("PUT", "/api/v1/projects/PROJ/tasks/AGT-1")]
    [InlineData("GET", "/api/v1/projects/PROJ/tasks")]
    [InlineData("POST", "/api/v1/projects/PROJ/tasks")]
    [InlineData("GET", "/api/v1/projects/PROJ/tasks/AGT-1/history")]
    [InlineData("GET", "/api/v1/projects/PROJ/tasks/AGT-1/move")]
    [InlineData("PUT", "/api/v1/projects/PROJ/tasks/AGT-1/move")]
    [InlineData("POST", "/api/v1/projects/PROJ/tasks/AGT-1/state")]
    [InlineData("DELETE", "/api/v1/workspaces")]
    [InlineData("POST", "/api/v1/studio/board")]
    [InlineData("GET", "/api/v1/studio/auth/login")]
    [InlineData("POST", "/api/v1/studio/auth/status")]
    [InlineData("POST", "/api/v1/studio/orchestrator/context/global")]
    [InlineData("GET", "/api/v1/studio/orchestrator/context")]
    [InlineData("GET", "/api/v1/studio/orchestrator/context/global/refresh")]
    [InlineData("GET", "/api/v1/studio/orchestrator/context/task:PROJ/AGT-1/refresh")]
    [InlineData("GET", "/api/v1/studio/orchestrator/context/a/b/c/d")]
    [InlineData("GET", "/api/v1/studio/orchestrator/context/workbench:PROJ/wb-1")]
    [InlineData("POST", "/api/v1/studio/orchestrator/context/global/x/refresh")]
    [InlineData("POST", "/api/v1/studio/orchestrator/sessions/project:PROJ/turns")]
    [InlineData("GET", "/api/v1/studio/orchestrator/sessions/archive")]
    [InlineData("POST", "/api/v1/studio/orchestrator/sessions/unarchive")]
    [InlineData("PUT", "/api/v1/studio/runner/PROJ/mode")]
    [InlineData("POST", "/api/v1/studio/runner/PROJ/orchestrator-chat/attachments")]
    [InlineData("GET", "/api/v1/studio/search")]
    [InlineData("GET", "/api/tasks/grouped")]
    [InlineData("GET", "/hubs/jobs")]
    [InlineData("GET", "/hubs/events")]
    public void Every_other_route_is_left_to_its_owner(string method, string path)
        => Assert.Null(StudioV1LegacyRouteAlias.Resolve(method, path));

    [Theory]
    [InlineData("GET", "/api/v1/runner/tasks/AGT-1/attachments/a.png")]
    [InlineData("GET", "/api/v1/studio/auth/status")]
    [InlineData("GET", "/api/v1/studio/board")]
    [InlineData("GET", "/api/v1/projects")]
    [InlineData("GET", "/api/v1/projects/-/tasks/AGT-1")]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/start")]
    [InlineData("POST", "/api/v1/projects/-/tasks/AGT-1/preview-feedback")]
    [InlineData("GET", "/api/v1/studio/orchestrator/context/task:PROJ/AGT-1")]
    [InlineData("GET", "/api/v1/studio/runner/status")]
    public void Standalone_task_server_keeps_versioned_api_shapes_for_the_plane_proxy(string method, string path)
    {
        Assert.NotNull(StudioV1LegacyRouteAlias.Resolve(method, path, standaloneTaskServer: false));
        Assert.Null(StudioV1LegacyRouteAlias.Resolve(method, path, standaloneTaskServer: true));
    }

    [Theory]
    [InlineData("GET", "/hubs/v1/studio", "/hubs/jobs")]
    [InlineData("POST", "/hubs/v1/studio/negotiate", "/hubs/jobs/negotiate")]
    public void Standalone_task_server_still_aliases_the_local_hub(string method, string path, string legacy)
        => Assert.Equal(legacy, StudioV1LegacyRouteAlias.Resolve(method, path, standaloneTaskServer: true)?.Path);

    [Fact]
    public async Task Local_profile_serves_the_versioned_core_attach_paths_from_the_legacy_handlers()
    {
        using var factory = BuildFactory(taskServerBaseUrl: null);
        using var browser = CreateClient(factory);

        await AssertSameBodyAsync(browser, "/api/v1/studio/auth/status", "/api/auth/status");
        var bootstrap = await browser.PostAsJsonAsync("/api/v1/studio/auth/bootstrap", new
        {
            username = "local.owner",
            password = "correct horse battery staple!",
            displayName = "Local Owner",
        });
        bootstrap.EnsureSuccessStatusCode();
        var login = await browser.PostAsJsonAsync(
            "/api/v1/studio/auth/login", new { username = "local.owner", password = "correct horse battery staple!" });
        login.EnsureSuccessStatusCode();
        Assert.True((await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("authenticated").GetBoolean());

        foreach (var path in new[]
                 {
                     "/api/v1/studio/board",
                     "/api/v1/workspaces",
                     "/api/v1/projects",
                     "/api/v1/studio/runner/status",
                     "/api/v1/studio/orchestrator/sessions",
                 })
        {
            var response = await browser.GetAsync(path);
            Assert.True(response.IsSuccessStatusCode, $"{path} returned {(int)response.StatusCode}.");
        }

        var negotiate = await browser.PostAsync("/hubs/v1/studio/negotiate?negotiateVersion=1", null);
        negotiate.EnsureSuccessStatusCode();
        Assert.True((await negotiate.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("connectionToken", out _));
    }

    [Fact]
    public async Task Proxy_profile_forwards_core_attach_v1_routes_to_the_standalone_task_server()
    {
        var upstream = new RecordingUpstream();
        using var factory = BuildFactory(taskServerBaseUrl: "http://task-server.invalid", upstream);
        using var browser = CreateClient(factory);

        foreach (var path in new[]
                 {
                     "/api/v1/studio/board",
                     "/api/v1/studio/auth/status",
                     "/api/v1/projects/-/tasks/AGT-1",
                     "/api/v1/studio/runner/status",
                     "/api/v1/protocol",
                 })
        {
            Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync(path)).StatusCode);
            Assert.Contains(path, upstream.Paths);
        }

        using var created = await browser.PostAsJsonAsync("/api/tasks", new
        {
            watchPath = "/workspace/cards", title = "Ordinary card", mode = "coding",
            promptMarkdown = "Keep the original brief.", targetState = "2-ready",
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Contains("/api/v1/studio/tasks", upstream.Paths);
        Assert.Equal("/workspace/cards", upstream.OrdinaryCreate?.GetProperty("watchPath").GetString());
        Assert.Equal("Keep the original brief.", upstream.OrdinaryCreate?.GetProperty("promptMarkdown").GetString());
        Assert.Equal("2-ready", upstream.OrdinaryCreate?.GetProperty("targetState").GetString());

        using var commissioned = await browser.PostAsJsonAsync("/api/tasks", new
        {
            project = "native-project", title = "Research commission", mode = "research",
            magazineDeliverable = new { scope = "workspace:native-workspace" },
        });
        Assert.Equal(HttpStatusCode.OK, commissioned.StatusCode);
        Assert.Equal("local-operator", upstream.MagazineAuthor);

        // The legacy handlers stay closed behind a standalone Task Server.
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/api/tasks/grouped")).StatusCode);
    }

    [Fact]
    public async Task Proxy_profile_keeps_the_receipt_plane_and_refuses_rule_and_host_routes()
    {
        var upstream = new RecordingUpstream();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 8, 0, 0, TimeSpan.Zero));
        using var factory = BuildFactory("http://task-server.invalid", upstream, clock);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var engine = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "engine-one", [RunnerScopes.Orchestration], null, null)).Code);
        using var browser = CreateClient(factory);
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", engine.Secret);
        // The Task Server owns this workspace id; Studio's local registry does not know it.
        var rules = await browser.GetAsync("/api/workspaces/ws-task-server/decision-rules");
        Assert.Equal(HttpStatusCode.Conflict, rules.StatusCode);
        Assert.Contains(OrchestratorDecisionEndpoints.ProxyProfileRefusal, await rules.Content.ReadAsStringAsync());
        var at = clock.GetUtcNow().UtcDateTime;
        var refusedHost = await browser.PostAsJsonAsync("/api/v1/orchestration/host-decisions",
            new HostDecisionOccurrenceRequestV1("capacity:host-1:refused", "ws-task-server", "host-1",
                "capacity-check", "capacity-check", at, [], [], [], "scheduled"));
        Assert.Equal(HttpStatusCode.Conflict, refusedHost.StatusCode);
        Assert.Contains(OrchestratorDecisionEndpoints.ProxyProfileRefusal, await refusedHost.Content.ReadAsStringAsync());
        // The operator intent moves cards through TaskRepository and stays closed.
        var intent = await browser.PostAsJsonAsync("/api/orchestration/decision-receipts/odr_missing/operator-intent",
            new { action = "ask", reason = "closed in proxy profile" });
        Assert.Equal(HttpStatusCode.NotFound, intent.StatusCode);
        Assert.Contains("route-not-on-task-server", await intent.Content.ReadAsStringAsync());

        var occurrence = "capacity:host-1:sample";
        factory.Services.GetRequiredService<OrchestratorDecisionStore>().FreezeInputs(new(
            HostGrounds(occurrence, at), DecisionActionKinds.Observe, "host-1", "Host occurrence",
            DecisionReceiptPolicy.ActiveMode));
        Assert.Equal([occurrence], await browser.GetFromJsonAsync<string[]>(
            "/api/v1/orchestration/decision-grounds/pending?limit=10"));
        var frozen = await browser.GetFromJsonAsync<DecisionShadowInputV1>(
            $"/api/v1/orchestration/runs/{occurrence}/grounds-input");
        Assert.NotNull(frozen);
        Assert.Equal("host", frozen.Grounds.Scope.Kind);
        var grounds = DecisionGroundsPolicy.Freeze(frozen.Grounds);
        var jobResponse = await browser.PostAsJsonAsync("/api/v1/orchestration/decision-jobs",
            new OrchestratorDecisionJobRequest(occurrence, "", "", 1, grounds.ContentDigest,
                DecisionReceiptPolicy.RenderPrompt(grounds), "codex", grounds.ModelRoute.Model,
                grounds.ModelRoute.ThinkingLevel, 8_000, 1_000));
        jobResponse.EnsureSuccessStatusCode();
        var job = await jobResponse.Content.ReadFromJsonAsync<OrchestratorDecisionJobDto>();
        Assert.NotNull(job);
        Assert.Equal(job.JobId, (await browser.GetFromJsonAsync<OrchestratorDecisionJobDto>(
            $"/api/v1/orchestration/decision-jobs/{job.JobId}"))?.JobId);
        using var runnerClient = CreateClient(factory);
        var runner = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "decision-runner", [RunnerScopes.Claim, RunnerScopes.Completion], null, null)).Code);
        var runnerId = runner.Runner.Id;
        runnerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", runner.Secret);
        const string instance = "decision-instance";
        const string generation = "decision-login";
        var account = ProviderAccountDigest.Create("codex", "proxy-test-account");
        var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(runnerId, new RegisterRunnerRequest(runnerId, "decision-host", instance, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(runnerId, instance,
            CapabilityProtocol.CurrentSchemaVersion, at, 180, 1,
            [
                new(CapabilityProtocol.CliExecution("codex"), "cli"),
                new(CapabilityProtocol.ProviderAuthentication("codex"), "provider-auth", CredentialGeneration: generation),
                new(CapabilityProtocol.ModelAcceptance("codex", grounds.ModelRoute.Model), "model-acceptance",
                    CredentialGeneration: generation, CredentialObservedAt: at, ProbeSequence: 1),
            ]));
        var quota = factory.Services.GetRequiredService<HostQuotaCoordinator>();
        var probe = quota.Claim(runnerId, new(instance, "codex", account), at, true, new HashSet<string> { runnerId });
        Assert.True(probe.Granted);
        Assert.True(quota.Report(runnerId, new(instance, "codex", account, probe.ProbeId!, at, null, null,
            [new("Weekly", 25, at.AddDays(1), null)], null), at, true));

        var claimResponse = await runnerClient.PostAsJsonAsync("/api/runner/orchestrator-decisions/claim",
            new OrchestratorDecisionJobClaimRequest(runnerId, "decision-runner", instance, new(account, generation)));
        claimResponse.EnsureSuccessStatusCode();
        var claim = (await claimResponse.Content.ReadFromJsonAsync<OrchestratorDecisionJobClaimResponse>())?.Work;
        Assert.NotNull(claim);
        var completionResponse = await runnerClient.PostAsJsonAsync("/api/runner/orchestrator-decisions/complete",
            new OrchestratorDecisionJobCompletion(claim.JobId, claim.ClaimToken, runnerId, true,
                """{"chosenActions":[],"confidence":0.8,"reasoning":"Capacity is stable.","citedFacts":[],"assessment":"Stable","report":"No action needed."}""",
                grounds.ModelRoute.Model, [new("call-1", grounds.ModelRoute.Model, 100, 0, 0, 20, false)],
                at, at.AddSeconds(2), null, false));
        completionResponse.EnsureSuccessStatusCode();
        job = await browser.GetFromJsonAsync<OrchestratorDecisionJobDto>(
            $"/api/v1/orchestration/decision-jobs/{job.JobId}");
        Assert.Equal(DecisionJobStatuses.Completed, job?.Status);
        var receipt = DecisionReceiptPolicy.Build(new(grounds,
            new(DecisionActionKinds.Observe, "host-1", "applied:deterministic"),
            "Host occurrence", job, 1, false, null, DecisionReceiptPolicy.ActiveMode));
        (await browser.PutAsJsonAsync($"/api/v1/orchestration/runs/{occurrence}/decision-receipt", receipt))
            .EnsureSuccessStatusCode();
        Assert.Empty(await browser.GetFromJsonAsync<string[]>(
            "/api/v1/orchestration/decision-grounds/pending?limit=10"));
        var historyResponse = await browser.GetAsync("/api/orchestration/decision-receipts?hostId=host-1");
        var historyJson = await historyResponse.Content.ReadAsStringAsync();
        Assert.True(historyResponse.IsSuccessStatusCode,
            $"Host history returned {(int)historyResponse.StatusCode}: {historyJson}");
        using var history = JsonDocument.Parse(historyJson);
        Assert.Equal(occurrence, history.RootElement[0].GetProperty("occurrenceId").GetString());
        Assert.Null(history.RootElement[0].GetProperty("taskId").GetString());
        Assert.Equal(120, history.RootElement[0].GetProperty("totalTokens").GetInt32());
        Assert.DoesNotContain(upstream.Paths, path => path.Contains("decision-grounds", StringComparison.Ordinal)
            || path.Contains("decision-jobs", StringComparison.Ordinal)
            || path.Contains("decision-receipt", StringComparison.Ordinal)
            || path.Contains("host-decisions", StringComparison.Ordinal)
            || path.Contains("orchestrator-decisions", StringComparison.Ordinal)
            || path.Contains("decision-rules", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Local_profile_bounds_card_free_host_occurrences()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 16, 8, 0, 0, TimeSpan.Zero));
        using var factory = BuildFactory(null, clock: clock);
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().Create("Capacity", clock: clock);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var engine = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "engine-one", [RunnerScopes.Orchestration], null, null)).Code);
        var hostId = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "agent-runner-01", [RunnerScopes.Claim], null, null)).Code).Runner.Id;
        using var browser = CreateClient(factory);
        browser.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", engine.Secret);
        var at = clock.GetUtcNow().UtcDateTime;
        var fact = new GroundsFactV1("host.queue", "capacity", "Eligible queue", "6", "cards",
            new("capacity-snapshot", "snapshot:host"), at, "complete", GroundsReliability.Reliable);
        HostDecisionOccurrenceRequestV1 Request(string id, string? cadence = "event") => new(id, workspace.Id,
            hostId, "capacity-check", "capacity-check", at, [fact],
            [new(DecisionActionKinds.Observe, "host", "reversible", "A0", true)], [], cadence);
        async Task<(HttpStatusCode Status, string Body)> Post(HostDecisionOccurrenceRequestV1 request)
        {
            var response = await browser.PostAsJsonAsync("/api/v1/orchestration/host-decisions", request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Request("no-cadence", null))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Request("skewed") with
            { ObservedAt = at.AddMinutes(11) })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Request("scout") with
            { TriggerKind = "improvement-scout", Profile = "improvement-scout" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(Request("raw-fact") with
            { Facts = [fact with { Id = "host.raw-log" }] })).Status);
        var unknownHost = await Post(Request("unknown-host") with { HostId = "runner_unknown" });
        Assert.Equal(HttpStatusCode.BadRequest, unknownHost.Status);
        Assert.Contains("unknown-host", unknownHost.Body);

        var first = await Post(Request("capacity:event:0"));
        Assert.Equal(HttpStatusCode.OK, first.Status);
        using (var frozen = JsonDocument.Parse(first.Body))
        {
            var route = frozen.RootElement.GetProperty("grounds").GetProperty("modelRoute");
            var configured = DecisionGroundsCollector.Route(factory.Services.GetRequiredService<IConfiguration>());
            Assert.Equal(configured.Cli, route.GetProperty("cli").GetString());
            Assert.Equal(configured.Model, route.GetProperty("model").GetString());
        }
        for (var index = 1; index < DecisionCostCapPolicy.MaxEventCallsPerHostDay; index++)
            Assert.Equal(HttpStatusCode.OK, (await Post(Request($"capacity:event:{index}"))).Status);
        var exhausted = await Post(Request("capacity:event:over"));
        Assert.Equal(HttpStatusCode.TooManyRequests, exhausted.Status);
        Assert.Contains("host-day-cap-exhausted", exhausted.Body);
        // A replay of an admitted occurrence returns its frozen input, and the scheduled bucket is separate.
        Assert.Equal(HttpStatusCode.OK, (await Post(Request("capacity:event:0"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(Request("capacity:scheduled:0", "scheduled"))).Status);
    }

    private static DecisionGroundsInputV1 HostGrounds(string occurrence, DateTime at)
        => new(occurrence, new("capacity-check", "capacity-check", at, "scheduled"),
            new("host", null, null, null, null, null, "host-1", "ws-task-server"), null, null, "platform.v1",
            new("codex", "gpt-6-sol", "medium", DecisionModelCustody.RunnerHostJob), [], [], [],
            new CardRunLedgerV1(0, 0, 0, DecisionTokenUsageV1.Zero, 0, DecisionTokenUsageV1.Zero, 0, 0, 0, [],
                DecisionPriceStatuses.NoUsage, "host", []),
            new("host.v1", "Host occurrence has no card rounds.", null, 0, 0, 0), []);

    private static async Task AssertSameBodyAsync(HttpClient client, string versioned, string legacy)
    {
        var fromVersioned = await client.GetStringAsync(versioned);
        var fromLegacy = await client.GetStringAsync(legacy);
        Assert.Equal(fromLegacy, fromVersioned);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private WebApplicationFactory<Program> BuildFactory(string? taskServerBaseUrl, RecordingUpstream? upstream = null,
        TimeProvider? clock = null)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            // Program registers the proxy client before these configuration
            // overrides are visible, so the test sets its origin directly.
            builder.ConfigureTestServices(services =>
            {
                if (clock is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                }
                if (upstream is not null)
                    services.AddHttpClient(TaskServerPlaneProxy.ClientName)
                        .ConfigureHttpClient(client => client.BaseAddress = new Uri(taskServerBaseUrl!.TrimEnd('/') + "/"))
                        .ConfigurePrimaryHttpMessageHandler(() => upstream);
            });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["Security:Profile"] = "local",
                ["TaskServer:BaseUrl"] = taskServerBaseUrl ?? string.Empty,
            }));
        });

    /// <summary>Stands in for the standalone Task Server behind the transitional proxy.</summary>
    private sealed class RecordingUpstream : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public string? MagazineAuthor { get; private set; }
        public JsonElement? OrdinaryCreate { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Paths) Paths.Add(request.RequestUri!.AbsolutePath);
            if (request.Headers.TryGetValues(AgentStudio.TaskServer.Contracts.MagazineDeliverableContract.EdgeAuthorHeader, out var authors))
                MagazineAuthor = authors.Single();
            else if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/api/v1/studio/tasks")
                OrdinaryCreate = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { proxied = true }) };
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, true); } catch { }
    }
}
