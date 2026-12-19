using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Bench;

internal static class BenchRunEndpoints
{
    internal static void MapBenchRunEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/bench/runs")
            .RequireStudioRole(StudioRoles.Operator).RequirePermission(IamPermissions.WorkspaceSettingsWrite);
        group.MapPost("", async (CreateBenchRunRequest request, HttpContext context, BenchRunService runs, CancellationToken ct) =>
        {
            try { return await runs.StartAsync(request, context, ct); }
            catch (SecurityOperationException ex)
            {
                return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.Status);
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
        group.MapGet("", (BenchRunStore store) => Results.Ok(store.List()));
        group.MapGet("/{id:guid}", (Guid id, BenchRunStore store) =>
            store.Find(id) is { } run ? Results.Ok(run) : Results.NotFound(new { error = "bench-run-not-found" }));
    }

    internal static void AddBenchRuns(this IServiceCollection services, bool workerEnabled, StartupServiceRegistrationOrder registrationOrder)
    {
        services.AddSingleton<BenchRunStore>();
        services.AddSingleton<BenchKitReader>();
        services.AddSingleton<BenchRunService>();
        services.AddSingleton<BenchRunLimits>();
        if (workerEnabled) registrationOrder.Add(1620, () => services.AddHostedService<BenchRunWorker>());
    }
}
