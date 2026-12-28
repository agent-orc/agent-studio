using System.Diagnostics;
using System.Text;

namespace AgentStudio.Git;

/// <summary>
/// Read-only repository queries behind the <see cref="GitService"/> facade
/// (AGT-4853 slice git-read): repository location, working-tree status, diffs
/// and file content, project summary, hygiene and inventory, history, wiki
/// snapshots, ancestry and revision reads. Every command runs through the
/// shared <see cref="GitCommandRunner"/>; the caches live in
/// <see cref="GitReadCache"/>, which the facade's writers invalidate. Existing
/// callers keep using <see cref="GitService"/>, which forwards here.
/// </summary>
internal sealed partial class GitRepositoryReader
{
    private readonly GitCommandRunner _commands;
    private readonly GitReadCache _cache;
    private readonly TaskScannerService _scanner;
    private readonly ProjectRegistry _registry;
    private readonly ProjectSettingsService? _projectSettings;
    private readonly ILogger _logger;

    internal GitRepositoryReader(
        GitCommandRunner commands,
        GitReadCache cache,
        TaskScannerService scanner,
        ProjectRegistry registry,
        ProjectSettingsService? projectSettings,
        ILogger logger)
    {
        _commands = commands;
        _cache = cache;
        _scanner = scanner;
        _registry = registry;
        _projectSettings = projectSettings;
        _logger = logger;
    }

    /// <summary>
    /// Resolves a project's Git toplevel directly for mutation and explicit
    /// detail operations. These callers cannot treat a cold background
    /// inventory snapshot as proof that the repository is absent.
    /// </summary>
    private string? ResolveProjectRoot(string projectName)
    {
        var configured = ConfiguredRepositoryPath(projectName);
        return configured.Error is null ? ResolveGitToplevel(configured.Path!) : null;
    }

    /// <summary>
    /// Public counterpart to <see cref="ResolveProjectRoot"/>: the git toplevel a
    /// project's Git-Management surfaces read, resolved the same way
    /// <see cref="GetProjectInventory"/> does (scanner entry -> configured
    /// repository path -> <c>rev-parse --show-toplevel</c>). The cleanup service
    /// (<see cref="GitCleanupService"/>) uses this so the branches it analyses and
    /// prunes always come from the same checkout the Git View shows. Returns null
    /// when the project is unknown, has no configured repository, or the folder is
    /// not a git working tree.
    /// </summary>
    public string? ResolveProjectRepoRoot(string projectName) => ResolveProjectRoot(projectName);

    /// <summary>
    /// Resolves one runner entry to its authoritative Git checkout root.
    /// <c>RepositoryPath</c> wins over <c>RootPath</c>; the latter may be a
    /// monorepo subfolder, while task storage in <c>Path</c> is never treated as
    /// source. Returns null instead of handing a non-Git local folder to a
    /// mutating run.
    /// </summary>
    public string? ResolveRepositoryRoot(WatchPathEntry entry)
    {
        var configured = ResolveConfiguredRepositoryPath(entry);
        return string.IsNullOrWhiteSpace(configured) ? null : ResolveGitToplevel(configured);
    }

