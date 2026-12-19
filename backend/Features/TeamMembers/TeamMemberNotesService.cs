using AgentStudio.TaskServer.Contracts;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Docs;
using AgentStudio.DecisionRecords;
using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberNotesService
{
    private readonly GitService git;
    private readonly ManagedRepositoryMutationService mutations;
    private readonly ProjectRegistry projects;
    private readonly TaskScannerService scanner;
    private readonly TeamMemberSchedulingService scheduling;
    private readonly StudioDataRepository data;
    private readonly ILogger<TeamMemberNotesService> logger;
    private readonly StudioDecisionStore? decisions;

    internal TeamMemberNotesService(GitService git, ManagedRepositoryMutationService mutations,
        ProjectRegistry projects, TaskScannerService scanner, TeamMemberSchedulingService scheduling,
        StudioDataRepository data, ILogger<TeamMemberNotesService> logger, StudioDecisionStore? decisions = null)
    {
        this.git = git;
        this.mutations = mutations;
        this.projects = projects;
        this.scanner = scanner;
        this.scheduling = scheduling;
        this.data = data;
        this.logger = logger;
        this.decisions = decisions;
    }

    internal const int ChangesPerRun = 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = TeamMemberDataNames.StorageResolver };
    private readonly Dictionary<string, Edit[]> _visiblePending = new(StringComparer.Ordinal);

    private sealed record Repository(string ProjectId, string WorkspaceId, string? LegacyRoot)
    {
        public string Ref => "refs/agent-studio/data-notes/" + ProjectId;
        public string LegacyRef => TeamMemberNotesData.LegacyQueueRef(ProjectId);
        public string AlternateRef => "refs/agent-studio/team-member-notes/" + ProjectId;
        public string Receipt => TeamMemberNotesData.ReceiptPath(WorkspaceId, ProjectId);
        public string PathFor(string handle) => TeamMemberNotesData.PathFor(WorkspaceId, ProjectId, handle);
    }

    private sealed record Edit(string Instance, DateOnly Day, string Id, string? Before, TeamMemberNote? After);
    private sealed record Delivery(string Instance, DateTime At, string[] Entries);
    private sealed record Queue(Edit[] Pending, Dictionary<string, Delivery> Unlogged, Dictionary<string, DateOnly> Upkeep);
    private sealed record Document(string Path, string[] OldPaths, Dictionary<string, TeamMemberNote> Notes, bool Exists);

    internal bool IsAvailable(TeamMemberActivationV1 activation) => Resolve(activation) is not null;

    internal IReadOnlyList<TeamMemberNoteView> ReadForOwner(TeamMemberActivationV1 activation)
    {
        var repository = RequireRepository(activation);
        lock (data.Gate)
        {
            var snapshot = data.Published;
            if (snapshot is null && data.Exists)
                throw new IOException("The Studio data repository is warming.");
            if (!_visiblePending.TryGetValue(repository.ProjectId, out var pending) && HasPending(repository))
                throw new IOException("The pending project notes are warming.");
            var document = ReadDocument(repository, activation, snapshot ?? StudioDataSnapshot.Empty, path =>
            {
                if (repository.LegacyRoot is not { } root) return null;
                var file = SafePath(root, path);
                return File.Exists(file) ? File.ReadAllText(file) : null;
            });
            Apply(document, activation, pending ?? []);
            return Views(repository, activation, document);
        }
    }

    internal IReadOnlyList<TeamMemberNoteView> Read(TeamMemberActivationV1 activation)
    {
        var repository = RequireRepository(activation);
        lock (data.Gate)
        {
            var (queue, _) = Load(repository);
            return Views(repository, activation, Current(repository, activation, queue.Pending));
        }
    }

    internal IReadOnlyList<TeamMemberNoteView> DecisionLessons(TeamMemberActivationV1 activation,
        IReadOnlyCollection<ProjectRecord> allowed)
        => decisions?.ReadLessons(Instance(activation), project => project is null
            || allowed.Any(candidate => candidate.Id == project), activation.Scope.Areas.ToArray()) ?? [];

    private TeamMemberNoteView[] Views(Repository repository, TeamMemberActivationV1 activation, Document document)
    {
        var use = scheduling.NoteUse(repository.WorkspaceId, Instance(activation), repository.ProjectId);
        return document.Notes.Values.OrderByDescending(note => note.Created).ThenBy(note => note.Id, StringComparer.Ordinal)
            .Select(note =>
            {
                var (count, time) = use.GetValueOrDefault(note.Id);
                return new TeamMemberNoteView(note, note.Revision, count, time)
                {
                    CitationKey = TeamMemberNoteView.Key(Instance(activation), note.Id),
                    CitationProject = repository.ProjectId,
                };
            }).ToArray();
    }

    internal void ChangeByOwner(TeamMemberActivationV1 activation, string id, string revision,
        TeamMemberNoteEdit? edit, StudioUser actor, DateTime now)
    {
        var repository = RequireRepository(activation);
        lock (data.Gate)
        {
            var (queue, oid) = Load(repository);
            var document = Current(repository, activation, queue.Pending);
            var previous = RequireRevision(document, id, revision);
            var next = edit is null ? null : TeamMemberNotesMarkdown.Normalize(previous with
            {
                Kind = edit.Kind, Source = edit.Source, Expires = edit.Expires, Areas = edit.Areas, Text = edit.Text,
            }) ?? throw new SecurityOperationException(400, "invalid-team-member-note", "The note fields are invalid.");
            if (next?.Revision == previous.Revision) return;
            Migrate(repository);
            var snapshot = data.Observe();
            var committed = ReadCurrent(repository, activation, snapshot);
            var current = committed with { Notes = new(committed.Notes, StringComparer.Ordinal) };
            Apply(current, activation, queue.Pending);
            RequireRevision(current, id, revision);
            if (next is null) committed.Notes.Remove(id);
            else committed.Notes[id] = next;
            var preference = previous.Kind == TeamMemberNote.OwnerPreference || next?.Kind == TeamMemberNote.OwnerPreference;
            if (preference) KeepPreferences(repository, activation, current.Notes.Values, null, now);
            var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
            PlanWrites(snapshot, committed, changes, force: true);
            // Cancel older pending revisions of this note with the owner commit.
            var key = $"notes:owner:{actor.Id}:{Guid.NewGuid():N}";
            queue = queue with { Pending = queue.Pending
                .Where(pending => pending.Instance != Instance(activation) || pending.Id != id).ToArray() };
            queue.Unlogged[key] = new(Instance(activation), now, [$"{(next is null ? "deleted" : "edited")} {id}"]);
            var nextQueue = QueueObject(queue);
            data.Write(snapshot.CommitSha, changes, StudioDataAuthor.For(actor), "Edit team member notes",
                StudioDataGit.RefUpdate(repository.Ref, nextQueue, oid));
            _visiblePending[repository.ProjectId] = queue.Pending;
            if (preference)
            {
                var after = new Dictionary<string, TeamMemberNote>(current.Notes, StringComparer.Ordinal);
                if (next is null) after.Remove(id);
                else after[id] = next;
                KeepPreferences(repository, activation, after.Values, new(StudioChangeActorKinds.Owner, "human:" + actor.Id,
                    next is null ? "Removed an owner preference." : "Edited an owner preference."), now);
            }
            try { Record(repository, activation, queue, nextQueue, key, now, queue.Unlogged[key].Entries, []); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Team member note edit committed; its event will be recorded by maintenance.");
            }
        }
    }

    /// <summary>
    /// AGT-4976: owner preferences are watched, notes written by team members are not. The
    /// preferences of a project team member live among its notes, so their version is the
    /// next revision of the preference notes alone; the version store writes the change record.
    /// </summary>
    private void KeepPreferences(Repository repository, TeamMemberActivationV1 activation,
        IEnumerable<TeamMemberNote> notes, StudioChangeActor? actor, DateTime now)
    {
        if (decisions is null) return;
        var content = TeamMemberNotesMarkdown.Render(notes.Where(note => note.Kind == TeamMemberNote.OwnerPreference)
            .OrderBy(note => note.Id, StringComparer.Ordinal));
        var digest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
        try
        {
            decisions.Revision(StudioVersionKinds.OwnerPreference, repository.WorkspaceId + ":" + Instance(activation),
                digest, now, content, actor);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Owner preference version could not be recorded.");
        }
    }

    private static TeamMemberNote RequireRevision(Document document, string id, string revision)
    {
        if (!document.Notes.TryGetValue(id, out var previous))
            throw new SecurityOperationException(404, "team-member-note-not-found", "Team member note not found.");
        if (!previous.HasRevision(revision))
            throw new SecurityOperationException(409, "team-member-note-changed", "The note changed. Reload it and try again.");
        return previous;
    }

    internal void AddLesson(TeamMemberActivationV1 activation, string objection, string source, string reason,
        string area, DateTime now)
    {
        var repository = RequireRepository(activation);
        lock (data.Gate)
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
            if (document.Notes.Count >= TeamMemberNotesMarkdown.MaxNotes)
                throw new SecurityOperationException(409, "team-member-notes-full", "A team member can have at most 40 notes.");
            var id = NewId();
            while (document.Notes.ContainsKey(id)) id = NewId();
            var note = TeamMemberNotesMarkdown.Normalize(new(id, "lesson", source, Day(now), null, [area], reason))
                ?? throw new SecurityOperationException(400, "invalid-team-member-note", "The disagreement cannot be stored as a lesson.");
            Record(repository, activation, queue, oid, key, now, [$"added {id}"],
                [new(instance, Day(now), id, null, note)]);
        }
    }

    internal IReadOnlyList<string> AcceptRun(TeamMemberActivationV1 activation, string run, DateTime now,
        TeamMemberGroundsV1 grounds, IReadOnlyList<TeamMemberNoteChange?> changes,
        (string Source, bool IsOwner)? chat = null)
    {
        if (changes.Count == 0) return [];
        var instance = Instance(activation);
        var key = "notes:run:" + run;
        var repository = Resolve(activation);
        if (repository is null)
        {
            scheduling.RecordNoteEvent(grounds.WorkspaceId, activation, key, now,
                changes.Select((_, index) => $"{index + 1} refused: project unavailable").ToArray());
            return [];
        }
        lock (data.Gate)
        {
            if (scheduling.HasNoteEvent(grounds.WorkspaceId, instance, key))
                return AcceptedIds(scheduling.NoteEventEntries(grounds.WorkspaceId, instance, key));
            var (queue, oid) = Load(repository);
            if (queue.Unlogged.TryGetValue(key, out var saved))
            {
                Record(repository, activation, queue, oid, key, now, saved.Entries, [], deferLogFailure: chat is not null);
                return AcceptedIds(saved.Entries);
            }
            Document document;
            try { document = Current(repository, activation, queue.Pending); }
            catch (TeamMemberNotesFormatException)
            {
                scheduling.RecordNoteEvent(grounds.WorkspaceId, activation, key, now,
                    changes.Select((_, index) => $"{index + 1} refused: notes file format is invalid").ToArray());
                return [];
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
                    (change.Action == "add" ? change.Id is not null : previous is null || !previous.HasRevision(change.Revision))
                    || change.Action != "add" && (previous is null || !MatchesAreas(previous, grounds.AllowedAreas)))
                {
                    entries.Add($"{index + 1} refused: invalid operation or stale note");
                    continue;
                }
                if (change.Action == "add" && document.Notes.Count >= TeamMemberNotesMarkdown.MaxNotes)
                {
                    entries.Add($"{index + 1} refused: notes limit");
                    continue;
                }
                if (chat is { IsOwner: false } && (change.Kind == TeamMemberNote.OwnerPreference ||
                    previous?.Kind == TeamMemberNote.OwnerPreference))
                {
                    entries.Add($"{index + 1} refused: owner preference requires an owner message");
                    continue;
                }
                var source = chat?.Source ?? (change.Action == "expire" || change.Source == previous?.Source
                    ? previous?.Source : RunSource(repository, activation, grounds, run, change.Source));
                var next = change.Action == "expire"
                    ? TeamMemberNotesMarkdown.Normalize(previous! with { Expires = Day(now), Source = source! })
                    : TeamMemberNotesMarkdown.Normalize(new(
                        previous?.Id ?? NewId(), change.Kind ?? "", source ?? "",
                        previous?.Created ?? Day(now), change.Expires, change.Areas ?? [], change.Text ?? ""));
                if (next is null || !MatchesAreas(next, grounds.AllowedAreas))
                {
                    entries.Add($"{index + 1} refused: invalid fields, scope or source");
                    continue;
                }
                var comparison = chat is not null && previous is not null
                    ? next with { Source = previous.Source }
                    : next;
                if (comparison.Revision == previous?.Revision)
                {
                    entries.Add($"{index + 1} ignored: unchanged");
                    continue;
                }
                document.Notes[next.Id] = next;
                accepted.Add(new(instance, Day(now), next.Id, previous?.Revision, next));
                entries.Add($"{change.Action} {next.Id}");
            }
            Record(repository, activation, queue, oid, key, now, entries.ToArray(), accepted.ToArray(),
                deferLogFailure: chat is not null);
            return AcceptedIds(entries);
        }
    }

    private static string[] AcceptedIds(IEnumerable<string> entries) => entries
        .Where(entry => entry.StartsWith("add ", StringComparison.Ordinal) ||
            entry.StartsWith("change ", StringComparison.Ordinal) || entry.StartsWith("expire ", StringComparison.Ordinal))
        .Select(entry => entry[(entry.IndexOf(' ') + 1)..]).Distinct(StringComparer.Ordinal).ToArray();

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

    internal IReadOnlyList<TeamMemberNoteView> WorkspacePreferences(string workspace, TeamMemberActivationV1 member)
    {
        var path = TeamMemberNotesData.WorkspacePreferences(workspace, Instance(member));
        return TeamMemberNotesMarkdown.Parse(data.ReadSnapshot(refreshRemote: false).Files.GetValueOrDefault(path), enforceLimit: true)
            .Select(note => new TeamMemberNoteView(note, note.Revision, 0, null)).ToArray();
    }

    internal void CopyPreferences(TeamMemberActivationV1 source, TeamMemberActivationV1 destination, DateTime now)
    {
        if (source.Place?.Kind != TeamMemberPlaces.Project) return;
        var preferences = Read(source).Select(row => row.Note)
            .Where(note => note.Kind == TeamMemberNote.OwnerPreference).ToArray();
        if (preferences.Length == 0) return;
        var repository = RequireRepository(destination);
        lock (data.Gate)
        {
            var (queue, oid) = Load(repository);
            var document = Current(repository, destination, queue.Pending);
            var instance = Instance(destination);
            var edits = preferences.Where(note => !document.Notes.ContainsKey(note.Id))
                .Take(Math.Max(0, TeamMemberNotesMarkdown.MaxNotes - document.Notes.Count))
                .Select(note => new Edit(instance, Day(now), note.Id, null, note)).ToArray();
            if (edits.Length == 0) return;
            Record(repository, destination, queue, oid, "notes:copy:" + instance, now,
                edits.Select(edit => $"copied {edit.Id}").ToArray(), edits);
        }
    }

    private void Record(Repository repository, TeamMemberActivationV1 activation, Queue queue, string? oid,
        string key, DateTime now, string[] entries, Edit[] edits, bool deferLogFailure = false)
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
        try
        {
            scheduling.RecordNoteEvent(scope, activation, key, delivery.At, delivery.Entries);
            queue.Unlogged.Remove(key);
            Save(repository, oid, queue);
        }
        catch (Exception error) when (deferLogFailure && error is IOException or UnauthorizedAccessException)
        {
            // The first save stored the changes and their delivery together.
            // Maintenance can finish the log without accepting the edits again.
            logger.LogWarning(error, "Team member notes accepted; log delivery will retry for {Key}.", key);
        }
    }

    internal string DataPath(TeamMemberActivationV1 activation) => RequireRepository(activation).PathFor(activation.Handle!);

    private Document Current(Repository repository, TeamMemberActivationV1 activation, IEnumerable<Edit> pending,
        List<string>? conflicts = null)
    {
        var document = ReadCurrent(repository, activation, data.Observe());
        Apply(document, activation, pending, conflicts);
        return document;
    }

    private Document ReadCurrent(Repository repository, TeamMemberActivationV1 activation, StudioDataSnapshot snapshot)
    {
        var root = repository.LegacyRoot;
        var head = root is null || snapshot.Files.ContainsKey(repository.Receipt)
            ? null : StudioDataGit.Ref(root, "HEAD");
        if (head is not null && git.ReadCurrentBranchAt(root!) is { } branch and not "HEAD" &&
            StudioDataGit.Ref(root!, "refs/remotes/origin/" + branch) is { } published &&
            published != head && !git.IsAncestor(root!, published, head))
            head = published;
        return ReadDocument(repository, activation, snapshot,
            path => head is null ? null : git.GetFileAtCommit(root!, head, path));
    }

    private static Document ReadDocument(Repository repository, TeamMemberActivationV1 activation,
        StudioDataSnapshot snapshot, Func<string, string?> legacyRead)
    {
        var handles = new[] { activation.Handle! }.Concat(activation.PreviousHandles).Distinct(StringComparer.Ordinal).ToArray();
        var paths = handles.Select(repository.PathFor).ToArray();
        var migrated = snapshot.Files.ContainsKey(repository.Receipt);
        var notes = new Dictionary<string, TeamMemberNote>(StringComparer.Ordinal);
        var exists = false;
        foreach (var handle in handles.Reverse())
        {
            var text = snapshot.Files.GetValueOrDefault(repository.PathFor(handle));
            if (text is null && !migrated)
            {
                TeamMemberNotesMarkdown.RequireHandle(handle);
                text = TeamMemberNotesData.LegacyRoots.Select(root => legacyRead($"{root}/{handle}/notes.md"))
                    .FirstOrDefault(content => content is not null);
            }
            if (text is null) continue;
            exists = true;
            foreach (var note in TeamMemberNotesMarkdown.Parse(text))
                notes[note.Id] = note;
        }
        return new(paths[0], paths[1..], notes, exists);
    }

    private static void Apply(Document document, TeamMemberActivationV1 activation, IEnumerable<Edit> pending,
        List<string>? conflicts = null)
    {
        var notes = document.Notes;
        foreach (var edit in pending.Where(edit => edit.Instance == Instance(activation)))
        {
            var current = notes.GetValueOrDefault(edit.Id);
            if (current?.Revision == edit.After?.Revision) continue;
            if (current is null ? edit.Before is not null : !current.HasRevision(edit.Before))
            {
                conflicts?.Add($"refused {edit.Id}: changed in Git");
                continue;
            }
            if (edit.After is null) notes.Remove(edit.Id);
            else if (current is null && notes.Count >= TeamMemberNotesMarkdown.MaxNotes)
                conflicts?.Add($"refused {edit.Id}: notes limit");
            else notes[edit.Id] = edit.After;
        }
    }

    private static void PlanWrites(StudioDataSnapshot snapshot, Document document, Dictionary<string, string?> changes,
        bool force = false)
    {
        if (!force && !document.Exists && document.Notes.Count == 0) return;
        var content = TeamMemberNotesMarkdown.Render(document.Notes.Values);
        if (content != snapshot.Files.GetValueOrDefault(document.Path))
            changes[document.Path] = content;
        foreach (var path in document.OldPaths.Where(snapshot.Files.ContainsKey))
            changes[path] = null;
    }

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

    private bool HasPending(Repository repository) =>
        (data.Exists && GitRefFiles.TryResolve(data.Root, repository.Ref, out _) != GitRefFileAnswer.Absent) ||
        (repository.LegacyRoot is { } root &&
            (GitRefFiles.TryResolve(root, repository.LegacyRef, out _) != GitRefFileAnswer.Absent ||
             GitRefFiles.TryResolve(root, repository.AlternateRef, out _) != GitRefFileAnswer.Absent));

    private (Queue State, string? Oid) Load(Repository repository)
    {
        data.EnsureRepository();
        var (oid, contents) = git.ReadTeamMemberNoteQueue(data.Root, repository.Ref);
        if (oid is null && repository.LegacyRoot is { } root)
        {
            (_, contents) = git.ReadTeamMemberNoteQueue(root, repository.LegacyRef);
            if (contents is null) (_, contents) = git.ReadTeamMemberNoteQueue(root, repository.AlternateRef);
        }
        try
        {
            var queue = contents is null ? new([], [], []) :
                JsonSerializer.Deserialize<Queue>(contents, Json) ?? throw new IOException("The team member notes queue is empty.");
            if (oid is null && contents is not null) oid = Save(repository, null, queue);
            _visiblePending[repository.ProjectId] = queue.Pending;
            return (queue, oid);
        }
        catch (JsonException ex) { throw new IOException("The team member notes queue is invalid.", ex); }
    }

    private string QueueObject(Queue queue) =>
        StudioDataGit.Run(data.Root, ["hash-object", "-w", "--stdin"], JsonSerializer.Serialize(queue, Json)).Trim();

    private string Save(Repository repository, string? oid, Queue queue)
    {
        var next = QueueObject(queue);
        data.ChangeRefs(StudioDataGit.RefUpdate(repository.Ref, next, oid));
        _visiblePending[repository.ProjectId] = queue.Pending;
        return next;
    }

    private Repository RequireRepository(TeamMemberActivationV1 activation)
        => Resolve(activation) ?? throw new SecurityOperationException(409, "team-member-notes-repository-unavailable",
            "Team member notes require a project team member in a current project.");

    private Repository? Resolve(TeamMemberActivationV1 activation)
        => activation.Place is { Kind: TeamMemberPlaces.Project } place && projects.FindById(place.Id) is { Archived: false } project
            ? Resolve(project) : null;

    private Repository Resolve(ProjectRecord project)
    {
        var entry = scanner.GetWatchPaths().FirstOrDefault(path =>
            WatchPathComparison.PathsEqual(path.Path, project.StorageLocation));
        var root = ProjectRepoResolver.Resolve(project, entry);
        return new(project.Id, project.WorkspaceId,
            root is not null && GitRefFiles.GitDirectory(root) is not null ? Path.GetFullPath(root) : null);
    }

    private static string Instance(TeamMemberActivationV1 activation) => activation.InstanceId ?? activation.TeamMemberId;
    private static DateOnly Day(DateTime time) => DateOnly.FromDateTime(time.ToUniversalTime());
    private static string NewId()
        => "N-" + (BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong))) | 1UL).ToString(CultureInfo.InvariantCulture);
    private static string CollapseSpaces(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
    internal static bool MatchesAreas(TeamMemberNote note, IReadOnlyList<string> areas)
        => note.Areas.Length == 0 ? note.Kind == TeamMemberNote.OwnerPreference
            : note.Areas.Any(area => areas.Contains(area, StringComparer.Ordinal));
}
