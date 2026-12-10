using System.Text.Json.Serialization;

namespace AgentStudio.Shared;

public sealed record RemoteClaimFailureState(
    [property: JsonPropertyName("attempts")] int Attempts,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("lastFailureAtUtc")] DateTime LastFailureAtUtc,
    [property: JsonPropertyName("fingerprint")] string? Fingerprint = null,
    [property: JsonPropertyName("cause")] string? Cause = null,
    [property: JsonPropertyName("host")] string? Host = null,
    [property: JsonPropertyName("budgetExhausted")] bool? BudgetExhausted = null);
