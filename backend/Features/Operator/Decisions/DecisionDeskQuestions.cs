using System.Globalization;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

internal sealed partial class DecisionDeskReadModel
{
    private DecisionDeskDetail? ReadSettledNative(HttpContext context, DecisionDeskQuery query, ProjectRecord project)
    {
        var card = scanner.FindJob(query.SubjectKey, project.StorageLocation);
        if (card is not { Fixture: false, Decision: { } decision } || card.State is not (TaskStates.Completed or TaskStates.Archive)
            || !TaskKinds.IsDecision(card.Kind) || DecisionStatuses.IsOpen(decision.Status)
            || !string.Equals(OperatorDecisionFacts.CardKey(card), query.SubjectKey, StringComparison.OrdinalIgnoreCase)
            || query.OccurrenceId != OperatorDecisionFacts.DecisionCardOccurrence(card, Math.Max(0, decision.History.Count - 1)))
            return null;
        var revision = DecisionDeskBrief.ReadOptional(() => OperatorCoordinationStore.Revision(card.FolderPath));
        if (revision is null) return null;
        var item = new OperatorAttentionItem(query.OccurrenceId, OperatorDecisionTypes.DecisionCardOpened,
            project.Id, OperatorDecisionFacts.CardKey(card), [], decision.Question, card.CreatedAt, [], []);
        return ReadNative(context, item, project, card, decision, revision);
    }

    private DecisionDeskDetail ReadNative(HttpContext context, OperatorAttentionItem item, ProjectRecord project,
        TaskInfo card, DecisionContent decision, string revision)
    {
        var owner = new OperatorEvidenceLink("Decision card", TaskUrl(project, card, ""));
        var options = (decision.Options ?? []).Select(option =>
            new DeskOption(option.Id, option.Label, option.Consequences, option.Effort, option.Risk)).ToArray();
        var pending = DecisionStatuses.IsOpen(decision.Status) && card.State != TaskStates.Completed;
        var recommendation = options.FirstOrDefault(option => string.Equals(option.Id, decision.RecommendedOptionId,
            StringComparison.OrdinalIgnoreCase)) is { } recommended
            ? DeskEvidence<DeskRecommendation>.Known(new(recommended.Id, Text(decision.RecommendationReason), owner))
            : DeskEvidence<DeskRecommendation>.Unavailable();
        IReadOnlyList<DeskAction> actions = pending && Allows(context, project.Id, IamPermissions.ProjectCardsWrite)
            && DecisionCardPolicy.MayDecide(decision, context.Items["ClientId"] as string ?? DecisionDeciders.Operator,
                ProjectAccessAuthorization.DecisionRole(context))
            ? [new("decide", new("Decision card", TaskUrl(project, card, "decision")))] : [];
        var waits = VisibleWaits(context, project, (decision.Dependants ?? []).Concat(decision.AppliesTo ?? []));
        var historical = (decision.History ?? []).LastOrDefault(entry => entry.Status == DecisionStatuses.Decided);
        var choice = decision.OwnAnswer || decision.ChosenOptionId is { Length: > 0 }
            ? new DeskChoice(decision.OwnAnswer ? [] : [decision.ChosenOptionId!], Text(decision.Rationale),
                decision.DecidedBy, decision.DecidedAt) { OwnAnswer = decision.OwnAnswer }
            : historical is { OwnAnswer: true } or { OptionId: not null }
                ? new DeskChoice(historical.OwnAnswer ? [] : [historical.OptionId!], Text(historical.Rationale),
                    historical.Actor, historical.At) { OwnAnswer = historical.OwnAnswer }
                : null;
        if (!pending && choice is not null && historical is { } recorded)
        {
            var apply = recorded.ApplyOutcome is null ? null
                : DecisionDeskBrief.ReadOptional(() => timeline.ReadAll(card.FolderPath))?
                    .AsEnumerable().Reverse().TakeWhile(row => row.Kind != TimelineEventKinds.DecisionDecided)
                    .FirstOrDefault(row => row.Kind == TimelineEventKinds.DecisionApplied
                        && row.Details?.GetValueOrDefault("outcome") == recorded.ApplyOutcome);
            choice = choice with
            {
                Effect = recorded.ApplyOutcome,
                EffectReason = apply?.Details?.GetValueOrDefault("notes"),
                AffectedCards = VisibleWaits(context, project, recorded.AppliedTaskKeys),
            };
        }
        var due = decision.DueDate is { } dueDate
            ? new DateTimeOffset(DateTime.SpecifyKind(dueDate, DateTimeKind.Utc)) : (DateTimeOffset?)null;
        var overdue = due < clock.GetUtcNow();
        return new(item.Id, "card", item.CardKey!, project.Id, Revision(item.Id, revision, waits.Select(wait => new { wait.Key, wait.Link }), overdue),
            card.Title, owner, decision.Question, Text(card.CreatedBy),
            pending ? overdue ? "The decision is overdue." : "The decision is open." : "A choice was recorded.",
            item.ObservedAt, DeskEvidence<IReadOnlyList<DeskWait>>.Known(waits),
            pending ? DeskEvidence<string>.Known("The choice and any blocked work remain pending.")
                : DeskEvidence<string>.Inapplicable(),
            DeskEvidence<DateTimeOffset?>.Inapplicable(), options, recommendation, actions,
            DeskEvidence<string>.Unavailable(), [owner, new("Decision timeline", TaskUrl(project, card, "timeline"))], Available(choice))
        {
            DueAt = due,
            DueState = !pending ? "decided" : due is null ? "unscheduled" : overdue ? "overdue" : "scheduled",
            DecisionKind = "single",
            RequiredDecider = decision.Decider,
            AcceptsOwnAnswer = actions.Count > 0,
            CardRevision = revision,
        };
    }

