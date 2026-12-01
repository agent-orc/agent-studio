using AgentStudio.Security;

namespace AgentStudio.Personas;

internal static class InstallationAssignmentEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/personas/installation/assignments").RequirePermission(IamPermissions.WorkspaceAdminister);
        group.MapGet("", (string? persona, HttpContext context, AccessSecurityStore access, InstallationAssignments assignments) =>
            Owner(context, access, _ => assignments.Read(persona)));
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
            access.RequirePersonaOwner(owner);
            return Results.Ok(run(owner.User.Id));
        });

    internal sealed record AssignmentControl(string Action, int Revision, string? Occurrence);
    internal sealed record AssignmentEvidence(string ResultVersion, string? Evidence);
}
