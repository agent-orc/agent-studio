using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Quota;
using AgentStudio.Cli;

namespace AgentStudio.Personas;

public sealed record PersonaTrigger(DateTime At, string Type, string Ref, int Floor = 0);

public static class PersonaOccurrenceStates
{
    public const string Admitted = "admitted";
    public const string Claimed = "claimed";
    public const string Waiting = "waiting";
    public const string Completed = "completed";
    public const string Failed = "failed";
}

/// <summary>One durable admission or no-call receipt. PT-4 fills the usage when the session ends.</summary>
public sealed record PersonaOccurrenceReceipt(
    string Key, string WorkspaceId, string PersonaId, string RoleId, string DescriptorRevision,
    DateTime WindowEndUtc, DateTime CreatedAtUtc, string State, string? Reason,
    IReadOnlyList<string> TriggerRefs, string? HostId, long InputTokens = 0,
    long OutputTokens = 0, long CacheReadTokens = 0, long CacheWriteTokens = 0,
    string? Project = null)
{
    public IReadOnlyList<string> TriggerKinds { get; init; } = [];
    public string InstanceId => PersonaActivationStore.InstanceKey(WorkspaceId, PersonaId);
    public long Tokens => WorkspaceQuotaPolicy.ModelTokens(InputTokens, OutputTokens, CacheReadTokens, CacheWriteTokens);
    public IReadOnlyList<PersonaNoCallAttempt> NoCalls { get; init; } = [];
    public DateTime? LastNoCallAtUtc { get; init; }
    public string? ClaimToken { get; init; }
    public DateTime? ClaimedAtUtc { get; init; }
    public string? ExecutionHostId { get; init; }
    public string? GroundsDigest { get; init; }
    public string? DescriptorDigest { get; init; }
    public string? Model { get; init; }
    public string? ActualModel { get; init; }
    public string? CliType { get; init; }
    public string? ThinkingLevel { get; init; }
    public PersonaRouteEvidence? ModelRouting { get; init; }
    public string? SessionId { get; init; }
    public DateTime? FinishedAtUtc { get; init; }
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
    public long BudgetTokens => UsageMetered == false ? Math.Max(Tokens, ReservedTokens) : Tokens;
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal FleetDiagnosisPublication? PendingFleetReport { get; init; }
}

internal sealed record FleetDiagnosisPublication(PersonaReportRecordV1 Report, PersonaGroundsV1 Grounds,
    IReadOnlyList<PersonaItemDraftV1> Drafts);

public sealed record PersonaNoCallAttempt(DateTime AtUtc, string Reason);

internal sealed record PersonaReportPublication(PersonaActivationV1 Activation, PersonaOccurrenceResponseV1 Response);

public sealed record PersonaBudgetWeek(DateTime StartUtc, DateTime EndUtc, long PoolTokens,
    long UsedTokens, int UsedSessions, IReadOnlyDictionary<string, PersonaBudgetPersona> Personas);
public sealed record PersonaBudgetPersona(long AllowanceTokens, int AllowanceSessions,
    long UsedTokens, int UsedSessions);

/// <summary>Typed facts assembled by the Watcher. The policy never asks a model.</summary>
public sealed record PersonaAdmissionFacts(string QuotaStatus, bool MeterComplete,
    IReadOnlyList<string> IdleHostIds, bool GrantLive, bool ModelReady = true,
    bool InvestigationModelReady = true, IReadOnlyList<string>? InvestigationIdleHostIds = null);

/// <summary>
/// PT-D3 and PT-D4 option B. A single application store owns occurrence keys and
/// weekly receipts. All decisions happen under one lock and persist atomically,
/// so repeated sweeps and restarts cannot admit a second copy of a key.
/// </summary>
public sealed partial class PersonaSchedulingService
{
    /// <summary>Owner "Run now" trigger; it needs no descriptor opt-in and its window ends at the request.</summary>
    public const string ManualRunTrigger = "manual.run";

    private sealed record State(long? PoolOverride, int MaxOpenPerWorkspace,
        IReadOnlyList<PersonaOccurrenceReceipt> Receipts,
        IReadOnlyDictionary<string, PersonaReportPublication>? PendingReports = null)
    {
        public IReadOnlyDictionary<string, LogChain> Logs { get; init; } = new Dictionary<string, LogChain>();
        public IReadOnlyList<InstallationAssignment> Assignments { get; init; } = [];
        public IReadOnlyList<PendingAssignment> AssignmentDrafts { get; init; } = [];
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

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _root;
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);

    public PersonaSchedulingService(IConfiguration configuration)
        : this(string.IsNullOrWhiteSpace(configuration["TaskRepository"]) ? null
            : Path.Combine(configuration["TaskRepository"]!, ".metadata", "persona-scheduling")) { }

    public PersonaSchedulingService(string? root) => _root = root;

    public IReadOnlyList<PersonaOccurrenceReceipt> Receipts(string workspaceId)
    {
        lock (_gate) return [.. Load(workspaceId).Receipts];
    }

