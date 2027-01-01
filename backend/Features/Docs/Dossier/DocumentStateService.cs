using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AgentStudio.TeamMembers;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Docs;

/// <summary>Body of <c>POST /api/projects/{project}/workbenches/{id}/state</c>.</summary>
public sealed record MoveDocumentStateRequest
{
    /// <summary>A state of the document's kind, for example <c>current</c> or, for a decision, <c>open</c>.</summary>
    public string State { get; init; } = "";
    public string Reason { get; init; } = "";
    public string Actor { get; init; } = "";
}

/// <summary>Body of <c>PUT /api/projects/{project}/workbenches/{id}/kind</c>.</summary>
public sealed record SetDocumentKindRequest
{
    public string Kind { get; init; } = "";
    public string Reason { get; init; } = "";
    public string Actor { get; init; } = "";
}

/// <summary>Body of <c>PUT /api/projects/{project}/workbenches/{id}/people</c>: replace-all.</summary>
public sealed record SetDocumentPeopleRequest
{
    /// <summary>One team member id, or null to clear the owner.</summary>
    public string? Owner { get; init; }
    public List<string> Contributors { get; init; } = [];
}

public sealed record DocumentStateResult(
    bool Success,
    string? ErrorCode,
    string? Error,
    string WorkbenchId,
    string? Kind,
    string? State,
    string? Status,
    string? Owner,
    string[] Contributors,
    string? Revision,
    bool Idempotent = false);

/// <summary>
/// The hand-set document facts (Owner decisions E2, E4, E8, E14): the state of
/// record with its reason, the kind, and the owner team member with its
/// contributors. Every write takes the descriptor's gate, re-reads it, swaps
/// the whole JSON atomically and commits the one path, like the tag and review
/// writes. A state move writes the kind's state and the system status of its
/// column together, and appends who, when and why to <c>lifecycleHistory</c>.
/// </summary>
public sealed class DocumentStateService
{
    private const int MaxReasonLength = 500;
    private const int MaxContributors = 20;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    private readonly WorkbenchCatalogueService _catalogue;
    private readonly TeamMemberCatalogue _teamMembers;
    private readonly ManagedRepositoryMutationService _mutations;
    private readonly IAtomicJsonFileWriter _writer;

    public DocumentStateService(
        WorkbenchCatalogueService catalogue,
        TeamMemberCatalogue teamMembers,
        GitService git,
        IAtomicJsonFileWriter? writer = null,
        ManagedRepositoryMutationService? mutations = null)
    {
        _catalogue = catalogue;
        _teamMembers = teamMembers;
        _writer = writer ?? new AtomicJsonFileWriter();
        _mutations = mutations ?? new ManagedRepositoryMutationService(git);
    }

    public DocumentStateResult Move(string projectName, string id, MoveDocumentStateRequest body)
    {
        var refusal = ValidateReason(id, body.Reason, body.Actor);
        if (refusal != null) return refusal;
        var state = body.State?.Trim() ?? "";
        return Write(projectName, id, "state", $"move {id} to {state}", snapshot =>
        {
            var kind = snapshot.Item.Kind;
            var target = DocumentLifecycleMap.Find(kind, state);
            if (target == null)
                return Failure(id, $"'{state}' is not a state of this document. "
                    + DocumentLifecycleMap.AllowedStatesHint(kind), "invalid-state");
            if (target.State == snapshot.Item.State)
                return null;
            Apply(snapshot, kind, target, body.Reason, body.Actor);
            return null;
        }, snapshot => GoalDocumentPolicy.IsArchived(snapshot.Item) ? GoalDocumentPolicy.Refusal(_catalogue, snapshot) : null);
    }

