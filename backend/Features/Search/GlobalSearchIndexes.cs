using System.Diagnostics;
using System.Text;

namespace AgentStudio.Search;

/// <summary>One commit from a repository's bounded log window.</summary>
public readonly record struct IndexedCommit(string Sha, string ShortSha, string Subject);

/// <summary>
/// Search corpora that outlive a single query.
///
/// <para>The palette used to re-derive its whole corpus per keystroke: every
/// query re-read <c>prompt.md</c> and <c>status.md</c> of every card, and spawned
/// <c>git log</c> plus <c>git ls-files</c> in every registered repository. The
/// HEAD-keyed memo did not help because its key carried the query string, so a
/// new search term was always a miss - and the 2 entries per repository per
/// query also evicted the wiki and history entries that share
/// <see cref="GitService"/>'s LRU.</para>
///
/// <para>Here the corpus is keyed by what actually determines it: a repository's
/// HEAD for git content, a card's last-activity stamp for task text. A second
/// query against unchanged inputs therefore reads memory only and spawns no git
/// process. Matching happens in memory against the cached corpus.</para>
/// </summary>
public sealed class GlobalSearchIndexes(IConfiguration config, GitService git, ILogger<GlobalSearchIndexes> logger)
    : IApiBudgetedCache
{
    /// <summary>
    /// Upper bound on the per-card text blob. A runaway prompt must not be able
    /// to grow the in-memory corpus without limit; 32k characters covers every
    /// prompt and status document we have seen with room to spare.
    /// </summary>
    private const int MaxTaskTextChars = 32_000;

    private const int DefaultCommitWindow = 2_000;

    internal const string TaskTextEstimateMethod = "2 bytes per char of the card text and its key";

    /// <summary>
    /// Card text by task key. AGT-4798: this held the text of every card with
    /// no bound. It is now a least recently used map within
    /// <see cref="ApiCacheBudgets.SearchTaskTextBytes"/>; a card whose text was
    /// evicted is read from disk again on its next query.
    /// </summary>
    private readonly ByteBudgetLru<TaskTextEntry> _taskText = new("search-task-text", nameof(GlobalSearchIndexes),
        ApiCacheBudgets.From(config).SearchTaskTextBytes, TaskTextEstimateMethod);

    internal long TaskTextCachedBytes => _taskText.Bytes;
    internal int TaskTextCachedEntries => _taskText.Count;
    internal long TaskTextBudgetBytes => _taskText.BudgetBytes;

    public IEnumerable<ApiCacheReading> CacheReadings() => [_taskText.Reading()];

    /// <summary>
    /// How many commits per repository enter the index. Bounded so a repository
    /// with a very long history cannot make the first search after a push wait
    /// on a full <c>git log</c>. Override with <c>Search:CommitWindow</c> when a
    /// project needs deeper commit recall (see the common-problems entry).
    /// </summary>
    public int CommitWindow { get; } = Math.Clamp(
        int.TryParse(config["Search:CommitWindow"], out var configured) ? configured : DefaultCommitWindow,
        100,
        20_000);

    /// <summary>Corpus builds that actually spawned git. Read by tests asserting cache behaviour.</summary>
    internal long CorpusBuilds;

    /// <summary>Card text blobs read from disk. Read by tests asserting the request path stays in memory.</summary>
    internal long TaskTextReads;

    /// <summary>
    /// Tracked and untracked paths of <paramref name="root"/> at its current
    /// HEAD. <c>FromCache</c> is false when this call spawned git.
    /// </summary>
    public (IReadOnlyList<string> Paths, bool FromCache) FileIndex(string root)
    {
        var built = false;
        var paths = git.MemoizeByHead(root, $"global-search-file-index|{root}", () =>
        {
            built = true;
            return BuildFileIndex(root);
        });
        return (paths, !built);
    }

    /// <summary>
    /// The newest <see cref="CommitWindow"/> commits of <paramref name="root"/>
    /// at its current HEAD. <c>FromCache</c> is false when this call spawned git.
    /// </summary>
    public (IReadOnlyList<IndexedCommit> Commits, bool FromCache) CommitIndex(string root)
    {
        var built = false;
        var commits = git.MemoizeByHead(root, $"global-search-commit-index|{root}", () =>
        {
            built = true;
            return BuildCommitIndex(root);
        });
        return (commits, !built);
    }

    /// <summary>
    /// Searchable text of one card - its prompt and status documents. Re-read
    /// only when the card's last-activity stamp moved, so a warm palette query
    /// touches no file. The blob keeps its original casing because the result
    /// subtitle quotes the matching line back to the operator; matching is
    /// case-insensitive instead, which is cheaper than carrying a second
    /// lowercase copy of the whole corpus.
    /// </summary>
    public string TaskText(TaskInfo task)
    {
        if (_taskText.TryGet(task.TaskKey, out var cached) && cached.Stamp == task.LastActivity)
            return cached.Text;

        var (text, complete) = ReadTaskText(task);
        Interlocked.Increment(ref TaskTextReads);
        if (complete)
            _taskText.Set(task.TaskKey, new TaskTextEntry(task.LastActivity, text), EstimatedBytes(task.TaskKey, text));
        return text;
    }

    /// <summary>
    /// Drops blobs of cards that no longer exist. Deleted job folders would
    /// otherwise pin their text for the lifetime of the process.
    /// </summary>
    public void PruneTaskText(IReadOnlyCollection<TaskInfo> live)
    {
        if (_taskText.Count <= live.Count) return;
        var keep = live.Select(task => task.TaskKey).ToHashSet(StringComparer.Ordinal);
        _taskText.RemoveWhere(key => !keep.Contains(key));
    }

    /// <summary>The text, its key and the entry record that holds them.</summary>
    internal static long EstimatedBytes(string taskKey, string text)
        => CacheEntrySize.OfString(text) + CacheEntrySize.OfString(taskKey) + 40;

    private List<string> BuildFileIndex(string root)
    {
        Interlocked.Increment(ref CorpusBuilds);
        // NUL framing keeps Git from quoting non-ASCII names and special characters.
        var output = RunGit(root, ["ls-files", "-z", "--cached", "--others", "--exclude-standard"]);
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private List<IndexedCommit> BuildCommitIndex(string root)
    {
        Interlocked.Increment(ref CorpusBuilds);
        var output = RunGit(root, [
            "log", "--all", "--no-merges", $"--max-count={CommitWindow}", "--pretty=format:%H%x1f%h%x1f%s"
        ]);
        var commits = new List<IndexedCommit>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('\x1f');
            if (parts.Length >= 3) commits.Add(new IndexedCommit(parts[0], parts[1], parts[2]));
        }
        return commits;
    }

    private static (string Text, bool Complete) ReadTaskText(TaskInfo task)
    {
        var text = new StringBuilder();
        var complete = true;
        foreach (var name in new[] { "prompt.md", "status.md" })
        {
            var remaining = MaxTaskTextChars - text.Length;
            if (remaining <= 0) break;
            var path = Path.Combine(task.FolderPath, name);
            if (!TaskIndexWork.Exists(path)) continue;
            try
            {
                text.Append(ReadHead(path, remaining)).Append('\n');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A lane move or a writer can interrupt a read. Retry on the next query.
                complete = false;
            }
        }
        return (text.ToString(), complete);
    }

    /// <summary>
    /// Reads at most <paramref name="maxChars"/> characters. Bounding the read
    /// itself rather than truncating afterwards means a pathologically large
    /// document never lands in memory in full.
    /// </summary>
    private static string ReadHead(string path, int maxChars)
    {
        using var reader = new StreamReader(path);
        var buffer = new char[maxChars];
        var count = reader.ReadBlock(buffer, 0, maxChars);
        TaskIndexWork.Read(reader.BaseStream);
        return new string(buffer, 0, count);
    }

    private string RunGit(string root, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        // Index spawns are the expensive part of a cold search; the boundary
        // records them in the ambient per-request git rollup like every other
        // git call instead of showing an unexplained gap.
        var result = GitProcessBoundary.Run(start, timeout: TimeSpan.FromSeconds(30));
        if (result.FailureKind == GitProcessFailureKind.TimedOut)
        {
            logger.LogWarning("global-search-index-timeout root={Root} command={Command}", root, args[0]);
            throw new TimeoutException($"git {args[0]} in {root} exceeded 30 seconds");
        }
        if (!result.Success) throw new InvalidOperationException(result.StandardError.Trim());
        return result.StandardOutput;
    }

    private sealed record TaskTextEntry(DateTime Stamp, string Text);
}
