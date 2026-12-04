using System.Net;
using System.Net.Http.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallEndpointTests
{
    [Fact]
    public async Task Report_query_matches_explorer_and_keeps_source_gaps_and_unknown_prices()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 28, 0, 0, 0, TimeSpan.Zero));
        await using var factory = new Factory(data.Path, credential, Guid.NewGuid().ToString("N"), clock);
        using var owner = Client(factory, credential);
        var tasks = factory.Services.GetRequiredService<TaskServerStore>();
        var (claim, _, other) = await SeedLiveClaimAsync(tasks);
        var project = claim.Task!.ProjectId;
        var scope = await tasks.RequireProjectAsync(project, default);
        var ledger = factory.Services.GetRequiredService<ModelCallStore>();
        var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
        await SeedExplorerCalls(factory, claim, at, "open");
        // Exercise both UTC edges of a 25-hour report window.
        var from = at - 7_200_000;
        var until = from + 25 * 3_600_000;
        clock.Advance(TimeSpan.FromDays(2));
        var batch = new HistoricalModelCallBatch(new string('f', 64), [
            new("AGT-1", 1, 1, from - 1, 1, "work", "unlisted-model", "medium", 100, 0, 1, null),
            new("AGT-1", 1, 2, from, 1, "work", "unlisted-model", "medium", 100, 0, 1, null),
            new("AGT-1", 1, 3, until - 1, 1, "work", "unlisted-model", "medium", 100, 0, 1, null),
            new("AGT-1", 1, 4, until, 1, "work", "unlisted-model", "medium", 100, 0, 1, null),
        ]);
        var cards = new Dictionary<string, string> { ["AGT-1"] = claim.Task.TaskId };
        await ledger.ImportAsync(scope, batch, cards, "test", default);

        var root = $"/api/v1/projects/{project}/model-calls";
        var window = $"?fromMs={from}&untilMs={until}";
        var report = (await owner.GetFromJsonAsync<ModelCallReportQuery>(root + "/report-query" + window))!;
        var snapshot = report.Window.Explorer!.Snapshot;
        var explorer = (await owner.GetFromJsonAsync<ModelCallWindow>(root + "/explore" + window + "&snapshot=" + snapshot))!;
        Assert.Equal(explorer.Totals, report.Window.Totals);
        Assert.Equal(5, report.Window.Totals.Calls);
        Assert.True(report.Window.Totals.PricedCalls < 5);
        Assert.True(report.Window.Totals.UnpricedTokens >= 202);
        Assert.Equal(5, Assert.Single(report.Evidence.TopCards).Totals.Calls);
        Assert.Equal(1, Assert.Single(report.Evidence.Sources).LaggingStreams);
        Assert.Equal(1, Assert.Single(report.Evidence.FindingRounds).Rounds);
        Assert.All(report.Evidence.Breakdowns, group =>
            Assert.Equal(5, group.Groups.Sum(row => row.Totals.Calls) + (group.Other?.Calls ?? 0)));

        var otherReport = (await owner.GetFromJsonAsync<ModelCallReportQuery>(root.Replace(project, other) + "/report-query" + window))!;
        Assert.Equal(0, otherReport.Window.Totals.Calls);
        Assert.Null(otherReport.Window.Totals.ListUsd);
        await ledger.ImportAsync(scope, batch, cards, "test", default);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(root + "/report-query" + window + "&snapshot=" + snapshot)).StatusCode);

        await ledger.ImportAsync(scope, batch with { Calls = [batch.Calls[1] with { Revision = 2, Output = 3 }] }, cards, "test", default);
        Assert.Equal(HttpStatusCode.Conflict,
            (await owner.GetAsync(root + "/report-query" + window + "&snapshot=" + snapshot)).StatusCode);
        var late = (await owner.GetFromJsonAsync<ModelCallReportQuery>(root + "/report-query" + window))!;
        Assert.Equal(report.Window.Totals.Tokens + 2, late.Window.Totals.Tokens);
    }
}