    public DocumentStateResult SetKind(string projectName, string id, SetDocumentKindRequest body)
    {
        var refusal = ValidateReason(id, body.Reason, body.Actor);
        if (refusal != null) return refusal;
        var kind = body.Kind?.Trim() ?? "";
        if (!DocumentLifecycleMap.IsKind(kind))
            return Failure(id, "kind must be one of "
                + string.Join(", ", DocumentLifecycleMap.Kinds.Select(entry => entry.Id)) + ".");
        return Write(projectName, id, "kind", $"set kind of {id} to {kind}", snapshot =>
        {
            var from = snapshot.Item.Kind;
            if (from == kind) return null;
            var current = snapshot.Item.State == null ? null : DocumentLifecycleMap.Find(from, snapshot.Item.State);
            if (current == null)
                return Failure(id, "The document has no state to carry over.", "invalid-state");
            snapshot.Descriptor["kind"] = kind;
            var target = DocumentLifecycleMap.StateAfterKindChange(from, kind, current);
            var note = $"Kind {from ?? "unset"} -> {kind}: {body.Reason.Trim()}";
            Apply(snapshot, kind, target, note, body.Actor);
            return null;
        }, snapshot => GoalDocumentPolicy.Refusal(_catalogue, snapshot));
    }

    public DocumentStateResult SetPeople(string projectName, string id, SetDocumentPeopleRequest body)
    {
        var owner = string.IsNullOrWhiteSpace(body.Owner) ? null : body.Owner.Trim();
        var contributors = (body.Contributors ?? [])
            .Select(contributor => contributor?.Trim() ?? "")
            .ToList();
        var unknown = contributors.Prepend(owner)
            .Where(teamMember => teamMember != null && _teamMembers.Find(teamMember) == null)
            .ToList();
        if (unknown.Count > 0)
            return Failure(id, $"Unknown team member {string.Join(", ", unknown.Select(teamMember => $"'{teamMember}'"))}. "
                + "Use a team member id from backend/Policies/team-members.");
        if (contributors.Count > MaxContributors)
            return Failure(id, $"A document has at most {MaxContributors} contributors.");
        if (contributors.Distinct(StringComparer.Ordinal).Count() != contributors.Count
            || owner != null && contributors.Contains(owner, StringComparer.Ordinal))
            return Failure(id, "Contributors must be unique and must not repeat the owner.");
        return Write(projectName, id, "people", $"set owner and contributors of {id}", snapshot =>
        {
            if (owner == null) snapshot.Descriptor.Remove("owner");
            else snapshot.Descriptor["owner"] = owner;
            if (contributors.Count == 0) snapshot.Descriptor.Remove("contributors");
            else snapshot.Descriptor["contributors"] = new JsonArray(
                contributors.Select(contributor => (JsonNode)contributor).ToArray());
            return null;
        });
    }

    /// <summary>
    /// Writes the target state with the system status of its column and one
    /// history line. Schema v1 descriptors only: schema v2 keeps its own
    /// lifecycle vocabulary and refuses <c>status</c> (checked by the caller).
    /// </summary>
    private static void Apply(
        WorkbenchMutationSnapshot snapshot,
        string? kind,
        DocumentStateOption target,
        string note,
        string actor)
    {
        var descriptor = snapshot.Descriptor;
        var now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        descriptor["state"] = target.State;
        descriptor["status"] = DocumentLifecycleMap.StatusFor(target, snapshot.Item.Status);
        descriptor["statusReason"] = note.Trim();
        descriptor["updatedAt"] = now;
        descriptor["editedBy"] = actor.Trim();
        if (descriptor["lifecycleHistory"] is not JsonArray history)
        {
            history = [];
            descriptor["lifecycleHistory"] = history;
        }
        var entry = new JsonObject { ["state"] = target.State };
        if (kind != null) entry["kind"] = kind;
        entry["editedBy"] = actor.Trim();
        entry["editedAt"] = now;
        entry["note"] = note.Trim();
        history.Add(entry);
    }

