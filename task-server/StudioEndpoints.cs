using AgentStudio.TaskServer.Contracts;
using AgentStudio.Security;

namespace AgentStudio.TaskServer;

/// <summary>
/// The 27-route P0 "core-attach" bundle: human login/session bootstrap, the
/// board projection, task lifecycle mutation, orchestrator chat and context
/// digests, runner status, and workspace/project listing. Existing
/// <c>/api/v1/workspaces</c> and <c>/api/v1/projects</c> already satisfy the
/// remaining four routes in that bundle and are not duplicated here, and the
/// single-task detail read (<c>GET /api/v1/projects/{projectId}/tasks/{taskIdentity}</c>)
/// is the general v1 task read in <see cref="TaskServerEndpoints"/>, returning
/// the same <see cref="TaskDto"/> the board lanes carry. Mapping a second bare
/// GET on the lifecycle group below would make that route ambiguous.
/// </summary>
public static class StudioEndpoints
{
    public static void MapStudioEndpoints(this WebApplication app)
    {
        var studio = app.MapGroup("/api/v1/studio")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);

        MapAuthEndpoints(studio);
        MapOrchestratorEndpoints(studio);
        studio.MapGet("/operator-log", async (HttpContext context, string? project, long? after, string? kind, TaskServerStore store, CancellationToken ct) =>
        {
            if (after is < 0) return Results.BadRequest(new { error = "invalid-cursor" });
            IReadOnlySet<string>? allowedProjects = null;
            if (StudioSessionToken(context) is { } token)
            {
                var user = (await store.GetStudioAuthStatusAsync(token, ct, touch: false)).User;
                if (user is null) return Results.Unauthorized();
                if (user.Role != StudioUserRoles.Owner)
                    allowedProjects = user.ProjectIds.ToHashSet(StringComparer.Ordinal);
            }
            var principal = context.TaskServerPrincipal();
            var includeCases = principal is null || principal.Kind == TaskServerPrincipalKinds.Studio;
            var entries = await store.ReadOperatorLogAsync(project, after ?? 0, allowedProjects, includeCases, ct, kind);
            return Results.Ok(new { entries });
        });
        studio.MapPost("/operator-log", (HttpContext context, TaskServerOperatorLogWrite write,
            TaskServerStore store, CancellationToken ct) => TaskServerEndpoints.InvokeAsync(
                () => store.AppendOperatorLogAsync(context.TaskServerPrincipal() is { Kind: TaskServerPrincipalKinds.Studio }
                    ? write : write with { DecisionId = null }, TaskServerEndpoints.Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        var journal = studio.MapGroup("/internal/operator-log").RequireTaskServerScope(TaskServerScopes.Management);
        journal.MapPost("/project-decision", (HttpContext context, TaskServerOperatorLogEntry entry,
            TaskServerStore store, CancellationToken ct) => context.TaskServerPrincipal() is { Kind: not TaskServerPrincipalKinds.Studio }
                ? Task.FromResult(Results.StatusCode(StatusCodes.Status403Forbidden))
                : TaskServerEndpoints.InvokeAsync(() => store.ProjectOperatorDecisionAsync(entry, ct)));
        journal.MapPost("/attach-article", (HttpContext context, OperatorJournalArticleAttachment attachment,
            TaskServerStore store, CancellationToken ct) => context.TaskServerPrincipal() is { Kind: not TaskServerPrincipalKinds.Studio }
                ? Task.FromResult(Results.StatusCode(StatusCodes.Status403Forbidden))
                : TaskServerEndpoints.InvokeAsync(() => store.AttachOperatorArticleAsync(attachment, ct)));
        studio.MapTaskServerOperatorCases();
        MapRunnerEndpoints(studio);
        studio.MapGet("/board", async (string? expand, bool? full, string[] card,
            HttpContext context, TaskServerStore store, CancellationToken ct) =>
        {
            string[] lanes = ["backlog", "ready", "progress", "autoReview", "humanReview", "escalated", "completed", "archive"];
            if (!StudioBoardWindow.TryParse(expand, lanes, out var window)
                || card.Length > StudioBoardWindow.PageSize
                || (card.Length > 0 && (full == true || !string.IsNullOrEmpty(expand))))
                return Results.BadRequest(new { error = "Invalid board paging parameters." });

            return await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var board = await store.GetStudioBoardAsync(ct);
                var status = await store.GetStudioAuthStatusAsync(StudioSessionToken(context), ct);
                var projects = status.User?.Role == StudioUserRoles.Contributor
                    ? status.User.ProjectIds.ToHashSet(StringComparer.Ordinal) : null;
                var requested = card.Length == 0 ? null : card.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var bounded = full != true && requested is null;
                var totals = new Dictionary<string, int>();
                var references = new Dictionary<string, IReadOnlyList<StudioBoardCardReference>>();
                static StudioBoardCardReference Reference(TaskDto task)
                    => new(task.ProjectId, task.TaskKey, task.ArchivedAt ?? task.UpdatedAt);
                IReadOnlyList<TaskDto> Select(string lane, IReadOnlyList<TaskDto> tasks)
                {
                    if (projects is not null) tasks = tasks.Where(task => projects.Contains(task.ProjectId)).ToArray();
                    if (requested is not null) return tasks.Where(task => requested.Contains(Reference(task).Identity)).ToArray();
                    if (!bounded) return tasks;
                    var done = lane is "completed" or "archive";
                    if (done)
                        tasks = tasks.OrderByDescending(task => task.ArchivedAt ?? task.UpdatedAt)
                            .ThenBy(task => task.TaskKey, StringComparer.Ordinal).ToArray();
                    totals[lane] = tasks.Count;
                    var limit = window.Limit(lane, tasks.Count, done);
                    if (limit >= tasks.Count) return tasks;
                    references[lane] = tasks.Select(Reference).ToArray();
                    return tasks.Take(limit).ToArray();
                }
                return board with
                {
                    Backlog = Select("backlog", board.Backlog),
                    Ready = Select("ready", board.Ready),
                    Progress = Select("progress", board.Progress),
                    AutoReview = Select("autoReview", board.AutoReview),
                    HumanReview = Select("humanReview", board.HumanReview),
                    Escalated = Select("escalated", board.Escalated),
                    Completed = Select("completed", board.Completed),
                    Archive = Select("archive", board.Archive),
                    LaneTotals = bounded ? totals : null,
                    LaneReferences = references.Count == 0 ? null : references,
                };
            });
        });

        MapTaskLifecycleEndpoints(app);
    }

