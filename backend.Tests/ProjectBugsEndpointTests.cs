using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: The endpoint compares fixed stored dates with the requested range.

public sealed class ProjectBugsEndpointTests : IDisposable
{
    private static readonly DateTime Day = new(2025, 6, 10, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "project-bugs-" + Guid.NewGuid().ToString("N"));
    private readonly TimelineLog _timeline = new(NullLogger<TimelineLog>.Instance);

    [Fact]
    public async Task Reads_historical_daily_counts_and_references_for_the_requested_project()
    {
        SeedCard("demo", "still-open", "DEMO-1", TaskStates.Ready, PipelineTypes.Bug, Day.AddDays(-1));
        SeedCard("demo", "archived", "DEMO-2", TaskStates.Archive, PipelineTypes.Bug, Day.AddHours(1),
            [
                Move(Day.AddHours(8), TaskStates.HumanReview, TaskStates.Completed),
                Move(Day.AddDays(1), TaskStates.Completed, TaskStates.Ready),
                Move(Day.AddDays(2), TaskStates.Progress, TaskStates.Completed),
                Move(Day.AddDays(2).AddHours(1), TaskStates.Completed, TaskStates.Archive),
            ]);
        SeedCard("demo", "integrated", "DEMO-3", TaskStates.Ready, PipelineTypes.Feature, Day.AddDays(-9),
            [
                Move(Day.AddDays(-2), TaskStates.HumanReview, TaskStates.Completed),
                Move(Day.AddDays(1).AddHours(1), TaskStates.Completed, TaskStates.Ready),
            ]);
        SeedCard("demo", "legacy", "DEMO-4", TaskStates.Completed, PipelineTypes.Bug, Day.AddDays(-9),
            enteredLaneAt: Day.AddDays(-1));
        SeedCard("other", "foreign", "OTHER-1", TaskStates.Ready, PipelineTypes.Bug, Day.AddHours(1));

        await using var app = BuildApp();
        var registry = app.Services.GetRequiredService<ProjectRegistry>();
        var project = registry.EnsureProjectForStorage(Path.Combine(_root, "demo"), "demo", "ws-default");
        var other = registry.EnsureProjectForStorage(Path.Combine(_root, "other"), "other", "ws-default");
        var health = app.Services.GetRequiredService<HealthCheckStore>();
        var closed = new EnvironmentIncident("prod/old", "prod", "Production",
            new DateTimeOffset(2025, 6, 11, 1, 0, 0, TimeSpan.FromHours(2)), Day.AddDays(1),
            EnvironmentKind: EnvironmentKinds.Production);
        var open = closed with { Id = "prod/open", StartedAt = Day.AddDays(2), EndedAt = null };
        var stage = closed with { Id = "stage/old", EnvironmentId = "stage", EnvironmentKind = EnvironmentKinds.Staging };
        health.Save("demo", new ProjectHealthState
        {
            Environments = new()
            {
                ["prod"] = new() { IncidentHistory = [closed], LastIncident = closed, OpenIncident = open },
                ["stage"] = new() { IncidentHistory = [stage] },
            },
        });
        health.Save("other", new ProjectHealthState
        {
            Environments = new() { ["prod"] = new() { OpenIncident = closed with { Id = "prod/other" } } },
        });
        var postMerge = app.Services.GetRequiredService<PostMergeRunStore>();
        var regression = new PostMergeIncident("red", "repair-card", "FixForward", Day.AddDays(1), Day.AddDays(2),
            "merge", ["Suite.Failed"], [], OriginalTaskId: "integrated");
        postMerge.UpdateIncidents(project.Id, _ =>
            [regression, regression with { FirstRedAtUtc = Day, AttributedMerge = null },
                regression with { FirstRedAtUtc = Day, OriginalTaskId = null }]);
        postMerge.UpdateIncidents(other.Id, _ => [regression with { FirstRedAtUtc = Day }]);

        await app.StartAsync();
        using var client = app.GetTestClient();
        var response = await client.GetFromJsonAsync<ProjectBugsResponse>(
            $"/api/projects/{project.Id}/bugs?from=2025-06-10&to=2025-06-13");

        Assert.NotNull(response);
        Assert.Equal("demo", response.Project);
        Assert.Equal(new DateOnly(2025, 6, 10), response.From);
        Assert.Equal(new DateOnly(2025, 6, 13), response.To);
        Assert.Collection(response.Days,
            day => AssertDay(day, 10, ["DEMO-1"], ["DEMO-2"], ["DEMO-2"], ["prod/old"], [], []),
            day => AssertDay(day, 11, ["DEMO-1", "DEMO-2"], [], [], [], ["DEMO-2", "DEMO-3"], ["DEMO-3"]),
            day => AssertDay(day, 12, ["DEMO-1"], [], ["DEMO-2"], ["prod/open"], [], []),
            day => AssertDay(day, 13, ["DEMO-1"], [], [], [], [], []));
        Assert.Equal(4, app.Services.GetRequiredService<TaskScannerService>()
            .ScanAutomationJobsWithArchive(Path.Combine(_root, "demo")).Count);
    }

