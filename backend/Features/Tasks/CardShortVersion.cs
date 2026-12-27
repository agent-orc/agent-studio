using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Tasks;

internal enum ShortVersionOutcome { Generated, Failed, Deferred }

/// <summary>One attempt to write a short version. <c>Text</c> is null unless the model answered.</summary>
internal sealed record ShortVersionAnswer(ShortVersionOutcome Outcome, string? Text = null, string? Error = null);

internal static class CardShortVersion
{
    internal const int Limit = 280;

    internal static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Regex.Replace(value.Trim(), @"\s+", " ");

    internal static bool Valid(string? value) => value is null || value.Length <= Limit
        && Regex.Split(value.Trim(), @"(?<=[.!?。！？])\s+|(?<=[。！？])(?=\S)").Length <= 3
        && !Regex.IsMatch(value, @"(?i:\b[\w-]+\.(?:cs|js|ts|json|md|tsx|html|scss|yml|yaml|dll|exe|png|pdf)\b)|\b[A-Z][a-z]+[A-Z][a-z]+\w*\b")
        && !Regex.IsMatch(value, @"[\x00-\x08\x0B\x0C\x0E-\x1F]|[<>`]|\*\*|\]\(|\b[A-Z]{2,}-\d+\b");

    // A string belongs to the author. A generated value and its input digest
    // are a single atomic field, including when a person takes over the text.
    internal static string? Text(JsonElement raw)
    {
        if (!raw.TryGetProperty("shortVersion", out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => Normalize(value.GetString()),
            JsonValueKind.Object => BriefCheckEntry.ReadString(value, "text"),
            _ => null,
        };
    }

    internal static string? Hash(JsonElement raw) =>
        raw.TryGetProperty("shortVersion", out var value) && value.ValueKind == JsonValueKind.Object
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
