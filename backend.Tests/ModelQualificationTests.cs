using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AgentStudio.Runner;

namespace AgentStudio.Tests;

public sealed class ModelQualificationTests
{
    private static readonly CliModelCatalog Catalogue = new()
    {
        Source = "test-live-catalogue",
        FetchedAt = DateTime.UnixEpoch,
        Models =
        [
            Model("gpt-6-sol", "low", "medium", "high", "xhigh", "max", "ultra"),
            Model("gpt-6-luna", "low", "medium", "high", "xhigh", "max"),
            Model("gpt-5.6-sol", "medium", "high", "xhigh"),
            Model("gpt-5.6-terra", "medium"),
            Model("gpt-5.6-luna", "medium"),
            Model("gpt-6.2-sol", "low", "medium", "high", "xhigh", "max", "ultra"),
            Model("gpt-6.2-astra", "low", "medium", "high", "xhigh", "max", "ultra"),
            Model("gpt-6.3-astra", "low", "medium", "high", "xhigh", "max", "ultra"),
        ],
    };

    [Theory]
    [InlineData(ModelIds.Gpt62Sol, "low")]
    [InlineData(ModelIds.Gpt62Sol, "medium")]
    [InlineData(ModelIds.Gpt62Sol, "high")]
    [InlineData(ModelIds.Gpt62Sol, "xhigh")]
    [InlineData(ModelIds.Gpt62Sol, "max")]
    [InlineData(ModelIds.Gpt62Sol, "ultra")]
    [InlineData(ModelIds.Gpt62Astra, "low")]
    [InlineData(ModelIds.Gpt62Astra, "ultra")]
    public void Gpt62ExplicitPin_WinsQualificationAtItsLevel(string model, string level)
    {
        var task = Task("gpt62-design", TaskTypes.Feature, modelExplicit: true, thinkingExplicit: true) with
        { Model = model, ThinkingLevel = level };

        var result = Service(economyMode: true).Qualify(task, "Build an interactive deployment view.", Catalogue, []);

        Assert.Equal(model, result.SelectedModel);
        Assert.Equal(level, result.SelectedThinkingLevel);
        Assert.Equal("task-override", result.SelectionSource);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("high")]
    [InlineData("xhigh")]
    [InlineData("max")]
    public void Fable52ExplicitPin_WinsQualification(string level)
    {
        var task = Task("fable-ui", TaskTypes.Feature, modelExplicit: true, thinkingExplicit: true) with
        { CliType = CliTypes.Claude, Model = ModelIds.ClaudeFable52, ThinkingLevel = level };
        var result = Service(economyMode: true).Qualify(task, "Build an interactive deployment view.", ClaudeModelDiscovery.FallbackCatalog(), []);
        Assert.Equal(ModelIds.ClaudeFable52, result.SelectedModel);
        Assert.Equal(level, result.SelectedThinkingLevel);
        Assert.Equal("task-override", result.SelectionSource);
    }

    [Theory]
    [InlineData("low")]
    [InlineData("medium")]
    [InlineData("ultra")]
    public void Gpt63AstraExplicitPin_WinsQualificationAtItsLevel(string level)
    {
        var task = Task("gpt63-design", TaskTypes.Feature, modelExplicit: true, thinkingExplicit: true) with
        { Model = ModelIds.Gpt63Astra, ThinkingLevel = level };

        var result = Service(economyMode: true).Qualify(task, "Build an interactive deployment view.", Catalogue, []);

        Assert.Equal(ModelIds.Gpt63Astra, result.SelectedModel);
        Assert.Equal(level, result.SelectedThinkingLevel);
        Assert.Equal("task-override", result.SelectionSource);
    }

    [Fact]
    public void Gpt63AstraIsNeverAPolicyRecommendation()
    {
        foreach (var type in new[] { TaskTypes.Feature, TaskTypes.Bug })
        {
            foreach (var economy in new[] { false, true })
            {
                var task = Task($"gpt63-policy-{type}-{economy}", type, modelExplicit: false, thinkingExplicit: false);
                var result = Service(economyMode: economy).Qualify(task, "Add a bounded settings panel.", Catalogue, []);
                Assert.NotEqual(ModelIds.Gpt63Astra, result.RecommendedModel);
                Assert.NotEqual(ModelIds.Gpt63Astra, result.SelectedModel);
            }
        }
    }

