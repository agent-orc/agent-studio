using AgentStudio.DecisionRecords;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Docs;

public sealed record PrepareWorkbenchDecisionRequest
{
    public string OperationId { get; init; } = "";
    public string Outcome { get; init; } = "";
    public string? ExpectedRevision { get; init; }
    public string? ExpectedFingerprint { get; init; }
    public string Actor { get; init; } = "";
    public string? ArchiveReason { get; init; }
    public WorkbenchTaskDraft? Task { get; init; }
    public List<WorkbenchDecisionResponse> Responses { get; init; } = [];
    /// <summary>The owner's free-text rework request (AGT-3703).</summary>
    public string? Request { get; init; }
}

/// <summary>
/// Confirm repeats the prepared payload: prepare is a pure validation/preview
/// step that writes nothing, so confirm is the single durable write.
/// </summary>
public sealed record ConfirmWorkbenchDecisionRequest
{
    public string OperationId { get; init; } = "";
    public string Outcome { get; init; } = "";
    public string? ExpectedRevision { get; init; }
    public string? ExpectedFingerprint { get; init; }
    public string Actor { get; init; } = "";
    public string? ArchiveReason { get; init; }
    public WorkbenchTaskDraft? Task { get; init; }
    public List<WorkbenchDecisionResponse> Responses { get; init; } = [];
    /// <summary>Cards the caller already created for this decision, if any.</summary>
    public string[]? SpawnedTaskKeys { get; init; }
    /// <summary>
    /// Job ids of the cards in <see cref="SpawnedTaskKeys"/>. When the decision
    /// cannot be recorded, these cards are removed again so no card stays on
    /// the board without its Dossier link.
    /// </summary>
    public string[]? SpawnedTaskIds { get; init; }
    public string? CliType { get; init; }
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    /// <summary>The owner's free-text rework request (AGT-3703).</summary>
    public string? Request { get; init; }
    /// <summary>The follow-up prompt the source concept card receives for a rework request.</summary>
    public string? RevisionPrompt { get; init; }
    public bool Confirmed { get; init; }
}

public sealed record WorkbenchDecisionResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? Error { get; init; }
    public string WorkbenchId { get; init; } = "";
    public string OperationId { get; init; } = "";
    public string? Outcome { get; init; }
    public string? DecisionStage { get; init; }
    public string? Revision { get; init; }
    public string? Fingerprint { get; init; }
    public string[] SpawnedTaskKeys { get; init; } = [];
    public List<WorkbenchDecisionResponse> Responses { get; init; } = [];
    public bool Idempotent { get; init; }
    /// <summary>Spawned cards removed because the decision was not recorded.</summary>
    public string[] RemovedTaskIds { get; init; } = [];
    /// <summary>Spawned cards that stay on the board without a Dossier link.</summary>
    public string[] RetainedTaskIds { get; init; } = [];
    /// <summary>
    /// The server-validated draft of a feature decision. This service never
    /// creates the card: task creation stays on the existing task API, and the
    /// caller may report the resulting keys back through
    /// <see cref="ConfirmWorkbenchDecisionRequest.SpawnedTaskKeys"/>.
    /// </summary>
    public WorkbenchTaskDraft? TaskDraft { get; init; }
    /// <summary>The card that runs a rework revision, on prepare and confirm.</summary>
    public WorkbenchRevisionCard? RevisionCard { get; init; }
    /// <summary>The follow-up round a confirmed rework request started or queued.</summary>
    public WorkbenchRevisionRoundResult? RevisionRound { get; init; }
    /// <summary>What saved answers did to the cards their options name (AGT-5556); null for every other outcome.</summary>
    public DecisionCardStarts? CardStarts { get; init; }
    /// <summary>The saved answers the card step works on. It stays on the server.</summary>
    internal RecordedAnswers? Recorded { get; init; }
}

/// <summary>
/// Saved answers with the ids of the decisions this save changed. The receipt
/// keeps the ids, so a repeated request finishes the same card step.
/// </summary>
internal sealed record RecordedAnswers(WorkbenchListItem Document, IReadOnlyList<WorkbenchDecisionResponse> Responses,
    IReadOnlyList<string> Changed, string Actor, DateTime AtUtc, string RecordSource);

