using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HistoricalModelCallBatch(string Fingerprint, IReadOnlyList<HistoricalModelCall> Calls);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record HistoricalModelCall(
    string Card, int Run, int Ordinal, long HappenedAtMs, int Revision,
    string Kind, string? Model, string? ReasoningLevel,
    long? PromptTokens, long? CachedInput, long? Output, long? Reasoning,
    string? ResponseAlias = null, string? ServiceTier = null,
    ModelCallWaitEvidence? WaitEvidence = null, ModelCallPricingFacts? PricingFacts = null);

/// <summary>Source-reported evidence for a single response.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallPricingFacts(
    long? RequestStartedAtMs = null, ModelCallCacheWrite? CacheWrite = null, ModelCallProviderPoints? ProviderPoints = null);

/// <summary>Cache writes within the inclusive prompt. A subset is included in the uncached input counter.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallCacheWrite(long Tokens, string? Policy, string? Semantics);

/// <summary>Provider-reported points attributable to this response, in the provider's native unit.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallProviderPoints(decimal Amount, string Unit);

/// <summary>Exact producer evidence for a response that only read status or logs.
/// The step digest includes the observed job and step identity.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallWaitEvidence(string Operation, string ObservedStepDigest, string EvidenceRevisionDigest);

public sealed record HistoricalModelCallAck(int Inserted, int Revised, int Replayed, int Aliased, int Expired = 0);

public sealed record ModelCallTotals(
    long Calls, long Tokens, long Waits, long StatusChecks,
    long FreshInput, long CachedInput, long Output,
    long PricedCalls, long UnpricedTokens, long MissingUsage, decimal? ListUsd, long UnclassifiedInput = 0, long? WorkCalls = null)
{
    public static ModelCallTotals Add(ModelCallTotals a, ModelCallTotals b) =>
        new(a.Calls + b.Calls, a.Tokens + b.Tokens, a.Waits + b.Waits, a.StatusChecks + b.StatusChecks,
            a.FreshInput + b.FreshInput, a.CachedInput + b.CachedInput, a.Output + b.Output,
            a.PricedCalls + b.PricedCalls, a.UnpricedTokens + b.UnpricedTokens, a.MissingUsage + b.MissingUsage,
            a.ListUsd is null && b.ListUsd is null ? null : (a.ListUsd ?? 0) + (b.ListUsd ?? 0),
            a.UnclassifiedInput + b.UnclassifiedInput, (a.WorkCalls ?? 0) + (b.WorkCalls ?? 0));
}

public sealed record ModelCallGroup(string Key, ModelCallTotals Totals, string? Label = null);
public sealed record ModelCallRow(
    string Id, int Ordinal, long HappenedAtMs, string Kind, long? Tokens, string PriceStatus, long? KnownTokens = null,
    int? UsageRevision = null, int? PriceRevision = null, decimal? ListUsd = null);
public sealed record ModelCallWindow(
    ModelCallTotals Totals, IReadOnlyList<ModelCallGroup> Groups, ModelCallTotals? Other,
    IReadOnlyList<ModelCallRow> Responses, string? NextCursor,
    ModelCallWaitCounts? WaitCounts = null, ModelCallOneShotCoverage? OneShotCoverage = null,
    ModelCallExplorerCoverage? Explorer = null);

public sealed record ModelCallOneShotCoverage(long TurnReceipts, long UsageGaps, long SessionReceipts = 0);

public sealed record ModelCallWaitCounts(long ClassifiedWaits, long RepeatedWaits, IReadOnlyList<string> Evidence);

public sealed record ModelCallDetail(
    string Id, string Card, string TaskId, int Run, int Ordinal, long HappenedAtMs,
    string TimestampBasis, string UsageBasis, string LinkBasis, string Kind, string? Classifier,
    string? Model, string? ReasoningLevel, string? ServiceTier,
    long? PromptTokens, long? FreshInput, long? CachedInput, long? Output, long? Reasoning,
    string PriceStatus, decimal? ListUsd, ModelCallPriceEvidence? Price,
    bool HasResponseAlias, int UsageRevision, string Fingerprint, string? SourceCardUrl,
    ModelCallWaitEvidence? WaitEvidence = null, CodexCallSource? LiveSource = null,
    ModelCallPricingFacts? PricingFacts = null, int PriceRevision = 1,
    string ProviderPointsStatus = "unknown", string? PricingCatalogRevision = null, OneShotCallSource? OneShotSource = null);

