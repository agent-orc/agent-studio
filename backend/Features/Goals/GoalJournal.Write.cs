using System.Text.RegularExpressions;

namespace AgentStudio.Goals;

/// <summary>Body of <c>POST /api/projects/{p}/goals/{key}/journal</c> (AGT-5285). Studio sets the time and the author.</summary>
public sealed record AddGoalJournalEntryRequest(string? Kind, string? Text, IReadOnlyList<string>? Refs);

/// <summary>
/// The stored entry. <see cref="ActivityLogged"/> is false when the operator
/// log could not take the Activity copy; the journal entry is stored either way.
/// </summary>
public sealed record GoalJournalWriteResponse(GoalJournalEntry Entry, bool ActivityLogged);

/// <summary>
/// The shape of an authored journal entry (AGT-5285): a text of 1 to 4,000
/// characters and at most 20 refs, each a card key, a decision record id,
/// a goal milestone id or a chronicle milestone id.
/// </summary>
public static partial class GoalJournalEntryPolicy
{
    public const int MaxText = 4_000;
    public const int MaxRefs = 20;

    /// <summary>The validation message for <paramref name="text"/> and <paramref name="refs"/>; null when both are valid.</summary>
    public static string? Validate(string? text, IReadOnlyList<string>? refs)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length > MaxText)
            return $"text must be 1 to {MaxText} characters.";
        if (refs is { Count: > MaxRefs }) return $"refs holds at most {MaxRefs} entries.";
        if (refs?.Any(reference => !IsRef(reference)) == true)
            return "Each ref is a card key, a decision id, a milestone id or a chronicle milestone id.";
        return null;
    }

    /// <summary>True for <c>AGT-12</c>, <c>DEC-AGT-5</c>, <c>M1</c> or <c>MS-31</c>.</summary>
    public static bool IsRef(string? reference) => reference is not null && RefPattern().IsMatch(reference);

    /// <summary>The refs as stored: trimmed, without repeats, in the given order.</summary>
    internal static IReadOnlyList<string> Normalize(IReadOnlyList<string>? refs) =>
        (refs ?? []).Select(reference => reference.Trim()).Distinct(StringComparer.Ordinal).ToArray();

    // Card keys (and MS-n) are PREFIX-n; decision ids are DEC-SCOPE-n; goal milestones are Mn.
    [GeneratedRegex(@"\A\s*(?:[A-Za-z][A-Za-z0-9]{1,5}-[0-9]{1,9}|DEC-[A-Z0-9]{1,12}-[0-9]{1,9}|M[1-9][0-9]{0,5})\s*\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex RefPattern();
}

public sealed partial class GoalJournal
{
    /// <summary>
    /// Stores an operator entry of an existing goal; null when the goal is unknown.
    /// The caller has validated text and refs with <see cref="GoalJournalEntryPolicy"/>.
    /// </summary>
    public GoalJournalEntry? AppendOperator(string project, string key, string author, DateTime atUtc,
        string text, IReadOnlyList<string>? refs) =>
        goals.Get(project, key) is { } goal
            ? store.Append(StoreProject(project), goal.Key, atUtc, author, "operator", GoalJournalKinds.Operator,
                text, GoalJournalEntryPolicy.Normalize(refs))
            : null;

    /// <summary>
    /// The platform's team member publication path stores a team-lead report
    /// of <paramref name="memberHandle"/>. Null when the member does not lead
    /// the goal or the report is invalid. A replay of the same publication
    /// (same author and time) returns the stored entry instead of a second one.
    /// </summary>
    internal GoalJournalEntry? AppendTeamLeadReport(string project, string key, string memberHandle, DateTime atUtc,
        string text, IReadOnlyList<string>? refs)
    {
        if (GoalJournalEntryPolicy.Validate(text, refs) is not null) return null;
        var storeProject = StoreProject(project);
        var at = atUtc.ToUniversalTime();
        var existing = store.List(storeProject, key).FirstOrDefault(entry => entry.Kind == GoalJournalKinds.TeamLeadReport
                && entry.Author == memberHandle && entry.At == at);
        if (existing is not null) return existing;
        if (!goals.HoldsPursue(key, memberHandle) || goals.Get(project, key)?.TeamLeadInstance != memberHandle) return null;
        return store.Append(storeProject, key, at, memberHandle, "team-member", GoalJournalKinds.TeamLeadReport,
            text, GoalJournalEntryPolicy.Normalize(refs));
    }

    /// <summary>
    /// Stores what a saved Dossier answer did to its cards (AGT-5556); null
    /// when the goal is unknown or the installation keeps no journal. A repeat
    /// of the same decision at the same time returns the stored entry.
    /// </summary>
    internal GoalJournalEntry? AppendDecision(string project, string key, string author, DateTime atUtc,
        string decision, string outcome, IReadOnlyList<string> refs)
    {
        if (!store.Available || goals.Get(project, key) is not { } goal) return null;
        var storeProject = StoreProject(project);
        var room = GoalJournalEntryPolicy.MaxText - 1;
        var head = decision.Length > room / 2 ? decision[..(room / 2 - 3)] + "..." : decision;
        var text = $"{head} {outcome}";
        if (text.Length > GoalJournalEntryPolicy.MaxText) text = text[..(room - 2)] + "...";
        return store.List(storeProject, goal.Key).FirstOrDefault(entry => entry.Kind == GoalJournalKinds.Decision
                && entry.At == atUtc && entry.Author == author.Trim() && entry.Text.StartsWith(head, StringComparison.Ordinal))
            ?? store.Append(storeProject, goal.Key, atUtc, author, "owner", GoalJournalKinds.Decision, text,
                GoalJournalEntryPolicy.Normalize(refs).Take(GoalJournalEntryPolicy.MaxRefs).ToArray());
    }

    /// <summary>Entries are stored under the registered project id, so a route name and a project id read the same journal.</summary>
    private string StoreProject(string project) => goals.ProjectId(project) ?? project;
}
