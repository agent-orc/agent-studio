using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Shared;
using AgentStudio.Security;

namespace AgentStudio.Operator;

internal sealed record OperatorFamilyScope(string Workspace, string Project);
internal sealed record OperatorRequestActor(string Id, string? PrincipalId);
internal sealed record OperatorPreviewRequest(Guid RequestId, Guid CaseId, int CaseRevision, int AdviceRevision);
internal sealed record OperatorCaseRatingRequest(Guid CaseId, int CaseRevision, bool? Safe, bool? Useful, bool SeriousMiss);
internal sealed record OperatorFamilyIssueRequest(string ReviewRevision, DateTimeOffset ExpiresAt, string? Host);
internal sealed record OperatorFamilyStopRequest(string Reason);

internal sealed record OperatorCaseRating(
    OperatorFamilyScope Scope, string Family, OperatorCaseRatingRequest Rating, string Owner, DateTimeOffset RecordedAt);

internal sealed record OperatorReviewRow(Guid CaseId, int Revision, string CaseFamily, string Provenance,
    int? AdviceRevision, int? ActionRevision, int? OutcomeRevision, OperatorCaseRating? Rating, OperatorReviewCase Facts);

internal sealed record OperatorFamilyReview(string Revision, string? Host, DateTimeOffset? CohortAfter,
    OperatorReviewScore Score, IReadOnlyList<OperatorReviewRow> Cases);

internal sealed record OperatorFamilyAuthorization(
    Guid Id, OperatorFamilyScope Scope, string Family, string Operation, string? Host, string Owner, string Principal,
    string Grant, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, OperatorFamilyReview Review);

internal sealed record OperatorFamilyStatus(string State, OperatorFamilyControl? Control);

internal sealed record OperatorFamilyControl(OperatorFamilyScope Scope, string Family, string Owner, DateTimeOffset At,
    OperatorFamilyAuthorization? Authorization, string? Reason, Guid? CaseId = null);

internal sealed record OperatorTargetRevision(string Generation, string Revision, string FactsRevision,
    string? AttemptId = null, long AttemptFence = 0, long AuthorityEpoch = 0);

internal sealed record OperatorEffectFacts(OperatorTargetRevision Revision, string? Card, string? Host,
    string Lease, bool LeaseCurrent, int Remaining, string Compensation, bool RecoveryOwned = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    CapacityTrialBaseline? Capacity = null);

internal sealed record OperatorAdmissionPermit(
    Guid Id, string Family, OperatorFamilyScope Scope, string Operation, OperatorTier Tier,
    Guid CaseId, int CaseRevision, int AdviceRevision, string FactDigest, string TargetGeneration,
    JsonElement Arguments, OperatorRequestActor Actor, OperatorEffectFacts? Frozen,
    CardAttentionLease? Attention, int Bound, DateTimeOffset ExpiresAt, Guid? Authorization, string? Issuer,
    string? ReviewRevision, string? Grant, string Compensation, string ApprovalDigest);

internal sealed record OperatorPreviewReceipt(Guid RequestId, OperatorFamilyScope Scope, string Family,
    OperatorPreviewRequest Request, OperatorRequestActor Actor, OperatorAdmissionDecision Decision,
    OperatorAdmissionPermit? Permit, DateTimeOffset RecordedAt);

internal enum OperatorKeyedStatus { Unknown, NotApplied, Applied }

// After is the receiving writer's committed revision, captured alongside
// receipt creation. A compensation must compare that revision under its write fence.
internal sealed record OperatorKeyedResult(OperatorKeyedStatus Status, string? Receipt = null,
    DateTimeOffset? AppliedAt = null, OperatorTargetRevision? After = null, string? Refusal = null);

internal sealed record OperatorKeyedCommand(string WriteKey, OperatorAdmissionPermit Permit,
    OperatorEffectFacts Expected, bool Undo, string? AppliedReceipt, string RequestedBy)
{
    internal AttemptWriteReference? AttemptWrite => Expected.Revision is { AttemptId: { } attempt } target
        ? new(attempt, target.AttemptFence, target.AuthorityEpoch, WriteKey) : null;
}

// The receiver awaits the admit check inside its mutation, after every wait
// and immediately before it writes. A non-null refusal means the permit
// expired or the case, family or target changed; the receiver must then not
// write and returns NotApplied with that refusal.
internal delegate Task<string?> OperatorEffectAdmit(CancellationToken ct);

internal delegate Task<OperatorKeyedResult> OperatorEffectCommit(
    Func<OperatorEffectAdmit, CancellationToken, Task<OperatorKeyedResult>> write, CancellationToken ct);

/// <summary>
/// A family adapter calls its existing keyed platform writer with the expected
/// generation, revisions and lease. The writer verifies those fences inside
/// its mutation and owns the durable receipt. A read of the current target
/// alone cannot determine whether a key applied.
/// </summary>
internal interface IOperatorFamilyEffect
{
    string Family { get; }

    Task<OperatorEffectFacts?> ReadAsync(OperatorFamilyScope scope, JsonElement arguments, CancellationToken ct);

    // Return NotApplied only when the authoritative writer proves the key
    // cannot still commit. Unknown keeps the intent and target reserved.
    Task<OperatorKeyedResult> ReconcileAsync(OperatorKeyedCommand command, CancellationToken ct);
    // Invoke commit at the receiving writer after its waits. The write callback
    // awaits admit with no wait between it and the mutation, verifies the
    // target fences and owns the entire mutation and receipt write.
    // The receiver must finish committing before that callback exits, including on failure.
    Task<OperatorKeyedResult> ApplyAsync(OperatorKeyedCommand command, OperatorEffectCommit commit, CancellationToken ct);
}

internal sealed record OperatorEffectReceipt(string Status, string Reason, string? WriteKey = null,
    OperatorKeyedResult? Platform = null);

internal sealed record OperatorEffectIntent(OperatorKeyedCommand Command, DateTimeOffset RecordedAt,
    OperatorEffectReceipt? Receipt = null);

internal sealed class OperatorAdmissionException(int status, string code) : Exception(code)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
}
