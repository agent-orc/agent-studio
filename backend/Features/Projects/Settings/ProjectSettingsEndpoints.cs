using AgentStudio.TaskServer.Contracts;
using ReviewSubjectDto = AgentStudio.Shared.ReviewSubjectDto;

namespace AgentStudio.Projects;

using System.Net.Http.Json;
using AgentStudio.Git;
using AgentStudio.Host;
using AgentStudio.Management;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Registry;
using AgentStudio.Security;
using SetStatusCommandIntervalRequest = AgentStudio.TaskServer.Contracts.SetStatusCommandIntervalRequest;
using StatusCommandInterval = AgentStudio.TaskServer.Contracts.StatusCommandInterval;
using AgentStudio.Projects;
using ProjectCommandSet = AgentStudio.TaskServer.Contracts.ProjectCommandSet;
using ProjectExecutionStagePolicy = AgentStudio.TaskServer.Contracts.ProjectExecutionStagePolicy;
using ProjectDefinitionIssue = AgentStudio.TaskServer.Contracts.ProjectDefinitionIssue;
using ProjectDefinitionReader = AgentStudio.TaskServer.Contracts.ProjectDefinitionReader;
using ProjectPreparationManifest = AgentStudio.TaskServer.Contracts.ProjectPreparationManifest;
using ProjectPreparationPaths = AgentStudio.TaskServer.Contracts.ProjectPreparationPaths;

public sealed record RunAnywayOverlapRequest(string Fact);

public sealed record SetAcceptanceRailRequest(bool? Enabled, int? DailyCap);

public sealed record SetProjectCodingEmergencyLimitRequest(int? Seconds);


/// <summary>
/// Body for <c>PUT /api/projects/{name}/intake</c>. Enables or disables the
/// orchestrator-intake gate. See <see cref="ProjectSettings.IntakeEnabled"/>.
/// </summary>
public record SetIntakeEnabledRequest
{
    public bool Enabled { get; init; }
}

/// <summary>
/// Body for <c>POST /api/tasks/{jobId}/intake</c>. Optional explicit watch
/// path so a job id that exists in multiple workspaces resolves to the
/// caller's project.
/// </summary>
public record IntakeRunRequestBody
{
    public string WatchPath { get; init; } = "";
}

/// <summary>
/// Body for <c>PUT /api/projects/{name}/pipeline-step-order</c>. Stores the
/// project-specific order of configurable pre/post pipeline steps.
/// </summary>
public record SetPipelineStepOrderRequest
{
    public string PipelineType { get; init; } = PipelineTypes.Task;
    public List<string> StepIds { get; init; } = [];
}

/// <summary>
/// Body for the repository visibility (AGT-3077): <c>public</c> or
/// <c>private</c>. Null clears the override and resolves to public.
/// </summary>
public record SetRepositoryVisibilityRequest
{
    public string? Visibility { get; init; }
}

public record SetReviewRoundBudgetsRequest
{
    public int MaxDeliveredReviewRounds { get; init; } = 4;
    public int MaxAutoReissueAttempts { get; init; } = 2;
}

/// <summary>
/// Body for the integration-gate review-reuse setting (AGT-2839). A null
/// <see cref="Enabled"/> clears the project override and falls back to the safe
/// default: on where Remote Review runs, off where it does not.
/// </summary>
public record SetIntegrationGateReviewReuseRequest
{
    public bool? Enabled { get; init; }
}

public record SetReviewFollowUpRequest
{
    public int MaxConcernRounds { get; init; } = 1;
    public bool ScopedReviewAfterFinding { get; init; } = true;
    public int ScopedReviewMaximumDeltaFiles { get; init; } = 20;
}

public record SetRequireDifferentReviewHostRequest
{
    public bool Required { get; init; }
}

/// <summary><c>review.package</c> mode (AGT-3400 S4): <c>off</c> or <c>shadow</c>.</summary>
public sealed record ReviewPackageSettingRequest(string? Mode);

/// <summary>
/// Body of <c>PUT /api/projects/{name}/testing</c> (AGT-3965). Only
/// <see cref="Strategy"/> is written; <see cref="PerCard"/> and
/// <see cref="Mode"/> are named so a client of the former switches gets a clear
/// refusal instead of a silent no-op.
/// </summary>
public sealed record TestingStrategyRequest(string? Strategy, string? PerCard = null, string? Mode = null);
public sealed record ModelSelectionOverrideRequest(string? PipelineType, ModelSelectionOverride? Override);

/// <summary>AGT-W57 cause breaker parameters for one project.</summary>
public record SetCauseBreakerRequest
{
    public bool Enabled { get; init; } = true;
    public int AttemptThreshold { get; init; } = AgentStudio.Runner.CauseBreakerPolicy.DefaultAttemptThreshold;
    public int CardThreshold { get; init; } = AgentStudio.Runner.CauseBreakerPolicy.DefaultCardThreshold;
    public int WindowHours { get; init; } = AgentStudio.Runner.CauseBreakerPolicy.DefaultWindowHours;
}

/// <summary>
/// Per-project preferences under <c>/api/projects</c>, including read-all
/// for the header bar plus the per-project auto-commit toggle.
/// </summary>
public static class ProjectSettingsEndpoints
{
    /// <summary>The sort strategy of every lane, defaults filled in.</summary>
    private static Dictionary<string, string> ResolvedLaneSort(ProjectSettings settings)
        => TaskStates.All.ToDictionary(
            lane => lane, lane => LaneSortStrategies.Resolve(settings, lane), StringComparer.OrdinalIgnoreCase);

