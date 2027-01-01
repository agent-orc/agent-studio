using System.Collections.Concurrent;
using System.Diagnostics;

namespace AgentStudio.Git;

/// <summary>
/// The caches behind <see cref="GitRepositoryReader"/> (AGT-4853 slice
/// git-read). Three lifetimes are kept apart:
/// <list type="bullet">
/// <item>Immutable answers: the Git toplevel of a directory, SHA-range
/// answers between two fixed commits and HEAD-keyed answers. They never
/// expire on time; the byte-budgeted ones are bounded by
/// <see cref="ApiCacheBudgets"/>.</item>
/// <item>Fresh heads: HEAD and ref SHAs, kept for <see cref="HeadShaTtl"/>
/// so a burst of reads shares one <c>rev-parse</c>.</item>
/// <item>Short-lived observations: working-tree status
/// (<see cref="StatusTtl"/>) and project hygiene (<see cref="HygieneTtl"/>).</item>
/// </list>
/// Expiry reads <see cref="TimeProvider"/>, so tests advance a fake clock
/// instead of clearing the caches. A write through the <see cref="GitService"/>
/// facade calls <see cref="InvalidateAfterWrite"/>, which drops the fresh heads
/// and the short-lived observations; immutable answers stay valid.
/// </summary>
internal sealed class GitReadCache : IApiBudgetedCache
{
    internal static readonly TimeSpan StatusTtl = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan HeadShaTtl = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan HygieneTtl = TimeSpan.FromSeconds(3);

    /// <summary>The longest time-to-live of a fresh head or short-lived observation.</summary>
    internal static TimeSpan LongestProbeTtl => HygieneTtl;

    // The git toplevel of a directory is immutable for the lifetime of the
    // process - a checkout's work-tree root does not move - so it is safe to
    // memoize unconditionally. ResolveGitToplevel sits on the hot path of
    // essentially every git-info endpoint (status, diff, hygiene, provenance,
    // inventory, commits...); caching it removes one ~70ms `rev-parse
    // --show-toplevel` spawn (Windows) from every one of those requests once
    // warm. Only successful resolutions are cached, so a path that is not yet a
    // repository keeps being probed until it becomes one.
    private static readonly ConcurrentDictionary<string, string> Toplevels =
        new(StringComparer.OrdinalIgnoreCase);

    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The common Git directory of a checkout does not move while the process
    // runs, so a successful answer is cached like the toplevel.
    private static readonly ConcurrentDictionary<string, string> CommonDirectories =
        new(StringComparer.FromComparison(PathComparison));

    private const char KeySeparator = '\u001f';
    private const int ShaRangeCacheLimit = 512;
    private const int HeadKeyedCacheLimit = 256;

    private readonly TimeProvider _clock;

    // Task-detail status is polled and is commonly requested again while the
    // user switches panes. A one-second cache removes every git spawn from that
    // burst. Unlike commit history, working-tree status cannot be keyed only by
    // HEAD because unstaged files do not move HEAD, so expiry is deliberately
    // short and is the correctness boundary for external filesystem changes.
    private readonly object _statusLock = new();
    private readonly Dictionary<string, (DateTime At, GitStatusResult Value)> _status =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _hygieneLock = new();
    private readonly Dictionary<string, (DateTime At, GitHygieneStatus Value)> _hygiene = new();

