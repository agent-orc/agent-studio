using AgentStudio.DecisionRecords;
using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Watcher;

namespace AgentStudio.TeamMembers;

public static class TeamMemberItemKinds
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
public static class TeamMemberItemStates
{
    public static bool IsDecidable(string state) => state is "open" or "draft" or "deferred";
}

public sealed record TeamMemberEvidenceV1(string Ref, bool Measured = false);
public sealed record TeamMemberItemDraftV1(string Kind, string Title, string Body, string? Project,
    IReadOnlyList<TeamMemberEvidenceV1> Evidence, int Impact, int Urgency, double Confidence,
    string FingerprintKey, DateTime? DeadlineUtc = null, bool DraftCard = false,
    IReadOnlyList<string>? Options = null, string? RecommendedOption = null,
    string? DossierKey = null, string? DossierSection = null,
    string? DraftTitle = null, string? DraftPrompt = null, string? Area = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FindingId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DecisionCitationV1>? Citations { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesignWalkProposalEvidence? DesignWalk { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? EnvironmentPaths { get; init; }
    /// <summary>What each option of a decision request leads to, in the order of the options.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? OptionNotes { get; init; }
    public string? Summary { get; init; }
    /// <summary>AGT-5424: the loss and target the card of an accepted draft carries.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SetImprovementRequest? Improvement { get; init; }
    /// <summary>AGT-5598: the lesson an accepted proposal of the improvement scout writes to its card.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImprovementLessonProposal? Lesson { get; init; }
    /// <summary>AGT-5598: the earlier improvement card whose change a draft of the improvement scout repeats or adapts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelCard { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? GoalKeys { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HardLimitConflict { get; init; }
}
public sealed record TeamMemberItemChangeV1(DateTime AtUtc, int PreviousImportance, int Importance,
    string Reason, string OccurrenceKey, int? ManagerAdjustment = null)
{
    public int? Floor { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
}
public sealed record TeamMemberItemV1(string Id, string TeamMemberId, string RoleId, string Kind,
    string Title, string Body, string? Project, IReadOnlyList<TeamMemberEvidenceV1> Evidence,
    int Impact, int Urgency, double Confidence, int Floor, int Importance,
    string Fingerprint, string State, DateTime CreatedAtUtc, DateTime UpdatedAtUtc,
    IReadOnlyList<TeamMemberItemChangeV1> History, DateTime? DeadlineUtc = null,
    bool DraftCard = false, IReadOnlyList<string>? Options = null, string? RecommendedOption = null,
    string? DossierKey = null, string? DossierSection = null,
    string? DraftTitle = null, string? DraftPrompt = null, string? Area = null,
    DateTime? DeferredUntilUtc = null, string? PromotedTaskKey = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstanceId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DesignWalkProposalEvidence? DesignWalk { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? EnvironmentPaths { get; init; }
    /// <summary>What each option of a decision request leads to, in the order of the options.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? OptionNotes { get; init; }
    public string? Summary { get; init; }
    /// <summary>AGT-5424: the loss and target the card of an accepted draft carries.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SetImprovementRequest? Improvement { get; init; }
    /// <summary>AGT-5598: the lesson an accepted proposal of the improvement scout writes to its card.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImprovementLessonProposal? Lesson { get; init; }
    public int ActivationRevision { get; init; }
    public DateTime? FirstPublishedAtUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TeamMemberDecisionOutcomeV1? DecisionOutcome { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MeasuredResult { get; init; }
}

public static class TeamMemberImportanceService
{
    public static double CapConfidence(double requested, IReadOnlyList<TeamMemberEvidenceV1> evidence)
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

    public static int DescriptorFloor(TeamMemberDescriptorV1 descriptor, string fact)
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

public static class TeamMemberFingerprint
{
    internal static string RefusalKey(string occurrenceKey) => "stub:" + occurrenceKey;

    internal static bool IsRefusal(TeamMemberItemV1 item) =>
        item.Kind == TeamMemberItemKinds.ReportLine && item.History.FirstOrDefault() is { } first &&
        item.Fingerprint == WatcherFingerprint.Compute(TeamMemberDataNames.LegacyKind, "_workspace", RefusalKey(first.OccurrenceKey).ToLowerInvariant());

    public static string Compute(TeamMemberItemDraftV1 draft, TeamMemberGroundsV1? grounds = null)
    {
        if (draft.FindingId is { } finding)
            return WatcherFingerprint.Compute(TeamMemberDataNames.LegacyKind, draft.Project ?? "_workspace",
                $"{draft.Kind}:{finding}:{draft.FingerprintKey.Trim().ToLowerInvariant()}");
        if (draft.EnvironmentPaths is { } paths)
            return WatcherFingerprint.Compute(TeamMemberDataNames.LegacyKind, draft.Project ?? "_workspace",
                JsonSerializer.Serialize(new { draft.Kind, draft.Title, draft.Body, Paths = paths.Order(StringComparer.Ordinal) }));
        if (draft.FingerprintKey.StartsWith("ops:", StringComparison.Ordinal))
            return draft.FingerprintKey;
        // A lesson belongs to its card, whatever Watcher case it cites.
        var caseFingerprint = draft.Lesson is not null ? null : grounds?.Sources.FirstOrDefault(source =>
            source.Kind == "watcher-case" && source.Fingerprint is not null &&
            draft.Evidence.Any(e => e.Ref == source.Ref))?.Fingerprint;
        return caseFingerprint ?? WatcherFingerprint.Compute(TeamMemberDataNames.LegacyKind, draft.Project ?? "_workspace",
            draft.FingerprintKey.Trim().ToLowerInvariant());
    }
}

/// <summary>Application-owned items. One fingerprint has one lifecycle and an append-only score history.</summary>
public sealed class TeamMemberItemStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _root;
    private readonly StudioDecisionStore? _decisions;
    private readonly Dictionary<string, List<TeamMemberItemV1>> _states = new(StringComparer.Ordinal);

    public TeamMemberItemStore(IConfiguration configuration, StudioDecisionStore decisions)
        : this(configuration) => _decisions = decisions;

    internal TeamMemberItemStore(IConfiguration configuration) : this(
        string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
            : TeamMemberStorageFolders.Migrate(Path.Combine(configuration["TaskRepository"]!, ".metadata", "team-member-items"))) { }
    public TeamMemberItemStore(string? root) => _root = root;

    internal string? GoalDecisionDirectory => _root is null ? null : Path.Combine(_root, "goal-decisions");

    public IReadOnlyList<TeamMemberItemV1> List(string workspaceId)
    {
        lock (_gate)
        {
            // Legacy stores may contain several published copies of a refusal.
            // Keep the most recent copy in the collection and retain old IDs for direct reads.
            var seen = new HashSet<(string? InstanceId, string Fingerprint)>();
            return Load(workspaceId).AsEnumerable().Reverse()
                .Where(item => !TeamMemberFingerprint.IsRefusal(item) || seen.Add((item.InstanceId, item.Fingerprint)))
                .Reverse().ToArray();
        }
    }

    public TeamMemberItemV1 Upsert(string workspaceId, string teamMemberId, string roleId,
        string occurrenceKey, TeamMemberItemDraftV1 draft, int floor, DateTime now,
        TeamMemberGroundsV1? grounds = null, bool replaySafe = false, bool shadow = false,
        string? model = null, string? thinkingLevel = null)
    {
        var fingerprint = TeamMemberFingerprint.Compute(draft, grounds);
        var instanceId = TeamMemberActivationStore.InstanceKey(workspaceId, teamMemberId);
        var refusal = draft.Kind == TeamMemberItemKinds.ReportLine
            && draft.FingerprintKey == TeamMemberFingerprint.RefusalKey(occurrenceKey);
        lock (_gate)
        {
            var items = Load(workspaceId).ToList();
            var confidence = TeamMemberImportanceService.CapConfidence(draft.Confidence, draft.Evidence);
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
            bool Matches(TeamMemberItemV1 i) => i.Kind == draft.Kind && i.Fingerprint == fingerprint
                && i.InstanceId == instanceId
                && (TeamMemberItemStates.IsDecidable(i.State) || refusal && i.State == "published");
            var priorIndex = refusal ? items.FindLastIndex(Matches) : items.FindIndex(Matches);
            var score = TeamMemberImportanceService.Score(draft.Impact, draft.Urgency, confidence, floor);
            TeamMemberItemV1 item;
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
                        : [.. previous.History, new TeamMemberItemChangeV1(now, previous.Importance,
                            score, "finding-updated", occurrenceKey) { Floor = effectiveFloor }] };
                items[priorIndex] = item;
            }
            else
            {
                item = new TeamMemberItemV1("pit_" + Guid.CreateVersion7().ToString("N"), teamMemberId, roleId,
                    draft.Kind, draft.Title, draft.Body, draft.Project, draft.Evidence, draft.Impact,
                    draft.Urgency, confidence, floor, score, fingerprint,
                    draft.Kind == TeamMemberItemKinds.Proposal ? "draft" : draft.Kind == TeamMemberItemKinds.ReportLine ? "published" : "open",
                    now, now, [new TeamMemberItemChangeV1(now, 0, score, "created", occurrenceKey) { Floor = floor }],
                    draft.DeadlineUtc, draft.DraftCard, draft.Options, draft.RecommendedOption,
                    draft.DossierKey, draft.DossierSection, draft.DraftTitle, draft.DraftPrompt,
                    draft.Area)
                {
                    InstanceId = instanceId,
                    ActivationRevision = grounds?.ActivationRevision ?? 0,
                    EnvironmentPaths = draft.EnvironmentPaths,
                    OptionNotes = draft.OptionNotes,
                    FirstPublishedAtUtc = now,
                    Summary = draft.Summary,
                    DesignWalk = draft.DesignWalk,
                    Improvement = draft.Improvement,
                    Lesson = draft.Lesson,
                };
                items.Add(item);
            }
            bool Link(string? id)
            {
                if (id is not null)
                {
                    item = item with { DecisionId = id };
                    items[priorIndex >= 0 ? priorIndex : items.Count - 1] = item;
                }
                Save(workspaceId, items);
                return true;
            }

            if (_decisions is not null && grounds?.DecisionReadSources is { } sources && TeamMemberDecisionV1.Includes(item))
            {
                var step = new StudioDecisionStep("team-member-recommendation", now, StudioDecisionStatuses.Open,
                    draft.RecommendedOption, draft.Body,
                    [new StudioDecisionDecider("team-member", instanceId, draft.RecommendedOption ?? draft.Kind, now, shadow)
                        .WithSources(sources, draft.Citations).WithRun(StudioRunIds.TeamMember(workspaceId, occurrenceKey))
                        with { Model = model, ThinkingLevel = thinkingLevel }]);
                var operation = StudioDecisionWriter.Source("occurrence", occurrenceKey);
                if (item.DecisionId is { } existingId)
                    _decisions.Append(existingId, operation, step, Link, goalKeys: draft.GoalKeys);
                else
                    _decisions.Create(StudioDecisionWriter.Source("team-member-item", workspaceId, instanceId,
                            occurrenceKey, draft.Kind, fingerprint),
                        item.Project, item.Title, RecordOptions(draft.Options),
                        new StudioDecisionPlaces
                        {
                            TeamMemberIds = [instanceId],
                            GoalKeys = draft.GoalKeys ?? [],
                            CardKeys = draft.Evidence.Where(e => e.Ref.StartsWith("card:", StringComparison.Ordinal))
                                .Select(e => e.Ref[5..]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                        }, step, Link, operation: operation);
            }
            else
                Link(null);
            _states[workspaceId] = items;
            return item;
        }
    }

    private static StudioDecisionOption[] RecordOptions(IReadOnlyList<string>? options) =>
        options?.Select(option => new StudioDecisionOption(option, option)).ToArray() ?? [];

    private static TeamMemberItemV1 ApplyDraftContent(TeamMemberItemV1 item, TeamMemberItemDraftV1 draft, double confidence) => item with
    {
        Title = draft.Title, Body = draft.Body, Evidence = draft.Evidence,
        Impact = draft.Impact, Urgency = draft.Urgency, Confidence = confidence,
        DossierKey = draft.DossierKey, DossierSection = draft.DossierSection, DraftTitle = draft.DraftTitle,
        DraftPrompt = draft.DraftPrompt, Area = draft.Area, Summary = draft.Summary,
        DraftCard = draft.DraftCard, Options = draft.Options, RecommendedOption = draft.RecommendedOption,
        OptionNotes = draft.OptionNotes,
        DeadlineUtc = draft.DeadlineUtc, DesignWalk = draft.DesignWalk, EnvironmentPaths = draft.EnvironmentPaths,
        Improvement = draft.Improvement, Lesson = draft.Lesson,
    };

    public TeamMemberItemV1? Find(string workspaceId, string itemId)
    {
        lock (_gate) return Load(workspaceId).FirstOrDefault(item => item.Id == itemId);
    }

    public TeamMemberItemV1 Adjust(string workspaceId, string itemId, int adjustment,
        string reason, string actor, DateTime now)
    {
        if (adjustment is < -15 or > 15 || adjustment == 0)
            throw new TeamMemberManagerRefusal("adjustment-out-of-bounds");
        if (string.IsNullOrWhiteSpace(reason))
            throw new TeamMemberManagerRefusal("reason-required");
        lock (_gate)
        {
            var items = Load(workspaceId);
            var index = items.FindIndex(i => i.Id == itemId);
            if (index < 0 || !TeamMemberItemStates.IsDecidable(items[index].State))
                throw new TeamMemberManagerRefusal("item-not-open");
            var old = items[index];
            var score = Math.Clamp(old.Importance + adjustment, old.Floor, 100);
            if (score != old.Importance + adjustment)
                throw new TeamMemberManagerRefusal("importance-floor-or-ceiling");
            var next = old with { Importance = score, UpdatedAtUtc = now,
                History = [.. old.History, new TeamMemberItemChangeV1(now, old.Importance,
                    score, "manager-adjustment:" + reason.Trim(), actor, adjustment)] };
            items[index] = next;
            Save(workspaceId, items);
            return next;
        }
    }

    public TeamMemberItemV1 UndoManagerItem(string workspaceId, string itemId,
        int? expectedImportance, int? restoreImportance, bool unaccept, string actor, DateTime now,
        bool unexpire = false)
    {
        lock (_gate)
        {
            var items = Load(workspaceId);
            var index = items.FindIndex(i => i.Id == itemId);
            if (index < 0) throw new TeamMemberManagerRefusal("item-not-found");
            var old = items[index];
            if (unaccept && old.State != "accepted" || unexpire && old.State != "expired")
                throw new TeamMemberManagerRefusal("undo-state-changed");
            var adjustmentToRemove = expectedImportance is { } expected && restoreImportance is { } restore
                ? expected - restore : 0;
            if (expectedImportance is { } expectedScore && old.Importance != expectedScore)
                throw new TeamMemberManagerRefusal("undo-state-changed");
            if (adjustmentToRemove != 0 && ManagerAdjustment(old) == 0)
                throw new TeamMemberManagerRefusal("undo-state-changed");
            var nextAdjustment = ManagerAdjustment(old) - adjustmentToRemove;
            var score = adjustmentToRemove == 0 ? restoreImportance ?? old.Importance
                : Math.Clamp(TeamMemberImportanceService.Score(old.Impact, old.Urgency,
                    old.Confidence, old.Floor) + nextAdjustment, old.Floor, 100);
            if (score < old.Floor) throw new TeamMemberManagerRefusal("importance-floor-or-ceiling");
            var next = old with { Importance = score,
                State = unaccept ? "draft" : unexpire ? "open" : old.State,
                DecisionOutcome = unaccept ? null : old.DecisionOutcome,
                DecisionId = unaccept && old.DecisionId is { } acceptedId
                    && _decisions?.Read(acceptedId)?.Timeline[0].Kind != "team-member-recommendation" ? null : old.DecisionId,
                MeasuredResult = unaccept ? null : old.MeasuredResult,
                PromotedTaskKey = unaccept ? null : old.PromotedTaskKey,
                UpdatedAtUtc = now,
                History = [.. old.History, new TeamMemberItemChangeV1(now, old.Importance,
                    score, adjustmentToRemove == 0 ? "owner-undo"
                        : "owner-undo-adjustment", actor,
                    adjustmentToRemove == 0 ? null : -adjustmentToRemove)] };
            items[index] = next;
            Save(workspaceId, items);
            return next;
        }
    }

    /// <summary>
    /// Records an owner decision that <see cref="TeamMemberProposalLifecycle"/> has already applied.
    /// Returns null when another decision closed the item first.
    /// </summary>
    public TeamMemberItemV1? RecordDecision(string workspaceId, string itemId, string outcome, string reason,
        DateTime now, DateTime? deferredUntil = null, string? promotedTaskKey = null,
        string? actor = null, string? measuredResult = null, string? managerId = null,
        IReadOnlyList<StudioDecisionSource>? managerSources = null, IReadOnlyList<DecisionCitationV1>? managerCitations = null,
        TeamMemberOccurrenceReceipt? managerRun = null, string? chosenOption = null)
    {
        lock (_gate)
        {
            var items = Load(workspaceId).ToList();
            var index = items.FindIndex(item => item.Id == itemId);
            if (index < 0) throw new KeyNotFoundException("Team member item not found.");
            var current = items[index];
            if (!TeamMemberItemStates.IsDecidable(current.State)) return null;
            var updated = current with { State = outcome, UpdatedAtUtc = now,
                DeferredUntilUtc = deferredUntil, PromotedTaskKey = promotedTaskKey ?? current.PromotedTaskKey,
                DecisionOutcome = TeamMemberDecisionV1.Includes(current) && outcome != "deferred"
                    ? new(outcome == "resolved" ? "changed" : outcome, reason, actor, now) { ChosenOption = chosenOption } : null,
                MeasuredResult = TeamMemberDecisionV1.Includes(current) && outcome != "deferred" ? measuredResult : null,
                History = [.. current.History, new TeamMemberItemChangeV1(now, current.Importance,
                    current.Importance, "owner-" + outcome, reason)] };
            bool Link(string? id)
            {
                updated = updated with
                {
                    DecisionId = id,
                    History = [.. current.History, updated.History[^1] with { DecisionId = id }],
                };
                items[index] = updated;
                Save(workspaceId, items);
                return true;
            }

            var decider = new StudioDecisionDecider(managerId is null ? "owner" : "team-member",
                managerId ?? actor ?? "owner", outcome, now);
            if (managerId is not null)
                decider = decider.WithSources(managerSources ?? [], managerCitations)
                    .WithRun(managerRun is null ? null : StudioRunIds.TeamMember(managerRun.WorkspaceId, managerRun.Key)) with
                { Model = managerRun?.ActualModel ?? managerRun?.Model, ThinkingLevel = managerRun?.ThinkingLevel };
            var step = new StudioDecisionStep("item-decision", now,
                outcome == "deferred" ? StudioDecisionStatuses.Open : StudioDecisionStatuses.Decided, chosenOption ?? outcome, reason, [decider]);
            if (_decisions is not null && current.DecisionId is { } existing)
                _decisions.Append(existing, $"item-outcome:{current.History.Count}", step, Link, linkedCard: promotedTaskKey);
            else if (_decisions is not null && outcome is ("accepted" or "rejected"))
            {
                var place = new StudioDecisionPlaces
                {
                    CardKeys = current.Evidence.Select(e => e.Ref)
                        .Where(reference => reference.StartsWith("card:", StringComparison.Ordinal))
                        .Select(reference => reference[5..]).Concat(promotedTaskKey is null ? [] : [promotedTaskKey])
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    TeamMemberIds = new[] { current.InstanceId ?? current.TeamMemberId, managerId }.OfType<string>()
                        .Distinct(StringComparer.Ordinal).ToArray(),
                };
                StudioDecisionOption[] options = chosenOption is null ? [new("accepted", "Accept"), new("rejected", "Reject")]
                    : RecordOptions(current.Options);
                _decisions.Create($"item:{workspaceId}:{itemId}:{current.History.Count}", current.Project,
                    current.Title, options, place,
                    step, Link);
            }
            else
                Link(current.DecisionId);
            _states[workspaceId] = items;
            return updated;
        }
    }

    public IReadOnlyList<TeamMemberItemV1> RecomputeOpen(string workspaceId, DateTime now)
    {
        lock (_gate)
        {
            var items = Load(workspaceId);
            var changed = new List<TeamMemberItemV1>();
            for (var n = 0; n < items.Count; n++)
            {
                var item = items[n];
                if (item.State is not ("open" or "draft")) continue;
                var urgency = TeamMemberImportanceService.Urgency(now, item.CreatedAtUtc, item.DeadlineUtc, item.Urgency);
                var score = Math.Clamp(TeamMemberImportanceService.Score(item.Impact, urgency,
                    item.Confidence, item.Floor) + ManagerAdjustment(item), item.Floor, 100);
                if (score == item.Importance && urgency == item.Urgency) continue;
                items[n] = item with { Urgency = urgency, Importance = score, UpdatedAtUtc = now,
                    History = [.. item.History, new TeamMemberItemChangeV1(now, item.Importance, score,
                        "urgency-recomputed", "sweep")] };
                changed.Add(items[n]);
            }
            if (changed.Count > 0) Save(workspaceId, items);
            return changed;
        }
    }

    public IReadOnlyList<TeamMemberItemV1> ExpireStaleDecisionRequests(string workspaceId, DateTime now)
    {
        lock (_gate)
        {
            var items = Load(workspaceId);
            var expired = new List<TeamMemberItemV1>();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                if (item.Kind != TeamMemberItemKinds.DecisionRequest || item.State != "open"
                    || item.DeadlineUtc is null || item.DeadlineUtc > now) continue;
                var next = item with { State = "expired", UpdatedAtUtc = now,
                    History = [.. item.History, new TeamMemberItemChangeV1(now, item.Importance,
                        item.Importance, "decision-request-expired", "manager-sweep")] };
                items[index] = next;
                expired.Add(next);
            }
            if (expired.Count > 0) Save(workspaceId, items);
            return expired;
        }
    }

    private static int ManagerAdjustment(TeamMemberItemV1 item) =>
        item.History.Sum(change => change.ManagerAdjustment ?? 0);

    private List<TeamMemberItemV1> Load(string workspaceId)
    {
        if (_states.TryGetValue(workspaceId, out var state)) return state;
        var path = TeamMemberDataNames.ReadPath(PathFor(workspaceId));
        state = path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize<List<TeamMemberItemV1>>(File.ReadAllText(path), Json) ?? [] : [];
        return _states[workspaceId] = state.Select(item => item.InstanceId is not null ? item : item with
        {
            InstanceId = TeamMemberActivationStore.InstanceKey(workspaceId, item.TeamMemberId),
        }).ToList();
    }

    private void Save(string workspaceId, List<TeamMemberItemV1> items)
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
        if (!TeamMemberSlug.Pattern().IsMatch(id)) throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, id + ".json");
    }
}
