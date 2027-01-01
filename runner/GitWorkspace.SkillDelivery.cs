namespace AgentRunner;

public sealed partial class GitWorkspace
{
    /// <summary>
    /// Paths the run itself changed. A tracked path counts only when it differs
    /// from the run base and from every integration commit the worktree took in,
    /// so files of other cards stay out. Uses the known tracking ref; no fetch.
    /// </summary>
    internal async Task<IReadOnlyList<string>> ReadSkillDeliveryPathsAsync(string baseSha, CancellationToken ct)
    {
        var changed = await ChangedPathsAsync(baseSha, ct);
        foreach (var commit in await IntegratedCommitsAsync(ct))
            changed.IntersectWith(await ChangedPathsAsync(commit, ct));
        var untracked = await Git(["ls-files", "--others", "--exclude-standard", "-z"], RepoPath, ct);
        return changed.Concat(SplitPaths(untracked)).ToArray();
    }

    private async Task<HashSet<string>> ChangedPathsAsync(string commit, CancellationToken ct)
    {
        var diff = await Git(["diff", "--name-only", "--no-renames", "-z", commit, "--"], RepoPath, ct);
        return SplitPaths(diff).ToHashSet(StringComparer.Ordinal);
    }

    // The process runner ends captured output with a newline, which is not a path.
    private static string[] SplitPaths(ProcessResult result)
        => result.StdOut.TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private async Task<IReadOnlyList<string>> IntegratedCommitsAsync(CancellationToken ct)
    {
        var tracking = await FindShaAsync(
            ["rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{ToBranchName(IntegrationBranchRef)}^{{commit}}"], ct);
        if (tracking is null) return [];
        var mergeBase = await FindShaAsync(["merge-base", "HEAD", tracking], ct);
        if (mergeBase is null) return [];
        // An open merge leaves HEAD, and so the merge base, on the old commit.
        var mergeHead = await FindShaAsync(["rev-parse", "--verify", "--quiet", "MERGE_HEAD"], ct);
        return mergeHead is not null && await IsAncestorAsync(mergeHead, tracking, ct)
            ? [mergeBase, mergeHead]
            : [mergeBase];
    }

    /// <summary>The commit Git prints, or null when it answers with exit code 1 that there is none.</summary>
    private async Task<string?> FindShaAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var result = await ProjectGitAsync(args, RepoPath, ct);
        if (result.Success) return result.StdOut.Trim();
        if (result.ExitCode == 1) return null;
        throw new InvalidOperationException(
            $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr.Trim()}");
    }
}
