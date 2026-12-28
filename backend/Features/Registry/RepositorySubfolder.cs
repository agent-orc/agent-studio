namespace AgentStudio.Registry;

/// <summary>
/// The folder inside a repository where the coding CLI starts (AGT-5514). People
/// name it relative to the repository, because Studio chooses where the copy lies.
/// The registry keeps the resolved folder as <see cref="ProjectRecord.RootPath"/>.
/// </summary>
internal static class RepositorySubfolder
{
    /// <summary>Forward slashes, no empty segments; null for the repository itself.</summary>
    /// <exception cref="ArgumentException">The value leaves the repository.</exception>
    internal static string? Normalize(string? subfolder)
    {
        var value = subfolder?.Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(value)) return null;
        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != ".").ToArray();
        if (value.StartsWith('/') || value.Contains(':') || value.Any(char.IsControl)
            || segments.Any(segment => segment is ".." || segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("repositorySubfolder must be a folder inside the repository, for example apps/web");
        return segments.Length == 0 ? null : string.Join('/', segments);
    }

    /// <summary>The working directory of a checkout.</summary>
    /// <exception cref="ArgumentException">The checkout has no such folder.</exception>
    internal static string Resolve(string repositoryPath, string? subfolder)
    {
        if (Normalize(subfolder) is not { } relative) return repositoryPath;
        var path = Path.Combine([repositoryPath, .. relative.Split('/')]);
        return Directory.Exists(path) ? path
            : throw new ArgumentException($"The folder '{relative}' does not exist in the repository. Correct or clear the subfolder and try again.");
    }

    /// <summary>
    /// The record once its repository folder is known: a subfolder that was chosen before
    /// becomes the working directory, unless one is set already.
    /// </summary>
    /// <exception cref="ArgumentException">The checkout has no such folder.</exception>
    internal static ProjectRecord Settle(ProjectRecord project)
        => string.IsNullOrWhiteSpace(project.RepositoryPath) || project.PendingRepositorySubfolder is not { } pending
            ? project
            : project with
            {
                RootPath = string.IsNullOrWhiteSpace(project.RootPath)
                    ? Resolve(project.RepositoryPath, pending) : project.RootPath,
                PendingRepositorySubfolder = null,
            };

    /// <summary>What the settings show; null at the repository itself and for a working directory outside it.</summary>
    internal static string? Of(ProjectRecord project)
    {
        if (string.IsNullOrWhiteSpace(project.RepositoryPath)) return project.PendingRepositorySubfolder;
        if (string.IsNullOrWhiteSpace(project.RootPath)) return null;
        var relative = Path.GetRelativePath(project.RepositoryPath, project.RootPath).Replace('\\', '/');
        return relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? null : relative;
    }
}
