using System.Diagnostics.CodeAnalysis;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentStudio.Tokens;

/// <summary>
/// Counts a continued conversation once (AGT-5866). A CLI that resumes a
/// session reports the running total of the whole conversation, so the record
/// of the later run holds the tokens of the earlier run once more. When a run
/// resumed the conversation of an earlier run of the same card and each of its
/// counters is at least as large as in that run, only the difference counts.
/// A lower counter means the CLI started a new count, and the record stands.
/// </summary>
/// <remarks>
/// Pure: the run history of a card comes in as its session events. Runs are
/// linked by the session id they resumed, or by the session scope that a
/// Claude receipt carries in its usage identity. Counters are compared per
/// model. Raw records are never written back; a reduced entry keeps its
/// recorded counters in <see cref="OrchestratorTokenUsage.Continued"/>.
/// </remarks>
internal static class ContinuedConversationUsage
{
    /// <param name="entries">The merged ledger of one project.</param>
    /// <param name="runsOf">Session events of a card, in start order.</param>
    /// <param name="writtenAsDifference">
    /// True when the stored row of a card already holds only what its run added,
    /// although it carries no mark for it.
    /// </param>
    public static IReadOnlyList<OrchestratorLogEntry> CountOnce(
        IReadOnlyList<OrchestratorLogEntry> entries,
        Func<string, IReadOnlyList<SessionEvent>> runsOf,
        Func<string, OrchestratorLogEntry, bool> writtenAsDifference)
    {
        var usages = new Dictionary<int, OrchestratorTokenUsage>();
        var perCard = entries.Select((entry, index) => (Entry: entry, Index: index))
            .Where(row => row.Entry.TokenUsage is not null && !string.IsNullOrWhiteSpace(row.Entry.JobId)
                && IsCodingCall(row.Entry))
            .GroupBy(row => row.Entry.JobId!, StringComparer.Ordinal);
        foreach (var card in perCard)
        {
            var rows = card.ToList();
            if (rows.Count < 2) continue;
            CountCard(rows, runsOf(card.Key), entry => writtenAsDifference(card.Key, entry), usages);
        }
        if (usages.Count == 0) return entries;
        return entries.Select((entry, index) => usages.TryGetValue(index, out var usage)
            ? entry with { TokenUsage = usage } : entry).ToList();
    }

