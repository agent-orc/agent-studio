using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

/// <summary>
/// Builds the <see cref="DistributionFacts"/> of a round (AGT-5246): the quota outlook, every Ready card
/// with its published equivalents, the review steps of the pipeline types those cards use, and the
/// active card moves, step moves and allowances. Review step consumers follow the effective route view.
/// </summary>
internal sealed class DistributionRoundInputs(TaskScannerService scanner, CardMoveService cards, CardMoveStore store,
    ProjectSettingsService settings, ModelSelectionEffectiveService effective, QuotaService quota,
    CliQuotaCapsService caps, ModelSelectionPolicyStore policy, QuotaHistoryStore history,
    ILogger<DistributionRoundInputs> logger) : IDistributionRoundInputs
{
    private static readonly string[] ReviewConsumers =
        [SelectionConsumers.ReviewAspect, SelectionConsumers.ReviewGrade, SelectionConsumers.ConceptFit];

    public IReadOnlyList<QuotaOutlookWindow> Windows(DateTime now) => Outlook(now, withMedians: false);

    public DistributionRoundInput Collect(DateTime now)
    {
        var ready = scanner.ScanAllAutomationJobs().Where(card => card.State == TaskStates.Ready && !card.Fixture).ToArray();
        var facts = new List<DistributionCard>();
        var projects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in ready)
        {
            var key = card.Key ?? card.TaskKey;
            try
            {
                facts.Add(cards.RoundCard(card));
                projects[key] = card.ProjectName;
                titles[key] = card.Title;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException)
            {
                logger.LogWarning(error, "Distribution round skipped card {CardKey}", key);
            }
        }

        var steps = new List<DistributionReviewStep>();
        foreach (var project in ready.GroupBy(card => card.ProjectName, StringComparer.OrdinalIgnoreCase))
        foreach (var type in project.Select(PipelineTypes.Resolve).Distinct(StringComparer.Ordinal))
        {
            try
            {
                var routable = StepRouteEndpoints.Routable(type).Select(step => step.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var row in effective.Get(project.Key, type).Where(row => row.StepId is not null
                             && routable.Contains(row.StepId) && ReviewConsumers.Contains(row.Consumer)))
                {
                    var cli = CliTypes.Normalize(row.Configured.CliType);
                    var model = string.IsNullOrWhiteSpace(row.Configured.Model) ? null
                        : ModelMetadataRegistry.NormalizeForCli(cli, row.Configured.Model);
                    var route = new SelectionRoute(cli, model,
                        ModelMetadataRegistry.ResolveThinkingLevel(cli, model, row.Configured.ThinkingLevel));
                    steps.Add(cards.RoundStep(project.Key, type, row.StepId!, route,
                        settings.StepRouteHardPinned(project.Key, type, row.StepId!)));
                }
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException)
            {
                logger.LogWarning(error, "Distribution round skipped the review steps of {Project} {Type}", project.Key, type);
            }
        }

        var feedProject = ready.Select(card => card.ProjectName).FirstOrDefault()
            ?? scanner.GetWatchPaths().Select(path => path.Name).FirstOrDefault();
        return new(new(Outlook(now, withMedians: true), facts, steps, Active(now), new(CardMoveService.MaxMoves), now),
            projects, feedProject, titles);
    }

    private IReadOnlyList<QuotaOutlookWindow> Outlook(DateTime now, bool withMedians)
    {
        var report = quota.GetCached();
        return QuotaOutlook.Compute(report.Snapshots, caps, policy.Get().ShortStepReservePoints, now,
            TimeSpan.FromSeconds(report.TtlSeconds), withMedians ? QuotaOutlookHistory.Read(history, scanner, report) : null);
    }

    /// <summary>The moves earlier rounds or operators applied and that still hold.</summary>
    private IReadOnlyList<DistributionAction> Active(DateTime now)
    {
        var active = store.Read().Where(move => move.EndReason is null && move.Until > now).Select(move => move.Action).ToList();
        foreach (var move in store.ReadStepMoves().Where(move => move.Status == DistributionMoveStatus.Active && move.Until > now))
        {
            var account = quota.GetRoutingEvidence(move.TargetCli).Snapshot?.SubscriptionKey;
            active.Add(new("step-move", move.Project, move.Reason, move.Until, Identity(move.TargetCli, account, "", move.Until),
                new(new(move.TargetCli, move.Model, move.ThinkingLevel), account, 0, 0, "", null), move.PipelineType, move.StepId));
        }
        foreach (var allowance in store.ReadAllowances().Where(row => row.Status == DistributionMoveStatus.Active && row.Until > now))
            active.Add(new("allowance", allowance.Provider, allowance.Reason, allowance.Until,
                Identity(allowance.Provider, allowance.SubscriptionKey, allowance.WindowLabel, allowance.ResetAt),
                Ceiling: allowance.Ceiling));
        return active;
    }

    private static QuotaOutlookWindow Identity(string provider, string? account, string label, DateTime reset) =>
        new(provider, account, label, null, reset, null, 0, 0, null, null, null, null, "", null);
}
