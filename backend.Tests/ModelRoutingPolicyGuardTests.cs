using AgentStudio.Pipeline;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: policy version dates are catalogue identities, never compared with current time.

/// <summary>
/// AGT-2808: economy mode must never route bug/feature cards onto a Haiku-class
/// model via the positional catalogue fallback, and Recommend() must never
/// leave ThinkingLevel null.
/// </summary>
public sealed class ModelRoutingPolicyGuardTests
{
    private static readonly CliModelCatalog ClaudeCatalogue = new()
    {
        Source = "test-claude",
        FetchedAt = DateTime.UnixEpoch,
        Models =
        [
            ClaudeModel("claude-haiku-4-5", "medium"),
            ClaudeModel("claude-sonnet-5", "low", "medium", "high"),
            ClaudeModel("claude-opus-5", "low", "medium", "high", "xhigh"),
        ],
    };

    private static readonly CliModelCatalog GptCatalogue = new()
    {
        Source = "test-gpt",
        FetchedAt = DateTime.UnixEpoch,
        Models =
        [
            GptModel("gpt-6-sol", "low", "medium", "high", "xhigh", "max", "ultra"),
            GptModel("gpt-6-luna", "low", "medium", "high", "xhigh", "max"),
            GptModel("gpt-5.6-luna", "medium"),
            GptModel("gpt-5.6-sol", "low", "medium", "high", "xhigh"),
            GptModel("gpt-5.6-terra", "medium"),
        ],
    };

    /// <summary>A codex-cli older than 0.155.0: no GPT-6 model in discovery.</summary>
    private static readonly CliModelCatalog Gpt56OnlyCatalogue = new()
    {
        Source = "test-gpt56",
        FetchedAt = DateTime.UnixEpoch,
        Models =
        [
            GptModel("gpt-5.5", "low", "medium", "high", "xhigh"),
            GptModel("gpt-5.6-luna", "low", "medium"),
            GptModel("gpt-5.6-sol", "low", "medium", "high", "xhigh"),
            GptModel("gpt-5.6-terra", "medium"),
        ],
    };

    [Theory]
    [InlineData(TaskTypes.Feature)]
    [InlineData(TaskTypes.Bug)]
    public void EconomyModeNeverRoutesClaudeCardsToHaiku(string taskType)
    {
        var registry = new ModelRoutingPolicyRegistry();
        var recommendation = registry.Recommend(taskType, ClaudeCatalogue, economyMode: true);

        Assert.NotEqual("claude-haiku-4-5", recommendation.Model, StringComparer.OrdinalIgnoreCase);

        var sonnetLowRank = TierRank(registry, "sonnet-low");
        var selectedRank = TierRank(registry, recommendation.Tier);
        Assert.True(selectedRank >= sonnetLowRank,
            $"selected tier '{recommendation.Tier}' fell below the sonnet-low floor");
    }

    public static IEnumerable<object[]> TaskTypeEconomyCatalogueMatrix()
    {
        foreach (var taskType in TaskTypes.All)
        foreach (var economyMode in new[] { true, false })
        foreach (var catalogue in new[] { ClaudeCatalogue, GptCatalogue })
            yield return [taskType, economyMode, catalogue];
    }

    [Theory]
    [MemberData(nameof(TaskTypeEconomyCatalogueMatrix))]
    public void RecommendNeverLeavesThinkingLevelNull(string taskType, bool economyMode, CliModelCatalog catalogue)
    {
        var registry = new ModelRoutingPolicyRegistry();
        var recommendation = registry.Recommend(taskType, catalogue, economyMode);

        Assert.False(string.IsNullOrWhiteSpace(recommendation.ThinkingLevel));
    }

