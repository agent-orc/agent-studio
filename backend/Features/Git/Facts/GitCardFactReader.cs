using System.Collections.Concurrent;
using AgentStudio.Shared;

namespace AgentStudio.Git;

/// <summary>
/// Work a read found missing and asks the producer to do with priority
/// (Git facts S3). <see cref="Key"/> deduplicates queued work.
/// </summary>
public abstract record GitFactWork
{
    public abstract string Key { get; }
}

/// <summary>Read the facts of one commit.</summary>
public sealed record GitCommitWork(string Sha) : GitFactWork
{
    public override string Key => "commit:" + Sha.ToLowerInvariant();
}

/// <summary>List the non-merge commits of <c>base..head</c>.</summary>
public sealed record GitRangeWork(string BaseSha, string HeadSha) : GitFactWork
{
    public override string Key => GitCommitRangeKeys.Sha(BaseSha, HeadSha);
}

/// <summary>
/// List the commits of a wall-clock run window (runs without captured SHAs).
/// A null <see cref="ToUtc"/> is a run still in flight: its window is read up
/// to the pass and kept until HEAD moves.
/// </summary>
public sealed record GitWindowWork(DateTime FromUtc, DateTime? ToUtc) : GitFactWork
{
    public override string Key => GitCommitRangeKeys.Window(FromUtc, ToUtc);
}

/// <summary>Write the diff object of one commit.</summary>
public sealed record GitCommitDiffWork(string Sha) : GitFactWork
{
    public override string Key => "diff-commit:" + Sha.ToLowerInvariant();
}

/// <summary>Write the aggregate diff object of an ordered commit set.</summary>
public sealed record GitAggregateDiffWork(IReadOnlyList<string> Shas) : GitFactWork
{
    public override string Key => "diff-aggregate:" + string.Join(',', Shas).ToLowerInvariant();
}

/// <summary>Write the tree diff object of <c>base..head</c>.</summary>
public sealed record GitRangeDiffWork(string BaseSha, string HeadSha) : GitFactWork
{
    public override string Key => "diff-range:" + GitCommitRangeKeys.Sha(BaseSha, HeadSha);
}

/// <summary>Index the curated merges of a ref name a read used.</summary>
public sealed record GitMergesWork(string RefName) : GitFactWork
{
    public override string Key => "merges:" + RefName;
}

/// <summary>A bounded S4 file-history or object request for one card path.</summary>
public sealed record GitFileHistoryWork(string JobId, string WatchPath, string Source,
    string Path, string? At = null) : GitFactWork
{
    public override string Key => $"file:{JobId}:{Source}:{Path}:{At}";
}

/// <summary>Store the content of these files at one commit (AGT-5863), in one batched read.</summary>
public sealed record GitFileObjectsWork(string Sha, IReadOnlyList<string> Paths) : GitFactWork
{
    public override string Key => $"file-objects:{Sha.ToLowerInvariant()}:{string.Join('\n', Paths)}";
}

/// <summary>Keys of <c>git_commit_ranges</c>.</summary>
public static class GitCommitRangeKeys
{
    public static string Sha(string baseSha, string headSha)
        => $"range:{baseSha.ToLowerInvariant()}..{headSha.ToLowerInvariant()}";

    public static string Window(DateTime fromUtc, DateTime? toUtc)
        => $"window:{Seconds(fromUtc)}..{(toUtc is { } to ? Seconds(to).ToString(System.Globalization.CultureInfo.InvariantCulture) : "open")}";

    private static long Seconds(DateTime value)
        => new DateTimeOffset(DateTime.SpecifyKind(value, value.Kind == DateTimeKind.Unspecified
            ? DateTimeKind.Utc : value.Kind)).ToUnixTimeSeconds();
}

/// <summary>
/// The facts of one repository: commit facts by SHA, commit ranges, diff
/// object manifests, and SHAs the repository does not have. Shared by every
/// published generation of the repository; entries are immutable.
/// AGT-4799: the facts grow, so payload caches are bounded. Commits, ranges,
/// manifests and in-memory diff objects keep the least recently used entries
/// within an estimated byte budget (<see cref="GitFactCatalogLimits"/>). A
/// commit or range that left memory is read again from the fact store on the
/// next lookup; a manifest is read again by <see cref="GitCardFactReader.DiffObject"/>
/// and the producer. Without a store, the producer reads it from Git again.
/// </summary>
public sealed class GitRepositoryFactCatalog
{
    /// <summary>Estimated cost of a small keyed entry (abbreviation, store miss).</summary>
    private const long SmallEntryBytes = 160;

