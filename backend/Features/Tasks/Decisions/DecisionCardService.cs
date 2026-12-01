using AgentStudio.Runner;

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
    private readonly TaskScannerService _scanner;
    private readonly TaskMutationService _mutations;
    private readonly TaskTransitionService _transitions;
    private readonly TimelineLog _timeline;
    private readonly DecisionRecordService _records;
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
        OrchestratorLog activityFeed, DecisionApplyService? apply = null)
    {
        _scanner = scanner;
        _mutations = mutations;
        _transitions = transitions;
        _timeline = timeline;
        _logger = logger;
        _records = records;
        _activityFeed = activityFeed;
        _apply = apply;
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
            && string.Equals(recorded.ChosenOptionId, req?.OptionId?.Trim(), StringComparison.OrdinalIgnoreCase))
            return await ApplyAsync(card, recorded, recorded.DecidedBy ?? decidedBy, ct);
        var errors = DecisionCardPolicy.ValidateChoice(card.Decision, req?.OptionId, req?.Rationale);
        if (errors.Count > 0)
            return errors.Any(error => error.Code == DecisionCardErrorCode.NotOpen)
                ? new(DecisionCardStatus.Conflict, Errors: errors, Message: errors[0].Message)
                : new(DecisionCardStatus.InvalidRequest, Errors: errors);

        var now = DateTime.UtcNow;
        var optionId = card.Decision.Options.First(option =>
            string.Equals(option.Id.Trim(), req.OptionId!.Trim(), StringComparison.OrdinalIgnoreCase)).Id.Trim();
        var actor = string.IsNullOrWhiteSpace(decidedBy) ? DecisionDeciders.Operator : decidedBy.Trim();
        var entry = new DecisionHistoryEntry(DecisionStatuses.Decided, optionId,
            req.Rationale?.Trim(), actor, now, null);
        var decided = DecisionCardPolicy.Decide(card.Decision, optionId,
            req.Rationale ?? string.Empty, actor, now) with
        {
            History = [.. card.Decision.History, entry],
        };
        var record = WriteRecord(card, decided);
        if (!record.Success)
            return new(DecisionCardStatus.Conflict, Message: record.Error);
        decided = decided with { RecordPath = record.Path };
        if (!_mutations.SetDecisionContent(jobId, decided, watchPath))
        {
            WriteRecord(card, card.Decision);
            return new(DecisionCardStatus.Conflict, Message: "Decision card could not be updated.");
        }
        var move = await _transitions.MoveAsync(jobId, TaskStates.Completed, watchPath, ct,
            cause: TimelineActors.Human(actor), reason: "Decision recorded by the named decider",
            operatorOverride: true);
        if (move.Status != MoveJobStatus.Success)
        {
            _mutations.SetDecisionContent(jobId, card.Decision, watchPath);
            WriteRecord(card, card.Decision);
            return new(DecisionCardStatus.Conflict, Message: move.Message);
        }
        var moved = _scanner.FindJob(jobId, watchPath)!;
        _timeline.Append(moved.FolderPath, TimelineEventKinds.DecisionDecided,
            TimelineActors.Human(actor), summary: $"Decided: {DecisionCardPolicy.ChosenOption(decided)?.Label ?? optionId}",
            payloadRef: record.Path,
            details: new() { ["optionId"] = optionId, ["rationale"] = req.Rationale?.Trim() ?? "" });
        _activityFeed.Append(card.WatchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Decision,
            Topic = OrchestratorLogTopics.DecisionCard,
            Summary = $"Decision decided: {card.Key ?? card.Id} chose {optionId}",
            Reasoning = req.Rationale?.Trim(),
            JobId = jobId,
        });
        _logger.LogInformation("decision-decided job={JobId} option={OptionId}", jobId, optionId);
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
        // Write the receipt first. If it fails, the card still has no apply
        // outcome and the same choice can safely retry the ledger-backed apply.
        var record = WriteRecord(card, applied);
        if (!record.Success)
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
                    DateTime.UtcNow, req?.Note?.Trim())],
        };
        var record = WriteRecord(card, reopened);
        if (!record.Success)
            return new(DecisionCardStatus.Conflict, Message: record.Error);
        reopened = reopened with { RecordPath = record.Path };
        var move = await _transitions.MoveAsync(jobId, TaskStates.Preparation, watchPath, ct,
            cause: TimelineActors.Human(by), reason: "Decision reopened",
            decisionReopenPermit: DecisionReopenPermit.Instance);
        if (move.Status != MoveJobStatus.Success)
        {
            WriteRecord(card, card.Decision);
            return new(DecisionCardStatus.Conflict, Message: move.Message);
        }
        if (!_mutations.SetDecisionContent(jobId, reopened, watchPath))
        {
            await _transitions.MoveAsync(jobId, card.State, watchPath, ct,
                cause: TimelineActors.Human(by), reason: "Restore decided card after reopen failed",
                operatorOverride: card.State == TaskStates.Completed);
            WriteRecord(card, card.Decision);
            return new(DecisionCardStatus.Conflict, Message: "Decision card could not be updated.");
        }
        var moved = _scanner.FindJob(jobId, watchPath)!;
        _timeline.Append(moved.FolderPath, TimelineEventKinds.DecisionReopened,
            TimelineActors.Human(by), summary: string.IsNullOrWhiteSpace(req?.Note)
                ? "Decision reopened" : $"Decision reopened: {req.Note.Trim()}",
            payloadRef: record.Path);
        _activityFeed.Append(card.WatchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Decision,
            Topic = OrchestratorLogTopics.DecisionCard,
            Summary = $"Decision reopened: {card.Key ?? card.Id}",
            Reasoning = req?.Note?.Trim(),
            JobId = jobId,
        });
        _logger.LogInformation("decision-reopened job={JobId}", jobId);
        return new(DecisionCardStatus.Success, reopened, TaskStates.Preparation);
    }
}
