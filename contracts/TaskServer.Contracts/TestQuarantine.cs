namespace AgentStudio.TaskServer.Contracts;

/// <summary>RT-4 server entry. Repository-file entries are projected as owner report-only entries.</summary>
public record ProjectTestQuarantine(
    string Id, string Test, string Card, DateOnly ExpiresOn, DateOnly? ResolvedOn, string? Reason,
    string Kind, string StartedBy, DateTimeOffset StartedAtUtc, DateTimeOffset ExpiresAtUtc,
    string IncidentFingerprint, IReadOnlyList<string> EvidenceRunIds, IReadOnlyList<string> CoveringFolders,
    int Renewals = 0, string? LiftedBy = null, IReadOnlyList<string>? LiftEvidence = null,
    DateTimeOffset? LiftedAtUtc = null, string Source = "store")
{
    /// <summary>
    /// Why the actor lifted the entry. It is left out while empty, because review plans and gate
    /// requests copy and digest active quarantines.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LiftReason { get; init; }
    public string? SuiteId { get; init; }
    public string? TestFile { get; init; }
    public IReadOnlyList<string> SuiteAreas { get; init; } = [];
    public IReadOnlyList<string> ConfirmedSuspectPaths { get; init; } = [];
    public string? AttributedRevertCardId { get; init; }
    public IReadOnlyList<string> OwnerExemptCardIds { get; init; } = [];
}

/// <summary>One immutable incident decision with the TeamMemberLogEntryV1 decision fields.</summary>
public sealed record PostMergeIncidentLogEntry(
    string DecisionId, string Rule, string Revision, string FactsDigest, string Class, double? Confidence,
    IReadOnlyList<string> Actions, IReadOnlyList<string> HeldCards, string LiftCondition, string Reason,
    string RunId, string Sha, string Test, string IncidentFingerprint, string Principal, DateTimeOffset AtUtc);

public sealed record TestQuarantineAudit(string Id, string QuarantineId, string Operation, string Actor,
    DateTimeOffset AtUtc, ProjectTestQuarantine? Before, ProjectTestQuarantine After);

/// <summary>
/// RT-5 hold facts, shared with integration and the future dispatcher pick gate.
/// <see cref="SuiteAreas"/> stays on the wire for older readers and is empty since AGT-5392.
/// </summary>
public sealed record TestQuarantineHoldFact(string QuarantineId, string Test, string RepairCardId,
    IReadOnlyList<string> CoveringFolders, IReadOnlyList<string> Files, IReadOnlyList<string> SuiteAreas,
    DateTimeOffset ExpiresAtUtc, string? AttributedRevertCardId, IReadOnlyList<string> OwnerExemptCardIds)
{
    /// <summary>The test has no clear area; the hold covers only its file, its folder and confirmed suspects.</summary>
    public bool FallbackScope { get; init; }
    /// <summary>
    /// AGT-5683: which develop check the hold waits for. It is no field of the quarantine, because review
    /// plans and gate requests copy quarantines and a changing text would change their digest.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AwaitedCheck { get; init; }
}
