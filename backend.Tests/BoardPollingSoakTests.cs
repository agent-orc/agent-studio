using System.Diagnostics;
using System.Runtime;
using System.Text.Json;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4651: long run of board polling and card mutations on a seeded
/// workspace of the size seen in production (about 1,330 cards, 63 in Auto
/// Review) with the host's background services running. Reports the gen-2
/// heap after a full blocking collection at each checkpoint of a simulated
/// day. Opt-in: set AGENT_STUDIO_SOAK_ROUNDS (rounds of one simulated hour
/// each). Set AGENT_STUDIO_SOAK_CHECKPOINT_DIR to pause at each checkpoint
/// until an external heap census writes <c>checkpoint-N.done</c>.
/// </summary>
public sealed class BoardPollingSoakTests : IDisposable
{
    private const int Cards = 1_330;
    private const int AutoReviewCards = 63;
    private readonly ITestOutputHelper _output;
    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(), "board-soak-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectPath;

    public BoardPollingSoakTests(ITestOutputHelper output)
    {
        _output = output;
        _projectPath = Path.Combine(_workspace, "soak");
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Gen2_heap_stays_bounded_over_a_simulated_day_of_board_polling()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("AGENT_STUDIO_SOAK_ROUNDS"), out var rounds)
            || rounds <= 0)
            return;
        var checkpoints = Environment.GetEnvironmentVariable("AGENT_STUDIO_SOAK_CHECKPOINT_DIR");
        for (var i = 0; i < Cards; i++)
            SeedTask(i < AutoReviewCards ? TaskStates.AutoReview : TaskStates.Ready, $"soak-{i:D4}", i);

        await using var factory = BuildFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var project = factory.Services.GetRequiredService<ProjectRegistry>()
            .FindByStorageLocation(_projectPath)!;
        var scope = Uri.EscapeDataString(project.Id);
        var paths = new[]
        {
            $"/api/tasks?project={scope}",
            "/api/tasks/grouped?includeLegacyReviewLane=false",
            "/api/tasks/grouped?includeLegacyReviewLane=false&completedSummary=true",
        };
        // One simulated hour: the board polls every few seconds from a handful
        // of clients and the card set keeps changing between polls.
        const int pollsPerRound = 60;
        var samples = new List<long>();
        var random = new Random(4651);
        var timer = Stopwatch.StartNew();
        for (var round = 0; round <= rounds; round++)
        {
            if (round > 0)
            {
                for (var poll = 0; poll < pollsPerRound; poll++)
                {
                    var card = random.Next(Cards);
                    Touch(card, round * pollsPerRound + poll);
                    foreach (var path in paths)
                    {
                        using var response = await client.GetAsync(path);
                        response.EnsureSuccessStatusCode();
                        await response.Content.CopyToAsync(Stream.Null);
                    }
                    using var detail = await client.GetAsync(
                        $"/api/tasks/soak-{card:D4}/details/overview?project={scope}");
                    await detail.Content.CopyToAsync(Stream.Null);
                }
            }
            var gen2 = Gen2AfterFullCollection();
            samples.Add(gen2);
            _output.WriteLine($"round {round,3}: gen2 {gen2 / 1024.0 / 1024.0:F1} MiB; elapsed {timer.Elapsed.TotalSeconds:F0} s");
            if (checkpoints is not null) await AwaitCensus(checkpoints, round);
        }
        // Warm-up is the first quarter; the rest of the day may not keep
        // growing by more than a fraction of the warm heap.
        var warm = samples[Math.Max(1, samples.Count / 4)];
        var end = samples[^1];
        _output.WriteLine($"warm {warm} bytes; end {end} bytes");
        Assert.True(end < warm * 1.25 + 16 * 1024 * 1024,
            $"gen2 grew from {warm} to {end} bytes over {rounds} rounds");
    }

    private static long Gen2AfterFullCollection()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        return info.GenerationInfo[2].SizeAfterBytes + info.GenerationInfo[3].SizeAfterBytes;
    }

    private static async Task AwaitCensus(string directory, int round)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, $"checkpoint-{round}.ready"),
            Environment.ProcessId.ToString());
        var done = Path.Combine(directory, $"checkpoint-{round}.done");
        var deadline = Stopwatch.StartNew();
        while (!File.Exists(done) && deadline.Elapsed < TimeSpan.FromMinutes(10))
            await Task.Delay(500);
    }

    private WebApplicationFactory<Program> BuildFactory() =>
        new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["WatchPaths:0:Name"] = "Soak Project",
                    ["WatchPaths:0:Path"] = _projectPath,
                    ["WatchPaths:0:RootPath"] = _projectPath,
                }));
        });

    private void SeedTask(string state, string id, int index)
    {
        foreach (var folder in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_projectPath, folder));
        var taskFolder = Path.Combine(_projectPath, state, id);
        Directory.CreateDirectory(taskFolder);
        WriteTask(taskFolder, id, state, index, revision: 0);
    }

    private void Touch(int index, int revision)
    {
        var id = $"soak-{index:D4}";
        var state = index < AutoReviewCards ? TaskStates.AutoReview : TaskStates.Ready;
        WriteTask(Path.Combine(_projectPath, state, id), id, state, index, revision);
    }

    private static void WriteTask(string folder, string id, string state, int index, int revision) =>
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id,
            title = $"Soak card {index:D4} revision {revision}",
            state,
            order = index,
            agent = "codex",
            description = new string('x', 512) + revision,
        }));
}
