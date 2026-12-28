using System.Globalization;
using System.Text.RegularExpressions;
using AgentStudio.DecisionRecords;
using AgentStudio.Milestones;

namespace AgentStudio.Goals;

/// <summary>The kinds of a goal journal entry (AGT-5284).</summary>
public static class GoalJournalKinds
{
    public const string State = "state";
    public const string Milestone = "milestone";
    public const string Governance = "governance";
    public const string Decision = "decision";
    public const string TeamLeadReport = "team-lead-report";
    public const string Operator = "operator";

    /// <summary>The kinds <see cref="GoalJournalStore"/> keeps; every other kind is derived at read time.
    /// A decision is stored when a saved Dossier answer reports its cards (AGT-5556) and derived otherwise.</summary>
    public static readonly IReadOnlyList<string> Authored = [TeamLeadReport, Operator, Decision];
}

/// <summary>
/// One journal entry. <see cref="Id"/> names the source record and, with
/// <see cref="At"/>, orders entries that share a time.
/// </summary>
public sealed record GoalJournalEntry(string Id, DateTime At, string Author, string AuthorKind, string Kind,
    string Text, IReadOnlyList<string> Refs);

/// <summary>A page of the journal, newest first; <see cref="NextBefore"/> reads the next page, null on the last.</summary>
public sealed record GoalJournalPage(IReadOnlyList<GoalJournalEntry> Entries, string? NextBefore);

/// <summary>Where the next page starts: entries strictly older than (<see cref="At"/>, <see cref="Id"/>).</summary>
public sealed record GoalJournalCursor(DateTime At, string? Id);

