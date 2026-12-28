using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Runner;

/// <summary>
/// Reads the AGT-5519 result contract from a member's final message: exactly one fenced block,
/// <code>
/// ```studio-lookup
/// {"spoken": "...", "text": "...", "sources": ["AGT-1"], "mark": "proven"}
/// ```
/// </code>
/// The block is taken whole or not at all. A missing field, a third spoken sentence, a card this
/// project does not have or an unknown mark gives no result; nothing is repaired or guessed.
/// </summary>
internal static partial class ChatLookupParser
{
    internal const int MaxSpokenLength = 400;
    internal const int MaxSpokenSentences = 2;
    internal const int MaxTextLength = 20_000;
    internal const int MaxSources = 20;
    internal const int MaxSourceLength = 300;

    /// <param name="cardKey">The project's own spelling of a card key, or null when the project has no such card.</param>
    internal static (ChatLookupResult? Result, string? Reason) Parse(string? reply, Func<string, string?> cardKey)
    {
        var blocks = Block().Matches(reply ?? "");
        if (blocks.Count != 1) return (null, $"the answer has {blocks.Count} studio-lookup blocks");
        try
        {
            using var document = JsonDocument.Parse(blocks[0].Groups["body"].Value);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, "the block is not a JSON object");
            var spoken = Whitespace().Replace(Text(root, "spoken"), " ");
            if (spoken.Length is 0 or > MaxSpokenLength) return (null, "spoken is missing or too long");
            if (Sentences(spoken) > MaxSpokenSentences) return (null, "spoken has more than two sentences");
            var text = Text(root, "text");
            if (text.Length is 0 or > MaxTextLength) return (null, "text is missing or too long");
            var mark = Text(root, "mark");
            if (!ChatLookupMarks.IsValid(mark)) return (null, "mark is not proven, derived or unknown");
            if (!root.TryGetProperty("sources", out var listed) || listed.ValueKind != JsonValueKind.Array
                || listed.GetArrayLength() > MaxSources)
                return (null, "sources is not a list of at most 20 references");
            var sources = new List<string>();
            foreach (var item in listed.EnumerateArray())
            {
                var source = item.ValueKind == JsonValueKind.String ? Source(item.GetString()!.Trim(), cardKey) : null;
                if (source is null) return (null, "a source is neither a card of this project nor a document reference");
                if (!sources.Contains(source, StringComparer.OrdinalIgnoreCase)) sources.Add(source);
            }
            if (mark == ChatLookupMarks.Proven && sources.Count == 0) return (null, "a proven answer names no source");
            return (new(spoken, text, sources, mark), null);
        }
        catch (JsonException)
        {
            return (null, "the block is not valid JSON");
        }
    }

    private static string? Source(string source, Func<string, string?> cardKey)
    {
        if (source.Length is 0 or > MaxSourceLength) return null;
        if (CardKey().IsMatch(source)) return cardKey(source);
        return DocumentKey().IsMatch(source)
            || DocumentPath().IsMatch(source) && !source.Split('/', '#').Contains("..") ? source : null;
    }

    /// <summary>
    /// Sentences by their end marks. A mark ends a sentence when more text follows that does not start
    /// in lower case; "e.g.", "Dr." and an ordinal such as "3." do not end one.
    /// </summary>
    internal static int Sentences(string spoken) => 1 + SentenceEnd().Matches(spoken).Count(end =>
        end.Value[0] != '.' || !Abbreviation().IsMatch(spoken[..(end.Index + 1)]));

    private static string Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? "" : "";

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-lookup[ \t]*\r?\n(?<body>.*?)^[ \t]*```[ \t]*\r?$",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Block();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9]{1,5}-[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex CardKey();

    /// <summary>A Dossier or document key such as AS-W12.</summary>
    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9]{1,9}-[A-Za-z][A-Za-z0-9]*[0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentKey();

    /// <summary>A relative path of the checkout or the data folder with a file extension and an optional anchor.</summary>
    [GeneratedRegex(@"\A[\p{L}\p{N}_.][\p{L}\p{N}_. /()+-]*\.[A-Za-z0-9]{1,8}(#[^\s#]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentPath();

    [GeneratedRegex(@"[.!?\u2026]+[""')\]\u201C\u201D\u2019]*\s+(?=[^\s\p{Ll}])", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"(?:\b\p{L}|(?<![\w.-])[0-9]{1,2}|\b(?:Dr|Mr|Mrs|Ms|St|No|Nr|vs|ca|approx|etc|usw|bzw|inkl|incl))\.\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Abbreviation();
}
