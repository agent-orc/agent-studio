using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallDecisionCostsEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task Decision_cost_counts_explicit_triggers_and_deduplicates_overlapping_consequences()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), new ManualTimeProvider(now));
        using var owner = Client(factory, credential);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", "project-a"));
        await PostAsync(owner, "/api/v1/projects/project-a/tasks", new CreateTaskRequest("Follow-up card", TaskKey: "AGT-1"));
        var scoped = await factory.Services.GetRequiredService<TaskServerStore>().CreatePrincipalAsync(
            new("ledger", TaskServerPrincipalKinds.Studio, [TaskServerScopes.ModelCallsPublish, TaskServerScopes.TasksRead]),
            "fixture", default);
        using var studio = Client(factory, scoped.Credential!);
        const string decision = "DEC-AGT-1";
        var at = now.ToUnixTimeMilliseconds();

        await Publish("call-a", "brief-check", decision, 12);
        await Publish("call-b", "brief-check", decision, 20);
        await Publish("call-c", "steward", decision, 30);
        await Publish("follow-up", null, null, 40, "AGT-1");

        const string path = "/api/v1/model-calls/decision-cost?project=project-a";
        var targets = new DecisionCostLedgerTarget[] { new("card", "AGT-1", "AGT-1"),
            new("round", "follow-up", "AGT-1", "follow-up") };
        using var browser = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new DecisionCostLedgerRequest(decision, targets)),
        };
        browser.Headers.Add(TaskServerProtocol.BrowserRequestHeader, "1");
        using var denied = await studio.SendAsync(browser);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var response = await studio.PostAsJsonAsync(path, new DecisionCostLedgerRequest(decision, targets));
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<DecisionCostLedgerResult>())!;
        Assert.Equal(2, result.ByDecider.Count);
        Assert.Equal(36, result.ByDecider.Single(group => group.Key == "brief-check").Totals.Tokens);
        Assert.Equal(32, result.ByDecider.Single(group => group.Key == "steward").Totals.Tokens);
        Assert.Equal(3, result.ByDecider.Sum(group => group.Totals.Calls));
        Assert.All(result.ByDecider, group => Assert.True(group.Totals.ListUsd > 0));
        Assert.Equal(2, result.ByTarget.Count);
        Assert.Equal(42, result.ByTarget.Single(group => group.Key == "card:AGT-1").Totals.Tokens);
        Assert.Equal(1, result.Consequences.Calls);
        Assert.Equal(42, result.Consequences.Tokens);

        async Task Publish(string correlation, string? decider, string? id, long input, string? card = null)
        {
            var context = new ModelInvocationContext("decision-job", null, "project-a", card, correlation,
                Mode: "live", DecisionId: id, Decider: decider);
            var alias = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(correlation)));
            var call = new OneShotResponseUsage(alias, "gpt-6-sol", input, 0, null, 2, null,
                "standard", SingleRequest: true, PromptTokens: input, RequestStartedAtMs: at - 1000);
            var delivery = new ModelInvocationDelivery(Guid.NewGuid().ToString("N"), "studio", "host-a", "codex",
                "gpt-6-sol", null, null, context, new(at, "completed", true, null, [call]));
            using var acknowledgement = await studio.PostAsJsonAsync("/api/v1/model-calls/invocations", delivery);
            acknowledgement.EnsureSuccessStatusCode();
        }
    }
}
