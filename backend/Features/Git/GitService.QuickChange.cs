namespace AgentStudio.Git;

/// <param name="Base">The commit the delivery started from; its diff to the delivery is the change.</param>
/// <param name="Changes">Null when Git could not list the changed files.</param>
/// <param name="Refusal">Why the change cannot be told apart from other work.</param>
public sealed record QuickChangeRange(string? Base, IReadOnlyList<GitPathChange>? Changes, string? Refusal = null);

/// <summary>Added and removed lines with their signs, plus both complete sources for syntax checks.</summary>
public sealed record QuickFileEdit(string ChangedLines, string Before, string After);

public partial class GitService
{
    /// <summary>Read both file versions and the signed content lines from one full-file hunk.</summary>
    public QuickFileEdit? QuickChangedLines(string repo, string before, string after, string path)
    {
        var (patch, _, code) = RunGitArgs(repo, "diff", "--no-ext-diff", "--no-textconv", "--no-color",
            "--unified=2147483647", "--no-renames",
            before, after, "--", ":(literal)" + path);
        if (code != 0) return null;
        var lines = patch.Split('\n');
        var header = Array.FindIndex(lines, line => line.StartsWith("@@ ", StringComparison.Ordinal));
        if (header < 0) return null;
        var body = lines.Skip(header + 1).Where(line => line.Length > 0 && !line.StartsWith('\\')).ToArray();
        if (body.Any(line => line[0] is not ('+' or '-' or ' '))) return null;
        return new(string.Join("\n", body.Where(line => line[0] != ' ')),
            string.Join("\n", body.Where(line => line[0] != '+').Select(line => line[1..])),
            string.Join("\n", body.Where(line => line[0] != '-').Select(line => line[1..])));
    }

    /// <summary>Read possible route registrations from the two immutable trees, including unchanged files.</summary>
    public IReadOnlyList<string>? QuickRouteSources(string repo, string before, string after)
    {
        var sources = new List<string>();
        foreach (var commit in new[] { before, after })
        {
            if (!ReviewSubjectStore.IsValidResultSha(commit)) return null;
            // Include escaped C# identifiers. Git prefixes each path with the tree it came from.
            var (output, _, code) = RunGitArgs(repo, "grep", "-a", "-l", "-z", "-F",
                "-e", "Map", "-e", @"\u", "-e", @"\U", commit, "--", "backend/*.cs");
            if (code == 1) continue;
            if (code != 0 || !output.EndsWith('\0')) return null;
            var paths = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (paths.Any(path => !path.StartsWith(commit + ":", StringComparison.Ordinal))) return null;
            foreach (var batch in paths.Select(path => path[(commit.Length + 1)..]).Chunk(MaxRevisionFileReadPaths))
            {
                var files = ReadFilesAtRevision(repo, commit, batch);
                if (files.Failure is not null) return null;
                foreach (var path in batch)
                {
                    if (files.Files[path] is not { } source || source.Contains('\0')) return null;
                    sources.Add(source);
                }
            }
        }
        return sources;
    }

    /// <summary>A local quick commit is not on origin. Transfer only the objects above the previous server.</summary>
    public FileStream? QuickBundle(string project, string key, string commit, string previous)
    {
        var repo = ResolveRepoRootForProject(project);
        var reference = QuickChangeRef(key);
        if (repo is null || !IsLikelyBranchName(reference) || !ReviewSubjectStore.IsValidResultSha(previous)
            || GetBranchTip(repo, reference) != commit) return null;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bundle");
        try
        {
            var (_, _, code) = RunGitArgs(repo, "bundle", "create", path, reference, "^" + previous);
            return code == 0 ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous) : null;
        }
        finally { File.Delete(path); }
    }

    public static string QuickChangeRef(string cardKey) => "refs/agent-studio/quick/" + cardKey;

    /// <summary>
    /// AGT-5565: the files one delivery changed. The recorded checkout base
    /// keeps the commits of a card this one was stacked on out of the range; a
    /// newer merge base with the integration branch keeps out what the run
    /// merged from there. When neither contains the other, the change cannot be
    /// separated from the work of others.
    /// </summary>
    public QuickChangeRange ReadQuickChangeRange(string repoRoot, string integrationBranch, string? recordedBase,
        string delivery)
    {
        var tip = GetBranchTip(repoRoot, $"refs/remotes/origin/{integrationBranch}")
            ?? GetBranchTip(repoRoot, $"refs/heads/{integrationBranch}");
        var start = tip is null ? null : GetMergeBase(repoRoot, tip, delivery);
        var recorded = ReviewSubjectStore.IsValidResultSha(recordedBase) && HasCommitObject(repoRoot, recordedBase!)
            && IsAncestor(repoRoot, recordedBase!, delivery) ? recordedBase : null;
        if (start is null) return new(null, null);
        if (string.Equals(start, delivery, StringComparison.OrdinalIgnoreCase))
            return recorded is null || string.Equals(recorded, delivery, StringComparison.OrdinalIgnoreCase)
                ? new(start, [])
                : new(null, null, $"The change is already part of {integrationBranch}.");
        if (recorded is not null && !IsAncestor(repoRoot, recorded, start))
        {
            if (!IsAncestor(repoRoot, start, recorded))
                return new(null, null, "The delivery also contains work of other cards.");
            start = recorded;
        }
        return new(start, ChangedPathsBetween(repoRoot, start, delivery, []));
    }

    /// <summary>
    /// Writes the change from <paramref name="start"/> to <paramref name="delivery"/>
    /// as one commit on top of <paramref name="live"/>, in memory: no checkout,
    /// index or branch moves.
    /// </summary>
    public PlatformCommitReplayResult ReplayQuickChange(string repoRoot, string start, string delivery, string live,
        string message)
    {
        if (GetCommitTree(repoRoot, delivery) is not { } tree)
            return new(PlatformCommitReplayOutcome.Failed, null, [], "The delivered tree could not be read.");
        var (squashed, error, code) = RunGitArgs(repoRoot, ["commit-tree", tree, "-p", start, "-F", "-"], message,
            _studioCommitIdentity.GitEnvironment());
        return code == 0
            ? ReplayPlatformCommit(repoRoot, squashed.Trim(), live)
            : new(PlatformCommitReplayOutcome.Failed, null, [], $"The change could not be written as one commit: {error.Trim()}");
    }

    /// <summary>Keeps the quick commit of a card reachable; a repeat replaces it. Returns the error, or null.</summary>
    public string? KeepQuickCommit(string repoRoot, string cardKey, string sha)
    {
        var reference = QuickChangeRef(cardKey);
        if (!IsLikelyBranchName(reference) || !ReviewSubjectStore.IsValidResultSha(sha)) return $"Invalid quick ref '{reference}'.";
        var (_, error, code) = RunGitArgs(repoRoot, "update-ref", reference, sha);
        return code == 0 ? null : error.Trim();
    }
}
