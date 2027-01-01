using AgentStudio.Cli;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

public sealed record ModelWatchRoute(
    string Id, string Family, string? Workspace, string? Project, string? Pipeline, string? Step,
    string Source, SelectionRoute? Configured, SelectionRoute? Primary, SelectionRoute? Effective,
    string? Constraint, IReadOnlyList<SelectionRoute> Fallbacks, bool Pinned = false);

public sealed class ModelWatchInventory(
    ModelSelectionPolicyStore policy, IModelSelectionService selection, ProjectRegistry registry,
    ProjectSettingsService settings, TaskScannerService scanner, CliQuotaFallbackService fallback,
    ModelRoutingPolicyRegistry routing, ModelRoutingPolicyStateStore routingState, ClientIdentityStore clients)
{
    public IReadOnlyList<ModelWatchRoute> Read()
    {
        var rows = new List<ModelWatchRoute>();
        var current = policy.Get();
        var recommendation = routing.Recommend(null, CodexModelDiscovery.FallbackCatalog("model-watch-policy"),
            routingState.EconomyMode);
        var newCardRoute = new SelectionRoute(CliTypes.Codex, recommendation.Model, recommendation.ThinkingLevel);
        var newCard = Preview(SelectionConsumers.CardCreation, newCardRoute);
        rows.Add(new("new-card/codex", "new-card", null, null, PipelineTypes.Planning, null,
            $"qualification/{recommendation.PolicyVersion}", newCardRoute, newCard.Primary,
            Launch(newCard), newCard.Rule, newCard.EquivalentRoutes));
        foreach (var client in clients.ListPublished().Where(client => client.DefaultModel is not null
                     && CliTypes.IsValid(client.DefaultCliType)).OrderBy(client => client.Id, StringComparer.Ordinal))
        {
            var route = new SelectionRoute(client.DefaultCliType!, client.DefaultModel, client.DefaultThinkingLevel);
            rows.Add(new($"client-default/{client.Id}", "new-card", null, null, null, null,
                "client-settings", route, null, null, "Client preference masks inherited card creation", []));
        }
        foreach (var (consumer, configured) in current.Consumers.OrderBy(row => row.Key, StringComparer.Ordinal))
        {
            var requestConsumer = consumer == "one-shot" ? SelectionConsumers.OneShot("inventory") : consumer;
            var primary = configured.Primary?.ToSelectionRoute();
            var result = Preview(requestConsumer, primary);
            rows.Add(new($"consumer/{consumer}", "consumer", null, null, null, null,
                configured.Route ?? "settings", primary, result.Primary, Launch(result), result.Rule,
                configured.Fallbacks?.Routes.Select(route => route.ToSelectionRoute()).ToArray() ?? result.EquivalentRoutes));
        }
        foreach (var (key, route) in current.ModelFallbacks.OrderBy(row => row.Key, StringComparer.Ordinal))
            rows.Add(new($"fallback/{key}", "explicit-fallback", null, null, null, null, "settings",
                route, null, null, "Explicit model and effort only", []));
        foreach (var profile in fallback.GetAll().Values.OrderBy(row => row.CliType, StringComparer.Ordinal))
            rows.Add(new($"legacy/{profile.CliType}", "legacy-profile", null, null, null, null, "settings",
                new(profile.CliType, profile.PrimaryModel, profile.PrimaryThinkingLevel), null, null,
                "Legacy primary preference. Automatic fallback needs catalogue equivalence.",
                profile.FallbackModel is null ? [] :
                    [new(profile.FallbackCliType ?? profile.CliType, profile.FallbackModel, profile.FallbackThinkingLevel)]));

        var projects = registry.List().Where(project => !project.Archived)
            .OrderBy(project => project.Id, StringComparer.Ordinal).ToArray();
        foreach (var project in projects)
        {
            var configured = settings.Get(project.DisplayName);
            foreach (var type in PipelineTypes.All)
            {
                var typedSettings = PipelineTypeSettings.ForType(configured, type);
                foreach (var step in PipelineCatalogue.ForType(type).AllSteps.Where(step => step.WorkClass is not null))
                {
                    var cli = PipelineStepConfigResolver.ResolveCliType(typedSettings, step) ?? step.CliType ?? CliTypes.Codex;
                    var defaultModel = ModelMetadataRegistry.DefaultForCli(cli) ?? CodexRoutingPolicy.StandardModel;
                    var model = PipelineStepConfigResolver.ResolveModelWithSource(typedSettings, step, defaultModel);
                    var effort = PipelineStepConfigResolver.ResolveThinkingLevel(typedSettings, step, cli, model.Model);
                    var route = new SelectionRoute(cli, model.Model, effort);
                    var consumer = step.WorkClass switch
                    {
                        SelectionWorkClasses.Review => SelectionConsumers.ReviewAspect,
                        SelectionWorkClasses.Grade => SelectionConsumers.ReviewGrade,
                        _ => SelectionConsumers.Coding,
                    };
                    var result = Preview(consumer, route, project.DisplayName, type, step.Id);
                    rows.Add(new($"step/{project.Id}/{type}/{step.Id}", "step", project.WorkspaceId, project.Id, type,
                        step.Id, model.Source, route, result.Primary, Launch(result), result.Rule, result.EquivalentRoutes,
                        typedSettings?.PipelineSteps?.GetValueOrDefault(step.Id)?.PinMode == "hard"));
                }
            }
        }

        var byName = projects.ToDictionary(project => project.DisplayName, StringComparer.OrdinalIgnoreCase);
        var cards = scanner.GetResidentIdentityFacts();
        foreach (var card in cards.Where(card => card.ModelExplicit && card.Model is not null
                     && card.State is not (TaskStates.Completed or TaskStates.Archive)).OrderBy(card => card.TaskKey, StringComparer.Ordinal))
        {
            if (!byName.TryGetValue(card.ProjectName, out var project)) continue;
            rows.Add(new($"pin/{project.Id}/{card.Key ?? card.Id}", "card-pin", project.WorkspaceId, project.Id,
                PipelineTypes.Resolve(card), null, "card", new(card.CliType ?? CliTypes.Codex, card.Model, card.ThinkingLevel),
                null, null, "Stored pin", [], Pinned: true));
        }
        // Generated cards supply observed routes. A card receipt can reveal a
        // stale rule but does not establish the generator's current default.
        foreach (var group in cards.Where(card => card.CreationSource is not (null or "" or "human") && card.Model is not null)
                     .GroupBy(card => (card.ProjectName, card.CreationSource, card.CliType, card.Model, card.ThinkingLevel))
                     .OrderBy(group => group.Key.ProjectName, StringComparer.Ordinal)
                     .ThenBy(group => group.Key.CreationSource, StringComparer.Ordinal))
        {
            var key = group.Key;
            if (!byName.TryGetValue(key.ProjectName, out var project)) continue;
            var route = new SelectionRoute(key.CliType ?? CliTypes.Codex, key.Model, key.ThinkingLevel);
            rows.Add(new($"generated/{project.Id}/{key.CreationSource}/{route.CliType}/{route.Model}/{route.ThinkingLevel}",
                "generated-card", project.WorkspaceId, project.Id, null, null, key.CreationSource!,
                route, null, null, "Stored card route", []));
        }
        return rows;
    }

    private SelectionResult Preview(string consumer, SelectionRoute? route, string? project = null,
        string? pipeline = null, string? step = null)
        => selection.Select(new ModelSelectionCall(new SelectionRequest
        {
            Consumer = consumer,
            Project = project,
            PipelineType = pipeline,
            StepId = step,
            Pins = new SelectionPins(route?.CliType ?? CliTypes.Codex,
                route?.Model ?? CodexRoutingPolicy.StandardModel,
                route?.ThinkingLevel ?? CodexRoutingPolicy.StandardThinkingLevel),
        }, "installation-model-watch", Preview: true)).Result;

    private static SelectionRoute? Launch(SelectionResult result) => result.ShouldLaunch ? result.Route : null;
}
