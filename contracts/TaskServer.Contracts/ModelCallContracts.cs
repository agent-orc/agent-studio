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

public sealed record HistoricalModelCallAck(int Inserted, int Revised, int Replayed, int Aliased);

public sealed record ModelCallTotals(
    long Calls, long Tokens, long Waits, long StatusChecks,
    long FreshInput, long CachedInput, long Output,
    long PricedCalls, long UnpricedTokens, long MissingUsage, decimal? ListUsd, long UnclassifiedInput = 0, long? WorkCalls = null);

public sealed record ModelCallGroup(string Key, ModelCallTotals Totals);
public sealed record ModelCallRow(
    string Id, int Ordinal, long HappenedAtMs, string Kind, long? Tokens, string PriceStatus, long? KnownTokens = null);
public sealed record ModelCallWindow(
    ModelCallTotals Totals, IReadOnlyList<ModelCallGroup> Groups, ModelCallTotals? Other,
    IReadOnlyList<ModelCallRow> Responses, string? NextCursor,
    ModelCallWaitCounts? WaitCounts = null);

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
    string ProviderPointsStatus = "unknown", string? PricingCatalogRevision = null);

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
    long Fence, long StartedAtMs, string? CliVersion, string? CgroupRef);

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
    string SessionRef, string ClassificationReason);

public sealed record CodexCaptureCoverage(
    string HostId, string RunnerId, string RunId, string StreamId, long StartedAtMs, long LastReceivedAtMs,
    long ThroughSequence, long Quarantined, CodexCaptureProgress Progress);
