using System.Text.RegularExpressions;
using AgentStudio.Operator;

namespace AgentStudio.TeamMembers;

/// <summary>What a key names. <see cref="Title"/> is null when the reader may not see it or it is gone.</summary>
internal sealed record TeamBriefName(string Kind, string? Title);

/// <summary>
/// Plain text for the team view: <see cref="DecisionShortText"/>, and every key of a card, document or
/// goal gives way to its title. <paramref name="nameOf"/> returns null for text that only looks like a key.
/// </summary>
internal sealed partial class TeamBriefText(Func<string, TeamBriefName?> nameOf)
{
    internal const int SentenceLimit = 200;
    internal const int TitleLimit = 120;
    /// <summary>The last report of a goal in the work view.</summary>
    internal const int ReportLimit = 240;

    internal string Sentence(string? text, int limit = SentenceLimit)
        => DecisionShortText.Sentence(Named(text), limit);

    /// <summary>The first <paramref name="count"/> sentences, for a short paragraph (AGT-5587).</summary>
    internal string Sentences(string? text, int count, int limit)
        => DecisionShortText.Cut(DecisionShortText.Sentences(DecisionShortText.Body(Named(text)), count), limit);

    internal string Title(string? text) => DecisionShortText.Cut(DecisionShortText.Plain(Named(text)), TitleLimit);

    private string? Named(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        text = InternalId().Replace(text, "");
        return Key().Replace(text, match => nameOf(match.Groups["key"].Value) switch
        {
            null => match.Value,
            { Title: { Length: > 0 } title } => $"\u201c{title}\u201d",
            { Kind: var kind } => "a " + kind,
        });
    }

    // "card AGT-12" and "AGT-12" both become the title; "G" marks a goal and "W" a document.
    [GeneratedRegex(@"(?:\b(?:card|goal|document|dossier)\s+)?\b(?<key>[A-Z][A-Z0-9]{1,5}-[GW]?[1-9][0-9]*)\b(?!-)")]
    private static partial Regex Key();

    /// <summary>Ids of members, reports, items and decisions, with the brackets around them.</summary>
    [GeneratedRegex(@"\s*[(\[]\s*(?:prs|prp|pit|dec|opa)_[0-9A-Za-z_-]{6,}\s*[)\]]|\b(?:prs|prp|pit|dec|opa)_[0-9A-Za-z_-]{6,}\b")]
    private static partial Regex InternalId();
}
