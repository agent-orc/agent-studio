using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Serializes every test that reads or writes the process-global vendor
/// availability publication (<see cref="ModelMetadataRegistry.SetDetectedVendorAvailability"/>),
/// same rationale as <see cref="CodexDetectedDefaultCollection"/>.
/// </summary>
[CollectionDefinition(ModelFamilyResolverCollection.Name, DisableParallelization = true)]
public sealed class ModelFamilyResolverCollection
{
    public const string Name = "ModelFamilyResolver";
}

/// <summary>
/// Coverage for <see cref="ModelFamilyResolver"/> (AGT-2716): resolves the
/// newest available model per family from live-discovered vendor availability,
/// falling back to the static registry's Available/Deprecated flags and
/// declared (newest-first) generation order when discovery has not run.
/// </summary>
[Collection(ModelFamilyResolverCollection.Name)]
public sealed class ModelFamilyResolverTests : IDisposable
{
    public ModelFamilyResolverTests() => ModelMetadataRegistry.ClearDetectedVendorAvailability();

    public void Dispose()
    {
        ModelMetadataRegistry.ClearDetectedVendorAvailability();
        ModelMetadataRegistry.SetDetectedCodexDefault(null);
    }

    [Theory]
    [InlineData(ModelFamilies.ClaudeHaiku, ModelIds.ClaudeHaiku55)]
    [InlineData(ModelFamilies.ClaudeSonnet, ModelIds.ClaudeSonnet56)]
    [InlineData(ModelFamilies.ClaudeOpus, ModelIds.ClaudeOpus56)]
    public void Claude_defaults_to_the_current_family_member_before_discovery(string family, string model)
        => Assert.Equal(model, ModelFamilyResolver.Resolve(family));

    [Theory]
    [InlineData(ModelFamilies.ClaudeHaiku, ModelIds.ClaudeHaiku55, ModelIds.ClaudeHaiku45)]
    [InlineData(ModelFamilies.ClaudeSonnet, ModelIds.ClaudeSonnet55, ModelIds.ClaudeSonnet5)]
    [InlineData(ModelFamilies.ClaudeOpus, ModelIds.ClaudeOpus55, ModelIds.ClaudeOpus5)]
    [InlineData(ModelFamilies.ClaudeSonnet, ModelIds.ClaudeSonnet56, ModelIds.ClaudeSonnet55)]
    [InlineData(ModelFamilies.ClaudeOpus, ModelIds.ClaudeOpus56, ModelIds.ClaudeOpus55)]
    public void Claude_discovery_can_promote_or_retain_each_family(string family, string current, string legacy)
    {
        ModelMetadataRegistry.SetDetectedVendorAvailability("anthropic", [legacy, ModelIds.ClaudeFable52]);
        Assert.Equal(legacy, ModelFamilyResolver.Resolve(family));

        ModelMetadataRegistry.SetDetectedVendorAvailability("anthropic", [legacy, current, ModelIds.ClaudeFable52]);
        Assert.Equal(current, ModelFamilyResolver.Resolve(family));
    }

    [Fact]
    public void ClaudeSonnet_FollowsLiveCatalog_WhenNewestGenerationIsMissingFromIt()
    {
        // Simulate a live Claude catalog (e.g. a stale CLI) that has not
        // caught up to sonnet-5 yet: discovery only reports the older members.
        ModelMetadataRegistry.SetDetectedVendorAvailability(
            "anthropic", [ModelIds.ClaudeOpus5, ModelIds.ClaudeSonnet46, ModelIds.ClaudeSonnet45, ModelIds.ClaudeHaiku45]);

        Assert.Equal(ModelIds.ClaudeSonnet46, ModelFamilyResolver.Resolve(ModelFamilies.ClaudeSonnet));
    }

    [Fact]
    public void ClaudeOpus_FallsBackToNewestDeclaredMember_WhenLiveCatalogReportsNoFamilyMemberAtAll()
    {
        // Discovery ran (vendor key present) but somehow reported nothing for
        // this family (e.g. a transient parse failure) - the resolver must
        // still return a usable id rather than throwing or returning null.
        ModelMetadataRegistry.SetDetectedVendorAvailability("anthropic", [ModelIds.ClaudeSonnet5]);

        Assert.Equal(ModelIds.ClaudeOpus56, ModelFamilyResolver.Resolve(ModelFamilies.ClaudeOpus));
    }

    [Fact]
    public void GptMiniCompatibilityFamily_ResolvesToStandardCodex()
    {
        Assert.Equal(ModelIds.Gpt62Sol, ModelFamilyResolver.Resolve(ModelFamilies.GptMini));
    }

    [Fact]
    public void GptFlagship_UsesGpt62Sol_WhenNothingDetected()
    {
        ModelMetadataRegistry.SetDetectedCodexDefault(null);
        Assert.Equal(ModelIds.Gpt62Sol, ModelFamilyResolver.Resolve(ModelFamilies.GptFlagship));
    }

    [Fact]
    public void GptFlagship_UsesStandardCodexDespiteLocalDiscovery()
    {
        ModelMetadataRegistry.SetDetectedCodexDefault(ModelIds.Gpt56Sol);
        Assert.Equal(ModelIds.Gpt62Sol, ModelFamilyResolver.Resolve(ModelFamilies.GptFlagship));
        Assert.Equal(
            ModelMetadataRegistry.DefaultForCli(CliTypes.Codex),
            ModelFamilyResolver.Resolve(ModelFamilies.GptFlagship));
    }

    [Fact]
    public void Resolve_UnknownFamily_Throws()
    {
        Assert.Throws<ArgumentException>(() => ModelFamilyResolver.Resolve("claude-fable"));
    }

    [Fact]
    public void RuntimeDefaultsThatUsedToHardcodeHaiku_NowResolveViaTheFamily()
    {
        Assert.Equal(ModelIds.ClaudeHaiku55, OrchestratorRunner.DefaultModel);
        Assert.Equal(ModelIds.ClaudeSonnet56, AgentStudio.Docs.WikiMaintenanceModelService.DefaultModel);
        Assert.Equal(ModelIds.ClaudeOpus56, AgentStudio.Cli.GenericCliExecutionService.DefaultOpusModel);
        Assert.Equal(ModelIds.Gpt62Sol, AgentStudio.Pipeline.PipelineStepModelDefaults.SupportModel);
        Assert.Equal(ModelIds.Gpt62Sol, AgentStudio.Drift.DriftPostStepRunner.DefaultModel);
    }
}
