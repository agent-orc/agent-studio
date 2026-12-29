using AgentStudio.Cli;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ModelEquivalenceCatalogNewModelsTests
{
    [Theory]
    [InlineData(ModelIds.ClaudeOpus56, 4, 20)]
    [InlineData(ModelIds.ClaudeSonnet56, 2, 10)]
    [InlineData(ModelIds.Gpt62Sol, 2, 10)]
    public void Current_models_have_published_prices_and_only_explicit_provider_pairs(string model, int input, int output)
    {
        var pricing = TokenTestServices.Pricing();
        // clock-independent: the pricing request uses the catalogue snapshot date.
        var at = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);
        var estimate = pricing.Estimate(model, 100_000, 10_000, 0, 0, at);
        Assert.Equal((decimal)input, estimate.PriceBasis!.InputPerMillion);
        Assert.Equal((decimal)output, estimate.PriceBasis.OutputPerMillion);
        var catalogue = new ModelEquivalenceCatalog(pricing);
        if (model == ModelIds.Gpt62Sol)
        {
            var route = catalogue.TryGetRoute(CliTypes.Codex, model, "medium", CliTypes.Claude);
            Assert.NotNull(route);
            Assert.Equal(ModelIds.ClaudeSonnet5, route.ToModel);
            Assert.Equal("high", route.ToThinkingLevel);
        }
        else
        {
            Assert.DoesNotContain(catalogue.Routes, route => route.FromModel == model || route.ToModel == model);
        }
    }

    [Theory]
    [InlineData(ModelIds.ClaudeOpus55)]
    [InlineData(ModelIds.ClaudeHaiku55)]
    public void A_new_model_cannot_inherit_unpublished_predecessor_equivalence(string model)
    {
        var catalogue = new ModelEquivalenceCatalog(TokenTestServices.Pricing());
        Assert.Null(catalogue.TryGetRoute(CliTypes.Claude, model, "low", CliTypes.Codex));
        Assert.DoesNotContain(catalogue.Routes, route => route.FromModel == model || route.ToModel == model);
    }
}
