using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Orchestrator;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

/// <summary>
/// Lookup routes (AGT-5519) for a signed-in person with chat rights in the project:
/// <list type="bullet">
/// <item><c>POST .../orchestrator-chat/lookups</c>: one question to one team member, accepted with 202</item>
/// <item><c>GET .../orchestrator-chat/lookups/{id}/events</c>: the lookup's events after a sequence number</item>
/// <item><c>POST .../orchestrator-chat/lookups/{id}/stop</c>: ends the lookup and its process</item>
/// </list>
/// Events and pages have the form of a chat turn; <c>turn.finished</c> carries the checked result.
/// </summary>
public static class ChatLookupEndpoints
{
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

    public static void MapOrchestratorChatLookupEndpoints(this RouteGroupBuilder runnerGroup)
    {
        const string route = "/project:{projectId}/orchestrator-chat/lookups";
        runnerGroup.MapPost(route, (string projectId, JsonElement body, HttpContext context, IConfiguration config,
            TaskScannerService scanner, ChatLookupService lookups) =>
        {
            if (Admit(projectId, context, config, out var key) is { } refusal) return refusal;
            var entry = scanner.GetWatchPaths().FirstOrDefault(item => item.Name == key!.ProjectId);
            if (entry is null) return Results.NotFound(new { error = $"Unknown project '{key!.ProjectId}'" });
            try
            {
                var start = lookups.Start(key!.ProjectId!, entry.Path, key, body, context.Items["ClientId"] as string,
                    RunnerEndpoints.ChatSender(context));
                return Results.Json(start.Accepted ?? (object)new { code = start.Code, error = start.Error },
                    statusCode: start.StatusCode);
            }
            catch (OrchestratorContextEnvelopeException exception)
            {
                return Results.BadRequest(new { code = exception.Code, error = exception.Message });
            }
        })
            .RequirePermission(IamPermissions.ProjectChatWrite)
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);

        // Reading a lookup needs the right to ask one, not only read access to the project.
        runnerGroup.MapGet(route + "/{id}/events", (string projectId, string id, long? after, HttpContext context,
                IConfiguration config, OrchestratorChatTurnService turns) =>
            Admit(projectId, context, config, out var key) is { } refusal ? refusal
                : turns.Events(key!.Value, id, after ?? 0, lookup: true) is { } page ? Results.Ok(page) : Unknown())
            .RequirePermission(IamPermissions.ProjectChatWrite);

        runnerGroup.MapPost(route + "/{id}/stop", async (string projectId, string id, HttpContext context,
                IConfiguration config, OrchestratorChatTurnService turns) =>
            Admit(projectId, context, config, out var key) is { } refusal ? refusal
                : await turns.StopAsync(key!.Value, id, StopWait, lookup: true) is { } stopped ? Results.Ok(stopped) : Unknown())
            .RequirePermission(IamPermissions.ProjectChatWrite)
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
    }

    /// <summary>
    /// The project's context key for a person. The route permission already checked the chat right; a
    /// service account, an API token or a Runner can hold that right and is refused here. In the local
    /// profile nobody signs in and the workstation's user is the person, as for a chat turn.
    /// </summary>
    private static IResult? Admit(string projectId, HttpContext context, IConfiguration config, out OrchestratorContextKey? key)
    {
        key = null;
        var signedIn = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal;
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null
            || context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not null
            || context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess { Subject.Kind: not IamPrincipalKind.User }
            || !signedIn && !SecurityProfiles.IsLocal(config))
            return Results.Json(new { code = "person-required", error = "Only a signed-in person can use lookups." },
                statusCode: StatusCodes.Status403Forbidden);
        return OrchestratorContextKey.TryParse($"project:{projectId}", out key) ? null
            : Results.BadRequest(new { error = "Invalid orchestrator context key." });
    }

    private static IResult Unknown() =>
        Results.NotFound(new { error = "Unknown lookup. Lookups are not kept across a backend restart." });
}
