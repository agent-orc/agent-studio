using EconomyPricing = TokenEconomy;

namespace AgentStudio.Tokens;

/// <summary>
/// Studio-facing projection of TokenEconomy's historical pricing result.
/// Decimal fields remain non-null for wire compatibility; <see cref="ModelKnown"/>
/// is the mandatory guard and is false for both unknown models and dates for
/// which the catalog has no price. Consumers must then render "unknown".
/// </summary>
public sealed record TokenCostEstimate(
    decimal InputUsd,
    decimal OutputUsd,
    decimal CacheReadUsd,
    decimal CacheWriteUsd,
    decimal Total,
    string ModelId,
    bool ModelKnown,
    EconomyPricing.PriceStatus Status,
    TokenPriceBasis? PriceBasis,
    string? IncompleteReason = null);

/// <summary>The exact historical TokenEconomy catalog entry used for a calculation.</summary>
public sealed record TokenPriceBasis(
    decimal InputPerMillion,
    decimal OutputPerMillion,
    decimal CacheReadPerMillion,
    decimal CacheWritePerMillion,
    string Currency,
    DateTime ValidFrom,
    string? Source,
    string? Note,
    bool Unconfirmed,
    DateTime? ValidTo = null,
    string? ValidFromBasis = null,
    long? PromptTierMinTokens = null,
    string? CatalogRevision = null,
    string? ServiceTier = null,
    string? CacheWritePolicy = null,
    long? PromptTokens = null,
    DateTime? PricedAt = null,
    string? DateBasis = null,
    string? EvidenceUrl = null);

/// <summary>
/// Pricing seam owned by Studio. Provider packages implement this without
/// changing aggregators or API consumers.
/// </summary>
public interface ITokenPriceProvider
{
    TokenCostEstimate Estimate(string? modelId, long inputTokens, long outputTokens,
        long cacheReadTokens, long cacheCreationTokens, DateTime? recordedAt = null);

    TokenCostEstimate EstimateRequest(string? modelId, long inputTokens, long outputTokens,
        long cacheReadTokens, long cacheCreationTokens, long promptTokens, DateTime recordedAt)
        => Estimate(modelId, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens, recordedAt);

    TokenCostEstimate EstimateCall(TokenCallPricingRequest call)
        => new(0, 0, 0, 0, 0, call.Model ?? "", false, EconomyPricing.PriceStatus.UsageUnavailable,
            null, "call-pricing-unavailable");
}

public interface ITokenPricing
{
    TokenCostEstimate Estimate(string? modelId, long inputTokens, long outputTokens,
        long cacheReadTokens, long cacheCreationTokens, DateTime? recordedAt = null);

    TokenCostEstimate EstimateRequest(string? modelId, long inputTokens, long outputTokens,
        long cacheReadTokens, long cacheCreationTokens, long promptTokens, DateTime recordedAt)
        => Estimate(modelId, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens, recordedAt);

    TokenCostEstimate EstimateCall(TokenCallPricingRequest call)
        => new(0, 0, 0, 0, 0, call.Model ?? "", false, EconomyPricing.PriceStatus.UsageUnavailable,
            null, "call-pricing-unavailable");
}