    private readonly ConcurrentDictionary<string, (DateTime At, string? Sha)> _headShas =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTime At, string? Sha)> _refShas =
        new(StringComparer.OrdinalIgnoreCase);

    // SHA-range answers (commits / file list / diff) are deterministic once
    // a run has captured HeadShaBefore..HeadShaAfter: git history is
    // content-addressed and the diff between two fixed SHAs never changes.
    // The protocol pane re-asks for these the moment the user clicks back
    // into a previously visible run, so a bounded LRU here keeps the
    // run-git viewer instant on re-open. Keys include the resolved
    // toplevel so two projects with overlapping SHAs (rare but possible
    // with shared subtrees) cannot collide.
    // AGT-4744: the entries are whole diffs and file contents, so the count
    // alone did not bound the memory: 512 large diffs could pin gigabytes.
    // The cache also holds an estimated byte budget, and an answer larger
    // than one entry's share (an eighth of the budget) is returned without
    // being kept. AGT-4798: the size is estimated from the whole value
    // (CacheEntrySize), so commit lists count their message bodies, and the
    // budget is configurable (ApiCacheBudgets).
    private readonly ByteBudgetLru<object> _shaRange;

    // AGT-4798: the HEAD-keyed values are whole file indexes, commit windows
    // and wiki payloads of any size, so the 256-entry count is joined by a byte
    // budget. One entry may take a quarter of it; a larger answer is returned
    // and computed again on the next call instead of displacing every other entry.
    private readonly ByteBudgetLru<HeadKeyedEntry> _headKeyed;

    private sealed record HeadKeyedEntry(string Head, object Value);

    internal GitReadCache(ApiCacheBudgets budgets, TimeProvider clock)
    {
        _clock = clock;
        // The memory monitor reads both caches under the GitService identity,
        // as it did before the reader was extracted.
        _shaRange = new ByteBudgetLru<object>("git-sha-range", nameof(GitService), budgets.GitShaRangeBytes,
            CacheEntrySize.Method, ShaRangeCacheLimit, budgets.GitShaRangeBytes / 8);
        _headKeyed = new ByteBudgetLru<HeadKeyedEntry>("git-head-keyed", nameof(GitService),
            budgets.GitHeadKeyedBytes, CacheEntrySize.Method, HeadKeyedCacheLimit, budgets.GitHeadKeyedBytes / 4);
    }

    /// <summary>The current time of the cache clock.</summary>
    internal DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    // ---- Immutable: Git toplevel ----

    internal static bool TryGetToplevel(string path, out string root) => Toplevels.TryGetValue(path, out root!);

    internal static string StoreToplevel(string path, string root) => Toplevels[path] = root;

    /// <summary>
    /// Drops the memoized toplevels under <paramref name="fixtureRoot"/>. Tests
    /// that recreate a repository at a path they previously probed call this so
    /// a stale toplevel can't leak across fixtures; production never needs it.
    /// Only evict the owning fixture's tree: other collections can be measuring
    /// warm Git reads concurrently in the same process.
    /// </summary>
    internal static void InvalidateToplevels(string fixtureRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fixtureRoot);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixtureRoot));
        var prefix = root + Path.DirectorySeparatorChar;
        foreach (var path in Toplevels.Keys)
        {
            var fullPath = Path.GetFullPath(path);
            if (string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
                || fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                Toplevels.TryRemove(path, out _);
        }
    }

    internal static bool TryGetCommonDirectory(string path, out string directory)
        => CommonDirectories.TryGetValue(path, out directory!);

    internal static string StoreCommonDirectory(string path, string directory) => CommonDirectories[path] = directory;

    // ---- Fresh heads: HEAD and ref SHAs ----

    internal bool TryGetHeadSha(string root, out string? sha) => TryGetFresh(_headShas, root, out sha);

    internal void StoreHeadSha(string root, string? sha) => _headShas[root] = (UtcNow, sha);

    internal bool TryGetRefSha(string root, string gitRef, out string? sha)
        => TryGetFresh(_refShas, root + KeySeparator + gitRef, out sha);

    internal void StoreRefSha(string root, string gitRef, string? sha)
        => _refShas[root + KeySeparator + gitRef] = (UtcNow, sha);

    private bool TryGetFresh(
        ConcurrentDictionary<string, (DateTime At, string? Sha)> probes, string key, out string? sha)
    {
        if (probes.TryGetValue(key, out var cached) && UtcNow - cached.At < HeadShaTtl)
        {
            sha = cached.Sha;
            return true;
        }
        sha = null;
        return false;
    }

    // ---- Short-lived observations: status and hygiene ----

    internal int StatusCount { get { lock (_statusLock) return _status.Count; } }

    internal bool TryGetStatus(string key, out GitStatusResult value)
    {
        lock (_statusLock)
        {
            if (_status.TryGetValue(key, out var cached) && UtcNow - cached.At < StatusTtl)
            {
                value = cached.Value;
                return true;
            }
        }
        value = null!;
        return false;
    }

    internal void StoreStatus(string key, GitStatusResult value)
    {
        lock (_statusLock)
        {
            // AGT-4744: an expired answer is never served again, so it
            // must not stay resident for every card ever opened.
            var now = UtcNow;
            foreach (var expired in _status.Where(entry => now - entry.Value.At >= StatusTtl)
                         .Select(entry => entry.Key).ToList())
                _status.Remove(expired);
            _status[key] = (now, value);
        }
    }

    internal void InvalidateStatus()
    {
        lock (_statusLock) _status.Clear();
    }

    internal bool TryGetHygiene(string projectName, out GitHygieneStatus value)
    {
        lock (_hygieneLock)
        {
            if (_hygiene.TryGetValue(projectName, out var cached) && UtcNow - cached.At < HygieneTtl)
            {
                value = cached.Value;
                return true;
            }
        }
        value = null!;
        return false;
    }

    internal void StoreHygiene(string projectName, GitHygieneStatus value)
    {
        lock (_hygieneLock) _hygiene[projectName] = (UtcNow, value);
    }

    internal void InvalidateHygiene()
    {
        lock (_hygieneLock) _hygiene.Clear();
    }

    // ---- Immutable: SHA-range answers ----

    internal long ShaRangeBytes => _shaRange.Bytes;
    internal long ShaRangeBudgetBytes => _shaRange.BudgetBytes;
    internal long ShaRangeEntryMaxBytes => _shaRange.MaxEntryBytes;

    internal bool TryGetShaRange<T>(string key, out T value) where T : class
    {
        if (_shaRange.TryGet(key, out var entry) && entry is T typed)
        {
            value = typed;
            return true;
        }
        value = null!;
        return false;
    }

    internal void StoreShaRange(string key, object value) => _shaRange.Set(key, value, CacheEntrySize.Of(value));

    // ---- Immutable while HEAD stands: HEAD-keyed answers ----

    internal long HeadKeyedBytes => _headKeyed.Bytes;
    internal long HeadKeyedBudgetBytes => _headKeyed.BudgetBytes;

    internal bool TryGetHeadKeyed<T>(string logicalKey, string head, out T value) where T : class
    {
        if (_headKeyed.TryGet(logicalKey, out var entry) && entry.Head == head && entry.Value is T hit)
        {
            value = hit;
            return true;
        }
        value = null!;
        return false;
    }

    internal void StoreHeadKeyed(string logicalKey, string head, object value)
        => _headKeyed.Set(logicalKey, new HeadKeyedEntry(head, value), CacheEntrySize.Of(value));

    // ---- Invalidation ----

    /// <summary>
    /// Called by the <see cref="GitService"/> facade after it ran a Git command
    /// that can move HEAD, a ref, the index or the working tree. Drops every
    /// fresh head and short-lived observation, so the next read sees the write
    /// instead of an answer from before it. These entries live at most
    /// <see cref="LongestProbeTtl"/> anyway, so dropping all of them costs one
    /// probe per repository. Immutable and HEAD-keyed answers stay: a new HEAD
    /// misses them by key.
    /// </summary>
    internal void InvalidateAfterWrite()
    {
        _headShas.Clear();
        _refShas.Clear();
        InvalidateStatus();
        InvalidateHygiene();
    }

    // Subcommands that never move HEAD, a ref, the index or the working tree.
    // Anything else counts as a possible write: a needless invalidation costs
    // one probe, a missed one serves a stale answer.
    private static readonly HashSet<string> ReadOnlySubcommands = new(StringComparer.Ordinal)
    {
        "archive", "blame", "cat-file", "check-attr", "check-ignore", "check-ref-format", "cherry",
        "config", "count-objects", "describe", "diff", "diff-files", "diff-index", "diff-tree",
        "for-each-ref", "grep", "log", "ls-files", "ls-remote", "ls-tree", "merge-base", "merge-tree",
        "name-rev", "range-diff", "rev-list", "rev-parse", "shortlog", "show", "show-ref", "status", "var",
        "version",
    };

    /// <summary>
    /// True when <paramref name="command"/> can move HEAD, a ref, the index or
    /// the working tree. Global options (<c>-c key=value</c>, <c>-C path</c>,
    /// <c>--no-pager</c>) are skipped to find the subcommand;
    /// <c>worktree list</c> and the listing forms of <c>branch</c> are reads.
    /// </summary>
    internal static bool CanWrite(ProcessStartInfo command)
    {
        IReadOnlyList<string> args = command.ArgumentList.Count > 0
            ? command.ArgumentList.ToList()
            : (command.Arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var index = 0;
        while (index < args.Count && args[index].StartsWith('-'))
            index += args[index] is "-c" or "-C" ? 2 : 1;
        if (index >= args.Count) return false;
        var subcommand = args[index];
        if (ReadOnlySubcommands.Contains(subcommand)) return false;
        var rest = args.Skip(index + 1).ToList();
        return subcommand switch
        {
            "worktree" => rest.FirstOrDefault() != "list",
            "branch" => !rest.Any(arg => arg is "--list" or "--show-current" or "--contains" or "--merged"
                or "--no-merged" or "-a" or "-r" or "--all" or "--remotes" || arg.StartsWith("--format", StringComparison.Ordinal)),
            _ => true,
        };
    }

    /// <summary>
    /// Drops the HEAD SHAs and the HEAD-keyed answers. Tests that commit into a
    /// fixture repository outside the facade call this so the new commit is
    /// observed at once; production lets HEAD roll over.
    /// </summary>
    internal void InvalidateHeadKeyed()
    {
        _headShas.Clear();
        _headKeyed.Clear();
    }

    /// <inheritdoc />
    public IEnumerable<ApiCacheReading> CacheReadings() => [_shaRange.Reading(), _headKeyed.Reading()];
}
