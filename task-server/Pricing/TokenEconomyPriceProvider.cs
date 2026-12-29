using EconomyPricing = TokenEconomy;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tokens;

/// <summary>
/// Adapts the published TokenEconomy package to Studio's stable pricing
/// contract. Package-specific types and cost projection stay behind
/// <see cref="ITokenPriceProvider"/>.
/// </summary>
public sealed class TokenEconomyPriceProvider : ITokenPriceProvider, ITokenPricing
{
    // Declared before Source: static initializers run in textual order and
    // CreateCatalog reads these fields.
    // OpenAI API changelog: GPT-6 Sol released 22 September 2026, GPT-6.1 Sol 29 September 2026.
    private static readonly DateTime Gpt6SolRelease = new(2026, 9, 22, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Gpt61SolRelease = new(2026, 9, 29, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly StudioSolListingVerifiedOn = new(2026, 12, 1);

    private static readonly EconomyPricing.ModelPriceCatalog Published = EconomyPricing.ModelPriceCatalog.Default;
    private static readonly EconomyPricing.ModelPriceCatalog Source = CreateCatalog();
    private const string StudioSolNote = "Standard short-context API tariff (<=272K input), 30-minute cache writes. ";

    /// <summary>Codex credits per MTok are the list price times this rate.</summary>
    public const decimal CodexCreditsPerUsd = 25m;

    /// <summary>
    /// Largest request prompt the GPT-6 and GPT-6.1 Sol overrides price. Above it the
    /// provider bills the whole request at the long-context tariff, which the
    /// listings record only in their notes.
    /// </summary>
    public const long Gpt62ShortContextMaxPromptTokens = 272_000;

    /// <summary>Incomplete reason for a request above the limit of a Studio short-context listing.</summary>
    public const string UnsupportedLongContext = "unsupported-long-context";

    private static EconomyPricing.ModelPriceCatalog CreateCatalog()
    {
        // AGT-4660: keep short-context estimates for legacy Sol turn aggregates.
        // Calls with prompt evidence use the published dated tiers.
        var overrides = new[]
        {
            GptListing("gpt-6.1-sol", "GPT-6.1 Sol", Gpt61SolRelease, StudioSolListingVerifiedOn,
                2m, 0.10m, 2.50m, 10m,
                "Long context (>272K input): $4 input, $0.20 cached input, $5 cache write, $15 output per MTok."),
            GptListing("gpt-6-sol", "GPT-6 Sol", Gpt6SolRelease, StudioSolListingVerifiedOn,
                2m, 0.20m, 2.50m, 10m,
                "Long context (>272K input): $4 input, $0.40 cached input, $5 cache write, $15 output per MTok."),
        }
            .Select(listing => Published.Find(listing.ModelId) is { } replaced
                ? listing with { Aliases = replaced.Aliases }
                : listing)
            .ToArray();
        return new EconomyPricing.ModelPriceCatalog(Published.Listings
            .Where(listing => !IsStudioSol(listing.ModelId))
            .Select(WithStudioAliases)
            .Concat(overrides));
    }

    private static bool IsStudioSol(string model) => model is "gpt-6-sol" or "gpt-6.1-sol";

    // Historical receipts can use dotted Claude ids missing from published aliases.
    private static EconomyPricing.ModelListing WithStudioAliases(EconomyPricing.ModelListing listing)
    {
        var aliases = ExecutionModelIdentity.AliasesFor(listing.ModelId);
        if (aliases.Length == 0) return listing;
        return listing with
        {
            Aliases = [.. (listing.Aliases ?? []).Concat(aliases).Distinct(StringComparer.OrdinalIgnoreCase)],
        };
    }

    private static EconomyPricing.ModelListing GptListing(
        string modelId, string displayName, DateTime release, DateOnly verifiedOn,
        decimal input, decimal cacheRead, decimal cacheWrite, decimal output, string longContext)
        => new()
        {
            ModelId = modelId,
            DisplayName = displayName,
            Vendor = "openai",
            ReleaseDate = DateOnly.FromDateTime(release),
            ReleaseDateSource = "https://developers.openai.com/api/docs/changelog",
            History = [new EconomyPricing.ModelPrice
            {
                InputPerMTok = input, CacheReadPerMTok = cacheRead,
                OutputPerMTok = output, CacheWritePerMTok = cacheWrite,
                Currency = "USD", ValidFrom = release,
                Source = "https://developers.openai.com/api/docs/pricing",
                VerifiedOn = verifiedOn,
                Note = StudioSolNote + longContext,
            }],
        };

    public static IReadOnlyDictionary<string, EconomyPricing.ModelListing> Catalog { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, EconomyPricing.ModelListing>(
            Source.Listings.ToDictionary(x => x.ModelId, StringComparer.OrdinalIgnoreCase));

    public static string Version { get; } =
        $"TokenEconomy/{typeof(EconomyPricing.ModelPriceCatalog).Assembly.GetName().Version}+studio-call-v1-2026-12-01";

    public static EconomyPricing.ModelListing? FindListing(string modelId) => Source.Find(modelId);

    public TokenCostEstimate Estimate(
        string? modelId,
        long inputTokens,
        long outputTokens,
        long cacheReadTokens,
        long cacheCreationTokens,
        DateTime? recordedAt = null)
        => EstimateCore(modelId, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens, recordedAt, null);

    public TokenCostEstimate EstimateRequest(string? modelId, long inputTokens, long outputTokens,
        long cacheReadTokens, long cacheCreationTokens, long promptTokens, DateTime recordedAt)
        => EstimateCore(modelId, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens, recordedAt, promptTokens);

    public TokenCostEstimate EstimateCall(TokenCallPricingRequest call)
    {
        var key = call.Model?.Trim() ?? "";
        var at = (call.RequestStartedAt ?? call.RespondedAt).ToUniversalTime();
        var listing = Source.Find(key);
        TokenCostEstimate Gap(string reason, EconomyPricing.PriceStatus status = EconomyPricing.PriceStatus.UsageUnavailable)
            => new(0, 0, 0, 0, 0, key, false, status, null, reason);

        if (listing is null)
            return Gap("unknown-model", EconomyPricing.PriceStatus.UnknownModel);
        if (call.PromptTokens is not { } prompt || call.Output is not { } output)
            return Gap("incomplete-usage");
        if (call.CacheRead is not { } cached)
            return Gap("missing-cache-split");
        if (call.CacheWrite > 0 && call.CacheWriteSemantics is not ("disjoint" or "subset"))
            return Gap("unknown-cache-write-semantics");
        if (call.Input is not { } input || input < 0 || cached < 0 || output < 0 || call.CacheWrite < 0
            || cached > prompt || call.CacheWrite > prompt - cached || input != prompt - cached - call.CacheWrite)
            return Gap("invalid-usage");
        if (at > call.RespondedAt.ToUniversalTime())
            return Gap("invalid-request-time");
        // The published Sol tariffs carry the call-level prompt tiers.
        var catalog = IsStudioSol(listing.ModelId) ? Published : Source;
        var dated = catalog.ResolvePrice(key, at);
        if (dated.Price is not { } price)
            return Gap(dated.Status.ToString(), dated.Status);
        if (price.Unconfirmed)
            return Gap("unconfirmed-tariff");
        if (call.ServiceTier is null)
            return Gap("unknown-service-tier");
        if (call.ServiceTier != "standard")
            return Gap("unsupported-service-tier");

        var defaultPolicy = listing.Vendor switch
        {
            "anthropic" when price.CacheWritePerMTok.HasValue => "5m",
            "openai" when price.CacheWritePerMTok.HasValue => "30m",
            _ => null,
        };
        var retention = (call.CacheWrite > 0 ? call.CacheWritePolicy : null) switch
        {
            "1h" => EconomyPricing.CacheWriteRetention.OneHour,
            "12h" => EconomyPricing.CacheWriteRetention.TwelveHours,
            _ => EconomyPricing.CacheWriteRetention.Default,
        };
        if (call.CacheWrite > 0 && call.CacheWritePolicy is null)
            return Gap("unknown-cache-write-policy");
        if (call.CacheWrite > 0 && retention == EconomyPricing.CacheWriteRetention.Default
            && (defaultPolicy is null || call.CacheWritePolicy != defaultPolicy))
            return Gap("unsupported-cache-write-policy", EconomyPricing.PriceStatus.UnsupportedCacheRetention);

        var estimate = EstimateCore(key, input, output, cached, call.CacheWrite, at, prompt, retention, catalog);
        return estimate.PriceBasis is not { } basis ? estimate : estimate with
        {
            PriceBasis = basis with
            {
                ServiceTier = call.ServiceTier, CacheWritePolicy = call.CacheWritePolicy ?? defaultPolicy,
                PromptTokens = prompt, PricedAt = at,
                DateBasis = call.RequestStartedAt.HasValue ? "request-start" : "response-time-fallback",
            },
        };
    }

    private static TokenCostEstimate EstimateCore(string? modelId, long inputTokens, long outputTokens,
        long cacheReadTokens, long cacheCreationTokens, DateTime? recordedAt, long? promptTokens,
        EconomyPricing.CacheWriteRetention retention = EconomyPricing.CacheWriteRetention.Default,
        EconomyPricing.ModelPriceCatalog? catalog = null)
    {
        catalog ??= Source;
        var key = modelId?.Trim() ?? "";
        var atUtc = (recordedAt ?? DateTime.UtcNow).ToUniversalTime();
        var cost = catalog.ComputeCost(
            key,
            new EconomyPricing.TokenUsage(
                inputTokens,
                outputTokens,
                cacheReadTokens,
                cacheCreationTokens, PromptTokens: promptTokens, CacheWriteRetention: retention),
            atUtc);

        // A small aggregate establishes an upper bound for every constituent
        // request. Larger aggregates do not establish a prompt-size tariff.
        var promptUpperBound = Math.Max(0, inputTokens) + Math.Max(0, cacheReadTokens) + Math.Max(0, cacheCreationTokens);
        if (cost.Status == EconomyPricing.PriceStatus.AmbiguousPromptSize && cost.Price is { } datedPrice
            && datedPrice.PromptSizeTiers.All(tier => promptUpperBound < tier.MinPromptTokens))
            cost = catalog.ComputeCost(key, new EconomyPricing.TokenUsage(inputTokens, outputTokens,
                cacheReadTokens, cacheCreationTokens, PromptTokens: promptUpperBound), atUtc);

        // A request on a Studio short-context listing with known prompt size above the limit
        // belongs to the long-context tariff: never report the short-context
        // amount for it. Aggregates without request-size evidence keep the
        // standard short-context estimate that the price note describes.
        if (promptTokens > Gpt62ShortContextMaxPromptTokens && cost.HasPrice && ReferenceEquals(catalog, Source)
            && cost.ModelId is { } shortContextId && IsStudioSol(shortContextId))
            return new TokenCostEstimate(0m, 0m, 0m, 0m, 0m, shortContextId, ModelKnown: false,
                EconomyPricing.PriceStatus.NoPriceForDate,
                PriceBasis: null, IncompleteReason: UnsupportedLongContext);

        if (!cost.HasPrice || cost.Total is null || cost.Price is null)
        {
            return new TokenCostEstimate(
                0m,
                0m,
                0m,
                0m,
                0m,
                cost.ModelId ?? key,
                ModelKnown: false,
                cost.Status,
                PriceBasis: null);
        }

        var price = cost.Price;
        var tier = cost.AppliedPromptSizeTier;
        var inputRate = tier?.InputPerMTok ?? price.InputPerMTok;
        var outputRate = tier?.OutputPerMTok ?? price.OutputPerMTok;
        var cachedRate = tier?.CacheReadPerMTok ?? price.CacheReadPerMTok ?? inputRate;
        var note = price.Note;
        if (cost.ModelId is { } model && (IsStudioSol(model) || model is "gpt-6.2-sol" or "gpt-6.2-astra" or "gpt-6.3-astra"))
        {
            note += FormattableString.Invariant(
                $" Codex credits: {inputRate * CodexCreditsPerUsd:0.##} input, {cachedRate * CodexCreditsPerUsd:0.##} cached input, {outputRate * CodexCreditsPerUsd:0.##} output per MTok (list price x {CodexCreditsPerUsd:0}).");
        }
        var basis = new TokenPriceBasis(
            inputRate,
            outputRate,
            cachedRate,
            retention != EconomyPricing.CacheWriteRetention.Default && cacheCreationTokens > 0
                ? cost.CacheWriteCost * 1_000_000m / cacheCreationTokens
                : tier?.CacheWritePerMTok ?? price.CacheWritePerMTok ?? inputRate,
            price.Currency,
            price.ValidFrom,
            price.Source,
            note,
            price.Unconfirmed,
            price.ValidTo,
            price.ValidFromBasis,
            tier?.MinPromptTokens,
            Version,
            EvidenceUrl: price.SourceUrls.FirstOrDefault() ?? (price.Source?.StartsWith("https://", StringComparison.Ordinal) == true
                ? price.Source : null));

        return new TokenCostEstimate(
            cost.InputCost,
            cost.OutputCost,
            cost.CacheReadCost,
            cost.CacheWriteCost,
            cost.Total.Value,
            cost.ModelId ?? key,
            ModelKnown: true,
            cost.Status,
            basis);
    }
}
