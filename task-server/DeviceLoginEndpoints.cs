using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

/// <summary>
/// The only device sign-in routes. The first-run checklist and the Access and Execution
/// Hosts actions use the management group; every runner polls the runner group.
/// A sign-in authorizes the host's provider credentials, so the management group is Owner-only.
/// </summary>
public static class DeviceLoginEndpoints
{
    public static void MapDeviceLoginEndpoints(this WebApplication app)
    {
        var management = app.MapGroup("/api/v1/management/device-logins")
            .RequireTaskServerScope(TaskServerScopes.Management);
        management.MapPost("", async (HttpContext context, StartDeviceLoginRequest request,
            DeviceLoginSessions sessions, TaskServerStore store, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!await store.DeviceLoginHostExistsAsync(request.HostId, ct)) return Results.NotFound();
            if (!string.IsNullOrWhiteSpace(request.TargetRunnerId)
                && await store.ResolveDeviceLoginHostAsync(request.TargetRunnerId, ct) != request.HostId)
                return Results.BadRequest(new ApiError("invalid-login",
                    "The selected runner is not an active runner of this host."));
            try { return Results.Ok(sessions.Start(request.HostId, request.Provider,
                TaskServerEndpoints.Actor(context), request.TargetRunnerId, request.CodexEntryId)); }
            catch (ArgumentException ex) { return Results.BadRequest(new ApiError("invalid-login", ex.Message)); }
            catch (InvalidOperationException ex) { return Results.Conflict(new ApiError("login-active", ex.Message)); }
        }).RequireStudioRole(StudioUserRoles.Owner);
        management.MapGet("/{handle}", (HttpContext context, string handle,
            DeviceLoginSessions sessions) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var key = context.Request.Headers["X-Device-Login-Session"].ToString();
            return sessions.Get(handle, key) is { } session ? Results.Ok(session) : Results.NotFound();
        }).RequireStudioRole(StudioUserRoles.Owner);
        management.MapPost("/{handle}/cancel", async (HttpContext context, string handle,
            DeviceLoginSessions sessions, CancellationToken ct) =>
        {
            var key = context.Request.Headers["X-Device-Login-Session"].ToString();
            return await sessions.CancelAsync(handle, key, ct) ? Results.Ok() : Results.NotFound();
        }).RequireStudioRole(StudioUserRoles.Owner);
        // The Owner pastes the Claude authorization code back; only the claiming runner receives it (AGT-3243).
        management.MapPost("/{handle}/code", (HttpContext context, string handle,
            DeviceLoginCodeRequest request, DeviceLoginSessions sessions) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var key = context.Request.Headers["X-Device-Login-Session"].ToString();
            try { return sessions.SubmitCode(handle, key, request) ? Results.Ok() : Results.NotFound(); }
            catch (ArgumentException ex) { return Results.BadRequest(new ApiError("invalid-code", ex.Message)); }
            catch (InvalidOperationException ex) { return Results.Conflict(new ApiError("code-not-expected", ex.Message)); }
        }).RequireStudioRole(StudioUserRoles.Owner);

        var runner = app.MapGroup("/api/v1/runners/{runnerId}/device-login")
            .RequireTaskServerScope(TaskServerScopes.RunsClaim);
        runner.AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            var runnerId = context.Request.RouteValues["runnerId"]?.ToString();
            var principal = context.TaskServerPrincipal();
            if (principal is not { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } boundRunner }
                || !string.Equals(boundRunner, runnerId, StringComparison.Ordinal))
                return Results.Forbid();
            return await next(invocation);
        });
        runner.MapPost("/claim", async (string runnerId, TaskServerStore store,
            DeviceLoginSessions sessions, CancellationToken ct) =>
        {
            var host = await store.ResolveDeviceLoginHostAsync(runnerId, ct);
            return host is null ? Results.NotFound() : Results.Ok(sessions.Claim(host, runnerId));
        });
        runner.MapGet("/{handle}", (string runnerId, string handle, DeviceLoginSessions sessions)
            => sessions.RunnerState(handle, runnerId) is { } state
                ? Results.Ok(new DeviceLoginRunnerStateDto(state)) : Results.NotFound());
        runner.MapPost("/{handle}/instructions", (string runnerId, string handle,
            DeviceLoginInstructionsRequest request, DeviceLoginSessions sessions) =>
        {
            try { return sessions.Instructions(handle, runnerId, request) ? Results.Ok() : Results.Conflict(); }
            catch (ArgumentException ex) { return Results.BadRequest(new ApiError("invalid-instructions", ex.Message)); }
        });
        runner.MapPost("/{handle}/code", (HttpContext context, string runnerId, string handle,
            DeviceLoginSessions sessions) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!sessions.TakeCode(handle, runnerId, out var code)) return Results.NotFound();
            return code is null ? Results.NoContent() : Results.Ok(new DeviceLoginCodeDto(code));
        });
        runner.MapPost("/{handle}/completion", async (string runnerId, string handle,
            DeviceLoginCompletionRequest request, DeviceLoginSessions sessions, CancellationToken ct) =>
            await sessions.CompleteAsync(handle, runnerId, request, ct) ? Results.Ok() : Results.Conflict());
    }
}
