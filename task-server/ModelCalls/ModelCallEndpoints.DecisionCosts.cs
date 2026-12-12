using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal static partial class ModelCallEndpoints
{
    private static void MapDecisionCostEndpoint(WebApplication app)
    {
        app.MapPost("/api/v1/model-calls/decision-cost", async (HttpContext http, string? project,
            string? workspace, DecisionCostLedgerRequest request, TaskServerStore tasks,
            ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                if (http.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Studio }
                    || StudioEndpoints.StudioSessionToken(http) is not null
                    || http.Request.Headers.ContainsKey(TaskServerProtocol.BrowserRequestHeader)
                    || http.Request.Headers.ContainsKey(CredentialViewProtocol.ActingRoleHeader))
                    throw new StudioAuthorizationException("studio-required", "A Studio reporting credential is required.");
                var scope = project is not null ? await tasks.RequireProjectAsync(project, ct)
                    : workspace is not null ? await RequireWorkspaceReportSourceAsync(http, workspace, tasks, ct)
                    : ModelCallStore.OneShotScope("", "");
                return await ledger.ReadDecisionCostAsync(scope, request, ct);
            })).RequireTaskServerScope(TaskServerScopes.TasksRead);
    }
}