/// <summary>
/// The journal of one goal (owner's model of 21 December 2026, decision D3,
/// AGT-5284): goal history entries, decision records naming the goal in
/// <c>places.goalKeys</c>, chronicle milestones with the goal as source and
/// the stored authored entries, merged newest first.
/// </summary>
public sealed partial class GoalJournal(GoalService goals, StudioDecisionStore decisions, MilestoneStore milestones,
    GoalJournalStore store)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    /// <summary>
    /// One page of the goal's journal; null when the goal is unknown.
    /// <paramref name="canRead"/> drops decision records the caller may not read.
    /// </summary>
    public GoalJournalPage? Read(string project, string key, GoalJournalCursor? before, int limit,
        Func<StudioDecisionRecord, bool> canRead)
        => goals.Get(project, key) is { } goal ? Read(project, goal, before, limit, canRead) : null;

    /// <summary>One page of the journal of a goal the caller already read.</summary>
    internal GoalJournalPage Read(string project, GoalView goal, GoalJournalCursor? before, int limit,
        Func<StudioDecisionRecord, bool> canRead)
    {
        var entries = Derive(goal,
            decisions.ListGoal(project, goal.Key).Where(canRead),
            milestones.List(project).Where(milestone => milestone.SourceKind == MilestoneSourceKinds.Goal
                && string.Equals(milestone.SourceRef, goal.Key, StringComparison.OrdinalIgnoreCase)),
            store.List(StoreProject(project), goal.Key));
        return Page(entries, before, limit);
    }

    /// <summary>Every entry of a goal from its records, newest first.</summary>
    internal static IReadOnlyList<GoalJournalEntry> Derive(GoalView goal, IEnumerable<StudioDecisionRecord> decisions,
        IEnumerable<Milestone> chronicle, IEnumerable<GoalJournalEntry> stored)
    {
        var entries = new List<GoalJournalEntry>();
        for (var index = 0; index < goal.History.Length; index++)
            if (History(goal.History[index], index) is { } entry) entries.Add(entry);
        // The stored entries of an answer replace the derived entry of the same
        // record, and only a reader of the record sees them.
        var records = decisions.ToArray();
        var authored = stored.Where(entry => entry.Kind != GoalJournalKinds.Decision || entry.Refs
            .Where(IsRecord).All(reference => records.Any(record => record.Id == reference))).ToArray();
        var reported = authored.Where(entry => entry.Kind == GoalJournalKinds.Decision)
            .SelectMany(entry => entry.Refs).ToHashSet(StringComparer.Ordinal);
        foreach (var record in records.Where(record => !reported.Contains(record.Id)))
        {
            var step = record.EffectiveStep;
            var decider = step.Deciders.LastOrDefault();
            entries.Add(new GoalJournalEntry("decision:" + record.Id, Utc(step.AtUtc), decider?.Identity ?? "Studio",
                decider?.Kind ?? "studio", GoalJournalKinds.Decision,
                record.Choice is { } choice ? $"{record.Question}: {choice}"
                    : decider?.Verdict == StudioDecisionDecider.OwnAnswer && step.Reasons is { } own ? $"{record.Question}: {own}"
                    : $"{record.Question} ({record.Status})",
                [record.Id]));
        }
        foreach (var milestone in chronicle)
        {
            entries.Add(new GoalJournalEntry($"chronicle:{milestone.Id}:proposed", Utc(milestone.CreatedAt),
                milestone.ProposedBy, "team-member", GoalJournalKinds.Milestone,
                $"{milestone.Id} proposed: {milestone.Name}", [milestone.Id]));
            if (milestone.DecidedAt is { } decided)
                entries.Add(new GoalJournalEntry($"chronicle:{milestone.Id}:decided", Utc(decided),
                    milestone.DecidedBy ?? "Studio", milestone.DecidedByKind ?? "studio", GoalJournalKinds.Milestone,
                    $"{milestone.Id} {milestone.State}: {milestone.Name}",
                    milestone.DecisionRecordKey is { } record ? [milestone.Id, record] : [milestone.Id]));
        }
        entries.AddRange(authored);
        return entries.OrderByDescending(entry => entry.At).ThenByDescending(entry => entry.Id, StringComparer.Ordinal).ToArray();
    }

    private static bool IsRecord(string reference) => reference.StartsWith("DEC-", StringComparison.Ordinal);

    /// <summary>The entries strictly older than <paramref name="before"/>, at most <paramref name="limit"/>.</summary>
    internal static GoalJournalPage Page(IReadOnlyList<GoalJournalEntry> newestFirst, GoalJournalCursor? before, int limit)
    {
        var rest = before is null ? newestFirst : newestFirst.Where(entry => entry.At < before.At
            || entry.At == before.At && before.Id is { } id && string.CompareOrdinal(entry.Id, id) < 0).ToArray();
        var page = rest.Take(limit).ToArray();
        return new GoalJournalPage(page, rest.Count > page.Length ? Cursor(page[^1]) : null);
    }

    /// <summary>
    /// Parses the <c>before</c> and <c>limit</c> query values. <c>before</c> is
    /// a <see cref="GoalJournalPage.NextBefore"/> value or an ISO 8601 time;
    /// <c>limit</c> defaults to 50 and is capped at 200.
    /// </summary>
    public static string? ParseQuery(string? before, string? limit, out GoalJournalCursor? cursor, out int count)
    {
        cursor = null;
        count = DefaultLimit;
        if (!string.IsNullOrWhiteSpace(limit))
        {
            if (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count < 1)
                return "limit must be a whole number of at least 1.";
            count = Math.Min(count, MaxLimit);
        }
        if (string.IsNullOrWhiteSpace(before)) return null;
        var separator = before.IndexOf('|');
        var time = separator < 0 ? before : before[..separator];
        var id = separator < 0 ? null : before[(separator + 1)..];
        if (!time.Contains('T') || !DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var at) || id is { Length: 0 })
            return "before must be an ISO 8601 time or a nextBefore value of the journal.";
        cursor = new GoalJournalCursor(at.UtcDateTime, id);
        return null;
    }

    private static string Cursor(GoalJournalEntry entry) =>
        entry.At.ToString("O", CultureInfo.InvariantCulture) + "|" + entry.Id;

    private static GoalJournalEntry? History(GoalHistoryEntry entry, int index)
    {
        if (!DateTimeOffset.TryParse(entry.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
            return null;
        var kind = entry.Field switch
        {
            null => GoalJournalKinds.State,
            "milestone" => GoalJournalKinds.Milestone,
            _ => GoalJournalKinds.Governance,
        };
        var change = entry.From is null ? entry.To : $"{entry.From} to {entry.To}";
        var text = kind switch
        {
            GoalJournalKinds.Milestone => $"{entry.Reason} ({change})",
            GoalJournalKinds.Governance => $"{entry.Field}: {change}. {entry.Reason}",
            _ => $"{change}. {entry.Reason}",
        };
        string[] refs = kind == GoalJournalKinds.Milestone && MilestoneReason().Match(entry.Reason) is { Success: true } id
            ? [id.Groups[1].Value] : [];
        return new GoalJournalEntry("history:" + index.ToString("D6", CultureInfo.InvariantCulture), at.UtcDateTime,
            entry.Actor, ActorKind(entry.Actor), kind, text, refs);
    }

    /// <summary>Goal history actors are free text: a person id, a team member handle or an operator name.</summary>
    private static string ActorKind(string actor) => actor switch
    {
        _ when actor.StartsWith("human:", StringComparison.Ordinal) => "owner",
        _ when actor.StartsWith('@') => "team-member",
        _ => "operator",
    };

    private static DateTime Utc(DateTime at) => at.Kind switch
    {
        DateTimeKind.Utc => at,
        DateTimeKind.Local => at.ToUniversalTime(),
        _ => DateTime.SpecifyKind(at, DateTimeKind.Utc),
    };

    [GeneratedRegex(@"\A(M[1-9][0-9]*):", RegexOptions.CultureInvariant)]
    private static partial Regex MilestoneReason();
}
