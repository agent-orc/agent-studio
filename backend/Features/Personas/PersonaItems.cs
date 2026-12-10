using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Watcher;

namespace AgentStudio.Personas;

public static class PersonaItemKinds
{
    public const string Finding = "finding";
    public const string Proposal = "proposal";
    public const string DecisionRequest = "decision-request";
    public const string Objection = "objection";
    public const string ReportLine = "report-line";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(
        [Finding, Proposal, DecisionRequest, Objection, ReportLine], StringComparer.Ordinal);
}

/// <summary>Item states. Open, draft and deferred items still take an owner decision.</summary>
public static class PersonaItemStates
{
    public static bool IsDecidable(string state) => state is "open" or "draft" or "deferred";
}

public sealed record PersonaEvidenceV1(string Ref, bool Measured = false);
public sealed record PersonaItemDraftV1(string Kind, string Title, string Body, string? Project,
    IReadOnlyList<PersonaEvidenceV1> Evidence, int Impact, int Urgency, double Confidence,
    string FingerprintKey, DateTime? DeadlineUtc = null, bool DraftCard = false,
    IReadOnlyList<string>? Options = null, string? RecommendedOption = null,
    string? DossierKey = null, string? DossierSection = null,
    string? DraftTitle = null, string? DraftPrompt = null, string? Area = null)
{
    public string? Summary { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? GoalKeys { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HardLimitConflict { get; init; }
}
public sealed record PersonaItemChangeV1(DateTime AtUtc, int PreviousImportance, int Importance,
    string Reason, string OccurrenceKey, int? ManagerAdjustment = null)
{
    public int? Floor { get; init; }
}
public sealed record PersonaItemV1(string Id, string PersonaId, string RoleId, string Kind,
    string Title, string Body, string? Project, IReadOnlyList<PersonaEvidenceV1> Evidence,
    int Impact, int Urgency, double Confidence, int Floor, int Importance,
    string Fingerprint, string State, DateTime CreatedAtUtc, DateTime UpdatedAtUtc,
    IReadOnlyList<PersonaItemChangeV1> History, DateTime? DeadlineUtc = null,
    bool DraftCard = false, IReadOnlyList<string>? Options = null, string? RecommendedOption = null,
    string? DossierKey = null, string? DossierSection = null,
    string? DraftTitle = null, string? DraftPrompt = null, string? Area = null,
    DateTime? DeferredUntilUtc = null, string? PromotedTaskKey = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstanceId { get; init; }
    public string? Summary { get; init; }
    public int ActivationRevision { get; init; }
    public DateTime? FirstPublishedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PersonaDecisionOutcomeV1? DecisionOutcome { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MeasuredResult { get; init; }
}

public static class PersonaImportanceService
{
    public static double CapConfidence(double requested, IReadOnlyList<PersonaEvidenceV1> evidence)
    {
        var distinct = evidence.Select(e => e.Ref).Distinct(StringComparer.Ordinal).Count();
        var cap = distinct == 0 ? 0.5 : distinct == 1 ? 0.7 : evidence.Any(e => e.Measured) ? 1.0 : 0.5;
        return Math.Min(requested, cap);
    }

    public static int Score(int impact, int urgency, double confidence, int floor = 0)
    {
        if (impact is < 1 or > 5 || urgency is < 1 or > 5 ||
            !double.IsFinite(confidence) || confidence is < 0 or > 1 || floor is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(impact), "Importance factors are out of range.");
        var computed = (int)Math.Round(100d * impact * urgency / 25d * (0.5 + 0.5 * confidence),
            MidpointRounding.AwayFromZero);
        return Math.Clamp(Math.Max(computed, floor), 0, 100);
    }

    public static int Urgency(DateTime now, DateTime created, DateTime? deadline, int stated)
    {
        if (deadline is { } due)
        {
            var remaining = due - now;
            return Math.Max(stated, remaining <= TimeSpan.Zero ? 5
                : remaining <= TimeSpan.FromDays(1) ? 4
                : remaining <= TimeSpan.FromDays(7) ? 3
                : remaining <= TimeSpan.FromDays(30) ? 2 : 1);
        }
        return Math.Min(5, Math.Max(stated, 1 + (int)((now - created).TotalDays / 7)));
    }

    public static int DescriptorFloor(PersonaDescriptorV1 descriptor, string fact)
    {
        foreach (var rule in descriptor.Floors)
        {
            var split = rule.LastIndexOf(':');
            if (split > 0 && rule[..split] == fact && int.TryParse(rule[(split + 1)..], out var value))
                return Math.Clamp(value, 0, 100);
        }
        return 0;
    }
}

public static class PersonaFingerprint
{
    internal static string RefusalKey(string occurrenceKey) => "stub:" + occurrenceKey;

    internal static bool IsRefusal(PersonaItemV1 item) =>
        item.Kind == PersonaItemKinds.ReportLine && item.History.FirstOrDefault() is { } first &&
        item.Fingerprint == WatcherFingerprint.Compute("persona", "_workspace", RefusalKey(first.OccurrenceKey).ToLowerInvariant());

    public static string Compute(PersonaItemDraftV1 draft, PersonaGroundsV1? grounds = null)
    {
        if (draft.FingerprintKey.StartsWith("ops:", StringComparison.Ordinal))
            return draft.FingerprintKey;
        var caseFingerprint = grounds?.Sources.FirstOrDefault(source =>
            source.Kind == "watcher-case" && source.Fingerprint is not null &&
            draft.Evidence.Any(e => e.Ref == source.Ref))?.Fingerprint;
        return caseFingerprint ?? WatcherFingerprint.Compute("persona", draft.Project ?? "_workspace",
            draft.FingerprintKey.Trim().ToLowerInvariant());
    }
}

/// <summary>Application-owned items. One fingerprint has one lifecycle and an append-only score history.</summary>
public sealed class PersonaItemStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _root;
    private readonly Dictionary<string, List<PersonaItemV1>> _states = new(StringComparer.Ordinal);

    public PersonaItemStore(IConfiguration configuration) : this(
        string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
            : Path.Combine(configuration["TaskRepository"]!, ".metadata", "persona-items")) { }
    public PersonaItemStore(string? root) => _root = root;

    internal string? GoalDecisionDirectory => _root is null ? null : Path.Combine(_root, "goal-decisions");

    public IReadOnlyList<PersonaItemV1> List(string workspaceId)
    {
        lock (_gate)
        {
            // Legacy stores may contain several published copies of a refusal.
            // Keep the most recent copy in the collection and retain old IDs for direct reads.
            var seen = new HashSet<(string? InstanceId, string Fingerprint)>();
            return Load(workspaceId).AsEnumerable().Reverse()
                .Where(item => !PersonaFingerprint.IsRefusal(item) || seen.Add((item.InstanceId, item.Fingerprint)))
                .Reverse().ToArray();
        }
    }

    public PersonaItemV1 Upsert(string workspaceId, string personaId, string roleId,
        string occurrenceKey, PersonaItemDraftV1 draft, int floor, DateTime now,
        PersonaGroundsV1? grounds = null, bool replaySafe = false)
    {
        var fingerprint = PersonaFingerprint.Compute(draft, grounds);
        var instanceId = PersonaActivationStore.InstanceKey(workspaceId, personaId);
        var refusal = draft.Kind == PersonaItemKinds.ReportLine
            && draft.FingerprintKey == PersonaFingerprint.RefusalKey(occurrenceKey);
        lock (_gate)
        {
            var items = Load(workspaceId).ToList();
            var confidence = PersonaImportanceService.CapConfidence(draft.Confidence, draft.Evidence);
            if (replaySafe)
            {
                foreach (var delivered in items.Where(i => i.InstanceId == instanceId && i.Kind == draft.Kind && i.Fingerprint == fingerprint))
                {
                    var change = delivered.History.FirstOrDefault(c => c.OccurrenceKey == occurrenceKey &&
                        (c.AtUtc == now || roleId == FleetOperatorPolicy.RoleId));
                    if (change is null) continue;
                    // The pending completion still has its validated draft. Rebuild its finding
                    // for publication while keeping any later updates in the item store.
                    return ApplyDraftContent(delivered, draft, confidence) with
                    {
                        // Older history only bounds the original floor by the recorded score.
                        Floor = change.Floor ?? Math.Min(delivered.Floor, change.Importance),
                        Importance = change.Importance,
                        UpdatedAtUtc = change.AtUtc,
                        History = [.. delivered.History.TakeWhile(c => c != change), change],
                    };
                }
            }
            bool Matches(PersonaItemV1 i) => i.Kind == draft.Kind && i.Fingerprint == fingerprint
                && i.InstanceId == instanceId
                && (PersonaItemStates.IsDecidable(i.State) || refusal && i.State == "published");
            var priorIndex = refusal ? items.FindLastIndex(Matches) : items.FindIndex(Matches);
            var score = PersonaImportanceService.Score(draft.Impact, draft.Urgency, confidence, floor);
            PersonaItemV1 item;
            if (priorIndex >= 0)
            {
                var previous = items[priorIndex];
                if (refusal && (previous.UpdatedAtUtc > now
                    || previous.UpdatedAtUtc == now && previous.Body == draft.Body))
                    return previous;
                var effectiveFloor = Math.Max(floor, previous.Floor);
                score = Math.Clamp(score + ManagerAdjustment(previous), effectiveFloor, 100);
                item = ApplyDraftContent(previous, draft, confidence) with {
                    Floor = effectiveFloor, Importance = score, UpdatedAtUtc = now,
                    History = refusal ? previous.History
                        : [.. previous.History, new PersonaItemChangeV1(now, previous.Importance,
                            score, "finding-updated", occurrenceKey) { Floor = effectiveFloor }] };
                items[priorIndex] = item;
            }
            else
            {
                item = new PersonaItemV1("pit_" + Guid.CreateVersion7().ToString("N"), personaId, roleId,
                    draft.Kind, draft.Title, draft.Body, draft.Project, draft.Evidence, draft.Impact,
                    draft.Urgency, confidence, floor, score, fingerprint,
                    draft.Kind == PersonaItemKinds.Proposal ? "draft" : draft.Kind == PersonaItemKinds.ReportLine ? "published" : "open",
                    now, now, [new PersonaItemChangeV1(now, 0, score, "created", occurrenceKey) { Floor = floor }],
                    draft.DeadlineUtc, draft.DraftCard, draft.Options, draft.RecommendedOption,
                    draft.DossierKey, draft.DossierSection, draft.DraftTitle, draft.DraftPrompt,
                    draft.Area)
                {
                    InstanceId = instanceId,
                    ActivationRevision = grounds?.ActivationRevision ?? 0,
                    FirstPublishedAtUtc = now,
                    Summary = draft.Summary,
                };
                items.Add(item);
            }
            Save(workspaceId, items);
            _states[workspaceId] = items;
            return item;
        }
    }

    private static PersonaItemV1 ApplyDraftContent(PersonaItemV1 item, PersonaItemDraftV1 draft, double confidence) => item with
    {
        Title = draft.Title, Body = draft.Body, Evidence = draft.Evidence,
        Impact = draft.Impact, Urgency = draft.Urgency, Confidence = confidence,
        DossierKey = draft.DossierKey, DossierSection = draft.DossierSection, DraftTitle = draft.DraftTitle,
        DraftPrompt = draft.DraftPrompt, Area = draft.Area, Summary = draft.Summary,
        DraftCard = draft.DraftCard, Options = draft.Options, RecommendedOption = draft.RecommendedOption,
        DeadlineUtc = draft.DeadlineUtc,
    };

    public PersonaItemV1? Find(string workspaceId, string itemId)
    {
        lock (_gate) return Load(workspaceId).FirstOrDefault(item => item.Id == itemId);
    }

    public PersonaItemV1 Adjust(string workspaceId, string itemId, int adjustment,
        string reason, string actor, DateTime now)
    {
        if (adjustment is < -15 or > 15 || adjustment == 0)
            throw new PersonaManagerRefusal("adjustment-out-of-bounds");
        if (string.IsNullOrWhiteSpace(reason))
            throw new PersonaManagerRefusal("reason-required");
        lock (_gate)
        {
            var items = Load(workspaceId);
            var index = items.FindIndex(i => i.Id == itemId);
            if (index < 0 || !PersonaItemStates.IsDecidable(items[index].State))
                throw new PersonaManagerRefusal("item-not-open");
            var old = items[index];
            var score = Math.Clamp(old.Importance + adjustment, old.Floor, 100);
            if (score != old.Importance + adjustment)
                throw new PersonaManagerRefusal("importance-floor-or-ceiling");
            var next = old with { Importance = score, UpdatedAtUtc = now,
                History = [.. old.History, new PersonaItemChangeV1(now, old.Importance,
                    score, "manager-adjustment:" + reason.Trim(), actor, adjustment)] };
            items[index] = next;
            Save(workspaceId, items);
            return next;
        }
    }

    public PersonaItemV1 UndoManagerItem(string workspaceId, string itemId,
        int? expectedImportance, int? restoreImportance, bool unaccept, string actor, DateTime now,
        bool unexpire = false)
    {
        lock (_gate)
        {
            var items = Load(workspaceId);
            var index = items.FindIndex(i => i.Id == itemId);
            if (index < 0) throw new PersonaManagerRefusal("item-not-found");
            var old = items[index];
            if (unaccept && old.State != "accepted" || unexpire && old.State != "expired")
                throw new PersonaManagerRefusal("undo-state-changed");
            var adjustmentToRemove = expectedImportance is { } expected && restoreImportance is { } restore
                ? expected - restore : 0;
            if (expectedImportance is { } expectedScore && old.Importance != expectedScore)
                throw new PersonaManagerRefusal("undo-state-changed");
            if (adjustmentToRemove != 0 && ManagerAdjustment(old) == 0)
                throw new PersonaManagerRefusal("undo-state-changed");
            var nextAdjustment = ManagerAdjustment(old) - adjustmentToRemove;
            var score = adjustmentToRemove == 0 ? restoreImportance ?? old.Importance
                : Math.Clamp(PersonaImportanceService.Score(old.Impact, old.Urgency,
                    old.Confidence, old.Floor) + nextAdjustment, old.Floor, 100);
            if (score < old.Floor) throw new PersonaManagerRefusal("importance-floor-or-ceiling");
            var next = old with { Importance = score,
                State = unaccept ? "draft" : unexpire ? "open" : old.State,
                DecisionOutcome = unaccept ? null : old.DecisionOutcome,
                MeasuredResult = unaccept ? null : old.MeasuredResult,
                PromotedTaskKey = unaccept ? null : old.PromotedTaskKey,
                UpdatedAtUtc = now,
                History = [.. old.History, new PersonaItemChangeV1(now, old.Importance,
                    score, adjustmentToRemove == 0 ? "owner-undo"
                        : "owner-undo-adjustment", actor,
                    adjustmentToRemove == 0 ? null : -adjustmentToRemove)] };
            items[index] = next;
            Save(workspaceId, items);
            return next;
        }
    }

    /// <summary>
    /// Records an owner decision that <see cref="PersonaProposalLifecycle"/> has already applied.
    /// Returns null when another decision closed the item first.
    /// </summary>
    public PersonaItemV1? RecordDecision(string workspaceId, string itemId, string outcome, string reason,
        DateTime now, DateTime? deferredUntil = null, string? promotedTaskKey = null,
        string? actor = null, string? measuredResult = null)
    {
        lock (_gate)
        {
            var items = Load(workspaceId).ToList();
            var index = items.FindIndex(item => item.Id == itemId);
            if (index < 0) throw new KeyNotFoundException("Persona item not found.");
            var current = items[index];
            if (!PersonaItemStates.IsDecidable(current.State)) return null;
            var updated = current with { State = outcome, UpdatedAtUtc = now,
                DeferredUntilUtc = deferredUntil, PromotedTaskKey = promotedTaskKey ?? current.PromotedTaskKey,
                DecisionOutcome = PersonaDecisionV1.Includes(current) && outcome != "deferred"
                    ? new(outcome == "resolved" ? "changed" : outcome, reason, actor, now) : null,
                MeasuredResult = PersonaDecisionV1.Includes(current) && outcome != "deferred" ? measuredResult : null,
                History = [.. current.History, new PersonaItemChangeV1(now, current.Importance,
                    current.Importance, "owner-" + outcome, reason)] };
            items[index] = updated;
            Save(workspaceId, items);
            _states[workspaceId] = items;
            return updated;
        }
    }

    public IReadOnlyList<PersonaItemV1> RecomputeOpen(string workspaceId, DateTime now)
    {
        lock (_gate)
        {
            var items = Load(workspaceId);
            var changed = new List<PersonaItemV1>();
            for (var n = 0; n < items.Count; n++)
            {
                var item = items[n];
                if (item.State is not ("open" or "draft")) continue;
                var urgency = PersonaImportanceService.Urgency(now, item.CreatedAtUtc, item.DeadlineUtc, item.Urgency);
                var score = Math.Clamp(PersonaImportanceService.Score(item.Impact, urgency,
                    item.Confidence, item.Floor) + ManagerAdjustment(item), item.Floor, 100);
                if (score == item.Importance && urgency == item.Urgency) continue;
                items[n] = item with { Urgency = urgency, Importance = score, UpdatedAtUtc = now,
                    History = [.. item.History, new PersonaItemChangeV1(now, item.Importance, score,
                        "urgency-recomputed", "sweep")] };
                changed.Add(items[n]);
            }
            if (changed.Count > 0) Save(workspaceId, items);
            return changed;
        }
    }

    public IReadOnlyList<PersonaItemV1> ExpireStaleDecisionRequests(string workspaceId, DateTime now)
    {
        lock (_gate)
        {
            var items = Load(workspaceId);
            var expired = new List<PersonaItemV1>();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                if (item.Kind != PersonaItemKinds.DecisionRequest || item.State != "open"
                    || item.DeadlineUtc is null || item.DeadlineUtc > now) continue;
                var next = item with { State = "expired", UpdatedAtUtc = now,
                    History = [.. item.History, new PersonaItemChangeV1(now, item.Importance,
                        item.Importance, "decision-request-expired", "manager-sweep")] };
                items[index] = next;
                expired.Add(next);
            }
            if (expired.Count > 0) Save(workspaceId, items);
            return expired;
        }
    }

    private static int ManagerAdjustment(PersonaItemV1 item) =>
        item.History.Sum(change => change.ManagerAdjustment ?? 0);

    private List<PersonaItemV1> Load(string workspaceId)
    {
        if (_states.TryGetValue(workspaceId, out var state)) return state;
        var path = PathFor(workspaceId);
        state = path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize<List<PersonaItemV1>>(File.ReadAllText(path), Json) ?? [] : [];
        return _states[workspaceId] = state.Select(item => item.InstanceId is not null ? item : item with
        {
            InstanceId = PersonaActivationStore.InstanceKey(workspaceId, item.PersonaId),
        }).ToList();
    }

    private void Save(string workspaceId, List<PersonaItemV1> items)
    {
        if (PathFor(workspaceId) is not { } path) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(items, Json));
        File.Move(temp, path, true);
    }

    private string? PathFor(string id)
    {
        if (_root is null) return null;
        if (!PersonaSlug.Pattern().IsMatch(id)) throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, id + ".json");
    }
}
