namespace AgentStudio.Git;

/// <summary>One commit of a path-history log and the paths it changed.</summary>
public sealed record PathChangeCommit(string Sha, DateTime AtUtc, IReadOnlyList<string> Paths);

/// <summary>
/// The product version a commit carries (AGT-4785): the <c>VERSION</c> file at
/// the commit and the nearest <c>v*</c> tag it contains, with the commit count
/// after that tag. Null fields mean the repository has no such fact.
/// </summary>
public sealed record ProductVersionFacts(string? Version, string? Tag, int? CommitsAfterTag);

public sealed partial class GitService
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
}
