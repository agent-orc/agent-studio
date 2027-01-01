using System.Formats.Tar;
using System.Text;

namespace AgentStudio.Git;

internal sealed partial class GitRepositoryReader
{
    // Board tile summary (AGT-3793): the request reads the last published
    // snapshot; a background refresh recomputes it when the observed ref and
    // index files of a project moved, or when the snapshot is older than the
    // working-tree bound below (unstaged edits move no Git file).
    private readonly object _summaryLock = new();
    private SummarySnapshot? _summary;
    private Task<List<GitProjectSummary>>? _summaryRefresh;
    internal static readonly TimeSpan SummaryWorkingTreeMaxAge = TimeSpan.FromSeconds(60);

    private sealed record SummarySnapshot(List<GitProjectSummary> Summaries, IReadOnlyList<string> Keys, DateTime At);

    // ---- HEAD-keyed git memoization (AGT-2013, shared primitive with AGT-2007) ----
    //
    // Git history under a branch is immutable while HEAD does not move: the
    // recent-edits directory walk and the per-file history for a given path
    // return the identical answer until a new commit lands. So those answers are
    // memoized keyed by a logical key and validated by the repo's HEAD sha - HEAD
    // unchanged => cache hit, no `git log` spawn - paying only a single cheap
    // `rev-parse HEAD` (itself briefly TTL-cached in GitReadCache) to decide hit
    // vs miss. This is the CACHE half of AGT-2013's wiki-history work and is
    // deliberately a general primitive so the task-detail git-info surface
    // (AGT-2007) can key its own history reads off HEAD the same way rather than
    // duplicating a cache.

    private readonly object _wikiSnapshotLock = new();
    private readonly Dictionary<string, WikiBranchSnapshot> _wikiSnapshots = new(StringComparer.Ordinal);

    /// <summary>
    /// HEAD sha at <paramref name="root"/>, cached for ~2s so a burst of wiki
    /// requests (tree + recent + history when a page is opened) shares one
    /// <c>rev-parse HEAD</c> spawn instead of one per call. Returns null when the
    /// path is not a git repository. The spawn, when it does happen, still records
    /// into the ambient <see cref="GitProcessTelemetry"/> scope.
    /// </summary>
    public string? GetHeadShaCached(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        // AGT-3793: the ref files answer without a process and always name the
        // current commit; the TTL only spares the Git fallback.
        if (Directory.Exists(root))
        {
            switch (GitRefFiles.TryResolveHead(root, out var fromFiles))
            {
                case GitRefFileAnswer.Found: return fromFiles;
                case GitRefFileAnswer.Absent: return null;
            }
        }
        if (_cache.TryGetHeadSha(root, out var cached)) return cached;
        var sha = ReadHeadShaAt(root);
        _cache.StoreHeadSha(root, sha);
        return sha;
    }

