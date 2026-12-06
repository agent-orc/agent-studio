namespace AgentStudio.Shared;

/// <summary>
/// AGT-4743: an operator's request that the Owner archive a card whose
/// delivery is not in the integration branch. Archiving such a card discards
/// work, so the operator cannot do it; the Owner confirms it on the card.
/// Persisted on <c>task.json</c> as <c>archiveRequest</c>. A request older
/// than the card's current lane entry is stale and not shown.
/// </summary>
public sealed record TaskArchiveRequest
{
    /// <summary>The operator principal that asked, as its timeline actor.</summary>
    public string RequestedBy { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public DateTime RequestedAt { get; init; }
    /// <summary>The integration status that made the archive need the Owner.</summary>
    public string? IntegrationStatus { get; init; }
}
