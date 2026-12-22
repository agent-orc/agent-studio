using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5318: a lane move of a card that keeps its folder publishes the card
/// into the board generation. The move used to invalidate the whole index, so
/// the next lookup in the same request waited for a scan of every card
/// (about 400 ms per lookup on 2,000 cards).
/// </summary>
public sealed class TaskIndexMovePublicationTests : IDisposable
{
    private readonly string _watchPath = Path.Combine(Path.GetTempPath(), "atp-move-publication-" + Guid.NewGuid().ToString("N"));
    private readonly TaskScannerService _scanner;
    private readonly TaskIndexCache _cache;
    private int _scans;

    public TaskIndexMovePublicationTests()
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_watchPath, state));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "move-publication",
                ["WatchPaths:0:Path"] = _watchPath,
                ["TaskIndexCache:SafetyTtlSeconds"] = "3600",
            })
            .Build();
        _scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        _cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, config, () =>
        {
            Interlocked.Increment(ref _scans);
            return _scanner.ScanAllJobsRaw();
        });
        _scanner.SetIndexCache(_cache);
    }

    public void Dispose()
    {
        _cache.Dispose();
        try { Directory.Delete(_watchPath, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void A_lane_move_is_published_without_a_workspace_scan()
    {
        var moved = Seed(1);
        Seed(2);
        Assert.Equal(TaskStates.Backlog, _scanner.FindJob("card-1", _watchPath)?.State);
        var scans = Volatile.Read(ref _scans);
        var generation = _cache.Generation;

        Move(moved, "MP-1", TaskStates.Ready);

        var card = _scanner.FindJob("card-1", _watchPath);
        Assert.Equal(TaskStates.Ready, card?.State);
        Assert.Equal(TaskStates.Backlog, _scanner.FindJob("card-2", _watchPath)?.State);
        Assert.Equal(scans, Volatile.Read(ref _scans));
        Assert.Equal(0, _cache.BlockingRefreshWaits);
        Assert.True(_cache.Generation > generation);
    }

    [Fact]
    public void A_move_to_archive_and_back_switches_the_partition()
    {
        var moved = Seed(1);
        _ = _scanner.FindJob("card-1", _watchPath);
        var scans = Volatile.Read(ref _scans);

        Move(moved, "MP-1", TaskStates.Archive);
        var archived = _cache.GetSnapshotPublication();
        Assert.DoesNotContain(archived.Live, task => task.Id == "card-1");
        Assert.Contains(archived.Archive, task => task.Id == "card-1" && task.State == TaskStates.Archive);

        Move(moved, "MP-1", TaskStates.Completed);
        var restored = _cache.GetSnapshotPublication();
        Assert.Contains(restored.Live, task => task.Id == "card-1" && task.State == TaskStates.Completed);
        Assert.DoesNotContain(restored.Archive, task => task.Id == "card-1");
        Assert.Equal(scans, Volatile.Read(ref _scans));
    }

    private void Move(string folder, string key, string state)
    {
        TaskLayoutTransition.ChangeState(_watchPath, key, state, NullLogger.Instance);
        _scanner.PublishMovedFromFolder(folder, _watchPath, "move-publication", state);
    }

    private string Seed(int number)
    {
        var key = $"MP-{number}";
        var folder = TaskStorageLayout.JobDir(_watchPath, number, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = $"card-{number}", key, title = "Moved card", state = TaskStates.Backlog, order = number,
            agent = "codex", ownerClientId = "local-default",
        }));
        TaskLayoutIndex.Upsert(_watchPath, key, TaskStorageLayout.Location(number, key), TaskStates.Backlog,
            NullLogger.Instance);
        return folder;
    }
}