/// <summary>
/// The write half of the Dossier Decision gate (AGT-2375). Deliberately
/// small: <see cref="Prepare"/> validates and fingerprints without touching the
/// disk, <see cref="Confirm"/> writes the decision straight into the Dossier's
/// own <c>workbench.json</c>. Visibility hangs on that descriptor - never on a
/// <c>.meta.json</c> sidecar, which was the archive bug this card fixes.
/// </summary>
public sealed class WorkbenchDecisionService
{
    private static readonly JsonSerializerOptions DraftJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    /// <summary>
    /// One write gate per Dossier descriptor. <see cref="Confirm"/> is a
    /// check-then-act over the descriptor's fingerprint, so two concurrent
    /// confirmations of the same Dossier must not interleave between the
    /// check and the write. The key is the descriptor's own normalized path,
    /// not the (project, id) pair, so two spellings of the same project cannot
    /// acquire two different gates. The map is bounded by the number of
    /// Dossier descriptors that were ever confirmed in this process.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ConfirmGates =
        new(StringComparer.Ordinal);

    private readonly WorkbenchCatalogueService _catalogue;
    private readonly ManagedRepositoryMutationService _repositoryMutations;
    private readonly IAtomicJsonFileWriter _fileWriter;
    private readonly WorkbenchChangeNotifier? _notifier;
    private readonly IWorkbenchSpawnedCardCleanup? _spawnedCards;
    private readonly StudioDecisionStore? _decisions;
    private readonly TimeProvider _time;

    public WorkbenchDecisionService(
        WorkbenchCatalogueService catalogue,
        GitService git,
        IAtomicJsonFileWriter? fileWriter = null,
        WorkbenchChangeNotifier? notifier = null,
        ManagedRepositoryMutationService? repositoryMutations = null,
        IWorkbenchSpawnedCardCleanup? spawnedCards = null, StudioDecisionStore? decisions = null,
        TimeProvider? time = null)
    {
        _catalogue = catalogue;
        _spawnedCards = spawnedCards;
        _decisions = decisions;
        _time = time ?? TimeProvider.System;
        _fileWriter = fileWriter ?? new AtomicJsonFileWriter();
        _notifier = notifier;
        _repositoryMutations = repositoryMutations
            ?? new ManagedRepositoryMutationService(git);
    }

    public WorkbenchDecisionResult Prepare(
        string projectName, string id, PrepareWorkbenchDecisionRequest body)
    {
        var gate = Gate(projectName, id, body.OperationId, body.Outcome, body.Actor,
            body.ArchiveReason, body.Task, body.Responses,
            body.ExpectedRevision, body.ExpectedFingerprint, body.Request);
        if (gate.Failure != null) return gate.Failure;
        var snapshot = gate.Snapshot!;
        return new WorkbenchDecisionResult
        {
            Success = true,
            WorkbenchId = id,
            OperationId = body.OperationId,
            Outcome = body.Outcome,
            DecisionStage = "prepared",
            Revision = snapshot.Revision,
            Fingerprint = snapshot.Fingerprint,
            TaskDraft = gate.Draft,
            Responses = gate.Responses!,
        };
    }

    private const string ChangedAnswers = "changedAnswers";

    /// <summary>
    /// The decisions whose chosen options or comment differ from the last
    /// saved answer. The confirm request carries every answer of the document,
    /// so only these may move cards. A decided entry without a saved answer
    /// compares by its selected option.
    /// </summary>
    private static string[] ChangedDecisions(WorkbenchListItem item, IReadOnlyList<WorkbenchDecisionResponse> responses) =>
        responses.Where(response =>
        {
            if (item.RecordedResponses.FirstOrDefault(saved => saved.DecisionId == response.DecisionId) is { } saved)
                return !SameAnswer(saved, response);
            return DocumentDecisionEntries.Find(item.DecisionEntries, response.DecisionId)
                is not { Status: "decided", SelectedOption: { } selected } || !response.SelectedOptionIds.SequenceEqual([selected]);
        }).Select(response => response.DecisionId).ToArray();

    private static bool SameAnswer(WorkbenchDecisionResponse saved, WorkbenchDecisionResponse sent) =>
        SameOptions(saved, sent)
        && (saved.Comment ?? "").Trim() == (sent.Comment ?? "").Trim()
        // A client without own answers sends the saved text back as a plain comment.
        && (saved.OwnAnswer || !sent.OwnAnswer);

    /// <summary>A saved own answer that comes back unchanged stays one, also from a client that does not know the mark.</summary>
    private static List<WorkbenchDecisionResponse> KeepOwnAnswers(
        IReadOnlyList<WorkbenchDecisionResponse> saved, IReadOnlyList<WorkbenchDecisionResponse> sent) =>
        sent.Select(response => !response.OwnAnswer && saved.Any(old => old.OwnAnswer
            && old.DecisionId == response.DecisionId && SameAnswer(old, response))
            ? response with { OwnAnswer = true } : response).ToList();

