using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Runner;

/// <summary>One fenced <c>studio-action</c> block read from a reply.</summary>
public sealed record ParsedChatAction(string? Kind, JsonElement Args, string Rationale, string? Error);

/// <summary>The displayed reply text and the action blocks it carried.</summary>
public sealed record ParsedChatReply(string Text, IReadOnlyList<ParsedChatAction> Actions);

/// <summary>
/// Reads the CH-7 proposal contract from the final agent message: one fenced
/// block per proposal,
/// <code>
/// ```studio-action
/// {"kind": "card.move", "args": {"card": "AGT-12", "lane": "2-ready"}, "rationale": "..."}
/// ```
/// </code>
/// The blocks are removed from the displayed text. A block that is not valid
/// JSON, or not an object with a string <c>kind</c>, is kept as a refused
/// proposal so the person sees that the model tried something.
/// </summary>
public static class ChatActionParser
{
    /// <summary>Proposals kept per reply; later blocks are refused.</summary>
    public const int MaxActionsPerReply = 5;

    private const int MaxRationaleLength = 1000;

    private static readonly Regex Block = new(
        @"^[ \t]*```[ \t]*studio-action[ \t]*\r?\n(?<body>.*?)^[ \t]*```[ \t]*(?:\r?\n|\z)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ExtraBlankLines = new(@"\n{3,}", RegexOptions.CultureInvariant);

    private static readonly Regex UnclosedBlock = new(
        @"^[ 	]*```[ 	]*studio-action(?:[ 	]*
?$|[ 	]*
?
).*\z",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public static ParsedChatReply Parse(string? reply, bool memberTurn = false)
    {
        if (string.IsNullOrEmpty(reply) || !reply.Contains("studio-action", StringComparison.Ordinal))
            return new(reply ?? "", []);
        var actions = new List<ParsedChatAction>();
        var text = Block.Replace(reply, match =>
        {
            actions.Add(actions.Count >= MaxActionsPerReply
                ? new(null, default, "", $"A reply may propose at most {MaxActionsPerReply} actions.")
                : ParseBody(match.Groups["body"].Value));
            return "";
        });
        if (memberTurn) text = UnclosedBlock.Replace(text, "");
        return text == reply ? new(reply, []) : new(Tidy(text), actions);
    }

    /// <summary>
    /// The displayed text of a reply, for streamed text events. A valid CH-9 question block is hidden too,
    /// and on a member turn the mark, verdict, notes and handover blocks.
    /// </summary>
    public static string StripForDisplay(string? reply, bool memberTurn = false)
        => ChatQuestionParser.Parse(Parse(ChatMemberNotes.StripForDisplay(
            ChatHandoverParser.StripForDisplay(ChatVerdictParser.Parse(ChatMarkParser.Parse(reply, memberTurn).Text, memberTurn).Text, memberTurn), memberTurn), memberTurn).Text).Text;

    private static ParsedChatAction ParseBody(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(null, default, "", "The action block is not a JSON object.");
            var kind = root.TryGetProperty("kind", out var kindValue) && kindValue.ValueKind == JsonValueKind.String
                ? kindValue.GetString()?.Trim()
                : null;
            var args = root.TryGetProperty("args", out var argsValue) && argsValue.ValueKind == JsonValueKind.Object
                ? argsValue.Clone()
                : JsonDocument.Parse("{}").RootElement.Clone();
            var rationale = root.TryGetProperty("rationale", out var rationaleValue)
                            && rationaleValue.ValueKind == JsonValueKind.String
                ? rationaleValue.GetString()?.Trim() ?? ""
                : "";
            if (rationale.Length > MaxRationaleLength) rationale = rationale[..MaxRationaleLength].TrimEnd() + "...";
            return string.IsNullOrWhiteSpace(kind)
                ? new(null, args, rationale, "The action block has no kind.")
                : new(kind, args, rationale, null);
        }
        catch (JsonException)
        {
            return new(null, default, "", "The action block is not valid JSON.");
        }
    }

    private static string Tidy(string text)
        => ExtraBlankLines.Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), "\n\n").Trim();
}
