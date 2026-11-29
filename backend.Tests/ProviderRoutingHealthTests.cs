using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Cli;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: circuit time is injected and advanced explicitly.
public sealed class ProviderRoutingHealthTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "provider-health-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Error_rate_holds_only_the_failing_provider_and_expires_for_a_recovery_attempt()
    {
        var clock = new Clock();
        var health = new ProviderRoutingHealth(clock);
        for (var i = 0; i < 4; i++) health.Observe("claude", true);
        Assert.Null(health.UnavailableReason("claude"));
        health.Observe("claude", true);
        Assert.Contains("error rate", health.UnavailableReason("claude"));
        Assert.Null(health.UnavailableReason("codex"));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Null(health.UnavailableReason("claude"));
        health.Observe("claude", false);
        Assert.Null(health.UnavailableReason("claude"));
    }

    [Fact]
    public async Task Networked_routing_accepts_failure_samples_only_from_the_task_server()
    {
        const string planPath = "/api/model-selection/plan";
        const string eventsPath = "/api/model-selection/events";
        const string project = "routing-demo";
        var clock = new Clock(new DateTimeOffset(2030, 11, 4, 12, 0, 0, TimeSpan.Zero));
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var settings = new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["Security:Profile"] = "networked",
            ["AllowedHosts"] = "studio.test",
            ["PublicDemo:Enabled"] = "false",
            ["Watcher:Enabled"] = "false",
            ["TaskServer:ModelSelectionBearerToken"] = secret,
        };
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var now = clock.GetUtcNow().UtcDateTime;
        new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance).Write([
            new QuotaSnapshot { CliType = "codex", SubscriptionKey = "account", FetchedAt = now,
                Windows = [new() { Label = "Weekly", UsedPct = 10, ResetAt = now.AddDays(3) }] },
        ]);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Test").ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings))
                .ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))));
        var options = new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false };
        using var runner = factory.CreateClient(options);
        using var authority = factory.CreateClient(options);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var enrollment = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest("reporter", [RunnerScopes.Events], null, null, ["other-project"])).Code);
        runner.DefaultRequestHeaders.Authorization = new("Bearer", enrollment.Secret);
        authority.DefaultRequestHeaders.Authorization = new("Bearer", secret);
        var ledger = factory.Services.GetRequiredService<ModelSelectionLedger>();
        var health = factory.Services.GetRequiredService<ProviderRoutingHealth>();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        using var probe = await authority.GetAsync("/api/auth/runner");
        probe.EnsureSuccessStatusCode();
        var identity = await probe.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(RunnerScopes.Events, identity.GetProperty("scopes").Deserialize<string[]>()!);

        var route = new SelectionRoute("codex", "gpt-6.2-sol", "high");
        var request = new SelectionRequest
        {
            Host = new("assigned-host"), Project = project, TaskKey = "ROUTE-1",
            Pins = new(route.CliType, route.Model, route.ThinkingLevel), IsExplicitPin = true,
        };
        ModelRouteAdmissionRequest PlanRequest(string key) => new(request with { AttemptId = key }, [route], []);

        using var deniedPlan = await runner.PostAsJsonAsync(planPath, PlanRequest("unauthorized"));
        Assert.Equal(HttpStatusCode.Forbidden, deniedPlan.StatusCode);
        foreach (var entry in new[]
        {
            new ModelSelectionEvent { Kind = "waiting", Consumer = "coding", Project = project },
            new ModelSelectionEvent { Kind = "health-marked", Consumer = "coding", Host = "assigned-host" },
        })
        {
            using var denied = await runner.PostAsJsonAsync(eventsPath, entry);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        for (var index = 0; index < 5; index++)
        {
            using var denied = await runner.PostAsJsonAsync(eventsPath, new ModelSelectionEvent
            {
                Kind = "executed", Consumer = "coding", ExecutionId = "unknown-selection-" + index,
                ProviderFailure = true,
            });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        Assert.Empty(ledger.Query().Events);
        Assert.Null(health.UnavailableReason("codex"));
        Assert.Null(health.UnavailableReason("claude"));

        async Task<SelectionResult> PlanAsync(string key)
        {
            using var response = await authority.PostAsJsonAsync(planPath, PlanRequest(key));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<SelectionResult>(json))!;
        }

        var reports = new List<ModelSelectionEvent>();
        for (var index = 0; index < 5; index++)
        {
            var planned = await PlanAsync("decision-" + index);
            Assert.True(planned.ShouldLaunch, planned.Reason);
            Assert.NotNull(planned.LedgerId);
            reports.Add(new ModelSelectionEvent
            {
                Kind = "executed", Consumer = "coding", ExecutionId = planned.LedgerId, ProviderFailure = true,
            });
        }
        Assert.Empty(ledger.ExecutionUsage(clock.GetUtcNow(), new HashSet<string> { project }));
        Assert.Null(health.UnavailableReason("codex"));

        using var mismatch = await authority.PostAsJsonAsync(eventsPath, reports[0] with { ExecutionProvider = "claude" });
        Assert.Equal(HttpStatusCode.Forbidden, mismatch.StatusCode);
        using var missingSelection = await authority.PostAsJsonAsync(eventsPath, reports[0] with { ExecutionId = null });
        Assert.Equal(HttpStatusCode.BadRequest, missingSelection.StatusCode);

        foreach (var report in reports)
        {
            Assert.Null(health.UnavailableReason("codex"));
            using var accepted = await authority.PostAsJsonAsync(eventsPath, report);
            accepted.EnsureSuccessStatusCode();
            Assert.True((await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("added").GetBoolean());

            using var replay = await authority.PostAsJsonAsync(eventsPath, report);
            replay.EnsureSuccessStatusCode();
            Assert.False((await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("added").GetBoolean());
        }

        Assert.Contains("error rate", health.UnavailableReason("codex"));
        Assert.Null(health.UnavailableReason("claude"));
        Assert.False((await PlanAsync("next-decision")).ShouldLaunch);
        var usage = Assert.Single(ledger.ExecutionUsage(clock.GetUtcNow(), new HashSet<string> { project }));
        Assert.Equal("codex", usage.Provider);
        Assert.Equal(5, usage.Executions);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class Clock(DateTimeOffset? start = null) : TimeProvider
    {
        private DateTimeOffset _now = start ?? DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
