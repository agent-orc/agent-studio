using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.DecisionRecords;

namespace AgentStudio.Runner;

/// <summary>
/// Reads the fenced <c>studio-verdict</c> block a member answer ends in:
/// <c>{"position": "...", "stance": "yes|no|conditional", "optionId": "a"}</c>. The block never
/// reaches the displayed text; a malformed or unfinished one leaves the answer without a verdict.
/// </summary>
internal static partial class ChatVerdictParser
{
    internal const int MaxPositionLength = 400;
    internal const string NoOption = "none";

    internal const string Instructions =
        "End every answer with one fenced block opened with ```studio-verdict and holding one JSON object " +
        "{\"position\": \"your position in one short sentence\", \"stance\": \"yes\"}. " +
        "The stance answers the operator's question as asked: yes, no or conditional. When the question compares " +
        "alternatives without a list, yes supports the first one it names. When the question lists lettered or numbered " +
        "options, add \"optionId\" with the letter or number you choose, or none. " +
        "Any other fenced Studio block stays its own block; a studio-notes block still comes last.\n";

    internal static (string Text, ChatVerdict? Verdict) Parse(string? reply, bool memberTurn)
    {
        if (!memberTurn || string.IsNullOrEmpty(reply) || !reply.Contains("studio-verdict", StringComparison.Ordinal))
            return (reply ?? "", null);
        ChatVerdict? verdict = null;
        var text = Block().Replace(reply, match =>
        {
            verdict = ParseBody(match.Groups["body"].Value) ?? verdict;
            return "";
        });
        text = Unclosed().Replace(text, "");
        return (text == reply ? reply : ExtraBlankLines().Replace(text.ReplaceLineEndings("\n"), "\n\n").Trim(), verdict);
    }

    /// <summary>The options a question lists itself, one per line: <c>A) ...</c>, <c>1. ...</c> or <c>Option B: ...</c>.</summary>
    internal static IReadOnlyList<StudioDecisionOption> ListedOptions(string question)
    {
        var options = Listed().Matches(question)
            .Select(match => new StudioDecisionOption(match.Groups["id"].Value.ToLowerInvariant(),
                match.Groups["label"].Value.Trim() is var label && label.Length > 200 ? label[..200].TrimEnd() + "..." : label))
            .ToArray();
        return options.Length is >= 2 and <= 8 && options.DistinctBy(option => option.Id).Count() == options.Length
            && options[0].Id is "a" or "1" ? [.. options, new(NoOption, "None of them")] : [];
    }

    private static ChatVerdict? ParseBody(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var position = String(document.RootElement, "position");
            var stance = String(document.RootElement, "stance")?.ToLowerInvariant();
            if (string.IsNullOrEmpty(position) || stance is not ("yes" or "no" or "conditional")) return null;
            if (position.Length > MaxPositionLength) position = position[..MaxPositionLength].TrimEnd() + "...";
            var option = String(document.RootElement, "optionId")?.ToLowerInvariant();
            return new(position, stance, string.IsNullOrEmpty(option) || option.Length > 80 ? null : option);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? String(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-verdict[ \t]*\r?\n(?<body>.*?)^[ \t]*```[ \t]*\r?$\n?",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Block();

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-verdict\b.*\z",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Unclosed();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ExtraBlankLines();

    [GeneratedRegex(@"^[ \t]*(?:[-*][ \t]+)?(?:Option[ \t]+)?(?<id>[A-Ha-h1-8])[.):][ \t]+(?<label>\S[^\r\n]*)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Listed();
}