public sealed record ModelCallPriceEvidence(
    string CatalogRevision, string DateBasis, string Currency, DateTime ValidFrom, string? Source,
    decimal InputPerMillion, decimal CacheReadPerMillion, decimal OutputPerMillion,
    decimal InputUsd, decimal CacheReadUsd, decimal OutputUsd,
    DateTime? ValidTo = null, string? ValidFromBasis = null, long? PromptTierMinTokens = null,
    string? ServiceTier = null, string? CacheWritePolicy = null, long? PromptTokens = null,
    long? PricedAtMs = null, decimal? CacheWritePerMillion = null, decimal? CacheWriteUsd = null,
    decimal? PreciseTotalUsd = null, string? PromptSizeBasis = null, string? EvidenceUrl = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallPriceRepair(int UsageRevision, int ExpectedPriceRevision);

public sealed record ModelCallPriceRepairAck(int UsageRevision, int PriceRevision, bool Revised);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CodexCallLaunch(
    string StreamId, string ProjectId, string RunId, string LeaseId, string InstanceId, string HostId,
    long Fence, long StartedAtMs, string? CliVersion, string? CgroupRef,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReviewStepId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ConflictResolution = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TechnicalRetry = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReviewDeliverySha = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CodexCallEvent(
    long Sequence, string EventKey, string? ResponseAlias, string SessionRef, long HappenedAtMs,
    string Kind, string ClassificationReason, string? Model, string? ReasoningLevel,
    long? PromptTokens, long? CachedInput, long? Output, long? Reasoning,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ServiceTier = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ModelCallPricingFacts? PricingFacts = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CodexCaptureProgress(
    long ObservedAtMs, long? LastSourceAtMs, long RejectedFrames, long? GapFromMs, long? GapUntilMs,
    string State);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CodexCallBatch(
    int Version, CodexCallLaunch Launch, IReadOnlyList<CodexCallEvent> Events, CodexCaptureProgress Progress)
{
    public const int CurrentVersion = 1;
    public const int MaxEvents = 200;
}

public sealed record CodexCallAck(
    string StreamId, long ThroughSequence, long ObservedAtMs, int Inserted, int Duplicate, int Quarantined);

public sealed record CodexCallSource(
    string RunId, long Fence, string HostId, string RunnerId, string? CliVersion, string? CgroupRef,
    string SessionRef, string ClassificationReason, ModelCallProvenance? Provenance = null);

[JsonConverter(typeof(JsonStringEnumConverter<ModelCallCause>))]
public enum ModelCallCause
{
    Unknown, Initial, BlockingFinding, Concern, MergeConflict, OperatorInstruction, TechnicalRetry, DecisionMaking,
}

public sealed record ModelCallTrigger(
    ModelCallCause Cause, string? DecisionId = null, string? ReviewAttemptId = null,
    string? ReviewSubjectId = null, IReadOnlyList<string>? FindingIds = null,
    string? PrimaryFindingId = null, long? Round = null, string? DeliverySha = null,
    string? ParentRunId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Decider = null)
{
    // A sole linked finding owns the round. Multiple findings share it unless
    // the dispatch explicitly names a primary. An unknown ID stays unattributed.
    public string? ChargedFindingId => FindingIds switch
    {
        { Count: 1 } => FindingIds[0],
        { Count: > 1 } when FindingIds.Contains(PrimaryFindingId, StringComparer.Ordinal) => PrimaryFindingId,
        _ => null,
    };
    public bool SharedFindingCost => FindingIds is { Count: > 1 } && ChargedFindingId is null;
}

public sealed record ModelCallProvenance(
    ModelCallTrigger Trigger, string? StepId = null, string? Aspect = null,
    string? ReviewSubjectId = null, long? Round = null, int? ReviewAttemptNumber = null,
    string? DeliverySha = null, string? RetryOf = null,
    IReadOnlyList<string>? VerificationFindingIds = null, ModelCallTrigger? ParentTrigger = null,
    string? RetryReason = null, string? ReviewPackageId = null, string? MembershipDigest = null,
    ModelCallTrigger? CoTrigger = null);

public sealed record ReviewModelCallControl(
    string StepId, string Aspect, string Phase, string WorkspaceRole, DateTime? StartedAt, DateTime FinishedAt,
    string Kind, IReadOnlyList<ReviewModelUsageDto>? Usage, int? ExitCode,
    string? ReusedFromAttemptId = null);

public sealed record ReviewModelCallReconciliation(
    string StepId, long Responses, long CompleteResponses,
    long PromptTokens, long CachedInput, long Output, string Comparison);

public sealed record ReviewModelCallRecheck(string FindingId, string Disposition);

public sealed record ReviewModelCallDiscovery(string FindingId, string Aspect);

public sealed record ReviewModelCallSettlement(
    string AttemptId, string SubjectId, string TaskId, string ReportId, long Fence, string? DeliverySha,
    string? HostId, string Outcome, IReadOnlyList<ReviewModelCallControl> Controls,
    IReadOnlyList<ReviewModelCallRecheck> Rechecks, ReviewCostDto? SettlementCost,
    IReadOnlyList<string> ResponseIds, IReadOnlyList<ReviewModelCallReconciliation> Reconciliation,
    bool HasMoreResponses, ModelCallProvenance? Provenance = null,
    IReadOnlyList<ReviewModelCallDiscovery>? Discoveries = null);

public sealed record CodexCaptureCoverage(
    string HostId, string RunnerId, string RunId, string StreamId, long StartedAtMs, long LastReceivedAtMs,
    long ThroughSequence, long Quarantined, CodexCaptureProgress Progress);
