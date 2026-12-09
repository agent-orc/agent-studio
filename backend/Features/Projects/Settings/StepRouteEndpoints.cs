using System.Text.RegularExpressions;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Tasks;

namespace AgentStudio.Projects.Settings;

/// <summary>
/// Body for <c>POST /api/projects/{project}/step-routes</c> (AGT-4746). The
/// steps are a list of step ids or one pattern (a case-insensitive regular
/// expression matched against the ids of the steps that run a model), in each
/// named pipeline type (task category). <see cref="DryRun"/> shows the change
/// without writing it.
/// </summary>
public sealed record StepRouteSetRequest
{
    public IReadOnlyList<string>? PipelineTypes { get; init; }
    public IReadOnlyList<string>? Steps { get; init; }
    public string? Pattern { get; init; }
    public string CliType { get; init; } = "";
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public string PinMode { get; init; } = "preference";
    public bool DryRun { get; init; }
    public string? Reason { get; init; }
}

/// <summary>
/// AGT-4746: the operator sets the model of review steps (aspects, grade,
/// code quality, conflict resolution) per project and task category directly,
/// and undoes such a change. It writes the same step setting and step model
/// selection as <c>PUT /api/projects/{project}/pipeline-step</c>, for many
/// steps at once, and changes nothing else of a step.
/// </summary>
public static class StepRouteEndpoints
{
    private const int MaxReasonChars = 500;
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(200);

