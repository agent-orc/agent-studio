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
    // CreateCatalog reads these fields.
    private static readonly DateTime Gpt62Release = new(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc);
    // OpenAI API changelog: GPT-6 Sol released 22 September 2026, GPT-6.1 Sol 29 September 2026.
    private static readonly DateTime Gpt6SolRelease = new(2026, 9, 22, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Gpt61SolRelease = new(2026, 9, 29, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly StudioSolListingVerifiedOn = new(2026, 12, 1);

    // Ids whose listing comes from a local seed with only the short-context
    // tariff; CreateCatalog fills it. Empty once the pinned package publishes
    // them (TE-82), whose prompt-size tiers then price long context.
    private static readonly HashSet<string> ShortContextOnlySeeds = new(StringComparer.OrdinalIgnoreCase);

    private static readonly EconomyPricing.ModelPriceCatalog Source = CreateCatalog();

    /// <summary>Codex credits per MTok are the list price times this rate.</summary>
    public const decimal CodexCreditsPerUsd = 25m;

    /// <summary>
    /// Largest request prompt the local GPT-6.2 seeds price. Above it the
    /// provider bills the whole request at the long-context tariff, which the
    /// seeds record only in their note.
    /// </summary>
    public const long Gpt62ShortContextMaxPromptTokens = 272_000;

    /// <summary>Incomplete reason for a seeded GPT-6.2 request above the short-context limit.</summary>
    public const string UnsupportedLongContext = "unsupported-long-context";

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
        foreach (var seed in seeds.Where(seed => seed.Vendor == "openai"))
            ShortContextOnlySeeds.Add(seed.ModelId);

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
        return new EconomyPricing.ModelPriceCatalog(published.Listings
            .Where(listing => !replacedIds.Contains(listing.ModelId))
            .Concat(seeds)
            .Concat(overrides));
    }

    private static EconomyPricing.ModelListing Gpt62Listing(
        string modelId, string displayName,
        decimal input, decimal cacheRead, decimal cacheWrite, decimal output, string longContext)
        => GptListing(modelId, displayName, Gpt62Release, new DateOnly(2026, 11, 18),
            input, cacheRead, cacheWrite, output,
            longContext + " Long-context requests and Fast or Ultrafast service tiers (Ultrafast 3x through 2027-02-28)"
                        + " are not priced by this entry.");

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
                Note = "Standard short-context API tariff (<=272K input), 30-minute cache writes. "
                       + longContext
                       + $" Codex credits: {input * CodexCreditsPerUsd:0.##} input, {cacheRead * CodexCreditsPerUsd:0.##} cached input,"
                       + $" {output * CodexCreditsPerUsd:0.##} output per MTok (list price x {CodexCreditsPerUsd:0}).",
            }],
        };

    public static IReadOnlyDictionary<string, EconomyPricing.ModelListing> Catalog { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, EconomyPricing.ModelListing>(
            Source.Listings.ToDictionary(x => x.ModelId, StringComparer.OrdinalIgnoreCase));

    public static string Version { get; } =
        $"TokenEconomy/{typeof(EconomyPricing.ModelPriceCatalog).Assembly.GetName().Version}+studio-2026-12-01";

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

    private static TokenCostEstimate EstimateCore(string? modelId, long inputTokens, long outputTokens,
        long cacheReadTokens, long cacheCreationTokens, DateTime? recordedAt, long? promptTokens)
    {
        var key = modelId?.Trim() ?? "";
        var atUtc = (recordedAt ?? DateTime.UtcNow).ToUniversalTime();
        var cost = Source.ComputeCost(
            key,
            new EconomyPricing.TokenUsage(
                inputTokens,
                outputTokens,
                cacheReadTokens,
                cacheCreationTokens, PromptTokens: promptTokens),
            atUtc);

        // A small aggregate establishes an upper bound for every constituent
        // request. Larger aggregates do not establish a prompt-size tariff.
        var promptUpperBound = Math.Max(0, inputTokens) + Math.Max(0, cacheReadTokens) + Math.Max(0, cacheCreationTokens);
        if (cost.Status == EconomyPricing.PriceStatus.AmbiguousPromptSize && cost.Price is { } datedPrice
            && datedPrice.PromptSizeTiers.All(tier => promptUpperBound < tier.MinPromptTokens))
            cost = Source.ComputeCost(key, new EconomyPricing.TokenUsage(inputTokens, outputTokens,
                cacheReadTokens, cacheCreationTokens, PromptTokens: promptUpperBound), atUtc);

        // A seeded GPT-6.2 request with known prompt size above the limit
        // belongs to the long-context tariff: never report the short-context
        // amount for it. Aggregates without request-size evidence keep the
        // standard short-context estimate that the price note describes.
        if (promptTokens > Gpt62ShortContextMaxPromptTokens && cost.HasPrice
            && cost.ModelId is { } seededId && ShortContextOnlySeeds.Contains(seededId))
            return new TokenCostEstimate(0m, 0m, 0m, 0m, 0m, seededId, ModelKnown: false,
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
            tier?.CacheWritePerMTok ?? price.CacheWritePerMTok ?? inputRate,
            price.Currency,
            price.ValidFrom,
            price.Source,
            price.Note,
            price.Unconfirmed);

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
