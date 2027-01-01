using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

public static class CardMoveEndpoints
{
    public static void MapCardMoveEndpoints(this WebApplication app)
    {
        app.MapPost("/api/quota-distribution/moves", (CardMoveRequest[] requests, HttpContext context, CardMoveService moves) =>
        {
            var results = requests.Select(request => moves.Apply(request, TaskCrudEndpoints.OperatorActor(context))).ToArray();
            return results.Any(result => result.Move is null) ? Results.Conflict(results) : Results.Ok(results);
        }).RequirePermission(IamPermissions.WorkspaceOperate);
        app.MapGet("/api/quota-distribution/active", (CardMoveService moves) => Results.Ok(moves.Active()))
            .RequirePermission(IamPermissions.WorkspaceOperate);
        app.MapPost("/api/quota-distribution/moves/{id}/undo", (string id, HttpContext context, CardMoveService moves) =>
            moves.Undo(id, TaskCrudEndpoints.OperatorActor(context)) is { } move ? Results.Ok(move) : Results.NotFound())
            .RequirePermission(IamPermissions.WorkspaceOperate);
        app.MapGet("/api/quota-distribution/step-moves", (CardMoveStore store) => Results.Ok(store.ReadStepMoves()))
            .RequirePermission(IamPermissions.WorkspaceOperate);
        // AGT-5440: a move that has already ended answers with its unchanged record.
        app.MapPost("/api/quota-distribution/step-moves/{id}/undo", (string id, HttpContext context, StepMoveService steps) =>
            steps.Undo(id, TaskCrudEndpoints.OperatorActor(context)) is { } move ? Results.Ok(move) : Results.NotFound())
            .RequirePermission(IamPermissions.WorkspaceOperate);
        app.MapGet("/api/quota-distribution/allowances", (CardMoveStore store) => Results.Ok(store.ReadAllowances()))
            .RequirePermission(IamPermissions.WorkspaceOperate);
        // AGT-5246: distribution rounds, newest first, and the undo of every applied move of one round.
        app.MapGet("/api/quota-distribution/rounds", (int? limit, DistributionRoundService rounds) =>
            Results.Ok(rounds.Rounds(Math.Clamp(limit ?? 50, 1, 200))))
            .RequirePermission(IamPermissions.WorkspaceOperate);
        app.MapPost("/api/quota-distribution/rounds/{id}/undo", (string id, HttpContext context,
            DistributionRoundService rounds, AccessSecurityStore security) =>
        {
            var owner = AgentStudio.DecisionRecords.StudioDecisionContext.Owner(context, security);
            var result = rounds.Undo(id, TaskCrudEndpoints.OperatorActor(context), owner?.User.Id);
            return result.Error switch
            {
                null => Results.Ok(result.Round),
                "round-not-found" => Results.NotFound(new { error = result.Error }),
                _ => Results.Conflict(new { error = result.Error, round = result.Round }),
            };
        }).RequirePermission(IamPermissions.WorkspaceOperate);
    }
}
