using AgentStudio.CliHosting;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.AttemptCredentials;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

public static class TaskServerEndpoints
{
    public static void MapTaskServerEndpoints(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Ok(new { status = "live" }));
        app.MapGet("/readyz", (TaskServerStore store) => store.AuthorityReady
            ? Results.Ok(new { status = "ready", authority = "restored", mode = store.Mode.ToString() })
            : Results.Json(new ApiError("authority-not-ready", "Lease and fence authority has not been restored."), statusCode: 503));

        var api = app.MapGroup("/api/v1")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        api.MapGet("/studio/projects/{project}/result-push-events", async (
            HttpContext context, string project, long? after, TaskServerStore store, CancellationToken ct) =>
        {
            if (context.TaskServerPrincipal() is { Kind: not TaskServerPrincipalKinds.Studio })
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return await InvokeAsync(() => store.ListProjectResultPushEventsAsync(project, after ?? 0, ct));
        });
        api.MapGet("/protocol", (TaskServerStore store) => Results.Ok(store.Status().Protocol));
        // AGT-5789: backend-only sync of Studio's codex-runs-per-sign-in policy into this process's
        // claim plane. Not reachable by runners; it carries no operator-facing validation of its own
        // because backend (the store of record) already validated and versioned the values it sends.
        api.MapPut("/codex-runs-per-sign-in-cache", (CodexRunsPerSignInCacheUpdateRequest request, CodexRunsPerSignInCache cache) =>
        {
            cache.Update(request.Global, request.HostOverrides);
            return Results.Ok();
        }).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        api.MapPost("/one-shot-jobs", async (HttpContext context, OneShotJobRequest request, TaskServerStore store,
            CancellationToken ct) => await InvokeAsync(() => store.CreateOneShotJobAsync(request, ct,
                context.Items["StudioActorId"] as string ?? context.TaskServerPrincipal()?.PrincipalId ?? "local")))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        api.MapGet("/one-shot-jobs/{jobId}", async (string jobId, TaskServerStore store,
            CancellationToken ct) => await InvokeAsync(() => store.GetOneShotJobAsync(jobId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        api.MapPost("/one-shot-jobs/claim", async (HttpContext context, OneShotJobClaimRequest request,
            TaskServerStore store, CancellationToken ct) =>
        {
            if (RunnerIdentityMismatch(context, request.RunnerId) is { } mismatch) return mismatch;
            return await InvokeOneShotClaimAsync(() => store.ClaimOneShotJobAsync(request, ct,
                context.TaskServerPrincipal()?.PrincipalId ?? "local"));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim)
            .RequireAnyTaskServerScope(TaskServerScopes.RunsClaim, TaskServerScopes.ReviewsClaim);
        api.MapPost("/one-shot-jobs/capacity", async (HttpContext context, OneShotJobCapacityUpdate request,
            TaskServerStore store, CancellationToken ct) =>
        {
            if (RunnerIdentityMismatch(context, request.RunnerId) is { } mismatch) return mismatch;
            return await InvokeAsync(() => store.UpdateOneShotJobCapacityAsync(request, ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireAnyTaskServerScope(TaskServerScopes.RunsWrite, TaskServerScopes.ReviewsWrite);
        api.MapPost("/one-shot-jobs/complete", async (HttpContext context, OneShotJobCompletion request,
            TaskServerStore store, CancellationToken ct) =>
        {
            if (RunnerIdentityMismatch(context, request.RunnerId) is { } mismatch) return mismatch;
            return await InvokeAsync(() => store.CompleteOneShotJobAsync(request, ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireAnyTaskServerScope(TaskServerScopes.RunsWrite, TaskServerScopes.ReviewsWrite);
        api.MapGet("/failure-fingerprints", async (
            string? fingerprint, DateTime? sinceUtc, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ReadFailureFingerprintsAsync(fingerprint, sinceUtc, ct)));
        api.MapGet("/management/provider-health-items", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListProviderHealthItemsAsync(ct)))
            .RequireTaskServerScope(TaskServerScopes.Management);
        api.MapGet("/management/failure-fingerprints", async (
            string? fingerprint, DateTime? sinceUtc, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ReadFailureFingerprintsAsync(fingerprint, sinceUtc, ct)))
            .RequireTaskServerScope(TaskServerScopes.Management);
        api.MapPost("/failure-fingerprints", async (
            HttpContext context, RecordFailureFingerprintRequest request,
            TaskServerStore store, CancellationToken ct) =>
        {
            var scopes = context.TaskServerPrincipal()?.Scopes;
            if (scopes is null || !(scopes.Contains(TaskServerScopes.ReviewsWrite)
                                    || scopes.Contains(TaskServerScopes.RunsWrite)
                                    || scopes.Contains(TaskServerScopes.TasksWrite)))
                return Results.Forbid();
            return await InvokeAsync(() => store.RecordFailureFingerprintAsync(request, ct),
                StatusCodes.Status201Created);
        }).RequireAnyTaskServerScope(
            TaskServerScopes.ReviewsWrite,
            TaskServerScopes.RunsWrite,
            TaskServerScopes.TasksWrite);
        api.MapPost("/protocol/compatibility", async (ProtocolCompatibilityRequest request, TaskServerStore store,
            CancellationToken ct) =>
        {
            var server = store.Status().Protocol;
            var supported = TaskServerProtocol.Supports(request.ProtocolVersion)
                && request.ProtocolVersion <= server.Current
                && request.ClientKind is "studio" or "runner" or "review-runner" or "management"
                    or TaskServerProtocol.EngineClientKind;
            var reason = supported
                ? null
                : !server.ClientKinds.Contains(request.ClientKind, StringComparer.Ordinal)
                    ? $"Client kind '{request.ClientKind}' is not supported. Supported client kinds: " +
                      $"{string.Join(", ", server.ClientKinds)}."
                    : $"Client protocol {request.ProtocolVersion} is outside the supported range " +
                      $"{server.MinimumSupported}-{server.Current}.";
            var response = new ProtocolCompatibilityResponse(
                supported,
                server,
                reason);
            if (!supported && request.ProtocolVersion > server.Current
                && (request.ClientKind is "runner" or "review-runner" or TaskServerProtocol.EngineClientKind))
                await store.AppendStudioStreamEventAsync("protocol.startup-refused", null, null,
                    new ProtocolStartupRefusalEvent("task-server-protocol-older", request.ClientKind,
                        request.ClientVersion, request.ProtocolVersion, server.ServerVersion, server.Current,
                        reason!), ct);
            return supported ? Results.Ok(response) : Results.Json(response, statusCode: StatusCodes.Status426UpgradeRequired);
        });
        // Authenticated attach handshake of the loopback Studio connector: it
        // proves the stored credential is a Studio principal and negotiates the
        // /api/v1 and Studio hub versions before any Studio request is forwarded.
        api.MapPost("/protocol/attach", (
            HttpContext context,
            ProtocolAttachRequest request,
            TaskServerStore store,
            TaskServerBootstrapOptions bootstrap) =>
        {
            var server = store.Status().Protocol;
            var principal = context.TaskServerPrincipal();
            var decision = StudioAttachPolicy.Decide(
                request,
                principal?.Kind,
                bootstrap.RequiresAuthentication,
                server,
                TaskServerHubProtocol.StudioRange());
            var response = new ProtocolAttachResponse(
                decision.Attached,
                decision.Code,
                server,
                decision.ApiProtocol,
                decision.HubProtocol,
                decision.Attached ? TaskServerHubProtocol.StudioHubPath : null,
                principal?.PrincipalId,
                decision.Reason);
            return Results.Json(response, statusCode: decision.StatusCode);
        });
        api.MapGet("/artifact-limits", (IOptions<TaskServerOptions> configured) =>
        {
            var options = configured.Value;
            var requestBytes = Math.Max(1, options.MaxRequestBodyBytes);
            var maxTotalBytes = Math.Max(1, options.ResultArtifactMaxTotalBytes);
            var configuredFileBytes = Math.Min(Math.Max(1, options.ResultArtifactMaxFileBytes), maxTotalBytes);
            return Results.Ok(new ArtifactTransferLimitsResponse(
                requestBytes,
                Math.Min(configuredFileBytes, RequestSafeArtifactBytes(requestBytes)),
                maxTotalBytes,
                requestBytes >= ArtifactChunkProtocol.MaxChunkBytes * 2L
                    ? configuredFileBytes
                    : null,
                ArtifactPackageProtocol.MaxFiles));
        });

        api.MapGet("/runner/tasks/{taskKey}/attachments/{fileName}", async (
            string taskKey, string fileName, TaskServerStore store, CancellationToken ct) =>
        {
            try
            {
                var attachment = await store.GetRunnerTaskAttachmentAsync(taskKey, fileName, ct);
                return attachment is null
                    ? Results.NotFound(new ApiError("not-found", "Task attachment was not found."))
                    : Results.Bytes(attachment.Value.Content, attachment.Value.Meta.MediaType);
            }
            catch (Exception exception)
            {
                return MapError(exception);
            }
        });

        api.MapGet("/workspaces", async (HttpContext context, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(async () =>
            {
                var workspaces = await store.ListWorkspacesAsync(ct);
                var status = await store.GetStudioAuthStatusAsync(StudioEndpoints.StudioSessionToken(context), ct);
                if (status.User?.Role != StudioUserRoles.Contributor) return workspaces;
                var projects = await store.ListProjectsAsync(null, ct);
                var allowed = projects.Where(project => status.User.ProjectIds.Contains(project.ProjectId, StringComparer.Ordinal))
                    .Select(project => project.WorkspaceId).ToHashSet(StringComparer.Ordinal);
                return workspaces.Where(workspace => allowed.Contains(workspace.WorkspaceId)).ToArray();
            }));
        api.MapPost("/workspaces", async (HttpContext context, CreateWorkspaceRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CreateWorkspaceAsync(request, Actor(context), ct), StatusCodes.Status201Created))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        api.MapGet("/projects", async (string? workspaceId, HttpContext context, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(async () =>
            {
                var projects = await store.ListProjectsAsync(workspaceId, ct);
                // A runner credential sees the projects its host is bound to (SM-9).
                if (await RunnerRouteAuthorization.RunnerBindingAsync(context, store) is { } binding)
                    return projects.Where(project => binding.Projects.Allows(project.ProjectId)).ToArray();
                var status = await store.GetStudioAuthStatusAsync(StudioEndpoints.StudioSessionToken(context), ct);
                return status.User?.Role == StudioUserRoles.Contributor
                    ? projects.Where(project => status.User.ProjectIds.Contains(project.ProjectId, StringComparer.Ordinal)).ToArray()
                    : projects;
            }));
        api.MapPost("/projects", async (HttpContext context, CreateProjectRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CreateProjectAsync(request, Actor(context), ct), StatusCodes.Status201Created))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        api.MapGet("/projects/{projectId}/placement", async (
            string projectId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetProjectPlacementAsync(projectId, ct)));
        api.MapGet("/projects/{projectId}/placement/admissions", async (
            string projectId, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListProjectPlacementAdmissionsAsync(projectId, ct)));
        api.MapPut("/projects/{projectId}/placement", async (
            HttpContext context, string projectId, UpdateProjectPlacementRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.UpdateProjectPlacementAsync(
                projectId, request, Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        var orchestratorContexts = api.MapGroup("/orchestrator-contexts");
        orchestratorContexts.MapGet("", async (
            bool? includeHidden,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(async () => new OrchestratorContextListResponse(
                await store.ListOrchestratorContextsAsync(includeHidden == true, ct))));
        orchestratorContexts.MapPost("/archive-state", async (
            HttpContext context,
            SetOrchestratorContextArchivedRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.SetOrchestratorContextArchivedAsync(
                request.ContextKey, request.Archived, Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestratorContexts.MapPut("/projects/{projectIdentity}", async (
            HttpContext context,
            string projectIdentity,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.EnsureOrchestratorContextAsync(
                projectIdentity, null, Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestratorContexts.MapPut("/projects/{projectIdentity}/tasks/{taskIdentity}", async (
            HttpContext context,
            string projectIdentity,
            string taskIdentity,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.EnsureOrchestratorContextAsync(
                projectIdentity, taskIdentity, Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestratorContexts.MapPut("/projects/{projectIdentity}/workbenches/{workbenchIdentity}", async (
            HttpContext context,
            string projectIdentity,
            string workbenchIdentity,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.EnsureOrchestratorWorkbenchContextAsync(
                projectIdentity, workbenchIdentity, Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestratorContexts.MapGet("/projects/{projectIdentity}/turns", async (
            HttpContext context,
            string projectIdentity,
            int? limit,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ReadOrchestratorContextAsync(
                projectIdentity, null, limit ?? 500, Actor(context), ct)));
        orchestratorContexts.MapGet("/projects/{projectIdentity}/tasks/{taskIdentity}/turns", async (
            HttpContext context,
            string projectIdentity,
            string taskIdentity,
            int? limit,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ReadOrchestratorContextAsync(
                projectIdentity, taskIdentity, limit ?? 500, Actor(context), ct)));
        orchestratorContexts.MapGet("/projects/{projectIdentity}/workbenches/{workbenchIdentity}/turns", async (
            HttpContext context,
            string projectIdentity,
            string workbenchIdentity,
            int? limit,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ReadOrchestratorWorkbenchContextAsync(
                projectIdentity, workbenchIdentity, limit ?? 500, Actor(context), ct)));
        orchestratorContexts.MapPost("/projects/{projectIdentity}/turns", async (
            HttpContext context,
            string projectIdentity,
            AppendOrchestratorContextTurnRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.AppendOrchestratorContextTurnAsync(
                projectIdentity, null, request, Actor(context), ct), StatusCodes.Status201Created))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestratorContexts.MapPost("/projects/{projectIdentity}/tasks/{taskIdentity}/turns", async (
            HttpContext context,
            string projectIdentity,
            string taskIdentity,
            AppendOrchestratorContextTurnRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.AppendOrchestratorContextTurnAsync(
                projectIdentity, taskIdentity, request, Actor(context), ct), StatusCodes.Status201Created))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestratorContexts.MapPost("/projects/{projectIdentity}/workbenches/{workbenchIdentity}/turns", async (
            HttpContext context,
            string projectIdentity,
            string workbenchIdentity,
            AppendOrchestratorContextTurnRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.AppendOrchestratorWorkbenchContextTurnAsync(
                projectIdentity, workbenchIdentity, request, Actor(context), ct), StatusCodes.Status201Created))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestratorContexts.MapPost("/projects/{projectIdentity}/legacy-import", async (
            HttpContext context,
            string projectIdentity,
            ImportLegacyOrchestratorChatRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ImportLegacyOrchestratorChatAsync(
                projectIdentity, request, Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        var hosts = api.MapGroup("/hosts");
        hosts.MapGet("/{hostId}/runtime-capacity", async (
            string hostId,
            RuntimeCapacitySettingsService capacity,
            CancellationToken ct)
            => await InvokeNullableAsync(() => capacity.GetAsync(hostId, ct)));
        hosts.MapPut("/{hostId}/runtime-capacity", async (
            HttpContext context,
            string hostId,
            UpdateRuntimeCapacitySettingsRequest request,
            RuntimeCapacitySettingsService capacity,
            CancellationToken ct)
            => await InvokeAsync(() => capacity.UpdateAsync(
                hostId,
                request,
                Actor(context),
                ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        hosts.MapGet("/{hostId}/placement-advertisement", async (
            string hostId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetHostPlacementAsync(hostId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        hosts.MapPut("/{hostId}/placement-advertisement", async (
            HttpContext context, string hostId, UpsertHostPlacementRequest request,
            TaskServerStore store, CancellationToken ct)
            => RunnerIdentityMismatch(context, request.RunnerId)
               ?? await InvokeAsync(() => store.UpsertHostPlacementAsync(hostId, request, Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);
        hosts.MapGet("/placement-shadow", async (
            string? taskId, string? projectId, string? projectName, string[]? runnerIds,
            DateTimeOffset? observedSince, DateTimeOffset? observedThrough, int? limit, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(async () =>
            {
                var (canonicalProjectId, receipts) = await store.ReadPlacementShadowReceiptsAsync(taskId, limit ?? 100, ct, projectId, projectName,
                    runnerIds, observedSince?.UtcDateTime, observedThrough?.UtcDateTime);
                return new
                {
                    projectId = canonicalProjectId,
                    receipts,
                    differenceCount = receipts.Count(item =>
                        item.ActualStatus == "claimed" && item.ShadowStatus != "eligible"
                        || item.ActualStatus != "claimed" && item.ShadowStatus == "eligible"),
                };
            }))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        hosts.MapGet("/{hostId}/project-policy", async (
            string hostId,
            HostProjectPolicyService projectPolicy,
            CancellationToken ct)
            => await InvokeNullableAsync(() => projectPolicy.GetAsync(hostId, ct)));
        hosts.MapPut("/{hostId}/project-policy", async (
            HttpContext context,
            string hostId,
            UpdateHostProjectPolicyRequest request,
            HostProjectPolicyService projectPolicy,
            CancellationToken ct)
            => await InvokeAsync(() => projectPolicy.UpdateAsync(
                hostId,
                request,
                Actor(context),
                ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        api.MapGet("/projects/{projectId}/tasks", async (string projectId, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListTasksAsync(projectId, ct)));
        api.MapGet("/projects/{projectId}/tasks/{taskIdentity}", async (
            HttpContext context, string projectId, string taskIdentity, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(async () =>
            {
                var task = await store.GetTaskAsync(projectId, taskIdentity, ct);
                return task is not null && RunnerRouteAuthorization.CardLifecycleOnly(context)
                    ? RunnerRouteAuthorization.LifecycleOnly(task)
                    : task;
            }));
        api.MapGet("/projects/{projectId}/tasks/{taskIdentity}/attempts", async (
            string projectId, string taskIdentity, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListAttemptsAsync(projectId, taskIdentity, ct)));
        api.MapGet("/projects/{projectId}/tasks/{taskIdentity}/history", async (
            string projectId, string taskIdentity, long? after, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetTaskHistoryAsync(projectId, taskIdentity, after ?? 0, ct)));
        api.MapPost("/projects/{projectId}/tasks", async (
            HttpContext context, string projectId, CreateTaskRequest request, TaskServerStore store,
            TaskServerBootstrapOptions options, CancellationToken ct)
            => StudioProductSession.IsProduct(context) && !StudioProductSession.AllowsCreate(request.State)
                ? StudioProductSession.Denied()
                : request.MagazineDeliverable is not null
                    ? await StudioTaskLifecycleExtrasEndpoints.CreateStudioCard(context,
                        new StudioCreateTaskRequest(projectId, request.Title, request.Body, request.State, request.TaskId, request.TaskKey)
                        { Mode = request.Mode, Kind = request.Kind, MagazineDeliverable = request.MagazineDeliverable,
                            CompatibilityFields = request.CompatibilityFields, CreationCorrelationId = request.CreationCorrelationId,
                            InitialTagIds = request.InitialTagIds, Summary = request.Summary }, store, options, ct)
                    : await CreateTaskAsync(context, request.CompatibilityFields,
                        () => store.CreateTaskAsync(projectId,
                            StudioProductSession.IsProduct(context) ? request with { Mode = null, InitialTagIds = null } : request, Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        api.MapPut("/projects/{projectId}/tasks/{taskIdentity}", async (
            HttpContext context, string projectId, string taskIdentity, UpdateTaskRequest request, TaskServerStore store, CancellationToken ct)
            => await StudioProductSession.AllowsUpdateAsync(context, store, projectId, taskIdentity, request, ct)
                ? await InvokeNullableAsync(() => store.UpdateTaskAsync(projectId, taskIdentity, request, Actor(context), ct))
                : StudioProductSession.Denied())
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        var runners = api.MapGroup("/runners")
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);
        runners.MapGet("", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListHostProjectionsAsync(ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        runners.MapPut("/{runnerId}", async (
            HttpContext context, string runnerId, RegisterRunnerRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            // SM-9: the first registration pins the credential's host; a copy elsewhere is refused.
            if (context.TaskServerPrincipal() is { Kind: TaskServerPrincipalKinds.Runner } principal
                && await store.BindRunnerHostAsync(principal, request.HostId?.Trim() ?? string.Empty, ct) is { } refusal)
                return Results.Json(new ApiError(refusal.Code, refusal.Message), statusCode: refusal.Status);
            return await InvokeAsync(() => store.RegisterRunnerAsync(runnerId, request, Actor(context), ct));
        });
        runners.MapPost("/{runnerId}/clean-context/terminal", async (
            HttpContext context, string runnerId, string[] hashes, TaskServerStore store, CancellationToken ct) =>
        {
            if (context.TaskServerPrincipal() is not
                { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } bound } || bound != runnerId)
                return Results.Json(new ApiError("runner-identity-mismatch", "A runner can check only its own task contexts."),
                    statusCode: StatusCodes.Status403Forbidden);
            if (!CleanContextLifecycle.ValidHashes(hashes))
                return Results.BadRequest(new ApiError("clean-context-hashes-invalid", "Expected at most 512 task hashes."));
            return Results.Ok(await store.GetTerminalCleanContextHashesAsync(runnerId, hashes, ct));
        });
        runners.MapPut("/{runnerId}/capabilities", async (
            HttpContext context,
            string runnerId,
            CapabilityAdvertisementRequest request,
            TaskServerStore store,
            CancellationToken ct) =>
        {
            if (!string.Equals(runnerId, request.RunnerId, StringComparison.Ordinal))
                return Results.BadRequest(new ApiError("runner-id-mismatch", "Route and capability runner ids differ."));
            request = HeartbeatPeer.Stamp(request, context.Connection.RemoteIpAddress, context.Request.Scheme, DateTime.UtcNow);
            return await InvokeAsync(() => store.AdvertiseCapabilitiesAsync(request, Actor(context), ct));
        });
        runners.MapPost("/{runnerId}/quota/claim", async (
            HttpContext context, string runnerId, HostQuotaClaimRequest request,
            HostQuotaCoordinator quota, TaskServerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (context.TaskServerPrincipal() is not
                { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } bound }
                || bound != runnerId) return Results.Forbid();
            var hosts = await store.ListRunnerCapabilitySnapshotsAsync(ct);
            var now = clock.GetUtcNow().UtcDateTime;
            var healthy = hosts.Where(host => HostQuotaCapabilityPolicy.Healthy(host, request.Provider, now))
                .Select(host => host.RunnerId).ToHashSet(StringComparer.Ordinal);
            var current = hosts.FirstOrDefault(host => host.RunnerId == runnerId
                && host.InstanceId == request.InstanceId);
            var eligible = current is not null && healthy.Contains(runnerId);
            return await InvokeAsync(async () =>
            {
                var key = current is { Status: "active" }
                    && HostQuotaCapabilityPolicy.Holds(current, request.Provider)
                    && HostQuotaCoordinator.Valid(request.Provider, request.SubscriptionKey)
                    ? await store.ObserveProviderAccountAsync(runnerId, request, ct)
                    : null;
                return quota.Claim(runnerId, request, now, eligible, healthy, key);
            });
        });
        runners.MapPut("/{runnerId}/quota/report", async (
            HttpContext context, string runnerId, HostQuotaReportRequest request,
            HostQuotaCoordinator quota, TaskServerStore store, TimeProvider clock, CancellationToken ct) =>
        {
            if (context.TaskServerPrincipal() is not
                { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } bound }
                || bound != runnerId) return Results.Forbid();
            var hosts = await store.ListRunnerCapabilitySnapshotsAsync(ct);
            var held = hosts.Any(host => host.RunnerId == runnerId && host.Status == "active"
                && host.InstanceId == request.InstanceId
                && HostQuotaCapabilityPolicy.Holds(host, request.Provider));
            var key = held ? await store.ReadBoundProviderQuotaKeyAsync(runnerId, request.InstanceId, request.Provider, ct) : null;
            return quota.Report(runnerId, request, clock.GetUtcNow().UtcDateTime, held, key)
                ? Results.Ok(new { recorded = true })
                : Results.Conflict(new ApiError("quota-report-rejected", "Quota probe lease or provider capability is invalid."));
        });
        api.MapGet("/quota/readings", (HttpContext context, HostQuotaCoordinator quota) =>
            context.TaskServerPrincipal() is { Kind: TaskServerPrincipalKinds.Studio }
                ? Results.Ok(quota.Readings())
                : Results.Forbid());
        runners.MapPost("/{runnerId}/provider-canary/{provider}", async (
            HttpContext context, string runnerId, string provider, string instanceId,
            TaskServerStore store, CancellationToken ct) =>
        {
            var principal = context.TaskServerPrincipal();
            if (principal is not { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } boundRunner }
                || !string.Equals(boundRunner, runnerId, StringComparison.Ordinal))
                return Results.Forbid();
            return await InvokeAsync(() => store.ReserveProviderCanaryAsync(runnerId, instanceId, provider, ct));
        });
        runners.MapPost("/{runnerId}/live-probe/{provider}", async (
            HttpContext context, string runnerId, string provider, string instanceId,
            TaskServerStore store, CancellationToken ct) =>
        {
            var principal = context.TaskServerPrincipal();
            if (principal is not { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } boundRunner }
                || !string.Equals(boundRunner, runnerId, StringComparison.Ordinal))
                return Results.Forbid();
            return await InvokeAsync(() => store.AdmitLiveProbeAsync(runnerId, instanceId, provider, ct));
        });
        runners.MapGet("/{runnerId}/provider-comparison", async (
            HttpContext context, string runnerId, string provider, string? generation,
            string requestShape, string effectiveSource, string failureSignature,
            TaskServerStore store, CancellationToken ct) =>
        {
            var principal = context.TaskServerPrincipal();
            if (principal is not { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } boundRunner }
                || !string.Equals(boundRunner, runnerId, StringComparison.Ordinal))
                return Results.Forbid();
            if (requestShape != "minimal-text-v1")
                return Results.Ok(new ProviderProbeComparisonResponseDto(null, null));
            var snapshots = await store.ListRunnerCapabilitySnapshotsAsync(ct);
            var credentials = await store.ListCredentialRegistryAsync(ct);
            return Results.Ok(ProviderProbeComparisonPolicy.Find(
                runnerId, provider, generation, effectiveSource, failureSignature, snapshots, credentials,
                DateTimeOffset.UtcNow));
        });
        runners.MapPost("/{runnerId}/capability-failures", async (
            HttpContext context,
            string runnerId,
            CapabilityFailureRequest request,
            TaskServerStore store,
            CancellationToken ct) =>
        {
            if (!string.Equals(runnerId, request.RunnerId, StringComparison.Ordinal))
                return Results.BadRequest(new ApiError("runner-id-mismatch", "Route and capability runner ids differ."));
            return await InvokeAsync(() => store.ReportCapabilityFailureAsync(request, Actor(context), ct));
        });
        runners.MapPost("/{runnerId}/reports", async (
            HttpContext context,
            string runnerId,
            HostReportRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.AcceptHostReportAsync(
                runnerId,
                request,
                Actor(context),
                ct)));
        runners.MapPost("/{runnerId}/claims", async (
            HttpContext context, string runnerId, ClaimRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            if (!string.Equals(runnerId, request.RunnerId, StringComparison.Ordinal))
                return Results.BadRequest(new ApiError("runner-id-mismatch", "Route and request runner ids differ."));
            if (await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Coding) is { } refused)
                return refused;
            return await InvokeAsync(() => store.ClaimAsync(
                request, Actor(context), ct, context.TaskServerPrincipal()?.PrincipalId));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim)
            .RequireTaskServerScope(TaskServerScopes.RunsClaim);
        runners.MapPut("/{runnerId}/outbox-status", async (
            HttpContext context,
            string runnerId,
            RunnerOutboxStatusRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ReportRunnerOutboxAsync(
                runnerId, request, Actor(context), ct)));
        runners.MapGet("/{runnerId}/cli-update", async (
            string runnerId,
            string instanceId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetRunnerCliUpdateAsync(runnerId, instanceId, ct)));
        runners.MapPost("/{runnerId}/cli-update/result", async (
            HttpContext context,
            string runnerId,
            HostCliUpdateResultRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.RecordRunnerCliUpdateResultAsync(
                runnerId, request, Actor(context), ct)));
        runners.MapPost("/{runnerId}/review-package-claims", async (
            HttpContext context, string runnerId, ReviewPackageClaimRequest request, TaskServerStore store,
            CancellationToken ct) =>
        {
            if (!string.Equals(runnerId, request.ExecutorId, StringComparison.Ordinal))
                return Results.BadRequest(new ApiError("runner-id-mismatch", "Route and request review executor ids differ."));
            if (await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Review) is { } refused)
                return refused;
            if (RunnerIdentityMismatch(context, request.ExecutorId) is { } mismatch) return mismatch;
            var binding = await RunnerRouteAuthorization.RunnerBindingAsync(context, store);
            return await InvokeAsync(() => store.ClaimReviewPackageAsync(request, Actor(context), ct,
                binding?.Projects, context.TaskServerPrincipal()?.PrincipalId));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim)
            .RequireTaskServerScope(TaskServerScopes.ReviewsClaim);
        runners.MapPost("/{runnerId}/review-claims", async (
            HttpContext context, string runnerId, ReviewClaimRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            if (!string.Equals(runnerId, request.ExecutorId, StringComparison.Ordinal))
                return Results.BadRequest(new ApiError("runner-id-mismatch", "Route and request review executor ids differ."));
            if (await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Review) is { } refused)
                return refused;
            return await InvokeAsync(() => store.ClaimReviewAsync(
                request, Actor(context), ct, context.TaskServerPrincipal()?.PrincipalId));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim)
            .RequireTaskServerScope(TaskServerScopes.ReviewsClaim);

        var permits = api.MapGroup("/work-permits")
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);
        permits.MapPost("/{permitId}/accept", async (
            HttpContext context,
            string permitId,
            WorkPermitAcceptRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Coding)
               ?? await InvokeAsync(() => store.AcceptWorkPermitAsync(
                permitId,
                request,
                Actor(context),
                ct,
                context.TaskServerPrincipal() is { Kind: TaskServerPrincipalKinds.Runner } claimant
                    && claimant.RunnerId == request.RunnerId ? claimant.PrincipalId : null)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        var runs = api.MapGroup("/runs")
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);
        runs.MapPost("/{runId}/credentials/capability", async (
            HttpContext context, string runId, AttemptCredentialIdentity identity,
            TaskServerStore store, CancellationToken ct) =>
        {
            if (!await OwnsCredentialAttemptAsync(context, runId, identity, store)) return Results.Forbid();
            context.Response.Headers.CacheControl = "no-store";
            return await InvokeAsync(() => store.CreateAttemptCredentialCapabilityAsync(identity, ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        runs.MapPost("/{runId}/credentials/exchange", async (
            HttpContext context, string runId, AttemptCredentialExchangeRequest request,
            TaskServerStore store, IRepositoryTokenIssuer issuer, IAttemptRootSecretStore roots,
            CancellationToken ct) =>
        {
            if (!await OwnsCredentialAttemptAsync(context, runId, request.Identity, store)) return Results.Forbid();
            context.Response.Headers.CacheControl = "no-store";
            return await InvokeAsync(() => store.ExchangeAttemptCredentialAsync(
                request.Identity, request.IssuanceId, request.Capability, issuer, roots, ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        runs.MapPost("/{runId}/credentials/renew", async (
            HttpContext context, string runId, AttemptCredentialLifecycleRequest request,
            TaskServerStore store, IRepositoryTokenIssuer issuer, IAttemptRootSecretStore roots,
            CancellationToken ct) =>
        {
            if (!await OwnsCredentialAttemptAsync(context, runId, request.Identity, store)) return Results.Forbid();
            context.Response.Headers.CacheControl = "no-store";
            return await InvokeAsync(() => store.RenewAttemptCredentialAsync(
                request.Identity, request.IssuanceId, issuer, roots, ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        runs.MapPost("/{runId}/credentials/revoke", async (
            HttpContext context, string runId, AttemptCredentialLifecycleRequest request,
            TaskServerStore store, IRepositoryTokenIssuer issuer, IAttemptRootSecretStore roots,
            CancellationToken ct) =>
        {
            if (!await OwnsCredentialAttemptAsync(context, runId, request.Identity, store)) return Results.Forbid();
            context.Response.Headers.CacheControl = "no-store";
            return await InvokeAsync(() => store.RevokeAttemptCredentialAsync(
                request.Identity, request.IssuanceId, issuer, roots, ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        runs.MapPost("/{runId}/credentials/deletion", async (
            HttpContext context, string runId, AttemptCredentialDeletionRequest request,
            TaskServerStore store, CancellationToken ct) =>
        {
            if (!await OwnsCredentialAttemptAsync(context, runId, request.Identity, store)) return Results.Forbid();
            return await InvokeAsync(() => store.RecordAttemptCredentialDeletionAsync(request, ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        runs.MapPost("/{runId}/executor-receipt", async (
            HttpContext context, string runId, AttemptExecutorReceiptRequest request,
            TaskServerStore store, CancellationToken ct) =>
        {
            if (context.TaskServerPrincipal() is not
                { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } boundRunner }
                || boundRunner != request.RunnerId) return Results.Forbid();
            return await InvokeAsync(async () =>
            {
                await store.RecordAttemptExecutorReceiptAsync(runId, request, ct);
                return new { recorded = true };
            });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        // AGT-5038: executor and capability choice, recorded before launch.
        runs.MapPost("/{runId}/execution-choice", async (
            HttpContext context, string runId, AttemptExecutionChoiceRequest request,
            TaskServerStore store, CancellationToken ct)
            => await RecordExecutionChoiceAsync(context, AttemptExecutionRoles.Coding, runId, request, store, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
        runs.MapPost("/{runId}/reconcile", async (
            HttpContext context,
            string runId,
            RunReconcileRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ReconcileRunAsync(
                runId,
                request,
                Actor(context),
                ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);
        runs.MapPost("/{runId}/post-steps/{stepExecutionId}/claim", async (
            HttpContext context,
            string runId,
            string stepExecutionId,
            PostStepClaimRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ClaimPostStepAsync(
                runId,
                stepExecutionId,
                request,
                Actor(context),
                ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);
        runs.MapPost("/{runId}/post-steps/{stepExecutionId}/complete", async (
            HttpContext context,
            string runId,
            string stepExecutionId,
            PostStepCompleteRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.CompletePostStepAsync(
                runId,
                stepExecutionId,
                request,
                Actor(context),
                ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);
        runs.MapPost("/{runId}/lease/renew", async (
            HttpContext context, string runId, LeaseRenewRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.RenewLeaseAsync(runId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        runs.MapPost("/{runId}/lease/release", async (
            HttpContext context, string runId, LeaseReleaseRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ReleaseLeaseAsync(runId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        runs.MapPost("/{runId}/result-finalization", async (
            HttpContext context,
            string runId,
            ResultFinalizationRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.FinalizeResultAsync(
                runId,
                request,
                Actor(context),
                ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);
        runs.MapPost("/{runId}/completion", async (
            HttpContext context, string runId, CompleteRunRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            if (ProtocolVersion(context) < 2)
                return Results.Json(
                    new ApiError(
                        "protocol-upgrade-required",
                        "Durable result handoff and idempotent completion require runner protocol 2."),
                    statusCode: StatusCodes.Status426UpgradeRequired);
            return await InvokeAsync(() => store.CompleteRunAsync(runId, request, Actor(context), ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);
        runs.MapPost("/{runId}/revoked-reference", async (
            HttpContext context, string runId, RevokedRunReferenceRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(async () =>
            {
                await store.RecordRevokedRunReferenceAsync(runId, request, Actor(context), ct);
                return new { status = "recorded" };
            }))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.EventsWrite);
        runs.MapPut("/{runId}/result-handoff", async (
            HttpContext context,
            string runId,
            ResultHandoffRequest request,
            TaskServerStore store,
            CancellationToken ct) =>
        {
            if (ProtocolVersion(context) < 2)
                return Results.Json(
                    new ApiError(
                        "protocol-upgrade-required",
                        "Immutable result handoff requires runner protocol 2."),
                    statusCode: StatusCodes.Status426UpgradeRequired);
            return await InvokeAsync(() => store.AcknowledgeResultHandoffAsync(
                runId, request, Actor(context), ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);
        runs.MapGet("/{runId}/result-handoff", async (
            string runId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetResultHandoffAsync(runId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        runs.MapPost("/{runId}/events", async (
            HttpContext context, string runId, EventIngestRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.IngestEventAsync(runId, request, Actor(context), ct), StatusCodes.Status201Created))
            .RequireTaskServerScope(TaskServerScopes.EventsWrite);
        runs.MapGet("/{runId}/events", async (string runId, long? after, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListEventsAsync(runId, after ?? 0, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        runs.MapPost("/{runId}/artifacts", async (
            HttpContext context, string runId, ArtifactIngestRequest request, TaskServerStore store,
            IOptions<TaskServerOptions> configured, CancellationToken ct) =>
        {
            var limit = RequestArtifactFileLimit(configured.Value);
            var received = DecodedArtifactBytes(request.ContentBase64);
            if (received > limit)
                return ArtifactRequestLimitMiddleware.Problem(limit, received);
            return await InvokeAsync(() => store.IngestArtifactAsync(runId, request, Actor(context), ct),
                StatusCodes.Status201Created);
        });
        runs.MapPost("/{runId}/artifacts/package", async (
            HttpContext context, string runId, ArtifactPackageRequest request, TaskServerStore store,
            IOptions<TaskServerOptions> configured, CancellationToken ct)
            => await InvokeAsync(() => store.IngestArtifactPackageAsync(
                runId, request, RequestArtifactFileLimit(configured.Value), Actor(context), ct)));
        runs.MapGet("/{runId}/artifact-chunks/{sha256}", (
            string runId, string sha256, int count, long sizeBytes, ArtifactChunkStore chunks) =>
        {
            try { return Results.Ok(chunks.Status(runId, sha256, count, sizeBytes)); }
            catch (ArtifactChunkTooLargeException ex) { return ArtifactRequestLimitMiddleware.Problem(ex.Limit, sizeBytes); }
            catch (ArgumentException ex) { return Results.BadRequest(new ApiError("invalid-artifact-chunks", ex.Message)); }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);
        runs.MapPost("/{runId}/artifact-chunks", (
            string runId, ArtifactChunkRequest request, ArtifactChunkStore chunks) =>
        {
            try { return Results.Ok(chunks.Put(runId, request)); }
            catch (ArtifactChunkTooLargeException ex) { return ArtifactRequestLimitMiddleware.Problem(ex.Limit, request.SizeBytes); }
            catch (ArgumentException ex) { return Results.BadRequest(new ApiError("invalid-artifact-chunks", ex.Message)); }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);
        runs.MapPost("/{runId}/artifact-chunks/complete", async (
            HttpContext context, string runId, ArtifactChunkCompleteRequest request,
            ArtifactChunkStore chunks, TaskServerStore store, CancellationToken ct) =>
        {
            try { return await InvokeAsync(() => chunks.CompleteAsync(runId, request, store, Actor(context), ct),
                StatusCodes.Status201Created); }
            catch (ArtifactChunkTooLargeException ex) { return ArtifactRequestLimitMiddleware.Problem(ex.Limit, request.SizeBytes); }
            catch (ArgumentException ex) { return Results.BadRequest(new ApiError("invalid-artifact-chunks", ex.Message)); }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);
        runs.MapGet("/{runId}/artifacts", async (string runId, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListArtifactsAsync(runId, ct, includeAuthorCheckLogs: false)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        runs.MapGet("/{runId}/artifacts/{artifactId}/content", async (
            string runId, string artifactId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetArtifactContentAsync(runId, artifactId, ct, includeAuthorCheckLogs: false)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);

        var gates = api.MapGroup("/gates")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        gates.MapGet("/post-merge-hosts", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.PostMergeHostsAsync(ct)));
        gates.MapPost("/subjects", async (
            HttpContext context, CreateGateSubjectRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CreateGateSubjectAsync(request, Actor(context), ct), StatusCodes.Status201Created))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        gates.MapGet("/subjects/{subjectId}", async (
            string subjectId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetGateStatusAsync(subjectId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        gates.MapPost("/subjects/{subjectId}/cancel", async (
            HttpContext context, string subjectId, bool? onlyBeforeRunning, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CancelGateSubjectAsync(subjectId, Actor(context), ct, onlyBeforeRunning == true)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        // DP-S4: bounded immutable bundle artifacts for merge, promotion and
        // batch verification subjects. The digest is the address; the host
        // re-checks size and digest before materializing.
        gates.MapPost("/bundles/{sha256}", async (
            HttpContext context, string sha256, long sizeBytes, string repositoryId,
            TaskServerStore store, IOptions<TaskServerOptions> options, CancellationToken ct) =>
        {
            var limit = Math.Clamp(options.Value.GateBundleMaxBytes, 1, GateBundleLimits.MaxBytes);
            if (sizeBytes > limit || context.Request.ContentLength is { } length && length != sizeBytes)
                return ArtifactRequestLimitMiddleware.Problem(limit, context.Request.ContentLength);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                bodyLimit.MaxRequestBodySize = sizeBytes;
            return await InvokeAsync(() => store.PutGateBundleAsync(sha256, sizeBytes, repositoryId,
                context.Request.Body, Actor(context), ct), StatusCodes.Status201Created);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        gates.MapGet("/bundles/{sha256}", async (
            HttpContext context, string sha256, TaskServerStore store, CancellationToken ct) =>
        {
            var principal = context.TaskServerPrincipal();
            var runnerId = principal is { Kind: TaskServerPrincipalKinds.Runner }
                ? principal.RunnerId ?? string.Empty : null;
            try
            {
                if (await store.OpenGateBundleAsync(sha256, runnerId, ct) is not { } bundle)
                    return Results.NotFound(new ApiError("not-found", "Gate bundle was not found."));
                context.Response.ContentLength = bundle.SizeBytes;
                return Results.Stream(bundle.Content, "application/octet-stream");
            }
            catch (TaskServerConflictException conflict) when (conflict.Code == "gate-bundle-not-leased")
            {
                return Results.Json(new ApiError(conflict.Code, conflict.Message),
                    statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception exception)
            {
                return MapError(exception);
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireTaskServerScope(TaskServerScopes.ReviewsClaim);
        gates.MapGet("/review-sources/{reviewSubjectId}", async (
            string reviewSubjectId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetReviewSubjectAsync(reviewSubjectId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        gates.MapPost("/claims", async (
            HttpContext context, GateClaimRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            if (!GateRunnerPrincipalPolicy.Matches(context.TaskServerPrincipal(), request.ExecutorId))
                return GateRunnerPrincipalPolicy.Denied();
            if (await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Gate) is { } refused)
                return refused;
            var binding = await RunnerRouteAuthorization.RunnerBindingAsync(context, store);
            return await InvokeAsync(() => store.ClaimGateAsync(request, Actor(context), ct, binding?.Projects));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim)
            .RequireTaskServerScope(TaskServerScopes.ReviewsClaim);
        gates.MapPost("/attempts/{attemptId}/renew", async (
            HttpContext context, string attemptId, GateRenewRequest request, TaskServerStore store, CancellationToken ct)
            => GateRunnerPrincipalPolicy.Matches(context.TaskServerPrincipal(), request.Authority.ExecutorId)
                ? await InvokeAsync(() => store.RenewGateAsync(attemptId, request, ct))
                : GateRunnerPrincipalPolicy.Denied())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);
        gates.MapPost("/attempts/{attemptId}/execution-choice", async (
            HttpContext context, string attemptId, AttemptExecutionChoiceRequest request,
            TaskServerStore store, CancellationToken ct)
            => await RecordExecutionChoiceAsync(context, AttemptExecutionRoles.Verification, attemptId, request, store, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start)
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);
        gates.MapPost("/attempts/{attemptId}/phase", async (
            HttpContext context, string attemptId, GatePhaseRequest request, TaskServerStore store, CancellationToken ct)
            => GateRunnerPrincipalPolicy.Matches(context.TaskServerPrincipal(), request.Authority.ExecutorId)
                ? await InvokeAsync(() => store.AdvanceGateAsync(attemptId, request, ct))
                : GateRunnerPrincipalPolicy.Denied())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);
        gates.MapPost("/attempts/{attemptId}/report", async (
            HttpContext context, string attemptId, SubmitGateReportRequest request, TaskServerStore store, CancellationToken ct)
            => GateRunnerPrincipalPolicy.Matches(context.TaskServerPrincipal(), request.Authority.ExecutorId)
                ? await InvokeAsync(() => store.ReportGateAsync(attemptId, request, Actor(context), ct))
                : GateRunnerPrincipalPolicy.Denied())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);
        gates.MapPost("/attempts/{attemptId}/containment", async (
            HttpContext context, string attemptId, GateContainmentRequest request,
            TaskServerStore store, CancellationToken ct)
            => context.TaskServerPrincipal() is
                { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } runnerId }
                && runnerId != request.ExecutorId
                    ? Results.Json(new ApiError("runner-identity-mismatch", "Containment executor identity differs from its principal."),
                        statusCode: StatusCodes.Status403Forbidden)
                    : await InvokeAsync(() => store.ConfirmGateContainmentAsync(
                        attemptId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);

        api.MapAuthorCheckEndpoints();

        // DP-S8 post work: the backend materializes subjects and holds backend
        // passes; host agents claim, renew and report through fenced attempts.

        var postWork = api.MapGroup("/post-work")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        postWork.MapPost("/subjects", async (
            HttpContext context, MaterializePostWorkSubjectRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.MaterializePostWorkSubjectAsync(request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        postWork.MapGet("/subjects/{subjectIdOrKey}", async (
            string subjectIdOrKey, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetPostWorkSubjectAsync(subjectIdOrKey, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        postWork.MapPost("/backend-passes", async (
            HttpContext context, BeginBackendPassRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.BeginBackendPassAsync(request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        postWork.MapPost("/subjects/{idempotencyKey}/backend-pass/complete", async (
            HttpContext context, string idempotencyKey, CompleteBackendPassRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CompleteBackendPassAsync(idempotencyKey, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        postWork.MapPost("/reconcile", async (
            HttpContext context, ReconcilePostWorkRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ReconcilePostWorkAsync(request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        postWork.MapGet("/shadow", async (int? limit, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.GetPostWorkShadowSummaryAsync(limit ?? 50, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        postWork.MapPost("/cohorts", async (
            HttpContext context, StartPostWorkCohortRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.StartPostWorkCohortAsync(request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        postWork.MapGet("/cohorts/{cohortId}", async (string cohortId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetPostWorkCohortAsync(cohortId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        postWork.MapPost("/cohorts/{cohortId}/advance", async (
            HttpContext context, string cohortId, AdvancePostWorkCohortRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.AdvancePostWorkCohortAsync(cohortId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        postWork.MapPost("/cohorts/{cohortId}/rollback", async (
            HttpContext context, string cohortId, RollbackPostWorkCohortRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.RollbackPostWorkCohortAsync(cohortId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        postWork.MapPost("/claims", async (
            HttpContext context, PostWorkClaimRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            var principal = context.TaskServerPrincipal();
            if (principal is { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } runnerId }
                && runnerId != request.ExecutorId)
                return Results.Json(new ApiError("runner-identity-mismatch", "Post-work executor identity differs from its principal."),
                    statusCode: StatusCodes.Status403Forbidden);
            return await InvokeAsync(() => store.ClaimPostWorkAsync(request, Actor(context), ct,
                principal is { Kind: TaskServerPrincipalKinds.Runner } && principal.RunnerId == request.ExecutorId));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim)
            .RequireTaskServerScope(TaskServerScopes.ReviewsClaim);
        postWork.MapPost("/attempts/{attemptId}/renew", async (
            HttpContext context, string attemptId, PostWorkRenewRequest request, TaskServerStore store, CancellationToken ct)
            => GateRunnerPrincipalPolicy.Matches(context.TaskServerPrincipal(), request.Authority.ExecutorId)
                ? await InvokeAsync(() => store.RenewPostWorkAsync(attemptId, request, ct,
                    context.TaskServerPrincipal() is { Kind: TaskServerPrincipalKinds.Runner } principal
                    && principal.RunnerId == request.Authority.ExecutorId))
                : GateRunnerPrincipalPolicy.Denied())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);
        postWork.MapPost("/attempts/{attemptId}/containment", async (
            HttpContext context, string attemptId, PostWorkContainmentRequest request, TaskServerStore store, CancellationToken ct)
            => GateRunnerPrincipalPolicy.Matches(context.TaskServerPrincipal(), request.Authority.ExecutorId)
                ? await InvokeAsync(() => store.ConfirmPostWorkContainmentAsync(attemptId, request, Actor(context), ct))
                : GateRunnerPrincipalPolicy.Denied())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);
        postWork.MapPost("/attempts/{attemptId}/report", async (
            HttpContext context, string attemptId, SubmitPostWorkReportRequest request, TaskServerStore store, CancellationToken ct)
            => GateRunnerPrincipalPolicy.Matches(context.TaskServerPrincipal(), request.Authority.ExecutorId)
                ? await InvokeAsync(() => store.ReportPostWorkAsync(attemptId, request, Actor(context), ct))
                : GateRunnerPrincipalPolicy.Denied())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);

        var reviews = api.MapGroup("/reviews")
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);
        reviews.MapPost("/subjects", async (
            HttpContext context, CreateReviewSubjectRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CreateReviewSubjectAsync(request, Actor(context), ct), StatusCodes.Status201Created))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        reviews.MapGet("/subjects/{subjectId}", async (string subjectId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetReviewSubjectAsync(subjectId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        reviews.MapGet("/attempts/{attemptId}", async (string attemptId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetReviewAttemptAsync(attemptId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        reviews.MapPost("/attempts/{attemptId}/lease/renew", async (
            HttpContext context, string attemptId, ReviewLeaseRenewRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.RenewReviewLeaseAsync(attemptId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        reviews.MapPost("/attempts/{attemptId}/execution-choice", async (
            HttpContext context, string attemptId, AttemptExecutionChoiceRequest request,
            TaskServerStore store, CancellationToken ct)
            => await RecordExecutionChoiceAsync(context, AttemptExecutionRoles.Review, attemptId, request, store, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
        reviews.MapPost("/attempts/{attemptId}/reclaim", async (
            HttpContext context,
            string attemptId,
            ReviewReClaimRequest request,
            TaskServerStore store,
            CancellationToken ct) =>
        {
            var principal = context.TaskServerPrincipal();
            if (principal is
                {
                    Kind: TaskServerPrincipalKinds.Runner,
                    RunnerId: { } runnerId,
                }
                && !string.Equals(runnerId, request.ExecutorId, StringComparison.Ordinal))
            {
                return Results.Json(
                    new ApiError(
                        "runner-identity-mismatch",
                        "A Runner principal may re-claim only its bound Runner identity."),
                    statusCode: StatusCodes.Status403Forbidden);
            }
            return await InvokeAsync(() => store.ReClaimReviewAsync(
                attemptId, request, Actor(context), ct, context.TaskServerPrincipal()?.PrincipalId));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        reviews.MapPost("/attempts/{attemptId}/report", async (
            HttpContext context, string attemptId, ReviewReportRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ReportReviewAsync(
                attemptId, request, Actor(context), ct, context.TaskServerPrincipal())))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review);
        reviews.MapPost("/attempts/{attemptId}/cleanup", async (
            HttpContext context, string attemptId, ReviewCleanupRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CleanupReviewAsync(attemptId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        // AGT-3400 S4: review subject kind "package", shadow only. The
        // orchestrator creates and reads packages; a review runner claims,
        // renews and reports package attempts. No package route moves a task.
        var reviewPackages = api.MapGroup("/review-packages")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        reviewPackages.MapPost("", async (
            HttpContext context, CreateReviewPackageSubjectRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CreateReviewPackageSubjectAsync(request, Actor(context), ct),
                StatusCodes.Status201Created))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        reviewPackages.MapGet("", async (string project, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListReviewPackagesAsync(project, ct)));
        reviewPackages.MapGet("/members/{taskKey}/{runAttemptId}", async (
            string taskKey, string runAttemptId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetReviewPackageMembershipAsync(taskKey, runAttemptId, ct)));
        var reviewPackageAttempts = api.MapGroup("/review-packages/attempts")
            .RequireTaskServerScope(TaskServerScopes.ReviewsWrite);
        reviewPackageAttempts.MapPost("/{attemptId}/lease/renew", async (
            HttpContext context, string attemptId, ReviewPackageRenewRequest request, TaskServerStore store,
            CancellationToken ct)
            => await RunnerRouteAuthorization.ReviewPackageAttemptRefusalAsync(context, store, attemptId)
                ?? RunnerIdentityMismatch(context, request.ExecutorId)
                ?? await InvokeAsync(() => store.RenewReviewPackageAsync(attemptId, request, ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review);
        reviewPackageAttempts.MapPost("/{attemptId}/report", async (
            HttpContext context, string attemptId, ReviewPackageReportRequest request, TaskServerStore store,
            CancellationToken ct)
            => await RunnerRouteAuthorization.ReviewPackageAttemptRefusalAsync(context, store, attemptId)
                ?? RunnerIdentityMismatch(context, request.ExecutorId)
                ?? await InvokeAsync(() => store.ReportReviewPackageAsync(attemptId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review);

        // AGT-3061: an accepted delivery is published by a runner host that
        // holds the project's publication lease; the report applies the lane.
        var integrations = api.MapGroup("/integrations")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        integrations.MapGet("/runtime-readers", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ReadRuntimeReadersAsync(ct)))
            .RequireAnyTaskServerScope(TaskServerScopes.RunsClaim, TaskServerScopes.Management);
        integrations.MapGet("", async (string? taskId, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListIntegrationsAsync(taskId, ct)));
        integrations.MapPost("/claims", async (
            HttpContext context, IntegrationClaimRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            return RunnerIdentityMismatch(context, request.RunnerId)
                ?? await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Integration)
                ?? await InvokeAsync(() => store.ClaimIntegrationAsync(request, Actor(context), ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim)
            .RequireTaskServerScope(TaskServerScopes.RunsClaim);
        integrations.MapPost("/{integrationId}/lease/renew", async (
            HttpContext context, string integrationId, IntegrationLeaseRenewRequest request,
            TaskServerStore store, CancellationToken ct) =>
        {
            return RunnerIdentityMismatch(context, request.RunnerId)
                ?? await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Integration)
                ?? await InvokeAsync(() => store.RenewPublicationLeaseAsync(integrationId, request, Actor(context), ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);
        integrations.MapPost("/{integrationId}/report", async (
            HttpContext context, string integrationId, IntegrationReportRequest request,
            TaskServerStore store, CancellationToken ct) =>
        {
            return RunnerIdentityMismatch(context, request.RunnerId)
                ?? await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Integration)
                ?? await InvokeAsync(() => store.ReportIntegrationAsync(integrationId, request, Actor(context), ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.RunsWrite);

        var orchestration = api.MapGroup("/orchestration")
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestration.MapGet("/projects/{projectId}/flow-definition", async (
            string projectId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetFlowDefinitionAsync(projectId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        orchestration.MapPut("/projects/{projectId}/flow-definition", async (
            HttpContext context,
            string projectId,
            UpsertFlowDefinitionRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.UpsertFlowDefinitionAsync(
                projectId, request, Actor(context), ct)));
        orchestration.MapGet("/projects/{projectId}/review-plan", async (
            string projectId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetProjectReviewPlanAsync(projectId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        orchestration.MapPut("/projects/{projectId}/review-plan", async (
            HttpContext context,
            string projectId,
            UpsertProjectReviewPlanRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.UpsertProjectReviewPlanAsync(
                projectId, request, Actor(context), ct)));
        orchestration.MapGet("/runs", async (
            string? projectId,
            string? status,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ListOrchestrationRunsAsync(projectId, status, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        orchestration.MapGet("/runs/{runId}", async (
            string runId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetOrchestrationRunAsync(runId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        orchestration.MapPost("/projects/{projectId}/runs", async (
            HttpContext context,
            string projectId,
            CreateOrchestrationRunRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.CreateOrchestrationRunAsync(
                projectId, request, Actor(context), ct), StatusCodes.Status201Created))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
        orchestration.MapPost("/claims", async (
            HttpContext context,
            OrchestrationClaimRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ClaimOrchestrationAsync(
                request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationClaim);
        orchestration.MapPost("/runs/{runId}/lease/renew", async (
            HttpContext context,
            string runId,
            OrchestrationLeaseRenewRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.RenewOrchestrationLeaseAsync(
                runId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        orchestration.MapPost("/runs/{runId}/lease/release", async (
            HttpContext context,
            string runId,
            ReleaseOrchestrationLeaseRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ReleaseOrchestrationLeaseAsync(
                runId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        orchestration.MapPost("/runs/{runId}/stages/complete", async (
            HttpContext context,
            string runId,
            CompleteOrchestrationStageRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.CompleteOrchestrationStageAsync(
                runId, request, Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep)
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);

        var steering = api.MapGroup("/steering/projects/{projectId}/tasks/{taskIdentity}")
            .RequireTaskServerScope(TaskServerScopes.OrchestrationWrite);
        steering.MapPost("/actions", async (
            HttpContext context, string projectId, string taskIdentity,
            SteeringActionRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            var principal = context.TaskServerPrincipal();
            return principal?.Kind == TaskServerPrincipalKinds.Engine
                ? await InvokeAsync(() => store.ApplySteeringActionAsync(
                    projectId, taskIdentity, request, principal.PrincipalId, ct), StatusCodes.Status201Created)
                : Results.Json(new ApiError("engine-principal-required", "An authenticated Engine principal is required."),
                    statusCode: StatusCodes.Status403Forbidden);
        })
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        steering.MapGet("/actions/{commandId}", async (
            HttpContext context, string projectId, string taskIdentity, string commandId,
            TaskServerStore store, CancellationToken ct) =>
        {
            var principal = context.TaskServerPrincipal();
            return principal?.Kind == TaskServerPrincipalKinds.Engine
                ? await InvokeNullableAsync(() => store.GetSteeringActionAsync(
                    projectId, taskIdentity, commandId, ct))
                : Results.Json(new ApiError("engine-principal-required", "An authenticated Engine principal is required."),
                    statusCode: StatusCodes.Status403Forbidden);
        });
        steering.MapPost("/continuations", async (
            HttpContext context, string projectId, string taskIdentity,
            ContinuationIntentRequest request, TaskServerStore store, CancellationToken ct) =>
            await InvokeAsync(() => store.SubmitContinuationIntentAsync(
                projectId, taskIdentity, request, Actor(context), ct), StatusCodes.Status201Created))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        steering.MapGet("/continuations/{commandId}", async (
            string projectId, string taskIdentity, string commandId,
            TaskServerStore store, CancellationToken ct) =>
            await InvokeNullableAsync(() => store.GetContinuationIntentAsync(
                projectId, taskIdentity, commandId, ct)));
        steering.MapGet("/continuations", async (
            string projectId, string taskIdentity, TaskServerStore store, CancellationToken ct) =>
            await InvokeAsync(() => store.ListContinuationIntentsAsync(
                projectId, taskIdentity, ct)));
        api.MapGet("/projects/{projectId}/tasks/{taskIdentity}/continuations", async (
            string projectId, string taskIdentity, TaskServerStore store, CancellationToken ct) =>
            await InvokeAsync(() => store.ListContinuationIntentsAsync(
                projectId, taskIdentity, ct)));
        api.MapGet("/projects/{projectId}/tasks/{taskIdentity}/continuations/{commandId}", async (
            string projectId, string taskIdentity, string commandId,
            TaskServerStore store, CancellationToken ct) =>
            await InvokeNullableAsync(() => store.GetContinuationIntentAsync(
                projectId, taskIdentity, commandId, ct)));

        var management = api.MapGroup("/management")
            .RequireTaskServerScope(TaskServerScopes.Management);
        management.MapGet("/work-placement-modes", (IOptions<TaskServerOptions> configured) =>
        {
            var options = configured.Value;
            return Results.Ok(new WorkPlacementModesDto(options.DynamicPlacementMode,
                GateGrantAdmissionPolicy.Mode(options.GateAdmissionMode), options.AttemptCredentialCanaryEnabled,
                options.DynamicPlacementCanaryHostIds, options.GateGrantCanaryHostIds,
                AccountAwareAdmission: options.ModelRouteAdmissionEnabled,
                DynamicPlacementCanaryProjectId: options.DynamicPlacementCanaryProjectId ?? string.Empty));
        });
        management.MapGet("/principals", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListPrincipalsAsync(ct)));
        management.MapPost("/principals", async (
            HttpContext context,
            CreatePrincipalRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(
                () => store.CreatePrincipalAsync(request, Actor(context), ct, StudioEndpoints.StudioSessionToken(context)),
                StatusCodes.Status201Created))
            .RequireStudioRole(StudioUserRoles.Owner);
        management.MapPost("/principals/{principalId}/rotate", async (
            HttpContext context,
            string principalId,
            RotatePrincipalRequest request,
            TaskServerStore store,
            CancellationToken ct) => context.TaskServerPrincipal() is { } actor
                ? actor.PrincipalId == principalId && request.Consumers?.Count > 1
                    ? Results.Json(new ApiError("rotation-independent-manager-required",
                        "A shared principal requires a separate management principal for rotation delivery."),
                        statusCode: StatusCodes.Status409Conflict)
                    : await InvokeAsync(() => store.RotatePrincipalAsync(
                        principalId, request, actor.PrincipalId, ct))
                : Results.Json(new ApiError("principal-required", "An authenticated management principal is required."),
                    statusCode: StatusCodes.Status403Forbidden))
            .RequireStudioRole(StudioUserRoles.Owner);
        management.MapGet("/principals/{principalId}/rotations/{operationId}", async (
            string principalId, string operationId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetPrincipalRotationAsync(principalId, operationId, ct)));
        api.MapGet("/principal-rotations/{operationId}", async (
            HttpContext context, string operationId, TaskServerStore store, CancellationToken ct)
            => context.TaskServerPrincipal() is { } actor
                ? await InvokeAsync(() => store.InspectPrincipalRotationConsumerAsync(operationId, actor, ct))
                : Results.Json(new ApiError("principal-required", "An authenticated principal is required."),
                    statusCode: StatusCodes.Status403Forbidden))
            .RequireAnyTaskServerScope(TaskServerScopes.RunsWrite,
                TaskServerScopes.Management, TaskServerScopes.TasksRead, TaskServerScopes.TasksWrite,
                TaskServerScopes.OrchestrationClaim, TaskServerScopes.OrchestrationWrite,
                TaskServerScopes.RunsClaim, TaskServerScopes.ReviewsClaim, TaskServerScopes.ReviewsWrite,
                TaskServerScopes.EventsSubscribe, TaskServerScopes.EventsWrite,
                TaskServerScopes.OperationsInspect, TaskServerScopes.OperationsIssue);
        api.MapPost("/principal-rotations/{operationId}/delivered", async (
            HttpContext context, string operationId, TaskServerStore store, CancellationToken ct)
            => context.TaskServerPrincipal() is { } actor
                ? await InvokeAsync(() => store.MarkPrincipalRotationDeliveredAsync(operationId, actor,
                    context.Request.Headers["X-Principal-Consumer-Id"].FirstOrDefault(),
                    context.Request.Headers["X-Principal-Consumer-Proof"].FirstOrDefault(), ct))
                : Results.Json(new ApiError("principal-required", "An authenticated principal is required."),
                    statusCode: StatusCodes.Status403Forbidden))
            .RequireAnyTaskServerScope(TaskServerScopes.RunsWrite,
                TaskServerScopes.Management, TaskServerScopes.TasksRead, TaskServerScopes.TasksWrite,
                TaskServerScopes.OrchestrationClaim, TaskServerScopes.OrchestrationWrite,
                TaskServerScopes.RunsClaim,
                TaskServerScopes.ReviewsClaim, TaskServerScopes.ReviewsWrite,
                TaskServerScopes.EventsSubscribe, TaskServerScopes.EventsWrite,
                TaskServerScopes.OperationsInspect, TaskServerScopes.OperationsIssue);
        api.MapPost("/principal-rotations/{operationId}/ack", async (
            HttpContext context, string operationId, PrincipalRotationAcknowledgement request,
            TaskServerStore store, CancellationToken ct)
            => context.TaskServerPrincipal() is { } actor
                ? await InvokeAsync(() => store.AcknowledgePrincipalRotationAsync(operationId, request, actor,
                    context.Request.Headers["X-Principal-Consumer-Proof"].FirstOrDefault(), ct))
                : Results.Json(new ApiError("principal-required", "An authenticated principal is required."),
                    statusCode: StatusCodes.Status403Forbidden))
            .RequireAnyTaskServerScope(TaskServerScopes.RunsWrite,
                TaskServerScopes.Management, TaskServerScopes.TasksRead, TaskServerScopes.TasksWrite,
                TaskServerScopes.OrchestrationClaim, TaskServerScopes.OrchestrationWrite,
                TaskServerScopes.RunsClaim,
                TaskServerScopes.ReviewsClaim, TaskServerScopes.ReviewsWrite,
                TaskServerScopes.EventsSubscribe, TaskServerScopes.EventsWrite,
                TaskServerScopes.OperationsInspect, TaskServerScopes.OperationsIssue);
        management.MapPost("/principals/{principalId}/revoke", async (
            HttpContext context,
            string principalId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.RevokePrincipalAsync(
                principalId, Actor(context), ct)))
            .RequireStudioRole(StudioUserRoles.Owner);
        management.MapGet("/status", (TaskServerStore store) => Results.Ok(store.Status()));
        management.MapGet("/outboxes", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListRunnerOutboxesAsync(ct)));
        management.MapGet("/hosts", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListHostProjectionsAsync(ct)));
        management.MapPut("/mode", async (
            HttpContext context, ChangeModeRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ChangeModeAsync(request, Actor(context), ct)));
        management.MapPost("/prepare-shutdown", async (
            HttpContext context, PrepareShutdownRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.PrepareShutdownAsync(request, Actor(context), ct)));
        management.MapPost("/backups", async (
            HttpContext context, BackupRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.CreateBackupAsync(request, Actor(context), ct), StatusCodes.Status201Created));
        management.MapPost("/restore", async (
            HttpContext context, RestoreRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.RestoreBackupAsync(request, Actor(context), ct)));
        management.MapPost("/attempts/{runId}/resolve-unknown", async (
            HttpContext context, string runId, ResolveUnknownAttemptRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ResolveUnknownAttemptAsync(runId, request, Actor(context), ct)));
        management.MapGet("/audit", async (long? after, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListAuditAsync(after ?? 0, ct)));
        management.MapGet("/invariants", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.GetInvariantRegistryAsync(ct)));
        management.MapGet(ExecutionLeaseObservation.TaskServerSegment, async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ReadExecutionLeasesAsync(ct)));
        management.MapGet("/remote-hosts", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListRunnerCapabilitySnapshotsAsync(ct)));
        management.MapGet("/credentials", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListCredentialRegistryAsync(ct)))
            .RequireStudioRole(StudioUserRoles.Operator);
        management.MapGet("/provider-account-bindings", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListProviderAccountBindingsAsync(ct)))
            .RequireStudioRole(StudioUserRoles.Operator);
        management.MapPut("/provider-account-bindings/{runnerId}/{provider}", async (
            HttpContext context, string runnerId, string provider, ConfirmProviderAccountRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ConfirmProviderAccountAsync(runnerId, provider,
                request, StudioEndpoints.StudioSessionToken(context), ct)));
        management.MapCredentialViewEndpoints();
        management.MapPut("/credentials", async (
            HttpContext context,
            CredentialRegistryObservationRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.UpsertCredentialRegistryAsync(request, Actor(context), ct)))
            .RequireStudioRole(StudioUserRoles.Owner);
        management.MapPost("/provider-renewals", async (
            HttpContext context, BeginProviderRenewalRequest request, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.BeginProviderRenewalAsync(request, Actor(context), ct)));
        management.MapGet("/provider-renewals/{operationId}", async (
            string operationId, TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.GetProviderRenewalAsync(operationId, ct)));
        management.MapPost("/provider-renewals/{operationId}/steps", async (
            HttpContext context, string operationId, AdvanceProviderRenewalRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.AdvanceProviderRenewalAsync(operationId, request, Actor(context), ct)));
        management.MapGet("/runner-infrastructure-failures", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListRunnerInfrastructureFailuresAsync(ct)));
        management.MapGet("/provider-refusals", async (
            int? days,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ListProviderRejectionCountsAsync(days ?? 14, ct)));
        management.MapGet("/claim-gate-events", async (
            int? days,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ListClaimGateEventsAsync(days ?? 14, ct)));
        management.MapPost("/remote-hosts/{hostId}/operator-drain", async (
            HttpContext context,
            string hostId,
            OperatorHostDrainRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.RequestOperatorHostDrainAsync(
                hostId, request, Actor(context), ct)));
        management.MapGet("/remote-hosts/enrolments", async (TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.ListHostEnrolmentsAsync(ct)));
        management.MapPut("/remote-hosts/{hostId}/enrolment", async (
            HttpContext context,
            string hostId,
            EnrolHostRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.EnrolHostAsync(hostId, request, Actor(context), ct,
                StudioEndpoints.StudioSessionToken(context))));
        management.MapPost("/remote-hosts/{hostId}/enrolment/remove", async (
            HttpContext context,
            string hostId,
            RemoveHostRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.RemoveHostAsync(hostId, request, Actor(context), ct)));
        management.MapGet("/remote-hosts/{hostId}/coding-role/removal", async (
            string hostId, TaskServerStore store, CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetCodingRoleRemovalAsync(hostId, ct)));
        management.MapPost("/remote-hosts/{hostId}/coding-role/drain", async (
            HttpContext context, string hostId, StartCodingRoleDrainRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.StartCodingRoleDrainAsync(hostId, request, Actor(context), ct,
                StudioEndpoints.StudioSessionToken(context))));
        management.MapPost("/remote-hosts/{hostId}/coding-role/revoke", async (
            HttpContext context, string hostId, RevokeCodingRoleRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.RevokeCodingRoleAsync(hostId, request, Actor(context), ct,
                StudioEndpoints.StudioSessionToken(context))));
        management.MapPost("/remote-hosts/{hostId}/coding-role/receipts", async (
            HttpContext context, string hostId, RecordCodingRoleRemovalReceiptRequest request,
            TaskServerStore store, CancellationToken ct)
            => await InvokeAsync(() => store.RecordCodingRoleRemovalReceiptAsync(hostId, request, Actor(context), ct,
                StudioEndpoints.StudioSessionToken(context))));
        management.MapPost("/remote-hosts/{hostId}/cli-update", async (
            HttpContext context,
            string hostId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.RequestHostCliUpdateAsync(hostId, Actor(context), ct)));
        management.MapPost("/remote-hosts/{hostId}/cli-update/cancel", async (
            HttpContext context,
            string hostId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.CancelHostCliUpdateAsync(hostId, Actor(context), ct)));
        management.MapGet("/remote-hosts/{hostId}/cli-update", async (
            string hostId,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeNullableAsync(() => store.GetHostCliUpdateAsync(hostId, ct)));
        management.MapPost("/remote-hosts/{hostId}/cli-update/result", async (
            HttpContext context,
            string hostId,
            HostCliUpdateResultRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.RecordHostCliUpdateResultAsync(
                hostId, request, Actor(context), ct)));
        management.MapPost("/remote-hosts/{hostId}/automatic-drain/clear", async (
            HttpContext context,
            string hostId,
            ClearAutomaticHostDrainRequest request,
            TaskServerStore store,
            CancellationToken ct)
            => await InvokeAsync(() => store.ClearAutomaticHostDrainAsync(
                hostId, request, Actor(context), ct)));
        management.MapPost("/migrations/legacy/inventory", async (
            LegacyMigrationRequest request, LegacyMigrationService migration, CancellationToken ct)
            => await InvokeAsync(() => migration.InventoryAsync(request, ct)));
        management.MapPost("/migrations/legacy/import", async (
            HttpContext context, LegacyMigrationRequest request, LegacyMigrationService migration, CancellationToken ct)
            => await InvokeAsync(() => migration.ImportAsync(request, Actor(context), ct)));
        management.MapGet("/migrations/legacy/reports", async (
            TaskServerStore store, CancellationToken ct)
            => Results.Ok(await store.ListLegacyMigrationReportsAsync(ct)));
        management.MapGet("/migrations/legacy/reports/{migrationId}", async (
            string migrationId, TaskServerStore store, CancellationToken ct)
            => await store.GetLegacyMigrationReportAsync(migrationId, ct) is { } report
                ? Results.Ok(report)
                : Results.NotFound(new ApiError("legacy-migration-report-not-found", "Migration report was not found.")));

        var retention = management.MapGroup("/retention");
        retention.MapGet("/policy", async (RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(() => retentionManagement.GetWorkspacePolicyAsync(ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        retention.MapPut("/policy", async (
            HttpContext context, UpdateRetentionPolicyRequest request, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(() => retentionManagement.UpdateWorkspacePolicyAsync(request, Actor(context), ct)));
        retention.MapGet("/policy/projects/{projectId}", async (
            string projectId, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(() => retentionManagement.GetProjectPolicyAsync(projectId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        retention.MapPut("/policy/projects/{projectId}", async (
            HttpContext context, string projectId, UpdateRetentionPolicyRequest request, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(() => retentionManagement.UpdateProjectPolicyAsync(projectId, request, Actor(context), ct)));
        retention.MapDelete("/policy/projects/{projectId}", async (
            HttpContext context, string projectId, long expectedVersion, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(async () =>
            {
                await retentionManagement.DeleteProjectPolicyAsync(projectId, expectedVersion, Actor(context), ct);
                return new { deleted = true };
            }));
        retention.MapPost("/plan", async (
            HttpContext context, RunRetentionRequest request, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(() => retentionManagement.PlanAsync(request, Actor(context), ct)));
        retention.MapPost("/apply", async (
            HttpContext context, RunRetentionRequest request, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(() => retentionManagement.ApplyAsync(request, Actor(context), ct)));
        retention.MapGet("/runs", async (RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(() => retentionManagement.ListRunsAsync(ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        retention.MapGet("/schedule", (IOptions<TaskServerOptions> options, TimeProvider clock) =>
        {
            var enabled = options.Value.RetentionSchedulerEnabled;
            var hour = Math.Clamp(options.Value.RetentionScheduleHour, 0, 23);
            var now = clock.GetLocalNow();
            var next = new DateTimeOffset(now.Year, now.Month, now.Day, hour, 0, 0, now.Offset);
            if (next <= now) next = next.AddDays(1);
            return Results.Ok(new RetentionScheduleDto(enabled, hour, enabled ? next : null));
        }).RequireTaskServerScope(TaskServerScopes.TasksRead);
        retention.MapGet("/runs/{runId}", async (string runId, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeNullableAsync(() => retentionManagement.GetRunAsync(runId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        retention.MapGet("/archive/{taskId}", async (string taskId, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeNullableAsync(() => retentionManagement.GetManifestAsync(taskId, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        retention.MapPost("/archive/{taskId}", async (
            HttpContext context, string taskId, RetentionArchiveTaskRequest request, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(() => retentionManagement.ArchiveNowAsync(taskId, request, Actor(context), ct)));
        retention.MapPost("/archive/{taskId}/restore", async (
            HttpContext context, string taskId, RetentionManagementService retentionManagement, CancellationToken ct)
            => await InvokeAsync(async () =>
            {
                await retentionManagement.RestoreAsync(taskId, Actor(context), ct);
                return new { restored = true, taskId };
            }));

        var fullBackups = management.MapGroup("/backups/full");
        fullBackups.MapPost("", async (HttpContext context, FullBackupManagementService fullBackup, CancellationToken ct)
            => await InvokeAsync(() => fullBackup.CreateAsync(Actor(context), ct), StatusCodes.Status201Created));
        fullBackups.MapGet("", async (FullBackupManagementService fullBackup, CancellationToken ct)
            => await InvokeAsync(async () => new ListFullBackupsResponse(await fullBackup.ListAsync(ct))))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        fullBackups.MapPost("/{backupId}/verify", async (string backupId, FullBackupManagementService fullBackup, CancellationToken ct)
            => await InvokeAsync(() => fullBackup.VerifyAsync(backupId, ct)));
        fullBackups.MapPost("/{backupId}/restore", async (
            HttpContext context, string backupId, FullBackupManagementService fullBackup, CancellationToken ct)
            => await InvokeAsync(() => fullBackup.RestoreAsync(backupId, Actor(context), ct)));
    }

    internal static Task<IResult> CreateTaskAsync<T>(
        HttpContext context, Dictionary<string, JsonElement>? compatibilityFields, Func<Task<T>> create)
    {
        if (compatibilityFields?.Keys.Any(key =>
            string.Equals(key, "epicId", StringComparison.OrdinalIgnoreCase)) == true)
        {
            context.Response.Headers["Deprecation"] = "true";
            context.Response.Headers.Warning = "299 - \"epicId is deprecated and ignored\"";
        }
        return InvokeAsync(create, StatusCodes.Status201Created);
    }

    internal static string Actor(HttpContext context)
        => context.Items["StudioActorId"] as string
           ?? context.Request.Headers["X-Actor-Id"].FirstOrDefault()
           ?? context.Request.Headers["X-Client-Id"].FirstOrDefault()
           ?? "local-compatibility";

    private static long RequestArtifactFileLimit(TaskServerOptions options)
        => Math.Min(
            Math.Min(Math.Max(1, options.ResultArtifactMaxFileBytes),
                RequestSafeArtifactBytes(options.MaxRequestBodyBytes)),
            Math.Max(1, options.ResultArtifactMaxTotalBytes));

    internal static long DecodedArtifactBytes(string? contentBase64)
    {
        var encoded = contentBase64 ?? string.Empty;
        var padding = encoded.EndsWith("==", StringComparison.Ordinal) ? 2 : encoded.EndsWith('=') ? 1 : 0;
        return Math.Max(0, encoded.Length / 4L * 3 - padding);
    }

    internal static long RequestSafeArtifactBytes(long requestBytes)
    {
        var budget = Math.Max(1, requestBytes);
        var reserve = Math.Min(64L * 1024, budget / 4);
        return Math.Max(1, (budget - reserve) / 4 * 3);
    }

    private static async Task<bool> OwnsCredentialAttemptAsync(
        HttpContext context, string runId, AttemptCredentialIdentity identity, TaskServerStore store)
        => context.TaskServerPrincipal() is
            { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } boundRunner }
           && string.Equals(boundRunner, identity.RunnerId, StringComparison.Ordinal)
           && string.Equals(runId, identity.AttemptId, StringComparison.Ordinal)
           && await RunnerRouteAuthorization.ClaimRefusalAsync(context, store, RunnerCredentialRoles.Coding) is null;

    internal static int ProtocolVersion(HttpContext context)
        => int.TryParse(
            context.Request.Headers[TaskServerProtocol.HeaderName].FirstOrDefault(),
            out var version)
            ? version
            : 0;

    /// <summary>A Runner principal records the executor choice only for its own lease.</summary>
    private static async Task<IResult> RecordExecutionChoiceAsync(HttpContext context, string role, string attemptId,
        AttemptExecutionChoiceRequest request, TaskServerStore store, CancellationToken ct)
        => GateRunnerPrincipalPolicy.Matches(context.TaskServerPrincipal(), request.ExecutorId)
            ? await InvokeAsync(() => store.RecordAttemptExecutionChoiceAsync(role, attemptId, request, ct))
            : Results.Json(new ApiError("runner-identity-mismatch",
                "Executor choice identity differs from its principal."), statusCode: StatusCodes.Status403Forbidden);

    internal static async Task<IResult> InvokeAsync<T>(Func<Task<T>> action, int successStatus = StatusCodes.Status200OK)
    {
        try
        {
            var value = await action();
            return Results.Json(value, statusCode: successStatus);
        }
        catch (Exception exception)
        {
            return MapError(exception);
        }
    }

    internal static async Task<IResult> InvokeOneShotClaimAsync(Func<Task<OneShotJobWork?>> action)
    {
        try
        {
            var work = await action();
            return work is null ? Results.NoContent() : Results.Json(work);
        }
        catch (Exception exception)
        {
            return MapError(exception);
        }
    }

    internal static async Task<IResult> InvokeNullableAsync<T>(Func<Task<T?>> action) where T : class
    {
        try
        {
            var value = await action();
            return value is null ? Results.NotFound(new ApiError("not-found", "Resource was not found.")) : Results.Ok(value);
        }
        catch (Exception exception)
        {
            return MapError(exception);
        }
    }

    /// <summary>A Runner principal may act only for its bound Runner identity.</summary>
    private static IResult? RunnerIdentityMismatch(HttpContext context, string executorId)
        => context.TaskServerPrincipal() is { Kind: TaskServerPrincipalKinds.Runner, RunnerId: { } runnerId }
           && !string.Equals(runnerId, executorId, StringComparison.Ordinal)
            ? Results.Json(new ApiError("runner-identity-mismatch",
                "A Runner principal may act only for its bound Runner identity."), statusCode: StatusCodes.Status403Forbidden)
            : null;

    internal static IResult MapError(Exception exception) => exception switch
    {
        StudioThrottledException throttled => Results.Json(
            new ApiError("login-throttled", throttled.Message), statusCode: StatusCodes.Status429TooManyRequests),
        StudioAuthenticationException studioAuth => Results.Json(
            new ApiError(studioAuth.Code, studioAuth.Message),
            statusCode: StatusCodes.Status401Unauthorized),
        StudioAuthorizationException studioRole => Results.Json(
            new ApiError(studioRole.Code, studioRole.Message),
            statusCode: StatusCodes.Status403Forbidden),
        ArtifactArchivedException archived => Results.Json(
            new ApiError(
                "artifact-archived",
                archived.Message,
                new { taskId = archived.TaskId, taskKey = archived.TaskKey, manifestUrl = $"/api/v1/management/retention/archive/{archived.TaskId}" }),
            statusCode: StatusCodes.Status409Conflict),
        HostOrchestratorContractException contract => Results.Json(
            new ApiError(
                "host-orchestrator-contract-unsupported",
                contract.Message,
                new
                {
                    minimum = HostOrchestratorContract.MinimumSupported,
                    maximum = HostOrchestratorContract.MaximumSupported,
                }),
            statusCode: StatusCodes.Status426UpgradeRequired),
        TaskServerProtocolException protocol => Results.Json(
            new ApiError("protocol-unsupported", protocol.Message), statusCode: StatusCodes.Status426UpgradeRequired),
        TaskServerConflictException conflict => Results.Conflict(new ApiError(conflict.Code, conflict.Message, conflict.Detail)),
        ReviewPackageConflictException conflict => Results.Conflict(new ApiError(conflict.Code, conflict.Message)),
        KeyNotFoundException => Results.NotFound(new ApiError("not-found", exception.Message)),
        TaskSummaryValidationException => Results.BadRequest(new ApiError(TaskSummaryText.TooLongCode,
            TaskSummaryText.TooLongMessage, new { field = "summary" })),
        ArgumentException or FormatException => Results.BadRequest(new ApiError("invalid-request", exception.Message)),
        DirectoryNotFoundException => Results.BadRequest(new ApiError("legacy-root-not-found", exception.Message)),
        InvalidOperationException => Results.Json(new ApiError("not-ready", exception.Message), statusCode: StatusCodes.Status503ServiceUnavailable),
        _ => Results.Json(new ApiError("internal-error", "The Task Server could not complete the request."), statusCode: StatusCodes.Status500InternalServerError),
    };
}
