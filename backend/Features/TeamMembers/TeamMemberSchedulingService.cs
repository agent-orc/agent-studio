using AgentStudio.DecisionRecords;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Quota;
using AgentStudio.Cli;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberTrigger(DateTime At, string Type, string Ref, int Floor = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Project = null,
    [property: JsonIgnore] bool IsObservation = false);

public static class TeamMemberOccurrenceStates
{
    public const string Admitted = "admitted";
    public const string Claimed = "claimed";
    public const string Waiting = "waiting";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

/// <summary>One durable admission or no-call receipt. PT-4 fills the usage when the session ends.</summary>
public sealed record TeamMemberOccurrenceReceipt(
    string Key, string WorkspaceId, string TeamMemberId, string RoleId, string DescriptorRevision,
    DateTime WindowEndUtc, DateTime CreatedAtUtc, string State, string? Reason,
    IReadOnlyList<string> TriggerRefs, string? HostId, long InputTokens = 0,
    long OutputTokens = 0, long CacheReadTokens = 0, long CacheWriteTokens = 0,
    string? Project = null)
{
    public string? WakeCause { get; init; }
    public DateTime? RequestedWakeAtUtc { get; init; }
    public IReadOnlyList<TeamMemberTrigger> UnreadEvents { get; init; } = [];
    public IReadOnlyList<string> TriggerKinds { get; init; } = [];
    public string InstanceId => TeamMemberActivationStore.InstanceKey(WorkspaceId, TeamMemberId);
    public long Tokens => WorkspaceQuotaPolicy.ModelTokens(InputTokens, OutputTokens, CacheReadTokens, CacheWriteTokens);
    public IReadOnlyList<TeamMemberNoCallAttempt> NoCalls { get; init; } = [];
    public DateTime? LastNoCallAtUtc { get; init; }
    public string? ClaimToken { get; init; }
    public DateTime? ClaimedAtUtc { get; init; }
    public string? ExecutionHostId { get; init; }
    public string? GroundsDigest { get; init; }
    public string? DescriptorDigest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StudioDecisionSource>? HistoryReadSources { get; init; }
    [JsonIgnore]
    internal int ToolUseReads => HistoryReadSources?.Count(source => source.Kind == TeamMemberToolUseDigest.Source) ?? 0;
    public string? Model { get; init; }
    public string? ActualModel { get; init; }
    public string? CliType { get; init; }
    public string? ThinkingLevel { get; init; }
    public TeamMemberRouteEvidence? ModelRouting { get; init; }
    public string? SessionId { get; init; }
    public DateTime? FinishedAtUtc { get; init; }
    /// <summary>The answers of this session that had a wrong format, oldest first (AGT-5408).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TeamMemberRefusedAnswer>? RefusedAnswers { get; init; }
    public double? CostUsd { get; init; }
    public string PriceStatus { get; init; } = "unknown";
    public int ActivationRevision { get; init; }
    public DateTime? FirstTriggerAtUtc { get; init; }
    public ModelWatchObservation? ModelWatch { get; init; }
    public InstallationDutySnapshot? InstallationDuty { get; init; }
    public IReadOnlyDictionary<string, int> FactFloors { get; init; } = new Dictionary<string, int>();
    public int ReservedTokens { get; init; }
    public int? SessionMinutes { get; init; }
    public bool? UsageMetered { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CardPlanning { get; init; }
    public long BudgetTokens => UsageMetered == false ? Math.Max(Tokens, ReservedTokens) : Tokens;
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal FleetDiagnosisPublication? PendingFleetReport { get; init; }
}

internal sealed record FleetDiagnosisPublication(TeamMemberReportRecordV1 Report, TeamMemberGroundsV1 Grounds,
    IReadOnlyList<TeamMemberItemDraftV1> Drafts);

internal sealed record PendingSkillFindings(string SessionId, string OccurrenceKey, string TeamMemberId,
    string RoleId, DateTime ClaimedAtUtc, IReadOnlyList<TeamMemberItemDraftV1> Drafts);

public sealed record TeamMemberNoCallAttempt(DateTime AtUtc, string Reason);

internal sealed record TeamMemberReportPublication(TeamMemberActivationV1 Activation, TeamMemberOccurrenceResponseV1 Response)
{
    /// <summary>AGT-5424: draft cards the Improvement scout's rules refused; the report names them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ImprovementRefusedDraft>? RefusedDrafts { get; init; }

    /// <summary>AGT-5544: the checked text of a morning round session.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.MorningRound.RoundTextV1? Round { get; init; }

    /// <summary>AGT-5547: the checked objection of a morning round session; null when the member has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.MorningRound.RoundObjection? RoundObjection { get; init; }
}

public sealed record TeamMemberBudgetWeek(DateTime StartUtc, DateTime EndUtc, long PoolTokens,
    long UsedTokens, int UsedSessions, IReadOnlyDictionary<string, TeamMemberBudgetTeamMember> TeamMembers)
{
    /// <summary>Goal sessions count towards workspace tokens and have their own weekly breakdown.</summary>
    public IReadOnlyList<TeamMemberBudgetGoal> Goals { get; init; } = [];
}
public sealed record TeamMemberBudgetGoal(string InstanceId, string TeamMemberId, string Project, string Key,
    int Sessions, long Tokens);
public sealed record TeamMemberBudgetTeamMember(long AllowanceTokens, int AllowanceSessions,
    long UsedTokens, int UsedSessions)
{
    internal long TokensLeft => Math.Max(0, AllowanceTokens - UsedTokens);
}

/// <summary>Typed facts assembled by the Watcher. The policy never asks a model.</summary>
public sealed record TeamMemberAdmissionFacts(string QuotaStatus, bool MeterComplete,
    IReadOnlyList<string> IdleHostIds, bool GrantLive, bool ModelReady = true,
    bool InvestigationModelReady = true, IReadOnlyList<string>? InvestigationIdleHostIds = null);

/// <summary>
/// PT-D3 and PT-D4 option B. A single application store owns occurrence keys and
/// weekly receipts. All decisions happen under one lock and persist atomically,
/// so repeated sweeps and restarts cannot admit a second copy of a key.
/// </summary>
public sealed partial class TeamMemberSchedulingService
{
    internal const long DefaultWeeklyPool = 6_000_000;
    /// <summary>Owner "Run now" trigger; it needs no descriptor opt-in and its window ends at the request.</summary>
    public const string ManualRunTrigger = "manual.run";

    private sealed record State(long? PoolOverride, int MaxOpenPerWorkspace,
        IReadOnlyList<TeamMemberOccurrenceReceipt> Receipts,
        IReadOnlyDictionary<string, TeamMemberReportPublication>? PendingReports = null)
    {
        public IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> Unread { get; init; }
            = new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>();
        /// <summary>Accepted "Run now" requests by instance id, kept until a sweep plans them (AGT-5409).</summary>
        public IReadOnlyDictionary<string, TeamMemberTrigger> RunRequests { get; init; }
            = new Dictionary<string, TeamMemberTrigger>();
        public IReadOnlyDictionary<string, LogChain> Logs { get; init; } = new Dictionary<string, LogChain>();
        public IReadOnlyList<InstallationAssignment> Assignments { get; init; } = [];
        public IReadOnlyList<PendingAssignment> AssignmentDrafts { get; init; } = [];
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<PendingSkillFindings>? SkillFindings { get; init; }
    }

    internal T AssignmentLedger<T>(Func<AssignmentLedgerState, (AssignmentLedgerState Next, T Result)> operation)
    {
        lock (_gate)
        {
            const string scope = InstallationModelWatch.ScopeId;
            var state = Load(scope);
            var current = new AssignmentLedgerState(state.Assignments, state.AssignmentDrafts);
            var (next, result) = operation(current);
            if (next != current)
                Save(scope, state with { Assignments = next.Assignments, AssignmentDrafts = next.Drafts });
            return result;
        }
    }

    internal IDisposable? TryGuardAssignmentPublication(Func<IDisposable?> acquire)
        => AssignmentPublicationGuard.TryEnter(_gate, acquire);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _root;
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);

    public TeamMemberSchedulingService(IConfiguration configuration)
        : this(string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
            : TeamMemberStorageFolders.Migrate(Path.Combine(configuration["TaskRepository"]!, ".metadata", "team-member-scheduling"))) { }

    public TeamMemberSchedulingService(string? root) => _root = root;

    public IReadOnlyList<TeamMemberOccurrenceReceipt> Receipts(string workspaceId)
    {
        lock (_gate) return [.. Load(workspaceId).Receipts];
    }

    internal TeamMemberOccurrenceReceipt RecordModelWatch(TeamMemberActivationV1 activation, DateTime periodEnd,
        DateTime observedAt, ModelWatchObservation observation)
    {
        const string scope = InstallationModelWatch.ScopeId;
        var revision = $"{activation.DescriptorRevision}:{activation.ActivationRevision}";
        var key = Key(scope, activation.InstanceId ?? activation.TeamMemberId, periodEnd, revision);
        var legacyKey = Key(scope, activation.TeamMemberId, periodEnd, revision);
        lock (_gate)
        {
            var state = Load(scope);
            var existing = state.Receipts.FirstOrDefault(receipt => receipt.Key == key || receipt.Key == legacyKey);
            if (existing is not null) return existing;
            var receipt = new TeamMemberOccurrenceReceipt(key, scope, activation.TeamMemberId,
                InstallationModelWatch.RoleId, activation.DescriptorRevision, periodEnd, observedAt,
                TeamMemberOccurrenceStates.Completed, "fact-only", ["model-watch.cadence"], null)
            {
                ActivationRevision = activation.ActivationRevision,
                DescriptorDigest = activation.DescriptorDigest,
                FinishedAtUtc = observedAt,
                CostUsd = 0,
                PriceStatus = "not-metered",
                ModelWatch = observation,
                TriggerKinds = ["model-watch.cadence"],
            };
            state = RecordFactRun(state, receipt, observedAt,
                observation.Releases.Select(release => release.Source)
                    .Concat(observation.Hosts.Select(host => host.Instance))
                    .Concat(observation.Routes.Select(route => route.Id))
                    .Concat(new[] { observation.BaselineKey }.OfType<string>()).Distinct().ToArray(),
                observation.Findings.Select(finding => finding.Id).ToArray());
            Save(scope, state with { Receipts = [.. state.Receipts, receipt] });
            return receipt;
        }
    }

    internal TeamMemberOccurrenceReceipt RecordInstallationDuty(TeamMemberActivationV1 activation, DateTime observedAt,
        InstallationDutySnapshot snapshot)
    {
        const string scope = InstallationModelWatch.ScopeId;
        var revision = $"{activation.DescriptorRevision}:{activation.ActivationRevision}:{snapshot.Duty}:{snapshot.Trigger}";
        var key = Key(scope, activation.InstanceId ?? activation.TeamMemberId, snapshot.Period.CutoffUtc, revision);
        var legacyKey = Key(scope, activation.TeamMemberId, snapshot.Period.CutoffUtc, revision);
        lock (_gate)
        {
            var state = Load(scope);
            var existing = state.Receipts.FirstOrDefault(receipt => receipt.Key == key || receipt.Key == legacyKey);
            if (existing is not null) return existing;
            var row = new TeamMemberOccurrenceReceipt(key, scope, activation.TeamMemberId,
                activation.RoleId ?? activation.TeamMemberId, activation.DescriptorRevision,
                snapshot.Period.CutoffUtc, observedAt, TeamMemberOccurrenceStates.Completed, "fact-only", [snapshot.Trigger], null)
            {
                ActivationRevision = activation.ActivationRevision,
                DescriptorDigest = activation.DescriptorDigest,
                FinishedAtUtc = observedAt,
                CostUsd = 0,
                PriceStatus = "not-metered",
                InstallationDuty = snapshot,
                TriggerKinds = [snapshot.Trigger],
            };
            state = RecordFactRun(state, row, observedAt,
                snapshot.Goals.SelectMany(goal => goal.Evidence).Distinct().ToArray(),
                snapshot.Findings.Select(finding => finding.Condition).ToArray());
            Save(scope, state with { Receipts = [.. state.Receipts, row] });
            return row;
        }
    }

    internal void RecordInstallationResearch(string key, InstallationResearch research)
    {
        const string scope = InstallationModelWatch.ScopeId;
        lock (_gate)
        {
            var state = Load(scope);
            var current = state.Receipts.Single(row => row.Key == key);
            var duty = current.InstallationDuty!;
            var actions = duty.Research.Where(row => row.Id != research.Id).Append(research).ToArray();
            var updated = current with { InstallationDuty = duty with { Research = actions } };
            if (!duty.Research.Contains(research))
                state = AppendRunEvent(state, updated, "research-recorded", research.AtUtc, outputs: [research.Id]);
            Save(scope, state with { Receipts = state.Receipts.Select(row => row.Key == key ? updated : row).ToArray() });
        }
    }

    /// <summary>The project token ledger reads completed receipt usage as consumer team member:&lt;id&gt;.</summary>
    public IReadOnlyList<TeamMemberOccurrenceReceipt> TokenReceipts(string project)
    {
        lock (_gate)
        {
            var ids = _root is null || !Directory.Exists(_root) ? []
                : Directory.GetFiles(_root, "*.json").Select(Path.GetFileNameWithoutExtension).ToArray();
            return ids.OfType<string>().Concat(_states.Keys).Distinct(StringComparer.Ordinal).SelectMany(id => Load(id).Receipts)
                .Where(r => (r.State == TeamMemberOccurrenceStates.Completed ||
                    (r.RoleId == FleetOperatorPolicy.RoleId || r.CardPlanning)
                    && r.State == TeamMemberOccurrenceStates.Failed) && r.Tokens > 0
                    && string.Equals(r.Project, project, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
    }

    public TeamMemberBudgetWeek Budget(string workspaceId, DateTime now, long? workspaceLimit,
        IReadOnlyList<TeamMemberActivationV1> activations)
    {
        lock (_gate) return BudgetLocked(Load(workspaceId), now, workspaceLimit, activations);
    }

    /// <summary>Reserve one Packer text call in the same weekly ledger as team member sessions.
    /// An interrupted call keeps its reservation; retrying the receipt never spends twice.</summary>
    public bool ReserveRecut(string workspaceId, string key, string project, DateTime now,
        IReadOnlyList<TeamMemberActivationV1> activations, long envelope, string teamMemberId = "packer",
        string? model = null, IReadOnlyList<string>? sourceIds = null,
        IReadOnlyList<StudioDecisionSource>? readSources = null, IReadOnlyList<string>? omittedSources = null)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            if (state.Receipts.Any(r => r.Key == key)) return false;
            var activation = activations.FirstOrDefault(a => a.TeamMemberId == teamMemberId
                && (a.RoleId ?? a.Descriptor.Id) == "packer" && a.State is TeamMemberStates.Active or TeamMemberStates.Shadow);
            var budget = BudgetLocked(state, now, null, activations);
            var allowance = activation is null ? null : budget.TeamMembers.GetValueOrDefault(activation.InstanceId ?? activation.TeamMemberId);
            if (activation is null || allowance is null || envelope <= 0
                || budget.TeamMembers.Values.Sum(p => p.AllowanceTokens) > budget.PoolTokens
                || allowance.UsedTokens + envelope > allowance.AllowanceTokens
                || budget.UsedTokens + envelope > budget.PoolTokens
                || allowance.UsedSessions >= allowance.AllowanceSessions) return false;
            var row = new TeamMemberOccurrenceReceipt(key, workspaceId, activation.TeamMemberId, "dispatcher",
                activation.DescriptorRevision, now, now, TeamMemberOccurrenceStates.Admitted, "dispatch.recut.text",
                [key], null, InputTokens: envelope, Project: project)
            {
                Model = model, TriggerKinds = ["dispatch.recut.text"],
            };
            state = AppendRunEvent(state, row with { State = TeamMemberOccurrenceStates.Claimed },
                "run-start", now, sourceIds, readSources: readSources, omittedSources: omittedSources);
            Save(workspaceId, state with { Receipts = [.. state.Receipts, row] });
            return true;
        }
    }

    public void SetBudget(string workspaceId, long? poolTokens, int maxOpenPerWorkspace,
        long activeAllowances = 0)
    {
        if (poolTokens is < 0 || maxOpenPerWorkspace is < 1 or > 4)
            throw new ArgumentException("Team member pool must be nonnegative and open occurrences 1 to 4.");
        if (poolTokens is { } size && activeAllowances > size)
            throw new ArgumentException("Active team member allowances exceed the pool.");
        lock (_gate)
        {
            var state = Load(workspaceId) with { PoolOverride = poolTokens, MaxOpenPerWorkspace = maxOpenPerWorkspace };
            Save(workspaceId, state);
        }
    }

    public IReadOnlyList<TeamMemberOccurrenceReceipt> Sweep(string workspaceId, DateTime now,
        long? workspaceLimit, IReadOnlyList<TeamMemberActivationV1> activations,
        IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> triggers,
        Func<TeamMemberActivationV1, TeamMemberAdmissionFacts> facts,
        TimeZoneInfo? timeZone = null, bool retryWaitingOnly = false, IReadOnlySet<string>? formerLeadSessions = null,
        bool roundsOnly = false)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var receipts = state.Receipts.ToList();
            var original = state;
            var changed = new List<TeamMemberOccurrenceReceipt>();
            var requests = retryWaitingOnly || roundsOnly ? [] : DueRunRequests(state, now);
            for (var n = 0; !retryWaitingOnly && n < receipts.Count; n++)
            {
                var claimed = receipts[n];
                if (roundsOnly && !RoundOccurrence.IsRound(claimed.WakeCause)) continue;
                if (roundsOnly && claimed.State == TeamMemberOccurrenceStates.Waiting && RoundOccurrence.StartsBefore(claimed) <= now)
                {
                    receipts[n] = EndUnclaimed(claimed, now);
                    changed.Add(receipts[n]);
                    continue;
                }
                if (EndsForLeadChange(claimed, formerLeadSessions))
                {
                    receipts[n] = EndUnstarted(claimed, TeamMemberClaimSkip.GoalLeadChanged,
                        TeamMemberClaimSkip.GoalLeadChanged, now);
                    state = AppendRunEvent(state, receipts[n], TeamMemberClaimSkip.LogKind, now,
                        reason: TeamMemberClaimSkip.GoalLeadChanged);
                    changed.Add(receipts[n]);
                    continue;
                }
                if (claimed.State == TeamMemberOccurrenceStates.Admitted &&
                    !CanClaimBefore(claimed, now))
                {
                    receipts[n] = EndUnclaimed(claimed, now);
                    if (claimed.Reason == "dispatch.recut.text" && claimed.TriggerKinds.Count != 0)
                        state = AppendRunEvent(state, receipts[n], "run-end", now);
                    changed.Add(receipts[n]);
                    continue;
                }
                if (claimed.State != TeamMemberOccurrenceStates.Claimed || claimed.PendingFleetReport is not null ||
                    claimed.ClaimedAtUtc is null ||
                    claimed.ClaimedAtUtc.Value.AddMinutes(Duration(claimed)) > now)
                    continue;
                receipts[n] = claimed with { State = TeamMemberOccurrenceStates.Failed,
                    Reason = "team-member-lease-expired", FinishedAtUtc = now };
                state = AppendRunEvent(state, receipts[n], "run-end", now);
                changed.Add(receipts[n]);
            }
            // A host that asks for work takes a round session first: only that one has to start within minutes.
            foreach (var activation in activations.Where(a => a.State is TeamMemberStates.Active or TeamMemberStates.Shadow)
                         .OrderBy(a => !retryWaitingOnly || !receipts.Any(r => RoundOccurrence.IsRound(r.WakeCause) && IsWaitingForSlot(r, now) && Owns(a, r))))
            {
                if (CardStewardRole.Is(activation) || ChroniclerRole.Is(activation) || activation.Hiring is { Onboarded: false }) continue;
                var instanceTriggers = triggers.GetValueOrDefault(activation.InstanceId ?? activation.TeamMemberId)
                    ?? triggers.GetValueOrDefault(activation.TeamMemberId) ?? [];
                if (requests.TryGetValue(activation.InstanceId ?? activation.TeamMemberId, out var request))
                    instanceTriggers = [.. instanceTriggers, request];
                if (FleetOperatorPolicy.Is(activation))
                {
                    if (roundsOnly) continue;
                    SweepFleet(activation, workspaceId, now, workspaceLimit, activations,
                        instanceTriggers, facts, state, receipts, changed, retryWaitingOnly);
                    continue;
                }
                var zone = timeZone ?? TimeZoneInfo.Utc;
                var history = receipts.Where(r => Owns(activation, r)).ToArray();
                if (!retryWaitingOnly && !roundsOnly)
                    state = StoreUnread(state, activation, instanceTriggers, history, now);
                var due = (roundsOnly ? RoundWakes(workspaceId, activation, instanceTriggers, now)
                    : (retryWaitingOnly ? [] : Due(workspaceId, activation, now, instanceTriggers, history, zone, receipts))
                        .Concat(WaitingWakes(activation, history, now, retryWaitingOnly, instanceTriggers)))
                    .DistinctBy(item => item.Key)
                    .OrderBy(item => !RoundOccurrence.IsRound(item.Cause)).ThenBy(item => item.Cause != AlarmWake).ThenBy(item => item.At).ToArray();
                // A member can run only one session at a time. Leave later crossings in the event
                // journal so a burst while the host is busy does not create a queue of waiting calls.
                var offeredAlarm = false;
                foreach (var (windowEnd, cause, refs, key) in due)
                {
                    if (cause == AlarmWake && refs.Any(IsToolUseAlarm))
                    {
                        if (offeredAlarm || !MonolithTransitionAdapter.MayAdmitToolUseAlarm(history.Count(row =>
                            row.CreatedAtUtc >= WeekStart(now) && row.WakeCause == AlarmWake &&
                            row.TriggerKinds.Contains(ToolUseOutlierPolicy.EventType) && UsesSession(row))))
                            continue;
                        offeredAlarm = true;
                    }
                    var legacyKey = Key(workspaceId, activation.TeamMemberId, windowEnd, activation.ScheduleRevision());
                    var existing = receipts.FindIndex(r => r.Key == key || cause != AlarmWake && !GoalOccurrence.IsGoal(cause)
                        && !RoundOccurrence.IsRound(cause) && r.Key == legacyKey);
                    if (existing >= 0 && receipts[existing].State != TeamMemberOccurrenceStates.Waiting) continue;
                    var floors = instanceTriggers
                        .Where(t => refs.Contains(t.Ref) && t.Floor >= 70)
                        .GroupBy(t => t.Ref, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Max(t => t.Floor), StringComparer.Ordinal);
                    if (existing >= 0)
                    {
                        var joined = receipts[existing].TriggerRefs.Concat(refs)
                            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                        var current = receipts[existing];
                        var mergedFloors = current.FactFloors.Concat(floors)
                            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
                            .ToDictionary(g => g.Key, g => g.Max(pair => pair.Value), StringComparer.Ordinal);
                        var triggerKinds = current.TriggerKinds.Concat(TriggerKinds(instanceTriggers, joined)).Distinct().ToArray();
                        var updated = joined.SequenceEqual(current.TriggerRefs) && triggerKinds.SequenceEqual(current.TriggerKinds)
                            && mergedFloors.Count == current.FactFloors.Count
                            && mergedFloors.All(pair => current.FactFloors.GetValueOrDefault(pair.Key) == pair.Value)
                            ? current : current with { TriggerRefs = joined, FactFloors = mergedFloors, TriggerKinds = triggerKinds, WakeCause = cause };
                        updated = activation.Current(updated) with { ActivationRevision = activation.ActivationRevision };
                        var retryBudget = BudgetLocked(state with { Receipts = receipts }, now, workspaceLimit, activations);
                        var retryAdmission = Available(facts(activation), receipts, now);
                        var retryReason = Refusal(activation, retryBudget.TeamMembers.GetValueOrDefault(activation.InstanceId ?? activation.TeamMemberId),
                            retryBudget, state.MaxOpenPerWorkspace, receipts, now, retryAdmission,
                            GoalAdmission(cause, GoalOccurrence.Target(current), zone), RoundOccurrence.Target(current));
                        if (retryReason is null)
                            updated = updated with { State = TeamMemberOccurrenceStates.Admitted, Reason = null,
                                HostId = retryAdmission.IdleHostIds.First(), CreatedAtUtc = now };
                        else if (retryReason == RoundOccurrence.WeeklyBudgetUsedUp)
                            updated = EndUnstarted(updated, retryReason, retryReason, now);
                        else if (retryWaitingOnly)
                            continue;
                        else
                            updated = updated with { Reason = retryReason,
                                LastNoCallAtUtc = now,
                                NoCalls = retryReason == current.Reason ? current.NoCalls
                                    : [.. current.NoCalls, new TeamMemberNoCallAttempt(now, retryReason)] };
                        if (updated != current)
                        {
                            receipts[existing] = updated;
                            changed.Add(updated);
                        }
                        continue;
                    }
                    var budget = BudgetLocked(state with { Receipts = receipts }, now, workspaceLimit, activations);
                    var allowance = budget.TeamMembers.GetValueOrDefault(activation.InstanceId ?? activation.TeamMemberId);
                    var admission = Available(facts(activation), receipts, now);
                    var reason = Refusal(activation, allowance, budget, state.MaxOpenPerWorkspace,
                        receipts, now, admission, GoalAdmission(cause,
                            refs.FirstOrDefault(value => value.StartsWith("goal:", StringComparison.Ordinal)), zone),
                        RoundOccurrence.IsRound(cause) ? RoundReference.Parse(refs.FirstOrDefault()) : null);
                    var host = reason is null ? admission.IdleHostIds.FirstOrDefault() : null;
                    var receipt = new TeamMemberOccurrenceReceipt(key, workspaceId, activation.TeamMemberId,
                        activation.RoleId ?? activation.Descriptor.Id, activation.DescriptorRevision,
                        windowEnd, now, reason is null ? TeamMemberOccurrenceStates.Admitted : TeamMemberOccurrenceStates.Waiting,
                        reason, refs, host)
                    {
                        WakeCause = cause,
                        NoCalls = reason is null ? [] : [new TeamMemberNoCallAttempt(now, reason)],
                        LastNoCallAtUtc = reason is null ? null : now,
                        FactFloors = floors,
                        TriggerKinds = TriggerKinds(instanceTriggers, refs).Distinct().ToArray(),
                        DescriptorDigest = activation.DescriptorDigest,
                        ActivationRevision = activation.ActivationRevision,
                        FirstTriggerAtUtc = instanceTriggers
                            .Where(t => refs.Contains(t.Ref)).Select(t => (DateTime?)t.At)
                            .Min() ?? windowEnd,
                    };
                    if (reason == RoundOccurrence.WeeklyBudgetUsedUp)
                        receipt = EndUnstarted(receipt, reason, reason, now);
                    receipts.Add(receipt);
                    changed.Add(receipt);
                }
            }
            state = SettleRunRequests(state, workspaceId, now, requests, activations, triggers, receipts, changed);
            if (changed.Count > 0 || state != original) Save(workspaceId, state with { Receipts = receipts });
            return changed;
        }
    }

