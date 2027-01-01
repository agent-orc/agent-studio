using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Pins the F45 restscope acceptance criterion "Lane-Wechsel = reine
/// Metadata-/Index-Mutation, kein FS-Move": a lane change must rewrite
/// <c>task.json.state</c> and the <c>by-state</c> index while leaving the task's
/// physical folder (<c>jobs/&lt;bucket&gt;/&lt;key&gt;</c>) exactly where it is.
/// Fixtures are built by running the real migrator so the starting state is a
/// genuine migrated layout, not a hand-rolled one.
/// </summary>
public class TaskLayoutTransitionTests : IDisposable
{
    private readonly string _root;

    public TaskLayoutTransitionTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "atp-layout-trans-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public void ChangeState_RewritesStateAndIndex_WithoutMovingFolder()
    {
        SeedLaneTask(TaskStates.Ready, "task-a", "TST-10");
        Migrate();

        var folder = Path.Combine(_root, "tasks", "000", "TST-10");
        Assert.True(Directory.Exists(folder));

        var result = TaskLayoutTransition.ChangeState(_root, "TST-10", TaskStates.Progress, NullLogger.Instance);

        Assert.True(result.Changed);
        Assert.Equal(TaskStates.Ready, result.FromState);
        Assert.Equal(TaskStates.Progress, result.ToState);
        Assert.Equal("000/TST-10", result.Location);

        // Authority: task.json.state flipped.
        Assert.Equal(TaskStates.Progress, Field(Path.Combine(folder, "task.json"), "state"));

        // Location invariant: the folder is still exactly where it was, no
        // sibling clone, no Directory.Move.
        Assert.True(Directory.Exists(folder), "folder must not move on a lane change");

        // Derived index reflects the new lane; old lane no longer lists it.
        var byState = TaskLayoutIndex.ReadByState(_root);
        Assert.Equal(new[] { "000/TST-10" }, byState[TaskStates.Progress]);
        Assert.False(byState.ContainsKey(TaskStates.Ready), "emptied lane should be pruned from by-state");

        // by-key is unchanged: the physical location did not move.
        Assert.Equal("000/TST-10", TaskLayoutIndex.ReadByKey(_root)["TST-10"]);
    }

    [Fact]
    public void ChangeState_LeavesOtherTasksUntouched()
    {
        SeedLaneTask(TaskStates.Ready, "a", "TST-10");
        SeedLaneTask(TaskStates.Ready, "b", "TST-11");
        SeedLaneTask(TaskStates.Progress, "c", "TST-12");
        Migrate();

        TaskLayoutTransition.ChangeState(_root, "TST-11", TaskStates.Archive, NullLogger.Instance);

        var byState = TaskLayoutIndex.ReadByState(_root);
        Assert.Equal(new[] { "000/TST-10" }, byState[TaskStates.Ready]);
        Assert.Equal(new[] { "000/TST-12" }, byState[TaskStates.Progress]);
        Assert.Equal(new[] { "000/TST-11" }, byState[TaskStates.Archive]);
        Assert.Equal(TaskStates.Ready, Field(JobJson("TST-10"), "state"));
        Assert.Equal(TaskStates.Progress, Field(JobJson("TST-12"), "state"));
    }

    [Fact]
    public void ChangeState_SameState_IsNoOp()
    {
        SeedLaneTask(TaskStates.Ready, "t", "TST-1");
        Migrate();

        var result = TaskLayoutTransition.ChangeState(_root, "TST-1", TaskStates.Ready, NullLogger.Instance);

        Assert.False(result.Changed);
        Assert.Equal(TaskStates.Ready, result.FromState);
        Assert.Equal(TaskStates.Ready, Field(JobJson("TST-1"), "state"));
    }

    [Fact]
    public void ChangeState_UnknownState_Throws()
    {
        SeedLaneTask(TaskStates.Ready, "t", "TST-1");
        Migrate();

        Assert.Throws<ArgumentException>(
            () => TaskLayoutTransition.ChangeState(_root, "TST-1", "99-not-a-lane", NullLogger.Instance));
    }

    [Fact]
    public void ChangeState_UnknownKey_ReturnsNotFound_AndChangesNothing()
    {
        SeedLaneTask(TaskStates.Ready, "t", "TST-1");
        Migrate();
        var before = JsonSerializer.Serialize(TaskLayoutIndex.ReadByState(_root));

        var result = TaskLayoutTransition.ChangeState(_root, "TST-404", TaskStates.Progress, NullLogger.Instance);

        Assert.False(result.Changed);
        Assert.Null(result.Location);
        Assert.Equal(before, JsonSerializer.Serialize(TaskLayoutIndex.ReadByState(_root)));
    }

