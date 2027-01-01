using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

internal static class InstallationAssignmentEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/team-members/installation/assignments").RequirePermission(IamPermissions.WorkspaceAdminister);
        group.MapGet("", (string? teamMember, HttpContext context, AccessSecurityStore access, InstallationAssignments assignments) =>
            Owner(context, access, _ => assignments.Read(teamMember
                ?? context.Request.Query[TeamMemberDataNames.LegacyKind].FirstOrDefault())));
        group.MapPost("/preview", (AssignmentRequest request, string? assignment, int? revision,
            HttpContext context, AccessSecurityStore access, InstallationAssignments assignments) =>
            Owner(context, access, owner => assignments.Preview(owner, request, assignment, revision)));
        group.MapPost("/confirm/{draft}", (string draft, HttpContext context,
            AccessSecurityStore access, InstallationAssignments assignments) =>
            Owner(context, access, owner => assignments.Confirm(owner, draft)));
        group.MapPost("/{id}/control", (string id, AssignmentControl request, HttpContext context,
            AccessSecurityStore access, InstallationAssignments assignments) =>
            Owner(context, access, _ => assignments.Control(id, request.Action, request.Revision, request.Occurrence)));
        group.MapPost("/{id}/occurrences/{key}/accept", (string id, string key, AssignmentEvidence request,
            HttpContext context, AccessSecurityStore access, InstallationAssignments assignments) =>
            Owner(context, access, owner => assignments.Accept(owner, id,
                key.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase), request.ResultVersion, request.Evidence)));
    }

    private static IResult Owner(HttpContext context, AccessSecurityStore access, Func<string, object> run) =>
        AccessSecurityEndpoints.Execute(() =>
        {
            var owner = AccessSecurityEndpoints.RequireHuman(context, access);
            access.RequireTeamMemberOwner(owner);
            return Results.Ok(run(owner.User.Id));
        });

    internal sealed record AssignmentControl(string Action, int Revision, string? Occurrence);
    internal sealed record AssignmentEvidence(string ResultVersion, string? Evidence);
}
