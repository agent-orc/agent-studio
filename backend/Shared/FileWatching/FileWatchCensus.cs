using System.Collections.Concurrent;

namespace AgentStudio.Shared;

/// <summary>
/// Process-wide count of the directories the API's selective watchers cover
/// (AGT-4800). On Linux each watched directory is one kernel inotify watch, so
/// this is the number that grew to 27,681 on production. Every
/// <see cref="SelectiveDirectoryWatcher"/> registers here while it lives; the
/// memory monitor and the startup logs read the totals per owner. No paths are
/// exposed.
/// </summary>
internal static class FileWatchCensus
{
    private static readonly ConcurrentDictionary<long, Entry> Entries = new();
    private static long _nextId;

    private sealed record Entry(string Owner, Func<int> Directories, Func<int> ExcludedSubtrees);

    public static IDisposable Register(string owner, Func<int> directories, Func<int> excludedSubtrees)
    {
        var id = Interlocked.Increment(ref _nextId);
        Entries[id] = new Entry(owner, directories, excludedSubtrees);
        return new Registration(id);
    }

    /// <summary>Totals per owner, ordered by watched directories (largest first).</summary>
    public static IReadOnlyList<FileWatchOwnerCount> Snapshot()
    {
        var owners = new Dictionary<string, (int Watchers, int Directories, int Excluded)>(StringComparer.Ordinal);
        foreach (var entry in Entries.Values)
        {
            int directories, excluded;
            try
            {
                directories = entry.Directories();
                excluded = entry.ExcludedSubtrees();
            }
            catch (ObjectDisposedException ex)
            {
                SilentCatch.Note(ex, "FileWatchCensus: watcher disposed during snapshot");
                continue;
            }
            var current = owners.GetValueOrDefault(entry.Owner);
            owners[entry.Owner] = (current.Watchers + 1, current.Directories + directories, current.Excluded + excluded);
        }
        return owners
            .Select(pair => new FileWatchOwnerCount(pair.Key, pair.Value.Watchers, pair.Value.Directories, pair.Value.Excluded))
            .OrderByDescending(owner => owner.WatchedDirectories)
            .ThenBy(owner => owner.Owner, StringComparer.Ordinal)
            .ToList();
    }

    private sealed class Registration(long id) : IDisposable
    {
        private long _id = id;

        public void Dispose()
        {
            var id = Interlocked.Exchange(ref _id, 0);
            if (id != 0) Entries.TryRemove(id, out _);
        }
    }
}

/// <summary>
/// Watched directories of one watcher owner. <see cref="ExcludedSubtrees"/>
/// counts the subtree roots the owner's rule left unwatched (archived cards,
/// Git object stores, dependency folders).
/// </summary>
public sealed record FileWatchOwnerCount(string Owner, int Watchers, int WatchedDirectories, int ExcludedSubtrees);