    private static void SweepFleet(TeamMemberActivationV1 activation, string workspaceId, DateTime now,
        long? workspaceLimit, IReadOnlyList<TeamMemberActivationV1> activations, IReadOnlyList<TeamMemberTrigger> triggers,
        Func<TeamMemberActivationV1, TeamMemberAdmissionFacts> facts, State state,
        List<TeamMemberOccurrenceReceipt> receipts, List<TeamMemberOccurrenceReceipt> changed, bool retryWaitingOnly)
    {
        var manual = triggers.Any(t => t.Type == ManualRunTrigger);
        var refs = triggers.Where(t => t.Type == FleetOperatorPolicy.DiagnosisTrigger)
            .Select(t => t.Ref).Distinct(StringComparer.Ordinal).Take(12).ToArray();
        var dueTime = TimeSpan.Parse(activation.Descriptor.Cadence.DueAtLocal ?? "06:30",
            System.Globalization.CultureInfo.InvariantCulture);
        var weekStart = WeekStart(now);
        var ordinary = now.Date.Add(dueTime);
        var investigation = weekStart.AddDays(6).Add(dueTime).AddSeconds(1);
        foreach (var (window, strong) in new[] { (ordinary, false), (investigation, true) })
        {
            if (strong && (now < window || activation.Allowance.InvestigationsPerWeek is not > 0)
                || !strong && now < window && !manual
                || refs.Length == 0)
                continue;
            var key = Key(workspaceId, activation.InstanceId ?? activation.TeamMemberId, window, activation.ScheduleRevision());
            var legacyKey = Key(workspaceId, activation.TeamMemberId, window, activation.ScheduleRevision());
            var index = receipts.FindIndex(r => r.Key == key || r.Key == legacyKey);
            var previous = index >= 0 ? receipts[index] : null;
            key = previous?.Key ?? key;
            if (previous is not null && previous.State != TeamMemberOccurrenceStates.Waiting) continue;
            if (retryWaitingOnly && (previous is null || !IsWaitingForSlot(previous, now))) continue;
            var budget = BudgetLocked(state with { Receipts = receipts }, now, workspaceLimit, activations);
            var allowance = budget.TeamMembers[activation.InstanceId ?? activation.TeamMemberId];
            var admission = facts(activation);
            if (strong) admission = admission with
            {
                ModelReady = admission.InvestigationModelReady,
                IdleHostIds = admission.InvestigationIdleHostIds ?? admission.IdleHostIds,
            };
            admission = Available(admission, receipts, now);
            var roleRows = receipts.Where(r => Owns(activation, r) && r.RoleId == FleetOperatorPolicy.RoleId
                && r.CreatedAtUtc >= weekStart && r.State != TeamMemberOccurrenceStates.Waiting
                && (r.ReservedTokens > 0 || r.ClaimedAtUtc is not null)).ToArray();
            var envelope = FleetOperatorPolicy.TokenEnvelope(strong);
            var reason = Refusal(activation, allowance, budget, state.MaxOpenPerWorkspace, receipts, now, admission)
                ?? (roleRows.Any(r => IsInvestigation(r) == strong && (strong || r.CreatedAtUtc.Date == now.Date))
                    || roleRows.Count(r => !IsInvestigation(r)) >= Math.Min(7, activation.Allowance.SessionsPerWeek) && !strong
                    ? "fleet-session-limit"
                    : budget.UsedTokens + envelope > budget.PoolTokens ? "team-member-pool-exhausted"
                    : allowance.UsedTokens + envelope > allowance.AllowanceTokens
                      || roleRows.Sum(r => r.BudgetTokens) + envelope > 60_000
                        ? "team-member-allowance-exhausted" : null);
            var triggerRefs = refs.Prepend(strong ? "investigation" : "cadence").ToArray();
            if (retryWaitingOnly && reason is not null) continue;
            if (previous is not null && previous.Reason == reason && reason is not null &&
                triggerRefs.SequenceEqual(previous.TriggerRefs))
                continue;
            var row = new TeamMemberOccurrenceReceipt(key, workspaceId, activation.TeamMemberId, FleetOperatorPolicy.RoleId,
                activation.DescriptorRevision, window, now,
                reason is null ? TeamMemberOccurrenceStates.Admitted : TeamMemberOccurrenceStates.Waiting,
                reason, triggerRefs, reason is null ? admission.IdleHostIds[0] : null)
            {
                ActivationRevision = activation.ActivationRevision,
                DescriptorDigest = activation.DescriptorDigest,
                TriggerKinds = [strong ? "investigation" : FleetOperatorPolicy.DiagnosisTrigger],
                ReservedTokens = reason is null ? envelope : 0,
                UsageMetered = reason is null ? false : null,
                SessionMinutes = strong ? 15 : Math.Min(5, activation.Allowance.MinutesPerSession),
                NoCalls = reason is null || previous?.Reason == reason ? previous?.NoCalls ?? []
                    : [.. previous?.NoCalls ?? [], new(now, reason)],
            };
            if (index < 0) receipts.Add(row);
            else receipts[index] = row;
            changed.Add(row);
        }
    }

