using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallBackfillBatch(IReadOnlyList<ModelCallBackfillFact> Facts);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallBackfillFact(
    string Source, string SourceKey, long AtMs, string? Model, string? PartitionKey,
    string Evidence, string Unit, long? Fresh, long? Cached, long? CacheWrite, long? Output, long? ReportedTotal = null);

public sealed record ModelCallBackfillAck(int Inserted, int Replayed, int Expired);

public sealed record ModelCallAuditSource(
    string Source, long Facts, long? FirstMs, long? LastMs, long Unlinked, long UnknownModel, long Incomplete,
    long? Fresh, long? Cached, long? CacheWrite, long? Output, long? ReportedTotal, long ObservedUtcDays);

public sealed record ModelCallAuditPartition(
    string Comparison, long Partitions, long? ResidualFresh, long? ResidualCached, long? ResidualCacheWrite, long? ResidualOutput);

public sealed record ModelCallPriceGap(string? Model, string Status, long Responses, long KnownTokens, decimal? ListUsd);

public sealed record ModelCallBackfillAudit(
    long FromMs, long UntilMs, long SealedBeforeMs, IReadOnlyList<ModelCallAuditSource> Sources,
    IReadOnlyList<ModelCallAuditPartition> Partitions, IReadOnlyList<ModelCallPriceGap> PriceGaps);

public sealed record ModelCallRollupBucket(
    long DayMs, string CardClass, string HostRole, string Model, string Level, string Step, string Cause, string Kind, string Coverage);

public sealed record ModelCallRollupTotals(
    long Responses, long KnownTokens, long MissingUsage, long PricedResponses, long UnpricedTokens, decimal? ListUsd);

public sealed record ModelCallDailyRollup(ModelCallRollupBucket Bucket, ModelCallRollupTotals Totals);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ModelCallRollupPriceRepair(
    ModelCallRollupBucket Bucket, string RepairId, string CatalogRevision,
    long ExpectedPricedResponses, long ExpectedUnpricedTokens, long ExpectedUsdNanos,
    long PricedResponses, long UnpricedTokens, long UsdNanos);

public sealed record ModelCallRollupPriceAudit(
    long DayMs, string RepairId, string BucketHash, string CatalogRevision,
    long PreviousPricedResponses, long PreviousUnpricedTokens, long PreviousUsdNanos,
    long PricedResponses, long UnpricedTokens, long UsdNanos);

public sealed record ModelCallArchive(long? FoldedBeforeMs, IReadOnlyList<ModelCallDailyRollup> Buckets,
    IReadOnlyList<ModelCallRollupPriceAudit> PriceRepairs, IReadOnlyList<ModelCallDailyCoverage> Coverage);

public sealed record ModelCallDailyCoverage(string Family, string Granularity, long Facts);

public sealed record ModelCallProjectErasure(long BeforeMs);
