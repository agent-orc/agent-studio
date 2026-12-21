using System.Text;

namespace AgentStudio.Runner;

/// <summary>What a chat composer attachment is once the policy accepted it (CH-11).</summary>
public enum OrchestratorChatAttachmentKind
{
    Image,
    Text,
}

/// <summary>
/// Outcome of <see cref="OrchestratorChatAttachmentPolicy.Classify"/>: the kind and the
/// stored file extension, or the refusal message that names the file, the reason and
/// the allowed types or the limit.
/// </summary>
public sealed record OrchestratorChatAttachmentClassification(
    OrchestratorChatAttachmentKind? Kind,
    string? Extension,
    string? Error)
{
    public bool Accepted => Kind is not null;
}

/// <summary>
/// The chat composer's attachment rule (CH-11): PNG, JPEG and WebP images up to
/// 5 MB, and UTF-8 text files up to 200 KB. The frontend mirrors these limits in
/// <c>chat-attachment-policy.ts</c> so the composer refuses a file before upload
/// with the same message the route answers.
/// </summary>
public static class OrchestratorChatAttachmentPolicy
{
    public const int MaxImageBytes = 5 * 1024 * 1024;
    public const int MaxTextBytes = 200 * 1024;

    public static readonly IReadOnlyList<string> TextExtensions =
    [
        ".txt", ".md", ".json", ".yaml", ".yml", ".csv", ".log", ".xml",
        ".diff", ".patch", ".ts", ".js", ".cs", ".py", ".sh", ".sql",
    ];

    public static string AllowedTypesText =>
        $"PNG, JPEG or WebP images, or text files ({string.Join(", ", TextExtensions)})";

    public static OrchestratorChatAttachmentClassification Classify(
        string? fileName, string? contentType, long sizeBytes)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? "The file" : fileName.Trim();
        var extension = string.IsNullOrWhiteSpace(fileName)
            ? ""
            : Path.GetExtension(fileName).ToLowerInvariant();
        var imageExtension = ImageExtension(extension, contentType);
        if (imageExtension is not null)
        {
            return sizeBytes > MaxImageBytes
                ? Refused($"{name} is larger than the 5 MB limit for images.")
                : new(OrchestratorChatAttachmentKind.Image, imageExtension, null);
        }
        if (TextExtensions.Contains(extension, StringComparer.Ordinal))
        {
            return sizeBytes > MaxTextBytes
                ? Refused($"{name} is larger than the 200 KB limit for text files.")
                : new(OrchestratorChatAttachmentKind.Text, extension, null);
        }
        return Refused($"{name}: this file type is not allowed. Attach {AllowedTypesText}.");
    }

    /// <summary>A text attachment must decode as UTF-8 and carry no NUL byte.</summary>
    public static string? ValidateText(string fileName, byte[] content)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(content);
        }
        catch (DecoderFallbackException exception)
        {
            SilentCatch.Note(exception, "OrchestratorChatAttachmentPolicy: text attachment is not UTF-8");
            text = "\0";
        }
        return text.Contains('\0') ? $"{fileName} is not a UTF-8 text file." : null;
    }

    /// <summary>
    /// The stored file name of a text attachment keeps a readable stem of the
    /// original name next to the unique id, so the context receipt names it.
    /// </summary>
    public static string StoredTextName(string id, string? originalFileName, string extension)
    {
        var stem = Path.GetFileNameWithoutExtension(originalFileName ?? "");
        var safe = new StringBuilder();
        foreach (var c in stem)
            safe.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-');
        var trimmed = safe.ToString().Trim('-');
        if (trimmed.Length > 60) trimmed = trimmed[..60];
        return trimmed.Length == 0 ? id + extension : $"{id}-{trimmed}{extension}";
    }

    private static string? ImageExtension(string extension, string? contentType)
    {
        if (extension is ".png" or ".webp") return extension;
        if (extension is ".jpg" or ".jpeg") return ".jpg";
        if (extension.Length > 0) return null;
        return contentType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/webp" => ".webp",
            _ => null,
        };
    }

    private static OrchestratorChatAttachmentClassification Refused(string message) => new(null, null, message);
}
