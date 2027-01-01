using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

public sealed class ProjectBasicsEndpointsTests
{
    [Fact]
    public async Task PutAutoPushStrategy_defaults_an_omitted_strategy_and_rejects_null()
    {
        var root = TempPath("auto-push-default");
        Directory.CreateDirectory(root);
        try
        {
            await using var factory = BuildFactory(root);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Auto Push Project", "APP");
            var path = $"/api/projects/{Uri.EscapeDataString(project.DisplayName)}/auto-push-strategy";
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            settings.SetAutoPushStrategy(project.DisplayName, AutoPushStrategies.Never);

            using var refused = await client.PutAsJsonAsync(path, new { strategy = (string?)null });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal(AutoPushStrategies.Never, settings.Get(project.DisplayName).AutoPushStrategy);

            using var accepted = await client.PutAsJsonAsync(path, new { });
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            Assert.Equal(AutoPushStrategies.AlwaysImmediate, settings.Get(project.DisplayName).AutoPushStrategy);
        }
        finally { DeleteBestEffort(root); }
    }

    [Fact]
    public async Task PutPipelineStep_keeps_the_route_and_writes_a_consumer_override()
    {
        var root = TempPath("pipeline-step-consumer-override");
        Directory.CreateDirectory(root);
        try
        {
            await using var factory = BuildFactory(root);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Consumer Override Project", "COP");
            factory.Services.GetRequiredService<V1ReviewExecutorRegistry>().Register("review", new(
                "review", "host-review", "instance-review", "1.0.0", Contract.TaskServerProtocol.Current,
                [Contract.ReviewCapabilities.ReviewExecutor]));
            var response = await client.PutAsJsonAsync(
                $"/api/projects/{Uri.EscapeDataString(project.DisplayName)}/pipeline-step",
                new SetPipelineStepRequest
                {
                    StepId = "aspect-code-quality", PipelineType = PipelineTypes.Bug,
                    CliType = "claude", Model = "claude-opus-5", PinMode = "hard",
                });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var settingsService = factory.Services.GetRequiredService<ProjectSettingsService>();
            var settings = settingsService.Get(project.DisplayName);
            var overrideRoute = settings.ModelSelectionOverrides!["review-aspect"]
                .ByPipelineType![PipelineTypes.Bug].ByStep!["aspect-code-quality"];
            Assert.Equal("claude-opus-5", overrideRoute.Primary?.Model);
            Assert.Equal("hard", overrideRoute.PinMode);
            Assert.Equal("claude-opus-5", PipelineTypeSettings.ForType(settings, PipelineTypes.Bug)!
                .PipelineSteps!["aspect-code-quality"].Model);
            Assert.Equal("hard", PipelineTypeSettings.ForType(settings, PipelineTypes.Bug)!
                .PipelineSteps!["aspect-code-quality"].PinMode);
            settingsService.SetModelSelectionOverride(project.DisplayName, "review-aspect",
                new ModelSelectionOverride
                {
                    Primary = new AgentStudio.TaskServer.Contracts.SelectionRoute("claude", "claude-opus-5", "high"),
                });
            var catalogue = await client.GetAsync(
                $"/api/projects/pipeline-catalogue?projectName={Uri.EscapeDataString(project.DisplayName)}&pipelineType=bug");
            Assert.Equal(HttpStatusCode.OK, catalogue.StatusCode);
            using var catalogueBody = JsonDocument.Parse(await catalogue.Content.ReadAsStringAsync());
            var codeQuality = catalogueBody.RootElement.GetProperty("steps").EnumerateArray()
                .Single(step => step.GetProperty("id").GetString() == "aspect-code-quality");
            Assert.True(codeQuality.GetProperty("overridesWorkspace").GetBoolean());
            var requirementFit = catalogueBody.RootElement.GetProperty("steps").EnumerateArray()
                .Single(step => step.GetProperty("id").GetString() == "aspect-requirement-fit");
            Assert.True(requirementFit.GetProperty("overridesWorkspace").GetBoolean());
        }
        finally { DeleteBestEffort(root); }
    }

