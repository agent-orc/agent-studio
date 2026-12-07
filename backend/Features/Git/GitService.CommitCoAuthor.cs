using System.Collections.Concurrent;
using CommitCoAuthor = AgentStudio.TaskServer.Contracts.CommitCoAuthor;

namespace AgentStudio.Git;

public partial class GitService
{
    // The common Git directory of a checkout does not move while the process
    // runs, so a successful answer is cached like the toplevel.
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly ConcurrentDictionary<string, string> _commonDirCache =
        new(StringComparer.FromComparison(PathComparison));

    /// <summary>
    /// AGT-4784: the human co-author of the project that owns
    /// <paramref name="repoRoot"/>. The project checkout, its integration
    /// worktree and its batch worktrees share one common Git directory, which
    /// identifies the project. Null when no project or setting matches.
    /// </summary>
    internal CommitCoAuthor? CommitCoAuthorFor(string repoRoot)
    {
        if (_projectSettings is null || string.IsNullOrWhiteSpace(repoRoot)) return null;
        try
        {
            var common = GitCommonDir(repoRoot);
            if (common is null) return null;
            foreach (var entry in _scanner.GetWatchPaths())
            {
                var configured = ResolveConfiguredRepositoryPath(entry);
                if (string.IsNullOrWhiteSpace(configured)) continue;
                if (string.Equals(GitCommonDir(configured), common, PathComparison))
                    return CommitCoAuthor.Normalize(_projectSettings.Get(entry.Name).CommitCoAuthor);
            }
        }
        catch (Exception ex)
        {
            // The trailer is attribution only; it never blocks a commit.
            _logger.LogWarning(ex, "Commit co-author lookup failed for {Repo}", repoRoot);
        }
        return null;
    }

    /// <summary>
    /// <paramref name="message"/> with the project's co-author trailer. A null
    /// <paramref name="authorEmail"/> reads the author Git will use in
    /// <paramref name="repoRoot"/>, so a commit already authored by that person
    /// gets no trailer.
    /// </summary>
    internal string WithCommitCoAuthor(
        string repoRoot, string message, string? authorEmail = null,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        if (CommitCoAuthorFor(repoRoot) is not { } coAuthor) return message;
        authorEmail ??= GitAuthorEmail(repoRoot, environment);
        return coAuthor.AppendTo(message, authorEmail);
    }

    /// <summary>
    /// The integration merge message carrying the co-author. Without a setting
    /// the subject stays as the caller gave it, null included, so Git keeps
    /// writing its own default message.
    /// </summary>
    private string? CoAuthoredMergeSubject(string repoRoot, string? mergeSubject, string sourceRef)
    {
        if (CommitCoAuthorFor(repoRoot) is null) return mergeSubject;
        return WithCommitCoAuthor(repoRoot, mergeSubject ?? $"Merge {sourceRef}");
    }

    private static string? GitAuthorEmail(string repoRoot, IReadOnlyDictionary<string, string?>? environment)
    {
        var (ident, _, code) = RunGitArgs(repoRoot, ["var", "GIT_AUTHOR_IDENT"], stdin: null, environment);
        if (code != 0) return null;
        var open = ident.IndexOf('<');
        var close = open < 0 ? -1 : ident.IndexOf('>', open + 1);
        return close > open + 1 ? ident[(open + 1)..close].Trim() : null;
    }

    private static string? GitCommonDir(string path)
    {
        if (!Directory.Exists(path)) return null;
        var key = Path.GetFullPath(path);
        if (_commonDirCache.TryGetValue(key, out var cached)) return cached;
        var (output, _, code) = RunGitArgs(key, "rev-parse", "--path-format=absolute", "--git-common-dir");
        var dir = output.Trim();
        if (code != 0 || dir.Length == 0) return null;
        return _commonDirCache[key] = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
