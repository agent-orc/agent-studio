namespace AgentStudio.Shared;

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
    /// <summary>The call did not start within <c>BriefCheckGate.HoldLimit</c>.</summary>
    public const string NotStarted = "not-started";
}

/// <summary>One finding: the checklist item it violates, the quoted text and a proposed change.</summary>
public sealed record BriefCheckFinding(string Item, string Quote, string Proposal)
{
    public string? Reason { get; init; }
    public IReadOnlyList<string>? Sources { get; init; }
    public string? TeamMemberInstanceId { get; init; }
}

/// <summary>
/// The brief check state of one card, stored as <c>briefCheck</c> in
/// <c>task.json</c>. <see cref="Hash"/> names the summary and brief the status
/// belongs to; a later entry into Ready with the same hash makes no new call.
/// </summary>
public sealed record BriefCheckRecord
{
    public string Status { get; init; } = BriefCheckStatuses.Pending;
    public string Hash { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
    /// <summary>Last status change; the pickup hold expires <c>BriefCheckGate.HoldLimit</c> after it.</summary>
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
    public string? ActorAction { get; init; }
    public string? ActorReason { get; init; }
    public DateTime? ActorAt { get; init; }
}