    /// <summary>
    /// When an answer was given. The request carries every answer of the document, so an
    /// unchanged one keeps its time, also one that only the register has confirmed. The caller's value is never read.
    /// </summary>
    private static string? AnsweredAt(WorkbenchListItem item, WorkbenchDecisionResponse response, string at)
    {
        if (!response.IsAnswered) return null;
        if (item.RecordedResponses.FirstOrDefault(saved => saved.DecisionId == response.DecisionId) is { IsAnswered: true } saved)
            return SameChoice(saved, response) ? saved.AnsweredAt : at;
        return DocumentDecisionEntries.Find(item.DecisionEntries, response.DecisionId)
            is { Status: "decided", SelectedOption: { } selected } entry && response.SelectedOptionIds.SequenceEqual([selected])
            ? entry.ConfirmedAt : at;
    }

    /// <summary>The text of an own answer is the answer itself; the text beside an option is only a comment.</summary>
    private static bool SameChoice(WorkbenchDecisionResponse saved, WorkbenchDecisionResponse sent) =>
        saved.OwnAnswer || sent.OwnAnswer ? saved.OwnAnswer == sent.OwnAnswer && SameAnswer(saved, sent) : SameOptions(saved, sent);

    private static bool SameOptions(WorkbenchDecisionResponse left, WorkbenchDecisionResponse right) =>
        left.SelectedOptionIds.ToHashSet(StringComparer.Ordinal).SetEquals(right.SelectedOptionIds);