    internal PersonaOccurrenceReceipt RecordModelWatch(PersonaActivationV1 activation, DateTime periodEnd,
        DateTime observedAt, ModelWatchObservation observation)
    {
        const string scope = InstallationModelWatch.ScopeId;
        var revision = $"{activation.DescriptorRevision}:{activation.ActivationRevision}";
        var key = Key(scope, activation.InstanceId ?? activation.PersonaId, periodEnd, revision);
        var legacyKey = Key(scope, activation.PersonaId, periodEnd, revision);
        lock (_gate)
        {
            var state = Load(scope);
            var existing = state.Receipts.FirstOrDefault(receipt => receipt.Key == key || receipt.Key == legacyKey);
            if (existing is not null) return existing;
            var receipt = new PersonaOccurrenceReceipt(key, scope, activation.PersonaId,
                InstallationModelWatch.RoleId, activation.DescriptorRevision, periodEnd, observedAt,
                PersonaOccurrenceStates.Completed, "fact-only", ["model-watch.cadence"], null)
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

    internal PersonaOccurrenceReceipt RecordInstallationDuty(PersonaActivationV1 activation, DateTime observedAt,
        InstallationDutySnapshot snapshot)
    {
        const string scope = InstallationModelWatch.ScopeId;
        var revision = $"{activation.DescriptorRevision}:{activation.ActivationRevision}:{snapshot.Duty}:{snapshot.Trigger}";
        var key = Key(scope, activation.InstanceId ?? activation.PersonaId, snapshot.Period.CutoffUtc, revision);
        var legacyKey = Key(scope, activation.PersonaId, snapshot.Period.CutoffUtc, revision);
        lock (_gate)
        {
            var state = Load(scope);
            var existing = state.Receipts.FirstOrDefault(receipt => receipt.Key == key || receipt.Key == legacyKey);
            if (existing is not null) return existing;
            var row = new PersonaOccurrenceReceipt(key, scope, activation.PersonaId,
                activation.RoleId ?? activation.PersonaId, activation.DescriptorRevision,
                snapshot.Period.CutoffUtc, observedAt, PersonaOccurrenceStates.Completed, "fact-only", [snapshot.Trigger], null)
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

    /// <summary>The project token ledger reads completed receipt usage as consumer persona:&lt;id&gt;.</summary>
    public IReadOnlyList<PersonaOccurrenceReceipt> TokenReceipts(string project)
    {
        lock (_gate)
        {
            var ids = _root is null || !Directory.Exists(_root) ? []
                : Directory.GetFiles(_root, "*.json").Select(Path.GetFileNameWithoutExtension).ToArray();
            return ids.OfType<string>().Concat(_states.Keys).Distinct(StringComparer.Ordinal).SelectMany(id => Load(id).Receipts)
                .Where(r => (r.State == PersonaOccurrenceStates.Completed ||
                    r.RoleId == FleetOperatorPolicy.RoleId && r.State == PersonaOccurrenceStates.Failed) && r.Tokens > 0
                    && string.Equals(r.Project, project, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
    }

    public PersonaBudgetWeek Budget(string workspaceId, DateTime now, long? workspaceLimit,
        IReadOnlyList<PersonaActivationV1> activations)
    {
        lock (_gate) return BudgetLocked(Load(workspaceId), now, workspaceLimit, activations);
    }

    /// <summary>Reserve one Packer text call in the same weekly ledger as persona sessions.
    /// An interrupted call keeps its reservation; retrying the receipt never spends twice.</summary>
    public bool ReserveRecut(string workspaceId, string key, string project, DateTime now,
        IReadOnlyList<PersonaActivationV1> activations, long envelope, string personaId = "packer",
        string? model = null, IReadOnlyList<string>? sourceIds = null)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            if (state.Receipts.Any(r => r.Key == key)) return false;
            var activation = activations.FirstOrDefault(a => a.PersonaId == personaId
                && (a.RoleId ?? a.Descriptor.Id) == "packer" && a.State is PersonaStates.Active or PersonaStates.Shadow);
            var budget = BudgetLocked(state, now, null, activations);
            var allowance = activation is null ? null : budget.Personas.GetValueOrDefault(activation.InstanceId ?? activation.PersonaId);
            if (activation is null || allowance is null || envelope <= 0
                || budget.Personas.Values.Sum(p => p.AllowanceTokens) > budget.PoolTokens
                || allowance.UsedTokens + envelope > allowance.AllowanceTokens
                || budget.UsedTokens + envelope > budget.PoolTokens
                || allowance.UsedSessions >= allowance.AllowanceSessions) return false;
            var row = new PersonaOccurrenceReceipt(key, workspaceId, activation.PersonaId, "dispatcher",
                activation.DescriptorRevision, now, now, PersonaOccurrenceStates.Admitted, "dispatch.recut.text",
                [key], null, InputTokens: envelope, Project: project)
            {
                Model = model, TriggerKinds = ["dispatch.recut.text"],
            };
            state = AppendRunEvent(state, row with { State = PersonaOccurrenceStates.Claimed },
                "run-start", now, sourceIds);
            Save(workspaceId, state with { Receipts = [.. state.Receipts, row] });
            return true;
        }
    }

    public void SetBudget(string workspaceId, long? poolTokens, int maxOpenPerWorkspace,
        long activeAllowances = 0)
    {
        if (poolTokens is < 0 || maxOpenPerWorkspace is < 1 or > 4)
            throw new ArgumentException("Persona pool must be nonnegative and open occurrences 1 to 4.");
        if (poolTokens is { } size && activeAllowances > size)
            throw new ArgumentException("Active persona allowances exceed the pool.");
        lock (_gate)
        {
            var state = Load(workspaceId) with { PoolOverride = poolTokens, MaxOpenPerWorkspace = maxOpenPerWorkspace };
            Save(workspaceId, state);
        }
    }

    public IReadOnlyList<PersonaOccurrenceReceipt> Sweep(string workspaceId, DateTime now,
        long? workspaceLimit, IReadOnlyList<PersonaActivationV1> activations,
        IReadOnlyDictionary<string, IReadOnlyList<PersonaTrigger>> triggers,
        Func<PersonaActivationV1, PersonaAdmissionFacts> facts,
        TimeZoneInfo? timeZone = null, bool retryWaitingOnly = false)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var receipts = state.Receipts.ToList();
            var changed = new List<PersonaOccurrenceReceipt>();
            for (var n = 0; !retryWaitingOnly && n < receipts.Count; n++)
            {
                var claimed = receipts[n];
                if (claimed.State == PersonaOccurrenceStates.Admitted &&
                    !CanClaimBefore(claimed, now))
                {
                    receipts[n] = claimed with { State = PersonaOccurrenceStates.Failed,
                        Reason = "runner-lease-unclaimed",
                        ReservedTokens = 0,
                        UsageMetered = claimed.ReservedTokens > 0 ? null : claimed.UsageMetered,
                        NoCalls = [.. claimed.NoCalls,
                            new PersonaNoCallAttempt(now, "runner-lease-unclaimed")],
                        LastNoCallAtUtc = now };
                    if (claimed.Reason == "dispatch.recut.text" && claimed.TriggerKinds.Count != 0)
                        state = AppendRunEvent(state, receipts[n], "run-end", now);
                    changed.Add(receipts[n]);
                    continue;
                }
                if (claimed.State != PersonaOccurrenceStates.Claimed || claimed.PendingFleetReport is not null ||
                    claimed.ClaimedAtUtc is null ||
                    claimed.ClaimedAtUtc.Value.AddMinutes(Duration(claimed)) > now)
                    continue;
                receipts[n] = claimed with { State = PersonaOccurrenceStates.Failed,
                    Reason = "persona-lease-expired", FinishedAtUtc = now };
                state = AppendRunEvent(state, receipts[n], "run-end", now);
                changed.Add(receipts[n]);
            }
            foreach (var activation in activations.Where(a => a.State is PersonaStates.Active or PersonaStates.Shadow))
            {
                if (CardStewardRole.Is(activation)) continue;
                var instanceTriggers = triggers.GetValueOrDefault(activation.InstanceId ?? activation.PersonaId)
                    ?? triggers.GetValueOrDefault(activation.PersonaId) ?? [];
                if (FleetOperatorPolicy.Is(activation))
                {
                    SweepFleet(activation, workspaceId, now, workspaceLimit, activations,
                        instanceTriggers, facts, state, receipts, changed, retryWaitingOnly);
                    continue;
                }
                var due = (retryWaitingOnly ? [] : Due(activation, now, instanceTriggers, timeZone ?? TimeZoneInfo.Utc))
                    .Concat(receipts.Where(r => Owns(activation, r)
                        && r.DescriptorRevision == activation.DescriptorRevision
                        && r.State == PersonaOccurrenceStates.Waiting && r.WindowEndUtc.AddDays(7) > now
                        && (!retryWaitingOnly || IsWaitingForSlot(r, now)))
                        .Select(r => (WindowEnd: r.WindowEndUtc, Refs: r.TriggerRefs)))
                    .DistinctBy(item => item.WindowEnd)
                    .OrderBy(item => item.WindowEnd).ToArray();
                foreach (var (windowEnd, refs) in due)
                {
                    var key = Key(workspaceId, activation.InstanceId ?? activation.PersonaId, windowEnd, activation.DescriptorRevision);
                    var legacyKey = Key(workspaceId, activation.PersonaId, windowEnd, activation.DescriptorRevision);
                    var floors = instanceTriggers
                        .Where(t => refs.Contains(t.Ref) && t.Floor >= 70)
                        .GroupBy(t => t.Ref, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Max(t => t.Floor), StringComparer.Ordinal);
                    var existing = receipts.FindIndex(r => r.Key == key || r.Key == legacyKey);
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
                            ? current : current with { TriggerRefs = joined, FactFloors = mergedFloors, TriggerKinds = triggerKinds };
                        if (current.State == PersonaOccurrenceStates.Waiting)
                        {
                            updated = updated with { ActivationRevision = activation.ActivationRevision };
                            var retryBudget = BudgetLocked(state with { Receipts = receipts }, now, workspaceLimit, activations);
                            var retryAdmission = Available(facts(activation), receipts, now);
                            var retryReason = Refusal(activation, retryBudget.Personas.GetValueOrDefault(activation.InstanceId ?? activation.PersonaId),
                                retryBudget, state.MaxOpenPerWorkspace, receipts, now, retryAdmission);
                            if (retryReason is null)
                                updated = updated with { State = PersonaOccurrenceStates.Admitted, Reason = null,
                                    HostId = retryAdmission.IdleHostIds.First(), CreatedAtUtc = now };
                            else if (retryWaitingOnly)
                                continue;
                            else
                                updated = updated with { Reason = retryReason,
                                    LastNoCallAtUtc = now,
                                    NoCalls = retryReason == current.Reason ? current.NoCalls
                                        : [.. current.NoCalls, new PersonaNoCallAttempt(now, retryReason)] };
                        }
                        if (updated != current)
                        {
                            receipts[existing] = updated;
                            changed.Add(updated);
                        }
                        continue;
                    }
                    var budget = BudgetLocked(state with { Receipts = receipts }, now, workspaceLimit, activations);
                    var allowance = budget.Personas.GetValueOrDefault(activation.InstanceId ?? activation.PersonaId);
                    var admission = Available(facts(activation), receipts, now);
                    var reason = Refusal(activation, allowance, budget, state.MaxOpenPerWorkspace,
                        receipts, now, admission);
                    var host = reason is null ? admission.IdleHostIds.FirstOrDefault() : null;
                    var receipt = new PersonaOccurrenceReceipt(key, workspaceId, activation.PersonaId,
                        activation.RoleId ?? activation.Descriptor.Id, activation.DescriptorRevision,
                        windowEnd, now, reason is null ? PersonaOccurrenceStates.Admitted : PersonaOccurrenceStates.Waiting,
                        reason, refs, host)
                    {
                        NoCalls = reason is null ? [] : [new PersonaNoCallAttempt(now, reason)],
                        LastNoCallAtUtc = reason is null ? null : now,
                        FactFloors = floors,
                        TriggerKinds = TriggerKinds(instanceTriggers, refs).Distinct().ToArray(),
                        DescriptorDigest = activation.DescriptorDigest,
                        ActivationRevision = activation.ActivationRevision,
                        FirstTriggerAtUtc = instanceTriggers
                            .Where(t => refs.Contains(t.Ref)).Select(t => (DateTime?)t.At)
                            .Min() ?? windowEnd,
                    };
                    receipts.Add(receipt);
                    changed.Add(receipt);
                }
            }
            if (changed.Count > 0) Save(workspaceId, state with { Receipts = receipts });
            return changed;
        }
    }

    private static void SweepFleet(PersonaActivationV1 activation, string workspaceId, DateTime now,
        long? workspaceLimit, IReadOnlyList<PersonaActivationV1> activations, IReadOnlyList<PersonaTrigger> triggers,
        Func<PersonaActivationV1, PersonaAdmissionFacts> facts, State state,
        List<PersonaOccurrenceReceipt> receipts, List<PersonaOccurrenceReceipt> changed, bool retryWaitingOnly)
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
            var key = Key(workspaceId, activation.InstanceId ?? activation.PersonaId, window, activation.DescriptorRevision);
            var legacyKey = Key(workspaceId, activation.PersonaId, window, activation.DescriptorRevision);
            var index = receipts.FindIndex(r => r.Key == key || r.Key == legacyKey);
            var previous = index >= 0 ? receipts[index] : null;
            key = previous?.Key ?? key;
            if (previous is not null && previous.State != PersonaOccurrenceStates.Waiting) continue;
            if (retryWaitingOnly && (previous is null || !IsWaitingForSlot(previous, now))) continue;
            var budget = BudgetLocked(state with { Receipts = receipts }, now, workspaceLimit, activations);
            var allowance = budget.Personas[activation.InstanceId ?? activation.PersonaId];
            var admission = facts(activation);
            if (strong) admission = admission with
            {
                ModelReady = admission.InvestigationModelReady,
                IdleHostIds = admission.InvestigationIdleHostIds ?? admission.IdleHostIds,
            };
            admission = Available(admission, receipts, now);
            var roleRows = receipts.Where(r => Owns(activation, r) && r.RoleId == FleetOperatorPolicy.RoleId
                && r.CreatedAtUtc >= weekStart && r.State != PersonaOccurrenceStates.Waiting
                && (r.ReservedTokens > 0 || r.ClaimedAtUtc is not null)).ToArray();
            var envelope = FleetOperatorPolicy.TokenEnvelope(strong);
            var reason = Refusal(activation, allowance, budget, state.MaxOpenPerWorkspace, receipts, now, admission)
                ?? (roleRows.Any(r => IsInvestigation(r) == strong && (strong || r.CreatedAtUtc.Date == now.Date))
                    || roleRows.Count(r => !IsInvestigation(r)) >= Math.Min(7, activation.Allowance.SessionsPerWeek) && !strong
                    ? "fleet-session-limit"
                    : budget.UsedTokens + envelope > budget.PoolTokens ? "persona-pool-exhausted"
                    : allowance.UsedTokens + envelope > allowance.AllowanceTokens
                      || roleRows.Sum(r => r.BudgetTokens) + envelope > 60_000
                        ? "persona-allowance-exhausted" : null);
            var triggerRefs = refs.Prepend(strong ? "investigation" : "cadence").ToArray();
            if (retryWaitingOnly && reason is not null) continue;
            if (previous is not null && previous.Reason == reason && reason is not null &&
                triggerRefs.SequenceEqual(previous.TriggerRefs))
                continue;
            var row = new PersonaOccurrenceReceipt(key, workspaceId, activation.PersonaId, FleetOperatorPolicy.RoleId,
                activation.DescriptorRevision, window, now,
                reason is null ? PersonaOccurrenceStates.Admitted : PersonaOccurrenceStates.Waiting,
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

    internal static bool IsInvestigation(PersonaOccurrenceReceipt receipt)
        => receipt.TriggerRefs.Contains("investigation", StringComparer.Ordinal);

    internal static int Duration(PersonaOccurrenceReceipt receipt)
        => receipt.SessionMinutes ?? (IsInvestigation(receipt) ? 15 : 5);

    private static bool CanClaimBefore(PersonaOccurrenceReceipt receipt, DateTime now)
        => receipt.CreatedAtUtc.AddMinutes(30) > now
           && (receipt.RoleId != FleetOperatorPolicy.RoleId || receipt.CreatedAtUtc.Date == now.Date);

    internal static bool IsWaitingForSlot(PersonaOccurrenceReceipt receipt, DateTime now)
        => receipt.State == PersonaOccurrenceStates.Waiting && receipt.WindowEndUtc <= now
            && receipt.WindowEndUtc.AddDays(7) > now
            && receipt.Reason is "runner-slot-unavailable" or "persona-occurrence-open"
                or "workspace-occurrences-full" or "ready-card-waiting";

    internal static bool IsActiveClaim(PersonaOccurrenceReceipt receipt, DateTime now)
        => receipt.State == PersonaOccurrenceStates.Claimed && receipt.ClaimedAtUtc is { } claimedAt
            && claimedAt.AddMinutes(Duration(receipt)) > now;

    private static PersonaAdmissionFacts Available(PersonaAdmissionFacts raw,
        IReadOnlyList<PersonaOccurrenceReceipt> receipts, DateTime now)
    {
        var occupied = receipts.Where(r => IsActiveClaim(r, now) ||
            r.State == PersonaOccurrenceStates.Admitted && CanClaimBefore(r, now)).Select(r => r.HostId).ToHashSet();
        return raw with { IdleHostIds = raw.IdleHostIds.Where(id => !occupied.Contains(id)).ToArray() };
    }

    /// <summary>PT-4 records a completed call; this is idempotent for a replayed receipt.</summary>
    public PersonaOccurrenceReceipt Complete(string workspaceId, string key, long input, long output,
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
            if (current.State == PersonaOccurrenceStates.Completed) return current;
            if (current.State is not (PersonaOccurrenceStates.Admitted or PersonaOccurrenceStates.Claimed))
                throw new InvalidOperationException("Only an admitted occurrence can consume tokens.");
            var completed = current with { State = PersonaOccurrenceStates.Completed,
                InputTokens = input, OutputTokens = output, CacheReadTokens = cacheRead,
                CacheWriteTokens = cacheWrite, Project = project };
            state = AppendRunEvent(state, success ? completed : completed with { State = PersonaOccurrenceStates.Failed },
                "run-end", finishedAt ?? DateTime.UtcNow, outputs: outputIds);
            Save(workspaceId, state with { Receipts = state.Receipts.Select(r => r.Key == key ? completed : r).ToList() });
            return completed;
        }
    }

    public PersonaOccurrenceReceipt? Claim(string workspaceId, string key, string hostId, DateTime now,
        string groundsDigest, string model, string? project = null, string? cliType = null,
        string? thinkingLevel = null, PersonaRouteEvidence? modelRouting = null,
        IReadOnlyList<string>? sourceIds = null, string? executionHostId = null)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var current = state.Receipts.FirstOrDefault(r => r.Key == key);
            if (current is null || current.State != PersonaOccurrenceStates.Admitted || current.HostId != hostId
                || !CanClaimBefore(current, now)) return null;
            var claimed = current with { State = PersonaOccurrenceStates.Claimed,
                ClaimToken = Guid.NewGuid().ToString("N"), ClaimedAtUtc = now,
                ExecutionHostId = executionHostId,
                GroundsDigest = groundsDigest, Model = model, Project = project ?? current.Project,
                CliType = cliType, ThinkingLevel = thinkingLevel, ModelRouting = modelRouting };
            state = AppendRunEvent(state, claimed, "run-start", now, sourceIds);
            Save(workspaceId, state with { Receipts = state.Receipts.Select(r => r.Key == key ? claimed : r).ToArray() });
            return claimed;
        }
    }