    /// <summary>Resolve the repository root for a job.</summary>
    public string? ResolveRepoRoot(string jobId, string? watchPath)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        return info == null ? null : ResolveRepoRoot(info);
    }

    /// <summary>
    /// <see cref="ResolveRepoRoot(string, string?)"/> for a card the caller
    /// already holds. Skips the task lookup, which waits for a fresh task index
    /// after every write and dominated per-card repair sweeps (AGT-4239).
    /// </summary>
    public string? ResolveRepoRoot(TaskInfo info)
    {
        var entry = _scanner.GetWatchPaths().FirstOrDefault(e => e.Name == info.ProjectName);
        var configured = entry == null ? null : ResolveConfiguredRepositoryPath(entry);
        if (string.IsNullOrWhiteSpace(configured)) return null;
        return ResolveGitToplevel(configured) ?? configured;
    }

    /// <summary>The configured checkout path for filesystem reads. This does not inspect Git.</summary>
    public string? ResolveConfiguredRepoPath(string jobId, string? watchPath)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return null;
        var entry = _scanner.GetWatchPaths().FirstOrDefault(e => e.Name == info.ProjectName);
        return entry == null ? null : ResolveConfiguredRepositoryPath(entry);
    }

    /// <summary>
    /// The resolved location a task's LIVE Git view should read: the task's own
    /// worktree when it is running in one (parallel model, ADR-0052), otherwise
    /// the project's main checkout. <see cref="Root"/> is the directory git is
    /// invoked in; <see cref="IsWorktree"/> tells the view which it is so the
    /// header can label it (<c>task/&lt;id&gt; (Worktree)</c> vs
    /// <c>develop (Haupt-Checkout)</c>).
    /// </summary>
    internal sealed record RunLocation(string Configured, string? Root, string? Branch, bool IsWorktree);

    /// <summary>
    /// Resolves the run-location for a task's live status/diff view. A task that
    /// runs in its own <c>task/&lt;id&gt;</c> worktree must show THAT worktree's
    /// branch + dirty tree, never the shared main checkout's - otherwise the view
    /// cross-attributes a sibling run's uncommitted files to this task (the bug
    /// this method exists to fix). Reuses the existing
    /// <see cref="WorktreePathForBranch"/> lookup rather than re-deriving the
    /// path. Falls back to the project's main checkout (toplevel) when the task
    /// has no live worktree - a sequential run, or after the worktree was torn
    /// down (the provenance/landed-state view then owns "where the work went").
    /// Returns null only when the job or its configured repository can't be
    /// resolved at all, mirroring <see cref="ResolveRepoRoot"/>'s null contract.
    /// </summary>
    internal RunLocation? ResolveRunLocation(string jobId, string? watchPath)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return null;
        var entry = _scanner.GetWatchPaths().FirstOrDefault(e => e.Name == info.ProjectName);
        var configured = entry == null ? null : ResolveConfiguredRepositoryPath(entry);
        if (string.IsNullOrWhiteSpace(configured)) return null;

        var mainRoot = ResolveGitToplevel(configured);
        if (mainRoot == null) return new RunLocation(configured, null, null, false);

        var branch = WorktreeTaskLifecycle.BranchFor(info.Id);
        var worktree = WorktreePathForBranch(mainRoot, branch);
        if (!string.IsNullOrEmpty(worktree) && Directory.Exists(worktree))
            return new RunLocation(configured, worktree, branch, true);

        return new RunLocation(configured, mainRoot, null, false);
    }

    /// <summary>
    /// Resolve the repository root for a project by name without needing a
    /// job context. Used by <see cref="AgentStudio.Runner.CrashRecoveryService"/>
    /// at boot time to inspect the working tree before any job has been
    /// loaded into the runtime.
    /// </summary>
    public string? ResolveRepoRootForProject(string projectName)
    {
        // Same resolution chain as the docs surface (ProjectDocsService), so
        // the file-write target and the git commit root can never diverge.
        var repo = ProjectRepoResolver.ResolveForProject(projectName, _scanner, _registry);
        if (string.IsNullOrWhiteSpace(repo)) return null;
        return ResolveGitToplevel(repo) ?? repo;
    }

    /// <summary>
    /// The same root from the files alone, for read requests, which may not
    /// start Git: the nearest folder with a <c>.git</c> entry, or else the
    /// configured path.
    /// </summary>
    public string? FindRepoRootForProject(string projectName)
    {
        var repo = ProjectRepoResolver.ResolveForProject(projectName, _scanner, _registry);
        if (string.IsNullOrWhiteSpace(repo)) return null;
        for (var folder = new DirectoryInfo(repo); folder is not null; folder = folder.Parent)
            if (Path.Exists(Path.Combine(folder.FullName, ".git"))) return folder.FullName;
        return repo;
    }

    public string? ResolveRepoRootForWatchPath(string? watchPath)
    {
        var entry = FindWatchPathEntry(watchPath);
        if (entry == null) return null;
        var configured = ResolveConfiguredRepositoryPath(entry);
        if (string.IsNullOrWhiteSpace(configured)) return null;
        return ResolveGitToplevel(configured) ?? configured;
    }

    /// <summary>
    /// True when the project of <paramref name="watchPath"/> names a server
    /// checkout (repository or root path). Reads configuration only and never
    /// starts Git. A project without one is never indexed by the Git state
    /// index, so its cards carry no Git-derived integration verdict (AGT-3810).
    /// </summary>
    public bool HasConfiguredRepository(string? watchPath)
        => FindWatchPathEntry(watchPath) is { } entry
           && !string.IsNullOrWhiteSpace(ResolveConfiguredRepositoryPath(entry));

    /// <summary>
    /// Reads only filesystem facts to check whether the configured path can be
    /// used as a server checkout for integration.
    /// </summary>
    public bool HasUsableConfiguredRepository(string? watchPath)
        => FindWatchPathEntry(watchPath) is { } entry
           && IntegrationWorktreeProvider.HasUsableCheckout(ResolveConfiguredRepositoryPath(entry));

    private WatchPathEntry? FindWatchPathEntry(string? watchPath)
    {
        var entries = _scanner.GetWatchPaths();
        if (string.IsNullOrWhiteSpace(watchPath))
            return entries.Count == 1 ? entries[0] : null;
        return entries.FirstOrDefault(e =>
            string.Equals(e.Path, watchPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.RootPath, watchPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.RepositoryPath, watchPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True when <paramref name="path"/> lives inside a git working tree.
    /// Diagnostic helper only: coding isolation must resolve the authoritative
    /// repository through <see cref="ResolveRepositoryRoot"/> and fail closed
    /// when it is absent. Cheap: a single <c>rev-parse --show-toplevel</c>.
    /// </summary>
    public bool IsGitRepo(string? path) => ResolveGitToplevel(path ?? string.Empty) != null;

    /// <summary>
    /// True when the repo at <paramref name="repoRoot"/> has any uncommitted
    /// modifications (staged, unstaged, or untracked). Cheap-by-design helper
    /// for <see cref="AgentStudio.Runner.CrashRecoveryService"/>.
    /// </summary>
    public bool RepoHasUncommittedChanges(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return false;
        var (output, _, code) = RunGit(repoRoot, "status --porcelain=v1");
        if (code != 0) return false;
        return output.Split('\n').Any(l => !string.IsNullOrWhiteSpace(l));
    }

    /// <summary>
    /// Stable porcelain status snapshot for containment checks. Returns null on
    /// git failure so callers can fail open for observability-only guards.
    /// </summary>
    public string? GetPorcelainStatus(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return null;
        var (output, _, code) = RunGit(repoRoot, "status --porcelain=v1");
        return code == 0 ? NormalizePorcelainStatus(output) : null;
    }

    private static string NormalizePorcelainStatus(string output)
        => string.Join("\n",
            (output ?? string.Empty)
                .Split('\n')
                .Select(l => l.TrimEnd('\r'))
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .OrderBy(l => l, StringComparer.Ordinal));

    /// <summary>
    /// Live working-tree status for a task. With <paramref name="preferRunLocation"/>
    /// the view reads the task's own worktree when it has one (see
    /// <see cref="ResolveRunLocation"/>) so a parallel run never shows a sibling
    /// run's dirty files; the per-task Git pane passes true. Internal callers that
    /// pair the status with the main-checkout root (auto-commit scoping,
    /// read-only containment) leave it false and keep reading the main checkout.
    /// </summary>
    public GitStatusResult GetStatus(string jobId, string? watchPath, bool preferRunLocation = false)
    {
        if (preferRunLocation)
        {
            // Measure the endpoint-driven live status path (AGT-2007). Internal
            // callers pass preferRunLocation=false and stay unmeasured to keep
            // the rollup logs scoped to user-facing git-info requests.
            using var _t = GitProcessTelemetry.BeginRequest("tasks/git/status", _logger);
            var cacheKey = $"{watchPath}\n{jobId}";
            if (_cache.TryGetStatus(cacheKey, out var cached)) return cached;
            var loc = ResolveRunLocation(jobId, watchPath);
            if (loc == null)
                return new GitStatusResult(false, null, 0, 0, 0, [], "Job not found or project has no RootPath configured.");
            if (loc.Root == null)
                return new GitStatusResult(false, null, 0, 0, 0, [], $"Not a git repository: {loc.Configured}");
            var fresh = ReadStatusAtRoot(loc.Root, loc.IsWorktree);
            _cache.StoreStatus(cacheKey, fresh);
            return fresh;
        }

        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null)
            return new GitStatusResult(false, null, 0, 0, 0, [], "Job not found or project has no RootPath configured.");
        var root = ResolveGitToplevel(configured);
        if (root == null)
            return new GitStatusResult(false, null, 0, 0, 0, [], $"Not a git repository: {configured}");

        return ReadStatusAtRoot(root);
    }

    public GitStatusResult GetStatusForRepoRoot(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return new GitStatusResult(false, null, 0, 0, 0, [], $"Repo root missing: {repoRoot}");
        var root = ResolveGitToplevel(repoRoot);
        if (root == null)
            return new GitStatusResult(false, null, 0, 0, 0, [], $"Not a git repository: {repoRoot}");

        return ReadStatusAtRoot(root);
    }

    /// <summary>Path to two-letter status code, from <c>status --porcelain=v1</c>.</summary>
    internal static Dictionary<string, string> ParsePorcelainStatus(string statusOut)
    {
        var statusByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in statusOut.Split('\n'))
        {
            if (string.IsNullOrEmpty(line) || line.Length < 3) continue;
            var code = line[..2];
            var path = line[3..].TrimEnd('\r', '\n').Trim();
            if (path.StartsWith("\"") && path.EndsWith("\"") && path.Length >= 2)
                path = path[1..^1]; // strip git's quoting for non-ASCII
            statusByPath[path] = code;
        }
        return statusByPath;
    }

    /// <summary>
    /// <see cref="GetStatusForRepoRoot"/>'s <c>IsRepo</c> and file paths, from
    /// one porcelain status read. Callers that only ask whether a checkout is
    /// clean need neither the branch nor the line counts, which cost three more
    /// processes per call (AGT-3567). As there, a status read that fails is a
    /// repository with no listed files.
    /// </summary>
    internal (bool IsRepo, IReadOnlyList<string> Paths) ReadChangedPathsAtRoot(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return (false, []);
        var root = ResolveGitToplevel(repoRoot);
        if (root == null) return (false, []);
        var (statusOut, _, statusCode) = RunGitReadonly(root, "status --porcelain=v1");
        if (statusCode != 0) return (true, []);
        return (true, ParsePorcelainStatus(statusOut).Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private GitStatusResult ReadStatusAtRoot(string root, bool isWorktree = false)
    {
        // These four reads are independent: the porcelain status, the current
        // branch, and the two numstat diffs share no state. Each is its own git
        // process (~70-160ms of Windows spawn cost), so running them
        // concurrently turns a serial ~500ms into roughly one spawn's wall-time
        // (AGT-2007). Parsing below is unchanged - only the fetch is parallel.
        var reads = RunGitParallel(
            () => RunGitReadonly(root, "status --porcelain=v1"),
            () => RunGitReadonly(root, "rev-parse --abbrev-ref HEAD"),
            () => RunGitReadonly(root, "diff --numstat HEAD"),
            () => RunGitReadonly(root, "diff --numstat"));

        var (statusOut, statusErr, statusCode) = reads[0];
        if (statusCode != 0)
            return new GitStatusResult(true, null, 0, 0, 0, [], statusErr.Trim(), isWorktree);

        var (branchOut, _, _) = reads[1];
        var branch = branchOut.Trim();

        var statusByPath = ParsePorcelainStatus(statusOut);

        // numstat - combine staged + unstaged so we get a useful per-file count
        // even for files only changed unstaged. Untracked files won't appear in
        // diff output; we add zero counts for those.
        var numstat = new Dictionary<string, (int Added, int Removed)>(StringComparer.Ordinal);
        foreach (var (numOut, _, numCode) in new[] { reads[2], reads[3] })
        {
            if (numCode != 0) continue;
            foreach (var line in numOut.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                var added   = int.TryParse(parts[0], out var a) ? a : 0;
                var removed = int.TryParse(parts[1], out var r) ? r : 0;
                var path    = parts[2].Trim();
                // Take the larger of the two diffs so a staged + unstaged
                // change isn't double-counted.
                if (numstat.TryGetValue(path, out var prev))
                    numstat[path] = (Math.Max(prev.Added, added), Math.Max(prev.Removed, removed));
                else
                    numstat[path] = (added, removed);
            }
        }

        var files = statusByPath
            .Select(kv =>
            {
                var (added, removed) = numstat.TryGetValue(kv.Key, out var n) ? n : (0, 0);
                return new GitFileChange(kv.Value, kv.Key, added, removed);
            })
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new GitStatusResult(
            true,
            string.IsNullOrWhiteSpace(branch) ? null : branch,
            files.Count,
            files.Sum(f => f.Added),
            files.Sum(f => f.Removed),
            files,
            null,
            isWorktree);
    }

    public string GetDiff(string jobId, string? watchPath, string? path, bool preferRunLocation = false)
    {
        var result = GetDiffResult(jobId, watchPath, path, preferRunLocation);
        return result.Success ? result.Diff : result.Error ?? "";
    }

    /// <summary>
    /// Live working-tree diff for a task. With <paramref name="preferRunLocation"/>
    /// the diff is read from the task's own worktree when it has one, matching
    /// <see cref="GetStatus"/> so the per-task Git pane's file list and diffs come
    /// from the same checkout. Defaults to the main checkout for internal callers.
    /// </summary>
    public GitDiffLookupResult GetDiffResult(string jobId, string? watchPath, string? path, bool preferRunLocation = false)
    {
        string? root;
        using var _t = preferRunLocation
            ? GitProcessTelemetry.BeginRequest("tasks/git/diff", _logger)
            : null;
        if (preferRunLocation)
        {
            var loc = ResolveRunLocation(jobId, watchPath);
            if (loc == null) return new GitDiffLookupResult(false, "", "Could not resolve repo root.");
            if (loc.Root == null) return new GitDiffLookupResult(false, "", $"Not a git repository: {loc.Configured}");
            root = loc.Root;
        }
        else
        {
            var configured = ResolveRepoRoot(jobId, watchPath);
            if (configured == null) return new GitDiffLookupResult(false, "", "Could not resolve repo root.");
            root = ResolveGitToplevel(configured);
            if (root == null) return new GitDiffLookupResult(false, "", $"Not a git repository: {configured}");
        }
        // HEAD diff catches both staged and unstaged. For untracked files we
        // fall back to showing the file body so the panel isn't empty.
        var (output, err, code) = string.IsNullOrWhiteSpace(path)
            ? RunGitArgs(root, "diff", "HEAD")
            : RunGitArgs(root, "diff", "HEAD", "--", path!);
        if (code != 0)
            return new GitDiffLookupResult(false, "", string.IsNullOrWhiteSpace(err) ? "git diff failed." : err.Trim());
        if (!string.IsNullOrWhiteSpace(output)) return new GitDiffLookupResult(true, output, null);

        if (!string.IsNullOrWhiteSpace(path))
        {
            var (status, bytes) = ReadWorkingTreeFile(root, path);
            if (status == CheckoutFileStatus.Readable)
                return new GitDiffLookupResult(true, Encoding.UTF8.GetString(bytes), null);
        }
        return new GitDiffLookupResult(true, output, null);
    }

    /// <summary>Largest working-tree file the Git pane reads for a preview or an untracked diff.</summary>
    internal const long MaxWorkingTreeFileReadBytes = 4L * 1024 * 1024;

    /// <summary>
    /// Full working-tree text of a single file, for the git-pane's rendered
    /// md/html preview (AGT-2008). <paramref name="preferRunLocation"/>
    /// mirrors <see cref="GetDiffResult"/> so a per-task worktree run previews
    /// its own file, never a sibling checkout's. Only a regular file inside the
    /// checkout is read: a link, Git metadata and a file above
    /// <see cref="MaxWorkingTreeFileReadBytes"/> are refused. A NUL-containing
    /// file is reported as binary (Success=true, IsBinary=true) so the caller
    /// can show a "not previewable" note rather than raw bytes.
    /// </summary>
    public GitFileContentResult GetFileContentResult(
        string jobId, string? watchPath, string? path, bool preferRunLocation = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new GitFileContentResult(false, "", false, "No file path given.");

        var normalizedPath = path.Replace('\\', '/').TrimStart('/');
        if (normalizedPath.Length == 0 || normalizedPath.Split('/').Contains(".."))
            return new GitFileContentResult(false, "", false, "Invalid file path.");

        string? root;
        if (preferRunLocation)
        {
            var loc = ResolveRunLocation(jobId, watchPath);
            if (loc?.Root == null) return new GitFileContentResult(false, "", false, "Could not resolve repo root.");
            root = loc.Root;
        }
        else
        {
            var configured = ResolveRepoRoot(jobId, watchPath);
            root = configured == null ? null : ResolveGitToplevel(configured) ?? configured;
            if (root == null) return new GitFileContentResult(false, "", false, "Could not resolve repo root.");
        }

        var (status, bytes) = ReadWorkingTreeFile(root, normalizedPath);
        return status switch
        {
            CheckoutFileStatus.Readable => ClassifyContent(Encoding.UTF8.GetString(bytes), bytes),
            CheckoutFileStatus.Missing => new GitFileContentResult(false, "", false, "File is not present in the working tree."),
            CheckoutFileStatus.TooLarge => new GitFileContentResult(false, "", false, "File is too large to preview."),
            _ => new GitFileContentResult(false, "", false, "Invalid file path."),
        };
    }

    /// <summary>
    /// Reads one working-tree file through the checkout boundary shared by every
    /// route that serves checkout content.
    /// </summary>
    private static (CheckoutFileStatus Status, byte[] Bytes) ReadWorkingTreeFile(string root, string relativePath)
    {
        string full;
        try
        {
            if (Path.IsPathRooted(relativePath)) return (CheckoutFileStatus.Refused, []);
            full = Path.GetFullPath(Path.Combine(root, relativePath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (CheckoutFileStatus.Refused, []);
        }
        var status = FilesystemPathBoundary.CheckCheckoutFile(root, full, MaxWorkingTreeFileReadBytes);
        if (status != CheckoutFileStatus.Readable) return (status, []);
        try
        {
            var bytes = File.ReadAllBytes(full);
            return bytes.LongLength > MaxWorkingTreeFileReadBytes
                ? (CheckoutFileStatus.TooLarge, [])
                : (CheckoutFileStatus.Readable, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (CheckoutFileStatus.Missing, []);
        }
    }

    /// <summary>
    /// Classify a fetched blob as text or binary. A NUL byte in the first
    /// slice is git's own heuristic for "binary"; we mirror it so the preview
    /// declines control-byte content instead of rendering garbage.
    /// </summary>
    private static GitFileContentResult ClassifyContent(string content, byte[]? rawBytes = null)
    {
        var probe = rawBytes is { Length: > 0 }
            ? rawBytes.AsSpan(0, Math.Min(rawBytes.Length, 8000)).IndexOf((byte)0) >= 0
            : content.AsSpan(0, Math.Min(content.Length, 8000)).IndexOf('\0') >= 0;
        return probe
            ? new GitFileContentResult(true, "", true, null)
            : new GitFileContentResult(true, content, false, null);
    }

    /// <summary>The git toplevel of <paramref name="path"/>, or null when it is not a repository.</summary>
    internal static string? ResolveToplevelOrNull(string path) => ResolveGitToplevel(path, GitCommandRunner.Default);

    /// <summary>
    /// Resolves a configured project path to its git work-tree toplevel via
    /// <c>git rev-parse --show-toplevel</c>. Returns the toplevel (which may
    /// equal the input or be a parent directory) or null if the path is not
    /// inside a git repository.
    /// </summary>
    internal string? ResolveGitToplevel(string path) => ResolveGitToplevel(path, _commands);

    internal static string? ResolveGitToplevel(string path, GitCommandRunner commands)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;
        if (GitReadCache.TryGetToplevel(path, out var cachedRoot)) return cachedRoot;
        if (GitRefFiles.WorkTreeRoot(path) is { } root) return GitReadCache.StoreToplevel(path, root);
        var (output, _, code) = commands.RunGit(path, "rev-parse --show-toplevel");
        if (code != 0) return null;
        var toplevel = output.Trim();
        if (string.IsNullOrEmpty(toplevel)) return null;
        var normalized = toplevel.Replace('/', Path.DirectorySeparatorChar);
        return GitReadCache.StoreToplevel(path, normalized);
    }

    private static string? ResolveConfiguredRepositoryPath(WatchPathEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.RepositoryPath)) return entry.RepositoryPath;
        if (!string.IsNullOrWhiteSpace(entry.RootPath)) return entry.RootPath;
        return null;
    }

    // Process start, read-only environment, timeouts and cancellation are
    // owned by GitCommandRunner (AGT-4853 slice git-command).
    private (string Out, string Err, int Code) RunGit(string cwd, string args, string? stdin = null)
        => _commands.RunGit(cwd, args, stdin);

    /// <summary>
    /// Like <see cref="RunGit"/> but with <c>GIT_OPTIONAL_LOCKS=0</c>, so the
    /// spawn never takes the optional <c>index.lock</c> or writes the refreshed
    /// index back. Used for the read-only status/diff reads the live-status view
    /// fans out in parallel (AGT-2007).
    /// </summary>
    private (string Out, string Err, int Code) RunGitReadonly(string cwd, string args)
        => _commands.RunGitReadonly(cwd, args);

    /// <summary>Like <see cref="RunGit"/> but passes each argument verbatim.</summary>
    private (string Out, string Err, int Code) RunGitArgs(string cwd, params string[] args)
        => _commands.RunGitArgs(cwd, args);

    private (string Out, string Err, int Code) RunGitArgs(
        string cwd,
        CancellationToken cancellationToken,
        params string[] args)
        => _commands.RunGitArgs(cwd, args, cancellationToken: cancellationToken);

    /// <summary>
    /// Runs several independent git invocations concurrently and returns their
    /// results in input order. Each git call is its own OS process, so on
    /// Windows - where a bare spawn already costs ~70-100ms - fanning the
    /// independent reads of a status/provenance request out across the thread
    /// pool collapses a serial sum into a single max. The ambient
    /// <see cref="GitProcessTelemetry"/> scope flows into each task (captured
    /// ExecutionContext), so per-request spawn accounting still adds up. The
    /// callbacks must not throw (the git helpers already swallow their own
    /// failures); a throwing callback surfaces via <see cref="Task.WaitAll"/>.
    /// </summary>
    private static T[] RunGitParallel<T>(params Func<T>[] work)
    {
        if (work.Length == 0) return [];
        if (work.Length == 1) return [work[0]()];
        var tasks = new Task<T>[work.Length];
        for (var i = 0; i < work.Length; i++)
        {
            var w = work[i];
            tasks[i] = Task.Run(w);
        }
        Task.WaitAll(tasks);
        var results = new T[work.Length];
        for (var i = 0; i < work.Length; i++) results[i] = tasks[i].Result;
        return results;
    }
}
