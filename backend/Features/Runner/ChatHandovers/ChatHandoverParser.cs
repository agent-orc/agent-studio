using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Runner;

/// <summary>One fenced <c>studio-handover</c> block read from a member reply.</summary>
public sealed record ParsedChatHandover(string To, string Reason, string Summary);

/// <summary>The displayed reply text, the handover block it carried, and why a block was not read.</summary>
public sealed record ParsedChatHandoverReply(string Text, ParsedChatHandover? Handover, string? Error = null);

/// <summary>
/// Reads the AGT-5102 handover contract from a member's final message: one
/// fenced block,
/// <code>
/// ```studio-handover
/// {"to": "@dana-alpha", "reason": "...", "summary": "..."}
/// ```
/// </code>
/// Every block leaves the displayed text, including an unclosed one. Only the
/// first block of a reply is read; a block that is not a JSON object with a
/// nonblank <c>to</c> and <c>reason</c> is reported in <see cref="ParsedChatHandoverReply.Error"/>.
/// Replies of the Studio chat keep their text: only a member hands over.
/// </summary>
public static partial class ChatHandoverParser
{
    internal const int MaxReasonLength = 500;
    internal const int MaxSummaryLength = 4000;

    public static ParsedChatHandoverReply Parse(string? reply, bool memberTurn)
    {
        if (!memberTurn || string.IsNullOrEmpty(reply) || !reply.Contains("studio-handover", StringComparison.Ordinal))
            return new(reply ?? "", null);
        ParsedChatHandover? handover = null;
        string? error = null;
        var first = true;
        var text = Block().Replace(reply, match =>
        {
            if (first) (handover, error) = ParseBody(match.Groups["body"].Value);
            first = false;
            return "";
        });
        text = Unclosed().Replace(text, "");
        return text == reply ? new(reply, null) : new(Tidy(text), handover, error);
    }

    /// <summary>The member reply without its handover blocks, for streamed and stopped text.</summary>
    public static string? StripForDisplay(string? reply, bool memberTurn) =>
        reply is null ? null : Parse(reply, memberTurn).Text;

    private static (ParsedChatHandover?, string?) ParseBody(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "The handover block is not a JSON object.");
            var to = Text(root, "to");
            var reason = Text(root, "reason");
            if (to.Length == 0 || reason.Length == 0) return (null, "The handover block needs to and reason.");
            return (new(to, Bounded(reason, MaxReasonLength), Bounded(Text(root, "summary"), MaxSummaryLength)), null);
        }
        catch (JsonException)
        {
            return (null, "The handover block is not valid JSON.");
        }
    }

    private static string Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";

    private static string Bounded(string text, int limit) =>
        text.Length > limit ? text[..limit].TrimEnd() + "..." : text;

    private static string Tidy(string text)
        => ExtraBlankLines().Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), "\n\n").Trim();

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-handover[ \t]*\r?\n(?<body>.*?)^[ \t]*```[ \t]*$\r?\n?",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Block();

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-handover[ \t]*(?:\r?\n|\r?$).*\z",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Unclosed();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ExtraBlankLines();
}