    // Immutable commit identities outlive the file-list LRU. The first parent
    // lets the producer check a diff key before it loads the commit's files.
    private readonly SortedSet<GitCommitIdentity> _known = new(
        Comparer<GitCommitIdentity>.Create((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Sha, b.Sha)));
    private readonly ByteBudgetLruCache<GitCommitFact> _commits;
    private readonly ByteBudgetLruCache<string> _abbreviations;
    private readonly ByteBudgetLruCache<IReadOnlyList<string>> _ranges;
    private readonly ByteBudgetLruCache<GitDiffObjectManifest> _manifests;
    private readonly ByteBudgetLruCache<GitDiffObject> _memoryObjects;
    private readonly ByteBudgetLruCache<OpenWindowEntry> _openWindows;
    // Keys the store did not have when a lookup asked: "c:" + SHA or "r:" + range key.
    // The producer adds what it reads to this catalog before it writes the store,
    // so an add clears the matching key.
    private readonly ByteBudgetLruCache<string> _absentFromStore;
    private readonly ConcurrentDictionary<string, byte> _missing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, GitCommitFact?>? _readCommit;
    private readonly Func<string, IReadOnlyList<string>?>? _readRange;
    private readonly GitFactCatalogLimits _limits;

    /// <param name="readCommit">Reads a full or abbreviated SHA from the fact store; null without a store.</param>
    /// <param name="readRange">Reads a range key from the fact store; null without a store.</param>
    public GitRepositoryFactCatalog(
        Func<string, GitCommitFact?>? readCommit = null,
        Func<string, IReadOnlyList<string>?>? readRange = null,
        GitFactCatalogLimits? limits = null)
    {
        _readCommit = readCommit;
        _readRange = readRange;
        _limits = limits ?? GitFactCatalogLimits.Default;
        _commits = new(_limits.CommitBytes, StringComparer.OrdinalIgnoreCase);
        _abbreviations = new(_limits.SmallEntries * SmallEntryBytes, StringComparer.OrdinalIgnoreCase);
        _ranges = new(_limits.RangeBytes, StringComparer.Ordinal);
        _manifests = new(_limits.ManifestBytes, StringComparer.Ordinal);
        _memoryObjects = new(_limits.MemoryObjectBytes, StringComparer.Ordinal);
        _openWindows = new(_limits.RangeBytes, StringComparer.Ordinal);
        _absentFromStore = new(_limits.SmallEntries * SmallEntryBytes, StringComparer.OrdinalIgnoreCase);
    }

    internal int CommitCount => _commits.Usage().Entries;

    internal void Remember(GitCommitIdentity identity)
    {
        lock (_known) _known.Add(identity);
    }

    internal void ForgetCommit(string sha)
    {
        lock (_known) _known.Remove(new GitCommitIdentity(sha, null, default));
    }

    /// <summary>Resolve a full SHA or a unique prefix without touching the fact LRU or SQLite.</summary>
    internal GitCommitIdentity? ResolveCommit(string sha)
    {
        lock (_known)
        {
            var key = new GitCommitIdentity(sha, null, default);
            if (_known.TryGetValue(key, out var exact)) return exact;
            // A repository uses one object format. Shorter names can be prefixes.
            if (sha.Length >= (_known.Min.Sha?.Length ?? 0)) return null;
            var matches = _known.GetViewBetween(key, new GitCommitIdentity(sha + "~", null, default));
            var first = matches.Min;
            return first.Sha is not null && first == matches.Max ? first : null;
        }
    }

    internal bool HasCommit(string sha)
    {
        if (ResolveCommit(sha) is not { } identity) return false;
        // A memory-only producer must recover evicted payloads from Git.
        return _readCommit is not null || _commits.TryGet(identity.Sha, Always, out _);
    }

    internal bool TryCachedCommit(string sha, out GitCommitFact fact)
        => _commits.TryGet(sha, Always, out fact);

