using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace AgentStudio.Git;

internal sealed partial class GitRepositoryReader
{
    /// <summary>
    /// Per-project summary for the board's tile pills. Starts no Git: it
    /// returns the last published snapshot (empty before the first one) and
    /// queues one background refresh when a project's observed HEAD, ref or
    /// index files changed, or the snapshot is older than
    /// <see cref="SummaryWorkingTreeMaxAge"/>. Before AGT-3793 every request
    /// after a three-second expiry ran three Git processes per project on the
    /// request (39 for 13 projects), past the read guard ceiling.
    /// </summary>
    public List<GitProjectSummary> GetSummaries()
    {
        var keys = ObserveSummaryKeys();
        lock (_summaryLock)
        {
            var current = _summary;
            if (current is null || !current.Keys.SequenceEqual(keys, StringComparer.Ordinal)
                || _cache.UtcNow - current.At >= SummaryWorkingTreeMaxAge)
                StartSummaryRefreshLocked(keys);
            return current?.Summaries ?? [];
        }
    }

    /// <summary>Recomputes the summaries now, or joins the refresh in flight.</summary>
    internal Task<List<GitProjectSummary>> RefreshSummariesAsync()
    {
        var keys = ObserveSummaryKeys();
        lock (_summaryLock) return StartSummaryRefreshLocked(keys);
    }

    private Task<List<GitProjectSummary>> StartSummaryRefreshLocked(IReadOnlyList<string> keys)
    {
        if (_summaryRefresh is { IsCompleted: false } running) return running;
        // The refresh belongs to no request: without the flow it would count
        // against the read guard and telemetry scope of the request that saw
        // the change.
        using (ExecutionContext.SuppressFlow())
        {
            _summaryRefresh = Task.Run(() =>
            {
                using var telemetry = GitProcessTelemetry.BeginRequest("git/summary-refresh", _logger);
                var list = ComputeSummaries();
                lock (_summaryLock) _summary = new SummarySnapshot(list, keys, _cache.UtcNow);
                return list;
            });
        }
        return _summaryRefresh;
    }

    /// <summary>
    /// One key per project from file metadata only: the configured path, the
    /// ref signature (HEAD, loose and packed refs) and the index file, which
    /// moves on stage, commit, checkout and merge.
    /// </summary>
    private List<string> ObserveSummaryKeys()
    {
        var keys = new List<string>();
        foreach (var entry in _scanner.GetWatchPaths())
        {
            var configured = ResolveConfiguredRepositoryPath(entry) ?? "";
            var root = configured.Length == 0 ? null : GitRefFiles.WorkTreeRoot(configured) ?? configured;
            var gitDirectory = GitRefSignature.ResolveGitDirectory(root);
            var index = gitDirectory is null ? null : new FileInfo(Path.Combine(gitDirectory, "index"));
            keys.Add(string.Join('\0', entry.Name, configured, GitRefSignature.Capture(root).ToString(),
                index is { Exists: true } ? $"{index.LastWriteTimeUtc.Ticks}:{index.Length}" : "-"));
        }
        return keys;
    }

    private List<GitProjectSummary> ComputeSummaries()
    {
        var list = new List<GitProjectSummary>();
        foreach (var entry in _scanner.GetWatchPaths())
        {
            var configured = ResolveConfiguredRepositoryPath(entry);
            if (string.IsNullOrWhiteSpace(configured))
            {
                list.Add(new GitProjectSummary(entry.Name, "", null, false, null, 0, 0, 0));
                continue;
            }
            var root = ResolveGitToplevel(configured);
            if (root == null)
            {
                list.Add(new GitProjectSummary(entry.Name, configured, configured, false, null, 0, 0, 0));
                continue;
            }

            var (statusOut, _, statusCode) = RunGitReadonly(root, "status --porcelain=v1");
            var fileCount = statusCode == 0
                ? statusOut.Split('\n').Count(l => !string.IsNullOrWhiteSpace(l))
                : 0;

            var branch = ReadBranchAt(root);
            var (numOut, _, _) = RunGitReadonly(root, "diff --numstat HEAD");
            var added = 0; var removed = 0;
            foreach (var line in numOut.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                if (int.TryParse(parts[0], out var a)) added += a;
                if (int.TryParse(parts[1], out var r)) removed += r;
            }

            list.Add(new GitProjectSummary(
                entry.Name, root, root, true,
                string.IsNullOrWhiteSpace(branch) ? null : branch.Trim(),
                fileCount, added, removed));
        }
        return list;
    }

