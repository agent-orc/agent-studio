using AgentStudio.Security;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>Body of "run anyway" and "skip"; the reason is recorded with the actor.</summary>
public sealed record BriefCheckActionRequest(string? Reason = null);

/// <summary>A brief to check without a card, for evaluation.</summary>
public sealed record BriefCheckEvaluationRequest(string? Summary, string? Brief, string? CliType = null, string? Mode = null);

/// <summary>The effective brief check setting of a project and the stored override.</summary>
public sealed record BriefCheckSettingsResponse(bool Enabled, string CliType, string Model, string ThinkingLevel,
    BriefCheckSetting? Configured);

/// <summary>Routes of the brief check (AGT-4727).</summary>
public static class BriefCheckEndpoints
{
    private const int MaxBriefLength = 200_000;

    /// <summary>"Run anyway" and "skip" for one card. Owner or operator only.</summary>
    public static void MapBriefCheckTaskEndpoints(this RouteGroupBuilder tasks)
    {
        tasks.MapPost("/{jobId}/brief-check/run-anyway", (string jobId, string? project, string? watchPath,
            BriefCheckActionRequest? request, HttpContext context, TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects, BriefCheckService briefCheck) =>
            Act(jobId, project, watchPath, context, scanner, projects,
                card => briefCheck.RunAnyway(card, TaskCrudEndpoints.OperatorActor(context), request?.Reason, DeciderKind(context))));

        tasks.MapPost("/{jobId}/brief-check/disagree", (string jobId, string? project, string? watchPath,
            BriefCheckActionRequest? request, HttpContext context, TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects, AccessSecurityStore security, BriefCheckService briefCheck) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = AccessSecurityEndpoints.RequireHuman(context, security);
                security.RequireTeamMemberOwner(owner);
                return Act(jobId, project, watchPath, context, scanner, projects,
                    card => briefCheck.Disagree(card, TimelineActors.Human(owner.User.Id), request?.Reason));
            }));

        tasks.MapPost("/{jobId}/brief-check/skip", (string jobId, string? project, string? watchPath,
            BriefCheckActionRequest? request, HttpContext context, TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects, BriefCheckService briefCheck) =>
            Act(jobId, project, watchPath, context, scanner, projects,
                card => briefCheck.Skip(card, TaskCrudEndpoints.OperatorActor(context), request?.Reason, DeciderKind(context))));
    }

    /// <summary>The project setting and the evaluation of a brief without a card.</summary>
    public static void MapBriefCheckProjectEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/projects/{projectName}/brief-check", (string projectName, ProjectSettingsService settings,
            TaskScannerService scanner) => KnownProject(scanner, projectName)
                ? Results.Ok(Settings(settings, projectName))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));

        app.MapPut("/api/projects/{projectName}/brief-check", (string projectName, BriefCheckSetting request,
            ProjectSettingsService settings, TaskScannerService scanner, CliOneShotRegistry oneShots) =>
        {
            if (!KnownProject(scanner, projectName))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (!string.IsNullOrWhiteSpace(request.CliType) && oneShots.Get(request.CliType.Trim()) is null)
                return Results.BadRequest(new { error = $"No one-shot runner is registered for CLI '{request.CliType}'." });
            var stored = request is { Enabled: null, CliType: null, Model: null, ThinkingLevel: null } ? null : request;
            settings.SetBriefCheck(projectName, stored);
            return Results.Ok(Settings(settings, projectName));
        });

        app.MapPost("/api/projects/{projectName}/brief-check/evaluate", async (string projectName,
            BriefCheckEvaluationRequest request, TaskScannerService scanner, BriefCheckRunner runner,
            CancellationToken ct) =>
        {
            if (!KnownProject(scanner, projectName))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(request.Brief) || request.Brief.Length > MaxBriefLength)
                return Results.BadRequest(new { error = $"brief is required and may contain at most {MaxBriefLength} characters." });
            if (AgentStudio.TaskServer.Contracts.TaskSummaryText.IsTooLong(request.Summary))
                return Results.BadRequest(new { error = AgentStudio.TaskServer.Contracts.TaskSummaryText.TooLongMessage });
            var outcome = await runner.CheckAsync(new BriefCheckInput(projectName, request.Summary, request.Brief,
                CliType: request.CliType, Mode: request.Mode), ct);
            return Results.Ok(outcome);
        }).WithPublicDemoExecutionDenied(AgentStudio.TaskServer.Contracts.ExecutionAdmissionPath.Preview);
    }

    internal static BriefCheckSettingsResponse Settings(ProjectSettingsService settings, string projectName)
    {
        var configured = settings.Get(projectName).BriefCheck;
        var effective = configured ?? new BriefCheckSetting();
        return new(effective.EffectiveEnabled, effective.EffectiveCliType, effective.EffectiveModel,
            effective.EffectiveThinkingLevel, configured);
    }

    private static IResult Act(string jobId, string? project, string? watchPath, HttpContext context,
        TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects,
        Func<TaskInfo, BriefCheckActionResult> action)
    {
        if (!ProjectAccessAuthorization.HasOperatorAuthority(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        watchPath = ResolveWatchPath(projects, project, watchPath);
        var card = scanner.FindJob(jobId, watchPath);
        if (card is null) return Results.NotFound();
        var result = action(card);
        return result.Ok
            ? Results.Ok(new { briefCheck = result.Record })
            : Results.Json(new { code = "brief-check-action", error = result.Error, briefCheck = result.Record },
                statusCode: result.StatusCode);
    }

    private static string DeciderKind(HttpContext context) =>
        ProjectAccessAuthorization.DecisionRole(context) == StudioRoles.Owner ? "owner" : "operator";

    private static bool KnownProject(TaskScannerService scanner, string projectName) =>
        scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
}