    /// <summary>The facts of a full or abbreviated SHA, or null.</summary>
    public GitCommitFact? Commit(string sha)
    {
        if (string.IsNullOrWhiteSpace(sha)) return null;
        sha = sha.Trim();
        if (_commits.TryGet(sha, Always, out var fact)) return fact;
        if (_abbreviations.TryGet(sha, Always, out var full))
        {
            // A new collision invalidates a previously unique prefix.
            if (ResolveCommit(sha) is not { } identity || !string.Equals(full, identity.Sha, StringComparison.OrdinalIgnoreCase))
                return null;
            if (_commits.TryGet(full, Always, out fact)) return fact;
        }
        if (_readCommit is null || _absentFromStore.TryGet("c:" + sha, Always, out _)) return null;
        var stored = _readCommit(sha);
        if (stored is null)
        {
            _absentFromStore.Set("c:" + sha, sha, SmallEntryBytes);
            return null;
        }
        AddCommit(stored);
        if (!string.Equals(sha, stored.Sha, StringComparison.OrdinalIgnoreCase))
            _abbreviations.Set(sha, stored.Sha, SmallEntryBytes);
        return stored;
    }

    public IReadOnlyList<string>? Range(string key)
    {
        if (_ranges.TryGet(key, Always, out var shas)) return shas;
        if (_readRange is null || _absentFromStore.TryGet("r:" + key, Always, out _)) return null;
        var stored = _readRange(key);
        if (stored is null)
        {
            _absentFromStore.Set("r:" + key, key, SmallEntryBytes);
            return null;
        }
        _ranges.Set(key, stored, EstimatedBytes(stored));
        return stored;
    }

    /// <summary>True when the producer looked for this SHA and the repository does not have it.</summary>
    public bool IsMissing(string sha) => _missing.ContainsKey(sha.Trim());

    internal void AddCommit(GitCommitFact fact)
    {
        Remember(GitCommitIdentity.From(fact));
        _commits.Set(fact.Sha, fact, EstimatedBytes(fact));
        _absentFromStore.Remove("c:" + fact.Sha);
        _missing.TryRemove(fact.Sha, out _);
    }

    internal void AddAbbreviation(string abbreviated, string full)
    {
        if (!string.Equals(abbreviated, full, StringComparison.OrdinalIgnoreCase))
            _abbreviations.Set(abbreviated, full, SmallEntryBytes);
        _absentFromStore.Remove("c:" + abbreviated);
        _missing.TryRemove(abbreviated, out _);
    }

    internal void AddRange(string key, IReadOnlyList<string> shas)
    {
        _ranges.Set(key, shas, EstimatedBytes(shas));
        _absentFromStore.Remove("r:" + key);
    }

    /// <summary>The commits of an open run window and the HEAD they were read at, or null.</summary>
    public (string? Head, IReadOnlyList<string> Shas)? OpenWindow(string key)
        => _openWindows.TryGet(key, Always, out var window) ? (window.Head, window.Shas) : null;

    /// <summary>
    /// An open window is never stored; one that left memory is read from Git
    /// again by the producer, as when HEAD moved.
    /// </summary>
    internal void AddOpenWindow(string key, string? head, IReadOnlyList<string> shas)
        => _openWindows.Set(key, new OpenWindowEntry(head, shas), EstimatedBytes(shas));

    /// <summary>
    /// SHAs the repository does not have. Bounded by count: past the limit
    /// the set starts over, and the producer looks for a forgotten SHA again.
    /// </summary>
    internal void MarkMissing(string sha)
    {
        if (_missing.Count >= _limits.SmallEntries) _missing.Clear();
        _missing[sha.Trim()] = 0;
    }

    /// <summary>A moved ref can bring a once-missing object; the next read looks again.</summary>
    internal void ForgetMissing() => _missing.Clear();

    internal bool HasRange(string key) => Range(key) is not null;

    internal GitDiffObjectManifest? Manifest(string objectId)
        => _manifests.TryGet(objectId, Always, out var manifest) ? manifest
            : _memoryObjects.TryGet(objectId, Always, out var memory) ? memory.Manifest : null;

    internal void AddManifest(GitDiffObjectManifest manifest)
        => _manifests.Set(manifest.ObjectId, manifest, EstimatedBytes(manifest));

    /// <summary>
    /// A diff object the store could not take. It exists only here, so one
    /// that leaves memory is built again by the producer on the next request.
    /// </summary>
    internal void AddMemoryObject(GitDiffObject diff)
    {
        var bytes = EstimatedBytes(diff.Manifest);
        foreach (var patch in diff.Patches) bytes += 64 + 2L * (patch.Path.Length + patch.Patch.Length);
        _memoryObjects.Set(diff.Manifest.ObjectId, diff, bytes);
    }

