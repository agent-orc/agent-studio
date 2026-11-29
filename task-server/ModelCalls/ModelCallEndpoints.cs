using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal static class ModelCallEndpoints
{
    internal static void MapModelCallEndpoints(this WebApplication app)
    {
        var calls = app.MapGroup("/api/v1/projects/{project}/model-calls")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);

        calls.MapGet("/query", async (HttpContext http, string project, long fromMs, long untilMs,
            string? card, int? run, string? cursor, bool? waitCounts, TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                ModelCallStore.ValidateWindow(fromMs, untilMs, card, run, cursor);
                if (waitCounts == true && cursor is not null)
                    throw new ArgumentException("Wait counts do not support response paging.");
                return await ledger.QueryAsync(scope, fromMs, untilMs, card, run, cursor, ct, waitCounts == true);
            }));

        calls.MapGet("/{id}", async (HttpContext http, string project, string id,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeNullableAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                var detail = await ledger.DetailAsync(scope, id, ct);
                if (detail is null) return null;
                var task = await tasks.GetTaskAsync(scope.ProjectId, detail.TaskId, ct);
                return task is null ? detail : detail with
                {
                    SourceCardUrl = $"/api/v1/projects/{Uri.EscapeDataString(scope.ProjectId)}/tasks/{Uri.EscapeDataString(task.TaskId)}/artifacts"
                };
            }));

        app.MapPost("/api/v1/management/model-calls/{project}/historical-import",
            async (HttpContext http, string project, HistoricalModelCallBatch batch, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    var (scope, actor) = await RequireProjectAccessAsync(http, tasks, project, ct, import: true);
                    tasks.RequireWritable();
                    ModelCallStore.Validate(batch);
                    var ids = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var card in batch.Calls.Select(item => item.Card).Distinct(StringComparer.Ordinal))
                    {
                        var task = await tasks.GetTaskAsync(scope.ProjectId, card, ct);
                        if (task is null || task.TaskKey != card)
                            throw new ArgumentException($"Card {card} is absent from the import project.");
                        ids.Add(card, task.TaskId);
                    }
                    return await ledger.ImportAsync(scope, batch, ids, actor, ct);
                }))
            .RequireTaskServerScope(TaskServerScopes.Management)
            .RequireStudioRole(StudioUserRoles.Operator);
    }

    private static async Task<(ProjectDto Project, string Actor)> RequireProjectAccessAsync(
        HttpContext http, TaskServerStore tasks, string project, CancellationToken ct, bool import = false)
    {
        if (http.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Studio } principal)
            throw new StudioAuthorizationException("studio-required", "A Studio principal is required.");

        var token = StudioEndpoints.StudioSessionToken(http);
        if (token is null)
        {
            if (http.Request.Headers.ContainsKey(TaskServerProtocol.BrowserRequestHeader)
                || import && http.Request.Headers.ContainsKey(CredentialViewProtocol.ActingRoleHeader))
                throw new StudioAuthenticationException("authentication-required", "A Studio session is required.");
            if (import && !principal.Scopes.Contains(TaskServerScopes.ModelCallsImport))
                throw new StudioAuthorizationException("insufficient-scope", "Unattended import requires the model-calls:import scope.");
            return (await tasks.RequireProjectAsync(project, ct), principal.PrincipalId);
        }

        var user = (await tasks.GetStudioAuthStatusAsync(token, ct, touch: false)).User;
        if (user is null)
            throw new StudioAuthenticationException("authentication-required", "A Studio session is required.");
        var scope = await tasks.RequireProjectAsync(project, ct);
        if (user.Disabled || user.MustChangePassword ||
            user.Role != StudioUserRoles.Owner && !user.ProjectIds.Contains(scope.ProjectId, StringComparer.Ordinal))
            throw new StudioAuthorizationException("project-scope-denied", "Project access is required.");
        return (scope, user.UserId);
    }
}
