using System.Text.RegularExpressions;

namespace AgentStudio.Git;

internal sealed partial class GitRepositoryReader
{
    /// <summary>
    /// The set of commit SHAs reachable from <paramref name="tipRef"/> but not
    /// from <paramref name="baseSha"/> (<c>git rev-list base..tip</c>), as full
    /// SHAs. ONE git call regardless of how many commits are in the range - the
    /// batch replacement for calling <c>merge-base --is-ancestor</c> once per
    /// commit when classifying a task branch's merge-set (AGT-2007). Empty on
    /// any failure or when the ref does not exist, matching the conservative
    /// "unknown -> not contained" behaviour of the per-commit checks it
    /// replaces.
    /// </summary>
    public HashSet<string> GetReachableShaSet(string repoRoot, string baseSha, string tipRef)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return set;
        if (!IsLikelyShaOrRef(baseSha) || !IsLikelyBranchName(tipRef)) return set;
        var (output, _, code) = RunGitArgs(repoRoot, "rev-list", $"{baseSha}..{tipRef}", RevisionsOnly);
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return set;
        foreach (var line in output.Split('\n'))
        {
            var sha = line.Trim();
            if (sha.Length > 0) set.Add(sha);
        }
        return set;
    }

    /// <summary>
    /// The full set of commit SHAs reachable from <paramref name="tipRef"/>
    /// (<c>git rev-list &lt;tip&gt;</c>) - i.e. every ancestor of the ref, tip
    /// included. ONE git call regardless of history length. Membership in this
    /// set is exactly "<c>sha</c> is an ancestor of (or equal to)
    /// <paramref name="tipRef"/>", so the board can answer "is this task's anchor
    /// in develop / main?" for MANY cards with an in-memory lookup instead of a
    /// <c>merge-base --is-ancestor</c> spawn per card - the O(repos) batch that
    /// keeps the board merge signal off the per-card spawn path (AGT-2046, same
    /// spirit as <see cref="GetReachableShaSet"/> / AGT-2007). Empty on any
    /// failure or when the ref does not exist, matching the conservative
    /// "unknown -&gt; not contained" behaviour elsewhere.
    /// </summary>
    public HashSet<string> GetAncestorShaSet(string repoRoot, string tipRef)
        => GetAncestorShaSet(repoRoot, (IReadOnlyCollection<string>)[tipRef]);

    /// <summary>
    /// Union of the commits reachable from several refs in one
    /// <c>git rev-list --ignore-missing</c> process. Missing local/origin mirrors
    /// do not discard the refs that do exist.
    /// </summary>
    public HashSet<string> GetAncestorShaSet(
        string repoRoot,
        IReadOnlyCollection<string> tipRefs)
    {
        TryGetAncestorShaSet(repoRoot, tipRefs, out var set);
        return set;
    }

    internal bool TryGetAncestorShaSet(
        string repoRoot,
        IReadOnlyCollection<string> tipRefs,
        out HashSet<string> set)
    {
        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return false;
        var refs = tipRefs
            .Where(IsLikelyBranchName)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (refs.Length == 0) return false;

        var args = new List<string> { "rev-list", "--ignore-missing" };
        args.AddRange(refs);
        args.Add(RevisionsOnly);
        var (output, _, code) = RunGitArgs(repoRoot, args.ToArray());
        if (code != 0) return false;
        if (string.IsNullOrWhiteSpace(output)) return true;
        foreach (var line in output.Split('\n'))
        {
            var sha = line.Trim();
            if (sha.Length > 0) set.Add(sha);
        }
        return true;
    }

    /// <summary>
    /// Commit parent graph reachable from all supplied refs in one git process.
    /// Consumers can derive ancestry and edge distance for many ref pairs in
    /// memory instead of spawning merge-base and rev-list once per card.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> GetCommitParentGraph(
        string repoRoot,
        IReadOnlyCollection<string> tipRefs)
    {
        var graph = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return graph;
        var refs = tipRefs.Where(IsLikelyBranchName).Distinct(StringComparer.Ordinal).ToArray();
        if (refs.Length == 0) return graph;
        var args = new List<string> { "rev-list", "--parents", "--ignore-missing" };
        args.AddRange(refs);
        args.Add(RevisionsOnly);
        var (output, _, code) = RunGitArgs(repoRoot, args.ToArray());
        if (code != 0) return graph;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0) graph[parts[0]] = parts.Skip(1).ToArray();
        }
        return graph;
    }

    /// <summary>
    /// All curated integration commits reachable from the supplied test-run
    /// revisions, grouped by task key. The committer timestamp is part of the
    /// result because a key alone is not revision identity: consumers must
    /// reject integrations older than the card's current attributed commit.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<GitIntegrationMerge>> GetIntegrationMergesByKey(
        string repoRoot,
        IReadOnlyCollection<string> tipRefs)
    {
        var map = new Dictionary<string, List<GitIntegrationMerge>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return
            new Dictionary<string, IReadOnlyList<GitIntegrationMerge>>(StringComparer.OrdinalIgnoreCase);
        var refs = tipRefs.Where(IsLikelyBranchName).Distinct(StringComparer.Ordinal).ToArray();
        if (refs.Length == 0) return
            new Dictionary<string, IReadOnlyList<GitIntegrationMerge>>(StringComparer.OrdinalIgnoreCase);

        var args = new List<string>
        {
            "log",
            "--no-color",
            "-E",
            "--grep=^merge(-recut)?\\(",
            "--format=%H%x1f%cI%x1f%s",
        };
        args.AddRange(refs);
        args.Add(RevisionsOnly);
        var (output, _, code) = RunGitArgs(repoRoot, args.ToArray());
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return
            new Dictionary<string, IReadOnlyList<GitIntegrationMerge>>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in output.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('\x1f', 3);
            if (parts.Length != 3) continue;
            var sha = parts[0].Trim();
            if (sha.Length == 0
                || !DateTime.TryParse(
                    parts[1],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal
                        | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var committedAtUtc)
                || ParseIntegrationMergeKey(parts[2]) is not { } key)
            {
                continue;
            }
            if (!map.TryGetValue(key, out var commits))
            {
                commits = [];
                map[key] = commits;
            }
            if (!commits.Any(commit => string.Equals(commit.Sha, sha, StringComparison.OrdinalIgnoreCase)))
                commits.Add(new GitIntegrationMerge(sha, committedAtUtc));
        }

        return map.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<GitIntegrationMerge>)pair.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Curated publisher history on one integration ref, newest first. Unlike
    /// the key-to-SHA lookup this retains subject, committer identity, and
    /// commit timestamp for the operator-facing integration feed.
    /// </summary>
    public List<GitIntegrationMergeCommit> GetIntegrationMergeCommits(string repoRoot, string integrationRef)
    {
        var result = new List<GitIntegrationMergeCommit>();
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return result;
        if (!IsLikelyBranchName(integrationRef)) return result;

        const char US = '\x1f';
        var (output, _, code) = RunGitArgs(
            repoRoot,
            "log",
            "--no-color",
            "-E",
            "--grep=^merge(-recut)?\\(",
            "--format=%H%x1f%h%x1f%cI%x1f%cN%x1f%s",
            integrationRef);
        if (code != 0 || string.IsNullOrWhiteSpace(output)) return result;

        foreach (var line in output.Replace("\r\n", "\n").Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split(US);
            if (parts.Length < 5) continue;
            var key = ParseIntegrationMergeKey(parts[4]);
            if (key == null) continue;
            if (!DateTime.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var at)) continue;
            result.Add(new GitIntegrationMergeCommit(
                key, parts[0], parts[1], DateTime.SpecifyKind(at, DateTimeKind.Utc), parts[3], parts[4]));
        }
        return result;
    }

    /// <summary>
    /// Extracts the task KEY from a curated integrator merge subject:
    /// <c>merge(AGT-2202): ...</c> or <c>merge-recut(AGT-2202): ...</c> -&gt;
    /// <c>AGT-2202</c>. Returns null when the subject is not a curated merge.
    /// Case-insensitive on the <c>merge</c> prefix; the key is upper-cased so it
    /// matches <see cref="AgentStudio.Shared.TaskInfo.Key"/>.
    /// </summary>
    internal static string? ParseIntegrationMergeKey(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return null;
        var m = IntegrationMergeSubjectRegex.Match(subject.Trim());
        return m.Success ? m.Groups["key"].Value.ToUpperInvariant() : null;
    }

    private static readonly System.Text.RegularExpressions.Regex IntegrationMergeSubjectRegex =
        new(@"^merge(?:-recut)?\((?<key>[A-Za-z][A-Za-z0-9]*-\d+)\)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.Compiled);

    // ----- PUB-1: publish-target derivation primitives (read-only) -----

    /// <summary>
    /// The newest version tag (<c>v*</c>) in the repository, by descending
    /// semantic-version order, or null when the package has never been tagged
    /// (the "first publish pending" case). One <c>git tag</c> spawn. Returns the
    /// raw tag name including the leading <c>v</c> (e.g. <c>v0.3.1</c>); callers
    /// strip the prefix for display. Returns false if the tag lookup fails.
    /// </summary>
    internal bool TryGetLatestVersionTag(string repoRoot, out string? tag)
    {
        tag = null;
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return false;
        var (output, _, code) = RunGitArgs(repoRoot, "tag", "--list", "v[0-9]*", "--sort=-v:refname");
        if (code != 0) return false;
        if (string.IsNullOrWhiteSpace(output)) return true;
        foreach (var line in output.Replace("\r\n", "\n").Split('\n'))
        {
            var candidate = line.Trim();
            if (candidate.Length > 0)
            {
                tag = candidate;
                return true;
            }
        }
        return true;
    }

    /// <summary>
    /// UTC author date of a ref's tip commit (e.g. a Pages deploy branch tip),
    /// or null when the ref does not resolve. PUB-1 treats a <c>gh-pages</c> tip
    /// date as the "last website deploy" instant when no release tag anchors the
    /// website target. Read-only; one spawn.
    /// </summary>
    public DateTime? GetTipCommitDateUtc(string repoRoot, string tipRef)
    {
        TryGetTipCommitDateUtc(repoRoot, tipRef, out var value);
        return value;
    }

    internal bool TryGetTipCommitDateUtc(
        string repoRoot,
        string tipRef,
        out DateTime? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return false;
        if (!IsLikelyBranchName(tipRef)) return false;
        var (output, _, code) = RunGitArgs(
            repoRoot,
            "log",
            "--ignore-missing",
            "-1",
            "--pretty=format:%aI",
            tipRef);
        if (code != 0) return false;
        if (string.IsNullOrWhiteSpace(output)) return true;
        if (DateTime.TryParse(output.Trim(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var ts))
        {
            value = DateTime.SpecifyKind(ts, DateTimeKind.Utc);
            return true;
        }
        return false;
    }

    /// <summary>
    /// First-parent (mainline) commits on <paramref name="branch"/> that touch a
    /// publish target's path scope, newest first. Optionally bounded below by
    /// <paramref name="sinceRef"/> (a tag or SHA: <c>sinceRef..branch</c>) and/or
    /// <paramref name="sinceDateIso"/> (git <c>--since</c>). <c>--first-parent</c>
    /// collapses each merged task branch to its single mainline commit, so the
    /// result is "how many integrations touched this target since the reference",
    /// not raw per-commit churn - the merge commit's SHA is exactly the anchor the
    /// board records for that task, so a caller can answer "is task X publishable
    /// to this target?" by set-membership without any per-task git spawn. Scope is
    /// expressed as git pathspecs: <paramref name="includePrefixes"/> (empty =
    /// whole tree) and <paramref name="excludePrefixes"/> (git <c>:(exclude)</c>
    /// magic). Returns false if validation or the Git query fails.
    /// </summary>
    internal bool TryGetMainlineCommitsForScope(
        string repoRoot,
        string branch,
        IReadOnlyList<string> includePrefixes,
        IReadOnlyList<string> excludePrefixes,
        out List<GitCommitInfo> commits,
        string? sinceRef = null,
        string? sinceDateIso = null)
    {
        commits = [];
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)) return false;
        if (!IsLikelyBranchName(branch)) return false;
        if (!string.IsNullOrWhiteSpace(sinceRef) && !IsLikelyShaOrRef(sinceRef!)) return false;

        const string fmt = "%H%x1f%h%x1f%aI%x1f%aN%x1f%s";
        var args = new List<string> { "log", "--first-parent", "--shortstat", $"--pretty=format:{fmt}" };
        if (!string.IsNullOrWhiteSpace(sinceDateIso)) args.Add($"--since={sinceDateIso}");
        args.Add(string.IsNullOrWhiteSpace(sinceRef) ? branch : $"{sinceRef}..{branch}");

        args.Add("--");
        var addedInclude = false;
        foreach (var inc in includePrefixes)
        {
            var p = NormalizePathspec(inc);
            if (p == null) continue;
            args.Add(p);
            addedInclude = true;
        }
        if (!addedInclude) args.Add("."); // whole tree
        foreach (var exc in excludePrefixes)
        {
            var p = NormalizePathspec(exc);
            if (p == null) continue;
            args.Add($":(exclude){p}");
        }

        var (output, _, code) = RunGitArgs(repoRoot, args.ToArray());
        if (code != 0) return false;
        if (string.IsNullOrWhiteSpace(output)) return true;
        commits = ParseLogBlocks(output);
        return true;
    }

    /// <summary>
    /// Validates and normalises a repo-relative path prefix used as a git
    /// pathspec: forward slashes, no leading slash, no <c>..</c> traversal, no
    /// pathspec-magic leader (<c>:</c>). Returns null for an unusable value so it
    /// is dropped rather than passed to git. Internal for unit testing.
    /// </summary>
    internal static string? NormalizePathspec(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return null;
        var p = prefix.Replace('\\', '/').Trim();
        if (p.Length == 0) return null;
        if (p[0] == '/' || p[0] == ':') return null;
        if (p.Contains("..", StringComparison.Ordinal)) return null;
        return p;
    }
}
