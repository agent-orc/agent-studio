using System.Collections.Concurrent;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4800: the selective watcher leaves excluded subtrees unwatched and still
/// reports every change a recursive <see cref="FileSystemWatcher"/> reported
/// for the rest. Each case runs in inotify mode (Linux) and in the recursive
/// fallback used elsewhere.
/// </summary>
public sealed class SelectiveDirectoryWatcherTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "selective-watch-" + Guid.NewGuid().ToString("N"));

    public SelectiveDirectoryWatcherTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    public static TheoryData<bool> Modes => OperatingSystem.IsLinux() ? new() { false, true } : new() { true };

    [Theory]
    [MemberData(nameof(Modes))]
    public void ExcludedSubtree_RaisesNoEvent_WhileAWatchedSiblingDoes(bool fallback)
    {
        var active = Directory.CreateDirectory(Path.Combine(_root, "active", "logs")).FullName;
        var archived = Directory.CreateDirectory(Path.Combine(_root, "archived", "logs")).FullName;
        var changes = new ChangeLog();
        using var watcher = new SelectiveDirectoryWatcher("test", _root,
            directory => Path.GetFileName(directory) == "archived", changes.Add, forceRecursiveFallback: fallback);

        if (!fallback)
        {
            Assert.Equal(SelectiveDirectoryWatcher.InotifyMode, watcher.Mode);
            Assert.Equal(3, watcher.WatchedDirectoryCount); // root, active, active/logs
            Assert.Equal(1, watcher.ExcludedSubtreeCount);
            Assert.False(watcher.IsWatching(Path.Combine(_root, "archived")));
        }

        File.WriteAllText(Path.Combine(archived, "cli-output.log"), "ignored");
        var activeLog = Path.Combine(active, "cli-output.log");
        File.WriteAllText(activeLog, "seen");

        changes.WaitFor(change => change.FullPath == activeLog);
        Assert.DoesNotContain(changes.All, change => change.FullPath.StartsWith(archived, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ExcludedDirectoryItself_IsStillReportedByItsWatchedParent(bool fallback)
    {
        var changes = new ChangeLog();
        using var watcher = new SelectiveDirectoryWatcher("test", _root,
            directory => Path.GetFileName(directory) == "node_modules", changes.Add, forceRecursiveFallback: fallback);

        var dependencies = Path.Combine(_root, "node_modules");
        Directory.CreateDirectory(dependencies);

        changes.WaitFor(change => change.FullPath == dependencies && change.ChangeType == WatcherChangeTypes.Created);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void NewAndMovedInDirectories_AreWatched_AndRenamesCarryTheOldPath(bool fallback)
    {
        var changes = new ChangeLog();
        using var watcher = new SelectiveDirectoryWatcher("test", _root, _ => false, changes.Add,
            forceRecursiveFallback: fallback);

        var created = Path.Combine(_root, "created");
        Directory.CreateDirectory(created);
        changes.WaitFor(change => change.FullPath == created);
        var first = Path.Combine(created, "a.txt");
        File.WriteAllText(first, "a");
        changes.WaitFor(change => change.FullPath == first);

        // The kernel queues a rename as two events and a read can return
        // between them; every rename must still arrive as one Renamed change.
        var previous = first;
        for (var i = 0; i < 20; i++)
        {
            var renamed = Path.Combine(created, $"b{i}.txt");
            File.Move(previous, renamed);
            var from = previous;
            changes.WaitFor(change => change.ChangeType == WatcherChangeTypes.Renamed
                                      && change.FullPath == renamed && change.OldFullPath == from);
            previous = renamed;
        }
        Assert.DoesNotContain(changes.All, change => change.ChangeType == WatcherChangeTypes.Deleted);

        // A tree built outside the root and moved in is watched to its depth.
        var outside = Path.Combine(Path.GetDirectoryName(_root)!, "selective-watch-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(outside, "nested", "deeper"));
        var movedIn = Path.Combine(_root, "moved-in");
        Directory.Move(outside, movedIn);
        changes.WaitFor(change => change.FullPath == movedIn);
        var deep = Path.Combine(movedIn, "nested", "deeper", "c.txt");
        File.WriteAllText(deep, "c");
        changes.WaitFor(change => change.FullPath == deep);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Refresh_DropsAndRestoresTheWatchesOfADirectoryWhoseRuleChanged(bool fallback)
    {
        var card = Directory.CreateDirectory(Path.Combine(_root, "card", "logs")).Parent!.FullName;
        var excluded = new ConcurrentDictionary<string, bool>();
        var changes = new ChangeLog();
        using var watcher = new SelectiveDirectoryWatcher("test", _root,
            directory => excluded.ContainsKey(directory), changes.Add, forceRecursiveFallback: fallback);
        Assert.True(watcher.IsWatching(card));

        excluded[card] = true;
        watcher.Refresh(card);
        Assert.False(watcher.IsWatching(card));
        var hidden = Path.Combine(card, "logs", "hidden.log");
        File.WriteAllText(hidden, "x");
        var sentinel = Path.Combine(_root, "sentinel-1");
        File.WriteAllText(sentinel, "x");
        changes.WaitFor(change => change.FullPath == sentinel);
        Assert.DoesNotContain(changes.All, change => change.FullPath == hidden);

        excluded.TryRemove(card, out _);
        watcher.Refresh(card);
        Assert.True(watcher.IsWatching(card));
        var visible = Path.Combine(card, "logs", "visible.log");
        File.WriteAllText(visible, "x");
        changes.WaitFor(change => change.FullPath == visible);
    }

    [Fact]
    public void RenamingAWatchedDirectoryIntoAnExcludedName_DropsItsWatches()
    {
        if (!OperatingSystem.IsLinux()) return;
        var lane = Directory.CreateDirectory(Path.Combine(_root, "3-progress", "card", "logs")).Parent!.Parent!.FullName;
        Directory.CreateDirectory(Path.Combine(_root, "7-archive"));
        var changes = new ChangeLog();
        using var watcher = new SelectiveDirectoryWatcher("test", _root,
            directory => Path.GetFileName(Path.GetDirectoryName(directory)) == "7-archive", changes.Add);
        Assert.Equal(5, watcher.WatchedDirectoryCount);

        var archivedCard = Path.Combine(_root, "7-archive", "card");
        Directory.Move(Path.Combine(lane, "card"), archivedCard);
        changes.WaitFor(change => change.ChangeType == WatcherChangeTypes.Renamed && change.FullPath == archivedCard);

        Assert.Equal(3, watcher.WatchedDirectoryCount); // root and the two lanes
        var hidden = Path.Combine(archivedCard, "logs", "late.log");
        File.WriteAllText(hidden, "x");
        var sentinel = Path.Combine(_root, "sentinel");
        File.WriteAllText(sentinel, "x");
        changes.WaitFor(change => change.FullPath == sentinel);
        Assert.DoesNotContain(changes.All, change => change.FullPath == hidden);
    }

    [Fact]
    public void Census_ReportsTheWatcherUntilItIsDisposed()
    {
        Directory.CreateDirectory(Path.Combine(_root, "a", "b"));
        Directory.CreateDirectory(Path.Combine(_root, "skip", "c"));
        var owner = "census-" + Guid.NewGuid().ToString("N");
        var watcher = new SelectiveDirectoryWatcher(owner, _root,
            directory => Path.GetFileName(directory) == "skip", _ => { });

        var counted = Assert.Single(FileWatchCensus.Snapshot(), entry => entry.Owner == owner);
        Assert.Equal(1, counted.Watchers);
        Assert.Equal(watcher.WatchedDirectoryCount, counted.WatchedDirectories);
        if (watcher.Mode == SelectiveDirectoryWatcher.InotifyMode)
        {
            Assert.Equal(3, counted.WatchedDirectories);
            Assert.Equal(1, counted.ExcludedSubtrees);
        }

        watcher.Dispose();
        Assert.DoesNotContain(FileWatchCensus.Snapshot(), entry => entry.Owner == owner);
    }

    [Fact]
    public void Dispose_StopsDelivery()
    {
        var changes = new ChangeLog();
        var watcher = new SelectiveDirectoryWatcher("test", _root, _ => false, changes.Add);
        watcher.Dispose();

        File.WriteAllText(Path.Combine(_root, "after-dispose"), "x");
        Thread.Sleep(200);

        Assert.Empty(changes.All);
    }

    internal sealed class ChangeLog
    {
        private readonly ConcurrentQueue<WatchedPathChange> _changes = new();
        private readonly SemaphoreSlim _signal = new(0);

        public IReadOnlyCollection<WatchedPathChange> All => _changes.ToArray();

        public void Add(WatchedPathChange change)
        {
            _changes.Enqueue(change);
            _signal.Release();
        }

        public WatchedPathChange WaitFor(Func<WatchedPathChange, bool> match, int seconds = 15)
        {
            var budget = TimeSpan.FromSeconds(seconds);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                foreach (var change in _changes)
                {
                    if (match(change)) return change;
                }
                var left = budget - elapsed.Elapsed;
                if (left <= TimeSpan.Zero)
                    throw new TimeoutException("Expected change not observed. Seen: "
                        + string.Join(", ", _changes.Select(change => $"{change.ChangeType} {change.FullPath}")));
                _signal.Wait(left < TimeSpan.FromMilliseconds(200) ? left : TimeSpan.FromMilliseconds(200));
            }
        }
    }
}