    [Theory]
    [InlineData("Add a bounded settings panel.", ModelIds.ClaudeOpus56, "medium")]
    [InlineData("Prevent a stale-write data-loss race.", ModelIds.ClaudeOpus56, "high")]
    public void ClaudeFeatureCardUsesTheDialAndCorrectnessFloor(string prompt, string model, string effort)
    {
        var task = Task("claude-feature", TaskTypes.Feature, modelExplicit: false, thinkingExplicit: false) with
        { CliType = CliTypes.Claude, Model = null, ThinkingLevel = null };

        var result = Service(economyMode: false).Qualify(task, prompt,
            ClaudeModelDiscovery.FallbackCatalog(includeVersionGated: true), []);

        Assert.Equal(model, result.RecommendedModel);
        Assert.Equal(effort, result.RecommendedThinkingLevel);
        Assert.Equal(model, result.SelectedModel);
        Assert.Equal("effort-dial", result.SelectionSource);
    }

    [Fact]
    public void SolIsRecommendedAndAstraRequiresAnExplicitPin()
    {
        foreach (var type in new[] { TaskTypes.Feature, TaskTypes.Bug })
        {
            var task = Task("gpt62-policy-" + type, type, modelExplicit: false, thinkingExplicit: false);
            var result = Service(economyMode: false).Qualify(task, "Add a bounded settings panel.", Catalogue, []);
            Assert.Equal(ModelIds.Gpt62Sol, result.RecommendedModel);
            Assert.Equal(ModelIds.Gpt62Sol, result.SelectedModel);
        }
    }

    [Fact]
    public void NewFeatureWithoutExplicitSelectionGetsDialEvidence()
    {
        var service = Service(economyMode: false);
        var task = Task("feature-default", TaskTypes.Feature, modelExplicit: false, thinkingExplicit: false);

        var result = service.Qualify(task, "Add a bounded settings panel.", Catalogue, []);

        Assert.Equal(50, result.Dial?.Position);
        Assert.Equal("feature-logic", result.Dial?.WorkClass);
        Assert.Equal(ModelIds.Gpt62Sol, result.RecommendedModel);
        Assert.Equal("medium", result.RecommendedThinkingLevel);
        Assert.Equal(result.RecommendedModel, result.SelectedModel);
        Assert.Equal("effort-dial", result.SelectionSource);
        Assert.Contains(result.Dial!.RungId, result.Reason);
        Assert.Contains(result.Dial.LibraryVersion, result.Reason);
    }

    [Fact]
    public void EconomyModeUsesPosition25()
    {
        var card = Task("feature-economy", TaskTypes.Feature, modelExplicit: false, thinkingExplicit: false);
        var result = Service(true).Qualify(card, "Add a bounded settings panel.", Catalogue, []);
        Assert.True(result.EconomyMode);
        Assert.Equal(25, result.Dial?.Position);
        Assert.Equal(ModelIds.Gpt62Sol, result.SelectedModel);
        Assert.Equal("effort-dial", result.SelectionSource);
    }

    [Fact]
    public void EconomyModeNeverCrossesBugCorrectnessFloor()
    {
        var service = Service(economyMode: true);
        var task = Task("unclear-bug", TaskTypes.Bug, modelExplicit: false, thinkingExplicit: false);

        var result = service.Qualify(task, "Investigate an intermittent rendering failure.", Catalogue, []);

        Assert.Equal(25, result.Dial?.Position);
        Assert.Equal("feature-logic", result.Dial?.WorkClass);

        Assert.Equal(ModelIds.Gpt62Sol, result.SelectedModel);
    }

    [Fact]
    public void CriticalWorkStaysSolHighWithEconomyMode()
    {
        var service = Service(economyMode: true);
        var task = Task("critical", TaskTypes.Feature, modelExplicit: false, thinkingExplicit: false);

        var result = service.Qualify(
            task,
            "Prevent stale-write data-loss in a distributed authority state machine.",
            Catalogue,
            []);

        Assert.False(result.EconomyDowngraded);
        Assert.Equal("hard", result.Dial?.WorkClass);
        Assert.Equal("sol-high", result.CorrectnessFloorTier);
        Assert.Equal(ModelIds.Gpt62Sol, result.SelectedModel);
        Assert.Equal("high", result.SelectedThinkingLevel);
    }

