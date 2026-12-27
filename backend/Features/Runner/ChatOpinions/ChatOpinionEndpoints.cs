using AgentStudio.DecisionRecords;
using AgentStudio.Orchestrator;
using AgentStudio.Security;

namespace AgentStudio.Runner;

/// <summary>
/// Second-opinion routes (AGT-5103), for <c>{contextKey}</c> of the form
/// <c>project:&lt;PROJ&gt;</c>, <c>task:&lt;PROJ&gt;/&lt;KEY&gt;</c> and <c>workbench:&lt;PROJ&gt;/&lt;KEY&gt;</c>:
/// <list type="bullet">
/// <item><c>POST .../orchestrator-chat/opinions/preview</c>: giver, dispute decider, turn count and estimated cost</item>
/// <item><c>POST .../orchestrator-chat/opinions</c>: a second opinion on a stored member answer</item>
/// <item><c>POST .../orchestrator-chat/opinions/ask</c>: a send body; the member and the giver answer at the same time</item>
/// <item><c>POST .../orchestrator-chat/opinions/{decisionId}/override</c>: the Owner's other choice</item>
/// </list>
/// The transcript routes return the exchanges as <c>opinionGroups</c>.
/// </summary>
public static class ChatOpinionEndpoints
{
    public static void MapOrchestratorChatOpinionEndpoints(this RouteGroupBuilder runnerGroup)
    {
        foreach (var prefix in new[] { "/project:{projectId}", "/task:{projectId}/{scopeKey}", "/workbench:{projectId}/{scopeKey}" })
        {
            var kind = prefix[1..prefix.IndexOf(':')];
            var route = prefix + "/orchestrator-chat/opinions";
            runnerGroup.MapPost(route + "/preview",
                (string projectId, string? scopeKey, PreviewChatOpinionRequest request, TaskScannerService scanner,
                    ChatOpinionService opinions, CancellationToken ct) =>
                    WithContext(kind, projectId, scopeKey, scanner, (key, watchPath) =>
                        opinions.PreviewAsync(key.ProjectId!, watchPath, key, request, ct)))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
            runnerGroup.MapPost(route,
                (string projectId, string? scopeKey, StartChatOpinionRequest request, HttpContext context, TaskScannerService scanner,
                    ChatOpinionService opinions, CancellationToken ct) =>
                    WithContext(kind, projectId, scopeKey, scanner, (key, watchPath) =>
                        opinions.StartAsync(key.ProjectId!, watchPath, key, request, context.Items["ClientId"] as string,
                            RunnerEndpoints.ChatSender(context), ct)))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
            runnerGroup.MapPost(route + "/ask",
                (string projectId, string? scopeKey, SendOrchestratorChatRequest request, HttpContext context, TaskScannerService scanner,
                    ChatOpinionService opinions, CancellationToken ct) =>
                    WithContext(kind, projectId, scopeKey, scanner, (key, watchPath) => string.IsNullOrWhiteSpace(request.Text)
                        ? Task.FromResult(new ChatOpinionResult(400, "text-required", "text is required"))
                        : opinions.AskAsync(key.ProjectId!, watchPath, key, request, context.Items["ClientId"] as string,
                            RunnerEndpoints.ChatSender(context), ct)))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
            runnerGroup.MapPost(route + "/{decisionId}/override",
                (string projectId, string? scopeKey, string decisionId, OverrideChatOpinionRequest request, HttpContext context,
                    TaskScannerService scanner, ChatOpinionService opinions, AccessSecurityStore security, CancellationToken ct) =>
                    WithContext(kind, projectId, scopeKey, scanner, (key, watchPath) =>
                        StudioDecisionContext.Owner(context, security) is { } owner
                            ? opinions.OverrideAsync(key.ProjectId!, watchPath, key, decisionId, request, "human:" + owner.User.Id, ct)
                            : Task.FromResult(new ChatOpinionResult(403, "owner-required", "Only the Owner can override a decision."))));
        }
    }

    private static async Task<IResult> WithContext(string kind, string projectId, string? scopeKey, TaskScannerService scanner,
        Func<OrchestratorContextKey, string, Task<ChatOpinionResult>> action)
    {
        var raw = scopeKey is null ? $"{kind}:{projectId}" : $"{kind}:{projectId}/{scopeKey}";
        if (!OrchestratorContextKey.TryParse(raw, out var key))
            return Results.BadRequest(new { error = "Invalid orchestrator context key." });
        var entry = scanner.GetWatchPaths().FirstOrDefault(item => item.Name == key.ProjectId);
        if (entry is null) return Results.NotFound(new { error = $"Unknown project '{key.ProjectId}'" });
        try
        {
            var result = await action(key, entry.Path).ConfigureAwait(false);
            return Results.Json(result.Preview ?? result.Accepted ?? (object)new { code = result.Code, error = result.Error },
                statusCode: result.StatusCode);
        }
        catch (OrchestratorContextEnvelopeException exception)
        {
            return Results.BadRequest(new { code = exception.Code, error = exception.Message });
        }
    }
}
