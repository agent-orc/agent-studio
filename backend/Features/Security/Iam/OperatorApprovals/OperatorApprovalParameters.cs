using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentStudio.Security;

/// <summary>
/// The request body of a T2 request as the Owner reviews it (security model
/// SM-5). A JSON body is shown indented with the values of secret-like fields
/// masked, any other body as text through <see cref="CredentialRedactor"/>.
/// The view never stores a secret value in the identity store; the parameter
/// digest binds the exact bytes, so masking cannot widen what the approval
/// covers.
/// </summary>
public static partial class OperatorApprovalParameters
{
    public const string Masked = "[masked]";
    private const string Cut = "\n(truncated)";
    private const string NotShownEnd = ", not shown)";
    private const int MaxReasonChars = 500;
    private const int MaxShownBytes = 64 * 1024;
    private const int MaxShownChars = 8 * 1024;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    [GeneratedRegex("(secret|password|passphrase|token|credential|private|value|key)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretLikeName();

    /// <summary>Names that hold a card or request id and only look like a secret's name; the sentence of an approval needs them.</summary>
    [GeneratedRegex("^(card|task|job|project|goal|idempotency)Keys?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceName();

    /// <summary>True when the shown body ends before the real one does.</summary>
    public static bool IsCut(string? shown) => shown?.EndsWith(Cut, StringComparison.Ordinal) == true;

    /// <summary>True when only the size of the body is shown.</summary>
    public static bool IsNotShown(string? shown)
        => shown is ['(', ..] && shown.EndsWith(NotShownEnd, StringComparison.Ordinal);

    /// <summary>True when a value was masked here or by <see cref="CredentialRedactor"/>.</summary>
    public static bool HasHiddenValues(string? shown)
        => shown is not null && (shown.Contains(Masked, StringComparison.Ordinal) || shown.Contains("[REDACTED", StringComparison.Ordinal));

    /// <summary>The agent's stated reason at its recorded length; a longer one ends with an ellipsis.</summary>
    public static string LimitReason(string reason) => reason.Length <= MaxReasonChars ? reason : reason[..(MaxReasonChars - 1)] + "…";

    /// <summary>True when <see cref="LimitReason"/> shortened the reason.</summary>
    public static bool IsReasonCut(string? reason) => reason is { Length: MaxReasonChars } && reason[^1] == '…';

    /// <summary>The body to show, or <c>null</c> for a request without one. Leaves the body readable for the handler.</summary>
    public static async Task<string?> DisplayAsync(HttpRequest request, bool bodyExpected = false)
    {
        if (request.ContentLength is 0
            || !bodyExpected && request.ContentLength is null && request.Headers.TransferEncoding.Count == 0)
            return null;
        if (request.ContentLength is > MaxShownBytes) return $"({request.ContentLength} bytes{NotShownEnd}";
        request.EnableBuffering();
        try
        {
            request.Body.Position = 0;
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, request.HttpContext.RequestAborted)) > 0)
            {
                if (buffer.Length + read > MaxShownBytes) return "(more than 64 KB" + NotShownEnd;
                buffer.Write(chunk, 0, read);
            }
            return buffer.Length == 0 ? null : Display(buffer.ToArray());
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    public static string Display(byte[] body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            if (node is not null)
            {
                Mask(node, secretContext: false);
                return Truncate(node.ToJsonString(Indented));
            }
        }
        catch (JsonException exception)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "OperatorApprovalParameters: body is not JSON, shown as redacted text");
        }
        return Truncate(CredentialRedactor.Redact(Encoding.UTF8.GetString(body)));
    }

    private static void Mask(JsonNode node, bool secretContext)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj.ToList())
                {
                    var secret = secretContext || SecretLikeName().IsMatch(name) && !ReferenceName().IsMatch(name);
                    if (child is JsonValue && secret) obj[name] = Masked;
                    else if (child is JsonValue value && value.TryGetValue<string>(out var text)) obj[name] = CredentialRedactor.Redact(text);
                    else if (child is not null) Mask(child, secret);
                }
                break;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                {
                    if (array[index] is JsonValue && secretContext) array[index] = Masked;
                    else if (array[index] is JsonValue value && value.TryGetValue<string>(out var text)) array[index] = CredentialRedactor.Redact(text);
                    else if (array[index] is { } child) Mask(child, secretContext);
                }
                break;
        }
    }

    private static string Truncate(string text) => text.Length <= MaxShownChars ? text : text[..MaxShownChars] + Cut;
}