    [Fact]
    public void ExplicitCardModelAndReasoningAlwaysWinButRecommendationRemains()
    {
        var service = Service(economyMode: false);
        var task = Task("override", TaskTypes.Chore, modelExplicit: true, thinkingExplicit: true) with
        {
            Model = "gpt-5.6-sol",
            ThinkingLevel = "xhigh",
        };

        var result = service.Qualify(task, "Polish CSS spacing.", Catalogue, []);

        Assert.Equal(ModelIds.Gpt62Sol, result.RecommendedModel);
        Assert.Equal("gpt-5.6-sol", result.SelectedModel);
        Assert.Equal("xhigh", result.SelectedThinkingLevel);
        Assert.Equal("task-override", result.SelectionSource);
        Assert.Contains("card override wins", result.Reason);
    }

    [Fact]
    public void Large_card_routes_to_sol_high_and_an_explicit_astra_pin_still_wins()
    {
        var large = Task("large-feature", TaskTypes.Feature, modelExplicit: false, thinkingExplicit: false) with
        { EstimatedSize = ModelRoutingPolicyRegistry.LargeEstimate };
        var routed = Service(economyMode: false).Qualify(large, "Add a bounded settings panel.", Catalogue, []);
        Assert.Equal("feature-logic", routed.Dial?.WorkClass);
        Assert.Equal(ModelIds.Gpt62Sol, routed.SelectedModel);
        Assert.Equal("high", routed.SelectedThinkingLevel);

        var pinned = large with
        { Id = "pinned", Model = ModelIds.Gpt62Astra, ThinkingLevel = "high", ModelExplicit = true, ThinkingLevelExplicit = true };
        var owner = Service(economyMode: false).Qualify(pinned, "Add a bounded settings panel.", Catalogue, []);
        Assert.Equal(ModelIds.Gpt62Astra, owner.SelectedModel);
        Assert.Equal("high", owner.SelectedThinkingLevel);
        Assert.Equal("task-override", owner.SelectionSource);
    }

    public static TheoryData<string, string, string, string, string, string, bool> FreshCards
    {
        get
        {
            var rows = new TheoryData<string, string, string, string, string, string, bool>();
            foreach (var cli in new[] { CliTypes.Codex, CliTypes.Claude })
            {
                rows.Add(cli, TaskTypes.Chore, TaskModes.Coding, "Adjust a script", "mechanical", "code-change", false);
                rows.Add(cli, TaskTypes.Chore, TaskModes.Coding, "Documentation only", "mechanical", "", false);
                rows.Add(cli, TaskTypes.Bug, TaskModes.Coding, "Fix footer", "feature-logic", "", false);
                rows.Add(cli, TaskTypes.Feature, TaskModes.Coding, "Add date picker", "feature-logic", "", false);
                rows.Add(cli, TaskTypes.Feature, TaskModes.Coding, "Add date picker", "feature-logic", "", true);
                rows.Add(cli, TaskTypes.Chore, TaskModes.Coding, "Update tools", "feature-logic", "code-change", true);
                rows.Add(cli, TaskTypes.Feature, TaskModes.Coding, "Prevent data loss", "hard", "correctness-critical", false);
                rows.Add(cli, TaskTypes.Chore, TaskModes.Research, "Compare storage options", "research", "", false);
                rows.Add(cli, TaskTypes.Feature, TaskModes.Concept, "Plan settings", "research", "", false);
            }
            return rows;
        }
    }

    [Theory]
    [InlineData(TaskTypes.Chore, "docs")]
    [InlineData(TaskTypes.Chore, "documentation")]
    [InlineData(TaskTypes.Chore, "docs-only")]
    [InlineData("documentation", null)]
    public void DocumentationChoreUsesTheUnrestrictedMechanicalRung(string type, string? tag)
    {
        var card = Task("Refresh the handbook", type, false, false) with { Tags = tag is null ? [] : [tag] };
        // The current library can return the same rung with and without the condition.
        Assert.Empty(ModelRoutingPolicyRegistry.DialConditions(card, "Correct the examples.", "mechanical", false));
        var pick = TokenEconomy.EffortDial.Default.Pick(50, "mechanical", TokenEconomy.DialCli.Codex);
        var decision = Service(false).ForStart(card, "Correct the examples.");
        Assert.Equal(pick.Rung.Id, decision.Dial?.RungId);
        Assert.Equal(pick.Rung.ModelId, decision.SelectedModel);
    }

    [Fact]
    public void CodeChoreKeepsTheCodeChangeCondition()
    {
        var card = Task("Adjust a script", TaskTypes.Chore, false, false) with { Tags = ["quality"] };
        Assert.Equal(["code-change"], ModelRoutingPolicyRegistry.DialConditions(card, "", "mechanical", false));
    }

