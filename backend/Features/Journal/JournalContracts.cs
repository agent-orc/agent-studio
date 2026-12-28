using System.Text.Json.Serialization;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Journal;

public static class JournalKinds
{
    /// <summary>A deploy or quick change that reached people, or a confirmed milestone.</summary>
    public const string Changed = "changed";
    /// <summary>A closed improvement check.</summary>
    public const string Learned = "learned";
    /// <summary>An open decision of the reading person.</summary>
    public const string Waits = "waits";
    public static readonly IReadOnlyList<string> All = [Changed, Learned, Waits];
}

public static class JournalLinkKinds
{
    public const string Card = "card";
    public const string Deploy = "deploy";
    public const string Milestone = "milestone";
    /// <summary>An open decision; its id is the occurrence id of the list Decide.</summary>
    public const string Decision = "decision";
    public const string DecisionRecord = "decision-record";
    public const string Dossier = "dossier";
    /// <summary>A file of the project repository.</summary>
    public const string Document = "document";
}

/// <summary>One source of an entry. The page makes the address from the kind and the id.</summary>
public sealed record JournalLink(string Kind, string Id, string Label);

/// <summary>One card of a change.</summary>
public sealed record JournalCard(string Key, string Title);

/// <summary>The first picture pair of a change and the card that delivered it.</summary>
public sealed record JournalPicture(string CardKey, PicturePairView Pair);

/// <summary>What a closed check measured, in minutes per finished card.</summary>
public sealed record JournalResult(string Label, double? Before, double? After, double Target, string Outcome, string Reason,
    TaskImprovementLesson? Lesson);

/// <summary>
/// One event (AGT-5599). <see cref="Title"/> has at most 60 and <see cref="Sentence"/> at most 120
/// characters; the full texts are the tooltip and the text of the opened entry.
/// </summary>
public sealed record JournalEntry(string Id, string Kind, DateTime At, string? ProjectId, string? Project, string Title, string FullTitle,
    string? Sentence, string? FullSentence, string? Responsible, IReadOnlyList<JournalLink> Links)
{
    /// <summary>The cards of a change below the one the entry is named after.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<JournalCard>? Cards { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JournalPicture? Picture { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JournalResult? Result { get; init; }
    /// <summary>True when a quick change was taken back after it had reached people.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TakenBack { get; init; }
}

/// <summary>How many improvements have come as far as this step and no further.</summary>
public sealed record JournalStep(string Id, int Count);

/// <param name="Next">Pass it as <c>before</c> for the next page; null on the last one.</param>
/// <param name="Steps">Only on the first page.</param>
/// <param name="Unread">The sources that could not be read for this answer; null when all were read.</param>
public sealed record JournalPage(IReadOnlyList<JournalEntry> Entries, string? Next, IReadOnlyList<JournalStep>? Steps,
    IReadOnlyList<string>? Unread);

/// <param name="Since">Entries after this time are new; null on the first visit.</param>
public sealed record JournalVisit(DateTime? Since);
