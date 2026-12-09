using AgentStudio.Tasks;

namespace AgentStudio.Docs.Dossier;

/// <summary>Projects accepted implementation cards into embedded document decisions.</summary>
internal sealed class DocumentDecisionAcceptance(
    TaskScannerService scanner,
    TimelineLog timeline,
    ProjectDocsService docs,
    DossierAuthoringService authoring,
    TimeProvider clock,
    ILogger<DocumentDecisionAcceptance> logger) : BackgroundService
{
    internal void Record(TaskInfo card, string? actor, DateTime acceptedAtUtc)
    {
        try
        {
            var result = authoring.AssumeFromAcceptedCard(card, actor ?? TimelineActors.System, acceptedAtUtc);
            if (result is { Success: true, Changed: true })
                docs.InvalidateWikiContent(card.ProjectName);
            if (result is { Success: false })
                logger.LogWarning("Accepted card {CardKey} could not update its document decision: {Error}",
                    card.Key ?? card.Id, result.Error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Accepted card {CardKey} could not update its document decision", card.Key ?? card.Id);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        do
        {
            try { Reconcile(stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not reconcile accepted document decisions.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Retry from the persisted lane-change ledger after a failed write or a host restart.</summary>
    internal void Reconcile(CancellationToken ct)
    {
        var projects = scanner.ScanAllJobsWithArchiveForBackgroundIndex()
            .Where(card => !card.Fixture && card.Kind != TaskKinds.Decision
                && card.State is TaskStates.Completed or TaskStates.Archive
                && card.Dossier is { Path.Length: > 0 } link
                && (link.Decision is not null || link.ImplementationIndex is not null))
            .GroupBy(card => card.ProjectName);
        foreach (var project in projects)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = docs.GetWikiWorkbenchCatalogue(project.Key, includeHistory: true)?.Items
                .Where(item => item.Valid && item.OpenDecisionCount > 0)
                .ToLookup(item => item.EntryPath, StringComparer.OrdinalIgnoreCase);
            if (candidates is null) continue;
            foreach (var card in project)
            {
                ct.ThrowIfCancellationRequested();
                var document = candidates[card.Dossier!.Path].FirstOrDefault();
                if (document is null || DossierAuthoringService.LinkedDecision(card, document) is not { } decisionId
                    || !DocumentDecisionEntries.CanAssume(document.DecisionEntries, decisionId)) continue;
                var terminalMove = timeline.ReadAll(card.FolderPath).LastOrDefault(row =>
                    row.Kind == TimelineEventKinds.LaneChanged && row.Details?.GetValueOrDefault("to") != TaskStates.Archive);
                if (terminalMove?.Details?.GetValueOrDefault("from") == TaskStates.HumanReview
                    && terminalMove.Details.GetValueOrDefault("to") == TaskStates.Completed)
                    Record(card, terminalMove.Actor, terminalMove.Ts);
            }
        }
    }
}