    [Theory]
    [InlineData("hard", false)]
    [InlineData("preference", true)]
    public void ExplicitRouteWinsOverPendingSwitch(string pinMode, bool modelExplicit)
    {
        var card = Task("fixed", TaskTypes.Feature, modelExplicit, true) with
        {
            PinMode = pinMode, Model = ModelIds.Gpt62Astra, ThinkingLevel = "high",
            PendingIntent = new PendingIntent
            {
                ModelFallback = new ModelFallbackInfo(ModelIds.Gpt62Astra, ModelIds.ClaudeOpus56,
                    "model-capacity-equivalent", CliTypes.Claude, "medium"),
            },
        };
        var call = CodingSelectionCalls.For(card, "demo", 0, DateTime.UnixEpoch, Service(false));
        Assert.Equal((card.CliType, card.Model, card.ThinkingLevel),
            (call.Request.Pins.CliType, call.Request.Pins.Model, call.Request.Pins.ThinkingLevel));
        Assert.Null(CodingSelectionCalls.PendingRoute(card));
        Assert.Null(call.Request.Continuation);
        Assert.Equal("task-override", call.Qualification?.SelectionSource);
        Assert.Null(call.Qualification?.Dial);
    }

    [Theory]
    [InlineData(CliTypes.Codex)]
    [InlineData(CliTypes.Claude)]
    public void DialRecomputesAtTheNextFreshStart(string cli)
    {
        var waiting = Task("waiting", TaskTypes.Chore, false, false) with { CliType = cli };
        var first = Service(false).ForStart(waiting, "Adjust a script.");
        var preview = waiting with { Model = first.SelectedModel, ThinkingLevel = first.SelectedThinkingLevel };
        var launch = CodingSelectionCalls.For(preview, "demo", 0, DateTime.UnixEpoch, Service(true));
        Assert.Equal(50, first.Dial?.Position);
        Assert.Equal(25, launch.Qualification?.Dial?.Position);
    }

    [Theory]
    [InlineData("copilot", ModelIds.Gpt62Sol)]
    [InlineData(CliTypes.Gemini, ModelIds.Gemini25Pro)]
    [InlineData(CliTypes.Antigravity, ModelIds.Gemini25Pro)]
    public void FreshCatalogueStartSelectsThePolicyRouteBeforeAdmission(string cli, string expectedModel)
    {
        var card = Task("waiting", TaskTypes.Feature, false, false) with
        {
            CliType = cli, Model = null, ThinkingLevel = null, PinMode = "auto",
        };
        var call = CodingSelectionCalls.For(card, "demo", 0, DateTime.UnixEpoch, Service(false));
        var decision = Assert.IsType<ModelQualificationDecision>(call.Qualification);
        Assert.Equal("policy", decision.SelectionSource);
        Assert.Null(decision.Dial);
        Assert.Equal(cli, decision.CliType);
        Assert.Equal(expectedModel, decision.RecommendedModel);
        Assert.Equal((cli, expectedModel, decision.RecommendedThinkingLevel),
            (call.Request.Pins.CliType, call.Request.Pins.Model, call.Request.Pins.ThinkingLevel));
    }

    [Theory]
    [InlineData("preference", "low", "high")]
    [InlineData("preference", "max", "max")]
    [InlineData("hard", "low", "low")]
    public void ClaudeCriticalStartProtectsTheFloorUnlessPinned(string mode, string level, string expected)
    {
        var card = Task("Prevent data loss", TaskTypes.Feature, false, true) with
        {
            CliType = CliTypes.Claude, Model = ModelIds.ClaudeOpus56, ThinkingLevel = level, PinMode = mode,
        };
        var call = CodingSelectionCalls.For(card, "demo", 0, DateTime.UnixEpoch, Service(false));
        Assert.Equal(expected, call.Request.Pins.ThinkingLevel);
        Assert.Equal(expected, call.Qualification?.SelectedThinkingLevel);
    }

    [Fact]
    public void FreshStartUsesTemporaryPreferenceUntilItExpires()
    {
        var card = Task("temporary", TaskTypes.Feature, false, false) with
        {
            PreferenceModel = ModelIds.Gpt62Astra,
            PreferenceThinkingLevel = "high",
            PreferenceExpiresAt = DateTime.UnixEpoch.AddDays(1),
        };
        var service = Service(false);
        var active = CodingSelectionCalls.For(card, "demo", 0, DateTime.UnixEpoch, service);
        Assert.Equal((card.PreferenceModel, card.PreferenceThinkingLevel),
            (active.Request.Pins.Model, active.Request.Pins.ThinkingLevel));
        Assert.Equal("temporary-preference", active.Qualification?.SelectionSource);
        Assert.Equal((card.PreferenceModel, card.PreferenceThinkingLevel),
            (active.Qualification?.SelectedModel, active.Qualification?.SelectedThinkingLevel));
        Assert.Null(active.Qualification?.Dial);

        var expired = CodingSelectionCalls.For(card, "demo", 0, card.PreferenceExpiresAt.Value, service);
        Assert.Equal("effort-dial", expired.Qualification?.SelectionSource);
        Assert.Equal(ModelIds.Gpt62Sol, expired.Request.Pins.Model);
    }

