using AgentStudio.Runner;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// GPT-6 runs use dated tariffs from TokenEconomy,
/// and cached input is counted once at the cache-read rate (AGT-2882).
/// </summary>
public sealed class Gpt6TokenPricingTests
{
    // clock-independent: pricing uses the supplied historical timestamp and never compares it with now.
    private static readonly DateTime AfterRelease = new(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("claude-fable-5-2")]
    [InlineData("claude-fable-5.2")]
    public void Fable52_UsesDatedPublishedPrices(string model)
    {
        var at = new DateTime(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc);
        var estimate = TokenTestServices.Pricing().Estimate(model, 1_000_000, 1_000_000, 1_000_000, 1_000_000, at);
        Assert.True(estimate.ModelKnown);
        Assert.Equal(8m, estimate.PriceBasis!.InputPerMillion);
        Assert.Equal(0.20m, estimate.PriceBasis.CacheReadPerMillion);
        Assert.Equal(40m, estimate.PriceBasis.OutputPerMillion);
        Assert.Equal(10m, estimate.PriceBasis.CacheWritePerMillion);
        Assert.Equal(58.20m, estimate.Total);
        var beforeRelease = TokenTestServices.Pricing().Estimate(model, 1, 1, 0, 0, at.AddDays(-9));
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, beforeRelease.Status);
    }

    [Theory]
    // model, input, cache read, 5-minute write, 1-hour write, output per MTok (verified 2026-12-21)
    [InlineData("claude-opus-5-6", 4.0, 0.20, 5.0, 8.0, 20.0)]
    [InlineData("claude-opus-5.6", 4.0, 0.20, 5.0, 8.0, 20.0)]
    [InlineData("claude-sonnet-5-6", 2.0, 0.10, 2.50, 4.0, 10.0)]
    [InlineData("claude-sonnet-5.6", 2.0, 0.10, 2.50, 4.0, 10.0)]
    public void Claude56_UsesThePublishedTariffFromItsRelease(
        string model, double input, double cached, double write, double writeOneHour, double output)
    {
        var released = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
        var estimate = TokenTestServices.Pricing().Estimate(model, 1_000_000, 1_000_000, 1_000_000, 1_000_000, released);

        Assert.True(estimate.ModelKnown);
        Assert.Equal(model.Replace("5.6", "5-6"), estimate.ModelId);
        Assert.Equal((decimal)input, estimate.PriceBasis!.InputPerMillion);
        Assert.Equal((decimal)cached, estimate.PriceBasis.CacheReadPerMillion);
        Assert.Equal((decimal)write, estimate.PriceBasis.CacheWritePerMillion);
        Assert.Equal((decimal)output, estimate.PriceBasis.OutputPerMillion);
        Assert.Equal((decimal)(input + cached + write + output), estimate.Total);
        Assert.Equal("https://platform.claude.com/docs/en/about-claude/pricing", estimate.PriceBasis.EvidenceUrl);
        Assert.Equal(released, estimate.PriceBasis.ValidFrom);
        Assert.Equal((decimal)writeOneHour,
            TokenEconomyPriceProvider.Catalog[model.Replace("5.6", "5-6")].History.Single().CacheWriteOneHourPerMTok);

        var beforeRelease = TokenTestServices.Pricing().Estimate(model, 1, 1, 0, 0, released.AddTicks(-1));
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, beforeRelease.Status);
    }

    [Theory]
    // model, input, cached, output per MTok (operator facts, 2026-09-25)
    [InlineData("gpt-6-sol", 2.0, 0.20, 10.0)]
    [InlineData("gpt-6-luna", 0.10, 0.01, 0.50)]
    [InlineData("gpt-6.1-sol", 2.0, 0.10, 10.0)]
    public void Gpt6_prices_resolve_from_TokenEconomy(string model, double input, double cached, double output)
    {
        var estimate = TokenTestServices.Pricing().Estimate(model, 100_000, 100_000, 100_000, 0, AfterRelease);

        Assert.True(estimate.ModelKnown);
        Assert.Equal((decimal)input, estimate.PriceBasis!.InputPerMillion);
        Assert.Equal((decimal)cached, estimate.PriceBasis.CacheReadPerMillion);
        Assert.Equal((decimal)output, estimate.PriceBasis.OutputPerMillion);
        Assert.Equal((decimal)(input + cached + output) / 10m, estimate.Total);
    }

    [Theory]
    // model, input, cached input, 30-minute cache write, output per MTok (verified 2026-11-18)
    [InlineData("gpt-6.2-sol", 2.0, 0.10, 2.50, 10.0)]
    [InlineData("gpt-6.2-astra", 8.0, 0.40, 10.0, 40.0)]
    public void Gpt62_UsesDatedPublishedPrices(string model, double input, double cached, double write, double output)
    {
        var released = new DateTime(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc);
        var estimate = TokenTestServices.Pricing().EstimateRequest(model, 1_000, 1_000, 1_000, 1_000, 3_000, released);

        Assert.True(estimate.ModelKnown);
        Assert.Equal((decimal)input, estimate.PriceBasis!.InputPerMillion);
        Assert.Equal((decimal)cached, estimate.PriceBasis.CacheReadPerMillion);
        Assert.Equal((decimal)write, estimate.PriceBasis.CacheWritePerMillion);
        Assert.Equal((decimal)output, estimate.PriceBasis.OutputPerMillion);
        Assert.Equal((decimal)(input + cached + write + output) / 1_000m, estimate.Total);
        Assert.Equal("https://developers.openai.com/api/docs/pricing", estimate.PriceBasis.EvidenceUrl);
        Assert.Equal(released, estimate.PriceBasis.ValidFrom);

        var beforeRelease = TokenTestServices.Pricing().Estimate(model, 1, 1, 0, 0, released.AddTicks(-1));
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, beforeRelease.Status);
    }

    [Theory]
    [InlineData("gpt-6.2-sol", "Codex credits: 50 input, 2.5 cached input, 250 output per MTok (list price x 25).")]
    [InlineData("gpt-6.2-astra", "Codex credits: 200 input, 10 cached input, 1000 output per MTok (list price x 25).")]
    public void Gpt62_PriceBasisCarriesTheCodexCreditRate(string model, string credits)
    {
        var estimate = TokenTestServices.Pricing().Estimate(
            model, 1, 0, 0, 0, new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc));

        Assert.Contains(credits, estimate.PriceBasis!.Note);
        Assert.Equal(25m, TokenEconomyPriceProvider.CodexCreditsPerUsd);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_selectable_Codex_model_has_a_credit_note()
    {
        var models = TokenEconomy.ModelRoutingKnowledgeBase.Default.Models
            .Where(model => model.CliId == "codex" && model.RoutingStatus == TokenEconomy.ModelRoutingStatus.Selectable);
        var pricing = TokenTestServices.Pricing();
        Assert.NotEmpty(models);
        foreach (var model in models)
        {
            var listing = Assert.IsType<TokenEconomy.ModelListing>(TokenEconomy.ModelPriceCatalog.Default.Find(model.PriceCatalogId));
            var estimate = pricing.Estimate(model.PriceCatalogId, 1, 0, 0, 0, listing.History.Max(price => price.ValidFrom));
            Assert.True(estimate.PriceBasis?.Note?.Contains("Codex credits:", StringComparison.Ordinal) == true,
                $"Missing Codex credit note for {model.CanonicalId}");
        }
    }

    [Fact]
    public void Gpt63Astra_IsPricedLikeGpt62Astra_FromItsRelease()
    {
        var released = new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Utc);
        var estimate = TokenTestServices.Pricing().Estimate(
            ModelIds.Gpt63Astra, 1_000, 1_000, 1_000, 1_000, released);

        Assert.True(estimate.ModelKnown);
        Assert.Equal(8.00m, estimate.PriceBasis!.InputPerMillion);
        Assert.Equal(0.40m, estimate.PriceBasis.CacheReadPerMillion);
        Assert.Equal(10.00m, estimate.PriceBasis.CacheWritePerMillion);
        Assert.Equal(40.00m, estimate.PriceBasis.OutputPerMillion);
        Assert.Equal(0.05840m, estimate.Total);
        Assert.Equal("https://developers.openai.com/api/docs/pricing#text-tokens", estimate.PriceBasis.EvidenceUrl);
        Assert.Equal(released, estimate.PriceBasis.ValidFrom);
        Assert.Contains("Codex credits: 200 input, 10 cached input, 1000 output per MTok", estimate.PriceBasis.Note);

        var beforeRelease = TokenTestServices.Pricing().Estimate(ModelIds.Gpt63Astra, 1, 1, 0, 0, released.AddTicks(-1));
        Assert.Equal(TokenEconomy.PriceStatus.NoPriceForDate, beforeRelease.Status);
    }

    [Fact]
    public void Gpt63Astra_UsesTheLongContextTariffAbove272K()
    {
        var at = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
        var pricing = TokenTestServices.Pricing();
        var limit = TokenEconomyPriceProvider.Gpt62ShortContextMaxPromptTokens;

        var shortContext = pricing.EstimateRequest(ModelIds.Gpt63Astra, 72_000, 1_000, 200_000, 0, limit, at);
        Assert.True(shortContext.ModelKnown);
        Assert.Null(shortContext.IncompleteReason);
        Assert.Equal(8.00m, shortContext.PriceBasis!.InputPerMillion);

        var longContext = pricing.EstimateRequest(ModelIds.Gpt63Astra, 72_001, 1_000, 200_000, 0, limit + 1, at);
        Assert.True(longContext.ModelKnown);
        Assert.Equal(16m, longContext.PriceBasis!.InputPerMillion);
        Assert.Equal(60m, longContext.PriceBasis.OutputPerMillion);
        Assert.Equal(limit + 1, longContext.PriceBasis.PromptTierMinTokens);
        Assert.Contains("Codex credits: 400 input, 20 cached input, 1500 output per MTok", longContext.PriceBasis.Note);

        var aggregate = pricing.Estimate(ModelIds.Gpt63Astra, 72_001, 1_000, 200_000, 0, at);
        Assert.Equal(0.696008m, aggregate.Total);
        Assert.Contains("Short-context estimate", aggregate.PriceBasis!.Note);
    }

    [Fact]
    public void Gpt61Sol_UsesThePublishedCacheWritePrice()
    {
        var estimate = TokenTestServices.Pricing().Estimate(ModelIds.Gpt61Sol, 0, 0, 0, 100_000, AfterRelease);

        Assert.True(estimate.ModelKnown);
        Assert.Equal(2.50m, estimate.PriceBasis!.CacheWritePerMillion);
        Assert.Equal(0.25m, estimate.Total);
    }

    [Fact]
    public void Gpt6_codex_usage_counts_cached_input_once()
    {
        const string stdout = """
            {"type":"turn.completed","usage":{"input_tokens":1000000,"cached_input_tokens":800000,"output_tokens":100000,"reasoning_output_tokens":0}}
            """;
        var started = AfterRelease;

        var result = CodexOneShot.ParseOutput(
            0, stdout, "", "gpt-6-sol", started, started.AddSeconds(1),
            new CodexUsageParser(), new CliModelRegistry());
        var usage = result.Usage!;
        var estimate = TokenTestServices.Pricing().Estimate(
            "gpt-6-sol", usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens, 0, AfterRelease);

        Assert.Equal(200_000, usage.InputTokens);
        Assert.Equal(800_000, usage.CacheReadTokens);
        // 0.2M x $2 + 0.8M x $0.20 + 0.1M x $10 = 0.40 + 0.16 + 1.00
        Assert.Equal(1.56m, estimate.Total);
    }
}
