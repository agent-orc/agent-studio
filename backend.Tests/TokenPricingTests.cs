

using Xunit;
using AgentStudio.TestSupport;

namespace AgentStudio.Tests;

/// <summary>
/// Pins the per-model price math so a future price update has an exact
/// place to update both the catalog and its assertions in lockstep.
/// </summary>
public class TokenPricingTests
{
    private readonly ITokenPriceProvider _provider = new TokenEconomyPriceProvider();

    [Fact]
    [Trait("Category", "Guard")]
    public void PublishedTokenEconomyPackage_IsConfiguredVersion()
    {
        var assembly = typeof(TokenEconomy.ModelPriceCatalog).Assembly;
        var informationalVersion = assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), inherit: false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>()
            .Single()
            .InformationalVersion;

        Assert.Equal("TokenEconomy", assembly.GetName().Name);
        Assert.StartsWith(ConfiguredTokenEconomyVersion(), informationalVersion, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfiguredProvider_IsTokenEconomyAdapter()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddTokenUsage();
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        Assert.IsType<TokenEconomyPriceProvider>(provider.GetService(typeof(ITokenPriceProvider)));
        Assert.IsType<TokenPricingService>(provider.GetService(typeof(ITokenPricing)));
    }

    [Fact]
    public void Estimate_Gpt56SolHistoricalRun_UsesCatalogPriceAtTimestamp()
    {
        var at = new DateTime(2026, 7, 11, 0, 0, 0, DateTimeKind.Utc);

        var c = _provider.Estimate("gpt-5.6-sol", 1_000_000, 100_000, 0, 0, at);

        Assert.True(c.ModelKnown);
        Assert.Equal(TokenEconomy.PriceStatus.Resolved, c.Status);
        // The July receipt used the 0.3.9 tariff: $5 input and $30 output per MTok.
        Assert.Equal(8m, c.Total);
        Assert.NotNull(c.PriceBasis);
        Assert.Equal(new DateTime(2026, 6, 26, 0, 0, 0, DateTimeKind.Utc), c.PriceBasis.ValidFrom);
        Assert.Equal(5m, c.PriceBasis.InputPerMillion);
        Assert.Equal(30m, c.PriceBasis.OutputPerMillion);
    }

    [Fact]
    public void Estimate_OpusPrices_MatchAnthropicListed()
    {
        // Opus 4.7: $5/M input, $25/M output. 1M input + 200K output =
        // $5 + $5 = $10.
        var at = new DateTime(2026, 7, 11, 0, 0, 0, DateTimeKind.Utc);
        var c = _provider.Estimate("claude-opus-4-7",
            inputTokens: 1_000_000, outputTokens: 200_000,
            cacheReadTokens: 0, cacheCreationTokens: 0, recordedAt: at);
        var expectedPrice = TokenEconomyPriceProvider.Catalog["claude-opus-4-7"].History
            .Where(price => price.ValidFrom <= at)
            .MaxBy(price => price.ValidFrom)!;
        Assert.True(c.ModelKnown);
        Assert.Equal(5.00m,  c.InputUsd);
        Assert.Equal(5.00m,  c.OutputUsd);
        Assert.Equal(10.00m, c.Total);
        Assert.NotNull(c.PriceBasis);
        Assert.Equal(5m, c.PriceBasis.InputPerMillion);
        Assert.Equal(25m, c.PriceBasis.OutputPerMillion);
        Assert.Equal(0.5m, c.PriceBasis.CacheReadPerMillion);
        Assert.Equal(6.25m, c.PriceBasis.CacheWritePerMillion);
        Assert.Equal(expectedPrice.Source, c.PriceBasis.Source);
        Assert.Equal(expectedPrice.ValidFrom, c.PriceBasis.ValidFrom);
    }

    [Fact]
    public void Estimate_SonnetPrices_AreThreeFifteen()
    {
        // 1M input + 1M output on Sonnet 4.6 = $3 + $15 = $18.
        var c = TokenTestServices.Pricing().Estimate("claude-sonnet-4-6", 1_000_000, 1_000_000, 0, 0);
        Assert.Equal(18.00m, c.Total);
    }

    [Fact]
    public void Estimate_HaikuPrices_AreOneFive()
    {
        // 100K input + 50K output on Haiku 4.5 = $0.10 + $0.25 = $0.35.
        var c = TokenTestServices.Pricing().Estimate("claude-haiku-4-5", 100_000, 50_000, 0, 0);
        Assert.Equal(0.10m, c.InputUsd);
        Assert.Equal(0.25m, c.OutputUsd);
        Assert.Equal(0.35m, c.Total);
    }

