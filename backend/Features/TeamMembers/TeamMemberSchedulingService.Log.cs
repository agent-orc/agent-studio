using AgentStudio.TaskServer.Contracts;
using AgentStudio.DecisionRecords;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberLogEventV1(string Kind, DateTime AtUtc, string OccurrenceKey,
    IReadOnlyList<string> Triggers, IReadOnlyList<string> TriggerRefs, IReadOnlyList<string> SourceIds,
    IReadOnlyList<string> OutputIds, IReadOnlyList<string> MemoryWrites, string? Model, string State,
    long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens)
{
    // Null fields are omitted to preserve the digest of entries written before these fields existed.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThinkingLevel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StudioDecisionSource>? ReadSources { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? OmittedSources { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CostUsd { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
}

public sealed record TeamMemberLogEntryV1(int SchemaVersion, string InstanceId, long Sequence,
    string? PreviousDigest, TeamMemberLogEventV1 Event, string Digest);

public sealed record TeamMemberLogPageV1(IReadOnlyList<TeamMemberLogEntryV1> Entries, long? NextBefore)
{
    public IReadOnlyList<TeamMemberNameEvent> NameHistory { get; init; } = [];
}
public sealed record TeamMemberLogVerificationV1(bool Valid, long? FirstBrokenSequence, string? OccurrenceKey);

public sealed partial class TeamMemberSchedulingService
{
    private sealed record LogChain(IReadOnlyList<TeamMemberLogEntryV1> Entries, long Count, string HeadDigest);
    private static readonly JsonSerializerOptions LogJson = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    // Entry digests of existing chains were computed over the earlier field names (AGT-4986).
    private static readonly JsonSerializerOptions LogDigestJson = new(LogJson)
    {
        TypeInfoResolver = TeamMemberDataNames.HashResolver,
    };

    internal TeamMemberLogPageV1 ReadLog(string scope, string instanceId, long? before, int limit)
    {
        lock (_gate)
        {
            var entries = Load(scope).Logs.GetValueOrDefault(instanceId)?.Entries ?? [];
            var last = (int)Math.Min(entries.Count - 1, before is null ? entries.Count - 1 : before.Value - 2);
            var first = Math.Max(0, last + 1 - limit);
            var page = new List<TeamMemberLogEntryV1>();
            for (var index = last; index >= first; index--)
                page.Add(entries[index]);
            return new(page, first > 0 ? page[^1].Sequence : null);
        }
    }

    internal (IReadOnlyList<TeamMemberLogEntryV1> Log, IReadOnlyList<TeamMemberOccurrenceReceipt> Ledger)
        ProfileRecords(string scope, TeamMemberActivationV1 member)
    {
        lock (_gate)
        {
            var state = Load(scope);
            return (state.Logs.GetValueOrDefault(member.InstanceId ?? member.TeamMemberId)?.Entries ?? [],
                state.Receipts.Where(row => Owns(member, row)).ToArray());
        }
    }