    [Fact]
    public void PolicyDocumentLoadsAndValidates()
    {
        var registry = new ModelRoutingPolicyRegistry();
        Assert.NotEmpty(registry.Policy.Tiers);
        Assert.True(registry.Policy.Tiers.Any(t => t.Id == "sonnet-low"));
        var astra = registry.ProviderRejectionFallback(CliTypes.Codex, ModelIds.Gpt6Astra);
        Assert.Equal(ModelIds.Gpt62Sol, astra!.ToModel);
        Assert.Equal(ModelIds.ClaudeOpus5,
            registry.ProviderRejectionFallback(CliTypes.Claude, ModelIds.ClaudeOpus55)!.ToModel);
        foreach (var model in new[] { ModelIds.Gpt6Sol, ModelIds.Gpt6Luna, ModelIds.Gpt61Sol, ModelIds.Gpt62Astra })
            Assert.Equal(ModelIds.Gpt62Sol, registry.ProviderRejectionFallback(CliTypes.Codex, model)!.ToModel);
        Assert.Null(registry.ProviderRejectionFallback(CliTypes.Codex, ModelIds.Gpt62Sol));
        Assert.Equal(ModelIds.ClaudeSonnet5,
            registry.ProviderRejectionFallback(CliTypes.Claude, ModelIds.ClaudeSonnet55)!.ToModel);
        Assert.Equal(ModelIds.ClaudeOpus55,
            registry.ProviderRejectionFallback(CliTypes.Claude, ModelIds.ClaudeOpus56)!.ToModel);
        Assert.Equal(ModelIds.ClaudeSonnet55,
            registry.ProviderRejectionFallback(CliTypes.Claude, "claude-sonnet-5.6")!.ToModel);
    }

    [Fact]
    public void Only_the_5_6_siblings_are_older_release_siblings()
    {
        var registry = new ModelRoutingPolicyRegistry();

        Assert.Equal(ModelIds.ClaudeOpus55, registry.OlderReleaseSibling(CliTypes.Claude, ModelIds.ClaudeOpus56));
        Assert.Equal(ModelIds.ClaudeSonnet55, registry.OlderReleaseSibling(CliTypes.Claude, ModelIds.ClaudeSonnet56));
        // Opus 5 and Haiku 4.5 have no CLI floor: their siblings stay provider-refusal fallbacks only.
        Assert.Null(registry.OlderReleaseSibling(CliTypes.Claude, ModelIds.ClaudeOpus55));
        Assert.Null(registry.OlderReleaseSibling(CliTypes.Claude, ModelIds.ClaudeSonnet55));
        Assert.Null(registry.OlderReleaseSibling(CliTypes.Claude, ModelIds.ClaudeHaiku55));
        Assert.Null(registry.OlderReleaseSibling(CliTypes.Codex, ModelIds.Gpt62Astra));
    }

    [Theory]
    [InlineData(TaskTypes.Feature, "Add a settings panel", ModelIds.ClaudeSonnet55, "medium")]
    [InlineData(TaskTypes.Bug, "Prevent stale-write data-loss", ModelIds.ClaudeOpus55, "high")]
    public void Claude_qualification_on_a_cli_without_5_6_keeps_the_effort_on_5_5(
        string type, string title, string id, string effort)
    {
        var full = ClaudeModelDiscovery.FallbackCatalog(includeVersionGated: true);
        var catalogue = new CliModelCatalog
        {
            Source = full.Source,
            FetchedAt = full.FetchedAt,
            Models = [.. full.Models.Where(model => model.Id is not (ModelIds.ClaudeOpus56 or ModelIds.ClaudeSonnet56))],
        };

        var route = new ModelRoutingPolicyRegistry().Recommend(type, catalogue, economyMode: false, title: title);

        Assert.Equal(id, route.Model);
        Assert.Equal(effort, route.ThinkingLevel);
    }

