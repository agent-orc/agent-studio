using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentStudio.MorningRound;

/// <summary>What is read aloud of a member's text. Pure.</summary>
internal static partial class RoundSpokenText
{
    internal const int MostParts = 4;

    /// <summary>
    /// Up to four parts: the texts the member wrote for the voice. A text without them is read as the main sentence,
    /// then the details; a fifth sentence joins the last part, so nothing the member wrote is left out.
    /// </summary>
    internal static IReadOnlyList<string> Parts(RoundTextV1 text)
    {
        var sentences = (text.Spoken ?? [text.Say, .. text.Details]).Select(sentence => Speakable(sentence, text.Facts))
            .Where(sentence => sentence.Length > 0).ToArray();
        return sentences.Length <= MostParts ? sentences
            : [.. sentences.Take(MostParts - 1), string.Join(' ', sentences.Skip(MostParts - 1).Select(Closed))];
    }

    /// <summary>The sentence with the stored values, and with the signs written out that a voice reads badly.</summary>
    internal static string Speakable(string sentence, IReadOnlyList<RoundFact> facts)
    {
        // The validator admits only facts with a value; "unknown" is what remains to say for a damaged file.
        var text = RoundTextPass.Placeholder().Replace(sentence, match =>
            facts.FirstOrDefault(fact => fact.Id == match.Groups[1].Value)?.Value is { Length: > 0 } value ? value : "unknown");
        text = IsoDate().Replace(text, match => DateOnly.TryParseExact(match.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) : match.Value);
        // "AGT-12" is read letter by letter, without "minus".
        text = CardKey().Replace(text, match => string.Join(' ', match.Groups[1].Value.AsEnumerable()) + " " + match.Groups[2].Value);
        text = Money().Replace(text, match => match.Groups[2].Value + match.Groups[3].Value
            + (match.Groups[1].Value == "$" ? " dollars" : " euros"));
        text = Version().Replace(text, "version ");
        text = Number().Replace(text, "number ");
        text = About().Replace(text, "about ");
        text = Plus().Replace(text, "plus ");
        foreach (var (sign, words) in Signs) text = text.Replace(sign, words, StringComparison.Ordinal);
        return SpaceBeforeMark().Replace(Spaces().Replace(text, " "), "$1").Trim();
    }

    private static readonly (string Sign, string Words)[] Signs =
    [
        ("%", " percent "), ("&", " and "), ("→", " to "), ("->", " to "), ("≥", " at least "), ("≤", " at most "),
        ("×", " times "), ("·", ", "), ("•", ", "), ("|", ", "), ("_", " "), ("`", ""), ("*", ""),
    ];

    private static string Closed(string sentence) => sentence[^1] is '.' or '!' or '?' or ':' or ';' ? sentence : sentence + ".";

    [GeneratedRegex(@"\b[0-9]{4}-[0-9]{2}-[0-9]{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDate();
    [GeneratedRegex(@"\b([A-Z][A-Z0-9]{1,5})-([0-9]+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CardKey();
    [GeneratedRegex(@"([$€])\s?([0-9](?:[0-9.,]*[0-9])?)(\s(?:thousand|million|billion))?", RegexOptions.CultureInvariant)]
    private static partial Regex Money();
    [GeneratedRegex(@"\bv(?=[0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex Version();
    [GeneratedRegex(@"#(?=[0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
    [GeneratedRegex(@"~\s?(?=[0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex About();
    [GeneratedRegex(@"(?<![\p{L}\p{N}])\+(?=[0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex Plus();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();
    [GeneratedRegex(@"\s([.,;:!?)])", RegexOptions.CultureInvariant)]
    private static partial Regex SpaceBeforeMark();
}
