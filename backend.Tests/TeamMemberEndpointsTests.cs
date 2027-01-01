using AgentStudio.DecisionRecords;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Bus;
using AgentStudio.Cli;
using AgentStudio.Clients;
using AgentStudio.Host;
using AgentStudio.Magazine;
using AgentStudio.MorningRound;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The team member routes under <c>/api/workspaces/{id}/team-members</c> in the
/// networked profile (team member team PT-1): activation without a step-up answers
/// <c>403 step-up-required</c>; after <c>POST /api/auth/step-up</c> it records
/// the descriptor revision, digest and shadow state; pause and deactivation
/// need no step-up; every change is in the IAM audit.
/// </summary>
public abstract partial class TeamMemberEndpointsTests : IDisposable
{
    private protected const string Password = "correct horse battery staple!";
    private protected readonly string _workspace = Path.Combine(Path.GetTempPath(), "team-member-endpoints-" + Guid.NewGuid().ToString("N"));
    private protected readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 9, 9, 0, 0, TimeSpan.Zero));
    private protected string _ownerTotpSecret = string.Empty;

    private protected static async Task<TeamMemberReportRecordV1[]> ReadReportsAsync(HttpClient owner, string path) =>
        (await owner.GetFromJsonAsync<TeamMemberReportRecordV1[]>($"{path}/reports"))!;

    private protected static TeamMemberOccurrenceResponseV1 CostResponse(IReadOnlyList<TeamMemberItemDraftV1> items, string source) =>
        new(items)
        {
            Status = "good", StatusReason = "The quota allows more work.",
            Figures = [new("Model tokens", 80_000, "tokens", source), new("Weekly limit", 1_000_000, "tokens", source),
                new("Remaining tokens", 920_000, "tokens", source)],
        };

    private protected async Task<(string Workspace, TeamMemberActivationV1 Activation, DateTime Now)> ActivateFleetAsync(
        WebApplicationFactory<Program> factory)
    {
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var project = factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "alpha"), "alpha", workspace, _clock);
        using var owner = await OwnerClientAsync(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync($"/api/workspaces/{workspace}/team-members/fleet-operator/activate",
            new { scope = new { projects = new[] { project.Id }, areas = new[] { FleetOperatorPolicy.Acceptance } } }));
        var activation = factory.Services.GetRequiredService<TeamMemberActivationStore>().List(workspace).TeamMembers
            .Single(teamMember => teamMember.Id == FleetOperatorPolicy.RoleId).Activation!;
        return (workspace, activation, _clock.GetUtcNow().UtcDateTime);
    }

    private protected (TeamMemberOccurrenceService Occurrences, TeamMemberSchedulingService Scheduling, TeamMemberReportStore Reports,
        TeamMemberItemStore Items, string ReportPath) FleetStores(WebApplicationFactory<Program> factory, string workspace)
    {
        var directory = Path.Combine(_workspace, ".metadata");
        var reportDir = Path.Combine(directory, "team-member-reports");
        var scheduling = new TeamMemberSchedulingService(Path.Combine(directory, "team-member-scheduling"));
        var reports = new TeamMemberReportStore(reportDir);
        var items = new TeamMemberItemStore(Path.Combine(directory, "team-member-items"));
        var occurrences = ActivatorUtilities.CreateInstance<TeamMemberOccurrenceService>(factory.Services, scheduling, reports, items);
        return (occurrences, scheduling, reports, items, Path.Combine(reportDir, workspace + ".json"));
    }

    private protected static TeamMemberOccurrenceReceipt ScheduleFleet(TeamMemberSchedulingService scheduling, string workspace,
        TeamMemberActivationV1 activation, DateTime now, bool meterComplete = true)
        => Assert.Single(scheduling.Sweep(workspace, now, null, [activation],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [activation.TeamMemberId] = [new(now, FleetOperatorPolicy.DiagnosisTrigger, "case:current"),
                    new(now, TeamMemberSchedulingService.ManualRunTrigger, "manual:fixture")],
            }, _ => new(WorkspaceQuotaPolicy.Ok, meterComplete, ["runner"], true)));

    private protected WebApplicationFactory<Program> BuildAssignmentFactory()
    {
        _clock.Advance(TimeSpan.FromDays(9));
        WorktreeRepositorySeed.CopySeedTo(_workspace);
        return BuildFactory(maintenanceProject: "alpha");
    }

    private protected async Task<(InstallationAssignments Assignments, AssignmentClaim Claim, string Path)> AdmitAssignmentAsync(
        WebApplicationFactory<Program> factory, HttpClient owner)
    {
        RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PostAsJsonAsync("/api/team-members/installation/duties/integration-tests/activate", new { }));
        const string path = "/api/team-members/installation/assignments";
        var request = new AssignmentRequest("quality-lead", "tests.flaky", "Compare retry evidence.",
            "Cite the receipts.", 1m, _clock.GetUtcNow().AddMinutes(1));
        var preview = await ReadOk(owner.PostAsJsonAsync(path + "/preview", request));
        var confirmation = await ReadOk(owner.PostAsJsonAsync(path + "/confirm/" + preview.GetProperty("id").GetString(), new { }));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var assignments = factory.Services.GetRequiredService<InstallationAssignments>();
        assignments.Sweep(_clock.GetUtcNow().UtcDateTime, default);
        var claim = Assert.IsType<AssignmentClaim>(assignments.ClaimExecution());
        Assert.Equal("tests.flaky", claim.Scope);
        return (assignments, claim, path + "/" + confirmation.GetProperty("id").GetString());
    }

    private protected static AssignmentOccurrence AssignmentItem(WebApplicationFactory<Program> factory, AssignmentClaim claim) =>
        factory.Services.GetRequiredService<TeamMemberSchedulingService>().AssignmentLedger(state =>
            (state, Assert.Single(state.Find(claim.AssignmentId).Occurrences)));

    private protected static TaskInfo AssignmentCard(WebApplicationFactory<Program> factory, AssignmentClaim claim)
    {
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindById(claim.Project)!;
        return factory.Services.GetRequiredService<TaskScannerService>().FindJob(claim.Card, project.StorageLocation)!;
    }

    private protected static InstallationAssignmentRunner AssignmentRunner(WebApplicationFactory<Program> factory,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["InstallationTeamMembers:AssignmentOpenAiApiKey"] = Guid.NewGuid().ToString("N"),
        }).Build();
        var model = new InstallationAssignmentModel(config, new AssignmentProvider(send));
        return ActivatorUtilities.CreateInstance<InstallationAssignmentRunner>(factory.Services, model);
    }

    private protected sealed class AssignmentProvider(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private protected static HttpResponseMessage AssignmentReply(AssignmentClaim claim, long input, long output, string? incomplete)
        => ProviderJson(new
        {
            model = claim.Model,
            status = incomplete is null ? "completed" : "incomplete",
            incomplete_details = incomplete is null ? null : new { reason = incomplete },
            usage = new { input_tokens = input, output_tokens = output, input_tokens_details = new { cached_tokens = 0 } },
            output = incomplete is not null ? [] : new[]
            {
                new { type = "message", content = new[] { new { type = "output_text", text = "<script>fixture</script>" } } },
            },
        });

    private protected static HttpResponseMessage ProviderJson(object body) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private protected static HttpClient BearerClient(WebApplicationFactory<Program> factory, string token, string occurrenceId)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add("X-TeamMember-Occurrence-Id", occurrenceId);
        return client;
    }

    private protected static Task<HttpResponseMessage> PostWithSource(HttpClient client, string path, string source,
        object? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
        request.Headers.Add("X-Operator-Instruction-Source", source);
        return client.SendAsync(request);
    }

    private protected static async Task<JsonElement> ReadOk(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private protected static async Task<JsonElement> Body(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private protected string CurrentCode()
    {
        _clock.Advance(TimeSpan.FromSeconds(30));
        return SecondFactorCodes.CurrentTotp(_ownerTotpSecret, _clock.GetUtcNow().UtcDateTime);
    }

    private protected async Task<HttpClient> OwnerClientAsync(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateStepUpClient();
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            username = "first.owner", password = Password, secondFactorCode = CurrentCode(),
        });
        response.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", (await response.Content.ReadFromJsonAsync<AuthStatusResponse>())!.CsrfToken!);
        return client;
    }

    private protected ProjectRecord RegisterAlpha(WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "alpha"), "alpha", DefaultWorkspace.Id, _clock);

    private protected sealed class WaitCountHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/model-calls/mc_repeat", StringComparison.Ordinal) == true)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { id = "mc_repeat" }) });
            if (request.RequestUri?.AbsolutePath.EndsWith("/model-calls/query", StringComparison.Ordinal) != true
                || !request.RequestUri.Query.Contains("waitCounts=true", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var result = new AgentStudio.TaskServer.Contracts.ModelCallWindow(
                new(5, 0, 3, 0, 0, 0, 0, 0, 0, 5, null, WorkCalls: 2),
                [], null, [], null, new(2, 1, ["mc_repeat"]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }

    private protected sealed class HostInventoryHandler(RunnerCapabilitySnapshotDto host) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(request.RequestUri?.AbsolutePath == "/api/v1/management/remote-hosts"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { host }) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    // Each case needs its own activation, scheduler and session state.
    // Keep the product verifier and the fixture clock for the new store.
    private protected WebApplicationFactory<Program> BuildOwnerFactory(
        Action<IServiceCollection>? configureServices = null)
        => BuildFactory(configureServices: services =>
        {
            services.RemoveAll<AccessSecurityStore>();
            services.AddSingleton(provider => LowCostPasswordHashes.Store(provider, _clock));
            configureServices?.Invoke(services);
        });

    private protected WebApplicationFactory<Program> BuildFactory(string creationSource = "human",
        Func<HttpMessageHandler>? taskServer = null, Func<HttpMessageHandler>? hostInventory = null,
        string? maintenanceProject = null, bool bootstrapOwner = true, Action<IServiceCollection>? configureServices = null,
        string? studioDataRemote = null, string? hiringTrialEndpoint = null)
    {
        Directory.CreateDirectory(_workspace);
        var projectPath = Path.Combine(_workspace, "projects", "alpha");
        foreach (var lane in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(projectPath, lane));
        var cardPath = Path.Combine(projectPath, TaskStates.Backlog, "alpha-card");
        Directory.CreateDirectory(cardPath);
        File.WriteAllText(Path.Combine(cardPath, "task.json"), JsonSerializer.Serialize(new
        {
            id = "alpha-card", title = "Alpha card", state = TaskStates.Backlog, order = 1,
            agent = "codex", kind = "task", creationSource,
        }));
        File.WriteAllText(Path.Combine(cardPath, "prompt.md"), "Fixture card.");
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.WithoutAutomaticCheckout();
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["StudioData:Remote"] = studioDataRemote,
                ["Hiring:LocalTrialEndpoint"] = hiringTrialEndpoint,
                ["WorkspaceArtifacts:PushOutboxPath"] = Path.Combine(_workspace + "-state", "push-outbox"),
                ["InstallationTeamMembers:MaintenanceProject"] = maintenanceProject,
                ["InstallationTeamMembers:ModelCallLedgerUrl"] = taskServer is null ? null : "https://task-server.test",
                ["TaskServer:BaseUrl"] = hostInventory is null ? null : "https://task-server.test",
                ["Security:Profile"] = "networked",
                ["AllowedHosts"] = "studio.test",
                ["DeliveryChain:Guarded"] = "false",
                ["WatchPaths:0:Name"] = "alpha",
                ["WatchPaths:0:Path"] = projectPath,
                ["WatchPaths:0:RootPath"] = projectPath,
                ["Secrets:KeyFile"] = Path.Combine(_workspace + "-keys", "secrets.kek"),
                ["Secrets:KeyEnvironmentVariable"] = "AGENT_STUDIO_TEST_UNSET_KEK_" + Guid.NewGuid().ToString("N"),
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                // Post-merge runs default to the process-wide local state root, where a
                // sibling test's red runs for the same project id would become findings.
                services.RemoveAll<PostMergeRunStore>();
                services.AddSingleton(new PostMergeRunStore(Path.Combine(_workspace + "-state", "post-merge")));
                if (taskServer is not null)
                    services.AddHttpClient(TaskServerPlaneProxy.ModelCallLedgerClientName).ConfigurePrimaryHttpMessageHandler(taskServer);
                if (hostInventory is not null)
                    services.AddHttpClient(TaskServerPlaneProxy.ClientName, client =>
                        client.BaseAddress = new Uri("https://task-server.test")).ConfigurePrimaryHttpMessageHandler(hostInventory);
                // Test hosts start no product service. This one waits at the stop for what a round still writes into the workspace.
                services.AddHostedService(provider => provider.GetRequiredService<MorningRoundService>());
                configureServices?.Invoke(services);
            });
        });
        if (!bootstrapOwner) return factory;
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = store.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var owner = store.AuthenticateSession(bootstrap.SessionToken)!;
        _ownerTotpSecret = store.BeginTotpEnrollment(owner);
        store.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(_ownerTotpSecret, _clock.GetUtcNow().UtcDateTime));
        return factory;
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true);
        if (Directory.Exists(_workspace + "-keys")) Directory.Delete(_workspace + "-keys", true);
        if (Directory.Exists(_workspace + "-state")) Directory.Delete(_workspace + "-state", true);
    }
}
