using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal static class InstallationDutyEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/team-members/installation/duties");
        group.MapGet("/{duty}", (string duty, HttpContext context, AccessSecurityStore security, InstallationDuties duties) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                security.RequireTeamMemberOwner(AccessSecurityEndpoints.RequireHuman(context, security));
                return InstallationDuties.Role(duty) is null ? Results.NotFound() : Results.Ok(duties.Read(duty));
            })).RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPost("/integration-tests/activate", (HttpContext context, AccessSecurityStore security,
            InstallationModelWatch installation) => AccessSecurityEndpoints.Execute(() => Results.Ok(
            installation.Activate(AccessSecurityEndpoints.RequireHuman(context, security), InstallationMeasurements.QualityRole))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPost("/integration-tests/stop", (HttpContext context, AccessSecurityStore security,
            InstallationModelWatch installation) => AccessSecurityEndpoints.Execute(() => Results.Ok(
            installation.Stop(AccessSecurityEndpoints.RequireHuman(context, security), InstallationMeasurements.QualityRole))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPost("/operations-warden/activate", (HttpContext context, AccessSecurityStore security,
            InstallationModelWatch installation) => AccessSecurityEndpoints.Execute(() => Results.Ok(
            installation.Activate(AccessSecurityEndpoints.RequireHuman(context, security), InstallationMeasurements.OperationsRole))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapPost("/operations-warden/stop", (HttpContext context, AccessSecurityStore security,
            InstallationModelWatch installation) => AccessSecurityEndpoints.Execute(() => Results.Ok(
            installation.Stop(AccessSecurityEndpoints.RequireHuman(context, security), InstallationMeasurements.OperationsRole))))
            .RequirePermission(IamPermissions.WorkspaceAdminister);
    }
}