    /// <summary>
    /// Project-level hygiene snapshot. Cached for ~3 s so a polling UI can
    /// call freely without forking N git processes per render. Returns a
    /// shape with <see cref="GitHygieneStatus.IsRepo"/> false when the
    /// project is not a repo - callers can branch on that.
    /// </summary>
    public GitHygieneStatus GetProjectHygiene(string projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName))
            return new GitHygieneStatus { ProjectName = "", Error = "projectName is required" };

        if (_cache.TryGetHygiene(projectName, out var cached)) return cached;

        var fresh = ComputeProjectHygiene(projectName);
        _cache.StoreHygiene(projectName, fresh);
        return fresh;
    }

    /// <summary>
    /// Reads repository identity and integration distance at an explicit
    /// working directory. The current branch's upstream wins as the comparison
    /// ref. A branch without an upstream falls back to the project's remote
    /// integration line, then its local integration line.
    /// </summary>
    public PreviewRepositoryContext GetPreviewContext(
        string projectName,
        string? workingDirectory,
        string? configuredIntegrationBranch)
    {
        var seed = new PreviewRepositoryContext
        {
            ProjectName = projectName,
            WorkingDirectory = workingDirectory,
        };
        if (string.IsNullOrWhiteSpace(workingDirectory))
            return seed with { Error = "Preview working directory is not configured." };
        if (!Directory.Exists(workingDirectory))
            return seed with { Error = $"Preview working directory does not exist: {workingDirectory}" };

        var root = ResolveGitToplevel(workingDirectory);
        if (root == null)
        {
            return seed with
            {
                RepositoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(workingDirectory)),
                IsRepo = false,
                Error = "Preview working directory is not inside a Git repository.",
            };
        }

        var (branchOut, _, branchCode) = RunGitArgs(root, "symbolic-ref", "--quiet", "--short", "HEAD");
        var branch = branchCode == 0 && !string.IsNullOrWhiteSpace(branchOut)
            ? branchOut.Trim()
            : "detached HEAD";
        var (headOut, headError, headCode) = RunGitArgs(root, "rev-parse", "HEAD");
        if (headCode != 0 || string.IsNullOrWhiteSpace(headOut))
        {
            return seed with
            {
                RepositoryName = PreviewRepositoryName(root),
                RepoRoot = root,
                IsRepo = true,
                Branch = branch,
                Error = string.IsNullOrWhiteSpace(headError) ? "Git HEAD is unavailable." : headError.Trim(),
            };
        }

        var headSha = headOut.Trim();
        var comparisonRef = PreviewComparisonRef(root, configuredIntegrationBranch, out var comparisonKind);
        var ahead = 0;
        var behind = 0;
        if (!string.IsNullOrWhiteSpace(comparisonRef))
        {
            var (countOut, _, countCode) = RunGitArgs(
                root, "rev-list", "--left-right", "--count", $"HEAD...{comparisonRef}");
            if (countCode == 0)
            {
                var parts = countOut.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    int.TryParse(parts[0], out ahead);
                    int.TryParse(parts[1], out behind);
                }
            }
        }

        var (statusOut, _, statusCode) = RunGitReadonly(root, "status --porcelain=v1");
        return seed with
        {
            RepositoryName = PreviewRepositoryName(root),
            WorkingDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory)),
            RepoRoot = root,
            IsRepo = true,
            Branch = branch,
            HeadSha = headSha,
            HeadShortSha = headSha[..Math.Min(8, headSha.Length)],
            ComparisonRef = comparisonRef,
            ComparisonKind = comparisonKind,
            Ahead = ahead,
            Behind = behind,
            IsDirty = statusCode == 0 && !string.IsNullOrWhiteSpace(statusOut),
        };
    }

    private string? PreviewComparisonRef(string repoRoot, string? configuredIntegrationBranch, out string? kind)
    {
        var (upstreamOut, _, upstreamCode) = RunGitArgs(
            repoRoot, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}");
        if (upstreamCode == 0 && !string.IsNullOrWhiteSpace(upstreamOut))
        {
            kind = "upstream";
            return upstreamOut.Trim();
        }

        var integration = ResolveIntegrationBranch(repoRoot, configuredIntegrationBranch);
        var remote = integration.StartsWith("origin/", StringComparison.Ordinal)
            ? integration
            : "origin/" + integration;
        var (_, _, remoteCode) = RunGitArgs(repoRoot, "rev-parse", "--verify", "--quiet", remote);
        if (remoteCode == 0)
        {
            kind = "integration";
            return remote;
        }
        var (_, _, localCode) = RunGitArgs(repoRoot, "rev-parse", "--verify", "--quiet", integration);
        if (localCode == 0)
        {
            kind = "integration";
            return integration;
        }

        kind = null;
        return null;
    }

    private string PreviewRepositoryName(string repoRoot)
    {
        var (originOut, _, originCode) = RunGitArgs(repoRoot, "config", "--get", "remote.origin.url");
        var source = originCode == 0 && !string.IsNullOrWhiteSpace(originOut)
            ? originOut.Trim().TrimEnd('/', '\\')
            : repoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var separator = Math.Max(source.LastIndexOf('/'), Math.Max(source.LastIndexOf('\\'), source.LastIndexOf(':')));
        var name = separator >= 0 ? source[(separator + 1)..] : source;
        var normalized = name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return string.IsNullOrWhiteSpace(normalized) ? "repository" : normalized;
    }

    /// <summary>
    /// Job-scoped hygiene: project-level snapshot overlaid with whether the
    /// job carries a platform-owned commit stamp, whether the job's lane plus
    /// the live working tree imply accepted task work was left uncommitted,
    /// and whether the stamped commit is still ahead of the upstream
    /// (committed but unpushed). Used by the job-detail review/completed
    /// hygiene strip.
    ///
    /// <para>
    /// Worktree-isolation rule: <c>AcceptedTaskUncommitted</c> only fires
    /// when the task is the runner's currently-active job for its project
    /// (<paramref name="isActiveJob"/> = true). The working tree is shared
    /// across the whole repository, so a dirty tree on a non-active task
    /// is by definition not that task's concern - it belongs to whichever
    /// task the agent is currently editing. Surfacing the warning on the
    /// non-active task produces false alarms and trains operators to
    /// ignore hygiene warnings, which masks the real ones.
    /// </para>
    /// </summary>
    public GitHygieneStatus GetJobHygiene(string jobId, string? watchPath, bool isActiveJob = false)
    {
        using var _t = GitProcessTelemetry.BeginRequest("tasks/git/hygiene", _logger);
        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null)
        {
            return new GitHygieneStatus { Error = $"Job not found: {jobId}" };
        }
        var project = GetProjectHygiene(info.ProjectName);
        var jobCommitPresent = info.Commit != null && !string.IsNullOrWhiteSpace(info.Commit.Sha);

        // "Accepted task work appears uncommitted" = the job has reached a
        // post-progress lane (auto-review, human-review, completed, archive)
        // and the working tree still has a dirty diff that wasn't recorded
        // on the job. We don't gate on the auto-commit setting - the user's
        // contract is that accepted task work must not silently sit dirty.
        // We DO gate on whether this task is the active one (see method
        // docstring): a non-active task can't be responsible for whatever
        // the agent is currently leaving in the worktree.
        var lane = info.State;
        var isPostProgress =
            lane == TaskStates.AutoReview ||
            lane == TaskStates.HumanReview ||
            lane == TaskStates.Escalated ||
            lane == TaskStates.Completed ||
            lane == TaskStates.Archive;
        var acceptedUncommitted = isActiveJob && isPostProgress && project.IsRepo && project.IsDirty;

        return project with
        {
            Job = new TaskHygieneContext(
                JobId: info.Id,
                State: info.State,
                TaskInfoCommitPresent: jobCommitPresent,
                StampedCommitSha: info.Commit?.Sha,
                AcceptedTaskUncommitted: acceptedUncommitted)
        };
    }

    private GitHygieneStatus ComputeProjectHygiene(string projectName)
    {
        var entry = _scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
        if (entry == null)
        {
            return new GitHygieneStatus { ProjectName = projectName, Error = "Unknown project" };
        }
        var configured = ResolveConfiguredRepositoryPath(entry);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return new GitHygieneStatus { ProjectName = projectName, IsRepo = false };
        }
        var root = ResolveGitToplevel(configured);
        if (root == null)
        {
            return new GitHygieneStatus { ProjectName = projectName, RepoRoot = configured, IsRepo = false };
        }

        var (statusOut, _, statusCode) = RunGit(root, "status --porcelain=v1");
        var staged = 0; var unstaged = 0; var untracked = 0;
        if (statusCode == 0)
        {
            foreach (var line in statusOut.Split('\n'))
            {
                if (string.IsNullOrEmpty(line) || line.Length < 2) continue;
                var x = line[0];
                var y = line.Length > 1 ? line[1] : ' ';
                if (x == '?' && y == '?') { untracked++; continue; }
                if (x != ' ' && x != '?') staged++;
                if (y != ' ' && y != '?') unstaged++;
            }
        }
        var dirty = (staged + unstaged + untracked) > 0;

        var (branchOut, _, _) = RunGit(root, "rev-parse --abbrev-ref HEAD");
        var branch = string.IsNullOrWhiteSpace(branchOut) ? null : branchOut.Trim();

        // Upstream + ahead/behind. `git rev-parse --abbrev-ref @{u}` returns
        // exit-code != 0 when no upstream is configured; treat that as
        // "no upstream" rather than an error. The numeric counts come from
        // rev-list --left-right --count.
        string? upstream = null;
        var hasUpstream = false;
        var ahead = 0; var behind = 0;
        var (upOut, _, upCode) = RunGit(root, "rev-parse --abbrev-ref --symbolic-full-name @{u}");
        if (upCode == 0 && !string.IsNullOrWhiteSpace(upOut))
        {
            upstream = upOut.Trim();
            hasUpstream = !string.IsNullOrEmpty(upstream);
            if (hasUpstream)
            {
                var (countOut, _, countCode) = RunGit(root, "rev-list --left-right --count HEAD..." + upstream);
                if (countCode == 0 && !string.IsNullOrWhiteSpace(countOut))
                {
                    var parts = countOut.Trim().Split('\t', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        int.TryParse(parts[0], out ahead);
                        int.TryParse(parts[1], out behind);
                    }
                }
            }
        }

        // Last commit. Single git invocation, machine-parseable.
        const char US = '\x1f';
        var (lastOut, _, lastCode) = RunGit(root, $"log -1 --pretty=format:%H{US}%h{US}%aI{US}%s");
        string? lastSha = null; string? lastShort = null; string? lastSubject = null; DateTime? lastAt = null;
        if (lastCode == 0 && !string.IsNullOrWhiteSpace(lastOut))
        {
            var parts = lastOut.Split(US);
            if (parts.Length >= 4)
            {
                lastSha = parts[0];
                lastShort = parts[1];
                if (DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                        out var ts))
                {
                    lastAt = DateTime.SpecifyKind(ts, DateTimeKind.Utc);
                }
                lastSubject = parts[3];
            }
        }

        return new GitHygieneStatus
        {
            ProjectName = projectName,
            RepoRoot = root,
            IsRepo = true,
            Branch = branch,
            Upstream = upstream,
            HasUpstream = hasUpstream,
            Ahead = ahead,
            Behind = behind,
            IsDirty = dirty,
            StagedCount = staged,
            UnstagedCount = unstaged,
            UntrackedCount = untracked,
            LastCommitSha = lastSha,
            LastCommitShortSha = lastShort,
            LastCommitSubject = lastSubject,
            LastCommitAtUtc = lastAt
        };
    }

    // ----- Project Hub Git View: branch + worktree + history inventory -----

    private readonly object _inventoryLock = new();
    private readonly Dictionary<string, InventoryCacheEntry> _inventoryCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<GitGraphCommit>> _inventoryHistory =
        new(StringComparer.OrdinalIgnoreCase);
    private const int InventoryHistoryLimit = 400;
    private readonly Channel<string> _inventoryRefreshQueue =
        Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    private int _inventoryRefreshQueueWrites;
    internal int InventoryRefreshQueueWrites => Volatile.Read(ref _inventoryRefreshQueueWrites);
    internal event Action<string>? InventoryRefreshed;

    /// <summary>
    /// Branch / worktree / first graph-page inventory for one project, backing
    /// the Project Hub Git View. Read-only: it forks a bounded set of plumbing
    /// commands (<c>worktree list</c>, <c>for-each-ref</c>, <c>log</c>) and never
    /// mutates the repository. The request path only reads a cheap filesystem
    /// ref signature and returns the last completed background snapshot. A
    /// changed signature queues one refresh; concurrent callers coalesce.
    /// Returns a shape
    /// with <see cref="GitProjectInventory.IsRepo"/> false and a populated
    /// <see cref="GitProjectInventory.Error"/> when the project is unknown, has
    /// no configured repository, or the folder is not a git working tree - the
    /// frontend branches on that for its empty/error state.
    /// </summary>
    public GitProjectInventory GetProjectInventory(string projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName))
            return EmptyInventory("", null, "projectName is required");

        var configured = ConfiguredRepositoryPath(projectName);
        if (configured.Error is not null)
            return EmptyInventory(projectName, configured.Path, configured.Error);

        var signature = GitRefSignature.Capture(configured.Path!);
        GitProjectInventory value;
        string decision;
        bool stale;
        lock (_inventoryLock)
        {
            if (!_inventoryCache.TryGetValue(projectName, out var cached))
            {
                cached = new InventoryCacheEntry(
                    EmptyInventory(projectName, configured.Path, "Git inventory is warming."),
                    signature);
                _inventoryCache[projectName] = cached;
            }

            value = cached.Value;
            if (value.ComputedAt is not null && cached.Signature == signature)
            {
                decision = "hit";
            }
            else if (cached.RefreshQueued || cached.RefreshTask is not null)
            {
                decision = "coalesced";
            }
            else
            {
                cached.RefreshQueued = true;
                if (_inventoryRefreshQueue.Writer.TryWrite(projectName))
                    Interlocked.Increment(ref _inventoryRefreshQueueWrites);
                decision = "recompute";
            }
            stale = value.ComputedAt is null || cached.RefreshQueued || cached.RefreshTask is not null;
        }

        _logger.LogInformation(
            "git-info request=git/inventory cacheDecision={CacheDecision} refCount={RefCount} computedAt={ComputedAt} spawns=0",
            decision, value.Branches.Count, value.ComputedAt?.ToString("O") ?? "none");
        if (stale != value.Stale) value = value with { Stale = stale };
        return value;
    }

    private static GitProjectInventory EmptyInventory(string projectName, string? repoPath, string? error)
        => new(projectName, repoPath, false, null, [], [], [], error);

    internal async Task RunInventoryRefreshLoopAsync(CancellationToken stoppingToken)
    {
        foreach (var project in _scanner.GetWatchPaths().Select(entry => entry.Name))
        {
            lock (_inventoryLock)
            {
                if (!_inventoryCache.TryGetValue(project, out var cached))
                {
                    var configured = ConfiguredRepositoryPath(project);
                    cached = new InventoryCacheEntry(
                        EmptyInventory(project, configured.Path, "Git inventory is warming."),
                        GitRefSignature.Capture(configured.Path));
                    _inventoryCache[project] = cached;
                }
                if (cached.RefreshQueued || cached.RefreshTask is not null) continue;
                cached.RefreshQueued = true;
                if (_inventoryRefreshQueue.Writer.TryWrite(project))
                    Interlocked.Increment(ref _inventoryRefreshQueueWrites);
            }
        }

        await foreach (var project in _inventoryRefreshQueue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await RefreshProjectInventoryAsync(project, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Git inventory refresh failed for project {Project}", project);
            }
        }
    }

    internal Task<GitProjectInventory> RefreshProjectInventoryAsync(
        string projectName,
        CancellationToken cancellationToken = default)
    {
        lock (_inventoryLock)
        {
            if (!_inventoryCache.TryGetValue(projectName, out var cached))
            {
                var configured = ConfiguredRepositoryPath(projectName);
                cached = new InventoryCacheEntry(
                    EmptyInventory(projectName, configured.Path, "Git inventory is warming."),
                    GitRefSignature.Capture(configured.Path));
                _inventoryCache[projectName] = cached;
            }
            cached.RefreshQueued = false;
            if (cached.RefreshTask is not null) return cached.RefreshTask;

            cached.RefreshTask = Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var telemetry = GitProcessTelemetry.BeginRequest("git/inventory-refresh", _logger);
                var fresh = ComputeProjectInventory(projectName) with
                {
                    ComputedAt = DateTimeOffset.UtcNow,
                };
                var signature = GitRefSignature.Capture(fresh.RepositoryPath);
                lock (_inventoryLock)
                {
                    cached.Value = fresh;
                    cached.Signature = signature;
                }
                _logger.LogInformation(
                    "git-info refresh=git/inventory cacheDecision=recompute refCount={RefCount} computedAt={ComputedAt}",
                    fresh.Branches.Count, fresh.ComputedAt?.ToString("O"));
                try
                {
                    InventoryRefreshed?.Invoke(projectName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Git inventory enrichment refresh failed for project {Project}", projectName);
                }
                return fresh;
            }, cancellationToken);
            _ = cached.RefreshTask.ContinueWith(_ =>
            {
                lock (_inventoryLock) cached.RefreshTask = null;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return cached.RefreshTask;
        }
    }

    private (string? Path, string? Error) ConfiguredRepositoryPath(string projectName)
    {
        var entry = _scanner.GetWatchPaths().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, projectName, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return (null, "Unknown project");
        var configured = ResolveConfiguredRepositoryPath(entry);
        return string.IsNullOrWhiteSpace(configured)
            ? (null, "Project has no configured repository path.")
            : (configured, null);
    }

    private sealed class InventoryCacheEntry(GitProjectInventory value, GitRefSignature signature)
    {
        public GitProjectInventory Value { get; set; } = value;
        public GitRefSignature Signature { get; set; } = signature;
        public bool RefreshQueued { get; set; }
        public Task<GitProjectInventory>? RefreshTask { get; set; }
    }

    private GitProjectInventory ComputeProjectInventory(string projectName)
    {
        var entry = _scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
        if (entry == null)
            return EmptyInventory(projectName, null, "Unknown project");

        var configured = ResolveConfiguredRepositoryPath(entry);
        if (string.IsNullOrWhiteSpace(configured))
            return EmptyInventory(projectName, null, "Project has no configured repository path.");

        var root = ResolveGitToplevel(configured);
        if (root == null)
            return EmptyInventory(projectName, configured, $"Not a git repository: {configured}");

        var (wtOut, _, wtCode) = RunGitArgs(root, "worktree", "list", "--porcelain");
        var worktrees = wtCode == 0 ? ParseWorktreePorcelain(wtOut) : [];
        // The primary porcelain entry already carries the checked-out branch.
        // Reusing it avoids a separate rev-parse spawn on every cold inventory.
        var currentBranch = worktrees.FirstOrDefault(worktree => worktree.IsPrimary)?.Branch;
        var worktreeByBranch = worktrees
            .Where(w => !string.IsNullOrEmpty(w.Branch))
            .GroupBy(w => w.Branch!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Path, StringComparer.Ordinal);

        var branches = ReadBranchInventory(
            projectName, root, currentBranch, worktreeByBranch, out var historyRefs);
        var boundedHistory = ReadProjectHistoryPage(
            root, offset: 0, pageSize: InventoryHistoryLimit, historyRefs);
        lock (_inventoryLock) _inventoryHistory[root] = boundedHistory.Commits;
        var history = PaginateHistory(boundedHistory.Commits, offset: 0, pageSize: 50);
        var recent = history.Commits
            .Select(commit => new GitCommitInfo(
                commit.Sha,
                commit.ShortSha,
                commit.AuthorDateUtc,
                commit.Author,
                commit.Subject,
                commit.FilesChanged,
                commit.Added,
                commit.Removed))
            .ToList();

        return new GitProjectInventory(
            projectName, root, true, currentBranch, worktrees, branches, recent, null, history);
    }

    /// <summary>
    /// Returns one page from the bounded history snapshot computed by the
    /// inventory refresher. This request path never starts Git.
    /// </summary>
    public GitHistoryPage GetProjectHistory(string projectName, int offset, int pageSize)
    {
        offset = Math.Max(0, offset);
        pageSize = Math.Clamp(pageSize, 10, 100);
        var inventory = GetProjectInventory(projectName);
        var root = inventory.IsRepo ? inventory.RepositoryPath : null;
        if (root == null) return new GitHistoryPage(offset, pageSize, null, false, []);

        IReadOnlyList<GitGraphCommit> commits;
        lock (_inventoryLock)
            commits = _inventoryHistory.TryGetValue(root, out var cached) ? cached : [];
        return PaginateHistory(commits, offset, pageSize);
    }

    private static GitHistoryPage PaginateHistory(
        IReadOnlyList<GitGraphCommit> commits,
        int offset,
        int pageSize)
    {
        var page = commits.Skip(offset).Take(pageSize).ToList();
        var hasMore = offset + page.Count < commits.Count;
        return new GitHistoryPage(
            offset,
            pageSize,
            hasMore ? offset + page.Count : null,
            hasMore,
            page);
    }

    private GitHistoryPage ReadProjectHistoryPage(
        string root,
        int offset,
        int pageSize,
        IReadOnlyList<string> historyRefs)
    {
        if (historyRefs.Count == 0)
            return new GitHistoryPage(offset, pageSize, null, false, []);
        const char US = '\x1f';
        const char RS = '\x1e';
        var format = string.Join("%x1f",
            "%H", "%h", "%P", "%aI", "%aN", "%s", "%D", "%b", "%cN", "%cI") + "%x00";
        var args = new List<string>
        {
            "log",
            "--topo-order",
            "--date-order",
            $"--max-count={pageSize + 1}",
            $"--skip={offset}",
            "--shortstat",
            "--decorate=full",
            "--decorate-refs=HEAD",
        };
        args.AddRange(historyRefs.Select(reference => $"--decorate-refs={reference}"));
        args.Add($"--pretty=format:%x1e{format}");
        args.AddRange(historyRefs);
        args.Add("--");
        var (output, _, code) = RunGitArgs(root, args.ToArray());
        if (code != 0 || string.IsNullOrWhiteSpace(output))
            return new GitHistoryPage(offset, pageSize, null, false, []);

        var commits = new List<GitGraphCommit>();
        foreach (var block in output.Replace("\r\n", "\n").Split(RS))
        {
            var nul = block.IndexOf('\0');
            if (nul < 0) continue;
            var metadata = block[..nul].TrimStart('\n', '\r');
            var shortstatText = block[(nul + 1)..];
            var parts = metadata.Split(US);
            if (parts.Length < 10) continue;
            if (!DateTime.TryParse(
                    parts[3],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal
                    | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsedAt))
                continue;
            if (!DateTime.TryParse(
                    parts[9].Trim(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal
                    | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var committedAt))
                committedAt = parsedAt;
            var shortstat = shortstatText.Split('\n')
                .FirstOrDefault(line => line.Contains(" changed", StringComparison.Ordinal));
            var (files, added, removed) = ParseShortstat(shortstat);
            commits.Add(new GitGraphCommit
            {
                Sha = parts[0].Trim(),
                ShortSha = parts[1].Trim(),
                ParentShas = parts[2]
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                AuthorDateUtc = DateTime.SpecifyKind(parsedAt, DateTimeKind.Utc),
                Author = parts[4],
                Subject = parts[5],
                Body = parts[7].Trim(),
                Committer = parts[8].Trim(),
                CommitterDateUtc = DateTime.SpecifyKind(committedAt, DateTimeKind.Utc),
                FilesChanged = files,
                Added = added,
                Removed = removed,
                Refs = ParseGraphRefs(parts[6]),
            });
        }

        var hasMore = commits.Count > pageSize;
        var page = commits.Take(pageSize).ToList();
        return new GitHistoryPage(
            offset,
            pageSize,
            hasMore ? offset + page.Count : null,
            hasMore,
            page);
    }

    internal static IReadOnlyList<GitCommitRef> ParseGraphRefs(string? decorations)
    {
        if (string.IsNullOrWhiteSpace(decorations)) return [];
        var refs = new List<GitCommitRef>();

        void Add(string raw)
        {
            var value = raw.Trim();
            if (value.Length == 0) return;
            if (value.StartsWith("HEAD -> ", StringComparison.Ordinal))
            {
                refs.Add(new GitCommitRef("HEAD", "head", false));
                Add(value["HEAD -> ".Length..]);
                return;
            }
            if (value == "HEAD")
            {
                refs.Add(new GitCommitRef("HEAD", "head", false));
                return;
            }
            if (value.StartsWith("tag: refs/tags/", StringComparison.Ordinal))
            {
                refs.Add(new GitCommitRef(value["tag: refs/tags/".Length..], "tag", false));
                return;
            }
            if (value.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                refs.Add(new GitCommitRef(value["refs/heads/".Length..], "branch", false));
                return;
            }
            if (value.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                refs.Add(new GitCommitRef(value["refs/remotes/".Length..], "branch", true));
                return;
            }
            refs.Add(new GitCommitRef(value, "ref", false));
        }

        foreach (var decoration in decorations.Split(", ", StringSplitOptions.RemoveEmptyEntries))
            Add(decoration);
        return refs
            .DistinctBy(item => $"{item.Kind}\0{item.Name}", StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Parses <c>git worktree list --porcelain</c> into typed entries. The first
    /// block git emits is always the primary working tree (the repo root); it is
    /// flagged <see cref="GitWorktreeEntry.IsPrimary"/>. Split out for unit
    /// testing of the parse without a live repo.
    /// </summary>
    internal static List<GitWorktreeEntry> ParseWorktreePorcelain(string output)
    {
        var list = new List<GitWorktreeEntry>();
        if (string.IsNullOrWhiteSpace(output)) return list;

        string? path = null, head = null, branch = null;
        var detached = false; var bare = false;
        var first = true;

        void Flush()
        {
            if (path == null) return;
            string? normalized;
            try { normalized = Path.GetFullPath(path); } catch { normalized = path; }
            list.Add(new GitWorktreeEntry(
                normalized,
                branch,
                head,
                head is { Length: > 7 } ? head[..7] : head,
                first,
                detached,
                bare));
            first = false;
            path = null; head = null; branch = null; detached = false; bare = false;
        }

        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) { Flush(); continue; }
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                Flush();
                path = line.Substring("worktree ".Length).Trim();
            }
            else if (line.StartsWith("HEAD ", StringComparison.Ordinal))
                head = line.Substring("HEAD ".Length).Trim();
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                var refName = line.Substring("branch ".Length).Trim();
                branch = refName.StartsWith("refs/heads/", StringComparison.Ordinal)
                    ? refName.Substring("refs/heads/".Length)
                    : refName;
            }
            else if (line == "detached") detached = true;
            else if (line == "bare") bare = true;
        }
        Flush();
        return list;
    }

    private List<GitBranchEntry> ReadBranchInventory(
        string projectName,
        string root,
        string? currentBranch,
        IReadOnlyDictionary<string, string> worktreeByBranch,
        out IReadOnlyList<string> historyRefs)
    {
        // One pass covers local heads, tags, and only the protected origin
        // lines. Result, quarantine, salvage, and ordinary feature remotes are
        // intentionally absent even when thousands exist locally. Rows are folded
        // by their branch name so the view can distinguish local-only,
        // local+origin, and origin-only branches without a second git command.
        // refs/backups/* stays outside the explicit patterns.
        const char US = '';
        var fmt = string.Join(US.ToString(), new[]
        {
            "%(refname)", "%(refname:short)", "%(objectname)", "%(objectname:short)",
            "%(upstream:short)", "%(upstream:track)",
            "%(committerdate:iso-strict)", "%(contents:subject)"
        });
        var args = new List<string>
        {
            "for-each-ref", "--sort=-committerdate", "--count=400",
            $"--format={fmt}", "refs/heads", "refs/tags",
        };
        args.AddRange(InventoryRemoteRefPatterns(projectName));
        var (output, _, code) = RunGitArgs(root, args.ToArray());
        if (code != 0 || string.IsNullOrWhiteSpace(output))
        {
            historyRefs = [];
            return [];
        }

        var byName = new Dictionary<string, BranchInventoryAccumulator>(StringComparer.Ordinal);
        var order = new List<string>();
        var includedRefs = new List<string>();
        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var parts = raw.Split(US);
            if (parts.Length < 8) continue;
            var fullRef = parts[0].Trim();
            includedRefs.Add(fullRef);
            var remote = fullRef.StartsWith("refs/remotes/origin/", StringComparison.Ordinal);
            if (fullRef == "refs/remotes/origin/HEAD") continue;
            var name = remote
                ? fullRef["refs/remotes/origin/".Length..]
                : fullRef.StartsWith("refs/heads/", StringComparison.Ordinal)
                    ? fullRef["refs/heads/".Length..]
                    : parts[1].Trim();
            if (name.Length == 0 || name == "HEAD") continue;

            var (ahead, behind) = ParseAheadBehind(parts[5]);
            DateTime? lastAt = null;
            if (DateTime.TryParse(parts[6], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var ts))
                lastAt = DateTime.SpecifyKind(ts, DateTimeKind.Utc);

            if (!byName.TryGetValue(name, out var entry))
            {
                entry = new BranchInventoryAccumulator(name);
                byName[name] = entry;
                order.Add(name);
            }

            if (remote)
            {
                entry.HasRemote = true;
                entry.RemoteTipSha = EmptyToNull(parts[2]);
                entry.RemoteTipShortSha = EmptyToNull(parts[3]);
                entry.RemoteSubject = EmptyToNull(parts[7]);
                entry.RemoteAt = lastAt;
            }
            else
            {
                entry.IsLocal = true;
                entry.LocalTipSha = EmptyToNull(parts[2]);
                entry.LocalTipShortSha = EmptyToNull(parts[3]);
                entry.Upstream = EmptyToNull(parts[4]);
                entry.Ahead = ahead;
                entry.Behind = behind;
                entry.LocalSubject = EmptyToNull(parts[7]);
                entry.LocalAt = lastAt;
            }
        }
        historyRefs = includedRefs.Distinct(StringComparer.Ordinal).ToList();
        return order.Select(name =>
        {
            var entry = byName[name];
            return new GitBranchEntry(
                Name: name,
                Category: CategorizeBranch(name),
                TipSha: entry.LocalTipSha ?? entry.RemoteTipSha,
                TipShortSha: entry.LocalTipShortSha ?? entry.RemoteTipShortSha,
                IsCurrent: string.Equals(name, currentBranch, StringComparison.Ordinal),
                Upstream: entry.Upstream,
                Ahead: entry.Ahead,
                Behind: entry.Behind,
                LastCommitSubject: entry.LocalSubject ?? entry.RemoteSubject,
                LastCommitAtUtc: entry.LocalAt ?? entry.RemoteAt,
                WorktreePath: worktreeByBranch.TryGetValue(name, out var wt) ? wt : null,
                IsLocal: entry.IsLocal,
                HasRemote: entry.HasRemote,
                RemoteTipSha: entry.RemoteTipSha);
        }).ToList();
    }

    private IReadOnlyList<string> InventoryRemoteRefPatterns(string projectName)
    {
        var branches = new HashSet<string>(StringComparer.Ordinal)
        {
            "main", "master", "develop", "dev", "integration", "release", "releases",
        };
        var configured = TaskIntegrationBranch.NormalizeRef(
            _projectSettings?.Get(projectName).IntegrationBranch);
        if (!string.IsNullOrWhiteSpace(configured)) branches.Add(configured);
        return branches.Select(branch => $"refs/remotes/origin/{branch}").ToList();
    }

    private sealed class BranchInventoryAccumulator(string name)
    {
        public string Name { get; } = name;
        public bool IsLocal { get; set; }
        public bool HasRemote { get; set; }
        public string? LocalTipSha { get; set; }
        public string? LocalTipShortSha { get; set; }
        public string? RemoteTipSha { get; set; }
        public string? RemoteTipShortSha { get; set; }
        public string? Upstream { get; set; }
        public int Ahead { get; set; }
        public int Behind { get; set; }
        public string? LocalSubject { get; set; }
        public string? RemoteSubject { get; set; }
        public DateTime? LocalAt { get; set; }
        public DateTime? RemoteAt { get; set; }
    }

    private static string? EmptyToNull(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>
    /// Coarse branch classification for the Git View tree grouping. Mirrors the
    /// project's branch conventions: <c>main</c>/<c>master</c> and
    /// <c>develop</c>/<c>dev</c> are integration lines, <c>task/*</c> are ADR-0052
    /// task branches, <c>feature/*</c> (and <c>feat/*</c>) are feature branches,
    /// everything else is <c>other</c>.
    /// </summary>
    internal static string CategorizeBranch(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "other";
        if (name is "main" or "master") return "main";
        if (name is "develop" or "dev") return "develop";
        if (name.StartsWith("task/", StringComparison.Ordinal)) return "task";
        if (name.StartsWith("runner/", StringComparison.Ordinal)) return "runner";
        if (name.StartsWith("feature/", StringComparison.Ordinal) ||
            name.StartsWith("feat/", StringComparison.Ordinal)) return "feature";
        return "other";
    }

    /// <summary>
    /// Parses git's <c>%(upstream:track)</c> string (e.g. <c>[ahead 2, behind 1]</c>,
    /// <c>[ahead 3]</c>, <c>[behind 4]</c>, <c>[gone]</c>, or empty) into an
    /// ahead/behind pair. Returns (0,0) when there is no upstream or nothing to
    /// report. Internal for unit testing.
    /// </summary>
    internal static (int Ahead, int Behind) ParseAheadBehind(string? track)
    {
        if (string.IsNullOrWhiteSpace(track)) return (0, 0);
        var ahead = 0; var behind = 0;
        foreach (Match m in Regex.Matches(track, @"(ahead|behind)\s+(\d+)"))
        {
            if (!int.TryParse(m.Groups[2].Value, out var n)) continue;
            if (m.Groups[1].Value == "ahead") ahead = n; else behind = n;
        }
        return (ahead, behind);
    }

    /// <summary>
    /// Project-scoped file list for an already-recorded commit, resolved through
    /// the project's configured repository (no job context). Backs the Project
    /// Hub Git View so a selected history commit's changed files can be shown and
    /// handed to the reused diff renderer. The SHA is validated through
    /// <see cref="IsLikelyShaOrRef"/> first so a crafted argument cannot smuggle a
    /// flag into the git invocation. Returns an empty list when the project or
    /// SHA can't be resolved - never throws.
    /// </summary>
    public List<GitFileChange> GetProjectCommitFiles(string projectName, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha)) return [];
        var root = ResolveProjectRoot(projectName);
        if (root == null) return [];
        return GetCommitFilesAtRoot(root, sha);
    }

    /// <summary>
    /// Project-scoped unified diff for an already-recorded commit, optionally
    /// scoped to one path. Mirrors <see cref="GetCommitDiffResult"/> but resolves
    /// the repository from the project name instead of a job, so the Project Hub
    /// Git View can drive the shared diff renderer with a browsed commit.
    /// </summary>
    public GitDiffLookupResult GetProjectCommitDiffResult(string projectName, string sha, string? path)
    {
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha))
            return new GitDiffLookupResult(false, "", "Invalid commit SHA.");
        var root = ResolveProjectRoot(projectName);
        if (root == null)
            return new GitDiffLookupResult(false, "", "Could not resolve repo root for project.");
        return GetCommitDiffResultAtRoot(root, sha, path);
    }
}
