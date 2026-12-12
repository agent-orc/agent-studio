using AgentStudio.TaskServer.Contracts;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Docs;
using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

public sealed class TeamMemberNotesService(
    GitService git, ManagedRepositoryMutationService mutations, ProjectRegistry projects,
    TaskScannerService scanner, TeamMemberSchedulingService scheduling)
{
    internal const int ChangesPerRun = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = TeamMemberDataNames.StorageResolver };
    private readonly ConcurrentDictionary<string, object> _repositoryGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Repository, Edit[]> _visiblePending = new();

    private sealed record Repository(string ProjectId, string WorkspaceId, string Root)
    {
        public string Ref => "refs/agent-studio/persona-notes/" + ProjectId;
        public string AlternateRef => "refs/agent-studio/team-member-notes/" + ProjectId;
    }

    private sealed record Edit(string Instance, DateOnly Day, string Id, string? Before, TeamMemberNote? After);
    private sealed record Delivery(string Instance, DateTime At, string[] Entries);
    private sealed record Batch(DateOnly Day, string? Parent = null, Dictionary<string, string?>? Outputs = null);
    private sealed record Queue(Edit[] Pending, Dictionary<string, Delivery> Unlogged,
        Dictionary<string, DateOnly> Upkeep, DateOnly? LastBatch = null, Batch? Attempt = null);
    private sealed record Document(string Path, string[] OldPaths, Dictionary<string, TeamMemberNote> Notes);
    private sealed record FileWrite(string Path, string? Contents);

    private object Gate(Repository repository) => _repositoryGates.GetOrAdd(repository.Root, static _ => new object());

    internal bool IsAvailable(TeamMemberActivationV1 activation) => Resolve(activation) is not null;

    internal IReadOnlyList<TeamMemberNoteView> ReadForOwner(TeamMemberActivationV1 activation)
    {
        var repository = RequireRepository(activation);
        lock (Gate(repository))
        {
            // HTTP reads do not start Git. Direct edits in the managed checkout
            // are visible on the next read, with the current pending projection.
            if (!_visiblePending.TryGetValue(repository, out var pending) &&
                (GitRefFiles.TryResolve(repository.Root, repository.Ref, out _) != GitRefFileAnswer.Absent
                 || GitRefFiles.TryResolve(repository.Root, repository.AlternateRef, out _) != GitRefFileAnswer.Absent))
                throw new IOException("The pending project notes are warming.");
            var document = ReadDocument(activation, path =>
            {
                var file = SafePath(repository.Root, path);
                return File.Exists(file) ? File.ReadAllText(file) : null;
            });
            Apply(document, activation, pending ?? []);
            return Views(repository, activation, document);
        }
    }

    internal IReadOnlyList<TeamMemberNoteView> Read(TeamMemberActivationV1 activation)
    {
        var repository = RequireRepository(activation);
        lock (Gate(repository))
        {
            var (queue, _) = Load(repository);
            return Views(repository, activation, Current(repository, activation, queue.Pending));
        }
    }

    private TeamMemberNoteView[] Views(Repository repository, TeamMemberActivationV1 activation, Document document)
    {
        var use = scheduling.NoteUse(repository.WorkspaceId, Instance(activation), repository.ProjectId);
        return document.Notes.Values.OrderByDescending(note => note.Created).ThenBy(note => note.Id, StringComparer.Ordinal)
            .Select(note =>
            {
                var (count, time) = use.GetValueOrDefault(note.Id);
                return new TeamMemberNoteView(note, note.Revision, count, time);
            }).ToArray();
    }

    internal void ChangeByOwner(TeamMemberActivationV1 activation, string id, string revision,
        TeamMemberNoteEdit? edit, string actor, DateTime now)
    {
        var repository = RequireRepository(activation);
        lock (Gate(repository))
        {
            var (queue, oid) = Load(repository);
            var document = Current(repository, activation, queue.Pending);
            if (!document.Notes.TryGetValue(id, out var previous))
                throw new SecurityOperationException(404, "team-member-note-not-found", "Team member note not found.");
            if (!string.Equals(revision, previous.Revision, StringComparison.Ordinal))
                throw new SecurityOperationException(409, "team-member-note-changed", "The note changed. Reload it and try again.");
            var next = edit is null ? null : TeamMemberNotesMarkdown.Normalize(previous with
            {
                Kind = edit.Kind, Source = edit.Source, Expires = edit.Expires, Areas = edit.Areas, Text = edit.Text,
            }) ?? throw new SecurityOperationException(400, "invalid-team-member-note", "The note fields are invalid.");
            if (next?.Revision == previous.Revision) return;
            var instance = Instance(activation);
            var key = $"notes:owner:{actor}:{Guid.NewGuid():N}";
            var change = new Edit(instance, Day(now), id, previous.Revision, next);
            Record(repository, activation, queue, oid, key, now,
                [$"{(next is null ? "deleted" : "edited")} {id}"], [change]);
        }
    }

    internal void AddLesson(TeamMemberActivationV1 activation, string objection, string source, string reason,
        string area, DateTime now)
    {
        var repository = RequireRepository(activation);
        lock (Gate(repository))
        {
            var key = "notes:disagree:" + objection;
            var instance = Instance(activation);
            var (queue, oid) = Load(repository);
            if (queue.Unlogged.TryGetValue(key, out var saved))
            {
                Record(repository, activation, queue, oid, key, now, saved.Entries, []);
                return;
            }
            if (scheduling.HasNoteEvent(repository.WorkspaceId, instance, key)) return;
            // Validate the current document before accepting another edit into the batch.
            var document = Current(repository, activation, queue.Pending);
            var id = NewId();
            while (document.Notes.ContainsKey(id)) id = NewId();
            var note = TeamMemberNotesMarkdown.Normalize(new(id, "lesson", source, Day(now), null, [area], reason))
                ?? throw new SecurityOperationException(400, "invalid-team-member-note", "The disagreement cannot be stored as a lesson.");
            Record(repository, activation, queue, oid, key, now, [$"added {id}"],
                [new(instance, Day(now), id, null, note)]);
        }
    }

    internal void AcceptRun(TeamMemberActivationV1 activation, string run, DateTime now,
        TeamMemberGroundsV1 grounds, IReadOnlyList<TeamMemberNoteChange?> changes)
    {
        if (changes.Count == 0) return;
        var instance = Instance(activation);
        var key = "notes:run:" + run;
        var repository = Resolve(activation);
        if (repository is null)
        {
            scheduling.RecordNoteEvent(grounds.WorkspaceId, activation, key, now,
                changes.Select((_, index) => $"{index + 1} refused: project repository unavailable").ToArray());
            return;
        }
        lock (Gate(repository))
        {
            if (scheduling.HasNoteEvent(grounds.WorkspaceId, instance, key)) return;
            var (queue, oid) = Load(repository);
            if (queue.Unlogged.TryGetValue(key, out var saved))
            {
                Record(repository, activation, queue, oid, key, now, saved.Entries, []);
                return;
            }
            Document document;
            try { document = Current(repository, activation, queue.Pending); }
            catch (TeamMemberNotesFormatException)
            {
                scheduling.RecordNoteEvent(grounds.WorkspaceId, activation, key, now,
                    changes.Select((_, index) => $"{index + 1} refused: notes file format is invalid").ToArray());
                return;
            }
            var accepted = new List<Edit>();
            var entries = new List<string>();
            for (var index = 0; index < changes.Count; index++)
            {
                if (accepted.Count == ChangesPerRun)
                {
                    entries.Add($"{index + 1} refused: run limit");
                    continue;
                }
                var change = changes[index];
                var previous = change?.Id is { } id ? document.Notes.GetValueOrDefault(id) : null;
                if (change?.Action is not ("add" or "change" or "expire") ||
                    (change.Action == "add" ? change.Id is not null : previous is null || change.Revision != previous.Revision)
                    || change.Action != "add" && (previous is null || !MatchesAreas(previous, grounds.AllowedAreas)))
                {
                    entries.Add($"{index + 1} refused: invalid operation or stale note");
                    continue;
                }
                var source = change.Action == "expire" || change.Source == previous?.Source
                    ? previous?.Source : RunSource(repository, activation, grounds, run, change.Source);
                var next = change.Action == "expire"
                    ? TeamMemberNotesMarkdown.Normalize(previous! with { Expires = Day(now) })
                    : TeamMemberNotesMarkdown.Normalize(new(
                        previous?.Id ?? NewId(), change.Kind ?? "", source ?? "",
                        previous?.Created ?? Day(now), change.Expires, change.Areas ?? [], change.Text ?? ""));
                if (next is null || !MatchesAreas(next, grounds.AllowedAreas))
                {
                    entries.Add($"{index + 1} refused: invalid fields, scope or source");
                    continue;
                }
                if (next.Revision == previous?.Revision)
                {
                    entries.Add($"{index + 1} ignored: unchanged");
                    continue;
                }
                document.Notes[next.Id] = next;
                accepted.Add(new(instance, Day(now), next.Id, previous?.Revision, next));
                entries.Add($"{change.Action} {next.Id}");
            }
            Record(repository, activation, queue, oid, key, now, entries.ToArray(), accepted.ToArray());
        }
    }

    private string? RunSource(Repository repository, TeamMemberActivationV1 activation, TeamMemberGroundsV1 grounds,
        string run, string? reference)
    {
        if (reference is null) return null;
        if (grounds.Decisions?.Any(decision => decision.Id == reference) == true) return reference;
        var source = grounds.Sources.FirstOrDefault(entry => entry.Ref == reference);
        if (source is null) return null;
        if (source.Kind == "card" && reference.StartsWith("card:", StringComparison.Ordinal))
        {
            var card = scanner.GetResidentIdentityFacts().FirstOrDefault(card =>
                card.Id == reference[5..] && card.ProjectName.Equals(source.Project, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(card?.Key)) return card.Key;
        }
        // The run-start entry captures the cited evidence and can be verified in
        // the team member log even if the original source disappears.
        return scheduling.RunNoteSource(repository.WorkspaceId, Instance(activation), run);
    }

    internal void CopyPreferences(TeamMemberActivationV1 source, TeamMemberActivationV1 destination, DateTime now)
    {
        if (source.Place?.Kind != TeamMemberPlaces.Project) return;
        var preferences = Read(source).Select(row => row.Note)
            .Where(note => note.Kind == TeamMemberNote.OwnerPreference).ToArray();
        if (preferences.Length == 0) return;
        var repository = RequireRepository(destination);
        lock (Gate(repository))
        {
            var (queue, oid) = Load(repository);
            var document = Current(repository, destination, queue.Pending);
            var instance = Instance(destination);
            var edits = preferences.Where(note => !document.Notes.ContainsKey(note.Id))
                .Select(note => new Edit(instance, Day(now), note.Id, null, note)).ToArray();
            if (edits.Length == 0) return;
            Record(repository, destination, queue, oid, "notes:copy:" + instance, now,
                edits.Select(edit => $"copied {edit.Id}").ToArray(), edits);
        }
    }

    internal void Maintain(ProjectRecord project, IReadOnlyList<TeamMemberActivationV1> activations, DateTime now)
    {
        var repository = Resolve(project);
        if (repository is null) return;
        lock (Gate(repository))
        {
            var today = Day(now);
            var (queue, oid) = Load(repository);
            var byId = activations.ToDictionary(Instance, StringComparer.Ordinal);
            foreach (var (key, delivery) in queue.Unlogged.ToArray())
            {
                if (!byId.TryGetValue(delivery.Instance, out var activation)) continue;
                Record(repository, activation, queue, oid, key, delivery.At, delivery.Entries, []);
                (queue, oid) = Load(repository);
            }
            foreach (var activation in activations)
            {
                var instance = Instance(activation);
                if (queue.Upkeep.TryGetValue(instance, out var last) && last.AddDays(7) > today) continue;
                var document = Current(repository, activation, queue.Pending);
                var use = scheduling.NoteUse(project.WorkspaceId, instance, project.Id);
                var retained = document.Notes.Values.Where(note => !note.IsExpired(today))
                    .OrderByDescending(note => use.GetValueOrDefault(note.Id).LastUsed)
                    .ThenByDescending(note => note.Created).ThenBy(note => note.Id, StringComparer.Ordinal)
                    .GroupBy(note => (note.Kind, Text: CollapseSpaces(note.Text), Areas: string.Join(',', note.Areas)))
                    .Select(group => group.FirstOrDefault(note => note.Expires is null) ?? group.MaxBy(note => note.Expires)!)
                    .Take(40).Select(note => note.Id).ToHashSet(StringComparer.Ordinal);
                var drops = document.Notes.Values.Where(note => !retained.Contains(note.Id)).ToArray();
                var key = $"notes:upkeep:{today:yyyy-MM-dd}";
                if (drops.Length > 0)
                {
                    var edits = drops.Select(note => new Edit(instance, today, note.Id, note.Revision, null)).ToArray();
                    Record(repository, activation, queue, oid, key, now,
                        drops.Select(note => $"removed {note.Id}").ToArray(), edits);
                    (queue, oid) = Load(repository);
                }
                queue.Upkeep[instance] = today;
                oid = Save(repository, oid, queue);
            }
            Flush(repository, activations, today);
        }
    }

    private void Flush(Repository repository, IReadOnlyList<TeamMemberActivationV1> activations, DateOnly today)
    {
        var (queue, oid) = Load(repository);
        if (queue.LastBatch == today) return;
        var batch = queue.Attempt?.Day ?? today;
        var pending = queue.Pending.Where(edit => edit.Day < batch).ToArray();
        var paths = activations.SelectMany(activation => Paths(activation).Skip(1))
            .Where(path => git.FileExistsAtCommit(repository.Root, "HEAD", path)).ToHashSet(StringComparer.Ordinal);
        var selected = activations.Where(activation => pending.Any(edit => edit.Instance == Instance(activation))
            || Paths(activation).Skip(1).Any(paths.Contains)).ToArray();
        if (selected.Length == 0) return;

        var subject = $"chore(personas): batch notes for {repository.ProjectId} on {batch:yyyy-MM-dd}";
        if (!git.HasTeamMemberNoteBatch(repository.Root, subject))
        {
            var declared = selected.Select(activation => Paths(activation)[0]).Concat(paths).Distinct(StringComparer.Ordinal).ToArray();
            var attempt = queue.Attempt ?? new(batch);
            var result = mutations.Execute(repository.ProjectId, repository.Root, "persona-notes-batch",
                subject, declared, () =>
                {
                    // The managed writer syncs with origin before calling this callback.
                    // Plan all edits before touching a working-tree file.
                    var writes = selected.SelectMany(activation =>
                    {
                        var conflicts = new List<string>();
                        var document = Current(repository, activation, pending, conflicts);
                        if (conflicts.Count > 0)
                            scheduling.RecordNoteEvent(repository.WorkspaceId, activation,
                                $"notes:git-conflict:{batch:yyyy-MM-dd}", DateTime.UtcNow, conflicts);
                        return PlanWrites(repository, document);
                    }).ToArray();
                    var parent = git.ReadHeadShaAt(repository.Root) ?? throw new IOException("The project repository has no HEAD.");
                    var outputs = writes.ToDictionary(write => write.Path, write => Fingerprint(write.Contents), StringComparer.Ordinal);
                    if (attempt.Parent == parent && attempt.Outputs is not null)
                        foreach (var (path, fingerprint) in attempt.Outputs)
                            outputs.TryAdd(path, fingerprint);
                    queue = queue with { Attempt = new(batch, parent, outputs) };
                    oid = Save(repository, oid, queue);
                    foreach (var write in writes) Write(repository, write);
                }, precondition: () =>
                {
                    if (git.ReadCurrentBranchAt(repository.Root) is null or "HEAD")
                        return "Team member notes need a checked-out project branch.";
                    foreach (var path in declared)
                    {
                        SafePath(repository.Root, path);
                        if (git.IsTeamMemberNotePathIgnored(repository.Root, path))
                            return "A team member notes file is excluded by Git ignore rules.";
                    }
                    return null;
                }, recoverDirtyPath: path =>
                {
                    // Only resume a write if its complete postimage and the
                    // original parent are still present. Foreign edits block it.
                    if (attempt.Outputs is null || !attempt.Outputs.TryGetValue(path, out var expected) ||
                        attempt.Parent != git.ReadHeadShaAt(repository.Root)) return false;
                    var file = SafePath(repository.Root, path);
                    var current = File.Exists(file) ? File.ReadAllText(file) : null;
                    return Fingerprint(current) == expected;
                });
            if (!result.Success && !result.DidCommit)
            {
                // In particular, a fast-forward may have changed a note. Retry
                // the same batch against that new base on the next sweep.
                throw new IOException(result.Error ?? "The team member notes batch failed.");
            }
        }
        Save(repository, oid, queue with
        {
            Pending = queue.Pending.Except(pending.Where(edit => selected.Any(a => Instance(a) == edit.Instance))).ToArray(),
            LastBatch = today, Attempt = null,
        });
    }

    private void Record(Repository repository, TeamMemberActivationV1 activation, Queue queue, string? oid,
        string key, DateTime now, string[] entries, Edit[] edits)
    {
        var scope = repository.WorkspaceId;
        if (scheduling.HasNoteEvent(scope, Instance(activation), key) && !queue.Unlogged.ContainsKey(key)) return;
        if (!queue.Unlogged.TryGetValue(key, out var delivery))
        {
            delivery = new(Instance(activation), now, entries);
            queue.Unlogged.Add(key, delivery);
            queue = queue with { Pending = [.. queue.Pending, .. edits] };
            oid = Save(repository, oid, queue);
        }
        scheduling.RecordNoteEvent(scope, activation, key, delivery.At, delivery.Entries);
        queue.Unlogged.Remove(key);
        Save(repository, oid, queue);
    }

    private Document Current(Repository repository, TeamMemberActivationV1 activation, IEnumerable<Edit> pending,
        List<string>? conflicts = null)
    {
        var head = git.ReadHeadShaAt(repository.Root) ?? throw new IOException("The project repository has no HEAD.");
        if (conflicts is null && git.ReadCurrentBranchAt(repository.Root) is { } branch and not "HEAD" &&
            git.GetBranchTip(repository.Root, "refs/remotes/origin/" + branch) is { } published &&
            published != head && !git.IsAncestor(repository.Root, published, head))
            head = published;
        var document = ReadDocument(activation, path => git.GetFileAtCommit(repository.Root, head, path));
        Apply(document, activation, pending, conflicts);
        return document;
    }

    private static Document ReadDocument(TeamMemberActivationV1 activation, Func<string, string?> read)
    {
        var paths = Paths(activation);
        var notes = new Dictionary<string, TeamMemberNote>(StringComparer.Ordinal);
        foreach (var path in paths.Reverse())
        foreach (var note in TeamMemberNotesMarkdown.Parse(read(path) ??
            read(TeamMemberDataNames.CurrentToken(path))))
            notes[note.Id] = note;
        return new(paths[0], paths[1..], notes);
    }

    private static void Apply(Document document, TeamMemberActivationV1 activation, IEnumerable<Edit> pending,
        List<string>? conflicts = null)
    {
        var notes = document.Notes;
        foreach (var edit in pending.Where(edit => edit.Instance == Instance(activation)))
        {
            var current = notes.GetValueOrDefault(edit.Id);
            if (current?.Revision == edit.After?.Revision) continue;
            if (current?.Revision != edit.Before)
            {
                conflicts?.Add($"refused {edit.Id}: changed in Git");
                continue;
            }
            if (edit.After is null) notes.Remove(edit.Id);
            else notes[edit.Id] = edit.After;
        }
    }

    private static IEnumerable<FileWrite> PlanWrites(Repository repository, Document document)
    {
        var target = SafePath(repository.Root, document.Path);
        var old = document.OldPaths.Where(path => File.Exists(SafePath(repository.Root, path))).ToArray();
        if (document.Notes.Count == 0 && !File.Exists(target) && old.Length == 0) yield break;
        yield return new(document.Path, TeamMemberNotesMarkdown.Render(document.Notes.Values));
        foreach (var previous in old) yield return new(previous, null);
    }

    private static void Write(Repository repository, FileWrite write)
    {
        var target = SafePath(repository.Root, write.Path);
        if (write.Contents is null)
        {
            File.Delete(target);
            return;
        }
        if (File.Exists(target) && File.ReadAllText(target) == write.Contents) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // Keep write-ahead bytes outside the notes path. A process killed
        // before rename leaves the original file and a harmless scratch file.
        var gitDirectory = GitRefFiles.GitDirectory(repository.Root)
            ?? throw new IOException("The project repository Git directory is unavailable.");
        var temp = Path.Combine(gitDirectory, $"agent-studio-note-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, write.Contents);
            File.Move(temp, target, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static string? Fingerprint(string? content) => content is null ? null :
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static string SafePath(string root, string path)
    {
        var current = root;
        foreach (var segment in path.Split('/'))
        {
            current = Path.Combine(current, segment);
            if (new FileInfo(current).LinkTarget is not null ||
                Path.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The team member notes path contains a symbolic link.");
        }
        return current;
    }

    private (Queue State, string? Oid) Load(Repository repository)
    {
        var (oid, contents) = git.ReadTeamMemberNoteQueue(repository.Root, repository.Ref);
        if (oid is null) (_, contents) = git.ReadTeamMemberNoteQueue(repository.Root, repository.AlternateRef);
        try
        {
            var queue = contents is null ? new([], [], []) :
                JsonSerializer.Deserialize<Queue>(contents, Json) ?? throw new IOException("The team member notes queue is empty.");
            _visiblePending[repository] = queue.Pending;
            return (queue, oid);
        }
        catch (JsonException ex) { throw new IOException("The team member notes queue is invalid.", ex); }
    }

    private string Save(Repository repository, string? oid, Queue queue)
    {
        var next = git.WriteTeamMemberNoteQueue(repository.Root, repository.Ref, oid, JsonSerializer.Serialize(queue, Json));
        _visiblePending[repository] = queue.Pending;
        return next;
    }

    private Repository RequireRepository(TeamMemberActivationV1 activation)
        => Resolve(activation) ?? throw new SecurityOperationException(409, "team-member-notes-repository-unavailable",
            "Team member notes require a project team member and a managed project checkout.");

    private Repository? Resolve(TeamMemberActivationV1 activation)
        => activation.Place is { Kind: TeamMemberPlaces.Project } place && projects.FindById(place.Id) is { } project
            ? Resolve(project) : null;

    private Repository? Resolve(ProjectRecord project)
    {
        if (project.Archived) return null;
        var entry = scanner.GetWatchPaths().FirstOrDefault(path =>
            WatchPathComparison.PathsEqual(path.Path, project.StorageLocation));
        var root = ProjectRepoResolver.Resolve(project, entry);
        return root is not null && GitRefFiles.GitDirectory(root) is not null
            ? new(project.Id, project.WorkspaceId, Path.GetFullPath(root)) : null;
    }

    private static string[] Paths(TeamMemberActivationV1 activation)
        => new[] { activation.Handle! }.Concat(activation.PreviousHandles).Distinct(StringComparer.Ordinal)
            .Select(TeamMemberNotesMarkdown.PathFor).ToArray();

    private static string Instance(TeamMemberActivationV1 activation) => activation.InstanceId ?? activation.TeamMemberId;
    private static DateOnly Day(DateTime time) => DateOnly.FromDateTime(time);
    private static string NewId()
        => "N-" + (BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong))) | 1UL).ToString(CultureInfo.InvariantCulture);
    private static string CollapseSpaces(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
    internal static bool MatchesAreas(TeamMemberNote note, IReadOnlyList<string> areas)
        => note.Areas.Length == 0 ? note.Kind == TeamMemberNote.OwnerPreference
            : note.Areas.Any(area => areas.Contains(area, StringComparer.Ordinal));
}