    /// <summary>Resolves a branch or remote-tracking ref with the shared short TTL.</summary>
    public string? GetRefShaCached(string root, string gitRef)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(gitRef)
            || !IsLikelyBranchName(gitRef)) return null;
        if (_cache.TryGetRefSha(root, gitRef, out var cached)) return cached;
        return GetRefShaFresh(root, gitRef);
    }

    /// <summary>
    /// Resolves a ref with NO TTL window, then refreshes the shared cache with
    /// the result. A caller that has just fetched must see the commit the fetch
    /// wrote: reading through the two-second window would let a sync triggered
    /// immediately after a merge report "already published" against the
    /// pre-fetch SHA and silently miss a revision until the next tick.
    /// </summary>
    public string? GetRefShaFresh(string root, string gitRef)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(gitRef)
            || !IsLikelyBranchName(gitRef)) return null;
        var (output, _, code) = RunGitArgs(root, "rev-parse", "--verify", "--quiet", gitRef + "^{commit}");
        var sha = code == 0 ? output.Trim() : null;
        if (string.IsNullOrWhiteSpace(sha)) sha = null;
        _cache.StoreRefSha(root, gitRef, sha);
        return sha;
    }

    /// <summary>
    /// Proves legacy content equivalence without checking out or updating a ref.
    /// A conflicted merge or unavailable object is never integration proof.
    /// </summary>
    internal bool? IsIntegratedByContent(string root, string targetSha, string commitSha)
    {
        if (!ReviewSubjectStore.IsValidResultSha(targetSha)
            || commitSha.Length is < 7 or > 40 || !commitSha.All(Uri.IsHexDigit)) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (tree, _, treeCode) = RunGitArgs(root, timeout.Token, "rev-parse", "--verify", targetSha + "^{tree}");
        if (treeCode != 0) return null;
        var (merged, _, mergeCode) = RunGitArgs(root, timeout.Token,
            "merge-tree", "--write-tree", targetSha, commitSha);
        if (mergeCode > 1 || mergeCode < 0) return null;
        return mergeCode == 0 && string.Equals(tree.Trim(), merged.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal IReadOnlyList<string> GetCommitPathsAtRoot(string root, string sha)
    {
        if (sha.Length is < 7 or > 40 || !sha.All(Uri.IsHexDigit)) return [];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (paths, _, code) = RunGitArgs(root, timeout.Token,
            "diff-tree", "--root", "--no-commit-id", "--name-only", "-r", "-m", "-z", sha);
        return code == 0 ? paths.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToList() : [];
    }

    /// <summary>
    /// Materializes docs/ from a configured ref without changing any checkout.
    /// The immutable SHA is the cache key, so a warm wiki request performs no
    /// archive work and a moved branch creates exactly one new snapshot.
    /// </summary>
    public WikiBranchSnapshot GetWikiBranchSnapshotCached(string repoRoot, string gitRef)
    {
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root))
            return new(gitRef, "", "", "", "Repository not found.");
        var sha = GetRefShaCached(root, gitRef);
        if (sha == null)
            return new(gitRef, "", "", "", $"Git ref '{gitRef}' was not found. Fetch it or choose another wiki source.");

        return MaterializeWikiSnapshot(root, gitRef, sha);
    }

    /// <summary>
    /// Materializes docs/ at an ALREADY-RESOLVED commit. Hosted wiki publication
    /// resolves the accepted revision once and then pins every read to that
    /// commit, so it must be able to materialize a specific SHA instead of
    /// re-resolving a ref that may have moved in the meantime.
    /// </summary>
    public WikiBranchSnapshot GetWikiSnapshotForShaCached(string repoRoot, string gitRef, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha))
            return new(gitRef, "", "", "", "No commit was resolved for the wiki source.");
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root))
            return new(gitRef, sha, ShortSha(sha), "", "Repository not found.");
        return MaterializeWikiSnapshot(root, gitRef, sha);
    }

    /// <summary>
    /// Per-repository parent of the SHA-addressed wiki snapshot directories.
    /// Exposed so the publication service can bound snapshot retention without
    /// re-deriving the layout.
    /// </summary>
    public static string WikiSnapshotBaseDir(string repoRoot)
    {
        var normalized = string.IsNullOrWhiteSpace(repoRoot) ? "" : repoRoot;
        var rootHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12];
        return Path.Combine(Path.GetTempPath(), "agent-studio", "wiki-snapshots", rootHash);
    }

    private static string ShortSha(string sha) => sha[..Math.Min(8, sha.Length)];

    private static void TryDeleteSnapshotStaging(string staging)
    {
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "Wiki snapshot staging folder could not be removed.");
        }
    }

    private WikiBranchSnapshot MaterializeWikiSnapshot(string root, string gitRef, string sha)
    {
        var key = root + CacheKeySep + sha;
        lock (_wikiSnapshotLock)
        {
            // The docs tree, not just the folder that holds it: an entry whose
            // tree was removed (a temp sweep, an interrupted extraction) must
            // rebuild rather than hand a reader a dead snapshot root.
            if (_wikiSnapshots.TryGetValue(key, out var hit)
                && Directory.Exists(Path.Combine(hit.RootPath, "docs")))
                return hit;

            var baseDir = WikiSnapshotBaseDir(root);
            var snapshotRoot = Path.Combine(baseDir, sha);
            var docsDir = Path.Combine(snapshotRoot, "docs");
            if (!Directory.Exists(docsDir))
            {
                // Build in a staging folder and publish it with one directory
                // move. A process that dies mid-extract therefore leaves an
                // abandoned staging folder behind instead of a half-populated
                // snapshot that the next reader would mistake for a complete
                // tree. This is the atomicity the hosted-publication promotion
                // relies on.
                var staging = Path.Combine(baseDir, $".staging-{Guid.NewGuid():N}");
                try
                {
                    Directory.CreateDirectory(staging);
                    var archive = Path.Combine(staging, "docs.tar");
                    var (_, error, code) = RunGitArgs(root, "archive", "--format=tar", $"--output={archive}", sha, "--", "docs");
                    if (code != 0)
                        return new(gitRef, sha, ShortSha(sha), snapshotRoot,
                            string.IsNullOrWhiteSpace(error) ? "The selected ref has no readable docs/ tree." : error.Trim());
                    TarFile.ExtractToDirectory(archive, staging, overwriteFiles: true);
                    File.Delete(archive);
                    if (!Directory.Exists(Path.Combine(staging, "docs")))
                        return new(gitRef, sha, ShortSha(sha), snapshotRoot,
                            "The selected ref has no readable docs/ tree.");
                    // A leftover snapshotRoot without docs/ is the residue of an
                    // earlier interrupted extraction; no reader can be inside it.
                    if (Directory.Exists(snapshotRoot)) Directory.Delete(snapshotRoot, recursive: true);
                    Directory.Move(staging, snapshotRoot);
                }
                catch (Exception ex)
                {
                    return new(gitRef, sha, ShortSha(sha), snapshotRoot,
                        $"Could not materialize the wiki source: {ex.Message}");
                }
                finally
                {
                    TryDeleteSnapshotStaging(staging);
                }
            }

            var snapshot = new WikiBranchSnapshot(gitRef, sha, ShortSha(sha), snapshotRoot, null);
            _wikiSnapshots[key] = snapshot;
            return snapshot;
        }
    }

    /// <summary>
    /// Serves <paramref name="compute"/>'s result from cache when the repo HEAD at
    /// <paramref name="root"/> is unchanged since it was last computed for
    /// <paramref name="logicalKey"/>, else recomputes and stores it. A new commit
    /// moves HEAD and transparently invalidates every dependent entry. Bounded LRU.
    /// When HEAD cannot be read (the path is not a repo) it falls back to a live
    /// compute with no caching, so behaviour degrades to "always fresh", never to
    /// a wrong cached hit. <paramref name="compute"/> must return a non-null
    /// reference (a null result is not cached and is recomputed each call). The
    /// compute runs outside the lock; a rare concurrent double-miss just computes
    /// twice, which is harmless for these idempotent read-only lookups.
    /// </summary>
    public T MemoizeByHead<T>(string root, string logicalKey, Func<T> compute) where T : class
    {
        var head = GetHeadShaCached(root);
        if (head == null) return compute();

        if (_cache.TryGetHeadKeyed<T>(logicalKey, head, out var hit)) return hit;

        var value = compute();
        if (value == null) return value;

        _cache.StoreHeadKeyed(logicalKey, head, value);
        return value;
    }
}
