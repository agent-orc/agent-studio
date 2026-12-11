using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

public static class TeamMemberManagerEndpoints
{
    public static void Map(RouteGroupBuilder teamMembers)
    {
        teamMembers.MapGet("/manager-actions", (string id, TeamMemberManagerService managers) =>
            Results.Ok(managers.List(id))).RequirePermission(IamPermissions.WorkspaceRead);
        teamMembers.MapPost("/manager-actions/{receiptId}/undo", async (string id, string receiptId,
            HttpContext context, AccessSecurityStore security, TeamMemberManagerService managers) =>
            {
                try
                {
                    var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                    return Results.Ok(await managers.UndoAsync(id, receiptId, owner, context.RequestAborted));
                }
                catch (SecurityOperationException ex)
                {
                    return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status);
                }
                catch (TeamMemberManagerRefusal ex)
                {
                    return Results.Conflict(new { error = ex.Code });
                }
            }).RequirePermission(IamPermissions.WorkspaceAdminister);
    }
}