    internal static bool IsInvestigation(TeamMemberOccurrenceReceipt receipt)
        => receipt.TriggerRefs.Contains("investigation", StringComparer.Ordinal);

    internal static int Duration(TeamMemberOccurrenceReceipt receipt)
        => receipt.SessionMinutes ?? (IsInvestigation(receipt) ? 15 : 5);

    private static bool CanClaimBefore(TeamMemberOccurrenceReceipt receipt, DateTime now)
        => (RoundOccurrence.IsRound(receipt.WakeCause) ? RoundOccurrence.StartsBefore(receipt) : receipt.CreatedAtUtc.AddMinutes(30)) > now
           && (receipt.RoleId != FleetOperatorPolicy.RoleId || receipt.CreatedAtUtc.Date == now.Date);

    internal static bool IsWaitingForSlot(TeamMemberOccurrenceReceipt receipt, DateTime now)
        => receipt.State == TeamMemberOccurrenceStates.Waiting && receipt.WindowEndUtc <= now
            && (RoundOccurrence.IsRound(receipt.WakeCause) ? RoundOccurrence.StartsBefore(receipt) : receipt.WindowEndUtc.AddDays(7)) > now
            && receipt.Reason is "runner-slot-unavailable" or "team-member-occurrence-open"
                or "workspace-occurrences-full" or "ready-card-waiting";

