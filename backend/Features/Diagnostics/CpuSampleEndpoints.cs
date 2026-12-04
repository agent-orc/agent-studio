using AgentStudio.Security;
using AgentStudio.TaskServer.Diagnostics;

namespace AgentStudio.Diagnostics;

internal static class CpuSampleEndpoints
{
    internal static void MapCpuSampleEndpoints(this WebApplication app)
    {
        app.MapPost("/api/diagnostics/cpu-sample", async (
            HttpContext context, AccessSecurityStore store, ManagedCpuSampler sampler, CancellationToken ct) =>
        {
            HumanPrincipal human;
            try
            {
                human = AccessSecurityEndpoints.RequireHuman(context, store);
            }
            catch (SecurityOperationException exception)
            {
                return Results.Json(new { error = exception.Code }, statusCode: exception.Status);
            }

            if (human.User.Role is not (StudioRoles.Owner or StudioRoles.Operator)
                || human.User.MustChangePassword || human.Session.SecondFactorEnrollmentOnly)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            context.Response.Headers.CacheControl = "no-store";
            return await sampler.SampleAsync(() =>
            {
                store.ControlPlaneAudit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator,
                    human.User.Id, "diagnostics.cpu-sample", "requested", Session: human.Session.Id));
                return Task.CompletedTask;
            }, ct);
        }).RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.WorkspaceOperate);
    }
}