    internal PersonaOccurrenceReceipt? DeclineFleetClaim(PersonaOccurrenceReceipt receipt, DateTime now, string reason)
    {
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            var current = state.Receipts.FirstOrDefault(row => row.Key == receipt.Key);
            if (current != receipt || current.RoleId != FleetOperatorPolicy.RoleId ||
                current.State != PersonaOccurrenceStates.Admitted) return null;
            var declined = current with { State = PersonaOccurrenceStates.Waiting, HostId = null,
                Reason = reason, ReservedTokens = 0, UsageMetered = null,
                NoCalls = [.. current.NoCalls, new(now, reason)] };
            Save(receipt.WorkspaceId, state with
                { Receipts = state.Receipts.Select(row => row.Key == receipt.Key ? declined : row).ToArray() });
            return declined;
        }
    }

    public PersonaOccurrenceReceipt? Finish(string workspaceId, string key, string hostId,
        string claimToken, bool success, string? reason, long input, long output, string? project,
        string? actualModel = null, long cacheRead = 0, long cacheWrite = 0,
        bool? usageMetered = null, DateTime? finishedAt = null)
        => FinishLease(workspaceId, key, hostId, claimToken, success, reason, input, output, project,
            actualModel, cacheRead, cacheWrite, usageMetered, finishedAt ?? DateTime.UtcNow, null, null);

    internal PersonaOccurrenceReceipt? StageFleetCompletion(PersonaLeaseCompletion completion, DateTime now,
        Func<PersonaOccurrenceReceipt, FleetDiagnosisPublication> preparePublication)
        => FinishLease(completion.WorkspaceId, completion.Key, completion.RunnerId, completion.ClaimToken,
            true, null, completion.InputTokens, completion.OutputTokens, null, completion.Model,
            completion.CacheReadTokens, completion.CacheWriteTokens, true, now, preparePublication, null);

    internal PersonaOccurrenceReceipt? FinishWithPublication(PersonaLeaseCompletion completion, string? project,
        PersonaReportPublication publication, DateTime now)
        => FinishLease(completion.WorkspaceId, completion.Key, completion.RunnerId, completion.ClaimToken,
            true, null, completion.InputTokens, completion.OutputTokens, project, completion.Model,
            completion.CacheReadTokens, completion.CacheWriteTokens, null, now, null, publication);

    private PersonaOccurrenceReceipt? FinishLease(string workspaceId, string key, string hostId,
        string claimToken, bool success, string? reason, long input, long output, string? project,
        string? actualModel, long cacheRead, long cacheWrite, bool? usageMetered, DateTime finishedAt,
        Func<PersonaOccurrenceReceipt, FleetDiagnosisPublication>? preparePublication,
        PersonaReportPublication? publication)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var current = state.Receipts.FirstOrDefault(r => r.Key == key);
            if (current is null || current.PendingFleetReport is not null || current.State != PersonaOccurrenceStates.Claimed
                && !(current.State == PersonaOccurrenceStates.Failed && current.Reason == "persona-lease-expired"
                     && current.ReservedTokens > 0 && current.UsageMetered == false && usageMetered == true)
                || current.HostId != hostId || current.ClaimToken != claimToken) return null;
            if (current.RoleId == FleetOperatorPolicy.RoleId && success && preparePublication is null) return null;
            if (preparePublication is not null && (current.RoleId != FleetOperatorPolicy.RoleId ||
                current.State != PersonaOccurrenceStates.Claimed || current.ClaimedAtUtc is not { } claimedAt ||
                claimedAt.AddMinutes(Duration(current)) <= finishedAt)) return null;
            var finished = current with { State = success ? PersonaOccurrenceStates.Completed : PersonaOccurrenceStates.Failed,
                Reason = reason, InputTokens = Math.Max(0, input), OutputTokens = Math.Max(0, output),
                CacheReadTokens = Math.Max(0, cacheRead), CacheWriteTokens = Math.Max(0, cacheWrite),
                Project = project ?? current.Project, ActualModel = actualModel, FinishedAtUtc = finishedAt,
                UsageMetered = usageMetered ?? current.UsageMetered };
            // Store the accepted output and charge before projecting it to the item and report stores.
            if (preparePublication is not null)
                finished = finished with { State = PersonaOccurrenceStates.Claimed, FinishedAtUtc = null,
                    PendingFleetReport = preparePublication(finished) };
            var pending = state.PendingReports;
            if (publication is not null)
            {
                var next = pending?.ToDictionary() ?? new Dictionary<string, PersonaReportPublication>();
                next.Add(key, publication);
                pending = next;
            }
            if (preparePublication is null && publication is null)
                state = AppendRunEvent(state, finished,
                    current.State == PersonaOccurrenceStates.Failed ? "usage-settled" : "run-end", finishedAt);
            Save(workspaceId, state with
            {
                Receipts = state.Receipts.Select(r => r.Key == key ? finished : r).ToArray(),
                PendingReports = pending,
            });
            return finished;
        }
    }

    internal IReadOnlyDictionary<string, PersonaReportPublication> PendingReports(string workspaceId)
    {
        lock (_gate) return Load(workspaceId).PendingReports ?? new Dictionary<string, PersonaReportPublication>();
    }

    internal void MarkReportPublished(PersonaOccurrenceReceipt receipt, IReadOnlyList<string> outputs,
        IReadOnlyList<string> memoryWrites)
    {
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            if (state.PendingReports is not { } pending || !pending.ContainsKey(receipt.Key)) return;
            var remaining = pending.ToDictionary();
            remaining.Remove(receipt.Key);
            state = AppendRunEvent(state, receipt, "run-end", receipt.FinishedAtUtc!.Value,
                outputs: outputs, memoryWrites: memoryWrites);
            Save(receipt.WorkspaceId, state with { PendingReports = remaining.Count == 0 ? null : remaining });
        }
    }

    internal void FinishFleetPublication(PersonaOccurrenceReceipt receipt, IReadOnlyList<string>? outputs = null,
        IReadOnlyList<string>? memoryWrites = null)
    {
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            var current = state.Receipts.Single(row => row.Key == receipt.Key);
            if (current != receipt || current.PendingFleetReport is not { } pending)
                throw new InvalidOperationException("Fleet report publication changed before completion.");
            var finished = current with { State = PersonaOccurrenceStates.Completed,
                FinishedAtUtc = pending.Report.PublishedAtUtc, PendingFleetReport = null };
            state = AppendRunEvent(state, finished, "run-end", pending.Report.PublishedAtUtc,
                outputs: outputs, memoryWrites: memoryWrites);
            Save(receipt.WorkspaceId, state with
                { Receipts = state.Receipts.Select(row => row.Key == receipt.Key ? finished : row).ToArray() });
        }
    }

    public void BindSession(string workspaceId, string key, string claimToken, string sessionId)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var current = state.Receipts.Single(r => r.Key == key);
            if (current.State != PersonaOccurrenceStates.Claimed || current.ClaimToken != claimToken)
                throw new InvalidOperationException("Persona lease changed before session binding.");
            Save(workspaceId, state with { Receipts = state.Receipts.Select(r => r.Key == key
                ? current with { SessionId = sessionId } : r).ToArray() });
        }
    }

    private static bool Owns(PersonaActivationV1 activation, PersonaOccurrenceReceipt receipt)
        => activation.InstanceId is { } id ? receipt.InstanceId == id : receipt.PersonaId == activation.PersonaId;

    private static string? Refusal(PersonaActivationV1 activation, PersonaBudgetPersona? allowance,
        PersonaBudgetWeek budget, int maxOpen, IReadOnlyList<PersonaOccurrenceReceipt> receipts,
        DateTime now, PersonaAdmissionFacts facts)
    {
        if (!facts.GrantLive) return "grant-not-live";
        if (!facts.MeterComplete) return "workspace-meter-unavailable";
        if (facts.QuotaStatus != WorkspaceQuotaPolicy.Ok) return "workspace-quota-warning";
        if (budget.Personas.Values.Sum(x => x.AllowanceTokens) > budget.PoolTokens)
            return "allowances-exceed-pool";
        if (allowance is null || allowance.UsedTokens >= allowance.AllowanceTokens
            || allowance.UsedSessions >= allowance.AllowanceSessions) return "persona-allowance-exhausted";
        if (budget.UsedTokens >= budget.PoolTokens) return "persona-pool-exhausted";
        if (budget.UsedSessions >= budget.Personas.Values.Sum(x => x.AllowanceSessions))
            return "persona-pool-sessions-exhausted";
        var open = receipts.Where(r => r.State is PersonaOccurrenceStates.Admitted or PersonaOccurrenceStates.Claimed
            && (r.ReservedTokens > 0 || r.CreatedAtUtc.AddMinutes(activation.Allowance.MinutesPerSession) > now)).ToList();
        if (open.Any(r => Owns(activation, r))) return "persona-occurrence-open";
        if (open.Count >= maxOpen) return "workspace-occurrences-full";
        if (!facts.ModelReady) return "model-route-wait";
        if (facts.IdleHostIds.Count == 0) return "runner-slot-unavailable";
        return null;
    }

    private static PersonaBudgetWeek BudgetLocked(State state, DateTime now, long? workspaceLimit,
        IReadOnlyList<PersonaActivationV1> activations)
    {
        var start = WeekStart(now);
        var end = start.AddDays(7);
        var week = state.Receipts.Where(r => r.CreatedAtUtc >= start && r.CreatedAtUtc < end).ToList();
        var pool = state.PoolOverride ?? (workspaceLimit is { } limit
            ? Math.Max(0, limit / 10) : 1_200_000);
        var byPersona = activations.ToDictionary(a => a.InstanceId ?? a.PersonaId, a =>
        {
            var rows = week.Where(r => Owns(a, r)).ToList();
            return new PersonaBudgetPersona(a.State is PersonaStates.Inactive or PersonaStates.Retired ? 0 : a.Allowance.TokensPerWeek,
                a.State is PersonaStates.Inactive or PersonaStates.Retired ? 0 : a.Allowance.SessionsPerWeek + (a.Allowance.InvestigationsPerWeek ?? 0),
                rows.Sum(r => r.BudgetTokens), rows.Count(UsesSession));
        }, StringComparer.Ordinal);
        return new(start, end, pool, week.Sum(r => r.BudgetTokens), week.Count(UsesSession), byPersona);
    }

    private static DateTime WeekStart(DateTime now) => now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));

    private static bool UsesSession(PersonaOccurrenceReceipt receipt)
        => receipt.State != PersonaOccurrenceStates.Waiting &&
           (receipt.RoleId != FleetOperatorPolicy.RoleId || receipt.ReservedTokens > 0 || receipt.ClaimedAtUtc is not null);

    private static IEnumerable<string> TriggerKinds(IReadOnlyList<PersonaTrigger> triggers, IReadOnlyList<string> refs)
        => triggers.Where(trigger => refs.Contains(trigger.Ref)).Select(trigger => trigger.Type)
            .Concat(refs.Where(reference => reference is "cadence" or "investigation"));

    private static IReadOnlyList<(DateTime WindowEnd, IReadOnlyList<string> Refs)> Due(
        PersonaActivationV1 activation, DateTime now, IReadOnlyList<PersonaTrigger> triggers,
        TimeZoneInfo timeZone)
    {
        var windows = new Dictionary<DateTime, HashSet<string>>();
        var cadence = activation.Descriptor.Cadence;
        var period = PersonaDescriptorValidator.ReportPeriod(cadence);
        var time = TimeSpan.TryParse(cadence.DueAtLocal, out var parsed) ? parsed : TimeSpan.Zero;
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(now, timeZone);
        var localActivation = TimeZoneInfo.ConvertTimeFromUtc(activation.ActivatedAt, timeZone);
        var scheduledLocal = localNow.Date.Add(time);
        if (scheduledLocal > localNow) scheduledLocal = scheduledLocal.AddDays(-1);
        var elapsed = (scheduledLocal.Date - localActivation.Date).TotalDays;
        if (elapsed >= 0 && elapsed % period.TotalDays == 0
            && (cadence.Days is null || cadence.Days.Contains(scheduledLocal.DayOfWeek.ToString().ToLowerInvariant())))
        {
            var scheduledUtc = TimeZoneInfo.ConvertTimeToUtc(scheduledLocal, timeZone);
            if (scheduledUtc >= activation.ActivatedAt)
                windows[scheduledUtc] = new HashSet<string>(["cadence"], StringComparer.Ordinal);
        }
        if ((activation.Attributes.Thoroughness >= 4 ||
            (activation.RoleId ?? activation.Descriptor.Id) == "improvement-scout") &&
            activation.Allowance.InvestigationsPerWeek is > 0 &&
            cadence.Investigation == "P7D" && elapsed >= 0 && elapsed % 7 == 0)
        {
            var investigationUtc = TimeZoneInfo.ConvertTimeToUtc(scheduledLocal, timeZone).AddSeconds(1);
            if (investigationUtc <= now && investigationUtc >= activation.ActivatedAt)
                windows[investigationUtc] = new HashSet<string>(["investigation"], StringComparer.Ordinal);
        }
        foreach (var trigger in triggers.Where(t => t.At >= activation.ActivatedAt && t.At <= now
            && (t.Type == ManualRunTrigger || activation.Descriptor.Triggers.Contains(t.Type, StringComparer.Ordinal))))
        {
            var hours = trigger.Floor >= 90 ? 1 : 6;
            var scout = (activation.RoleId ?? activation.Descriptor.Id) == "improvement-scout";
            var localTrigger = TimeZoneInfo.ConvertTimeFromUtc(trigger.At, timeZone);
            var scoutLocalEnd = localTrigger.Date.Add(time);
            if (localTrigger > scoutLocalEnd) scoutLocalEnd = scoutLocalEnd.AddDays(1);
            var end = trigger.Type == ManualRunTrigger ? trigger.At : scout
                ? TimeZoneInfo.ConvertTimeToUtc(scoutLocalEnd, timeZone)
                : trigger.At.Date.AddHours((Math.Floor(trigger.At.TimeOfDay.TotalHours / hours) + 1) * hours);
            if (!windows.TryGetValue(end, out var refs)) windows[end] = refs = new(StringComparer.Ordinal);
            refs.Add(trigger.Ref);
        }
        return windows.OrderBy(w => w.Key).Select(w => (w.Key, (IReadOnlyList<string>)w.Value.Order(StringComparer.Ordinal).ToArray())).ToArray();
    }

    public static string Key(string workspaceId, string personaId, DateTime windowEnd, string revision)
        => string.Join("|", workspaceId, personaId, windowEnd.ToString("O"), revision);

    private State Load(string workspaceId)
    {
        if (_states.TryGetValue(workspaceId, out var state)) return state;
        var path = PathFor(workspaceId);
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
        if (!PersonaSlug.Pattern().IsMatch(workspaceId))
            throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, workspaceId + ".json");
    }
}