    internal static bool IsActiveClaim(TeamMemberOccurrenceReceipt receipt, DateTime now)
        => receipt.State == TeamMemberOccurrenceStates.Claimed && receipt.ClaimedAtUtc is { } claimedAt
            && claimedAt.AddMinutes(Duration(receipt)) > now;

    private static TeamMemberAdmissionFacts Available(TeamMemberAdmissionFacts raw,
        IReadOnlyList<TeamMemberOccurrenceReceipt> receipts, DateTime now)
    {
        var occupied = receipts.Where(r => IsActiveClaim(r, now) ||
            r.State == TeamMemberOccurrenceStates.Admitted && CanClaimBefore(r, now)).Select(r => r.HostId).ToHashSet();
        return raw with { IdleHostIds = raw.IdleHostIds.Where(id => !occupied.Contains(id)).ToArray() };
    }

    /// <summary>PT-4 records a completed call; this is idempotent for a replayed receipt.</summary>
    public TeamMemberOccurrenceReceipt Complete(string workspaceId, string key, long input, long output,
        long cacheRead, long cacheWrite, string? project, DateTime? finishedAt = null,
        IReadOnlyList<string>? outputIds = null, bool success = true)
    {
        if (input < 0 || output < 0 || cacheRead < 0 || cacheWrite < 0)
            throw new ArgumentException("Token counts cannot be negative.");
        lock (_gate)
        {
            var state = Load(workspaceId);
            var current = state.Receipts.Single(r => r.Key == key);
            if (current.RoleId == FleetOperatorPolicy.RoleId)
                throw new InvalidOperationException("Fleet diagnosis requires a metered completion receipt.");
            if (current.State == TeamMemberOccurrenceStates.Completed) return current;
            if (current.State is not (TeamMemberOccurrenceStates.Admitted or TeamMemberOccurrenceStates.Claimed))
                throw new InvalidOperationException("Only an admitted occurrence can consume tokens.");
            var completed = current with { State = TeamMemberOccurrenceStates.Completed,
                InputTokens = input, OutputTokens = output, CacheReadTokens = cacheRead,
                CacheWriteTokens = cacheWrite, Project = project };
            state = AppendRunEvent(state, success ? completed : completed with { State = TeamMemberOccurrenceStates.Failed },
                "run-end", finishedAt ?? DateTime.UtcNow, outputs: outputIds);
            Save(workspaceId, state with { Receipts = state.Receipts.Select(r => r.Key == key ? completed : r).ToList() });
            return completed;
        }
    }

