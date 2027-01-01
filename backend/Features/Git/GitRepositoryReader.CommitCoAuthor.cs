using CommitCoAuthor = AgentStudio.TaskServer.Contracts.CommitCoAuthor;

namespace AgentStudio.Git;

internal sealed partial class GitRepositoryReader
{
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
                if (string.Equals(GitCommonDir(configured), common, GitReadCache.PathComparison))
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

    private string? GitCommonDir(string path)
    {
        if (!Directory.Exists(path)) return null;
        var key = Path.GetFullPath(path);
        if (GitReadCache.TryGetCommonDirectory(key, out var cached)) return cached;
        var (output, _, code) = RunGitArgs(key, "rev-parse", "--path-format=absolute", "--git-common-dir");
        var dir = output.Trim();
        if (code != 0 || dir.Length == 0) return null;
        return GitReadCache.StoreCommonDirectory(
            key, Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }
}
