namespace AgentStudio.Git;

public partial class GitService
{
    internal bool IsOnFirstParentLine(string root, string sha, string tip)
    {
        if (string.Equals(sha, tip, StringComparison.OrdinalIgnoreCase)) return true;
        var parent = GetFirstParent(root, sha);
        return parent is not null && GetFirstParentRange(root, parent, tip)?
            .Any(commit => string.Equals(commit.Sha, sha, StringComparison.OrdinalIgnoreCase)) == true;
    }

    // Compare paths, old and new object IDs, and file modes, including
    // deletions and binary changes. Patch IDs can ignore significant differences.
    internal string? ReadExactTreeDelta(string root, string before, string after)
    {
        if (!ReviewSubjectStore.IsValidResultSha(before) || !ReviewSubjectStore.IsValidResultSha(after))
            return null;
        // Git's quoted format escapes non-ASCII path bytes before stdout is decoded.
        var (delta, _, code) = RunGitArgs(root, "-c", "core.quotePath=true", "diff-tree",
            "--no-commit-id", "--raw", "--no-abbrev", "--no-renames", "-r", before, after, "--");
        return code == 0 ? delta : null;
    }
}