    internal GitDiffObject? MemoryObject(string objectId)
        => _memoryObjects.TryGet(objectId, Always, out var diff) ? diff : null;

    /// <summary>Entries, estimated bytes, limits, counters and the read of an evicted entry per kind, for the memory monitor.</summary>
    internal IEnumerable<AgentStudio.Diagnostics.BoundedCacheReading> Usage()
    {
        var store = _readCommit is null ? "Git (producer pass)" : "git facts store";
        int knownCount;
        lock (_known) knownCount = _known.Count;
        // Tree node plus three SHA strings, conservatively charged even when shared.
        yield return new AgentStudio.Diagnostics.BoundedCacheReading(nameof(GitRepositoryFactCatalog), "known-commits",
            knownCount, knownCount * 480L, null, null, store);
        yield return Usage("commits", _commits, store);
        yield return Usage("abbreviations", _abbreviations, store);
        yield return Usage("ranges", _ranges, store);
        yield return Usage("open-windows", _openWindows, "Git (producer pass)");
        yield return Usage("manifests", _manifests, "git facts store");
        yield return Usage("memory-diff-objects", _memoryObjects, "rebuilt by the producer");
        yield return Usage("store-misses", _absentFromStore, "git facts store");
        yield return new AgentStudio.Diagnostics.BoundedCacheReading(nameof(GitRepositoryFactCatalog), "missing",
            _missing.Count, _missing.Count * SmallEntryBytes, null, _limits.SmallEntries, "Git (producer pass)");
    }

    private static AgentStudio.Diagnostics.BoundedCacheReading Usage<T>(string cache, ByteBudgetLruCache<T> values,
        string onMiss) where T : class
        => AgentStudio.Diagnostics.BoundedCacheReading.Of(nameof(GitRepositoryFactCatalog), cache, values, onMiss);

    private static bool Always<T>(T _) => true;

    internal static long EstimatedBytes(GitCommitFact fact)
    {
        long chars = fact.Sha.Length + fact.ShortSha.Length + fact.Tree.Length + fact.Author.Length + fact.Subject.Length;
        foreach (var parent in fact.Parents) chars += parent.Length;
        foreach (var (key, value) in fact.Trailers) chars += key.Length + value.Length;
        var bytes = 256 + 2 * chars + 48L * (fact.Parents.Count + fact.Trailers.Count);
        foreach (var file in fact.Files) bytes += 96 + 2L * (file.Path.Length + (file.OldPath?.Length ?? 0));
        return bytes;
    }

    private static long EstimatedBytes(IReadOnlyList<string> shas)
    {
        var bytes = 64L;
        foreach (var sha in shas) bytes += 32 + 2L * sha.Length;
        return bytes;
    }

    private static long EstimatedBytes(GitDiffObjectManifest manifest)
    {
        var bytes = 512L + 2L * (manifest.ObjectId.Length + manifest.BaseSha.Length + manifest.HeadSha.Length);
        foreach (var file in manifest.Files) bytes += 96 + 2L * (file.Path.Length + (file.OldPath?.Length ?? 0));
        bytes += 32L * manifest.Members.Count;
        return bytes;
    }

    private sealed record OpenWindowEntry(string? Head, IReadOnlyList<string> Shas);
}

/// <summary>
/// Bounds of one <see cref="GitRepositoryFactCatalog"/> (AGT-4799). Byte
/// figures are estimates of the retained objects; <see cref="SmallEntries"/>
/// bounds abbreviations, store misses and missing SHAs by count.
/// </summary>
public sealed record GitFactCatalogLimits(
    long CommitBytes,
    long RangeBytes,
    long ManifestBytes,
    long MemoryObjectBytes,
    int SmallEntries)
{
    public static GitFactCatalogLimits Default { get; } = new(
        CommitBytes: 64L * 1024 * 1024,
        RangeBytes: 16L * 1024 * 1024,
        ManifestBytes: 16L * 1024 * 1024,
        MemoryObjectBytes: 64L * 1024 * 1024,
        SmallEntries: 16_384);
}

