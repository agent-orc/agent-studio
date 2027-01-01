using AgentStudio.Runner;
using AgentStudio.DecisionRecords;

namespace AgentStudio.Tasks;

/// <summary>Card lifecycle binding for the shared decision record service.</summary>
public sealed class DecisionCardService
{
    /// <summary>
    /// Serialises every read-modify-write of a decision card's content: decide,
    /// reopen, apply, and the reminder stamp. The reminder sweep holds it too, so
    /// a stale scan never overwrites a decision taken after the scan.
    /// </summary>
    internal static readonly SemaphoreSlim WriteGate = new(1, 1);
    private readonly AgentStudio.Goals.GoalService? _goals;
    private readonly TaskScannerService _scanner;
    private readonly TaskMutationService _mutations;
    private readonly TaskTransitionService _transitions;
    private readonly TimelineLog _timeline;
    private readonly DecisionRecordService _records;
    private readonly StudioDecisionStore _studioDecisions;
    private readonly OrchestratorLog _activityFeed;
    private readonly DecisionApplyService? _apply;
    private readonly ILogger<DecisionCardService> _logger;

    private DecisionRecordWriteResult WriteRecord(TaskInfo card, DecisionContent decision)
    {
        var key = card.Key ?? card.Id;
        return _records.Write(card.ProjectName,
            $"{WikiProducerTargets.DecisionsFolder}/{key}.md",
            new DecisionRecord(key, card.Title, decision));
    }

    public DecisionCardService(TaskScannerService scanner, TaskMutationService mutations,
        TaskTransitionService transitions, TimelineLog timeline,
        ILogger<DecisionCardService> logger, DecisionRecordService records,
        OrchestratorLog activityFeed, StudioDecisionStore studioDecisions, DecisionApplyService? apply = null, AgentStudio.Goals.GoalService? goals = null)
    {
        _scanner = scanner;
        _mutations = mutations;
        _transitions = transitions;
        _timeline = timeline;
        _logger = logger;
        _records = records;
        _studioDecisions = studioDecisions;
        _activityFeed = activityFeed;
        _apply = apply;
        _goals = goals;
    }

    public async Task<DecisionCardOutcome> DecideAsync(string jobId, string? watchPath,
        DecideCardRequest req, string decidedBy, CancellationToken ct = default, string? actorRole = null,
        string? expectedRevision = null)
    {
        await WriteGate.WaitAsync(ct);
        try { return await DecideCoreAsync(jobId, watchPath, req, decidedBy, ct, actorRole, expectedRevision); }
        finally { WriteGate.Release(); }
    }