    private static void MapAuthEndpoints(RouteGroupBuilder studio)
    {
        var auth = studio.MapGroup("/auth");
        auth.MapGet("/status", async (HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(() => store.GetStudioAuthStatusAsync(StudioSessionToken(context), ct)));

        auth.MapPost("/bootstrap", async (
            HttpContext context, StudioBootstrapRequest request, TaskServerStore store,
            TaskServerBootstrapOptions bootstrap, CancellationToken ct) =>
        {
            try
            {
                var session = await store.BootstrapStudioAuthAsync(request, bootstrap.RequiresAuthentication, ct);
                SetStudioSessionCookies(context, session.SessionToken, session.CsrfToken);
                return Results.Json(session, statusCode: StatusCodes.Status201Created);
            }
            catch (Exception exception)
            {
                return TaskServerEndpoints.MapError(exception);
            }
        }).RequireTaskServerScope(TaskServerScopes.TasksWrite);

        auth.MapPost("/login", async (HttpContext context, StudioLoginRequest request, TaskServerStore store, CancellationToken ct) =>
        {
            try
            {
                var session = await store.LoginStudioAsync(request, ct,
                    context.Connection.RemoteIpAddress?.ToString(), context.Request.Headers.UserAgent.ToString(),
                    request.Passkey, RequestOrigin(context), RequestRpId(context));
                SetStudioSessionCookies(context, session.SessionToken, session.CsrfToken);
                return Results.Ok(session);
            }
            catch (Exception exception)
            {
                return TaskServerEndpoints.MapError(exception);
            }
        }).RequireTaskServerScope(TaskServerScopes.TasksWrite);

        auth.MapPost("/logout", async (HttpContext context, TaskServerStore store, CancellationToken ct) =>
        {
            try
            {
                await store.LogoutStudioAsync(StudioSessionToken(context), ct);
                ClearStudioSessionCookies(context);
                return Results.NoContent();
            }
            catch (Exception exception)
            {
                return TaskServerEndpoints.MapError(exception);
            }
        }).RequireTaskServerScope(TaskServerScopes.TasksWrite);

        auth.MapPost("/change-password", async (
            HttpContext context, StudioChangePasswordRequest request, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => store.ChangeStudioPasswordAsync(StudioSessionToken(context), request, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        auth.MapPost("/totp/start", async (HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () => new { secret = await store.BeginStudioTotpAsync(StudioSessionToken(context), ct) }))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapPost("/totp/confirm", async (HttpContext context, StudioConfirmTotpRequest request,
            TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () => new { recoveryCodes = await store.ConfirmStudioTotpAsync(StudioSessionToken(context), request.Code, ct) }))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapPost("/passkeys/assertion-options", (HttpContext context, StudioPasskeyLoginRequest request,
            TaskServerStore store) => TaskServerEndpoints.InvokeAsync(() => Task.FromResult(new
            {
                challenge = store.BeginStudioPasskeyAssertion(request.Username, context.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                rpId = RequestRpId(context)
            }))).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapPost("/passkeys/register-options", async (HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () =>
            {
                var token = StudioSessionToken(context);
                var challenge = await store.BeginStudioPasskeyRegistrationAsync(token, ct);
                var status = await store.GetStudioAuthStatusAsync(token, ct, touch: false);
                return new { challenge, rpId = RequestRpId(context),
                    userId = status.User?.UserId, username = status.User?.Username };
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapPost("/passkeys/register", async (HttpContext context, PasskeyRegistrationProof proof,
            TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () => new
            {
                recoveryCodes = await store.RegisterStudioPasskeyAsync(StudioSessionToken(context), proof,
                    RequestOrigin(context), RequestRpId(context), ct)
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapPost("/passkeys/step-up-options", async (HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () => new
            {
                challenge = await store.BeginStudioPasskeyStepUpAsync(StudioSessionToken(context), ct),
                rpId = RequestRpId(context)
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapPost("/step-up", async (HttpContext context, StudioStepUpRequest request,
            TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () =>
            {
                if (request.Passkey is not null)
                    await store.VerifyStudioPasskeyStepUpAsync(StudioSessionToken(context), request.Passkey,
                        RequestOrigin(context), RequestRpId(context), ct);
                else await store.VerifyStudioStepUpAsync(StudioSessionToken(context), request.Code, ct);
                return new { verified = true };
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapGet("/sessions", async (HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(() => store.ListStudioSessionsAsync(StudioSessionToken(context), null, ct)));
        auth.MapDelete("/sessions/{id}", async (string id, HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () =>
            {
                await store.RevokeStudioSessionsAsync(StudioSessionToken(context), null, id, ct);
                return new { revoked = true };
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapPost("/sessions/revoke-others", async (HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () =>
            {
                await store.RevokeStudioSessionsAsync(StudioSessionToken(context), null, null, ct);
                return new { revoked = true };
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapGet("/users/{id}/sessions", async (string id, HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(() => store.ListStudioSessionsAsync(StudioSessionToken(context), id, ct)));
        auth.MapDelete("/users/{id}/sessions/{sessionId}", async (string id, string sessionId, HttpContext context,
            TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () =>
            {
                await store.RevokeStudioSessionsAsync(StudioSessionToken(context), id, sessionId, ct);
                return new { revoked = true };
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);
        auth.MapPost("/users/{id}/sessions/revoke-others", async (string id, HttpContext context,
            TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () =>
            {
                await store.RevokeStudioSessionsAsync(StudioSessionToken(context), id, null, ct);
                return new { revoked = true };
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);
    }

    private static string RequestOrigin(HttpContext context)
    {
        var forwarded = context.Request.Headers["X-Studio-Public-Origin"].FirstOrDefault();
        if (Uri.TryCreate(forwarded, UriKind.Absolute, out var origin)
            && (origin.Scheme is "http" or "https") && origin.AbsolutePath == "/"
            && string.IsNullOrEmpty(origin.Query) && string.IsNullOrEmpty(origin.UserInfo))
            return origin.GetLeftPart(UriPartial.Authority);
        return context.Request.Scheme + "://" + context.Request.Host;
    }

    private static string RequestRpId(HttpContext context) => new Uri(RequestOrigin(context)).Host;

    private static void MapOrchestratorEndpoints(RouteGroupBuilder studio)
    {
        var orchestrator = studio.MapGroup("/orchestrator");
        orchestrator.MapGet("/context/global", (HttpContext context, TaskServerStore store, CancellationToken ct)
            => BuildOrchestratorDigestAsync("global", context, store, ct));
        orchestrator.MapGet("/context/project:{projectIdentity}", (
            string projectIdentity, HttpContext context, TaskServerStore store, CancellationToken ct)
            => BuildOrchestratorDigestAsync($"project:{projectIdentity}", context, store, ct));
        orchestrator.MapGet("/context/task:{projectIdentity}/{taskIdentity}", (
            string projectIdentity, string taskIdentity, HttpContext context, TaskServerStore store, CancellationToken ct)
            => BuildOrchestratorDigestAsync($"task:{projectIdentity}/{taskIdentity}", context, store, ct));
        orchestrator.MapPost("/context/global/refresh", (HttpContext context, TaskServerStore store, CancellationToken ct)
            => BuildOrchestratorDigestAsync("global", context, store, ct))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestrator.MapPost("/context/project:{projectIdentity}/refresh", (
            string projectIdentity, HttpContext context, TaskServerStore store, CancellationToken ct)
            => BuildOrchestratorDigestAsync($"project:{projectIdentity}", context, store, ct))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestrator.MapPost("/context/task:{projectIdentity}/{taskIdentity}/refresh", (
            string projectIdentity, string taskIdentity, HttpContext context, TaskServerStore store, CancellationToken ct)
            => BuildOrchestratorDigestAsync($"task:{projectIdentity}/{taskIdentity}", context, store, ct))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        orchestrator.MapGet("/sessions", async (TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(() => store.ListStudioOrchestratorSessionsAsync(ct)));
        orchestrator.MapPost("/sessions/archive", async (
            HttpContext context, SetOrchestratorContextArchivedRequest request,
            StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => coordinator.SetOrchestratorSessionArchivedAsync(
                    request, TaskServerEndpoints.Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
        orchestrator.MapPost("/sessions/workbench:{projectIdentity}/{workbenchIdentity}/turns", async (
            string projectIdentity, string workbenchIdentity, HttpContext context, StudioOrchestratorTurnRequest request,
            StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => coordinator.AppendWorkbenchTurnAsync(
                    projectIdentity, workbenchIdentity, request, TaskServerEndpoints.Actor(context), ct),
                StatusCodes.Status202Accepted))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
    }

    private static Task<IResult> BuildOrchestratorDigestAsync(
        string rawContextKey, HttpContext context, TaskServerStore store, CancellationToken ct)
        => TaskServerEndpoints.InvokeAsync(
            () => store.BuildStudioOrchestratorDigestAsync(rawContextKey, TaskServerEndpoints.Actor(context), ct));

    private static void MapRunnerEndpoints(RouteGroupBuilder studio)
    {
        var runner = studio.MapGroup("/runner");
        runner.MapGet("/status", async (TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(() => store.GetStudioRunnerStatusAsync(ct)));

        runner.MapGet("/{project}/orchestrator-chat", async (
            string project, HttpContext context, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => store.GetOrchestratorChatAsync(project, TaskServerEndpoints.Actor(context), ct)));

        runner.MapPost("/{project}/orchestrator-chat", async (
            string project,
            HttpContext context,
            StudioOrchestratorChatMessageRequest request,
            StudioLifecycleCoordinator coordinator,
            CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => coordinator.SendOrchestratorChatMessageAsync(project, request, TaskServerEndpoints.Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        runner.MapPost("/{project}/orchestrator-chat/attachments", async (
            string project, HttpContext context, StudioChatAttachmentStore attachments, TaskServerStore store, CancellationToken ct) =>
        {
            if (!context.Request.HasFormContentType)
                return Results.BadRequest(new ApiError("invalid-request", "multipart/form-data expected"));
            try
            {
                await store.RequireProjectAsync(project, ct);
                var form = await context.Request.ReadFormAsync(ct);
                var file = form.Files["file"] ?? form.Files.FirstOrDefault();
                if (file is null || file.Length == 0)
                    return Results.BadRequest(new ApiError("invalid-request", "No file uploaded"));
                await using var stream = file.OpenReadStream();
                var response = await attachments.SaveAsync(project, file.FileName, stream, ct);
                return Results.Ok(response);
            }
            catch (Exception exception)
            {
                return TaskServerEndpoints.MapError(exception);
            }
        }).RequireTaskServerScope(TaskServerScopes.TasksWrite)
          .DisableAntiforgery();

        runner.MapGet("/{project}/orchestrator-chat/attachments/{fileName}", async (
            string project, string fileName, StudioChatAttachmentStore attachments, TaskServerStore store, CancellationToken ct) =>
        {
            try
            {
                await store.RequireProjectAsync(project, ct);
            }
            catch (Exception exception)
            {
                return TaskServerEndpoints.MapError(exception);
            }
            var resolved = attachments.Resolve(project, fileName);
            return resolved is null ? Results.NotFound() : Results.File(resolved.Value.Path, resolved.Value.ContentType);
        });
    }

    private static void MapTaskLifecycleEndpoints(WebApplication app)
    {
        var tasks = app.MapGroup("/api/v1/projects/{projectId}/tasks/{taskIdentity}")
            .RequireTaskServerScope(TaskServerScopes.TasksRead);

        tasks.MapDelete("", async (
            string projectId, string taskIdentity, HttpContext context, StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(async () =>
            {
                await coordinator.DeleteTaskAsync(projectId, taskIdentity, TaskServerEndpoints.Actor(context), ct);
                return new { deleted = true, taskId = taskIdentity };
            })).RequireTaskServerScope(TaskServerScopes.TasksWrite);

        tasks.MapPost("/continue", async (
            string projectId, string taskIdentity, HttpContext context, ContinueTaskRequest request,
            StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => coordinator.ContinueTaskAsync(projectId, taskIdentity, request, TaskServerEndpoints.Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        tasks.MapPost("/preview-feedback", async (
            string projectId, string taskIdentity, HttpContext context,
            TaskServerStore store, StudioLifecycleCoordinator coordinator, CancellationToken ct) =>
        {
            if (!context.Request.HasFormContentType)
                return Results.BadRequest(new ApiError("invalid-request", "A screenshot crop and comment are required."));

            var form = await context.Request.ReadFormAsync(ct);
            var comment = form["comment"].ToString();
            var address = form["previewAddress"].ToString();
            var selector = form["selector"].ToString();
            var error = PreviewFeedbackPrompt.Validate(comment, address, selector);
            if (error is not null)
                return Results.BadRequest(new ApiError("invalid-request", error));

            var crop = form.Files["crop"];
            if (crop is null || crop.Length is <= 0 or > 8_000_000
                || crop.ContentType is not ("image/png" or "image/jpeg" or "image/webp"))
                return Results.BadRequest(new ApiError("invalid-request", "A PNG, JPEG, or WebP crop under 8 MB is required."));

            try
            {
                await using var stream = crop.OpenReadStream();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                var extension = crop.ContentType switch
                {
                    "image/jpeg" => ".jpg",
                    "image/webp" => ".webp",
                    _ => ".png",
                };
                var fileName = $"preview-feedback-{Guid.NewGuid():N}{extension}";
                var actor = TaskServerEndpoints.Actor(context);
                var saved = await store.SaveTaskAttachmentAsync(
                    projectId, taskIdentity, fileName, buffer.ToArray(), crop.ContentType, actor, ct);
                var prompt = PreviewFeedbackPrompt.Build(comment, address, selector,
                    $"attachments/{saved.FileName}");
                var response = await coordinator.ContinueTaskAsync(projectId, taskIdentity,
                    new ContinueTaskRequest(prompt, Reason: "preview-feedback"), actor, ct);
                return Results.Accepted(value: response);
            }
            catch (Exception exception)
            {
                return TaskServerEndpoints.MapError(exception);
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
          .RequireTaskServerScope(TaskServerScopes.TasksWrite)
          .DisableAntiforgery();

        tasks.MapPost("/move", async (
            string projectId, string taskIdentity, HttpContext context, MoveTaskRequest request,
            TaskServerStore store, StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await StudioProductSession.AllowsMoveAsync(context, store, projectId, taskIdentity, request.TargetState, ct)
                ? await TaskServerEndpoints.InvokeAsync(
                    () => coordinator.MoveTaskAsync(projectId, taskIdentity, request, TaskServerEndpoints.Actor(context), ct))
                : StudioProductSession.Denied())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        tasks.MapGet("/older-brief-delivery", async (
            string projectId, string taskIdentity, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeNullableAsync(
                () => store.GetOlderBriefDeliveryAsync(projectId, taskIdentity, ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksRead);
        tasks.MapPost("/older-brief-delivery/decision", async (
            string projectId, string taskIdentity, HttpContext context,
            OlderBriefDeliveryDecisionRequest request, TaskServerStore store, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => store.DecideOlderBriefDeliveryAsync(
                    projectId, taskIdentity, request.Decision, TaskServerEndpoints.Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        tasks.MapPost("/move-to-top", async (
            string projectId, string taskIdentity, HttpContext context, StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => coordinator.MoveTaskToTopAsync(projectId, taskIdentity, TaskServerEndpoints.Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        tasks.MapPost("/start", async (
            string projectId, string taskIdentity, HttpContext context, StartTaskRequest? request,
            StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => coordinator.StartTaskAsync(
                    projectId, taskIdentity, request ?? new StartTaskRequest(), TaskServerEndpoints.Actor(context), ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        tasks.MapPut("/state", async (
            string projectId, string taskIdentity, HttpContext context, MoveTaskRequest request,
            TaskServerStore store, StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await StudioProductSession.AllowsMoveAsync(context, store, projectId, taskIdentity, request.TargetState, ct)
                ? await TaskServerEndpoints.InvokeAsync(
                    () => coordinator.MoveTaskAsync(projectId, taskIdentity, request, TaskServerEndpoints.Actor(context), ct))
                : StudioProductSession.Denied())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start)
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);

        tasks.MapPost("/stop", async (
            string projectId, string taskIdentity, HttpContext context, StopTaskRequest? request,
            StudioLifecycleCoordinator coordinator, CancellationToken ct)
            => await TaskServerEndpoints.InvokeAsync(
                () => coordinator.StopTaskAsync(
                    projectId, taskIdentity, request ?? new StopTaskRequest(), TaskServerEndpoints.Actor(context), ct)))
            .RequireTaskServerScope(TaskServerScopes.TasksWrite);
    }

    internal static string? StudioSessionToken(HttpContext context)
        => context.Request.Headers["X-Studio-Session-Token"].FirstOrDefault()
           ?? context.Request.Cookies["ts-studio-session"];

    internal static void SetStudioSessionCookies(HttpContext context, string sessionToken, string csrfToken)
    {
        var secure = context.Request.IsHttps;
        context.Response.Cookies.Append("ts-studio-session", sessionToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Secure = secure,
            MaxAge = TimeSpan.FromDays(7),
        });
        context.Response.Cookies.Append("ts-studio-csrf", csrfToken, new CookieOptions
        {
            HttpOnly = false,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Secure = secure,
        });
    }

    private static void ClearStudioSessionCookies(HttpContext context)
    {
        context.Response.Cookies.Delete("ts-studio-session");
        context.Response.Cookies.Delete("ts-studio-csrf");
    }
}
