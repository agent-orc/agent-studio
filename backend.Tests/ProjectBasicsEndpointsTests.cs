using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
            Advertise("review-a", Contract.CapabilityProtocol.ReviewExecutor, "unavailable", 1);

            using var refused = await client.PutAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var message = await refused.Content.ReadAsStringAsync();
            Assert.Contains("host-review-a", message);
            Assert.Contains("claude-haiku-5-5", message);
            Assert.DoesNotContain("host-coding", message);
            var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
            Assert.Null(PipelineTypeSettings.ForType(settings.Get(project.DisplayName), PipelineTypes.Bug)?.PipelineSteps?
                .GetValueOrDefault(stepId));

            Advertise("review-b", Contract.CapabilityProtocol.ReviewExecutor, "unknown", 1);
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
            });

            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.False(Directory.Exists(Path.Combine(taskRepository, "projects", "PROJ-001")));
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
        IAtomicJsonFileWriter? writer = null) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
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
