using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.Git;

internal sealed partial class GitRepositoryReader
{
    /// <summary>
    /// Returns the file list (status + path + numstat) for an already-recorded
    /// SHA via <c>git show --name-status</c> + <c>git show --numstat</c>. Used
    /// by the detail view to show what a past auto-commit touched without
    /// re-deriving from the live working tree.
    /// </summary>
    public List<GitFileChange> GetCommitFiles(string jobId, string? watchPath, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha)) return [];
        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return [];
        var root = ResolveGitToplevel(configured);
        if (root == null) return [];
        return GetCommitFilesAtRoot(root, sha);
    }

    /// <summary>
    /// Root-scoped core of <see cref="GetCommitFiles"/>: the <c>git show
    /// --name-status</c> + <c>--numstat</c> parse against an already-resolved
    /// git toplevel. Shared by the job-scoped and project-scoped
    /// (<see cref="GetProjectCommitFiles"/>) entry points so both derive an
    /// identical file list. Assumes <paramref name="sha"/> is already validated.
    /// </summary>
    internal List<GitFileChange> GetCommitFilesAtRoot(string root, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha)) return [];
        var (statusOut, _, statusCode) = RunGitArgs(root, "show", "--name-status", "--pretty=format:", sha);
        if (statusCode != 0) return [];

        var statusByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in statusOut.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            // Renames look like "R100\told\tnew" - index by the new path.
            statusByPath[parts[^1].Trim()] = parts[0].Trim();
        }

        var numstat = new Dictionary<string, (int Added, int Removed)>(StringComparer.Ordinal);
        var (numOut, _, numCode) = RunGitArgs(root, "show", "--numstat", "--pretty=format:", sha);
        if (numCode == 0)
        {
            foreach (var line in numOut.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                var added = int.TryParse(parts[0], out var a) ? a : 0;
                var removed = int.TryParse(parts[1], out var r) ? r : 0;
                numstat[parts[^1].Trim()] = (added, removed);
            }
        }

        return statusByPath
            .Select(kv =>
            {
                var (added, removed) = numstat.TryGetValue(kv.Key, out var n) ? n : (0, 0);
                return new GitFileChange(kv.Value, kv.Key, added, removed);
            })
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Real change stat (files / +added / -removed) for a single
    /// already-recorded SHA via <c>git show --shortstat</c>. The persisted
    /// <see cref="AgentStudio.Shared.TaskCommitInfo"/> chain only caches a
    /// file count, so an aspect-review diff summary built from that chain
    /// reports "+0/-0" even for a large commit; this re-derives the genuine
    /// line counts straight from git so the reviewer sees the real changeset.
    /// Returns (0,0,0) when the repo or SHA cannot be resolved - never throws.
    /// SHAs are validated through <see cref="IsLikelyShaOrRef"/> first so a
    /// crafted argument cannot smuggle a flag into the git invocation.
    /// </summary>
    public (int FilesChanged, int Added, int Removed) GetCommitStat(string jobId, string? watchPath, string sha)
    {
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha)) return (0, 0, 0);
        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return (0, 0, 0);
        var root = ResolveGitToplevel(configured);
        if (root == null) return (0, 0, 0);

        // --pretty=format: drops the commit header so the only "changed" line
        // in the output is the shortstat summary we want to parse.
        var (output, _, code) = RunGit(root, $"show --shortstat --pretty=format: {sha}");
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return (0, 0, 0);
        var statLine = output.Replace("\r\n", "\n").Split('\n')
            .FirstOrDefault(l => l.Contains("changed", StringComparison.OrdinalIgnoreCase));
        return ParseShortstat(statLine);
    }

    /// <summary>
    /// Returns the unified diff for an already-recorded commit, optionally
    /// scoped to a single path. Used by the detail view so a long-completed
    /// task still surfaces "what changed in this commit" even after the
    /// working tree has moved on.
    /// </summary>
    public string GetCommitDiff(string jobId, string? watchPath, string sha, string? path)
    {
        var result = GetCommitDiffResult(jobId, watchPath, sha, path);
        return result.Success ? result.Diff : result.Error ?? "";
    }

    public GitDiffLookupResult GetCommitDiffResult(string jobId, string? watchPath, string sha, string? path)
    {
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha))
            return new GitDiffLookupResult(false, "", "Invalid commit SHA.");
        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return new GitDiffLookupResult(false, "", "Could not resolve repo root.");
        var root = ResolveGitToplevel(configured);
        if (root == null) return new GitDiffLookupResult(false, "", $"Not a git repository: {configured}");
        return GetCommitDiffResultAtRoot(root, sha, path);
    }

    /// <summary>
    /// Root-scoped core of <see cref="GetCommitDiffResult"/>: the <c>git show</c>
    /// unified-diff lookup against an already-resolved git toplevel, optionally
    /// path-scoped. Shared by the job-scoped and project-scoped
    /// (<see cref="GetProjectCommitDiffResult"/>) entry points. Assumes
    /// <paramref name="sha"/> is already validated.
    /// </summary>
    private GitDiffLookupResult GetCommitDiffResultAtRoot(string root, string sha, string? path)
    {
        var (output, err, code) = string.IsNullOrWhiteSpace(path)
            ? RunGitArgs(root, "show", "--pretty=format:", sha)
            : RunGitArgs(root, "show", "--pretty=format:", sha, "--", path!);
        if (code != 0)
            return new GitDiffLookupResult(false, "", string.IsNullOrWhiteSpace(err) ? "git show failed." : err.Trim());
        return new GitDiffLookupResult(true, output, null);
    }

    /// <summary>
    /// Aggregated file list for a curated set of task commits. Unlike a broad
    /// <c>first^..last</c> range, this includes only the SHAs the task actually
    /// owns, so manual attribution/exclusion cannot pull unrelated history into
    /// the review pane.
    /// </summary>
    public List<GitFileChange> GetAggregateCommitFiles(string jobId, string? watchPath, IEnumerable<string> shas)
    {
        var filesByPath = new Dictionary<string, (string Status, int Added, int Removed)>(StringComparer.Ordinal);

        foreach (var sha in NormalizeCommitShas(shas))
        {
            foreach (var file in GetCommitFiles(jobId, watchPath, sha))
            {
                var status = SimplifyAggregatedStatus(file.Status);
                if (filesByPath.TryGetValue(file.Path, out var existing))
                {
                    filesByPath[file.Path] = (
                        CombineAggregatedStatus(existing.Status, status),
                        existing.Added + file.Added,
                        existing.Removed + file.Removed);
                }
                else
                {
                    filesByPath[file.Path] = (status, file.Added, file.Removed);
                }
            }
        }

        return filesByPath
            .Select(kv => new GitFileChange(kv.Value.Status, kv.Key, kv.Value.Added, kv.Value.Removed))
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Aggregated patch text for a curated set of task commits. Patches are
    /// concatenated commit-by-commit rather than computed as a broad range, so
    /// the result remains exact even when the task's attributed commits are not
    /// contiguous in repository history.
    /// </summary>
    public string GetAggregateCommitDiff(string jobId, string? watchPath, IEnumerable<string> shas, string? path)
    {
        var result = GetAggregateCommitDiffResult(jobId, watchPath, shas, path);
        return result.Success ? result.Diff : result.Error ?? "";
    }

    public GitDiffLookupResult GetAggregateCommitDiffResult(string jobId, string? watchPath, IEnumerable<string> shas, string? path)
    {
        var parts = new StringBuilder();
        foreach (var sha in NormalizeCommitShas(shas))
        {
            var result = GetCommitDiffResult(jobId, watchPath, sha, path);
            if (!result.Success) return result;
            var diff = result.Diff;
            if (string.IsNullOrWhiteSpace(diff)) continue;
            if (parts.Length > 0) parts.AppendLine();
            parts.Append(diff.TrimEnd());
            parts.AppendLine();
        }
        return new GitDiffLookupResult(true, parts.ToString(), null);
    }

    private static IEnumerable<string> NormalizeCommitShas(IEnumerable<string> shas) =>
        (shas ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s) && IsLikelyShaOrRef(s))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static string SimplifyAggregatedStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status)) return "?";
        var first = status[0];
        return first is 'A' or 'D' or 'M' ? first.ToString() : "M";
    }

    private static string CombineAggregatedStatus(string existing, string next)
    {
        if (existing == next) return existing;
        if ((existing == "A" && next == "D") || (existing == "D" && next == "A")) return "M";
        return "M";
    }

    /// <summary>
    /// Returns the working tree's current HEAD SHA, or null when the path
    /// is not a git repository or git is unavailable. Used by the run
    /// timeline to capture the deterministic "before / after" SHAs that
    /// give us a precise rev-list range for "commits made during this
    /// run" - the wall-clock window in <see cref="GetCommitsBetween"/>
    /// is a best-effort fallback for older runs / projects without a
    /// repo configured.
    /// </summary>
    public string? GetHeadSha(string jobId, string? watchPath)
    {
        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return null;
        var root = ResolveGitToplevel(configured);
        if (root == null) return null;
        var (output, _, code) = RunGit(root, "rev-parse HEAD");
        if (code != 0) return null;
        var sha = output.Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    /// <summary>
    /// Reads HEAD at an explicit repo or worktree root with no config-based
    /// resolution. ADR-0052 integration steps drive git against paths the
    /// orchestrator already holds (the main checkout, a task worktree), so they
    /// need a direct HEAD read rather than the jobId/watchPath lookup
    /// <see cref="GetHeadSha"/> performs. Returns null when the path is missing
    /// or not a git repo.
    /// </summary>
    public string? ReadHeadShaAt(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        switch (GitRefFiles.TryResolveHead(root, out var fromFiles))
        {
            case GitRefFileAnswer.Found: return fromFiles;
            case GitRefFileAnswer.Absent: return null;
        }
        var (output, _, code) = RunGit(root, "rev-parse HEAD");
        if (code != 0) return null;
        var sha = output.Trim();
        return string.IsNullOrWhiteSpace(sha) ? null : sha;
    }

    /// <summary>
    /// Reads the checked-out branch at an explicit repository or worktree
    /// root. A detached checkout returns <c>HEAD</c>; null means the path is
    /// not a readable git repository.
    /// </summary>
    public string? ReadBranchAt(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        switch (GitRefFiles.TryReadAbbreviatedHead(root, out var fromFiles))
        {
            case GitRefFileAnswer.Found: return fromFiles;
            case GitRefFileAnswer.Absent: return null;
        }
        var (output, _, code) = RunGit(root, "rev-parse --abbrev-ref HEAD");
        if (code != 0) return null;
        var branch = output.Trim();
        return string.IsNullOrWhiteSpace(branch) ? null : branch;
    }

    /// <summary>
    /// Reads the local branch checked out at an explicit repo or worktree root.
    /// Returns null for detached HEAD or when the path is not a repository.
    /// </summary>
    public string? ReadCurrentBranchAt(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        var (output, _, code) = RunGitArgs(root, "symbolic-ref", "--quiet", "--short", "HEAD");
        if (code != 0) return null;
        var branch = output.Trim();
        return string.IsNullOrWhiteSpace(branch) || !IsLikelyBranchName(branch) ? null : branch;
    }

    /// <summary>
    /// Reads the configured origin URL at an explicit repository root. Commit
    /// attribution persists this when no registered repository id is available.
    /// </summary>
    public string? ReadOriginUrlAt(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
        if (GitConfigScope.TryReadOrigin(root, out var indexedOrigin)) return indexedOrigin;
        var (output, _, code) = RunGitArgs(root, "config", "--get", "remote.origin.url");
        if (code != 0) return null;
        var url = output.Trim();
        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    /// <summary>
    /// Lists commits in the SHA range <c>before..after</c> (exclusive of
    /// <paramref name="beforeSha"/>, inclusive of <paramref name="afterSha"/>).
    /// This is the *deterministic* commit-attribution path: the run
    /// timeline captures HEAD before/after each CLI run, so this
    /// method returns exactly the commits that landed during the run -
    /// no wall-clock heuristic, no boundary slack, no double-attribution
    /// when two runs share the same minute.
    ///
    /// Returns an empty list when either SHA is missing, equal, or the
    /// repo is not a git repo. Callers should fall back to
    /// <see cref="GetCommitsBetween"/> in those cases.
    /// </summary>
    public List<GitCommitInfo> GetCommitsInShaRange(string jobId, string? watchPath, string? beforeSha, string? afterSha)
    {
        if (string.IsNullOrWhiteSpace(beforeSha) || string.IsNullOrWhiteSpace(afterSha)) return [];
        if (string.Equals(beforeSha, afterSha, StringComparison.OrdinalIgnoreCase)) return [];

        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return [];
        var root = ResolveGitToplevel(configured);
        if (root == null) return [];

        // Defensive: reject anything that looks like a flag or path so
        // git can't be coaxed into running an unrelated command via a
        // crafted SHA argument.
        if (!IsLikelyShaOrRef(beforeSha!) || !IsLikelyShaOrRef(afterSha!)) return [];

        var cacheKey = $"commits|{root}|{beforeSha}|{afterSha}";
        if (_cache.TryGetShaRange<List<GitCommitInfo>>(cacheKey, out var cached)) return cached;

        const char US = '';
        var fmt = "%H%x1f%h%x1f%aI%x1f%aN%x1f%s";
        var args = $"log --no-merges --shortstat --pretty=format:\"{fmt}\" {beforeSha}..{afterSha}";
        var (output, _, code) = RunGit(root, args);
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return [];

        var list = new List<GitCommitInfo>();
        var raw = output.Replace("\r\n", "\n");
        foreach (var block in raw.Split("\n\n", StringSplitOptions.None))
        {
            if (string.IsNullOrWhiteSpace(block)) continue;
            string? recordLine = null;
            string? shortstatLine = null;
            foreach (var l in block.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(l)) continue;
                if (recordLine == null) recordLine = l;
                else { shortstatLine = l.Trim(); break; }
            }
            if (recordLine == null) continue;
            var parts = recordLine.Split(US);
            if (parts.Length < 5) continue;
            if (!DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var ts))
                continue;
            var (files, added, removed) = ParseShortstat(shortstatLine);
            list.Add(new GitCommitInfo(
                Sha: parts[0],
                ShortSha: parts[1],
                AuthorDateUtc: DateTime.SpecifyKind(ts, DateTimeKind.Utc),
                Author: parts[3],
                Subject: parts[4],
                FilesChanged: files,
                Added: added,
                Removed: removed));
        }
        _cache.StoreShaRange(cacheKey, list);
        return list;
    }

    /// <summary>
    /// Single source of truth for the durable per-run worktree-commit body
    /// trailer. Both the writer (<c>ProjectRunner.IntegrateWorktreeRunAsync</c>
    /// crash-recovery commit) and the reader (<see cref="GetTaskRunCommits"/>
    /// grep) MUST use this so reconstruction stays exact. <paramref name="jobId"/>
    /// is the run's job id (= the <c>task/&lt;slug&gt;</c> branch suffix).
    /// </summary>
    public static string WorktreeRunCommitTrailer(string jobId)
        => $"[parallel-slot worktree run; jobId={jobId}]";

    /// <summary>
    /// Reconstructs the full per-task commit history for a per-task-worktree
    /// job by grepping every ref for the durable run trailer
    /// (<see cref="WorktreeRunCommitTrailer"/>). This is the recoverable
    /// source the collapsed per-run SHA ranges and the (empty-while-in-progress)
    /// attribution chain cannot provide: <c>direct-merge</c> integration rebases
    /// <c>task/&lt;id&gt;</c> onto develop and fast-forwards, so the branch never
    /// retains more than its un-integrated tip - but the trailer survives the
    /// rebase+FF and uniquely identifies each run's commit on the mainline.
    /// Deduped by SHA, newest-first via the caller's sort. Empty when the repo
    /// can't be resolved or no run commits exist (e.g. shared-checkout tasks).
    /// </summary>
    public List<GitCommitInfo> GetTaskRunCommits(string jobId, string? watchPath)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return [];

        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return [];
        var root = ResolveGitToplevel(configured);
        if (root == null) return [];

        var marker = WorktreeRunCommitTrailer(jobId);
        var cacheKey = $"taskruncommits|{root}|{marker}";
        if (_cache.TryGetShaRange<List<GitCommitInfo>>(cacheKey, out var cached)) return cached;

        var fmt = "%H%x1f%h%x1f%aI%x1f%aN%x1f%s";
        // RunGitArgs passes args via ArgumentList (no shell re-split), so the
        // marker's spaces/brackets reach git verbatim. --fixed-strings makes the
        // bracketed trailer a literal, not a regex.
        var (output, _, code) = RunGitArgs(root,
            "log", "--all", "--no-merges", "--shortstat", "--fixed-strings",
            "--grep=" + marker, "--pretty=format:" + fmt);
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return [];

        var list = ParseCommitLogBlocks(output);
        _cache.StoreShaRange(cacheKey, list);
        return list;
    }

    /// <summary>
    /// Parses the <c>%H%x1f%h%x1f%aI%x1f%aN%x1f%s</c> + <c>--shortstat</c> block
    /// stream git emits, into <see cref="GitCommitInfo"/> rows, deduped by SHA.
    /// Mirrors the inline parse in <see cref="GetCommitsInShaRange"/>; kept
    /// separate so the range query stays untouched.
    /// </summary>
    private static List<GitCommitInfo> ParseCommitLogBlocks(string output)
    {
        const char US = '\x1f';
        var list = new List<GitCommitInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var raw = output.Replace("\r\n", "\n");
        foreach (var block in raw.Split("\n\n", StringSplitOptions.None))
        {
            if (string.IsNullOrWhiteSpace(block)) continue;
            string? recordLine = null;
            string? shortstatLine = null;
            foreach (var l in block.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(l)) continue;
                if (recordLine == null) recordLine = l;
                else { shortstatLine = l.Trim(); break; }
            }
            if (recordLine == null) continue;
            var parts = recordLine.Split(US);
            if (parts.Length < 5) continue;
            if (string.IsNullOrWhiteSpace(parts[0]) || !seen.Add(parts[0])) continue;
            if (!DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var ts))
                continue;
            var (files, added, removed) = ParseShortstat(shortstatLine);
            list.Add(new GitCommitInfo(
                Sha: parts[0],
                ShortSha: parts[1],
                AuthorDateUtc: DateTime.SpecifyKind(ts, DateTimeKind.Utc),
                Author: parts[3],
                Subject: parts[4],
                FilesChanged: files,
                Added: added,
                Removed: removed));
        }
        return list;
    }

    /// <summary>
    /// Per-SHA enrichment for the commit-attribution step. Returns the full
    /// commit message body and merge flag for each requested SHA in a single
    /// <c>git show -s</c> call. Unknown SHAs are simply absent from the
    /// result; an unavailable repo yields an empty dictionary. SHAs are
    /// validated through <see cref="IsLikelyShaOrRef"/> first so a crafted
    /// argument cannot smuggle a flag into the git invocation.
    /// </summary>
    public Dictionary<string, CommitMeta> GetCommitMeta(string jobId, string? watchPath, IEnumerable<string> shas)
    {
        var list = (shas ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s) && IsLikelyShaOrRef(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0) return new Dictionary<string, CommitMeta>(StringComparer.OrdinalIgnoreCase);

        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return new Dictionary<string, CommitMeta>(StringComparer.OrdinalIgnoreCase);
        var root = ResolveGitToplevel(configured);
        if (root == null) return new Dictionary<string, CommitMeta>(StringComparer.OrdinalIgnoreCase);
        return GetCommitMetaAtRoot(root, list);
    }

    /// <summary>Root-scoped core of <see cref="GetCommitMeta"/> for an already-resolved git toplevel.</summary>
    internal Dictionary<string, CommitMeta> GetCommitMetaAtRoot(string root, IEnumerable<string> shas)
    {
        var result = new Dictionary<string, CommitMeta>(StringComparer.OrdinalIgnoreCase);
        var list = (shas ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s) && IsLikelyShaOrRef(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0) return result;

        const char US = '';
        const char RS = '';
        var args = "show -s --no-patch --pretty=format:\"%H%x1f%P%x1f%aI%x1f%B%x1e\" " + string.Join(' ', list);
        var (output, _, code) = RunGit(root, args);
        if (code != 0 || string.IsNullOrEmpty(output)) return result;

        foreach (var rec in output.Split(RS))
        {
            var block = rec.Trim('\n', '\r', ' ');
            if (string.IsNullOrWhiteSpace(block)) continue;
            var firstUs = block.IndexOf(US);
            if (firstUs < 0) continue;
            var sha = block[..firstUs];
            var rest = block[(firstUs + 1)..];
            var secondUs = rest.IndexOf(US);
            if (secondUs < 0) continue;
            var parents = rest[..secondUs];
            rest = rest[(secondUs + 1)..];
            var thirdUs = rest.IndexOf(US);
            if (thirdUs < 0) continue;
            if (!DateTime.TryParse(
                    rest[..thirdUs],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal
                    | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var authoredAt))
                continue;
            var body = rest[(thirdUs + 1)..];
            var parentCount = parents.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            result[sha] = new CommitMeta(
                body,
                parentCount > 1,
                DateTime.SpecifyKind(authoredAt, DateTimeKind.Utc));
        }
        return result;
    }

    /// <summary>
    /// Aggregated file list for the SHA range <c>before..after</c>.
    /// One row per path that any commit in the range touched, with the
    /// combined +/- counts (the largest insertion / deletion seen, not
    /// summed - a file rewritten twice in the same run shows the net
    /// diff, not double-counted). Drives the file-tree side of the
    /// run's git viewer modal.
    /// </summary>
    public List<GitFileChange> GetFilesChangedInShaRange(string jobId, string? watchPath, string? beforeSha, string? afterSha)
    {
        if (string.IsNullOrWhiteSpace(beforeSha) || string.IsNullOrWhiteSpace(afterSha)) return [];
        if (!IsLikelyShaOrRef(beforeSha!) || !IsLikelyShaOrRef(afterSha!)) return [];
        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return [];
        var root = ResolveGitToplevel(configured);
        if (root == null) return [];

        return GetFilesChangedInRangeAtRoot(root, beforeSha!, afterSha!);
    }

    /// <summary>
    /// Project/root-scoped aggregate file stat for a ref range. This is the
    /// promotion counterpart to the per-task SHA-range reader.
    /// </summary>
    public List<GitFileChange> GetFilesChangedInRangeAtRoot(string root, string beforeSha, string afterSha)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return [];
        if ((!IsLikelyShaOrRef(beforeSha) && !IsLikelyBranchName(beforeSha))
            || (!IsLikelyShaOrRef(afterSha) && !IsLikelyBranchName(afterSha))) return [];

        var cacheKey = $"files|{root}|{beforeSha}|{afterSha}";
        if (_cache.TryGetShaRange<List<GitFileChange>>(cacheKey, out var cached)) return cached;

        // git diff --name-status + --numstat over the range: one git
        // call each, merged by path. --diff-filter avoids type-change
        // noise; we keep adds, deletes, modifies, renames, and copies.
        var statusByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        var (statusOut, _, statusCode) = RunGit(root, $"diff --name-status --diff-filter=ACDMR {beforeSha}..{afterSha}");
        if (statusCode == 0)
        {
            foreach (var line in statusOut.Replace("\r\n", "\n").Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 2) continue;
                statusByPath[parts[^1].Trim()] = parts[0].Trim();
            }
        }

        var numstat = new Dictionary<string, (int Added, int Removed)>(StringComparer.Ordinal);
        var (numOut, _, numCode) = RunGit(root, $"diff --numstat {beforeSha}..{afterSha}");
        if (numCode == 0)
        {
            foreach (var line in numOut.Replace("\r\n", "\n").Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 3) continue;
                var added = int.TryParse(parts[0], out var a) ? a : 0;
                var removed = int.TryParse(parts[1], out var r) ? r : 0;
                numstat[parts[^1].Trim()] = (added, removed);
            }
        }

        var result = statusByPath
            .Select(kv =>
            {
                var (added, removed) = numstat.TryGetValue(kv.Key, out var n) ? n : (0, 0);
                return new GitFileChange(kv.Value, kv.Key, added, removed);
            })
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _cache.StoreShaRange(cacheKey, result);
        return result;
    }

    /// <summary>
    /// Unified diff for the SHA range, optionally scoped to one path.
    /// Used by the run's git viewer when a file is selected. Empty
    /// string is a valid result (no changes for that path in the
    /// range) and should not be treated as an error.
    /// </summary>
    public string GetDiffInShaRange(string jobId, string? watchPath, string? beforeSha, string? afterSha, string? path)
    {
        if (string.IsNullOrWhiteSpace(beforeSha) || string.IsNullOrWhiteSpace(afterSha)) return "";
        if (!IsLikelyShaOrRef(beforeSha!) || !IsLikelyShaOrRef(afterSha!)) return "";
        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return "";
        var root = ResolveGitToplevel(configured);
        if (root == null) return "";

        var cacheKey = $"diff|{root}|{beforeSha}|{afterSha}|{path ?? ""}";
        if (_cache.TryGetShaRange<string>(cacheKey, out var cachedDiff)) return cachedDiff;

        var pathArg = string.IsNullOrWhiteSpace(path)
            ? ""
            : $" -- \"{path!.Replace("\"", "\\\"")}\"";
        var (output, err, code) = RunGit(root, $"diff {beforeSha}..{afterSha}{pathArg}");
        var diff = code == 0 ? output : err;
        // Cache successful diffs only; an err payload is usually a transient
        // git error (lock contention, repo busy) we don't want to pin.
        if (code == 0 && !string.IsNullOrEmpty(output))
        {
            _cache.StoreShaRange(cacheKey, diff);
        }
        return diff;
    }

    internal static bool IsLikelyShaOrRef(string s)
    {
        // Accept hex SHAs (full or short) and a small set of git refs.
        // We never accept anything containing whitespace, slashes, or
        // shell metacharacters - the SHA flows into a git argument list,
        // and we want defence in depth even though RunGit doesn't shell.
        if (string.IsNullOrEmpty(s)) return false;
        foreach (var c in s)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == '^')) return false;
        }
        return true;
    }

    /// <summary>
    /// The <c>--</c> terminator that tells <c>rev-list</c>, <c>log</c> and
    /// <c>diff</c> that every preceding argument is a revision. Without it git
    /// disambiguates each revision argument against the working tree
    /// (<c>verify_non_filename</c> -> <c>lstat</c> of the literal argument,
    /// relative to the checkout). On Windows that stat fails with
    /// <c>ENAMETOOLONG</c> instead of <c>ENOENT</c> once checkout path plus
    /// argument exceed MAX_PATH, and git dies with
    /// <c>fatal: failed to stat '&lt;sha&gt;..&lt;ref&gt;': Filename too long</c> -
    /// a valid revision range reported as exit 128. Long runner refs
    /// (<c>runner/&lt;host&gt;/&lt;key&gt;-collision-&lt;sha&gt;-&lt;sha&gt;</c>,
    /// immutable result envelopes) combined with a 40-character SHA cross
    /// that limit on ordinary checkout depths, which emptied AGT-2220's review
    /// subject. Append this to every revision-argument spawn whose refs can be
    /// long; it is a no-op for git on every platform otherwise.
    /// </summary>
    internal const string RevisionsOnly = "--";

    /// <summary>
    /// True when <paramref name="s"/> is a safe local branch name. Like
    /// <see cref="IsLikelyShaOrRef"/> but additionally allows the slash that
    /// namespaced branches need (e.g. <c>task/42</c>, <c>develop</c>). Still
    /// rejects whitespace and shell metacharacters, a leading dash (so the
    /// name can't be read as a flag), and git's invalid sequences
    /// (<c>..</c>, leading/trailing slash, trailing <c>.lock</c>). The value
    /// flows into a git argument list, not a shell, so this is defence in
    /// depth rather than the only guard.
    /// </summary>
    internal static bool IsLikelyBranchName(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (s[0] == '-' || s[0] == '/' || s[^1] == '/') return false;
        if (s.Contains("..", StringComparison.Ordinal)) return false;
        if (s.EndsWith(".lock", StringComparison.Ordinal)) return false;
        foreach (var c in s)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == '/')) return false;
        }
        return true;
    }

    /// <summary>
    /// True when <paramref name="s"/> is a safe fully-qualified ref namespace or
    /// ref (e.g. <c>refs/heads/task</c>, <c>refs/remotes/origin/task</c>,
    /// <c>refs/backups/2026-07-09</c>). Like <see cref="IsLikelyBranchName"/> it
    /// allows the slashes a ref path needs while rejecting whitespace, shell
    /// metacharacters, a leading dash (so the value can't be read as a flag), and
    /// git's invalid <c>..</c> / <c>.lock</c> sequences. Defence in depth: the
    /// value flows into a git argument list, not a shell.
    /// </summary>
    internal static bool IsLikelyRefPattern(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (s[0] == '-' || s[0] == '/' || s[^1] == '/') return false;
        if (s.Contains("..", StringComparison.Ordinal)) return false;
        if (s.EndsWith(".lock", StringComparison.Ordinal)) return false;
        foreach (var c in s)
        {
            if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.' || c == '/')) return false;
        }
        return true;
    }

    /// <summary>
    /// True when the repository at <paramref name="repoRoot"/> names an
    /// <c>origin</c> remote. Without one the local integration branch is the
    /// whole published state: nothing can ever be pushed.
    /// </summary>
    public bool HasOriginRemote(string repoRoot)
        => !string.IsNullOrWhiteSpace(repoRoot) && Directory.Exists(repoRoot) && HasRemote(repoRoot, "origin");

    internal bool HasRemote(string repoRoot, string remote)
    {
        if (GitRefFiles.DefinesRemote(repoRoot, remote) == true) return true;
        var (remotesOut, _, remotesCode) = RunGitArgs(repoRoot, "remote");
        if (remotesCode != 0 || string.IsNullOrWhiteSpace(remotesOut)) return false;
        return remotesOut
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(remote, StringComparer.Ordinal);
    }

    /// <summary>
    /// Lists commits whose author date falls in the half-open interval
    /// <c>[fromUtc, toUtc)</c>. Used by the per-run commit lookup so the
    /// protocol-pane run timeline can show the software-side change set
    /// for each run. Returns an empty list when the path is not a repo
    /// or git is missing - callers should treat empty as "no commits in
    /// this window", not a hard failure.
    ///
    /// <para>
    /// The matching window is the run's wall-clock duration, not its
    /// commit count: the agent may have authored a commit a few seconds
    /// before <c>StartedAt</c> if the runner spawned the CLI before the
    /// session-event line landed. We add a small buffer on each side
    /// (<paramref name="paddingSeconds"/>) so a normal sequential run
    /// captures its commits even when the wall-clock boundary slipped.
    /// </para>
    /// </summary>
    public List<GitCommitInfo> GetCommitsBetween(
        string jobId,
        string? watchPath,
        DateTime fromUtc,
        DateTime toUtc,
        int paddingSeconds = 5)
    {
        var configured = ResolveRepoRoot(jobId, watchPath);
        if (configured == null) return [];
        var root = ResolveGitToplevel(configured);
        if (root == null) return [];

        if (toUtc < fromUtc) (fromUtc, toUtc) = (toUtc, fromUtc);
        var fromIso = fromUtc.AddSeconds(-paddingSeconds).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var toIso   = toUtc.AddSeconds(paddingSeconds).ToString("yyyy-MM-ddTHH:mm:ssZ");

        // Single git invocation, machine-parseable. Records are separated
        // by ASCII Record Separator (0x1E); fields by Unit Separator (0x1F).
        // --shortstat is appended on its own line after the format string.
        const char US = '';
        var fmt = "%H%x1f%h%x1f%aI%x1f%aN%x1f%s";
        var args = $"log --no-merges --since=\"{fromIso}\" --until=\"{toIso}\" --shortstat --pretty=format:\"{fmt}\"";
        var (output, _, code) = RunGit(root, args);
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return [];

        var list = new List<GitCommitInfo>();
        // Records emitted by --pretty=format: are separated by newlines;
        // when --shortstat is on, each record ends with a blank line then
        // " N files changed, +X insertions(+), -Y deletions(-)".
        var raw = output.Replace("\r\n", "\n");
        var blocks = raw.Split("\n\n", StringSplitOptions.None);
        foreach (var block in blocks)
        {
            if (string.IsNullOrWhiteSpace(block)) continue;
            var blockLines = block.Split('\n');
            // First non-empty line is the format record; subsequent lines
            // (if any) are the shortstat. Some commits with no file
            // changes (rare with --no-merges) won't have a shortstat line.
            string? recordLine = null;
            string? shortstatLine = null;
            foreach (var l in blockLines)
            {
                if (string.IsNullOrWhiteSpace(l)) continue;
                if (recordLine == null) recordLine = l;
                else { shortstatLine = l.Trim(); break; }
            }
            if (recordLine == null) continue;
            var parts = recordLine.Split(US);
            if (parts.Length < 5) continue;
            if (!DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var ts))
                continue;
            var (files, added, removed) = ParseShortstat(shortstatLine);
            list.Add(new GitCommitInfo(
                Sha: parts[0],
                ShortSha: parts[1],
                AuthorDateUtc: DateTime.SpecifyKind(ts, DateTimeKind.Utc),
                Author: parts[3],
                Subject: parts[4],
                FilesChanged: files,
                Added: added,
                Removed: removed));
        }
        return list;
    }

    /// <summary>
    /// Per-file commit history (newest first) for a path relative to the
    /// repository root. Backs the wiki "history / provenance" panel: which
    /// commit (and thus which agent run) touched a document, when, and the
    /// commit subject as the "why". <c>--follow</c> keeps a renamed document's
    /// lineage intact. Returns an empty list when the repo or path can't be
    /// resolved, mirroring the other read-only git lookups on this service.
    /// </summary>
    public List<GitCommitInfo> GetFileHistory(string repoRoot, string repoRelPath, int limit = 50, string? atRef = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(repoRelPath)) return [];
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return [];
        if (limit <= 0) limit = 50;

        // Fields separated by Unit Separator (0x1F) so a commit subject with
        // any printable char round-trips. --follow needs exactly one pathspec
        // after `--`; args are passed verbatim so a path with spaces survives.
        const string fmt = "%H%x1f%h%x1f%aI%x1f%aN%x1f%s";
        var args = new List<string> {
            "log", "--no-merges", $"--max-count={limit}", "--follow",
            "--shortstat", $"--pretty=format:{fmt}"
        };
        if (!string.IsNullOrWhiteSpace(atRef)) args.Add(atRef);
        args.Add("--");
        args.Add(repoRelPath.Replace('\\', '/'));
        var (output, _, code) = RunGitArgs(root, args.ToArray());
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return [];
        return ParseLogBlocks(output);
    }

    /// <summary>
    /// Walks the commit history under <paramref name="repoRelDir"/> and returns
    /// the most-recent commit that touched each distinct file, newest first.
    /// Backs the wiki dashboard's "recent edits" surface: which page changed
    /// last, by whom (git author), and when. One entry per path; a file that
    /// appears in several commits is reported only at its newest one. The walk
    /// is bounded by <paramref name="commitScan"/> (how many commits to read)
    /// and the result by <paramref name="limit"/> (how many distinct files to
    /// return). Returns an empty list when the repo or directory can't be
    /// resolved, mirroring the other read-only git lookups on this service.
    /// </summary>
    public List<GitRecentFileEdit> GetRecentEditsUnderPath(
        string repoRoot, string repoRelDir, int limit = 20, int commitScan = 200, string? atRef = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot)) return [];
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return [];
        if (limit <= 0) limit = 20;
        if (commitScan <= 0) commitScan = 200;
        var fixedKey = !string.IsNullOrWhiteSpace(atRef) && LooksLikeImmutableSha(atRef)
            ? string.Join(CacheKeySep, "wiki-recent-ref", root, atRef, repoRelDir, limit, commitScan)
            : null;
        if (fixedKey != null && _cache.TryGetShaRange<List<GitRecentFileEdit>>(fixedKey, out var fixedHit))
            return fixedHit;

        // Records are separated by Record Separator (0x1E); fields inside the
        // header line by Unit Separator (0x1F). --name-only lists each changed
        // path on its own line after the header. Because git log is newest
        // first, the first time we see a path is its most-recent commit.
        const string fmt = "%x1e%H%x1f%h%x1f%aI%x1f%aN%x1f%s";
        var pathspec = string.IsNullOrWhiteSpace(repoRelDir) ? "." : repoRelDir.Replace('\\', '/');
        var args = new List<string> {
            "log", "--no-merges", $"--max-count={commitScan}",
            "--name-only", $"--pretty=format:{fmt}"
        };
        if (!string.IsNullOrWhiteSpace(atRef)) args.Add(atRef);
        args.Add("--");
        args.Add(pathspec);
        var (output, _, code) = RunGitArgs(root, args.ToArray());
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return [];
        var result = ParseRecentEdits(output, limit);
        if (fixedKey != null) _cache.StoreShaRange(fixedKey, result);
        return result;
    }

    /// <summary>
    /// Most-recent commit metadata for every tracked file below
    /// <paramref name="repoRelDir"/>, cached by repository HEAD. This is the
    /// complete variant of <see cref="GetRecentEditsUnderPath"/> used by wiki
    /// folder listings: one batch <c>git log --name-only</c> walk supplies all
    /// page dates, and subsequent folder requests reuse the same result while
    /// HEAD is unchanged. It deliberately has no commit-count cap because an
    /// old page may have last changed before the dashboard feed's bounded
    /// recent-history window.
    /// </summary>
    public List<GitRecentFileEdit> GetLatestFileEditsUnderPathCached(
        string repoRoot, string repoRelDir)
    {
        if (string.IsNullOrWhiteSpace(repoRoot)) return [];
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        var pathspec = string.IsNullOrWhiteSpace(repoRelDir)
            ? "."
            : repoRelDir.Replace('\\', '/');
        var key = string.Join(CacheKeySep, "wiki-file-dates", root, pathspec);
        return MemoizeByHead(root, key,
            () => GetRecentEditsUnderPath(root, pathspec, int.MaxValue, int.MaxValue));
    }

    /// <summary>First additions below a path, collected in one history walk and cached by revision.</summary>
    public IReadOnlyDictionary<string, DateTime> GetFirstFileAdditionsUnderPathCached(
        string repoRoot, string repoRelDir, string? revision = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot)) return new Dictionary<string, DateTime>();
        if (revision != null && (revision.Length != 40 || !revision.All(Uri.IsHexDigit)))
            return new Dictionary<string, DateTime>();
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        var pathspec = string.IsNullOrWhiteSpace(repoRelDir) ? "." : repoRelDir.Replace('\\', '/');
        var key = string.Join(CacheKeySep, "wiki-file-additions", root, revision ?? "HEAD", pathspec);
        return MemoizeByHead(root, key, () =>
        {
            var (output, _, code) = RunGitArgs(root, "log", revision ?? "HEAD", "--no-renames", "--diff-filter=A", "--name-only",
                "--pretty=format:%x1e%aI", "--", pathspec);
            return code == 0 ? ParseFirstFileAdditions(output) : new Dictionary<string, DateTime>();
        });
    }

    internal static Dictionary<string, DateTime> ParseFirstFileAdditions(string output)
    {
        var dates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in output.Replace("\r\n", "\n").Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = record.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2 || !DateTime.TryParse(lines[0].Trim(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var date)) continue;
            foreach (var path in lines.Skip(1))
            {
                var normalized = path.Trim();
                if (normalized.EndsWith("/workbench.json", StringComparison.OrdinalIgnoreCase))
                    dates[normalized] = DateTime.SpecifyKind(date, DateTimeKind.Utc);
            }
        }
        return dates;
    }

    /// <summary>
    /// Author dates (UTC, newest first) of up to <paramref name="maxCommits"/>
    /// non-merge commits that touched any of <paramref name="repoRelPaths"/>.
    /// Backs the wiki Pulse drift-grading heuristic (PULSE-1): how many code
    /// commits have landed under the code roots since a knowledge page was last
    /// refreshed. A single <c>git log</c> spawn that reads only the author date
    /// (no diff / name walk) so it stays cheap even with the cap. Returns an
    /// empty list when the repo or paths can't be resolved, mirroring the other
    /// read-only git lookups on this service.
    /// </summary>
    public List<DateTime> GetCommitAuthorDatesUnderPaths(
        string repoRoot, IReadOnlyCollection<string> repoRelPaths, int maxCommits = 500)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || repoRelPaths == null || repoRelPaths.Count == 0) return [];
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return [];
        if (maxCommits <= 0) maxCommits = 500;

        var args = new List<string> { "log", "--no-merges", $"--max-count={maxCommits}", "--pretty=format:%aI", "--" };
        foreach (var p in repoRelPaths)
            if (!string.IsNullOrWhiteSpace(p)) args.Add(p.Replace('\\', '/'));
        if (args[^1] == "--") return []; // no usable pathspec survived

        var (output, _, code) = RunGitArgs(root, args.ToArray());
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return [];

        var list = new List<DateTime>();
        foreach (var line in output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (DateTime.TryParse(line.Trim(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var ts))
                list.Add(DateTime.SpecifyKind(ts, DateTimeKind.Utc));
        }
        return list;
    }

    /// <summary>
    /// Parses <c>git log --name-only --pretty=format:&lt;RS&gt;%H&lt;US&gt;...</c>
    /// output (see <see cref="GetRecentEditsUnderPath"/>) into per-file
    /// most-recent-commit records. Split out for unit testing.
    /// </summary>
    internal static List<GitRecentFileEdit> ParseRecentEdits(string output, int limit)
    {
        const char RS = '\x1e';
        const char US = '\x1f';
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<GitRecentFileEdit>();
        var raw = output.Replace("\r\n", "\n");
        foreach (var record in raw.Split(RS, StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = record.Split('\n');
            if (lines.Length == 0) continue;
            var header = lines[0];
            var parts = header.Split(US);
            if (parts.Length < 5) continue;
            if (!DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var ts))
                continue;
            var when = DateTime.SpecifyKind(ts, DateTimeKind.Utc);
            for (var i = 1; i < lines.Length; i++)
            {
                var path = lines[i].Trim();
                if (string.IsNullOrEmpty(path)) continue;
                if (!seen.Add(path)) continue;
                list.Add(new GitRecentFileEdit(
                    RepoRelPath: path,
                    Sha: parts[0],
                    ShortSha: parts[1],
                    AuthorDateUtc: when,
                    Author: parts[3],
                    Subject: parts[4]));
                if (list.Count >= limit) return list;
            }
        }
        return list;
    }

    /// <summary>
    /// Parses <c>git log --shortstat --pretty=format:%H&lt;US&gt;...</c> output
    /// into <see cref="GitCommitInfo"/> records. Records are newline-separated;
    /// when --shortstat is on each record is followed by a blank line then the
    /// " N files changed, +X / -Y" summary. Fields inside a record use the
    /// Unit Separator (0x1F).
    /// </summary>
    private static List<GitCommitInfo> ParseLogBlocks(string output)
    {
        const char US = '';
        var list = new List<GitCommitInfo>();
        var raw = output.Replace("\r\n", "\n");
        var blocks = raw.Split("\n\n", StringSplitOptions.None);
        foreach (var block in blocks)
        {
            if (string.IsNullOrWhiteSpace(block)) continue;
            var blockLines = block.Split('\n');
            string? recordLine = null;
            string? shortstatLine = null;
            foreach (var l in blockLines)
            {
                if (string.IsNullOrWhiteSpace(l)) continue;
                if (recordLine == null) recordLine = l;
                else { shortstatLine = l.Trim(); break; }
            }
            if (recordLine == null) continue;
            var parts = recordLine.Split(US);
            if (parts.Length < 5) continue;
            if (!DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var ts))
                continue;
            var (files, added, removed) = ParseShortstat(shortstatLine);
            list.Add(new GitCommitInfo(
                Sha: parts[0],
                ShortSha: parts[1],
                AuthorDateUtc: DateTime.SpecifyKind(ts, DateTimeKind.Utc),
                Author: parts[3],
                Subject: parts[4],
                FilesChanged: files,
                Added: added,
                Removed: removed));
        }
        return list;
    }

    /// <summary>
    /// Best-effort model/agent attribution for the most recent commit that
    /// touched <paramref name="repoRelPath"/>, read from the commit's
    /// <c>Co-authored-by</c> trailer (managed runs stamp the model there). The
    /// address is stripped so the wiki provenance line shows just the model
    /// name. Returns null for a hand-authored commit with no such trailer.
    /// </summary>
    public string? GetLatestModelForPath(string repoRoot, string repoRelPath, string? atRef = null)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(repoRelPath)) return null;
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return null;

        var args = new List<string> {
            "log", "--no-merges", "--max-count=1",
            "--pretty=format:%(trailers:key=Co-authored-by,valueonly,separator=%x1f)"
        };
        if (!string.IsNullOrWhiteSpace(atRef)) args.Add(atRef);
        args.Add("--");
        args.Add(repoRelPath.Replace('\\', '/'));
        var (output, _, code) = RunGitArgs(root, args.ToArray());
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return null;
        // AGT-4784: the project's human co-author is a person, not the model.
        return ParseModelTrailer(output, CommitCoAuthorFor(root)?.Email);
    }

    /// <summary>
    /// Extracts a display model name from a <c>Co-authored-by</c> trailer
    /// value-list ("Name &lt;email&gt;", possibly several, US-separated). Takes
    /// the first non-empty entry and strips the address. An entry with
    /// <paramref name="humanCoAuthorEmail"/> is skipped. Split out for tests.
    /// </summary>
    internal static string? ParseModelTrailer(string trailerOutput, string? humanCoAuthorEmail = null)
    {
        if (string.IsNullOrWhiteSpace(trailerOutput)) return null;
        var first = trailerOutput
            .Replace("\r", "")
            .Split('\n', '\x1f')
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)
                && (humanCoAuthorEmail is null
                    || !s.Contains($"<{humanCoAuthorEmail}>", StringComparison.OrdinalIgnoreCase)));
        if (string.IsNullOrWhiteSpace(first)) return null;
        var lt = first.IndexOf('<');
        var name = (lt > 0 ? first[..lt] : first).Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    // -------- Wiki file operations (content at a revision + commit-backed CRUD) --------

    /// <summary>
    /// Reads a file's content as it existed at <paramref name="sha"/> via
    /// <c>git show &lt;sha&gt;:&lt;path&gt;</c>. Backs the wiki "view old revision"
    /// action. The SHA is validated through <see cref="IsLikelyShaOrRef"/> first
    /// so a crafted ref can't smuggle shell-meaningful input; the path is
    /// forward-slashed for git's object syntax. Returns null when the repo, sha,
    /// or path can't be resolved.
    /// </summary>
    public string? GetFileAtCommit(string repoRoot, string sha, string repoRelPath)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(repoRelPath)) return null;
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha)) return null;
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return null;

        var (output, _, code) = RunGitArgs(root, "show", $"{sha}:{repoRelPath.Replace('\\', '/')}");
        return code == 0 ? output : null;
    }

    /// <summary>
    /// True when <paramref name="repoRelPath"/> names a tracked file at
    /// <paramref name="sha"/>; false when it does not or cannot be read. Uses
    /// <c>git cat-file -e</c>, so a large file is never loaded.
    /// </summary>
    public bool FileExistsAtCommit(string repoRoot, string sha, string repoRelPath)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(repoRelPath)) return false;
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha) || sha.StartsWith('-')) return false;
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return false;

        var (_, _, code) = RunGitArgs(root, "cat-file", "-e", $"{sha}:{repoRelPath.Replace('\\', '/')}");
        return code == 0;
    }

    /// <summary>
    /// BD-1: the commits reachable from <paramref name="tip"/> but not from
    /// <paramref name="exclusiveBase"/>, newest first and at most
    /// <paramref name="maxCount"/>. A release uses them to find the cards it
    /// adds. Empty when a revision is invalid or unknown.
    /// </summary>
    public IReadOnlyList<string> ListRevisions(string repoRoot, string tip, string? exclusiveBase, int maxCount)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(tip) || !IsLikelyShaOrRef(tip)
            || tip.StartsWith('-')) return [];
        if (exclusiveBase is not null && (!IsLikelyShaOrRef(exclusiveBase) || exclusiveBase.StartsWith('-'))) return [];
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return [];
        var arguments = new List<string> { "rev-list", $"--max-count={Math.Max(1, maxCount)}", tip };
        if (exclusiveBase is not null) arguments.Add("^" + exclusiveBase);
        arguments.Add(RevisionsOnly);
        var (output, _, code) = RunGitArgs(root, [.. arguments]);
        return code == 0
            ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
    }

    /// <summary>
    /// BD-2: commit, tree and message of each commit reachable from
    /// <paramref name="tip"/> but not from <paramref name="exclusiveBase"/>,
    /// newest first. The tree identifies the same content after a rebase or
    /// squash; the message keeps any card key the rewrite retained. Both
    /// revisions may be a SHA or a branch such as <c>origin/develop</c>.
    /// Empty when a revision is invalid or unknown.
    /// </summary>
    public IReadOnlyList<RevisionDetail> ListRevisionDetails(string repoRoot, string tip, string? exclusiveBase,
        int maxCount, bool includeMessages = true)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot) || !IsLikelyBranchName(tip)
            || exclusiveBase is not null && !IsLikelyBranchName(exclusiveBase)) return [];
        var format = includeMessages ? "--format=%H%x1f%T%x1f%B%x1e" : "--format=%H%x1f%T%x1e";
        var arguments = new List<string> { "log", $"--max-count={Math.Max(1, maxCount)}", format, tip };
        if (exclusiveBase is not null) arguments.Add("^" + exclusiveBase);
        arguments.Add(RevisionsOnly);
        var (output, _, code) = RunGitArgs(repoRoot, [.. arguments]);
        if (code != 0) return [];
        return output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Split('\x1f', 3))
            .Where(fields => fields.Length >= 2)
            .Select(fields => new RevisionDetail(fields[0], fields[1], fields.Length > 2 ? fields[2] : ""))
            .ToArray();
    }

    /// <summary>
    /// AGT-3879: commit, parents (first parent first) and message of each
    /// commit reachable from <paramref name="tip"/> but not from
    /// <paramref name="exclusiveBase"/>, newest first. The instance deploy view
    /// walks the first-parent chain of a deploy range with them. Empty when a
    /// revision is invalid or unknown.
    /// </summary>
    public IReadOnlyList<AgentStudio.Deploy.RangeCommit> ListRangeCommits(string repoRoot, string tip,
        string? exclusiveBase, int maxCount)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot) || !IsLikelyBranchName(tip)
            || exclusiveBase is not null && !IsLikelyBranchName(exclusiveBase)) return [];
        var arguments = new List<string> { "log", $"--max-count={Math.Max(1, maxCount)}", "--format=%H%x1f%P%x1f%B%x1e", tip };
        if (exclusiveBase is not null) arguments.Add("^" + exclusiveBase);
        arguments.Add(RevisionsOnly);
        var (output, _, code) = RunGitArgs(repoRoot, [.. arguments]);
        if (code != 0) return [];
        return output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Split('\x1f', 3))
            .Where(fields => fields.Length >= 2)
            .Select(fields => new AgentStudio.Deploy.RangeCommit(fields[0],
                fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), fields.Length > 2 ? fields[2] : ""))
            .ToArray();
    }

    /// <summary>
    /// BD-1: whether <paramref name="ancestor"/> is an ancestor of
    /// <paramref name="descendant"/>, or null when git cannot answer. Unlike
    /// <see cref="IsAncestor"/>, only exit code 1 of
    /// <c>merge-base --is-ancestor</c> reads as "not an ancestor"; an unknown
    /// commit, a git error, a timeout or an exhausted process budget is null,
    /// so a release order check can refuse instead of failing open.
    /// </summary>
    public bool? TryIsAncestor(string repoRoot, string ancestor, string descendant)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return null;
        if (!IsLikelyBranchName(ancestor) || !IsLikelyBranchName(descendant)) return null;
        var (_, _, code) = RunGitArgs(repoRoot, "merge-base", "--is-ancestor", ancestor, descendant);
        return code switch { 0 => true, 1 => false, _ => null };
    }

    /// <summary>
    /// BD-1: repository-relative paths of the files (blobs) directly inside
    /// <paramref name="directory"/> at <paramref name="sha"/>. A release reads
    /// its environment declarations this way, at the release commit. The
    /// listing is NUL-separated, so git neither quotes nor escapes a path.
    /// Empty when the directory does not exist there; null when the commit
    /// cannot be read.
    /// </summary>
    public IReadOnlyList<string>? ListFilesAtCommit(string repoRoot, string sha, string directory)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha)
            || sha.StartsWith('-') || string.IsNullOrWhiteSpace(directory)) return null;
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return null;
        var (output, _, code) = RunGitArgs(root, "ls-tree", "-z", sha, RevisionsOnly,
            directory.Replace('\\', '/').TrimEnd('/') + "/");
        if (code != 0) return null;
        // Each entry is "<mode> <type> <object>\t<path>".
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Split('\t', 2))
            .Where(parts => parts.Length == 2 && parts[0].Split(' ') is [_, "blob", _])
            .Select(parts => parts[1])
            .ToArray();
    }

    /// <summary>
    /// Writes the uncompressed <c>git archive</c> of a full commit SHA to
    /// <paramref name="outputFile"/>, limited to <paramref name="path"/> when
    /// given. An integration release packs the gated tree this way. False when
    /// git cannot read the commit or the path.
    /// </summary>
    public bool ArchiveCommit(string repoRoot, string sha, string? path, string outputFile)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z")
            || path is not null && !Regex.IsMatch(path,
                AgentStudio.TaskServer.Contracts.ProjectDeploymentVocabulary.ArtifactPathPattern)) return false;
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return false;
        string[] args = path is null or "."
            ? ["archive", "--format=tar", "-o", outputFile, sha]
            : ["archive", "--format=tar", "-o", outputFile, sha, path];
        var (_, _, code) = RunGitArgs(root, args);
        return code == 0 && File.Exists(outputFile);
    }

    /// <summary>
    /// Reads one tracked file from the first parent of a validated commit. The
    /// Dossier maintenance gate uses this as the immutable baseline for proving
    /// that a delivery only appended inside its bounded implementation log.
    /// </summary>
    public string? GetFileAtParentOfCommit(string repoRoot, string sha, string repoRelPath)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(repoRelPath)) return null;
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha)) return null;
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!Directory.Exists(root)) return null;

        var (output, _, code) = RunGitArgs(
            root,
            "show",
            $"{sha}^:{repoRelPath.Replace('\\', '/')}");
        return code == 0 ? output : null;
    }

    // ---- HEAD-cached wiki git reads (AGT-2013) ----
    //
    // The wiki dashboard + per-doc panels re-ask for the same recent-edits walk
    // and file history on every navigation. These wrap the raw reads above in the
    // HEAD-keyed memo so a warm (HEAD-unchanged) request serves them from memory
    // with at most one `rev-parse HEAD` spawn instead of a fresh multi-hundred-ms
    // `git log`. See <see cref="MemoizeByHead{T}"/>.

    private const char CacheKeySep = '';

    /// <summary>
    /// The per-doc git provenance the wiki history panel needs: the file's commit
    /// history (newest first) and the model that last touched it. Both raw reads
    /// are folded into one HEAD-keyed memo entry so a warm history open costs zero
    /// git spawns beyond the shared HEAD probe, instead of the two `git log`
    /// spawns (history + trailer) it used to make on every open.
    /// </summary>
    public WikiDocGitInfo GetWikiDocGitInfoCached(string repoRoot, string repoRelPath, int limit = 50, string? atCommit = null)
    {
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        var key = string.Join(CacheKeySep, "wiki-hist", root, repoRelPath, limit, atCommit ?? "HEAD");
        if (!string.IsNullOrWhiteSpace(atCommit) && LooksLikeImmutableSha(atCommit))
        {
            if (_cache.TryGetShaRange<WikiDocGitInfo>(key, out var fixedHit)) return fixedHit;
            var fixedValue = new WikiDocGitInfo(
                GetFileHistory(root, repoRelPath, limit, atCommit),
                GetLatestModelForPath(root, repoRelPath, atCommit));
            _cache.StoreShaRange(key, fixedValue);
            return fixedValue;
        }
        return MemoizeByHead(root, key, () => new WikiDocGitInfo(
            GetFileHistory(root, repoRelPath, limit),
            GetLatestModelForPath(root, repoRelPath)));
    }

    /// <summary>
    /// HEAD-independent cached <see cref="GetFileAtCommit"/>: a file's bytes at a
    /// concrete commit are content-addressed and never change, so the result is
    /// cached permanently (bounded LRU, reusing the SHA-range cache) keyed by
    /// (root, sha, path). Only caches when <paramref name="sha"/> is an immutable
    /// object name (hex), never a symbolic ref like a branch that could move.
    /// </summary>
    public string? GetFileAtCommitCached(string repoRoot, string sha, string repoRelPath)
    {
        if (string.IsNullOrWhiteSpace(sha) || !IsLikelyShaOrRef(sha)) return null;
        var root = ResolveGitToplevel(repoRoot) ?? repoRoot;
        if (!LooksLikeImmutableSha(sha))
            return GetFileAtCommit(root, sha, repoRelPath);

        var key = string.Join(CacheKeySep, "wiki-rev", root, sha, repoRelPath.Replace('\\', '/'));
        if (_cache.TryGetShaRange<string>(key, out var cached)) return cached;
        var content = GetFileAtCommit(root, sha, repoRelPath);
        if (content != null) _cache.StoreShaRange(key, content);
        return content;
    }

    /// <summary>
    /// True when <paramref name="sha"/> is a plain hex object name (a concrete,
    /// immutable commit id), as opposed to a symbolic ref such as a branch or tag
    /// whose target can move. Used to gate permanent caching of content-addressed
    /// reads: an immutable sha is safe to cache forever; a movable ref is not.
    /// </summary>
    private static bool LooksLikeImmutableSha(string sha)
    {
        if (sha.Length is < 7 or > 40) return false;
        foreach (var c in sha)
        {
            var isHex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex) return false;
        }
        return true;
    }

    internal static (int Files, int Added, int Removed) ParseShortstat(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return (0, 0, 0);
        // Examples:
        //   1 file changed, 4 insertions(+)
        //   2 files changed, 12 insertions(+), 3 deletions(-)
        //   1 file changed, 1 deletion(-)
        int files = 0, added = 0, removed = 0;
        var m1 = System.Text.RegularExpressions.Regex.Match(line, @"(\d+)\s+files?\s+changed");
        if (m1.Success) int.TryParse(m1.Groups[1].Value, out files);
        var m2 = System.Text.RegularExpressions.Regex.Match(line, @"(\d+)\s+insertions?\(\+\)");
        if (m2.Success) int.TryParse(m2.Groups[1].Value, out added);
        var m3 = System.Text.RegularExpressions.Regex.Match(line, @"(\d+)\s+deletions?\(-\)");
        if (m3.Success) int.TryParse(m3.Groups[1].Value, out removed);
        return (files, added, removed);
    }
}
