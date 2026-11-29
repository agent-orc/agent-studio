using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Tokens;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the fixture tests lifetime totals and does not compare timestamps with the current time.
public sealed class ScopedAggregateCacheTests : IDisposable
{
    private const string AggregateUrl = "/api/runner/token-summary-aggregate";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "scoped-token-cache-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Scoped_summary_preserves_the_cached_workspace_total_until_a_complete_refresh()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false,
        });
        var services = factory.Services;
        var registry = services.GetRequiredService<ProjectRegistry>();
        var alpha = registry.EnsureProjectForStorage(Directory.CreateDirectory(Path.Combine(_root, "alpha")).FullName,
            "Alpha", DefaultWorkspace.Id);
        var beta = registry.EnsureProjectForStorage(Directory.CreateDirectory(Path.Combine(_root, "beta")).FullName,
            "Beta", DefaultWorkspace.Id);
        var access = services.GetRequiredService<AccessSecurityStore>();
        var owner = access.Bootstrap(new BootstrapRequest("aggregate.owner", "correct horse battery staple!", null));
        var invite = access.InviteUser(new InviteUserRequest("aggregate.viewer", "Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(alpha.Id))]), owner.User.Id);
        var viewer = access.AcceptInvitation(new AcceptInvitationRequest(invite.Token, "accepted pass phrase!"));
        var bridge = services.GetRequiredService<AgentMessageBusBridge>();
        var firstCall = new DateTime(2026, 10, 21, 8, 0, 0, DateTimeKind.Utc);

        async Task RecordUsage(string project, int input, DateTime timestamp)
        {
            Assert.True(await bridge.EmitTokenUsageAsync(project, null, "agent:claude", "token-receipt",
                new OrchestratorTokenUsage { CliType = "claude", Model = "claude-sonnet-5", InputTokens = input }, timestamp));
        }

        await RecordUsage(alpha.DisplayName, 40, firstCall);
        await RecordUsage(beta.DisplayName, 90, firstCall);

        var complete = await ReadSummary(client, AggregateUrl, owner.SessionToken);
        Assert.Equal(2, complete.Projects);
        Assert.Equal(130, complete.TotalInputTokens);
        var initialCache = await ReadSummary(client, AggregateUrl + "/cached", owner.SessionToken);
        Assert.Equal(complete.TotalInputTokens, initialCache.TotalInputTokens);

        var scoped = await ReadSummary(client, AggregateUrl, viewer.SessionToken);
        Assert.Equal(1, scoped.Projects);
        Assert.Equal(40, scoped.TotalInputTokens);
        Assert.Equal(alpha.DisplayName, Assert.Single(scoped.ByProject).Project);
        await AssertCacheMiss(client, viewer.SessionToken);

        var cached = await ReadSummary(client, AggregateUrl + "/cached", owner.SessionToken);
        Assert.Equal(2, cached.Projects);
        Assert.Equal(130, cached.TotalInputTokens);
        Assert.Equal(complete.ByProject.ToArray(), cached.ByProject.ToArray());

        await RecordUsage(beta.DisplayName, 20, firstCall.AddMinutes(1));
        services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        var refreshed = await ReadSummary(client, AggregateUrl, owner.SessionToken);
        Assert.Equal(2, refreshed.Projects);
        Assert.Equal(150, refreshed.TotalInputTokens);
        var refreshedCache = await ReadSummary(client, AggregateUrl + "/cached", owner.SessionToken);
        Assert.Equal(refreshed.TotalInputTokens, refreshedCache.TotalInputTokens);
        Assert.Equal(refreshed.ByProject.ToArray(), refreshedCache.ByProject.ToArray());

        registry.SetArchived(beta.Id, true);
        registry.EnsureProjectForStorage(Directory.CreateDirectory(Path.Combine(_root, "gamma")).FullName,
            "Gamma", DefaultWorkspace.Id);
        await AssertCacheMiss(client, owner.SessionToken);
    }

    [Fact]
    public void Legacy_aggregate_without_scope_is_a_cache_miss()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var store = new TokenSummaryCacheStore(config, NullLogger<TokenSummaryCacheStore>.Instance);
        var legacyPath = Path.Combine(_root, ".runtime", "token-aggregate-cache.json");
        File.WriteAllText(legacyPath, JsonSerializer.Serialize(TokenSummaryFold.ForWorkspace([])));

        Assert.Null(store.Read([]));
    }

    private WebApplicationFactory<Program> CreateFactory()
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = "networked",
                ["AllowedHosts"] = "studio.test",
                ["Logging:BackendFile:LogDirectory"] = Path.Combine(_root, "logs"),
            }));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });
    }

    private static async Task<TokenSummaryAggregate> ReadSummary(HttpClient client, string url, string session)
    {
        using var response = await SendSummaryRequest(client, url, session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<TokenSummaryAggregate>(await response.Content.ReadFromJsonAsync<TokenSummaryAggregate>());
    }

    private static async Task AssertCacheMiss(HttpClient client, string session)
    {
        using var response = await SendSummaryRequest(client, AggregateUrl + "/cached", session);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task<HttpResponseMessage> SendSummaryRequest(HttpClient client, string url, string session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        return await client.SendAsync(request);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
