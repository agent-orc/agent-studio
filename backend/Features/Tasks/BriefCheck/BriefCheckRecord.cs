using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>States of the brief check record on a card (AGT-4727).</summary>
public static class BriefCheckStatuses
{
    /// <summary>The card entered Ready and waits for the check; it is not claimable.</summary>
    public const string Pending = "pending";
    /// <summary>The model call runs; the card is not claimable.</summary>
    public const string Running = "running";
    public const string Pass = "pass";
    /// <summary>The check found problems; the card returns to Preparation.</summary>
    public const string Findings = "findings";
    /// <summary>The check failed or timed out; the card runs anyway (fail-open).</summary>
    public const string Unavailable = "unavailable";
    /// <summary>An owner or operator chose "run anyway" for this brief.</summary>
    public const string Released = "released";
    /// <summary>An owner or operator exempted this card from the check.</summary>
    public const string Skipped = "skipped";
}

/// <summary>Why a check produced no verdict. Recorded on the card and in <c>brief-check-unavailable</c>.</summary>
public static class BriefCheckUnavailableReasons
{
    public const string ModelError = "model-error";
    public const string UnparseableVerdict = "unparseable-verdict";
    public const string Timeout = "timeout";
    /// <summary>The host restarted while the call ran.</summary>
    public const string Interrupted = "interrupted";
    /// <summary>The call did not start within <see cref="BriefCheckGate.HoldLimit"/>.</summary>
    public const string NotStarted = "not-started";
}

/// <summary>One finding: the checklist item it violates, the quoted text and a proposed change.</summary>
public sealed record BriefCheckFinding(string Item, string Quote, string Proposal);

/// <summary>
/// The brief check state of one card, stored as <c>briefCheck</c> in
/// <c>task.json</c>. <see cref="Hash"/> names the summary and brief the status
/// belongs to; a later entry into Ready with the same hash makes no new call.
/// </summary>
public sealed record BriefCheckRecord
{
    public string Status { get; init; } = BriefCheckStatuses.Pending;
    public string Hash { get; init; } = "";
    /// <summary>Last status change; the pickup hold expires <see cref="BriefCheckGate.HoldLimit"/> after it.</summary>
    public DateTime UpdatedAt { get; init; }
    public DateTime? CheckedAt { get; init; }
    public IReadOnlyList<BriefCheckFinding> Findings { get; init; } = [];
    /// <summary>A <see cref="BriefCheckUnavailableReasons"/> value for an unavailable check.</summary>
    public string? Reason { get; init; }
    public string? Detail { get; init; }
    public string? CliType { get; init; }
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public string? GuideVersion { get; init; }
    public long? InputTokens { get; init; }
    public long? OutputTokens { get; init; }
    /// <summary>Estimated API-equivalent cost of the call; null when the model has no price.</summary>
    public decimal? CostUsd { get; init; }
    public long? DurationMs { get; init; }
    /// <summary>Who released or skipped the check.</summary>
    public string? Actor { get; init; }
    public string? ActorReason { get; init; }
    public DateTime? ActorAt { get; init; }
}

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
