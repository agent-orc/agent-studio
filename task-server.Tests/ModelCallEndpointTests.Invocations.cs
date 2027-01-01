using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallInvocationsEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task Claude_coding_usage_accepts_a_closed_claim_and_rejects_a_different_fence()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), clock);
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        var (claim, runnerCredential, _) = await SeedLiveClaimAsync(store);
        using var runner = Client(factory, runnerCredential);
        using var owner = Client(factory, credential);
        var at = now.ToUnixTimeMilliseconds();
        var launch = Manifest(claim, at);
        var response = new OneShotResponseUsage(new string('f', 64), "claude-sonnet-4-5", 12, 5, 0, 2,
            ServiceTier: "standard");
        var delivery = new CodingModelInvocation(Guid.NewGuid().ToString("N"), launch, "claude", null, "low",
            new(at, "completed", true, new(17, 12, 5, 0, 2, null, null), [response], "session"));
        var route = $"/api/v1/runners/{RunnerId}/model-calls/invocations";
        using var wrong = await runner.PostAsJsonAsync(route, delivery with { Launch = launch with { Fence = launch.Fence + 1 } });
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        await store.MoveTaskAsync(launch.ProjectId, claim.Task!.TaskId, new("0-backlog", RunIntent: "revoke"),
            "human:owner", default);
        foreach (var expected in new[] { "committed", "replayed" })
        {
            using var accepted = await runner.PostAsJsonAsync(route, delivery);
            accepted.EnsureSuccessStatusCode();
            Assert.Equal(expected, (await accepted.Content.ReadFromJsonAsync<OneShotLedgerAck>())!.Disposition);
        }
        var coverage = (await owner.GetFromJsonAsync<OneShotCoverageRow[]>(
            $"/api/v1/projects/{launch.ProjectId}/model-calls/one-shot-usage?fromMs={at}&untilMs={at + 1}"))!;
        var invocation = Assert.Single(coverage);
        Assert.Equal(claim.Task.TaskId, invocation.TaskId);
        Assert.Equal(launch.RunId, invocation.Source.Invocation!.Correlation);
        Assert.Equal("session", invocation.Granularity);
        Assert.Equal(1, invocation.ObservedResponses);
    }

    [Fact]
    public async Task Single_request_is_priced_and_engine_publisher_is_restricted_to_live_decisions()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), new ManualTimeProvider(now));
        using var owner = Client(factory, credential);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", "project-a"));
        var scoped = await factory.Services.GetRequiredService<TaskServerStore>().CreatePrincipalAsync(
            new("engine-ledger", TaskServerPrincipalKinds.Engine, [TaskServerScopes.ModelCallsPublish]), "fixture", default);
        using var engine = Client(factory, scoped.Credential!);
        var at = now.ToUnixTimeMilliseconds();
        const string write = "/api/v1/model-calls/invocations";
        const string reads = "/api/v1/projects/project-a/model-calls";
        var context = new ModelInvocationContext("decision-job", null, "project-a", null, "batch-01", Mode: "live");
        var response = new OneShotResponseUsage(new string('f', 64), "gpt-6-sol", 150, 100, null, 50, 25,
            "standard", SingleRequest: true, PromptTokens: 250, RequestStartedAtMs: at - 1000);
        var usage = new ModelInvocationUsage(at, "completed", true, null, [response]);
        var delivery = new ModelInvocationDelivery(Guid.NewGuid().ToString("N"), "engine-ledger", "host-a", "codex",
            "gpt-6-sol", "low", null, context, usage);
        using var forbidden = await engine.PostAsJsonAsync(write, delivery with { Context = context with { Kind = "team-member" } });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var accepted = await engine.PostAsJsonAsync(write, delivery);
        accepted.EnsureSuccessStatusCode();
        var page = (await owner.GetFromJsonAsync<ModelCallWindow>($"{reads}/query?fromMs={at}&untilMs={at+1}"
            + $"&card=PROJECT-SHARED&run={int.MaxValue - 3}"))!;
        var detail = (await owner.GetFromJsonAsync<ModelCallDetail>($"{reads}/{Assert.Single(page.Responses).Id}"))!;
        Assert.Equal("single-request", detail.UsageBasis);
        Assert.Equal(250, detail.PromptTokens);
        Assert.Equal(100, detail.CachedInput);
        Assert.Equal(25, detail.Reasoning);
        Assert.Equal(at - 1000, detail.PricingFacts!.RequestStartedAtMs);
        Assert.Equal("priced", detail.PriceStatus);
        Assert.Equal("unknown", detail.ProviderPointsStatus);
    }

    [Fact]
    public async Task Invocation_publish_preserves_claim_scope_and_receipt_granularity_across_replay()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), new ManualTimeProvider(now));
        using var owner = Client(factory, credential);
        await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
        await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", "project-a"));
        await PostAsync(owner, "/api/v1/projects/project-a/tasks", new CreateTaskRequest("Card", TaskKey: "AGT-1"));
        var scoped = await factory.Services.GetRequiredService<TaskServerStore>().CreatePrincipalAsync(
            new("ledger-producer", TaskServerPrincipalKinds.Studio, [TaskServerScopes.ModelCallsPublish]), "fixture", default);
        using var producer = Client(factory, scoped.Credential!);
        var at = now.ToUnixTimeMilliseconds();
        const string write = "/api/v1/model-calls/invocations";
        const string reads = "/api/v1/projects/project-a/model-calls";
        var window = $"fromMs={at}&untilMs={at + 1}";
        var card = new ModelInvocationContext("card-chat", "ledger-workspace", "project-a", "AGT-1", "turn-a",
            ManifestId: "chat-manifest", ManifestRevision: "v1", SelectionId: "selection-a");
        var counters = new OneShotTurnCoverage(17, 12, 5, null, 2, null, null);
        var response = new OneShotResponseUsage(new string('e', 64), "claude-sonnet-4-5", 12, 5, 0, 2,
            ServiceTier: "standard");
        ModelInvocationDelivery Delivery(ModelInvocationContext context, string cli, ModelInvocationUsage usage) =>
            new(Guid.NewGuid().ToString("N"), "runner-a", "host-a", cli, null, null,
                $"launch-hmac-v1:{new string('b', 64)}", context, usage);

        var fallback = Delivery(card, "claude", new(at, "completed", true, null, [response]));
        using var denied = await owner.PostAsJsonAsync(write, fallback);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await Upload(Delivery(card, "codex", new(at, "failed", true, counters, [])), "committed");
        await Upload(fallback, "committed");
        await Upload(fallback, "replayed");
        await Upload(fallback with { Usage = fallback.Usage with { Outcome = "failed" } }, "quarantined");
        await Upload(Delivery(card with { Kind = "decision-job", Correlation = "decision-a", Mode = "shadow" },
            "codex", new(at, "completed", true, counters, [])), "committed");
        await Upload(Delivery(card with { Kind = "research", Correlation = "session-a" },
            "gemini", new(at, "completed", true, null, [], "session")), "committed");
        await Upload(Delivery(card with { Kind = "coding", Correlation = "session-b" },
            "claude", new(at, "completed", true, counters, [], "session")), "committed");
        await Upload(Delivery(new("team-member", "ledger-workspace", null, null, "occurrence", TeamMember: "guardian"),
            "claude", new(at, "completed", true, counters, [])), "committed");
        await Upload(Delivery(new("workspace-chat", "ledger-workspace", null, null, "workspace-turn"),
            "codex", new(at, "completed", true, counters, [])), "committed");

        var summary = (await owner.GetFromJsonAsync<ModelCallWindow>($"{reads}/query?{window}&card=AGT-1"))!;
        Assert.Equal(1, summary.Totals.Calls);
        Assert.Equal(1, summary.Totals.PricedCalls);
        Assert.Equal(new ModelCallOneShotCoverage(2, 1, 1), summary.OneShotCoverage);
        var group = Assert.Single(summary.Groups);
        Assert.Equal("Chat and orchestrator sessions", group.Label);
        var page = (await owner.GetFromJsonAsync<ModelCallWindow>($"{reads}/query?{window}&card=AGT-1&run={group.Key}"))!;
        var detail = (await owner.GetFromJsonAsync<ModelCallDetail>($"{reads}/{Assert.Single(page.Responses).Id}"))!;
        Assert.Equal(card, detail.OneShotSource!.Invocation);
        Assert.Equal("unknown", detail.ProviderPointsStatus);
        var project = (await owner.GetFromJsonAsync<OneShotCoverageRow[]>($"{reads}/one-shot-usage?{window}"))!;
        Assert.Equal("shadow", Assert.Single(project, row => row.Source.Invocation?.Kind == "decision-job").Source.Invocation!.Mode);
        Assert.Equal("usage-gap", Assert.Single(project, row => row.Source.Cli == "gemini").Granularity);

        using var crossWorkspace = await producer.PostAsJsonAsync(write, fallback with
        {
            Context = card with { Workspace = "different-workspace" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, crossWorkspace.StatusCode);

        async Task Upload(ModelInvocationDelivery invocation, string expected)
        {
            using var result = await producer.PostAsJsonAsync(write, invocation);
            result.EnsureSuccessStatusCode();
            Assert.Equal(expected, (await result.Content.ReadFromJsonAsync<OneShotLedgerAck>())!.Disposition);
        }
    }
}
