using AgentStudio.Host;
using AgentStudio.Runner;
using AgentStudio.Security;

namespace AgentStudio.Pipeline;

public static class PipelineHealthEndpoints
{
    public static void MapPipelineHealthEndpoints(this WebApplication app)
    {
        if (!TaskServerPlaneProxy.IsConfigured(app.Configuration))
        {
            app.MapGet("/api/operator/task-server-cpu", (HttpContext context, TaskServerCpuMonitor cpu) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return cpu.Snapshot() is { } snapshot
                    ? Results.Ok(snapshot)
                    : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }).RequirePermission(IamPermissions.WorkspaceOperate);
        }

        app.MapGet("/api/projects/{projectName}/pipeline-health", (
            string projectName,
            IPipelineHealthSensor health) =>
        {
            if (string.IsNullOrWhiteSpace(projectName))
                return Results.BadRequest(new { error = "project required" });
            var snapshot = health.Snapshot(projectName);
            return snapshot is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(snapshot);
        });
    }
}