    public TeamMemberOccurrenceReceipt? Claim(string workspaceId, string key, string hostId, DateTime now,
        string groundsDigest, string model, string? project = null, string? cliType = null,
        string? thinkingLevel = null, TeamMemberRouteEvidence? modelRouting = null,
        IReadOnlyList<string>? sourceIds = null, string? executionHostId = null,
        TeamMemberOccurrenceReceipt? groundsReceipt = null,
        IReadOnlyList<StudioDecisionSource>? readSources = null, IReadOnlyList<string>? omittedSources = null, bool cardPlanning = false)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var current = state.Receipts.FirstOrDefault(r => r.Key == key);
            if (current is null || current.State != TeamMemberOccurrenceStates.Admitted || current.HostId != hostId
                || !CanClaimBefore(current, now)) return null;
            if (groundsReceipt is not null && groundsReceipt.Key != key) return null;
            var input = groundsReceipt ?? current;
            var claimed = current with { State = TeamMemberOccurrenceStates.Claimed,
                DescriptorRevision = input.DescriptorRevision, DescriptorDigest = input.DescriptorDigest,
                ActivationRevision = input.ActivationRevision,
                UnreadEvents = input.UnreadEvents, TriggerRefs = input.TriggerRefs,
                TriggerKinds = input.TriggerKinds, FactFloors = input.FactFloors,
                ClaimToken = Guid.NewGuid().ToString("N"), ClaimedAtUtc = now,
                ExecutionHostId = executionHostId,
                GroundsDigest = groundsDigest, HistoryReadSources = null, Model = model, Project = project ?? current.Project,
                CliType = cliType, ThinkingLevel = thinkingLevel, ModelRouting = modelRouting, CardPlanning = cardPlanning };
            state = AppendRunEvent(state, claimed, "run-start", now, sourceIds,
                readSources: readSources, omittedSources: omittedSources);
            Save(workspaceId, state with { Receipts = state.Receipts.Select(r => r.Key == key ? claimed : r).ToArray() });
            return claimed;
        }
    }

    internal void FailOversizedSession(TeamMemberOccurrenceReceipt receipt, DateTime now)
    {
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            var current = state.Receipts.FirstOrDefault(row => row.Key == receipt.Key);
            if (current != receipt || current.State != TeamMemberOccurrenceStates.Admitted) return;
            const string reason = "session-instructions-too-long";
            var failed = current with
            {
                State = TeamMemberOccurrenceStates.Failed, Reason = reason,
                FinishedAtUtc = now, ReservedTokens = 0, HostId = null, LastNoCallAtUtc = now,
                NoCalls = [.. current.NoCalls, new(now, reason)],
            };
            state = AppendRunEvent(state, failed, "run-end", now, reason: failed.Reason);
            Save(receipt.WorkspaceId, state with
                { Receipts = state.Receipts.Select(row => row.Key == receipt.Key ? failed : row).ToArray() });
        }
    }

    internal TeamMemberOccurrenceReceipt? DeclineFleetClaim(TeamMemberOccurrenceReceipt receipt, DateTime now, string reason)
    {
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            var current = state.Receipts.FirstOrDefault(row => row.Key == receipt.Key);
            if (current != receipt || current.RoleId != FleetOperatorPolicy.RoleId ||
                current.State != TeamMemberOccurrenceStates.Admitted) return null;
            var declined = current with { State = TeamMemberOccurrenceStates.Waiting, HostId = null,
                Reason = reason, ReservedTokens = 0, UsageMetered = null,
                NoCalls = [.. current.NoCalls, new(now, reason)] };
            Save(receipt.WorkspaceId, state with
                { Receipts = state.Receipts.Select(row => row.Key == receipt.Key ? declined : row).ToArray() });
            return declined;
        }
    }

    public TeamMemberOccurrenceReceipt? Finish(string workspaceId, string key, string hostId,
        string claimToken, bool success, string? reason, long input, long output, string? project,
        string? actualModel = null, long cacheRead = 0, long cacheWrite = 0,
        bool? usageMetered = null, DateTime? finishedAt = null)
        => FinishLease(workspaceId, key, hostId, claimToken, success, reason, input, output, project,
            actualModel, cacheRead, cacheWrite, usageMetered, finishedAt ?? DateTime.UtcNow, null, null);

    internal TeamMemberOccurrenceReceipt? StageFleetCompletion(TeamMemberLeaseCompletion completion, DateTime now,
        Func<TeamMemberOccurrenceReceipt, FleetDiagnosisPublication> preparePublication)
        => FinishLease(completion.WorkspaceId, completion.Key, completion.RunnerId, completion.ClaimToken,
            true, null, completion.InputTokens, completion.OutputTokens, null, completion.Model,
            completion.CacheReadTokens, completion.CacheWriteTokens, true, now, preparePublication, null);

    internal TeamMemberOccurrenceReceipt? FinishWithPublication(TeamMemberLeaseCompletion completion, string? project,
        TeamMemberReportPublication publication, DateTime now)
        => FinishLease(completion.WorkspaceId, completion.Key, completion.RunnerId, completion.ClaimToken,
            true, null, completion.InputTokens, completion.OutputTokens, project, completion.Model,
            completion.CacheReadTokens, completion.CacheWriteTokens, null, now, null, publication);

    private TeamMemberOccurrenceReceipt? FinishLease(string workspaceId, string key, string hostId,
        string claimToken, bool success, string? reason, long input, long output, string? project,
        string? actualModel, long cacheRead, long cacheWrite, bool? usageMetered, DateTime finishedAt,
        Func<TeamMemberOccurrenceReceipt, FleetDiagnosisPublication>? preparePublication,
        TeamMemberReportPublication? publication)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var current = state.Receipts.FirstOrDefault(r => r.Key == key);
            if (current is null || current.PendingFleetReport is not null || current.State != TeamMemberOccurrenceStates.Claimed
                && !(current.State == TeamMemberOccurrenceStates.Failed && current.Reason == "team-member-lease-expired"
                     && current.ReservedTokens > 0 && current.UsageMetered == false && usageMetered == true)
                || current.HostId != hostId || current.ClaimToken != claimToken) return null;
            if (current.RoleId == FleetOperatorPolicy.RoleId && success && preparePublication is null) return null;
            if (preparePublication is not null && (current.RoleId != FleetOperatorPolicy.RoleId ||
                current.State != TeamMemberOccurrenceStates.Claimed || current.ClaimedAtUtc is not { } claimedAt ||
                claimedAt.AddMinutes(Duration(current)) <= finishedAt)) return null;
            var finished = current with { State = success ? TeamMemberOccurrenceStates.Completed : TeamMemberOccurrenceStates.Failed,
                Reason = reason, InputTokens = Math.Max(0, input), OutputTokens = Math.Max(0, output),
                CacheReadTokens = Math.Max(0, cacheRead), CacheWriteTokens = Math.Max(0, cacheWrite),
                Project = project ?? current.Project, ActualModel = actualModel, FinishedAtUtc = finishedAt,
                UsageMetered = usageMetered ?? current.UsageMetered,
                RequestedWakeAtUtc = publication?.Response.NextWakeAt };
            if (success && current.UnreadEvents.Count > 0)
                state = MarkRead(state, current);
            // Store the accepted output and charge before projecting it to the item and report stores.
            if (preparePublication is not null)
                finished = finished with { State = TeamMemberOccurrenceStates.Claimed, FinishedAtUtc = null,
                    PendingFleetReport = preparePublication(finished) };
            var pending = state.PendingReports;
            if (publication is not null)
            {
                var next = pending?.ToDictionary() ?? new Dictionary<string, TeamMemberReportPublication>();
                next.Add(key, publication);
                pending = next;
            }
            if (!success && current.CardPlanning)
                state = AppendCardPlanEvent(state, finished, finishedAt, new([], reason));
            if (preparePublication is null && publication is null)
                state = AppendRunEvent(state, finished,
                    current.State == TeamMemberOccurrenceStates.Failed ? "usage-settled" : "run-end", finishedAt);
            Save(workspaceId, state with
            {
                Receipts = state.Receipts.Select(r => r.Key == key ? finished : r).ToArray(),
                PendingReports = pending,
            });
            return finished;
        }
    }

    internal IReadOnlyDictionary<string, TeamMemberReportPublication> PendingReports(string workspaceId)
    {
        lock (_gate) return Load(workspaceId).PendingReports ?? new Dictionary<string, TeamMemberReportPublication>();
    }

    internal void MarkReportPublished(TeamMemberOccurrenceReceipt receipt, IReadOnlyList<string> outputs,
        IReadOnlyList<string> memoryWrites, TeamMemberCardPlanResult? plan = null)
    {
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            if (state.PendingReports is not { } pending || !pending.ContainsKey(receipt.Key)) return;
            var remaining = pending.ToDictionary();
            remaining.Remove(receipt.Key);
            if (plan is not null)
                state = AppendCardPlanEvent(state, receipt, receipt.FinishedAtUtc!.Value, plan);
            state = AppendRunEvent(state, receipt, "run-end", receipt.FinishedAtUtc!.Value,
                outputs: outputs, memoryWrites: memoryWrites);
            Save(receipt.WorkspaceId, state with { PendingReports = remaining.Count == 0 ? null : remaining });
        }
    }

    internal void FinishFleetPublication(TeamMemberOccurrenceReceipt receipt, IReadOnlyList<string>? outputs = null,
        IReadOnlyList<string>? memoryWrites = null)
    {
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            var current = state.Receipts.Single(row => row.Key == receipt.Key);
            if (current != receipt || current.PendingFleetReport is not { } pending)
                throw new InvalidOperationException("Fleet report publication changed before completion.");
            var finished = current with { State = TeamMemberOccurrenceStates.Completed,
                FinishedAtUtc = pending.Report.PublishedAtUtc, PendingFleetReport = null };
            state = AppendRunEvent(state, finished, "run-end", pending.Report.PublishedAtUtc,
                outputs: outputs, memoryWrites: memoryWrites);
            Save(receipt.WorkspaceId, state with
                { Receipts = state.Receipts.Select(row => row.Key == receipt.Key ? finished : row).ToArray() });
        }
    }

    internal bool RecordReadSource(string workspaceId, string key, string claimToken, StudioDecisionSource source, DateTime now)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var current = state.Receipts.SingleOrDefault(r => r.Key == key);
            if (current is null || !IsActiveClaim(current, now) || current.ClaimToken != claimToken)
                return false;
            var sources = current.HistoryReadSources ?? [];
            var toolUse = source.Kind == TeamMemberToolUseDigest.Source;
            // A repeated read still uses a turn, even when both result digests are identical.
            if (toolUse && current.ToolUseReads >= TeamMemberToolUseOperation.MaxReads) return false;
            if (!toolUse && sources.Contains(source)) return true;
            state = AppendRunEvent(state, current, "context-read", now, readSources: [source]);
            Save(workspaceId, state with
            {
                Receipts = state.Receipts.Select(r => r.Key == key
                    ? current with { HistoryReadSources = [.. sources, source] } : r).ToArray(),
            });
            return true;
        }
    }

    public void BindSession(string workspaceId, string key, string claimToken, string sessionId)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var current = state.Receipts.Single(r => r.Key == key);
            if (current.State != TeamMemberOccurrenceStates.Claimed || current.ClaimToken != claimToken)
                throw new InvalidOperationException("Team member lease changed before session binding.");
            Save(workspaceId, state with { Receipts = state.Receipts.Select(r => r.Key == key
                ? current with { SessionId = sessionId } : r).ToArray() });
        }
    }

    internal void StageSkillFindings(string workspaceId, PendingSkillFindings findings)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            if (state.SkillFindings?.Any(row => row.SessionId == findings.SessionId) == true) return;
            Save(workspaceId, state with { SkillFindings = [.. state.SkillFindings ?? [], findings] });
        }
    }

    internal IReadOnlyList<PendingSkillFindings> PendingSkillFindingsFor(string workspaceId)
    {
        lock (_gate) return Load(workspaceId).SkillFindings ?? [];
    }

    internal void MarkSkillFindingsPublished(string workspaceId, string sessionId)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            if (state.SkillFindings is not { } pending) return;
            var remaining = pending.Where(row => row.SessionId != sessionId).ToArray();
            if (remaining.Length == pending.Count) return;
            Save(workspaceId, state with { SkillFindings = remaining.Length == 0 ? null : remaining });
        }
    }

    private static bool Owns(TeamMemberActivationV1 activation, TeamMemberOccurrenceReceipt receipt)
        => activation.InstanceId is { } id ? receipt.InstanceId == id : receipt.TeamMemberId == activation.TeamMemberId;

    private sealed record GoalSession(string Cause, string Target, TimeZoneInfo Zone);

    private static GoalSession? GoalAdmission(string cause, string? target, TimeZoneInfo zone)
        => GoalOccurrence.IsGoal(cause) && target is not null ? new(cause, target, zone) : null;

    private static string? Refusal(TeamMemberActivationV1 activation, TeamMemberBudgetTeamMember? allowance,
        TeamMemberBudgetWeek budget, int maxOpen, IReadOnlyList<TeamMemberOccurrenceReceipt> receipts,
        DateTime now, TeamMemberAdmissionFacts facts, GoalSession? goal = null, RoundReference? round = null)
    {
        if (!facts.GrantLive) return "grant-not-live";
        if (!facts.MeterComplete) return "workspace-meter-unavailable";
        if (facts.QuotaStatus != WorkspaceQuotaPolicy.Ok) return "workspace-quota-warning";
        if (round is null && budget.TeamMembers.Values.Sum(x => x.AllowanceTokens) > budget.PoolTokens)
            return "allowances-exceed-pool";
        if (round is not null)
        {
            if (!round.OverLimit && (allowance is null || allowance.TokensLeft < RoundOccurrence.ExpectedTokens(round)))
                return RoundOccurrence.WeeklyBudgetUsedUp;
        }
        else if (goal is not null)
        {
            if (GoalOccurrence.Limit(goal.Cause, goal.Target, receipts, now, goal.Zone) is { } limit) return limit;
        }
        else if (allowance is null || allowance.UsedTokens >= allowance.AllowanceTokens
            || allowance.UsedSessions >= allowance.AllowanceSessions) return "team-member-allowance-exhausted";
        if (budget.UsedTokens >= budget.PoolTokens) return "team-member-pool-exhausted";
        if (round is null && budget.UsedSessions >= budget.TeamMembers.Values.Sum(x => x.AllowanceSessions))
            return "team-member-pool-sessions-exhausted";
        var open = receipts.Where(r => r.State is TeamMemberOccurrenceStates.Admitted or TeamMemberOccurrenceStates.Claimed
            && (r.ReservedTokens > 0 || r.CreatedAtUtc.AddMinutes(activation.Allowance.MinutesPerSession) > now)).ToList();
        if (open.Any(r => Owns(activation, r))) return "team-member-occurrence-open";
        if (open.Count >= maxOpen) return "workspace-occurrences-full";
        if (!facts.ModelReady) return "model-route-wait";
        if (facts.IdleHostIds.Count == 0) return "runner-slot-unavailable";
        return null;
    }

    /// <summary>A configured workspace limit provides a tenth of its tokens to the team.</summary>
    internal static long DefaultPool(long? workspaceLimit)
        => workspaceLimit is { } limit ? Math.Max(0, limit / 10) : DefaultWeeklyPool;

    private static TeamMemberBudgetWeek BudgetLocked(State state, DateTime now, long? workspaceLimit,
        IReadOnlyList<TeamMemberActivationV1> activations)
    {
        var start = WeekStart(now);
        var end = start.AddDays(7);
        var week = state.Receipts.Where(r => r.CreatedAtUtc >= start && r.CreatedAtUtc < end).ToList();
        var pool = state.PoolOverride ?? DefaultPool(workspaceLimit);
        var members = week.Where(r => !GoalOccurrence.IsGoal(r.WakeCause)).ToList();
        var byTeamMember = activations.ToDictionary(a => a.InstanceId ?? a.TeamMemberId, a =>
        {
            var rows = members.Where(r => Owns(a, r)).ToList();
            return new TeamMemberBudgetTeamMember(a.State is TeamMemberStates.Inactive or TeamMemberStates.Retired ? 0 : a.Allowance.TokensPerWeek,
                a.State is TeamMemberStates.Inactive or TeamMemberStates.Retired ? 0 : a.Allowance.SessionsPerWeek + (a.Allowance.InvestigationsPerWeek ?? 0),
                rows.Sum(r => r.BudgetTokens), rows.Count(UsesSession));
        }, StringComparer.Ordinal);
        var goals = week.Where(r => GoalOccurrence.IsGoal(r.WakeCause))
            .Select(r => (Row: r, Goal: GoalOccurrence.Target(r) is { } target ? GoalOccurrence.ParseReference(target) : null))
            .Where(pair => pair.Goal is not null)
            .GroupBy(pair => (pair.Row.InstanceId, pair.Row.TeamMemberId, pair.Goal!.Value.Project, pair.Goal.Value.Key))
            .Select(group => new TeamMemberBudgetGoal(group.Key.InstanceId, group.Key.TeamMemberId, group.Key.Project,
                group.Key.Key, group.Count(pair => UsesSession(pair.Row)), group.Sum(pair => pair.Row.BudgetTokens)))
            .OrderBy(goal => goal.InstanceId, StringComparer.Ordinal).ThenBy(goal => goal.Project, StringComparer.Ordinal)
            .ThenBy(goal => goal.Key, StringComparer.Ordinal).ToArray();
        return new(start, end, pool, week.Sum(r => r.BudgetTokens), members.Count(UsesSession), byTeamMember)
            { Goals = goals };
    }

    internal static DateTime WeekStart(DateTime now) => now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));

    // The round only spends tokens. A failed call with no usage takes no weekly session either.
    internal static bool UsesSession(TeamMemberOccurrenceReceipt receipt)
        => !RoundOccurrence.IsRound(receipt.WakeCause) && receipt.State != TeamMemberOccurrenceStates.Waiting &&
           !(receipt.State == TeamMemberOccurrenceStates.Failed && receipt.InputTokens == 0 && receipt.OutputTokens == 0
             && receipt.BudgetTokens == 0) &&
           (receipt.RoleId != FleetOperatorPolicy.RoleId || receipt.ReservedTokens > 0 || receipt.ClaimedAtUtc is not null);

    private static IEnumerable<string> TriggerKinds(IReadOnlyList<TeamMemberTrigger> triggers, IReadOnlyList<string> refs)
        => triggers.Where(trigger => refs.Contains(trigger.Ref)).Select(trigger => trigger.Type)
            .Concat(refs.Where(reference => reference is "cadence" or "investigation"));

    public static string Key(string workspaceId, string teamMemberId, DateTime windowEnd, string revision)
        => string.Join("|", workspaceId, teamMemberId, windowEnd.ToString("O"), revision);

    private State Load(string workspaceId)
    {
        if (_states.TryGetValue(workspaceId, out var state)) return state;
        var path = TeamMemberDataNames.ReadPath(PathFor(workspaceId));
        state = path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json) ?? new(null, 2, [])
            : new(null, 2, []);
        _states[workspaceId] = state;
        return state;
    }

    private void Save(string workspaceId, State state)
    {
        if (PathFor(workspaceId) is { } path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
            File.Move(temp, path, true);
        }
        _states[workspaceId] = state;
    }

    private string? PathFor(string workspaceId)
    {
        if (_root is null) return null;
        if (!TeamMemberSlug.Pattern().IsMatch(workspaceId))
            throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, workspaceId + ".json");
    }
}