    internal TeamMemberLogVerificationV1 VerifyLog(string scope, string instanceId)
    {
        lock (_gate)
        {
            // Read the persisted log even if the running scheduler already has a cached copy.
            var path = TeamMemberDataNames.ReadPath(PathFor(scope));
            if (path is null)
                return VerifyChain(instanceId, Load(scope).Logs.GetValueOrDefault(instanceId));
            if (!File.Exists(path))
                return VerifyChain(instanceId, null, _states.GetValueOrDefault(scope)?.Logs.GetValueOrDefault(instanceId) is not null);
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (!document.RootElement.TryGetProperty("logs", out var logs) ||
                    !logs.TryGetProperty(instanceId, out var chain))
                    return VerifyChain(instanceId, null, _states.GetValueOrDefault(scope)?.Logs.GetValueOrDefault(instanceId) is not null);
                string? previous = null;
                long sequence = 1;
                string? lastKey = null;
                foreach (var element in chain.GetProperty("entries").EnumerateArray())
                {
                    var key = element.ValueKind == JsonValueKind.Object &&
                        element.TryGetProperty("event", out var evt) && evt.ValueKind == JsonValueKind.Object &&
                        evt.TryGetProperty("occurrenceKey", out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString() : null;
                    try
                    {
                        var entry = element.Deserialize<TeamMemberLogEntryV1>(LogJson);
                        if (!ValidEntry(entry, instanceId, sequence, previous))
                            return new(false, sequence, key);
                        previous = entry!.Digest;
                        lastKey = key;
                        sequence++;
                    }
                    catch (JsonException) { return new(false, sequence, key); }
                }
                return CheckHead(sequence, previous, chain.GetProperty("count").GetInt64(),
                    chain.GetProperty("headDigest").GetString(), lastKey);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
            { return new(false, 1, null); }
        }
    }

    internal bool HasNoteEvent(string scope, string instance, string key)
    {
        lock (_gate)
            return Load(scope).Logs.GetValueOrDefault(instance)?.Entries.Any(entry =>
                entry.Event.Kind == "notes" && entry.Event.OccurrenceKey == key) ?? false;
    }

    internal IReadOnlyList<string> NoteEventEntries(string scope, string instance, string key)
    {
        lock (_gate)
            return Load(scope).Logs.GetValueOrDefault(instance)?.Entries.LastOrDefault(entry =>
                entry.Event.Kind == "notes" && entry.Event.OccurrenceKey == key)?.Event.MemoryWrites ?? [];
    }

    internal void RecordNoteEvent(string scope, TeamMemberActivationV1 activation, string key, DateTime now,
        IReadOnlyList<string> entries)
    {
        lock (_gate)
        {
            var row = WardenRun(scope, activation, key, now, TeamMemberOccurrenceStates.Completed) with { TriggerKinds = [] };
            if (HasNoteEvent(scope, row.InstanceId, key)) return;
            Save(scope, AppendRunEvent(Load(scope), row, "notes", now, memoryWrites: entries));
        }
    }

    /// <summary>
    /// AGT-4984: the People partner's monthly review in the member's log, once per review key:
    /// its lines as memory writes and the proposal decision records as outputs.
    /// </summary>
    internal void RecordReviewEvent(string scope, TeamMemberActivationV1 activation, string key, DateTime now,
        IReadOnlyList<string> lines, IReadOnlyList<string> proposals)
    {
        lock (_gate)
        {
            var row = WardenRun(scope, activation, key, now, TeamMemberOccurrenceStates.Completed) with { TriggerKinds = [] };
            var state = Load(scope);
            if (state.Logs.GetValueOrDefault(row.InstanceId)?.Entries.Any(entry =>
                    entry.Event.Kind == PeoplePartnerReviews.LogKind && entry.Event.OccurrenceKey == key) == true)
                return;
            Save(scope, AppendRunEvent(state, row, PeoplePartnerReviews.LogKind, now, outputs: proposals, memoryWrites: lines));
        }
    }

    internal string? RunNoteSource(string scope, string instance, string run)
    {
        lock (_gate)
        {
            var entry = Load(scope).Logs.GetValueOrDefault(instance)?.Entries.LastOrDefault(entry =>
                entry.Event.Kind == "run-start" && entry.Event.OccurrenceKey == run);
            return entry is null ? null : FormattableString.Invariant($"log:{entry.Sequence}-{entry.Sequence}");
        }
    }

    internal Dictionary<string, (int Count, DateTime? LastUsed)> NoteUse(string scope, string instance, string project)
    {
        lock (_gate)
        {
            var prefix = "note:" + project + ":";
            var entries = Load(scope).Logs.GetValueOrDefault(instance)?.Entries ?? [];
            return entries.Where(entry => entry.Event.Kind == "run-start")
                .SelectMany(entry => entry.Event.SourceIds.Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(id => (Id: id[prefix.Length..], entry.Event.AtUtc)))
                .GroupBy(use => use.Id, StringComparer.Ordinal).ToDictionary(group => group.Key,
                    group => (group.Count(), (DateTime?)group.Max(use => use.AtUtc)), StringComparer.Ordinal);
        }
    }

    private static TeamMemberLogVerificationV1 VerifyChain(string instanceId, LogChain? chain, bool missing = false)
    {
        if (chain is null) return missing ? new(false, 1, null) : new(true, null, null);
        string? previous = null;
        long sequence = 1;
        foreach (var entry in chain.Entries)
        {
            if (!ValidEntry(entry, instanceId, sequence, previous))
                return new(false, sequence, entry.Event.OccurrenceKey);
            previous = entry.Digest;
            sequence++;
        }
        return CheckHead(sequence, previous, chain.Count, chain.HeadDigest, chain.Entries.LastOrDefault()?.Event.OccurrenceKey);
    }

    private static TeamMemberLogVerificationV1 CheckHead(long next, string? previous, long count, string? head, string? lastKey)
        => count >= next ? new(false, next, null)
            : count != next - 1 || previous != head ? new(false, Math.Max(1, next - 1), lastKey)
            : new(true, null, null);

    private static bool ValidEntry(TeamMemberLogEntryV1? entry, string instanceId, long sequence, string? previous)
        => entry is not null && entry.SchemaVersion == 1 && entry.InstanceId == instanceId &&
            entry.Sequence == sequence && entry.PreviousDigest == previous &&
            entry.Digest == Digest(entry);

    private static string Digest(TeamMemberLogEntryV1 entry)
        => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            entry with { Digest = "" }, LogDigestJson)));

    // The receipt and its appended entries are committed by the same atomic store replacement.
    private static State AppendCardPlanEvent(State state, TeamMemberOccurrenceReceipt receipt, DateTime at,
        TeamMemberCardPlanResult plan) => AppendRunEvent(state,
            receipt with { InputTokens = 0, OutputTokens = 0, CacheReadTokens = 0, CacheWriteTokens = 0 },
            TeamMemberCardPlanning.Operation, at, outputs: plan.Cards, reason: plan.Reason);

    private static State AppendRunEvent(State state, TeamMemberOccurrenceReceipt row, string kind, DateTime at,
        IReadOnlyList<string>? sources = null, IReadOnlyList<string>? outputs = null,
        IReadOnlyList<string>? memoryWrites = null,
        IReadOnlyList<StudioDecisionSource>? readSources = null, IReadOnlyList<string>? omittedSources = null, string? reason = null)
    {
        var chain = state.Logs.GetValueOrDefault(row.InstanceId);
        var evt = new TeamMemberLogEventV1(kind, at, row.Key, row.TriggerKinds, row.TriggerRefs,
            sources ?? [], outputs ?? [], memoryWrites ?? [], row.ActualModel ?? row.Model, row.State,
            kind == "run-start" ? 0 : row.InputTokens, kind == "run-start" ? 0 : row.OutputTokens,
            kind == "run-start" ? 0 : row.CacheReadTokens, kind == "run-start" ? 0 : row.CacheWriteTokens)
        {
            ThinkingLevel = row.ThinkingLevel,
            ReadSources = readSources,
            OmittedSources = omittedSources,
            CostUsd = kind == "run-end" ? row.CostUsd : null,
            Reason = reason,
        };
        if (IsModelRun(evt))
        {
            var prior = chain?.Entries.LastOrDefault(entry => IsModelRun(entry.Event))?.Event;
            if (prior is not null && (prior.Model != evt.Model ||
                prior.ThinkingLevel is not null && prior.ThinkingLevel != evt.ThinkingLevel))
            {
                state = AppendLogEntry(state, row.InstanceId, chain, new("model-change", at, row.Key,
                    [], [], [], [], [], evt.Model, row.State, 0, 0, 0, 0) { ThinkingLevel = evt.ThinkingLevel });
                chain = state.Logs[row.InstanceId];
            }
        }
        return AppendLogEntry(state, row.InstanceId, chain, evt);
    }

    internal static bool IsModelRun(TeamMemberLogEventV1 evt) =>
        evt.Kind == "run-end" && evt.Model is not null &&
        (evt.State == TeamMemberOccurrenceStates.Completed || evt.InputTokens > 0 || evt.OutputTokens > 0 ||
            evt.CacheReadTokens > 0 || evt.CacheWriteTokens > 0);

    private static State AppendLogEntry(State state, string instanceId, LogChain? chain, TeamMemberLogEventV1 evt)
    {
        var entry = new TeamMemberLogEntryV1(1, instanceId, (chain?.Count ?? 0) + 1, chain?.HeadDigest, evt, "");
        entry = entry with { Digest = Digest(entry) };
        var logs = state.Logs.ToDictionary();
        logs[instanceId] = new([.. chain?.Entries ?? [], entry], entry.Sequence, entry.Digest);
        return state with { Logs = logs };
    }

    internal void RecordCardStewardRun(string scope, TeamMemberActivationV1 activation, string key, string card,
        DateTime now, IReadOnlyList<string> sources, IReadOnlyList<string>? outputs = null,
        AgentStudio.Tasks.BriefCheckOutcome? outcome = null, bool finished = false, bool holdReview = false,
        IReadOnlyList<StudioDecisionSource>? readSources = null, IReadOnlyList<string>? omittedSources = null)
    {
        var state = !finished ? TeamMemberOccurrenceStates.Claimed :
            outcome is { Status: BriefCheckStatuses.Pass or BriefCheckStatuses.Findings }
                ? TeamMemberOccurrenceStates.Completed : TeamMemberOccurrenceStates.Failed;
        // A second opinion or dispute decision on a hold runs under the deciding member's own role (AGT-4982).
        var row = new TeamMemberOccurrenceReceipt(key, scope, activation.TeamMemberId, activation.RoleId ?? activation.Descriptor.Id,
            activation.DescriptorRevision, now, now, state, outcome?.Reason, [card], null,
            outcome?.InputTokens ?? 0, outcome?.OutputTokens ?? 0)
        {
            TriggerKinds = [holdReview ? "card.brief-check-hold" : "card.ready"],
            ActualModel = outcome?.Model,
            ThinkingLevel = outcome?.ThinkingLevel,
            CostUsd = (double?)outcome?.CostUsd,
        };
        lock (_gate)
            Save(scope, AppendRunEvent(Load(scope), row, finished ? "run-end" : "run-start", now, sources, outputs,
                readSources: readSources, omittedSources: omittedSources));
    }

    internal DateTime? StartWardenRun(string scope, TeamMemberActivationV1 activation, string key,
        DateTime now, IReadOnlyList<StudioDecisionSource> sources)
    {
        lock (_gate)
        {
            var state = Load(scope);
            var row = WardenRun(scope, activation, key, now, TeamMemberOccurrenceStates.Claimed);
            var last = state.Logs.GetValueOrDefault(row.InstanceId)?.Entries
                .LastOrDefault(entry => entry.Event.OccurrenceKey == key)?.Event;
            if (last is not null) return last.Kind == "run-start" ? last.AtUtc : null;
            Save(scope, AppendRunEvent(state, row, "run-start", now,
                sources.Select(source => source.Ref).ToArray(), readSources: sources, omittedSources: []));
            return now;
        }
    }

    internal void FinishWardenRun(string scope, TeamMemberActivationV1 activation, string key, DateTime now,
        IReadOnlyList<TeamMemberItemV1> written)
    {
        lock (_gate)
        {
            var row = WardenRun(scope, activation, key, now, TeamMemberOccurrenceStates.Completed);
            Save(scope, AppendRunEvent(Load(scope), row, "run-end", now,
                outputs: written.Select(item => item.Id).Distinct().ToArray(),
                memoryWrites: written.Where(TeamMemberDecisionV1.Includes).Select(item => item.Id).Distinct().ToArray()));
        }
    }

    private static TeamMemberOccurrenceReceipt WardenRun(string scope, TeamMemberActivationV1 activation, string key,
        DateTime now, string state)
        => new(key, scope, activation.TeamMemberId, activation.RoleId ?? activation.Descriptor.Id,
            activation.DescriptorRevision, now, now, state, null, [], null)
        {
            TriggerKinds = ["warden.daily-facts"],
        };

    private static State RecordFactRun(State state, TeamMemberOccurrenceReceipt row, DateTime at,
        IReadOnlyList<string> sources, IReadOnlyList<string> outputs)
        => AppendRunEvent(AppendRunEvent(state, row with { State = TeamMemberOccurrenceStates.Claimed },
            "run-start", at, sources,
            readSources: sources.Select(reference => StudioDecisionSource.Capture("fact", reference, reference,
                tokenCount: 0)).ToArray(), omittedSources: []), row, "run-end", at, outputs: outputs);
}