    private static string[] Words(string? text) =>
        (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The answer of a repeated save, or a refusal when the operation saved other answers; null for a new save.</summary>
    private WorkbenchDecisionResult? RepeatedSave(string projectName, string id, string operationId,
        IReadOnlyList<WorkbenchDecisionResponse> responses, WorkbenchMutationSnapshot snapshot)
    {
        if (snapshot.Descriptor["decision"] is not JsonObject receipt
            || receipt["outcome"]?.GetValue<string>() != "record-only"
            || receipt["operationId"]?.GetValue<string>() != operationId) return null;
        var saved = snapshot.Item.RecordedResponses;
        // The save kept the comments this request left out and set its own space before an added
        // paragraph, so the repeat is compared the same way.
        var sent = responses.Select(response => saved.FirstOrDefault(item => item.DecisionId == response.DecisionId) is { } stored
            && Words(stored.Comment).SequenceEqual(Words(response.Comment)) ? response with { Comment = stored.Comment } : response).ToArray();
        var repeated = WorkbenchDecisionContracts.KeepComments(saved, KeepOwnAnswers(saved, sent), "", "", keepOmitted: true).Responses;
        if (saved.Count != repeated.Count || repeated.Any(response =>
                saved.FirstOrDefault(item => item.DecisionId == response.DecisionId) is not { } stored
                || !SameAnswer(stored, response)))
            return Failure(id, operationId, "operation-id-conflict", "This operationId already saved different answers.");
        return new WorkbenchDecisionResult
        {
            Success = true,
            WorkbenchId = id,
            OperationId = operationId,
            Outcome = "record-only",
            DecisionStage = "succeeded",
            Revision = snapshot.Revision,
            Fingerprint = snapshot.Fingerprint,
            Responses = [.. saved],
            Idempotent = true,
            Recorded = new RecordedAnswers(snapshot.Item, saved,
                (receipt[ChangedAnswers] as JsonArray ?? []).Select(item => item!.GetValue<string>()).ToArray(),
                receipt["confirmedBy"]!.GetValue<string>(),
                DateTimeOffset.Parse(receipt["confirmedAt"]!.GetValue<string>(),
                    System.Globalization.CultureInfo.InvariantCulture).UtcDateTime,
                GateSource(projectName, snapshot, operationId)),
        };
    }

    private string GateSource(string projectName, WorkbenchMutationSnapshot snapshot, string operationId) =>
        StudioDecisionWriter.Source("dossier-gate", _decisions?.ProjectKey(projectName) ?? projectName,
            snapshot.EntryRelPath, operationId);

    /// <summary>
    /// Serializes on the target descriptor and then performs the single durable
    /// write. Without the gate the fingerprint check and the write are an
    /// unguarded check-then-act: two confirmations taken on the same revision
    /// would both pass the gate and the second would silently overwrite the
    /// first decision.
    /// </summary>
    /// <param name="revisionTaskKey">
    /// The card the caller resolved to run a rework revision; recorded in the
    /// receipt so the Dossier names the card that owes the revision.
    /// </param>
    /// <param name="revisionRoute">
    /// That card's route before the round. Confirmation only records the
    /// requested route; <see cref="RecordAppliedReworkRoute"/> records the old
    /// route after continue admission applies it.
    /// </param>
    public WorkbenchDecisionResult Confirm(
        string projectName, string id, ConfirmWorkbenchDecisionRequest body,
        string? revisionTaskKey = null, WorkbenchAgentRoute? revisionRoute = null)
    {
        if (!body.Confirmed)
            return Failure(id, body.OperationId, "validation",
                "The decision must be explicitly confirmed.");
        if (body.Outcome is "feature-spawn" or "rework")
        {
            if (body.CliType != null && !CliTypes.IsValid(body.CliType))
                return Failure(id, body.OperationId, "validation", "cliType is invalid.");
            if (body.Model is { Length: > 200 })
                return Failure(id, body.OperationId, "validation", "model must be at most 200 characters.");
            if (body.ThinkingLevel is { Length: > 80 })
                return Failure(id, body.OperationId, "validation", "thinkingLevel must be at most 80 characters.");
            if (body.RevisionPrompt is { Length: > 60_000 })
                return Failure(id, body.OperationId, "validation", "revisionPrompt must be at most 60000 characters.");
        }

        var gateKey = ConfirmGateKey(projectName, id);
        var writeGate = ConfirmGates.GetOrAdd(gateKey, _ => new SemaphoreSlim(1, 1));
        WorkbenchDecisionResult result;
        writeGate.Wait();
        try
        {
            result = ConfirmSerialized(projectName, id, body, revisionTaskKey, revisionRoute);
        }
        finally
        {
            writeGate.Release();
        }
        return result.Success ? result : RemoveUnlinkedCards(projectName, body, result);
    }

    /// <summary>
    /// The caller creates the card before it confirms. A confirmation that
    /// fails leaves that card without its Dossier link, so it is removed here
    /// and the owner is told what happened to it. A card a run already picked
    /// up is kept and named instead.
    /// </summary>
    private WorkbenchDecisionResult RemoveUnlinkedCards(
        string projectName, ConfirmWorkbenchDecisionRequest body, WorkbenchDecisionResult failure)
    {
        var ids = (body.SpawnedTaskIds ?? [])
            .Where(taskId => !string.IsNullOrWhiteSpace(taskId))
            .Select(taskId => taskId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (ids.Length == 0) return failure;
        if (_spawnedCards == null)
            return failure with
            {
                RetainedTaskIds = ids,
                Error = $"{failure.Error} The new task stays on the board without a Dossier link. Remove it before you try again.",
            };

        var removed = new List<string>();
        var retained = new List<string>();
        foreach (var taskId in ids)
        {
            var outcome = _spawnedCards.Remove(projectName, taskId);
            if (outcome is SpawnedCardRemoval.Removed or SpawnedCardRemoval.AlreadyGone) removed.Add(taskId);
            else retained.Add(taskId);
        }
        var keys = (body.SpawnedTaskKeys ?? []).Where(key => !string.IsNullOrWhiteSpace(key)).ToArray();
        var label = keys.Length == 1 ? $"task {keys[0].Trim()}" : "the new task";
        var note = retained.Count == 0
            ? $"Nothing was created: {label} was removed again."
            : $"{Capitalize(label)} stays on the board without a Dossier link because it could not be removed or a run already started it. Remove it before you try again.";
        return failure with
        {
            RemovedTaskIds = [.. removed],
            RetainedTaskIds = [.. retained],
            Error = $"{failure.Error} {note}",
        };
    }

    private static JsonObject RouteNode(WorkbenchAgentRoute route)
    {
        var node = new JsonObject();
        if (!string.IsNullOrWhiteSpace(route.CliType)) node["cliType"] = route.CliType.Trim();
        if (!string.IsNullOrWhiteSpace(route.Model)) node["model"] = route.Model.Trim();
        if (!string.IsNullOrWhiteSpace(route.ThinkingLevel)) node["thinkingLevel"] = route.ThinkingLevel.Trim();
        return node;
    }

    private static string Capitalize(string text) =>
        text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// The descriptor path the confirmation will write, normalized into a
    /// stable lock key. Falls back to the requested identity when nothing
    /// canonical resolves - <see cref="Gate"/> refuses that case anyway, the
    /// key only needs to be consistent.
    /// </summary>
    private string ConfirmGateKey(string projectName, string id)
    {
        var descriptorPath = _catalogue.ResolveCanonicalForMutation(projectName, id)?.DescriptorPath;
        if (descriptorPath == null) return $"unresolved:{projectName}/{id}";
        string full;
        try { full = Path.GetFullPath(descriptorPath); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            SilentCatch.Note(ex, "Dossier descriptor path could not be normalized for the write gate.");
            full = descriptorPath;
        }
        full = full.Replace('\\', '/').TrimEnd('/');
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    private WorkbenchDecisionResult ConfirmSerialized(
        string projectName, string id, ConfirmWorkbenchDecisionRequest body, string? revisionTaskKey,
        WorkbenchAgentRoute? revisionRoute)
    {
        var gate = Gate(projectName, id, body.OperationId, body.Outcome, body.Actor,
            body.ArchiveReason, body.Task, body.Responses,
            body.ExpectedRevision, body.ExpectedFingerprint, body.Request,
            body.SpawnedTaskKeys);
        if (gate.Failure != null) return gate.Failure;
        var snapshot = gate.Snapshot!;
        if (snapshot.Revision == null && snapshot.Fingerprint == null)
            return Failure(id, body.OperationId, "validation",
                "The Dossier has no readable revision or fingerprint provenance.");

        var recordOnly = body.Outcome == "record-only";
        var archive = body.Outcome == "archive";
        var rework = body.Outcome == "rework";
        var at = gate.At;
        var now = UtcText(at);
        var actor = body.Actor.Trim();
        var note = rework
            ? string.IsNullOrWhiteSpace(revisionTaskKey)
                ? "Revision requested"
                : $"Revision requested from {revisionTaskKey.Trim()}"
            : recordOnly ? "Recorded an open Dossier choice"
            : archive
                ? $"Archived: {body.ArchiveReason!.Trim()}"
                : $"Decided to build a feature: {gate.Draft!.Title.Trim()}";
        var spawned = (body.SpawnedTaskKeys ?? [])
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key.Trim())
            .ToArray();

        var descriptor = snapshot.Descriptor;
        var receipt = DecisionRecordService.Receipt(new DecisionReceiptInput
        {
            Outcome = body.Outcome,
            Action = rework ? "rework-requested" : recordOnly ? "recorded" : archive ? "archived" : "created-card",
            State = rework ? "pending" : "succeeded",
            OperationId = body.OperationId,
            SourceRevision = snapshot.Revision,
            SourceFingerprint = snapshot.Fingerprint,
            SourceEntryFingerprint = WorkbenchCatalogueService.ComputeEntryFingerprint(snapshot.EntryPath),
            At = now,
            Actor = actor,
            DecidedAt = rework ? null : now,
            SpawnedTaskKeys = spawned,
            Responses = gate.Responses!,
            CliType = body.CliType?.Trim(),
            Model = body.Model?.Trim(),
            ThinkingLevel = body.ThinkingLevel?.Trim(),
        });
        if (archive) receipt["reason"] = body.ArchiveReason!.Trim();
        else if (!rework && !recordOnly) receipt["taskDraft"] = JsonSerializer.SerializeToNode(gate.Draft, DraftJson);
        else
        {
            if (!string.IsNullOrWhiteSpace(body.Request)) receipt["request"] = body.Request.Trim();
            if (!string.IsNullOrWhiteSpace(revisionTaskKey)) receipt["revisionTaskKey"] = revisionTaskKey.Trim();
        }
        var changed = recordOnly ? ChangedDecisions(snapshot.Item, gate.Responses!) : [];
        if (recordOnly) receipt[ChangedAnswers] = new JsonArray(changed.Select(key => (JsonNode)key).ToArray());
        descriptor["decision"] = receipt;
        if (spawned.Length > 0)
        {
            var related = descriptor["relatedTaskKeys"] is JsonArray existing
                ? existing
                : [];
            var known = related
                .OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var key) ? key : null)
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => key!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in spawned)
                if (known.Add(key)) related.Add(key);
            descriptor["relatedTaskKeys"] = related;
        }