    public static void MapStepRouteEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/step-routes", (string projectName, ProjectSettingsService settings,
            TaskScannerService scanner) =>
        {
            if (!Known(scanner, projectName)) return UnknownProject(projectName);
            var changes = (settings.Get(projectName).StepRouteChanges ?? []).AsEnumerable().Reverse().ToArray();
            return Results.Ok(new { project = projectName, changes });
        });

        app.MapPost("/api/projects/{projectName}/step-routes", async (string projectName, StepRouteSetRequest req,
            HttpContext context, ProjectSettingsService settings, TaskScannerService scanner, ProjectRegistry projects,
            GitService git, RemoteReviewPlanBuilder remoteReviewPlans, ReviewAttemptTaskLifecycleService reviewLifecycle,
            ReviewCapabilityBlockerService blockers, IConfiguration configuration, TimeProvider clock, CancellationToken ct) =>
        {
            if (!Known(scanner, projectName)) return UnknownProject(projectName);
            if (Validate(req) is { } invalid) return invalid;
            var cli = CliTypes.Normalize(req.CliType);
            var model = ModelMetadataRegistry.NormalizeForCli(cli, req.Model!.Trim());
            if (string.IsNullOrWhiteSpace(model))
                return Refuse("unsupported-model", $"{req.Model} is not a {cli} model.");
            var thinking = ModelMetadataRegistry.ResolveThinkingLevel(cli, model, req.ThinkingLevel!.Trim());
            if (thinking is null || !string.Equals(thinking, req.ThinkingLevel.Trim(), StringComparison.OrdinalIgnoreCase))
                return Refuse("unsupported-thinking-level", $"{cli}/{model} does not take thinking level {req.ThinkingLevel}.");
            var route = new ScopedRoute(cli, model, thinking, req.PinMode);

            var (steps, refusal) = ResolveSteps(req);
            if (refusal is not null) return refusal;
            foreach (var (_, stepId) in steps)
                if (ReviewAspectModelPolicy.SettingsRefusal(stepId, cli, model) is { } pair)
                    return Refuse("unsupported-model", $"{stepId}: {pair}");

            // Review aspects run on review hosts: at least one must accept the model, as for one step.
            var warnings = new List<string>();
            foreach (var visual in steps.Where(step => IsAspect(step.Type, step.Step))
                         .Select(step => step.Step == "aspect-visual-review").Distinct())
            {
                try
                {
                    var hosts = await blockers.ModelAcceptanceAsync(cli, model, projectName,
                        AgentStudio.TaskServer.Contracts.CapabilityProtocol.ReviewExecutor, visual, ct);
                    var check = AgentStudio.TaskServer.Contracts.HostModelAcceptance.Check(hosts, cli, model);
                    if (check.Error is not null) return Refuse("host-route-unsupported", check.Error);
                    if (check.Warning is not null) warnings.Add(check.Warning);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested
                    && ex is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
                {
                    return Results.Json(new { error = "model-probes-unreadable", message = "The execution host model probes could not be read. Try again." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }

            var before = settings.PreviewStepRoutes(projectName, steps);
            if (req.DryRun)
                return Results.Ok(new
                {
                    id = (string?)null, project = projectName, dryRun = true, route, modelAcceptanceWarnings = warnings,
                    steps = before.Select(step => StepLine(step.PipelineType, step.Step, step.Setting, route)).ToArray(),
                });

            var change = settings.ApplyStepRoutes(projectName, steps, route, TaskCrudEndpoints.OperatorActor(context),
                string.IsNullOrWhiteSpace(req.Reason) ? null : req.Reason.Trim(), clock.GetUtcNow());
            if (!TaskServerPlaneProxy.IsConfigured(configuration))
                ProjectSettingsEndpoints.ReplanQueuedReviewAttempts(projectName, settings, projects, git, remoteReviewPlans, reviewLifecycle);
            return Results.Ok(new
            {
                id = change.Id, project = projectName, dryRun = false, route, modelAcceptanceWarnings = warnings,
                steps = change.Steps.Select(step => StepLine(step.PipelineType, step.StepId, step.BeforeSetting, route)).ToArray(),
            });
        });

        app.MapPost("/api/projects/{projectName}/step-routes/{id}/undo", (string projectName, string id, HttpContext context,
            ProjectSettingsService settings, TaskScannerService scanner, ProjectRegistry projects, GitService git,
            RemoteReviewPlanBuilder remoteReviewPlans, ReviewAttemptTaskLifecycleService reviewLifecycle,
            IConfiguration configuration, TimeProvider clock) =>
        {
            if (!Known(scanner, projectName)) return UnknownProject(projectName);
            var undo = settings.UndoStepRoutes(projectName, id, TaskCrudEndpoints.OperatorActor(context), clock.GetUtcNow());
            switch (undo.Status)
            {
                case StepRouteUndoStatus.NotFound:
                    return Results.NotFound(new { error = "step-route-not-found", message = $"{projectName} has no step route change {id}." });
                case StepRouteUndoStatus.TargetChanged:
                    return Results.Conflict(new
                    {
                        error = "target-changed",
                        message = $"A later write changed {string.Join(", ", undo.Changed!)}; undo the later change first or set the steps again.",
                        steps = undo.Changed,
                    });
            }
            if (undo.Status == StepRouteUndoStatus.Undone && !TaskServerPlaneProxy.IsConfigured(configuration))
                ProjectSettingsEndpoints.ReplanQueuedReviewAttempts(projectName, settings, projects, git, remoteReviewPlans, reviewLifecycle);
            var change = undo.Change!;
            return Results.Ok(new
            {
                id = change.Id, project = projectName, status = "undone", replay = undo.Status == StepRouteUndoStatus.AlreadyUndone,
                undoneAt = change.UndoneAt, undoneBy = change.UndoneBy,
                steps = change.Steps.Select(step => new
                {
                    pipelineType = step.PipelineType, stepId = step.StepId,
                    restored = RouteOf(step.BeforeSetting),
                }).ToArray(),
            });
        });
    }

    private static IResult? Validate(StepRouteSetRequest? req)
    {
        if (req is null) return Refuse("invalid-step-route", "A body is required.");
        if (!CliTypes.IsValid(req.CliType)) return Refuse("invalid-cli-type", $"cliType must be one of {string.Join(", ", CliTypes.All)}.");
        if (string.IsNullOrWhiteSpace(req.Model)) return Refuse("model-required", "Name the model.");
        if (string.IsNullOrWhiteSpace(req.ThinkingLevel)) return Refuse("thinking-level-required", "Name the thinking level.");
        if (req.PinMode is not ("preference" or "hard")) return Refuse("invalid-pin-mode", "pinMode must be preference or hard.");
        if ((req.Steps is { Count: > 0 }) == !string.IsNullOrWhiteSpace(req.Pattern))
            return Refuse("steps-required", "Name the steps as a list or as one pattern, not both.");
        if (req.Reason is { Length: > MaxReasonChars }) return Refuse("reason-too-long", $"A reason holds at most {MaxReasonChars} characters.");
        if (req.PipelineTypes?.FirstOrDefault(type => !AgentStudio.Shared.PipelineTypes.IsValid(type)) is { } unknown)
            return Refuse("unknown-pipeline-type", $"Unknown pipeline type '{unknown}'. Use {string.Join(", ", AgentStudio.Shared.PipelineTypes.All)}.");
        return null;
    }

    /// <summary>The (pipeline type, step id) pairs a request names, or a refusal.</summary>
    internal static (IReadOnlyList<(string Type, string Step)> Steps, IResult? Refusal) ResolveSteps(StepRouteSetRequest req)
    {
        IReadOnlyList<string> requested = req.PipelineTypes is { Count: > 0 } ? req.PipelineTypes : [AgentStudio.Shared.PipelineTypes.Task];
        var types = requested.Select(AgentStudio.Shared.PipelineTypes.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Regex? pattern = null;
        if (!string.IsNullOrWhiteSpace(req.Pattern))
        {
            try { pattern = new Regex(req.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout); }
            catch (ArgumentException) { return ([], Refuse("invalid-step-pattern", $"'{req.Pattern}' is not a valid regular expression.")); }
        }
        var steps = new List<(string Type, string Step)>();
        foreach (var type in types)
        {
            if (pattern is not null)
            {
                try
                {
                    steps.AddRange(Routable(type).Where(step => pattern.IsMatch(step.Id)).Select(step => (type, step.Id)));
                }
                catch (RegexMatchTimeoutException)
                {
                    return ([], Refuse("invalid-step-pattern", $"'{req.Pattern}' takes too long to match."));
                }
                continue;
            }
            foreach (var name in req.Steps!)
            {
                var id = ProjectSettingsEndpoints.ResolveKnownPipelineStepId(name, type);
                if (id is null) return ([], Refuse("unknown-step", $"Unknown pipeline step '{name}' in pipeline type {type}."));
                if (!Routable(type).Any(step => step.Id == id))
                    return ([], Refuse("step-runs-no-model", $"{id} runs no model of its own; its route cannot be set."));
                steps.Add((type, id));
            }
        }
        steps = steps.Distinct().ToList();
        if (steps.Count == 0)
            return ([], Refuse("no-matching-step", $"No step that runs a model matches '{req.Pattern}' in {string.Join(", ", types)}."));
        return (steps, null);
    }

    /// <summary>The steps of a pipeline type whose model the project can route.</summary>
    internal static IEnumerable<PipelineStep> Routable(string type)
        => ProjectSettingsEndpoints.KnownPipelineSteps(type)
            .Where(step => PipelineStepModelDefaults.UsesModel(step) && !PipelineStepConfigResolver.IsRepositoryOwnedAnalysisStep(step.Id))
            .DistinctBy(step => step.Id, StringComparer.OrdinalIgnoreCase);

    private static bool IsAspect(string type, string stepId)
        => ProjectSettingsEndpoints.KnownPipelineSteps(type).Any(step => step.Id == stepId && step.Kind == StepKind.Aspect);

    private static object StepLine(string type, string stepId, PipelineStepSetting? before, ScopedRoute route) => new
    {
        pipelineType = type, stepId,
        before = RouteOf(before),
        after = new { cliType = route.Cli, model = route.Model, thinkingLevel = route.Thinking, pinMode = route.Pin },
    };

    private static object RouteOf(PipelineStepSetting? setting) => new
    {
        cliType = setting?.CliType, model = setting?.Model, thinkingLevel = setting?.ThinkingLevel,
        pinMode = setting?.PinMode ?? "preference",
    };

    private static bool Known(TaskScannerService scanner, string projectName)
        => scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));

    private static IResult UnknownProject(string projectName)
        => Results.NotFound(new { error = "unknown-project", message = $"Unknown project '{projectName}'." });

    private static IResult Refuse(string error, string message) => Results.BadRequest(new { error, message });
}