    [Fact]
    public void Estimate_CacheReadIsTenPercentOfInput()
    {
        // Sonnet $3/M input -> cache read $0.30/M.
        // 10M cache reads -> $3.
        var c = TokenTestServices.Pricing().Estimate("claude-sonnet-4-6", 0, 0,
            cacheReadTokens: 10_000_000, cacheCreationTokens: 0);
        Assert.Equal(3.00m, c.CacheReadUsd);
        Assert.Equal(3.00m, c.Total);
    }

    [Fact]
    public void Estimate_CacheWriteIs125PercentOfInput()
    {
        // Opus $5/M input -> cache write $6.25/M.
        // 1M cache creation -> $6.25.
        var c = TokenTestServices.Pricing().Estimate("claude-opus-4-7", 0, 0, 0, 1_000_000);
        Assert.Equal(6.25m, c.CacheWriteUsd);
    }

    [Fact]
    public void Estimate_Gpt5CodexBeforeFirstPublishedPrice_IsExplicitlyUnknown()
    {
        Assert.True(TokenEconomyPriceProvider.Catalog.ContainsKey("gpt-5-codex"));
        var firstPrice = TokenEconomyPriceProvider.Catalog["gpt-5-codex"].History.Min(p => p.ValidFrom);
        var c = _provider.Estimate("gpt-5-codex", 1_000_000, 100_000, 1_000_000, 1_000_000,
            firstPrice.AddTicks(-1));
        Assert.False(c.ModelKnown);
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, c.Status);
        Assert.Equal(0m, c.Total);
        Assert.Null(c.PriceBasis);
    }

    [Fact]
    public void Estimate_UnknownModel_ReturnsZeroAndModelKnownFalse()
    {
        var c = _provider.Estimate("gpt-5.unknown", 1_000_000, 100_000, 0, 0);
        Assert.False(c.ModelKnown);
        Assert.Equal(TokenEconomy.PriceStatus.UnknownModel, c.Status);
        Assert.Equal(0m, c.Total);
        Assert.Null(c.PriceBasis);
    }

    [Fact]
    public void Estimate_NullOrEmptyModel_ReturnsZeroAndModelKnownFalse()
    {
        Assert.False(TokenTestServices.Pricing().Estimate(null, 1, 1, 0, 0).ModelKnown);
        Assert.False(TokenTestServices.Pricing().Estimate("", 1, 1, 0, 0).ModelKnown);
        Assert.False(TokenTestServices.Pricing().Estimate("   ", 1, 1, 0, 0).ModelKnown);
    }

    [Fact]
    public void Estimate_ModelLookupIsCaseInsensitive()
    {
        var lower = TokenTestServices.Pricing().Estimate("claude-opus-4-7", 1_000_000, 0, 0, 0);
        var upper = TokenTestServices.Pricing().Estimate("CLAUDE-OPUS-4-7", 1_000_000, 0, 0, 0);
        Assert.Equal(lower.Total, upper.Total);
    }

    [Fact]
    public void ModelMetadataPrices_AreAvailableThroughPricingService()
    {
        var pricing = TokenTestServices.Pricing();
        foreach (var entry in ModelMetadataRegistry.All.Where(m =>
                     pricing.Estimate(m.Id, 0, 0, 0, 0).ModelKnown))
        {
            Assert.True(TokenEconomyPriceProvider.Catalog.ContainsKey(entry.Id), entry.Id);
            Assert.NotNull(ModelMetadataRegistry.ContextWindowFor(entry.Id));
        }
    }

    [Fact]
    public void Estimate_UsesPriceValidAtRecordedRunTime()
    {
        var transition = TokenEconomyPriceProvider.Catalog["claude-sonnet-5"].History.Max(p => p.ValidFrom);
        var before = _provider.Estimate("claude-sonnet-5", 1_000_000, 0, 0, 0, transition.AddTicks(-1));
        var after = _provider.Estimate("claude-sonnet-5", 1_000_000, 0, 0, 0, transition);

        Assert.True(after.ModelKnown);
        Assert.Equal(TokenEconomy.PriceStatus.Resolved, after.Status);
        Assert.False(string.IsNullOrWhiteSpace(after.PriceBasis.Source));
        if (before.ModelKnown)
        {
            Assert.Equal(TokenEconomy.PriceStatus.Resolved, before.Status);
            Assert.NotEqual(before.PriceBasis!.ValidFrom, after.PriceBasis.ValidFrom);
        }
        else
        {
            Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, before.Status);
        }
    }

    [Fact]
    public void Estimate_NormalizesRegisteredAliases()
    {
        var dashed = TokenTestServices.Pricing().Estimate("claude-opus-4-7", 1_000_000, 0, 0, 0);
        var dotted = TokenTestServices.Pricing().Estimate("claude-opus-4.7", 1_000_000, 0, 0, 0);
        Assert.True(dotted.ModelKnown);
        Assert.Equal(dashed.Total, dotted.Total);
        Assert.Equal(ModelIds.ClaudeOpus47, dotted.ModelId);
    }

    [Theory]
    [InlineData(ModelIds.ClaudeOpus55, 4, 0.20, 20)]
    [InlineData(ModelIds.Gpt6Sol, 2, 0.20, 10)]
    [InlineData(ModelIds.Gpt6Luna, 0.10, 0.01, 0.50)]
    public void PublishedCatalog_prices_new_models(
        string model, double input, double cachedInput, double output)
    {
        var cost = TokenTestServices.Pricing().Estimate(model, 1_000_000, 1_000_000, 1_000_000, 0,
            new DateTime(2026, 9, 25, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(cost.ModelKnown);
        Assert.Equal((decimal)input, cost.PriceBasis!.InputPerMillion);
        Assert.Equal((decimal)cachedInput, cost.PriceBasis.CacheReadPerMillion);
        Assert.Equal((decimal)output, cost.PriceBasis.OutputPerMillion);
    }

    [Fact]
    public void Estimate_Gpt55HistoricalRun_UsesCatalogPriceAtTimestamp()
    {
        var at = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        var expectedPrice = TokenEconomyPriceProvider.Catalog["gpt-5.5"].History
            .Where(price => price.ValidFrom <= at)
            .MaxBy(price => price.ValidFrom)!;

        var c = _provider.Estimate("gpt-5.5", 1_000_000, 100_000, 0, 0, at);

        Assert.True(c.ModelKnown);
        Assert.Equal(TokenEconomy.PriceStatus.Resolved, c.Status);
        Assert.True(c.Total > 0m);
        Assert.NotNull(c.PriceBasis);
        Assert.Equal(expectedPrice.ValidFrom, c.PriceBasis.ValidFrom);
        Assert.Equal(expectedPrice.InputPerMTok, c.PriceBasis.InputPerMillion);
        Assert.Equal(expectedPrice.OutputPerMTok, c.PriceBasis.OutputPerMillion);
    }

    [Fact]
    public void Estimate_Gpt55DisplayNameCasing_ResolvesLikeCanonicalId()
    {
        // The persisted receipt bug (AGT-2752): a receipt recorded the catalog
        // display name "GPT-5.5" instead of the canonical "gpt-5.5". TokenEconomy's
        // own case/dot-dash-insensitive lookup must still resolve it.
        var at = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
        var canonical = _provider.Estimate("gpt-5.5", 1_000_000, 100_000, 0, 0, at);
        var displayName = _provider.Estimate("GPT-5.5", 1_000_000, 100_000, 0, 0, at);

        Assert.True(displayName.ModelKnown);
        Assert.Equal(canonical.Total, displayName.Total);
    }

    [Theory]
    [InlineData("gpt-5.5")]
    [InlineData("GPT-5.5")]
    [InlineData("gpt-5.5-2026-04-23")]
    public void ModelIdentity_ResolvesIdAliasAndDisplayNameToTheSameId(string value)
    {
        Assert.Equal("gpt-5.5", ModelIdentity.Resolve(value)!.ModelId);
    }

    [Fact]
    public void ModelIdentity_UnknownModel_KeepsItsSpellingAsTheId()
    {
        Assert.Equal("not-a-real-model", ModelIdentity.Resolve(" not-a-real-model ")!.ModelId);
    }

    [Theory]
    [InlineData("Claude Opus 5.5", ModelIds.ClaudeOpus55)]
    [InlineData("claude-opus-5.5", ModelIds.ClaudeOpus55)]
    [InlineData("GPT-6 Sol", ModelIds.Gpt6Sol)]
    [InlineData("GPT-6 Luna", ModelIds.Gpt6Luna)]
    public void New_model_labels_and_aliases_fold_to_the_priced_id(string value, string expected)
        => Assert.Equal(expected, ModelIdentity.Resolve(value)!.ModelId);

    [Fact]
    public void ModelIdentity_NullOrBlank_ReturnsNull()
    {
        Assert.Null(ModelIdentity.Resolve(null));
        Assert.Null(ModelIdentity.Resolve("   "));
    }

    [Theory]
    [InlineData("GPT-6 Sol", ModelIds.Gpt6Sol)]
    [InlineData("gpt-6-sol", ModelIds.Gpt6Sol)]
    [InlineData("Claude Opus 5.5", ModelIds.ClaudeOpus55)]
    [InlineData("sonnet", ModelIds.ClaudeSonnet5)]
    [InlineData("opus", ModelIds.ClaudeOpus5)]
    public void Calculate_AcceptsLabelIdAndBareAliasAtSamePrice(string value, string id)
    {
        var at = new DateTime(2026, 10, 11, 0, 0, 0, DateTimeKind.Utc);
        var actual = TokenTestServices.Pricing().Estimate(value, 1_000_000, 100_000, 50_000, 0, at);
        var canonical = TokenTestServices.Pricing().Estimate(id, 1_000_000, 100_000, 50_000, 0, at);
        Assert.Equal(TokenEconomy.PriceStatus.Resolved, actual.Status);
        Assert.Equal(id, actual.ModelId);
        Assert.Equal(canonical.Total, actual.Total);
    }

    [Theory]
    [InlineData("GPT-6 Sol", ModelIds.Gpt6Sol, "codex")]
    [InlineData("gpt-5.6-sol", ModelIds.Gpt56Sol, "codex")]
    [InlineData("Claude Opus 5.5", ModelIds.ClaudeOpus55, "claude")]
    [InlineData("sonnet", ModelIds.ClaudeSonnet5, "claude")]
    [InlineData("opus", ModelIds.ClaudeOpus5, "claude")]
    public void ModelIdentity_ResolvesCliAndCanonicalId(string value, string id, string cli)
    {
        var identity = AgentStudio.Tokens.ModelIdentity.Resolve(value);
        Assert.NotNull(identity);
        Assert.Equal(id, identity.ModelId);
        Assert.Equal(cli, identity.Cli);
    }

    [Theory]
    [InlineData(ModelIds.Gpt62Sol, 2.00, 0.10, 10.00, 2.50)]
    [InlineData(ModelIds.Gpt62Astra, 8.00, 0.40, 40.00, 10.00)]
    public void Gpt62_prices_the_published_short_context_tariff_from_17_November(
        string model, double input, double cachedInput, double output, double cacheWrite)
    {
        var release = new DateTime(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc);

        var before = TokenTestServices.Pricing().Estimate(model, 1_000_000, 0, 0, 0, release.AddTicks(-1));
        Assert.False(before.ModelKnown);
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, before.Status);
        Assert.Null(before.PriceBasis);

        var cost = TokenTestServices.Pricing().EstimateRequest(model, 100_000, 100_000, 100_000, 50_000, 250_000, release);
        Assert.True(cost.ModelKnown);
        Assert.Equal(model, cost.ModelId);
        var basis = cost.PriceBasis!;
        Assert.Equal(release, basis.ValidFrom);
        Assert.Equal((decimal)input, basis.InputPerMillion);
        Assert.Equal((decimal)cachedInput, basis.CacheReadPerMillion);
        Assert.Equal((decimal)output, basis.OutputPerMillion);
        Assert.Equal((decimal)cacheWrite, basis.CacheWritePerMillion);
        Assert.Equal("https://developers.openai.com/api/docs/pricing", basis.EvidenceUrl);
        Assert.Null(basis.PromptTierMinTokens);
    }

    [Theory]
    [InlineData(ModelIds.Gpt62Sol, 4, 15)]
    [InlineData(ModelIds.Gpt62Astra, 16, 60)]
    public void Gpt62_distinguishes_known_request_sizes_from_turn_estimates(string model, int input, int output)
    {
        var at = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var pricing = TokenTestServices.Pricing();

        var limit = pricing.EstimateRequest(model, 72_000, 1_000, 200_000, 0,
            TokenEconomyPriceProvider.Gpt62ShortContextMaxPromptTokens, at);
        Assert.True(limit.ModelKnown);
        Assert.Null(limit.IncompleteReason);

        var longContext = pricing.EstimateRequest(model, 72_001, 1_000, 200_000, 0,
            TokenEconomyPriceProvider.Gpt62ShortContextMaxPromptTokens + 1, at);
        Assert.True(longContext.ModelKnown);
        Assert.Equal(272_001, longContext.PriceBasis!.PromptTierMinTokens);
        Assert.Equal(input, longContext.PriceBasis.InputPerMillion);
        Assert.Equal(output, longContext.PriceBasis.OutputPerMillion);
        Assert.Contains($"Codex credits: {input * 25} input", longContext.PriceBasis.Note);

        var aggregate = pricing.Estimate(model, 72_001, 1_000, 200_000, 0, at);
        Assert.True(aggregate.ModelKnown);
        Assert.Equal(limit.PriceBasis!.InputPerMillion, aggregate.PriceBasis!.InputPerMillion);
        Assert.Null(aggregate.PriceBasis.PromptTierMinTokens);
        Assert.Contains("Short-context estimate", aggregate.PriceBasis.Note);
        Assert.DoesNotContain("Short-context estimate", longContext.PriceBasis.Note);
    }

    [Fact]
    public void Fable52_price_is_dated_from_9_November_with_provenance()
    {
        var release = new DateTime(2026, 11, 9, 0, 0, 0, DateTimeKind.Utc);
        var before = TokenTestServices.Pricing().Estimate(ModelIds.ClaudeFable52, 1_000_000, 0, 0, 0, release.AddTicks(-1));
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, before.Status);
        Assert.False(before.ModelKnown);

        var cost = TokenTestServices.Pricing().Estimate("claude-fable-5.2", 1_000_000, 1_000_000, 1_000_000, 1_000_000, release);
        Assert.True(cost.ModelKnown);
        Assert.Equal(ModelIds.ClaudeFable52, cost.ModelId);
        Assert.Equal(new[] { 8m, 40m, 0.20m, 10m }, new[] { cost.PriceBasis!.InputPerMillion,
            cost.PriceBasis.OutputPerMillion, cost.PriceBasis.CacheReadPerMillion, cost.PriceBasis.CacheWritePerMillion });
        Assert.Equal("https://platform.claude.com/docs/en/about-claude/pricing", cost.PriceBasis.EvidenceUrl);
    }

    // Historical receipts that stored a bare CLI alias keep their dated
    // identity: they never move to a newer family that shares the alias.
    [Theory]
    [InlineData("sonnet", ModelIds.ClaudeSonnet5, ModelIds.ClaudeSonnet55)]
    [InlineData("opus", ModelIds.ClaudeOpus5, ModelIds.ClaudeOpus55)]
    public void Bare_alias_history_stays_on_its_dated_model(string alias, string historical, string newer)
    {
        var firstPrice = TokenEconomyPriceProvider.Catalog[historical].History.Min(price => price.ValidFrom);
        var beforeRelease = TokenTestServices.Pricing().Estimate(alias, 1_000_000, 0, 0, 0, firstPrice.AddTicks(-1));
        Assert.Equal(historical, beforeRelease.ModelId);
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, beforeRelease.Status);

        var today = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);
        var bare = TokenTestServices.Pricing().Estimate(alias, 1_000_000, 0, 0, 0, today);
        Assert.Equal(historical, bare.ModelId);
        Assert.NotEqual(newer, bare.ModelId);
        Assert.Equal(TokenTestServices.Pricing().Estimate(historical, 1_000_000, 0, 0, 0, today).Total, bare.Total);
    }

    [Fact]
    public void EveryStudioCliModel_HasCatalogListing()
    {
        var ids = ModelMetadataRegistry.ForVendor("anthropic")
            .Concat(ModelMetadataRegistry.ForVendor("openai"))
            .Select(model => model.Id);
        foreach (var id in ids)
            Assert.True(TokenTestServices.Pricing().Estimate(id, 1, 0, 0, 0).Status != TokenEconomy.PriceStatus.UnknownModel, id);
    }

    private static string ConfiguredTokenEconomyVersion()
    {
        var projectPath = Path.Combine(RepositoryRoot.Find(), "backend", "OrchestratorApi.csproj");
        var project = System.Xml.Linq.XDocument.Load(projectPath);
        var packageReference = project
            .Descendants("PackageReference")
            .Single(element => string.Equals(
                (string?)element.Attribute("Include"),
                "TokenEconomy",
                StringComparison.Ordinal));
        return ((string?)packageReference.Attribute("Version"))!
            .Trim('[', ']');
    }
}
