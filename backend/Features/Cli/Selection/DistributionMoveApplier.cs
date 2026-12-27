using static AgentStudio.Cli.DistributionMoveStatus;

namespace AgentStudio.Cli;

/// <summary>
/// Applies the chosen moves of a distribution round (AGT-5246) through the card move (AGT-5243), step
/// move and tail allowance (AGT-5244) appliers, with the round and decision record ids. Order and hold
/// actions have no applier: the dispatch plan reads them from the latest applied round (AGT-5245).
/// </summary>
internal sealed class DistributionMoveApplier(CardMoveService cards, StepMoveService steps,
    ResetTailAllowanceService allowances) : IDistributionMoveApplier
{
    public DistributionRoundMove Apply(DistributionRound round, DistributionRoundMove move)
    {
        var action = move.Action;
        var record = round.DecisionRecordId ?? throw new InvalidOperationException("The round has no decision record.");
        switch (action.Kind)
        {
            case "card-move":
            {
                if (move.Project is null || action.Target?.Route is not { Model: { } model, ThinkingLevel: { } thinking } target)
                    return move with { Result = "invalid-move" };
                var response = cards.Apply(new CardMoveRequest(action.Subject, move.Project, target.CliType, model, thinking,
                    action.Until, null, round.Id, record, action.Reason), DistributionRoundService.Actor);
                return move with { MoveId = response.Move?.Id, Result = response.Move is null ? response.Reason : DistributionRoundMove.AppliedResult };
            }
            case "step-move":
            {
                var response = steps.Apply(new StepMoveRequest(action.Subject, action.PipelineType ?? "", action.StepId ?? "",
                    round.Id, record, action.Reason, round.Decision(), action.Until), DistributionRoundService.Actor);
                return move with
                {
                    MoveId = response.Move?.Id,
                    Result = response.Reason is null && response.Move is not null ? DistributionRoundMove.AppliedResult : response.Reason,
                };
            }
            case "allowance":
            {
                if (move.Project is null || action.Window.ResetAt is not { } reset) return move with { Result = "invalid-allowance" };
                var response = allowances.Apply(new TailAllowanceRequest(move.Project, action.Window.CliType,
                    action.Window.SubscriptionKey ?? "", action.Window.WindowLabel, reset, round.Id, record, action.Reason,
                    round.Decision()), DistributionRoundService.Actor);
                return move with
                {
                    MoveId = response.Allowance?.Id,
                    Result = response.Reason is null && response.Allowance is not null ? DistributionRoundMove.AppliedResult : response.Reason,
                };
            }
            case "order" or "hold":
                return move with { Result = DistributionRoundMove.AppliedResult };
            default:
                return move with { Result = "unsupported-move" };
        }
    }

    public DistributionRoundMove Undo(DistributionRoundMove move, string actor)
    {
        switch (move.Action.Kind)
        {
            case "card-move":
            {
                var ended = move.MoveId is null ? null : cards.Undo(move.MoveId, actor);
                return move with
                {
                    Undo = ended is null ? Failed("move-not-found")
                        : ended.EndReason == "undone" ? "undone" : "ended:" + ended.EndReason,
                };
            }
            case "step-move":
            {
                var ended = move.MoveId is null ? null : steps.Undo(move.MoveId, actor);
                return move with
                {
                    Undo = ended?.Status switch
                    {
                        null => Failed("move-not-found"),
                        Restored when ended.EndReason == "undone" => "undone",
                        Superseded => "superseded",
                        // Already restored at expiry, or failed with nothing left to restore; a retry would not change it.
                        _ => "ended:" + (ended.EndReason ?? ended.Status),
                    },
                };
            }
            case "allowance":
            {
                if (move.MoveId is null) return move with { Undo = Failed("allowance-not-found") };
                var (allowance, refusal) = allowances.Undo(move.MoveId, actor);
                return move with
                {
                    Undo = refusal is not null ? Failed(refusal)
                        : allowance!.Status == Restored && allowance.EndReason == "undone" ? "undone"
                        : "ended:" + (allowance.EndReason ?? allowance.Status),
                };
            }
            default:
                // Orders and holds end with the round: an undone round fills no dispatch terms.
                return move with { Undo = "undone" };
        }
    }

    private static string Failed(string reason) => DistributionRoundMove.FailedPrefix + reason;
}