/// <summary>
/// One repository's published Git facts (Git facts S3): the generation and its
/// ref object IDs, the reachability sets of the integration and release refs
/// at that generation, the run trailer index, the curated merge index, the
/// project integration view, and the shared <see cref="Catalog"/>. Readers join
/// these with the current task; none of them starts Git.
/// </summary>
public sealed record GitPublishedFacts(
    string RepoId,
    string WatchPath,
    string RepositoryRoot,
    long Generation,
    DateTimeOffset PublishedAt,
    string State,
    IReadOnlyDictionary<string, string> Refs,
    string IntegrationBranch,
    string ReleaseBranch,
    IReadOnlyDictionary<string, GitReachableSet> Reachability,
    IReadOnlyDictionary<string, IReadOnlyList<string>> RunCommits,
    IReadOnlyDictionary<string, IReadOnlyList<GitIntegrationMergeCommit>> Merges,
    GitStoredProjectView? ProjectView,
    GitRepositoryFactCatalog Catalog)
{
    public const string ReadyState = "ready";
    public const string RestoredState = "restored";
    public const string UnavailableState = "unavailable";

    /// <summary>The tip of a short or full ref name at this generation, or null.</summary>
    public string? Tip(string name)
        => GitRefObjectIds.Resolve(Refs, name) is { } full && GitReachabilityIndex.IsSha(Refs[full]) ? Refs[full] : null;

    /// <summary>
    /// True when <paramref name="sha"/> is reachable from the local branch or
    /// its <c>origin/</c> mirror at this generation, the rule of
    /// <c>merge-base --is-ancestor</c> against both.
    /// </summary>
    public bool IsContainedIn(string sha, string branch)
        => Reach("refs/heads/" + branch)?.Contains(sha) == true
            || Reach("refs/remotes/origin/" + branch)?.Contains(sha) == true;

    public GitReachableSet? Reach(string fullRef) => Reachability.GetValueOrDefault(fullRef);

    /// <summary>Facts for a project that has no Git repository: every join answers from the task alone.</summary>
    public static GitPublishedFacts Unavailable(string watchPath, string integrationBranch) => new(
        "", watchPath, "", 0, DateTimeOffset.MinValue, UnavailableState, new Dictionary<string, string>(),
        integrationBranch, TaskProvenanceService.ReleaseBranch, new Dictionary<string, GitReachableSet>(),
        new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<string, IReadOnlyList<GitIntegrationMergeCommit>>(),
        null, new GitRepositoryFactCatalog());
}

/// <summary>What a read found for a task's repository.</summary>
public readonly record struct GitFactsLookup(bool Known, GitPublishedFacts? Facts);

/// <summary>
/// The request side of the Git fact store (Git facts S3): the published facts
/// per repository and the priority queue to the producer. Request handlers
/// read here and never start Git. A miss asks the producer for the missing
/// work and answers <c>warming</c>; the producer's next run, a short debounce
/// later, fills it.
/// </summary>
public sealed class GitCardFactReader : AgentStudio.Diagnostics.IBoundedCacheOwner
{
    private readonly ConcurrentDictionary<string, Slot> _repos = new(FileSystemPathComparer.Instance);
    private readonly GitFactStore? _store;

    public GitCardFactReader(GitFactStore? store = null)
    {
        _store = store;
    }

    /// <summary>Raised after a repository's facts were published; the argument is the watch path.</summary>
    public event Action<string>? Published;

    /// <summary>The repository facts of a task's watch path.</summary>
    public GitFactsLookup Read(string? watchPath)
    {
        if (string.IsNullOrWhiteSpace(watchPath)) return default;
        return _repos.TryGetValue(Normalize(watchPath), out var slot) ? new GitFactsLookup(true, slot.Facts) : default;
    }

    /// <summary>The repository facts of a project by its indexed name or watch path.</summary>
    public GitFactsLookup ReadProject(string project)
    {
        if (string.IsNullOrWhiteSpace(project)) return default;
        if (_repos.TryGetValue(Normalize(project), out var byPath)) return new GitFactsLookup(true, byPath.Facts);
        var slot = _repos.Values.FirstOrDefault(candidate =>
            string.Equals(candidate.RepoId, project, StringComparison.OrdinalIgnoreCase));
        return slot is null ? default : new GitFactsLookup(true, slot.Facts);
    }

    /// <summary>
    /// Queues <paramref name="work"/> for the repository's producer with
    /// priority. The producer runs outside this request: the read scope and
    /// the execution context do not flow into it.
    /// </summary>
    public void Request(string? watchPath, IReadOnlyCollection<GitFactWork> work)
    {
        if (work.Count == 0 || string.IsNullOrWhiteSpace(watchPath)) return;
        if (!_repos.TryGetValue(Normalize(watchPath), out var slot) || slot.RequestWork is null) return;
        using var detached = GitReadRequestGuard.Detach();
        using var suppressed = ExecutionContext.SuppressFlow();
        slot.RequestWork(work);
    }

