namespace AgentStudio.Shared;

/// <summary>
/// Read-time concept-delivery projection. The visible path is the primary
/// <c>task.json.dossier</c> association shared with the board and Dossier cards.
/// </summary>
public sealed record ConceptDossierSummary
{
    public string? RepoRelativePath { get; init; }
    public string? ReferenceSource { get; init; }
    public bool NoDossierNeeded { get; init; }
    public string? NoDossierReason { get; init; }
    public DateTime? DeclaredAt { get; init; }

    /// <summary>
    /// Task-relative page attached to the card when the concept was a small
    /// story (<c>results/...html</c>); shown on the card detail.
    /// </summary>
    public string? AttachedPage { get; init; }
    public bool ContractSatisfied =>
        !string.IsNullOrWhiteSpace(RepoRelativePath) || NoDossierNeeded;
}

/// <summary>Operator correction for a concept card's dossier contract.</summary>
public sealed record SetConceptDossierRequest
{
    public string? Path { get; init; }
    public bool NoDossierNeeded { get; init; }
    public string? Reason { get; init; }
}

/// <summary>
/// The marker of a delivered concept card that waits in Human review for its
/// concept review (AGT-5018, owner decision E3). Open decisions, a NeedsInput
/// report and a concept review with gaps all end here, never in Escalated.
/// <see cref="Question"/> is the sight-review question; a review with gaps names
/// its findings there. <see cref="Since"/> is when the wait started, when known.
/// </summary>
public sealed record ConceptReviewMarker(string? Question, DateTime? Since);
