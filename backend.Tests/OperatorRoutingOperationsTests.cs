using AgentStudio.Cli;
using AgentStudio.Runner;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4746: the routing operations an operator applies directly. Review step
/// routes change only the route of each step and undo restores the replaced
/// values, newest change first. The provider preference moves a fresh coding
/// selection to its equivalent on the preferred provider and never a
/// continuation, a hard pin or a kept card.
/// </summary>
public sealed class OperatorRoutingOperationsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "operator-routing-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private const string Step = "aspect-code-quality";

    [Fact]
    public void StepRoute_ChangesOnlyTheRoute_AndUndoRestoresSettingAndSelection()
    {
        var settings = Settings();
        var original = new PipelineStepSetting
        {
            Enabled = true, Mode = "warn", Prompt = "Keep this prompt.", CliType = "codex", Model = "gpt-6-sol",
            ThinkingLevel = "medium", PinMode = "preference",
        };
        settings.SetPipelineStep("project", "bug", Step, original, synchronizeModelRoute: true);
        var before = settings.PreviewStepRoute("project", "bug", Step);

        var change = settings.ApplyStepRoutes("project", [("bug", Step), ("feature", Step)],
            new ScopedRoute("claude", "claude-opus-5-5", "high", "hard"), "operator", "Use Claude quota", Now);

        Assert.StartsWith("sr-", change.Id);
        Assert.Equal(original with { CliType = "claude", Model = "claude-opus-5-5", ThinkingLevel = "high", PinMode = "hard" },
            settings.PreviewStepRoute("project", "bug", Step).Setting);
        Assert.Equal(new SelectionRoute("claude", "claude-opus-5-5", "high"),
            settings.PreviewStepRoute("project", "feature", Step).Selection?.Primary);
        Assert.Null(settings.PreviewStepRoute("project", "task", Step).Selection);
        // The ledger survives a restart.
        Assert.Equal(change.Id, Assert.Single(Settings().Get("project").StepRouteChanges!).Id);

        var undo = settings.UndoStepRoutes("project", change.Id, "operator", Now.AddMinutes(5));
        Assert.Equal(StepRouteUndoStatus.Undone, undo.Status);
        Assert.Equal(before.Setting, settings.PreviewStepRoute("project", "bug", Step).Setting);
        Assert.Equal(before.Selection, settings.PreviewStepRoute("project", "bug", Step).Selection);
        Assert.Equal(before.Revision, settings.PreviewStepRoute("project", "bug", Step).Revision);
        Assert.Null(settings.PreviewStepRoute("project", "feature", Step).Selection);
        Assert.Equal(StepRouteUndoStatus.AlreadyUndone, settings.UndoStepRoutes("project", change.Id, "operator", Now).Status);
        Assert.Equal(StepRouteUndoStatus.NotFound, settings.UndoStepRoutes("project", "sr-000000000000", "operator", Now).Status);
    }

    [Fact]
    public void StepRouteUndo_RefusesWhileALaterWriteHoldsTheStep_AndUndoesNewestFirst()
    {
        var settings = Settings();
        var first = settings.ApplyStepRoutes("project", [("task", Step)],
            new ScopedRoute("claude", "claude-opus-5-5", "high", "preference"), "operator", null, Now);
        var second = settings.ApplyStepRoutes("project", [("task", Step)],
            new ScopedRoute("codex", "gpt-6-sol", "medium", "preference"), "operator", null, Now);

        var refused = settings.UndoStepRoutes("project", first.Id, "operator", Now);
        Assert.Equal(StepRouteUndoStatus.TargetChanged, refused.Status);
        Assert.Equal(["task:" + Step], refused.Changed);
        Assert.Equal("gpt-6-sol", settings.PreviewStepRoute("project", "task", Step).Setting?.Model);

        Assert.Equal(StepRouteUndoStatus.Undone, settings.UndoStepRoutes("project", second.Id, "operator", Now).Status);
        Assert.Equal("claude-opus-5-5", settings.PreviewStepRoute("project", "task", Step).Setting?.Model);
        Assert.Equal(StepRouteUndoStatus.Undone, settings.UndoStepRoutes("project", first.Id, "operator", Now).Status);
        Assert.Null(settings.PreviewStepRoute("project", "task", Step).Setting);
        Assert.Null(settings.PreviewStepRoute("project", "task", Step).Selection);

        // A pipeline step write after a change also refuses its undo.
        var third = settings.ApplyStepRoutes("project", [("task", Step)],
            new ScopedRoute("claude", "claude-opus-5-5", "high", "preference"), "operator", null, Now);
        settings.SetPipelineStep("project", "task", Step, settings.PreviewStepRoute("project", "task", Step).Setting,
            synchronizeModelRoute: true);
        Assert.Equal(StepRouteUndoStatus.TargetChanged, settings.UndoStepRoutes("project", third.Id, "operator", Now).Status);
    }

    [Fact]
    public void StepRouteLedger_KeepsTheLatestChanges()
    {
        var settings = Settings();
        for (var index = 0; index < ProjectSettingsService.StepRouteChangeLimit + 3; index++)
            settings.ApplyStepRoutes("project", [("task", Step)], new ScopedRoute("claude", "claude-opus-5-5", "high", "preference"),
                "operator", null, Now);
        Assert.Equal(ProjectSettingsService.StepRouteChangeLimit, settings.Get("project").StepRouteChanges!.Count);
    }

    [Fact]
    public void StepRouteScope_ExpandsAPatternPerCategory_AndRefusesUnknownOrModelFreeSteps()
    {
        var (steps, refusal) = StepRouteEndpoints.ResolveSteps(new StepRouteSetRequest
        {
            PipelineTypes = ["bug", "Feature"], Pattern = "^ASPECT-code-quality", CliType = "claude",
        });
        Assert.Null(refusal);
        Assert.Equal([("bug", "aspect-code-quality"), ("bug", "aspect-code-quality-verify"),
            ("feature", "aspect-code-quality"), ("feature", "aspect-code-quality-verify")], steps);

        (steps, refusal) = StepRouteEndpoints.ResolveSteps(new StepRouteSetRequest { Pattern = "grade|conflict" });
        Assert.Null(refusal);
        Assert.Contains(("task", PipelineCatalogue.CodeReviewGradeStepId), steps);
        Assert.Contains(("task", "post-conflict-resolution"), steps);

        (steps, refusal) = StepRouteEndpoints.ResolveSteps(new StepRouteSetRequest { Steps = ["code-quality", "aspect-code-quality"] });
        Assert.Null(refusal);
        Assert.Equal([("task", "aspect-code-quality")], steps);

        Assert.NotNull(StepRouteEndpoints.ResolveSteps(new StepRouteSetRequest { Steps = ["aspect-nope"] }).Refusal);
        Assert.NotNull(StepRouteEndpoints.ResolveSteps(new StepRouteSetRequest { Pattern = "nothing-matches" }).Refusal);
        Assert.NotNull(StepRouteEndpoints.ResolveSteps(new StepRouteSetRequest { Pattern = "(" }).Refusal);
        var modelFree = ProjectSettingsEndpoints.KnownPipelineSteps("task").First(step => !PipelineStepModelDefaults.UsesModel(step));
        Assert.NotNull(StepRouteEndpoints.ResolveSteps(new StepRouteSetRequest { Steps = [modelFree.Id] }).Refusal);
        // The review steps the operator moves are all routable.
        var routable = StepRouteEndpoints.Routable("task").Select(step => step.Id).ToArray();
        Assert.Subset(routable.ToHashSet(), new HashSet<string> { "aspect-requirement-fit", "aspect-code-quality", "aspect-code-quality-verify",
            "aspect-documentation-impact", "aspect-tests-and-evidence", "aspect-visual-review", "aspect-concept-fit",
            PipelineCatalogue.CodeReviewGradeStepId, "post-conflict-resolution" });
    }

    [Fact]
    public void ProviderPreference_MovesOnlyAFreshCodingSelectionOfAnUnkeptCard()
    {
        var preference = new ProviderPreference("claude", Now.AddHours(4), 80, ["AGT-2"], Now, "operator");
        var fresh = Coding("AGT-1", new SelectionPins("codex", "gpt-6-sol", "medium"));
        QuotaSnapshot? Used(string cli) => Snapshot(cli, 40);

        var moved = ProviderPreferencePolicy.SwitchFor(preference, fresh, Now, Used);
        Assert.Equal(new CliFallbackPreference("codex", true, Now.UtcDateTime, Now.AddHours(4).UtcDateTime), moved);

        Assert.Null(ProviderPreferencePolicy.SwitchFor(preference, fresh with { TaskKey = "agt-2" }, Now, Used));
        Assert.Null(ProviderPreferencePolicy.SwitchFor(preference, fresh with { Continuation = new("codex", "gpt-6-sol", "medium") }, Now, Used));
        Assert.Null(ProviderPreferencePolicy.SwitchFor(preference,
            fresh with { Pins = fresh.Pins with { Mode = SelectionPinMode.Hard } }, Now, Used));
        Assert.Null(ProviderPreferencePolicy.SwitchFor(preference, fresh with { Consumer = SelectionConsumers.ReviewAspect }, Now, Used));
        Assert.Null(ProviderPreferencePolicy.SwitchFor(preference, fresh with { Pins = new SelectionPins("claude") }, Now, Used));
        Assert.Null(ProviderPreferencePolicy.SwitchFor(preference, fresh, Now.AddHours(4), Used));
        Assert.Null(ProviderPreferencePolicy.SwitchFor(preference, fresh, Now, cli => Snapshot(cli, 80)));
        // A missing reading ends nothing; the time still does.
        Assert.NotNull(ProviderPreferencePolicy.SwitchFor(preference, fresh, Now, _ => null));
    }

    [Fact]
    public void ProviderPreference_ValidationNamesTheRefusedField()
    {
        Assert.Contains("provider", ProviderPreferencePolicy.Validate("gemini", Now.AddHours(1), null, null, Now, "op").Error);
        Assert.Contains("ends", ProviderPreferencePolicy.Validate("claude", null, null, null, Now, "op").Error);
        Assert.Contains("future", ProviderPreferencePolicy.Validate("claude", Now, null, null, Now, "op").Error);
        Assert.Contains("1 to 100", ProviderPreferencePolicy.Validate("claude", null, 0, null, Now, "op").Error);
        var (value, error) = ProviderPreferencePolicy.Validate(" Claude ", null, 90, [" AGT-1 ", "agt-1", "", "AGT-3"], Now, "op");
        Assert.Null(error);
        Assert.Equal(new ProviderPreference("claude", null, 90, value!.Keep, Now, "op"), value);
        Assert.Equal(["AGT-1", "AGT-3"], value.Keep);
    }

    [Fact]
    public void SelectionService_SwitchesAWaitingCodexCardToItsClaudeEquivalent_AndLeavesOthersAlone()
    {
        var (selection, policy, fallback) = Selection();
        var pair = fallback.RoutingFacts().Equivalence!.Routes.First(route =>
            route.FromCliType == CliTypes.Codex && route.ToCliType == CliTypes.Claude);
        var request = Coding("AGT-1", new SelectionPins(CliTypes.Codex, pair.FromModel, pair.FromThinkingLevel));
        ModelSelectionCall Call(SelectionRequest value) => new(value, "test", SnapshotOverride: cli => Snapshot(cli, 30),
            RecordEveryCall: false, Preview: true);

        Assert.Equal(CliTypes.Codex, selection.Select(Call(request)).Result.Route.CliType);
        policy.SetProviderPreference(new ProviderPreference(CliTypes.Claude, Now.AddHours(4), null, ["AGT-9"], Now, "operator"));

        var moved = selection.Select(Call(request)).Result;
        Assert.Equal(SelectionOutcome.Fallback, moved.Outcome);
        Assert.Equal(new SelectionRoute(CliTypes.Claude, pair.ToModel, pair.ToThinkingLevel), moved.Route);
        Assert.Equal(SelectionRules.OperatorSwitch, moved.Rule);
        Assert.Contains("provider preference claude", moved.Reason);

        Assert.Equal(CliTypes.Codex, selection.Select(Call(request with { TaskKey = "AGT-9" })).Result.Route.CliType);
        Assert.Equal(CliTypes.Codex, selection.Select(Call(request with
            { Continuation = new(CliTypes.Codex, pair.FromModel, pair.FromThinkingLevel) })).Result.Route.CliType);
        Assert.Equal(CliTypes.Codex, selection.Select(Call(request with
            { Pins = request.Pins with { Mode = SelectionPinMode.Hard } })).Result.Route.CliType);
        // Without a published equivalent the card keeps its own route instead of waiting.
        var unmapped = selection.Select(Call(request with { Pins = new SelectionPins(CliTypes.Codex, "gpt-unpublished", "medium") })).Result;
        Assert.NotEqual(SelectionRules.OperatorSwitch, unmapped.Rule);
        Assert.Equal(CliTypes.Codex, unmapped.Route.CliType);

        policy.SetProviderPreference(null);
        Assert.Equal(CliTypes.Codex, selection.Select(Call(request)).Result.Route.CliType);
    }

    [Fact]
    public void ActiveProviderPreferenceMovesTheCurrentDialPick()
    {
        var (selection, policy, fallback) = Selection();
        var qualification = new ModelQualificationService(new ModelRoutingPolicyRegistry(), new FixedRoutingMode(),
            new JsonlAppender(), NullLogger<ModelQualificationService>.Instance);
        var card = new TaskInfo
        {
            Key = "AGT-1", ProjectName = "demo", FolderPath = _root, TaskType = TaskTypes.Feature,
            CliType = CliTypes.Codex, ModelExplicit = false, ThinkingLevelExplicit = false, Model = ModelIds.Gpt55,
        };
        var call = CodingSelectionCalls.For(card, "demo", 0, Now.UtcDateTime, qualification, preview: true)
            with { SnapshotOverride = cli => Snapshot(cli, 30) };
        var pick = call.Request.Pins;
        var equivalent = fallback.RoutingFacts().Equivalence!.TryGetRoute(
            CliTypes.Codex, pick.Model, pick.ThinkingLevel, CliTypes.Claude);
        Assert.NotNull(equivalent);
        policy.SetProviderPreference(new ProviderPreference(CliTypes.Claude, Now.AddHours(4), null, [], Now, "operator"));

        var moved = selection.Select(call);
        Assert.Equal(SelectionRules.OperatorSwitch, moved.Result.Rule);
        Assert.Equal((CliTypes.Claude, equivalent.ToModel, equivalent.ToThinkingLevel),
            (moved.Admission.CliType, moved.Admission.Model, moved.Admission.ThinkingLevel));
        Assert.Equal(moved.Admission.Model, moved.Admission.Qualification?.SelectedModel);
        Assert.Contains("provider preference claude", moved.Result.Reason);
    }

    private sealed class FixedRoutingMode : IModelRoutingModeProvider
    {
        public bool EconomyMode => false;
    }

    private static SelectionRequest Coding(string key, SelectionPins pins) => new()
    {
        Consumer = SelectionConsumers.Coding, Project = "project", TaskKey = key, Pins = pins, IsExplicitPin = true,
    };

    private static QuotaSnapshot Snapshot(string? cli, double used) => new()
    {
        CliType = cli ?? "", FetchedAt = Now.UtcDateTime,
        Windows = [new QuotaWindow { Label = "Weekly", UsedPct = used, ResetAt = Now.AddDays(3).UtcDateTime }],
    };

    private (ModelSelectionService Selection, ModelSelectionPolicyStore Policy, CliQuotaFallbackService Fallback) Selection()
    {
        var config = Config();
        var clock = new FakeTimeProvider(Now);
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var ledger = new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, config);
        var policy = new ModelSelectionPolicyStore(config, projects, ledger);
        var quota = new QuotaService(NullLogger<QuotaService>.Instance, [], config,
            new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance), clock: clock);
        var fallback = new CliQuotaFallbackService(config, NullLogger<CliQuotaFallbackService>.Instance,
            new ModelEquivalenceCatalog(TokenTestServices.Pricing()));
        var selection = new ModelSelectionService(quota,
            new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config), fallback,
            new CliQuotaWaitPolicyService(NullLogger<CliQuotaWaitPolicyService>.Instance, config), projects,
            timeProvider: clock, policy: policy);
        return (selection, policy, fallback);
    }

    private IConfiguration Config()
    {
        Directory.CreateDirectory(_root);
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
    }

    private ProjectSettingsService Settings() => new(NullLogger<ProjectSettingsService>.Instance, Config());

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}
