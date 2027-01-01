using AgentStudio.DecisionRecords;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentStudio.Docs;

/// <summary>Body of <c>POST /api/projects/{project}/dossiers</c>: a new draft Dossier.</summary>
public sealed record CreateDossierRequest
{
    public string? Title { get; init; }
    public string? Summary { get; init; }
    public string? Kind { get; init; }
    public string? Area { get; init; }
    public List<string>? Tags { get; init; }
    /// <summary>The page; a Markdown page from the title and summary when absent.</summary>
    public string? Body { get; init; }
    /// <summary><c>markdown</c> (default) or <c>html</c>.</summary>
    public string? Format { get; init; }
    /// <summary>The folder name under docs/; derived from the title when absent.</summary>
    public string? Slug { get; init; }
}

/// <summary>Body of <c>PUT /api/projects/{project}/dossiers/{id}/page</c>.</summary>
public sealed record PublishDossierPageRequest
{
    public string? Content { get; init; }
    public string? Format { get; init; }
    public string? ExpectedRevision { get; init; }
}

/// <summary>Body of <c>PUT /api/projects/{project}/dossiers/{id}/fields</c>; an absent field stays as it is.</summary>
public sealed record SetDossierFieldsRequest
{
    public string? Kind { get; init; }
    /// <summary>The state a kind change lands in, when the map does not decide it.</summary>
    public string? State { get; init; }
    /// <summary>A <c>kind: area</c> tag id; an empty string removes the area.</summary>
    public string? Area { get; init; }
    /// <summary>Replaces the facet tags; area tags stay with <see cref="Area"/>.</summary>
    public List<string>? Tags { get; init; }
    public string? Title { get; init; }
    public string? Summary { get; init; }
    /// <summary>Required when the kind changes from one kind to another.</summary>
    public string? Reason { get; init; }
    public string? ExpectedRevision { get; init; }
}

/// <summary>Body of <c>POST /api/projects/{project}/dossiers/{id}/move</c>.</summary>
public sealed record MoveDossierRequest
{
    /// <summary>A state of the Dossier's kind, or a develop status when it has no kind.</summary>
    public string? To { get; init; }
    public string? Reason { get; init; }
    public string? ExpectedRevision { get; init; }
}

/// <summary>The answer of every Dossier authoring route.</summary>
public sealed record DossierWriteResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? Error { get; init; }
    public string Id { get; init; } = "";
    public string? Key { get; init; }
    /// <summary>The repository path of the entrypoint.</summary>
    public string? Path { get; init; }
    /// <summary>The Dossier revision: the fingerprint of its descriptor and page.</summary>
    public string? Revision { get; init; }
    public string? Status { get; init; }
    public string? Kind { get; init; }
    public string? State { get; init; }
    public string? Column { get; init; }
    public string? Title { get; init; }
    public string[] Tags { get; init; } = [];
    public string? EntryFormat { get; init; }
    public string? CommitSha { get; init; }
    public bool Changed { get; init; }
    /// <summary>The values a refused request may use instead (states, statuses, kinds or areas).</summary>
    public IReadOnlyList<string>? Allowed { get; init; }
}

/// <summary>
/// Creates and maintains Dossiers from the terminal (AGT-4761, Owner decision
/// S3): a draft in a new <c>docs/&lt;slug&gt;/</c> folder, a published page, the
/// kind, area, tags, title and summary, and the status with a reason.
/// <para>
/// Every write follows the existing Dossier writes (decision, lifecycle, tags,
/// review): one per-descriptor gate, a revision check, and one path-scoped
/// managed commit through <see cref="ManagedRepositoryMutationService"/>, which
/// fast-forwards the project checkout to its published branch first and queues
/// the exact-SHA push. That is how these writes reach develop. A new folder
/// takes the same path: the commit adds the descriptor and the page together,
/// and a failed commit cleans both away.
/// </para>
/// </summary>
public sealed class DossierAuthoringService
{
    public const int TitleMax = 200;
    public const int SummaryMax = 1000;
    public const int ReasonMax = 500;
    public const int SlugMax = 60;
    public const int TagMax = 50;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    private readonly WorkbenchCatalogueService _catalogue;
    private readonly AreaRegistryService _areas;
    private readonly ManagedRepositoryMutationService _mutations;
    private readonly IAtomicJsonFileWriter _writer;
    private readonly TimeProvider _clock;
    private readonly StudioDecisionStore? _decisions;

