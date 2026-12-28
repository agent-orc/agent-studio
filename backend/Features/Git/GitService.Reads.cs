using System.Diagnostics;

namespace AgentStudio.Git;

/// <summary>
/// The read half of the <see cref="GitService"/> facade (AGT-4853 slice
/// git-read). Repository discovery, status, diff, content, history, wiki,
/// inventory and ancestry queries live in <see cref="GitRepositoryReader"/>
/// and their caches in <see cref="GitReadCache"/>; these members keep the
/// existing call sites on <see cref="GitService"/> unchanged. New read code
/// can take <see cref="Reader"/> directly.
/// </summary>
public partial class GitService
{
    private readonly GitReadCache _readCache;
    private readonly GitRepositoryReader _reader;

    /// <summary>The repository reader behind this facade.</summary>
    internal GitRepositoryReader Reader => _reader;

    /// <inheritdoc />
    public IEnumerable<ApiCacheReading> CacheReadings() => _readCache.CacheReadings();

    /// <summary>
    /// Observer of every command the facade runs: one that can write
    /// (<see cref="GitReadCache.CanWrite"/>) invalidates the fresh heads and
    /// short-lived observations, also when it failed part-way.
    /// </summary>
    private void InvalidateReadsAfterWrite(ProcessStartInfo command)
    {
        if (GitReadCache.CanWrite(command)) _readCache.InvalidateAfterWrite();
    }

    /// <summary>
    /// The <c>--</c> terminator that marks every preceding argument as a
    /// revision; see <see cref="GitRepositoryReader.RevisionsOnly"/>.
    /// </summary>
    private const string RevisionsOnly = GitRepositoryReader.RevisionsOnly;

    internal const long MaxWorkingTreeFileReadBytes = GitRepositoryReader.MaxWorkingTreeFileReadBytes;

    internal static TimeSpan SummaryWorkingTreeMaxAge => GitRepositoryReader.SummaryWorkingTreeMaxAge;

    internal int InventoryRefreshQueueWrites => _reader.InventoryRefreshQueueWrites;

    /// <summary>Raised with the project name after a background inventory refresh published.</summary>
    internal event Action<string>? InventoryRefreshed
    {
        add => _reader.InventoryRefreshed += value;
        remove => _reader.InventoryRefreshed -= value;
    }

    // ---- Cache probes kept for existing tests ----

    /// <inheritdoc cref="GitReadCache.InvalidateToplevels"/>
    internal static void InvalidateToplevelCache(string fixtureRoot) => GitReadCache.InvalidateToplevels(fixtureRoot);

    internal int StatusCacheCount => _readCache.StatusCount;

    internal void InvalidateStatusCache() => _readCache.InvalidateStatus();

    /// <inheritdoc cref="GitReadCache.InvalidateHeadKeyed"/>
    internal void InvalidateHeadKeyedCaches() => _readCache.InvalidateHeadKeyed();

    /// <summary>
    /// Drops the cached hygiene snapshots. Tests that mutate a fixture repository
    /// outside the facade call this; production lets the 3 s TTL roll over.
    /// </summary>
    public void InvalidateHygieneCache() => _readCache.InvalidateHygiene();

    internal long ShaRangeCachedBytes => _readCache.ShaRangeBytes;
    internal long ShaRangeCacheBudgetBytes => _readCache.ShaRangeBudgetBytes;
    internal long ShaRangeEntryMaxBytes => _readCache.ShaRangeEntryMaxBytes;
    internal long HeadKeyedCachedBytes => _readCache.HeadKeyedBytes;
    internal long HeadKeyedCacheBudgetBytes => _readCache.HeadKeyedBudgetBytes;

    internal bool TryGetShaRangeCached<T>(string key, out T value) where T : class
        => _readCache.TryGetShaRange(key, out value);

    internal void StoreShaRangeCached(string key, object value) => _readCache.StoreShaRange(key, value);

    // ---- Forwarded queries ----

    public HashSet<string> GetReachableShaSet(string repoRoot, string baseSha, string tipRef)
        => _reader.GetReachableShaSet(repoRoot, baseSha, tipRef);

    public HashSet<string> GetAncestorShaSet(string repoRoot, string tipRef)
        => _reader.GetAncestorShaSet(repoRoot, tipRef);

    public HashSet<string> GetAncestorShaSet(string repoRoot, IReadOnlyCollection<string> tipRefs)
        => _reader.GetAncestorShaSet(repoRoot, tipRefs);

