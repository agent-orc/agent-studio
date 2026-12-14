using System.Text.Json;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberNotesService
{
    private string? Migrate(Repository repository)
    {
        if (repository.LegacyRoot is not { } root) return null;
        var snapshot = data.Exists ? data.Observe() : StudioDataSnapshot.Empty;
        var receipt = snapshot.Files.GetValueOrDefault(repository.Receipt);
        if (receipt is null)
        {
            var head = StudioDataGit.Ref(root, "HEAD");
            if (head is null) return null;
            var branch = git.ReadCurrentBranchAt(root);
            if (branch is not null and not "HEAD" &&
                StudioDataGit.Ref(root, "refs/remotes/origin/" + branch) is { } remote &&
                remote != head && !git.IsAncestor(root, remote, head))
                head = remote;

            var legacy = LegacyFiles(root, head);
            if (legacy.Length == 0) return null;

            var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var group in legacy.GroupBy(entry => TeamMemberNotesData.LegacyHandle(entry.Path)!))
            {
                var target = repository.PathFor(group.Key);
                var existing = snapshot.Files.GetValueOrDefault(target);
                var notes = new Dictionary<string, TeamMemberNote>(StringComparer.Ordinal);
                foreach (var entry in group.OrderByDescending(entry => entry.Path, StringComparer.Ordinal))
                {
                    if (!entry.IsRegularFile)
                        throw new TeamMemberNotesFormatException($"The legacy notes file {entry.Path} must be a regular Git blob.");
                    foreach (var note in TeamMemberNotesMarkdown.Parse(StudioDataGit.Blob(root, entry.ObjectId), enforceLimit: true))
                        notes[note.Id] = note;
                }
                foreach (var note in TeamMemberNotesMarkdown.Parse(existing, enforceLimit: true)) notes[note.Id] = note;
                changes[target] = TeamMemberNotesMarkdown.Render(notes.Values);
            }

            // The receipt is committed alongside the copies. Its object IDs
            // stop cleanup from deleting a later hand edit to a legacy file.
            receipt = JsonSerializer.Serialize(legacy.ToDictionary(entry => entry.Path, entry => entry.ObjectId));
            changes[repository.Receipt] = receipt;
            data.Write(snapshot.CommitSha, changes, StudioDataAuthor.Studio, $"Migrate team member notes for {repository.ProjectId}");
        }

        return receipt;
    }

    private static StudioDataGit.Entry[] LegacyFiles(string root, string sha) =>
        StudioDataGit.List(root, sha, TeamMemberNotesData.LegacyRoots)
            .Where(entry => TeamMemberNotesData.LegacyHandle(entry.Path) is not null).ToArray();

    private void RemoveLegacyFiles(Repository repository, string root, Dictionary<string, string> expected)
    {
        var head = StudioDataGit.Ref(root, "HEAD");
        if (head is null) return;
        var legacy = LegacyFiles(root, head);
        if (legacy.Length == 0) return;
        var paths = expected.Keys.ToArray();
        if (CheckLegacyFiles(legacy, expected) is { } initialError)
        {
            data.Report("legacy_changed", head, repository.Receipt, initialError);
            return;
        }

        var result = mutations.Execute(repository.ProjectId, root, "studio-data-notes-migration",
            $"Remove migrated team member notes for {repository.ProjectId}", paths, () =>
            {
                foreach (var file in legacy)
                    File.Delete(SafePath(root, file.Path));
            }, precondition: () =>
            {
                if (git.ReadCurrentBranchAt(root) is null or "HEAD")
                    return "Team member notes cleanup needs a checked-out project branch.";
                var current = StudioDataGit.Ref(root, "HEAD");
                if (current != head) return "The project branch changed during team member notes cleanup.";
                foreach (var path in paths) SafePath(root, path);
                return CheckLegacyFiles(LegacyFiles(root, head), expected);
            }, recoverDirtyPath: path =>
            {
                if (!expected.TryGetValue(path, out var oid) || Path.Exists(SafePath(root, path))) return false;
                var index = StudioDataGit.Run(root, ["ls-files", "--stage", "--", path]).Trim();
                return index.Length == 0 || index.Split(' ') is [_, var indexObject, _] && indexObject == oid;
            });
        if (!result.Success && !result.DidCommit)
            throw new IOException(result.Error ?? "Could not remove the migrated team member notes.");
    }

    private static string? CheckLegacyFiles(IEnumerable<StudioDataGit.Entry> files, Dictionary<string, string> expected)
    {
        foreach (var file in files)
            if (!file.IsRegularFile || expected.GetValueOrDefault(file.Path) != file.ObjectId)
                return $"The legacy notes file {file.Path} changed after migration. Merge the changes into the Studio data repository before removing it.";
        return null;
    }
}
