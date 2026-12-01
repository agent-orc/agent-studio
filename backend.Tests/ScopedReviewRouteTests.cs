using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ScopedReviewRouteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "scoped-review-routes-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new();

    [Fact]
    public void ThreeConfirmedChoices_ConsumeOneOccurrenceEachAndPreserveOtherStepRoutes()
    {
        var settings = Settings();
        var targets = new[] { "aspect-code-quality", "aspect-documentation-impact", "aspect-tests-and-evidence" };
        var baseline = Plan([.. targets, "aspect-requirement-fit", PipelineCatalogue.CodeReviewGradeStepId]);
        foreach (var target in targets)
        {
            var original = new PipelineStepSetting
            {
                Enabled = true, Mode = "warn", Prompt = "Keep this prompt.", CliType = "claude",
                Model = "claude-opus-5-5", ThinkingLevel = "high", PinMode = "hard",
            };
            settings.SetPipelineStep("project", "task", target, original, synchronizeModelRoute: true);
            var request = Request(settings.PreviewStepRoute("project", "task", target));
            Assert.Equal("applied", settings.WriteStepRoute("project", request, "apply", _clock, null).Status);

            var afterApply = settings.Get("project");
            var frozen = ProjectSettingsService.StampReviewRouteRequests(afterApply, "task", baseline);
            Assert.All(settings.SelectReviewCanaries("project", "task", "runner", baseline, (_, _) => true, _clock.GetUtcNow()).Commands,
                command => Assert.Equal("claude", command.CliType));
            var selected = settings.SelectReviewCanaries("project", "task", "runner", frozen,
                (_, _) => true, _clock.GetUtcNow());
            Assert.Equal(target, Assert.Single(selected.Commands.Where(command => command.CliType == "codex")).StepId);
            Assert.Null(settings.SelectReviewCanaries("project", "task", "different-runner", frozen,
                (_, _) => true, _clock.GetUtcNow()).Commands.Single(command => command.StepId == target).RouteCanaryOccurrence);
            Assert.True(settings.TryClaimReviewCanaries("project", "task", "runner", "review-1", selected, _clock));
            Assert.False(settings.TryClaimReviewCanaries("project", "task", "runner", "review-2", selected, _clock));
            Assert.Equal("canary-evidence-unavailable", settings.WriteStepRoute("project", request, "extend", _clock, null).Status);

            var usage = Usage(request, "review-1", "codex", "gpt-6-sol");
            Assert.Equal("applied", settings.WriteStepRoute("project", request, "extend", _clock, usage).Status);
            Assert.Equal(original with { CliType = "codex", Model = "gpt-6-sol", ThinkingLevel = "medium", PinMode = "preference" },
                settings.PreviewStepRoute("project", "task", target).Setting);
        }

        Assert.Null(settings.PreviewStepRoute("project", "task", "aspect-requirement-fit").Selection);
        Assert.Null(settings.PreviewStepRoute("project", "task", PipelineCatalogue.CodeReviewGradeStepId).Selection);
        Assert.All(targets, step => Assert.Equal("codex",
            Settings().PreviewStepRoute("project", "task", step).Selection?.Primary?.CliType));
    }

    [Fact]
    public void Undo_RestoresSavedSettingAndSelection_AndRefusesNewerSameValueEdit()
    {
        const string step = "aspect-code-quality";
        var settings = Settings();
        var baseline = new PipelineStepSetting { Enabled = true, Prompt = "Preserve this.", Model = "claude-opus-5-5" };
        settings.SetPipelineStep("project", "task", step, baseline, synchronizeModelRoute: true);
        var saved = settings.PreviewStepRoute("project", "task", step);
        var request = Request(saved);
        Extend(settings, request, step);
        Assert.Equal("applied", settings.WriteStepRoute("project", request, "undo", _clock, null).Status);
        Assert.Equal(saved.Setting, settings.PreviewStepRoute("project", "task", step).Setting);
        Assert.Equal(saved.Selection, settings.PreviewStepRoute("project", "task", step).Selection);

        var later = Request(settings.PreviewStepRoute("project", "task", step));
        Extend(settings, later, step);
        settings.SetPipelineStep("project", "task", step, settings.PreviewStepRoute("project", "task", step).Setting,
            synchronizeModelRoute: true);
        Assert.Equal("target-changed", settings.WriteStepRoute("project", later, "undo", _clock, null).Status);
    }

    private void Extend(ProjectSettingsService settings, ConfirmedRouteRequest request, string step)
    {
        Assert.Equal("applied", settings.WriteStepRoute("project", request, "apply", _clock, null).Status);
        var plan = ProjectSettingsService.StampReviewRouteRequests(settings.Get("project"), "task", Plan([step]));
        var selected = settings.SelectReviewCanaries("project", "task", "runner", plan, (_, _) => true, _clock.GetUtcNow());
        Assert.True(settings.TryClaimReviewCanaries("project", "task", "runner", "review-1", selected, _clock));
        Assert.Equal("canary-evidence-unavailable", settings.WriteStepRoute("project", request, "extend", _clock,
            Usage(request, "review-1", "codex", "claude-opus-5-5")).Status);
        Assert.Equal("applied", settings.WriteStepRoute("project", request, "extend", _clock,
            Usage(request, "review-1", "codex", "gpt-6-sol")).Status);
    }

    private static ReviewRouteUsageReceipt Usage(ConfirmedRouteRequest request, string attempt, string cli, string model)
        => new(attempt, request.Target, request.Route.Cli, request.Route.Model, cli, [new(model, 10, 4, 0, 0, null)], true);

    private ConfirmedRouteRequest Request(StepRouteSnapshot step) => new(Guid.NewGuid(), new("workspace", "project"),
        "review-step", step.Step, new("codex", "gpt-6-sol", "medium", "preference"),
        new("runner", "host", "Host", []), null, step, null, "operator", _clock.GetUtcNow().AddMinutes(60));

    private static ReviewPlanDto Plan(string[] steps) => new(steps.Select(step => new ReviewCommandDto(
        step, step, "claude", [], ExecutionKind: ReviewCommandKinds.AgentAspect, CliType: "claude",
        Model: "claude-opus-5-5", ThinkingLevel: "high")).ToArray(), steps);

    private ProjectSettingsService Settings()
    {
        Directory.CreateDirectory(_root);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        return new(NullLogger<ProjectSettingsService>.Instance, configuration);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