    internal bool TryGetAncestorShaSet(string repoRoot, IReadOnlyCollection<string> tipRefs, out HashSet<string> set)
        => _reader.TryGetAncestorShaSet(repoRoot, tipRefs, out set);

    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetCommitParentGraph(string repoRoot, IReadOnlyCollection<string> tipRefs)
        => _reader.GetCommitParentGraph(repoRoot, tipRefs);

    public IReadOnlyDictionary<string, IReadOnlyList<GitIntegrationMerge>> GetIntegrationMergesByKey(string repoRoot, IReadOnlyCollection<string> tipRefs)
        => _reader.GetIntegrationMergesByKey(repoRoot, tipRefs);

    public List<GitIntegrationMergeCommit> GetIntegrationMergeCommits(string repoRoot, string integrationRef)
        => _reader.GetIntegrationMergeCommits(repoRoot, integrationRef);

    internal static string? ParseIntegrationMergeKey(string subject)
        => GitRepositoryReader.ParseIntegrationMergeKey(subject);

    internal bool TryGetLatestVersionTag(string repoRoot, out string? tag)
        => _reader.TryGetLatestVersionTag(repoRoot, out tag);

    public DateTime? GetTipCommitDateUtc(string repoRoot, string tipRef)
        => _reader.GetTipCommitDateUtc(repoRoot, tipRef);

    internal bool TryGetTipCommitDateUtc(string repoRoot, string tipRef, out DateTime? value)
        => _reader.TryGetTipCommitDateUtc(repoRoot, tipRef, out value);

    internal bool TryGetMainlineCommitsForScope(string repoRoot, string branch, IReadOnlyList<string> includePrefixes, IReadOnlyList<string> excludePrefixes, out List<GitCommitInfo> commits, string? sinceRef = null, string? sinceDateIso = null)
        => _reader.TryGetMainlineCommitsForScope(repoRoot, branch, includePrefixes, excludePrefixes, out commits, sinceRef, sinceDateIso);

    internal static string? NormalizePathspec(string? prefix)
        => GitRepositoryReader.NormalizePathspec(prefix);

    public List<GitFileChange> GetCommitFiles(string jobId, string? watchPath, string sha)
        => _reader.GetCommitFiles(jobId, watchPath, sha);

    internal List<GitFileChange> GetCommitFilesAtRoot(string root, string sha)
        => _reader.GetCommitFilesAtRoot(root, sha);

    public (int FilesChanged, int Added, int Removed) GetCommitStat(string jobId, string? watchPath, string sha)
        => _reader.GetCommitStat(jobId, watchPath, sha);

    public string GetCommitDiff(string jobId, string? watchPath, string sha, string? path)
        => _reader.GetCommitDiff(jobId, watchPath, sha, path);

    public GitDiffLookupResult GetCommitDiffResult(string jobId, string? watchPath, string sha, string? path)
        => _reader.GetCommitDiffResult(jobId, watchPath, sha, path);

    public List<GitFileChange> GetAggregateCommitFiles(string jobId, string? watchPath, IEnumerable<string> shas)
        => _reader.GetAggregateCommitFiles(jobId, watchPath, shas);

    public string GetAggregateCommitDiff(string jobId, string? watchPath, IEnumerable<string> shas, string? path)
        => _reader.GetAggregateCommitDiff(jobId, watchPath, shas, path);

    public GitDiffLookupResult GetAggregateCommitDiffResult(string jobId, string? watchPath, IEnumerable<string> shas, string? path)
        => _reader.GetAggregateCommitDiffResult(jobId, watchPath, shas, path);

    public string? GetHeadSha(string jobId, string? watchPath)
        => _reader.GetHeadSha(jobId, watchPath);

    public string? ReadHeadShaAt(string root)
        => _reader.ReadHeadShaAt(root);

    public string? ReadBranchAt(string root)
        => _reader.ReadBranchAt(root);

    public string? ReadCurrentBranchAt(string root)
        => _reader.ReadCurrentBranchAt(root);

    public string? ReadOriginUrlAt(string root)
        => _reader.ReadOriginUrlAt(root);

    public List<GitCommitInfo> GetCommitsInShaRange(string jobId, string? watchPath, string? beforeSha, string? afterSha)
        => _reader.GetCommitsInShaRange(jobId, watchPath, beforeSha, afterSha);

    public static string WorktreeRunCommitTrailer(string jobId)
        => GitRepositoryReader.WorktreeRunCommitTrailer(jobId);

    public List<GitCommitInfo> GetTaskRunCommits(string jobId, string? watchPath)
        => _reader.GetTaskRunCommits(jobId, watchPath);

    public Dictionary<string, CommitMeta> GetCommitMeta(string jobId, string? watchPath, IEnumerable<string> shas)
        => _reader.GetCommitMeta(jobId, watchPath, shas);

