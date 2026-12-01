using AgentStudio.Host;
using AgentStudio.Operator;
using AgentStudio.Registry;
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
        }).RequirePermission(IamPermissions.ProjectRead);

        app.MapPost("/api/projects/{projectName}/pipeline-health/result-pushes/{deliveryId}/disposition", (
            HttpContext context, string projectName, string deliveryId, ResultPushDisposition request,
            TaskScannerService scanner, ProjectRegistry projects, ResultPushJournal journal,
            AgentStudio.Secrets.SecretValueScrubber secrets, TimeProvider clock) =>
        {
            if (!ProjectAccessAuthorization.AllowsTasks(context, [projectName], IamPermissions.ProjectRunsOperate, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 2000)
                return Results.BadRequest(new { error = "A disposition reason of up to 2000 characters is required." });
            var entry = scanner.GetWatchPaths().FirstOrDefault(item =>
                string.Equals(item.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return Results.NotFound();
            var reason = secrets.Scrub(CredentialRedactor.Redact(request.Reason.Trim()));
            return journal.DisposeDelivery(entry.Path, deliveryId, OperatorEndpoints.Actor(context), reason,
                clock.GetUtcNow().UtcDateTime)
                ? Results.NoContent() : Results.NotFound();
        }).RequirePermission(IamPermissions.ProjectRunsOperate);
    }

    internal sealed record ResultPushDisposition(string Reason);
}
