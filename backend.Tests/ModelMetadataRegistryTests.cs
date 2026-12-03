using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2740 drift guard: <c>ModelMetadataRegistry.NormalizeId</c> resolves a
/// durable receipt's display label back to the catalog id it was formed
/// from, so a receipt that persisted <see cref="ModelMetadata.Label"/>
/// instead of <see cref="ModelMetadata.Id"/> still prices correctly. This
/// only protects models TokenEconomy actually prices. Gemini remains outside
/// this Claude/Codex price-coverage contract.
/// </summary>
public class ModelMetadataRegistryTests
{
    [Fact]
    public void Fable52_retains_its_independent_route_metadata()
    {
        var model = Assert.IsType<ModelMetadata>(ModelMetadataRegistry.Find("claude-fable-5.2"));
        Assert.Equal(ModelIds.ClaudeFable52, model.Id);
        Assert.Equal("anthropic", model.Vendor);
        Assert.Equal(1_000_000L, model.ContextWindow);
        Assert.Equal(128_000L, model.MaximumOutputTokens);
        Assert.Equal("medium", model.DefaultThinkingLevel);
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], model.ThinkingLevels);
        Assert.Null(new ModelMigrationCatalogRegistry().FindMigration(model.Id));
    }

    public static IEnumerable<object[]> PricedEntries() => ModelMetadataRegistry.All
        .Where(entry => TokenEconomy.ModelPriceCatalog.Default.Find(entry.Id) != null)
        .Select(entry => new object[] { entry.Id, entry.Label });

    [Theory]
    [MemberData(nameof(PricedEntries))]
    public void FindByLabel_ResolvesToTheIdTokenEconomyPrices(string id, string label)
    {
        var byLabel = ModelMetadataRegistry.FindByLabel(label);
        Assert.NotNull(byLabel);
        Assert.Equal(id, byLabel!.Id);
        Assert.Equal(id, ModelMetadataRegistry.NormalizeId(label));
    }

    [Fact]
    public void PricedEntries_IsNonEmpty()
    {
        // Guards against the MemberData filter silently matching nothing
        // (e.g. a TokenEconomy package bump that renames every listing).
        Assert.NotEmpty(PricedEntries());
    }

    [Fact]
    public void FindByLabel_IsCaseInsensitive()
    {
        var metadata = ModelMetadataRegistry.FindByLabel("claude sonnet 5");
        Assert.NotNull(metadata);
        Assert.Equal(ModelIds.ClaudeSonnet5, metadata!.Id);
    }

    [Fact]
    public void NormalizeId_ResolvesLabelAliasAndRawIdToTheSameCanonicalId()
    {
        Assert.Equal(ModelIds.ClaudeSonnet46, ModelMetadataRegistry.NormalizeId("Claude Sonnet 4.6"));
        Assert.Equal(ModelIds.ClaudeSonnet46, ModelMetadataRegistry.NormalizeId("claude-sonnet-4.6"));
        Assert.Equal(ModelIds.ClaudeSonnet46, ModelMetadataRegistry.NormalizeId(ModelIds.ClaudeSonnet46));
    }

    [Fact]
    public void NormalizeId_UnknownModel_ReturnsTrimmedInputUnchanged()
    {
        Assert.Equal("some-unlisted-model", ModelMetadataRegistry.NormalizeId(" some-unlisted-model "));
    }

    [Theory]
    [InlineData(CliTypes.Claude, "claude-opus-5.5", ModelIds.ClaudeOpus55)]
    [InlineData(CliTypes.Codex, "GPT-6 Sol", ModelIds.Gpt6Sol)]
    [InlineData(CliTypes.Codex, "GPT-6 Luna", ModelIds.Gpt6Luna)]
    [InlineData(CliTypes.Codex, "GPT-6.1 Sol", ModelIds.Gpt61Sol)]
    [InlineData(CliTypes.Claude, "claude-sonnet-5.5", ModelIds.ClaudeSonnet55)]
    public void NormalizeForCli_canonicalizes_new_model_aliases_and_labels(
        string cli, string value, string expected)
    {
        Assert.Equal(expected, ModelMetadataRegistry.NormalizeForCli(cli, value));
        Assert.Equal(expected, ModelMetadataRegistry.NormalizeId(value));
    }
}
