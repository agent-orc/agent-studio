using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Host;
using AgentStudio.Git;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using LocalReviewAttempt = AgentStudio.Shared.ReviewAttemptDto;

namespace AgentStudio.Runner;

public sealed class ReviewCapabilityBlockerService(
    IConfiguration configuration, IHttpClientFactory clients, V1ReviewExecutorRegistry registry,
    AttemptAuthorityService authority, TaskScannerService scanner, ProjectSettingsService settings,
    ProjectRegistry projects, GitService git, RemoteReviewPlanBuilder plans, ReviewAttemptTaskLifecycleService lifecycle,
    TimeProvider clock, ILogger<ReviewCapabilityBlockerService> logger) : BackgroundService
{
    private bool Standalone => TaskServerPlaneProxy.IsConfigured(configuration);
    private HttpClient Client => clients.CreateClient(TaskServerPlaneProxy.ClientName);
    private TimeSpan Bound => TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue(
        "TaskServer:ReviewCapabilityBlockerMinutes", ReviewCapabilityBlockerPolicy.DefaultMinutes)));
    private string ProjectAddress(string project) =>
        Uri.EscapeDataString(projects.FindByIdOrDisplayName(project)?.Id ?? project);
    private string BlockersPath(string project) => $"/api/v1/projects/{ProjectAddress(project)}/review-capability-blockers";

    public async Task<IReadOnlyList<HostModelAcceptanceDto>> ModelAcceptanceAsync(
        string provider, string? model, string? project, string? executor, bool visual, CancellationToken ct)
    {
        if (Standalone)
        {
            using var client = Client;
            var query = Microsoft.AspNetCore.Http.QueryString.Create(new Dictionary<string, string?>
            {
                ["provider"] = provider, ["model"] = model,
                ["project"] = project is null ? null : projects.FindByIdOrDisplayName(project)?.Id ?? project,
                ["executor"] = executor, ["visual"] = visual ? "true" : "false",
            }.Where(pair => pair.Value is not null));
            return await client.GetFromJsonAsync<HostModelAcceptanceDto[]>("/api/v1/host-model-acceptance" + query, ct) ?? [];
        }
        return LocalModelAcceptance(provider, model, project, executor, visual);
    }

    internal IReadOnlyList<HostModelAcceptanceDto> LocalModelAcceptance(
        string provider, string? model, string? project, string? executor, bool visual)
    {
        project = projects.FindByIdOrDisplayName(project)?.Id ?? project;
        var now = clock.GetUtcNow().UtcDateTime;
        return registry.ListCapabilitySnapshots()
            .Where(host => executor is null || Eligible(host, executor, now, visual, project))
            .Select(host => HostModelAcceptance.Project(host, provider, model, now)).ToArray();
    }

    private bool Eligible(RunnerCapabilitySnapshotDto host, string executor, DateTime now, bool visual = false,
        string? project = null)
        => HostModelAcceptance.Eligible(host, executor, now, projectId: project, visual: visual,
            registered: executor == CapabilityProtocol.CodingExecutor
                ? null : registry.RegisteredReviewCapabilities(host.RunnerId, host.InstanceId));

    public async Task<IReadOnlyList<ReviewCapabilityBlockerDto>> ListAsync(string project, CancellationToken ct)
    {
        if (Standalone)
        {
            using var client = Client;
            return await client.GetFromJsonAsync<ReviewCapabilityBlockerDto[]>(BlockersPath(project), ct)
                ?? throw new JsonException("The Task Server returned no blocker list.");
        }
        var attempts = FindTasks(project);
        return authority.ListReviewCapabilityBlockers(clock.GetUtcNow().UtcDateTime - Bound)
            .Where(blocker => attempts.ContainsKey(blocker.AttemptId))
            .Select(blocker => blocker with { TaskKey = TaskKey(attempts[blocker.AttemptId].Task) }).ToArray();
    }

    public async Task<IResult> ReplanAsync(string project, string attemptId, CancellationToken ct)
    {
        if (Standalone)
        {
            using var client = Client;
            var blocker = (await ListAsync(project, ct)).FirstOrDefault(row => row.AttemptId == attemptId);
            if (blocker is null) return Changed();
            var task = scanner.ScanAllAutomationJobs().FirstOrDefault(task =>
                task.ProjectName.Equals(project, StringComparison.OrdinalIgnoreCase)
                && TaskKey(task).Equals(blocker.TaskKey, StringComparison.OrdinalIgnoreCase));
            using var attemptResponse = await client.GetAsync($"/api/v1/reviews/attempts/{Uri.EscapeDataString(attemptId)}", ct);
            if (attemptResponse.StatusCode == HttpStatusCode.NotFound) return Changed();
            attemptResponse.EnsureSuccessStatusCode();
            var attempt = await attemptResponse.Content.ReadFromJsonAsync<AgentStudio.TaskServer.Contracts.ReviewAttemptDto>(ct);
            if (attempt is null) throw new JsonException("The Task Server returned no review attempt.");
            using var subjectResponse = await client.GetAsync(
                $"/api/v1/reviews/subjects/{Uri.EscapeDataString(attempt.SubjectId)}", ct);
            if (subjectResponse.StatusCode == HttpStatusCode.NotFound) return Changed();
            subjectResponse.EnsureSuccessStatusCode();
            var subject = await subjectResponse.Content.ReadFromJsonAsync<AgentStudio.TaskServer.Contracts.ReviewSubjectDto>(ct)
                ?? throw new JsonException("The Task Server returned no review subject.");
            var plan = task is not null
                ? ProjectSettingsEndpoints.BuildQueuedReviewPlan(task, subject.ExpectedResultSha, subject.ResultRef,
                    settings, projects, git, plans)
                : ResolveStandaloneRoutes(project, blocker.TaskType, subject.Plan);
            using var response = await client.PostAsJsonAsync(
                $"{BlockersPath(project)}/{Uri.EscapeDataString(attemptId)}/replan", new ReplanBlockedReviewRequest(plan), ct);
            var payload = await response.Content.ReadAsStringAsync(ct);
            return Results.Content(payload, "application/json", statusCode: (int)response.StatusCode);
        }

        var local = FindTasks(project).GetValueOrDefault(attemptId);
        if (local.Task is null) return Changed();
        var now = clock.GetUtcNow().UtcDateTime;
        var missing = MissingCapabilities(local.Attempt, registry.ListCapabilitySnapshots(), now);
        if (missing.Count == 0) return Changed();
        var subjectInfo = local.Attempt.Subject;
        var newPlan = ProjectSettingsEndpoints.BuildQueuedReviewPlan(local.Task, subjectInfo.ExpectedResultSha,
            subjectInfo.ResultRef, settings, projects, git, plans);
        var result = lifecycle.ReplaceBlockedReview(local.Task, local.Attempt, newPlan, now - Bound,
            MonolithTransitionAdapter.ReviewCapabilityBlockerReason(missing));
        return result.Accepted ? Results.Ok(new { attemptId = result.AttemptId })
            : Results.Conflict(new ApiError("review-blocker-changed", result.Message ?? "The review changed. Refresh and try again."));

        static IResult Changed() => Results.Conflict(new ApiError("review-blocker-changed", "The review changed. Refresh and try again."));
    }

    private ReviewPlanDto? ResolveStandaloneRoutes(string project, string? taskType, ReviewPlanDto plan)
    {
        var pipelineType = PipelineTypes.Resolve(taskType, plan.TaskMode);
        var projectSettings = PipelineTypeSettings.ForType(settings.Get(project), pipelineType);
        var catalogue = PipelineCatalogue.All.SelectMany(pipeline => pipeline.AllSteps)
            .Append(PipelineCatalogue.RemoteConceptFitStep)
            .Where(PipelineStepModelDefaults.UsesModel).ToLookup(step => step.Id, StringComparer.OrdinalIgnoreCase);
        var routes = new List<ReviewCommandDto>();
        foreach (var command in plan.Commands)
        {
            if (!ReviewCommandKinds.IsAgent(command.ExecutionKind)
                || catalogue[command.StepId].FirstOrDefault() is not { } step) continue;
            var (route, _) = PipelineStepModelDefaults.ResolveRoute(projectSettings, step, configuration);
            ReviewFindingVerifierRoute? verifier = null;
            var verifierStep = PipelineCatalogue.CodeQualityVerifierStep;
            if (step.Id == PipelineCatalogue.CodeQualityFinderStepId
                && PipelineStepConfigResolver.IsEnabled(projectSettings, verifierStep))
            {
                var (verificationRoute, _) = PipelineStepModelDefaults.ResolveRoute(
                    projectSettings, verifierStep, configuration);
                var enabled = command.FindingVerifier?.Enabled
                    ?? PipelineStepConfigResolver.ResolveCondition(projectSettings, verifierStep) is null;
                verifier = new(verificationRoute.CliType, verificationRoute.Model, verificationRoute.ThinkingLevel, enabled);
            }
            routes.Add(command with
            {
                CliType = route.CliType,
                FileName = route.CliType,
                Model = route.Model,
                ThinkingLevel = route.ThinkingLevel,
                FindingVerifier = verifier,
            });
        }
        return routes.Count == 0 ? null : plan with { Commands = routes };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Standalone) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var attempts = FindTasks();
                if (attempts.Count == 0) continue;
                var hosts = registry.ListCapabilitySnapshots();
                var now = clock.GetUtcNow().UtcDateTime;
                authority.ObserveReviewCapabilityBlockers(attempts.Values.Select(item =>
                    (item.Attempt, MissingCapabilities(item.Attempt, hosts, now))), now);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Review capability blocker observation failed");
            }
        }
    }

    private Dictionary<string, (TaskInfo Task, LocalReviewAttempt Attempt)> FindTasks(string? project = null)
    {
        var attempts = authority.ListPendingReviewAttempts();
        if (attempts.Count == 0) return [];
        var tasks = ReviewAttemptTaskLifecycleService.BuildTaskIndex(scanner.ScanAllAutomationJobs()
            .Where(task => task.State == TaskStates.AutoReview
                && (project is null || task.ProjectName.Equals(project, StringComparison.OrdinalIgnoreCase))));
        return attempts.Select(attempt => (Task: tasks.GetValueOrDefault(attempt.TaskKey), Attempt: attempt))
            .Where(item => item.Task is not null).ToDictionary(item => item.Attempt.AttemptId, item => (item.Task!, item.Attempt));
    }

    private IReadOnlyList<string> MissingCapabilities(LocalReviewAttempt attempt,
        IReadOnlyList<RunnerCapabilitySnapshotDto> hosts, DateTime now)
    {
        if (attempt.Subject.Plan is not { } plan) return [];
        var refusals = new List<IReadOnlyList<string>>();
        foreach (var host in hosts.Where(host => Eligible(host, CapabilityProtocol.ReviewExecutor, now)
                && (!plan.RequireDifferentHostFailureDomain || host.HostId != attempt.Subject.CodingHostId)))
        {
            var admitted = registry.AdmittedReviewCapabilities(host.RunnerId, host.InstanceId);
            var missing = ReviewLibraryStepPolicy.MissingCapabilities(plan, admitted, routePending: true)
                .Concat(ReviewRepositoryAccessPolicy.MissingCapabilities(plan, attempt.Subject.RepositoryUrl, admitted))
                .ToList();
            foreach (var key in HostModelAcceptance.ModelKeys(plan))
            {
                var route = key.Split(':', 3);
                if (!registry.AcceptsModel(host.RunnerId, host.InstanceId, route[1], route[2]))
                    missing.Add(key);
            }
            refusals.Add(missing);
        }
        return MonolithTransitionAdapter.MissingReviewFleetCapabilities(refusals);
    }

    private static string TaskKey(TaskInfo task) => task.Key ?? task.TaskKey;
}

