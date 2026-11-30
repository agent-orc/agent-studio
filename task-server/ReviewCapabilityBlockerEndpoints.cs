using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal static class ReviewCapabilityBlockerEndpoints
{
    public static void MapReviewCapabilityBlockerEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/host-model-acceptance", async (
            string provider, string? model, string? project, string? executor, bool? visual,
            TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(() =>
                store.ListHostModelAcceptanceAsync(provider, model, project, executor, visual == true, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead)
            .RequireStudioRole(StudioUserRoles.Operator);

        var projectRoutes = app.MapGroup("/api/v1/projects/{project}/review-capability-blockers");
        projectRoutes.MapGet("", async (string project, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(() => store.ListReviewCapabilityBlockersAsync(project, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);

        projectRoutes.MapPost("/{attemptId}/replan", async (
            string project, string attemptId, ReplanBlockedReviewRequest request, HttpContext context,
            TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(() => store.ReplanBlockedReviewAsync(
                project, attemptId, request, TaskServerEndpoints.Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite)
            .RequireStudioRole(StudioUserRoles.Operator);
    }
}

internal sealed class ReviewCapabilityBlockerMonitor(
    TaskServerStore store, TimeProvider clock, ILogger<ReviewCapabilityBlockerMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (store.AuthorityReady && store.Mode is TaskServerMode.Normal or TaskServerMode.Draining) await store.ObserveReviewCapabilityBlockersAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Review capability blocker observation failed");
            }
        }
    }
}
