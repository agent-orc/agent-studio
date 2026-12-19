using System.Collections.Concurrent;
using System.Diagnostics;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

/// <summary>
/// Read-only project history for the GP-D9 B outcome window: which gate
/// revisions contain the tested change, which commits edited a tested path,
/// and whether two revisions declare the same tested paths. Every answer is
/// null when the history cannot prove it.
/// </summary>
public interface ISteeringRevisionHistory
{
    /// <returns>True when <paramref name="commit"/> is <paramref name="revision"/> or one of its ancestors.</returns>
    bool? Contains(ProjectRecord project, string revision, string commit);

    /// <summary>Paths the commit changed against its first parent, both sides of a rename included.</summary>
    IReadOnlyList<string>? ChangedPaths(ProjectRecord project, string commit);

    /// <summary>
    /// Commits in <c>from..to</c> that changed one of <paramref name="paths"/>, oldest first, without the
    /// commits that <paramref name="excludeChangeOf"/> brought in (<c>commit^1..commit</c>), so a squash or a
    /// merge of the tested change is not mistaken for someone else's edit.
    /// </summary>
    IReadOnlyList<SteeringInterveningEdit>? Edits(ProjectRecord project, string from, string to, IReadOnlyList<string> paths,
        string? excludeChangeOf);

    /// <returns>True when <paramref name="paths"/> have the same content at both revisions.</returns>
    bool? SameContent(ProjectRecord project, string left, string right, IReadOnlyList<string> paths);
}

internal sealed class GitSteeringRevisionHistory(GitService git)
    : ISteeringRevisionHistory
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);
    private const string CommitMarker = "\u001esteering-commit:";

    // Ancestry of two commits never changes, so a positive or negative answer is kept for the process lifetime.
    private readonly ConcurrentDictionary<(string Root, string Revision, string Commit), bool> _ancestry = new();

    public bool? Contains(ProjectRecord project, string revision, string commit)
    {
        if (Root(project) is not { } root || !Sha(revision) || !Sha(commit)) return null;
        if (string.Equals(revision, commit, StringComparison.OrdinalIgnoreCase)) return true;
        if (_ancestry.TryGetValue((root, revision, commit), out var known)) return known;
        if (!Exists(root, revision) || !Exists(root, commit)) return null;
        var result = Run(root, ["merge-base", "--is-ancestor", commit, revision]);
        if (result.FailureKind != GitProcessFailureKind.None || result.ExitCode is not (0 or 1)) return null;
        return _ancestry[(root, revision, commit)] = result.ExitCode == 0;
    }

    public IReadOnlyList<string>? ChangedPaths(ProjectRecord project, string commit)
    {
        if (Root(project) is not { } root || !Sha(commit)) return null;
        var result = Run(root, ["-c", "core.quotepath=off", "diff-tree", "--no-commit-id", "--name-only", "-r",
            "--no-renames", commit + "^1", commit]);
        return result.Success ? Lines(result.StandardOutput).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : null;
    }

    public IReadOnlyList<SteeringInterveningEdit>? Edits(ProjectRecord project, string from, string to,
        IReadOnlyList<string> paths, string? excludeChangeOf)
    {
        if (Root(project) is not { } root || !Sha(from) || !Sha(to) || paths.Count == 0) return null;
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (excludeChangeOf is not null)
        {
            if (!Sha(excludeChangeOf)) return null;
            var change = Run(root, ["log", "--format=%H", excludeChangeOf + "^1.." + excludeChangeOf]);
            if (!change.Success) return null;
            own.UnionWith(Lines(change.StandardOutput));
        }
        var result = Run(root, ["-c", "core.quotepath=off", "log", "--reverse", "--no-renames", "--name-only",
            "--format=" + CommitMarker + "%H", from + ".." + to, "--", .. paths]);
        if (!result.Success) return null;
        var edits = new List<SteeringInterveningEdit>();
        foreach (var block in result.StandardOutput.Split(CommitMarker, StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = Lines(block);
            if (lines.Length == 0 || !Sha(lines[0]) || own.Contains(lines[0])) continue;
            edits.Add(new(lines[0], lines.Skip(1).Where(paths.Contains).Distinct(StringComparer.Ordinal).ToArray()));
        }
        return edits;
    }

    public bool? SameContent(ProjectRecord project, string left, string right, IReadOnlyList<string> paths)
    {
        if (Root(project) is not { } root || !Sha(left) || !Sha(right) || paths.Count == 0) return null;
        if (!Exists(root, left) || !Exists(root, right)) return null;
        var result = Run(root, ["-c", "core.quotepath=off", "diff", "--name-only", "--no-renames", left, right, "--", .. paths]);
        return result.Success ? Lines(result.StandardOutput).Length == 0 : null;
    }

    private string? Root(ProjectRecord project)
    {
        var root = git.ResolveRepoRootForWatchPath(project.StorageLocation) ?? project.RepositoryPath;
        return string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) ? null : root;
    }

    private static bool Exists(string root, string sha) => Run(root, ["cat-file", "-e", sha + "^{commit}"]).Success;

    private static bool Sha(string? value) => ReviewSubjectStore.IsValidResultSha(value);

    private static string[] Lines(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static GitProcessResult Run(string root, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return GitProcessBoundary.Run(start, timeout: Timeout);
    }
}
