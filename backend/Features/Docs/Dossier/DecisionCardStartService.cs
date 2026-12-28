using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Security;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Docs;

/// <summary>
/// Saves the Owner's answers and starts the cards that the chosen options name
/// (AGT-5556). The answer is saved first and stays saved: a refused card
/// changes neither the answer nor another card. Every move carries an
/// operation id built from document, decision and request in its lane-change
/// row. These rows prove which cards an answer started, so a repeated request
/// moves nothing twice and a changed answer takes back only its own cards.
/// </summary>
public sealed class DecisionCardStartService(
    WorkbenchDecisionService decisions, ProjectDocsService docs, TaskScannerService scanner, ProjectRegistry projects,
    TaskMutationService mutations, TimelineLog timeline, RunLeaseService leases, StudioDecisionStore records,
    GoalJournal journal, ILogger<DecisionCardStartService> logger)
{
    /// <summary>One save with its card moves at a time, so a later answer always sees the moves of the earlier one.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed record Answer(string Id, string Title, string Question, string? Chosen, string? Comment,
        WorkbenchDecisionResponse Response, DocumentDecisionEntry? Entry);

    private sealed record Run(string ProjectName, ResolvedTaskProject? Project, WorkbenchDecisionResult Result,
        RecordedAnswers Saved, HttpContext Context, string? Denial)
    {
        internal string Prefix(Answer answer) => $"decision:{Saved.Document.Id}:{answer.Id}:";
        internal string StartId(Answer answer) => Prefix(answer) + Result.OperationId;
        internal string ReturnId(Answer answer) => "decision-return:" + StartId(answer);
    }

    /// <summary>The document with title and lane of every card its options name.</summary>
    public WorkbenchListItem Describe(string projectName, WorkbenchListItem document)
    {
        if (document.DecisionEntries?.Any(entry => entry.OptionCards is not null) != true) return document;
        var project = Project(projectName);
        return document with
        {
            DecisionEntries = document.DecisionEntries.Select(entry => entry.OptionCards is not { } map ? entry : entry with
            {
                OptionCards = map.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<DocumentOptionCard>)pair.Value
                    .Select(card => Card(project, card.Key) is { } known
                        ? card with { Title = known.Title, Lane = known.State } : card).ToArray(), StringComparer.Ordinal),
            }).ToArray(),
        };
    }

    public async Task<WorkbenchDecisionResult> ConfirmAsync(string projectName, string id,
        ConfirmWorkbenchDecisionRequest body, HttpContext context, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var result = decisions.Confirm(projectName, id, body);
            if (!result.Success || result.Recorded is not { } saved) return result;
            docs.InvalidateWikiContent(projectName);
            // The answer is saved. A closed browser must not stop its cards halfway.
            return result with { CardStarts = await ApplyAsync(projectName, result, saved, context) };
        }
        finally { _gate.Release(); }
    }

    private async Task<DecisionCardStarts> ApplyAsync(string projectName, WorkbenchDecisionResult result,
        RecordedAnswers saved, HttpContext context)
    {
        var denial = Denial(projectName, context);
        var run = new Run(projectName, Project(projectName), result, saved, context, denial);
        var answers = saved.Responses.Select(response => Read(saved.Document, response)).ToArray();
        var starts = new List<DecisionAnswerStarts>();
        var journalFailed = false;
        foreach (var answer in answers.Where(answer => saved.Changed.Contains(answer.Response.DecisionId, StringComparer.Ordinal)))
        {
            var cards = await CardsAsync(run, answer, answers);
            // A comment without a choice decides nothing, unless it withdraws an earlier choice.
            if (answer.Chosen is null && cards.Count == 0) continue;
            starts.Add(new DecisionAnswerStarts(answer.Response.DecisionId, answer.Title, answer.Response.SelectedOptionIds, cards));
            journalFailed |= !WriteJournal(run, answer, cards);
        }
        var notes = new[]
        {
            denial is not null && starts.Any(answer => answer.Cards.Any(card => card.Reason == denial))
                ? $"Your answer is saved. No card moved. {denial}" : null,
            journalFailed ? "The goal journal entry could not be written. Ask a Studio operator to check the server log." : null,
        };
        var message = string.Join(' ', notes.OfType<string>());
        return new DecisionCardStarts(denial is null, message.Length == 0 ? null : message, starts);
    }

    private async Task<List<DecisionCardStart>> CardsAsync(Run run, Answer answer, IReadOnlyList<Answer> answers)
    {
        var result = new List<DecisionCardStart>();
        if (answer.Entry?.OptionCards is not { } map) return result;
        var chosen = Keys(answer);
        foreach (var key in chosen)
        {
            var card = Card(run.Project, key);
            result.Add(await StepAsync(run, answer, key, card,
                DecisionCardStartPolicy.Chosen(Facts(run, answer, card, run.StartId(answer), null)), starts: true));
        }
        var others = answers.Where(other => other != answer).SelectMany(Keys).ToHashSet(StringComparer.Ordinal);
        foreach (var key in map.Values.SelectMany(cards => cards).Select(card => card.Key).Distinct().Except(chosen))
        {
            var card = Card(run.Project, key);
            var plan = DecisionCardStartPolicy.Former(Facts(run, answer, card, run.ReturnId(answer), others));
            if (plan.Step != DecisionCardStep.Skip)
                result.Add(await StepAsync(run, answer, key, card, plan, starts: false));
        }
        return result;
    }

    private async Task<DecisionCardStart> StepAsync(Run run, Answer answer, string key, TaskInfo? card,
        DecisionCardPlan plan, bool starts)
    {
        if (card is null || plan.Step == DecisionCardStep.Settled)
            return new(key, card?.Title, card?.State, plan.Status, plan.Reason);
        var refusal = run.Denial;
        try
        {
            if (plan.Step == DecisionCardStep.Restate)
            {
                if (refusal is null) await RestateAsync(run, answer, card, starts);
                refusal = null;
            }
            else refusal ??= await MoveAsync(run, answer, card, starts);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // One broken card must not hide what happened to the others.
            logger.LogError(error, "The answer of {Decision} in {Document} could not be applied to card {Card}.",
                answer.Id, run.Saved.Document.Id, key);
            refusal = "The move failed. Move the card by hand or ask a Studio operator to check the server log.";
        }
        var current = Card(run.Project, key) ?? card;
        return refusal is null
            ? new(key, current.Title, current.State, plan.Status, plan.Reason)
            : new(key, current.Title, current.State, DecisionCardStartStatuses.Refused, refusal);
    }

    /// <summary>Moves the card through the handler of the board's move route; the answer is the refusal text or null.</summary>
    private async Task<string?> MoveAsync(Run run, Answer answer, TaskInfo card, bool starts)
    {
        var services = run.Context.RequestServices;
        var request = new MoveJobRequest
        {
            TargetState = starts ? TaskStates.Ready : TaskStates.Preparation,
            ExpectedSourceState = card.State,
            Reason = $"Owner decision {answer.Id} in {run.Saved.Document.Key ?? run.Saved.Document.Id}: {answer.Chosen ?? "answer withdrawn"}",
        };
        var moved = await TaskCrudEndpoints.MoveRouteAsync(card.Id, run.Project, request, run.Context,
            services.GetRequiredService<TaskTransitionService>(), scanner, leases,
            services.GetRequiredService<AttemptAuthorityService>(), timeline,
            services.GetRequiredService<AgentStudio.Gates.BatchIsolationGuard>(), CancellationToken.None,
            current => Task.FromResult(current.State == card.State ? WriteSection(run, answer, current, starts) : null),
            starts ? run.StartId(answer) : run.ReturnId(answer));
        var status = (moved as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
        return status < StatusCodes.Status400BadRequest ? null : ChatActionService.ErrorText(moved, status);
    }

    /// <summary>A card that waits in Ready keeps its lane and gets the current answer, unless a run takes it first.</summary>
    private async Task RestateAsync(Run run, Answer answer, TaskInfo card, bool starts)
    {
        await LeaseEndpoints.ClaimGate.WaitAsync(CancellationToken.None);
        try
        {
            if (scanner.FindJob(card.Id, card.WatchPath) is { State: TaskStates.Ready } current)
                WriteSection(run, answer, current, starts);
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }
    }

    /// <summary>Runs under the claim gate. A card with a live run keeps its brief.</summary>
    private IResult? WriteSection(Run run, Answer answer, TaskInfo card, bool starts)
    {
        if (leases.FindLive(card).Lease is not null) return null;
        var attention = run.Context.RequestServices.GetRequiredService<AgentStudio.Operator.OperatorCoordinationStore>();
        if (TaskCrudEndpoints.CheckCardWriteCoordination(run.Context, card, attention, requireRevision: false) is { } refusal)
            return refusal;
        var document = run.Saved.Document;
        var section = OwnerDecisionSection.Render(document.Id, document.EntryPath, answer.Id, answer.Question,
            answer.Chosen, answer.Comment, run.Saved.Actor, run.Saved.AtUtc, starts);
        return mutations.WritePromptBlock(card.Id, OwnerDecisionSection.Start(document.Id, answer.Id),
            OwnerDecisionSection.End(document.Id, answer.Id), section, card.WatchPath,
            TaskCrudEndpoints.OperatorActor(run.Context))
            ? null : Results.Conflict(new { error = "The Owner decision could not be written to the card." });
    }

    private DecisionCardFacts Facts(Run run, Answer answer, TaskInfo? card, string operationId, IReadOnlySet<string>? others)
    {
        if (card is null) return new(null, false);
        var operations = timeline.ReadAll(card.FolderPath)
            .Where(row => row.Kind == TimelineEventKinds.LaneChanged && row.Details is not null)
            .Select(row => (To: row.Details!.GetValueOrDefault("to"), Id: row.Details!.GetValueOrDefault("operationId"))).ToArray();
        bool Ours(string? id) => id?.StartsWith(run.Prefix(answer), StringComparison.Ordinal) == true;
        return new(card.State, leases.FindLive(card).Lease is not null,
            StartedBefore: operations.Any(row => Ours(row.Id)),
            OwnsReady: Ours(operations.LastOrDefault(row => row.To == TaskStates.Ready).Id),
            // The correlated move also covers a stop between the move and its timeline row.
            Applied: operations.Any(row => row.Id == operationId)
                || TaskStateMachine.HasCorrelatedReadyMove(card, operationId, logger),
            NamedByOtherAnswer: others?.Contains(card.Key ?? card.TaskKey) == true);
    }

    /// <summary>One entry per goal of the document; false when a goal journal could not take it.</summary>
    private bool WriteJournal(Run run, Answer answer, IReadOnlyList<DecisionCardStart> cards)
    {
        try
        {
            string[] refs = [.. records.FindId(run.Saved.RecordSource) is { } record ? new[] { record } : [],
                .. cards.Where(card => card.Status == DecisionCardStartStatuses.Started).Select(card => card.Key)];
            var decision = $"{answer.Question} ({answer.Id}): {(answer.Response.OwnAnswer ? answer.Comment!.Trim() : answer.Chosen ?? "answer withdrawn")}.";
            foreach (var goal in run.Saved.Document.Goals)
                journal.AppendDecision(run.ProjectName, goal, run.Saved.Actor, run.Saved.AtUtc, decision, Outcome(answer, cards), refs);
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(error, "The goal journal entry of {Decision} in {Document} was not written.",
                answer.Id, run.Saved.Document.Id);
            return false;
        }
    }

    private static string Outcome(Answer answer, IReadOnlyList<DecisionCardStart> cards)
    {
        string? Part(string label, string status, bool reason = false)
        {
            var named = cards.Where(card => card.Status == status)
                .Select(card => reason ? $"{card.Key} ({card.Reason})" : card.Key).ToArray();
            return named.Length == 0 ? null : $"{label}: {string.Join(", ", named)}.";
        }
        var parts = new[]
        {
            answer.Chosen is not null && Keys(answer).Count == 0 ? "No card yet." : null,
            Part("Started", DecisionCardStartStatuses.Started),
            Part("Already in Ready", DecisionCardStartStatuses.AlreadyReady),
            Part("Already running", DecisionCardStartStatuses.AlreadyRunning),
            Part("Already finished", DecisionCardStartStatuses.AlreadyFinished),
            Part("Back to Preparation", DecisionCardStartStatuses.Returned),
            Part("Not moved", DecisionCardStartStatuses.Refused, reason: true),
        };
        return string.Join(' ', parts.OfType<string>());
    }

    private static Answer Read(WorkbenchListItem document, WorkbenchDecisionResponse response)
    {
        var entry = DocumentDecisionEntries.Find(document.DecisionEntries, response.DecisionId);
        var labels = response.SelectedOptionIds.Select(option =>
            entry?.Options.GetValueOrDefault(option) is { } label ? $"{option}, {label}" : option).ToArray();
        return new(entry?.Id ?? response.DecisionId, entry?.Title ?? response.DecisionId,
            entry?.Question ?? entry?.Title ?? response.DecisionId,
            response.OwnAnswer ? "none, the Owner answered in their own words"
                : labels.Length == 0 ? null : string.Join("; ", labels), response.Comment, response, entry);
    }

    private static IReadOnlyList<string> Keys(Answer answer) => answer.Entry?.OptionCards is not { } map ? []
        : answer.Response.SelectedOptionIds.SelectMany(option => map.GetValueOrDefault(option) ?? [])
            .Select(card => card.Key).Distinct(StringComparer.Ordinal).ToArray();

    private string? Denial(string projectName, HttpContext context)
    {
        if (!ProjectAccessAuthorization.AllowsTasks(context, [projectName], IamPermissions.ProjectCardsWrite, projects))
            return "You do not have the right to move cards in this project.";
        return context.RequestServices.GetService<StartupExecutionAdmission>()?.Decide(ExecutionAdmissionPath.Start)
            is { Allowed: false } closed ? closed.Message : null;
    }

    private ResolvedTaskProject? Project(string projectName) =>
        ResolveTaskProject(projects, scanner, projectName, null, allowLegacyProjectAlias: true).Project;

    /// <summary>A card of the document's own project, in any lane.</summary>
    private TaskInfo? Card(ResolvedTaskProject? project, string key) =>
        project is null ? null : scanner.FindJob(key, project.WatchPath);
}