    [Fact]
    public async Task Legacy_watch_path_projects_can_read_an_empty_day()
    {
        await using var app = BuildApp();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var response = await client.GetFromJsonAsync<ProjectBugsResponse>(
            "/api/projects/demo/bugs?from=2025-06-10&to=2025-06-10");

        Assert.NotNull(response);
        AssertDay(Assert.Single(response.Days), 10, [], [], [], [], [], []);
    }

    [Theory]
    [InlineData("demo", "from=2025-06-10", HttpStatusCode.BadRequest)]
    [InlineData("demo", "from=06/10/2025&to=2025-06-11", HttpStatusCode.BadRequest)]
    [InlineData("demo", "from=2025-06-12&to=2025-06-11", HttpStatusCode.BadRequest)]
    [InlineData("unknown", "from=2025-06-10&to=2025-06-10", HttpStatusCode.NotFound)]
    public async Task Rejects_invalid_requests(string project, string query, HttpStatusCode expected)
    {
        await using var app = BuildApp();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"/api/projects/{project}/bugs?{query}");
        Assert.Equal(expected, response.StatusCode);
    }

    private static void AssertDay(ProjectBugDay day, int date, string[] open, string[] opened, string[] completed,
        string[] incidents, string[] revokes, string[] regressions)
    {
        Assert.Equal(new DateOnly(2025, 6, date), day.Date);
        AssertCount(open, day.OpenBugCards);
        AssertCount(opened, day.BugCardsOpened);
        AssertCount(completed, day.BugCardsCompleted);
        AssertCount(incidents, day.LiveAppIncidentsOpened);
        AssertCount(revokes, day.RevokesAfterAcceptance);
        AssertCount(regressions, day.GateRegressions);
    }

    private static void AssertCount(string[] expected, BugDailyCount actual)
    {
        Assert.Equal(expected.Length, actual.Count);
        Assert.Equal(expected, actual.References);
    }

    private WebApplication BuildApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Test" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var configuration = builder.Configuration;
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = Path.Combine(_root, "demo"),
            ["WatchPaths:1:Name"] = "other", ["WatchPaths:1:Path"] = Path.Combine(_root, "other"),
        });
        var scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        builder.Services.AddSingleton(scanner);
        builder.Services.AddSingleton(_timeline);
        builder.Services.AddSingleton(new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance));
        builder.Services.AddSingleton<HealthCheckStore>();
        builder.Services.AddSingleton(new PostMergeRunStore(Path.Combine(_root, "post-merge")));
        builder.Services.AddSingleton<ProjectBugsService>();
        var app = builder.Build();
        app.MapProjectBugsEndpoints();
        return app;
    }

    private void SeedCard(string project, string id, string key, string lane, string type, DateTime created,
        TimelineEvent[]? moves = null, DateTime? enteredLaneAt = null)
    {
        var folder = Path.Combine(_root, project, lane, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key, title = key, state = lane, taskType = type, createdAt = created,
            enteredLaneAt = enteredLaneAt ?? moves?.Last().Ts ?? created,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), key);
        foreach (var move in moves ?? [])
            Assert.True(_timeline.Append(folder, move));
    }

    private static TimelineEvent Move(DateTime at, string from, string to) =>
        new() { Ts = at, Kind = TimelineEventKinds.LaneChanged, Details = new() { ["from"] = from, ["to"] = to } };

    public void Dispose()
    {
        _timeline.Dispose();
        TestTempRoot.TryDelete(_root);
    }
}
