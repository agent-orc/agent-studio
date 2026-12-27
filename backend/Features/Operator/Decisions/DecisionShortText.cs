using System.Text.RegularExpressions;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5395: the plain text a person reads on the phone before a decision. It
/// has no Markdown, commit hash, run id or lane code and at most
/// <see cref="Limit"/> characters.
/// </summary>
internal static partial class DecisionShortText
{
    internal const int Limit = 280;

    /// <summary>The first two sentences of the text, or the fallback when no text remains.</summary>
    internal static string Of(string? text, string? fallback)
    {
        return Cut(Sentences(Body(text), 2), Limit) is { Length: > 0 } sentences
            ? sentences : Cut(Plain(fallback), Limit);
    }

    /// <summary>
    /// The plain text without its headings. A section heading such as "Result" is not a
    /// sentence; a text that has only headings keeps them.
    /// </summary>
    internal static string Body(string? text)
    {
        var body = Plain(text is null ? null : HeadingLine().Replace(text, ""));
        return body.Length > 0 ? body : Plain(text);
    }

    /// <summary>The first sentence of the text (AGT-5397: a result in the team view); empty when no text remains.</summary>
    internal static string Sentence(string? text, int limit)
    {
        return Cut(Sentences(Body(text), 1), limit);
    }

    /// <summary>The text on one line, without markup and machine identifiers.</summary>
    internal static string Plain(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var plain = Fence().Replace(text, " ");
        plain = Heading().Replace(plain, "");
        plain = ListMarker().Replace(plain, "");
        plain = Link().Replace(plain, "$1");
        plain = Tag().Replace(plain, " ");
        plain = Emphasis().Replace(plain, "$2");
        plain = plain.Replace("`", "").Replace("|", " ");
        foreach (var lane in TaskStates.All)
            plain = plain.Replace(lane, lane[(lane.IndexOf('-') + 1)..].Replace('-', ' '), StringComparison.OrdinalIgnoreCase);
        plain = BracketedId().Replace(plain, "");
        plain = MachineId().Replace(plain, match => match.Value.StartsWith("run", StringComparison.OrdinalIgnoreCase)
            ? "the run" : "the commit");
        plain = Space().Replace(plain, " ");
        return SpaceBeforeMark().Replace(plain, "$1").Trim();
    }

    internal static string Cut(string text, int limit)
    {
        if (text.Length <= limit) return text;
        var end = text.LastIndexOf(' ', limit - 1);
        // One long word has no earlier space; do not split a surrogate pair either.
        if (end < limit / 2) end = char.IsHighSurrogate(text[limit - 2]) ? limit - 2 : limit - 1;
        return text[..end].TrimEnd(' ', ',', ';', ':', '.') + "…";
    }

    /// <summary>The first <paramref name="count"/> sentences of a text on one line.</summary>
    internal static string Sentences(string text, int count)
    {
        var ends = SentenceEnd().Matches(text);
        return ends.Count < count ? text : text[..ends[count - 1].Index].TrimEnd();
    }

    [GeneratedRegex(@"```.*?(?:```|\z)", RegexOptions.Singleline)]
    private static partial Regex Fence();

    [GeneratedRegex(@"(?m)^[ \t]{0,3}#{1,6}[ \t]+.*$")]
    private static partial Regex HeadingLine();

    [GeneratedRegex(@"(?m)^[ \t]{0,3}(?:#{1,6}[ \t]+|>[ \t]?)+")]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?m)^[ \t]*(?:[-*+]|\d+[.)])[ \t]+(?:\[[ xX]\][ \t]+)?")]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"</?[a-zA-Z][^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"(?<!\w)(\*\*\*|\*\*|\*|___|__|_|~~)(?=\S)(.+?)(?<=\S)\1(?!\w)")]
    private static partial Regex Emphasis();

    private const string Id =
        @"(?:(?:run\s+)?\brun_[0-9a-z]{8,}\b|(?:\b(?:run|commit|sha|revision)\s+)?\b(?:(?!ed25519\b)(?=[0-9a-f]*[0-9])(?=[0-9a-f]*[a-f])[0-9a-f]{7,64}|[0-9a-f]{40}|[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\b)";

    [GeneratedRegex(@"\s*[(\[]\s*" + Id + @"\s*[)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex BracketedId();

    [GeneratedRegex(@"(?:\bthe\s+)?" + Id, RegexOptions.IgnoreCase)]
    private static partial Regex MachineId();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    [GeneratedRegex(@" ([.,;:!?])(?=\s|$)")]
    private static partial Regex SpaceBeforeMark();

    // An abbreviation or an ordinal such as "e.g. the", "z. B. Caches" or "28. Dezember" does not end a sentence.
    [GeneratedRegex(@"(?<=[\p{L}\p{N})\]%”""][.!?])(?<!\b(?:\p{Ll}|z\. ?B|e\.g|i\.e|Nr|bzw|ca|vs|ggf|evtl|inkl|usw)\.)\s+(?=[\p{Lu}\p{N}""“(…])(?<!\b\d{1,2}\.\s+(?=(?:Jan|Feb|März|Apr|Mai|Jun|Jul|Aug|Sep|Okt|Nov|Dez)))|(?<=[。！？])")]
    private static partial Regex SentenceEnd();
}
