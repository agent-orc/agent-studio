using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Tasks;

internal enum ShortVersionOutcome { Generated, Failed, Deferred }

/// <summary>
/// One attempt to write a short version. <c>Text</c> is null unless the model answered.
/// <c>Refused</c> marks a failed attempt whose reply does not describe the card.
/// </summary>
internal sealed record ShortVersionAnswer(
    ShortVersionOutcome Outcome, string? Text = null, string? Error = null, bool Refused = false);

internal static class CardShortVersion
{
    internal const int Limit = 280;

    internal static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Regex.Replace(value.Trim(), @"\s+", " ");

    internal static bool Valid(string? value) => value is null || value.Length <= Limit
        && Regex.Split(value.Trim(), @"(?<=[.!?。！？])\s+|(?<=[。！？])(?=\S)").Length <= 3
        && !NamesCode(value)
        && !Regex.IsMatch(value, @"[\x00-\x08\x0B\x0C\x0E-\x1F]|[<>`]|\*\*|\]\(|\b[A-Z]{2,}-\d+\b");

    /// <summary>True when a text for readers names a file or a class.</summary>
    internal static bool NamesCode(string value) =>
        Regex.IsMatch(value, @"(?i:\b[\w-]+\.(?:cs|js|ts|json|md|tsx|html|scss|yml|yaml|dll|exe|png|pdf)\b)|\b[A-Z][a-z]+[A-Z][a-z]+\w*\b");

    // Phrases that only occur when the model speaks to its caller about the request.
    // Cards may ask people for text or describe requests, so single words are not enough.
    private static readonly Regex AddressesCaller = new(string.Join('|',
        @"\b(?:your|this|the) (?:request|prompt|message|input) (?:is|seems|appears|looks like)(?: to be)? (?:an? )?(?:summary|summari[sz]ation|request|instruction)\b",
        @"\b(?:provide|share|send|paste|supply|give me)\b[^.!?]{0,80}\b(?:for me to|so (?:that )?I can|and I(?:'ll| will| can)|(?:you'd|you would|you) (?:like|want) (?:me to|summari[sz]ed))\b",
        @"\b(?:what|how|if|whether) (?:you'd|you would|you) (?:like|want) me to\b",
        @"\bI(?:'m| am) (?:ready to|unable to|not able to|sorry|happy to)\b",
        @"\bI (?:can't|cannot|can not|don't|do not|didn't|did not) (?:see|have|find|receive|summari[sz]e)\b",
        @"\bI(?:'ll| will)? need (?:the|more|some|you to)\b",
        @"\bhow can I help\b|\bas an AI\b"),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>False when a generated text asks the caller for material or talks about the request.</summary>
    internal static bool DescribesCard(string? text) =>
        text is null || !AddressesCaller.IsMatch(Normalize(text)?.Replace('\u2019', '\'') ?? "");

    /// <summary>Reads the fixed reply form of <c>card-short-version.md</c>.</summary>
    internal static ShortVersionAnswer ReadReply(string? reply)
    {
        static ShortVersionAnswer Refuse(string reason) => new(ShortVersionOutcome.Failed, Error: reason, Refused: true);
        if (JsonReplyExtractor.ExtractJsonObject(reply) is not { } json) return Refuse("The reply does not use the required form.");
        try
        {
            using var document = JsonDocument.Parse(json);
            var form = document.RootElement;
            if (form.TryGetProperty("cannotSummarize", out var cannot) && cannot.ValueKind == JsonValueKind.True)
                return Refuse("The model reports that the card cannot be summarized.");
            if (!form.TryGetProperty("shortVersion", out var value) || value.ValueKind != JsonValueKind.String)
                return Refuse("The reply does not use the required form.");
            var text = value.GetString()!.Trim();
            return DescribesCard(text)
                ? new(ShortVersionOutcome.Generated, text)
                : Refuse("The reply addresses the caller instead of describing the card.");
        }
        // GetString throws InvalidOperationException for an escape that is not valid Unicode.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Refuse("The reply does not use the required form.");
        }
    }

    // A string belongs to the author. A generated value and its input digest
    // are a single atomic field, including when a person takes over the text.
    // A stored generated text that does not describe the card reads as absent, with its
    // digest, on every surface and in every lane. The worker then makes it again.
    internal static string? Text(JsonElement raw)
    {
        if (!raw.TryGetProperty("shortVersion", out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => Normalize(value.GetString()),
            JsonValueKind.Object when BriefCheckEntry.ReadString(value, "text") is { } text && DescribesCard(text) => text,
            _ => null,
        };
    }

    internal static string? Hash(JsonElement raw) =>
        raw.TryGetProperty("shortVersion", out var value) && value.ValueKind == JsonValueKind.Object
        && DescribesCard(BriefCheckEntry.ReadString(value, "text"))
            ? BriefCheckEntry.ReadString(value, "hash") : null;

    internal static bool Eligible(TaskInfo card) =>
        !card.Fixture && card.State is not (TaskStates.Completed or TaskStates.Archive)
        && (card.ShortVersion is null || card.ShortVersionGenerated);

    internal static string Language(IConfiguration configuration) =>
        configuration["Cards:ReaderLanguage"]?.Trim() is { Length: > 0 and <= 60 } language
            ? language : "English";

    internal static string Input(TaskInfo card, string language)
    {
        var delivered = card.State == TaskStates.HumanReview;
        var waiting = card.NeedsInput?.Message ?? card.Decision?.Question ?? card.WaitingReason ?? CardWaitingReason.Select(card)
            ?? (card.State == TaskStates.Escalated ? card.OutcomeIssue?.Summary ?? "Decide how to proceed." : null)
            ?? (delivered ? "Review the result and decide whether to accept it." : null);
        var brief = Read(card, "prompt.md");
        var result = Read(card, "status.md");
        if (string.IsNullOrWhiteSpace(result) && delivered)
            result = Read(card, Path.Combine("results", "status.md"));
        return JsonSerializer.Serialize(new
        {
            language, card.Title, card.Summary, waiting, delivered, brief, result,
        });
    }

    private static string Read(TaskInfo card, string name)
    {
        var path = Path.Combine(card.FolderPath, name);
        return File.Exists(path) ? BoundedFileRead.ReadHeadText(path, 8192) : "";
    }

    internal static string Digest(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
