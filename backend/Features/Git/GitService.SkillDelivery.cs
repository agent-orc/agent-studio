namespace AgentStudio.Git;

public partial class GitService
{
    /// <summary>
    /// Paths the run itself changed. A tracked path counts only when it differs
    /// from the run base and from every integration commit the worktree took in,
    /// so files of other cards stay out. Uses the known tracking ref; no fetch.
    /// </summary>
    internal IReadOnlyList<string> ReadSkillDeliveryPaths(string root, string baseSha, string integrationBranch)
    {
        if (!IsLikelyBranchName(baseSha)) throw new InvalidDataException("Invalid skill delivery base.");
        var changed = SkillDeliveryDiff(root, baseSha);
        foreach (var commit in IntegratedCommits(root, integrationBranch))
            changed.IntersectWith(SkillDeliveryDiff(root, commit));
        var (untracked, _, code) = RunGitArgs(root, "ls-files", "--others", "--exclude-standard", "-z");
        if (code != 0) throw new IOException("Could not read the skill delivery diff.");
        return changed.Concat(untracked.Split('\0', StringSplitOptions.RemoveEmptyEntries)).ToArray();
    }

    private HashSet<string> SkillDeliveryDiff(string root, string commit)
    {
        var (changed, _, code) = RunGitArgs(root, "diff", "--name-only", "--no-renames", "-z", commit, "--");
        if (code != 0) throw new IOException("Could not read the skill delivery diff.");
        return changed.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    private IReadOnlyList<string> IntegratedCommits(string root, string integrationBranch)
    {
        if (!IsLikelyBranchName(integrationBranch)) return [];
        var tracking = FindSha(root, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{integrationBranch}^{{commit}}");
        if (tracking is null) return [];
        var mergeBase = FindSha(root, "merge-base", "HEAD", tracking);
        if (mergeBase is null) return [];
        // An open merge leaves HEAD, and so the merge base, on the old commit.
        var mergeHead = FindSha(root, "rev-parse", "--verify", "--quiet", "MERGE_HEAD");
        if (mergeHead is null) return [mergeBase];
        var (_, _, contained) = RunGitArgs(root, "merge-base", "--is-ancestor", mergeHead, tracking);
        return contained switch
        {
            0 => [mergeBase, mergeHead],
            1 => [mergeBase],
            _ => throw new IOException("Could not read the skill delivery diff."),
        };
    }

    /// <summary>The commit Git prints, or null when it answers with exit code 1 that there is none.</summary>
    private string? FindSha(string root, params string[] args)
    {
        var (output, _, code) = RunGitArgs(root, args);
        return code switch
        {
            0 => output.Trim(),
            1 => null,
            _ => throw new IOException("Could not read the skill delivery diff."),
        };
    }
}