/// <summary>Studio-owned review routes available alongside the standalone Task Server.</summary>
internal sealed class StandaloneReviewRoute;

internal static class ReviewCapabilityBlockerRoutes
{
    public static void MapReviewCapabilityBlockerRoutes(this WebApplication app)
    {
        app.MapGet("/api/host-model-acceptance", async (string provider, string? model,
            ReviewCapabilityBlockerService blockers, CancellationToken ct)
            => Results.Ok(await blockers.ModelAcceptanceAsync(provider, model, null, null, false, ct)))
            .WithMetadata(new StandaloneReviewRoute())
            .RequirePermission(IamPermissions.WorkspaceOperate);

        app.MapGet("/api/projects/{project}/review-capability-blockers", async (
            string project, ReviewCapabilityBlockerService blockers, CancellationToken ct)
            => await WithAuthorityAsync(async () => Results.Ok(await blockers.ListAsync(project, ct)), ct))
            .WithMetadata(new StandaloneReviewRoute())
            .RequirePermission(IamPermissions.ProjectRead);

        app.MapPost("/api/projects/{project}/review-capability-blockers/{attemptId}/replan", (
            string project, string attemptId, ReviewCapabilityBlockerService blockers, CancellationToken ct)
            => WithAuthorityAsync(() => blockers.ReplanAsync(project, attemptId, ct), ct))
            .WithMetadata(new StandaloneReviewRoute())
            .RequirePermission(IamPermissions.ProjectRunsOperate)
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review);
    }

    private static async Task<IResult> WithAuthorityAsync(Func<Task<IResult>> action, CancellationToken ct)
    {
        try { return await action(); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return Results.NotFound(new ApiError("review-project-not-found", "The review project was not found."));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return Results.Json(new ApiError("review-authority-unavailable", "Review blockers could not be read from the review authority. Try again."),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
