using Xunit;
using AgentStudio.Runner;

// clock-independent: catalog prices at an explicit recordedAt.
namespace AgentStudio.Tests;

/// <summary>
/// Locks the pure selection rule behind <c>GET /api/token-pricing/unpriced-models</c>:
/// the diagnostic list includes every workspace model row with an unpriced
/// historical call, including models known only at later dates.
/// </summary>
public class TokenPricingEndpointsTests
{
    [Fact]
    public void Calculation_with_long_context_prompt_size_does_not_return_the_short_context_amount()
    {
        var at = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
        var rows = TokenPricingEndpoints.CalculateItems(TokenTestServices.Pricing(), new TokenPriceCalculationRequest([
            new TokenPriceCalculationItem("GPT-6.2 Sol", 100_000, 1_000, 200_000, 0, at, PromptTokens: 300_000),
            new TokenPriceCalculationItem("GPT-6.2 Sol", 100_000, 1_000, 200_000, 0, at),
        ]));

        Assert.Equal(0.455m, rows[0].Estimate.Total);
        Assert.Equal(272_001, rows[0].Estimate.PriceBasis!.PromptTierMinTokens);
        Assert.Equal(0.23m, rows[1].Estimate.Total);
        Assert.Null(rows[1].Estimate.PriceBasis!.PromptTierMinTokens);
        Assert.Contains("Short-context estimate", rows[1].Estimate.PriceBasis!.Note);
    }

    [Fact]
    public void Workspace_one_shot_without_price_appears_in_footer_and_week_list()
    {
        var now = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);
        var calendar = UsageCockpitProjection.Calendar(now, "Etc/UTC", DayOfWeek.Monday);
        var receiptAt = DateTime.SpecifyKind(new DateTime(2026, 11, 16, 0, 30, 0), DateTimeKind.Unspecified);
        var receipt = new OrchestratorLogEntry { Ts = receiptAt, JobId = "one-shot", TokenUsage =
            new OrchestratorTokenUsage { Model = "future-one-shot", InputTokens = 37, OutputTokens = 5 } };
        var sources = new[] { new UsageCostInput(null, "Unattributed one-shot jobs", [receipt],
            new ProjectTokenDataFreshness { Status = "complete" }) };

