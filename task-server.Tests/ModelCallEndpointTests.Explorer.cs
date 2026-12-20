using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallExplorerEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task Explorer_reconciles_dimensions_time_buckets_and_children_and_pins_the_snapshot()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, credential);
        var (claim, _, other) = await SeedLiveClaimAsync(factory.Services.GetRequiredService<TaskServerStore>());
        var project = claim.Task!.ProjectId;
        var ledger = factory.Services.GetRequiredService<ModelCallStore>();
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var live = await SeedExplorerCalls(factory, claim, at);
        clock.Advance(TimeSpan.FromHours(5));
        var projectDto = await factory.Services.GetRequiredService<TaskServerStore>().RequireProjectAsync(project, default);
        var batch = new HistoricalModelCallBatch(new string('e', 64), Enumerable.Range(1, 101).Select(ordinal =>
            new HistoricalModelCall("AGT-1", 1, ordinal, at + 3_600_000, 1, "work", $"gpt-other-{ordinal}",
                "medium", ordinal, 0, 1, null)).ToArray());
        var cards = new Dictionary<string, string> { ["AGT-1"] = claim.Task.TaskId };
        await ledger.ImportAsync(projectDto, batch, cards, "test", default);

        var route = $"/api/v1/projects/{project}/model-calls/explore?fromMs={at}&untilMs={at + 7_200_000}";
        var models = (await owner.GetFromJsonAsync<ModelCallWindow>(route + "&group=model&series=true"))!;
        var evidence = Assert.IsType<ModelCallExplorerCoverage>(models.Explorer);
        Assert.Equal(104, models.Totals.Calls);
        Assert.Equal(100, models.Groups.Count);
        Assert.NotNull(models.Other);
        Assert.Equal(models.Totals.Calls, models.Groups.Sum(group => group.Totals.Calls) + models.Other.Calls);
        Assert.Equal(models.Totals.Tokens, models.Groups.Sum(group => group.Totals.Tokens) + models.Other.Tokens);
        Assert.Equal(models.Totals.Tokens, evidence.Series.Sum(bucket => bucket.Totals.Tokens));
        Assert.Equal(new long[] { 0, 3_600_000 }, evidence.Series.Select(bucket => bucket.OffsetMs));
        Assert.Equal(new ModelCallPointTotal("credits", 3.25m, 1), Assert.Single(evidence.ProviderPoints));

        var pinned = route + "&snapshot=" + evidence.Snapshot;
        var liveScope = pinned + $"&host={HostId}&cause=BlockingFinding&step=coding&level=high&model=gpt-6.2-sol";
        var hosts = (await owner.GetFromJsonAsync<ModelCallWindow>(pinned + "&group=host"))!;
        Assert.Contains(hosts.Groups, group => group.Key == "unknown" && group.Totals.Calls == 101);
        Assert.Contains(hosts.Groups, group => group.Key == HostId && group.Totals.Calls == 3);
        var filtered = (await owner.GetFromJsonAsync<ModelCallWindow>(liveScope + "&kind=wait&bucket=0"))!;
        Assert.Equal(1, filtered.Totals.Calls);
        var card = Assert.Single(filtered.Groups);
        var byCard = (await owner.GetFromJsonAsync<ModelCallWindow>(liveScope + $"&kind=wait&bucket=0&card={card.Key}"))!;
        Assert.Equal(filtered.Totals, byCard.Totals);
        var run = Assert.Single(byCard.Groups);
        var responsePath = liveScope + $"&kind=wait&bucket=0&card={card.Key}&run={run.Key}";
        var byRun = (await owner.GetFromJsonAsync<ModelCallWindow>(responsePath))!;
        Assert.Equal(run.Totals, byRun.Totals);
        var response = Assert.Single(byRun.Responses);
        Assert.Equal(live.Id, response.Id);
        Assert.Equal(response.ListUsd, byRun.Totals.ListUsd);
        Assert.Equal(response, Assert.Single((await owner.GetFromJsonAsync<ModelCallWindow>(
            responsePath + $"&selectedResponse={response.Id}"))!.Responses));
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(route + "&group=unsafe")).StatusCode);
        Assert.Equal(0, (await owner.GetFromJsonAsync<ModelCallWindow>(route.Replace(project, other)))!.Totals.Calls);

        await ledger.ImportAsync(projectDto, batch, cards, "test", default);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(pinned)).StatusCode);
        await ledger.ImportAsync(projectDto, batch with { Calls = [batch.Calls[0] with { Revision = 2, Output = 3 }] },
            cards, "test", default);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.GetAsync(pinned)).StatusCode);
    }

    [Fact]
    public async Task Scenario_counts_overlap_once_and_keeps_unpriced_responses_out_of_usd_delta()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, credential);
        var (claim, _, other) = await SeedLiveClaimAsync(factory.Services.GetRequiredService<TaskServerStore>());
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var anchor = await SeedExplorerCalls(factory, claim, at);
        var project = claim.Task!.ProjectId;
        var root = $"/api/v1/projects/{project}/model-calls";
        var store = factory.Services.GetRequiredService<TaskServerStore>();
        var ledger = factory.Services.GetRequiredService<ModelCallStore>();
        var standalone = new HistoricalModelCall("AGT-1", 1, 1, at, 1, "work", "gpt-6.2-sol", "high",
            100, 60, 10, 2, ServiceTier: "standard");
        await ledger.ImportAsync(await store.RequireProjectAsync(project, default), new(new string('d', 64), [standalone]),
            new Dictionary<string, string> { ["AGT-1"] = claim.Task.TaskId }, "test", default);
        var request = new ModelCallScenarioRequest(at, at + 5000, RemoveWaiting: true, LinkedResponse: anchor.Id);
        async Task<ModelCallScenarioResult> Calculate(ModelCallScenarioRequest value)
        {
            using var response = await owner.PostAsJsonAsync(root + "/what-if", value);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<ModelCallScenarioResult>())!;
        }

        var result = await Calculate(request);
        Assert.Equal((4L, 3L, 3L, 2L, 2L), (result.Baseline.Calls, result.Baseline.PricedCalls,
            result.RemovedCalls, result.WaitingMatches, result.Overlap));
        Assert.Equal(3, result.RoundMatches);
        Assert.Equal(1, result.Scenario.Calls);
        Assert.Equal(3, result.ComparableCalls);
        Assert.Equal(result.Scenario.ListUsd - result.Baseline.ListUsd, result.ComparableDeltaUsd);

        var unpriceable = await Calculate(request with { LinkedResponse = null, RemoveWaiting = false, TargetModel = "gpt-unknown-tariff" });
        Assert.Equal(4, unpriceable.Scenario.Calls);
        Assert.Equal(0, unpriceable.Scenario.PricedCalls);
        Assert.Equal(440, unpriceable.Scenario.UnpricedKnownTokens);
        Assert.Null(unpriceable.ComparableDeltaUsd);
        var rerouted = await Calculate(request with { LinkedResponse = null, RemoveWaiting = false, TargetModel = "gpt-6.2-astra" });
        Assert.Equal(3, rerouted.Scenario.PricedCalls);
        Assert.True(rerouted.ComparableDeltaUsd > 0);
        var levelOnly = await Calculate(request with { LinkedResponse = null, RemoveWaiting = false, TargetLevel = "low" });
        Assert.Equal(result.Baseline, levelOnly.Scenario);
        Assert.Equal(0m, levelOnly.ComparableDeltaUsd);

        using var wrongScope = await owner.PostAsJsonAsync(root.Replace(project, other) + "/what-if", request);
        Assert.Equal(HttpStatusCode.BadRequest, wrongScope.StatusCode);
        using var invalidSnapshot = await owner.PostAsJsonAsync(root + "/what-if", request with { Snapshot = "0.0" });
        Assert.Equal(HttpStatusCode.Conflict, invalidSnapshot.StatusCode);
    }

}