    /// <summary>
    /// The authors of the stored commits by SHA, without their file lists. A
    /// commit the store does not have is absent. No Git, nothing is queued.
    /// </summary>
    internal IReadOnlyDictionary<string, string> CommitAuthors(string? watchPath, IReadOnlyCollection<string> shas)
        => _store is not null && Read(watchPath).Facts is { } facts
            ? _store.ReadCommitAuthors(facts.RepoId, shas) : new Dictionary<string, string>();

    /// <summary>The manifest of a diff object, from memory or the store. Null when it does not exist yet.</summary>
    public GitDiffObjectManifest? DiffObject(GitPublishedFacts facts, string objectId)
    {
        if (facts.Catalog.Manifest(objectId) is { } known) return known;
        if (_store is null) return null;
        var stored = _store.ReadDiffObjects([objectId]).GetValueOrDefault(objectId);
        if (stored is not null) facts.Catalog.AddManifest(stored);
        return stored;
    }

    /// <summary>The patches of a diff object, all files or one path. No Git.</summary>
    internal IReadOnlyList<GitPatchFile> DiffPatches(GitPublishedFacts facts, string objectId, string? path)
    {
        if (facts.Catalog.MemoryObject(objectId) is { } memory)
            return path is null ? memory.Patches
                : memory.Patches.Where(file => string.Equals(file.Path, path, StringComparison.Ordinal)).ToList();
        return _store?.ReadDiffObjectPatches(objectId, path) ?? [];
    }

    /// <summary>
    /// A repository file at a commit, or null when the producer has not stored
    /// it yet; <see cref="GitFileObjectFact.Missing"/> and
    /// <see cref="GitFileObjectFact.Oversized"/> mark one without content. No Git.
    /// </summary>
    internal GitFileObjectFact? FileObject(GitPublishedFacts facts, string sha, string path)
        => _store?.ReadFileObject(facts.RepoId, AgentStudio.Tasks.TaskFileSources.Code, facts.RepositoryRoot, sha, path);

    /// <summary>The bounded fact catalog of each published repository (AGT-4799 memory monitor).</summary>
    public IEnumerable<AgentStudio.Diagnostics.BoundedCacheReading> BoundedCaches()
    {
        var seen = new HashSet<GitRepositoryFactCatalog>(ReferenceEqualityComparer.Instance);
        foreach (var slot in _repos.Values)
        {
            if (Volatile.Read(ref slot.Facts) is not { } facts || !seen.Add(facts.Catalog)) continue;
            foreach (var reading in facts.Catalog.Usage())
                yield return reading with { Cache = $"{facts.RepoId}:{reading.Cache}" };
        }
    }

    internal void Register(string watchPath, string repoId, Action<IReadOnlyCollection<GitFactWork>> requestWork)
        => _repos[Normalize(watchPath)] = new Slot(repoId, requestWork);

    internal void Unregister(string watchPath) => _repos.TryRemove(Normalize(watchPath), out _);

    internal void Publish(string watchPath, GitPublishedFacts facts)
    {
        var key = Normalize(watchPath);
        var slot = _repos.GetOrAdd(key, _ => new Slot(facts.RepoId, null));
        Volatile.Write(ref slot.Facts, facts);
        try { Published?.Invoke(watchPath); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SilentCatch.Note(ex, "GitCardFactReader: published handler failed");
        }
    }

    /// <summary>Returns true after a durable write, or keeps the object in memory if the store is unavailable.</summary>
    internal bool Store(GitRepositoryFactCatalog catalog, GitDiffObject diff)
    {
        if (_store is { IsAvailable: true } && _store.WriteDiffObject(diff))
        {
            catalog.AddManifest(diff.Manifest);
            return true;
        }

        catalog.AddMemoryObject(diff);
        return false;
    }

    private static string Normalize(string path) => AgentStudio.Tasks.TaskListGitProjectionCache.NormalizePath(path);

    private sealed class Slot(string repoId, Action<IReadOnlyCollection<GitFactWork>>? requestWork)
    {
        public string RepoId { get; } = repoId;
        public Action<IReadOnlyCollection<GitFactWork>>? RequestWork { get; } = requestWork;
        public GitPublishedFacts? Facts;
    }
}
