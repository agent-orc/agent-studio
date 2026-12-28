namespace AgentStudio.Tasks;

public sealed record AcceptancePendingClaim(DateTime QueuedAtUtc, string Mode);

public sealed record AcceptanceEvidenceRequest(string Kind, string Owner, string Request, string? WaitFor = null);

/// <summary>A current completion preview, bound to the observed delivery and claim state.</summary>
public sealed record AcceptanceCandidate(
    string JobId,
    string TaskKey,
    string ProjectName,
    string Lane,
    string? OpportunityId,
    string Status,
    string Disposition,
    string Reason,
    string RailOwner,
    string? RunAttemptId,
    string? ReviewAttemptId,
    string? BriefVersion,
    string? ResultSha,
    string? ResultRef,
    string? ContainingPublication,
    TaskIntegrationVerification? Verification,
    AcceptancePendingClaim? PendingClaim,
    DateTime ObservedAtUtc,
    DateTime? ObservedCutoffUtc,
    AcceptanceEvidenceRequest? EvidenceRequest)
{
    public string? HandoffStatus { get; init; }
    public string? ResultDigest { get; init; }
    /// <summary>
    /// The readiness class of the completion checks alone. <see cref="Disposition"/> also
    /// counts the park of the card, which every Human Review card has.
    /// </summary>
    public string? CompletionReadiness { get; init; }

    internal string? EvidenceFingerprint { get; init; }

    internal string? MatchingOpportunityId(AcceptanceCandidate? observation)
        => EvidenceFingerprint is { } fingerprint
            && observation?.OpportunityId is { } id
            && id.EndsWith($".{fingerprint}", StringComparison.Ordinal) ? id : null;

    internal AcceptanceCandidate Revalidate(string? expected, AcceptanceCandidate? observation)
    {
        var id = MatchingOpportunityId(observation);
        return this with
        {
            OpportunityId = id,
            HandoffStatus = string.IsNullOrWhiteSpace(expected) ? null : Status switch
            {
                "missed" or "unavailable" or "completed" => Status,
                "available" or "waiting" when id == expected => "current",
                _ => "superseded",
            },
        };
    }
}

public sealed record AcceptanceCandidateReport(IReadOnlyList<AcceptanceCandidate> Items);