    [Fact]
    public void ChangeState_LiveIndex_MatchesRebuild_FromJobJson()
    {
        // The index is a derived cache: after a live transition, regenerating
        // it from task.json (the authority) must yield the same membership.
        SeedLaneTask(TaskStates.Ready, "a", "TST-10");
        SeedLaneTask(TaskStates.Progress, "b", "TST-11");
        Migrate();

        TaskLayoutTransition.ChangeState(_root, "TST-10", TaskStates.Archive, NullLogger.Instance);

        var live = Membership(TaskLayoutIndex.ReadByState(_root));

        TaskLayoutIndex.Rebuild(_root, NullLogger.Instance);
        var rebuilt = Membership(TaskLayoutIndex.ReadByState(_root));

        Assert.Equal(rebuilt, live);
        Assert.Equal(TaskStates.Archive, Field(JobJson("TST-10"), "state"));
        Assert.Equal(TaskStates.Progress, Field(JobJson("TST-11"), "state"));
    }

    [Fact]
    public async Task ConcurrentRebuilds_PublishCompleteDerivedIndexes()
    {
        SeedLaneTask(TaskStates.Ready, "a", "TST-10");
        SeedLaneTask(TaskStates.Progress, "b", "TST-11");
        TaskLayoutIndex.Rebuild(_root, NullLogger.Instance);

        using var gate = new ManualResetEventSlim();
        var rebuilds = Enumerable.Range(0, 48).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            TaskLayoutIndex.Rebuild(_root, NullLogger.Instance);
            Assert.Equal("000/TST-10", TaskLayoutIndex.ReadByKey(_root)["TST-10"]);
            Assert.Equal("000/TST-11", TaskLayoutIndex.ReadByKey(_root)["TST-11"]);
        })).ToArray();
        gate.Set();
        await Task.WhenAll(rebuilds);

        Assert.Equal(new[] { "000/TST-10" }, TaskLayoutIndex.ReadByState(_root)[TaskStates.Ready]);
        Assert.Equal(new[] { "000/TST-11" }, TaskLayoutIndex.ReadByState(_root)[TaskStates.Progress]);
        Assert.Empty(Directory.GetFiles(TaskStorageLayout.IndexRoot(_root), "*.tmp"));
    }

    [SkippableFact]
    public void MoveJob_AuthorityWriteFailure_DoesNotChangeIndexesOrPublishLaneChange()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.If(true, "Uses Unix directory permissions to fail the atomic authority write.");
            return;
        }
        SeedLaneTask(TaskStates.Ready, "blocked", "TST-1");
        Migrate();
        var folder = Path.GetDirectoryName(JobJson("TST-1"))!;
        // Keep the receipt destination writable so a false success could emit a real row.
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        var beforeState = File.ReadAllText(TaskLayoutIndex.ByStatePath(_root));
        var beforeKey = File.ReadAllText(TaskLayoutIndex.ByKeyPath(_root));
        var beforeTask = File.ReadAllText(JobJson("TST-1"));
        var logger = new TransitionLogger();
        var (machine, timeline) = NewMachine(logger);
        var originalMode = File.GetUnixFileMode(folder);
        MoveJobOutcome outcome;
        try
        {
            // Atomic replacement needs a writable directory even when task.json is readable.
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            outcome = machine.MoveJob("blocked", TaskStates.Progress, _root);
        }
        finally
        {
            File.SetUnixFileMode(folder, originalMode);
        }

        Assert.Equal(MoveJobStatus.Failure, outcome.Status);
        Assert.Null(outcome.NewFolderPath);
        Assert.Contains("authoritative state", outcome.Message);
        Assert.Equal(beforeTask, File.ReadAllText(JobJson("TST-1")));
        Assert.Equal(beforeState, File.ReadAllText(TaskLayoutIndex.ByStatePath(_root)));
        Assert.Equal(beforeKey, File.ReadAllText(TaskLayoutIndex.ByKeyPath(_root)));
        Assert.DoesNotContain(timeline.ReadAll(folder), row => row.Kind == TimelineEventKinds.LaneChanged);
        Assert.DoesNotContain(logger.Messages, message => message.StartsWith("task-transition key=", StringComparison.Ordinal));
    }

    [Fact]
    public void ChangeState_IndexWriteFailure_ReportsChangeAndLeavesRebuildableIndex()
    {
        SeedLaneTask(TaskStates.Ready, "t", "TST-1");
        Migrate();
        var beforeKey = File.ReadAllText(TaskLayoutIndex.ByKeyPath(_root));
        var indexPath = TaskLayoutIndex.ByStatePath(_root);
        var logger = new TransitionLogger();
        // A directory at the destination permits reads to return a missing cache,
        // but deterministically rejects the atomic index-file replacement and
        // the in-place rebuild, so only the next start can repair the index.
        File.Delete(indexPath);
        Directory.CreateDirectory(indexPath);
        try
        {
            var result = TaskLayoutTransition.ChangeState(_root, "TST-1", TaskStates.Progress, logger);
            Assert.True(result.Changed);
            Assert.Equal(TaskStates.Ready, result.FromState);
            Assert.Equal(TaskStates.Progress, Field(JobJson("TST-1"), "state"));
            Assert.Equal(beforeKey, File.ReadAllText(TaskLayoutIndex.ByKeyPath(_root)));
            Assert.Contains(logger.Messages, message => message.StartsWith("task-transition-index-failed key=TST-1", StringComparison.Ordinal));
            Assert.Contains(logger.Messages, message => message.StartsWith("task-transition-index-rebuild-failed key=TST-1", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(indexPath);
        }

        TaskLayoutIndex.Rebuild(_root, NullLogger.Instance);
        var repaired = TaskLayoutIndex.ReadByState(_root);
        Assert.Equal(new[] { "000/TST-1" }, repaired[TaskStates.Progress]);
        Assert.False(repaired.ContainsKey(TaskStates.Ready));
        Assert.Equal(TaskStates.Progress, Field(JobJson("TST-1"), "state"));
        Assert.Equal(beforeKey, File.ReadAllText(TaskLayoutIndex.ByKeyPath(_root)));
    }

    [Fact]
    public void MoveJob_IndexUpdateFailure_SucceedsWithLaneEventAndRebuildsIndex()
    {
        SeedLaneTask(TaskStates.Ready, "t", "TST-1");
        Migrate();
        var folder = Path.GetDirectoryName(JobJson("TST-1"))!;
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        // A malformed derived index makes the index step of the lane change
        // throw after the authoritative task.json.state write has landed.
        File.WriteAllText(TaskLayoutIndex.ByStatePath(_root), "{ not json");
        var (machine, timeline) = NewMachine(new TransitionLogger());

        var outcome = machine.MoveJob("t", TaskStates.Progress, _root);

        Assert.Equal(MoveJobStatus.Success, outcome.Status);
        Assert.Equal(folder, outcome.NewFolderPath);
        Assert.Equal(TaskStates.Progress, Field(JobJson("TST-1"), "state"));
        Assert.NotNull(Field(JobJson("TST-1"), "enteredLaneAt"));
        Assert.Contains(timeline.ReadAll(folder), row => row.Kind == TimelineEventKinds.LaneChanged);
        var rebuilt = TaskLayoutIndex.ReadByState(_root);
        Assert.Equal(new[] { "000/TST-1" }, rebuilt[TaskStates.Progress]);
        Assert.False(rebuilt.ContainsKey(TaskStates.Ready));
    }

    private (TaskStateMachine Machine, TimelineLog Timeline) NewMachine(ILogger<TaskStateMachine> logger)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "demo",
            ["WatchPaths:0:Path"] = _root,
            ["WatchPaths:0:RootPath"] = _root,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        return (new TaskStateMachine(scanner, logger, timeline: timeline), timeline);
    }

    private sealed class TransitionLogger : ILogger<TaskStateMachine>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    // ---- helpers -----------------------------------------------------------

    // The fixtures seed the flat layout directly (tasks/<bucket>/<key>/),
    // carrying the lane as task.json.state — the post-migration shape the
    // production code now assumes. The boot migrator was removed, so "Migrate"
    // just rebuilds the derived index from the seeded task.json authority.
    private void Migrate() => TaskLayoutIndex.Rebuild(_root, NullLogger.Instance);

    private string JobJson(string key) => Path.Combine(_root, "tasks", "000", key, "task.json");

    private void SeedLaneTask(string lane, string slug, string key)
    {
        var dir = Path.Combine(_root, "tasks", "000", key);
        Directory.CreateDirectory(dir);
        var doc = new Dictionary<string, object?>
        {
            ["id"] = slug,
            ["title"] = slug + " title",
            ["key"] = key,
            ["state"] = lane,
        };
        File.WriteAllText(Path.Combine(dir, "task.json"),
            JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
    }

    // state -> sorted set of locations, ignoring intra-lane order so a live
    // append compares equal to a deterministic rebuild.
    private static Dictionary<string, List<string>> Membership(Dictionary<string, List<string>> byState) =>
        byState.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(x => x, StringComparer.Ordinal).ToList());

    private static string? Field(string jobJsonPath, string field)
    {
        var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            File.ReadAllText(jobJsonPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        return doc.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }
}