public abstract partial class ModelCallEndpointTestBase
{
    private protected static async Task<ModelCallRow> SeedExplorerCalls(Factory factory, ClaimResponse claim, long at, string state = "closed")
    {
        var ledger = factory.Services.GetRequiredService<ModelCallStore>();
        var project = await factory.Services.GetRequiredService<TaskServerStore>().RequireProjectAsync(claim.Task!.ProjectId, default);
        var launch = Manifest(claim, at);
        var round = new ModelCallTrigger(ModelCallCause.BlockingFinding, DecisionId: "linked-decision", Round: 1);
        var authority = new CodexCallAuthority(project, claim.Task.TaskId, claim.Task.TaskKey, HostId, RunnerId, at, null,
            new(round, StepId: "coding"));
        var priced = Response(1, at, 'a') with
        {
            Kind = "wait", ClassificationReason = "wait-operation", ServiceTier = "standard",
            PricingFacts = new(ProviderPoints: new(3.25m, "credits")),
        };
        var other = Response(2, at, 'b') with { ServiceTier = "standard" };
        var unpriced = Response(3, at, 'd') with { Kind = "status", ClassificationReason = "status-operation" };
        await ledger.IngestCodexAsync(authority, new(1, launch, [priced, other, unpriced],
            new(at, at, 0, null, null, state)), default);
        var runs = await ledger.QueryAsync(project, at, at + 1, claim.Task.TaskKey, null, null, default);
        var run = int.Parse(Assert.Single(runs.Groups).Key, System.Globalization.CultureInfo.InvariantCulture);
        var rows = await ledger.QueryAsync(project, at, at + 1, claim.Task.TaskKey, run, null, default, explorer: new() { Kind = "wait" });
        return Assert.Single(rows.Responses);
    }
}