    internal Dictionary<string, CommitMeta> GetCommitMetaAtRoot(string root, IEnumerable<string> shas)
        => _reader.GetCommitMetaAtRoot(root, shas);

    public List<GitFileChange> GetFilesChangedInShaRange(string jobId, string? watchPath, string? beforeSha, string? afterSha)
        => _reader.GetFilesChangedInShaRange(jobId, watchPath, beforeSha, afterSha);

    public List<GitFileChange> GetFilesChangedInRangeAtRoot(string root, string beforeSha, string afterSha)
        => _reader.GetFilesChangedInRangeAtRoot(root, beforeSha, afterSha);

    public string GetDiffInShaRange(string jobId, string? watchPath, string? beforeSha, string? afterSha, string? path)
        => _reader.GetDiffInShaRange(jobId, watchPath, beforeSha, afterSha, path);

    private static bool IsLikelyShaOrRef(string s)
        => GitRepositoryReader.IsLikelyShaOrRef(s);

    private static bool IsLikelyBranchName(string s)
        => GitRepositoryReader.IsLikelyBranchName(s);

    private static bool IsLikelyRefPattern(string s)
        => GitRepositoryReader.IsLikelyRefPattern(s);

    public bool HasOriginRemote(string repoRoot)
        => _reader.HasOriginRemote(repoRoot);

    private bool HasRemote(string repoRoot, string remote)
        => _reader.HasRemote(repoRoot, remote);

    public List<GitCommitInfo> GetCommitsBetween(string jobId, string? watchPath, DateTime fromUtc, DateTime toUtc, int paddingSeconds = 5)
        => _reader.GetCommitsBetween(jobId, watchPath, fromUtc, toUtc, paddingSeconds);

    public List<GitCommitInfo> GetFileHistory(string repoRoot, string repoRelPath, int limit = 50, string? atRef = null)
        => _reader.GetFileHistory(repoRoot, repoRelPath, limit, atRef);

    public List<GitRecentFileEdit> GetRecentEditsUnderPath(string repoRoot, string repoRelDir, int limit = 20, int commitScan = 200, string? atRef = null)
        => _reader.GetRecentEditsUnderPath(repoRoot, repoRelDir, limit, commitScan, atRef);

    public List<GitRecentFileEdit> GetLatestFileEditsUnderPathCached(string repoRoot, string repoRelDir)
        => _reader.GetLatestFileEditsUnderPathCached(repoRoot, repoRelDir);

    public IReadOnlyDictionary<string, DateTime> GetFirstFileAdditionsUnderPathCached(string repoRoot, string repoRelDir, string? revision = null)
        => _reader.GetFirstFileAdditionsUnderPathCached(repoRoot, repoRelDir, revision);

    internal static Dictionary<string, DateTime> ParseFirstFileAdditions(string output)
        => GitRepositoryReader.ParseFirstFileAdditions(output);

    public List<DateTime> GetCommitAuthorDatesUnderPaths(string repoRoot, IReadOnlyCollection<string> repoRelPaths, int maxCommits = 500)
        => _reader.GetCommitAuthorDatesUnderPaths(repoRoot, repoRelPaths, maxCommits);

    internal static List<GitRecentFileEdit> ParseRecentEdits(string output, int limit)
        => GitRepositoryReader.ParseRecentEdits(output, limit);

    public string? GetLatestModelForPath(string repoRoot, string repoRelPath, string? atRef = null)
        => _reader.GetLatestModelForPath(repoRoot, repoRelPath, atRef);

    internal static string? ParseModelTrailer(string trailerOutput, string? humanCoAuthorEmail = null)
        => GitRepositoryReader.ParseModelTrailer(trailerOutput, humanCoAuthorEmail);

    public string? GetFileAtCommit(string repoRoot, string sha, string repoRelPath)
        => _reader.GetFileAtCommit(repoRoot, sha, repoRelPath);

    public bool FileExistsAtCommit(string repoRoot, string sha, string repoRelPath)
        => _reader.FileExistsAtCommit(repoRoot, sha, repoRelPath);

    public IReadOnlyList<string> ListRevisions(string repoRoot, string tip, string? exclusiveBase, int maxCount)
        => _reader.ListRevisions(repoRoot, tip, exclusiveBase, maxCount);

    public IReadOnlyList<RevisionDetail> ListRevisionDetails(string repoRoot, string tip, string? exclusiveBase, int maxCount, bool includeMessages = true)
        => _reader.ListRevisionDetails(repoRoot, tip, exclusiveBase, maxCount, includeMessages);