    [Fact]
    public void Policy_rebases_automatic_Codex_tiers_and_records_Astra_as_strong()
    {
        var registry = new ModelRoutingPolicyRegistry();
        string ModelOf(string tier) => registry.Policy.Tiers.Single(t => t.Id == tier).Model;

        Assert.Equal("2026-12-21", registry.Policy.Version);
        Assert.Equal(6, registry.Policy.Tiers.Count);
        Assert.Equal(ModelIds.Gpt62Sol, ModelOf("luna-medium"));
        Assert.Equal(ModelIds.Gpt62Sol, ModelOf("sonnet-low"));
        Assert.Equal(ModelIds.Gpt62Sol, ModelOf("terra-medium"));
        Assert.Equal(ModelIds.Gpt62Sol, ModelOf("sol-medium"));
        Assert.Equal(ModelIds.Gpt62Sol, ModelOf("sol-high"));
        Assert.Equal(ModelIds.Gpt62Astra, ModelOf("astra-high"));
        Assert.All(registry.Policy.Tiers, tier => Assert.Contains(tier.ThinkingLevel, new[] { "low", "medium", "high" }));
        Assert.Equal("sonnet-low", registry.Policy.TaskTypeDefaults[TaskTypes.Feature].EconomyFloorTier);
        Assert.Equal("terra-medium", registry.Policy.TaskTypeDefaults[TaskTypes.Bug].HardFloorTier);
    }

    [Theory]
    [InlineData(TaskTypes.Feature)]
    [InlineData(TaskTypes.Bug)]
    public void New_feature_and_bug_cards_route_to_gpt62_sol_medium(string taskType)
    {
        var registry = new ModelRoutingPolicyRegistry();
        var codex = registry.Recommend(taskType, GptCatalogue, economyMode: false);
        var claude = registry.Recommend(taskType, ClaudeCatalogue, economyMode: false);

        Assert.Equal("sol-medium", codex.Tier);
        Assert.Equal(ModelIds.Gpt62Sol, codex.Model);
        Assert.Equal("medium", codex.ThinkingLevel);
        Assert.Equal("2026-12-21", codex.PolicyVersion);
        // The Anthropic override for Sol/medium is the same Sonnet 5/medium route Terra used.
        Assert.Equal("sol-medium", claude.Tier);
        Assert.Equal(ModelIds.ClaudeSonnet5, claude.Model);
        Assert.Equal("medium", claude.ThinkingLevel);
    }

    [Fact]
    public void Chore_cards_route_to_gpt62_sol_medium()
    {
        var recommendation = new ModelRoutingPolicyRegistry()
            .Recommend(TaskTypes.Chore, GptCatalogue, economyMode: false);

        Assert.Equal("luna-medium", recommendation.Tier);
        Assert.Equal(ModelIds.Gpt62Sol, recommendation.Model);
    }

    [Theory]
    [InlineData(TaskTypes.Chore, "Small cleanup", ModelIds.ClaudeHaiku55, "low")]
    [InlineData(TaskTypes.Feature, "Add a settings panel", ModelIds.ClaudeSonnet56, "medium")]
    [InlineData(TaskTypes.Bug, "Prevent stale-write data-loss", ModelIds.ClaudeOpus56, "high")]
    public void Claude_qualification_uses_the_current_available_tier(string type, string title, string id, string effort)
    {
        var catalogue = ClaudeModelDiscovery.FallbackCatalog(includeVersionGated: true);
        var route = new ModelRoutingPolicyRegistry().Recommend(type, catalogue, economyMode: false, title: title);
        Assert.Equal(id, route.Model);
        Assert.Equal(effort, route.ThinkingLevel);
    }

    [Fact]
    public void Economy_mode_lowers_a_feature_card_one_step_to_terra_not_below_its_floor()
    {
        var recommendation = new ModelRoutingPolicyRegistry()
            .Recommend(TaskTypes.Feature, GptCatalogue, economyMode: true);

        Assert.True(recommendation.EconomyDowngraded);
        Assert.Equal("terra-medium", recommendation.Tier);
        Assert.Equal(ModelIds.Gpt62Sol, recommendation.Model);
    }

