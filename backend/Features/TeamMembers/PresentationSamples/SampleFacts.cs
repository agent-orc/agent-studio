using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentStudio.TeamMembers;

/// <summary>What the two answers to one question leave out. Both lists are empty when they hold the same facts.</summary>
internal sealed record SampleComparison(IReadOnlyList<string> MissingInCurrent, IReadOnlyList<string> MissingInDraft)
{
    public bool SameFacts => MissingInCurrent.Count == 0 && MissingInDraft.Count == 0;
}

/// <summary>
/// Compares two answers with the facts they were written from: every number, time and state word of the facts
/// must be in both. It reads words, not meaning, so the result is a hint for the person who reads the answers.
/// </summary>
internal static partial class SampleFacts
{
    /// <summary>The state words and what else says the same. A longer way to say it stands in the pattern.</summary>
    private static readonly (string Word, Regex Said)[] States =
    [
        ("red", new(@"\bred\b", RegexOptions.CultureInvariant)),
        ("green", new(@"\bgreen\b", RegexOptions.CultureInvariant)),
        ("blocked", new(@"\bblock(?:ed|s|ing)?\b", RegexOptions.CultureInvariant)),
        ("nothing to do", new(@"\bnothing (?:\w+ ){0,4}(?:to do|do|needed|required)\b|\bno (?:\w+ )?action\b|\b(?:not|n't) (?:need|have) to do anything\b|\b(?:need|have) to do nothing\b",
            RegexOptions.CultureInvariant)),
    ];

    private static readonly string[] Digits =
        ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];

    internal static SampleComparison Compare(string facts, string current, string draft)
    {
        var expected = Read(facts);
        return new(Missing(current), Missing(draft));

        IReadOnlyList<string> Missing(string answer)
        {
            var said = Read(answer).ToHashSet(StringComparer.Ordinal);
            return expected.Where(fact => !said.Contains(fact)).ToArray();
        }
    }

    /// <summary>The numbers and times in their order, then the state words.</summary>
    internal static IReadOnlyList<string> Read(string text)
    {
        var plain = text.ToLowerInvariant().Replace('’', '\'');
        var values = Value().Matches(plain).Select(match =>
            match.Groups["word"] is { Success: true } word ? Array.IndexOf(Digits, word.Value).ToString(CultureInfo.InvariantCulture)
            : match.Groups["hour"] is { Success: true } ? Time(match)
            : match.Value);
        // "isn't red" and "is not red" say the same.
        var words = plain.Replace("n't", " n't", StringComparison.Ordinal);
        return values.Concat(States.Where(state => Says(words, state.Word, state.Said)).Select(state => state.Word)).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string Time(Match match)
    {
        var hour = int.Parse(match.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var half = match.Groups["half"].Value;
        if (half.Length > 0) hour = hour % 12 + (half == "p" ? 12 : 0);
        var minute = match.Groups["minute"] is { Success: true } group ? group.Value : "00";
        return $"{hour:00}:{minute}";
    }

    /// <summary>Whether a state is said at least once without a "not" shortly before it in the same part of the sentence.</summary>
    private static bool Says(string text, string word, Regex said) => said.Matches(text).Any(match =>
        word == "nothing to do" || !Denied().IsMatch(text[..match.Index]));

    /// <summary>A time with am or pm, a time of 24 hours, a number or version, or a small number as a word.</summary>
    [GeneratedRegex(@"(?<![\d.:,])(?<hour>\d{1,2})(?::(?<minute>\d{2}))?\s?(?<half>[ap])\.?m\b|(?<![\d.:,])(?<hour>\d{1,2}):(?<minute>\d{2})(?!\d)|(?<!\d|\d[.:,])\d+(?:[.,]\d+)*|\b(?<word>zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex Value();

    /// <summary>A denial with at most two words between it and the end of the text.</summary>
    [GeneratedRegex(@"(?:\b(?:not|no|nothing|none|never|neither|nor|without)|n't)(?: (?!but\b)[\w-]+){0,2} $", RegexOptions.CultureInvariant)]
    private static partial Regex Denied();
}
