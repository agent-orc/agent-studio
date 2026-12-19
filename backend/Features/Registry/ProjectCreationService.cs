using AgentStudio.QualityStudio;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Registry;

/// <summary>Shared project onboarding for the registry and benchmark runs.</summary>
internal sealed class ProjectCreationService(ProjectRegistry projects, WorkspaceRegistry workspaces,
    WorkspaceManagementService workspaceManagement, TaskScannerService scanner, TaskWatcherService watcher,
    AgentStudio.Runner.TaskRunnerService runners, AgentStudio.Projects.ProjectSettingsService projectSettings,
    ClientIdentityStore clients, WikiContentCache wikiContentCache,
    AgentStudio.Projects.ProjectDefinitionProposalService definitionProposals,
    IProjectRepositoryProvisioner repositoryProvisioner,
    AgentStudio.Runner.BuildProfileValidationService profileValidation,
    TaskMutationService taskMutations, QualityStudioRegistrationReconciler qualityReconciler,
    ILoggerFactory loggerFactory, IConfiguration configuration)
{
    internal async Task<IResult> CreateAsync(RegistryCreateProjectRequest body, HttpContext context,
        CancellationToken cancellationToken, bool benchmark = false)
    {
        var onboardingStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        if (body == null)
            return Results.BadRequest(new { error = "body required" });
        var creatingActor = (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User;
        if (SecurityProfiles.IsNetworked(configuration) && creatingActor?.Role != StudioRoles.Owner && !benchmark
            && (!string.IsNullOrWhiteSpace(body.RepositoryUrl) || body.CreateRepository is not null
                || !string.IsNullOrWhiteSpace(body.RepositoryPath)
                || !string.IsNullOrWhiteSpace(body.RootPath)))
            return Results.Json(new { error = "owner-required" }, statusCode: StatusCodes.Status403Forbidden);
        if (string.IsNullOrWhiteSpace(body.WorkspaceId))
            return Results.BadRequest(new { error = "workspaceId is required" });
        if (workspaces.Find(body.WorkspaceId) == null)
            return Results.NotFound(new { error = $"Unknown workspaceId '{body.WorkspaceId}'" });
        var sourceType = string.IsNullOrWhiteSpace(body.SourceType) ? ProjectSourceTypes.LocalFolder : body.SourceType.Trim();
        if (!string.Equals(sourceType, ProjectSourceTypes.LocalFolder, StringComparison.Ordinal))
            return Results.BadRequest(new { error = $"sourceType '{sourceType}' is not supported" });

        string displayName;
        try { displayName = ProjectRegistry.ValidateDisplayName(body.DisplayName); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        var allProjects = projects.List();
        if (allProjects.Any(project => string.Equals(
                project.DisplayName, displayName, StringComparison.OrdinalIgnoreCase)))
            return Results.Conflict(new { error = $"displayName '{displayName}' is already used." });
        var existingCodes = allProjects.Select(p => p.ShortCode);
        var shortCode = string.IsNullOrWhiteSpace(body.ShortCode)
            ? ShortCodeGenerator.Derive(displayName, existingCodes)
            : body.ShortCode.Trim().ToUpperInvariant();
        if (!ShortCodeGenerator.ValidateFormat(shortCode))
            return Results.BadRequest(new { error = "shortCode must be 2-6 chars, start with A-Z, and use A-Z or 0-9" });
        if (allProjects.Any(p => string.Equals(p.ShortCode, shortCode, StringComparison.OrdinalIgnoreCase)))
            return Results.Conflict(new { error = $"shortCode '{shortCode}' is already used." });

        if (body.CreateRepository is { } createRepository)
        {
            var repositoryError = ProjectRepositoryTemplates.Validate(createRepository);
            if (repositoryError is not null) return Results.BadRequest(new { error = repositoryError });
            if (!string.IsNullOrWhiteSpace(body.RepositoryPath) || !string.IsNullOrWhiteSpace(body.RepositoryUrl)
                || !string.IsNullOrWhiteSpace(body.RootPath))
                return Results.BadRequest(new { error = "Do not supply an existing repository path or URL when creating a repository." });
        }

        string? executionRunner;
        try { executionRunner = ExecutionRunnerAssignment.NormalizeAndValidate(body.ExecutionRunner, clients); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        var role = (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User.Role;
        if (body.ExecutionRunner != null && executionRunner == null
            && !ProjectExecutionSecurityPolicy.MaySelectLocation(
                SecurityProfiles.IsNetworked(configuration), role, "unassigned", ExecutionLocations.Local))
            return Results.Json(new { code = "owner-required", error = "Only the Owner can select local execution in the networked profile." },
                statusCode: StatusCodes.Status403Forbidden);

        string? repositoryUrl;
        try { repositoryUrl = ProjectRegistry.ValidateRepositoryUrl(body.RepositoryUrl); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }

        string? repositoryPath;
        string? rootPath;
        try
        {
            repositoryPath = ProjectRegistry.ValidateRepositoryPath(body.RepositoryPath);
            rootPath = ProjectRegistry.ValidateRootPath(
                string.IsNullOrWhiteSpace(body.RootPath) ? repositoryPath : body.RootPath);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        string id;
        try { id = projects.AllocateNextId(); }
        catch (ProjectPersistenceException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
        }
        var storage = workspaceManagement.CreateProjectStorage(displayName, id);
        if (storage.Outcome == WorkspaceManagementOutcome.BadRequest)
            return Results.BadRequest(new { error = storage.Error });
        if (storage.Outcome == WorkspaceManagementOutcome.Conflict)
            return Results.Conflict(new { error = storage.Error });

        ProvisionedRepository? provisioned = null;
        var clonedCheckout = false;
        if (body.CreateRepository is { } newRepository)
        {
            try
            {
                provisioned = await repositoryProvisioner.CreateAsync(newRepository, cancellationToken);
                repositoryUrl = provisioned.Url;
                repositoryPath = provisioned.CheckoutPath;
                rootPath = provisioned.CheckoutPath;
            }
            catch (RepositoryProvisioningException ex)
            {
                workspaceManagement.DeleteProjectStorage(storage.Entry!.Path);
                return ex.Code == "name-taken"
                    ? Results.Conflict(new { error = ex.Message, code = ex.Code })
                    : Results.BadRequest(new { error = ex.Message, code = ex.Code });
            }
            catch (OperationCanceledException)
            {
                workspaceManagement.DeleteProjectStorage(storage.Entry!.Path);
                throw;
            }
            catch (Exception ex)
            {
                workspaceManagement.DeleteProjectStorage(storage.Entry!.Path);
                loggerFactory.CreateLogger("ProjectCreate").LogError(
                    "Repository provisioning failed for {Owner}/{Name} ({FailureType})",
                    newRepository.Owner, newRepository.Name, ex.GetType().Name);
                return Results.Problem("Repository setup failed. Check the Studio host and retry.", statusCode: 500);
            }
        }
        else if (SecurityProfiles.IsNetworked(configuration) && repositoryUrl is not null
            && repositoryPath is null)
        {
            if (rootPath is not null)
            {
                workspaceManagement.DeleteProjectStorage(storage.Entry!.Path);
                return Results.BadRequest(new { error =
                    "Leave working directory empty when Studio clones the repository URL. Set a repository subdirectory after registration." });
            }
            try
            {
                repositoryPath = await NetworkedRepositoryCheckout.CloneAsync(
                    repositoryUrl, storage.Entry!.Path, id, cancellationToken);
                rootPath ??= repositoryPath;
                clonedCheckout = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                workspaceManagement.DeleteProjectStorage(storage.Entry!.Path);
                loggerFactory.CreateLogger("ProjectCreate").LogWarning(ex,
                    "Server checkout could not be created for {ProjectId}", id);
                return Results.BadRequest(new { code = "server-checkout-required",
                    error = "The Studio server could not clone this repository. Give the server Git access to the URL, or supply an existing server checkout path, then register the project again." });
            }
        }

        var record = new ProjectRecord
        {
            Id = id,
            SourceType = sourceType,
            DisplayName = displayName,
            ShortCode = shortCode,
            WorkspaceId = body.WorkspaceId.Trim(),
            Color = string.IsNullOrWhiteSpace(body.Color) ? null : body.Color.Trim(),
            CliDefault = string.IsNullOrWhiteSpace(body.CliDefault) ? null : body.CliDefault.Trim(),
            ModelDefault = string.IsNullOrWhiteSpace(body.ModelDefault) ? null : body.ModelDefault.Trim(),
            SortOrder = allProjects.Count,
            NextTaskKeySeq = 1,
            NextWorkbenchKeySeq = 1,
            StorageLocation = storage.Entry?.Path ?? "",
            RepositoryPath = repositoryPath,
            RootPath = rootPath,
            Urls = repositoryUrl == null
                ? []
                : [new ProjectUrlRecord { Id = "repo", Label = "Repository", Url = repositoryUrl, SortOrder = 0 }],
            Archived = false,
            CreatedAt = DateTime.UtcNow,
        };

        ProjectRecord created;
        var appended = false;
        try
        {
            created = projects.Append(record, creatingActor, benchmark);
            appended = true;
            if (benchmark)
            {
                projectSettings.SetExecutionSettings(created.DisplayName, PickupModes.Paused,
                    executionRunner ?? ExecutionLocations.Local, executionRunner is not null);
            }
            else if (executionRunner != null)
            {
                projectSettings.RekeyProject(
                    created.DisplayName,
                    created.DisplayName,
                    updateExecutionRunner: true,
                    executionRunner: executionRunner,
                    remoteExecutionEnabled: true);
            }
            else if (SecurityProfiles.IsNetworked(configuration))
            {
                projectSettings.SetExecutionSettings(created.DisplayName,
                    PickupModes.Paused, ExecutionLocations.Local, false);
            }
        }
        catch (InvalidOperationException ex)
        {
            CleanupFailedCreate(record, appended, projects, workspaceManagement, loggerFactory);
            if (clonedCheckout) NetworkedRepositoryCheckout.RemoveIfOwned(record);
            if (provisioned is not null)
                await DeleteProvisionedRepositoryAsync(repositoryProvisioner, provisioned, loggerFactory);
            return Results.Conflict(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            CleanupFailedCreate(record, appended, projects, workspaceManagement, loggerFactory);
            if (clonedCheckout) NetworkedRepositoryCheckout.RemoveIfOwned(record);
            if (provisioned is not null)
                await DeleteProvisionedRepositoryAsync(repositoryProvisioner, provisioned, loggerFactory);
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (UnauthorizedAccessException)
        {
            CleanupFailedCreate(record, appended, projects, workspaceManagement, loggerFactory);
            if (clonedCheckout) NetworkedRepositoryCheckout.RemoveIfOwned(record);
            if (provisioned is not null)
                await DeleteProvisionedRepositoryAsync(repositoryProvisioner, provisioned, loggerFactory);
            return Results.Json(new { error = "owner-required" }, statusCode: StatusCodes.Status403Forbidden);
        }
        catch (ProjectPersistenceException ex)
        {
            // Append restores its in-memory snapshot when its own write
            // fails. A later settings failure leaves the record live and
            // must therefore be compensated before deleting its folder.
            var liveRecord = projects.FindById(record.Id);
            CleanupFailedCreate(
                record,
                appended && ReferenceEquals(liveRecord, record),
                projects,
                workspaceManagement,
                loggerFactory);
            if (clonedCheckout) NetworkedRepositoryCheckout.RemoveIfOwned(record);
            if (provisioned is not null)
                await DeleteProvisionedRepositoryAsync(repositoryProvisioner, provisioned, loggerFactory);
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
        }

        if (provisioned is not null)
        {
            try
            {
                projectSettings.SetBuildProfile(created.DisplayName, new BuildProfile
                {
                    Stack = "node", InstallCmd = "npm ci", BuildCmds = ["npm run build"],
                    TestCmds = ["npm test"], Lockfiles = ["package-lock.json"],
                });
                var validation = await profileValidation.ValidateAsync(
                    created.DisplayName, provisioned.CheckoutPath, cancellationToken);
                if (!validation.Green)
                    throw new InvalidOperationException($"Template build failed: {validation.Summary}");
            }
            catch (Exception ex)
            {
                projectSettings.SetBuildProfile(created.DisplayName, null);
                CleanupFailedCreate(record, true, projects, workspaceManagement, loggerFactory);
                await DeleteProvisionedRepositoryAsync(repositoryProvisioner, provisioned, loggerFactory);
                if (ex is OperationCanceledException) throw;
                return Results.Problem("Repository setup did not finish. Check the template build validation and retry.", statusCode: 500);
            }
        }

        var liveEntry = scanner.GetWatchPaths().First(entry =>
            string.Equals(entry.Path, created.StorageLocation, StringComparison.OrdinalIgnoreCase));
        watcher.EnsureWatching(liveEntry);
        wikiContentCache.Preload(liveEntry.Name);
        runners.EnsureRunner(liveEntry);
        var proposalTaskId = benchmark ? null : definitionProposals.CreateCard(created.DisplayName);
        if (provisioned is not null && !benchmark)
        {
            var firstCard = taskMutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
            {
                Project = created.DisplayName,
                WatchPath = liveEntry.Path,
                Title = "Hello world change",
                PromptMarkdown = "Make a small visible hello world change in the generated app. Update its test and run npm test and npm run build.",
                TargetState = TaskStates.Preparation,
                Mode = TaskModes.Coding,
                TaskType = TaskTypes.Feature,
                CreationSource = TimelineActors.Orchestrator,
                CreatedBy = "Agent Studio",
            });
            if (firstCard is null)
                loggerFactory.CreateLogger("ProjectCreate").LogWarning(
                    "First card could not be offered for project {Project}", created.Id);
        }
        var onboardingDurationMs = (long)System.Diagnostics.Stopwatch
            .GetElapsedTime(onboardingStarted).TotalMilliseconds;
        loggerFactory.CreateLogger("ProjectCreate").LogInformation(
            "project-onboarded id={Id} workspaceId={WorkspaceId} storage={Storage} repository={Repository} runner={Runner} preparationProposal={PreparationProposal} durationMs={DurationMs} questions={Questions} manualSteps={ManualSteps}",
            created.Id, created.WorkspaceId, created.StorageLocation,
            created.RepositoryPath ?? repositoryUrl ?? "(none)", executionRunner ?? "local",
            proposalTaskId ?? "unavailable", onboardingDurationMs, 0, 0);
        // The hosted reconciler performs remote work after creation returns.
        qualityReconciler.Queue(created.Id);
        return Results.Created($"/api/projects/{created.Id}", ProjectSummary.From(created));
    }

    private static async Task DeleteProvisionedRepositoryAsync(
        IProjectRepositoryProvisioner provisioner, ProvisionedRepository repository, ILoggerFactory loggerFactory)
    {
        using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await provisioner.DeleteAsync(repository, cleanupTimeout.Token); }
        catch (Exception ex)
        {
            loggerFactory.CreateLogger("ProjectCreate").LogCritical(
                "project-create-repository-cleanup-failed repository={Repository} failureType={FailureType}",
                repository.Url, ex.GetType().Name);
        }
    }

    private static void CleanupFailedCreate(
        ProjectRecord record,
        bool appended,
        ProjectRegistry projects,
        WorkspaceManagementService workspaceManagement,
        ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger("ProjectCreate");
        if (appended)
        {
            try { projects.RollbackAppend(record); }
            catch (Exception ex)
            {
                logger.LogCritical(ex,
                    "project-create-registry-compensation-failed id={Id} storage={Storage}",
                    record.Id, record.StorageLocation);
            }
        }

        var cleanup = workspaceManagement.DeleteProjectStorage(record.StorageLocation);
        if (cleanup.Outcome != WorkspaceManagementOutcome.Ok)
        {
            logger.LogCritical(
                "project-create-storage-cleanup-failed id={Id} storage={Storage} error={Error}",
                record.Id, record.StorageLocation, cleanup.Error);
        }
    }
}
