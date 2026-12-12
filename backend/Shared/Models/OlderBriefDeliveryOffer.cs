namespace AgentStudio.Shared;

/// <summary>A settled remote result retained for an explicit decision after the card brief changed.</summary>
public sealed record OlderBriefDeliveryOffer(
    string AttemptId,
    string BriefVersion,
    string CurrentBriefVersion,
    string? ResultSha,
    string? ResultRef,
    string? SalvageBranch,
    string? SalvageCommitSha,
    DateTime OfferedAtUtc,
    string Status = "pending",
    DateTime? DecidedAtUtc = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PendingChoice { get; init; }
}