    public IReadOnlyList<AgentStudio.Deploy.RangeCommit> ListRangeCommits(string repoRoot, string tip, string? exclusiveBase, int maxCount)
        => _reader.ListRangeCommits(repoRoot, tip, exclusiveBase, maxCount);

    public bool? TryIsAncestor(string repoRoot, string ancestor, string descendant)
        => _reader.TryIsAncestor(repoRoot, ancestor, descendant);

    public IReadOnlyList<string>? ListFilesAtCommit(string repoRoot, string sha, string directory)
        => _reader.ListFilesAtCommit(repoRoot, sha, directory);

    public bool ArchiveCommit(string repoRoot, string sha, string? path, string outputFile)
        => _reader.ArchiveCommit(repoRoot, sha, path, outputFile);

    public string? GetFileAtParentOfCommit(string repoRoot, string sha, string repoRelPath)
        => _reader.GetFileAtParentOfCommit(repoRoot, sha, repoRelPath);

    public WikiDocGitInfo GetWikiDocGitInfoCached(string repoRoot, string repoRelPath, int limit = 50, string? atCommit = null)
        => _reader.GetWikiDocGitInfoCached(repoRoot, repoRelPath, limit, atCommit);

    public string? GetFileAtCommitCached(string repoRoot, string sha, string repoRelPath)
        => _reader.GetFileAtCommitCached(repoRoot, sha, repoRelPath);

    public List<GitProjectSummary> GetSummaries()
        => _reader.GetSummaries();

    internal Task<List<GitProjectSummary>> RefreshSummariesAsync()
        => _reader.RefreshSummariesAsync();

    public GitHygieneStatus GetProjectHygiene(string projectName)
        => _reader.GetProjectHygiene(projectName);

    public PreviewRepositoryContext GetPreviewContext(string projectName, string? workingDirectory, string? configuredIntegrationBranch)
        => _reader.GetPreviewContext(projectName, workingDirectory, configuredIntegrationBranch);

    public GitHygieneStatus GetJobHygiene(string jobId, string? watchPath, bool isActiveJob = false)
        => _reader.GetJobHygiene(jobId, watchPath, isActiveJob);

    public GitProjectInventory GetProjectInventory(string projectName)
        => _reader.GetProjectInventory(projectName);

    internal Task RunInventoryRefreshLoopAsync(CancellationToken stoppingToken)
        => _reader.RunInventoryRefreshLoopAsync(stoppingToken);

    internal Task<GitProjectInventory> RefreshProjectInventoryAsync(string projectName, CancellationToken cancellationToken = default)
        => _reader.RefreshProjectInventoryAsync(projectName, cancellationToken);

    public GitHistoryPage GetProjectHistory(string projectName, int offset, int pageSize)
        => _reader.GetProjectHistory(projectName, offset, pageSize);

    internal static IReadOnlyList<GitCommitRef> ParseGraphRefs(string? decorations)
        => GitRepositoryReader.ParseGraphRefs(decorations);

    internal static List<GitWorktreeEntry> ParseWorktreePorcelain(string output)
        => GitRepositoryReader.ParseWorktreePorcelain(output);

    internal static string CategorizeBranch(string name)
        => GitRepositoryReader.CategorizeBranch(name);

    internal static (int Ahead, int Behind) ParseAheadBehind(string? track)
        => GitRepositoryReader.ParseAheadBehind(track);

    public List<GitFileChange> GetProjectCommitFiles(string projectName, string sha)
        => _reader.GetProjectCommitFiles(projectName, sha);

    public GitDiffLookupResult GetProjectCommitDiffResult(string projectName, string sha, string? path)
        => _reader.GetProjectCommitDiffResult(projectName, sha, path);

    public string? GetHeadShaCached(string root)
        => _reader.GetHeadShaCached(root);

    public string? GetRefShaCached(string root, string gitRef)
        => _reader.GetRefShaCached(root, gitRef);

    public string? GetRefShaFresh(string root, string gitRef)
        => _reader.GetRefShaFresh(root, gitRef);

    internal bool? IsIntegratedByContent(string root, string targetSha, string commitSha)
        => _reader.IsIntegratedByContent(root, targetSha, commitSha);

    internal IReadOnlyList<string> GetCommitPathsAtRoot(string root, string sha)
        => _reader.GetCommitPathsAtRoot(root, sha);

    public WikiBranchSnapshot GetWikiBranchSnapshotCached(string repoRoot, string gitRef)
        => _reader.GetWikiBranchSnapshotCached(repoRoot, gitRef);

    public WikiBranchSnapshot GetWikiSnapshotForShaCached(string repoRoot, string gitRef, string sha)
        => _reader.GetWikiSnapshotForShaCached(repoRoot, gitRef, sha);