    public DossierAuthoringService(
        WorkbenchCatalogueService catalogue,
        AreaRegistryService areas,
        ManagedRepositoryMutationService mutations,
        IAtomicJsonFileWriter? writer = null,
        TimeProvider? clock = null, StudioDecisionStore? decisions = null)
    {
        _catalogue = catalogue;
        _areas = areas;
        _mutations = mutations;
        _writer = writer ?? new AtomicJsonFileWriter();
        _clock = clock ?? TimeProvider.System;
        _decisions = decisions;
    }

    // --- create --------------------------------------------------------------

    public DossierWriteResult Create(string projectName, CreateDossierRequest body, string actor)
    {
        var title = OneLine(body.Title);
        if (title is null || title.Length > TitleMax)
            return Failure("", "validation", $"The title is one line of 1 to {TitleMax} characters.");
        var summary = Text(body.Summary) ?? title;
        if (summary.Length > SummaryMax)
            return Failure("", "validation", $"The summary is at most {SummaryMax} characters.");
        var kind = Text(body.Kind);
        if (kind is not null && !DossierKinds.IsKind(kind))
            return KindRefusal("", kind);
        if (kind == GoalDocumentPolicy.Kind)
            return Failure("", GoalDocumentPolicy.ErrorCode,
                "A Goal document belongs to exactly one goal. Create the document without a kind, link it to its goal, then set the kind goal.");
        var format = Text(body.Format) ?? DossierEntryFormats.Markdown;
        var content = body.Body ?? DefaultPage(format, title, summary);
        if (DossierPagePolicy.Check(format, content) is { } refusal)
            return Failure("", refusal.Code, refusal.Message);
        var tags = Tags(projectName, [], body.Area, body.Tags, out var tagRefusal);
        if (tagRefusal is not null) return tagRefusal with { Id = "" };

        var id = Text(body.Slug) ?? Slug(title);
        if (id.Length is 0 or > SlugMax || !WorkbenchCatalogueService.IsSafeId(id) || id.StartsWith('-') || id.StartsWith('_'))
            return Failure(id, "invalid-slug",
                $"The slug is 1 to {SlugMax} letters, digits, '-' or '_' and starts with a letter or digit.");
        var target = _catalogue.ResolveWritableProject(projectName);
        if (target is null)
            return Failure(id, "not-found", "The project has no writable Dossier checkout.");
        var (root, project) = target.Value;

        var gate = Gates.GetOrAdd($"create:{Path.GetFullPath(root)}", _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            if (WorkbenchCatalogueService.IdTaken(root, id))
                return SlugTaken(id);
            var folderRel = $"docs/{id}";
            var entryFile = DossierEntryFormats.EntryFile(format);
            var descriptorRel = $"{folderRel}/workbench.json";
            var entryRel = $"{folderRel}/{entryFile}";
            var folder = WorkbenchCatalogueService.ContainedRepositoryPath(root, folderRel);
            if (folder is null) return Failure(id, "invalid-slug", "The slug leaves the docs folder.");
            var key = _catalogue.IssueDocumentKey(root, project);
            var now = Now();
            var state = kind is null ? null : "draft";
            var descriptor = new JsonObject
            {
                ["schemaVersion"] = 1,
                ["id"] = id,
                ["key"] = key,
                ["title"] = title,
                ["summary"] = summary,
                ["entrypoint"] = entryFile,
                ["status"] = "draft",
                ["pattern"] = ArticlePatterns.Concept,
                ["createdAt"] = now,
                ["updatedAt"] = now,
                ["editedBy"] = actor,
                ["tags"] = new JsonArray(tags.Select(tag => (JsonNode)tag).ToArray()),
                ["lifecycleHistory"] = new JsonArray(HistoryEntry(state ?? "draft", "draft", actor, now, "Created as a draft.")),
            };
            if (kind is not null)
            {
                descriptor["kind"] = kind;
                descriptor["state"] = state;
            }
            var descriptorPath = Path.Combine(folder, "workbench.json");
            var entryPath = Path.Combine(folder, entryFile);
            var mutation = _mutations.Execute(
                project.DisplayName, root, $"dossier-create-{id}", $"docs(dossier): create draft {key} {id}",
                // The folder itself is a path too: a failed write or commit cleans it away
                // with both files, so a retry never meets an empty folder as a taken slug.
                [descriptorRel, entryRel, folderRel],
                () =>
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(entryPath, content, new UTF8Encoding(false));
                    _writer.Write(descriptorPath, RepositoryTextLayout.IndentedJsonFor(descriptorPath, descriptor));
                },
                precondition: () => WorkbenchCatalogueService.IdTaken(root, id)
                    ? $"docs/{id} appeared while the Dossier was being created." : null);
            if (!mutation.Success)
                return mutation.PreconditionFailed && WorkbenchCatalogueService.IdTaken(root, id)
                    ? SlugTaken(id)
                    : WriteFailure(id, mutation);
            return new DossierWriteResult
            {
                Success = true, Changed = true, Id = id, Key = key, Path = entryRel, Title = title,
                Revision = WorkbenchCatalogueService.ComputeWorkbenchFingerprint(descriptorPath, entryPath),
                Status = "draft", Kind = kind, State = state, Column = DossierKinds.Column(kind, state, "draft"),
                Tags = [.. tags], EntryFormat = format, CommitSha = mutation.CommitSha,
            };
        }
        finally { gate.Release(); }
    }

    // --- publish -------------------------------------------------------------

    public DossierWriteResult PublishPage(string projectName, string id, PublishDossierPageRequest body, string actor)
    {
        var format = Text(body.Format) ?? DossierEntryFormats.Html;
        if (DossierPagePolicy.Check(format, body.Content) is { } refusal)
            return Failure(id, refusal.Code, refusal.Message);
        return Mutate(projectName, id, body.ExpectedRevision, snapshot =>
        {
            var folder = Path.GetDirectoryName(snapshot.DescriptorPath)!;
            var currentFormat = WorkbenchCatalogueService.EntryFormatOf(snapshot.EntryRelPath);
            // The same format keeps the entry file name; a new format takes index.html or index.md.
            var entryName = currentFormat == format
                ? Path.GetRelativePath(folder, snapshot.EntryPath).Replace('\\', '/')
                : DossierEntryFormats.EntryFile(format);
            var entryPath = Path.Combine(folder, entryName.Replace('/', Path.DirectorySeparatorChar));
            var entryRel = Path.GetRelativePath(snapshot.Root, entryPath).Replace('\\', '/');
            var descriptor = snapshot.Descriptor;
            descriptor["entrypoint"] = entryName;
            Touch(snapshot, actor);
            var paths = new List<string> { snapshot.DescriptorRelPath, entryRel };
            var replaced = !string.Equals(entryRel, snapshot.EntryRelPath, StringComparison.Ordinal);
            if (replaced) paths.Add(snapshot.EntryRelPath);
            return new Plan("publish", $"docs(dossier): publish the page of {Label(snapshot)}", paths, entryPath, () =>
            {
                File.WriteAllText(entryPath, body.Content!, new UTF8Encoding(false));
                if (replaced) File.Delete(snapshot.EntryPath);
                _writer.Write(snapshot.DescriptorPath, RepositoryTextLayout.IndentedJsonFor(snapshot.DescriptorPath, descriptor));
            });
        });
    }

    // --- set -----------------------------------------------------------------

    public DossierWriteResult SetFields(string projectName, string id, SetDossierFieldsRequest body, string actor)
    {
        if (body.Kind is null && body.State is null && body.Area is null && body.Tags is null && body.Title is null && body.Summary is null)
            return Failure(id, "validation", "Name at least one of kind, area, tags, title or summary.");
        string? title = null;
        if (body.Title is not null && ((title = OneLine(body.Title)) is null || title.Length > TitleMax))
            return Failure(id, "validation", $"The title is one line of 1 to {TitleMax} characters.");
        string? summary = null;
        if (body.Summary is not null && ((summary = Text(body.Summary)) is null || summary.Length > SummaryMax))
            return Failure(id, "validation", $"The summary is 1 to {SummaryMax} characters.");
        var kind = body.Kind is null ? null : Text(body.Kind);
        if (body.Kind is not null && !DossierKinds.IsKind(kind)) return KindRefusal(id, kind ?? "");
        if (body.State is not null && body.Kind is null)
            return Failure(id, "validation", "A state is set with the kind it belongs to; move the Dossier to change its state.");
        var reason = body.Reason is null ? null : OneLine(body.Reason);
        if (body.Reason is not null && (reason is null || reason.Length > ReasonMax))
            return Failure(id, "reason-invalid", $"The reason is one line of 1 to {ReasonMax} characters.");

        return Mutate(projectName, id, body.ExpectedRevision, snapshot =>
        {
            var descriptor = snapshot.Descriptor;
            var status = snapshot.Item.Status;
            var kindChanged = false;
            if (title is not null) descriptor["title"] = title;
            if (summary is not null) descriptor["summary"] = summary;
            if (body.Area is not null || body.Tags is not null)
            {
                var tags = Tags(projectName, snapshot.Item.Tags, body.Area, body.Tags, out var tagRefusal);
                if (tagRefusal is not null) return tagRefusal with { Id = id };
                descriptor["tags"] = new JsonArray(tags.Select(tag => (JsonNode)tag).ToArray());
            }
            if (kind is not null && (kind != snapshot.Item.Kind || body.State is not null))
            {
                if (snapshot.SchemaVersion >= 2)
                    return Failure(id, "schema-unsupported",
                        "This Dossier uses descriptor schema 2; its lifecycle follows its decision gate, so its kind is not changed here.");
                var previousKind = snapshot.Item.Kind;
                if (previousKind is not null && previousKind != kind && reason is null)
                    return Failure(id, "reason-required", $"Changing the kind from {previousKind} to {kind} needs a reason; the history records it.");
                var state = body.State is not null ? Text(body.State) : DossierKinds.StateAfterKindChange(
                    previousKind, snapshot.Item.State, status, kind);
                var target = DossierKinds.State(kind, state);
                if (target is null)
                    return Failure(id, body.State is null ? "state-required" : "state-not-in-kind",
                        $"A {kind} has the states {string.Join(", ", DossierKinds.StatesOf(kind))}; "
                        + (body.State is null ? "name the one it lands in with the kind." : $"it has no state {state}."))
                        with { Allowed = DossierKinds.StatesOf(kind) };
                descriptor["kind"] = kind;
                descriptor["state"] = target.State;
                descriptor["status"] = target.Status;
                Touch(snapshot, actor);
                AppendHistory(descriptor, target.State, target.Status, actor,
                    reason ?? (previousKind is null ? $"Kind set to {kind}." : $"Kind changed from {previousKind} to {kind}."),
                    kind);
                if (GoalDocumentPolicy.Refusal(_catalogue, snapshot) is { } broken)
                    return Failure(id, GoalDocumentPolicy.ErrorCode, broken);
                kindChanged = true;
            }
            else Touch(snapshot, actor);
            return new Plan("set", $"docs(dossier): set fields of {Label(snapshot)}", [snapshot.DescriptorRelPath], snapshot.EntryPath,
                () => _writer.Write(snapshot.DescriptorPath, RepositoryTextLayout.IndentedJsonFor(snapshot.DescriptorPath, descriptor)),
                GoalRule: kindChanged);
        });
    }

    // --- move ----------------------------------------------------------------

    public DossierWriteResult Move(string projectName, string id, MoveDossierRequest body, string actor)
    {
        var to = Text(body.To);
        if (to is null) return Failure(id, "validation", "Name the state to move to.");
        var reason = OneLine(body.Reason);
        if (reason is null || reason.Length > ReasonMax)
            return Failure(id, "reason-required", $"A move needs a reason: one line of 1 to {ReasonMax} characters; the history records it.");

        return Mutate(projectName, id, body.ExpectedRevision, snapshot =>
        {
            if (snapshot.SchemaVersion >= 2)
                return Failure(id, "schema-unsupported",
                    "This Dossier uses descriptor schema 2; its lifecycle follows its decision gate and the Mark documented action.");
            var kind = snapshot.Item.Kind;
            string status;
            string? state = null;
            if (kind is not null)
            {
                var target = DossierKinds.State(kind, to);
                if (target is null)
                    return Failure(id, "state-not-in-kind",
                        $"A {kind} has no state {to}. Its states are {string.Join(", ", DossierKinds.StatesOf(kind))}.")
                        with { Allowed = DossierKinds.StatesOf(kind) };
                state = target.State;
                status = target.Status;
            }
            else if (DossierKinds.Statuses.Contains(to)) status = to;
            else
                return Failure(id, "invalid-status",
                    $"A Dossier without a kind moves to {string.Join(", ", DossierKinds.Statuses)}.")
                    with { Allowed = DossierKinds.Statuses };
            // The catalogue resolves a state for every Dossier (AGT-4766); one without a kind moves by status only.
            if (status == snapshot.Item.Status && (kind is null || state == snapshot.Item.State))
                return Unchanged(snapshot);
            var descriptor = snapshot.Descriptor;
            descriptor["status"] = status;
            if (state is not null) descriptor["state"] = state;
            Touch(snapshot, actor);
            AppendHistory(descriptor, state ?? status, status, actor, reason, kind);
            var reopened = GoalDocumentPolicy.IsArchived(snapshot.Item);
            if (reopened && GoalDocumentPolicy.Refusal(_catalogue, snapshot) is { } broken)
                return Failure(id, GoalDocumentPolicy.ErrorCode, broken);
            return new Plan("move", $"docs(dossier): move {Label(snapshot)} to {state ?? status}", [snapshot.DescriptorRelPath],
                snapshot.EntryPath,
                () => _writer.Write(snapshot.DescriptorPath, RepositoryTextLayout.IndentedJsonFor(snapshot.DescriptorPath, descriptor)),
                GoalRule: reopened);
        });
    }

    // --- delete a draft ------------------------------------------------------

    /// <summary>
    /// Removes a Dossier that is still a Draft, folder and all, in one managed
    /// commit (CH-8). This is the Undo of a create: a Dossier that left the
    /// draft column is refused and is archived with a move instead. The
    /// revision check makes sure only the Draft the caller read is removed.
    /// </summary>
    /// <param name="requireRevision">
    /// False for the chat Undo, which removes the Draft it created as long as it
    /// is still a Draft, like the card Undo; the route always checks the revision.
    /// </param>
    public DossierWriteResult DeleteDraft(string projectName, string id, string? expectedRevision, string actor,
        bool requireRevision = true)
        => Mutate(projectName, id, expectedRevision, snapshot =>
        {
            var column = DossierKinds.Column(snapshot.Item.Kind, snapshot.Item.State, snapshot.Item.Status);
            if (column != DossierKinds.DraftColumn)
                return Failure(id, "not-draft",
                    $"{Label(snapshot)} is no longer a Draft ({snapshot.Item.State ?? snapshot.Item.Status}); archive it with a move instead.");
            var folder = Path.GetDirectoryName(snapshot.DescriptorPath)!;
            var folderRel = Path.GetRelativePath(snapshot.Root, folder).Replace('\\', '/');
            // Only a Dossier's own folder under docs/ goes, never docs/ itself.
            if (!folderRel.StartsWith("docs/", StringComparison.Ordinal) || folderRel.Length <= "docs/".Length)
                return Failure(id, "validation", "This Dossier does not live in its own docs/ folder; it cannot be deleted here.");
            return new Plan(DeleteOperation, $"docs(dossier): delete draft {Label(snapshot)}",
                [snapshot.DescriptorRelPath, snapshot.EntryRelPath, folderRel], snapshot.EntryPath,
                () => Directory.Delete(folder, recursive: true));
        }, requireRevision);

    private const string DeleteOperation = "delete";

    public DossierWriteResult ChangeDecision(string projectName, string id, DocumentDecisionChange change, string actor)
    {
        if (change.Reason?.Length > 500)
            return Failure(id, "validation", "Keep the reason to 500 characters.");
        return Mutate(projectName, id, change.ExpectedRevision, snapshot =>
        {
            var before = snapshot.Descriptor.ToJsonString();
            var previous = DocumentDecisionEntries.Read(snapshot.Descriptor);
            var at = _clock.GetUtcNow().UtcDateTime;
            var refusal = DocumentDecisionEntries.Apply(snapshot.Descriptor, change, actor, at.ToString("O"));
            if (refusal is { } problem) return Failure(id, problem.Code, problem.Message);
            return snapshot.Descriptor.ToJsonString() == before ? Unchanged(snapshot)
                : DecisionPlan(snapshot, $"record decision change in {Label(snapshot)}",
                    DecisionWrites(projectName, snapshot, previous, change.Action, actor, at, change.Reason));
        }, descriptorRevision: true);
    }

    /// <summary>Called after a linked implementation card has moved to Accepted.</summary>
    internal DossierWriteResult? AssumeFromAcceptedCard(TaskInfo card, string actor, DateTime acceptedAtUtc)
    {
        if (card.Kind == TaskKinds.Decision || card.Dossier is not { Path.Length: > 0 } link
            || (link.Decision is null && link.ImplementationIndex is null)) return null;
        var id = Path.GetFileName(Path.GetDirectoryName(link.Path));
        if (string.IsNullOrEmpty(id)) return null;
        object Prepare(WorkbenchMutationSnapshot snapshot)
        {
            if (!string.Equals(snapshot.EntryRelPath, link.Path, StringComparison.OrdinalIgnoreCase))
                return Failure(id, "not-found", "The linked document has moved.");
            var decisionId = LinkedDecision(card, snapshot.Item);
            var key = card.Key ?? card.TaskKey;
            var previous = DocumentDecisionEntries.Read(snapshot.Descriptor);
            var at = _clock.GetUtcNow().UtcDateTime;
            if (decisionId is null || !DocumentDecisionEntries.Assume(snapshot.Descriptor, decisionId, key,
                    actor, acceptedAtUtc, at.ToString("O")))
                return Unchanged(snapshot);
            return DecisionPlan(snapshot, $"assume decision from {key} in {Label(snapshot)}",
                DecisionWrites(card.ProjectName, snapshot, previous, "assumed", actor, at, $"Card {key} was accepted.", key));
        }
        var result = Mutate(card.ProjectName, id, null, Prepare, requireRevision: false);
        return result.ErrorCode == "stale-revision"
            ? Mutate(card.ProjectName, id, null, Prepare, requireRevision: false)
            : result;
    }

    internal static string? LinkedDecision(TaskInfo card, WorkbenchListItem document)
    {
        var link = card.Dossier;
        if (!string.IsNullOrWhiteSpace(link?.Decision)) return link.Decision;
        return link?.ImplementationIndex is int index && index >= 0 && index < document.ImplementationTasks.Count
            ? document.ImplementationTasks[index].DecisionId : null;
    }

    private StudioDecisionWrite[] DecisionWrites(string project, WorkbenchMutationSnapshot snapshot,
        IReadOnlyList<DocumentDecisionEntry> previous, string action, string actor, DateTime at,
        string? reason, string? cardKey = null)
    {
        if (_decisions is null || action == "edit") return [];
        var before = previous.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        return DocumentDecisionEntries.Read(snapshot.Descriptor)
            .Where(entry => !before.TryGetValue(entry.Id, out var old) || old.Status != entry.Status)
            .Select(entry =>
            {
                var status = entry.Status switch
                {
                    "decided" => StudioDecisionStatuses.Decided,
                    "superseded" => StudioDecisionStatuses.Overridden,
                    _ => StudioDecisionStatuses.Open,
                };
                var step = StudioDecisionWriter.Step(action, at, entry.SelectedOption ?? entry.AssumedOption,
                    reason ?? entry.Rationale, actor, cardKey is null ? "owner" : StudioDecisionDecider.ActorKind(actor), status);
                var source = StudioDecisionWriter.Source("dossier-decision", _decisions.ProjectKey(project),
                    snapshot.EntryRelPath, entry.Id);
                return new StudioDecisionWrite(source, project, entry.Question ?? entry.Title,
                    [.. entry.Options.Select(option => new StudioDecisionOption(option.Key, option.Value))],
                    StudioDecisionWriter.DossierPlace(snapshot.EntryRelPath, entry.Id, "decision",
                        cardKey is null ? [] : [cardKey],
                        WorkbenchGoalService.ReadDescriptorGoals(System.Text.Json.JsonSerializer.SerializeToElement(snapshot.Descriptor))),
                    step, $"{action}:{snapshot.DescriptorFingerprint}",
                    ExistingOnly: entry.Status == "superseded" || action == "reopen");
            }).ToArray();
    }

    private Plan DecisionPlan(WorkbenchMutationSnapshot snapshot, string message, StudioDecisionWrite[] records)
    {
        var content = RepositoryTextLayout.IndentedJsonFor(snapshot.DescriptorPath, snapshot.Descriptor);
        return new("decision", $"docs(dossier): {message}", [snapshot.DescriptorRelPath], snapshot.EntryPath,
            () => _writer.Write(snapshot.DescriptorPath, content),
            WorkbenchCatalogueService.ComputeDescriptorFingerprint(content), records);
    }

    // --- shared write path ---------------------------------------------------

    /// <summary>
    /// A prepared write: the commit, its paths, the entry it leaves, and the file changes.
    /// With <c>GoalRule</c> the rules of goal documents are checked again under the repository gate.
    /// </summary>
    private sealed record Plan(string Operation, string Message, IReadOnlyList<string> Paths, string EntryPath,
        Action Write, string? DescriptorRevision = null, StudioDecisionWrite[]? Records = null, bool GoalRule = false);

    /// <summary>
    /// Resolves the Dossier, takes its gate, checks the expected revision and a
    /// clean descriptor and page, lets <paramref name="prepare"/> change the
    /// descriptor in memory, then writes and commits under a compare-and-write
    /// precondition. Nothing is written before every check passed.
    /// </summary>
    private DossierWriteResult Mutate(string projectName, string id, string? expectedRevision,
        Func<WorkbenchMutationSnapshot, object> prepare, bool requireRevision = true, bool descriptorRevision = false)
    {
        if (requireRevision && string.IsNullOrWhiteSpace(expectedRevision))
            return Failure(id, "revision-required", "Send the Dossier revision the change was made on (expectedRevision).");
        var initial = _catalogue.ResolveCanonicalForMutation(projectName, id);
        if (initial is null)
            return Failure(id, "not-found", "No writable Dossier with this id; check the id and that the project checkout is writable.");
        var gate = Gates.GetOrAdd(Path.GetFullPath(initial.DescriptorPath), _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            var snapshot = _catalogue.ResolveCanonicalForMutation(projectName, id);
            if (snapshot is null)
                return Failure(id, "stale-revision", "The Dossier changed before the write could start.");
            var currentRevision = descriptorRevision ? snapshot.DescriptorFingerprint : snapshot.Fingerprint;
            if (requireRevision && currentRevision != expectedRevision?.Trim())
                return Failure(id, "stale-revision", "The Dossier changed since this revision; read it again and repeat the change.")
                    with { Revision = currentRevision };
            if (requireRevision && snapshot.Dirty)
                return Failure(id, "dirty-descriptor", "The Dossier has uncommitted changes in the project checkout.");
            var prepared = prepare(snapshot);
            if (prepared is DossierWriteResult answer)
                return descriptorRevision && answer.Success ? answer with { Revision = currentRevision } : answer;
            if (snapshot.Dirty)
                return Failure(id, "dirty-descriptor", "The Dossier has uncommitted changes in the project checkout.");
            var plan = (Plan)prepared;
            var descriptorFingerprint = snapshot.DescriptorFingerprint;
            var mutation = default(ManagedRepositoryMutationResult)!;
            bool Save()
            {
                mutation = _mutations.Execute(projectName, snapshot.Root, $"dossier-{plan.Operation}-{id}", plan.Message, plan.Paths,
                    plan.Write,
                    precondition: () =>
                    {
                        string? text;
                        try { text = File.ReadAllText(snapshot.DescriptorPath); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { text = null; }
                        return text is null || WorkbenchCatalogueService.ComputeDescriptorFingerprint(text) != descriptorFingerprint
                            || WorkbenchCatalogueService.ComputeWorkbenchFingerprint(snapshot.DescriptorPath, snapshot.EntryPath) != snapshot.Fingerprint
                            ? "The Dossier changed while the write was being applied."
                            : plan.GoalRule ? GoalDocumentPolicy.Refusal(_catalogue, snapshot) : null;
                    });
                return mutation.Success;
            }
            var saved = plan.Records is { Length: > 0 } ? _decisions!.WriteAll(plan.Records, Save) : Save();
            if (!saved)
                return mutation.PreconditionFailed
                    ? Failure(id, "stale-revision", mutation.Error ?? "The Dossier changed while the write was being applied.")
                    : WriteFailure(id, mutation);
            if (plan.Operation == DeleteOperation)
                return new DossierWriteResult
                {
                    Success = true, Changed = true, Id = id, Key = snapshot.Item.Key, Path = snapshot.EntryRelPath,
                    Status = "deleted", Kind = snapshot.Item.Kind, Title = snapshot.Item.Title, Tags = snapshot.Item.Tags,
                    EntryFormat = snapshot.Item.EntryFormat, CommitSha = mutation.CommitSha,
                };
            var descriptor = snapshot.Descriptor;
            var kind = StringValue(descriptor["kind"]) is { } storedKind && DossierKinds.IsKind(storedKind) ? storedKind : null;
            var state = DossierKinds.State(kind, StringValue(descriptor["state"]))?.State;
            var status = StringValue(descriptor["status"]) ?? snapshot.Item.Status;
            return new DossierWriteResult
            {
                Success = true, Changed = true, Id = id, Key = snapshot.Item.Key,
                Path = Path.GetRelativePath(snapshot.Root, plan.EntryPath).Replace('\\', '/'),
                Revision = plan.DescriptorRevision
                    ?? WorkbenchCatalogueService.ComputeWorkbenchFingerprint(snapshot.DescriptorPath, plan.EntryPath),
                Status = status, Kind = kind, State = state, Column = DossierKinds.Column(kind, state, status),
                Title = StringValue(descriptor["title"]),
                Tags = descriptor["tags"] is JsonArray tags ? [.. tags.Select(StringValue).OfType<string>()] : [],
                EntryFormat = WorkbenchCatalogueService.EntryFormatOf(plan.EntryPath),
                CommitSha = mutation.CommitSha,
            };
        }
        finally { gate.Release(); }
    }

    private static DossierWriteResult Unchanged(WorkbenchMutationSnapshot snapshot) => new()
    {
        Success = true, Changed = false, Id = snapshot.Item.Id, Key = snapshot.Item.Key, Path = snapshot.EntryRelPath,
        Revision = snapshot.Fingerprint, Status = snapshot.Item.Status, Kind = snapshot.Item.Kind, State = snapshot.Item.State,
        Column = snapshot.Item.Column, Title = snapshot.Item.Title, Tags = snapshot.Item.Tags, EntryFormat = snapshot.Item.EntryFormat,
    };

    /// <summary>
    /// The descriptor's tag list after a change: the area replaces every area
    /// tag (empty removes it), the tags replace every facet tag, and every id
    /// is checked against the project's vocabulary.
    /// </summary>
    private IReadOnlyList<string> Tags(string projectName, IReadOnlyList<string> current, string? area,
        IReadOnlyList<string>? facets, out DossierWriteResult? refusal)
    {
        refusal = null;
        var vocabulary = _areas.EffectiveTags(projectName);
        var areaIds = vocabulary.Where(entry => entry.Kind == TagKinds.Area)
            .Select(entry => entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string? areaId = null;
        if (!string.IsNullOrWhiteSpace(area))
        {
            areaId = TaskMutationService.NormalizeTagId(area);
            if (!areaIds.Contains(areaId))
            {
                refusal = Failure("", "unknown-area", $"'{area.Trim()}' is not an area of this project.")
                    with { Allowed = [.. areaIds.Order(StringComparer.Ordinal)] };
                return [];
            }
        }
        List<string> facetIds;
        if (facets is null) facetIds = [.. current.Where(tag => !areaIds.Contains(tag))];
        else
        {
            var validation = _areas.ValidateTags(projectName, facets);
            if (!validation.Ok)
            {
                refusal = Failure("", "unknown-tag", validation.Error);
                return [];
            }
            if (validation.TagIds.FirstOrDefault(areaIds.Contains) is { } misplaced)
            {
                refusal = Failure("", "validation", $"'{misplaced}' is an area; set it with area, not with tags.");
                return [];
            }
            facetIds = [.. validation.TagIds];
        }
        var areas = area is null ? current.Where(areaIds.Contains).ToList() : areaId is null ? [] : [areaId];
        var result = areas.Concat(facetIds).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (result.Count > TagMax)
        {
            refusal = Failure("", "validation", $"A Dossier carries at most {TagMax} tags.");
            return [];
        }
        return result;
    }

    private void Touch(WorkbenchMutationSnapshot snapshot, string actor)
    {
        // Schema v2 couples editedBy and editedAt to its lifecycle history; only v1 records the edit here.
        if (snapshot.SchemaVersion >= 2) return;
        snapshot.Descriptor["updatedAt"] = Now();
        snapshot.Descriptor["editedBy"] = actor;
    }

    private void AppendHistory(JsonObject descriptor, string state, string status, string actor, string note, string? kind)
    {
        if (descriptor["lifecycleHistory"] is not JsonArray history)
        {
            history = [];
            descriptor["lifecycleHistory"] = history;
        }
        var entry = HistoryEntry(state, status, actor, StringValue(descriptor["updatedAt"]) ?? Now(), note);
        if (kind is not null) entry["kind"] = kind;
        history.Add(entry);
    }

    private static JsonObject HistoryEntry(string state, string status, string actor, string at, string note) => new()
    {
        ["state"] = state,
        ["status"] = status,
        ["editedBy"] = actor,
        ["editedAt"] = at,
        ["note"] = note,
    };

    private string Now() => _clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    private static string Label(WorkbenchMutationSnapshot snapshot) =>
        snapshot.Item.Key is { } key ? $"{key} {snapshot.Item.Id}" : snapshot.Item.Id;

    private static string DefaultPage(string format, string title, string summary) => format == DossierEntryFormats.Html
        ? $"<!doctype html>\n<html lang=\"en\">\n<head><meta charset=\"utf-8\"><title>{Escape(title)}</title></head>\n<body>\n<h1>{Escape(title)}</h1>\n<p>{Escape(summary)}</p>\n</body>\n</html>\n"
        : $"# {title}\n\n{summary}\n";

    private static string Escape(string value) => System.Net.WebUtility.HtmlEncode(value);

    /// <summary>The folder name a title gives: lower-case ASCII letters and digits joined by single hyphens.</summary>
    internal static string Slug(string title)
    {
        var builder = new StringBuilder();
        foreach (var c in title.Normalize(NormalizationForm.FormD).ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) builder.Append(c);
            else if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        var slug = builder.ToString().Trim('-');
        if (slug.Length > SlugMax) slug = slug[..SlugMax].TrimEnd('-');
        return slug;
    }

    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text) ? text : null;

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? OneLine(string? value) =>
        Text(value) is { } text && !text.Contains('\n') && !text.Contains('\r') ? text : null;

    private static DossierWriteResult SlugTaken(string id) => Failure(id, "slug-taken",
        $"docs/{id} already exists or another Dossier uses the id {id}; choose another slug. Nothing was overwritten.");

    private static DossierWriteResult KindRefusal(string id, string kind) => Failure(id, "unknown-kind",
        $"'{kind}' is not a Dossier kind. Kinds: {string.Join(", ", DossierKinds.KindIds)}.") with { Allowed = DossierKinds.KindIds };

    private static DossierWriteResult WriteFailure(string id, ManagedRepositoryMutationResult mutation) =>
        Failure(id, "write-failed", $"The Dossier could not be committed: {mutation.Error}");

    private static DossierWriteResult Failure(string id, string code, string error) => new()
    {
        Success = false, ErrorCode = code, Error = error, Id = id,
    };
}
