using AgentStudio.Security;

namespace AgentStudio.Personas;

internal static class InstallationTeamEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/personas/installation/team").RequirePermission(IamPermissions.WorkspaceAdminister);

        group.MapGet("", (HttpContext context, AccessSecurityStore access, InstallationTeam team) =>
            Owner(context, access, _ => Results.Ok(team.Roster())));

        group.MapGet("/{role}", (string role, HttpContext context, AccessSecurityStore access, InstallationTeam team) =>
            Owner(context, access, _ => team.Detail(role) is { } detail ? Results.Ok(detail) : Results.NotFound()));

        group.MapGet("/{role}/receipt", (string role, string key, HttpContext context, AccessSecurityStore access,
            InstallationTeam team) => Owner(context, access, _ =>
                team.Receipt(role, key) is { } receipt ? Results.Ok(receipt) : Results.NotFound()));

        group.MapPost("/{role}/{action}", (string role, string action, HttpContext context, AccessSecurityStore access,
            InstallationModelWatch modelWatch) => Owner(context, access, owner =>
        {
            if (role == InstallationAssignments.Chief || !InstallationAssignments.Roles.Contains(role))
                return Results.NotFound();
            return action switch
            {
                "activate" => Results.Ok(modelWatch.Activate(owner, role)),
                "pause" => Results.Ok(modelWatch.Pause(owner, role)),
                "resume" => Results.Ok(modelWatch.Resume(owner, role)),
                "stop" => Results.Ok(modelWatch.Stop(owner, role)),
                _ => Results.NotFound(),
            };
        }));
    }

    private static IResult Owner(HttpContext context, AccessSecurityStore access, Func<HumanPrincipal, IResult> run) =>
        AccessSecurityEndpoints.Execute(() =>
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, access);
            access.RequirePersonaOwner(owner);
            return run(owner);
        });
}