    /// <summary>The attempt that wrote a remote coding receipt, or null for any other row.</summary>
    public static string? AttemptOf(string? participantId)
    {
        const string prefix = TokenUsageHost.RemoteRunnerParticipantPrefix;
        if (participantId?.StartsWith(prefix, StringComparison.Ordinal) != true) return null;
        var rest = participantId[prefix.Length..];
        var end = rest.IndexOf(':');
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>The number of the coding run, in start order from 1, that owns each coding row; keyed by row index.</summary>
    public static IReadOnlyDictionary<int, int> RunNumbers(
        IReadOnlyList<OrchestratorLogEntry> entries, IReadOnlyList<SessionEvent> events)
        => Runs(entries.Select((entry, index) => (entry, index)).Where(row => IsCodingCall(row.entry)).ToList(), events)
            .SelectMany((run, number) => run.Rows.Select(row => (row.Index, Number: number + 1)))
            .ToDictionary(row => row.Index, row => row.Number);

    public static bool IsCodingCall(OrchestratorLogEntry entry)
        => TokenUsageKindPolicy.ForLedger(entry.ParticipantId, entry.Topic, firstCodingRun: true) == TokenUsageKinds.Coding;

    private static void CountCard(
        IReadOnlyList<(OrchestratorLogEntry Entry, int Index)> rows,
        IReadOnlyList<SessionEvent> events,
        Func<OrchestratorLogEntry, bool> writtenAsDifference,
        Dictionary<int, OrchestratorTokenUsage> usages)
    {
        var conversations = new Dictionary<string, int>(StringComparer.Ordinal);
        var next = 0;
        var totals = new Dictionary<(int Conversation, string Model), RunningTotal>();
        foreach (var run in Runs(rows, events))
        {
            var conversation = Conversation(run, conversations) ?? next++;
            foreach (var key in SessionKeys(run)) conversations[key] = conversation;
            foreach (var group in run.Rows.GroupBy(row => Model(row.Entry), StringComparer.Ordinal))
            {
                var records = group.ToList();
                var key = (conversation, group.Key);
                var recorded = Counters.Sum(records.Select(row => Counters.Of(row.Entry.TokenUsage!)));
                if (!totals.TryGetValue(key, out var before))
                    totals[key] = new RunningTotal(recorded, records);
                else if (records.All(row => row.Entry.TokenUsage!.CountsOnlyAdded == true)
                         || (recorded.Contains(before.Counters) && records.All(row => writtenAsDifference(row.Entry))))
                    totals[key] = new RunningTotal(before.Counters.Plus(recorded), [.. before.Rows, .. records]);
                else
                {
                    if (recorded.Contains(before.Counters)) Reduce(records, before, usages);
                    totals[key] = new RunningTotal(recorded, records);
                }
            }
        }
    }

    private static void Reduce(
        IReadOnlyList<(OrchestratorLogEntry Entry, int Index)> records,
        RunningTotal before,
        Dictionary<int, OrchestratorTokenUsage> usages)
    {
        foreach (var (entry, index) in before.Rows)
        {
            var usage = usages.GetValueOrDefault(index) ?? entry.TokenUsage!;
            usages[index] = usage with { Continued = new ContinuedUsage(usage.Continued?.Recorded, ContainedInLater: true) };
        }
        var rest = before.Counters;
        foreach (var (entry, index) in records)
        {
            var usage = entry.TokenUsage!;
            var own = Counters.Of(usage);
            var taken = own.AtMost(rest);
            rest = rest.Minus(taken);
            var counted = own.Minus(taken);
            usages[index] = usage with
            {
                InputTokens = (int)counted.Input,
                OutputTokens = (int)counted.Output,
                CacheReadTokens = (int)counted.CacheRead,
                CacheCreationTokens = (int)counted.CacheWrite,
                // Without the earlier value the added reasoning is unknown; it never exceeds the added output.
                ReasoningTokens = usage.ReasoningTokens is null || before.Rows.Any(row => row.Entry.TokenUsage!.ReasoningTokens is null)
                    ? null : (int)Math.Min(counted.Reasoning, counted.Output),
                Continued = new ContinuedUsage(
                    new RecordedUsage(own.Input, own.Output, own.CacheRead, own.CacheWrite), ContainedInLater: false),
            };
        }
    }

    /// <summary>Every run of the card in start order, including runs that recorded no usage.</summary>
    private static IReadOnlyList<Run> Runs(
        IReadOnlyList<(OrchestratorLogEntry Entry, int Index)> rows, IReadOnlyList<SessionEvent> events)
    {
        var ordered = events.OrderBy(run => Utc(run.Ts)).Select(run => new Run(Utc(run.Ts), run)).ToList();
        var byAttempt = new Dictionary<string, Run>(StringComparer.Ordinal);
        foreach (var run in ordered)
            if (!string.IsNullOrWhiteSpace(run.Event!.RunAttemptId)) byAttempt[run.Event.RunAttemptId!] = run;
        var unlisted = new List<Run>();
        foreach (var row in rows.OrderBy(row => row.Entry.Ts))
        {
            var at = Utc(row.Entry.Ts);
            var attempt = AttemptOf(row.Entry.ParticipantId);
            Run? owner;
            if (attempt is not null)
            {
                if (!byAttempt.TryGetValue(attempt, out owner))
                    unlisted.Add(owner = byAttempt[attempt] = new Run(at, null));
            }
            else
            {
                // A local row names no attempt: it belongs to the local run started last before it.
                owner = ordered.LastOrDefault(run => string.IsNullOrWhiteSpace(run.Event!.RunAttemptId) && run.StartedAt <= at);
                if (owner is null) unlisted.Add(owner = new Run(at, null));
            }
            owner.Rows.Add(row);
        }
        return ordered.Concat(unlisted).OrderBy(run => run.StartedAt).ToList();
    }

    private static int? Conversation(Run run, IReadOnlyDictionary<string, int> known)
    {
        if (run.Event is { Resumed: true } resumed && Session(resumed.InputSessionId, out var input)
            && known.TryGetValue(input, out var parent)) return parent;
        foreach (var scope in Scopes(run))
            if (known.TryGetValue(scope, out var same)) return same;
        return null;
    }

    private static IEnumerable<string> SessionKeys(Run run)
    {
        if (run.Event is { Resumed: true } resumed && Session(resumed.InputSessionId, out var input)) yield return input;
        if (Session(run.Event?.CapturedSessionId, out var captured)) yield return captured;
        foreach (var scope in Scopes(run)) yield return scope;
    }

    private static IEnumerable<string> Scopes(Run run)
        => run.Rows.Select(row => TokenLedgerDuplicates.UsageIdentity(row.Entry.ParticipantId))
            .Where(identity => identity?.StartsWith("scope:", StringComparison.Ordinal) == true)
            .Select(identity => identity!);

    private static bool Session(string? id, [NotNullWhen(true)] out string? key)
    {
        key = string.IsNullOrWhiteSpace(id) ? null : "session:" + id.Trim();
        return key is not null;
    }

    private static string Model(OrchestratorLogEntry entry)
        => string.IsNullOrWhiteSpace(entry.TokenUsage!.Model) ? string.Empty
            : ModelIdentity.RegistryId(entry.TokenUsage.Model).Trim().ToLowerInvariant();

    private static DateTime Utc(DateTime at)
        => at.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : at.ToUniversalTime();

    private sealed record Run(DateTime StartedAt, SessionEvent? Event)
    {
        public List<(OrchestratorLogEntry Entry, int Index)> Rows { get; } = [];
    }

    /// <summary>What the conversation had used so far, and the records that make it up.</summary>
    private sealed record RunningTotal(Counters Counters, IReadOnlyList<(OrchestratorLogEntry Entry, int Index)> Rows);

    private readonly record struct Counters(long Input, long Output, long CacheRead, long CacheWrite, long Reasoning)
    {
        public static Counters Of(OrchestratorTokenUsage usage) => new(usage.InputTokens, usage.OutputTokens,
            usage.CacheReadTokens, usage.CacheCreationTokens, usage.ReasoningTokens ?? 0);

        public static Counters Sum(IEnumerable<Counters> values)
            => values.Aggregate(default(Counters), (sum, value) => sum.Plus(value));

        public bool Contains(Counters earlier) => Input >= earlier.Input && Output >= earlier.Output
            && CacheRead >= earlier.CacheRead && CacheWrite >= earlier.CacheWrite;

        public Counters Plus(Counters other) => new(Input + other.Input, Output + other.Output,
            CacheRead + other.CacheRead, CacheWrite + other.CacheWrite, Reasoning + other.Reasoning);

        public Counters Minus(Counters other) => new(Input - other.Input, Output - other.Output,
            CacheRead - other.CacheRead, CacheWrite - other.CacheWrite, Reasoning - other.Reasoning);

        public Counters AtMost(Counters limit) => new(Math.Min(Input, limit.Input), Math.Min(Output, limit.Output),
            Math.Min(CacheRead, limit.CacheRead), Math.Min(CacheWrite, limit.CacheWrite), Math.Min(Reasoning, limit.Reasoning));
    }
}
