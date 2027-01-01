using AgentStudio.Deploy;
using AgentStudio.Benchmarks;
using AgentStudio.Security;
using AgentStudio.Secrets;
using AgentStudio.Telemetry;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Management;
using AgentStudio.Registry;
using AgentStudio.Git;
using AgentStudio.Runner;
using AgentStudio.Host;
using AgentStudio.Diagnostics;
using AgentStudio.Shared;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using System.Net.Http.Json;

namespace AgentStudio.Projects;

public static class ProjectOperatorDashboardEndpoints
{
    private sealed record PlacementClaimsResponse(IReadOnlyList<PlacementShadowReceipt>? Receipts, string? ProjectId);

    private static async Task<T?> ReadPlacementAuthorityAsync<T>(HttpClient client, string route,
        CancellationToken deadline, CancellationToken requestAborted) where T : class
    {
        try
        {
            return await client.GetFromJsonAsync<T>(route, deadline);
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            && !requestAborted.IsCancellationRequested)
        {
            SilentCatch.Warn(ex, "Work placement: Task Server evidence unavailable");
            return null;
        }
    }

    public static void MapProjectOperatorDashboardEndpoints(this WebApplication app)
    {
        app.MapProjectIntegrationConflictEndpoints();
        // AGT-3954: the projection is cached and refreshed in the background by
        // StructureSnapshotService. A request reads the cache; it never rebuilds
        // the structure per client and never asks a host.
        app.MapGet("/api/v1/operations/structure", async Task<IResult> (HttpContext context, string? scope, string? environment,
            ProjectRegistry projects, StructureSnapshotService structure, CancellationToken cancellationToken) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (scope is not null && scope != "workspace" && !scope.StartsWith("project:", StringComparison.Ordinal))
                return Results.BadRequest(new { error = "scope must be workspace or project:{id}." });
            var projectId = scope?.StartsWith("project:", StringComparison.Ordinal) == true ? scope[8..] : null;
            if (projectId is not null)
            {
                var project = projects.FindByIdOrDisplayName(projectId);
                if (project is null) return Results.NotFound();
                projectId = project.Id;
            }
            var read = await structure.ReadAsync(projectId, string.IsNullOrWhiteSpace(environment) ? null : environment,
                cancellationToken);
            if (read.Response is not { } response)
                return Results.Problem(read.Error ?? "Structure is unavailable.", statusCode: 503);
            // The revision is the entity tag: a view that already holds it gets 304 and keeps its nodes.
            var tag = $"\"{response.Revision}\"";
            context.Response.Headers.ETag = tag;
            return context.Request.Headers.IfNoneMatch.ToString() == tag
                ? Results.StatusCode(StatusCodes.Status304NotModified)
                : Results.Ok(response);
        });