        if (snapshot.SchemaVersion >= 2)
        {
            // schema v2: the lifecycle projection is the visibility source.
            // Archive settles into "done" (projected as "archived"), a feature
            // decision into "decided" - the two settled states the catalogue
            // accepts for a succeeded receipt.
            var lifecycleState = rework || recordOnly
                ? snapshot.Item.LifecycleState ?? "review-requested"
                : archive ? "done" : "decided";
            descriptor["lifecycleState"] = lifecycleState;
            descriptor["editedBy"] = actor;
            descriptor["editedAt"] = now;
            if (descriptor["lifecycleHistory"] is not JsonArray history)
            {
                history = [];
                descriptor["lifecycleHistory"] = history;
            }
            history.Add(DecisionRecordService.HistoryEntry(lifecycleState, actor, now, note));
        }
        else
        {
            // schema v1 still carries most Dossiers. Its visibility hangs on
            // the flat status field; the receipt above rides along so a later
            // migration to v2 keeps the provenance.
            descriptor["status"] = rework || recordOnly ? "decision-pending" : archive ? "archived" : "decided";
            descriptor["updatedAt"] = now;
            descriptor["editedBy"] = actor;
            if (rework || recordOnly)
            {
                if (descriptor["lifecycleHistory"] is not JsonArray history)
                {
                    history = [];
                    descriptor["lifecycleHistory"] = history;
                }
                history.Add(DecisionRecordService.HistoryEntry("review-requested", actor, now, note));
            }
        }

