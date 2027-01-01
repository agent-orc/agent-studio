namespace AgentStudio.Git;

internal sealed partial class GitRepositoryReader
{
    /// <summary>
    /// True when the local branch <paramref name="branch"/> exists in
    /// <paramref name="repoRoot"/>. ADR-0052: the parallel runner uses this to
    /// decide whether a task already has a <c>task/&lt;id&gt;</c> branch from an
    /// earlier run (which must be REUSED on resume/reissue, not re-cut).
    /// </summary>
    public bool BranchExists(string repoRoot, string branch)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return false;
        if (!IsLikelyBranchName(branch)) return false;
        var full = $"refs/heads/{branch}";
        var answer = GitRefFiles.TryResolve(repoRoot, full, out _);
        if (answer != GitRefFileAnswer.Unknown) return answer == GitRefFileAnswer.Found;
        var (_, _, code) = RunGitArgs(repoRoot, "rev-parse", "--verify", "--quiet", full);
        return code == 0;
    }

    /// <summary>
    /// Resolves the branch that task worktrees should branch from and merge back
    /// into. The configured project branch wins when it exists; otherwise the
    /// repository's default branch is used so main-only repositories do not fail
    /// with "invalid reference: develop".
    /// </summary>
    public string ResolveIntegrationBranch(string repoRoot, string? configuredBranch)
    {
        var configured = string.IsNullOrWhiteSpace(configuredBranch)
            ? string.Empty
            : configuredBranch.Trim();

        if (!string.IsNullOrWhiteSpace(configured)
            && (BranchExists(repoRoot, configured) || RemoteBranchExists(repoRoot, configured)))
            return configured;

        var fallback = ResolveRepositoryDefaultBranch(repoRoot);
        if (!string.IsNullOrWhiteSpace(fallback) && BranchExists(repoRoot, fallback))
        {
            _logger.LogInformation(
                "Integration branch {ConfiguredBranch} does not exist at {RepoRoot}; using repository default branch {FallbackBranch}.",
                configured,
                repoRoot,
                fallback);
            return fallback;
        }

        return configured;
    }

    /// <summary>
    /// Resolves the integration revision for read-only projections. Unlike
    /// worktree mutation paths, these readers can consume a remote-tracking ref
    /// when a clone has no corresponding local branch yet.
    /// </summary>
    internal string ResolveIntegrationReadRef(string repoRoot, string? configuredBranch)
    {
        var configured = string.IsNullOrWhiteSpace(configuredBranch)
            ? string.Empty
            : configuredBranch.Trim();

        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (BranchExists(repoRoot, configured)) return configured;
            if (RemoteBranchExists(repoRoot, configured)) return "origin/" + configured;
        }

        var fallback = ResolveRepositoryDefaultBranch(repoRoot);
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            if (BranchExists(repoRoot, fallback)) return fallback;
            if (RemoteBranchExists(repoRoot, fallback)) return "origin/" + fallback;
        }

        return configured;
    }

    /// <summary>
    /// Resolves the remote-tracking ref for an integration/release branch.
    /// Queue and promotion projections deliberately do not fall back to a local
    /// branch: a local integration commit is still waiting until the publisher
    /// has made it visible on <c>origin</c>.
    /// </summary>
    public string ResolveOriginReadRef(string branch)
    {
        var candidate = string.IsNullOrWhiteSpace(branch) ? "develop" : branch.Trim();
        return candidate.StartsWith("origin/", StringComparison.Ordinal)
            ? candidate
            : "origin/" + candidate;
    }

    /// <summary>
    /// True when <c>refs/remotes/origin/&lt;branch&gt;</c> exists. Internal
    /// because the integration projection needs to tell "this repository has no
    /// origin mirror of the branch" apart from "the mirror exists and simply does
    /// not contain the delivery yet" (AGT-2849).
    /// </summary>
    internal bool RemoteBranchExists(string repoRoot, string branch)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return false;
        if (!IsLikelyBranchName(branch)) return false;
        var full = $"refs/remotes/origin/{branch}";
        var answer = GitRefFiles.TryResolve(repoRoot, full, out _);
        if (answer != GitRefFileAnswer.Unknown) return answer == GitRefFileAnswer.Found;
        var (_, _, code) = RunGitArgs(
            repoRoot,
            "rev-parse",
            "--verify",
            "--quiet",
            full);
        return code == 0;
    }

    private string? ResolveRepositoryDefaultBranch(string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            return null;

        var (remoteHead, _, remoteHeadCode) = RunGitArgs(repoRoot, "symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD");
        if (remoteHeadCode == 0 && !string.IsNullOrWhiteSpace(remoteHead))
        {
            var branch = remoteHead.Trim();
            const string originPrefix = "origin/";
            if (branch.StartsWith(originPrefix, StringComparison.Ordinal))
                branch = branch[originPrefix.Length..];
            if (IsLikelyBranchName(branch))
                return branch;
        }

        var (head, _, headCode) = RunGitArgs(repoRoot, "symbolic-ref", "--quiet", "--short", "HEAD");
        if (headCode == 0)
        {
            var branch = head.Trim();
            if (IsLikelyBranchName(branch))
                return branch;
        }

        return null;
    }

    /// <summary>
    /// The filesystem path of the worktree that currently has
    /// <paramref name="branch"/> checked out, or null when the branch is not
    /// checked out in any registered worktree. Parses
    /// <c>git worktree list --porcelain</c>. Used by the parallel runner to find
    /// (and reuse) a live task worktree on resume.
    /// </summary>
    public string? WorktreePathForBranch(string repoRoot, string branch)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return null;
        if (!IsLikelyBranchName(branch)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "worktree", "list", "--porcelain");
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return null;

        var wanted = $"refs/heads/{branch}";
        string? currentPath = null;
        foreach (var raw in output.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
                currentPath = line.Substring("worktree ".Length).Trim();
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                var refName = line.Substring("branch ".Length).Trim();
                if (string.Equals(refName, wanted, StringComparison.Ordinal) && currentPath != null)
                {
                    // git emits forward-slash paths even on Windows; normalize to
                    // the platform separator so callers can compare/round-trip it.
                    try { return Path.GetFullPath(currentPath); } catch { return currentPath; }
                }
            }
            else if (line.Length == 0)
                currentPath = null;
        }
        return null;
    }
}
