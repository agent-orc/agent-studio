using System.Text.Json.Serialization;
using AgentStudio.Cli;

namespace AgentStudio.Operator;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record QuotaWindowIdentity(string Provider, string? SubscriptionKey, string Window, DateTimeOffset ResetAt);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record QuotaChangeInput(Guid RequestId, string Field, QuotaWindowIdentity Window, int? Points,
    DateTimeOffset? UseBy, DateTimeOffset Deadline, string Reason, int? PlannedStarts);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record QuotaRestoreInput(Guid RequestId, string Reason);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record QuotaChangeAcknowledgement(string ApprovalDigest);

internal sealed record QuotaSetting(int? Points, QuotaPace? Pace = null);

internal sealed record QuotaChangeEffect(int ReservePoints, int CapPercent, int RegularWorkCapPercent, QuotaPace Pace,
    double? AllowedPercent, bool StrictCapReached, bool RegularWorkCapReached,
    bool? PaceWouldHold, DateTime? PaceReleaseAt, DateTime? AssumedWindowStart);

internal sealed record QuotaWindowEvidence(DateTime ObservedAt, string? Source, double UsedPercent, DateTime? ObservedWindowStart);

internal sealed record QuotaRestoreCondition(DateTimeOffset DueAt, DateTimeOffset BeforeReset, string Authority);

internal sealed record QuotaChangePlan(Guid Id, Guid? Restores, string Field, string Scope, QuotaWindowIdentity Window,
    DateTimeOffset Deadline, string Reason, string RequestedBy, long PolicyRevision, QuotaSetting Baseline,
    QuotaSetting Requested, QuotaWindowEvidence Evidence, QuotaChangeEffect Before, QuotaChangeEffect After,
    int? PlannedStarts, DateTimeOffset ExpiresAt, QuotaRestoreCondition? RestoreCondition);

internal sealed record QuotaChangeApplied(string AcknowledgedBy, DateTimeOffset At, long PolicyRevision);
internal sealed record QuotaChangeRefusal(string Reason, DateTimeOffset At);
internal sealed record QuotaChangeRecord(QuotaChangePlan Plan, string ApprovalDigest, QuotaChangeApplied? Applied = null,
    QuotaChangeRefusal? Refusal = null);
internal sealed record QuotaRestoreRequest(string Name, Guid ChangeId, string RequiredAuthority, string Reason,
    DateTimeOffset DueAt, DateTimeOffset BeforeReset);

internal sealed record QuotaChangeReceipt(QuotaChangeRecord Request, int? PlannedStarts, int? ObservedStarts,
    DateTimeOffset? ObservedThrough, QuotaRestoreRequest? RestoreRequest, Guid? RestoredBy);

internal interface IQuotaChangePolicyStore
{
    ModelSelectionPolicy Get();

    T Transact<T>(Func<ModelSelectionPolicy, (ModelSelectionPolicy? Update, T Result)> change);
}

internal interface IQuotaChangeEvidence
{
    T WithReport<T>(Func<QuotaReport, T> action);
}
