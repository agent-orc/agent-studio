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
        app.MapGet("/api/quota-distribution/allowances", (CardMoveStore store) => Results.Ok(store.ReadAllowances()))
            .RequirePermission(IamPermissions.WorkspaceOperate);
    }
}