    [Theory]
    [InlineData(TaskTypes.Chore)]
    [InlineData(TaskTypes.Feature)]
    [InlineData(TaskTypes.Bug)]
    public void A_stale_catalogue_keeps_the_standard_policy_route(string taskType)
    {
        var recommendation = new ModelRoutingPolicyRegistry()
            .Recommend(taskType, Gpt56OnlyCatalogue, economyMode: false);

        Assert.Equal(ModelIds.Gpt62Sol, recommendation.Model);
        Assert.Equal("medium", recommendation.ThinkingLevel);
    }

    [Fact]
    public void ProviderRejectionFallback_ResolvesRegisteredModelAlias()
    {
        var registry = new ModelRoutingPolicyRegistry();

        var fallback = registry.ProviderRejectionFallback(CliTypes.Claude, "claude-opus-5.5");

        Assert.NotNull(fallback);
        Assert.Equal(ModelIds.ClaudeOpus55, fallback.FromModel);
        Assert.Equal(ModelIds.ClaudeOpus5, fallback.ToModel);
    }

    [Fact]
    public void Provider_rejection_sibling_must_clear_the_cards_correctness_floor()
    {
        var registry = new ModelRoutingPolicyRegistry();
        var critical = registry.CorrectnessFloor(
            TaskTypes.Bug,
            "Protect distributed lease ownership",
            "Prevent stale-write data-loss in the runner.");

        Assert.Equal("sol-high", critical!.Id);
        Assert.True(registry.RouteMeetsFloor(ModelIds.Gpt62Sol, "high", critical));
        Assert.True(registry.RouteMeetsFloor(ModelIds.Gpt62Astra, "high", critical));
        Assert.True(registry.RouteMeetsFloor(ModelIds.Gpt6Sol, "xhigh", critical));
        Assert.False(registry.RouteMeetsFloor(ModelIds.Gpt6Sol, "medium", critical));
        // The declared gpt-5.6 sibling inherits the GPT-6 tier it replaces.
        Assert.True(registry.RouteMeetsFloor(ModelIds.Gpt56Sol, "xhigh", critical));
        Assert.False(registry.RouteMeetsFloor(ModelIds.Gpt56Sol, "medium", critical));
        Assert.False(registry.RouteMeetsFloor(ModelIds.Gpt56Luna, "max", critical));
    }

    // AGT-4659 (research AGT-4646): coding defaults to gpt-6.2-sol medium,
    // a card the intake marks as large gets gpt-6.2-sol high, and astra-high
    // is never chosen automatically.
    [Theory]
    [InlineData(TaskTypes.Chore, TaskComplexity.Small, "luna-medium", "medium")]
    [InlineData(TaskTypes.Bug, TaskComplexity.Small, "sol-medium", "medium")]
    [InlineData(TaskTypes.Feature, TaskComplexity.Small, "sol-medium", "medium")]
    [InlineData(TaskTypes.Chore, TaskComplexity.Large, "sol-high", "high")]
    [InlineData(TaskTypes.Bug, TaskComplexity.Large, "sol-high", "high")]
    [InlineData(TaskTypes.Feature, TaskComplexity.Large, "sol-high", "high")]
    public void Coding_tier_follows_task_type_and_estimated_size(
        string taskType, TaskComplexity size, string tier, string thinking)
    {
        var recommendation = new ModelRoutingPolicyRegistry()
            .Recommend(taskType, GptCatalogue, economyMode: false, estimatedSize: size);

        Assert.Equal(tier, recommendation.Tier);
        Assert.Equal(ModelIds.Gpt62Sol, recommendation.Model);
        Assert.Equal(thinking, recommendation.ThinkingLevel);
    }

