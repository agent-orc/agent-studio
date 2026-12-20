using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AgentStudio.Benchmarks;
using AgentStudio.Bus;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTests
{
    [Fact]
    public async Task Benchmark_runs_verify_kit_place_variant_and_hold_ready_cards_at_limits()
    {
        var kit = Path.Combine(_workspace, "fake-kit");
        Directory.CreateDirectory(Path.Combine(kit, "kit", "v1"));
        var manifest = Path.Combine(kit, "kit", "v1", "SHA256SUMS");
        var brief = Path.Combine(kit, "kit", "v1", "brief.md");
        File.WriteAllText(brief, "Benchmark fixture.");
        File.WriteAllText(manifest, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(brief))) + "  brief.md\n");
        GitServiceTestBuilder.RunFixtureGit(kit, "init", "-b", "main");
        GitServiceTestBuilder.RunFixtureGit(kit, "config", "user.email", "bench@example.test");
        GitServiceTestBuilder.RunFixtureGit(kit, "config", "user.name", "Bench");
        GitServiceTestBuilder.RunFixtureGit(kit, "add", ".");
        GitServiceTestBuilder.RunFixtureGit(kit, "commit", "-qm", "kit");
        var checksum = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(manifest)));
        var provisioner = new BenchFakeProvisioner(Path.Combine(_workspace, "fake-templates"));
        using var factory = BuildFactory(configureServices: services =>
        {
            services.RemoveAll<IProjectRepositoryProvisioner>();
            services.AddSingleton<IProjectRepositoryProvisioner>(provisioner);
            services.RemoveAll<IBuildCommandRunner>();
            services.AddSingleton<IBuildCommandRunner, BenchGreenBuild>();
            services.RemoveAll<AgentMessageBusStore>();
            services.AddSingleton(new AgentMessageBusStore(AgentMessageBusStore.DefaultWindowDays,
                AgentMessageBusStore.DefaultWindowMessages, AgentMessageBusStore.DefaultHistoryCacheBytes, _clock));
        });
        var services = factory.Services;
        var configuration = services.GetRequiredService<IConfiguration>();
        configuration["Bench:KitRepository"] = "https://github.com/test/fake-kit";
        configuration["Bench:KitCheckout"] = kit;
        configuration["Bench:RepositoryOwner"] = "test";
        var workspace = services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        var registry = services.GetRequiredService<ProjectRegistry>();
        var activationStore = services.GetRequiredService<TeamMemberActivationStore>();
        var initialProjects = registry.List().Count;
        var initialMembers = activationStore.Instances(workspace.Id).Count;
        var store = services.GetRequiredService<BenchRunStore>();
        using var owner = await OwnerClientAsync(factory);
        var team = ShippedTeamTemplates.Find(new("shipped-software-product", 1))!;
        var variant = new BenchVariant("pilot", team.Id,
            team.Shape.Members.ToDictionary(member => member.Id,
                member => new BenchMemberSettings("codex", ModelIds.Gpt63Astra, "high",
                    member.RoleId == "developer" ? [new RoleSkillDeclaration("area-best-practice", "studio/dotnet", "^1.0.0")] : [])));
        var request = new CreateBenchRunRequest(new(configuration["Bench:KitRepository"]!, "main", "v1", checksum),
            "static-web", variant, 100, 1);

        using var refused = await owner.PostAsJsonAsync("/api/bench/runs", request with
        { Kit = request.Kit with { Checksum = new string('0', 64) } });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("kit-checksum-mismatch", await refused.Content.ReadAsStringAsync());
        Assert.Empty(store.List());
        Assert.Equal(initialProjects, registry.List().Count);
        Assert.Equal(initialMembers, activationStore.Instances(workspace.Id).Count);
        Assert.Equal(0, provisioner.Created);

        async Task<BenchRun> Start()
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            using var response = await owner.PostAsJsonAsync("/api/bench/runs", request);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<BenchRun>())!;
        }

        var first = await Start();
        Assert.Equal(BenchRunStates.Running, first.State);
        Assert.Equal(checksum, first.Kit.Checksum);
        Assert.Equal("pilot", first.Variant.Id);
        var project = registry.FindById(first.ProjectId!)!;
        var members = activationStore.Instances(workspace.Id).Where(member => member.Place?.Id == project.Id).ToArray();
        Assert.Equal(team.Shape.Members.Count, members.Length);
        foreach (var member in members)
        {
            var expected = variant.Members[member.RoleId!];
            Assert.Equal(expected.Model, member.BenchmarkSettings!.Model);
            Assert.Equal(expected.Cli, member.BenchmarkSettings.Cli);
            Assert.Equal(expected.Level, member.Descriptor.Model.Thinking);
            Assert.Equal(expected.Skills, member.Descriptor.Skills);
        }
        var detail = await owner.GetFromJsonAsync<BenchRun>($"/api/bench/runs/{first.Id}");
        Assert.Equal(first.Variant.Members["developer"].Model, detail!.Variant.Members["developer"].Model);

        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = await Start();
        Assert.NotEqual(first.ProjectId, second.ProjectId);
        Assert.NotEqual(first.ProjectName, second.ProjectName);
        var listing = await owner.GetFromJsonAsync<BenchRun[]>("/api/bench/runs");
        Assert.Equal(2, listing!.Length);

        string Card(ProjectRecord target, string state)
        {
            var id = services.GetRequiredService<TaskMutationService>().CreateJob(new AgentStudio.Shared.CreateTaskRequest
            {
                Title = "Benchmark fixture card", PromptMarkdown = "Fixture.", TargetState = state,
                Project = target.Id, CliType = "codex",
            });
            Assert.NotNull(id);
            var card = services.GetRequiredService<TaskScannerService>().FindJob(id, target.StorageLocation);
            Assert.NotNull(card);
            Assert.Equal(state, card.State);
            return id;
        }

        var firstCard = Card(project, TaskStates.Ready);
        var runningCard = Card(project, TaskStates.Progress);
        var secondProject = registry.FindById(second.ProjectId!)!;
        var secondCard = Card(secondProject, TaskStates.Ready);
        var scanner = services.GetRequiredService<TaskScannerService>();
        var runs = services.GetRequiredService<BenchRunService>();
        await services.GetRequiredService<AgentMessageBusStore>().AppendAsync(_workspace, new AgentMessage
        {
            Id = Guid.CreateVersion7(_clock.GetUtcNow()).ToString("N"), CreatedAt = _clock.GetUtcNow().UtcDateTime,
            ParticipantId = "agent:codex", Role = "actor", Kind = "token-usage",
            Project = first.ProjectName, JobId = firstCard, Topic = "token", Tokens = new AgentMessageTokens(Input: 100, Output: 0, Model: ModelIds.Gpt63Astra),
        });
        services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        Assert.True(services.GetRequiredService<ITokenAggregator>().ProjectSummary(first.ProjectName, project.StorageLocation).LifetimeTotalTokens >= 100);
        await runs.SweepAsync(default);
        Assert.Equal(BenchRunStates.BudgetReached, store.Read(first.Id)!.State);
        Assert.Equal("bench-budget-reached", scanner.FindJob(firstCard, project.StorageLocation)!.OperatorPark!.Reason);
        Assert.Null(scanner.FindJob(secondCard, secondProject.StorageLocation)!.OperatorPark);
        Assert.Equal(TaskStates.Progress, scanner.FindJob(runningCard, project.StorageLocation)!.State);
        Assert.Null(scanner.FindJob(runningCard, project.StorageLocation)!.OperatorPark);
        var laterCard = Card(project, TaskStates.Ready);
        await runs.SweepAsync(default);
        Assert.Equal("bench-budget-reached", scanner.FindJob(laterCard, project.StorageLocation)!.OperatorPark!.Reason);
        _clock.Advance(TimeSpan.FromHours(1));
        await runs.SweepAsync(default);
        Assert.Equal(BenchRunStates.TimeReached, store.Read(second.Id)!.State);
        Assert.Equal("bench-time-reached", scanner.FindJob(secondCard, secondProject.StorageLocation)!.OperatorPark!.Reason);
    }

    private sealed class BenchFakeProvisioner(string root) : IProjectRepositoryProvisioner
    {
        public int Created { get; private set; }

        public Task<ProvisionedRepository> CreateAsync(CreateRepositoryRequest request, CancellationToken cancellationToken)
        {
            Created++;
            var checkout = Path.Combine(root, request.Name);
            Directory.CreateDirectory(checkout);
            File.WriteAllText(Path.Combine(checkout, "package.json"), """{"scripts":{"build":"node build.mjs","test":"node --test"}}""");
            File.WriteAllText(Path.Combine(checkout, "package-lock.json"), "{}");
            GitServiceTestBuilder.RunFixtureGit(checkout, "init", "-b", "develop");
            GitServiceTestBuilder.RunFixtureGit(checkout, "config", "user.email", "bench@example.test");
            GitServiceTestBuilder.RunFixtureGit(checkout, "config", "user.name", "Bench");
            GitServiceTestBuilder.RunFixtureGit(checkout, "add", ".");
            GitServiceTestBuilder.RunFixtureGit(checkout, "commit", "-qm", "template");
            return Task.FromResult(new ProvisionedRepository($"https://github.com/{request.Owner}/{request.Name}", checkout));
        }

        public Task DeleteAsync(ProvisionedRepository repository, CancellationToken cancellationToken)
        {
            Directory.Delete(repository.CheckoutPath, true);
            return Task.CompletedTask;
        }
    }

    private sealed class BenchGreenBuild : IBuildCommandRunner
    {
        public Task<BuildCommandResult> RunAsync(string workingDir, string command, CancellationToken ct) =>
            Task.FromResult(new BuildCommandResult(0, ""));
    }

}
