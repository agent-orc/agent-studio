using AgentStudio.Operator;

namespace AgentStudio.Journal;

/// <summary>Pure text rules of the journal: the stored title and the first sentence of the stored summary, both shortened.</summary>
internal static class JournalText
{
    internal const int TitleLimit = 60;
    internal const int SentenceLimit = 120;

    internal static string Title(string full) => DecisionShortText.Cut(full, TitleLimit);

    /// <summary>The first sentence of a summary without markup, or null when it has no text.</summary>
    internal static string? FullSentence(string? summary)
        => DecisionShortText.Sentences(DecisionShortText.Body(summary), 1) is { Length: > 0 } sentence ? sentence : null;

    internal static string? Sentence(string? full) => full is null ? null : DecisionShortText.Cut(full, SentenceLimit);
}
