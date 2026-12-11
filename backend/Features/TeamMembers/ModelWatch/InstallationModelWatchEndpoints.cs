using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal static class InstallationModelWatchEndpoints
{
    internal static void Map(WebApplication app)
    {
        var watch = app.MapGroup("/api/team-members/installation/model-watch");
        watch.MapGet("", (HttpContext context, AccessSecurityStore security, InstallationModelWatch modelWatch) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                security.RequireTeamMemberOwner(AccessSecurityEndpoints.RequireHuman(context, security));
                return Results.Ok(modelWatch.TeamReceipt());
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        watch.MapPost("/activate", (HttpContext context, AccessSecurityStore security, InstallationModelWatch modelWatch) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(
                modelWatch.Activate(AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        watch.MapPost("/stop", (HttpContext context, AccessSecurityStore security, InstallationModelWatch modelWatch) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(
                modelWatch.Stop(AccessSecurityEndpoints.RequireHuman(context, security)))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);
    }
}
