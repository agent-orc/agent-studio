using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.Bench;
using AgentStudio.Bus;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BenchRunTests : IDisposable
{
    private const string Password = "correct horse battery staple!";
    private const string KitRepository = "https://github.com/example/benchmark-kit";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bench-run-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));
    private readonly string _checksum;
    private readonly FakeProvisioner _provisioner;

    public BenchRunTests()
    {
        Directory.CreateDirectory(_root);
        var kit = WorktreeRepositorySeed.CopySeedTo(Path.Combine(_root, "kit-repository"));
        var path = Path.Combine(kit, "kit", "v1", "SHA256SUMS");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var manifest = Encoding.UTF8.GetBytes(new string('f', 64) + "  brief.md\n");
        File.WriteAllBytes(path, manifest);
        Git(kit, "add -A");
        Git(kit, "commit -q -m kit");
        _checksum = Convert.ToHexStringLower(SHA256.HashData(manifest));
        // Verify the ref, even when the working tree has different bytes.
        File.WriteAllText(path, "uncommitted");
        _provisioner = new FakeProvisioner(Path.Combine(_root, "repositories"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Checksum_mismatch_precedes_all_run_side_effects()
    {
        using var factory = Factory();
        using var owner = await OwnerClient(factory);
        var request = Request(Template(factory)) with { Kit = new(KitRepository, "main", "v1", new string('0', 64)) };
        using var response = await owner.PostAsJsonAsync("/api/bench/runs", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("bench-kit-checksum-mismatch", await response.Content.ReadAsStringAsync());
        Assert.Empty(_provisioner.Requests);
        Assert.Empty(factory.Services.GetRequiredService<ProjectRegistry>().List());
        Assert.Empty(factory.Services.GetRequiredService<TeamMemberActivationStore>().Instances(DefaultWorkspace.Id));
        Assert.Empty(factory.Services.GetRequiredService<BenchRunStore>().List());
        Assert.False(Directory.Exists(Path.Combine(_root, ".metadata", "bench")));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Creates_distinct_projects_places_variants_and_enforces_both_limits()
    {
        using var factory = Factory();
        using var owner = await OwnerClient(factory);
        var services = factory.Services;
        var request = Request(Template(factory));
        var first = await Start(owner, request);
        using var operatorClient = await OperatorClient(factory);
        var second = await Start(operatorClient, request with { BudgetTokens = 100_000 });
        Assert.NotEqual(first.Id, second.Id);
        Assert.NotEqual(first.ProjectId, second.ProjectId);
        Assert.NotEqual(first.ProjectName, second.ProjectName);
        Assert.Equal(2, _provisioner.Requests.Count);
        Assert.All(_provisioner.Requests, item => Assert.Equal("static-web", item.Template));
        Assert.Equal(BenchRunStates.Running, first.State);
        Assert.NotNull(first.StartedAt);
        Assert.Equal(request.Variant.Id, first.Variant.Id);
        var firstMember = Assert.Single(services.GetRequiredService<TeamMemberActivationStore>().Instances(DefaultWorkspace.Id),
            member => member.Place?.Id == first.ProjectId);
        var expected = request.Variant.Members["developer"];
        Assert.Equal(expected.Cli, firstMember.Benchmark?.Cli);
        Assert.Equal(expected.Model, firstMember.Benchmark?.Model);
        Assert.Equal(expected.Level, firstMember.Descriptor.Model.Thinking);
        Assert.Equal(expected.Skills, firstMember.Descriptor.Skills);
        Assert.Equal([first.ProjectId!], firstMember.Scope.Projects);
        var read = await owner.GetFromJsonAsync<BenchRun>($"/api/bench/runs/{first.Id:D}");
        var returned = read!.Variant.Members["developer"];
        Assert.Equal(expected.Cli, returned.Cli);
        Assert.Equal(expected.Model, returned.Model);
        Assert.Equal(expected.Level, returned.Level);
        Assert.Equal(expected.Skills, returned.Skills);
        var list = await owner.GetFromJsonAsync<BenchRun[]>("/api/bench/runs");
        Assert.Equal(2, list!.Length);
        Assert.Contains(list, row => row.Id == first.Id && row.Variant.Id == request.Variant.Id);

        var registry = services.GetRequiredService<ProjectRegistry>();
        var scanner = services.GetRequiredService<TaskScannerService>();
        var mutations = services.GetRequiredService<TaskMutationService>();
        var firstProject = registry.FindById(first.ProjectId!)!;
        var secondProject = registry.FindById(second.ProjectId!)!;
        var ready = Card(firstProject, TaskStates.Ready);
        var running = Card(firstProject, TaskStates.Progress);
        var other = Card(secondProject, TaskStates.Ready);
        var limits = services.GetRequiredService<BenchRunLimits>();
        var store = services.GetRequiredService<BenchRunStore>();
        limits.Sweep(default);
        Assert.Null(scanner.FindJob(ready, firstProject.StorageLocation)!.OperatorPark);

        await services.GetRequiredService<AgentMessageBusStore>().AppendAsync(_root, new AgentMessage
        {
            Id = Guid.NewGuid().ToString("N"), CreatedAt = _clock.GetUtcNow().UtcDateTime,
            ParticipantId = "agent:codex", Role = "evidence", Kind = "token-usage",
            Project = first.ProjectName, Tokens = new AgentMessageTokens(Input: request.BudgetTokens, Output: 0, Model: expected.Model),
        });
        Assert.True(services.GetRequiredService<ITokenAggregator>().FreshProjectSummary(first.ProjectName, firstProject.StorageLocation)
            .LifetimeTotalTokens >= request.BudgetTokens);
        limits.Sweep(default);
        Assert.Equal(BenchRunStates.BudgetReached, store.Find(first.Id)!.State);
        Assert.NotNull(store.Find(first.Id)!.EndedAt);
        Assert.Equal("bench-budget-reached", scanner.FindJob(ready, firstProject.StorageLocation)!.OperatorPark?.Reason);
        Assert.Null(scanner.FindJob(running, firstProject.StorageLocation)!.OperatorPark);
        Assert.Null(scanner.FindJob(other, secondProject.StorageLocation)!.OperatorPark);

        var late = Card(firstProject, TaskStates.Ready);
        _clock.Advance(TimeSpan.FromHours(request.TimeLimitHours));
        limits.Sweep(default);
        Assert.Equal(BenchRunStates.BudgetReached, store.Find(first.Id)!.State);
        Assert.Equal("bench-budget-reached", scanner.FindJob(late, firstProject.StorageLocation)!.OperatorPark?.Reason);
        Assert.Equal(BenchRunStates.TimeReached, store.Find(second.Id)!.State);
        Assert.Equal("bench-time-reached", scanner.FindJob(other, secondProject.StorageLocation)!.OperatorPark?.Reason);

        string Card(ProjectRecord project, string state) => Assert.IsType<string>(mutations.CreateJob(new CreateTaskRequest
        {
            Project = project.Id, WatchPath = project.StorageLocation, Title = "Benchmark test card",
            TargetState = state, Mode = TaskModes.Coding,
        }));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Provisioning_failure_records_failed_run_without_project_or_team()
    {
        using var factory = Factory();
        using var owner = await OwnerClient(factory);
        _provisioner.Refuse = true;
        using var response = await owner.PostAsJsonAsync("/api/bench/runs", Request(Template(factory)));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var run = Assert.Single(factory.Services.GetRequiredService<BenchRunStore>().List());
        Assert.Equal(BenchRunStates.Failed, run.State);
        Assert.Null(run.ProjectId);
        Assert.NotNull(run.EndedAt);
        Assert.Empty(factory.Services.GetRequiredService<ProjectRegistry>().List());
        Assert.Empty(factory.Services.GetRequiredService<TeamMemberActivationStore>().Instances(DefaultWorkspace.Id));
    }

    private CreateBenchRunRequest Request(string template) =>
        new(new(KitRepository, "main", "v1", _checksum), "static-web",
            new("test-variant", template, new Dictionary<string, BenchMember>
            {
                ["developer"] = new("codex", "gpt-5.5", "high", [new("area-best-practice", "studio/dotnet", "^1.0.0")]),
            }), 10, 1);

    private string Template(WebApplicationFactory<Program> factory)
    {
        const string name = "Benchmark test team";
        var id = TeamTemplate.IdFor(name);
        var template = new TeamTemplate(1, id, 1, name, Guid.NewGuid(),
            new([new("developer", "developer", "Developer", new(null, null, null), [])], [], []));
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var snapshot = data.ReadSnapshot(refreshRemote: false);
        var owner = factory.Services.GetRequiredService<AccessSecurityStore>().ListUsers().Single();
        data.Write(snapshot.CommitSha, new Dictionary<string, string?>
        {
            [TeamTemplate.PathFor(template.Reference)] = System.Text.Json.JsonSerializer.Serialize(template, TeamDefinition.Json),
        }, StudioDataAuthor.For(owner), "Save benchmark test template");
        return id;
    }

    private WebApplicationFactory<Program> Factory() => new TestHostFactory().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Security:Profile"] = "networked",
            ["AllowedHosts"] = "studio.test",
            ["Logging:BackendFile:LogDirectory"] = Path.Combine(_root, "logs"),
            ["Secrets:KeyFile"] = _root + ".kek",
            ["Secrets:KeyEnvironmentVariable"] = "AGENT_STUDIO_TEST_UNSET_KEK_" + Guid.NewGuid().ToString("N"),
            ["Bench:KitRepository"] = KitRepository,
            ["Bench:KitCheckout"] = Path.Combine(_root, "kit-repository"),
            ["ProjectOnboarding:AllowedOwners:0"] = "example",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(_clock);
            services.RemoveAll<IProjectRepositoryProvisioner>();
            services.AddSingleton<IProjectRepositoryProvisioner>(_provisioner);
            services.RemoveAll<IBuildCommandRunner>();
            services.AddSingleton<IBuildCommandRunner, GreenBuildRunner>();
            TestHostFactory.RemoveBackgroundHostedServices(services);
        });
    });

    private async Task<HttpClient> OwnerClient(WebApplicationFactory<Program> factory)
    {
        var services = factory.Services;
        services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        var security = services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        var principal = security.AuthenticateSession(bootstrap.SessionToken)!;
        var secret = security.BeginTotpEnrollment(principal);
        security.ConfirmTotpEnrollment(principal, SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        return await LoginClient(factory, "first.owner", Password, secret);
    }

    private async Task<HttpClient> OperatorClient(WebApplicationFactory<Program> factory)
    {
        const string username = "benchmark.operator";
        const string password = "a permanent benchmark password";
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var user = security.CreateUser(new CreateUserRequest(username, "Benchmark Operator", StudioRoles.Operator,
            ["*"], "a temporary benchmark password"));
        var login = security.Login(username, user.TemporaryPassword, "203.0.113.15");
        var principal = security.AuthenticateSession(login.SessionToken)!;
        security.ChangePassword(principal, new ChangePasswordRequest(user.TemporaryPassword, password));
        principal = security.AuthenticateSession(login.SessionToken)!;
        var secret = security.BeginTotpEnrollment(principal);
        security.ConfirmTotpEnrollment(principal, SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime));
        return await LoginClient(factory, username, password, secret);
    }

    private async Task<HttpClient> LoginClient(WebApplicationFactory<Program> factory, string username, string password, string secret)
    {
        _clock.Advance(TimeSpan.FromSeconds(30));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = true,
        });
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        using var loggedIn = await client.PostAsJsonAsync("/api/auth/login", new
        {
            username, password,
            secondFactorCode = SecondFactorCodes.CurrentTotp(secret, _clock.GetUtcNow().UtcDateTime),
        });
        loggedIn.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", (await loggedIn.Content.ReadFromJsonAsync<AuthStatusResponse>())!.CsrfToken!);
        return client;
    }

    private static async Task<BenchRun> Start(HttpClient client, CreateBenchRunRequest request)
    {
        using var response = await client.PostAsJsonAsync("/api/bench/runs", request);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<BenchRun>())!;
    }

    private static void Git(string root, string args)
    {
        var result = WorktreeRepositorySeed.RunGit(root, args);
        Assert.True(result.Code == 0, result.Err);
    }

    private sealed class FakeProvisioner(string root) : IProjectRepositoryProvisioner
    {
        public List<CreateRepositoryRequest> Requests { get; } = [];
        public bool Refuse { get; set; }

        public Task<ProvisionedRepository> CreateAsync(CreateRepositoryRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (Refuse) throw new RepositoryProvisioningException("setup-failed", "Test provisioning failed.");
            var path = WorktreeRepositorySeed.CopySeedTo(Path.Combine(root, request.Name));
            File.WriteAllText(Path.Combine(path, "package-lock.json"), "{}");
            return Task.FromResult(new ProvisionedRepository($"https://github.com/{request.Owner}/{request.Name}", path));
        }

        public Task DeleteAsync(ProvisionedRepository repository, CancellationToken cancellationToken)
        {
            Directory.Delete(repository.CheckoutPath, true);
            return Task.CompletedTask;
        }
    }

    private sealed class GreenBuildRunner : IBuildCommandRunner
    {
        public Task<BuildCommandResult> RunAsync(string workingDir, string command, CancellationToken ct) =>
            Task.FromResult(new BuildCommandResult(0, "OK"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        File.Delete(_root + ".kek");
    }
}
