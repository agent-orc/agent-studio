using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Security;

namespace AgentStudio.TaskServer;

internal static class OperatorCasePayload
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = false };
    internal const int SchemaVersion = 1;

    // Match the coordination journal's issued-token shapes in addition to the shared provider redactor.
    private static readonly Regex IssuedToken = new(
        @"\b(?:api|sat|oas|inv|rnr|enr|ssn|otl)\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]{8,})?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Identity = new(@"\A[A-Za-z0-9][A-Za-z0-9_.:/@+-]{0,199}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Redact(string value) => IssuedToken.Replace(CredentialRedactor.Redact(value), "[redacted]")
        .Replace("[REDACTED_CREDENTIAL]", "[redacted]", StringComparison.Ordinal);

    internal static string RequireIdentity(string? value, string field)
    {
        if (value is null || !Identity.IsMatch(value) || Redact(value) != value)
            throw Invalid($"invalid-{field}");
        return value;
    }

    internal static string RequireText(string? value, string field)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 2_000 ? value : throw Invalid($"invalid-{field}");

    internal static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string ArgumentDigest(string operation, JsonElement arguments)
        => Digest(operation + "\n" + arguments.GetRawText());

    internal static JsonElement Sanitize(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || payload.GetRawText().Length > 64_000)
            throw Invalid("invalid-case-payload");
        using var memory = new MemoryStream();
        using (var writer = new Utf8JsonWriter(memory))
            WriteSanitized(writer, payload, root: true);
        using var sanitized = JsonDocument.Parse(memory.ToArray());
        return sanitized.RootElement.Clone();
    }

    private static void WriteSanitized(Utf8JsonWriter writer, JsonElement value, bool root = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    var name = Redact(property.Name);
                    if (!names.Add(name)) throw Invalid("duplicate-case-property");
                    if (root && name == "idempotencyKey") continue;
                    writer.WritePropertyName(name);
                    if (CredentialRedactor.Redact(property.Name + ": probe") != property.Name + ": probe")
                        writer.WriteStringValue("[redacted]");
                    else
                        WriteSanitized(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteSanitized(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(Redact(value.GetString()!));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    internal static T Parse<T>(JsonElement payload)
    {
        try
        {
            return payload.Deserialize<T>(Json) ?? throw Invalid("invalid-case-payload");
        }
        catch (JsonException)
        {
            throw Invalid("invalid-case-payload");
        }
    }

    internal static string[] References(string[]? values)
    {
        if (values is null) return [];
        if (values.Length > 50) throw Invalid("too-many-evidence-references");
        return values.Select(value => RequireIdentity(value, "evidence-reference"))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    internal static OperatorCaseException Invalid(string code) => new(400, code);
    internal static OperatorCaseException Conflict(string code) => new(409, code);

    internal sealed record Envelope(string? IdempotencyKey);
    internal sealed record Create(int SchemaVersion, string? Family, string? Occurrence, string? SubjectGeneration,
        string? Provenance, Snapshot? Snapshot, string? SourceLabel);
    internal sealed record Snapshot(DateTimeOffset? CutoffUtc, JsonElement Facts, string[]? EvidenceRefs);
    internal sealed record Append(int? ExpectedRevision, string? Kind, int? SupersedesRevision, JsonElement Detail);
    internal sealed record Advice(string? Decision, string? Operation, JsonElement Arguments, string? ReceivingOwner,
        string[]? EvidenceRefs);
    internal sealed record ActualAction(string? Disposition, string? ActorKind, string? Actor, DateTimeOffset? OccurredAtUtc,
        string? Operation, JsonElement Arguments, string? ReceivingOwner, int? AdviceRevision,
        string[]? ReceiptRefs, string? Attestation);
    internal sealed record Outcome(int? ActionRevision, string? Assessment, string? Summary, DateTimeOffset? ObservedAtUtc,
        string[]? EvidenceRefs);
    internal sealed record Annotation(int? TargetRevision, string? Text);
    internal sealed record Hold(bool? Active, string? Reason);
}

public sealed class OperatorCaseException(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