        // Last check before the write, inside the gate: re-read the descriptor
        // and hold it against the caller's expectation. The gate keeps two
        // confirmations apart, this keeps any writer outside the gate (a git
        // checkout, an editor, a hand edit) from being overwritten by a
        // decision that was taken on bytes which no longer exist.
        var currentText = TryReadDescriptorText(snapshot.DescriptorPath);
        if (currentText == null
            || WorkbenchCatalogueService.ComputeDescriptorFingerprint(currentText)
                != snapshot.DescriptorFingerprint)
            return Failure(id, body.OperationId, "stale-revision",
                "The Dossier descriptor changed while the decision was being confirmed.");
        if (body.ExpectedFingerprint != null
            && WorkbenchCatalogueService.ComputeWorkbenchFingerprint(
                snapshot.DescriptorPath, snapshot.EntryPath) != body.ExpectedFingerprint)
            return Failure(id, body.OperationId, "stale-revision",
                "The Dossier content changed while the decision was being confirmed.");

        ManagedRepositoryMutationResult Commit() => _repositoryMutations.Execute(
            projectName,
            snapshot.Root,
            $"{ManagedRepositoryMutationService.DecisionReceiptOperationPrefix}{id}",
            $"chore(workbench): {(rework ? "request revision for" : archive ? "archive" : "record decision for")} {id}",
            [snapshot.DescriptorRelPath],
            () => _fileWriter.Write(snapshot.DescriptorPath, RepositoryTextLayout.IndentedJsonFor(
                snapshot.DescriptorPath, descriptor)));
        var mutation = default(ManagedRepositoryMutationResult)!;
        bool Save()
        {
            mutation = Commit();
            return mutation.Success;
        }
        var saved = _decisions is null ? Save() : _decisions.WriteAll(
            [new(GateSource(projectName, snapshot, body.OperationId), projectName, $"Dossier gate for {snapshot.Item.Title}",
                [new("feature-spawn", "Build the feature"), new("rework", "Request a revision"),
                    new("record-only", "Save answers"), new("archive", "Archive the Dossier")],
                StudioDecisionWriter.DossierPlace(snapshot.EntryRelPath, body.OperationId, "gate", spawned,
                    WorkbenchGoalService.ReadDescriptorGoals(System.Text.Json.JsonSerializer.SerializeToElement(descriptor))),
                StudioDecisionWriter.Step("dossier-gate", at, body.Outcome, body.Request ?? body.ArchiveReason ?? note,
                    actor, "owner"))], Save);
        if (!saved)
        {
            return Failure(id, body.OperationId, "write-failed",
                "The Dossier decision could not be saved. No decision was recorded. Try again or ask a Studio operator to check the project repository.");
        }

        var revision = mutation.CommitSha ?? snapshot.Revision;
        var currentStatus = rework || recordOnly ? "decision-pending" : archive ? "archived" : "decided";
        _notifier?.PublishDecisionRecorded(projectName, id, snapshot.Item.Status, currentStatus);

