using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.MorningRound;

namespace AgentStudio.Runner;

/// <summary>How certain a member's answer is and what carries it, read from its <c>studio-mark</c> block (AGT-5546).</summary>
public sealed record ChatAnswerMark(string Mark, IReadOnlyList<RoundSource> Sources);

/// <summary>
/// The questions the owner asks on a member's page of the morning round. Only these answers
/// carry a mark, and only these turns read what the page shows, since that page is no document.
/// </summary>
internal static class ChatRoundTurn
{
    private const string PageRefPrefix = "apps/morning-round/";
    internal const int MaxPageExcerptLength = ChatLookupRequests.MaxPageExcerptLength;

    internal static bool Asks(ChatNavigationContext? page) =>
        page?.PageRef?.StartsWith(PageRefPrefix, StringComparison.Ordinal) == true;

    /// <summary>The excerpt a turn reads: bounded for the round, none elsewhere, where the page itself is read.</summary>
    internal static string? Excerpt(ChatNavigationContext page) =>
        !Asks(page) ? null
        : page.PageExcerpt is { Length: > MaxPageExcerptLength } excerpt ? excerpt[..MaxPageExcerptLength] : page.PageExcerpt;
}

/// <summary>
/// Reads the fenced <c>studio-mark</c> block an answer in the morning round ends in:
/// <c>{"mark": "proven|derived|unknown", "sources": [{"kind": "card", "ref": "FIX-1"}]}</c>. The block never
/// reaches the displayed text. An answer has a mark only when exactly one valid block closes it;
/// after that block only other Studio blocks may stand. Everything else leaves the answer unmarked.
/// </summary>
internal static partial class ChatMarkParser
{
    internal const int MaxSourceRefLength = 200;

    internal const string Instructions =
        "The operator asks from your page in the morning round and reads your answer there. " +
        "Close this answer with exactly one fenced block opened with ```studio-mark and holding one JSON object " +
        "{\"mark\": \"proven\", \"sources\": [{\"kind\": \"card\", \"ref\": \"the card key\"}]}. " +
        "The mark is proven when a source states the answer, derived when you concluded it from the sources, " +
        "and unknown when you could not find out. The kind of a source is card, goal, deploy, report or figure, " +
        "and ref is its key or id. proven and derived need at least one source; unknown may have an empty list. " +
        "Name only sources you read. The studio-mark block comes after every other Studio block, " +
        "and nothing follows it.\n";

    internal static (string Text, ChatAnswerMark? Mark) Parse(string? reply, bool memberTurn)
    {
        if (!memberTurn || string.IsNullOrEmpty(reply) || !reply.Contains("studio-mark", StringComparison.Ordinal))
            return (reply ?? "", null);
        var blocks = Block().Matches(reply);
        var text = Block().Replace(reply, "");
        var complete = text;
        text = Unclosed().Replace(text, "");
        var mark = blocks.Count == 1 && text == complete
            && OnlyStudioBlocks().IsMatch(reply[(blocks[0].Index + blocks[0].Length)..])
                ? ParseBody(blocks[0].Groups["body"].Value) : null;
        return (text == reply ? reply : ExtraBlankLines().Replace(text.ReplaceLineEndings("\n"), "\n\n").Trim(), mark);
    }

    private static ChatAnswerMark? ParseBody(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "mark") is not { } mark || !RoundMarks.IsKnown(mark)) return null;
            var sources = new List<RoundSource>();
            if (root.TryGetProperty("sources", out var listed))
            {
                if (listed.ValueKind != JsonValueKind.Array) return null;
                foreach (var item in listed.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || Text(item, "kind") is not { } kind || !RoundSourceKinds.IsKnown(kind)
                        || Text(item, "ref")?.Trim() is not { Length: > 0 and <= MaxSourceRefLength } reference) return null;
                    sources.Add(new(kind, reference));
                }
            }
            return sources.Count == 0 && mark != RoundMarks.Unknown ? null : new(mark, [.. sources.Distinct()]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-mark[ \t]*\r?\n(?<body>.*?)^[ \t]*```[ \t]*\r?$\n?",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Block();

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-mark\b.*\z",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Unclosed();

    [GeneratedRegex(@"\A(?:\s|^[ \t]*```[ \t]*studio-(?:verdict|handover|notes|action|question)[ \t]*\r?\n(?:(?![ \t]*```).*\n)*[ \t]*```[ \t]*\r?$)*\z",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex OnlyStudioBlocks();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ExtraBlankLines();
}
