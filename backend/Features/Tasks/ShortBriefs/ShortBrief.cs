using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Tasks;

/// <summary>One thing the card leaves out, with the card that does it or null.</summary>
public sealed record ShortBriefExclusion(string Line, string? Key);

/// <summary>
/// AGT-5865: the brief of a card in four parts for its readers. It sits in its own file in the
/// card folder. <c>BriefHash</c> names the brief it describes; a brief with another hash makes it stale.
/// </summary>
public sealed record ShortBrief(
    string Goal,
    IReadOnlyList<string> Built,
    IReadOnlyList<string> Accepted,
    IReadOnlyList<ShortBriefExclusion> LeftOut)
{
    public const string FileName = "short-brief.json";
    internal const int LineLimit = 90;
    internal const int GoalSentences = 2;
    internal const int BuiltLines = 6;
    private const int BriefBytes = 128 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string BriefHash { get; init; } = "";
    public string Language { get; init; } = "";
    /// <summary><c>brief</c> when the lines come from the brief itself, <c>model</c> when a model wrote them.</summary>
    public string Source { get; init; } = "";
    public DateTime WrittenAt { get; init; }

    internal bool Describes(string brief) => BriefHash == Hash(brief);

    /// <summary>The authored brief without the rounds the platform appended, or null when there is none to shorten.</summary>
    internal static string? ReadBrief(TaskInfo card)
    {
        var path = Path.Combine(card.FolderPath, "prompt.md");
        if (!File.Exists(path) || !BoundedFileRead.TryReadAllText(path, BriefBytes, out var text)) return null;
        var authored = CardBrief.Authored(text).Trim();
        return authored.Length == 0 ? null : authored;
    }

    internal static string Hash(string brief) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(brief)));

    /// <summary>The stored short brief. A missing or unreadable file reads as absent, and a later write replaces it.</summary>
    internal static ShortBrief? Read(string folder)
    {
        var path = Path.Combine(folder, FileName);
        try
        {
            if (!File.Exists(path) || !BoundedFileRead.TryReadAllText(path, BoundedFileRead.SidecarBytes, out var text)) return null;
            var stored = JsonSerializer.Deserialize<ShortBrief>(text, Json);
            return stored is { Goal: not null, Built: not null, Accepted: not null, LeftOut: not null } ? stored : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "ShortBrief: unreadable file");
            return null;
        }
    }

    internal string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>The first rule of a short brief this one breaks, or null. <paramref name="conditions"/> is the number in the brief.</summary>
    internal string? Problem(string brief, int conditions, IReadOnlySet<string> knownKeys)
    {
        var sentences = SentenceEnd.Split(Goal.Trim());
        if (sentences.Length > GoalSentences) return $"The goal has more than {GoalSentences} sentences.";
        if (Built.Count is 0 or > BuiltLines) return $"\"built\" needs 1 to {BuiltLines} lines.";
        if (Accepted.Count != conditions)
            return $"\"accepted\" has {Accepted.Count} lines, but the brief has {conditions} conditions.";
        if (LeftOut.FirstOrDefault(item => item.Key is not null && !knownKeys.Contains(item.Key)) is { } unknown)
            return $"The card key {unknown.Key} is not a known card of the brief.";
        return sentences.Concat(Built).Concat(Accepted).Concat(LeftOut.Select(item => item.Line))
            .Select(line => LineProblem(line, brief)).FirstOrDefault(problem => problem is not null);
    }

    private static string? LineProblem(string line, string brief)
    {
        if (string.IsNullOrWhiteSpace(line)) return "A line is empty.";
        if (line.Length > LineLimit) return $"A line has {line.Length} characters, the limit is {LineLimit}: {line}";
        if (NamesCode(line)) return $"A line names a file, a class or code: {line}";
        if (Formatting.IsMatch(line)) return $"A line has formatting: {line}";
        if (CardKey.Matches(line).FirstOrDefault(key => !brief.Contains(key.Value, StringComparison.Ordinal)) is { } key)
            return $"The brief does not name {key.Value}.";
        return null;
    }

    internal static bool NamesCode(string line) =>
        CardShortVersion.NamesCode(ProductName.Replace(line, "")) || CodeToken.IsMatch(ProductName.Replace(line, ""));

    /// <summary>Reads the fixed reply form of <c>card-short-brief.md</c>. An answer that breaks a rule is refused as a whole.</summary>
    internal static ShortBriefAnswer ReadReply(string? reply, string brief, int conditions, IReadOnlySet<string> knownKeys)
    {
        static ShortBriefAnswer Refuse(string reason) => new(ShortVersionOutcome.Failed, Error: reason, Refused: true);
        const string form = "The reply does not use the required form.";
        if (JsonReplyExtractor.ExtractJsonObject(reply) is not { } json) return Refuse(form);
        ShortBriefReply? read;
        try { read = JsonSerializer.Deserialize<ShortBriefReply>(json, Json); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Refuse(form); }
        if (read is { CannotSummarize: true }) return Refuse("The model reports that the brief cannot be summarized.");
        if (read?.Goal is null || read.Built is null || read.Accepted is null || read.LeftOut is null
            || read.Built.Concat(read.Accepted).Any(line => line is null) || read.LeftOut.Any(item => item?.Line is null))
            return Refuse(form);

        var result = new ShortBrief(Clean(read.Goal), read.Built.Select(Clean).ToArray(), read.Accepted.Select(Clean).ToArray(),
            read.LeftOut.Select(item => new ShortBriefExclusion(Clean(item!.Line),
                CardShortVersion.Normalize(item.Key))).ToArray());
        if (result.Problem(brief, conditions, knownKeys) is { } problem) return Refuse(problem);
        return CardShortVersion.DescribesCard(result.Goal)
            ? new(ShortVersionOutcome.Generated, result)
            : Refuse("The reply addresses the caller instead of describing the brief.");
    }

    internal static string Clean(string? line) => CardShortVersion.Normalize(line) ?? "";

    internal static readonly Regex CardKey = new(@"\b[A-Z][A-Z0-9]{1,9}-\d+\b", RegexOptions.CultureInvariant);
    private static readonly Regex SentenceEnd = new(@"(?<=[.!?。！？])\s+|(?<=[。！？])(?=\S)", RegexOptions.CultureInvariant);
    private static readonly Regex Formatting = new(@"[\x00-\x1F`]|\*\*|\]\(", RegexOptions.CultureInvariant);
    // Names people know that are spelled like a class.
    private static readonly Regex ProductName = new(
        @"\b(?:GitHub|GitLab|JavaScript|TypeScript|PowerShell|YouTube|LinkedIn|WhatsApp|PayPal|OpenAI|PostgreSQL|SQLite)\b",
        RegexOptions.CultureInvariant);
    // camelCase, snake_case, a route or path, and script files the short version rule does not list.
    private static readonly Regex CodeToken = new(
        @"\b[a-z]{2,}[A-Z]\w*|\b\w+_\w+\b|(?:^|\s)/\w|\b\w+/\w+/|\b[\w-]+\.(?:sh|mjs|py|sql|csproj|sln|jsonl|css|toml|txt)\b",
        RegexOptions.CultureInvariant);

    private sealed record ShortBriefReply(string? Goal, string?[]? Built, string?[]? Accepted, ReplyExclusion?[]? LeftOut, bool CannotSummarize);
    private sealed record ReplyExclusion(string? Line, string? Key);
}

/// <summary>One attempt to write a short brief with the model. <c>Refused</c> marks an answer that breaks a rule.</summary>
internal sealed record ShortBriefAnswer(
    ShortVersionOutcome Outcome, ShortBrief? Brief = null, string? Error = null, bool Refused = false);
