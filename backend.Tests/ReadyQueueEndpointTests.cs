using System.Net.Http.Json;
using System.Text.Json;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the fixed lane-entry time is only compared with itself.

/// <summary>
/// AGT-4775: <c>GET /api/tasks/ready-queue</c> answers Ready in the remote
/// claim's order, and a lane reorder addressed by card key, as
/// <c>studio-op top</c> sends it, shows up in that order.
/// </summary>
public sealed class ReadyQueueEndpointTests : IDisposable
{
    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "ready-queue-endpoint-" + Guid.NewGuid().ToString("N"));
    private readonly string _alphaPath;
    private readonly string _betaPath;

    public ReadyQueueEndpointTests()
    {
        _alphaPath = Path.Combine(_workspace, "alpha");
        _betaPath = Path.Combine(_workspace, "beta");
        SeedTask(_alphaPath, "alpha-one", "ALP-1", 1);
        SeedTask(_alphaPath, "alpha-two", "ALP-2", 2);
        SeedTask(_alphaPath, "alpha-unplaced", "ALP-3", 999);
        SeedTask(_betaPath, "beta-one", "BET-1", 5);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task ReadyQueue_InterleavesProjectsByRankAndFiltersByProject()
    {
        await using var factory = BuildFactory();
        using var client = CreateClient(factory);

        Assert.Equal(["ALP-1", "BET-1", "ALP-2", "ALP-3"], await Keys(client, null));
        var alpha = await Cards(client, "Alpha Project");
        Assert.Equal(["ALP-1", "ALP-2", "ALP-3"], alpha.Select(card => card.GetProperty("key").GetString()));
        Assert.Equal([1, 2, 3], alpha.Select(card => card.GetProperty("projectPosition").GetInt32()));
        Assert.Equal("alpha-one", alpha[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Reorder_ByCardKey_IsTheReadyQueueOrder()
    {
        await using var factory = BuildFactory();
        using var client = CreateClient(factory);

        using var reorder = await client.PostAsJsonAsync("/api/tasks/reorder", new
        {
            jobs = new[] { "ALP-3", "ALP-1", "ALP-2" }.Select(key => new { jobId = key, watchPath = _alphaPath }),
        });

        reorder.EnsureSuccessStatusCode();
        Assert.Equal(["ALP-3", "ALP-1", "ALP-2"], await Keys(client, "Alpha Project"));

        // The remote claim orders its candidates with the same guard call.
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var settings = factory.Services.GetRequiredService<ProjectSettingsService>();
        var claimOrder = factory.Services.GetRequiredService<AgentStudio.Runner.OverlapDispatchGuard>().Order(
            scanner.GetLiveSnapshotWithReferenceIndex().Live.Where(t => t.State == TaskStates.Ready),
            settings.Get, path: "remote-claim");
        Assert.Equal(await Keys(client, null), claimOrder.Select(t => t.Key).ToArray());
        Assert.Equal("ALP-3", claimOrder[0].Key);
    }

    [Fact]
    public async Task Move_InsideReadyWithTargetIndex_IsTheReadyQueueOrder()
    {
        var entered = new DateTime(2026, 11, 3, 4, 5, 6, DateTimeKind.Utc);
        SeedTask(_alphaPath, "alpha-unplaced", "ALP-3", 999, entered);
        await using var factory = BuildFactory();
        using var client = CreateClient(factory);

        using var move = await client.PostAsJsonAsync("/api/tasks/ALP-3/move",
            new { targetState = TaskStates.Ready, targetIndex = 0 });

        Assert.Equal(System.Net.HttpStatusCode.OK, move.StatusCode);
        var cards = await Cards(client, "Alpha Project");
        Assert.Equal(["ALP-3", "ALP-1", "ALP-2"], cards.Select(card => card.GetProperty("key").GetString()));
        Assert.Equal(entered, cards[0].GetProperty("enteredLaneAt").GetDateTime().ToUniversalTime());
        var timeline = TaskPaths.TimelineLog(Path.Combine(_alphaPath, TaskStates.Ready, "alpha-unplaced"));
        Assert.DoesNotContain(TimelineEventKinds.LaneChanged,
            File.Exists(timeline) ? await File.ReadAllTextAsync(timeline) : "");
    }

    private static async Task<string?[]> Keys(HttpClient client, string? project)
        => (await Cards(client, project)).Select(card => card.GetProperty("key").GetString()).ToArray();

    private static async Task<JsonElement[]> Cards(HttpClient client, string? project)
    {
        var route = project is null ? "/api/tasks/ready-queue" : $"/api/tasks/ready-queue?project={Uri.EscapeDataString(project)}";
        using var response = await client.GetAsync(route);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("cards").EnumerateArray().Select(card => card.Clone()).ToArray();
    }

    private WebApplicationFactory<Program> BuildFactory() =>
        new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["WatchPaths:0:Name"] = "Alpha Project",
                    ["WatchPaths:0:Path"] = _alphaPath,
                    ["WatchPaths:0:RootPath"] = _alphaPath,
                    ["WatchPaths:1:Name"] = "Beta Project",
                    ["WatchPaths:1:Path"] = _betaPath,
                    ["WatchPaths:1:RootPath"] = _betaPath,
                }));
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private static void SeedTask(string watchPath, string id, string key, int order, DateTime? enteredLaneAt = null)
    {
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(watchPath, state));

        var taskFolder = Path.Combine(watchPath, TaskStates.Ready, id);
        Directory.CreateDirectory(taskFolder);
        File.WriteAllText(Path.Combine(taskFolder, "task.json"), JsonSerializer.Serialize(new
        {
            id,
            key,
            title = id,
            state = TaskStates.Ready,
            order,
            enteredLaneAt,
            agent = "codex",
        }));
    }
}