    private DecisionDeskDetail? ReadDossier(AccessViewer viewer, DecisionDeskQuery query, ProjectRecord project,
        WorkbenchDocument? document = null)
    {
        document ??= docs.ReadDecisionWorkbench(project, query.SubjectKey);
        if (document is null || (document.Fingerprint ?? document.Revision) is not { } revision) return null;
        var workbench = document.Workbench;
        if (query.OccurrenceId != DossierOccurrence(workbench.Id, query.DecisionId)) return null;
        var owner = new OperatorEvidenceLink("Dossier",
            "/api/projects/" + Uri.EscapeDataString(project.Id) + "/workbenches/" + Uri.EscapeDataString(workbench.Id));
        var points = WorkbenchDecisionPointCounter.Points(document.Html, includeDecided: true);
        var open = points.Where(candidate => !candidate.Decided).ToArray();
        var point = points.FirstOrDefault(candidate => candidate.Id == query.DecisionId);
        if (query.DecisionId is null && open is [var only]) point = only;
        var decisionId = point?.Id ?? query.DecisionId;
        var receipt = workbench.Decision;
        var response = receipt?.Responses.LastOrDefault(response => response.DecisionId == decisionId)
            ?? workbench.RecordedResponses.LastOrDefault(response => response.DecisionId == decisionId);
        if (query.DecisionId is not null && point is null && response is null
            || query.DecisionId is null && workbench.OpenDecisionCount == 0)
            return null;

        var element = point?.Element;
        var question = point is null ? FirstText(workbench.Summary) : Question(point);

        var options = point?.Options.Select(option => new DeskOption(option.GetAttribute("data-option-id")!.Trim(),
            FirstText(option.GetAttribute("data-option-label"), option.TextContent, option.GetAttribute("data-option-id"))!,
            FirstText(option.GetAttribute("data-option-consequences"), option.QuerySelector(".d")?.TextContent)))
            .ToArray() ?? [];
        var recommended = element?.GetAttribute("data-recommended-option-id")?.Trim();
        var recommendation = options.FirstOrDefault(option => option.Id == recommended) is { } advised
            ? DeskEvidence<DeskRecommendation>.Known(new(advised.Id, Text(FirstText(
                element?.QuerySelector("[data-recommendation-reason], .consequence")?.TextContent, advised.Consequences)), owner))
            : DeskEvidence<DeskRecommendation>.Unavailable();
        // An answer recorded in the Dossier closes its question, also while the Dossier itself still waits.
        var recorded = receipt is null && response is { SelectedOptionIds.Count: > 0 };
        var choice = response is not null && (recorded || receipt?.State == "succeeded" || point?.Decided == true)
            ? new DeskChoice(response.SelectedOptionIds, Text(response.Comment), receipt?.ConfirmedBy,
                ParseDate(receipt?.DecidedAt ?? receipt?.ConfirmedAt))
            {
                Effect = recorded || receipt?.Outcome == "record-only" ? "recorded" : receipt?.Action,
                EffectReason = receipt?.Failure,
                OwnAnswer = response.OwnAnswer,
            } : null;
        var pending = workbench.OpenDecisionCount > 0 && point?.Decided != true && choice is null;
        IReadOnlyList<DeskAction> actions = pending && receipt?.State is not ("pending" or "failed") && Allows(viewer, project.Id, IamPermissions.ProjectDocsWrite)
            ? [new("decide-in-dossier", owner)] : [];
        var waits = VisibleWaits(viewer, project, workbench.LinkedTaskKeys.Concat(workbench.RelatedTaskKeys)
            .Concat(workbench.ImplementationTaskKeys));
        return new(query.OccurrenceId, "dossier", workbench.Id, project.Id, revision, workbench.Title, owner,
            question, Text(workbench.EditedBy), pending ? "The Dossier is waiting for a decision." : "The Dossier records this decision.",
            workbench.UpdatedAtUtc, DeskEvidence<IReadOnlyList<DeskWait>>.Known(waits),
            pending ? DeskEvidence<string>.Known("The Dossier remains pending.") : DeskEvidence<string>.Inapplicable(),
            DeskEvidence<DateTimeOffset?>.Unavailable(), options, recommendation, actions,
            DeskEvidence<string>.Unavailable(), [owner], Available(choice))
        {
            DecisionId = decisionId,
            DecisionKind = point?.Kind ?? response?.Kind,
            DossierRevision = document.Revision,
            DossierFingerprint = document.Fingerprint,
            AcceptsOwnAnswer = actions.Count > 0 && point is not null && point.Kind != "confirm",
            DossierResponses = actions.Count > 0 ? workbench.RecordedResponses : null,
            DueState = !pending ? "decided" : workbench.ReviewDue ? "review-due" : "pending",
            DecisionPoints = point is null && open.Length > 0
                ? open.Select(candidate => new DeskDecisionPoint(candidate.Id,
                    DossierOccurrence(workbench.Id, candidate.Id), Question(candidate))).ToArray() : null,
        };
    }