    [Fact]
    public void Intake_large_tag_marks_the_estimated_size()
    {
        var registry = new ModelRoutingPolicyRegistry();
        Assert.Equal(ModelRoutingPolicyRegistry.LargeEstimate, registry.EstimateSizeFromSavedTags(["area-x", "size-large"]));
        Assert.Equal(ModelRoutingPolicyRegistry.SmallEstimate, registry.EstimateSizeFromSavedTags(["area-x"]));
        Assert.Equal(ModelRoutingPolicyRegistry.SmallEstimate, registry.EstimateSizeFromSavedTags(null));
        // Routing reads only the persisted intake field, never raw tags.
        Assert.Equal(TaskComplexity.Large, ModelRoutingPolicyRegistry.EstimatedSize(new TaskInfo { EstimatedSize = "large" }));
        Assert.Equal(TaskComplexity.Small, ModelRoutingPolicyRegistry.EstimatedSize(new TaskInfo { Tags = ["size-large"] }));
        Assert.Equal(TaskComplexity.Small, ModelRoutingPolicyRegistry.EstimatedSize(new TaskInfo()));
    }

    public static IEnumerable<object[]> AutomaticEscalationMatrix()
    {
        string[] texts =
        [
            "",
            "Protect distributed lease ownership against stale-write data-loss and a security P0.",
            "Schema migration across frontend, backend, runner and database.",
        ];
        foreach (var taskType in TaskTypes.All)
        foreach (var size in new[] { TaskComplexity.Small, TaskComplexity.Large })
        foreach (var economyMode in new[] { true, false })
        foreach (var text in texts)
            yield return [taskType, size, economyMode, text];
    }

    [Theory]
    [MemberData(nameof(AutomaticEscalationMatrix))]
    public void Astra_high_is_never_reached_automatically(
        string taskType, TaskComplexity size, bool economyMode, string text)
    {
        var registry = new ModelRoutingPolicyRegistry();
        var recommendation = registry.Recommend(taskType, GptCatalogue, economyMode, "Card", text, size);

        Assert.NotEqual("astra-high", recommendation.Tier);
        Assert.NotEqual(ModelIds.Gpt62Astra, recommendation.Model);
        Assert.NotEqual("astra-high", recommendation.CorrectnessFloorTier);
        Assert.NotEqual("astra-high", registry.CorrectnessFloor(taskType, "Card", text)?.Id);
        Assert.True(registry.IsPinOnly("astra-high"));
    }

    [Fact]
    public void A_policy_that_routes_to_a_pin_only_tier_does_not_load()
    {
        var policy = new ModelRoutingPolicyRegistry().Policy;
        var broken = policy with
        {
            TaskTypeDefaults = new Dictionary<string, ModelRoutingTaskTypeDefault>(policy.TaskTypeDefaults)
            {
                [TaskTypes.Bug] = policy.TaskTypeDefaults[TaskTypes.Bug] with { LargeCardTier = "astra-high" },
            },
        };
        Assert.Throws<InvalidOperationException>(() => new ModelRoutingPolicyRegistry(broken));
    }

    [Fact]
    public void MalformedPolicyStillThrows()
    {
        var malformed = new ModelRoutingPolicyDocument
        {
            Version = "",
            WikiPath = "docs/x.md",
            Tiers = [],
        };
        Assert.Throws<InvalidOperationException>(() => new ModelRoutingPolicyRegistry(malformed));
    }

    private static int TierRank(ModelRoutingPolicyRegistry registry, string tierId)
        => registry.Policy.Tiers.First(t => string.Equals(t.Id, tierId, StringComparison.OrdinalIgnoreCase)).Rank;

    private static CliModelInfo ClaudeModel(string id, params string[] levels) => new()
    {
        Id = id,
        Label = id,
        Vendor = "anthropic",
        Available = true,
        ThinkingLevels = levels.ToList(),
        DefaultThinkingLevel = levels.FirstOrDefault(),
    };

    private static CliModelInfo GptModel(string id, params string[] levels) => new()
    {
        Id = id,
        Label = id,
        Vendor = "openai",
        Available = true,
        ThinkingLevels = levels.ToList(),
        DefaultThinkingLevel = levels.FirstOrDefault(),
    };
}