    private async Task<DecisionCardOutcome> DecideCoreAsync(string jobId, string? watchPath,
        DecideCardRequest req, string decidedBy, CancellationToken ct, string? actorRole, string? expectedRevision)
    {
        var card = _scanner.FindJob(jobId, watchPath);
        if (card is null) return new(DecisionCardStatus.NotFound);
        if (!TaskKinds.IsDecision(card.Kind) || card.Decision is null)
            return new(DecisionCardStatus.NotDecision);
        if (!DecisionCardPolicy.MayDecide(card.Decision, decidedBy, actorRole))
            return new(DecisionCardStatus.Forbidden, Message: "This decision is assigned to another client or role.");
        if (req?.GoalKeys is { Count: > 0 } keys && _goals?.ValidDecisionGoals(card.ProjectName, keys) != true)
            return new(DecisionCardStatus.InvalidRequest, Message: "Goal keys must name goals of this project.");
        if (card.State == TaskStates.Preparation
            && card.Decision is { Status: DecisionStatuses.Decided, DecisionId: not null } inProgress
            && DecisionCardPolicy.IsSameAnswer(inProgress, req?.OptionId, req?.Rationale, req?.OwnAnswer == true))
            return await FinishDecisionAsync(card, inProgress, inProgress.DecidedBy ?? decidedBy, ct);
        if (expectedRevision is not null
            && expectedRevision != AgentStudio.Operator.OperatorCoordinationStore.Revision(card.FolderPath))
            return new(DecisionCardStatus.Conflict, Message: "stale-card-revision");
        // A choice can have reached the completed lane while its apply outcome
        // could not be persisted, or with an apply step that failed part-way
        // (a refused move, an unwritten block). Repeating that same choice
        // resumes the apply step without recording a second decision cycle.
        if (card.State == TaskStates.Completed
            && card.Decision is { Status: DecisionStatuses.Decided } recorded
            && recorded.History.LastOrDefault() is { ApplyOutcome: null or DecisionApplyOutcomes.Failed }
            && DecisionCardPolicy.IsSameAnswer(recorded, req?.OptionId, req?.Rationale, req?.OwnAnswer == true))
            return await ApplyAsync(card, recorded, recorded.DecidedBy ?? decidedBy, ct);
        var errors = DecisionCardPolicy.ValidateChoice(card.Decision, req?.OptionId, req?.Rationale, req?.OwnAnswer == true);
        if (errors.Count > 0)
            return errors.Any(error => error.Code == DecisionCardErrorCode.NotOpen)
                ? new(DecisionCardStatus.Conflict, Errors: errors, Message: errors[0].Message)
                : new(DecisionCardStatus.InvalidRequest, Errors: errors);

        if (req?.ReadSources is { } sources && (sources.Count > 40 || sources.Any(source => source is null
            || source.Kind is not ("document" or "rule" or "note" or "other")
            || string.IsNullOrWhiteSpace(source.Ref) || source.Ref.Length > 500
            || string.IsNullOrWhiteSpace(source.Revision) || source.Revision.Length > 200 || source.TokenCount < 0)))
            return new(DecisionCardStatus.InvalidRequest, Message: "Each source needs a kind, reference and revision.");

        var now = DateTime.UtcNow;
        var optionId = req!.OwnAnswer ? null : card.Decision.Options.First(option =>
            string.Equals(option.Id.Trim(), req.OptionId!.Trim(), StringComparison.OrdinalIgnoreCase)).Id.Trim();
        var actor = string.IsNullOrWhiteSpace(decidedBy) ? DecisionDeciders.Operator : decidedBy.Trim();
        var entry = new DecisionHistoryEntry(DecisionStatuses.Decided, optionId,
            req.Rationale?.Trim(), actor, now, null) { OwnAnswer = req.OwnAnswer };
        var decided = DecisionCardPolicy.Decide(card.Decision, optionId,
            req.Rationale ?? string.Empty, actor, now) with
        {
            History = [.. card.Decision.History, entry],
        };
        var key = card.Key ?? card.Id;
        decided = decided with { RecordPath = $"{WikiProducerTargets.DecisionsFolder}/{key}.md" };
        var decider = new StudioDecisionDecider(DeciderKind(actorRole, actor), actor, optionId ?? StudioDecisionDecider.OwnAnswer, now);
        if (req.ReadSources is { } readSources)
            decider = decider.WithSources(readSources.Select(source => new StudioDecisionSource(source.Kind, source.Ref,
                source.Revision, source.TokenCount, source.Kind is "document" or "rule" ? card.ProjectName : null)).ToArray());
        var step = new StudioDecisionStep("choice-recorded", now, StudioDecisionStatuses.Decided,
            optionId, entry.Rationale, [decider]);
        var operation = $"card:{card.TaskKey}:{card.Decision.History.Count}";
        bool Link(string id)
        {
            decided = decided with { DecisionId = id, History = [.. card.Decision.History, entry with { DecisionId = id }] };
            return _mutations.SetDecisionContent(jobId, decided, watchPath);
        }
        var written = card.Decision.DecisionId is { } id
            ? _studioDecisions.Append(id, operation, step, Link, goalKeys: req.GoalKeys)
            : _studioDecisions.Create(operation, card.ProjectName, decided.Question,
                decided.Options.Select(option => new StudioDecisionOption(option.Id.Trim(), option.Label,
                    string.Join("\n", new[] { option.Consequences, option.Effort, option.Risk }.OfType<string>()))).ToArray(),
                new StudioDecisionPlaces { CardKeys = [key], GoalKeys = req.GoalKeys?.Distinct().ToArray() ?? [] }, step, Link, operation: "choice-recorded") is not null;
        if (!written)
            return new(DecisionCardStatus.Conflict, Message: "Decision card could not be updated.");
        return await FinishDecisionAsync(card, decided, actor, ct);
    }