    [Theory]
    [InlineData("aspect-visual-review")]
    [InlineData("post-ui-visual-verdict")]
    public async Task PutPipelineStep_UsesEligibleHostsModelProbes(string stepId)
    {
        var root = TempPath("pipeline-step-host-model");
        Directory.CreateDirectory(root);
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
            await using var fixture = BuildFactory(root);
            await using var factory = fixture.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock)));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Model Probe Project", "MPP");
            var registry = factory.Services.GetRequiredService<V1ReviewExecutorRegistry>();
            var path = $"/api/projects/{Uri.EscapeDataString(project.DisplayName)}/pipeline-step";
            var request = new SetPipelineStepRequest
            {
                StepId = stepId, PipelineType = PipelineTypes.Bug,
                CliType = "claude", Model = "claude-sonnet-5-5", ThinkingLevel = "medium",
            };
            Advertise("coding", Contract.CapabilityProtocol.CodingExecutor, "ready", 1);

            using var noHosts = await client.PutAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.BadRequest, noHosts.StatusCode);
            Assert.Contains("No eligible execution hosts", await noHosts.Content.ReadAsStringAsync());
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            Assert.Null(PipelineTypeSettings.ForType(settings.Get(project.DisplayName), PipelineTypes.Bug)?.PipelineSteps?
                .GetValueOrDefault(stepId));

            Advertise("review-a", Contract.CapabilityProtocol.ReviewExecutor, "unavailable", 1);

            using var refused = await client.PutAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var message = await refused.Content.ReadAsStringAsync();
            Assert.Contains("host-review-a", message);
            Assert.Contains("claude-haiku-5-5", message);
            Assert.DoesNotContain("host-coding", message);
            Assert.Null(PipelineTypeSettings.ForType(settings.Get(project.DisplayName), PipelineTypes.Bug)?.PipelineSteps?
                .GetValueOrDefault(stepId));

            registry.Register("review-b", new("review-b", "host-review-b", "instance-review-b", "1.0.0",
                Contract.TaskServerProtocol.Current, [Contract.ReviewCapabilities.ReviewExecutor, Contract.ReviewCapabilities.VisionReview]));
            using var warning = await client.PutAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.OK, warning.StatusCode);
            Assert.Contains("is unknown on", await warning.Content.ReadAsStringAsync());

            Advertise("review-b", Contract.CapabilityProtocol.ReviewExecutor, "ready", 2);
            using var accepted = await client.PutAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            using var acceptedBody = JsonDocument.Parse(await accepted.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, acceptedBody.RootElement.GetProperty("modelAcceptanceWarning").ValueKind);
            Assert.Equal("medium", PipelineTypeSettings.ForType(settings.Get(project.DisplayName), PipelineTypes.Bug)!
                .PipelineSteps![stepId].ThinkingLevel);

            var inventory = await client.GetFromJsonAsync<Contract.HostModelAcceptanceDto[]>(
                "/api/host-model-acceptance?provider=claude&model=claude-sonnet-5-5");
            Assert.Contains(inventory!, host => host.RunnerId == "review-a"
                && host.Models.Any(probe => probe is { Model: "claude-sonnet-5-5", Status: "unavailable" }));
            Assert.Contains(inventory!, host => host.RunnerId == "review-b"
                && host.Models.Any(probe => probe is { Model: "claude-sonnet-5-5", Status: "ready" }));

            void Advertise(string runner, string role, string status, long generation)
            {
                var registrationRole = role == Contract.CapabilityProtocol.CodingExecutor
                    ? Contract.ReviewCapabilities.CodingExecutor : Contract.ReviewCapabilities.ReviewExecutor;
                var keys = new[] { registrationRole, Contract.ReviewCapabilities.VisionReview };
                if (generation == 1)
                    registry.Register(runner, new(runner, $"host-{runner}", $"instance-{runner}", "1.0.0",
                        Contract.TaskServerProtocol.Current, keys));
                registry.AdvertiseCapabilities(runner, new(runner, $"instance-{runner}",
                    Contract.CapabilityProtocol.CurrentSchemaVersion, clock.GetUtcNow().UtcDateTime, 300, generation,
                    [
                        new(role, "executor", "ready"),
                        new(Contract.ReviewCapabilities.VisionReview, "review", "ready"),
                        new(Contract.CapabilityProtocol.ModelAcceptance("claude", "claude-haiku-5-5"), "model-acceptance", "ready"),
                        new(Contract.CapabilityProtocol.ModelAcceptance("claude", "claude-sonnet-5-5"), "model-acceptance", status),
                    ]));
            }
        }
        finally { DeleteBestEffort(root); }
    }

    [Fact]
    public async Task Standalone_blocker_read_reports_failure_and_replan_uses_the_default_after_clearing_the_override()
    {
        var root = TempPath("standalone-blocked-review");
        Directory.CreateDirectory(root);
        try
        {
            const string origin = "http://task-server.test";
            const string projectName = "Blocked Review Project";
            var watchPath = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var authority = new BlockedReviewAuthority();
            await using var fixture = new TestHostFactory();
            await using var factory = fixture.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = root,
                    ["Logging:BackendFile:LogDirectory"] = Path.Combine(root, "logs"),
                    ["WatchPaths:0:Name"] = projectName,
                    ["WatchPaths:0:Path"] = watchPath,
                    ["WatchPaths:0:RootPath"] = watchPath,
                    ["TaskServer:BaseUrl"] = origin,
                    [ReviewAspectModelPolicy.CliSetting] = "codex",
                    [ReviewAspectModelPolicy.ModelSetting] = PipelineStepModelDefaults.QualityModel,
                }));
                builder.ConfigureTestServices(services =>
                {
                    TestHostFactory.RemoveBackgroundHostedServices(services);
                    services.AddHttpClient(TaskServerPlaneProxy.ClientName, client => client.BaseAddress = new Uri(origin))
                        .ConfigurePrimaryHttpMessageHandler(() => authority);
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            using var legacyTasks = await client.GetAsync("/api/tasks/grouped");
            Assert.Equal(HttpStatusCode.NotFound, legacyTasks.StatusCode);
            var path = $"/api/projects/{Uri.EscapeDataString(projectName)}";
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            settings.SetPipelineStep(projectName, PipelineTypes.Bug, BlockedReviewAuthority.StepId,
                new PipelineStepSetting { CliType = "claude", Model = "claude-sonnet-5-5" }, synchronizeModelRoute: true);
            using var cleared = await client.PutAsJsonAsync($"{path}/pipeline-step", new SetPipelineStepRequest
            {
                StepId = BlockedReviewAuthority.StepId, PipelineType = PipelineTypes.Bug,
            });
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);

            var blockersPath = $"{path}/review-capability-blockers";
            using var failed = await client.GetAsync(blockersPath);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.Equal("review-authority-unavailable", (await failed.Content.ReadFromJsonAsync<Contract.ApiError>())?.Code);

            authority.Available = true;
            var blocker = Assert.Single((await client.GetFromJsonAsync<Contract.ReviewCapabilityBlockerDto[]>(blockersPath))!);
            using var replanned = await client.PostAsJsonAsync($"{blockersPath}/{blocker.AttemptId}/replan", new { });
            Assert.Equal(HttpStatusCode.OK, replanned.StatusCode);
            var command = Assert.Single(authority.Replan?.Plan?.Commands ?? []);
            Assert.Equal(BlockedReviewAuthority.StepId, command.StepId);
            Assert.Equal("codex", command.CliType);
            Assert.Equal(PipelineStepModelDefaults.QualityModel, command.Model);
            Assert.Equal(PipelineStepModelDefaults.QualityThinkingLevel, command.ThinkingLevel);
        }
        finally { DeleteBestEffort(root); }
    }

    private sealed class BlockedReviewAuthority : HttpMessageHandler
    {
        public const string StepId = "aspect-visual-review";
        public bool Available { get; set; }
        public Contract.ReplanBlockedReviewRequest? Replan { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string attemptId = "review-blocked";
            const string subjectId = "subject-blocked";
            const string model = "claude-sonnet-5-5";
            var at = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/review-capability-blockers", StringComparison.Ordinal))
                return Available ? Ok(new[] { new Contract.ReviewCapabilityBlockerDto(attemptId, "BRP-1", at,
                    [Contract.CapabilityProtocol.ModelAcceptance("claude", model)], "Missing model", PipelineTypes.Bug) })
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (path == $"/api/v1/reviews/attempts/{attemptId}")
                return Ok(new Contract.ReviewAttemptDto(attemptId, subjectId, "task", 1, "queued", null, null, 0, at, null, null, null, null));
            if (path == $"/api/v1/reviews/subjects/{subjectId}")
                return Ok(new Contract.ReviewSubjectDto(subjectId, "task", "run", "repository", null, new string('a', 40),
                    null, null, null, null, "policy", new Contract.ReviewPlanDto(
                        [new(StepId, "visual-review", "claude", [], ExecutionKind: Contract.ReviewCommandKinds.AgentAspect,
                            CliType: "claude", Model: model)], ["visual-review"]), at));
            if (path.EndsWith($"/review-capability-blockers/{attemptId}/replan", StringComparison.Ordinal)
                && request.Method == HttpMethod.Post)
            {
                Replan = await request.Content!.ReadFromJsonAsync<Contract.ReplanBlockedReviewRequest>(ct);
                return Ok(new { attemptId = "review-replacement" });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Ok<T>(T payload) => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
    }

    [Fact]
    public async Task PutPipelineStep_RefusesAModelThatDoesNotBelongToTheStepCli()
    {
        var taskRepository = TempPath("pipeline-step-model-pair");
        Directory.CreateDirectory(taskRepository);
        try
        {
            await using var factory = BuildFactory(taskRepository);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Model Pair Project", "MPP");

            var response = await client.PutAsJsonAsync(
                $"/api/projects/{Uri.EscapeDataString(project.DisplayName)}/pipeline-step",
                new SetPipelineStepRequest
                {
                    StepId = "aspect-code-quality",
                    CliType = "claude",
                    Model = "gpt-5.5",
                });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("pipelineSteps.aspect-code-quality.model", await response.Content.ReadAsStringAsync());
            var steps = PipelineTypeSettings.ForType(
                factory.Services.GetRequiredService<ProjectSettingsService>().Get(project.DisplayName),
                PipelineTypes.Task)?.PipelineSteps;
            Assert.True(steps is null || !steps.ContainsKey("aspect-code-quality"));
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }

    [Theory]
    [InlineData("prompt-enrichment")]
    [InlineData(PipelineCatalogue.PromptEnrichmentStepId)]
    public async Task PutPipelineStep_AcceptsEnrichmentBlocksForBareAndFullStepIds(string requestedStepId)
    {
        var taskRepository = TempPath("pipeline-enrichment-step");
        Directory.CreateDirectory(taskRepository);
        try
        {
            await using var factory = BuildFactory(taskRepository);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Enrichment Step Project", "ESP");

            var response = await client.PutAsJsonAsync(
                $"/api/projects/{Uri.EscapeDataString(project.DisplayName)}/pipeline-step",
                new SetPipelineStepRequest
                {
                    StepId = requestedStepId,
                    EnrichmentBlockIds = ["task-state-api-first"],
                });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(PipelineCatalogue.PromptEnrichmentStepId,
                body.RootElement.GetProperty("stepId").GetString());
            var steps = PipelineTypeSettings.ForType(
                factory.Services.GetRequiredService<ProjectSettingsService>().Get(project.DisplayName),
                PipelineTypes.Task)!.PipelineSteps!;
            Assert.Equal(["task-state-api-first"],
                steps[PipelineCatalogue.PromptEnrichmentStepId].EnrichmentBlockIds);
            Assert.DoesNotContain("prompt-enrichment", steps.Keys);
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PutProject_UpdatesIdleLocalRunner(bool rename)
    {
        var root = TempPath("live-idle-project-basics");
        var repo = Path.Combine(root, "checkout");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var next = Directory.CreateDirectory(Path.Combine(repo, "next")).FullName;
        try
        {
            await using var factory = BuildFactory(root);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Live idle project", "LIP");
            var bootedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            factory.Services.GetRequiredService<OrchestratorSessionStore>().Write(project.StorageLocation,
                new OrchestratorSession("test-session", "test-model", bootedAt, "", "", 0, 0, 0, 0, 1, bootedAt, null));
            var initial = await client.PutAsJsonAsync($"/api/projects/{project.Id}", new { repositoryPath = repo, rootPath = repo });
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);

            var service = factory.Services.GetRequiredService<TaskRunnerService>();
            var scanner = factory.Services.GetRequiredService<TaskScannerService>();
            Assert.True(service.EnsureRunner(scanner.GetWatchPaths().Single(e => e.Name == project.DisplayName)));
            var runner = Assert.Single(LocalRunners(service));
            var changed = await client.PutAsJsonAsync($"/api/projects/{project.Id}", new
            {
                displayName = rename ? "Renamed idle project" : project.DisplayName,
                rootPath = rename ? repo : next,
            });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            var updated = (await changed.Content.ReadFromJsonAsync<ProjectSummary>())!;
            Assert.Empty(updated.ConfigurationAppliesAfterJobIds);
            await WaitForRunnerAsync(() => runner.Entry.Name == updated.DisplayName && runner.Entry.RootPath == updated.RootPath);
            Assert.True(service.EnsureRunner(scanner.GetWatchPaths().Single(e => e.Name == updated.DisplayName)));
            Assert.Same(runner, Assert.Single(LocalRunners(service)));
            Assert.Equal(rename ? "Renamed idle project" : project.DisplayName, runner.Entry.Name);
            Assert.Equal(rename ? repo : next, runner.Entry.RootPath);
        }
        finally { DeleteBestEffort(root); }
    }

    [Trait("Category", "MachineBound")]
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task PutProject_UpdatesExistingLocalRunner(bool rename, bool duringRun, bool changeCheckout)
    {
        var root = TempPath("live-project-basics");
        var repo = Path.Combine(root, "checkout");
        await InitializeCheckoutAsync(repo);
        var next = Directory.CreateDirectory(Path.Combine(repo, "next")).FullName;
        var nextRepository = changeCheckout ? Path.Combine(root, "next-checkout") : repo;
        if (changeCheckout) await InitializeCheckoutAsync(nextRepository);
        var nextWorkingDirectory = rename ? repo : changeCheckout ? nextRepository : next;
        var runnerLog = new CapturingLogger<TaskRunnerService>();
        var launches = new List<(string Job, string Cwd)>();
        var finishedConfigurations = new System.Collections.Concurrent.ConcurrentQueue<WatchPathEntry>();
        ProjectRunner? observedRunner = null;
        var cli = new ProjectRunnerPickupAtomicityTests.ImmediateFinishCliService(
            finishImmediately: false, finishedStatus: RunStatuses.Completed,
            onUsage: () => { if (observedRunner is not null) finishedConfigurations.Enqueue(observedRunner.Entry); })
        {
            OnLaunch = (job, cwd) => launches.Add((job, cwd))
        };
        try
        {
            await using var baseFactory = BuildFactory(root);
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Runner:Role"] = "orchestrator" }));
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton(new CliRouter(cli));
                    // Use the fake CLI with the ordinary local pickup path.
                    services.AddSingleton(sp => new TaskRunnerService(
                        sp.GetRequiredService<IConfiguration>(), runnerLog,
                        sp.GetRequiredService<TaskScannerService>(), sp.GetRequiredService<TaskStateMachine>(),
                        sp.GetRequiredService<TaskMutationService>(), sp.GetRequiredService<TaskSessionLog>(),
                        sp.GetRequiredService<CliRouter>(), new ContextUsageParser(),
                        sp.GetRequiredService<SummaryGenerationService>(), sp.GetRequiredService<RuntimePromptService>(),
                        sp.GetRequiredService<TaskTransitionService>(), sp.GetRequiredService<ProjectSettingsService>(),
                        sp.GetRequiredService<QuotaService>(), sp.GetRequiredService<CliQuotaCapsService>(),
                        sp.GetRequiredService<OrchestratorChatLog>(), sp.GetRequiredService<OrchestratorLog>(),
                        sp.GetRequiredService<OrchestratorRunner>(), sp.GetRequiredService<OrchestratorSessionStore>(),
                        sp.GetRequiredService<GlobalOrchestratorBootstrap>(), sp.GetRequiredService<GitService>(),
                        sp.GetRequiredService<PickupFailureLog>(), sp.GetRequiredService<CrossSlugInfraCircuitBreaker>(),
                        sp.GetRequiredService<AgentStudio.TaskAccess.ITaskAccess>(),
                        projectRegistry: sp.GetRequiredService<ProjectRegistry>(),
                        localCodingAdmission: AllowLocalCodingForTests.Instance,
                        quotaAdmission: new QuotaAdmissionService(new ProjectRunnerPickupAtomicityTests.FloorInspectingSelection())));
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Live project", "LIV");
            var bootedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            factory.Services.GetRequiredService<OrchestratorSessionStore>().Write(project.StorageLocation,
                new OrchestratorSession("test-session", "test-model", bootedAt, "", "", 0, 0, 0, 0, 1, bootedAt, null));
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            settings.SetExecutionRunner(project.DisplayName, null, remoteExecutionEnabled: false);
            var initial = await client.PutAsJsonAsync($"/api/projects/{project.Id}", new
            {
                repositoryPath = repo,
                rootPath = repo,
            });
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);

            var service = factory.Services.GetRequiredService<TaskRunnerService>();
            var scanner = factory.Services.GetRequiredService<TaskScannerService>();
            Assert.True(service.EnsureRunner(scanner.GetWatchPaths().Single(e => e.Name == project.DisplayName)));
            var runner = Assert.Single(LocalRunners(service));
            observedRunner = runner;
            var nonGit = Directory.CreateDirectory(Path.Combine(root, "unrelated")).FullName;
            foreach (var invalid in new[] { nonGit, Path.Combine(root, "missing") })
            {
                foreach (var field in new[] { "repositoryPath", "rootPath" })
                {
                    var rejected = await client.PutAsJsonAsync($"/api/projects/{project.Id}",
                        new Dictionary<string, string> { [field] = invalid });
                    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                    Assert.Contains(invalid == nonGit ? "git checkout" : "does not exist",
                        await rejected.Content.ReadAsStringAsync());
                    Assert.Equal(repo, runner.Entry.RootPath);
                    Assert.Equal(repo, runner.Entry.RepositoryPath);
                    var stillSaved = await client.GetFromJsonAsync<ProjectRecord>($"/api/projects/{project.Id}");
                    Assert.Equal(repo, stillSaved!.RepositoryPath);
                    Assert.Equal(repo, stillSaved.RootPath);
                }
            }
            Assert.True(service.SetMode(project.DisplayName, "auto-continuous"));

            void WriteReady(string id)
            {
                var created = factory.Services.GetRequiredService<TaskMutationService>().CreateJob(new CreateTaskRequest
                {
                    Id = id, Title = id, Project = project.Id, WatchPath = project.StorageLocation,
                    PromptMarkdown = "Investigate the working directory.", TargetState = TaskStates.Ready,
                    CliType = CliTypes.Claude, Mode = TaskModes.Planning, CreationSource = TimelineActors.Orchestrator,
                    Model = "claude-haiku-4-5", ModelExplicit = false,
                });
                Assert.NotNull(created);
                scanner.InvalidateCache();
            }

            string PickupDiagnostic() => JsonSerializer.Serialize(runner.GetStatus()) + "\n"
                + string.Join("\n", runnerLog.Entries.Select(entry => string.Join(" ", entry.Select(pair => $"{pair.Key}={pair.Value}"))));

            try
            {
                if (duringRun)
                {
                    WriteReady("first");
                    await runner.TickAsync(CancellationToken.None);
                    Assert.True(launches.Count == 1, PickupDiagnostic());
                    Assert.Equal(("first", repo), launches[0]);
                    Assert.Equal(1, runner.ActiveRunCount);
                }

                WriteReady("second");
                Assert.Equal(project.DisplayName, scanner.FindJob("second", project.StorageLocation)!.ProjectName);
                var changed = await client.PutAsJsonAsync($"/api/projects/{project.Id}", new
                {
                    displayName = rename ? "Renamed project" : project.DisplayName,
                    repositoryPath = nextRepository,
                    rootPath = nextWorkingDirectory,
                });
                Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
                var updated = (await changed.Content.ReadFromJsonAsync<ProjectSummary>())!;
                Assert.Same(runner, Assert.Single(LocalRunners(service)));
                // Repeated activation is idempotent while the old card is draining.
                Assert.True(service.EnsureRunner(scanner.GetWatchPaths().Single(e => e.Name == updated.DisplayName)));
                Assert.Same(runner, Assert.Single(LocalRunners(service)));
                Assert.Single(service.GetStatus().Projects);
                Assert.Contains(updated.DisplayName, service.GetStatus().Projects.Keys);

                if (duringRun)
                {
                    Assert.Equal(["first"], updated.ConfigurationAppliesAfterJobIds);
                    Assert.Equal(project.DisplayName, runner.Entry.Name);
                    Assert.Equal(repo, runner.Entry.RootPath);
                    Assert.Equal(repo, runner.Entry.RepositoryPath);
                    await runner.TickAsync(CancellationToken.None);
                    Assert.Single(launches);
                    cli.CompleteHeldRun();
                    await WaitForRunnerAsync(() => runner.ActiveRunCount == 0
                        && runner.Entry.Name == updated.DisplayName && runner.Entry.RootPath == updated.RootPath);
                    Assert.Contains(finishedConfigurations, entry => entry.Name == project.DisplayName && entry.RootPath == repo);
                }
                else
                {
                    Assert.Empty(updated.ConfigurationAppliesAfterJobIds);
                }
                Assert.Equal(updated.DisplayName, runner.Entry.Name);
                Assert.Equal(nextWorkingDirectory, runner.Entry.RootPath);
                Assert.Equal(nextRepository, runner.Entry.RepositoryPath);
                await runner.TickAsync(CancellationToken.None);
                Assert.True(launches.Count == (duringRun ? 2 : 1), PickupDiagnostic());
                Assert.Equal(("second", nextWorkingDirectory), launches.Last());
                Assert.Same(runner, Assert.Single(LocalRunners(service)));
                cli.CompleteHeldRun();
                await WaitForRunnerAsync(() => runner.ActiveRunCount == 0);
            }
            finally
            {
                if (cli.HasHeldRun)
                {
                    cli.CompleteHeldRun();
                    await WaitForRunnerAsync(() => runner.ActiveRunCount == 0);
                }
            }
        }
        finally { DeleteBestEffort(root); }
    }

    private static async Task InitializeCheckoutAsync(string path)
    {
        Directory.CreateDirectory(path);
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = path,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("init");
        start.ArgumentList.Add("-q");
        using (var git = System.Diagnostics.Process.Start(start)!)
        {
            await git.WaitForExitAsync();
            Assert.Equal(0, git.ExitCode);
        }
        start.ArgumentList.Clear();
        foreach (var argument in new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "--allow-empty", "-m", "seed" })
            start.ArgumentList.Add(argument);
        using (var git = System.Diagnostics.Process.Start(start)!)
        {
            await git.WaitForExitAsync();
            Assert.Equal(0, git.ExitCode);
        }
    }

    private static async Task WaitForRunnerAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition()) await Task.Delay(20, deadline.Token);
    }

    private static IReadOnlyCollection<ProjectRunner> LocalRunners(TaskRunnerService service)
    {
        var field = typeof(TaskRunnerService).GetField("_runners",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((System.Collections.Concurrent.ConcurrentDictionary<string, ProjectRunner>)field.GetValue(service)!).Values.ToArray();
    }

    [Fact]
    public async Task PutProject_UpdatesAndPersistsAllOnboardingBasics_WithoutMovingTaskStorage()
    {
        var taskRepository = TempPath("project-basics-store");
        var productRepository = TempPath("project-basics-repo");
        Directory.CreateDirectory(taskRepository);
        Directory.CreateDirectory(Path.Combine(productRepository, ".git"));
        Directory.CreateDirectory(Path.Combine(productRepository, "src"));
        try
        {
            await using var factory = BuildFactory(taskRepository);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

            var createdResponse = await client.PostAsJsonAsync("/api/projects", new
            {
                displayName = "Before Edit",
                shortCode = "BEF",
                workspaceId = DefaultWorkspace.Id,
            });
            Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
            var created = (await createdResponse.Content.ReadFromJsonAsync<ProjectSummary>())!;
            var stableStorage = created.StorageLocation;

            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            var clients = factory.Services.GetRequiredService<ClientIdentityStore>();
            var oldRunner = clients.Register(new RegisterClientRequest
            {
                DisplayName = "runner-old",
                Kind = ClientIdentityKinds.Service,
            });
            var newRunner = clients.Register(new RegisterClientRequest
            {
                DisplayName = "runner-new",
                Kind = ClientIdentityKinds.Service,
            });
            settings.SetAutoCommit(created.DisplayName, false);
            settings.SetExecutionRunner(created.DisplayName, oldRunner.Id, remoteExecutionEnabled: false);

            var updateResponse = await client.PutAsJsonAsync($"/api/projects/{created.Id}", new
            {
                displayName = "After Edit",
                shortCode = "aft",
                color = "#123456",
                repositoryPath = productRepository,
                rootPath = Path.Combine(productRepository, "src"),
                repositoryUrl = "https://example.test/org/product.git",
                cliDefault = "codex",
                modelDefault = "gpt-test",
                executionRunner = newRunner.Id,
            });

            Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
            var updated = (await updateResponse.Content.ReadFromJsonAsync<ProjectSummary>())!;
            Assert.Equal("After Edit", updated.DisplayName);
            Assert.Equal("AFT", updated.ShortCode);
            Assert.Equal("#123456", updated.Color);
            Assert.Equal(productRepository, updated.RepositoryPath);
            Assert.Equal(Path.Combine(productRepository, "src"), updated.RootPath);
            Assert.Equal("https://example.test/org/product.git", updated.RepositoryUrl);
            Assert.Equal("codex", updated.CliDefault);
            Assert.Equal("gpt-test", updated.ModelDefault);
            Assert.Equal(stableStorage, updated.StorageLocation);

            var settingsSnapshot = settings.GetAll();
            Assert.DoesNotContain("Before Edit", settingsSnapshot.Keys);
            Assert.False(settingsSnapshot["After Edit"].AutoCommit);
            Assert.Equal(newRunner.Id, settingsSnapshot["After Edit"].ExecutionRunner);
            Assert.True(settingsSnapshot["After Edit"].RemoteExecutionEnabled);

            var reloadedRegistry = new ProjectRegistry(
                BuildConfiguration(taskRepository), NullLogger<ProjectRegistry>.Instance);
            var persisted = reloadedRegistry.FindById(created.Id)!;
            Assert.Equal(stableStorage, persisted.StorageLocation);
            Assert.Equal(productRepository, persisted.RepositoryPath);
            Assert.Equal(Path.Combine(productRepository, "src"), persisted.RootPath);
            Assert.Equal("https://example.test/org/product.git",
                persisted.Urls.Single(url => url.Id == "repo").Url);

            var reloadedSettings = new ProjectSettingsService(
                NullLogger<ProjectSettingsService>.Instance, BuildConfiguration(taskRepository));
            Assert.False(reloadedSettings.Get("After Edit").AutoCommit);
            Assert.Equal(newRunner.Id, reloadedSettings.Get("After Edit").ExecutionRunner);
            Assert.DoesNotContain("Before Edit", reloadedSettings.GetAll().Keys);

            Assert.True(Directory.Exists(stableStorage));
            Assert.False(Directory.Exists(Path.Combine(productRepository, "tasks")));
            Assert.False(Directory.Exists(Path.Combine(productRepository, ".orchestrator", "jobs")));
        }
        finally
        {
            DeleteBestEffort(taskRepository);
            DeleteBestEffort(productRepository);
        }
    }

    [Fact]
    public async Task An_existing_path_survives_a_save_of_the_basics_and_the_api_still_accepts_one()
    {
        var taskRepository = TempPath("project-path-store");
        var checkout = TempPath("project-path-repo");
        var moved = TempPath("project-path-moved");
        Directory.CreateDirectory(taskRepository);
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        Directory.CreateDirectory(Path.Combine(checkout, "src"));
        Directory.CreateDirectory(Path.Combine(moved, ".git"));
        try
        {
            await using var factory = BuildFactory(taskRepository);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            using var createdResponse = await client.PostAsJsonAsync("/api/projects", new
            {
                displayName = "Own checkout", shortCode = "OWN", workspaceId = DefaultWorkspace.Id,
                repositoryPath = checkout, repositorySubfolder = "src",
            });
            Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
            var created = (await createdResponse.Content.ReadFromJsonAsync<ProjectSummary>())!;
            Assert.Equal((checkout, Path.Combine(checkout, "src"), "src"),
                (created.RepositoryPath, created.RootPath, created.RepositorySubfolder));

            // What the settings page sends: no path of any kind.
            using var basics = await client.PutAsJsonAsync($"/api/projects/{created.Id}",
                new { displayName = "Renamed", shortCode = "REN", workspaceId = DefaultWorkspace.Id, color = "#123456" });
            var saved = (await basics.Content.ReadFromJsonAsync<ProjectSummary>())!;
            Assert.Equal((checkout, Path.Combine(checkout, "src")), (saved.RepositoryPath, saved.RootPath));

            using var byApi = await client.PutAsJsonAsync($"/api/projects/{created.Id}", new { repositoryPath = moved, rootPath = moved });
            Assert.Equal(moved, (await byApi.Content.ReadFromJsonAsync<ProjectSummary>())!.RepositoryPath);
        }
        finally
        {
            foreach (var path in new[] { taskRepository, checkout, moved }) DeleteBestEffort(path);
        }
    }

    [Fact]
    public async Task PutProject_RejectsCollisionsAndInvalidLaterFields_WithoutPartialPersistence()
    {
        var taskRepository = TempPath("project-basics-atomic");
        Directory.CreateDirectory(taskRepository);
        try
        {
            await using var factory = BuildFactory(taskRepository);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

            var first = await CreateProject(client, "First Project", "FST");
            var second = await CreateProject(client, "Second Project", "SND");
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            var clients = factory.Services.GetRequiredService<ClientIdentityStore>();
            var originalRunner = clients.Register(new RegisterClientRequest
            {
                DisplayName = "runner-original",
                Kind = ClientIdentityKinds.Service,
            });
            var futureRunner = clients.Register(new RegisterClientRequest
            {
                DisplayName = "runner-must-not-persist",
                Kind = ClientIdentityKinds.Service,
            });
            settings.SetExecutionRunner(first.DisplayName, originalRunner.Id, remoteExecutionEnabled: true);

            var collision = await client.PutAsJsonAsync($"/api/projects/{first.Id}", new
            {
                displayName = "Must Not Persist",
                shortCode = second.ShortCode,
                executionRunner = futureRunner.Id,
            });
            Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);

            var displayNameCollision = await client.PutAsJsonAsync($"/api/projects/{first.Id}", new
            {
                displayName = "second project",
            });
            Assert.Equal(HttpStatusCode.Conflict, displayNameCollision.StatusCode);

            var invalidUrl = await client.PutAsJsonAsync($"/api/projects/{first.Id}", new
            {
                displayName = "Also Must Not Persist",
                repositoryUrl = "ftp://example.test/repo",
            });
            Assert.Equal(HttpStatusCode.BadRequest, invalidUrl.StatusCode);

            var invalidShortCode = await client.PutAsJsonAsync($"/api/projects/{first.Id}", new
            {
                shortCode = "1BAD",
            });
            Assert.Equal(HttpStatusCode.BadRequest, invalidShortCode.StatusCode);

            var current = await client.GetFromJsonAsync<ProjectRecord>($"/api/projects/{first.Id}");
            Assert.NotNull(current);
            Assert.Equal("First Project", current.DisplayName);
            Assert.Equal("FST", current.ShortCode);
            Assert.Equal(first.StorageLocation, current.StorageLocation);
            Assert.Equal(originalRunner.Id, settings.Get("First Project").ExecutionRunner);
            Assert.DoesNotContain("Must Not Persist", settings.GetAll().Keys);

            var persisted = new ProjectRegistry(
                BuildConfiguration(taskRepository), NullLogger<ProjectRegistry>.Instance)
                .FindById(first.Id)!;
            Assert.Equal("First Project", persisted.DisplayName);
            Assert.Equal("FST", persisted.ShortCode);
            Assert.Equal(first.StorageLocation, persisted.StorageLocation);
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }

    [Fact]
    public async Task PutProject_ValidatesRemoteRunnerAndNormalizesLocalToNull()
    {
        var taskRepository = TempPath("project-basics-runner");
        Directory.CreateDirectory(taskRepository);
        try
        {
            await using var factory = BuildFactory(taskRepository);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

            var created = await CreateProject(client, "Runner Project", "RUN");
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            var clients = factory.Services.GetRequiredService<ClientIdentityStore>();
            var runner = clients.Register(new RegisterClientRequest
            {
                DisplayName = "registered-project-runner",
                Kind = ClientIdentityKinds.Service,
            });

            var assign = await client.PutAsJsonAsync($"/api/projects/{created.Id}", new
            {
                executionRunner = runner.Id,
            });
            Assert.Equal(HttpStatusCode.OK, assign.StatusCode);
            Assert.Equal(runner.Id, settings.Get(created.DisplayName).ExecutionRunner);

            var rejectUnknown = await client.PutAsJsonAsync($"/api/projects/{created.Id}", new
            {
                displayName = "Must Not Rename",
                executionRunner = "missing-runner",
            });
            Assert.Equal(HttpStatusCode.BadRequest, rejectUnknown.StatusCode);
            Assert.Equal(created.DisplayName,
                (await client.GetFromJsonAsync<ProjectRecord>($"/api/projects/{created.Id}"))!.DisplayName);
            Assert.Equal(runner.Id, settings.Get(created.DisplayName).ExecutionRunner);

            var selectLocal = await client.PutAsJsonAsync($"/api/projects/{created.Id}", new
            {
                executionRunner = "local",
            });
            Assert.Equal(HttpStatusCode.OK, selectLocal.StatusCode);
            Assert.Null(settings.Get(created.DisplayName).ExecutionRunner);
            Assert.Null(new ProjectSettingsService(
                NullLogger<ProjectSettingsService>.Instance,
                BuildConfiguration(taskRepository)).Get(created.DisplayName).ExecutionRunner);
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }

    [Fact]
    public async Task PutProject_SettingsPersistFailure_RollsBackRegistryAndSettings()
    {
        var taskRepository = TempPath("project-basics-cross-store-rollback");
        Directory.CreateDirectory(taskRepository);
        var writer = new ControllableAtomicJsonFileWriter();
        try
        {
            await using var factory = BuildFactory(taskRepository, writer);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

            var created = await CreateProject(client, "Before Failed Rename", "BFR");
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            settings.SetAutoCommit(created.DisplayName, false);
            var clients = factory.Services.GetRequiredService<ClientIdentityStore>();
            var runner = clients.Register(new RegisterClientRequest
            {
                DisplayName = "rollback-test-runner",
                Kind = ClientIdentityKinds.Service,
            });
            var settingsPath = Path.Combine(taskRepository, "project-settings.json");
            writer.ShouldFail = (path, _) =>
                string.Equals(path, settingsPath, StringComparison.OrdinalIgnoreCase);

            var response = await client.PutAsJsonAsync($"/api/projects/{created.Id}", new
            {
                displayName = "After Failed Rename",
                executionRunner = runner.Id,
            });

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            var current = await client.GetFromJsonAsync<ProjectRecord>($"/api/projects/{created.Id}");
            Assert.NotNull(current);
            Assert.Equal(created.DisplayName, current.DisplayName);
            Assert.False(settings.Get(created.DisplayName).AutoCommit);
            Assert.DoesNotContain("After Failed Rename", settings.GetAll().Keys);

            var reloadedRegistry = new ProjectRegistry(
                BuildConfiguration(taskRepository), NullLogger<ProjectRegistry>.Instance);
            Assert.Equal(created.DisplayName, reloadedRegistry.FindById(created.Id)!.DisplayName);
            var reloadedSettings = new ProjectSettingsService(
                NullLogger<ProjectSettingsService>.Instance, BuildConfiguration(taskRepository));
            Assert.False(reloadedSettings.Get(created.DisplayName).AutoCommit);
            Assert.DoesNotContain("After Failed Rename", reloadedSettings.GetAll().Keys);
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }

    [Fact]
    public async Task PutProject_PreflightPersistFailure_RollsBackBeforeRekeyAndCanRetry()
    {
        var taskRepository = TempPath("project-basics-preflight-rollback");
        Directory.CreateDirectory(taskRepository);
        var writer = new ControllableAtomicJsonFileWriter();
        try
        {
            // The production identity store uses its public constructor and
            // owns its writer. Inject the fault at that store's real boundary.
            await using var baseFactory = BuildFactory(taskRepository, writer);
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services =>
                    services.AddSingleton(sp => new ClientIdentityStore(
                        sp.GetRequiredService<IConfiguration>(),
                        NullLogger<ClientIdentityStore>.Instance, writer))));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Before Preflight Failure", "BPF");
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            settings.SetAutoCommit(project.DisplayName, false);
            var identities = factory.Services.GetRequiredService<ClientIdentityStore>();
            var host = identities.Register(new RegisterClientRequest
            {
                DisplayName = "preflight-host",
                Kind = ClientIdentityKinds.Service,
            });
            identities.SetRunnerProjectPreflight(host.Id, new RunnerProjectPreflight
            {
                ProjectId = project.Id,
                ProjectName = project.DisplayName,
                Status = "ready",
                CheckedAt = DateTime.UnixEpoch,
            });

            Assert.NotNull(identities.FindRunnerProjectPreflight(host.Id, project.Id));
            var identityPath = Path.Combine(identities.IdentitiesFolder, host.Id + ".json");
            var writesBeforeFailure = writer.WritesFor(identityPath);
            writer.ShouldFail = (path, _) => string.Equals(path, identityPath, StringComparison.OrdinalIgnoreCase);
            var patch = new { displayName = "After Preflight Failure", repositoryUrl = "https://example.test/checkout.git" };

            using var failed = await client.PutAsJsonAsync($"/api/projects/{project.Id}", patch);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Equal(writesBeforeFailure + 1, writer.WritesFor(identityPath));
            var current = await client.GetFromJsonAsync<ProjectRecord>($"/api/projects/{project.Id}");
            Assert.Equal(project.DisplayName, current!.DisplayName);
            Assert.Null(RemoteProjectRepositoryResolver.ResolveRepositoryUrl(current));
            Assert.False(settings.Get(project.DisplayName).AutoCommit);
            Assert.DoesNotContain(patch.displayName, settings.GetAll().Keys);
            Assert.NotNull(identities.FindRunnerProjectPreflight(host.Id, project.Id));

            writer.ShouldFail = null;
            using var retried = await client.PutAsJsonAsync($"/api/projects/{project.Id}", patch);
            Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
            var committed = await client.GetFromJsonAsync<ProjectRecord>($"/api/projects/{project.Id}");
            Assert.Equal(patch.displayName, committed!.DisplayName);
            Assert.Equal(patch.repositoryUrl, RemoteProjectRepositoryResolver.ResolveRepositoryUrl(committed));
            Assert.False(settings.Get(patch.displayName).AutoCommit);
            Assert.DoesNotContain(project.DisplayName, settings.GetAll().Keys);
            Assert.Null(identities.FindRunnerProjectPreflight(host.Id, project.Id));
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }

    [Fact]
    public async Task Background_clone_failure_belongs_to_the_test_that_saved_the_url()
    {
        const string address = "https://example.test/blocked.git";
        var root = TempPath("project-clone-guard");
        Directory.CreateDirectory(root);
        try
        {
            await using var factory = BuildFactory(root, guardProbe: true);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Guard probe", "GPR");

            // Exercise the same callbacks as two independent tests. Finish the unrelated
            // test first, then let the owner join its checkout without polling its status.
            var guard = new NetworkCloneGuard();
            var method = GetType().GetMethod(nameof(Background_clone_failure_belongs_to_the_test_that_saved_the_url))!;
            guard.Before(method);
            using var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/urls",
                new { label = "repo", url = address });
            response.EnsureSuccessStatusCode();
            await Task.Run(() =>
            {
                guard.Before(method);
                guard.After(method);
            });
            var violation = Assert.Throws<Xunit.Sdk.XunitException>(() => guard.After(method));
            Assert.Contains(address, violation.Message);
            Assert.Contains("local Git repository", violation.Message);
            Assert.Equal("failed", factory.Services.GetRequiredService<ProjectServerCheckoutService>().Get(project.Id)!.State);
        }
        finally { DeleteBestEffort(root); }
    }

    [Fact]
    public async Task PostUrl_starts_the_checkout_even_when_a_later_step_of_the_save_fails()
    {
        var taskRepository = TempPath("project-url-checkout-order");
        Directory.CreateDirectory(taskRepository);
        var writer = new ControllableAtomicJsonFileWriter();
        try
        {
            await using var baseFactory = BuildFactory(taskRepository);
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services =>
                    services.AddSingleton(sp => new ClientIdentityStore(
                        sp.GetRequiredService<IConfiguration>(),
                        NullLogger<ClientIdentityStore>.Instance, writer))));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var project = await CreateProject(client, "Url Before Failure", "UBF");
            var identities = factory.Services.GetRequiredService<ClientIdentityStore>();
            var host = identities.Register(new RegisterClientRequest { DisplayName = "url-host", Kind = ClientIdentityKinds.Service });
            identities.SetRunnerProjectPreflight(host.Id, new RunnerProjectPreflight
            {
                ProjectId = project.Id, ProjectName = project.DisplayName, Status = "ready", CheckedAt = DateTime.UnixEpoch,
            });
            writer.ShouldFail = (path, _) => path.EndsWith(host.Id + ".json", StringComparison.OrdinalIgnoreCase);

            HttpStatusCode? status = null;
            var failure = await Record.ExceptionAsync(async () =>
            {
                using var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/urls",
                    new { label = "repo", url = "https://example.test/ordered.git" });
                status = response.StatusCode;
            });

            Assert.True(failure is not null || status == HttpStatusCode.InternalServerError, $"The save did not fail: {status}");
            // The URL is stored, so a retry changes nothing; the checkout must already have been started.
            Assert.Contains(factory.Services.GetRequiredService<ProjectServerCheckoutService>().Get(project.Id)!.State,
                new[] { "running", "failed" });
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }

    [Fact]
    public async Task PostProject_BranchWriteFailureRefusesRegistrationAndAllowsRetry()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var writer = new ControllableAtomicJsonFileWriter();
        try
        {
            await using var factory = BuildFactory(root, writer);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            var request = new { displayName = "Branch retry", workspaceId = DefaultWorkspace.Id, integrationBranch = "develop" };
            var path = Path.Combine(root, "project-settings.json");
            var firstWrite = writer.WritesFor(path) + 1;
            writer.ShouldFail = (file, number) => file == path && number == firstWrite;

            using var failed = await client.PostAsJsonAsync("/api/projects", request);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            Assert.Empty(factory.Services.GetRequiredService<ProjectRegistry>().List());
            Assert.False(Directory.Exists(Path.Combine(root, "projects", "PROJ-001")));
            Assert.Empty(settings.Get(request.displayName).IntegrationBranch);

            writer.ShouldFail = null;
            using var retry = await client.PostAsJsonAsync("/api/projects", request);
            Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
            var reloaded = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, BuildConfiguration(root));
            Assert.Equal("develop", reloaded.Get(request.displayName).IntegrationBranch);
        }
        finally { DeleteBestEffort(root); }
    }

    [Fact]
    public async Task PostProject_ReusedNameAfterRenameKeepsBothProjectsIndependent()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await using var factory = BuildFactory(root);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var original = await CreateProject(client, "  MÜNCHEN Nord  ", "MUN");
            Assert.Equal("MÜNCHEN Nord", original.DisplayName);
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            settings.SetIntegrationBranch(original.DisplayName, "stable");
            using var renamed = await client.PutAsJsonAsync($"/api/projects/{original.Id}", new { displayName = "Süd Team" });
            renamed.EnsureSuccessStatusCode();

            using var reused = await client.PostAsJsonAsync("/api/projects", new
            {
                displayName = "München Nord", shortCode = "MNO", workspaceId = DefaultWorkspace.Id,
                integrationBranch = "develop",
            });
            Assert.Equal(HttpStatusCode.Created, reused.StatusCode);
            Assert.Equal("stable", settings.Get("Süd Team").IntegrationBranch);
            Assert.Equal("develop", settings.Get("MÜNCHEN Nord").IntegrationBranch);
            var reloaded = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, BuildConfiguration(root));
            Assert.Equal("stable", reloaded.Get("Süd Team").IntegrationBranch);
            Assert.Equal("develop", reloaded.Get("München Nord").IntegrationBranch);
        }
        finally { DeleteBestEffort(root); }
    }

    [Fact]
    public async Task PostProject_UnreadableSettingsLeaveNoStorageBeforeRetry()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await using var factory = BuildFactory(root);
            using var scope = factory.Services.CreateScope();
            var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, BuildConfiguration(root));
            var creation = ActivatorUtilities.CreateInstance<ProjectCreationService>(scope.ServiceProvider, settings);
            var path = Path.Combine(root, "project-settings.json");
            File.WriteAllText(path, "{");
            var request = new RegistryCreateProjectRequest { DisplayName = "Retry load", WorkspaceId = DefaultWorkspace.Id };

            var failed = await creation.CreateAsync(request, null, CancellationToken.None);
            Assert.Equal(500, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(failed).StatusCode);
            Assert.False(Directory.Exists(Path.Combine(root, "projects", "PROJ-001")));
            Assert.Empty(factory.Services.GetRequiredService<ProjectRegistry>().List());

            File.WriteAllText(path, "{}");
            var retry = await creation.CreateAsync(request, null, CancellationToken.None);
            Assert.Equal(201, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(retry).StatusCode);
        }
        finally { DeleteBestEffort(root); }
    }

    [Fact]
    public async Task PostProject_MissingOrEmptyFolderIsRejectedBeforeAllocatingProjectStorage()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await using var factory = BuildFactory(root);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
            var repositoryPath = Path.Combine(root, "empty");
            var request = new { displayName = "Local folder", workspaceId = DefaultWorkspace.Id, repositoryPath };

            using var missing = await client.PostAsJsonAsync("/api/projects", request);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Directory.CreateDirectory(repositoryPath);
            using var empty = await client.PostAsJsonAsync("/api/projects", request);
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            Assert.Empty(factory.Services.GetRequiredService<ProjectRegistry>().List());
            Assert.Equal("PROJ-001", (await CreateProject(client, request.displayName, "LOC")).Id);
        }
        finally { DeleteBestEffort(root); }
    }

    [Fact]
    public async Task PostProject_AppendPersistFailure_RemovesFreshCentralStoreFolder()
    {
        var taskRepository = TempPath("project-basics-create-cleanup");
        Directory.CreateDirectory(taskRepository);
        var writer = new ControllableAtomicJsonFileWriter();
        var projectsPath = RegistryPaths.ProjectsFilePath(taskRepository);
        writer.ShouldFail = (path, writeNumber) =>
            string.Equals(path, projectsPath, StringComparison.OrdinalIgnoreCase)
            && writeNumber == 2;
        try
        {
            await using var factory = BuildFactory(taskRepository, writer);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

            var response = await client.PostAsJsonAsync("/api/projects", new
            {
                displayName = "Create Must Roll Back",
                shortCode = "CMR",
                workspaceId = DefaultWorkspace.Id,
                integrationBranch = "develop",
            });

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.False(Directory.Exists(Path.Combine(taskRepository, "projects", "PROJ-001")));
            // Both settings are stored by name: a later project of this name must not inherit them.
            Assert.True(string.IsNullOrEmpty(factory.Services.GetRequiredService<ProjectSettingsService>()
                .Get("Create Must Roll Back").IntegrationBranch));
            Assert.Equal("off", factory.Services.GetRequiredService<AgentStudio.Deploy.DeployStore>()
                .ReadSettings("Create Must Roll Back").QuickChanges);
            Assert.Empty(await client.GetFromJsonAsync<List<ProjectSummary>>("/api/projects") ?? []);
            Assert.Empty(new ProjectRegistry(
                BuildConfiguration(taskRepository), NullLogger<ProjectRegistry>.Instance).List());
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }

    [Fact]
    public async Task PostProject_OmittedShortCode_AlwaysGeneratesAValidCode()
    {
        var taskRepository = TempPath("project-basics-generated-short-code");
        Directory.CreateDirectory(taskRepository);
        try
        {
            await using var factory = BuildFactory(taskRepository);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);

            foreach (var displayName in new[] { "A", "123 Project" })
            {
                var response = await client.PostAsJsonAsync("/api/projects", new
                {
                    displayName,
                    workspaceId = DefaultWorkspace.Id,
                });

                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                var created = (await response.Content.ReadFromJsonAsync<ProjectSummary>())!;
                Assert.True(ShortCodeGenerator.ValidateFormat(created.ShortCode),
                    $"Expected a valid generated code for '{displayName}', got '{created.ShortCode}'.");
            }
        }
        finally
        {
            DeleteBestEffort(taskRepository);
        }
    }


    private static async Task<ProjectSummary> CreateProject(HttpClient client, string displayName, string shortCode)
    {
        var response = await client.PostAsJsonAsync("/api/projects", new
        {
            displayName,
            shortCode,
            workspaceId = DefaultWorkspace.Id,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProjectSummary>())!;
    }

    private static WebApplicationFactory<Program> BuildFactory(
        string taskRepository,
        IAtomicJsonFileWriter? writer = null, bool guardProbe = false) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                if (!guardProbe) builder.UseMissingLocalOrigin();
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = taskRepository,
                        ["Logging:BackendFile:LogDirectory"] = Path.Combine(taskRepository, "logs"),
                    }));
                if (writer != null)
                {
                    builder.ConfigureTestServices(services =>
                        services.AddSingleton<IAtomicJsonFileWriter>(writer));
                }
            });

    private static IConfiguration BuildConfiguration(string taskRepository) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = taskRepository,
            })
            .Build();

    private static string TempPath(string prefix) =>
        Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));

    private static void DeleteBestEffort(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }
}
