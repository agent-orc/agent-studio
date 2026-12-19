using AgentStudio.Orchestrator;

namespace AgentStudio.Runner;

/// <summary>
/// Chat action routes (CH-7), for <c>{contextKey}</c> of the form
/// <c>project:&lt;PROJ&gt;</c>, <c>task:&lt;PROJ&gt;/&lt;KEY&gt;</c> and
/// <c>workbench:&lt;PROJ&gt;/&lt;KEY&gt;</c>:
/// <list type="bullet">
/// <item><c>POST /api/runner/{contextKey}/orchestrator-chat/proposals/{proposalId}/approve</c></item>
/// <item><c>POST /api/runner/{contextKey}/orchestrator-chat/proposals/{proposalId}/reject</c></item>
/// <item><c>POST /api/runner/{contextKey}/orchestrator-chat/proposals/{proposalId}/undo</c></item>
/// <item><c>POST /api/runner/{contextKey}/orchestrator-chat/actions</c>: a composer directive (<c>/bug</c>)</item>
/// </list>
/// Each answers <c>{ contextKey, proposal }</c>, or <c>{ code, error, proposal }</c>
/// on a refusal. The routes need chat write; executing an action also needs
/// the permission of the board route it runs through.
/// </summary>
public static class ChatActionEndpoints
{
    private static readonly string[] Prefixes =
    [
        "/project:{projectId}",
        "/task:{projectId}/{scopeKey}",
        "/workbench:{projectId}/{scopeKey}",
    ];

    public static void MapOrchestratorChatActionEndpoints(this RouteGroupBuilder runnerGroup)
    {
        foreach (var prefix in Prefixes)
        {
            var kind = prefix[1..prefix.IndexOf(':')];
            runnerGroup.MapPost(prefix + "/orchestrator-chat/proposals/{proposalId}/approve",
                (string projectId, string? scopeKey, string proposalId, HttpContext context,
                    TaskScannerService scanner, ChatActionService actions, CancellationToken ct) =>
                    WithContext(kind, projectId, scopeKey, scanner, (key, watchPath) =>
                        actions.ApproveAsync(context, key.ProjectId!, watchPath, key.Value, proposalId, ct)))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
            runnerGroup.MapPost(prefix + "/orchestrator-chat/proposals/{proposalId}/reject",
                (string projectId, string? scopeKey, string proposalId, HttpContext context,
                    TaskScannerService scanner, ChatActionService actions) =>
                    WithContext(kind, projectId, scopeKey, scanner, (key, watchPath) =>
                        Task.FromResult(actions.Reject(context, watchPath, key.Value, proposalId))));
            runnerGroup.MapPost(prefix + "/orchestrator-chat/proposals/{proposalId}/undo",
                (string projectId, string? scopeKey, string proposalId, HttpContext context,
                    TaskScannerService scanner, ChatActionService actions, CancellationToken ct) =>
                    WithContext(kind, projectId, scopeKey, scanner, (key, watchPath) =>
                        actions.UndoAsync(context, key.ProjectId!, watchPath, key.Value, proposalId, ct)));
            runnerGroup.MapPost(prefix + "/orchestrator-chat/actions",
                (string projectId, string? scopeKey, ChatDirectiveActionRequest request, HttpContext context,
                    TaskScannerService scanner, ChatActionService actions, CancellationToken ct) =>
                    WithContext(kind, projectId, scopeKey, scanner, (key, watchPath) =>
                        actions.RunDirectiveAsync(context, key.ProjectId!, watchPath, key.Value, request, ct)));
        }
    }

    private static async Task<IResult> WithContext(
        string kind, string projectId, string? scopeKey, TaskScannerService scanner,
        Func<OrchestratorContextKey, string, Task<ChatActionOutcome>> action)
    {
        var raw = scopeKey is null ? $"{kind}:{projectId}" : $"{kind}:{projectId}/{scopeKey}";
        if (!OrchestratorContextKey.TryParse(raw, out var key))
            return Results.BadRequest(new { error = "Invalid orchestrator context key." });
        var entry = scanner.GetWatchPaths().FirstOrDefault(item => item.Name == key.ProjectId);
        if (entry is null) return Results.NotFound(new { error = $"Unknown project '{key.ProjectId}'" });
        var outcome = await action(key, entry.Path).ConfigureAwait(false);
        return outcome.StatusCode is >= 200 and < 300
            ? Results.Ok(new { contextKey = key.Value, proposal = outcome.Proposal })
            : Results.Json(new { contextKey = key.Value, code = outcome.Code, error = outcome.Error, proposal = outcome.Proposal },
                statusCode: outcome.StatusCode);
    }
}