        return new WorkbenchDecisionResult
        {
            Success = true,
            WorkbenchId = id,
            OperationId = body.OperationId,
            Outcome = body.Outcome,
            DecisionStage = rework ? "pending" : archive ? "archived" : "succeeded",
            Revision = revision,
            Fingerprint = WorkbenchCatalogueService.ComputeWorkbenchFingerprint(
                snapshot.DescriptorPath, snapshot.EntryPath),
            SpawnedTaskKeys = spawned,
            Responses = gate.Responses!,
            TaskDraft = gate.Draft,
            Recorded = recordOnly
                ? new RecordedAnswers(snapshot.Item, gate.Responses!, changed, actor,
                    DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime,
                    GateSource(projectName, snapshot, body.OperationId))
                : null,
        };
    }

    /// <summary>Records the old route only after continue admission applied the requested route.</summary>
    public bool RecordAppliedReworkRoute(string projectName, string id, string operationId,
        WorkbenchAgentRoute? before, WorkbenchAgentRoute requested)
    {
        if (before == null || before.SameAs(before.After(requested))) return true;
        var gate = ConfirmGates.GetOrAdd(ConfirmGateKey(projectName, id), _ => new SemaphoreSlim(1, 1));
        gate.Wait();
        try
        {
            var snapshot = _catalogue.ResolveCanonicalForMutation(projectName, id);
            if (snapshot is null || snapshot.Dirty || snapshot.Descriptor["decision"] is not JsonObject receipt
                || receipt["operationId"]?.GetValue<string>() != operationId
                || receipt["outcome"]?.GetValue<string>() != "rework") return false;
            receipt["routeChangedFrom"] = RouteNode(before);
            return _repositoryMutations.Execute(projectName, snapshot.Root,
                $"{ManagedRepositoryMutationService.DecisionReceiptOperationPrefix}{id}-route",
                $"chore(workbench): record applied revision route for {id}",
                [snapshot.DescriptorRelPath],
                () => _fileWriter.Write(snapshot.DescriptorPath,
                    RepositoryTextLayout.IndentedJsonFor(snapshot.DescriptorPath, snapshot.Descriptor))).Success;
        }
        finally { gate.Release(); }
    }

    private sealed record GateResult(
        WorkbenchDecisionResult? Failure,
        WorkbenchMutationSnapshot? Snapshot = null,
        WorkbenchTaskDraft? Draft = null,
        List<WorkbenchDecisionResponse>? Responses = null,
        DateTime At = default);

    private static string UtcText(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    /// <summary>
    /// The shared admission check of both phases: payload shape, canonical
    /// ownership, idempotency, a clean working tree, and the caller's expected
    /// revision/fingerprint against the descriptor's current bytes.
    /// <paramref name="spawnedTaskKeys"/> only reaches this from
    /// <see cref="Confirm"/>; <see cref="Prepare"/> has no such field.
    /// </summary>
    private GateResult Gate(
        string projectName, string id, string operationId, string outcome, string actor,
        string? archiveReason, WorkbenchTaskDraft? task,
        IReadOnlyList<WorkbenchDecisionResponse> responses,
        string? expectedRevision, string? expectedFingerprint, string? request,
        string[]? spawnedTaskKeys = null)
    {
        if (!WorkbenchDecisionContracts.SafeOperationId(operationId))
            return new(Failure(id, operationId, "validation", "operationId is malformed."));
        if (outcome is not ("feature-spawn" or "archive" or "rework" or "record-only"))
            return new(Failure(id, operationId, "validation", $"Unsupported outcome '{outcome}'."));
        if (string.IsNullOrWhiteSpace(actor) || actor.Trim().Length > 120)
            return new(Failure(id, operationId, "validation", "actor is required."));
        var responsesError = WorkbenchDecisionContracts.ValidateResponses(
            responses,
            allowPartial: outcome is "rework" or "record-only");
        if (responsesError != null)
            return new(Failure(id, operationId, "validation", responsesError));

        WorkbenchTaskDraft? draft = null;
        if (outcome == "record-only")
        {
            if (task != null || !string.IsNullOrWhiteSpace(archiveReason))
                return new(Failure(id, operationId, "validation",
                    "A recorded choice cannot carry a task draft or archive reason."));
            // A note alone is an answer worth keeping (AGT-3875).
            if (!responses.Any(response => response.SelectedOptionIds.Count > 0
                    || !string.IsNullOrWhiteSpace(response.Comment)))
                return new(Failure(id, operationId, "validation",
                    "Select at least one decision option or write a note to save."));
            if (spawnedTaskKeys?.Any(key => !string.IsNullOrWhiteSpace(key)) == true)
                return new(Failure(id, operationId, "validation",
                    "A recorded choice cannot carry spawned task keys."));
        }
        else if (outcome == "archive")
        {
            if (string.IsNullOrWhiteSpace(archiveReason) || archiveReason.Trim().Length > 20_000)
                return new(Failure(id, operationId, "validation",
                    "archiveReason is required for an archive decision."));
            if (task != null)
                return new(Failure(id, operationId, "validation",
                    "An archive decision cannot carry a task draft."));
            // The read side refuses a settled archive receipt that carries
            // spawned keys, so accepting them here would write a descriptor
            // that can never be read back: the Dossier would be permanently
            // invalid. Refuse on the way in instead.
            if (spawnedTaskKeys != null
                && spawnedTaskKeys.Any(key => !string.IsNullOrWhiteSpace(key)))
                return new(Failure(id, operationId, "validation",
                    "An archive decision cannot carry spawned task keys."));
        }
        else if (outcome == "feature-spawn")
        {
            if (!string.IsNullOrWhiteSpace(archiveReason))
                return new(Failure(id, operationId, "validation",
                    "A feature decision cannot carry an archive reason."));
            var draftError = WorkbenchDecisionContracts.ValidateTaskDraft(task);
            if (draftError != null)
                return new(Failure(id, operationId, "validation", $"Feature decision {draftError}"));
            draft = task;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(archiveReason) || task != null)
                return new(Failure(id, operationId, "validation",
                    "A rework request cannot carry an archive reason or task draft."));
            if (request is { Length: > 20_000 })
                return new(Failure(id, operationId, "validation",
                    "A rework request must be at most 20000 characters."));
            if (string.IsNullOrWhiteSpace(request)
                && !responses.Any(response => !string.IsNullOrWhiteSpace(response.Comment)))
                return new(Failure(id, operationId, "validation",
                    "A rework request needs a request or a comment."));
            if (spawnedTaskKeys != null
                && spawnedTaskKeys.Any(key => !string.IsNullOrWhiteSpace(key)))
                return new(Failure(id, operationId, "validation",
                    "A rework request cannot carry spawned task keys."));
        }

        var snapshot = _catalogue.ResolveCanonicalForMutation(projectName, id);
        if (snapshot == null)
            return new(Failure(id, operationId, "not-canonical",
                "No single canonical Dossier descriptor owns this id."));

        var stored = snapshot.Item.Decision;
        if (stored is { State: "succeeded" } && stored.Outcome != "record-only")
            return stored.OperationId == operationId
                ? new(new WorkbenchDecisionResult
                {
                    Success = true,
                    WorkbenchId = id,
                    OperationId = operationId,
                    Outcome = stored.Outcome,
                    DecisionStage = stored.Outcome == "archive" ? "archived" : "succeeded",
                    Revision = snapshot.Revision,
                    Fingerprint = snapshot.Fingerprint,
                    SpawnedTaskKeys = stored.SpawnedTaskKeys,
                    Responses = stored.Responses,
                    Idempotent = true,
                })
                : new(Failure(id, operationId, "already-settled",
                    "This Dossier already carries a settled decision."));
        if (outcome == "record-only"
            && RepeatedSave(projectName, id, operationId, responses, snapshot) is { } repeated)
            return new(repeated);
        if (snapshot.Item.Status is "decided" or "documented" or "archived")
            return new(Failure(id, operationId, "already-settled",
                "This Dossier already carries a settled decision."));
        if (_catalogue.OperationIdOwnedByAnotherWorkbench(projectName, operationId, id))
            return new(Failure(id, operationId, "operation-id-conflict",
                "This operationId belongs to a different Dossier."));
        if (snapshot.Dirty)
            return new(Failure(id, operationId, "dirty-descriptor",
                "Commit the Dossier descriptor and artifact before deciding."));
        var staleness = WorkbenchDecisionContracts.StalenessError(
            expectedRevision, expectedFingerprint, snapshot.Revision, snapshot.Fingerprint);
        if (staleness != null)
            return new(Failure(id, operationId, "stale-revision", staleness));

        var at = _time.GetUtcNow().UtcDateTime;
        var (written, commentError) = WorkbenchDecisionContracts.KeepComments(snapshot.Item.RecordedResponses,
            KeepOwnAnswers(snapshot.Item.RecordedResponses, responses), actor.Trim(), UtcText(at), keepOmitted: outcome == "record-only");
        // The added paragraph may pass the length limit only together with the earlier text.
        commentError ??= WorkbenchDecisionContracts.ValidateResponses(written, allowPartial: true);
        if (commentError != null)
            return new(Failure(id, operationId, "validation", commentError));

        written = written.ConvertAll(response => response with { AnsweredAt = AnsweredAt(snapshot.Item, response, UtcText(at)) });
        return new(null, snapshot, draft, written, at);
    }

    private static string? TryReadDescriptorText(string descriptorPath)
    {
        try
        {
            return File.ReadAllText(descriptorPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "Dossier descriptor could not be re-read before the decision write.");
            return null;
        }
    }

    private static WorkbenchDecisionResult Failure(
        string id, string operationId, string code, string error) =>
        new()
        {
            Success = false,
            ErrorCode = code,
            Error = error,
            WorkbenchId = id,
            OperationId = operationId,
        };
}
