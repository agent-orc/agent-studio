using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Operator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TaskEndpointProjectResolutionTests(TaskEndpointProjectResolutionTests.UnknownProjectHost missing)
    : IClassFixture<TaskEndpointProjectResolutionTests.UnknownProjectHost>, IDisposable
{
    private const string Duplicate = "/api/tasks/duplicate";
    private readonly string _workspace = Path.Combine(Path.GetTempPath(),
        "task-project-resolution-" + Guid.NewGuid().ToString("N"));
    private string Alpha => Path.Combine(_workspace, "alpha");
    private string Beta => Path.Combine(_workspace, "beta");

    // The rejection matrix never writes a card. Renaming, registry edits,
    // pending-integration and token admission use their own seeded repositories.
    public sealed class UnknownProjectHost() : SharedTestHost("unknown-project-")
    {
        internal string Alpha => Path.Combine(Root, "alpha");
        internal string Beta => Path.Combine(Root, "beta");

        protected override void ConfigureHost(IWebHostBuilder builder)
        {
            SeedProjects(Alpha, Beta);
            Configure(builder, Root, SecurityProfiles.Local);
        }
    }

    private static void SeedProjects(string alpha, string beta)
    {
        Seed(alpha, TaskStates.Ready, "duplicate", "Alpha task");
        Seed(beta, TaskStates.Preparation, "duplicate", "Beta task");
        Seed(alpha, TaskStates.Completed, "alpha-pending", "Alpha accepted", [IntegrationStatuses.PendingTag]);
        Seed(beta, TaskStates.Completed, "beta-pending", "Beta accepted", [IntegrationStatuses.PendingTag]);
    }

    [Theory]
    [InlineData("GET", "", false)]
    [InlineData("GET", "", true)]
    [InlineData("PUT", "/title", false)]
    [InlineData("PUT", "/title", true)]
    [InlineData("POST", "/move", false)]
    [InlineData("POST", "/move", true)]
    [InlineData("PUT", "/state", false)]
    [InlineData("PUT", "/state", true)]
    [InlineData("POST", "/attention", false)]
    public async Task Unknown_project_refuses_reads_and_mutations_even_with_a_valid_legacy_path(
        string method, string route, bool includeLegacyPath)
    {
        var factory = missing.Factory;
        using var client = CreateClient(factory);
        var alphaFile = TaskFile(missing.Alpha, TaskStates.Ready, "duplicate");
        var betaFile = TaskFile(missing.Beta, TaskStates.Preparation, "duplicate");
        var beforeAlpha = File.ReadAllText(alphaFile);
        var beforeBeta = File.ReadAllText(betaFile);
        var query = "?project=PROJ-999" + (includeLegacyPath ? "&watchPath=" + Escape(missing.Beta) : "");
        using var request = new HttpRequestMessage(new HttpMethod(method), Duplicate + route + query);
        request.Content = route switch
        {
            "/title" => JsonContent.Create(new { title = "Changed" }),
            "/move" or "/state" => JsonContent.Create(new { targetState = TaskStates.Backlog }),
            _ => null,
        };

        using var response = await client.SendAsync(request);

        await AssertError(response, HttpStatusCode.NotFound, "project-not-found");
        Assert.Equal(beforeAlpha, File.ReadAllText(alphaFile));
        Assert.Equal(beforeBeta, File.ReadAllText(betaFile));
    }

    [Fact]
    public async Task Conflicting_selectors_are_rejected_and_matching_legacy_paths_select_the_named_card()
    {
        await using var factory = BuildFactory();
        using var client = CreateClient(factory);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var beta = registry.FindByStorageLocation(Beta)!;
        registry.SetShortCode(beta.Id, "BETA");

        using var conflict = await client.PutAsJsonAsync(
            Duplicate + "/title?project=BETA&watchPath=" + Escape(Alpha), new { title = "Wrong card" });
        await AssertError(conflict, HttpStatusCode.BadRequest, "project-selector-conflict");

        var matching = "?project=BETA&watchPath=" + Escape(Beta + Path.DirectorySeparatorChar);
        using var title = await client.PutAsJsonAsync(Duplicate + "/title" + matching, new { title = "Updated Beta" });
        title.EnsureSuccessStatusCode();

        var legacy = "?watchPath=" + Escape(Beta);
        using var attention = await client.PostAsync(Duplicate + "/attention?project=BETA", null);
        using var detail = await client.GetAsync(Duplicate + legacy);
        attention.EnsureSuccessStatusCode();
        var lease = await attention.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(OperatorCoordinationStore.Revision(Path.GetDirectoryName(TaskFile(Beta, TaskStates.Preparation, "duplicate"))!),
            lease.GetProperty("revision").GetString());
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var card = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        Assert.Equal("Updated Beta", card.RootElement.GetProperty("info").GetProperty("title").GetString());
        Assert.Contains("Alpha task", File.ReadAllText(TaskFile(Alpha, TaskStates.Ready, "duplicate")));
    }

    [Fact]
    public async Task Api_token_revision_and_write_use_the_same_project_selected_by_short_code()
    {
        await using var factory = BuildFactory("networked");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"),
            HandleCookies = false,
        });
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var beta = registry.FindByStorageLocation(Beta)!;
        registry.SetShortCode(beta.Id, "BETA");
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("first.owner", "test owner password phrase!", null));
        var clock = factory.Services.GetRequiredService<TimeProvider>();
        var token = store.CreateApiToken(new CreateApiTokenRequest("Card operator", StudioRoles.Operator,
            ["*"], clock.GetUtcNow().UtcDateTime.AddDays(1)), owner.User.Id);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Secret);

        const string query = "?project=BETA";
        using var claim = await client.PostAsync(Duplicate + "/attention" + query, null);
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        var lease = await claim.Content.ReadFromJsonAsync<JsonElement>();
        var revision = lease.GetProperty("revision").GetString()!;
        using var request = new HttpRequestMessage(HttpMethod.Put, Duplicate + "/title" + query)
        {
            Content = JsonContent.Create(new { title = "Updated Beta" }),
        };
        request.Headers.IfMatch.ParseAdd(revision);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Updated Beta", File.ReadAllText(TaskFile(Beta, TaskStates.Preparation, "duplicate")));
        Assert.Contains("Alpha task", File.ReadAllText(TaskFile(Alpha, TaskStates.Ready, "duplicate")));
    }

    [Fact]
    public async Task Pending_integration_requires_a_known_project_and_lists_only_its_cards()
    {
        await using var factory = BuildFactory();
        using var client = CreateClient(factory);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var beta = registry.FindByStorageLocation(Beta)!;
        registry.SetShortCode(beta.Id, "BETA");

        using var unknown = await client.GetAsync("/api/projects/PROJ-999/completed-lane/integration-pending");
        await AssertError(unknown, HttpStatusCode.NotFound, "project-not-found");

        using var conflict = await client.GetAsync("/api/projects/BETA/completed-lane/integration-pending?watchPath=" + Escape(Alpha));
        await AssertError(conflict, HttpStatusCode.BadRequest, "project-selector-conflict");

        using var known = await client.GetAsync("/api/projects/BETA/completed-lane/integration-pending");
        known.EnsureSuccessStatusCode();
        using var listing = JsonDocument.Parse(await known.Content.ReadAsStringAsync());
        Assert.Equal(beta.Id, listing.RootElement.GetProperty("projectId").GetString());
        var item = Assert.Single(listing.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("beta-pending", item.GetProperty("jobId").GetString());
    }

    [Fact]
    public void Recognized_project_without_storage_fails_instead_of_falling_back_to_a_legacy_alias()
    {
        SeedProjects(Alpha, Beta);
        var metadata = Path.Combine(_workspace, ".metadata");
        Directory.CreateDirectory(metadata);
        File.WriteAllText(Path.Combine(metadata, "projects.json"), JsonSerializer.Serialize(new ProjectsFile
        {
            NextProjectIdSeq = 2,
            Projects =
            [
                new ProjectRecord
                {
                    Id = "PROJ-001", DisplayName = "Beta Project", ShortCode = "GHOST",
                    WorkspaceId = DefaultWorkspace.Id, StorageLocation = "",
                },
            ],
        }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
            ["WatchPaths:0:Name"] = "Beta Project",
            ["WatchPaths:0:Path"] = Beta,
        }).Build();
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        Assert.Contains(scanner.GetWatchPaths(), entry => entry.Name == "Beta Project");

        foreach (var handle in new[] { "Beta Project", "GHOST", "PROJ-001" })
        {
            var selection = TaskEndpointHelpers.ResolveTaskProject(
                registry, scanner, handle, watchPath: null, allowLegacyProjectAlias: true);

            Assert.Null(selection.Project);
            Assert.NotNull(selection.Error);
        }
    }

    private WebApplicationFactory<Program> BuildFactory(string profile = SecurityProfiles.Local)
    {
        SeedProjects(Alpha, Beta);
        return new TestHostFactory().WithWebHostBuilder(builder => Configure(builder, _workspace, profile));
    }

    private static void Configure(IWebHostBuilder builder, string root, string profile)
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:Profile"] = profile,
                ["AllowedHosts"] = "studio.test;localhost",
                ["TaskRepository"] = root,
                ["WatchPaths:0:Name"] = "Alpha Project",
                ["WatchPaths:0:Path"] = Path.Combine(root, "alpha"),
                ["WatchPaths:0:RootPath"] = Path.Combine(root, "alpha"),
                ["WatchPaths:1:Name"] = "Beta Project",
                ["WatchPaths:1:Path"] = Path.Combine(root, "beta"),
                ["WatchPaths:1:RootPath"] = Path.Combine(root, "beta"),
            }));
        builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, error.RootElement.GetProperty("error").GetString());
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static string TaskFile(string path, string state, string id) =>
        Path.Combine(path, state, id, "task.json");

    private static void Seed(string path, string state, string id, string title, string[]? tags = null)
    {
        var file = TaskFile(path, state, id);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(new { id, title, state, tags = tags ?? [], order = 1, agent = "codex" }));
    }

    public void Dispose() => AgentStudio.TestSupport.TestTempRoot.TryDelete(_workspace);
}
