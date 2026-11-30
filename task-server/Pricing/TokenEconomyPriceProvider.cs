using EconomyPricing = TokenEconomy;

namespace AgentStudio.Tokens;

/// <summary>
/// Adapts the published TokenEconomy package to Studio's stable pricing
/// contract. Package-specific types and cost projection stay behind
/// <see cref="ITokenPriceProvider"/>.
/// </summary>
public sealed class TokenEconomyPriceProvider : ITokenPriceProvider, ITokenPricing
{
    // Declared before Source: static initializers run in textual order and
    // CreateCatalog reads this date.
    private static readonly DateTime Gpt62Release = new(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc);

    private static readonly EconomyPricing.ModelPriceCatalog Source = CreateCatalog();
    private const long Gpt62ShortContextLimit = 272_000;
    private const string Gpt62SeedNote = "Standard short-context API tariff (<=272K input), 30-minute cache writes. ";

    /// <summary>Codex credits per MTok are the list price times this rate.</summary>
    public const decimal CodexCreditsPerUsd = 25m;

    private static EconomyPricing.ModelPriceCatalog CreateCatalog()
    {
        var published = EconomyPricing.ModelPriceCatalog.Default;
        // Local dated seeds until the pinned TokenEconomy includes TE-82
        // (0.3.7 to 0.3.9 carry no Fable 5.2 or GPT-6.2 listing). A published
        // entry wins. Fable 5.2: standard API rates; fast mode is $16 input /
        // $80 output per MTok.
        var seeds = new[]
            {
                new EconomyPricing.ModelListing
                {
                    ModelId = "claude-fable-5-2",
                    DisplayName = "Claude Fable 5.2",
                    Vendor = "anthropic",
                    Aliases = ["claude-fable-5.2"],
                    ReleaseDate = new DateOnly(2026, 11, 9),
                    ReleaseDateSource = "https://platform.claude.com/docs/en/models/fable-5-2/overview",
                    History = [new EconomyPricing.ModelPrice
                    {
                        InputPerMTok = 8m, CacheReadPerMTok = 0.20m,
                        OutputPerMTok = 40m, CacheWritePerMTok = 10m,
                        Currency = "USD", ValidFrom = new DateTime(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc),
                        Source = "https://platform.claude.com/docs/en/about-claude/pricing",
                        VerifiedOn = new DateOnly(2026, 11, 17),
                        Note = "Standard API, 5-minute cache writes. Fast mode: $16 input / $80 output per MTok. 1M context, 128K output.",
                    }],
                },
                Gpt62Listing("gpt-6.2-sol", "GPT-6.2 Sol", 2m, 0.10m, 2.50m, 10m,
                    "Long context (>272K input): $4 input, $0.20 cached input, $5 cache write, $15 output per MTok."),
                Gpt62Listing("gpt-6.2-astra", "GPT-6.2 Astra", 8m, 0.40m, 10m, 40m,
                    "Long context (>272K input): $16 input, $0.80 cached input, $20 cache write, $60 output per MTok."),
            }
            .Where(seed => published.Find(seed.ModelId) is null)
            .ToArray();
        return seeds.Length == 0
            ? published
            : new EconomyPricing.ModelPriceCatalog(published.Listings.Concat(seeds));
    }

    private static EconomyPricing.ModelListing Gpt62Listing(
        string modelId, string displayName,
        decimal input, decimal cacheRead, decimal cacheWrite, decimal output, string longContext)
        => new()
        {
            ModelId = modelId,
            DisplayName = displayName,
            Vendor = "openai",
            ReleaseDate = DateOnly.FromDateTime(Gpt62Release),
            ReleaseDateSource = "https://developers.openai.com/api/docs/changelog",
            History = [new EconomyPricing.ModelPrice
            {
                InputPerMTok = input, CacheReadPerMTok = cacheRead,
                OutputPerMTok = output, CacheWritePerMTok = cacheWrite,
                Currency = "USD", ValidFrom = Gpt62Release,
                Source = "https://developers.openai.com/api/docs/pricing",
                VerifiedOn = new DateOnly(2026, 11, 18),
                Note = Gpt62SeedNote
                       + longContext
                       + $" Codex credits: {input * CodexCreditsPerUsd:0.##} input, {cacheRead * CodexCreditsPerUsd:0.##} cached input,"
                       + $" {output * CodexCreditsPerUsd:0.##} output per MTok (list price x {CodexCreditsPerUsd:0}).",
            }],
        };

    public static IReadOnlyDictionary<string, EconomyPricing.ModelListing> Catalog { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, EconomyPricing.ModelListing>(
            Source.Listings.ToDictionary(x => x.ModelId, StringComparer.OrdinalIgnoreCase));

    public static string Version { get; } =
        $"TokenEconomy/{typeof(EconomyPricing.ModelPriceCatalog).Assembly.GetName().Version}+studio-call-v1";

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
        var dated = Source.ResolvePrice(key, at);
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

        var estimate = EstimateCore(key, input, output, cached, call.CacheWrite, at, prompt, retention);
        return estimate.PriceBasis is not { } basis ? estimate : estimate with
        {
            PriceBasis = basis with
            {
                ServiceTier = call.ServiceTier, CacheWritePolicy = call.CacheWrite > 0 ? call.CacheWritePolicy : defaultPolicy,
                PromptTokens = prompt, PricedAt = at,
                DateBasis = call.RequestStartedAt.HasValue ? "request-start" : "response-time-fallback",
            },
        };
    }

    private static bool IsLocalGpt62Seed(string modelId, EconomyPricing.ModelPrice price)
        => (modelId is "gpt-6.2-sol" or "gpt-6.2-astra") && price.ValidFrom == Gpt62Release
            && price.PromptSizeTiers.Count == 0;

    private static TokenCostEstimate EstimateCore(string? modelId, long inputTokens, long outputTokens,
        long cacheReadTokens, long cacheCreationTokens, DateTime? recordedAt, long? promptTokens,
        EconomyPricing.CacheWriteRetention retention = EconomyPricing.CacheWriteRetention.Default)
    {
        var key = modelId?.Trim() ?? "";
        var atUtc = (recordedAt ?? DateTime.UtcNow).ToUniversalTime();
        var cost = Source.ComputeCost(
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
            cost = Source.ComputeCost(key, new EconomyPricing.TokenUsage(inputTokens, outputTokens,
                cacheReadTokens, cacheCreationTokens, PromptTokens: promptUpperBound), atUtc);

        if (promptTokens > Gpt62ShortContextLimit && cost.ModelId is { } pricedModel
            && cost.Price is { } candidate && IsLocalGpt62Seed(pricedModel, candidate))
            return new(0, 0, 0, 0, 0, pricedModel, false, EconomyPricing.PriceStatus.UsageUnavailable,
                null, "unsupported-long-context");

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
        var basis = new TokenPriceBasis(
            inputRate,
            tier?.OutputPerMTok ?? price.OutputPerMTok,
            tier?.CacheReadPerMTok ?? price.CacheReadPerMTok ?? inputRate,
            retention != EconomyPricing.CacheWriteRetention.Default && cacheCreationTokens > 0
                ? cost.CacheWriteCost * 1_000_000m / cacheCreationTokens
                : tier?.CacheWritePerMTok ?? price.CacheWritePerMTok ?? inputRate,
            price.Currency,
            price.ValidFrom,
            price.Source,
            price.Note,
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