    /// <summary>
    /// One gated read-modify-write. <paramref name="change"/> edits the fresh
    /// descriptor and returns a refusal, or null to persist; a change that
    /// leaves the descriptor as it was is answered as idempotent without a write.
    /// <paramref name="goalRule"/> names why the changed descriptor breaks a rule
    /// of goal documents; it runs again under the repository gate.
    /// </summary>
    private DocumentStateResult Write(
        string projectName,
        string id,
        string operation,
        string commitSubject,
        Func<WorkbenchMutationSnapshot, DocumentStateResult?> change,
        Func<WorkbenchMutationSnapshot, string?>? goalRule = null)
    {
        var initial = _catalogue.ResolveCanonicalForMutation(projectName, id);
        if (initial == null)
            return Failure(id, "The document is not writable or its descriptor is invalid.", "not-found");
        var gate = Gates.GetOrAdd(initial.DescriptorPath, _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            var snapshot = _catalogue.ResolveCanonicalForMutation(projectName, id);
            if (snapshot == null)
                return Failure(id, "The document changed before the write.", "stale-revision");
            if (snapshot.SchemaVersion != 1)
                return Failure(id, "Only schema 1 descriptors carry a hand-set state, kind and owner.",
                    "unsupported-schema");
            var before = snapshot.Descriptor.ToJsonString();
            var refusal = change(snapshot);
            if (refusal != null) return refusal;
            if (snapshot.Descriptor.ToJsonString() == before)
                return Result(snapshot, snapshot.Revision, idempotent: true);
            if (goalRule?.Invoke(snapshot) is { } broken)
                return Failure(id, broken, GoalDocumentPolicy.ErrorCode);
            var mutation = _mutations.Execute(
                projectName,
                snapshot.Root,
                $"workbench-{operation}-{id}",
                $"chore(workbench): {commitSubject}",
                [snapshot.DescriptorRelPath],
                () => _writer.Write(snapshot.DescriptorPath, RepositoryTextLayout.IndentedJsonFor(
                    snapshot.DescriptorPath, snapshot.Descriptor)),
                precondition: () => Unchanged(snapshot)
                    ? goalRule?.Invoke(snapshot)
                    : "The descriptor changed while the write was being applied.");
            if (mutation.PreconditionFailed)
                return Failure(id, mutation.Error ?? "The document changed before the write.", "stale-revision");
            if (!mutation.Success)
                return Failure(id, $"The document could not be persisted: {mutation.Error}", "write-failed");
            return Result(snapshot, mutation.CommitSha ?? snapshot.Revision, idempotent: false);
        }
        finally { gate.Release(); }
    }

    /// <summary>Another descriptor writer (tags, review, decision) did not land since the snapshot.</summary>
    private static bool Unchanged(WorkbenchMutationSnapshot snapshot)
    {
        try
        {
            return WorkbenchCatalogueService.ComputeDescriptorFingerprint(File.ReadAllText(snapshot.DescriptorPath))
                == snapshot.DescriptorFingerprint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "Descriptor could not be re-read before the document state write.");
            return false;
        }
    }

    private static DocumentStateResult Result(WorkbenchMutationSnapshot snapshot, string? revision, bool idempotent)
    {
        var descriptor = snapshot.Descriptor;
        return new(true, null, null, snapshot.Item.Id,
            String(descriptor, "kind") ?? snapshot.Item.Kind,
            String(descriptor, "state") ?? snapshot.Item.State,
            String(descriptor, "status"),
            String(descriptor, "owner"),
            descriptor["contributors"] is JsonArray contributors
                ? contributors.OfType<JsonValue>()
                    .Select(node => node.TryGetValue<string>(out var text) ? text : null)
                    .OfType<string>()
                    .ToArray()
                : [],
            revision,
            idempotent);
    }

    private static string? String(JsonObject descriptor, string name) =>
        descriptor[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static DocumentStateResult? ValidateReason(string id, string? reason, string? actor)
    {
        if (string.IsNullOrWhiteSpace(actor) || actor.Trim().Length > 120)
            return Failure(id, "actor is required.");
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > MaxReasonLength
            || reason.Contains('\n') || reason.Contains('\r'))
            return Failure(id, $"reason is required, must be one line, and must be at most {MaxReasonLength} characters.");
        return null;
    }

    private static DocumentStateResult Failure(string id, string error, string code = "validation") =>
        new(false, code, error, id, null, null, null, null, [], null);
}
