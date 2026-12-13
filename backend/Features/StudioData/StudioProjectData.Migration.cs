using System.Text.Json;
using AgentStudio.Registry;

namespace AgentStudio.StudioData;

public sealed partial class StudioProjectData
{
    /// <summary>
    /// Copies the committed legacy goals and rules of a project into one data commit with an
    /// immutable receipt, and returns the receipt. Returns null while the project has no
    /// readable checkout. Call it under <see cref="StudioDataRepository.Gate"/>.
    /// </summary>
    internal string? Migrate(Scope scope)
    {
        var snapshot = data.Exists ? data.Observe() : StudioDataSnapshot.Empty;
        if (snapshot.Files.GetValueOrDefault(scope.Receipt) is { } receipt) return receipt;
        if (scope.LegacyRoot is not { } root || StudioDataGit.Ref(root, "HEAD") is not { } head) return null;
        var branch = git.ReadCurrentBranchAt(root);
        if (branch is not null and not "HEAD" &&
            StudioDataGit.Ref(root, "refs/remotes/origin/" + branch) is { } remote &&
            remote != head && !git.IsAncestor(root, remote, head))
            head = remote;

        var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
        var copied = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in LegacyFiles(root, head))
        {
            if (!entry.IsRegularFile) continue;
            var target = StudioProjectDataPaths.Target(entry.Path, scope.WorkspaceId, scope.ProjectId)!;
            var content = StudioDataGit.Blob(root, entry.ObjectId);
            // An invalid file stays in the project; cleanup keeps it and raises an owner item.
            if (StudioProjectDataPaths.FileError(target, content) is not null) continue;
            if (!snapshot.Files.ContainsKey(target)) changes[target] = content;
            copied[entry.Path] = entry.ObjectId;
        }

        // The receipt is committed with the copies. Its object IDs stop cleanup from
        // deleting a legacy file that changed after the copy.
        receipt = JsonSerializer.Serialize(copied);
        changes[scope.Receipt] = receipt;
        data.Write(snapshot.CommitSha, changes, StudioDataAuthor.Studio, $"Migrate goals and rules for {scope.ProjectId}");
        return receipt;
    }

    private static StudioDataGit.Entry[] LegacyFiles(string root, string sha) =>
        StudioDataGit.List(root, sha, StudioProjectDataPaths.LegacyFolders)
            .Where(entry => StudioProjectDataPaths.Target(entry.Path, "w", "p") is not null).ToArray();

    /// <summary>
    /// Migrates every current project and removes the copied legacy files through the
    /// project's path-scoped managed mutation. Runs on the data worker, never on a request.
    /// </summary>
    internal void Maintain(IEnumerable<ProjectRecord> current)
    {
        if (!data.RefreshRemote()) return;
        var cleanup = new List<(Scope Scope, string Root, string Receipt)>();
        foreach (var project in current)
        {
            var scope = ScopeOf(project);
            try
            {
                lock (data.Gate)
                {
                    if (scope.LegacyRoot is { } root && Migrate(scope) is { } receipt &&
                        data.IsPublishedAtOrigin(scope.Receipt, receipt))
                        cleanup.Add((scope, root, receipt));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Could not migrate goals and rules for {Project}.", project.Id);
            }
        }
        foreach (var (scope, root, receipt) in cleanup)
        {
            try { RemoveLegacyFiles(scope, root, StudioProjectDataPaths.ReadReceipt(receipt)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                logger.LogWarning(error, "Could not remove the migrated goals and rules of {Project}.", scope.ProjectId);
            }
        }
    }

    private void RemoveLegacyFiles(Scope scope, string root, Dictionary<string, string> expected)
    {
        var head = StudioDataGit.Ref(root, "HEAD");
        if (head is null) return;
        var legacy = LegacyFiles(root, head);
        foreach (var file in legacy.Where(file => !Copied(file, expected)))
            data.Report("legacy_changed", file.ObjectId, $"{scope.ProjectId}:{file.Path}",
                $"The legacy file {file.Path} changed after the migration or is invalid, so it is kept. Merge it into "
                + $"{StudioProjectDataPaths.Project(scope.WorkspaceId, scope.ProjectId)} in the Studio data repository, then remove it from the project.");
        var paths = legacy.Where(file => Copied(file, expected)).Select(file => file.Path).ToArray();
        if (paths.Length == 0) return;

        var result = mutations.Execute(scope.ProjectId, root, "studio-data-goals-rules-migration",
            $"Remove migrated goals and rules for {scope.ProjectId}", paths, () =>
            {
                foreach (var path in paths) File.Delete(SafePath(root, path));
            }, precondition: () =>
            {
                if (git.ReadCurrentBranchAt(root) is null or "HEAD")
                    return "Goals and rules cleanup needs a checked-out project branch.";
                if (StudioDataGit.Ref(root, "HEAD") != head) return "The project branch changed during goals and rules cleanup.";
                foreach (var path in paths) SafePath(root, path);
                var current = LegacyFiles(root, head).ToDictionary(file => file.Path, StringComparer.Ordinal);
                return paths.All(path => current.TryGetValue(path, out var file) && Copied(file, expected)) ? null
                    : "A migrated goal or rule file changed during cleanup.";
            }, recoverDirtyPath: path =>
            {
                if (!expected.TryGetValue(path, out var oid) || Path.Exists(SafePath(root, path))) return false;
                var index = StudioDataGit.Run(root, ["ls-files", "--stage", "--", path]).Trim();
                return index.Length == 0 || index.Split(' ') is [_, var indexObject, _] && indexObject == oid;
            });
        if (!result.Success && !result.DidCommit)
            throw new IOException(result.Error ?? "Could not remove the migrated goals and rules.");
    }

    private static bool Copied(StudioDataGit.Entry file, Dictionary<string, string> expected) =>
        file.IsRegularFile && expected.GetValueOrDefault(file.Path) == file.ObjectId;

    private static string SafePath(string root, string path)
    {
        var current = root;
        foreach (var segment in path.Split('/'))
        {
            current = Path.Combine(current, segment);
            if (new FileInfo(current).LinkTarget is not null ||
                Path.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The legacy goal or rule path contains a symbolic link.");
        }
        return current;
    }
}
