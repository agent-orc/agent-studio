using AgentStudio.Projects.HostedGit;
using Microsoft.AspNetCore.Mvc.Testing;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AgentStudio.Benchmarks;
using AgentStudio.Bus;
using AgentStudio.Clients;
using AgentStudio.Cli;
using AgentStudio.Quota;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Secrets;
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

public sealed partial class TeamMemberEndpointsOccurrenceTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Benchmark_runs_verify_kit_place_variant_and_hold_ready_cards_at_limits()
    {
        var kit = Path.Combine(_workspace, "fake-kit");
        Directory.CreateDirectory(Path.Combine(kit, "kit", "v1"));
        var manifest = Path.Combine(kit, "kit", "v1", "SHA256SUMS");
        var kitFiles = new Dictionary<string, string>
        {
            ["brief.md"] = "Benchmark fixture.", ["content.json"] = "{}", ["change-request.md"] = "Change fixture.",
            ["incident/9001_cleanup_progress.sql"] = "DELETE FROM progress;", ["incident/seed.sql"] = "SELECT 1;",
            ["incident/report.txt"] = "Missing progress.", ["checks/probes.json"] = """[{"id":"home","path":"/"}]""",
            ["jury.md"] = "Jury fixture.", ["variants.json"] = "{}",
        };
        foreach (var (path, content) in kitFiles)
        {
            var file = Path.Combine(kit, "kit", "v1", path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        File.WriteAllLines(manifest, kitFiles.Keys.Select(path => Convert.ToHexStringLower(
            SHA256.HashData(File.ReadAllBytes(Path.Combine(kit, "kit", "v1", path)))) + "  " + path));
        GitServiceTestBuilder.RunFixtureGit(kit, "init", "-b", "main");
        GitServiceTestBuilder.RunFixtureGit(kit, "config", "user.email", "bench@example.test");
        GitServiceTestBuilder.RunFixtureGit(kit, "config", "user.name", "Bench");
        GitServiceTestBuilder.RunFixtureGit(kit, "add", ".");
        GitServiceTestBuilder.RunFixtureGit(kit, "commit", "-qm", "kit");
        var checksum = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(manifest)));
        var github = new BenchGitHubTrap();
        HttpClient? gitApi = null;
        await using var proxy = HostedGitTestClient.Proxy(() => gitApi!);
        using var factory = BuildFactory(configureServices: services =>
        {
            services.RemoveAll<HostedRepositoryCredentials>();
            services.AddSingleton(new HostedRepositoryCredentials(proxy.BaseUrl,
                Path.Combine(_workspace, ".security", "hosted-git.key"), _clock, createKey: true));
            services.AddHttpClient("github-project-provisioning").ConfigurePrimaryHttpMessageHandler(() => new BenchGitHubTrap(github));
            services.AddHttpClient("github-app").ConfigurePrimaryHttpMessageHandler(() => new BenchGitHubTrap(github));
            services.RemoveAll<IBuildCommandRunner>();
            services.AddSingleton<IBuildCommandRunner, BenchGreenBuild>();
            services.RemoveAll<AgentMessageBusStore>();
            services.AddSingleton(new AgentMessageBusStore(AgentMessageBusStore.DefaultWindowDays,
                AgentMessageBusStore.DefaultWindowMessages, AgentMessageBusStore.DefaultHistoryCacheBytes, _clock));
        });
        using var gitClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        gitApi = gitClient;
        var services = factory.Services;
        var configuration = services.GetRequiredService<IConfiguration>();
        configuration["Bench:KitRepository"] = "https://github.com/test/fake-kit";
        configuration["Bench:KitCheckout"] = kit;
        Assert.Null(configuration["Bench:RepositoryHost"]);
        Assert.Null(configuration["Bench:RepositoryOwner"]);
        configuration["ReleaseChecks:BaseDomain"] = "omgai.dev";
        configuration["ReleaseChecks:StudioHostname"] = "robert.omgai.dev";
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

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var overrides = variant.Members.ToDictionary(pair => pair.Key, pair => pair.Value with
        {
            Skills = pair.Value.Skills.Select(skill => skill with { Required = true }).ToArray(),
        });
        using var invalid = await owner.PostAsJsonAsync("/api/bench/runs", request with
        { Variant = variant with { Members = overrides } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("skills[0].required", await invalid.Content.ReadAsStringAsync());
        Assert.Empty(store.List());
        Assert.Equal(initialMembers, activationStore.Instances(workspace.Id).Count);

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var refused = await owner.PostAsJsonAsync("/api/bench/runs", request with
        { Kit = request.Kit with { Checksum = new string('0', 64) } });
        Assert.Equal(HttpStatusCode.Created, refused.StatusCode);
        var mismatch = (await refused.Content.ReadFromJsonAsync<BenchRun>())!;
        Assert.Equal(BenchRunStates.Failed, mismatch.State);
        Assert.Empty(mismatch.Phases!);
        Assert.Equal("kit-checksum-mismatch", Assert.Single(mismatch.Interventions!).Reason);
        Assert.Equal(mismatch.Id, Assert.Single(store.List()).Id);
        Assert.Equal(initialProjects, registry.List().Count);
        Assert.Equal(initialMembers, activationStore.Instances(workspace.Id).Count);
        Assert.Equal(0, github.Requests);

        File.AppendAllText(Path.Combine(kit, "kit", "v1", "brief.md"), "tampered");
        GitServiceTestBuilder.RunFixtureGit(kit, "commit", "-qam", "tamper listed file");
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var tampered = await owner.PostAsJsonAsync("/api/bench/runs", request);
        var tamperedRun = (await tampered.Content.ReadFromJsonAsync<BenchRun>())!;
        Assert.Equal(BenchRunStates.Failed, tamperedRun.State);
        Assert.Empty(tamperedRun.Phases!);
        Assert.Equal("kit-checksum-mismatch", Assert.Single(tamperedRun.Interventions!).Reason);
        Assert.Equal(0, github.Requests);
        GitServiceTestBuilder.RunFixtureGit(kit, "revert", "--no-edit", "HEAD");

        // A checksum-valid kit with incompatible check fields must be refused
        // before any project or team is provisioned.
        var probesPath = Path.Combine(kit, "kit", "v1", "checks", "probes.json");
        File.WriteAllText(probesPath, """[{"id":"report","file":"INCIDENT.md","target":"stage"}]""");
        File.WriteAllLines(manifest, kitFiles.Keys.Select(path => Convert.ToHexStringLower(
            SHA256.HashData(File.ReadAllBytes(Path.Combine(kit, "kit", "v1", path)))) + "  " + path));
        GitServiceTestBuilder.RunFixtureGit(kit, "commit", "-qam", "invalid probe combination");
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var invalidProbes = await owner.PostAsJsonAsync("/api/bench/runs", request with
        { Kit = request.Kit with { Checksum = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(manifest))) } });
        Assert.Equal(HttpStatusCode.BadRequest, invalidProbes.StatusCode);
        using (var body = System.Text.Json.JsonDocument.Parse(await invalidProbes.Content.ReadAsStringAsync()))
            Assert.Equal("invalid-kit-probes", body.RootElement.GetProperty("error").GetString());
        Assert.Equal(initialProjects, registry.List().Count);
        Assert.Equal(initialMembers, activationStore.Instances(workspace.Id).Count);
        Assert.Equal(0, github.Requests);
        GitServiceTestBuilder.RunFixtureGit(kit, "revert", "--no-edit", "HEAD");

        async Task<BenchRun> Start()
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            using var response = await owner.PostAsJsonAsync("/api/bench/runs", request);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<BenchRun>())!;
        }

        var first = await Start();
        Assert.Equal(BenchRunStates.Running, first.State);
        var usageSecurity = services.GetRequiredService<AccessSecurityStore>();
        var reader = Assert.Single(usageSecurity.ListUsageReaderTokens());
        Assert.Equal(first.ProjectId, reader.Project);
        Assert.Equal(first.UsageReaderSponsorId, reader.CreatedBy);
        Assert.Equal(first.StartedAt!.Value.AddHours(first.TimeLimitHours).AddDays(7).UtcDateTime, reader.ExpiresAt);
        Assert.Equal(checksum, first.Kit.Checksum);
        Assert.Equal(kitFiles["brief.md"], first.Brief);
        Assert.Null(first.InitialPlanner);
        Assert.Equal("pilot", first.Variant.Id);
        var project = registry.FindById(first.ProjectId!)!;
        var hosted = services.GetRequiredService<HostedGitRepository>();
        Assert.True(hosted.Exists(project));
        var bare = hosted.PathFor(project);
        var expectedFiles = ProjectRepositoryTemplates.ReadFiles(request.TemplateRepository,
            Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "project-templates"));
        foreach (var branch in new[] { "main", "develop" })
        {
            var names = await HostedGitRepository.GitAsync(bare, ["ls-tree", "-r", "--name-only", branch], default);
            Assert.Equal(expectedFiles.Keys.Order(StringComparer.Ordinal), names.Split('\n').Order(StringComparer.Ordinal));
            foreach (var (path, content) in expectedFiles)
                Assert.Equal(content.Trim(), await HostedGitRepository.GitAsync(bare, ["show", $"{branch}:{path}"], default));
        }
        Assert.Equal(project.RepositoryPath, project.RootPath);
        Assert.Equal(hosted.Url(project), await HostedGitRepository.GitAsync(project.RepositoryPath!, ["remote", "get-url", "origin"], default));
        var projectSettings = services.GetRequiredService<ProjectSettingsService>().Get(project.DisplayName);
        Assert.Equal("develop", projectSettings.IntegrationBranch);
        Assert.Equal("private", projectSettings.RepositoryVisibility);
        var broker = services.GetRequiredService<GitHubAppBroker>();
        var coding = Assert.Single(await broker.IssueAllAsync(RepositoryAccess.Write, null, default,
            admits: repository => repository.RepositoryUrl == hosted.Url(project)));
        var cloneRoot = Path.Combine(_workspace, "benchmark-clone");
        Directory.CreateDirectory(cloneRoot);
        var credentialFile = Path.Combine(cloneRoot, "credentials");
        var configFile = Path.Combine(cloneRoot, "gitconfig");
        RepositoryGitCredentialFiles.WriteProtected(credentialFile, RepositoryGitCredentialFiles.RenderGitStore([coding]));
        RepositoryGitCredentialFiles.WriteProtected(configFile, RepositoryGitCredentialFiles.RenderGitConfig(credentialFile, [coding]));
        try
        {
            await HostedGitRepository.GitAsync(cloneRoot, ["-c", "include.path=" + configFile,
                "clone", "--branch", "develop", hosted.Url(project), "source"], default);
            foreach (var (path, content) in expectedFiles)
                Assert.Equal(content, File.ReadAllText(Path.Combine(cloneRoot, "source", path)));
        }
        finally
        {
            File.Delete(credentialFile);
            File.Delete(configFile);
        }
        Assert.Equal(0, github.Requests);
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
        Assert.Equal(5, listing!.Length);

        // Exercise the real follow-up card writer with the findings persisted by
        // a failed Stage check in P3.
        var p3 = first.Phases!.Select(phase => phase.Id switch
        {
            "P1" or "P2" => phase with { State = "passed" },
            "P3" => phase with { State = "retrying", GateFinishedAt = _clock.GetUtcNow(),
                Checks = [new("home", true, "HTTP 200"), new("progress", false, "Learning progress is missing on Stage.")] },
            _ => phase,
        }).ToArray();
        store.Update(first.Id, current => current with { Phases = p3 });
        var phaseService = services.GetRequiredService<BenchPhaseService>();
        await phaseService.AdvanceAsync(store.Read(first.Id)!, default);
        await phaseService.AdvanceAsync(store.Read(first.Id)!, default);
        var followup = services.GetRequiredService<TaskScannerService>().FindJob($"bench-{first.Id:N}-p3-round-1", project.StorageLocation);
        Assert.NotNull(followup);
        Assert.Equal(TaskStates.Ready, followup.State);
        var followupPrompt = File.ReadAllText(Path.Combine(followup.FolderPath, "prompt.md"));
        Assert.Contains("progress: Learning progress is missing on Stage.", followupPrompt);
        Assert.Contains("STUDIO_USAGE_TOKEN", followupPrompt);
        Assert.Contains($"STUDIO_USAGE_URL to https://robert.omgai.dev/api/projects/{project.Id}/token-usage/by-phase", followupPrompt);
        var usageSource = new SecretReference(SecretScope.Workspace, SecretAccessPolicy.BenchUsageReaderPrefix + first.Id.ToString("N"));
        var runSecret = await services.GetRequiredService<ISecretProvider>().GetForPlatformAsync(usageSource, "bench:test");
        Assert.DoesNotContain(runSecret.Value, followupPrompt);
        Assert.Equal("running", store.Read(first.Id)!.Phases![2].State);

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
        Assert.Equal(2, usageSecurity.ListUsageReaderTokens().Count(token => token.RevokedAt is null));
        Assert.Equal("bench-time-reached", scanner.FindJob(secondCard, secondProject.StorageLocation)!.OperatorPark!.Reason);
        await runs.DrainAsync();
    }

    [Theory]
    [InlineData("plan", null)]
    [InlineData("solo", null)]
    [InlineData("off", "team-planning-off")]
    [InlineData("stopped", "bench-run-stopped")]
    [InlineData("budget", "bench-budget-reached")]
    [InlineData("time", "bench-time-reached")]
    public async Task Benchmark_planning_occurrence_creates_ordered_routed_cards_or_logs_refusal(string scenario, string? reason)
    {
        var kit = Path.Combine(_workspace, "planning-kit");
        Directory.CreateDirectory(Path.Combine(kit, "kit", "v1"));
        const string brief = "Build a lesson, then a quiz using the lesson content.";
        var kitFiles = new Dictionary<string, string>
        {
            ["brief.md"] = brief, ["content.json"] = "{}", ["change-request.md"] = "Change fixture.",
            ["incident/9001_cleanup_progress.sql"] = "DELETE FROM progress;", ["incident/seed.sql"] = "SELECT 1;",
            ["incident/report.txt"] = "Missing progress.", ["checks/probes.json"] = """[{"id":"home","path":"/"}]""",
            ["jury.md"] = "Jury fixture.", ["variants.json"] = "{}",
        };
        foreach (var (path, content) in kitFiles)
        {
            var file = Path.Combine(kit, "kit", "v1", path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        var manifest = string.Join('\n', kitFiles.Keys.Select(path => Convert.ToHexStringLower(
            SHA256.HashData(File.ReadAllBytes(Path.Combine(kit, "kit", "v1", path)))) + "  " + path)) + "\n";
        File.WriteAllText(Path.Combine(kit, "kit", "v1", "SHA256SUMS"), manifest);
        GitServiceTestBuilder.RunFixtureGit(kit, "init", "-b", "main");
        GitServiceTestBuilder.RunFixtureGit(kit, "config", "user.email", "bench@example.test");
        GitServiceTestBuilder.RunFixtureGit(kit, "config", "user.name", "Bench");
        GitServiceTestBuilder.RunFixtureGit(kit, "add", ".");
        GitServiceTestBuilder.RunFixtureGit(kit, "commit", "-qm", "kit");
        using var factory = BuildFactory(configureServices: services =>
        {
            services.RemoveAll<IProjectRepositoryProvisioner>();
            services.AddSingleton<IProjectRepositoryProvisioner>(new BenchFakeProvisioner(Path.Combine(_workspace, "planning-templates")));
            services.RemoveAll<IBuildCommandRunner>();
            services.AddSingleton<IBuildCommandRunner, BenchGreenBuild>();
        });
        var services = factory.Services;
        var configuration = services.GetRequiredService<IConfiguration>();
        configuration["Bench:KitRepository"] = "https://github.com/test/planning-kit";
        configuration["Bench:KitCheckout"] = kit;
        configuration["Bench:RepositoryHost"] = "github";
        configuration["Bench:RepositoryOwner"] = "test";
        configuration["ReleaseChecks:BaseDomain"] = "omgai.dev";
        configuration["ReleaseChecks:StudioHostname"] = "robert.omgai.dev";
        var workspace = services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        using var owner = await OwnerClientAsync(factory);
        var template = ShippedTeamTemplates.Find(scenario == "solo" ? new("shipped-solo-developer", 1) : new("shipped-software-product", 3))!;
        var variant = new BenchVariant("planning", template.Id, template.Shape.Members.ToDictionary(member => member.Id,
            member => member.Id == "design-lead" ? new BenchMemberSettings("claude", ModelIds.ClaudeSonnet46, "medium", [])
                : new BenchMemberSettings("codex", ModelIds.Gpt63Astra, "high", [])), template.Version);
        var request = new CreateBenchRunRequest(new(configuration["Bench:KitRepository"]!, "main", "v1",
            Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(manifest)))),
            "static-web", variant, scenario == "budget" ? 100 : 100_000, 6);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        using var response = await owner.PostAsJsonAsync("/api/bench/runs", request);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var run = (await response.Content.ReadFromJsonAsync<BenchRun>())!;
        var project = services.GetRequiredService<ProjectRegistry>().FindById(run.ProjectId!)!;
        var members = services.GetRequiredService<TeamMemberActivationStore>().Instances(workspace.Id)
            .Where(member => member.Place?.Id == project.Id).ToArray();
        var developer = members.Single(member => member.RoleId == "developer");
        var planner = scenario == "solo" ? developer : members.Single(member => member.RoleId == "product-manager");
        var design = scenario == "solo" ? developer : members.Single(member => member.RoleId == "design-lead");
        Assert.Equal(brief, run.Brief);
        Assert.Equal(planner.InstanceId, run.InitialPlanner);
        var firstPhase = run.Phases![0];
        Assert.True(firstPhase.Triggered);
        Assert.Equal("running", firstPhase.State);
        var planning = services.GetRequiredService<TeamMemberCardPlanning>();
        var scheduling = services.GetRequiredService<TeamMemberSchedulingService>();
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var trigger = Assert.IsType<TeamMemberTrigger>(planning.InitialTrigger(planner, now));
        var security = services.GetRequiredService<AccessSecurityStore>();
        var runner = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest("planning-runner", [RunnerScopes.Claim], null, null)).Code);
        var runnerId = runner.Runner.Id;
        const string instance = "planning-instance";
        var clients = services.GetRequiredService<ClientIdentityStore>();
        clients.EnsureEnrolledRunner(runnerId, "planning-runner");
        clients.RecordRunnerActivity(runnerId, activeSlots: 0, availableSlots: 1, claimed: false);
        var registry = services.GetRequiredService<V1ReviewExecutorRegistry>();
        registry.Register(runnerId, new RegisterRunnerRequest("planning-runner", "planning-host", instance, "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        registry.AdvertiseCapabilities(runnerId, new CapabilityAdvertisementRequest(runnerId, instance,
            CapabilityProtocol.CurrentSchemaVersion, now, 180, 1,
            [new(TeamMemberLeaseProtocol.RoutedExecutor, "executor"), new(TeamMemberLeaseProtocol.CardPlanningExecutor, "executor"),
                new(CapabilityProtocol.CliExecution(CliTypes.Codex), "cli-execution", Version: CodexCliRelease.Gpt63MinimumVersion),
                new(CapabilityProtocol.ProviderAuthentication(CliTypes.Codex), "provider-auth", "ready"),
                new(CapabilityProtocol.ModelAcceptance(CliTypes.Codex, ModelIds.Gpt63Astra), "model-acceptance", "ready",
                    CredentialGeneration: "login-1", CredentialObservedAt: now, ProbeSequence: 1)]));
        services.GetRequiredService<QuotaService>().IngestHostReading(new HostQuotaReadingDto(CliTypes.Codex, new string('b', 64),
            "planning-host", now, CodexCliRelease.Gpt63MinimumVersion, "Max",
            [new HostQuotaWindowDto("Weekly", 10, now.AddDays(1), null)], null));
        var admitted = Assert.Single(scheduling.Sweep(workspace.Id, now, null, [planner],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>> { [planner.InstanceId!] = [trigger] },
            _ => new("ok", true, [runnerId], true)));
        var host = Assert.Single(registry.ListCapabilitySnapshots(), host => host.RunnerId == runnerId);
        Assert.True(CodexExecutionModelCatalogue.SupportsCardPlanning(host, now));
        Assert.True(CodexExecutionModelCatalogue.AcceptsTeamMemberModel(host, "codex", ModelIds.Gpt63Astra, now));
        var route = TeamMemberSweepCoordinator.SelectOccurrenceRoute(services.GetRequiredService<IModelSelectionService>(), planner,
            project.DisplayName, (cli, model) => CodexExecutionModelCatalogue.AcceptsTeamMemberModel(host, cli, model, now));
        Assert.True(route.Result.ShouldLaunch, route.Result.Reason);
        Assert.Null(await occurrences.ClaimAsync(new(runnerId, instance, RoutedProviderSupported: true), now, default));
        var skipped = Assert.Single(scheduling.Receipts(workspace.Id), row => row.Key == admitted.Key);
        Assert.Equal((TeamMemberOccurrenceStates.Admitted, "card-planning-not-supported"),
            (skipped.State, Assert.Single(skipped.NoCalls).Reason));
        var lease = Assert.IsType<TeamMemberLeaseV1>(await occurrences.ClaimAsync(new(runnerId, instance,
            RoutedProviderSupported: true, CardPlanningSupported: true), now, default));
        Assert.True(lease.CardPlanning);
        Assert.Equal(("codex", ModelIds.Gpt63Astra, "high"), (lease.CliType, lease.Model, lease.Thinking));
        Assert.Equal(TeamMemberLeaseProtocol.CardPlanningMaxInputTokens, lease.MaxInputTokens);
        Assert.Equal(TeamMemberLeaseProtocol.CardPlanningMaxOutputTokens, lease.MaxOutputTokens);
        Assert.Equal(admitted.Key, lease.Key);
        Assert.Contains(brief, lease.Prompt);
        Assert.Contains($"https://{run.ProjectName}-v1.omgai.dev/", lease.Prompt);
        Assert.Contains("cardPlan", lease.Prompt);
        var output = new TeamMemberOccurrenceResponseV1([])
        {
            Status = "good", StatusReason = "The brief is ready to plan.",
            Figures = [new("Cards", 0, "cards", "board"), new("Dependencies", 1, "edges", "brief"), new("Members", 2, "members", "team")],
            CardPlan = [new("Lesson", "Write a lesson", "Implement the lesson with a test.", developer.InstanceId!, []),
                new("Quiz", "Create a quiz", "Use the lesson content for the quiz.", design.InstanceId!, [1])],
        };
        if (scenario == "off")
        {
            var data = services.GetRequiredService<AgentStudio.StudioData.StudioDataRepository>();
            data.Write(data.Observe().CommitSha, new Dictionary<string, string?>
            {
                [$"workspaces/{workspace.Id}/projects/{project.Id}/project.json"] = "{\"teamPlanning\":\"off\"}",
            }, AgentStudio.StudioData.StudioDataAuthor.Studio, "Stop planning");
        }
        if (scenario == "stopped") services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .SetExecutionSettings(project.DisplayName, PickupModes.Paused, null);
        if (scenario == "time") services.GetRequiredService<BenchRunStore>().Write(run with { State = BenchRunStates.TimeReached });
        configuration[BriefCheckEntry.EnabledKey] = "true";
        services.GetRequiredService<BriefCheckEntry>().SetWorkerRunning(true);
        var completion = new TeamMemberLeaseCompletion(runnerId, workspace.Id, lease.Key, lease.ClaimToken, true,
            System.Text.Json.JsonSerializer.Serialize(output, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
            100, 20, ModelIds.Gpt63Astra);
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now, default));
        Assert.Equal((true, null), await occurrences.CompleteAsync(completion, now.AddSeconds(1), default));
        var cards = services.GetRequiredService<TaskScannerService>().ScanAutomationJobsWithArchive(project.StorageLocation).OrderBy(card => card.Order).ToArray();
        var log = Assert.Single(scheduling.ReadLog(workspace.Id, planner.InstanceId!, null, 50).Entries,
            entry => entry.Event.Kind == OperatorOperationIds.CardPlan).Event;
        Assert.Equal(reason, log.Reason);
        if (reason is not null)
        {
            Assert.Empty(cards);
            Assert.Empty(log.OutputIds);
            return;
        }
        Assert.Equal(new[] { "Lesson", "Quiz" }, cards.Select(card => card.Title));
        Assert.All(cards, card =>
        {
            Assert.Equal(TaskStates.Ready, card.State);
            Assert.Equal(BriefCheckStatuses.Pending, card.BriefCheck!.Status);
            Assert.True(BriefCheckGate.Holds(card, now));
        });
        Assert.Equal(cards[0].Key, Assert.Single(cards[1].References.DependsOn).Key);
        Assert.Equal("high", cards[0].ThinkingLevel);
        Assert.Equal(scenario == "solo" ? "high" : "medium", cards[1].ThinkingLevel);
        Assert.Equal("codex", cards[0].CliType);
        Assert.Equal(ModelIds.Gpt63Astra, cards[0].Model);
        Assert.Equal(scenario == "solo" ? "codex" : "claude", cards[1].CliType);
        Assert.Equal(scenario == "solo" ? ModelIds.Gpt63Astra : ModelIds.ClaudeSonnet46, cards[1].Model);
        Assert.Equal(new[] { cards[0].Key, cards[1].Key }, log.OutputIds);
        Assert.Null(services.GetRequiredService<TaskMutationService>().CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Project = project.Id, Title = "Forged plan card", PromptMarkdown = "Draft.", CreationSource = " " + cards[0].CreationSource,
        }));
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected sealed class BenchGitHubTrap(BenchGitHubTrap? counter = null) : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref (counter ?? this)._requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }
    }

    private protected sealed class BenchFakeProvisioner(string root) : IProjectRepositoryProvisioner
    {
        public Task<ProvisionedRepository> CreateAsync(CreateRepositoryRequest request, CancellationToken cancellationToken)
        {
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

    private protected sealed class BenchGreenBuild : IBuildCommandRunner
    {
        public Task<BuildCommandResult> RunAsync(string workingDir, string command, CancellationToken ct) =>
            Task.FromResult(new BuildCommandResult(0, ""));
    }
}