        Assert.Equal(1, UsageCockpitProjection.Cost(TokenTestServices.Pricing(), calendar, sources, now).UnpricedWeekRuns);
        var row = Assert.Single(TokenPricingEndpoints.SelectUnpricedModels(TokenTestServices.Pricing(), calendar, sources));
        Assert.Equal("future-one-shot", row.Model);
        Assert.Equal(1, row.Calls);
        Assert.Equal(42, row.TotalTokens);
    }

    [Fact]
    public void Workspace_receipt_missing_cache_split_appears_in_footer_and_week_list()
    {
        // A catalogued OpenAI model (has a real price) whose legacy receipt predates
        // cache-split provenance: the footer and the drill-down list must agree that
        // it is unpriced, the same way ReceiptTokenPricing.EstimateRecorded treats it
        // everywhere else in this area.
        var now = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc);
        var calendar = UsageCockpitProjection.Calendar(now, "Etc/UTC", DayOfWeek.Monday);
        var receiptAt = DateTime.SpecifyKind(new DateTime(2026, 11, 16, 0, 30, 0), DateTimeKind.Unspecified);
        var receipt = new OrchestratorLogEntry { Ts = receiptAt, JobId = "legacy-openai", TokenUsage =
            new OrchestratorTokenUsage { Model = "gpt-6-sol", InputTokens = 1000, OutputTokens = 100 } };
        var sources = new[] { new UsageCostInput(null, "Unattributed one-shot jobs", [receipt],
            new ProjectTokenDataFreshness { Status = "complete" }) };

        Assert.Equal(1, UsageCockpitProjection.Cost(TokenTestServices.Pricing(), calendar, sources, now).UnpricedWeekRuns);
        var row = Assert.Single(TokenPricingEndpoints.SelectUnpricedModels(TokenTestServices.Pricing(), calendar, sources));
        Assert.Equal("gpt-6-sol", row.Model);
        Assert.Equal(1, row.Calls);
        Assert.Equal(1100, row.TotalTokens);
    }
    [Fact]
    public void CalculateItems_LabelsIdsAndBareAliasesUseTheSameCatalogPrices()
    {
        var at = new DateTime(2026, 10, 11, 0, 0, 0, DateTimeKind.Utc);
        var rows = TokenPricingEndpoints.CalculateItems(TokenTestServices.Pricing(), new TokenPriceCalculationRequest([
            new("GPT-6 Sol", 1_000_000, 100_000, 0, 0, at, RecordedCostUsd: 2.5m, RecordedModelPriced: true),
            new("gpt-6-sol", 1_000_000, 100_000, 0, 0, at),
            new("Claude Opus 5.5", 1_000_000, 100_000, 0, 0, at),
            new("sonnet", 1_000_000, 100_000, 0, 0, at),
        ]));
        Assert.All(rows, row => Assert.Equal(TokenEconomy.PriceStatus.Resolved, row.Estimate.Status));
        Assert.Equal(rows[0].Estimate.Total, rows[1].Estimate.Total);
        Assert.Equal(ModelIds.Gpt6Sol, rows[0].Estimate.ModelId);
        Assert.Equal(ModelIds.ClaudeOpus55, rows[2].Estimate.ModelId);
        Assert.Equal(ModelIds.ClaudeSonnet5, rows[3].Estimate.ModelId);
        Assert.Equal(2.5m, rows[0].RecordedCostUsd);
    }

    [Theory]
    [InlineData(272_000, 0.10, 10, null)]
    [InlineData(272_001, 0.20, 15, 272_001L)]
    public void CalculateItems_uses_the_inclusive_request_threshold_and_dated_cache_tariff(
        int prompt, double cachedRate, int outputRate, long? tierMin)
    {
        var cutoff = new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc);
        var at = cutoff.AddMilliseconds(1);
        var item = new TokenPriceCalculationItem("gpt-6.1-sol", 1, 100, prompt - 101, 100, at,
            PromptTokens: prompt, CallEvidence: new("standard", cutoff, "12h"));
        var rows = TokenPricingEndpoints.CalculateItems(TokenTestServices.Pricing(), new([
            item with { CallEvidence = item.CallEvidence! with { RequestStartedAt = cutoff.AddTicks(-1) } }, item,
        ]));
        Assert.Equal(TokenEconomy.PriceStatus.UnsupportedCacheRetention, rows[0].Estimate.Status);
        var estimate = rows[1].Estimate;
        Assert.True(estimate.ModelKnown);
        var basis = estimate.PriceBasis!;
        Assert.Equal(cutoff, basis.ValidFrom);
        Assert.Equal(cutoff, basis.PricedAt);
        Assert.Equal("request-start", basis.DateBasis);
        Assert.Equal("standard", basis.ServiceTier);
        Assert.Equal("12h", basis.CacheWritePolicy);
        Assert.Equal(prompt, basis.PromptTokens);
        Assert.Equal(tierMin, basis.PromptTierMinTokens);
        Assert.Equal((decimal)cachedRate, basis.CacheReadPerMillion);
        Assert.Equal(outputRate, basis.OutputPerMillion);
        Assert.Equal(tierMin.HasValue ? 10m : 5m, basis.CacheWritePerMillion);
        Assert.Equal(basis.CacheWritePerMillion / 10_000m, estimate.CacheWriteUsd);
        Assert.Equal(estimate.InputUsd + estimate.CacheReadUsd + estimate.CacheWriteUsd + estimate.OutputUsd, estimate.Total);
        Assert.StartsWith("https://", basis.EvidenceUrl);
    }

    [Fact]
    public void CalculateItems_keeps_the_observed_cache_policy_when_no_cache_was_written()
    {
        var at = new DateTime(2026, 10, 21, 0, 0, 0, DateTimeKind.Utc);
        var rows = TokenPricingEndpoints.CalculateItems(TokenTestServices.Pricing(), new([
            new("gpt-6.1-sol", 1_000, 100, 0, 0, at, PromptTokens: 1_000, CallEvidence: new("standard", at, "12h")),
            new("gpt-6.1-sol", 1_000, 100, 0, 0, at, PromptTokens: 1_000, CallEvidence: new("standard", at, null)),
        ]));
        Assert.Equal(TokenEconomy.PriceStatus.Resolved, rows[0].Estimate.Status);
        Assert.Equal("12h", rows[0].Estimate.PriceBasis!.CacheWritePolicy);
        Assert.Equal("30m", rows[1].Estimate.PriceBasis!.CacheWritePolicy);
        Assert.Equal(rows[1].Estimate.Total, rows[0].Estimate.Total);
    }

    [Fact]
    public void CalculateItems_preserves_call_evidence_gaps_and_known_zero()
    {
        var released = new DateTime(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc);
        var zero = new TokenPriceCalculationItem("gpt-6.2-sol", 0, 0, 0, 0, released, PromptTokens: 0,
            CallEvidence: new("standard"));
        var rows = TokenPricingEndpoints.CalculateItems(TokenTestServices.Pricing(), new([
            zero with { Model = "unknown-model" },
            zero with { InputTokens = 272_001, PromptTokens = 272_001, Model = "gpt-6-sol", CallEvidence = null },
            zero with { CacheReadTokens = null },
            zero with { CallEvidence = new(null) },
            zero with { CallEvidence = new("priority") },
            zero with { RecordedAt = released.AddTicks(-1) },
            zero,
        ]));
        Assert.Equal(new[] { "unknown-model", "unsupported-long-context", "missing-cache-split",
            "unknown-service-tier", "unsupported-service-tier", "NoPriceForDate" },
            rows.Take(6).Select(row => row.Estimate.IncompleteReason));
        Assert.All(rows.Take(6), row => Assert.False(row.Estimate.ModelKnown));
        Assert.Null(rows[2].CacheReadTokens);
        Assert.True(rows[6].Estimate.ModelKnown);
        Assert.Equal(0, rows[6].Estimate.Total);
        Assert.Equal("response-time-fallback", rows[6].Estimate.PriceBasis!.DateBasis);
    }

    [Fact]
    public void Week_list_excludes_old_calls_and_priced_calls_of_the_same_model()
    {
        var now = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
        var calendar = UsageCockpitProjection.Calendar(now, "Etc/UTC", DayOfWeek.Monday);
        var sources = new[] { new UsageCostInput("P1", "One", [
            Receipt("mixed-model", now.AddDays(-8), 100),
            Receipt("mixed-model", now.AddDays(-1), 20),
            Receipt("mixed-model", now, 5),
        ], new ProjectTokenDataFreshness { Status = "complete" }) };
        var rows = TokenPricingEndpoints.SelectUnpricedModels(new DatePricing(now), calendar, sources);
        var row = Assert.Single(rows);
        Assert.Equal("mixed-model", row.Model);
        Assert.Equal(1, row.Calls);
        Assert.Equal(20, row.TotalTokens);
    }

    [Fact]
    public void Workspace_bus_attribution_keeps_unpriced_one_shot_in_project_row()
    {
        var now = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
        var calendar = UsageCockpitProjection.Calendar(now, "Etc/UTC", DayOfWeek.Monday);
        var bus = new WorkspaceBusUsage(new Dictionary<string, IReadOnlyList<OrchestratorLogEntry>>
        { ["P1"] = [Receipt("future-bus-model", now, 17)] }, []);
        var sources = new[] { new UsageCostInput("P1", "One", bus.MergeInto("P1", []),
            new ProjectTokenDataFreshness { Status = "complete" }) };
        Assert.Equal(1, UsageCockpitProjection.Cost(TokenTestServices.Pricing(), calendar, sources, now).UnpricedWeekRuns);
        Assert.Equal(17, Assert.Single(TokenPricingEndpoints.SelectUnpricedModels(
            TokenTestServices.Pricing(), calendar, sources)).TotalTokens);
    }

    [Fact]
    public void Workspace_merge_preserves_sequential_duplicate_and_timestamp_ordering()
    {
        var at = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
        var firstHistorical = Receipt("first", at, 10);
        var secondHistorical = Receipt("second", at, 10);
        var later = Receipt("later", at.AddMinutes(1), 20);
        var historical = new[] { later, firstHistorical, secondHistorical };
        var overlapping = Receipt("workspace-overlap", at, 10);
        var newRow = Receipt("new", at, 15);
        var repeated = Receipt("repeat", at, 15);
        var earlier = Receipt("earlier", at.AddMinutes(-1), 10);
        var withoutUsage = new OrchestratorLogEntry { Ts = at };
        var workspace = new[] { overlapping, newRow, repeated, earlier, withoutUsage, withoutUsage };
        var bus = new WorkspaceBusUsage(new Dictionary<string, IReadOnlyList<OrchestratorLogEntry>>
        { ["P1"] = workspace }, []);
        var expected = workspace.Aggregate((IReadOnlyList<OrchestratorLogEntry>)historical,
            (current, row) => TokenLedgerMerge.WithoutDuplicates(current, [row]));

        var actual = bus.MergeInto("P1", historical);
        Assert.Equal(new[] { earlier, firstHistorical, secondHistorical, newRow, withoutUsage, withoutUsage, later }, actual);
        Assert.Equal(expected, actual);
        Assert.Same(historical, bus.MergeInto("other", historical));
    }

    private static OrchestratorLogEntry Receipt(string model, DateTime at, int input)
        => new() { Ts = at, TokenUsage = new OrchestratorTokenUsage { Model = model, InputTokens = input } };

    private sealed class DatePricing(DateTime pricedAt) : ITokenPricing
    {
        private readonly ITokenPricing _base = TokenTestServices.Pricing();
        public TokenCostEstimate Estimate(string? modelId, long inputTokens, long outputTokens,
            long cacheReadTokens, long cacheCreationTokens, DateTime? recordedAt = null)
            => _base.Estimate("gpt-5.6-sol", inputTokens, outputTokens, cacheReadTokens,
                cacheCreationTokens, recordedAt) with { ModelKnown = recordedAt >= pricedAt };

        public IReadOnlyList<PricedTokenEntry> Price(IReadOnlyList<OrchestratorLogEntry> ledger)
            => ledger.Select(entry => new PricedTokenEntry(entry, entry.TokenUsage is { } usage
                ? Estimate(usage.Model, usage.InputTokens, usage.OutputTokens,
                    usage.CacheReadTokens, usage.CacheCreationTokens, entry.Ts) : null)).ToList();
    }
}
