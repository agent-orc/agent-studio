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
    private static readonly DateTime Gpt62Release = new(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Gpt63AstraRelease = new(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
    // Anthropic release notes: Claude Opus 5.6 and Sonnet 5.6 released 21 December 2026.
    private static readonly DateTime Claude56Release = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
    // OpenAI API changelog: GPT-6 Sol released 22 September 2026, GPT-6.1 Sol 29 September 2026.
    private static readonly DateTime Gpt6SolRelease = new(2026, 9, 22, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Gpt61SolRelease = new(2026, 9, 29, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly StudioSolListingVerifiedOn = new(2026, 12, 1);

    // CreateCatalog tracks the active Studio listings that carry only a short-context tariff.
    private static readonly HashSet<string> ShortContextOnlyListings = new(StringComparer.OrdinalIgnoreCase);

    // Published listings that the Studio short-context overrides replace for aggregates.
    // Call-level pricing has request-size evidence and keeps their dated prompt-size tiers.
    private static readonly HashSet<string> CallTieredListings = new(StringComparer.OrdinalIgnoreCase);
    private static readonly EconomyPricing.ModelPriceCatalog Published = EconomyPricing.ModelPriceCatalog.Default;

    private static readonly EconomyPricing.ModelPriceCatalog Source = CreateCatalog();
    private const string Gpt62SeedNote = "Standard short-context API tariff (<=272K input), 30-minute cache writes. ";

    /// <summary>Codex credits per MTok are the list price times this rate.</summary>
    public const decimal CodexCreditsPerUsd = 25m;

    /// <summary>
    /// Largest request prompt the Studio GPT listings price. Above it the
    /// provider bills the whole request at the long-context tariff, which the
    /// listings record only in their notes.
    /// </summary>
    public const long Gpt62ShortContextMaxPromptTokens = 272_000;

    /// <summary>Incomplete reason for a request above the limit of a Studio short-context listing.</summary>
    public const string UnsupportedLongContext = "unsupported-long-context";

    private static EconomyPricing.ModelPriceCatalog CreateCatalog()
    {
        var published = EconomyPricing.ModelPriceCatalog.Default;
        // Local dated seeds until the pinned TokenEconomy includes TE-82
        // (0.3.7 to 0.3.9 carry no Fable 5.2, GPT-6.2, GPT-6.3 or Claude 5.6 listing). A published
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
                // Anthropic keeps the Opus 5.5 and Sonnet 5.5 API prices for the 5.6 models.
                ClaudeListing("claude-opus-5-6", "Claude Opus 5.6", 4m, 0.20m, 5m, 8m, 20m),
                ClaudeListing("claude-sonnet-5-6", "Claude Sonnet 5.6", 2m, 0.10m, 2.50m, 4m, 10m),
                Gpt62Listing("gpt-6.2-sol", "GPT-6.2 Sol", 2m, 0.10m, 2.50m, 10m,
                    "Long context (>272K input): $4 input, $0.20 cached input, $5 cache write, $15 output per MTok."),
                Gpt62Listing("gpt-6.2-astra", "GPT-6.2 Astra", 8m, 0.40m, 10m, 40m,
                    "Long context (>272K input): $16 input, $0.80 cached input, $20 cache write, $60 output per MTok."),
                // OpenAI keeps the GPT-6.2 Astra API price for GPT-6.3 Astra.
                GptListing("gpt-6.3-astra", "GPT-6.3 Astra", Gpt63AstraRelease, new DateOnly(2026, 12, 13),
                    8m, 0.40m, 10m, 40m,
                    "Long context (>272K input): $16 input, $0.80 cached input, $20 cache write, $60 output per MTok."
                    + " Long-context requests and the Fast service tier are not priced by this entry.",
                    source: "OpenAI release of 11 December 2026, pricing unchanged from GPT-6.2 Astra"),
            }
            .Where(seed => published.Find(seed.ModelId) is null)
            .ToArray();
        // AGT-4660: Studio-dated listings that replace the published entry.
        // The published GPT-6.1 Sol price carries a 272K prompt-size tier, so
        // every Codex turn receipt above 272K resolved to AmbiguousPromptSize
        // and was saved at 0 USD (330 of 360 rows of 27-30 November 2026).
        // Studio prices the GPT-6.x Sol family like GPT-6.2: at the standard
        // short-context tariff, with the long-context rates kept in the note.
        var overrides = new[]
        {
            GptListing("gpt-6.1-sol", "GPT-6.1 Sol", Gpt61SolRelease, StudioSolListingVerifiedOn,
                2m, 0.10m, 2.50m, 10m,
                "Long context (>272K input): $4 input, $0.20 cached input, $5 cache write, $15 output per MTok."),
            GptListing("gpt-6-sol", "GPT-6 Sol", Gpt6SolRelease, StudioSolListingVerifiedOn,
                2m, 0.20m, 2.50m, 10m,
                "Long context (>272K input): $4 input, $0.40 cached input, $5 cache write, $15 output per MTok."),
        }
            .Select(listing => published.Find(listing.ModelId) is { } replaced
                ? listing with { Aliases = replaced.Aliases }
                : listing)
            .ToArray();
        var replacedIds = overrides.Select(listing => listing.ModelId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ShortContextOnlyListings.UnionWith(replacedIds);
        CallTieredListings.UnionWith(replacedIds.Where(id => published.Find(id) is not null));
        ShortContextOnlyListings.UnionWith(seeds.Where(seed => seed.Vendor == "openai").Select(seed => seed.ModelId));
        return new EconomyPricing.ModelPriceCatalog(published.Listings
            .Where(listing => !replacedIds.Contains(listing.ModelId))
            .Concat(seeds)
            .Concat(overrides));
    }

    private static EconomyPricing.ModelListing ClaudeListing(
        string modelId, string displayName, decimal input, decimal cacheRead,
        decimal cacheWrite, decimal cacheWriteOneHour, decimal output)
        => new()
        {
            ModelId = modelId,
            DisplayName = displayName,
            Vendor = "anthropic",
            Aliases = [.. ExecutionModelIdentity.AliasesFor(modelId)],
            ReleaseDate = DateOnly.FromDateTime(Claude56Release),
            ReleaseDateSource = "https://platform.claude.com/docs/en/release-notes/overview",
            History = [new EconomyPricing.ModelPrice
            {
                InputPerMTok = input, CacheReadPerMTok = cacheRead,
                OutputPerMTok = output, CacheWritePerMTok = cacheWrite,
                CacheWriteOneHourPerMTok = cacheWriteOneHour,
                Currency = "USD", ValidFrom = Claude56Release,
                Source = "https://platform.claude.com/docs/en/about-claude/pricing",
                VerifiedOn = new DateOnly(2026, 12, 21),
                Note = $"Standard API, 5-minute cache writes; 1-hour cache writes ${cacheWriteOneHour} per MTok. "
                    + "1M context, 128K output. Same prices as the 5.5 model.",
            }],
        };

    private static EconomyPricing.ModelListing Gpt62Listing(
        string modelId, string displayName,
        decimal input, decimal cacheRead, decimal cacheWrite, decimal output, string longContext)
        => GptListing(modelId, displayName, Gpt62Release, new DateOnly(2026, 11, 18),
            input, cacheRead, cacheWrite, output,
            longContext + " Long-context requests and Fast or Ultrafast service tiers (Ultrafast 3x through 2027-02-28)"
                        + " are not priced by this entry.");

    private static EconomyPricing.ModelListing GptListing(
        string modelId, string displayName, DateTime release, DateOnly verifiedOn,
        decimal input, decimal cacheRead, decimal cacheWrite, decimal output, string longContext,
        string source = "https://developers.openai.com/api/docs/pricing")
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
                Source = source,
                VerifiedOn = verifiedOn,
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
        // A call carries its request size, so a replaced published listing prices it at its dated tier.
        var catalog = listing is not null && CallTieredListings.Contains(listing.ModelId) ? Published : Source;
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
            && cost.ModelId is { } shortContextId && ShortContextOnlyListings.Contains(shortContextId))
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
