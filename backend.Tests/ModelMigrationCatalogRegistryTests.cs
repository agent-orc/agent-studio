using AgentStudio.Pipeline;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Coverage for the embedded model-migration catalog (AGT-2716): the version
/// stamp, referential validation, and proposal-detection lookups the card
/// model badge / project pipeline settings / Workspace CLI Management all
/// drive off of via <c>GET /api/cli/model-migrations</c>.
/// </summary>
public sealed class ModelMigrationCatalogRegistryTests
{
    private static ModelMigrationCatalogRegistry BuildEmbedded()
        => new(new EmbeddedModelMigrationCatalogSource());

    [Fact]
    public void EmbeddedCatalog_LoadsWithAVersionAndWikiPath()
    {
        var registry = BuildEmbedded();
        Assert.False(string.IsNullOrWhiteSpace(registry.Catalog.Version));
        Assert.Equal("docs/system/domains/model-routing-policy.md", registry.Catalog.WikiPath);
        Assert.NotEmpty(registry.Catalog.Migrations);
    }

    [Theory]
    [InlineData(ModelIds.ClaudeOpus45, ModelIds.ClaudeOpus56, ModelFamilies.ClaudeOpus, "medium")]
    [InlineData(ModelIds.ClaudeOpus46, ModelIds.ClaudeOpus56, ModelFamilies.ClaudeOpus, "medium")]
    [InlineData(ModelIds.ClaudeOpus47, ModelIds.ClaudeOpus56, ModelFamilies.ClaudeOpus, "medium")]
    [InlineData(ModelIds.ClaudeOpus48, ModelIds.ClaudeOpus56, ModelFamilies.ClaudeOpus, "medium")]
    [InlineData(ModelIds.ClaudeOpus5, ModelIds.ClaudeOpus56, ModelFamilies.ClaudeOpus, "medium")]
    [InlineData(ModelIds.ClaudeSonnet45, ModelIds.ClaudeSonnet56, ModelFamilies.ClaudeSonnet, "medium")]
    [InlineData(ModelIds.ClaudeSonnet46, ModelIds.ClaudeSonnet56, ModelFamilies.ClaudeSonnet, "medium")]
    [InlineData(ModelIds.ClaudeSonnet5, ModelIds.ClaudeSonnet56, ModelFamilies.ClaudeSonnet, "medium")]
    [InlineData(ModelIds.ClaudeOpus55, ModelIds.ClaudeOpus56, ModelFamilies.ClaudeOpus, "medium")]
    [InlineData(ModelIds.ClaudeSonnet55, ModelIds.ClaudeSonnet56, ModelFamilies.ClaudeSonnet, "medium")]
    [InlineData("claude-haiku-4-5-20251001", ModelIds.ClaudeHaiku55, ModelFamilies.ClaudeHaiku, "low")]
    public void Claude_migrations_offer_a_direct_family_upgrade_with_effort(
        string from, string to, string family, string effort)
    {
        var registry = BuildEmbedded();
        var migration = Assert.IsType<ModelMigrationEntry>(registry.FindMigration(from));
        Assert.Equal(to, migration.To);
        Assert.Equal(family, migration.Family);
        Assert.Equal(effort, migration.ThinkingLevel);
        Assert.False(migration.SafeAuto);
        Assert.Null(ModelMigrationPolicy.DecideAutoMigration(false, from, true, registry));
    }

    [Fact]
    public void FindMigration_Gpt54Mini_HasNoEntry()
    {
        // Whether the cheap tier should leave gpt-mini for Sonnet is a Token
        // Economy decision, not a family-generation rule (model-routing-policy.md).
        var registry = BuildEmbedded();
        Assert.Null(registry.FindMigration(ModelIds.Gpt54Mini));
    }

    [Theory]
    [InlineData(ModelIds.Gpt56Sol, ModelIds.Gpt62Sol)]
    [InlineData(ModelIds.Gpt56Luna, ModelIds.Gpt62Sol)]
    public void New_generations_are_proposed_but_never_auto_applied(string oldId, string newId)
    {
        var registry = BuildEmbedded();
        var proposal = registry.FindMigration(oldId);
        Assert.NotNull(proposal);
        Assert.Equal(newId, proposal.To);
        Assert.False(proposal.SafeAuto);
        Assert.Null(ModelMigrationPolicy.DecideAutoMigration(false, oldId, true, registry));
    }

    [Fact]
    public void FindMigration_UnknownModel_ReturnsNull()
    {
        var registry = BuildEmbedded();
        Assert.Null(registry.FindMigration("not-a-real-model"));
        Assert.Null(registry.FindMigration(null));
        Assert.Null(registry.FindMigration("  "));
    }

    [Fact]
    public void Validate_RejectsMissingVersion()
    {
        var doc = new ModelMigrationCatalogDocument
        {
            Version = "",
            WikiPath = "docs/system/domains/model-routing-policy.md",
        };
        Assert.Throws<InvalidOperationException>(() => new ModelMigrationCatalogRegistry(new FixedSource(doc)));
    }

    [Fact]
    public void Validate_RejectsDuplicateFromIds()
    {
        var doc = new ModelMigrationCatalogDocument
        {
            Version = "test",
            WikiPath = "docs/system/domains/model-routing-policy.md",
            Migrations =
            [
                new ModelMigrationEntry { From = "a", To = "b", Family = "f", SafeAuto = true, Reason = "r" },
                new ModelMigrationEntry { From = "a", To = "c", Family = "f", SafeAuto = true, Reason = "r" },
            ],
        };
        Assert.Throws<InvalidOperationException>(() => new ModelMigrationCatalogRegistry(new FixedSource(doc)));
    }

    [Fact]
    public void Validate_RejectsSelfMigration()
    {
        var doc = new ModelMigrationCatalogDocument
        {
            Version = "test",
            WikiPath = "docs/system/domains/model-routing-policy.md",
            Migrations = [new ModelMigrationEntry { From = "a", To = "a", Family = "f", SafeAuto = true, Reason = "r" }],
        };
        Assert.Throws<InvalidOperationException>(() => new ModelMigrationCatalogRegistry(new FixedSource(doc)));
    }

    private sealed class FixedSource(ModelMigrationCatalogDocument document) : IModelMigrationCatalogSource
    {
        public ModelMigrationCatalogDocument Load() => document;
    }
}
