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

    internal AcceptanceCandidate Revalidate(string? expected)
        => string.IsNullOrWhiteSpace(expected) ? this : this with
        {
            HandoffStatus = Status switch
            {
                "missed" or "unavailable" or "completed" => Status,
                "available" when OpportunityId == expected => "current",
                _ => "superseded",
            },
        };
}

public sealed record AcceptanceCandidateReport(IReadOnlyList<AcceptanceCandidate> Items);
