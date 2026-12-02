using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer.Diagnostics;

internal static class CpuSampleEndpoints
{
    internal static void MapCpuSampleEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/studio/diagnostics/cpu-sample", async (
            HttpContext context, TaskServerStore store, ManagedCpuSampler sampler, CancellationToken ct) =>
        {
            if (context.Items[typeof(StudioAuthUserDto)] is not StudioAuthUserDto
                {
                    Role: StudioUserRoles.Owner or StudioUserRoles.Operator,
                    MustChangePassword: false, Disabled: false
                } user)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            context.Response.Headers.CacheControl = "no-store";
            return await sampler.SampleAsync(() => store.RecordCpuSampleAsync(user.UserId, ct), ct);
        }).RequireTaskServerScope(TaskServerScopes.Management);
    }
}