    [Fact]
    public void UncapturedRoundChoiceIsACardOverride()
    {
        var card = Task("waiting", TaskTypes.Feature, false, false) with { NextRoundRouteSetAt = DateTime.UnixEpoch };
        var call = CodingSelectionCalls.For(card, "demo", 0, DateTime.UnixEpoch, Service(false));
        Assert.Equal("task-override", call.Qualification?.SelectionSource);
        Assert.Equal(card.Model, call.Request.Pins.Model);
    }

    [Fact]
    public void SameProviderAutoEditSelectsAgainEvenWithAnOlderSession()
    {
        var card = Task("waiting", TaskTypes.Feature, false, false) with
        {
            PinMode = "auto", SessionName = "older", NextRoundRouteSetAt = DateTime.UnixEpoch,
            Model = null, ThinkingLevel = null,
        };
        var call = CodingSelectionCalls.For(card, "demo", 0, DateTime.UnixEpoch, Service(false));
        Assert.Null(call.Request.Continuation);
        Assert.Equal("effort-dial", call.Qualification?.SelectionSource);
        Assert.Equal(ModelIds.Gpt62Sol, call.Request.Pins.Model);
    }

    [Fact]
    public void CatalogueContinuationKeepsTheSessionRoute()
    {
        var card = Task("follow-up", TaskTypes.Feature, false, false) with
        {
            CliType = CliTypes.Gemini, Model = ModelIds.Gemini25Flash, SessionName = "existing",
        };
        var call = CodingSelectionCalls.For(card, "demo", 0, DateTime.UnixEpoch, Service(false));
        Assert.Equal("continuation", call.Qualification?.SelectionSource);
        Assert.Equal(card.Model, call.Request.Continuation?.SessionModel);
        Assert.Equal(card.Model, call.Qualification?.SelectedModel);
    }

    [Fact]
    public void QueuedSwitchWinsBeforeTheDial()
    {
        var card = Task("queued", TaskTypes.Chore, false, false) with
        {
            PendingIntent = new PendingIntent
            {
                ModelFallback = new ModelFallbackInfo(ModelIds.Gpt62Sol, ModelIds.ClaudeSonnet5,
                    "model-capacity-equivalent", CliTypes.Claude, "high"),
            },
        };
        var call = CodingSelectionCalls.For(card, "demo", 0, DateTime.UnixEpoch, Service(false));
        Assert.Equal((CliTypes.Claude, ModelIds.ClaudeSonnet5, "high"),
            (call.Request.Pins.CliType, call.Request.Pins.Model, call.Request.Pins.ThinkingLevel));
        Assert.Equal("pending-switch", call.Qualification?.SelectionSource);
        Assert.Null(call.Qualification?.Dial);
    }

    private static ModelQualificationService Service(bool economyMode) => new(
        new ModelRoutingPolicyRegistry(),
        new FixedRoutingMode(economyMode),
        new JsonlAppender(),
        NullLogger<ModelQualificationService>.Instance);

    private static CliModelInfo Model(string id, params string[] thinkingLevels) => new()
    {
        Id = id,
        Label = id,
        Vendor = "openai",
        Available = true,
        ThinkingLevels = thinkingLevels.ToList(),
        DefaultThinkingLevel = thinkingLevels.FirstOrDefault(),
    };

    private static TaskInfo Task(string id, string taskType, bool modelExplicit, bool thinkingExplicit) => new()
    {
        Id = id,
        Title = id,
        ProjectName = "test-project",
        FolderPath = Path.GetTempPath(),
        CliType = CliTypes.Codex,
        Model = "gpt-5.6-sol",
        ThinkingLevel = "xhigh",
        ModelExplicit = modelExplicit,
        ThinkingLevelExplicit = thinkingExplicit,
        TaskType = taskType,
    };

    private sealed class FixedRoutingMode(bool economyMode) : IModelRoutingModeProvider
    {
        public bool EconomyMode { get; } = economyMode;
    }
}