    /// <summary>
    /// The open questions of one project's Dossiers that this caller can answer,
    /// one per decision point. Null when the project's documents cannot be read;
    /// a single unreadable Dossier lands in <paramref name="unreadable"/>. A GET passes
    /// <paramref name="published"/> to read the published Wiki snapshot without Git.
    /// </summary>
    internal IReadOnlyList<(WorkbenchListItem Workbench, DecisionDeskDetail Detail)>? OpenDossierQuestions(
        AccessViewer viewer, ProjectRecord project, ICollection<string> unreadable, CancellationToken ct,
        bool published = false)
    {
        Func<string, WorkbenchDocument?> read = id => docs.ReadDecisionWorkbench(project, id);
        WorkbenchCatalogue? catalogue;
        if (published)
        {
            if (docs.PublishedDecisionWorkbenches(project) is not { } snapshot) return null;
            (catalogue, read) = snapshot;
        }
        else
        {
            catalogue = docs.ListDecisionWorkbenches(project);
        }
        if (catalogue is null) return null;
        var questions = new List<(WorkbenchListItem, DecisionDeskDetail)>();
        foreach (var workbench in catalogue.Items.Where(item => item.Status == "decision-pending" && item.OpenDecisionCount > 0))
        {
            ct.ThrowIfCancellationRequested();
            var document = read(workbench.Id);
            if (document is null)
            {
                unreadable.Add(workbench.Id);
                continue;
            }
            var points = WorkbenchDecisionPointCounter.Points(document.Html, includeDecided: false);
            IEnumerable<string?> pointIds = points.Count == 0 ? [null] : points.Select(point => point.Id);
            foreach (var pointId in pointIds)
            {
                var detail = ReadDossier(viewer, new(DossierOccurrence(workbench.Id, pointId), "dossier", workbench.Id,
                    project.Id, DecisionId: pointId), project, document);
                if (detail is { DueState: "pending" or "review-due", PermittedActions.Count: > 0 })
                    questions.Add((workbench, detail));
            }
        }
        return questions;
    }

    private static string? Question(WorkbenchDecisionPoint point) => FirstText(
        point.Element.QuerySelector("[data-decision-question]")?.TextContent,
        point.Element.QuerySelector("legend,h1,h2,h3,h4,h5,h6")?.TextContent,
        point.Element.GetAttribute("data-decision-label"));

    internal static string DossierOccurrence(string id, string? point) => "dossier|" + id + "|" + point;

    private static DateTimeOffset? ParseDate(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed : null;
}
