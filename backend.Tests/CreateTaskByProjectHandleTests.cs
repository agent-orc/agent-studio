using System.Net;
using System.Net.Http.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Host;
using AgentStudio.TaskServer.Contracts;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;
using System.Text.Json;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Phase 2a of the API cleanup (ASS-1760): the create path resolves a
/// path-free project handle — a short code / Kürzel (<c>ASS</c>) or a stable
/// id (<c>PROJ-NNN</c>) — to the project's watchPath server-side, so the
/// filesystem layout never has to travel over the wire. A raw absolute path
/// still works for legacy callers during the migration.
/// </summary>
public class CreateTaskByProjectHandleTests : IDisposable
{
    [Theory]
    [InlineData(true, "large", "high")]
    [InlineData(false, "small", "medium")]
    public async Task Creation_and_intake_route_from_the_same_registered_tags(
        bool registered, string expectedSize, string expectedThinking)
    {
        const string prompt = "Add a daily token rollup card to the project header. Acceptance: chip shows totals.";
        using var host = new TestHostFactory();
        using var factory = host.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
            builder.ConfigureAppConfiguration((_, settings) => settings.AddConfiguration(BuildConfig()));
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var services = factory.Services;
        var registry = services.GetRequiredService<ProjectRegistry>();
        var project = registry.EnsureProjectForStorage(_watchPath, Project, DefaultClientIdentity.Id);
        registry.SetShortCode(project.Id, "DEMO");
        if (registered)
            services.GetRequiredService<AreaRegistryService>().SetProjectAreas(project.DisplayName,
                [new AreaDefinition { Id = "size-large", Label = "Large" }]);
        services.GetRequiredService<TaskStateMachine>().EnsureStateFoldersAndMigrate();

        using var response = await client.PostAsJsonAsync("/api/tasks", new
        {
            title = "Add a daily token rollup",
            project = "DEMO",
            targetState = TaskStates.Ready,
            taskType = TaskTypes.Feature,
            cliType = CliTypes.Codex,
            tags = new[] { " Size-Large " },
            promptMarkdown = prompt,
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var jobId = body.GetProperty("id").GetString()!;
        var scanner = services.GetRequiredService<TaskScannerService>();
        var created = Assert.IsType<TaskInfo>(scanner.FindJob(jobId, _watchPath));
        Assert.False(created.ModelExplicit);
        Assert.False(created.ThinkingLevelExplicit);

        var verdict = services.GetRequiredService<IntakeRunner>().RunForJob(jobId, _watchPath);
        Assert.Equal(IntakeOutcome.Pass, verdict.Outcome);
        var afterIntake = Assert.IsType<TaskInfo>(scanner.FindJob(jobId, _watchPath));
        var catalogue = CodexModelDiscovery.FallbackCatalog(RequestPathModelCatalogue.RegistrySource);
        var qualified = services.GetRequiredService<ModelQualificationService>()
            .Qualify(afterIntake, prompt, catalogue, []);

        Assert.Equal(registered, created.Tags.Contains("size-large"));
        Assert.Equal(expectedSize, afterIntake.EstimatedSize);
        Assert.Equal("feature-logic", qualified.Dial?.WorkClass);
        Assert.Equal(ModelIds.Gpt62Sol, created.Model);
        Assert.Equal(expectedThinking, created.ThinkingLevel);
        Assert.Equal(created.Model, qualified.SelectedModel);
        Assert.Equal(created.ThinkingLevel, qualified.SelectedThinkingLevel);

        var route = $"/api/tasks/{jobId}/route?project=DEMO";
        using var pin = await client.PutAsJsonAsync(route, new { cliType = "codex", model = ModelIds.Gpt62Astra, thinkingLevel = "high" });
        pin.EnsureSuccessStatusCode();
        Assert.True(scanner.FindJob(jobId, _watchPath)!.ModelExplicit);
        using var invalid = await client.PutAsJsonAsync(route, new { cliType = "codex", pinMode = "auto", model = ModelIds.Gpt62Astra });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalid.StatusCode);
        using var automatic = await client.PutAsJsonAsync(route, new { cliType = "codex", pinMode = "auto" });
        automatic.EnsureSuccessStatusCode();
        var cleared = scanner.FindJob(jobId, _watchPath)!;
        Assert.False(cleared.ModelExplicit);
        Assert.False(cleared.ThinkingLevelExplicit);
        Assert.True(string.IsNullOrEmpty(cleared.Model));
        Assert.True(string.IsNullOrEmpty(cleared.ThinkingLevel));
        var call = AgentStudio.Runner.CodingSelectionCalls.For(cleared, Project, 0, DateTime.UnixEpoch,
            services.GetRequiredService<ModelQualificationService>());
        Assert.False(call.Request.IsExplicitPin);
        Assert.Null(call.Request.Continuation);
        Assert.Equal("feature-logic", call.Qualification?.Dial?.WorkClass);
        Assert.Equal((created.Model, created.ThinkingLevel), (call.Request.Pins.Model, call.Request.Pins.ThinkingLevel));
    }

    [Fact]
    public async Task Create_answer_names_the_stable_card_key_beside_the_folder_id()
    {
        using var host = new TestHostFactory();
        using var factory = host.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
            builder.ConfigureAppConfiguration((_, settings) => settings.AddConfiguration(BuildConfig()));
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var project = registry.EnsureProjectForStorage(_watchPath, Project, DefaultClientIdentity.Id);
        registry.SetShortCode(project.Id, "DEMO");
        factory.Services.GetRequiredService<TaskStateMachine>().EnsureStateFoldersAndMigrate();

        using var response = await client.PostAsJsonAsync("/api/tasks/", new
        {
            title = "Keyed create answer", project = "DEMO", cliType = CliTypes.Codex, model = ModelIds.Gpt62Sol,
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        var created = Assert.IsType<TaskInfo>(factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(body.GetProperty("id").GetString()!, _watchPath));
        Assert.StartsWith("DEMO-", created.Key);
        Assert.Equal(created.Key, body.GetProperty("taskKey").GetString());
    }

    [Fact]
    public async Task Preference_keeps_the_dial_route_when_no_equivalent_is_published()
    {
        var config = BuildConfig();
        var clock = new FakeTimeProvider(new DateTimeOffset(2030, 11, 4, 12, 0, 0, TimeSpan.Zero));
        var reset = clock.GetUtcNow().UtcDateTime.AddHours(2);
        new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance).Write([
            new QuotaSnapshot
            {
                CliType = CliTypes.Claude, FetchedAt = clock.GetUtcNow().UtcDateTime,
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = 20, ResetAt = reset }],
            },
        ]);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(services => services.Replace(
                ServiceDescriptor.Singleton<TimeProvider>(clock)));
            builder.ConfigureAppConfiguration((_, settings) => settings.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["WatchPaths:0:Name"] = Project,
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _watchPath,
                    ["PublicDemo:Enabled"] = "false",
                }));
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        factory.Services.GetRequiredService<TaskStateMachine>().EnsureStateFoldersAndMigrate();
        var pinnedId = mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Pinned before switch", WatchPath = _watchPath,
            CliType = CliTypes.Claude, Model = ModelIds.ClaudeOpus5, ModelExplicit = true,
        });
        var pinFile = Path.Combine(scanner.FindJob(pinnedId!, _watchPath)!.FolderPath, "task.json");
        var pinBefore = File.ReadAllText(pinFile);

        (await client.PutAsJsonAsync("/api/cli/quota/fallback-preference",
            new { cliType = CliTypes.Claude, preferFallback = true })).EnsureSuccessStatusCode();
        // Token Economy publishes no cross-provider equivalent for Opus 5.6 high.
        (await client.PostAsJsonAsync("/api/tasks", new
        {
            title = "New while conserving", watchPath = _watchPath,
            cliType = CliTypes.Claude, taskType = TaskTypes.Feature, thinkingLevel = "high",
        })).EnsureSuccessStatusCode();

        var created = scanner.FindJob("new-while-conserving", _watchPath);
        Assert.NotNull(created);
        Assert.Equal(CliTypes.Claude, created.CliType);
        Assert.Equal(ModelIds.ClaudeOpus56, created.Model);
        Assert.Equal("high", created.ThinkingLevel);
        Assert.Equal(pinBefore, File.ReadAllText(pinFile));
    }
    private readonly string _workspace;
    private readonly string _watchPath;
    private const string Project = "demo";

    public CreateTaskByProjectHandleTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "create-by-handle-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", Project);
        Directory.CreateDirectory(_watchPath);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void FindByShortCode_MatchesCaseInsensitively()
    {
        var registry = new ProjectRegistry(BuildConfig(), NullLogger<ProjectRegistry>.Instance);
        var record = registry.EnsureProjectForStorage(_watchPath, "Demo Project", "default");
        registry.SetShortCode(record.Id, "ASS");

        Assert.Equal(record.Id, registry.FindByShortCode("ASS")?.Id);
        Assert.Equal(record.Id, registry.FindByShortCode("ass")?.Id);
        Assert.Null(registry.FindByShortCode("NOPE"));
        Assert.Null(registry.FindByShortCode(""));
    }

    [Fact]
    public void CreateTask_ByShortCode_LandsInResolvedProject()
    {
        var (machine, scanner, mutations, registry) = Build();
        machine.EnsureStateFoldersAndMigrate();
        var record = registry.EnsureProjectForStorage(_watchPath, "Demo Project", "default");
        registry.SetShortCode(record.Id, "ASS");

        var id = mutations.CreateJob(new CreateTaskRequest { Title = "Handle Task", Project = "ASS" });

        Assert.Equal("handle-task", id);
        var info = scanner.FindJob("handle-task", _watchPath);
        Assert.NotNull(info);
        Assert.Equal(TaskStates.Backlog, info!.State);
    }

    [Fact]
    public void CreateTask_ByProjectId_LandsInResolvedProject()
    {
        var (machine, scanner, mutations, registry) = Build();
        machine.EnsureStateFoldersAndMigrate();
        var record = registry.EnsureProjectForStorage(_watchPath, "Demo Project", "default");

        var id = mutations.CreateJob(new CreateTaskRequest { Title = "Id Task", Project = record.Id });

        Assert.Equal("id-task", id);
        Assert.NotNull(scanner.FindJob("id-task", _watchPath));
    }

    [Fact]
    public void CreateTask_HonorsExplicitTargetStateBeyondIntakeLanes()
    {
        var (machine, scanner, mutations, registry) = Build();
        machine.EnsureStateFoldersAndMigrate();
        var record = registry.EnsureProjectForStorage(_watchPath, "Demo Project", "default");

        var id = mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Operator Review Task",
            Project = record.Id,
            TargetState = TaskStates.HumanReview,
        });

        Assert.Equal("operator-review-task", id);
        var info = scanner.FindJob(id!, _watchPath);
        Assert.NotNull(info);
        Assert.Equal(TaskStates.HumanReview, info!.State);
    }

    [Fact]
    public async Task CreateTaskEndpoint_RejectsDirectHumanReviewForCodeDelivery()
    {
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                    }));
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        var response = await client.PostAsJsonAsync("/api/tasks", new
        {
            title = "Operator Review Through API",
            watchPath = _watchPath,
            targetState = TaskStates.HumanReview,
        });

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs(),
            task => task.Title == "Operator Review Through API");
    }

    [Fact]
    public async Task CreateTaskEndpoint_IgnoresDeprecatedEpicIdAndRejectsRetiredKind()
    {
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _workspace,
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _watchPath,
                    }));
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        var response = await client.PostAsJsonAsync("/api/tasks", new
        {
            title = "Legacy parent field",
            watchPath = _watchPath,
            epicId = "old-parent",
        });

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("true", Assert.Single(response.Headers.GetValues("Deprecation")));
        Assert.Contains("epicId", Assert.Single(response.Headers.GetValues("Warning")));
        var task = Assert.Single(factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs(),
            item => item.Title == "Legacy parent field");
        Assert.DoesNotContain("epicId", System.Text.Json.JsonSerializer.Serialize(task));

        var rejected = await client.PostAsJsonAsync("/api/tasks", new
        {
            title = "Retired container",
            watchPath = _watchPath,
            kind = "epic",
        });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public void CreateTask_ProjectHandle_TakesPrecedenceOverWatchPath()
    {
        var (machine, scanner, mutations, registry) = Build();
        machine.EnsureStateFoldersAndMigrate();
        var record = registry.EnsureProjectForStorage(_watchPath, "Demo Project", "default");
        registry.SetShortCode(record.Id, "ASS");

        // WatchPath points at a bogus directory; the Project handle must win.
        var id = mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Precedence Task",
            Project = "ASS",
            WatchPath = Path.Combine(_workspace, "does-not-exist"),
        });

        Assert.Equal("precedence-task", id);
        Assert.NotNull(scanner.FindJob("precedence-task", _watchPath));
    }

    [Fact]
    public void CreateTask_ByRawWatchPath_StillWorksForLegacyCallers()
    {
        var (machine, scanner, mutations, _) = Build();
        machine.EnsureStateFoldersAndMigrate();

        var id = mutations.CreateJob(new CreateTaskRequest { Title = "Legacy Task", WatchPath = _watchPath });

        Assert.Equal("legacy-task", id);
        Assert.NotNull(scanner.FindJob("legacy-task", _watchPath));
    }

    private (TaskStateMachine machine, TaskScannerService scanner, TaskMutationService mutations, ProjectRegistry registry) Build()
    {
        var config = BuildConfig();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var laneMutex = new LaneMutexRegistry(NullLogger<LaneMutexRegistry>.Instance);
        var machine = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance, laneMutex);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            registry,
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance,
            timeline: null,
            laneMutex: laneMutex);
        return (machine, scanner, mutations, registry);
    }

    [Fact]
    public async Task Decision_cost_reads_two_card_timelines_and_charges_a_created_consequence()
    {
        using var ledger = new DecisionLedger();
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.AddHttpClient(TaskServerPlaneProxy.ModelCallLedgerClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => ledger);
            });
            builder.ConfigureAppConfiguration((_, settings) => settings.AddConfiguration(BuildConfig())
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["InstallationTeamMembers:ModelCallLedgerUrl"] = "https://ledger.test/",
                }));
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var services = factory.Services;
        var registry = services.GetRequiredService<ProjectRegistry>();
        var project = registry.EnsureProjectForStorage(_watchPath, Project, DefaultClientIdentity.Id);
        registry.SetShortCode(project.Id, "DEMO");
        services.GetRequiredService<TaskStateMachine>().EnsureStateFoldersAndMigrate();
        var first = await Create("First held card");
        var second = await Create("Second held card");
        var existing = services.GetRequiredService<StudioDecisionStore>();
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var id = existing.Create("cost-fixture", project.Id, "Release both cards?", [],
            new StudioDecisionPlaces { CardKeys = [first.Key!, second.Key!] },
            new("hold", now, StudioDecisionStatuses.Open, null, null, []))!;
        var consequence = await Create("Triggered card", id.ToLowerInvariant());
        var timeline = services.GetRequiredService<TimelineLog>();
        Hold(first, TimeSpan.FromMinutes(3));
        Hold(second, TimeSpan.FromMinutes(5));

        var result = (await client.GetFromJsonAsync<StudioDecisionCost>($"/api/decision-records/{id}/cost"))!;
        Assert.True(result.LedgerAvailable);
        Assert.Equal(2, result.Waiting.AffectedCards);
        Assert.Equal(480_000, result.Waiting.TotalMilliseconds);
        Assert.Equal(180_000, result.Waiting.Cards.Single(card => card.Card == first.Key).Milliseconds);
        Assert.Equal(300_000, result.Waiting.Cards.Single(card => card.Card == second.Key).Milliseconds);
        Assert.All(result.Waiting.Cards, card => Assert.False(card.Held));
        var item = Assert.Single(result.Consequences.Items);
        Assert.Equal(consequence.Key, item.Id);
        Assert.Equal($"#/tasks/{consequence.Key}", item.Link);
        Assert.Equal(consequence.Key, Assert.Single(ledger.Request!.Targets).Card);
        Assert.Equal(250, result.Consequences.Total.Tokens);
        Assert.Equal(0.01m, item.Usage.ListUsd);
        using var missing = await client.PostAsJsonAsync("/api/tasks", new
        {
            title = "Invalid consequence", project = "DEMO", triggeredBy = "DEC-DEMO-999",
        });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        async Task<TaskInfo> Create(string title, string? triggeredBy = null)
        {
            using var response = await client.PostAsJsonAsync("/api/tasks", new { title, project = "DEMO", triggeredBy });
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return Assert.IsType<TaskInfo>(services.GetRequiredService<TaskScannerService>()
                .FindJob(body.GetProperty("id").GetString()!, _watchPath));
        }

        void Hold(TaskInfo card, TimeSpan duration)
        {
            var details = new Dictionary<string, string> { ["decisionId"] = id };
            timeline.Append(card.FolderPath, new TimelineEvent
            {
                Kind = TimelineEventKinds.BriefCheckFindings, Ts = now - duration, Details = details,
            });
            timeline.Append(card.FolderPath, new TimelineEvent
            {
                Kind = TimelineEventKinds.BriefCheckReleased, Ts = now, Details = details,
            });
        }
    }

    private sealed class DecisionLedger : HttpMessageHandler
    {
        internal DecisionCostLedgerRequest? Request { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/api/v1/model-calls/decision-cost", request.RequestUri!.AbsolutePath);
            Request = await request.Content!.ReadFromJsonAsync<DecisionCostLedgerRequest>(ct);
            var target = Assert.Single(Request!.Targets);
            var usage = new ModelCallTotals(1, 250, 0, 0, 200, 0, 50, 1, 0, 0, 0.01m);
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new DecisionCostLedgerResult([], [new("card:" + target.Id, usage)], usage)),
            };
        }
    }

    private IConfiguration BuildConfig() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            })
            .Build();
}
