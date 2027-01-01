using AgentStudio.Security;
using System.Text.Json.Serialization;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

public sealed record EffectiveModelRoute(string CliType, string? Model, string? ThinkingLevel);

public sealed record EffectiveModelSelection(
    string Consumer, string? StepId, EffectiveModelRoute Configured,
    EffectiveModelRoute? Effective, string Rule, string? Reason)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TeamMemberRouteEvidence? TeamMemberRouting { get; init; }
}

/// <summary>Read-only projection of the same admission result used at launch.</summary>
public sealed class ModelSelectionEffectiveService(
    ProjectSettingsService projects,
    QuotaAdmissionService admission,
    IConfiguration configuration)
{
    public IReadOnlyList<EffectiveModelSelection> Get(string? project, string? pipelineType,
        Func<string, string?, bool>? oneShotHostAccepts = null)
    {
        var settings = string.IsNullOrWhiteSpace(project)
            ? null : PipelineTypeSettings.ForType(projects.Get(project), pipelineType);
        var pipeline = PipelineCatalogue.ForType(pipelineType);
        var rows = new List<EffectiveModelSelection>();
        var hostDefault = ReviewAspectModelPolicy.ResolveHost(configuration);
        foreach (var step in pipeline.AllSteps.Where(PipelineStepModelDefaults.UsesModel))
        {
            var consumer = step.Id switch
            {
                PipelineCatalogue.RemoteConceptFitStepId => SelectionConsumers.ConceptFit,
                PipelineCatalogue.CodeReviewGradeStepId => SelectionConsumers.ReviewGrade,
                PipelineCatalogue.ConflictResolutionStepId => SelectionConsumers.MergeResolver,
                _ when step.Kind == StepKind.Aspect => SelectionConsumers.ReviewAspect,
                _ => "one-shot",
            };
            var (route, source) = PipelineStepModelDefaults.ResolveRoute(settings, step, configuration, hostDefault);
            rows.Add(Select(consumer, step.Id, route.CliType, route.Model, route.ThinkingLevel, project,
                source == PipelineStepConfigResolver.ModelSourceStep || (step.WorkClass == SelectionWorkClasses.Summary
                    && source is PipelineStepConfigResolver.ModelSourceProject or PipelineStepConfigResolver.ModelSourceGlobal),
                pipelineType, oneShotHostAccepts));
        }

        var deepSetting = settings?.PipelineSteps?.GetValueOrDefault("post-deep-review");
        var deepModel = deepSetting?.Model ?? AgentStudio.OrchestrationDecisions.DeepReviewPolicy.Model;
        var deepCli = deepSetting?.CliType
            ?? (deepModel.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ? CliTypes.Claude : CliTypes.Codex);
        rows.Add(Select("review-deep", "post-deep-review", deepCli, deepModel,
            deepSetting?.ThinkingLevel ?? AgentStudio.OrchestrationDecisions.DeepReviewPolicy.DefaultThinkingLevel,
            project, deepSetting is not null, pipelineType));
        rows.Add(Select("chat", null, CliTypes.Codex,
            PipelineStepModelDefaults.QualityModel, PipelineStepModelDefaults.QualityThinkingLevel, project, false, pipelineType));
        var titleModel = configuration["TitleGeneration:Model"] ?? configuration["ClaudeCli:SummaryModel"];
        var defaultModel = ModelFamilyResolver.Resolve(ModelFamilies.ClaudeHaiku);
        rows.Add(Select("one-shot", null, CliTypes.Claude, defaultModel, null, project, false, pipelineType, oneShotHostAccepts));
        rows.Add(Select("one-shot:title", "title-generation", CliTypes.Claude,
            titleModel ?? defaultModel, null, project, titleModel is not null, pipelineType, oneShotHostAccepts));
        rows.Add(Select("one-shot:tags", "periodic-tag-maintenance", CliTypes.Claude,
            ModelFamilyResolver.Resolve(ModelFamilies.ClaudeSonnet), "high", project, false, pipelineType, oneShotHostAccepts));
        var autoTag = AgentStudio.Tags.AutoTagClassifier.ResolveRoute(
            string.IsNullOrWhiteSpace(project) ? null : projects.Get(project));
        rows.Add(Select("one-shot:auto-tag", AgentStudio.Tags.AutoTagClassifier.StepId,
            autoTag.Cli, autoTag.Model, null, project, false, pipelineType, oneShotHostAccepts));
        rows.Add(Select("card-creation", null, CliTypes.Claude,
            ModelMetadataRegistry.DefaultForCli(CliTypes.Claude), null, project, false, pipelineType));
        rows.Add(Select("coding", null, CliTypes.Claude,
            ModelMetadataRegistry.DefaultForCli(CliTypes.Claude), null, project, false, pipelineType));
        return rows;
    }

    public async Task<IEnumerable<EffectiveModelSelection>> GetRoutesAsync(string? project, string? pipelineType,
        IHttpClientFactory clients, V1ReviewExecutorRegistry registry, TimeProvider time, CancellationToken ct)
    {
        var hosts = await CodexExecutionModelCatalogue.ReadHostsAsync(configuration, clients, registry, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var decision = admission.Selection.Select(new ModelSelectionCall(new SelectionRequest
        {
            Consumer = SelectionConsumers.TeamMember,
            Project = project,
        }, "effective:team member", Preview: true,
            HostAccepts: (cli, model) => hosts?.Any(host =>
                CodexExecutionModelCatalogue.AcceptsTeamMemberModel(host, cli, model, now)) == true));
        var result = decision.Result;
        var teamMember = new EffectiveModelSelection(SelectionConsumers.TeamMember, null, new("", null, result.Primary.ThinkingLevel),
            result.ShouldLaunch ? new(result.Route.CliType, result.Route.Model, result.Route.ThinkingLevel) : null,
            result.Rule, result.Reason) { TeamMemberRouting = decision.TeamMemberRouting };
        var accepts = SecurityProfiles.IsLocal(configuration)
            ? null : CodexExecutionModelCatalogue.OneShotAcceptance(hosts, now);
        return Get(project, pipelineType, accepts).Append(teamMember);
    }

    private EffectiveModelSelection Select(string consumer, string? stepId, string cli,
        string? model, string? thinking, string? project, bool pinned, string? pipelineType,
        Func<string, string?, bool>? oneShotHostAccepts = null)
    {
        var configured = new EffectiveModelRoute(cli, model, thinking);
        var decision = admission.Selection.Select(new ModelSelectionCall(new SelectionRequest
        {
            Consumer = consumer,
            Project = project,
            PipelineType = pipelineType,
            StepId = stepId,
            IsExplicitPin = pinned,
            Pins = new SelectionPins(cli, model, thinking),
            Required = new SelectionRequirements(SameClassOnly: SelectionConsumers.IsReview(consumer)),
        }, $"effective:{consumer}", Preview: true) { OneShotHostAccepts = oneShotHostAccepts });
        var plan = decision.Admission;
        if (OneShotEffortDial.IsOneShot(consumer))
        {
            var primary = decision.Result.Primary;
            configured = new(primary.CliType, primary.Model, primary.ThinkingLevel);
        }
        var rule = plan.IsFallback
            ? plan.ModelFallback?.Reason == "operator-preference" ? "operator-switch" : "quota-cap"
            : admission.IsOperatorSwitchActive(configured.CliType) ? "operator-switch"
            : !plan.ShouldLaunch ? "quota-cap"
            : pinned ? "pin" : "consumer-default";
        return new EffectiveModelSelection(consumer, stepId, configured,
            plan.ShouldLaunch ? new EffectiveModelRoute(plan.CliType, plan.Model, plan.ThinkingLevel) : null,
            rule, plan.ShouldLaunch ? plan.IsFallback ? plan.Reason : null : plan.Reason);
    }
}