    private async Task<DecisionCardOutcome> FinishDecisionAsync(TaskInfo card, DecisionContent decided, string actor,
        CancellationToken ct)
    {
        var jobId = card.Id;
        var watchPath = card.WatchPath;
        var record = WriteRecord(card, decided);
        if (!record.Success)
            return new(DecisionCardStatus.Conflict, Message: record.Error);
        var move = await _transitions.MoveAsync(jobId, TaskStates.Completed, watchPath, ct,
            cause: TimelineActors.Human(actor), reason: "Decision recorded by the named decider",
            operatorOverride: true);
        if (move.Status != MoveJobStatus.Success)
            return new(DecisionCardStatus.Conflict, Message: move.Message);
        var moved = _scanner.FindJob(jobId, watchPath)!;
        var optionId = decided.ChosenOptionId;
        var answer = decided.OwnAnswer ? "in their own words" : DecisionCardPolicy.ChosenOption(decided)?.Label ?? optionId;
        _timeline.Append(moved.FolderPath, TimelineEventKinds.DecisionDecided,
            TimelineActors.Human(actor), summary: $"Decided: {answer}",
            payloadRef: record.Path,
            details: new()
            {
                [optionId is null ? "ownAnswer" : "optionId"] = optionId ?? "true",
                ["decisionId"] = decided.DecisionId!,
            });
        _activityFeed.Append(card.WatchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Decision,
            Topic = OrchestratorLogTopics.DecisionCard,
            DecisionId = decided.DecisionId,
            Summary = $"Decision decided: {card.Key ?? card.Id} {(optionId is null ? "has an own answer" : $"chose {optionId}")}",
            Reasoning = decided.Rationale,
            JobId = jobId,
        });
        _logger.LogInformation("decision-decided job={JobId} option={OptionId}", jobId, optionId ?? "own-answer");
        return await ApplyAsync(moved, decided, actor, ct);
    }

    /// <summary>
    /// Applies the recorded choice and stamps the outcome on its history entry,
    /// so the wiki record links whatever the apply step produced. A failed apply
    /// leaves the decision recorded and reports the failure on the feed.
    /// </summary>
    private async Task<DecisionCardOutcome> ApplyAsync(TaskInfo card, DecisionContent decided, string actor,
        CancellationToken ct)
    {
        if (_apply is null) return new(DecisionCardStatus.Success, decided, TaskStates.Completed);
        var key = card.Key ?? card.Id;
        DecisionApplyResult result;
        try
        {
            result = await _apply.ApplyAsync(card, decided, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "decision-apply-failed job={JobId}", card.Id);
            result = new(DecisionApplyOutcomes.Failed, [], [ex.Message]);
        }

        var last = decided.History[^1] with
        {
            ApplyOutcome = result.Outcome,
            AppliedTaskKeys = [.. result.TaskKeys],
        };
        var applied = decided with { History = [.. decided.History.Take(decided.History.Count - 1), last] };
        // Legacy choices still use the full wiki receipt. Leave the apply stamp
        // pending if that receipt fails so the ledger-backed apply can retry.
        if (applied.DecisionId is null && WriteRecord(card, applied) is { Success: false } record)
        {
            _logger.LogWarning("decision-apply-record-failed job={JobId} error={Error}", card.Id, record.Error);
            return new(DecisionCardStatus.Conflict, decided, TaskStates.Completed,
                Message: "Decision was recorded, but its apply record could not be saved. Retry the same choice.");
        }
        if (!_mutations.SetDecisionContent(card.Id, applied, card.WatchPath))
        {
            _logger.LogWarning("decision-apply-stamp-failed job={JobId}", card.Id);
            return new(DecisionCardStatus.Conflict, decided, TaskStates.Completed,
                Message: "Decision was recorded, but its apply outcome could not be saved. Retry the same choice.");
        }

        var summary = result.Outcome switch
        {
            DecisionApplyOutcomes.LinkedCards => $"Decision applied: {key} updated {string.Join(", ", result.TaskKeys)}",
            DecisionApplyOutcomes.CreatedCards => $"Decision applied: {key} created {string.Join(", ", result.TaskKeys)}",
            DecisionApplyOutcomes.Nothing => $"Decision applied: {key} had nothing to apply",
            _ => $"Decision apply failed: {key}",
        };
        var notes = result.Notes.Count == 0 ? null : string.Join(" ", result.Notes);
        _timeline.Append(card.FolderPath, TimelineEventKinds.DecisionApplied, TimelineActors.Human(actor),
            summary: summary, payloadRef: applied.RecordPath,
            details: new()
            {
                ["outcome"] = result.Outcome,
                ["taskKeys"] = string.Join(",", result.TaskKeys),
                ["notes"] = notes ?? "",
            });
        // The outcome is already persisted on the card and its record; a lost
        // feed line is reported instead of failing the recorded decision.
        if (!_activityFeed.Append(card.WatchPath, new OrchestratorLogEntry
        {
            Kind = result.Outcome == DecisionApplyOutcomes.Failed ? OrchestratorLogKinds.Alert : OrchestratorLogKinds.Decision,
            Topic = OrchestratorLogTopics.DecisionCard,
            Summary = summary,
            DecisionId = applied.DecisionId,
            Reasoning = notes,
            JobId = card.Id,
        }))
            _logger.LogWarning("decision-apply-feed-failed job={JobId} outcome={Outcome}", card.Id, result.Outcome);
        return new(DecisionCardStatus.Success, applied, TaskStates.Completed);
    }

    public async Task<DecisionCardOutcome> ReopenAsync(string jobId, string? watchPath,
        ReopenDecisionRequest? req, string actor, CancellationToken ct = default, string? actorRole = null)
    {
        await WriteGate.WaitAsync(ct);
        try { return await ReopenCoreAsync(jobId, watchPath, req, actor, ct, actorRole); }
        finally { WriteGate.Release(); }
    }

    private async Task<DecisionCardOutcome> ReopenCoreAsync(string jobId, string? watchPath,
        ReopenDecisionRequest? req, string actor, CancellationToken ct, string? actorRole)
    {
        var card = _scanner.FindJob(jobId, watchPath);
        if (card is null) return new(DecisionCardStatus.NotFound);
        if (!TaskKinds.IsDecision(card.Kind) || card.Decision is null)
            return new(DecisionCardStatus.NotDecision);
        if (!DecisionCardPolicy.MayDecide(card.Decision, actor, actorRole))
            return new(DecisionCardStatus.Forbidden, Message: "This decision is assigned to another client or role.");
        var errors = DecisionCardPolicy.ValidateReopen(card.Decision, req?.Note);
        if (errors.Count > 0)
            return errors.Any(error => error.Code == DecisionCardErrorCode.NotDecided)
                ? new(DecisionCardStatus.Conflict, Errors: errors, Message: errors[0].Message)
                : new(DecisionCardStatus.InvalidRequest, Errors: errors);
        var by = string.IsNullOrWhiteSpace(actor) ? DecisionDeciders.Operator : actor.Trim();
        var reopened = DecisionCardPolicy.Reopen(card.Decision, req?.Note) with
        {
            History = [.. card.Decision.History,
                new DecisionHistoryEntry(DecisionStatuses.Reopened, null, null, by,
                    DateTime.UtcNow, req?.Note?.Trim()) { DecisionId = card.Decision.DecisionId }],
        };
        var record = reopened.DecisionId is null ? WriteRecord(card, reopened) : null;
        if (record is { Success: false })
            return new(DecisionCardStatus.Conflict, Message: record.Error);
        reopened = reopened with { RecordPath = record?.Path ?? reopened.RecordPath };
        var move = await _transitions.MoveAsync(jobId, TaskStates.Preparation, watchPath, ct,
            cause: TimelineActors.Human(by), reason: "Decision reopened",
            decisionReopenPermit: DecisionReopenPermit.Instance);
        if (move.Status != MoveJobStatus.Success)
        {
            if (record is not null) WriteRecord(card, card.Decision);
            return new(DecisionCardStatus.Conflict, Message: move.Message);
        }

        bool Link(string _) => _mutations.SetDecisionContent(jobId, reopened, watchPath);
        var entry = reopened.History[^1];
        var written = reopened.DecisionId is { } id
            ? _studioDecisions.Append(id, $"reopen:{reopened.History.Count}",
                new("reopened", entry.At, StudioDecisionStatuses.Open, null, entry.Note,
                    [new(DeciderKind(actorRole, by), by, "reopened", entry.At)]), Link)
            : Link("");
        if (!written)
        {
            await _transitions.MoveAsync(jobId, card.State, watchPath, ct,
                cause: TimelineActors.Human(by), reason: "Restore decided card after reopen failed",
                operatorOverride: card.State == TaskStates.Completed);
            if (record is not null) WriteRecord(card, card.Decision);
            return new(DecisionCardStatus.Conflict, Message: "Decision card could not be updated.");
        }
        var moved = _scanner.FindJob(jobId, watchPath)!;
        _timeline.Append(moved.FolderPath, TimelineEventKinds.DecisionReopened,
            TimelineActors.Human(by), summary: string.IsNullOrWhiteSpace(req?.Note)
                ? "Decision reopened" : $"Decision reopened: {req.Note.Trim()}",
            payloadRef: reopened.RecordPath,
            details: reopened.DecisionId is { } decisionId ? new() { ["decisionId"] = decisionId } : null);
        _activityFeed.Append(card.WatchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Decision,
            Topic = OrchestratorLogTopics.DecisionCard,
            DecisionId = reopened.DecisionId,
            Summary = $"Decision reopened: {card.Key ?? card.Id}",
            Reasoning = req?.Note?.Trim(),
            JobId = jobId,
        });
        _logger.LogInformation("decision-reopened job={JobId}", jobId);
        return new(DecisionCardStatus.Success, reopened, TaskStates.Preparation);
    }

    private static string DeciderKind(string? role, string actor) =>
        role == "owner" || (role is null && actor != DecisionDeciders.Operator) ? "owner" : "operator";
}