    public static void MapProjectSettingsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/projects/{projectName}/acceptance-rail", (HttpContext context, string projectName,
            ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var project = scanner.GetWatchPaths().FirstOrDefault(path =>
                string.Equals(path.Name, projectName, StringComparison.OrdinalIgnoreCase));
            return project is null ? Results.NotFound() : Results.Ok(AcceptanceRailView(context, project.Name, settings));
        }).RequirePermission(IamPermissions.ProjectRead);
        app.MapPut("/api/projects/{projectName}/acceptance-rail", (HttpContext context, string projectName,
            SetAcceptanceRailRequest request, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            if (!CanEditAcceptanceRail(context, projectName)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (request.Enabled is not { } enabled || request.DailyCap is not > 0)
                return Results.BadRequest(new { error = "An enabled value and positive daily cap are required." });
            var project = scanner.GetWatchPaths().FirstOrDefault(path =>
                string.Equals(path.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null) return Results.NotFound();
            settings.SetAcceptanceRail(project.Name, enabled, request.DailyCap.Value);
            return Results.Ok(AcceptanceRailView(context, project.Name, settings));
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        app.MapReviewCapabilityBlockerRoutes();

        app.MapPost("/api/projects/{projectName}/execution-readiness-probe", async Task<IResult> (
            string projectName, ProjectExecutionProbeRequest request,
            ProjectSettingsService settings, TaskScannerService scanner, ProjectRegistry projects,
            ClientIdentityStore clients, AgentStudio.Review.V1ReviewExecutorRegistry hosts,
            IConfiguration configuration, IHttpClientFactory httpClients, CancellationToken ct) =>
        {
            var entry = scanner.GetWatchPaths().FirstOrDefault(item =>
                string.Equals(item.Name, projectName, StringComparison.OrdinalIgnoreCase));
            var project = projects.FindByIdOrDisplayName(projectName);
            if (entry is null || project is null) return Results.NotFound(new { error = "Project not found." });
            var projectSettings = settings.Get(projectName);
            if (!ProjectExecutionPolicy.IsAssignedRemote(projectSettings, request.HostId, request.HostId))
                return Results.BadRequest(new { error = "Host is not assigned to this project." });

            var repository = RemoteProjectRepositoryResolver.Resolve(project, projectSettings.IntegrationBranch);
            var preflight = clients.FindRunnerProjectPreflight(request.HostId, project.Id);
            if (repository is null || preflight is null ||
                !string.Equals(preflight.RegistrationFingerprint,
                    AgentStudio.Tasks.ProjectDeliveryPreflightFingerprint.Create(repository), StringComparison.Ordinal))
                preflight = null;

            var root = string.IsNullOrWhiteSpace(entry.RepositoryPath) ? entry.RootPath : entry.RepositoryPath;
            var definition = Directory.Exists(root) ? ProjectDefinitionReader.ReadWorkspace(root).Definition : null;
            IReadOnlyList<AgentStudio.TaskServer.Contracts.RunnerCapabilitySnapshotDto> snapshots = hosts.ListCapabilitySnapshots();
            if (TaskServerPlaneProxy.IsConfigured(configuration))
            {
                try
                {
                    snapshots = await httpClients.CreateClient(TaskServerPlaneProxy.ClientName)
                        .GetFromJsonAsync<AgentStudio.TaskServer.Contracts.RunnerCapabilitySnapshotDto[]>(
                            "/api/v1/management/remote-hosts", ct) ?? [];
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    SilentCatch.Warn(ex, "Project execution readiness host snapshot unavailable");
                    snapshots = [];
                }
            }
            var host = snapshots.FirstOrDefault(item =>
                string.Equals(item.RunnerId, request.HostId, StringComparison.OrdinalIgnoreCase));
            return Results.Ok(ProjectExecutionReadinessProbe.Evaluate(
                repository?.DefaultBranch ?? projectSettings.IntegrationBranch,
                definition?.Stack ?? [], preflight, host?.Capabilities ?? [], host?.Status));
        }).RequirePermission(IamPermissions.ProjectRead);

        app.MapGet("/api/projects/{projectName}/chat-metadata", (
            string projectName, ProjectSettingsService settings, TaskScannerService scanner,
            ProjectRegistry projects, WorkspaceSettingsService workspaceSettings) =>
        {
            if (!scanner.GetWatchPaths().Any(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var project = projects.FindByIdOrDisplayName(projectName);
            var workspaceDefault = workspaceSettings.Get(project?.WorkspaceId).ChatMetadataEnabled ?? true;
            return Results.Ok(new {
                chatMetadataEnabled = settings.Get(projectName).ChatMetadataEnabled ?? workspaceDefault,
                projectOverride = settings.Get(projectName).ChatMetadataEnabled,
                workspaceDefault,
            });
        });
        app.MapPut("/api/projects/{projectName}/chat-metadata", (
            string projectName, SetChatMetadataEnabledRequest request,
            ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            settings.SetChatMetadataEnabled(projectName, request.Enabled);
            return Results.Ok(new { chatMetadataEnabled = settings.Get(projectName).ChatMetadataEnabled });
        });
        app.MapGet("/api/projects/{projectName}/execution", (
            string projectName,
            ProjectSettingsService settings,
            TaskScannerService scanner,
            ProjectRegistry registry,
            GitService git) =>
        {
            var project = scanner.GetWatchPaths().FirstOrDefault(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var target = ProjectCheckoutEndpoints.Resolve(projectName, scanner, registry, settings, git);
            var repositoryPath = target?.Path;
            if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
                return Results.Ok(new
                {
                    repositoryDefinition = (string?)null,
                    definitionSha256 = (string?)null,
                    valid = false,
                    issues = new[] { new ProjectDefinitionIssue(ProjectPreparationPaths.Definition, "repository-unavailable", "Project repository path is unavailable.") },
                    preparationWarnings = Array.Empty<object>(),
                    lastManifest = (ProjectPreparationManifest?)null,
                    @override = settings.Get(projectName).ExecutionDefinitionOverride,
                    source = "integration-branch",
                    branch = target?.Branch,
                });
            var branch = target!.Value.Branch;
            var (tip, definition, read) = ReadExecutionDefinitionAtBranchTip(git, repositoryPath, branch);
            var manifestPath = BuildTestGateRunner.PreparationManifestPath(repositoryPath);
            ProjectPreparationManifest? manifest = null;
            try
            {
                if (File.Exists(manifestPath))
                {
                    var manifestJson = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
                    manifestJson.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
                    manifest = System.Text.Json.JsonSerializer.Deserialize<ProjectPreparationManifest>(
                        File.ReadAllText(manifestPath), manifestJson);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                SilentCatch.Note(ex, "ProjectSettingsEndpoints: last preparation manifest");
            }
            var preparationWarnings = (manifest?.Caches ?? [])
                .Where(cache => cache.UnusedRunCount >= AgentStudio.TaskServer.Contracts.ProjectPreparationExecutor.UnusedCacheWarningThreshold)
                .Select(cache =>
                {
                    var variable = CacheVariable(cache.Block);
                    var redirected = PrepareScriptRedirects(repositoryPath, variable);
                    return new
                    {
                        code = "cache-block-unused",
                        block = cache.Block,
                        consecutiveRuns = cache.UnusedRunCount,
                        message = $"The {cache.Block} block of {projectName} is bound but unused for "
                                  + $"{cache.UnusedRunCount} consecutive preparations; the prepare script "
                                  + (redirected
                                      ? $"redirects or unsets {variable}."
                                      : $"does not populate {variable}. Check whether it redirects the cache folder."),
                    };
                })
                .ToArray();
            return Results.Ok(new
            {
                repositoryDefinition = definition,
                definitionSha256 = read.DefinitionSha256,
                valid = read.IsValid,
                issues = read.Issues,
                preparationWarnings,
                lastManifest = manifest,
                @override = settings.Get(projectName).ExecutionDefinitionOverride,
                source = "integration-branch",
                branch,
                commitSha = tip,
            });
        });

        app.MapPut("/api/projects/{projectName}/execution/override", (
            string projectName,
            SetExecutionDefinitionOverrideRequest request,
            ProjectSettingsService settings,
            TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry =>
                    string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            try
            {
                return Results.Ok(settings.SetExecutionDefinitionOverride(
                    projectName,
                    request.Definition,
                    request.Justification));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapDelete("/api/projects/{projectName}/execution/override", (
            string projectName,
            ProjectSettingsService settings,
            TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry =>
                    string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            settings.ClearExecutionDefinitionOverride(projectName);
            return Results.Ok(new { cleared = true });
        });

        app.MapGet("/api/projects/{projectName}/execution/proposal-preview", (
            string projectName,
            ProjectDefinitionProposalService proposals) =>
        {
            var preview = proposals.Preview(projectName);
            return preview is null
                ? Results.NotFound(new { error = "A repository checkout is required to preview the definition." })
                : Results.Ok(new
                {
                    preview.Definition,
                    preview.PrepareScript,
                    preview.DetectedStacks,
                    preview.Reasoning,
                    reviewCommands = ProjectDefinitionReader.Parse(preview.Definition).Definition?.Commands,
                });
        });

        app.MapPost("/api/projects/{projectName}/execution/proposal", (
            string projectName,
            ProjectDefinitionProposalService proposals) =>
        {
            var taskId = proposals.CreateCard(projectName, force: true);
            return taskId is null
                ? Results.Conflict(new { error = "A repository checkout is required to generate the proposal." })
                : Results.Ok(new { taskId });
        });

        // Per-project preferences (auto-commit on/off today). Read-all returns a
        // flat map keyed by project name so the header can render every toggle
        // in one shot without N round-trips.
        // Onboarding needs this before a first project exists, so it cannot
        // infer local admission from a row in the per-project settings map.
        app.MapGet("/api/projects/execution-capability", (TaskRunnerService runner) =>
            Results.Ok(new { localCodingAdmitted = runner.AllowsLocalCoding }));

        // project=<name or id> answers only that project's entry, and view=board
        // only what the board reads of each project (AGT-5641).
        app.MapGet("/api/projects/settings", (
            string? project,
            string? view,
            HttpContext context,
            ProjectSettingsService settings,
            ProjectRegistry projects,
            OrchestratorDefaultsProvider defaults,
            IConfiguration configuration,
            TaskRunnerService runner) =>
        {
            if (view is not (null or "" or "board"))
                return Results.BadRequest(new { error = "Unknown settings view." });
            var all = settings.GetAll().AsEnumerable();
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
                all = all.Where(kv => ProjectAccessAuthorization.Allows(human.User, kv.Key, projects));
            if (!string.IsNullOrWhiteSpace(project))
            {
                var name = projects.FindByIdOrDisplayName(project)?.DisplayName ?? project;
                all = all.Where(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase));
            }
            if (view == "board")
                return Results.Ok(all.ToDictionary(
                    kv => kv.Key,
                    kv => new
                    {
                        pickupMode = ProjectExecutionPolicy.ResolvePickupMode(kv.Value),
                        laneSortStrategies = ResolvedLaneSort(kv.Value),
                    },
                    StringComparer.OrdinalIgnoreCase));
            var projected = all.ToDictionary(
                kv => kv.Key,
                kv => new
                {
                    autoCommit = kv.Value.AutoCommit,
                    autoTag = kv.Value.AutoTag,
                    batchGate = kv.Value.BatchGate,
                    stackedIntegrationQueue = kv.Value.StackedIntegrationQueue ?? new StackedIntegrationQueueSettings(),
                    crashRecoveryEnabled = kv.Value.CrashRecoveryEnabled,
                    autoPushStrategy = AutoPushStrategies.Normalize(kv.Value.AutoPushStrategy),
                    runnerMode = kv.Value.RunnerMode,
                    pickupMode = ProjectExecutionPolicy.ResolvePickupMode(kv.Value),
                    executionLocation = ProjectExecutionPolicy.ResolveExecutionLocation(kv.Value),
                    localCodingAdmitted = runner.AllowsLocalCoding,
                    executionRunner = kv.Value.ExecutionRunner,
                    remoteExecutionEnabled = kv.Value.RemoteExecutionEnabled,
                    orchestratorModel = kv.Value.OrchestratorModel,
                    statusCommandIntervalSeconds = kv.Value.StatusCommandIntervalSeconds ?? StatusCommandInterval.DefaultSeconds,
                    commitCoAuthor = AgentStudio.TaskServer.Contracts.CommitCoAuthor.Normalize(kv.Value.CommitCoAuthor),
                    codingEmergencyLimitSeconds = kv.Value.CodingEmergencyLimitSeconds,
                    effectiveCodingEmergencyLimitSeconds = defaults.ResolveCodingEmergencyLimit(kv.Key).Seconds,
                    codingEmergencyLimitSource = defaults.ResolveCodingEmergencyLimit(kv.Key).Source,
                    chatMetadataEnabled = kv.Value.ChatMetadataEnabled,
                    orchestratorThinkingLevel = kv.Value.OrchestratorThinkingLevel,
                    intakeEnabled = kv.Value.IntakeEnabled,
                    autonomyLevel = kv.Value.AutonomyLevel,
                    waitOnQuotaEnabled = kv.Value.WaitOnQuotaEnabled,
                    waitOnQuotaThresholdMinutes = kv.Value.WaitOnQuotaThresholdMinutes,
                    // ADR-0052: parallel-execution knobs. maxParallelism == 1
                    // means the runner stays sequential; the branch/strategy
                    // pair only matters once it is raised above 1.
                    maxParallelism = kv.Value.MaxParallelism < 1 ? 1 : kv.Value.MaxParallelism,
                    integrationBranch = kv.Value.IntegrationBranch,
                    // AGT-3580: the readiness remedy opens this setting, so the page has to show it.
                    repositoryVisibility = kv.Value.RepositoryVisibility,
                    integrationStrategy = IntegrationStrategies.Normalize(kv.Value.IntegrationStrategy),
                    // AGT-2839: raw override (null = inherit) plus the resolved
                    // value the merge gate actually applies.
                    integrationGateReviewReuse = kv.Value.IntegrationGateReviewReuse,
                    integrationGateReviewReuseEffective = IntegrationGateReusePolicy.IsEnabled(kv.Value),
                    maxReviewConcernRounds = kv.Value.MaxReviewConcernRounds,
                    requireDifferentReviewHost = kv.Value.RequireDifferentReviewHost,
                    maxDeliveredReviewRounds = kv.Value.MaxDeliveredReviewRounds,
                    maxAutoReissueAttempts = kv.Value.MaxAutoReissueAttempts
                        ?? configuration.GetValue("ReviewDecisionOrchestrator:MaxAutoReissueAttempts", 2),
                    scopedReviewAfterFinding = kv.Value.ScopedReviewAfterFinding,
                    scopedReviewMaximumDeltaFiles = kv.Value.ScopedReviewMaximumDeltaFiles,
                    causeBreakerEnabled = kv.Value.CauseBreakerEnabled,
                    causeBreakerAttemptThreshold = kv.Value.CauseBreakerAttemptThreshold,
                    causeBreakerCardThreshold = kv.Value.CauseBreakerCardThreshold,
                    causeBreakerWindowHours = kv.Value.CauseBreakerWindowHours,
                    // Slice P (ASS-1663): per-project build profile + onboarding
                    // status. Null when the project never declared one (legacy
                    // "no gate" behaviour). pickupAllowed mirrors the runner's
                    // BuildProfileGate so the UI can show why a declared-but-
                    // unvalidated project is not being picked up.
                    buildProfile = kv.Value.BuildProfile,
                    buildProfilePickupAllowed = BuildProfileGate.AllowsAutoPickup(kv.Value.BuildProfile),
                    // F35: resolved per-lane strategy map (defaults filled in).
                    // The board uses this for the lane-header icon + the
                    // drag-disabled hint without a per-project round-trip.
                    laneSortStrategies = ResolvedLaneSort(kv.Value),
                    // Per-step pipeline overrides (enabled / mode / model).
                    // Only the steps the operator has touched appear here;
                    // an absent step is on its built-in default.
                    pipelineSteps = PipelineTypeSettings.ForType(kv.Value, PipelineTypes.Task)?.PipelineSteps
                        ?? new Dictionary<string, PipelineStepSetting>(),
                    testExecution = kv.Value.TestExecution,
                    // AGT-3965: the strategy is the switch; perCard and mode
                    // are derived and stay readable for one release.
                    testingStrategy = TestingStrategies.Resolve(kv.Value),
                    testingPerCard = PerCardTestModes.Resolve(kv.Value),
                    testingMode = IntegrationTestModes.Resolve(kv.Value),
                    reviewPackage = ReviewPackageSetting.Resolve(kv.Value),
                    pipelineStepOrder = PipelineTypeSettings.ForType(kv.Value, PipelineTypes.Task)?.PipelineStepOrder
                        ?? Array.Empty<string>(),
                    pipelineStepsByType = kv.Value.PipelineStepsByType
                        ?? new Dictionary<string, Dictionary<string, PipelineStepSetting>>(),
                    modelSelectionOverrides = kv.Value.ModelSelectionOverrides
                        ?? new Dictionary<string, ModelSelectionOverride>(),
                    pipelineStepOrderByType = kv.Value.PipelineStepOrderByType
                        ?? new Dictionary<string, IReadOnlyList<string>>(),
                    // Resolved per-CLI permission mode + source for all four CLIs
                    // (project override → detected global config → YOLO default).
                    // The project-settings UI uses this to render the effective
                    // mode without a per-CLI round-trip.
                    cliModes = CliTypes.All.ToDictionary(
                        cli => cli,
                        cli =>
                        {
                            var r = settings.ResolveCliMode(kv.Key, cli);
                            return new { mode = r.Mode, source = r.Source, args = r.Args };
                        },
                        StringComparer.OrdinalIgnoreCase),
                    // Resolved per-CLI context mode + source + clean-support for
                    // all four CLIs (project override → CLEAN default). T1b /
                    // ASS-1742: the settings UI renders the effective mode and
                    // greys clean out for shared-only CLIs from this without a
                    // per-CLI round-trip.
                    cliContextModes = CliTypes.All.ToDictionary(
                        cli => cli,
                        cli =>
                        {
                            var r = settings.ResolveContextMode(kv.Key, cli);
                            return new { mode = r.Mode, source = r.Source, supported = r.Supported };
                        },
                        StringComparer.OrdinalIgnoreCase),
                },
                StringComparer.OrdinalIgnoreCase);
            return Results.Ok(projected);
        });

        // The configurable pipeline-step catalogue: the code-defined steps a
        // project can enable/disable, set a model on, or set a gate mode on.
        // The Settings panel reads this to render one control per step
        // without hardcoding the step list on the frontend.
        app.MapGet("/api/projects/pipeline-catalogue", (
            HttpContext context,
            string? projectName,
            string? pipelineType,
            ProjectSettingsService settings,
            TaskScannerService scanner,
            ProjectRegistry projects,
            IConfiguration configuration) =>
        {
            if (!string.IsNullOrWhiteSpace(pipelineType) && !PipelineTypes.IsValid(pipelineType))
                return Results.BadRequest(new { error = $"Unknown pipeline type '{pipelineType}'" });
            var type = PipelineTypes.Normalize(pipelineType);
            ProjectSettings? projectSettings = null;
            WatchPathEntry? project = null;
            var repositoryPath = "";
            if (!string.IsNullOrWhiteSpace(projectName))
            {
                project = scanner.GetWatchPaths().FirstOrDefault(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
                if (project is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
                if (!ProjectAccessAuthorization.AllowsTasks(context, [project.Name], IamPermissions.ProjectRead, projects))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                projectSettings = PipelineTypeSettings.ForType(settings.Get(projectName.Trim()), type);
                repositoryPath = string.IsNullOrWhiteSpace(project.RepositoryPath) ? project.RootPath : project.RepositoryPath;
            }
            var detectedStacks = ProjectStackDetector.Detect(repositoryPath);

            var pipeline = PipelineCatalogue.ForType(type);
            var cataloguePipelines = type == PipelineTypes.Planning
                ? new[] { pipeline }
                : PipelineCatalogue.All.Where(candidate =>
                    !string.Equals(candidate.Id, PipelineCatalogue.ReadOnlyPipelineId, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(candidate.Id, PipelineCatalogue.ConceptPipelineId, StringComparison.OrdinalIgnoreCase));
            var catalogueSteps = cataloguePipelines
                .SelectMany(p => p.Pre.Select(s => (Step: s, Phase: "pre", PipelineId: p.Id))
                    .Concat(p.Core.Select(s => (Step: s, Phase: "core", PipelineId: p.Id)))
                    .Concat(p.Post.Select(s => (Step: s, Phase: PhaseForPostStep(s), PipelineId: p.Id))))
                .Append((Step: PipelineCatalogue.RemoteConceptFitStep,
                    Phase: "aspect", PipelineId: PipelineCatalogue.ConceptPipelineId))
                .Append((Step: PipelineCatalogue.CodeQualityVerifierStep,
                    Phase: "aspect", PipelineId: PipelineCatalogue.StandardPipelineId))
                .Where(item => type != PipelineTypes.Planning
                    || (item.Step.Id != PipelineCatalogue.RemoteConceptFitStepId
                        && item.Step.Id != PipelineCatalogue.CodeQualityVerifierStep.Id))
                .GroupBy(x => x.Step.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            var steps = catalogueSteps
                .Select(x => ProjectPipelineStepDto(x.Step, x.Phase, x.PipelineId))
                .ToList();

            static string PhaseForPostStep(PipelineStep step)
            {
                if (step.Kind == StepKind.Aspect) return "aspect";
                if (step.Kind == StepKind.Tool) return "tool";
                if (step.Kind == StepKind.Analysis) return "analysis";
                if (step.Kind == StepKind.Drift) return "drift";
                if (string.Equals(step.Id, PipelineCatalogue.OrchestratorDecisionStepId, StringComparison.OrdinalIgnoreCase))
                    return "decision";
                return "post";
            }

            object ProjectPipelineStepDto(PipelineStep s, string phase, string? pipelineId = null)
            {
                var configured = PipelineStepConfigResolver.Lookup(projectSettings, s.Id);
                var resolved = PipelineStepModelDefaults.UsesModel(s)
                    ? PipelineStepModelDefaults.ResolveRoute(projectSettings, s, configuration)
                    : default;
                var cliType = resolved.Route.CliType ?? configured?.CliType ?? s.CliType;
                var thinkingSource = resolved.Route.ThinkingLevel is null ? null
                    : PipelineStepConfigResolver.ResolveThinkingLevelWithSource(
                        projectSettings, s, cliType, resolved.Route.Model,
                        PipelineStepModelDefaults.RuntimeDefaultThinkingLevelFor(s, projectSettings)).Source;
                var execution = PipelineStepExecutionResolver.Resolve(s, repositoryPath, projectSettings);
                return new
                {
                    id = s.Id,
                    pipelineId,
                    displayName = s.DisplayName,
                    kind = s.Kind.ToString(),
                    appliesTo = s.AppliesTo,
                    applicable = ProjectStackDetector.Applies(s.AppliesTo, detectedStacks),
                    effectiveExecution = execution,
                    phase,
                    runMode = s.RunMode.ToString(),
                    dependsOn = s.DependsOn,
                    idempotent = s.Idempotent,
                    stub = s.Stub,
                    deferred = s.Deferred,
                    model = s.Model,
                    resolvedModel = resolved.Route.Model,
                    modelSource = resolved.Source,
                    overridesWorkspace = configured is { Model: not null } or { CliType: not null } or { ThinkingLevel: not null }
                        || ProjectSettingsService.HasModelSelectionOverride(projectSettings, type, s.Id),
                    resolvedThinkingLevel = resolved.Route.ThinkingLevel,
                    thinkingLevelSource = thinkingSource,
                    // The core agent run cannot be disabled or model-overridden
                    // here (it uses the task's own CLI + model). Only steps that
                    // the runtime actually resolves through PipelineStepConfigResolver
                    // expose the shared CLI/model/thinking controls.
                    usesModel = PipelineStepModelDefaults.UsesModel(s),
                    supportsEconomyModel = s.Kind == StepKind.Aspect && s.Id != PipelineCatalogue.CodeQualityVerifierStep.Id,
                    // The Result summary renders its runtime prompt with typed
                    // evidence slots, so a free-text override would drop them.
                    usesPrompt = PipelineStepModelDefaults.UsesModel(s)
                        && s.Id != PipelineCatalogue.CodeQualityVerifierStep.Id
                        && !string.Equals(s.Id, PipelineCatalogue.SummaryAssessmentStepId, StringComparison.OrdinalIgnoreCase),
                    supportsMode = s.Kind is StepKind.Tool or StepKind.Orchestrator,
                    cliType,
                    framework = s.Framework ?? s.AppliesTo,
                    promptTemplate = s.PromptTemplate,
                    // The loop guard is a safety net that always runs (the
                    // StuckLoopGuard circuit-breaker fires regardless of this row);
                    // the pipeline step only mirrors its state, so it is not an
                    // opt-out toggle - making it disable-able would let a project
                    // hide a loop the breaker still acts on.
                    canDisable = PipelineStepConfigResolver.CanDisable(s),
                    // The Settings UI uses the catalogue default to render the toggle's
                    // initial state when the project has no explicit override.
                    defaultEnabled = s.DefaultEnabled,
                    supportsCondition = s.Kind is not (StepKind.Core or StepKind.Analysis),
                    supportsMaxIterations = string.Equals(s.Id, PipelineCatalogue.UiPipelineRoutingStepId, StringComparison.OrdinalIgnoreCase),
                    defaultMaxIterations = string.Equals(s.Id, PipelineCatalogue.UiPipelineRoutingStepId, StringComparison.OrdinalIgnoreCase)
                        ? UiIterationGate.DefaultMaxIterations
                        : (int?)null,
                };
            }

            // The abort-triggered review step lives off the linear AllSteps list
            // (it only fires after a non-clean run end) but is configurable
            // through the same per-project override mechanism.
            var abort = PipelineCatalogue.AbortReviewStep;
            steps.Add(ProjectPipelineStepDto(abort, "abort"));

            return Results.Ok(new { pipelineId = pipeline.Id, pipelineType = type, detectedStacks, steps });
        }).WithMetadata(new StandaloneReviewRoute());

        app.MapPost("/api/projects/{projectName}/pipeline-steps/{stepId}/probe", async (
            string projectName,
            string stepId,
            TaskScannerService scanner,
            PipelineStepProbeService probes,
            HttpContext context) =>
        {
            var project = scanner.GetWatchPaths().FirstOrDefault(e =>
                string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var step = PipelineCatalogue.FindStep(stepId);
            if (step is null) return Results.NotFound(new { error = $"Unknown pipeline step '{stepId}'" });
            var repositoryPath = string.IsNullOrWhiteSpace(project.RepositoryPath)
                ? project.RootPath
                : project.RepositoryPath;
            if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
                return Results.BadRequest(new { error = "Project repository path is unavailable." });

            var result = await probes.RunAsync(projectName, repositoryPath, step, context.RequestAborted);
            return Results.Ok(result);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        app.MapPut("/api/projects/{projectName}/model-selection-overrides/{consumer}",
            (string projectName, string consumer, ModelSelectionOverrideRequest request,
                ProjectSettingsService settings, TaskScannerService scanner,
                AgentStudio.Cli.ModelSelectionPolicyStore policy) =>
        {
            if (!scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (!policy.Get().Consumers.ContainsKey(consumer))
                return Results.BadRequest(new { error = "Unknown consumer class." });
            if (request.PipelineType is not null && !PipelineTypes.IsValid(request.PipelineType))
                return Results.BadRequest(new { error = "Unknown pipeline type." });
            if (request.Override is { PinMode: not ("preference" or "hard") })
                return Results.BadRequest(new { error = "pinMode must be preference or hard." });
            var updated = settings.SetModelSelectionOverride(projectName, consumer, request.Override,
                request.PipelineType is null ? null : PipelineTypes.Normalize(request.PipelineType));
            return Results.Ok(new { projectName, modelSelectionOverrides = updated.ModelSelectionOverrides });
        });

        // Per-project pipeline-step override. Sets enabled / mode / model for
        // one step; an all-null body clears the override (revert to default).
        app.MapPut("/api/projects/{projectName}/pipeline-step", async (
            string projectName,
            SetPipelineStepRequest req,
            ProjectSettingsService settings,
            TaskScannerService scanner,
            RuntimePromptService prompts,
            ProjectRegistry projects,
            GitService git,
            RemoteReviewPlanBuilder remoteReviewPlans,
            ReviewAttemptTaskLifecycleService reviewLifecycle,
            ReviewCapabilityBlockerService blockers,
            IConfiguration configuration, CancellationToken ct) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            if (string.IsNullOrWhiteSpace(req.StepId))
                return Results.BadRequest(new { error = "stepId is required" });
            if (!PipelineTypes.IsValid(req.PipelineType))
                return Results.BadRequest(new { error = $"Unknown pipeline type '{req.PipelineType}'" });
            if (req.PinMode is not ("preference" or "hard"))
                return Results.BadRequest(new { error = "pinMode must be preference or hard." });
            var pipelineType = PipelineTypes.Normalize(req.PipelineType);

            // Reject step ids the catalogue does not know so a typo fails loud
            // instead of writing dead config that never reaches a real step. The
            // abort-review step lives off the linear AllSteps list but is a valid
            // configurable target, so accept it explicitly.
            var stepId = ResolveKnownPipelineStepId(req.StepId, pipelineType);
            if (stepId is null)
                return Results.BadRequest(new { error = $"Unknown pipeline step '{req.StepId}'" });
            if (PipelineStepConfigResolver.IsRepositoryOwnedAnalysisStep(stepId))
                return Results.BadRequest(new
                {
                    error = $"Analysis step '{req.StepId}' is configured only by .quality/agent-studio.json in the project repository.",
                });

            if (!string.IsNullOrWhiteSpace(req.Mode) && PostStepConfigResolver.ParseMode(req.Mode) is null)
                return Results.BadRequest(new { error = $"Unsupported mode '{req.Mode}' (expected off / warn / fail)" });

            if (req.MaxIterations is < UiIterationGate.MinimumIterations or > UiIterationGate.MaximumIterations)
                return Results.BadRequest(new { error = $"maxIterations must be between {UiIterationGate.MinimumIterations} and {UiIterationGate.MaximumIterations}" });

            if (req.EnrichmentBlockIds is { Count: > 16 }
                || req.EnrichmentBlockIds?.Any(id => string.IsNullOrWhiteSpace(id)
                    || id.Length > 100 || !IntakeRunner.IsBuiltInConstraintId(id.Trim())) == true
                || (req.EnrichmentBlockIds?.Count > 0
                    && !string.Equals(stepId, PipelineCatalogue.PromptEnrichmentStepId, StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new { error = "enrichmentBlockIds must contain known block ids and is supported only for the prompt-enrichment step (at most 16 ids)" });

            // Validate any run condition: the token must be known and
            // value-bearing tokens need a value. An "always" / blank condition
            // is a no-op and is left to normalize away in the service.
            if (req.Condition is { } condition && !string.IsNullOrWhiteSpace(condition.When))
            {
                var when = PipelineStepConditions.Normalize(condition.When);
                if (when is null)
                    return Results.BadRequest(new { error = $"Unsupported condition '{condition.When}'" });

                if (when != PipelineStepConditions.Always
                    && PipelineStepConditions.RequiresValue(when)
                    && string.IsNullOrWhiteSpace(condition.Value))
                    return Results.BadRequest(new { error = $"Condition '{when}' requires a value" });
            }

            // AGT-3420: a model never belongs to another CLI than the step's
            // own, so the pair is refused here before any plan can seal it.
            if (ReviewAspectModelPolicy.SettingsRefusal(stepId, req.CliType, req.Model) is { } pairRefusal)
                return Results.BadRequest(new { error = pairRefusal });

            var existing = PipelineTypeSettings.ForType(settings.Get(projectName), pipelineType)?.PipelineSteps?
                .GetValueOrDefault(stepId);
            string? modelAcceptanceWarning = null;
            var step = KnownPipelineSteps(pipelineType).First(candidate => candidate.Id == stepId);
            var nonBlockingReviewer = req.NonBlockingReviewer;
            if (nonBlockingReviewer is not null)
            {
                if (pipelineType == PipelineTypes.Planning || step.Kind != StepKind.Aspect
                    || step.Id == PipelineCatalogue.RemoteConceptFitStepId)
                    return Results.BadRequest(new { error = "An additional reviewer is available for delivery review aspects." });
                if (req.ClearNonBlockingReviewer || string.IsNullOrWhiteSpace(nonBlockingReviewer.Model)
                    || nonBlockingReviewer.CliType is not (CliTypes.Claude or CliTypes.Codex))
                    return Results.BadRequest(new { error = "Choose a Claude or Codex model for the non-blocking reviewer." });
                if (ReviewAspectModelPolicy.SettingsRefusal(stepId, nonBlockingReviewer.CliType, nonBlockingReviewer.Model) is { } refusal)
                    return Results.BadRequest(new { error = refusal });

                nonBlockingReviewer = nonBlockingReviewer with
                {
                    Model = nonBlockingReviewer.Model.Trim(),
                    ThinkingLevel = string.IsNullOrWhiteSpace(nonBlockingReviewer.ThinkingLevel)
                        ? null : nonBlockingReviewer.ThinkingLevel.Trim().ToLowerInvariant(),
                };
            }

            var editingAdditionalReviewer = nonBlockingReviewer is not null || req.ClearNonBlockingReviewer;
            var primaryRouteUnchanged = string.Equals(req.CliType?.Trim(), existing?.CliType, StringComparison.OrdinalIgnoreCase)
                && string.Equals(req.Model?.Trim(), existing?.Model, StringComparison.OrdinalIgnoreCase)
                && (req.Enabled ?? true) == (existing?.Enabled ?? true);
            if (req.Enabled != false && (step.Kind == StepKind.Aspect || stepId == PipelineCatalogue.UiVisualVerdictStepId)
                && (!editingAdditionalReviewer || !primaryRouteUnchanged)
                && (!string.IsNullOrWhiteSpace(req.Model) || !string.IsNullOrWhiteSpace(req.CliType)))
            {
                var (fallback, _) = PipelineStepModelDefaults.ResolveRoute(null, step, configuration);
                var provider = req.CliType?.Trim() ?? (string.IsNullOrWhiteSpace(req.Model)
                    ? fallback.CliType : req.Model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) ? "codex" : "claude");
                var model = req.Model?.Trim() ?? (provider == fallback.CliType
                    ? fallback.Model : ReviewAspectModelPolicy.DefaultModelFor(provider));
                var visual = stepId is "aspect-visual-review" or PipelineCatalogue.UiVisualVerdictStepId;
                try
                {
                    var hosts = await blockers.ModelAcceptanceAsync(provider, model, projectName,
                        AgentStudio.TaskServer.Contracts.CapabilityProtocol.ReviewExecutor, visual, ct);
                    var check = AgentStudio.TaskServer.Contracts.HostModelAcceptance.Check(hosts, provider, model);
                    if (check.Error is not null) return Results.BadRequest(new { error = check.Error });
                    modelAcceptanceWarning = check.Warning;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested
                    && ex is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
                {
                    return Results.Json(new { error = "The execution host model probes could not be read. Try saving again." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }

            var normalizedPrompt = string.IsNullOrWhiteSpace(req.Prompt)
                ? null
                : req.Prompt.Trim();
            string? promptBaseDefaultSha = null;
            string? promptBaseDefaultContent = null;
            if (normalizedPrompt is not null)
            {
                var promptUnchanged = string.Equals(
                    existing?.Prompt?.Trim(),
                    normalizedPrompt,
                    StringComparison.Ordinal);
                if (promptUnchanged && existing?.PromptBaseDefaultSha is not null)
                {
                    promptBaseDefaultSha = existing.PromptBaseDefaultSha;
                    promptBaseDefaultContent = existing.PromptBaseDefaultContent;
                }
                else
                {
                    var promptName = PromptPipelineBindings.ForStep(stepId);
                    promptBaseDefaultContent = promptName is null
                        ? null
                        : prompts.TryReadDefault(promptName);
                    promptBaseDefaultSha = promptBaseDefaultContent is null
                        ? null
                        : RuntimePromptService.ContentSha(promptBaseDefaultContent);
                }
            }

            settings.SetPipelineStep(projectName, pipelineType, stepId, new PipelineStepSetting
            {
                Enabled = req.Enabled,
                EconomyModel = req.EconomyModel,
                NonBlockingReviewer = nonBlockingReviewer,
                EnrichmentBlockIds = req.EnrichmentBlockIds,
                MaxIterations = req.MaxIterations,
                Mode = req.Mode,
                CliType = req.CliType,
                Model = req.Model,
                ThinkingLevel = req.ThinkingLevel,
                PinMode = req.PinMode,
                Prompt = normalizedPrompt,
                PromptBaseDefaultSha = promptBaseDefaultSha,
                PromptBaseDefaultContent = promptBaseDefaultContent,
                Condition = req.Condition,
            }, synchronizeModelRoute: true, preserveNonBlockingReviewer: !editingAdditionalReviewer);
            if (!TaskServerPlaneProxy.IsConfigured(configuration))
                ReplanQueuedReviewAttempts(projectName, settings, projects, git, remoteReviewPlans, reviewLifecycle);
            return Results.Ok(new
            {
                stepId,
                pipelineType,
                modelAcceptanceWarning,
                pipelineSteps = PipelineTypeSettings.ForType(settings.Get(projectName), pipelineType)?.PipelineSteps
                    ?? new Dictionary<string, PipelineStepSetting>(),
                pipelineStepsByType = settings.Get(projectName).PipelineStepsByType
                    ?? new Dictionary<string, Dictionary<string, PipelineStepSetting>>(),
                modelSelectionOverrides = settings.Get(projectName).ModelSelectionOverrides,
            });
        }).WithMetadata(new StandaloneReviewRoute());

        // Project-specific pre/post step order. The pipeline remains catalogue-
        // bounded: callers can reorder known step ids, while missing ids append
        // in catalogue order so a newly introduced step is never hidden.
        app.MapPut("/api/projects/{projectName}/pipeline-step-order", (string projectName, SetPipelineStepOrderRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (!PipelineTypes.IsValid(req.PipelineType))
                return Results.BadRequest(new { error = $"Unknown pipeline type '{req.PipelineType}'" });
            var pipelineType = PipelineTypes.Normalize(req.PipelineType);

            var unknown = (req.StepIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id) && !IsKnownPipelineStep(id, pipelineType))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (unknown.Length > 0)
                return Results.BadRequest(new { error = $"Unknown pipeline step '{unknown[0]}'" });

            settings.SetPipelineStepOrder(projectName, pipelineType, req.StepIds);
            return Results.Ok(new
            {
                pipelineType,
                pipelineStepOrder = PipelineTypeSettings.ForType(settings.Get(projectName), pipelineType)?.PipelineStepOrder
                    ?? Array.Empty<string>(),
                pipelineStepOrderByType = settings.Get(projectName).PipelineStepOrderByType
                    ?? new Dictionary<string, IReadOnlyList<string>>(),
            });
        });

        app.MapPut("/api/projects/{projectName}/auto-commit", (string projectName, SetAutoCommitRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            // Reject unknown project names so a typo in the URL fails loud rather than silently
            // adding orphan settings entries that never reach a board column.
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            settings.SetAutoCommit(projectName, req.Enabled);
            return Results.Ok(settings.Get(projectName));
        });

        app.MapPut("/api/projects/{projectName}/crash-recovery", (string projectName, SetCrashRecoveryRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            settings.SetCrashRecoveryEnabled(projectName, req.Enabled);
            return Results.Ok(settings.Get(projectName));
        });

        app.MapPut("/api/projects/{projectName}/integration-gate-review-reuse", (
            string projectName,
            SetIntegrationGateReviewReuseRequest req,
            ProjectSettingsService settings,
            TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            settings.SetIntegrationGateReviewReuse(projectName, req.Enabled);
            var updated = settings.Get(projectName);
            return Results.Ok(new
            {
                integrationGateReviewReuse = updated.IntegrationGateReviewReuse,
                integrationGateReviewReuseEffective = IntegrationGateReusePolicy.IsEnabled(updated),
            });
        });

        app.MapPut("/api/projects/{projectName}/repository-visibility", async (
            string projectName,
            SetRepositoryVisibilityRequest req,
            ProjectSettingsService settings,
            ProjectRepositoryVisibilitySync visibilitySync,
            TaskScannerService scanner,
            ProjectRegistry projects,
            GitService git,
            RemoteReviewPlanBuilder remoteReviewPlans,
            ReviewAttemptTaskLifecycleService reviewLifecycle,
            CancellationToken ct) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var normalized = AgentStudio.TaskServer.Contracts.ReviewRepositoryAccessPolicy
                .NormalizeVisibility(req.Visibility);
            if (req.Visibility is not null && normalized is null)
                return Results.BadRequest(new { error = $"Unsupported repository visibility '{req.Visibility}'" });

            await visibilitySync.SyncAsync(projectName, normalized, ct);
            settings.SetRepositoryVisibility(projectName, normalized);
            // Attempts queued before the flip (WEB-23) must carry the new
            // visibility, or they still reach a host without the credential.
            ReplanQueuedReviewAttempts(projectName, settings, projects, git, remoteReviewPlans, reviewLifecycle);
            return Results.Ok(new { repositoryVisibility = settings.Get(projectName).RepositoryVisibility });
        });

        app.MapPut("/api/projects/{projectName}/auto-push-strategy", (string projectName, SetAutoPushStrategyRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var strategy = req.HasStrategy ? req.Strategy : AutoPushStrategies.AlwaysImmediate;
            if (!AutoPushStrategies.All.Contains(strategy, StringComparer.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"Unsupported auto-push strategy '{strategy}'" });

            var normalized = AutoPushStrategies.Normalize(strategy);
            settings.SetAutoPushStrategy(projectName, normalized);
            return Results.Ok(settings.Get(projectName));
        });

        app.MapPut("/api/projects/{projectName}/automatic-failure-continuations", (
            string projectName, SetCrashRecoveryRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            settings.SetAutomaticFailureContinuationsEnabled(projectName, req.Enabled);
            return Results.Ok(settings.Get(projectName));
        });

        app.MapPut("/api/projects/{projectName}/review-round-budgets", (
            string projectName, SetReviewRoundBudgetsRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (req.MaxDeliveredReviewRounds is < 1 or > 20 || req.MaxAutoReissueAttempts is < 0 or > 20)
                return Results.BadRequest(new { error = "Review rounds must be 1 to 20 and reissues must be 0 to 20." });
            settings.SetReviewRoundBudgets(projectName, req.MaxDeliveredReviewRounds, req.MaxAutoReissueAttempts);
            return Results.Ok(settings.Get(projectName));
        });

        app.MapPut("/api/projects/{projectName}/auto-tag", (string projectName, SetAutoCommitRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            settings.SetAutoTag(projectName, req.Enabled);
            return Results.Ok(new { autoTag = settings.Get(projectName).AutoTag });
        });

        app.MapPut("/api/projects/{projectName}/review-follow-up", (
            string projectName,
            SetReviewFollowUpRequest req,
            ProjectSettingsService settings,
            TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            settings.SetReviewFollowUp(
                projectName,
                req.MaxConcernRounds,
                req.ScopedReviewAfterFinding,
                req.ScopedReviewMaximumDeltaFiles);
            return Results.Ok(settings.Get(projectName));
        });

        app.MapPut("/api/projects/{projectName}/review-host-requirement", (
            string projectName,
            SetRequireDifferentReviewHostRequest req,
            ProjectSettingsService settings,
            TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry =>
                    string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            settings.SetRequireDifferentReviewHost(projectName, req.Required);
            return Results.Ok(new { requireDifferentReviewHost = settings.Get(projectName).RequireDifferentReviewHost });
        });

        app.MapPut("/api/projects/{projectName}/cause-breaker", (
            string projectName,
            SetCauseBreakerRequest req,
            ProjectSettingsService settings,
            TaskScannerService scanner,
            CauseBreakerService breakers) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var updated = settings.SetCauseBreaker(
                projectName,
                req.Enabled,
                req.AttemptThreshold,
                req.CardThreshold,
                req.WindowHours);
            if (!req.Enabled) breakers.CloseForDisabledProject(projectName);
            return Results.Ok(updated);
        });

        // Per-project CLI permission modes. GET returns the resolved mode +
        // source + rendered flags for every CLI (defaults filled in) so the
        // settings UI can render the effective state and dropdown in one shot.
        app.MapGet("/api/projects/{projectName}/cli-modes", (string projectName, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var s = settings.Get(projectName);
            var resolved = CliTypes.All.ToDictionary(
                cli => cli,
                cli =>
                {
                    var r = settings.ResolveCliMode(projectName, cli);
                    return new { mode = r.Mode, source = r.Source, args = r.Args };
                },
                StringComparer.OrdinalIgnoreCase);
            return Results.Ok(new
            {
                resolved,
                overrides = s.CliModes ?? new Dictionary<string, string>(),
                available = CliPermissionModes.UserVisible,
            });
        });

        // PUT one CLI's permission mode. An empty/null mode clears the override
        // (revert to the platform default / global config). Takes effect on the
        // next spawn without a backend restart (ProjectRunner resolves live).
        app.MapPut("/api/projects/{projectName}/cli-mode", (string projectName, SetCliModeRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            if (req.CliType is null || !CliTypes.IsValid(req.CliType))
                return Results.BadRequest(new { error = $"Unknown CLI '{req.CliType}'" });
            // Empty clears; a non-empty value must be a known mode.
            if (!string.IsNullOrWhiteSpace(req.Mode) && !CliPermissionModes.IsValid(req.Mode))
                return Results.BadRequest(new { error = $"Unsupported permission mode '{req.Mode}'" });

            settings.SetCliMode(projectName, req.CliType, req.Mode);
            var r = settings.ResolveCliMode(projectName, req.CliType);
            return Results.Ok(new { cli = r.CliType, mode = r.Mode, source = r.Source, args = r.Args });
        });

        // Effective-mode probe (ticket test path). Returns the mode a spawn of
        // <name> in <project> would use right now, its source, and the exact
        // flags the driver would inject — the reload-able check the E2E uses to
        // confirm a UI toggle reaches the resolver.
        app.MapGet("/api/cli/{name}/effective-mode", (string name, string? project, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            if (!CliTypes.IsValid(name))
                return Results.BadRequest(new { error = $"Unknown CLI '{name}'" });
            if (string.IsNullOrWhiteSpace(project))
                return Results.BadRequest(new { error = "query parameter 'project' is required" });

            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, project, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{project}'" });

            var r = settings.ResolveCliMode(project, name);
            return Results.Ok(new
            {
                cli = r.CliType,
                project,
                mode = r.Mode,
                source = r.Source,
                args = r.Args,
            });
        });

        // T1b / ASS-1742: per-project CLI context modes. GET returns the
        // resolved mode + source + clean-support for every CLI (CLEAN default
        // filled in) so the settings UI renders the effective state, the
        // dropdown, and the shared-only greying in one shot.
        app.MapGet("/api/projects/{projectName}/cli-context-modes", (string projectName, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var s = settings.Get(projectName);
            var resolved = CliTypes.All.ToDictionary(
                cli => cli,
                cli =>
                {
                    var r = settings.ResolveContextMode(projectName, cli);
                    return new { mode = r.Mode, source = r.Source, supported = r.Supported };
                },
                StringComparer.OrdinalIgnoreCase);
            return Results.Ok(new
            {
                resolved,
                overrides = s.CliContextModes ?? new Dictionary<string, string>(),
                available = CliContextModes.UserVisible,
            });
        });

        // PUT one CLI's context mode. An empty/null mode clears the override
        // (revert to the platform default CLEAN). Takes effect on the next spawn
        // without a backend restart (ProjectRunner resolves live).
        app.MapPut("/api/projects/{projectName}/cli-context-mode", (string projectName, SetCliContextModeRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            if (req.CliType is null || !CliTypes.IsValid(req.CliType))
                return Results.BadRequest(new { error = $"Unknown CLI '{req.CliType}'" });
            // Empty clears; a non-empty value must be a known mode.
            if (!string.IsNullOrWhiteSpace(req.Mode) && !CliContextModes.IsValid(req.Mode))
                return Results.BadRequest(new { error = $"Unsupported context mode '{req.Mode}'" });

            settings.SetCliContextMode(projectName, req.CliType, req.Mode);
            var r = settings.ResolveContextMode(projectName, req.CliType);
            return Results.Ok(new { cli = r.CliType, mode = r.Mode, source = r.Source, supported = r.Supported });
        });

        // ADR-0052: max number of tasks the runner runs concurrently for this
        // project. 1 (default) keeps it sequential; the value is clamped to
        // >= 1 server-side so a 0/negative body cannot stall the runner.
        //
        // DEPRECATED for remote execution (AGT-2302 / AGT-2376): a host ceiling
        // is the one source of truth there (PUT /api/clients/{id}/runner-capacity),
        // and this value only seeds it during migration. It is NOT dead: the
        // local ProjectRunner still limits itself by it through SlotMax() /
        // ParallelSlotPolicy, so removing the route left a live setting with no
        // way to change it. Remove after 2026-10-01, when the CAR rework of local
        // execution replaces it.
        app.MapPut("/api/projects/{projectName}/max-parallelism", (string projectName, SetMaxParallelismRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            settings.SetMaxParallelism(projectName, req.MaxParallelism);
            return Results.Ok(settings.Get(projectName));
        });

        // Compatibility route for both the old composite executionRunner field
        // and the canonical pickupMode + executionLocation pair.
        app.MapPut("/api/projects/{projectName}/execution-runner", (string projectName, SetExecutionRunnerRequest req,
            ProjectSettingsService settings, TaskScannerService scanner, ClientIdentityStore clients,
            TaskRunnerService runners, HttpContext context, IConfiguration configuration) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            try
            {
                string? pickupMode = req.PickupMode;
                string? executionLocation = req.ExecutionLocation;

                if (pickupMode is not null && !PickupModes.IsValid(pickupMode))
                    return Results.BadRequest(new { error = $"Unsupported pickup mode '{pickupMode}'. Allowed: auto, manual, paused." });

                if (req.ExecutionLocation is null
                    && req.ExecutionRunner is null
                    && pickupMode is not null)
                {
                    executionLocation = null;
                }
                else if (req.ExecutionLocation is not null)
                {
                    executionLocation = ExecutionRunnerAssignment.NormalizeAndValidate(req.ExecutionLocation, clients)
                                        ?? ExecutionLocations.Local;
                }
                else if (ProjectExecutionPolicy.IsLegacyComposite(req.ExecutionRunner))
                {
                    pickupMode = string.Equals(req.ExecutionRunner, "auto-continuous", StringComparison.OrdinalIgnoreCase)
                        ? PickupModes.Auto
                        : PickupModes.Normalize(req.ExecutionRunner);
                    executionLocation = string.Equals(req.ExecutionRunner, "auto-continuous", StringComparison.OrdinalIgnoreCase)
                        ? ExecutionLocations.Local
                        : null;
                }
                else
                {
                    executionLocation = ExecutionRunnerAssignment.NormalizeAndValidate(req.ExecutionRunner, clients)
                                        ?? ExecutionLocations.Local;
                    if (executionLocation != ExecutionLocations.Local
                        && req.RemoteExecutionEnabled != false)
                        pickupMode ??= PickupModes.Auto;
                }

                var currentLocation = ProjectExecutionPolicy.ResolveExecutionLocation(settings.Get(projectName));
                var targetLocation = req.RemoteExecutionEnabled == false
                    ? ExecutionLocations.Local
                    : executionLocation ?? currentLocation;
                var role = (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User.Role;
                if (!ProjectExecutionSecurityPolicy.MaySelectLocation(
                        SecurityProfiles.IsNetworked(configuration), role, currentLocation, targetLocation))
                    return Results.Json(new { code = "owner-required", error = "Only the Owner can turn off remote execution in the networked profile." },
                        statusCode: StatusCodes.Status403Forbidden);

                settings.SetExecutionSettings(
                    projectName,
                    pickupMode,
                    executionLocation,
                    req.RemoteExecutionEnabled);

                if (pickupMode is not null)
                    runners.RequestModeChange(
                        projectName,
                        PickupModes.ToRunnerMode(pickupMode),
                        "api: PUT /api/projects/{projectName}/execution-runner");
                return Results.Ok(settings.Get(projectName));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (ProjectPersistenceException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        // ADR-0052: integration branch parallel task worktrees branch off and
        // merge back into. Blank reverts to repository origin/HEAD.
        app.MapPut("/api/projects/{projectName}/integration-branch", (string projectName, SetIntegrationBranchRequest req,
            ProjectSettingsService settings, TaskScannerService scanner, ProjectRegistry projects,
            ClientIdentityStore clients) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var branch = req.Branch?.Trim();
            if (!string.IsNullOrEmpty(branch) && !IntegrationBranchName.IsValid(branch))
                return Results.BadRequest(new { error = IntegrationBranchName.Invalid });

            settings.SetIntegrationBranch(projectName, req.Branch);
            var project = projects.FindByIdOrDisplayName(projectName);
            if (project is not null)
                clients.InvalidateRunnerProjectPreflights(project.Id);
            return Results.Ok(settings.Get(projectName));
        });

        // ADR-0052: how a finished task branch folds back into the integration
        // branch (direct-merge default, or pull-request).
        app.MapPut("/api/projects/{projectName}/integration-strategy", (string projectName, SetIntegrationStrategyRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            if (!IntegrationStrategies.All.Contains(req.Strategy, StringComparer.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"Unsupported integration strategy '{req.Strategy}'" });

            settings.SetIntegrationStrategy(projectName, req.Strategy);
            return Results.Ok(settings.Get(projectName));
        });

        app.MapPut("/api/projects/{projectName}/stacked-integration-queue",
            (string projectName, StackedIntegrationQueueSettings request, ProjectSettingsService settings,
                TaskScannerService scanner) =>
            {
                if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                    return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
                if (request.Width is < 1 or > StackedIntegrationQueueSettings.MaxWidth)
                    return Results.BadRequest(new { error = "Stacked integration queue width must be between 1 and 64." });
                return Results.Ok(settings.SetStackedIntegrationQueue(projectName, request));
            }).RequirePermission(IamPermissions.ProjectSettingsWrite);

        // Slice P (ASS-1663): per-project build profile + onboarding.
        // GET returns the declared profile (or null), the resolved onboarding
        // status, whether the runner would auto-pick the project right now, and
        // the same derived verify plan the build/test gate uses. The Settings UI
        // can therefore disclose an empty gate without duplicating discovery.
        app.MapGet("/api/projects/{projectName}/build-profile", (string projectName, string? revision, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var project = scanner.GetWatchPaths().FirstOrDefault(e =>
                string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var profile = settings.Get(projectName).BuildProfile;
            var repositoryPath = string.IsNullOrWhiteSpace(project.RepositoryPath)
                ? project.RootPath
                : project.RepositoryPath;
            var dryRun = BuildProfileDryRunPlanner.Resolve(repositoryPath, profile, revision, project: projectName);
            var verifyPlan = dryRun.Verification;
            var gate = BuildProfileGate.Evaluate(profile, verifyPlan);
            var verifyDefinition = VerifyDefinitionPolicy.Inspect(repositoryPath, profile, verifyPlan);
            var contradictions = BuildProfileContradictionPolicy.Evaluate(verifyPlan.Definition, profile);
            return Results.Ok(new
            {
                profile,
                status = profile is null ? null : BuildProfileStatuses.Normalize(profile.Status),
                pickupAllowed = gate.AllowsPickup,
                gateReason = gate.Reason,
                plannedDryRun = dryRun.Steps,
                gateApplicable = !verifyPlan.IsEmpty,
                verifyPlan = new
                {
                    source = verifyPlan.Source,
                    revision = verifyPlan.Revision,
                    stageIssues = verifyPlan.StageIssues,
                    capacityIssues = dryRun.CapacityIssues,
                    commands = verifyPlan.Commands,
                },
                // AGT-3428: shown at setup, before any card reaches the merge.
                verifyDefinition = new
                {
                    state = verifyDefinition.State switch
                    {
                        VerifyDefinitionState.CheckoutMissing => "checkout-missing",
                        VerifyDefinitionState.Missing => "missing",
                        VerifyDefinitionState.DeclaredEmpty => "declared-empty",
                        _ => "derived",
                    },
                    path = ProjectPreparationPaths.Definition,
                    message = verifyDefinition.Message,
                    exampleStack = verifyDefinition.Example?.Stack,
                    exampleDefinition = verifyDefinition.Example?.Definition,
                    examplePrepareScript = verifyDefinition.Example?.PrepareScript,
                },
                contradictions,
            });
        });

        // PUT declares or edits the build profile. A first declaration blocks;
        // an edit to a validated profile receives the bounded revalidation grace
        // defined by ProjectSettingsService.
        app.MapPut("/api/projects/{projectName}/build-profile", (
            string projectName,
            SetBuildProfileRequest req,
            ProjectSettingsService settings,
            TaskScannerService scanner,
            ProjectRegistry projects,
            GitService git,
            RemoteReviewPlanBuilder remoteReviewPlans,
            ReviewAttemptTaskLifecycleService reviewLifecycle) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var stageIssues = ProjectExecutionStagePolicy.Validate(req.Stages ?? [],
                new ProjectCommandSet(req.InstallCmd ?? "", req.BuildCmds ?? [], req.TestCmds ?? [], []));
            if (stageIssues.Count > 0) return Results.BadRequest(new { error = "stage-invalid", issues = stageIssues });

            settings.SetBuildProfile(projectName, new BuildProfile
            {
                Stack = req.Stack,
                InstallCmd = req.InstallCmd,
                BuildCmds = req.BuildCmds,
                TestCmds = req.TestCmds,
                Stages = req.Stages,
                Lockfiles = req.Lockfiles,
                InstallCoveredByLockfiles = req.InstallCoveredByLockfiles,
                PreserveGlobs = req.PreserveGlobs,
                PoolSize = req.PoolSize,
            });
            ReplanQueuedReviewAttempts(projectName, settings, projects, git, remoteReviewPlans, reviewLifecycle);
            var profile = settings.Get(projectName).BuildProfile;
            return Results.Ok(new { profile, pickupAllowed = BuildProfileGate.AllowsAutoPickup(profile) });
        }).RequireStudioRole(StudioRoles.Owner);

        app.MapPut("/api/projects/{projectName}/test-execution", (string projectName, TestExecutionPolicy req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            settings.SetTestExecution(projectName, req);
            return Results.Ok(settings.Get(projectName).TestExecution);
        });

        app.MapDelete("/api/projects/{projectName}/test-execution", (string projectName, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            settings.SetTestExecution(projectName, null);
            return Results.Ok(new { cleared = true });
        });

        // AGT-3965: testing.strategy is the one test placement switch. The
        // former testing.perCard and testing.mode stay readable for one release
        // and are derived from it. Queued review plans are rebuilt so the next
        // claim runs the chosen tier.
        app.MapGet("/api/projects/{projectName}/testing", (
            string projectName,
            ProjectSettingsService settings,
            TaskScannerService scanner,
            PostMergeModeService postMergeMode,
            PostMergeCoverageService coverage) =>
        {
            var known = scanner.GetWatchPaths().Any(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(TestingView(projectName, settings, postMergeMode, coverage));
        });

        app.MapPut("/api/projects/{projectName}/testing", SetTestingStrategyAsync).RequirePermission(IamPermissions.ProjectSettingsWrite);
        app.MapPost("/api/projects/{projectName}/testing/undo/{sequence:long}", SetTestingStrategyAsync).RequireStudioRole(StudioRoles.Owner);

        // AGT-3400 S4: review.package. Shadow forms Dossier wave packages beside
        // the unchanged per-card review; dossier (live, S5) is not accepted yet.
        app.MapPut("/api/projects/{projectName}/review-package", (
            string projectName,
            ReviewPackageSettingRequest req,
            ProjectSettingsService settings,
            TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            var mode = AgentStudio.TaskServer.Contracts.ReviewPackageModes.Normalize(req.Mode);
            if (mode is null)
                return Results.BadRequest(new { error = "mode must be 'off', 'shadow' or 'dossier'." });
            if (!AgentStudio.TaskServer.Contracts.ReviewPackageModes.IsImplemented(mode))
                return Results.BadRequest(new { error = "review.package 'dossier' needs per-member settlement (AGT-3400 S5); use 'off' or 'shadow'." });
            settings.SetReviewPackage(projectName, mode);
            return Results.Ok(new { mode = ReviewPackageSetting.Resolve(settings.Get(projectName)) });
        }).RequireStudioRole(StudioRoles.Owner);

        app.MapGet("/api/projects/{projectName}/batch-gate", (string projectName,
            ProjectSettingsService settings, TaskScannerService scanner, IConfiguration configuration) =>
            scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase))
                ? Results.Ok(BatchGateSettingsResponse(settings.Get(projectName).BatchGate, configuration, projectName))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));
        app.MapPut("/api/projects/{projectName}/batch-gate", async (string projectName,
            HttpContext context, ProjectSettingsService settings, TaskScannerService scanner,
            ProjectRegistry projects, GitService git, RemoteReviewPlanBuilder remoteReviewPlans,
            ReviewAttemptTaskLifecycleService reviewLifecycle, IConfiguration configuration,
            ILogger<ProjectSettingsService> logger) =>
        {
            if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(context.Request.Headers["X-Client-Id"]))
                return Results.BadRequest(new { error = "X-Client-Id is required.", field = "X-Client-Id" });
            BatchGateFormationOptions options;
            try
            {
                options = await System.Text.Json.JsonSerializer.DeserializeAsync<BatchGateFormationOptions>(
                    context.Request.Body,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web),
                    context.RequestAborted) ?? new BatchGateFormationOptions();
            }
            catch (System.Text.Json.JsonException ex)
            {
                var invalidField = ex.Path?.TrimStart('$', '.')
                    .Split(['.', '['], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
                    ?? "body";
                return Results.BadRequest(new { error = "Invalid batch gate setting.", field = invalidField });
            }
            if (options.InvalidField is { } field)
                return Results.BadRequest(new { error = $"Invalid batch gate setting: {field}.", field });
            if (options.Enabled)
            {
                try
                {
                    // A lone reviewed card still needs the SSH fallback gate. Claimed
                    // batch execution does not replace that transport.
                    _ = RemoteGateOptions.Read(configuration);
                }
                catch (InvalidOperationException)
                {
                    return Results.BadRequest(new
                    {
                        error = "Batch verification needs a remote gate host. Set RemoteGate:SshHost to an approved remote host and RemoteGate:WorkerPath to its absolute worker path, then save again.",
                        field = "enabled",
                    });
                }
            }
            settings.SetBatchGate(projectName, options);
            _ = Task.Run(() =>
            {
                try
                {
                    ReplanQueuedReviewAttempts(projectName, settings, projects, git,
                        remoteReviewPlans, reviewLifecycle);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "batch-gate-replan-failed project={Project}", projectName);
                }
            });
            return Results.Ok(BatchGateSettingsResponse(settings.Get(projectName).BatchGate, configuration, projectName));
        });
        app.MapGet("/api/projects/{projectName}/batch-gate/report", (string projectName, BatchGatePilotService pilot, TaskScannerService scanner) =>
            scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase))
                ? Results.Ok(pilot.Report(projectName))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));
        app.MapGet("/api/projects/{projectName}/batch-gate/failed-tests", (string projectName,
            int? windowDays, BatchGateStore store, TaskScannerService scanner, TimeProvider clock) =>
        {
            var project = scanner.GetWatchPaths().FirstOrDefault(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (windowDays is < 1 or > 90)
                return Results.BadRequest(new { error = "windowDays must be between 1 and 90." });
            return Results.Ok(store.FailedTestRanking(project.Name, clock.GetUtcNow(), windowDays ?? 7));
        });
        // AGT-3577: the gate evidence of the isolation run that proved a member red or green.
        app.MapGet("/api/projects/{projectName}/batch-gate/isolation-evidence", (string projectName,
            string? parentBatchId, string? taskKey, BatchGateStore store, TaskScannerService scanner) =>
        {
            var project = scanner.GetWatchPaths().FirstOrDefault(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(parentBatchId) || string.IsNullOrWhiteSpace(taskKey))
                return Results.BadRequest(new { error = "parentBatchId and taskKey are required." });
            var path = store.IsolationEvidencePath(project.Name, parentBatchId, taskKey);
            return path is null
                ? Results.NotFound(new { error = "No isolation evidence is recorded for this member." })
                : Results.File(path, "text/plain; charset=utf-8");
        });
        app.MapGet("/api/projects/{projectName}/batch-gate/run-evidence", (string projectName,
            string? batchId, string? runId, BatchGateStore store, TaskScannerService scanner) =>
        {
            var project = scanner.GetWatchPaths().FirstOrDefault(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(batchId) || string.IsNullOrWhiteSpace(runId))
                return Results.BadRequest(new { error = "batchId and runId are required." });
            if (!store.ListManifests().Any(manifest => manifest.BatchId == batchId
                    && string.Equals(manifest.Scope.Project, project.Name, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = "No run evidence is recorded for this project." });
            var run = store.ListRuns(batchId).FirstOrDefault(item => item.BatchRunId == runId);
            if (run is null) return Results.NotFound(new { error = "No run evidence is recorded for this project." });
            var path = store.StoredEvidenceFile(run.EvidencePath);
            return path is null
                ? Results.NotFound(new { error = "Run evidence is not available yet." })
                : Results.File(path, "text/plain; charset=utf-8");
        });
        app.MapGet("/api/projects/{projectName}/batch-gate/run-log", (string projectName,
            string? batchId, string? runId, BatchGateStore store, TaskScannerService scanner) =>
        {
            var project = scanner.GetWatchPaths().FirstOrDefault(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (project is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(batchId) || string.IsNullOrWhiteSpace(runId))
                return Results.BadRequest(new { error = "batchId and runId are required." });
            if (!store.ListManifests().Any(manifest => manifest.BatchId == batchId
                    && string.Equals(manifest.Scope.Project, project.Name, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = "No run log is recorded for this project." });
            var run = store.ListRuns(batchId).FirstOrDefault(item => item.BatchRunId == runId);
            if (run is null) return Results.NotFound(new { error = "No run log is recorded for this project." });
            var path = store.StoredEvidenceFile(run.EvidencePath);
            if (path is null) return Results.NotFound(new { error = "Run log is not available yet." });
            var output = new List<string>();
            foreach (var line in File.ReadLines(path))
            {
                try
                {
                    using var json = System.Text.Json.JsonDocument.Parse(line);
                    if (json.RootElement.TryGetProperty("Output", out var value)
                        && value.ValueKind == System.Text.Json.JsonValueKind.String)
                        output.Add(value.GetString() ?? string.Empty);
                }
                catch (System.Text.Json.JsonException) { output.Add(line); }
            }
            return Results.Text(string.Join(Environment.NewLine, output), "text/plain; charset=utf-8");
        });
        app.MapGet("/api/projects/{projectName}/batch-gate/ledger", (string projectName,
            DateOnly? day, string? type, int? page, int? pageSize,
            GateRunLedger ledger, TaskScannerService scanner) =>
            scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase))
                ? Results.Ok(ledger.Read(projectName, day, type, page ?? 1, pageSize ?? 50))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));
        app.MapGet("/api/projects/{projectName}/batch-gate/state", (string projectName,
            int? history, BatchGatePilotService pilot,
            TaskScannerService scanner) =>
            scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase))
                ? Results.Ok(pilot.State(projectName, history ?? 10))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));
        // AGT-3563: the batch invariant check on demand; the tick runs the same check.
        app.MapGet("/api/projects/{projectName}/batch-gate/invariants", async (string projectName,
            BatchGatePilotService pilot, TaskScannerService scanner, CancellationToken ct) =>
            scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase))
                ? Results.Ok(await pilot.CheckInvariantsAsync(projectName, ct))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));
        app.MapPost("/api/projects/{projectName}/batch-gate/close-now", (string projectName,
            HttpContext context, BatchGatePilotService pilot, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(context.Request.Headers["X-Client-Id"]))
                return Results.BadRequest(new { error = "X-Client-Id is required.", field = "X-Client-Id" });
            pilot.RequestCloseNow(projectName);
            return Results.Accepted(value: new { accepted = true });
        });
        app.MapPost("/api/projects/{projectName}/batch-gate/members/{taskKey}/eject", async (
            string projectName, string taskKey, HttpContext context,
            BatchGatePilotService pilot, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(context.Request.Headers["X-Client-Id"]))
                return Results.BadRequest(new { error = "X-Client-Id is required.", field = "X-Client-Id" });
            string? reason = null;
            if (context.Request.ContentLength != 0
                && context.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                try
                {
                    var body = await context.Request.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                    if (body.ValueKind == System.Text.Json.JsonValueKind.Object
                        && body.TryGetProperty("reason", out var value)
                        && value.ValueKind == System.Text.Json.JsonValueKind.String)
                        reason = value.GetString()?.Trim();
                }
                catch (System.Text.Json.JsonException)
                {
                    return Results.BadRequest(new { error = "Eject reason must be sent as JSON." });
                }
            }
            reason = string.IsNullOrWhiteSpace(reason) ? "Operator requested eject" : reason;
            var refusal = pilot.TryRequestEject(projectName, taskKey,
                AgentStudio.Tasks.TaskCrudEndpoints.OperatorActor(context), reason);
            if (refusal is not null)
                return Results.Conflict(new { error = refusal });
            return Results.Accepted(value: new { accepted = true });
        });
        // AGT-3219: cards escalated for a machine gate queue overrun, and their one-step release.
        app.MapGet("/api/projects/{projectName}/batch-gate/queue-stalls", (string projectName,
            BatchGatePilotService pilot, TaskScannerService scanner) =>
            scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase))
                ? Results.Ok(pilot.QueueStallReport(projectName))
                : Results.NotFound(new { error = $"Unknown project '{projectName}'" }));
        app.MapPost("/api/projects/{projectName}/batch-gate/queue-stalls/release", async (
            string projectName, HttpContext context, BatchGatePilotService pilot, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(context.Request.Headers["X-Client-Id"]))
                return Results.BadRequest(new { error = "X-Client-Id is required.", field = "X-Client-Id" });
            return Results.Ok(await pilot.ReleaseQueueStalledAsync(projectName,
                AgentStudio.Tasks.TaskCrudEndpoints.OperatorActor(context), context.RequestAborted));
        });
        app.MapPost("/api/projects/{projectName}/batch-gate/infrastructure/{taskKey}/retry", (
            string projectName, string taskKey, HttpContext context, BatchGatePilotService pilot,
            TaskScannerService scanner, ProjectSettingsService settings, IConfiguration configuration) =>
        {
            if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (string.IsNullOrWhiteSpace(context.Request.Headers["X-Client-Id"]))
                return Results.BadRequest(new { error = "X-Client-Id is required.", field = "X-Client-Id" });
            try { _ = RemoteGateOptions.Read(configuration); }
            catch (InvalidOperationException)
            {
                return Results.Conflict(new { error = "Set RemoteGate:SshHost and an absolute RemoteGate:WorkerPath on an approved remote host before retrying the gate." });
            }
            if (!settings.Get(projectName).BatchGate.Enabled)
                return Results.Conflict(new { error = "Re-enable batch verification after restoring the remote gate host, then retry this card's gate." });
            var request = pilot.RequestInfrastructureRetry(projectName, taskKey,
                AgentStudio.Tasks.TaskCrudEndpoints.OperatorActor(context));
            return request is not null
                ? Results.Accepted(value: request)
                : Results.Conflict(new { error = "This card no longer has a current reviewed delivery waiting on gate infrastructure." });
        });

        app.MapGet("/api/projects/{projectName}/gate-result-cache", (
            string projectName, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry =>
                    string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(new GateResultCache().Report(projectName));
        });
        app.MapDelete("/api/projects/{projectName}/gate-result-cache", async (
            string projectName, TaskScannerService scanner, CancellationToken ct) =>
        {
            if (!scanner.GetWatchPaths().Any(entry =>
                    string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            await new GateResultCache().InvalidateAsync(projectName, ct);
            return Results.Ok(new { invalidated = true });
        });

        // DELETE clears the build profile entirely, reverting the project to the
        // legacy "no onboarding gate" behaviour.
        app.MapDelete("/api/projects/{projectName}/build-profile", (
            string projectName,
            ProjectSettingsService settings,
            TaskScannerService scanner,
            ProjectRegistry projects,
            GitService git,
            RemoteReviewPlanBuilder remoteReviewPlans,
            ReviewAttemptTaskLifecycleService reviewLifecycle) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            settings.SetBuildProfile(projectName, null);
            ReplanQueuedReviewAttempts(projectName, settings, projects, git, remoteReviewPlans, reviewLifecycle);
            return Results.Ok(new { cleared = true });
        }).RequireStudioRole(StudioRoles.Owner);

        // POST runs the validation dry-run (install + build in the project's
        // checkout). On green the profile flips to pipeline-ready and the runner
        // may auto-pick the project; on red it lands in validation-failed with a
        // recorded reason. Synchronous: the caller waits for the verdict.
        app.MapPost("/api/projects/{projectName}/build-profile/validate", async (string projectName, string? revision,
            ProjectSettingsService settings, TaskScannerService scanner, BuildProfileValidationService validator,
            GitService git, IConfiguration configuration, CancellationToken ct) =>
        {
            if (SecurityProfiles.IsNetworked(configuration))
                return Results.Conflict(new { error = RemoteExecutionRequirement.Code, message = RemoteExecutionRequirement.Message });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var validationWorkspace = BuildProfileValidationWorkspace.Resolve(entry);
            if (validationWorkspace is null)
                return Results.Conflict(new
                {
                    error = "build profile validation requires the project's real RepositoryPath or RootPath; the task workspace is not a source checkout",
                });

            var result = await validator.ValidateAsync(projectName, validationWorkspace, revision, git, ct);
            if (result.FailureCode == "no-build-profile")
                return Results.BadRequest(new { error = "no build profile declared for this project" });
            var profile = settings.Get(projectName).BuildProfile;
            return Results.Ok(new
            {
                green = result.Green,
                status = result.Status,
                summary = result.Summary,
                failedCommand = result.FailedCommand,
                failureCode = result.FailureCode,
                verification = result.Verification,
                capacityIssues = result.CapacityIssues,
                profile,
                pickupAllowed = result.Verification is { } plan
                    ? BuildProfileGate.Evaluate(profile, plan).AllowsPickup : BuildProfileGate.AllowsAutoPickup(profile),
            });
        }).RequireStudioRole(StudioRoles.Owner).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        // The orchestrator's model can be tuned per project. Defaults to
        // Opus when null. This is the only knob today; per-call overrides
        // are not exposed.
        app.MapPut("/api/projects/{projectName}/orchestrator-model", (string projectName, SetOrchestratorModelRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            settings.SetOrchestratorModel(projectName, req.Model, req.ThinkingLevel);
            return Results.Ok(settings.Get(projectName));
        });

        app.MapPut("/api/projects/{projectName}/coding-emergency-limit", (
            string projectName, SetProjectCodingEmergencyLimitRequest request,
            ProjectSettingsService settings, TaskScannerService scanner,
            OrchestratorDefaultsProvider defaults) =>
        {
            if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (request.Seconds is not null && request.Seconds is < 1 or > AgentStudio.TaskServer.Contracts.CodingEmergencyLimit.MaximumSeconds)
                return Results.BadRequest(new { error = "seconds must be between 1 and 604800, or null to inherit." });
            settings.SetCodingEmergencyLimit(projectName, request.Seconds);
            var resolved = defaults.ResolveCodingEmergencyLimit(projectName);
            return Results.Ok(new { codingEmergencyLimitSeconds = request.Seconds,
                effectiveSeconds = resolved.Seconds, source = resolved.Source });
        });

        app.MapPut("/api/projects/{projectName}/status-command-interval", (
            string projectName, SetStatusCommandIntervalRequest request,
            ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (request.Seconds is < 0)
                return Results.BadRequest(new { error = "seconds must be zero or greater, or null to use the default." });
            settings.SetStatusCommandInterval(projectName, request.Seconds);
            return Results.Ok(new { statusCommandIntervalSeconds = request.Seconds ?? StatusCommandInterval.DefaultSeconds });
        }).RequirePermission(IamPermissions.ProjectSettingsWrite);

        // AGT-4784: the human co-author is a person's identity in public
        // history, so only the Owner sets it. Both fields empty clears it.
        app.MapPut("/api/projects/{projectName}/commit-co-author", (
            string projectName, AgentStudio.TaskServer.Contracts.SetCommitCoAuthorRequest request,
            ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (!AgentStudio.TaskServer.Contracts.CommitCoAuthor.TryCreate(request.Name, request.Email, out var coAuthor, out var error))
                return Results.BadRequest(new { error });
            settings.SetCommitCoAuthor(projectName, coAuthor);
            return Results.Ok(new { commitCoAuthor = coAuthor });
        }).RequirePermission(IamPermissions.WorkspaceAdminister);

        // ADR-0026: per-project autonomy slider for the orchestrator-prep
        // loop. Returns the resolved level (default 2 when not set) so the
        // header can render the slider without a second round-trip.
        app.MapGet("/api/projects/{projectName}/autonomy", (string projectName, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var s = settings.Get(projectName);
            return Results.Ok(new { level = s.AutonomyLevel ?? 2 });
        });

        app.MapPut("/api/projects/{projectName}/autonomy", (string projectName, SetAutonomyLevelRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            settings.SetAutonomyLevel(projectName, req.Level);
            return Results.Ok(new { level = settings.Get(projectName).AutonomyLevel ?? 2 });
        });

        app.MapGet("/api/projects/{projectName}/quota-wait-policy", (
            string projectName,
            ProjectSettingsService settings,
            CliQuotaWaitPolicyService waitPolicy,
            TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(waitPolicy.Resolve(settings.Get(projectName)));
        });

        app.MapPut("/api/projects/{projectName}/quota-wait-policy", (
            string projectName,
            SetProjectQuotaWaitPolicyRequest req,
            ProjectSettingsService settings,
            CliQuotaWaitPolicyService waitPolicy,
            TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (req.ThresholdMinutes is < CliQuotaWaitPolicyService.MinThresholdMinutes or > CliQuotaWaitPolicyService.MaxThresholdMinutes)
                return Results.BadRequest(new { error = $"thresholdMinutes must be between {CliQuotaWaitPolicyService.MinThresholdMinutes} and {CliQuotaWaitPolicyService.MaxThresholdMinutes}" });
            settings.SetQuotaWaitPolicy(projectName, req.Enabled, req.ThresholdMinutes);
            return Results.Ok(waitPolicy.Resolve(settings.Get(projectName)));
        });

        // F35: per-lane sort strategy. GET returns the resolved map (every
        // lane key present, defaults filled in) so the settings UI can render
        // a dropdown per lane without a second round-trip. PUT writes one
        // lane at a time; an empty/null strategy clears the override and the
        // lane reverts to its default.
        app.MapGet("/api/projects/{projectName}/lane-sort-strategies", (string projectName, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            var s = settings.Get(projectName);
            var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lane in TaskStates.All)
                resolved[lane] = LaneSortStrategies.Resolve(s, lane);
            return Results.Ok(new
            {
                resolved,
                overrides = s.LaneSortStrategyOverrides ?? new Dictionary<string, string>(),
                available = LaneSortStrategies.UserVisible,
            });
        });

        app.MapPut("/api/projects/{projectName}/lane-sort-strategy", (string projectName, SetLaneSortStrategyRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            if (string.IsNullOrWhiteSpace(req.Lane))
                return Results.BadRequest(new { error = "lane is required" });
            if (!TaskStates.All.Contains(req.Lane, StringComparer.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"Unknown lane '{req.Lane}'" });
            // Empty/null clears. Non-empty must be user-selectable; the
            // internal pickup-priority strategy is not exposed to the UI.
            if (!string.IsNullOrWhiteSpace(req.Strategy)
                && !LaneSortStrategies.IsUserSelectable(req.Strategy))
            {
                return Results.BadRequest(new { error = $"Unsupported sort strategy '{req.Strategy}'" });
            }

            settings.SetLaneSortStrategy(projectName, req.Lane, req.Strategy);
            var s = settings.Get(projectName);
            return Results.Ok(new
            {
                lane = req.Lane,
                strategy = LaneSortStrategies.Resolve(s, req.Lane),
                @override = s.LaneSortStrategyOverrides?.GetValueOrDefault(req.Lane)
            });
        });

        // DS-0: dispatch.overlapWindow selects which cards the pick-gate compares
        // a candidate's scope with, on the local pickup and the remote claim.
        app.MapGet("/api/projects/{projectName}/dispatch/overlap-window", (string projectName, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(OverlapWindowView(settings.Get(projectName)));
        });

        app.MapPut("/api/projects/{projectName}/dispatch/overlap-window", (string projectName, SetDispatchOverlapWindowRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (req.Window is not null && !OverlapWindows.IsKnown(req.Window))
                return Results.BadRequest(new { error = "window must be 'off', 'running' or 'in-flight'." });
            if (req.StarvationMinutes is < 1 or > 1440)
                return Results.BadRequest(new { error = "starvationMinutes must be between 1 and 1440." });
            settings.SetDispatchOverlapWindow(projectName, req.Window, req.StarvationMinutes);
            return Results.Ok(OverlapWindowView(settings.Get(projectName)));
        }).RequirePermission(IamPermissions.ProjectSettingsWrite);

        app.MapPost("/api/projects/{projectName}/dispatch/run-anyway", (string projectName,
            RunAnywayOverlapRequest req, OverlapDispatchGuard guard, TaskScannerService scanner, ProjectSettingsService settings) =>
        {
            var cards = scanner.GetLiveSnapshotWithReferenceIndex().Live;
            if (!guard.Facts(cards, settings.Get, DateTime.UtcNow).Any(fact => fact.Project == projectName && fact.Key == req.Fact)
                || !guard.RunAnyway(projectName, req.Fact))
                return Results.Conflict(new { error = "The overlap wait changed or is no longer starving ready work. Refresh Needs you." });
            return Results.Ok(new { permitted = true, expiresInMinutes = 10 });
        }).RequirePermission(IamPermissions.ProjectRunsOperate);

        app.MapGet("/api/projects/{projectName}/dispatch/overlap-evidence", (string projectName,
            OverlapPredictionLedger evidence, TaskScannerService scanner, TaskListGitProjectionCache projection,
            AttemptAuthorityService authority) =>
        {
            var predictions = evidence.Read(projectName);
            var cards = scanner.ScanAllAutomationJobsWithArchive().Where(card => card.ProjectName == projectName).ToArray();
            var membership = projection.ReadDependencyIntegration(cards);
            var score = OverlapPredictionLedger.Score(predictions, IntegrationConflictLedger.Default.Read(projectName), row =>
            {
                var card = cards.FirstOrDefault(card => card.Id == row.CandidateId);
                var subject = card is null ? null : ReviewSubjectStore.Read(card.FolderPath);
                var matchesCurrent = subject is not null && row.AttemptId is not null
                    && subject.RunAttemptId == row.AttemptId && subject.IntegrationBranch == row.Target;
                // A conflict can trigger a new round and supersede the subject.
                // Its original immutable run still proves this prediction's SHA.
                var run = row.AttemptId is null ? null : authority.GetRun(row.AttemptId);
                var sha = run?.ResultSha ?? (matchesCurrent ? subject!.ResultSha : null);
                return (sha, matchesCurrent && membership.TryGetValue(card!.TaskKey, out var status)
                    && status.IntegrationBranch == row.Target && status.Status == IntegrationStatuses.Integrated);
            });
            return Results.Ok(new { score, predictions });
        });

        // Per-project orchestrator intake toggle (ready-orchestrator-intake-lane).
        // When enabled, the coding runner waits for intake to mark a 2-ready
        // card as intake-passed before picking it up. Default off so existing
        // projects keep their current behavior.
        app.MapPut("/api/projects/{projectName}/intake", (string projectName, SetIntakeEnabledRequest req, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            var known = scanner.GetWatchPaths().Any(e => string.Equals(e.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

            settings.SetIntakeEnabled(projectName, req.Enabled);
            return Results.Ok(new { enabled = settings.Get(projectName).IntakeEnabled is true });
        });

        // Manual intake trigger: lets the user (or a test) re-run intake on a
        // single 2-ready job without waiting for the hosted-service tick. The
        // job stays in 2-ready; only the phase + lifecycle.json change. Reuses
        // IntakeRunner so the manual trigger and the background loop share one
        // verdict implementation.
        app.MapPost("/api/tasks/{jobId}/intake", (string jobId, IntakeRunRequestBody body, IntakeRunner intake) =>
        {
            try
            {
                var verdict = intake.RunForJob(jobId, string.IsNullOrWhiteSpace(body.WatchPath) ? null : body.WatchPath);
                return Results.Ok(new
                {
                    outcome = verdict.Outcome.ToString(),
                    reason = verdict.Reason,
                    details = verdict.Details
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });
    }

    internal static (string? Tip, string? Definition, AgentStudio.TaskServer.Contracts.ProjectDefinitionReadResult Read)
        ReadExecutionDefinitionAtBranchTip(GitService git, string repositoryPath, string branch)
    {
        var tip = git.GetBranchTip(repositoryPath, $"refs/heads/{branch}")
            ?? git.GetBranchTip(repositoryPath, $"refs/remotes/origin/{branch}");
        var definition = tip is null ? null : git.GetFileAtCommit(repositoryPath, tip, ProjectPreparationPaths.Definition);
        var read = definition is null
            ? new AgentStudio.TaskServer.Contracts.ProjectDefinitionReadResult(null,
                [new ProjectDefinitionIssue(ProjectPreparationPaths.Definition, "definition-missing",
                    $"Repository execution definition is missing on {branch}.")], null)
            : ProjectDefinitionReader.Parse(definition,
                path => git.FileExistsAtCommit(repositoryPath, tip!, path));
        return (tip, definition, read);
    }

    private static bool CanEditAcceptanceRail(HttpContext context, string project)
        => AgentStudio.Deploy.DeployEndpoints.Actor(context, project) is { IsApprover: true, ApprovalRole: "Owner" };

    private static object AcceptanceRailView(HttpContext context, string project, ProjectSettingsService settings)
    {
        var current = settings.Get(project);
        return new { Enabled = current.AcceptanceRailMayAccept, DailyCap = current.AcceptanceRailDailyCap,
            CanEdit = CanEditAcceptanceRail(context, project) };
    }

    /// <summary>
    /// The answer of the <c>dispatch.overlapWindow</c> routes (DS-0): the
    /// effective window, the stored value (null when unset), the default and
    /// the known windows.
    /// </summary>
    private static object OverlapWindowView(ProjectSettings projectSettings) => new
    {
        window = OverlapWindows.Resolve(projectSettings),
        stored = projectSettings.DispatchOverlapWindow,
        @default = OverlapWindows.Default,
        windows = OverlapWindows.All,
        starvationMinutes = projectSettings.DispatchOverlapStarvationMinutes,
    };

    // Method group (not a run-time delegate) so the request delegate generator intercepts both routes (AGT-4242).
    private static async Task<IResult> SetTestingStrategyAsync(
        string projectName,
        HttpContext context,
        ControlPlaneAuditLog audit,
        TestingStrategyRequest req,
        ProjectSettingsService settings,
        TaskScannerService scanner,
        ProjectRegistry projects,
        GitService git,
        RemoteReviewPlanBuilder remoteReviewPlans,
        ReviewAttemptTaskLifecycleService reviewLifecycle,
        PostMergeModeService postMergeMode,
        PostMergeCoverageService coverage,
        BatchGatePilotService batchGate,
        CancellationToken ct)
    {
        await TestingStrategyElevation.MutationGate.WaitAsync(ct);
        try
        {
            long? undoSequence = long.TryParse(context.Request.RouteValues["sequence"]?.ToString(), out var seq) ? seq : null;
            if (undoSequence is { } sequence)
            {
                var previous = TestingStrategyElevation.UndoStrategy(audit, projectName, sequence);
                if (previous is null) return Results.Conflict(new { error = "testing-undo-unavailable", message = "This change is unavailable or has already been undone." });
                req = req with { Strategy = previous };
            }
            var known = scanner.GetWatchPaths().Any(entry =>
                string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase));
            if (!known) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (req.Strategy is null && (req.PerCard is not null || req.Mode is not null))
                return Results.BadRequest(new
                {
                    error = "perCard and mode are derived from testing.strategy since AGT-3965; "
                        + "send {\"strategy\": \"fast\"}, \"balanced\" or \"strict\".",
                });
            if (!TestingStrategies.IsKnown(req.Strategy))
                return Results.BadRequest(new { error = "strategy must be 'fast', 'balanced' or 'strict'." });
            var transition = await batchGate.SwitchTestingStrategyAsync(projectName, req.Strategy!, ct);
            var oldStrategy = transition.PreviousStrategy;
            var newStrategy = transition.Strategy;
            var reason = context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal { Operator: not null }
                ? AccessSecurityMiddleware.StatedReason(context.Request.Headers[OperatorApprovalHeaders.Reason].ToString()) : null;
            var elevated = context.Items[AccessSecurityMiddleware.OperatorPolicyItem] as OperatorPolicyDecision;
            var record = audit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator,
                AgentStudio.Operator.OperatorEndpoints.Actor(context), OperatorOperationIds.ProjectTestingSet,
                "updated", projectName, Details: new { project = projectName, oldStrategy, newStrategy, reason,
                    undoSequence, elevationClass = elevated?.ElevationClass, armingId = elevated?.ArmingId,
                    confirmingOwner = elevated?.ApprovedBy, deviceThumbprint = elevated?.DeviceThumbprint,
                    instructionSource = OperatorInstructionSources.Normalize(context.Request.Headers[OperatorApprovalHeaders.InstructionSource].ToString()) }));
            if (elevated?.ElevationClass is not null)
            {
                var log = context.RequestServices.GetRequiredService<OrchestratorLog>();
                var path = scanner.GetWatchPaths().First(entry => string.Equals(entry.Name, projectName, StringComparison.OrdinalIgnoreCase)).Path;
                log.Append(path, new OrchestratorLogEntry { Ts = record.At, Topic = "operator-elevated-action",
                    Summary = $"Testing strategy: {oldStrategy} to {newStrategy}. {reason}",
                    Reasoning = $"{record.Actor} used {elevated.ElevationClass}; confirmed by {elevated.ApprovedBy}.",
                    TestingUndoSequence = record.Sequence });
            }
            ReplanQueuedReviewAttempts(projectName, settings, projects, git, remoteReviewPlans, reviewLifecycle);
            return Results.Ok(TestingView(projectName, settings, postMergeMode, coverage, transition));
        }
        finally { TestingStrategyElevation.MutationGate.Release(); }
    }

    /// <summary>
    /// AGT-2827: a build-profile or pipeline-step edit lands here so every
    /// ReviewAttempt still queued for this project gets its frozen Plan rebuilt
    /// from the settings that were just written, instead of running the plan
    /// frozen at its creation. Rebuilds the plan the exact way the original
    /// creation path does (<see cref="RemoteReviewPlanBuilder.Build"/> over the
    /// task's resolved repository path and baseline ref) so a re-plan can never
    /// diverge from what a fresh ReviewAttempt would have received.
    /// </summary>
    /// <summary>The testing answer of the settings routes (AGT-3965).</summary>
    private static object TestingView(string projectName, ProjectSettingsService settings,
        PostMergeModeService postMergeMode, PostMergeCoverageService coverage, GateStrategyTransition? transition = null)
    {
        var projectSettings = settings.Get(projectName);
        var strategy = TestingStrategies.Resolve(projectSettings);
        return new
        {
            strategy,
            transition,
            stored = projectSettings.Testing?.Strategy is not null,
            sentence = TestingStrategies.Sentence(strategy),
            perCard = PerCardTestModes.Resolve(projectSettings),
            mode = IntegrationTestModes.Resolve(projectSettings),
            effectiveMode = postMergeMode.Resolve(projectName, projectSettings),
            postMergeCoverage = coverage.Read(projectName),
            strategies = TestingStrategies.All.Select(id => new
            {
                id,
                sentence = TestingStrategies.Sentence(id),
                isDefault = id == TestingStrategies.Default,
            }).ToArray(),
        };
    }

    internal static void ReplanQueuedReviewAttempts(
        string projectName,
        ProjectSettingsService settings,
        ProjectRegistry projects,
        GitService git,
        RemoteReviewPlanBuilder remoteReviewPlans,
        ReviewAttemptTaskLifecycleService reviewLifecycle)
    {
        reviewLifecycle.ReplanQueuedReviewAttempts(projectName, (task, review) =>
            BuildQueuedReviewPlan(task, review.Subject.ExpectedResultSha, review.Subject.ResultRef,
                settings, projects, git, remoteReviewPlans));
    }

    internal static AgentStudio.TaskServer.Contracts.ReviewPlanDto BuildQueuedReviewPlan(
        TaskInfo task, string resultSha, string? resultRef, ProjectSettingsService settings,
        ProjectRegistry projects, GitService git, RemoteReviewPlanBuilder remoteReviewPlans)
    {
        var repositoryPath = git.ResolveRepoRootForWatchPath(task.WatchPath);
        var project = projects.FindByStorageLocation(task.WatchPath)
                      ?? projects.FindByIdOrDisplayName(task.ProjectName);
        var taskSettings = settings.Get(task.ProjectName);
        var integrationRef = ReviewBaselineBranchPolicy.Decide(
            task.IntegrationBranch,
            taskSettings.IntegrationBranch,
            RemoteProjectRepositoryResolver.ReadRepositoryDefaultBranch(project)).IntegrationRef;
        return remoteReviewPlans.Build(task, repositoryPath, taskSettings, integrationRef, resultSha,
            immutableResultRef: resultRef, changedFilesAtTarget: target =>
                ReplanChangedFiles(git, repositoryPath, target, resultSha, resultRef));
    }

    /// <summary>
    /// AGT-3079: the replan diffs the immutable result SHA against the
    /// integration ref, as the review retry scheduler does and as the creation
    /// path does for its no-change decision
    /// (<see cref="RemoteReviewPlanBuilder.CompletionChangedFiles"/>). The
    /// Studio checkout usually holds the result ref only under
    /// <c>refs/remotes/origin</c>, so a diff against
    /// <see cref="ReviewSubjectDto.ResultRef"/> failed and turned a pending
    /// no-change plan back into the full plan. A legacy subject without a
    /// result ref keeps its diff-independent plan, as before, and so does a
    /// subject without a resolved repository or a full Result-SHA.
    /// </summary>
    internal static IReadOnlyList<string>? ReplanChangedFiles(
        GitService git,
        string? repositoryPath,
        string? integrationRef,
        ReviewSubjectDto subject)
        => ReplanChangedFiles(git, repositoryPath, integrationRef, subject.ExpectedResultSha, subject.ResultRef);

    private static IReadOnlyList<string>? ReplanChangedFiles(
        GitService git, string? repositoryPath, string? integrationRef, string resultSha, string? resultRef)
        => !string.IsNullOrWhiteSpace(repositoryPath)
           && !string.IsNullOrWhiteSpace(resultRef)
           && ReviewSubjectStore.IsValidResultSha(resultSha)
            ? RemoteReviewPlanBuilder.DeliveryChangedFiles(
                git, repositoryPath, integrationRef, resultSha)
            : null;

    internal static object BatchGateSettingsResponse(BatchGateFormationOptions value,
        IConfiguration? configuration, string project = "Agent Studio") => new
    {
        settings = new
        {
            value.Enabled,
            scope = value.EffectiveScope,
            value.Planner,
            value.MinimumSize,
            value.MaximumSize,
            value.DeadlineMinutes,
            value.LookAheadMinutes,
            urgentTags = value.EffectiveUrgentTags,
            value.RiskPolicy,
            value.Calibration,
            value.Stacking,
            value.Overlap,
            value.ReviewTestLevel,
            value.GateTimeoutMinutes,
            value.MaximumWaitMinutes,
            value.FlightLeaseDeadlineMinutes,
            preCheckEnabled = value.PreCheckFor(project),
            advisor = value.Advisor ?? new BatchGateAdvisorOptions(),
        },
        // The mode that actually applies on this host: a configured advisor the
        // host cannot run reports "off" with its reason (AGT-3411).
        advisorEffective = BatchGateAdvisorCarrierPolicy.Resolve(value.Advisor, configuration),
        limits = new { hardMaximumSize = 8 },
    };

    private static bool IsKnownPipelineStep(string? stepId, string pipelineType = PipelineTypes.Task)
    {
        if (string.IsNullOrWhiteSpace(stepId)) return false;
        return KnownPipelineSteps(pipelineType)
            .Any(step => string.Equals(step.Id, stepId, StringComparison.OrdinalIgnoreCase));
    }

    internal static string? ResolveKnownPipelineStepId(string stepId, string pipelineType)
    {
        var known = KnownPipelineSteps(pipelineType).ToArray();
        var full = known.FirstOrDefault(step =>
            string.Equals(step.Id, stepId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (full is not null) return full.Id;

        // A bare suffix is accepted only when it names exactly one step in
        // this pipeline type. Persist the catalogue id for runtime lookups.
        var matches = known.Where(step =>
        {
            var separator = step.Id.IndexOf('-');
            return separator >= 0 && string.Equals(
                step.Id[(separator + 1)..], stepId.Trim(), StringComparison.OrdinalIgnoreCase);
        }).Select(step => step.Id).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static IEnumerable<PipelineStep> KnownPipelineSteps(string pipelineType)
    {
        var pipelines = PipelineTypes.Normalize(pipelineType) == PipelineTypes.Planning
            ? new[] { PipelineCatalogue.ReadOnly }
            : PipelineCatalogue.All.Where(candidate =>
                !string.Equals(candidate.Id, PipelineCatalogue.ReadOnlyPipelineId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(candidate.Id, PipelineCatalogue.ConceptPipelineId, StringComparison.OrdinalIgnoreCase));
        var steps = pipelines.SelectMany(p => p.AllSteps)
            .Append(PipelineCatalogue.AbortReviewStep);
        return PipelineTypes.Normalize(pipelineType) == PipelineTypes.Planning
            ? steps
            : steps.Append(PipelineCatalogue.RemoteConceptFitStep).Append(PipelineCatalogue.CodeQualityVerifierStep);
    }

    private static string CacheVariable(string block) => block switch
    {
        "nuget" => "NUGET_PACKAGES",
        "playwright" => "PLAYWRIGHT_BROWSERS_PATH",
        _ => "NPM_CONFIG_CACHE",
    };

    /// <summary>
    /// Adds actionable evidence to the unused-block warning without knowing a
    /// project by name. It recognizes the portable and PowerShell ways a prepare
    /// script commonly discards the product-owned binding.
    /// </summary>
    private static bool PrepareScriptRedirects(string repositoryPath, string variable)
    {
        foreach (var relative in new[] { ProjectPreparationPaths.Script, ProjectPreparationPaths.Script + ".ps1" })
        {
            var path = Path.Combine(repositoryPath, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) continue;
            try
            {
                var script = File.ReadAllText(path);
                if (script.Contains($"unset {variable}", StringComparison.OrdinalIgnoreCase)
                    || script.Contains($"Remove-Item Env:{variable}", StringComparison.OrdinalIgnoreCase)
                    || script.Contains($"$env:{variable} = $null", StringComparison.OrdinalIgnoreCase)
                    || script.Contains($"$env:{variable}=$null", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Note(ex, "ProjectSettingsEndpoints: prepare redirect check");
            }
        }
        return false;
    }
}

public sealed record SetProjectQuotaWaitPolicyRequest
{
    public bool? Enabled { get; init; }
    public int? ThresholdMinutes { get; init; }
}
