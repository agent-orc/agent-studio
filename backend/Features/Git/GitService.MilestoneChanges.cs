namespace AgentStudio.Git;

/// <summary>One file of a two-commit <c>git diff --numstat</c>; a binary file reports null line counts.</summary>
public sealed record GitFileLineChange(string Path, int? Added, int? Removed);

public partial class GitService
{
    /// <summary>
    /// The full commit id of <paramref name="commit"/> in <paramref name="repoRoot"/>,
    /// or null when it is not a commit id or not a commit there (AGT-5024).
    /// </summary>
    public string? ResolveCommitId(string repoRoot, string commit)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot) || !CommitId.IsMatch(commit ?? ""))
            return null;
        var (output, _, code) = RunGitArgs(repoRoot, "rev-parse", "--verify", "--quiet", commit + "^{commit}");
        var resolved = output.Trim();
        return code == 0 && CommitId.IsMatch(resolved) ? resolved.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Lines added and removed per file between two commits (AGT-5024), a tree
    /// diff with renames detected, so it answers for any two commits. Returns
    /// null when a commit is unknown or git fails.
    /// </summary>
    public IReadOnlyList<GitFileLineChange>? LineChangesBetween(string repoRoot, string fromSha, string toSha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            || !CommitId.IsMatch(fromSha) || !CommitId.IsMatch(toSha)) return null;
        var (output, _, code) = RunGitArgs(repoRoot, "diff", "--numstat", "-M", "-z", "--no-ext-diff", fromSha, toSha, RevisionsOnly);
        return code == 0 ? ParseNumstat(output) : null;
    }

    /// <summary>
    /// Parses <c>git diff --numstat -z</c>: <c>added TAB removed TAB path NUL</c>, or for a
    /// rename <c>added TAB removed TAB NUL old NUL new NUL</c>; binary files show <c>-</c>.
    /// </summary>
    internal static IReadOnlyList<GitFileLineChange> ParseNumstat(string output)
    {
        var fields = output.Split('\0');
        var changes = new List<GitFileLineChange>();
        for (var index = 0; index < fields.Length; index++)
        {
            var parts = fields[index].TrimStart('\n', '\r').Split('\t', 3);
            if (parts.Length < 3) continue;
            var path = parts[2];
            if (path.Length == 0)
            {
                if (index + 2 >= fields.Length) break;
                index++;
                path = fields[++index];
            }
            changes.Add(new GitFileLineChange(path, Count(parts[0]), Count(parts[1])));
        }
        return changes;

        static int? Count(string value) => int.TryParse(value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var count) ? count : null;
    }
}
