using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>
/// Pure rules of the brief check that every pickup path shares: which card it
/// holds, the brief hash, and which cards are exempt.
/// </summary>
public static class BriefCheckGate
{
    public const string Field = "briefCheck";

    /// <summary>The longest a model call may take before the card runs without a verdict.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The longest a record holds a Ready card. A worker that stopped, or a call
    /// that never started, can therefore delay a card but never stop it.
    /// </summary>
    public static readonly TimeSpan HoldLimit = TimeSpan.FromMinutes(10);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>True when the brief check keeps this Ready card from being claimed.</summary>
    public static bool Holds(TaskInfo task, DateTime? nowUtc = null) =>
        string.Equals(task.State, TaskStates.Ready, StringComparison.Ordinal)
        && Holds(task.BriefCheck, nowUtc ?? DateTime.UtcNow);

    public static bool Holds(BriefCheckRecord? record, DateTime nowUtc) =>
        record is { Status: BriefCheckStatuses.Pending or BriefCheckStatuses.Running or BriefCheckStatuses.Findings }
        && nowUtc - record.UpdatedAt.ToUniversalTime() < HoldLimit;

    /// <summary>SHA-256 over the trimmed summary and the brief with LF line endings.</summary>
    public static string Hash(string? summary, string? brief)
    {
        var text = JsonSerializer.Serialize(new[]
        {
            TaskSummaryText.Normalize(summary) ?? "",
            (brief ?? "").ReplaceLineEndings("\n").Trim(),
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// Cards that the platform writes from its own templates, including
    /// integration conflict repairs, skip the check.
    /// </summary>
    public static bool IsExempt(string? creationSource)
    {
        var source = creationSource?.Trim();
        return source is not null
            && (CardBrief.SystemCreationSources.Contains(source)
                || source.StartsWith(IntegrationConflictOwnership.RepairSourcePrefix, StringComparison.Ordinal));
    }

    public static BriefCheckRecord? Read(JsonElement taskJson)
    {
        if (!taskJson.TryGetProperty(Field, out var element) || element.ValueKind != JsonValueKind.Object) return null;
        try { return element.Deserialize<BriefCheckRecord>(Json); }
        catch (JsonException) { return null; }
    }

    public static JsonElement ToJson(BriefCheckRecord record) => JsonSerializer.SerializeToElement(record, Json);
}
