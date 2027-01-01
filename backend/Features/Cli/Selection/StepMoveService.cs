using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.Cli.DistributionMoveStatus;

namespace AgentStudio.Cli;

/// <summary>
/// One review step move of a distribution round. <see cref="Decision"/> is the round's
/// <see cref="QuotaDistributionPolicy"/> decision; only a step move it allowed is applied.
/// <see cref="Until"/> may end the move before the allowed reset.
/// </summary>
public sealed record StepMoveRequest(string Project, string PipelineType, string StepId, string RoundId,
    string DecisionRecordId, string Reason, DistributionDecision Decision, DateTime? Until = null);

/// <summary>A null <see cref="Reason"/> means the move is active.</summary>
public sealed record StepMoveResponse(StepMove? Move, string? Reason);

/// <summary>
/// AGT-5244, QD-D2 option B: moves a review step to the other provider through the step-route
/// writer until the window's reset and undoes the write at <see cref="StepMove.Until"/>. An undo
/// refused because a later write changed the step ends the move as superseded; it never forces.
/// </summary>
public sealed class StepMoveService(CardMoveStore store, ProjectSettingsService settings, StepRouteWriter writer,
    DistributionFeed feed, TimeProvider clock, IConfiguration configuration, ILogger<StepMoveService> logger)
{
    internal const string Actor = "system:quota-distribution";
    private const int MaxWriterReasonChars = 500;
    private readonly object _gate = new();

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public StepMoveResponse Apply(StepMoveRequest request, string actor)
    {
        var now = Now;
        if (request?.Decision is null || string.IsNullOrWhiteSpace(request.Project) || string.IsNullOrWhiteSpace(request.StepId)
            || string.IsNullOrWhiteSpace(request.RoundId) || string.IsNullOrWhiteSpace(request.DecisionRecordId)
            || string.IsNullOrWhiteSpace(request.Reason) || !PipelineTypes.IsValid(request.PipelineType))
            return new(null, "invalid-move");
        if (feed.Project(request.Project) is not { } project) return new(null, "unknown-project");
        var type = PipelineTypes.Normalize(request.PipelineType);
        var step = request.StepId.Trim();
        if (StepRouteEndpoints.Routable(type).FirstOrDefault(candidate => candidate.Id == step) is not { } definition)
            return new(null, "unknown-step");

        bool Subject(string kind, string subject, string? pipeline, string? stepId) => kind == "step-move"
            && subject.Equals(project, StringComparison.OrdinalIgnoreCase) && pipeline == type && stepId == step;
        var action = request.Decision.AllowedMoves.FirstOrDefault(move =>
            Subject(move.Kind, move.Subject, move.PipelineType, move.StepId) && move.Target is not null);
        if (action is null)
            return new(null, request.Decision.RefusedCandidates.FirstOrDefault(refusal =>
                Subject(refusal.Kind, refusal.Subject, refusal.PipelineType, refusal.StepId))?.Reason ?? "not-allowed");
        var until = request.Until ?? action.Until;
        if (until <= now) return new(null, "invalid-move");
        if (until > action.Until) return new(null, "beyond-reset");

        var target = action.Target!.Route;
        var cli = CliTypes.Normalize(target.CliType);
        var model = string.IsNullOrWhiteSpace(target.Model) ? "" : ModelMetadataRegistry.NormalizeForCli(cli, target.Model.Trim());
        var thinking = string.IsNullOrWhiteSpace(model) || string.IsNullOrWhiteSpace(target.ThinkingLevel) ? null
            : ModelMetadataRegistry.ResolveThinkingLevel(cli, model, target.ThinkingLevel.Trim());
        if (!CliTypes.IsValid(cli) || thinking is null
            || !string.Equals(thinking, target.ThinkingLevel!.Trim(), StringComparison.OrdinalIgnoreCase)
            || ReviewAspectModelPolicy.SettingsRefusal(step, cli, model) is not null)
            return new(null, "unsupported-model");

        lock (_gate)
        {
            if (settings.StepRouteHardPinned(project, type, step)) return new(null, "hard-pin");
            var from = ConfiguredRoute(project, type, definition);
            var (move, refusal, created) = store.TransactStepMoves<(StepMove?, string?, bool)>(rows =>
            {
                bool Same(StepMove row) => row.Project == project && row.PipelineType == type && row.StepId == step;
                var repeated = rows.FirstOrDefault(row => Same(row) && row.RoundId == request.RoundId
                    && row.DecisionRecordId == request.DecisionRecordId && row.Status != Failed);
                if (repeated is not null) return (null, (repeated, null, false));
                if (rows.Any(row => Same(row) && row.Status == Active)) return (null, (null, "active-move", false));
                var row = new StepMove(Guid.NewGuid().ToString("N"), project, type, step, cli, model, thinking, until,
                    request.RoundId, request.DecisionRecordId, request.Reason.Trim(), actor, now, Active,
                    From: from, StepName: definition.DisplayName);
                return ([.. rows, row], (row, null, true));
            });
            if (move is null) return new(null, refusal);
            // A replay never writes again: a record without a change id was cut off by a restart,
            // and only the writer's ledger can tell whether that write landed.
            if (!created && move.Status == Active && move.ChangeId is null) move = Confirm(move);
            if (created)
            {
                try
                {
                    writer.Apply(project, [(type, step)], new ScopedRoute(cli, model, thinking, "preference"), actor,
                        WriterReason(move), clock.GetUtcNow());
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogError(error, "Step move {MoveId} could not write the route of {Project} {Type}/{Step}",
                        move.Id, project, type, step);
                }
                // The settings ledger is the evidence of the write; a failed re-plan after it keeps the move.
                move = Confirm(move);
            }
            move = RecordEvents(move);
            return new(move, move.Status == Active ? null : move.EndReason ?? move.Status);
        }
    }

    /// <summary>
    /// Restores moves whose expiry has passed, confirms writes interrupted by a restart and retries
    /// pending feed events. Returns the moves still active.
    /// </summary>
    public IReadOnlyList<StepMove> Reconcile()
    {
        lock (_gate)
        {
            var active = new List<StepMove>();
            foreach (var row in store.ReadStepMoves().Where(row => row.Status == Active || !Recorded(row)))
            {
                var move = row;
                try
                {
                    if (move.Status == Active && move.ChangeId is null) move = Confirm(move);
                    if (move.Status == Active) move = Restore(move);
                    move = RecordEvents(move);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    logger.LogError(error, "Step move {MoveId} reconciliation failed", move.Id);
                }
                if (move.Status == Active) active.Add(move);
            }
            return active;
        }
    }

    /// <summary>
    /// Undoes an active step move before its expiry, for a round undo (AGT-5246) or a single one (AGT-5440). The writer's undo
    /// restores the replaced route; a later write to the step ends the move as superseded and stays.
    /// Returns null for an unknown id and the ended or unchanged record otherwise.
    /// </summary>
    public StepMove? Undo(string id, string actor)
    {
        lock (_gate)
        {
            var move = store.ReadStepMoves().FirstOrDefault(row => row.Id == id);
            if (move is null) return null;
            if (move.Status == Active && move.ChangeId is null) move = Confirm(move);
            if (move.Status == Active)
            {
                var undo = writer.Undo(move.Project, move.ChangeId!, actor, clock.GetUtcNow());
                move = undo.Status switch
                {
                    StepRouteUndoStatus.Undone or StepRouteUndoStatus.AlreadyUndone => End(move, Restored, "undone", actor),
                    StepRouteUndoStatus.TargetChanged => End(move, Superseded, "target-changed", actor),
                    _ => End(move, Failed, "change-not-found", actor),
                };
            }
            return RecordEvents(move);
        }
    }

    /// <summary>The route the step runs on before the move, as the effective route view and the round read it.</summary>
    private SelectionRoute ConfiguredRoute(string project, string type, PipelineStep step)
    {
        var (route, _) = PipelineStepModelDefaults.ResolveRoute(PipelineTypeSettings.ForType(settings.Get(project), type),
            step, configuration, ReviewAspectModelPolicy.ResolveHost(configuration));
        var cli = CliTypes.Normalize(route.CliType);
        var model = string.IsNullOrWhiteSpace(route.Model) ? null : ModelMetadataRegistry.NormalizeForCli(cli, route.Model);
        return new(cli, model, ModelMetadataRegistry.ResolveThinkingLevel(cli, model, route.ThinkingLevel));
    }

    private static string WriterReason(StepMove move)
    {
        var reason = $"quota-distribution step move {move.Id}: round {move.RoundId}, decision record {move.DecisionRecordId}: {move.Reason}";
        return reason.Length <= MaxWriterReasonChars ? reason : reason[..MaxWriterReasonChars];
    }

    private StepRouteChange? Change(StepMove move) => (settings.Get(move.Project).StepRouteChanges ?? [])
        .FirstOrDefault(change => move.ChangeId is not null
            ? change.Id == move.ChangeId
            : change.Reason?.StartsWith($"quota-distribution step move {move.Id}:", StringComparison.Ordinal) == true);

    /// <summary>Keeps the writer's change id when the write landed; otherwise the move failed.</summary>
    private StepMove Confirm(StepMove move) => Change(move) is { } change
        ? Update(move, current => current with { ChangeId = change.Id })
        : End(move, Failed, "not-written", Actor);

    private StepMove Restore(StepMove move)
    {
        var change = Change(move);
        if (change?.UndoneAt is { } undoneAt)
            return End(move, Restored, change.UndoneBy == Actor ? "expired" : "undone", change.UndoneBy ?? Actor, undoneAt.UtcDateTime);
        if (Now < move.Until) return move;
        var undo = writer.Undo(move.Project, move.ChangeId!, Actor, clock.GetUtcNow());
        return undo.Status switch
        {
            StepRouteUndoStatus.Undone or StepRouteUndoStatus.AlreadyUndone => End(move, Restored, "expired", Actor),
            StepRouteUndoStatus.TargetChanged => End(move, Superseded, "target-changed", Actor),
            _ => End(move, Failed, "change-not-found", Actor),
        };
    }

    private StepMove End(StepMove move, string status, string reason, string actor, DateTime? at = null) =>
        Update(move, current => current.Status != Active ? current
            : current with { Status = status, EndReason = reason, EndedAt = at ?? Now, EndedBy = actor });

    private StepMove Update(StepMove move, Func<StepMove, StepMove> change) => store.TransactStepMoves(rows =>
    {
        var current = rows.Single(row => row.Id == move.Id);
        var updated = change(current);
        return (updated == current ? null : rows.Select(row => row.Id == move.Id ? updated : row).ToArray(), updated);
    });

    private static bool Recorded(StepMove move) =>
        (move.ApplyRecorded || move.ChangeId is null) && (move.EndRecorded || move.Status == Active);

    private StepMove RecordEvents(StepMove move)
    {
        var route = $"{move.TargetCli}/{move.Model}/{move.ThinkingLevel}";
        var subject = $"review step {move.PipelineType}/{move.StepId} of {move.Project}";
        var context = $"Move {move.Id}, round {move.RoundId}, decision record {move.DecisionRecordId}, "
            + $"step route change {move.ChangeId ?? "none"}. Reason: {move.Reason}";
        if (move.ChangeId is not null && !move.ApplyRecorded
            && feed.Record(move.Project, OrchestratorLogTopics.DistributionStepMove, $"{move.Id}:apply", false, move.SetAt,
                $"Quota distribution moved {subject} to {route} until {move.Until:u}.", context))
            move = Update(move, current => current with { ApplyRecorded = true });
        if (move.Status == Active || move.EndRecorded) return move;
        var summary = move.Status switch
        {
            Restored => $"Quota distribution restored {subject} ({move.EndReason}).",
            Superseded => $"Quota distribution left {subject} as a later write set it; the move ended as superseded.",
            _ => $"Quota distribution could not move {subject} to {route} ({move.EndReason}).",
        };
        if (feed.Record(move.Project, OrchestratorLogTopics.DistributionStepMove, $"{move.Id}:{move.Status}",
                move.Status == Failed, move.EndedAt ?? Now, summary, context))
            move = Update(move, current => current with { EndRecorded = true });
        return move;
    }
}
