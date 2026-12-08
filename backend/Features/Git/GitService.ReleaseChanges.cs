namespace AgentStudio.Git;

/// <summary>One path of a two-commit diff: <c>A</c>, <c>M</c>, <c>D</c> or <c>R</c> with the old path of a rename.</summary>
public sealed record GitPathChange(string Status, string Path, string? OldPath = null);

public partial class GitService
{
    /// <summary>A full or abbreviated commit id; an instance release may record a short one.</summary>
    private static readonly System.Text.RegularExpressions.Regex CommitId =
        new("^[0-9a-fA-F]{7,64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Paths that differ between two release commits under <paramref name="pathspecs"/>
    /// (AGT-4788), renames detected. A tree diff, so it answers the same for
    /// any two commits whether or not one is an ancestor of the other. Returns
    /// null when a commit is unknown or git fails.
    /// </summary>
    public IReadOnlyList<GitPathChange>? ChangedPathsBetween(string repoRoot, string fromSha, string toSha,
        IReadOnlyList<string> pathspecs)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            || !CommitId.IsMatch(fromSha) || !CommitId.IsMatch(toSha)) return null;
        var arguments = new List<string> { "diff", "--name-status", "-M", "-z", "--no-ext-diff", fromSha, toSha, RevisionsOnly };
        arguments.AddRange(pathspecs);
        var (output, _, code) = RunGitArgs(repoRoot, [.. arguments]);
        return code == 0 ? ParseNameStatus(output) : null;
    }

    /// <summary>Parses <c>git diff --name-status -z</c>: a status field, then one path, or two for a rename or copy.</summary>
    internal static IReadOnlyList<GitPathChange> ParseNameStatus(string output)
    {
        var fields = output.Split('\0');
        var changes = new List<GitPathChange>();
        for (var index = 0; index < fields.Length; index++)
        {
            var status = fields[index].Trim();
            if (status.Length == 0) continue;
            var kind = status[0];
            if (kind is 'R' or 'C')
            {
                if (index + 2 >= fields.Length) break;
                var oldPath = fields[++index];
                var newPath = fields[++index];
                changes.Add(kind == 'R' ? new GitPathChange("R", newPath, oldPath) : new GitPathChange("A", newPath));
                continue;
            }
            if (index + 1 >= fields.Length) break;
            var path = fields[++index];
            changes.Add(new GitPathChange(kind switch { 'A' => "A", 'D' => "D", _ => "M" }, path));
        }
        return changes;
    }
}