        app.MapGet("/api/v1/operations/structure/execution", IResult (
            HttpContext context, string? project, ProjectRegistry projects, StructureSnapshotService structure) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            // Visibility is evaluated on every read, including older frames and project filters.
            var visibility = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            bool Visible(string id)
            {
                if (!visibility.TryGetValue(id, out var allowed))
                    visibility[id] = allowed = ProjectAccessAuthorization.AllowsTasks(context, [id], IamPermissions.ProjectRead, projects);
                return allowed;
            }

            string? projectId = null;
            if (!string.IsNullOrWhiteSpace(project))
            {
                var record = projects.FindByIdOrDisplayName(project);
                if (record is null || !Visible(record.Id)) return Results.NotFound();
                projectId = record.Id;
            }
            return Results.Ok(structure.ReadExecution(projectId, Visible));
        });

        app.MapGet("/api/v1/operations/structure/work-placement", async Task<IResult> (
            HttpContext context, string? project, string? host, ProjectRegistry projects, ProjectSettingsService projectSettings,
            StructureSnapshotService structure, IConfiguration configuration, ClaimedGateCanaryLedger canary,
            GateSlotUsageTracker gateSlots, IHttpClientFactory clients, TimeProvider clock, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var read = await structure.ReadAsync(null, null, ct);
            if (read.Response is not { } response)
                return Results.Problem(read.Error ?? "Structure is unavailable.", statusCode: 503);
            var inputs = await structure.InputsAsync(ct);
            var remote = TaskServerPlaneProxy.IsConfigured(configuration);
            var mode = GateTransportSelectionPolicy.Mode(configuration, remote);
            var canaryProjects = GateTransportSelectionPolicy.CanaryProjects(configuration);
            var passed = canary.Passed;
            bool UsesClaimedGate(string? name) => GateTransportSelectionPolicy.Decide(mode, "merge-into-develop-build-gate",
                name, canaryProjects, passed).Route == GateTransportRoute.Claimed;
            var locations = projects.List().Where(item => !item.Archived)
                .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(item => new WorkPlacementProject(item.Id, item.DisplayName,
                    ProjectExecutionPolicy.ResolveExecutionLocation(projectSettings.Get(item.DisplayName)),
                    UsesClaimedGate(item.DisplayName))).ToArray();
            var sshSlots = gateSlots.ReportedOrLocalSnapshot();
            var settings = new WorkPlacementSettings(mode, UsesClaimedGate(null),
                ClaimedBatchGateRunner.Mode(configuration) == ClaimedBatchGateRunner.ExecutionMode,
                sshSlots.Total, SecurityProfiles.IsLocal(configuration), null, null,
                !string.IsNullOrWhiteSpace(inputs.Context.Installation?.GateSshHost), SshBusy: sshSlots.Busy);
            var now = clock.GetUtcNow().UtcDateTime;
            var placement = WorkPlacementProjection.Prepare(response, inputs.Hosts, inputs.Context.Studio?.MachineId,
                locations, project, settings, now, host);
            if (!remote)
                return Results.Ok(placement.Build(settings, null));

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            using var client = clients.CreateClient(TaskServerPlaneProxy.ClientName);
            var modesRead = ReadPlacementAuthorityAsync<WorkPlacementModesDto>(client,
                "/api/v1/management/work-placement-modes", deadline.Token, ct);
            var accountsRead = ReadPlacementAuthorityAsync<ProviderAccountBindingDto[]>(client,
                "/api/v1/management/provider-account-bindings", deadline.Token, ct);
            var claimsRead = Task.FromResult<PlacementClaimsResponse?>(null);
            if (placement.Coding.Length > 0 && placement.Project is { } selectedProject)
            {
                var route = QueryHelpers.AddQueryString("/api/v1/hosts/placement-shadow",
                    new Dictionary<string, StringValues>
                    {
                        ["projectId"] = selectedProject.Id,
                        ["projectName"] = selectedProject.Name,
                        ["runnerIds"] = placement.Coding.Select(report => report.RunnerId).Distinct(StringComparer.Ordinal).ToArray(),
                        ["observedSince"] = $"{placement.ClaimObservationStart:O}",
                        ["observedThrough"] = $"{now:O}",
                    });
                claimsRead = ReadPlacementAuthorityAsync<PlacementClaimsResponse>(client, route, deadline.Token, ct);
            }
            await Task.WhenAll(modesRead, accountsRead, claimsRead);
            var modes = await modesRead;
            var claims = await claimsRead;
            return Results.Ok(placement.Build(settings with
            {
                PlacementMode = modes?.DynamicPlacementMode,
                GateAdmissionMode = modes?.GateAdmissionMode,
                AttemptCredentialCanary = modes?.AttemptCredentialCanaryEnabled,
                PlacementCanaryHosts = modes?.DynamicPlacementCanaryHostIds,
                PlacementCanaryProjectId = modes?.DynamicPlacementCanaryProjectId,
                GateCanaryHosts = modes?.GateGrantCanaryHostIds,
                AccountAwareAdmission = modes?.AccountAwareAdmission,
            }, new(await accountsRead, claims?.Receipts, claims?.ProjectId)));
        });

        app.MapGet("/api/v1/operations/structure/library", async (StructureLibraryService library,
            CancellationToken ct) => Results.Ok(await library.ReadAsync(false, ct)));
        app.MapPost("/api/v1/operations/structure/library/refresh", async (StructureLibraryService library,
            CancellationToken ct) => Results.Ok(await library.ReadAsync(true, ct)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Preview);

        app.MapGet("/api/environment/flow", (EnvironmentFlowService flow) =>
            Results.Ok(flow.Build()));

        // BD-1: a green integration build becomes an immutable release and
        // starts the automatic Staging phase of the standard lifecycle.
        app.MapPost("/api/deploy/gate-releases", async (HttpContext context, GateArtifactRequest request,
            ProjectEnvironmentService environments, DeployService deploy, IConfiguration configuration,
            AccessSecurityStore security, ReleaseCandidateGate gate, DeployStore store, TimeProvider clock,
            CancellationToken ct) =>
        {
            var builder = RunnerCredential(context, configuration, security);
            if (builder is null || !builder.Scopes.Contains(RunnerScopes.Release))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            ReleaseCandidateGateResult candidate;
            try { candidate = await gate.InspectAsync(request.Project, request.Commit, ct); }
            catch (HttpRequestException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
            // F2: a refusal stays visible in the Deploy area until a release is created.
            if (candidate.Project.Length > 0)
                store.SaveReleaseRefusal(candidate.Project, candidate.Allowed ? null
                    : new ReleaseGateRefusal(candidate.CommitSha, candidate.Mode, candidate.Error!,
                        candidate.NextStep, clock.GetUtcNow()));
            if (candidate.Mode == "invalid")
                return Results.BadRequest(new { error = candidate.Error, nextStep = candidate.NextStep });
            if (!candidate.Allowed) return Results.Conflict(new { error = candidate.Error, nextStep = candidate.NextStep });
            return DeployEndpoints.QuotaRefusable(() => environments.RegisterGateArtifact(
                request.Project, request.Artifact, request.Commit, builder.RunnerId)
                ? ReleaseCreated(deploy.CreateRelease(request.Project, request.Artifact, request.Commit, "release-gate",
                        request.VersionTag, request.Branch, request.Channel,
                        preDeliveryVerdict: candidate.Verdict),
                    "Gate artifact or environment declarations are invalid.")
                : Results.BadRequest(new { error = "Gate artifact or environment declarations are invalid." }));
        })
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        app.MapGet("/api/runner/release-candidates/{project}/{commit}", async (HttpContext context,
            string project, string commit, IConfiguration configuration, AccessSecurityStore security,
            ReleaseCandidateGate gate, CancellationToken ct) =>
        {
            var builder = RunnerCredential(context, configuration, security);
            if (builder is null || !builder.Scopes.Contains(RunnerScopes.Release))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try { return Results.Ok(await gate.InspectAsync(project, commit, ct)); }
            catch (HttpRequestException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        });

        app.MapPut("/api/runner/release-suite-verdicts", async (HttpContext context,
            TestRuns.PublishReleaseSuiteRequest verdict, IConfiguration configuration, AccessSecurityStore security,
            ReleaseCandidateGate gate, CancellationToken ct) =>
        {
            var builder = RunnerCredential(context, configuration, security);
            if (builder is null || !builder.Scopes.Contains(RunnerScopes.Release))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                var publication = await gate.PublishAsync(verdict, ct);
                return publication.HistoryStored ? Results.Ok(publication.Verdict)
                    : Results.Accepted(value: publication.Verdict);
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (HttpRequestException) { return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        // F4: each environment names its run host and whether that host is reachable.
        app.MapGet("/api/projects/{projectName}/environments", (string projectName,
            ProjectEnvironmentService environments, RunHostDirectory runHosts) => environments.Read(projectName) is { } value
                ? Results.Ok(runHosts.Attach(value)) : Results.NotFound());

        app.MapGet("/api/deploy/run-hosts", (RunHostDirectory runHosts) => Results.Ok(runHosts.List()));

        app.MapGet("/api/projects/{projectName}/previews/{cardKey}/screenshot", (
            HttpContext context, string projectName, string cardKey,
            ProjectEnvironmentService environments, ProjectRegistry projects) =>
        {
            var project = projects.FindByIdOrDisplayName(projectName) ?? projects.FindByShortCode(projectName);
            if (project is null) return Results.NotFound();
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                && !ProjectAccessAuthorization.Allows(human.User, project.Id, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            return environments.PreviewScreenshotPath(projectName, cardKey) is { } path
                ? Results.File(path, "image/png") : Results.NotFound();
        });

        app.MapPost("/api/projects/{projectName}/environments/releases", (HttpContext context, string projectName,
            ReleaseArtifactRequest request, DeployService deploy) =>
            DeployEndpoints.QuotaRefusable(() => ReleaseCreated(deploy.CreateRelease(projectName, request.Artifact, request.Commit,
                DeployEndpoints.Actor(context, projectName).Id, request.VersionTag, request.Branch,
                request.Channel, DeployEndpoints.Actor(context, projectName).IsApprover),
                "Artifact, commit, or stage and production declarations are invalid.")))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        // The access boundary admits scoped human Approvers; DeployService
        // decides each production approval again in the standard lifecycle.
        app.MapPost("/api/projects/{projectName}/environments/promotions/approve", async (
            HttpContext context, string projectName, PromotionDecisionRequest request, DeployService deploy,
            DeploySecretReadiness readiness, CancellationToken ct) =>
            await DeployEndpoints.WithSecretPreflight(readiness, projectName,
                DeployEndpoints.Actor(context, projectName).IsApprover
                    && deploy.PendingPromotionRunId(projectName, request.Artifact) is { } runId
                    ? deploy.SecretDemandForRun(projectName, runId) : null,
                request.ConfirmMissingSecrets,
                missing => DeployEndpoints.QuotaRefusable(() => DecidePromotion(context, projectName, request,
                    approve: true, deploy, missing)), ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        app.MapPost("/api/projects/{projectName}/environments/promotions/reject", (
            HttpContext context, string projectName, PromotionDecisionRequest request, DeployService deploy) =>
            DeployEndpoints.QuotaRefusable(() => DecidePromotion(context, projectName, request, approve: false, deploy)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        app.MapPost("/api/projects/{projectName}/environments/{environmentId}/rollback", (
            HttpContext context, string projectName, string environmentId, DeployService deploy) =>
        {
            var actor = DeployEndpoints.Actor(context, projectName);
            if (!actor.IsApprover && deploy.Environments(projectName)?.FirstOrDefault(item => item.Id == environmentId)
                    is { } environment && StandardLifecyclePolicy.RequiresApproval(environment))
                return ApprovalRequired();
            return DeployEndpoints.QuotaRefusable(() => deploy.RollbackEnvironment(projectName, environmentId, actor) switch
            {
                { Kind: DeployOutcomeKind.Ok } => Results.Accepted(),
                { Kind: DeployOutcomeKind.NotFound } refused => Results.NotFound(new { error = refused.Error }),
                { Kind: DeployOutcomeKind.Forbidden } refused => Results.Json(new { error = refused.Error },
                    statusCode: StatusCodes.Status403Forbidden),
                var refused => Results.Conflict(new { error = refused.Error }),
            });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        app.MapPost("/api/projects/{projectName}/environments/{environmentId}/stop", (
            HttpContext context, string projectName, string environmentId, ProjectEnvironmentService environments) =>
            // The host stops the environment; it stays running and counted until the host acknowledges.
            environments.Stop(projectName, environmentId, DeployEndpoints.Actor(context, projectName).Id)
                ? Results.Accepted() : Results.Conflict(new { error = "The environment is not deployed, is already stopped or has a stop pending." }))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        // IP-1: a production or stage environment that is no longer placed on
        // its run target waits here for the operator's decision.
        app.MapPost("/api/projects/{projectName}/environments/{environmentId}/run-target-removal/confirm", (
            HttpContext context, string projectName, string environmentId, RunTargetRemovalConfirmRequest? request,
            ProjectEnvironmentService environments) =>
            environments.ConfirmRunTargetRemoval(projectName, environmentId, request?.HostId,
                AccessSecurityMiddleware.ActorId(context, "local-operator"))
                ? Results.Accepted() : Results.Conflict(new { error = "No removal is pending for this environment." }))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        app.MapPut("/api/projects/{projectName}/run-target-domain-suffixes", (string projectName,
            RunTargetDomainSuffixesRequest request, ProjectSettingsService settings, TaskScannerService scanner) =>
        {
            if (!scanner.GetWatchPaths().Any(item => string.Equals(item.Name, projectName, StringComparison.OrdinalIgnoreCase)))
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            if (RunTargetDesiredStatePolicy.NormalizeDomainSuffixes(request.Suffixes) is not { } suffixes)
                return Results.BadRequest(new { error = "Every suffix must be a domain such as example.com." });
            settings.SetRunTargetDomainSuffixes(projectName, suffixes);
            return Results.Ok(new { suffixes });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        app.MapPost("/api/deploy/jobs/claim", async (HttpContext context, DeployClaimRequest request,
            ProjectEnvironmentService environments, DeployService deploy, RunbookService runbooks,
            ProjectSecretBindings bindings, AccessSecurityStore security, DeployTelemetryCredentials telemetry, BenchUsageReader usageReader,
            RunHostDirectory runHosts, ProjectRegistry projects, IConfiguration configuration, CancellationToken ct) =>
        {
            // F6: the credential must belong to the claimed host on every profile, before
            // a lease exists, so a mismatch cannot surface only at secret resolution.
            if (DeployClaimRefusal(context, request.HostId, configuration, security) is { } refused) return refused;
            // F4: a run host deploys only the projects its credential is bound to.
            var job = environments.Claim(request.HostId, requireVerifiedRelease: true,
                project => RunnerProjectBinding.Allows(context, project, projects), jobId: request.JobId,
                runbookCapability: request.RunbookCapability, hostBinary: request.HostBinary,
                sshCredentialCapability: request.SshCredentialCapability,
                federatedDeployCapability: request.FederatedDeployCapability, previewOnly: request.PreviewOnly);
            runHosts.RecordContact(RunnerCredential(context, configuration, security),
                job is null ? DeployHostContact.Poll : DeployHostContact.Claim);
            var endpoint = TelemetryEndpoints.RequestEndpoint(context);
            return await CompleteClaimAsync(job, project =>
            {
                deploy.SyncAfterHostCall(project);
                runbooks.SyncAfterHostCall(project);
            }, bindings, ct, (claimed, token) => telemetry.PrepareClaimAsync(claimed, endpoint, token), usageReader.EnsureAsync);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);

        app.MapPost("/api/deploy/jobs/{project}/{jobId}/report", (HttpContext context, string project, string jobId,
            DeployReportRequest request, ProjectEnvironmentService environments, DeployService deploy,
            RunbookService runbooks, AccessSecurityStore security, RunHostDirectory runHosts, IConfiguration configuration) =>
        {
            if (!environments.Report(project, jobId, request, requireVerifiedRelease: true)) return Results.Conflict();
            runHosts.RecordContact(RunnerCredential(context, configuration, security), DeployHostContact.Report);
            deploy.SyncAfterHostCall(project);
            runbooks.SyncAfterHostCall(project);
            return Results.Ok();
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        app.MapGet("/api/deploy/jobs/{project}/{jobId}/artifact", (HttpContext context, string project, string jobId,
            ProjectEnvironmentService environments, DeployStore releases, ReleaseArtifactRegistry registry,
            IConfiguration configuration, AccessSecurityStore security) =>
        {
            var principal = RunnerCredential(context, configuration, security);
            if (principal is null || !principal.Scopes.Contains(RunnerScopes.Deploy))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var lease = context.Request.Headers["X-Deploy-Lease"].ToString();
            var claim = environments.FindClaimedJobVerification(project, jobId, lease, requireVerifiedRelease: true);
            if (claim.Retryable) return RegistryUnavailable();
            var job = claim.Job;
            if (job is null || !DeployHostIdentity.Belongs(principal, job.HostId, security.DeployHostRunnerId(job.HostId)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                var record = releases.ReadReleaseRecords(project).SingleOrDefault(item =>
                    item.Release.Id == job.ReleaseId
                    && item.Release.ArtifactDigests.Contains(job.Artifact, StringComparer.Ordinal)
                    && item.Environments.Any(environment => environment.Id == job.EnvironmentId
                        && environment.Template == job.Template));
                if (record is null) return Results.Conflict(new { error = "The deploy job has no release." });
                var template = ProjectEnvironmentService.ArtifactTemplate(job.Template, job.SshSteps);
                var provenance = template is null ? null : registry.VerifiedForDeployment(project,
                    record.Release.CommitSha, job.Artifact, template);
                if (provenance is null) return Results.Conflict(new { error = "Artifact provenance is unverified." });
                if (context.Request.Query.ContainsKey("content"))
                {
                    var path = registry.VerifiedBlob(provenance);
                    return path is null ? Results.Conflict(new { error = "Artifact content is unavailable." })
                        : Results.File(path, "application/octet-stream");
                }
                return Results.Ok(provenance);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return RegistryUnavailable();
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);

        // IP-1 run-target role: the host polls; Studio never dials in.
        // AGT-3877: managed database credentials exist before the host may resolve them.
        app.MapGet("/api/deploy/run-targets/{hostId}/desired-state", async (HttpContext context, string hostId,
            ProjectEnvironmentService environments, ManagedDatabaseCredentials credentials, BenchUsageReader usageReader,
            AccessSecurityStore security, RunHostDirectory runHosts, IConfiguration configuration, CancellationToken ct) =>
        {
            if (RunTargetCallerDenied(context, hostId, configuration)) return RunTargetForbidden();
            RecordRunTargetContact(context, hostId, configuration, security, runHosts, DeployHostContact.Poll);
            await ManagedDatabaseEndpoints.QuietlyAsync(context, () => credentials.EnsureForHostAsync(hostId, ct));
            return Results.Ok(await usageReader.PrepareDesiredStateAsync(environments.DesiredState(hostId), ct));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);

        app.MapPost("/api/deploy/run-targets/{hostId}/observed-state", async (HttpContext context, string hostId,
            RunTargetObservedReport report, ProjectEnvironmentService environments,
            ManagedDatabaseCredentials credentials, ManagedDatabaseMetrics metrics, OrchestratorLog activity,
            IConfiguration configuration, AccessSecurityStore security, RunHostDirectory runHosts,
            CancellationToken ct) =>
        {
            if (RunTargetCallerDenied(context, hostId, configuration)) return RunTargetForbidden();
            RecordRunTargetContact(context, hostId, configuration, security, runHosts, DeployHostContact.Report);
            var measured = new List<(string Project, ManagedDatabaseRecord Record)>();
            var accepted = environments.RecordObserved(hostId, report, measured);
            environments.PublishRuntimeIncidentEvents(activity, (report.Environments ?? []).Select(item => item.Project));
            // AGT-3878: database size and connections reach the environment's operations intake.
            metrics.Publish(measured);
            await ManagedDatabaseEndpoints.QuietlyAsync(context, () => credentials.RetireDeletedAsync(ct));
            return Results.Ok(new { accepted });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        app.MapGet("/api/deploy/hosts/{hostId}/containers", (HttpContext context, string hostId,
            ProjectEnvironmentService environments, IConfiguration configuration) =>
            RunTargetCallerDenied(context, hostId, configuration) ? RunTargetForbidden()
                : Results.Ok(environments.ContainerTargets(hostId)))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);

        app.MapPost("/api/deploy/hosts/{hostId}/observed-state", (HttpContext context, string hostId,
            RunTargetObservedReport report, ProjectEnvironmentService environments, OrchestratorLog activity,
            IConfiguration configuration) =>
        {
            if (RunTargetCallerDenied(context, hostId, configuration)) return RunTargetForbidden();
            var accepted = environments.RecordObserved(hostId, report);
            environments.PublishRuntimeIncidentEvents(activity, (report.Environments ?? []).Select(item => item.Project));
            return Results.Ok(new { accepted });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        app.MapPost("/api/deploy/jobs/{project}/{jobId}/log", (string project, string jobId,
            DeployStepLogRequest request, DeployService deploy) =>
            deploy.AppendHostStepLog(project, jobId, request) ? Results.Ok() : Results.Conflict())
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        // A long deploy renews its lease; the renewal keeps the run host reachable meanwhile.
        app.MapPost("/api/deploy/jobs/{project}/{jobId}/renew", (HttpContext context, string project, string jobId,
            DeployLeaseRequest request, ProjectEnvironmentService environments, AccessSecurityStore security,
            RunHostDirectory runHosts, IConfiguration configuration) =>
        {
            if (!environments.RenewClaim(project, jobId, request.LeaseToken)) return Results.Conflict();
            runHosts.RecordContact(RunnerCredential(context, configuration, security), DeployHostContact.Poll);
            return Results.Ok();
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        app.MapGet("/api/projects/{projectName}/throughput", (
            string projectName,
            ProjectThroughputService throughput) =>
        {
            var summary = throughput.Build(projectName);
            return summary is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(summary);
        });

        app.MapGet("/api/projects/{projectName}/deployment/summary", (
            string projectName,
            ProjectDeploymentSummaryService deployments) =>
        {
            var summary = deployments.Build(projectName);
            return summary is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(summary);
        });

        app.MapPost("/api/projects/{projectName}/deployment/compile", (
            string projectName,
            CompileDeploymentPromptRequest request,
            ProjectDeploymentSummaryService deployments,
            ProjectDeploymentCompiler compiler) =>
        {
            if (deployments.Build(projectName) is null)
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            return Results.Ok(compiler.Compile(request.Prompt));
        });

        app.MapGet("/api/projects/{projectName}/visual-evidence", (
            string projectName,
            bool? refresh,
            ProjectVisualEvidenceService evidence) =>
        {
            var queue = evidence.Build(projectName, refresh == true);
            return queue is null
                ? Results.NotFound(new { error = $"Unknown project '{projectName}'" })
                : Results.Ok(queue);
        });

        app.MapPost("/api/projects/{projectName}/visual-evidence/{itemId}/acknowledge", (
            string projectName,
            string itemId,
            ProjectVisualEvidenceService evidence) =>
        {
            var item = evidence.Acknowledge(projectName, itemId);
            return item is null ? Results.NotFound() : Results.Ok(item);
        });
    }

    /// <param name="telemetry">
    /// Mints the environment's deploy ingest token and adds the intake endpoint
    /// to a job whose environment enables telemetry (M5). The token then goes
    /// through the same secret preflight as the declared references.
    /// </param>
    internal static async Task<IResult> CompleteClaimAsync(DeployJob? job, Action<string> sync,
        ProjectSecretBindings bindings, CancellationToken ct,
        Func<DeployJob, CancellationToken, Task<DeployJob>>? telemetry = null,
        Func<DeployJob, CancellationToken, Task>? benchmarkUsage = null)
    {
        if (job is null) return Results.Ok(job);
        try
        {
            sync(job.Project);
            if (job.FederationTarget is not null || job.RetryStep == "health" || job.RunbookName is not null
                || job.Kind is "preview" or "preview-remove") return Results.Ok(job);
            if (benchmarkUsage is not null) await benchmarkUsage(job, ct);
            if (job.Telemetry is not null && telemetry is not null) job = await telemetry(job, ct);
            var names = PreflightNames(job);
            if (names.Count == 0) return Results.Ok(job);
            var check = await bindings.CheckAsync(job.Project, job.EnvironmentId, names,
                job.EnvironmentKind ?? "production", ct);
            return Results.Ok(job with
            {
                SecretBindings = check.Bindings.ToDictionary(item => item.Name, item => item.Reference, StringComparer.Ordinal),
                MissingSecretRefs = check.Missing,
            });
        }
        catch (Exception)
        {
            // The lease is already claimed. Return a reportable, unusable job
            // without exposing provider or storage exception text to the host.
            var declared = PreflightNames(job);
            var names = declared.Count == 0 ? ["deploy-preflight"] : declared;
            return Results.Ok(job with
            {
                SecretBindings = null,
                MissingSecretRefs = names.Select(name => new MissingSecretReference(name,
                    "secret://" + job.Project + "/" + job.EnvironmentId + "/" + name,
                    job.Project + "/" + job.EnvironmentId, "preflight-unavailable")).ToArray(),
            });
        }
    }

    private static IReadOnlyList<string> PreflightNames(DeployJob job)
        => job.Telemetry is { } telemetry
            ? [.. job.SecretRefs.Append(telemetry.SecretName).Distinct(StringComparer.Ordinal)]
            : job.SecretRefs;

    // Results.Forbid() needs an authentication scheme; Runner credentials are
    // checked by AccessSecurityMiddleware, so answer 403 directly.
    private static IResult RunTargetForbidden() => Results.Json(
        new { error = "A run target may access only its enrolled host identity." }, statusCode: StatusCodes.Status403Forbidden);

    private static void RecordRunTargetContact(HttpContext context, string hostId, IConfiguration configuration,
        AccessSecurityStore security, RunHostDirectory runHosts, DeployHostContact contact)
    {
        if (RunnerCredential(context, configuration, security) is { } host && host.RunnerId == hostId)
            runHosts.RecordContact(host, contact);
    }

    /// <summary>
    /// Null when the caller may claim for <paramref name="hostId"/>. A presented runner
    /// credential must belong to that host on every profile; only the local profile
    /// still admits a claim that presents no runner credential at all.
    /// </summary>
    private static IResult? DeployClaimRefusal(HttpContext context, string hostId, IConfiguration configuration,
        AccessSecurityStore security)
    {
        var principal = RunnerCredential(context, configuration, security);
        if (principal is null)
            return SecurityProfiles.IsNetworked(configuration) || HasBearer(context)
                ? Results.Json(new { error = "A deploy claim needs a valid runner credential.", code = DeployHostIdentity.DeniedCode },
                    statusCode: StatusCodes.Status403Forbidden)
                : null;
        return DeployHostIdentity.Belongs(principal, hostId, security.DeployHostRunnerId(hostId))
            ? null
            : Results.Json(new { error = DeployHostIdentity.Refusal(hostId, principal), code = DeployHostIdentity.DeniedCode },
                statusCode: StatusCodes.Status403Forbidden);
    }

    private static bool HasBearer(HttpContext context)
        => context.Request.Headers.Authorization.Any(value =>
            value?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true);

    private static bool RunTargetCallerDenied(HttpContext context, string hostId, IConfiguration configuration)
        => SecurityProfiles.IsNetworked(configuration)
            && (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not RunnerPrincipal principal
                || principal.RunnerId != hostId);
    /// <summary>
    /// 202 with the release; 409 when the stored releases refuse it (an older
    /// commit than the newest release, with <c>"reason":"superseded"</c>, or an
    /// unreadable declaration snapshot); 400 for every invalid input, as before BD-1.
    /// </summary>
    private static IResult ReleaseCreated(DeployOutcome<Release> outcome, string invalid) => outcome switch
    {
        { Kind: DeployOutcomeKind.Ok } => Results.Accepted(value: outcome.Value),
        { Kind: DeployOutcomeKind.Conflict, Reason: { } reason } => Results.Conflict(new { error = outcome.Error, reason }),
        { Kind: DeployOutcomeKind.Conflict } => Results.Conflict(new { error = outcome.Error }),
        _ => Results.BadRequest(new { error = outcome.Error ?? invalid }),
    };

    private static IResult DecidePromotion(HttpContext context, string project, PromotionDecisionRequest request,
        bool approve, DeployService deploy, IReadOnlyList<string>? confirmedMissingSecrets = null)
    {
        var actor = DeployEndpoints.Actor(context, project);
        if (!actor.IsApprover) return ApprovalRequired();
        return deploy.DecidePromotion(project, request.Artifact, approve, actor, confirmedMissingSecrets) switch
        {
            { Kind: DeployOutcomeKind.Ok } => Results.Ok(),
            { Kind: DeployOutcomeKind.NotFound } => Results.Conflict(new { error = "Promotion is not pending." }),
            { Kind: DeployOutcomeKind.Forbidden } refused => Results.Json(new { error = refused.Error },
                statusCode: StatusCodes.Status403Forbidden),
            var refused => Results.Conflict(new { error = refused.Error }),
        };
    }

    private static IResult ApprovalRequired() => Results.Json(
        new { error = $"Production approval requires the {StandardLifecyclePolicy.ApprovalRoles} role." },
        statusCode: StatusCodes.Status403Forbidden);

    private static IResult RegistryUnavailable() => Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

    private static RunnerPrincipal? RunnerCredential(HttpContext context, IConfiguration configuration,
        AccessSecurityStore security)
    {
        if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal)
            return principal;
        if (SecurityProfiles.IsNetworked(configuration)) return null;
        var authorization = context.Request.Headers.Authorization;
        if (authorization.Count != 1 || authorization[0] is not { } bearer
            || !bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        return security.AuthenticateRunner(bearer["Bearer ".Length..].Trim());
    }
}
