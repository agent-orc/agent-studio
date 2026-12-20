using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallStandingEndpointTests : ModelCallEndpointTestBase
{
    [Fact]
    public async Task Standing_views_reconcile_creation_coding_review_remediation_and_integration()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, credential);
        var tasks = factory.Services.GetRequiredService<TaskServerStore>();
        var (claim, _, other) = await SeedLiveClaimAsync(tasks);
        var card = claim.Task!;
        var project = await tasks.RequireProjectAsync(card.ProjectId, default);
        var ledger = factory.Services.GetRequiredService<ModelCallStore>();
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();

        const string model = "gpt-6.2-sol";
        const string creationModel = "claude-sonnet-4-5";
        var shot = new OneShotCallSource("creation", "tag-runner", "tag-host", "claude", creationModel, "low",
            "auto-tag", null, "test", "", null, null, "completed");
        var creation = new OneShotCallAuthority(project.WorkspaceId, project.ProjectId, card.TaskId, card.TaskKey,
            at, at + 1000, shot);
        await ledger.IngestOneShotAsync(creation, new("tag-runner", InstanceId, "creation", "claim", at,
            "completed", true, null, [new(new string('f', 64), creationModel, 100, 10, 0, 20, ServiceTier: "standard")]), default);

        clock.Advance(TimeSpan.FromSeconds(1));
        var measured = Enumerable.Range(1, 12).Select(i => new HistoricalModelCall(card.TaskKey, 1, i, at + i,
            1, i < 11 ? "wait" : "work", model, "medium", 100, 10, 20, null, ServiceTier: "standard")).ToArray();
        await ledger.ImportAsync(project, new(ModelCallStore.MeasuredNight, measured),
            new Dictionary<string, string> { [card.TaskKey] = card.TaskId }, "fixture", default);

        var findings = new[] { "finding-one", "finding-two" };
        await ObserveAsync('a', 100, "review-host", "aspect-quality", new(ModelCallCause.Initial), review: true);
        await ObserveAsync('b', 200, HostId, "coding",
            new(ModelCallCause.BlockingFinding, DecisionId: "decision", FindingIds: findings, Round: 1));
        await ObserveAsync('c', 300, "gate-host", "integration-conflict", new(ModelCallCause.MergeConflict));

        var root = $"/api/v1/projects/{project.ProjectId}/model-calls";
        var window = $"fromMs={at}&untilMs={at + 500}";
        var pipeline = (await owner.GetFromJsonAsync<ModelCallStandingView>($"{root}/pipeline?{window}"))!;
        var pin = $"&snapshot={pipeline.Snapshot}";
        var lifecycle = (await owner.GetFromJsonAsync<ModelCallStandingView>($"{root}/lifecycle?{window}&card={card.TaskKey}{pin}"))!;
        Assert.Equal(16, pipeline.Totals.Calls);
        Assert.Equal(pipeline.Totals, lifecycle.Totals);
        Assert.Equal(lifecycle.Totals.ListUsd, lifecycle.Rows.Sum(row => row.Totals?.ListUsd));
        Assert.Null(lifecycle.Other);
        Assert.Contains(lifecycle.Rows, row => row.Step == "card-created" && row.Totals is null);
        Assert.Contains(lifecycle.Rows, row => row.Step == "auto-tag" && row.Executions == 1 && row.Totals is null);
        Assert.Contains(lifecycle.Rows, row => row.Step == "aspect-quality" && row.Totals?.Calls == 1);
        Assert.Contains(lifecycle.Rows, row => row.Step == "integration-conflict" && row.Totals?.Calls == 1);
        var remediation = Assert.Single(lifecycle.Rows, row => row.Provenance?.Trigger.SharedFindingCost is true);
        Assert.Equal(findings, remediation.Provenance!.Trigger.FindingIds);
        var target = remediation.Example!;
        var detail = (await owner.GetFromJsonAsync<ModelCallDetail>($"{root}/{target.Response}?snapshot={pipeline.Snapshot}"))!;
        Assert.True(detail.LiveSource!.Provenance!.Trigger.SharedFindingCost);
        var waiting = Assert.Single(Assert.Single(pipeline.Rows, row => row.Host == "agent-runner-01").Waiting!);
        Assert.Equal(("AGT-4375 research classifier", 10L, 1200L), (waiting.Classifier, waiting.Responses, waiting.KnownTokens));
        var scoped = (await owner.GetFromJsonAsync<ModelCallWindow>(
            $"{root}/explore?{window}{pin}&host=agent-runner-01&step=coding&kind=wait"))!;
        Assert.Equal(waiting.Responses, scoped.Totals.Calls);
        Assert.Equal(HttpStatusCode.Conflict,
            (await owner.GetAsync($"{root}/pipeline?{window}&snapshot=0.0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.GetAsync($"/api/v1/projects/{other}/model-calls/lifecycle?{window}&card={card.TaskKey}")).StatusCode);

        async Task ObserveAsync(char id, long offset, string host, string step, ModelCallTrigger trigger, bool review = false)
        {
            var launch = Manifest(claim, at + offset) with
            {
                StreamId = new string(id, 64), HostId = host, Fence = claim.Lease!.Fence + offset,
                RunId = $"run-{id}", ReviewStepId = review ? step : null,
            };
            var authority = new CodexCallAuthority(project, card.TaskId, card.TaskKey, host, RunnerId, at, null,
                new(trigger, StepId: step, Aspect: review ? "quality" : null));
            await ledger.IngestCodexAsync(authority, new(1, launch,
                [Response(1, at + offset, id) with { ServiceTier = "standard" }],
                new(at + offset, at + offset, 0, null, null, "closed")), default);
        }
    }
}
