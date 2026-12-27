using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Improvements;
using AgentStudio.Projects;
using AgentStudio.Registry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every window here ends at an explicit instant, and the route never reads the clock.

/// <summary>
/// <c>GET /api/projects/{projectName}/improvements/losses</c> through the real
/// host, and the list the service computes from stored files for exact UTC windows.
/// </summary>
public sealed class ImprovementLossEndpointTests : IDisposable
{
    private static readonly DateTime Until = new(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "improvement-endpoint-" + Guid.NewGuid().ToString("N"));

    private string Tasks => Path.Combine(_root, ".orchestrator", "jobs");

    public ImprovementLossEndpointTests() => Directory.CreateDirectory(Tasks);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task The_route_answers_from_the_stored_file_and_builds_no_report()
    {
        // Resolving either report service fails the request, so a 200 proves the route calls neither.
        await using var factory = Factory(services =>
        {
            services.AddSingleton<ProjectCycleTimeService>(_ => throw new InvalidOperationException("cycle time was resolved"));
            services.AddSingleton<ProjectRunTimeService>(_ => throw new InvalidOperationException("run time was resolved"));
        });
        using var client = factory.CreateClient();
        var project = Project(factory);
        const string route = "/api/projects/Project/improvements/losses";

        var none = await Get(client, route);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("day").ValueKind);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("finishedCards").ValueKind);
        Assert.Equal(0, none.GetProperty("losses").GetArrayLength());
        Assert.Equal(["human", "dependency"], Names(none.GetProperty("excludedHours")));
        Assert.All(none.GetProperty("excludedHours").EnumerateObject(), p => Assert.Equal(JsonValueKind.Null, p.Value.ValueKind));

        var store = factory.Services.GetRequiredService<ImprovementLossStore>();
        foreach (var day in new[] { 26, 27 })
            store.Write(project.Id, new ImprovementLossList(new DateOnly(2026, 12, day),
                [new("coding.build", "Builds in coding runs", "run", day, 60, 120, -50, [])], new(2, 1), 10));

        var newest = await Get(client, route);
        Assert.Equal("2026-12-27", newest.GetProperty("day").GetString());
        Assert.Equal("Extra rounds are part of the coding hours above.", newest.GetProperty("overlapNote").GetString());
        Assert.Equal(1, newest.GetProperty("excludedHours").GetProperty("dependency").GetDouble());
        var loss = Assert.Single(newest.GetProperty("losses").EnumerateArray());
        // Exactly the published fields, in the published example and in the answer.
        var page = File.ReadAllText(Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "docs/operations/improvements.md"));
        var example = JsonSerializer.Deserialize<JsonElement>(page.Split("```json")[1].Split("```")[0]);
        Assert.Equal(["day", "excludedHours", "finishedCards", "losses", "overlapNote"], Names(newest).Order(StringComparer.Ordinal));
        Assert.Equal(Names(newest).Order(StringComparer.Ordinal), Names(example).Order(StringComparer.Ordinal));
        Assert.Equal(["key", "label", "group", "hours", "minutesPerCard", "minutesPerCardBefore", "changePercent", "examples"], Names(loss));
        Assert.Equal(Names(loss), Names(example.GetProperty("losses")[0]));
        Assert.Equal((120.0, -50.0), (loss.GetProperty("minutesPerCardBefore").GetDouble(), loss.GetProperty("changePercent").GetDouble()));

        Assert.Equal(10, newest.GetProperty("finishedCards").GetInt32());

        // A list stored before AGT-5423 has no count of finished cards and still loads.
        File.WriteAllText(Path.Combine(store.Root, project.Id, "2026-12-24.json"),
            """{"day":"2026-12-24","losses":[],"excludedHours":{"human":0,"dependency":0}}""");
        var older = await Get(client, route + "?day=2026-12-24");
        Assert.Equal(("2026-12-24", JsonValueKind.Null),
            (older.GetProperty("day").GetString(), older.GetProperty("finishedCards").ValueKind));

        var selected = await Get(client, $"/api/projects/{project.Id}/improvements/losses?day=2026-12-26");
        Assert.Equal("2026-12-26", selected.GetProperty("day").GetString());
        var missing = await Get(client, route + "?day=2026-12-25");
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("day").ValueKind);

        using var unknown = await client.GetAsync("/api/projects/Nowhere/improvements/losses");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var invalid = await client.GetAsync(route + "?day=2026-13-40");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("Invalid day '2026-13-40'. Use YYYY-MM-DD.",
            (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_list_covers_seven_full_utc_days_and_the_seven_before()
    {
        // Completed one minute before and one minute after midnight, and in the week before.
        SeedCard("AGT-1", Until.AddMinutes(-1), waitMinutes: 60, recoveryAt: Until.AddHours(-5));
        SeedCard("AGT-2", Until.AddMinutes(1), waitMinutes: 600);
        SeedCard("AGT-3", Until.AddDays(-8), waitMinutes: 120);
        await using var factory = Factory();
        var project = Project(factory);
        factory.Services.GetRequiredService<RunTimeStore>().AppendMany(
        [
            Attempt("AGT-1", "a1", Until.AddHours(-8), 3_600),
            Attempt("AGT-1", "a2", Until.AddHours(-4), 1_800),
            Attempt("AGT-2", "b1", Until, 9_000),
            Attempt("AGT-3", "c1", Until.AddDays(-8), 7_200),
        ]);

        var list = factory.Services.GetRequiredService<ImprovementLossService>()
            .Compute(project, DateOnly.FromDateTime(Until))!;

        var build = Assert.Single(list.Losses, l => l.Key == "coding.build");
        Assert.Equal((1.5, 90.0, 120.0, -25.0), (build.Hours, build.MinutesPerCard, build.MinutesPerCardBefore, build.ChangePercent));
        var wait = Assert.Single(list.Losses, l => l.Key == "wait.coding-slot");
        Assert.Equal((60.0, 120.0), (wait.MinutesPerCard, wait.MinutesPerCardBefore));
        Assert.Equal(["AGT-1"], wait.Examples);
        var conflict = Assert.Single(list.Losses, l => l.Key == "rework.conflict");
        Assert.Equal(0.5, conflict.Hours);
        Assert.Equal(["AGT-1"], conflict.Examples);

        // The page's own window keeps its tolerance for clock skew and is not served from the windows above.
        var page = factory.Services.GetRequiredService<ProjectCycleTimeService>().Build("Project", "7d", Until)!;
        Assert.Equal(["AGT-2", "AGT-1"], page.Tasks.Select(t => t.TaskKey));
        Assert.Equal(3, page.Coverage.TasksTerminal);
    }

    private static IEnumerable<string> Names(JsonElement value) => value.EnumerateObject().Select(p => p.Name);

    private static async Task<JsonElement> Get(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static ProjectRecord Project(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Project")!;

    private void SeedCard(string key, DateTime completed, int waitMinutes, DateTime? recoveryAt = null)
    {
        var folder = Path.Combine(Tasks, TaskStates.Completed, key);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        var claimed = completed.AddMinutes(-30);
        var created = claimed.AddMinutes(-waitMinutes);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state = TaskStates.Completed, order = 1, agent = "codex",
            createdAt = created, enteredLaneAt = completed,
        }, Json));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# {key}\n");
        var events = new List<TimelineEvent>
        {
            new() { Ts = created, Kind = TimelineEventKinds.PromptCreated, Details = new() { ["targetState"] = TaskStates.Ready } },
            Lane(claimed, TaskStates.Ready, TaskStates.Progress),
            Lane(completed.AddMinutes(-10), TaskStates.Progress, TaskStates.AutoReview),
            Lane(completed, TaskStates.AutoReview, TaskStates.Completed),
        };
        if (recoveryAt is { } at) events.Add(new() { Ts = at, Kind = TimelineEventKinds.IntegrationRecoveryQueued });
        File.WriteAllLines(TaskPaths.TimelineLog(folder), events.OrderBy(e => e.Ts).Select(e => JsonSerializer.Serialize(e, Json)));
    }

    private static TimelineEvent Lane(DateTime at, string from, string to) => new()
    {
        Ts = at, Kind = TimelineEventKinds.LaneChanged, Actor = "system", Details = new() { ["from"] = from, ["to"] = to },
    };

    private RunTimeBreakdown Attempt(string card, string id, DateTime start, double seconds) => new()
    {
        Kind = RunTimeAttemptKinds.Coding, AttemptId = id, TaskKey = card, WatchPath = Tasks,
        StartedAt = start, WallSeconds = seconds, HasCommandEvents = true, Finished = true,
        Categories = new Dictionary<string, double> { [RunTimeCategories.Build] = seconds },
    };

    private WebApplicationFactory<Program> Factory(Action<IServiceCollection>? services = null)
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = "local",
                ["WatchPaths:0:Name"] = "Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Tasks,
            }));
            builder.ConfigureTestServices(collection =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(collection);
                services?.Invoke(collection);
            });
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Tasks, "Project", DefaultWorkspace.Id);
        return factory;
    }
}
