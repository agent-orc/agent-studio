using AgentStudio.TaskServer.Contracts;
using System.Text.Json;

namespace AgentStudio.TaskServer;

/// <summary>Restricts Product sessions on the versioned Studio plane.</summary>
internal sealed class StudioContributorMiddleware(RequestDelegate next, TaskServerStore store)
{
    private static readonly HashSet<string> DeniedSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "credentials", "remote-hosts", "settings", "quotas", "security", "tokens", "usage",
        "logs", "raw-logs", "merge", "promotions", "production", "management",
        "secrets", "output", "trace", "files", "agent-work-detail", "history", "session-events"
    };

    private static readonly JsonDocumentOptions PayloadOptions = new() { AllowDuplicateProperties = false };

    public async Task InvokeAsync(HttpContext context)
    {
        var authPath = context.Request.Path.Value?.TrimEnd('/') ?? string.Empty;
        if (authPath is "/api/v1/studio/auth/status" or "/api/v1/studio/auth/login" or "/api/v1/studio/auth/bootstrap"
            or "/api/v1/studio/auth/passkeys/assertion-options"
            or "/api/v1/studio/auth/invite/accept" or "/api/v1/studio/auth/invite/preview" or "/api/v1/studio/auth/recover")
        {
            await next(context);
            return;
        }
        var token = StudioEndpoints.StudioSessionToken(context);
        if (token is null)
        {
            await next(context);
            return;
        }
        var status = await store.GetStudioAuthStatusAsync(token, context.RequestAborted);
        if (!status.Authenticated || status.User is null)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (status.SecondFactorEnrollmentRequired
            && authPath is not "/api/v1/studio/auth/logout" and not "/api/v1/studio/auth/change-password"
                and not "/api/v1/studio/auth/status"
            && !authPath.StartsWith("/api/v1/studio/auth/totp/", StringComparison.Ordinal)
            && !authPath.StartsWith("/api/v1/studio/auth/passkeys/", StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var user = status.User;
        context.Items["StudioActorId"] = user.UserId;
        context.Items[typeof(StudioAuthUserDto)] = user;
        if (!StudioProductSession.IsProduct(user))
        {
            await next(context);
            return;
        }
        StudioProductSession.Mark(context);

        var path = context.Request.Path.Value?.TrimEnd('/') ?? string.Empty;
        var method = context.Request.Method;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var safe = HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
        var selfAuth = path is "/api/v1/studio/auth/status" or "/api/v1/studio/auth/logout"
            or "/api/v1/studio/auth/change-password" or "/api/v1/studio/auth/step-up"
            || path.StartsWith("/api/v1/studio/auth/sessions", StringComparison.Ordinal)
            || path.StartsWith("/api/v1/studio/auth/totp/", StringComparison.Ordinal)
            || path.StartsWith("/api/v1/studio/auth/passkeys/", StringComparison.Ordinal);
        if (selfAuth)
        {
            await next(context);
            return;
        }
        if (user.MustChangePassword)
        {
            await Deny(context);
            return;
        }
        if (parts.Any(DeniedSegments.Contains))
        {
            await Deny(context);
            return;
        }

        if (safe && parts is ["api", "v1", "studio", "projects", _, "operator-cases", ..])
        {
            // Case endpoints resolve the canonical project and check the session membership.
            await next(context);
            return;
        }
        if (safe && (path is "/api/v1/projects" or "/api/v1/workspaces" or "/api/v1/studio/board"))
        {
            await next(context);
            return;
        }
        if (parts.Length >= 4 && parts[0] == "api" && parts[1] == "v1"
            && parts[2] == "projects")
        {
            var project = await ResolveProject(parts[3], context.RequestAborted);
            TaskDto? task = null;
            if (parts.Length >= 6 && parts[4] == "tasks")
            {
                task = await store.GetTaskAsync(parts[3], parts[5], context.RequestAborted);
                if (task is not null) project = task.ProjectId;
            }
            if (project is null || !user.ProjectIds.Contains(project, StringComparer.Ordinal))
            {
                await Deny(context);
                return;
            }
            var taskRoute = parts.Length >= 5 && parts[4] == "tasks";
            var boardRoute = parts.Length >= 5 && parts[4] == "board";
            var allowed = safe && (taskRoute || boardRoute || parts is [_, _, _, _, "model-calls", _]);
            allowed |= HttpMethods.IsPost(method) && parts is [_, _, _, _, "model-calls", "what-if"];
            if (HttpMethods.IsPost(method) && parts.Length == 5 && taskRoute)
                allowed = true;
            if (task is not null && task.State is (StudioTaskLanes.Backlog or StudioTaskLanes.Ready))
                allowed |= (HttpMethods.IsPut(method) && parts.Length == 6)
                    || (HttpMethods.IsPut(method) && parts.Length == 7
                        && parts[6] is "title" or "tags" or "references");
            if (task is not null && task.State is (StudioTaskLanes.Backlog or StudioTaskLanes.Ready or StudioTaskLanes.HumanReview))
                allowed |= (HttpMethods.IsPost(method) && parts.Length == 7 && parts[6] == "move")
                    || (HttpMethods.IsPut(method) && parts.Length == 7 && parts[6] == "state");
            if (task is not null && HttpMethods.IsPost(method) && parts.Length == 7 && parts[6] == "preview-comments")
                allowed = true;
            if (task is not null && HttpMethods.IsPut(method) && parts.Length == 7 && parts[6] == "release")
                allowed = await store.HasStudioProductionApprovalAsync(user.UserId, project, context.RequestAborted);
            if (allowed)
            {
                if (!await AllowsPayloadAsync(context.Request, parts, task?.State, context.RequestAborted))
                {
                    await Deny(context);
                    return;
                }
                await next(context);
                return;
            }
        }
        if (parts.Length >= 6 && parts[0] == "api" && parts[1] == "v1"
            && parts[2] == "studio" && parts[3] == "runner"
            && parts[^1] == "orchestrator-chat"
            && (safe || HttpMethods.IsPost(method)))
        {
            var identity = parts[4].StartsWith("project:", StringComparison.Ordinal)
                ? parts[4]["project:".Length..]
                : parts[4].StartsWith("task:", StringComparison.Ordinal)
                    ? parts[4]["task:".Length..] : parts[4];
            var project = await ResolveProject(identity, context.RequestAborted);
            if (project is not null && user.ProjectIds.Contains(project, StringComparer.Ordinal))
            {
                await next(context);
                return;
            }
        }
        if (safe && parts.Length >= 6 && parts[0] == "api" && parts[1] == "v1"
            && parts[2] == "studio" && parts[3] == "orchestrator"
            && parts[4] == "context" && parts[5].StartsWith("project:", StringComparison.Ordinal))
        {
            var project = await ResolveProject(parts[5]["project:".Length..], context.RequestAborted);
            if (project is not null && user.ProjectIds.Contains(project, StringComparer.Ordinal))
            {
                await next(context);
                return;
            }
        }
        if (safe && parts.Length >= 6 && parts[0] == "api" && parts[1] == "v1"
            && parts[2] == "studio" && parts[3] == "projects"
            && parts[5] == "pipeline-health")
        {
            var project = await ResolveProject(parts[4], context.RequestAborted);
            if (project is not null && user.ProjectIds.Contains(project, StringComparer.Ordinal))
            {
                await next(context);
                return;
            }
        }
        await Deny(context);
    }

    private static async Task<bool> AllowsPayloadAsync(HttpRequest request, string[] parts, string? currentState, CancellationToken ct)
    {
        var isCreate = parts.Length == 5 && HttpMethods.IsPost(request.Method);
        var isUpdate = parts.Length == 6 && HttpMethods.IsPut(request.Method);
        var isMove = parts.Length == 7 && (parts[6] is "move" or "state");
        if (!isCreate && !isUpdate && !isMove) return true;
        request.EnableBuffering();
        try
        {
            // The binder matches names case-insensitively and rejects case-variant
            // duplicates, so this read must see the same single value or deny.
            using var doc = await JsonDocument.ParseAsync(request.Body, PayloadOptions, ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !TrySingleProperty(doc.RootElement, isMove ? "targetState" : "state", out var value)
                || value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
                return false;
            var target = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (isCreate) return value.ValueKind == JsonValueKind.Undefined || StudioProductSession.AllowsCreate(target);
            if (isUpdate)
                return TrySingleProperty(doc.RootElement, "mechanicalDelta", out var mechanicalDelta)
                    && mechanicalDelta.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                    && StudioProductSession.AllowsEdit(currentState, target ?? currentState);
            return StudioProductSession.AllowsMove(currentState, target);
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            if (request.Body.CanSeek) request.Body.Position = 0;
        }
    }

    private static bool TrySingleProperty(JsonElement root, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found) return false;
            found = true;
            value = property.Value;
        }
        return true;
    }

    private async Task<string?> ResolveProject(string identity, CancellationToken ct)
    {
        if (identity == TaskServerStore.UnscopedProjectToken) return null;
        try { return (await store.RequireProjectAsync(Uri.UnescapeDataString(identity), ct)).ProjectId; }
        catch (KeyNotFoundException) { return null; }
    }

    private static Task Deny(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return context.Response.WriteAsJsonAsync(new { error = "contributor-role-denied" });
    }
}
