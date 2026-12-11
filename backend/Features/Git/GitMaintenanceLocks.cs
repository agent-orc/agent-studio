namespace AgentStudio.Git;

internal sealed record GitMaintenanceLocks(IReadOnlyList<string> Reflogs, IReadOnlyList<string> Refs)
{
    private static readonly TimeSpan StaleAge = TimeSpan.FromMinutes(30);

    internal static GitMaintenanceLocks Read(string commonDirectory, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        var reflogs = new List<string>();
        var refs = new List<string>();
        var cutoff = (now - StaleAge).UtcDateTime;
        var worktrees = new DirectoryInfo(Path.Combine(commonDirectory, "worktrees"));
        InspectDirectory(commonDirectory);
        try
        {
            if (IsRealDirectory(worktrees))
                foreach (var worktree in worktrees.EnumerateDirectories().Where(IsRealDirectory))
                    InspectDirectory(worktree.FullName);
            var packedRefsLock = new FileInfo(Path.Combine(commonDirectory, "packed-refs.lock"));
            if (IsStaleLock(packedRefsLock, cutoff)) refs.Add(packedRefsLock.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "git-maintenance could not inspect lock files gitDirectory={GitDirectory}", commonDirectory);
        }
        return new(reflogs.Order(StringComparer.Ordinal).ToArray(), refs.Order(StringComparer.Ordinal).ToArray());

        void InspectDirectory(string gitDirectory)
        {
            InspectTree(Path.Combine(gitDirectory, "logs"), reflogs);
            InspectTree(Path.Combine(gitDirectory, "refs"), refs);
        }

        void InspectTree(string path, List<string> locks)
        {
            try
            {
                var root = new DirectoryInfo(path);
                if (!IsRealDirectory(root)) return;
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                };
                foreach (var file in root.EnumerateFiles("*.lock", options))
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsStaleLock(file, cutoff)) locks.Add(file.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "git-maintenance could not inspect lock files path={Path}", path);
            }
        }
    }

    internal static void RemoveStaleReflogs(IReadOnlyList<string> paths, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        var cutoff = (now - StaleAge).UtcDateTime;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Recheck the age in case the original lock went away and Git
                // acquired a new one while the other directories were scanned.
                if (!IsStaleLock(new FileInfo(path), cutoff)) continue;
                File.Delete(path);
                logger.LogInformation("git-maintenance removed stale reflog lock path={Path}", path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "git-maintenance could not remove stale reflog lock path={Path}", path);
            }
        }
    }

    private static bool IsRealDirectory(DirectoryInfo directory)
        => directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0;

    private static bool IsStaleLock(FileInfo file, DateTime cutoff)
        => file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.LastWriteTimeUtc < cutoff;
}
