namespace AgentStudio.Git;

internal sealed partial class GitRepositoryReader
{
    /// <summary>
    /// AGT-4785: every non-merge commit reachable from <paramref name="tip"/>
    /// but not from <paramref name="exclusiveBase"/>, newest first, with the
    /// paths it changed. One Git process answers the path history of the
    /// whole repository, so product-state reads never ask Git per row. Null
    /// when a revision is invalid or Git cannot read the range.
    /// </summary>
    public IReadOnlyList<PathChangeCommit>? ListPathChanges(string repoRoot, string tip, string? exclusiveBase)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot) || !IsLikelyBranchName(tip)
            || exclusiveBase is not null && !IsLikelyBranchName(exclusiveBase)) return null;
        var arguments = new List<string>
        {
            "-c", "core.quotePath=false", "log", "--no-renames", "--name-only", "--format=%x1e%H%x1f%ct", tip,
        };
        if (exclusiveBase is not null) arguments.Add("^" + exclusiveBase);
        arguments.Add(RevisionsOnly);
        var (output, _, code) = RunGitArgs(repoRoot, [.. arguments]);
        if (code != 0) return null;
        var commits = new List<PathChangeCommit>();
        foreach (var entry in output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = entry.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length == 0) continue;
            var header = lines[0].Split('\x1f');
            if (header.Length < 2 || !long.TryParse(header[1], out var seconds)) continue;
            commits.Add(new PathChangeCommit(header[0], DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime,
                lines.Skip(1).ToArray()));
        }
        return commits;
    }

    /// <summary>
    /// AGT-4785: <c>VERSION</c> at <paramref name="sha"/> and
    /// <c>git describe --tags --match v[0-9]* --long</c>. Null when the commit
    /// cannot be read.
    /// </summary>
    public ProductVersionFacts? ReadProductVersion(string repoRoot, string sha)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot) || !IsLikelyShaOrRef(sha)
            || sha.StartsWith('-')) return null;
        var (_, _, exists) = RunGitArgs(repoRoot, "cat-file", "-e", sha + "^{commit}");
        if (exists != 0) return null;
        var version = GetFileAtCommitCached(repoRoot, sha, "VERSION")?.Trim();
        var (described, _, code) = RunGitArgs(repoRoot, "describe", "--tags", "--match", "v[0-9]*", "--long", sha);
        string? tag = null;
        int? after = null;
        if (code == 0)
        {
            // v0.9.5-123-gabcdef0: the tag itself may contain dashes.
            var parts = described.Trim().Split('-');
            if (parts.Length >= 3 && int.TryParse(parts[^2], out var count))
            {
                tag = string.Join('-', parts[..^2]);
                after = count;
            }
        }
        return new ProductVersionFacts(string.IsNullOrWhiteSpace(version) ? null : version, tag, after);
    }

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