    public static string WikiSnapshotBaseDir(string repoRoot)
        => GitRepositoryReader.WikiSnapshotBaseDir(repoRoot);

    public T MemoizeByHead<T>(string root, string logicalKey, Func<T> compute) where T : class
        => _reader.MemoizeByHead(root, logicalKey, compute);

    public string? ResolveProjectRepoRoot(string projectName)
        => _reader.ResolveProjectRepoRoot(projectName);

    public string? ResolveRepositoryRoot(WatchPathEntry entry)
        => _reader.ResolveRepositoryRoot(entry);

    public string? ResolveRepoRoot(string jobId, string? watchPath)
        => _reader.ResolveRepoRoot(jobId, watchPath);

    public string? ResolveRepoRoot(TaskInfo info)
        => _reader.ResolveRepoRoot(info);

    public string? ResolveConfiguredRepoPath(string jobId, string? watchPath)
        => _reader.ResolveConfiguredRepoPath(jobId, watchPath);

    private GitRepositoryReader.RunLocation? ResolveRunLocation(string jobId, string? watchPath)
        => _reader.ResolveRunLocation(jobId, watchPath);

    public string? ResolveRepoRootForProject(string projectName)
        => _reader.ResolveRepoRootForProject(projectName);

    public string? FindRepoRootForProject(string projectName)
        => _reader.FindRepoRootForProject(projectName);

    public string? ResolveRepoRootForWatchPath(string? watchPath)
        => _reader.ResolveRepoRootForWatchPath(watchPath);

    public bool HasConfiguredRepository(string? watchPath)
        => _reader.HasConfiguredRepository(watchPath);

    public bool HasUsableConfiguredRepository(string? watchPath)
        => _reader.HasUsableConfiguredRepository(watchPath);

    public bool IsGitRepo(string? path)
        => _reader.IsGitRepo(path);

    public bool RepoHasUncommittedChanges(string repoRoot)
        => _reader.RepoHasUncommittedChanges(repoRoot);

    public string? GetPorcelainStatus(string repoRoot)
        => _reader.GetPorcelainStatus(repoRoot);

    public GitStatusResult GetStatus(string jobId, string? watchPath, bool preferRunLocation = false)
        => _reader.GetStatus(jobId, watchPath, preferRunLocation);

    public GitStatusResult GetStatusForRepoRoot(string repoRoot)
        => _reader.GetStatusForRepoRoot(repoRoot);

    private static Dictionary<string, string> ParsePorcelainStatus(string statusOut)
        => GitRepositoryReader.ParsePorcelainStatus(statusOut);

    private (bool IsRepo, IReadOnlyList<string> Paths) ReadChangedPathsAtRoot(string repoRoot)
        => _reader.ReadChangedPathsAtRoot(repoRoot);

    public string GetDiff(string jobId, string? watchPath, string? path, bool preferRunLocation = false)
        => _reader.GetDiff(jobId, watchPath, path, preferRunLocation);

    public GitDiffLookupResult GetDiffResult(string jobId, string? watchPath, string? path, bool preferRunLocation = false)
        => _reader.GetDiffResult(jobId, watchPath, path, preferRunLocation);

    public GitFileContentResult GetFileContentResult(string jobId, string? watchPath, string? path, bool preferRunLocation = false)
        => _reader.GetFileContentResult(jobId, watchPath, path, preferRunLocation);

    internal static string? ResolveToplevelOrNull(string path)
        => GitRepositoryReader.ResolveToplevelOrNull(path);

    private string? ResolveGitToplevel(string path)
        => _reader.ResolveGitToplevel(path);

    public bool BranchExists(string repoRoot, string branch)
        => _reader.BranchExists(repoRoot, branch);

    public string ResolveIntegrationBranch(string repoRoot, string? configuredBranch)
        => _reader.ResolveIntegrationBranch(repoRoot, configuredBranch);

    internal string ResolveIntegrationReadRef(string repoRoot, string? configuredBranch)
        => _reader.ResolveIntegrationReadRef(repoRoot, configuredBranch);

    public string ResolveOriginReadRef(string branch)
        => _reader.ResolveOriginReadRef(branch);

    internal bool RemoteBranchExists(string repoRoot, string branch)
        => _reader.RemoteBranchExists(repoRoot, branch);

    public string? WorktreePathForBranch(string repoRoot, string branch)
        => _reader.WorktreePathForBranch(repoRoot, branch);

    private static (int Files, int Added, int Removed) ParseShortstat(string? line)
        => GitRepositoryReader.ParseShortstat(line);
}
