using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5341: a failed index refresh keeps the folder changes it had taken, so
/// the next refresh applies them instead of the periodic reconciliation, and
/// one unreadable marker file does not fail the refresh of every card.
/// </summary>
public sealed class TaskIndexRefreshRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "index-recovery-" + Guid.NewGuid().ToString("N"));
    private readonly FlakyScanner _scanner;
    private readonly TaskIndexCache _cache;

    public TaskIndexRefreshRecoveryTests()
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "fixture",
            ["WatchPaths:0:Path"] = _root,
            ["TaskIndexCache:ReconciliationSeconds"] = "900",
        }).Build();
        _scanner = new FlakyScanner(config);
        _cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, config, new FakeTimeProvider());
        _scanner.SetIndexCache(_cache);
    }

    public void Dispose()
    {
        _cache.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void FailedRefresh_NextRefreshAppliesEveryWaitingChange()
    {
        Write(TaskStates.Ready, "one");
        Write(TaskStates.Ready, "two");
        Assert.Equal(2, _cache.GetSnapshot().Count);

        var moved = MoveToProgress("one");
        _scanner.FailNextFolderScan = true;
        _cache.Invalidate(TaskIndexCache.InvalidationSource.External, changedPath: moved);
        Assert.ThrowsAny<IOException>(() => _cache.GetSnapshot());

        // No further watcher event arrives for the moved card.
        var board = _cache.GetSnapshot();
        Assert.Equal(TaskStates.Progress, Assert.Single(board, task => task.Id == "one").State);
        Assert.Equal(TaskStates.Ready, Assert.Single(board, task => task.Id == "two").State);
    }

    [Fact]
    public void UnreadableOlderBriefOffer_DoesNotFailTheRefreshOfOtherCards()
    {
        Write(TaskStates.Ready, "one");
        var two = Write(TaskStates.Ready, "two");
        Assert.Equal(2, _cache.GetSnapshot().Count);

        var offer = Path.Combine(two, "results", "older-brief-delivery.json");
        Directory.CreateDirectory(Path.GetDirectoryName(offer)!);
        File.WriteAllText(offer, "{ not json");
        var moved = MoveToProgress("one");
        _cache.Invalidate(TaskIndexCache.InvalidationSource.External, changedPath: moved);

        var board = _cache.GetSnapshot();
        Assert.Equal(TaskStates.Progress, Assert.Single(board, task => task.Id == "one").State);
        Assert.Null(Assert.Single(board, task => task.Id == "two").OlderBriefDelivery);
    }

    [Fact]
    public void MissingEngineWaitMarker_ReadsAsAbsent()
    {
        var folder = Write(TaskStates.Progress, "waiting");
        Assert.Null(AgentStudio.Runner.EngineDecisionWaitMarker.Read(folder));
        AgentStudio.Runner.EngineDecisionWaitMarker.Write(folder, "run-1");
        Assert.Equal("run-1", AgentStudio.Runner.EngineDecisionWaitMarker.Read(folder));
        Assert.True(AgentStudio.Runner.EngineDecisionWaitMarker.Clear(folder, "run-1"));
        Assert.Null(AgentStudio.Runner.EngineDecisionWaitMarker.Read(folder));
    }

    private string MoveToProgress(string id)
    {
        var target = Path.Combine(_root, TaskStates.Progress, id);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(Path.Combine(_root, TaskStates.Ready, id), target);
        Write(TaskStates.Progress, id);
        return target;
    }

    private string Write(string lane, string id)
    {
        var folder = Path.Combine(_root, lane, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = id.ToUpperInvariant(), title = id, state = lane, order = 1,
            agent = "claude", ownerClientId = DefaultClientIdentity.Id,
        }));
        return folder;
    }

    private sealed class FlakyScanner(IConfiguration config) : TaskScannerService(config,
        NullLogger<TaskScannerService>.Instance,
        new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config))
    {
        public bool FailNextFolderScan { get; set; }

        public override TaskInfo? ScanJobFolder(string jobDir, WatchPathEntry entry, string state, bool bypassMemo = false)
        {
            if (FailNextFolderScan)
            {
                FailNextFolderScan = false;
                throw new IOException("The folder was replaced while it was read.");
            }
            return base.ScanJobFolder(jobDir, entry, state, bypassMemo);
        }
    }
}
