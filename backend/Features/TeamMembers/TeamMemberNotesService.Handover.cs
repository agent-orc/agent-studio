namespace AgentStudio.TeamMembers;

/// <summary>What a retirement did with the retiring member's notes (AGT-4984).</summary>
internal sealed record TeamMemberNotesHandover(int Moved, int DroppedExpired, int Archived);

public sealed partial class TeamMemberNotesService
{
    /// <summary>
    /// AGT-4984 (owner decision X9): the notes of a retiring member go to its successor. The
    /// successor's expired notes are dropped first, then the retiring member's current notes
    /// are copied, newest first, up to the limit of 40. Notes that do not fit, and all notes
    /// without a successor, stay archived in the retired member's file and remain readable.
    /// The copy is one logged batch, so a repeated handover adds nothing.
    /// </summary>
    internal TeamMemberNotesHandover HandOver(TeamMemberActivationV1 retiring, TeamMemberActivationV1? successor, DateTime now)
    {
        if (Resolve(retiring) is null) return new(0, 0, 0);
        var today = Day(now);
        var current = Read(retiring).Select(row => row.Note).Where(note => !note.IsExpired(today))
            .OrderByDescending(note => note.Created).ThenBy(note => note.Id, StringComparer.Ordinal).ToArray();
        if (successor is null || Resolve(successor) is not { } repository) return new(0, 0, current.Length);
        lock (data.Gate)
        {
            var key = "notes:handover:" + Instance(retiring);
            var instance = Instance(successor);
            var (queue, oid) = Load(repository);
            if (queue.Unlogged.TryGetValue(key, out var saved))
            {
                Record(repository, successor, queue, oid, key, now, saved.Entries, []);
                return Counted(saved.Entries, current.Length);
            }
            if (scheduling.HasNoteEvent(repository.WorkspaceId, instance, key))
                return Counted(scheduling.NoteEventEntries(repository.WorkspaceId, instance, key), current.Length);
            var document = Current(repository, successor, queue.Pending);
            var edits = new List<Edit>();
            var entries = new List<string>();
            foreach (var expired in document.Notes.Values.Where(note => note.IsExpired(today)).OrderBy(note => note.Id, StringComparer.Ordinal))
            {
                edits.Add(new(instance, today, expired.Id, expired.Revision, null));
                entries.Add($"dropped {expired.Id}");
            }
            var taken = document.Notes.Keys.ToHashSet(StringComparer.Ordinal);
            var room = Math.Max(0, TeamMemberNotesMarkdown.MaxNotes - (document.Notes.Count - edits.Count));
            foreach (var note in current.Take(room))
            {
                var id = note.Id;
                while (!taken.Add(id)) id = NewId();
                edits.Add(new(instance, today, id, null, note with { Id = id }));
                entries.Add($"copied {id}");
            }
            if (edits.Count == 0) return new(0, 0, current.Length);
            Record(repository, successor, queue, oid, key, now, entries.ToArray(), edits.ToArray());
            return Counted(entries, current.Length);
        }
    }

    private static TeamMemberNotesHandover Counted(IReadOnlyList<string> entries, int current)
    {
        var moved = entries.Count(entry => entry.StartsWith("copied ", StringComparison.Ordinal));
        return new(moved, entries.Count(entry => entry.StartsWith("dropped ", StringComparison.Ordinal)), Math.Max(0, current - moved));
    }
}
