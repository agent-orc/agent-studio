using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer;

internal static class ModelCallEndpoints
{
    internal static void MapModelCallEndpoints(this WebApplication app)
    {
        app.MapPost("/api/v1/model-calls/invocations",
            async (HttpContext http, ModelInvocationDelivery delivery, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    if (http.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Studio or TaskServerPrincipalKinds.Engine } principal ||
                        principal.Kind == TaskServerPrincipalKinds.Engine &&
                        delivery.Context is not { Kind: "decision-job", Mode: "live", Project: not null } ||
                        !principal.Scopes.Contains(TaskServerScopes.ModelCallsPublish) ||
                        http.Request.Headers.ContainsKey(TaskServerProtocol.BrowserRequestHeader))
                        throw new StudioAuthorizationException("producer-required", "A model-call producer credential is required.");
                    tasks.RequireWritable();
                    return await ledger.IngestInvocationAsync(tasks, delivery, principal.PrincipalId, ct);
                }))
            .RequireTaskServerScope(TaskServerScopes.ModelCallsPublish)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(128 * 1024));

        app.MapPost("/api/v1/runners/{runnerId}/model-calls/invocations",
            async (HttpContext http, string runnerId, CodingModelInvocation invocation, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
            {
                if (http.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Runner } principal ||
                    principal.RunnerId != runnerId)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    tasks.RequireWritable();
                    return await ledger.IngestCodingInvocationAsync(tasks, principal, invocation, ct);
                });
            })
            .RequireTaskServerScope(TaskServerScopes.RunsWrite)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(128 * 1024));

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
                await ledger.ReconcileOneShotCreationsAsync(scope, tasks, ct, fromMs, untilMs);
                return await ledger.QueryAsync(scope, fromMs, untilMs, card, run, cursor, ct, waitCounts == true);
            }));

        calls.MapGet("/explore", async (HttpContext http, string project, long fromMs, long untilMs,
            string? card, int? run, string? cursor, [AsParameters] ExplorerScope filters,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                ModelCallStore.ValidateWindow(fromMs, untilMs, card, run, cursor);
                ModelCallStore.ValidateExplorer(filters, fromMs, untilMs, run);
                await ledger.ReconcileOneShotCreationsAsync(scope, tasks, ct, fromMs, untilMs);
                return await ledger.QueryAsync(scope, fromMs, untilMs, card, run, cursor, ct, explorer: filters);
            }));

        calls.MapGet("/report-query", async (HttpContext http, string project, long fromMs, long untilMs,
            string? snapshot, TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                ModelCallStore.ValidateWindow(fromMs, untilMs, null, null, null);
                ModelCallStore.ValidateExplorer(new(Snapshot: snapshot), fromMs, untilMs, null);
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

        calls.MapGet("/pipeline", (HttpContext http, string project, long fromMs, long untilMs,
            string? card, [AsParameters] ExplorerScope filters, TaskServerStore tasks, ModelCallStore ledger,
            CancellationToken ct) => ReadStandingAsync(http, project, fromMs, untilMs, card, filters, tasks, ledger, false, ct));

        calls.MapGet("/lifecycle", (HttpContext http, string project, long fromMs, long untilMs,
            string card, [AsParameters] ExplorerScope filters, TaskServerStore tasks, ModelCallStore ledger,
            CancellationToken ct) => ReadStandingAsync(http, project, fromMs, untilMs, card, filters, tasks, ledger, true, ct));

        calls.MapPost("/what-if", async (HttpContext http, string project, ModelCallScenarioRequest request,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                ModelCallStore.ValidateWindow(request.FromMs, request.UntilMs, request.Card, request.Run, null);
                var filters = new ExplorerScope(Host: request.Host, Model: request.Model, Level: request.Level,
                    Step: request.Step, Cause: request.Cause, Kind: request.Kind, CardClass: request.CardClass,
                    Snapshot: request.Snapshot, Bucket: request.Bucket);
                ModelCallStore.ValidateExplorer(filters, request.FromMs, request.UntilMs, request.Run);
                return await ledger.RunScenarioAsync(scope, request, filters, ct);
            }))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8 * 1024));

        calls.MapGet("/one-shot-usage", async (HttpContext http, string project, long fromMs, long untilMs,
            string? card, TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                ModelCallStore.ValidateWindow(fromMs, untilMs, card, null, null);
                await ledger.ReconcileOneShotCreationsAsync(scope, tasks, ct, fromMs, untilMs);
                return await ledger.ReadOneShotCoverageAsync(scope, fromMs, untilMs, card, ct);
            }));

        app.MapGet("/api/v1/workspaces/{workspace}/model-calls/one-shot-usage",
            async (HttpContext http, string workspace, long fromMs, long untilMs, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    if (http.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Studio })
                        throw new StudioAuthorizationException("studio-required", "A Studio principal is required.");
                    ModelCallStore.ValidateWindow(fromMs, untilMs, null, null, null);
                    if (workspace == "installation") workspace = "";
                    else if (!(await tasks.ListWorkspacesAsync(ct)).Any(item => item.WorkspaceId == workspace))
                        throw new KeyNotFoundException("Workspace was not found.");
                    return await ledger.ReadOneShotCoverageAsync(ModelCallStore.OneShotScope(workspace, ""),
                        fromMs, untilMs, null, ct);
                }))
            .RequireTaskServerScope(TaskServerScopes.Management)
            .RequireStudioRole(StudioUserRoles.Owner);

        app.MapPost("/api/v1/one-shot-jobs/usage",
            async (HttpContext http, OneShotLedgerDelivery delivery, TaskServerStore tasks, ModelCallStore ledger,
                CancellationToken ct) =>
            {
                var principal = http.TaskServerPrincipal();
                if (principal is not null && (principal.Kind != TaskServerPrincipalKinds.Runner
                    || principal.RunnerId != delivery.RunnerId))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    tasks.RequireWritable();
                    ModelCallStore.ValidateOneShot(delivery);
                    var authority = await tasks.AuthorizeOneShotLedgerAsync(delivery, principal?.PrincipalId ?? "local", ct)
                        ?? throw new StudioAuthorizationException("one-shot-claim-denied", "The one-shot usage claim was not found.");
                    return await ledger.IngestOneShotAsync(authority, delivery, ct);
                });
            })
            .RequireAnyTaskServerScope(TaskServerScopes.RunsWrite, TaskServerScopes.ReviewsWrite)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(128 * 1024));

        calls.MapGet("/coverage", async (HttpContext http, string project, long fromMs, long untilMs,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                ModelCallStore.ValidateWindow(fromMs, untilMs, null, null, null);
                return await ledger.ReadCoverageAsync(scope, fromMs, untilMs, ct);
            }));

        app.MapPost("/api/v1/runners/{runnerId}/model-calls/codex",
            async (HttpContext http, string runnerId, CodexCallBatch batch, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
            {
                if (http.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } bound } principal
                    || bound != runnerId)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    tasks.RequireWritable();
                    ModelCallStore.Validate(batch);
                    if (batch.Launch.ReviewStepId is not null)
                        throw new ArgumentException("Review capture requires the review ingestion route.");
                    var authority = await tasks.AuthorizeCodexCaptureAsync(principal, batch.Launch, ct);
                    return await ledger.IngestCodexAsync(authority, batch, ct);
                });
            })
            .RequireTaskServerScope(TaskServerScopes.RunsClaim)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(256 * 1024));

        app.MapPost("/api/v1/runners/{runnerId}/model-calls/review-codex",
            async (HttpContext http, string runnerId, CodexCallBatch batch, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
            {
                if (http.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } bound } principal
                    || bound != runnerId)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                return await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    tasks.RequireWritable();
                    ModelCallStore.Validate(batch);
                    var authority = await tasks.AuthorizeReviewCodexCaptureAsync(principal, batch.Launch, ct);
                    return await ledger.IngestCodexAsync(authority, batch, ct);
                });
            })
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(256 * 1024));

        calls.MapGet("/review-settlements/{attemptId}", async (HttpContext http, string project, string attemptId,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeNullableAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                var settlement = await tasks.ReadReviewModelCallSettlementAsync(scope.ProjectId, attemptId, ct);
                return settlement is null ? null : await ledger.ReconcileReviewModelCallsAsync(scope, settlement, ct);
            }));

        calls.MapGet("/{id}", async (HttpContext http, string project, string id, int? usageRevision, int? priceRevision, string? snapshot,
            TaskServerStore tasks, ModelCallStore ledger, CancellationToken ct) =>
            await TaskServerEndpoints.InvokeNullableAsync(async () =>
            {
                var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                if (usageRevision is <= 0 || priceRevision is <= 0 || priceRevision.HasValue && !usageRevision.HasValue)
                    throw new ArgumentException("A price revision requires a positive usage revision.");
                if (!ModelCallStore.IsCallId(id)) return null;
                if (snapshot is null) await ledger.ReconcileOneShotCreationsAsync(scope, tasks, ct, call: id);
                var detail = await ledger.DetailAsync(scope, id, ct, usageRevision, priceRevision, snapshot);
                if (detail is null || detail.TaskId.Length == 0) return detail;
                var task = await tasks.GetTaskAsync(scope.ProjectId, detail.TaskId, ct);
                return task is null ? detail : detail with
                {
                    SourceCardUrl = $"/api/v1/projects/{Uri.EscapeDataString(scope.ProjectId)}/tasks/{Uri.EscapeDataString(task.TaskId)}/artifacts"
                };
            }));

        app.MapPost("/api/v1/management/model-calls/{project}/{id}/repair-price",
            async (HttpContext http, string project, string id, ModelCallPriceRepair repair, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeNullableAsync(async () =>
                {
                    var (scope, actor) = await RequireProjectAccessAsync(http, tasks, project, ct, import: true);
                    tasks.RequireWritable();
                    if (repair.UsageRevision < 1 || repair.ExpectedPriceRevision is < 1 or int.MaxValue)
                        throw new ArgumentException("Positive current usage and price revisions are required.");
                    return await ledger.RepairPriceAsync(scope, id, repair, actor, ct);
                }))
            .RequireTaskServerScope(TaskServerScopes.Management)
            .RequireStudioRole(StudioUserRoles.Operator);

        app.MapPost("/api/v1/management/model-calls/{project}/backfill",
            async (HttpContext http, string project, ModelCallBackfillBatch batch, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct, import: true);
                    tasks.RequireWritable();
                    return await ledger.StageBackfillAsync(scope, batch, ct);
                }))
            .RequireTaskServerScope(TaskServerScopes.Management)
            .RequireStudioRole(StudioUserRoles.Operator);

        app.MapGet("/api/v1/management/model-calls/{project}/backfill",
            async (HttpContext http, string project, long fromMs, long untilMs, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct, import: true);
                    return await ledger.AuditBackfillAsync(scope, fromMs, untilMs, ct);
                }))
            .RequireTaskServerScope(TaskServerScopes.Management)
            .RequireStudioRole(StudioUserRoles.Operator);

        calls.MapGet("/archive",
            async (HttpContext http, string project, long dayMs, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                    return await ledger.ReadArchiveAsync(scope, dayMs, ct);
                }));

        calls.MapGet("/archive/cards/{card}",
            async (HttpContext http, string project, string card, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeNullableAsync(async () =>
                {
                    var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
                    var task = await tasks.GetTaskAsync(scope.ProjectId, card, ct);
                    return task is null ? null : await ledger.ReadArchivedCardAsync(scope, task.TaskId, ct);
                }));

        app.MapPost("/api/v1/management/model-calls/{project}/archive/repair-price",
            async (HttpContext http, string project, ModelCallRollupPriceRepair repair, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct, import: true);
                    tasks.RequireWritable();
                    return await ledger.RepairArchivePriceAsync(scope, repair, ct);
                }))
            .RequireTaskServerScope(TaskServerScopes.Management)
            .RequireStudioRole(StudioUserRoles.Operator);

        app.MapPost("/api/v1/management/model-calls/{project}/erase",
            async (HttpContext http, string project, ModelCallProjectErasure request, TaskServerStore tasks,
                ModelCallStore ledger, CancellationToken ct) =>
                await TaskServerEndpoints.InvokeAsync(async () =>
                {
                    var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct, import: true);
                    tasks.RequireWritable();
                    if (StudioEndpoints.StudioSessionToken(http) is null)
                        throw new StudioAuthenticationException("authentication-required", "An owner session is required for erasure.");
                    return await ledger.EraseProjectAsync(scope, request, ct);
                }))
            .RequireTaskServerScope(TaskServerScopes.Management)
            .RequireStudioRole(StudioUserRoles.Owner);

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

    private static Task<IResult> ReadStandingAsync(HttpContext http, string project, long from, long until,
        string? card, ExplorerScope filters, TaskServerStore tasks, ModelCallStore ledger, bool lifecycle,
        CancellationToken ct) => TaskServerEndpoints.InvokeAsync(async () =>
    {
        var (scope, _) = await RequireProjectAccessAsync(http, tasks, project, ct);
        ModelCallStore.ValidateWindow(from, until, card, null, null);
        ModelCallStore.ValidateExplorer(filters, from, until, null);
        var task = card is null ? null : await tasks.GetTaskAsync(scope.ProjectId, card, ct);
        if (lifecycle && task is null)
            throw new KeyNotFoundException("The card was not found in this project.");

        await ledger.ReconcileOneShotCreationsAsync(scope, tasks, ct, from, until);
        var view = await ledger.ReadStandingAsync(scope, from, until, task?.TaskKey ?? card, filters, ct);
        var start = from + (filters.Bucket ?? 0);
        var end = filters.Bucket.HasValue ? Math.Min(until, start + ModelCallStore.AtomMs(from, until)) : until;
        var controls = card is not null && task is null ? []
            : await tasks.ReadStandingControlsAsync(scope, start, end, task, filters, view.DetailFromMs, lifecycle, ct);
        return view with
        {
            Rows = view.Rows.Concat(controls.Take(ModelCallStore.StandingLimit)).ToArray(),
            EvidenceTruncated = view.EvidenceTruncated || controls.Count > ModelCallStore.StandingLimit,
        };
    });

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
