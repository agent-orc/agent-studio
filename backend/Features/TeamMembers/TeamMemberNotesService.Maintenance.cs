using System.Globalization;
using System.Text;
using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberNotesService
{
    private const string BatchDayRef = "refs/agent-studio/data-notes-day";
    private sealed record ProjectNotes(Repository Repository, IReadOnlyList<TeamMemberActivationV1> Members);

    internal void RefreshPublished()
    {
        if (data.Exists) data.Observe();
    }

    internal void Maintain(IReadOnlyList<(ProjectRecord Project, IReadOnlyList<TeamMemberActivationV1> Members)> projects,
        DateTime now)
    {
        // Fetch runs on this worker and never on the team's run path.
        var synchronized = data.RefreshRemote();
        var today = Day(now);
        var ready = new List<ProjectNotes>();
        var cleanup = new List<(Repository Repository, string Root, string Receipt)>();
        foreach (var (project, members) in projects)
        {
            var repository = Resolve(project);
            try
            {
                lock (data.Gate)
                {
                    if (synchronized && repository.LegacyRoot is { } root && Migrate(repository) is { } receipt &&
                        data.IsPublishedAtOrigin(repository.Receipt, receipt))
                        cleanup.Add((repository, root, receipt));
                    if (members.Count == 0) continue;
                    MaintainProject(repository, members, today, now);
                    ready.Add(new(repository, members));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Could not maintain team member notes for {Project}.", project.Id);
            }
        }
        foreach (var (repository, root, receipt) in cleanup)
        {
            // The project writer may fetch its origin. The immutable receipt
            // and the project writer's precondition protect cleanup while the
            // installation data gate is free for other callers.
            try { RemoveLegacyFiles(repository, root, TeamMemberNotesData.ReadReceipt(receipt)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Could not clean up migrated team member notes for {Project}.", repository.ProjectId);
            }
        }
        if (synchronized && ready.Count > 0)
            lock (data.Gate) Flush(ready, today, now);
    }

    private void MaintainProject(Repository repository, IReadOnlyList<TeamMemberActivationV1> members, DateOnly today, DateTime now)
    {
        var (queue, oid) = Load(repository);
        var byId = members.ToDictionary(Instance, StringComparer.Ordinal);
        foreach (var (key, delivery) in queue.Unlogged.ToArray())
        {
            if (!byId.TryGetValue(delivery.Instance, out var activation)) continue;
            Record(repository, activation, queue, oid, key, delivery.At, delivery.Entries, []);
            (queue, oid) = Load(repository);
        }

        foreach (var activation in members)
        {
            var instance = Instance(activation);
            if (queue.Upkeep.TryGetValue(instance, out var last) && last.AddDays(7) > today) continue;
            var document = Current(repository, activation, queue.Pending);
            var use = scheduling.NoteUse(repository.WorkspaceId, instance, repository.ProjectId);
            var retained = document.Notes.Values.Where(note => !note.IsExpired(today))
                .OrderByDescending(note => use.GetValueOrDefault(note.Id).LastUsed)
                .ThenByDescending(note => note.Created).ThenBy(note => note.Id, StringComparer.Ordinal)
                .GroupBy(note => (note.Kind, Text: CollapseSpaces(note.Text), Areas: string.Join(',', note.Areas)))
                .Select(group => group.FirstOrDefault(note => note.Expires is null) ?? group.MaxBy(note => note.Expires)!)
                .Take(TeamMemberNotesMarkdown.MaxNotes).Select(note => note.Id).ToHashSet(StringComparer.Ordinal);
            var drops = document.Notes.Values.Where(note => !retained.Contains(note.Id)).ToArray();
            if (drops.Length > 0)
            {
                var edits = drops.Select(note => new Edit(instance, today, note.Id, note.Revision, null)).ToArray();
                Record(repository, activation, queue, oid, $"notes:upkeep:{today:yyyy-MM-dd}", now,
                    drops.Select(note => $"removed {note.Id}").ToArray(), edits);
                (queue, oid) = Load(repository);
            }
            queue.Upkeep[instance] = today;
            oid = Save(repository, oid, queue);
        }
    }

    private void Flush(IReadOnlyList<ProjectNotes> projects, DateOnly today, DateTime now)
    {
        var lastDay = StudioDataGit.Ref(data.Root, BatchDayRef);
        var day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (lastDay is not null && string.CompareOrdinal(StudioDataGit.Blob(data.Root, lastDay), day) >= 0) return;

        var snapshot = data.Observe();
        var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
        var refUpdates = new StringBuilder();
        var queues = new List<(Repository Repository, Queue Queue)>();
        foreach (var (repository, members) in projects)
        {
            var (queue, oid) = Load(repository);
            var instances = members.Select(Instance).ToHashSet(StringComparer.Ordinal);
            var pending = queue.Pending.Where(edit => edit.Day < today && instances.Contains(edit.Instance)).ToArray();
            foreach (var member in members)
            {
                var instance = Instance(member);
                var edits = pending.Where(edit => edit.Instance == instance).ToArray();
                if (edits.Length == 0 && !member.PreviousHandles.Any(handle => snapshot.Files.ContainsKey(repository.PathFor(handle)))) continue;
                var document = ReadCurrent(repository, member, snapshot);
                var conflicts = new List<string>();
                Apply(document, member, edits, conflicts);
                if (conflicts.Count > 0)
                    queue.Unlogged[$"notes:git-conflict:{day}:{instance}"] = new(instance, now, conflicts.ToArray());
                PlanWrites(snapshot, document, changes);
            }
            if (pending.Length == 0) continue;
            queue = queue with { Pending = queue.Pending.Except(pending).ToArray() };
            refUpdates.Append(StudioDataGit.RefUpdate(repository.Ref, QueueObject(queue), oid));
            queues.Add((repository, queue));
        }

        if (changes.Count > 0)
        {
            var todayObject = StudioDataGit.Run(data.Root, ["hash-object", "-w", "--stdin"], day).Trim();
            refUpdates.Append(StudioDataGit.RefUpdate(BatchDayRef, todayObject, lastDay));
        }
        // The branch, daily marker and consumed queues use one ref transaction.
        data.Write(snapshot.CommitSha, changes, StudioDataAuthor.Studio, $"Batch team member notes for {day}", refUpdates.ToString());
        foreach (var (repository, queue) in queues)
            _visiblePending[repository.ProjectId] = queue.Pending;
    }
}
