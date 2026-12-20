using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal static partial class ModelCallEndpoints
{
    private static void MapReportEndpoints(WebApplication app, RouteGroupBuilder calls)
    {
        calls.MapGet("/report-query", async (HttpContext http, string project, long fromMs, long untilMs,
            string? snapshot, TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                ModelCallStore.ValidateWindow(fromMs, untilMs, null, null, null);
                ModelCallStore.ValidateExplorer(new() { Snapshot = snapshot }, fromMs, untilMs, null);
                await ledger.ReconcileOneShotCreationsAsync(scope, tasks, ct, fromMs, untilMs);
                return await ledger.QueryReportAsync(scope, fromMs, untilMs, snapshot, tasks, ct);
            }));

        calls.MapGet("/report-policy", async (HttpContext http, string project,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                return await ledger.ReadReportPolicyAsync(scope, ct);
            }));

        var workspaceReports = app.MapGroup("/api/v1/workspaces/{workspace}/model-calls")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        workspaceReports.MapGet("/report-query", async (HttpContext http, string workspace, long fromMs, long untilMs,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var scope = await RequireWorkspaceReportSourceAsync(http, workspace, tasks, ct);
                ModelCallStore.ValidateWindow(fromMs, untilMs, null, null, null);
                return await ledger.QueryReportAsync(scope, fromMs, untilMs, null, tasks, ct);
            }));
        workspaceReports.MapGet("/report-policy", async (HttpContext http, string workspace,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var scope = await RequireWorkspaceReportSourceAsync(http, workspace, tasks, ct);
                return await ledger.ReadReportPolicyAsync(scope, ct);
            }));
    }

    private static async Task<ProjectDto> RequireWorkspaceReportSourceAsync(HttpContext http, string workspace,
        TaskServerStore tasks, CancellationToken ct)
    {
        if (http.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Studio }
            || StudioEndpoints.StudioSessionToken(http) is not null
            || http.Request.Headers.ContainsKey(TaskServerProtocol.BrowserRequestHeader)
            || http.Request.Headers.ContainsKey(CredentialViewProtocol.ActingRoleHeader))
            throw new StudioAuthorizationException("studio-required", "A Studio reporting credential is required.");
        if (!(await tasks.ListWorkspacesAsync(ct)).Any(item => item.WorkspaceId == workspace))
            throw new KeyNotFoundException("Workspace was not found.");
        return ModelCallStore.OneShotScope(workspace, "");
    }
}
