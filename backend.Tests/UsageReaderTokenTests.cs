using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: fixed historical usage is read through the lifetime ledger and priced at its recorded instant.
public sealed class UsageReaderTokenTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "usage-reader-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Reader_is_bound_to_one_get_route_and_revocation_survives_restart()
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root, ["Security:Profile"] = "networked",
        }).Build();
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var project = registry.EnsureProjectForStorage(Path.Combine(_root, "demo"), "demo", "ws");
        registry.EnsureProjectForStorage(Path.Combine(_root, "other"), "other", "ws");
        var security = new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance);
        var owner = security.Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", "Owner"));
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary, projectRegistry: registry);
        var folder = Path.Combine(project.StorageLocation, TaskStates.Archive, "card");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "card", title = "Planning", state = TaskStates.Archive, agent = "claude", tags = new[] { "phase:planning" },
        }));
        var bus = new AgentMessageBusStore();
        var bridge = new AgentMessageBusBridge(bus, config, NullLogger<AgentMessageBusBridge>.Instance);
        await bridge.EmitTokenUsageAsync("demo", "card", TeamMemberDataNames.LegacyIdPrefix + "planner", "planning",
            new OrchestratorTokenUsage
            {
                Model = "claude-haiku-4-5", InputTokens = 11, OutputTokens = 12, CacheReadTokens = 13, CacheCreationTokens = 14,
            }, new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));
        var jobs = new JobStatsMetadataCache(scanner, config, NullLogger<JobStatsMetadataCache>.Instance);
        var aggregator = new TokenAggregationService(new BusAggregationCache(bus), config,
            new ProjectTokenLedger(bus, config, new ProjectTokenReceiptReader()), jobs,
            new BusAdHocUsageReader(bus, config), new TokenSummaryCacheStore(config, NullLogger<TokenSummaryCacheStore>.Instance),
            TokenTestServices.Pricing(), projects: registry, scanner: scanner);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Test", ContentRootPath = _root,
        });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddConfiguration(config);
        builder.Services.AddSingleton(registry);
        builder.Services.AddSingleton(security);
        builder.Services.AddSingleton(scanner);
        builder.Services.AddSingleton<ITokenAggregator>(aggregator);
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAccessSecurity();
        app.MapProjectPhaseUsageEndpoint();
        app.MapUsageReaderTokenEndpoints();
        app.MapGet("/health", () => Results.Ok());
        app.MapPost("/api/projects/{projectName}/write", () => Results.Ok());
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri("https://localhost");
        void OwnerHeaders(HttpRequestMessage request)
        {
            request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={owner.SessionToken}");
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            request.Headers.Add("X-CSRF-Token", owner.CsrfToken);
        }

        using var issue = new HttpRequestMessage(HttpMethod.Post, UsageReaderTokenEndpoints.Path)
        {
            Content = JsonContent.Create(new UsageReaderTokenRequest(project.DisplayName, "app", null)),
        };
        OwnerHeaders(issue);
        using var issuedResponse = await client.SendAsync(issue);
        issuedResponse.EnsureSuccessStatusCode();
        using var issued = JsonDocument.Parse(await issuedResponse.Content.ReadAsStringAsync());
        var secret = issued.RootElement.GetProperty("secret").GetString()!;
        var tokenId = issued.RootElement.GetProperty("token").GetProperty("id").GetString()!;
        Assert.DoesNotContain(secret, File.ReadAllText(Path.Combine(security.SecurityFolder, "access-state.json")));
        using var list = new HttpRequestMessage(HttpMethod.Get, UsageReaderTokenEndpoints.Path);
        OwnerHeaders(list);
        using var listed = await client.SendAsync(list);
        listed.EnsureSuccessStatusCode();
        var listedJson = await listed.Content.ReadAsStringAsync();
        Assert.Contains(tokenId, listedJson);
        Assert.DoesNotContain(secret, listedJson);
        Assert.DoesNotContain("secretHash", listedJson);

        const string ownPath = "/api/projects/demo/token-usage/by-phase";
        async Task<HttpStatusCode> Send(HttpMethod method, string path, string? bearer)
        {
            using var request = new HttpRequestMessage(method, path);
            if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            else OwnerHeaders(request);
            using var response = await client.SendAsync(request);
            if (response.IsSuccessStatusCode && path == ownPath)
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal("demo", body.RootElement.GetProperty("project").GetString());
                var row = Assert.Single(body.RootElement.GetProperty("rows").EnumerateArray().ToArray());
                Assert.Equal("phase:planning", row.GetProperty("phaseTag").GetString());
                Assert.Equal("planner", row.GetProperty("teamMember").GetString());
                Assert.Equal(11, row.GetProperty("inputTokens").GetInt64());
                Assert.Equal(12, row.GetProperty("outputTokens").GetInt64());
                Assert.Equal(13, row.GetProperty("cacheReadTokens").GetInt64());
                Assert.Equal(14, row.GetProperty("cacheWriteTokens").GetInt64());
                Assert.True(row.GetProperty("costUsd").GetDecimal() > 0);
                Assert.True(row.GetProperty("costComplete").GetBoolean());
            }
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Get, ownPath, secret));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Get, "/api/projects/other/token-usage/by-phase", secret));
        foreach (var path in new[] { "/health", "/api/usage-reader-tokens", "/api/projects/demo/token-usage/summary", "/api/auth/status" })
            Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Get, path, secret));
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Head, HttpMethod.Patch, HttpMethod.Options })
        {
            Assert.Equal(HttpStatusCode.Forbidden, await Send(method, ownPath, secret));
            Assert.Equal(HttpStatusCode.Forbidden, await Send(method, "/api/projects/demo/write", secret));
        }
        Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Get, ownPath, null));
        Assert.Equal(HttpStatusCode.NoContent, await Send(HttpMethod.Delete, UsageReaderTokenEndpoints.Path + "/" + tokenId, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(HttpMethod.Get, ownPath, secret));
        var reloaded = new AccessSecurityStore(config, NullLogger<AccessSecurityStore>.Instance);
        Assert.Null(reloaded.AuthenticateUsageReader(secret));
    }

    [Fact]
    public void Rows_group_normalized_counters_by_phase_and_member()
    {
        var entry = new OrchestratorLogEntry
        {
            JobId = "card", ParticipantId = TeamMemberDataNames.LegacyIdPrefix + "planner",
            TokenUsage = new OrchestratorTokenUsage
            {
                InputTokens = 11, OutputTokens = 12, CacheReadTokens = 13, CacheCreationTokens = 14,
            },
        };
        var cards = new Dictionary<string, TaskInfo> { ["card"] = new() { Tags = ["phase:planning"] } };
        var rows = ProjectPhaseUsageFold.Build([new(entry, null), new(entry, null)], cards);
        var row = Assert.Single(rows);
        Assert.Equal(new ProjectPhaseUsageRow("phase:planning", "planner", 22, 24, 26, 28, 0m, false), row);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
