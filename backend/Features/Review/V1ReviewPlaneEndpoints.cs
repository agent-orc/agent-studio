using AgentStudio.OrchestrationDecisions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;
using Microsoft.Extensions.Hosting;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

internal static class ReviewRestartOutcomePolicy
{
    internal static bool IsDefinitiveLoss(Contract.RunnerAttemptAdoption adoption)
        => string.Equals(
            adoption.Kind,
            Contract.RunnerAttemptKinds.Review,
            StringComparison.Ordinal)
           && string.Equals(adoption.Status, "worker-not-reported", StringComparison.Ordinal);
}

/// <summary>
/// Tranche-0 compatibility mount for the versioned Remote Review plane and
/// runner capability advertisements. The monolith remains the single task and
/// AttemptAuthority writer; this adapter translates the published Task Server
/// contracts used by agent-runner.
/// </summary>
public static class V1ReviewPlaneEndpoints
{
    private static readonly object PlanSkewPreparationGate = new();
    private const string LoggerName = "AgentStudio.Runner.V1ReviewPlaneEndpoints";
    internal static int CountPriorAutomaticReissues(string? workspace, string project, string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        return ReviewDecisionOrchestrator.CountReissuesInCurrentChain(
            ReviewDecisionLog.ReadAll(workspace, project), taskId);
    }
    private static readonly ConcurrentDictionary<string, object> ReviewBudgetFollowUpGates =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapV1ReviewPlaneEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1");

        api.MapGet("/protocol", () => Results.Ok(Protocol()));
        api.MapPost("/protocol/compatibility", (Contract.ProtocolCompatibilityRequest request) =>
        {
            var supported = Contract.TaskServerProtocol.Supports(request.ProtocolVersion)
                            && request.ClientKind is "runner" or "review-runner" or Contract.TaskServerProtocol.EngineClientKind;
            var response = new Contract.ProtocolCompatibilityResponse(
                supported,
                Protocol(),
                supported
                    ? null
                    : $"{request.ClientKind} protocol {request.ProtocolVersion} is not supported.");
            return supported
                ? Results.Ok(response)
                : Results.Json(response, statusCode: StatusCodes.Status426UpgradeRequired);
        });

        api.MapPut("/runners/{runnerId}", async (
            HttpContext context,
            string runnerId,
            Contract.RegisterRunnerRequest request,
            V1ReviewExecutorRegistry registry,
            AgentStudio.Clients.ClientIdentityStore clients,
            AttemptAuthorityService authority,
            TaskScannerService scanner,
            OrchestratorChatLog chat,
            ILoggerFactory loggerFactory,
            AgentStudio.Cli.CombinedOneShotJobs oneShotJobs,
            CancellationToken ct) =>
        {
            if (!RunnerMatches(context, runnerId))
                return Results.Unauthorized();
            try
            {
                var logger = loggerFactory.CreateLogger(LoggerName);
                var registration = registry.RegisterWithRestartObservation(runnerId, request);
                var registered = registration.Runner;
                await oneShotJobs.RegisterAsync(runnerId, request, ct);
                clients.RecordSeen(runnerId);
                var adoptions = authority.ReAdoptRunnerAttempts(
                    runnerId,
                    request.HostId,
                    request.InstanceId,
                    request.ActiveAttempts,
                    request.AttemptLeaseTtlSeconds);
                if (registration.ReviewRestartedAt is { } restartedAt)
                {
                    var reportedReviewAttemptIds = (request.ActiveAttempts ?? [])
                        .Where(item => string.Equals(
                            item.Kind,
                            Contract.RunnerAttemptKinds.Review,
                            StringComparison.Ordinal))
                        .Select(item => item.AttemptId)
                        .ToHashSet(StringComparer.Ordinal);
                    var restartObservations = adoptions
                        .Concat(authority.ListReviewAttemptsOwnedByExecutorHost(
                                runnerId,
                                request.HostId)
                            .Where(review => !reportedReviewAttemptIds.Contains(review.AttemptId))
                            .Select(review => new Contract.RunnerAttemptAdoption(
                                Contract.RunnerAttemptKinds.Review,
                                review.AttemptId,
                                review.TaskKey,
                                "worker-not-reported",
                                Message: $"Persisted ReviewAttempt worker for lease instance "
                                         + $"'{review.Lease?.ClientId ?? "unknown"}' was absent from "
                                         + "replacement ActiveAttempts.")))
                        .ToArray();
                    logger.LogWarning(
                        "review-daemon-restarted runner={RunnerId} instance={InstanceId} restartedAt={RestartedAt} reportedAttempts={ReportedAttempts}",
                        runnerId,
                        request.InstanceId,
                        restartedAt,
                        restartObservations.Count(item => string.Equals(
                            item.Kind,
                            Contract.RunnerAttemptKinds.Review,
                            StringComparison.Ordinal)));
                    registry.RecordReviewRestartOutcome(
                        runnerId,
                        request.InstanceId,
                        restartedAt,
                        restartObservations);
                    var lostReviews = restartObservations
                        .Where(ReviewRestartOutcomePolicy.IsDefinitiveLoss)
                        .Select(item => new Contract.ReviewRestartLostAttemptDto(
                            item.AttemptId, item.TaskKey, item.Status))
                        .ToArray();
                    authority.RecordReviewDaemonRestart(
                        runnerId,
                        request.HostId,
                        request.InstanceId,
                        restartedAt,
                        lostReviews.Length,
                        lostReviews);
                    AppendReviewRestartAdvisories(
                        runnerId,
                        request.InstanceId,
                        restartedAt,
                        restartObservations,
                        scanner,
                        chat,
                        logger);
                }
                if (authority.GetReviewDaemonRestart(runnerId, request.InstanceId) is { } durableRestart)
                {
                    registry.RestoreReviewRestartOutcome(
                        runnerId,
                        request.InstanceId,
                        durableRestart.RestartedAt,
                        durableRestart.ReviewsLost);
                }
                if (request.ActiveAttempts is { Count: > 0 })
                {
                    registry.RecordReAdoptedSlots(
                        runnerId,
                        request.InstanceId,
                        adoptions.Count(item => string.Equals(
                            item.Status, "adopted", StringComparison.Ordinal)));
                }
                if (adoptions.Count > 0)
                {
                    logger.LogInformation(
                        "runner-attempt-re-adoption runner={RunnerId} instance={InstanceId} reported={Reported} adopted={Adopted} rejected={Rejected}",
                        runnerId,
                        request.InstanceId,
                        adoptions.Count,
                        adoptions.Count(item => string.Equals(item.Status, "adopted", StringComparison.Ordinal)),
                        adoptions.Count(item => !string.Equals(item.Status, "adopted", StringComparison.Ordinal)));
                }
                return Results.Ok(registered with { AttemptAdoptions = adoptions });
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new Contract.ApiError("invalid-request", exception.Message));
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new Contract.ApiError("runner-role-conflict", exception.Message));
            }
        });

        api.MapPut("/runners/{runnerId}/checkout-read-probe", (
            HttpContext context, string runnerId, Contract.CheckoutReadProbeRequest request,
            V1ReviewExecutorRegistry registry) =>
        {
            if (!RunnerMatches(context, runnerId)) return Results.Unauthorized();
            var token = registry.RenewCheckoutReadProbe(runnerId, request.InstanceId);
            return token is not null
                ? Results.Ok(new Contract.CheckoutReadProbeResponse(token))
                : Results.Conflict(new Contract.ApiError("review-executor-not-registered",
                    "Register this review executor instance before requesting a checkout-read probe."));
        });

        api.MapPost("/runners/{runnerId}/quota/claim", (
            HttpContext context, string runnerId, Contract.HostQuotaClaimRequest request,
            V1ReviewExecutorRegistry registry, Contract.HostQuotaCoordinator quota) =>
        {
            if (!RunnerMatches(context, runnerId)) return Results.Unauthorized();
            var healthy = registry.HealthyQuotaHosts(request.Provider);
            var canProbe = registry.HoldsQuotaCapability(runnerId, request.InstanceId,
                request.Provider, healthyOnly: true);
            return Results.Ok(quota.Claim(runnerId, request, DateTime.UtcNow, canProbe, healthy));
        });

        api.MapPut("/runners/{runnerId}/quota/report", (
            HttpContext context, string runnerId, Contract.HostQuotaReportRequest request,
            V1ReviewExecutorRegistry registry, Contract.HostQuotaCoordinator quota,
            QuotaService quotaService) =>
        {
            if (!RunnerMatches(context, runnerId)) return Results.Unauthorized();
            var holds = registry.HoldsQuotaCapability(runnerId, request.InstanceId,
                request.Provider, healthyOnly: false);
            if (!quota.Report(runnerId, request, DateTime.UtcNow, holds))
                return Results.Conflict(new Contract.ApiError("quota-report-rejected",
                    "Quota probe lease or provider capability is invalid."));
            var reading = quota.Readings().FirstOrDefault(item => item.Provider == request.Provider
                && item.SubscriptionKey == request.SubscriptionKey);
            if (reading is not null) quotaService.IngestHostReading(reading);
            return Results.Ok(new { recorded = true });
        });

        api.MapMethods("/runners/{runnerId}/capabilities", new[] { "POST", "PUT" }, async (
            HttpContext context,
            string runnerId,
            Contract.CapabilityAdvertisementRequest request,
            V1ReviewExecutorRegistry registry,
            AdaptiveReviewParallelismAdvisor reviewParallelism,
            AgentStudio.Clients.ClientIdentityStore clients,
            AgentStudio.Clients.HostTelemetryStore telemetryStore,
            CliQuotaFallbackService quotaRoutes,
            IModelEquivalenceCatalog equivalenceCatalogue,
            AttemptAuthorityService authority,
            TaskScannerService scanner,
            RemoteDispatchRejectionStore dispatchRejections,
            IConfiguration configuration,
            AgentStudio.Cli.CombinedOneShotJobs oneShotJobs,
            CancellationToken ct) =>
        {
            if (!RunnerMatches(context, runnerId))
                return Results.Unauthorized();
            if (!string.Equals(runnerId, request.RunnerId, StringComparison.Ordinal))
                return Results.BadRequest(new Contract.ApiError(
                    "runner-id-mismatch",
                    "Route and capability runner ids differ."));
            try
            {
                request = Contract.HeartbeatPeer.Stamp(request, context.Connection.RemoteIpAddress,
                    context.Request.Scheme, DateTime.UtcNow);
                var codingTasks = request.Capabilities.Any(capability => capability.Key == Contract.CapabilityProtocol.CodingExecutor)
                    ? scanner.ScanAllAutomationJobs() : [];
                var snapshot = registry.AdvertiseCapabilities(runnerId, request) with
                {
                    ConfiguredModelRoutes = (request.Capabilities.Any(capability =>
                            capability.Key == Contract.ReviewCapabilities.ReviewExecutor)
                        ? ReviewConfiguredModelRoutes(authority.ListPendingReviewAttempts(), configuration,
                            quotaRoutes.GetAll().Values)
                        : CodingConfiguredModelRoutes(quotaRoutes.GetAll().Values,
                            codingTasks))
                        .Concat(equivalenceCatalogue.Routes.Select(pair =>
                            new Contract.ConfiguredModelRouteDto(pair.ToCliType, pair.ToModel)))
                        .Distinct().ToArray(),
                };
                dispatchRejections.RefreshModelWaits(codingTasks, runnerId, request.InstanceId, registry);
                // The monolith may already have a provider rejection or a
                // health drain for this model. Mirror its accepted effective
                // status, not the runner's unfiltered claim of readiness.
                var effectiveCapabilities = request.Capabilities.Select(capability =>
                {
                    var effective = snapshot.Capabilities.FirstOrDefault(item =>
                        string.Equals(item.Key, capability.Key, StringComparison.OrdinalIgnoreCase));
                    return effective is null ? capability : capability with
                    {
                        Status = effective.HealthState == Contract.CapabilityHealthStates.Healthy
                            ? effective.AdvertisedStatus : "unavailable",
                        Detail = effective.Detail ?? capability.Detail,
                    };
                }).ToArray();
                var queueSnapshot = await oneShotJobs.AdvertiseAsync(
                    request with { Capabilities = effectiveCapabilities }, ct);
                snapshot = snapshot with
                {
                    ConfiguredModelRoutes = (snapshot.ConfiguredModelRoutes ?? [])
                        .Concat(queueSnapshot.ConfiguredModelRoutes ?? [])
                        .Distinct()
                        .ToArray(),
                };
                clients.RecordSeen(runnerId);
                if (request.Telemetry is { } hostTelemetry)
                {
                    try
                    {
                        telemetryStore.Append(runnerId, new AgentStudio.TaskServer.Contracts.RunnerWire.HostTelemetrySample(
                            hostTelemetry.ObservedAt, hostTelemetry.CpuPercent,
                            hostTelemetry.Load1, hostTelemetry.Load5, hostTelemetry.Load15,
                            hostTelemetry.MemoryUsedBytes, hostTelemetry.MemoryTotalBytes,
                            hostTelemetry.SwapInBytesPerSecond, hostTelemetry.SwapOutBytesPerSecond,
                            hostTelemetry.CpuStealPercent, hostTelemetry.IoWaitPercent,
                            hostTelemetry.CpuCores, hostTelemetry.ActiveSlots,
                            Filesystems: hostTelemetry.Filesystems,
                            SwapUsedBytes: hostTelemetry.SwapUsedBytes, SwapTotalBytes: hostTelemetry.SwapTotalBytes,
                            MemoryAvailableBytes: hostTelemetry.MemoryAvailableBytes,
                            CpuPressureAvg10: hostTelemetry.CpuPressureAvg10,
                            MemoryPressureAvg10: hostTelemetry.MemoryPressureAvg10,
                            IoPressureAvg10: hostTelemetry.IoPressureAvg10));
                    }
                    catch (IOException error) when (AgentStudio.Tasks.HostDiskWriteFailure.IsDiskFull(error))
                    {
                        System.Diagnostics.Trace.TraceWarning(
                            $"host-disk-telemetry-write-failed runner={runnerId}: {error.Message}");
                    }
                }
                // AGT-2820: the review plane's parallelism recommendation used to
                // be an unread number on a diagnostics endpoint - it answered
                // "2" while four reviews deadlocked the host. It now rides the
                // minutely capability advertisement as the role ceiling, the way
                // the coding runner already adopts its central capacity.
                // AGT-2848: the recommendation is clamped to this executor's own
                // registered RUNNER_MAX_PARALLELISM bootstrap (already carried by
                // `snapshot.RoleMaxParallelism` from registration) - a host's
                // bootstrap is the operator's declared safe ceiling for that
                // specific machine, so a recommendation must never advertise more
                // capacity than the host itself claims to have.
                // AGT-4653: the recommendation is this executor's own, evaluated
                // from its host snapshot, no longer one fleet-wide number.
                if (registry.TryGetReviewExecutor(runnerId, request.InstanceId, out _)
                    && reviewParallelism.RecommendationFor(runnerId) is { } own)
                {
                    var recommended = own.RecommendedParallelism;
                    var bootstrap = snapshot.RoleMaxParallelism ?? recommended;
                    snapshot = snapshot with
                    {
                        RoleMaxParallelism = Math.Min(recommended, bootstrap),
                    };
                }
                // AGT-4781: the runner record's claim load threshold rides the
                // minutely advertisement answer of every role, so a review host
                // and a gated coding host adopt a change without a restart.
                snapshot = snapshot with
                {
                    ClaimLoadThreshold = new(clients.Find(runnerId)?.RunnerClaimMaxLoadPerCore),
                };
                return Results.Ok(snapshot);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new Contract.ApiError("invalid-request", exception.Message));
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new Contract.ApiError(
                    "capability-advertisement-conflict",
                    exception.Message));
            }
        });

        // Capability failure reports are the runner's health telemetry for the
        // review plane. The monolith mount keeps the reference semantics that
        // matter here - idempotent delivery, a suspect→draining threshold, and
        // a cooldown that pauses this executor's claims - but holds the state in
        // the registry instead of the standalone server's SQLite tables. The
        // pause is released by the next Register or capability advertisement
        // (the review daemon re-advertises every minute) or by cooldown expiry,
        // so a transient failure can never strand the Review Unit.
        api.MapPost("/runners/{runnerId}/capability-failures", (
            HttpContext context,
            string runnerId,
            Contract.CapabilityFailureRequest request,
            V1ReviewExecutorRegistry registry,
            ILoggerFactory loggerFactory) =>
        {
            if (!RunnerMatches(context, runnerId))
                return Results.Unauthorized();
            if (!string.Equals(runnerId, request.RunnerId, StringComparison.Ordinal))
                return Results.BadRequest(new Contract.ApiError(
                    "runner-id-mismatch",
                    "Route and capability runner ids differ."));
            var logger = loggerFactory.CreateLogger(LoggerName);
            try
            {
                var response = registry.ReportCapabilityFailure(runnerId, request);
                logger.LogWarning(
                    "v1 capability failure runner={RunnerId} capability={Capability} "
                    + "classification={Classification} state={HealthState} cooldownUntil={CooldownUntil} "
                    + "wholeHost={WholeHost} claim={ClaimKind}:{ClaimId} reason={Reason}",
                    runnerId,
                    response.CapabilityKey,
                    request.Classification,
                    response.HealthState,
                    response.CooldownUntil,
                    response.WholeHostDraining,
                    request.ClaimKind ?? "none",
                    request.ClaimId ?? "none",
                    request.Reason);
                return Results.Ok(response);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new Contract.ApiError("invalid-request", exception.Message));
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new Contract.ApiError(
                    "capability-failure-conflict",
                    exception.Message));
            }
        });

        // Outbox status is pure diagnosis: it tells the server how much of the
        // runner's durable handoff is still unacknowledged. The monolith accepts
        // and logs it (with the reference's sanity and monotonicity guards) and
        // keeps only the latest snapshot per run in memory - the authoritative
        // handoff itself travels through the completion and result-handoff
        // routes, so nothing here needs to be durable.
        api.MapPut("/runners/{runnerId}/outbox-status", (
            HttpContext context,
            string runnerId,
            Contract.RunnerOutboxStatusRequest request,
            V1ReviewExecutorRegistry registry,
            ILoggerFactory loggerFactory) =>
        {
            if (!RunnerMatches(context, runnerId))
                return Results.Unauthorized();
            var logger = loggerFactory.CreateLogger(LoggerName);
            try
            {
                var status = registry.RecordOutboxStatus(runnerId, request);
                logger.LogInformation(
                    "v1 runner outbox status runner={RunnerId} instance={InstanceId} run={RunId} "
                    + "sequence={LastSequence} acknowledged={AcknowledgedSequence} backlog={Backlog} "
                    + "handoff={HandoffState}",
                    status.RunnerId,
                    status.InstanceId,
                    status.RunId,
                    status.LastSequence,
                    status.LastAcknowledgedSequence,
                    status.BacklogCount,
                    status.FinalHandoffState);
                return Results.Ok(status);
            }
            catch (ArgumentException exception)
            {
                return Results.BadRequest(new Contract.ApiError("invalid-request", exception.Message));
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new Contract.ApiError("stale-outbox-status", exception.Message));
            }
        });

        api.MapPost("/runners/{runnerId}/review-claims", async (
            HttpContext context,
            string runnerId,
            Contract.ReviewClaimRequest request,
            V1ReviewExecutorRegistry registry,
            AttemptAuthorityService authority,
            ReviewAttemptTaskLifecycleService reviewAttemptLifecycle,
            TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Projects.ProjectSettingsService settings,
            RemoteReviewPlanBuilder remoteReviewPlans,
            GitService git,
            HumanReviewEscalation escalation,
            TaskMutationService mutations,
            TimelineLog timeline,
            ILoggerFactory loggerFactory,
            QuotaAdmissionService quotaAdmission,
            QuotaAdmissionRecorder quotaAdmissionRecorder,
            AgentStudio.Quota.WorkspaceQuotaService workspaceQuota,
            ReviewClaimUnclaimableLog unclaimableLog,
            ReviewQueueEvidence queueEvidence,
            CauseBreakerService causeBreakers,
            AgentStudio.Projects.ProjectRepositoryVisibility repositoryVisibility,
            AgentStudio.Clients.ClientIdentityStore clients,
            ReviewHostPlacementLog placementLog,
            TimeProvider time,
            CancellationToken ct) =>
        {
            if (!RunnerMatches(context, runnerId)
                || !string.Equals(runnerId, request.ExecutorId, StringComparison.Ordinal))
                return Results.Unauthorized();
            // AGT-3647: a drained review executor finishes what it holds and
            // claims nothing new, like a drained coding runner. On 9 November a
            // review container on the superseded image claimed during the update.
            if (clients.Find(runnerId) is { } client
                && (client.DrainRequestedAt is not null || client.Kind == ClientIdentityKind.Retired))
                return Results.Ok(Contract.ReviewClaimEmptyResponses.Empty(
                    Contract.ReviewClaimEmptyReasons.ExecutorDraining,
                    client.Kind == ClientIdentityKind.Retired
                        ? "Review executor is retired."
                        : "Review executor is draining; no new reviews are admitted."));
            if (request.AvailableSlots <= 0)
                return Results.Ok(Contract.ReviewClaimEmptyResponses.Empty(
                    Contract.ReviewClaimEmptyReasons.NoAvailableSlot,
                    "Review executor has no available slot."));
            if (!registry.TryGetReviewExecutor(runnerId, request.InstanceId, out var executor))
                return Results.Conflict(new Contract.ApiError(
                    "review-executor-not-registered",
                    "Register this identity with the review-executor capability before claiming."));
            if (!executor.Capabilities.Contains(Contract.ReviewCapabilities.BaselineComparison))
                return Results.Conflict(new Contract.ApiError(
                    "review-baseline-comparison-required",
                    "Update this Review Executor to one that advertises baseline-comparison support."));
            if (!executor.Capabilities.Contains(Contract.ReviewCapabilities.DependencyPreparation))
                return Results.Conflict(new Contract.ApiError(
                    "review-dependency-preparation-required",
                    "Update this Review Executor to one that advertises dependency-preparation support."));
            executor = executor with
            {
                Capabilities = registry.AdmittedReviewCapabilities(runnerId, request.InstanceId),
            };
            // A drained capability can pause claims. A checkout-read failure
            // keeps that feature blocked even after general claims resume.
            if (registry.TryGetCapabilityPause(runnerId, out var pause))
                return Results.Ok(Contract.ReviewClaimEmptyResponses.Empty(
                    Contract.ReviewClaimEmptyReasons.ExecutorPaused,
                    $"Review executor is paused until {pause.CooldownUntil:O} after a "
                    + $"{pause.Classification} failure of {pause.CapabilityKey}: {pause.Reason}")
                    with { AdmissionReason = pause.CapabilityKey });

            using var work = scanner.BeginIndexWork("review-claim");
            // Card state owns admission. Revoke stale terminal-card attempts
            // before the legacy-envelope sweep can classify them as an
            // infrastructure failure instead of Superseded authority.
            reviewAttemptLifecycle.SweepUnclaimableAttempts("claim-guard");
            foreach (var legacy in authority.TerminalizeLegacyReviewSubjectsWithoutResultEnvelope())
            {
                var task = FindTask(scanner, legacy.TaskKey);
                if (task is null
                    || !string.Equals(task.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
                    continue;
                var legacyChain = BuildAttemptChainSummary(authority, legacy.TaskKey);
                var moved = await escalation.EscalateAsync(
                    task.Id,
                    task.WatchPath,
                    task.ProjectName,
                    ParkedBlockerCatalog.ReviewSourceUnavailable,
                    "The immutable ReviewSubject has no persisted Result-Envelope and cannot be materialized. "
                    + legacyChain.Headline,
                    ct,
                    statusDetail: legacyChain.Detail);
                if (moved.Status != MoveJobStatus.Success)
                {
                    return Results.Json(
                        new Contract.ApiError(
                            "review-subject-escalation-failed",
                            $"Legacy ReviewSubject was terminalized, but its Escalated lane write failed: {moved.Status} {moved.Message}"),
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }

            var reviewer = RunnerProjectBinding.Runner(context);
            bool AllowsProject(string taskKey) => reviewer is null
                || RunnerProjectBinding.Allows(reviewer, ReviewAttemptProject(taskKey, projects, scanner), projects);

            var deferredAttempts = new HashSet<string>(StringComparer.Ordinal);
            var verifiedPlanCommits = new Dictionary<string, string>(StringComparer.Ordinal);
            IResult? deferredResponse = null;
            foreach (var pending in authority.ListPendingReviewAttempts())
            {
                if (!AllowsProject(pending.TaskKey)) continue;
                var recoveryTask = FindTask(scanner, pending.TaskKey);
                if (recoveryTask is null || recoveryTask.State != TaskStates.AutoReview) continue;
                if (authority.DeferredPlanFailure(pending.AttemptId) is { } deferredFailure)
                {
                    deferredAttempts.Add(pending.AttemptId);
                    deferredResponse ??= deferredFailure.RetryAtUtc is null
                        ? PlanUnavailable(pending, ReviewInfrastructureRetryScheduler.HeldPlanFailureSummary(
                            pending.AttemptId, deferredFailure))
                        : PlanUnavailable(pending, deferredFailure.Reason);
                    continue;
                }
                try
                {
                    if (pending.Subject.Plan is not ({ PlanCommitSha: not null } or { PublishedPlanWaitReason: not null })
                        && ReviewPlanSkewAllowance.ReadPlan(recoveryTask.FolderPath) is null)
                        continue;

                    var project = projects.FindByStorageLocation(recoveryTask.WatchPath)
                        ?? projects.FindByIdOrDisplayName(recoveryTask.ProjectName);
                    var repository = git.ResolveRepoRoot(recoveryTask) ?? project?.RepositoryPath;
                    var integrationRef = pending.Subject.Plan?.IntegrationRef
                        ?? ResolveBaselineBranch(recoveryTask, project, settings).IntegrationRef;
                    var taskSettings = settings.Get(recoveryTask.ProjectName);
                    // A held plan without new reader facts stays with the plan reader hold below.
                    if (!remoteReviewPlans.MayBuild(pending.PlanReaderHold, repository, taskSettings)) continue;
                    var wait = PreparePublishedPlan(recoveryTask, pending, repository, integrationRef,
                        taskSettings, git, remoteReviewPlans, authority, ct, out var prepared, out var published);
                    if (wait is not null)
                    {
                        deferredAttempts.Add(pending.AttemptId);
                        deferredResponse ??= PublishedPlanUnavailable(pending, wait);
                        continue;
                    }
                    var verifiedCommit = prepared.Subject.Plan?.PlanCommitSha;
                    if (PreparePlanSkewReview(recoveryTask, prepared, authority, timeline, commit =>
                    {
                        if (!git.IsObservedDeliveryPublished(repository!, commit, published!, exactCommit: true,
                                publicationBranch: TaskIntegrationBranch.Name(integrationRef)))
                        {
                            wait = $"Pinned review plan commit {commit} is unavailable on {integrationRef}.";
                            return prepared.Subject.Plan! with { PlanCommitSha = null };
                        }
                        var pinned = remoteReviewPlans.BuildForReviewAttempt(prepared, recoveryTask, repository,
                            taskSettings, integrationRef, immutableResultRef: prepared.Subject.ResultRef,
                            publishedCommit: commit, ct: ct);
                        wait = pinned.PublishedPlanWaitReason;
                        verifiedCommit = pinned.PlanCommitSha;
                        return pinned;
                    }))
                    {
                        if (verifiedCommit is not null) verifiedPlanCommits[pending.AttemptId] = verifiedCommit;
                        continue;
                    }
                    if (wait is not null)
                    {
                        deferredAttempts.Add(pending.AttemptId);
                        deferredResponse ??= PublishedPlanUnavailable(pending, wait);
                        continue;
                    }
                    const string reason = "The pinned recovery plan could not be prepared before claiming review.";
                    authority.RecordPlanFailure(pending.AttemptId, reason);
                    deferredResponse ??= Results.Json(new Contract.ApiError("review-plan-skew-replan-pending", reason),
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (ReviewPlanReaderIncompatibleException failure)
                {
                    authority.HoldReviewPlan(pending, failure);
                    continue;
                }
                catch (ReviewPlanInputUnconfirmedException)
                {
                    continue;
                }
                catch (Exception ex)
                {
                    authority.RecordPlanFailure(pending.AttemptId, ex.Message);
                    loggerFactory.CreateLogger(LoggerName).LogWarning(ex,
                        "review-plan-preparation-failed attempt={AttemptId}", pending.AttemptId);
                    deferredResponse ??= PlanUnavailable(pending, ex.Message);
                }
                deferredAttempts.Add(pending.AttemptId);
            }
            // AGT-W57: park pending reviews that would run into an open cause
            // before they spend an attempt, and skip every parked card.
            var heldByCauseBreaker = causeBreakers.HoldPendingReviews();
            // AGT-3077: resolve visibility and repository URL before selection,
            // so a private attempt this host cannot clone is skipped, not
            // leased, even when its plan or URL is only built at hand-out.
            var openReviewTaskKeys = authority.ListOpenReviewTaskKeys();
            var repositoryFacts = ClaimRepositoryFacts(openReviewTaskKeys, scanner, projects, settings, repositoryVisibility);
            // AGT-3177: workspace quota verdicts, one per project, before selection,
            // so a blocked project's attempt is skipped instead of leased and deferred
            // at the head of the queue in front of every other project's review.
            var quotaBlocked = WorkspaceQuotaBlockedReviews(openReviewTaskKeys, scanner, workspaceQuota);
            string? quotaWaitReason = null;
            var activeByRunner = authority.ListActiveReviewAttempts()
                .Where(review => review.Lease is not null)
                .GroupBy(review => review.Lease!.ExecutorId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            var now = time.GetUtcNow().UtcDateTime;
            var freshSnapshots = registry.ListCapabilitySnapshots()
                .Where(snapshot => now - snapshot.LastSeenAt <= V1ReviewExecutorRegistry.ReviewExecutorHeartbeatStaleAfter)
                .ToArray();
            // AGT-4803: a free slot on a host above its load target is not an
            // alternative. Every identity on a host reports for the same machine,
            // so a closed coding load gate also rules out its review executor.
            var hostLoad = new Dictionary<string, ReviewHostLoadVerdict>(StringComparer.Ordinal);
            ReviewHostLoadVerdict LoadOf(string hostId)
            {
                if (hostLoad.TryGetValue(hostId, out var known)) return known;
                return hostLoad[hostId] = ReviewHostLoadPolicy.Evaluate(freshSnapshots
                    .Where(snapshot => string.Equals(snapshot.HostId, hostId, StringComparison.Ordinal))
                    .Select(snapshot =>
                    {
                        var identity = clients.Find(snapshot.RunnerId);
                        return new ReviewHostLoadReading(snapshot.RunnerId, snapshot.Telemetry,
                            snapshot.RuntimeCapacity?.TargetLoadPercent ?? identity?.RunnerTargetLoadPercent,
                            snapshot.RuntimeCapacity?.RampStrategy ?? identity?.RunnerRampStrategy);
                    }), now);
            }
            var alternativeHosts = freshSnapshots
                .Where(snapshot => !string.Equals(snapshot.RunnerId, runnerId, StringComparison.Ordinal)
                    && snapshot.HostAdmission.AdmissionState == "open"
                    && activeByRunner.GetValueOrDefault(snapshot.RunnerId)
                        < (snapshot.EffectiveMaxParallelism ?? snapshot.RoleMaxParallelism ?? 1))
                .Select(snapshot => (snapshot.HostId,
                    Capabilities: registry.AdmittedReviewCapabilities(snapshot.RunnerId, snapshot.InstanceId),
                    CheckoutReadProbeIssuedAt: registry.CheckoutReadProbeIssuedAt(snapshot.RunnerId, snapshot.InstanceId)))
                .Where(item => item.Capabilities.Contains(Contract.ReviewCapabilities.ReviewExecutor))
                .ToArray();
            Contract.ReviewHostPlacementDto? hostWaitPlacement = null;
            var admittedPlacements = new Dictionary<string, Contract.ReviewHostPlacementDto>(StringComparer.Ordinal);
            string? hostWaitReason = null;
            var checkoutReadProbeIssuedAt = registry.CheckoutReadProbeIssuedAt(runnerId, request.InstanceId);
            // AGT-4652: a host that failed this chain's checkout read stays
            // excluded only until it proves a working sandbox after the failure.
            bool CheckoutRetryExcludes(ReviewAttemptDto candidate, string hostId, DateTime? probeIssuedAt)
                => MonolithTransitionAdapter.ReviewCheckoutRetryExcludesHost(
                    authority.LastReviewCheckoutFailureOnHost(candidate.AttemptId, hostId), probeIssuedAt);
            bool AdmitHost(ReviewAttemptDto candidate)
            {
                if (CheckoutRetryExcludes(candidate, executor.HostId, checkoutReadProbeIssuedAt))
                {
                    hostWaitReason = Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired;
                    return false;
                }
                var codingHost = candidate.Subject.CodingHostId
                    ?? authority.GetRun(candidate.SourceRunAttemptId)?.Lease?.HostId;
                if (string.IsNullOrWhiteSpace(codingHost)
                    || !string.Equals(codingHost, executor.HostId, StringComparison.Ordinal)) return true;
                var task = FindTask(scanner, candidate.TaskKey);
                var required = task is not null && settings.Get(task.ProjectName).RequireDifferentReviewHost
                    || candidate.Subject.Plan?.RequireDifferentHostFailureDomain == true;
                var servingHosts = alternativeHosts
                    .Where(other => !string.Equals(other.HostId, codingHost, StringComparison.Ordinal)
                        && !CheckoutRetryExcludes(candidate, other.HostId, other.CheckoutReadProbeIssuedAt)
                        && CanServeReviewPlanOnHost(candidate.Subject.Plan, other.Capabilities)
                        // AGT-3077: a host without this repository's read key
                        // skips a private review, so yielding to it strands it.
                        && ReviewClaimRepositoryAccessPolicy.MissingCapabilities(
                            candidate.Subject.Plan,
                            candidate.Subject.RepositoryUrl,
                            repositoryFacts.GetValueOrDefault(candidate.TaskKey),
                            other.Capabilities).Count == 0)
                    .Select(other => other.HostId)
                    .Distinct(StringComparer.Ordinal)
                    .Select(hostId => (HostId: hostId, Load: LoadOf(hostId)))
                    .ToArray();
                var idleHosts = servingHosts.Where(other => !other.Load.Loaded).ToArray();
                var expired = Contract.ReviewHostPlacementPolicy.PreferenceExpired(
                    placementLog.YieldingSince(candidate.AttemptId), now);
                var placement = Contract.ReviewHostPlacementPolicy.Decide(
                    codingHost, executor.HostId, required, idleHosts.Length > 0, expired);
                static string Describe(IEnumerable<(string HostId, ReviewHostLoadVerdict Load)> hosts)
                    => string.Join("; ", hosts.Select(host => $"{host.HostId}: {host.Load.Detail}"));
                var (reason, detail) = placement switch
                {
                    Contract.ReviewHostPlacementDecision.WaitForRequiredHost => (
                        Contract.ReviewHostPlacementReasons.DifferentHostRequired,
                        $"Review waits for an executor on a host other than coding host '{codingHost}' because this project requires host separation."),
                    Contract.ReviewHostPlacementDecision.YieldToOtherHost => (
                        Contract.ReviewHostPlacementReasons.DifferentHostPreferred,
                        $"Review is reserved for an idle eligible executor on a host other than coding host '{codingHost}' "
                        + $"for up to {Contract.ReviewHostPlacementPolicy.PreferenceWait.TotalMinutes:0} minutes. "
                        + $"Idle: {Describe(idleHosts)}."),
                    _ when expired && idleHosts.Length > 0 => (
                        Contract.ReviewHostPlacementReasons.PreferenceExpired,
                        $"No other host claimed the review within {Contract.ReviewHostPlacementPolicy.PreferenceWait.TotalMinutes:0} minutes; "
                        + $"coding host '{codingHost}' reviews it. Idle but not claiming: {Describe(idleHosts)}."),
                    _ when servingHosts.Length > 0 => (
                        Contract.ReviewHostPlacementReasons.OtherHostsLoaded,
                        $"Every other review host with a free slot is above its load target; coding host '{codingHost}' "
                        + $"reviews it. {Describe(servingHosts)}."),
                    _ => (
                        Contract.ReviewHostPlacementReasons.NoOtherHost,
                        $"No other review host has a free slot and open admission; coding host '{codingHost}' reviews it."),
                };
                var recorded = placementLog.Record(candidate.AttemptId, candidate.TaskKey, runnerId,
                    placement, reason, detail, codingHost, now);
                switch (placement)
                {
                    case Contract.ReviewHostPlacementDecision.WaitForRequiredHost:
                        hostWaitReason = Contract.ReviewClaimEmptyReasons.DifferentHostRequired;
                        hostWaitPlacement = recorded;
                        break;
                    case Contract.ReviewHostPlacementDecision.YieldToOtherHost:
                        if (hostWaitReason is null)
                        {
                            hostWaitReason = Contract.ReviewClaimEmptyReasons.DifferentHostPreferred;
                            hostWaitPlacement = recorded;
                        }
                        break;
                    default:
                        admittedPlacements[candidate.AttemptId] = recorded;
                        break;
                }
                return placement == Contract.ReviewHostPlacementDecision.Admit;
            }
            IResult? planReaderRefusal = null;
            bool Admit(ReviewAttemptDto candidate)
            {
                if (deferredAttempts.Contains(candidate.AttemptId))
                    return false;
                if (candidate.Subject.Plan?.PublishedPlanWaitReason is not null
                    || candidate.Lease is null && candidate.Subject.Plan?.PlanCommitSha is { } commit
                        && !string.Equals(verifiedPlanCommits.GetValueOrDefault(candidate.AttemptId), commit,
                            StringComparison.OrdinalIgnoreCase))
                    return false;
                // SM-9: a review credential claims only reviews of its bound projects.
                if (!AllowsProject(candidate.TaskKey))
                    return false;
                if (candidate.PlanReaderHold is { } hold)
                {
                    var task = FindTask(scanner, candidate.TaskKey);
                    var project = task is null ? null : projects.FindByStorageLocation(task.WatchPath)
                        ?? projects.FindByIdOrDisplayName(task.ProjectName);
                    if (candidate.Subject.Plan is not null || !remoteReviewPlans.MayBuild(
                            hold, project?.RepositoryPath, task is null ? null : settings.Get(task.ProjectName)))
                    {
                        planReaderRefusal ??= PlanReaderRefusal(candidate, hold.RequiredCapability);
                        return false;
                    }
                }
                if (quotaBlocked.TryGetValue(candidate.TaskKey, out var refusal))
                {
                    quotaWaitReason ??= refusal;
                    return false;
                }
                // A Codex-only executor with no proof cannot use a provider
                // fallback. Skip its unreadable plans while scanning the queue.
                if (!executor.Capabilities.Contains(Contract.CapabilityProtocol.CliExecution("claude"))
                    && candidate.Subject.Plan?.Commands.Any(command => !Contract.ReviewCheckoutReadPolicy.Allows(
                        command, command.CliType ?? command.FileName, executor.Capabilities)) == true)
                    return false;
                return AdmitHost(candidate);
            }
            // Some checkout requirements can only be resolved against live model
            // routing. Release a lease without a safe route and exclude that
            // attempt for the rest of this poll so later reviews can advance.
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var claimed = reviewAttemptLifecycle.ClaimNextReview(
                    runnerId,
                    executor.HostId,
                    request.InstanceId,
                    request.RequestedTtlSeconds,
                    executor.Capabilities,
                    heldByCauseBreaker,
                    Admit,
                    repositoryFacts, routeAgentProviders: true);
                if (claimed.Status == AttemptWriteStatus.NotFound)
                {
                    if (planReaderRefusal is not null) return planReaderRefusal;
                    if (deferredResponse is not null) return deferredResponse;
                    if (hostWaitReason is not null)
                        return Results.Ok(Contract.ReviewClaimEmptyResponses.Empty(
                            hostWaitReason,
                            hostWaitReason == Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired
                                ? $"Review retry needs a different host after a checkout read failure on '{executor.HostId}'."
                                : hostWaitPlacement!.Detail) with
                        {
                            Placement = hostWaitReason == Contract.ReviewClaimEmptyReasons.CheckoutRetryDifferentHostRequired
                                ? null : hostWaitPlacement,
                        });
                    if (quotaWaitReason is not null)
                        return Results.Ok(Contract.ReviewClaimEmptyResponses.Empty(
                            Contract.ReviewClaimEmptyReasons.QuotaDeferred,
                            quotaWaitReason));
                    // AGT-2987: an empty queue and a queue this executor cannot
                    // serve used to read the same. Name the unclaimable attempts
                    // and the capability keys they need instead.
                    var refusals = authority.ListReviewClaimRefusals(executor.Capabilities, repositoryFacts)
                        .Where(item => AllowsProject(item.Refusal.TaskKey)).ToArray();
                    var unclaimable = refusals.Select(item => item.Refusal).ToArray();
                    foreach (var (refusal, plan) in refusals.Take(100))
                        RecordEvidence(refusal, plan);
                    unclaimableLog.Record(runnerId, unclaimable);
                    return Results.Ok(Contract.ReviewClaimEmptyResponses.ForQueue(
                        unclaimable,
                        Contract.ReviewClaimEmptyReasons.QueueEmpty,
                        "No current immutable ReviewAttempt is queued."));
                }
                if (!claimed.Accepted || claimed.ReviewAttempt is null)
                    return AttemptError(claimed);

                var review = claimed.ReviewAttempt;
                IResult response;
                try
                {
                    response = HandOut(review);
                }
                catch (Exception ex)
                {
                    if (!authority.DeferReviewClaim(review.AttemptId, runnerId, request.InstanceId,
                            fence: review.LastFence, planError: ex.Message))
                        return Results.Conflict(new Contract.ApiError("review-plan-lease-changed",
                            "Review hand-out failed after lease ownership changed."));
                    loggerFactory.CreateLogger(LoggerName).LogWarning(ex,
                        "review-plan-handout-failed attempt={AttemptId} fence={Fence}", review.AttemptId, review.LastFence);
                    deferredAttempts.Add(review.AttemptId);
                    deferredResponse ??= PlanUnavailable(review, ex.Message);
                    continue;
                }
                if (!deferredAttempts.Contains(claimed.ReviewAttempt.AttemptId))
                    return response;
                deferredResponse ??= response;
            }

            void RecordEvidence(Contract.ReviewUnclaimableAttemptDto refusal, Contract.ReviewPlanDto? plan,
                string reason = Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements,
                IReadOnlyList<ReviewStepRequirement>? steps = null)
                => queueEvidence.RecordRefusal(runnerId, request.InstanceId, executor.HostId, refusal, plan, reason, steps);

            static IResult PlanUnavailable(ReviewAttemptDto review, string reason)
                => Results.Ok(Contract.ReviewClaimEmptyResponses.Empty("review-plan-unavailable",
                    $"Review plan unavailable for {review.AttemptId}: {reason}"));

            IResult HandOut(ReviewAttemptDto review)
            {
                Contract.ReviewSubjectDto subject;
                TaskInfo? subjectTask;
                ReviewBaselineBranchDecision? baseline;
                try
                {
                    subject = ToSubject(review, scanner, projects, settings, remoteReviewPlans,
                        out subjectTask, out baseline, authority);
                }
                catch (ReviewPlanReaderIncompatibleException failure)
                {
                    var held = authority.HoldReviewPlan(review, failure);
                    deferredAttempts.Add(review.AttemptId);
                    if (held) return PlanReaderRefusal(review, failure.RequiredCapability);
                    return Results.Ok(Contract.ReviewClaimEmptyResponses.Empty(
                        Contract.ReviewClaimEmptyReasons.QueueEmpty, "The reserved review could not be handed out."));
                }
                catch (ReviewPlanInputUnconfirmedException failure)
                {
                    if (!authority.DeferReviewClaim(review.AttemptId, runnerId, request.InstanceId,
                            fence: review.LastFence))
                        return AttemptError(new AttemptWriteResult(AttemptWriteStatus.StaleFence, review.AttemptId));
                    deferredAttempts.Add(review.AttemptId);
                    return review.PlanReaderHold is { } hold
                        ? PlanReaderRefusal(review, hold.RequiredCapability)
                        : PlanUnavailable(review, failure.Message);
                }
                if (review.Subject.Plan is null
                    && (review.PlanReaderHold is not null || subject.Plan.Commands.Any(command => command.RequiredTests is not null))
                    && !authority.FreezeReadReviewPlan(review, subject.Plan))
                    return AttemptError(new AttemptWriteResult(AttemptWriteStatus.Superseded, review.AttemptId));

                bool Defer(string reason)
                {
                    if (!authority.DeferReviewClaim(review.AttemptId, runnerId, request.InstanceId, review.LastFence))
                        return false;

                    if (subjectTask is null || !timeline.Append(subjectTask.FolderPath, new TimelineEvent
                        {
                            Kind = TimelineEventKinds.ReviewClaimDeferred,
                            Ts = DateTime.UtcNow,
                            Actor = $"remote-review:{runnerId}",
                            RunId = review.AttemptId,
                            Summary = reason,
                        }, entry => entry.Kind == TimelineEventKinds.ReviewClaimDeferred && entry.RunId == review.AttemptId))
                    {
                        loggerFactory.CreateLogger(LoggerName).LogWarning(
                            "Could not record the deferred review claim on the card timeline. Attempt={AttemptId} Executor={ExecutorId} Reason={Reason}",
                            review.AttemptId, runnerId, reason);
                    }
                    return true;
                }

                if (subject.Plan.PublishedPlanWaitReason is { } wait)
                {
                    if (!Defer(wait))
                        return Results.Conflict(new Contract.ApiError("review-plan-lease-changed",
                            "Review plan became unavailable after lease ownership changed."));
                    deferredAttempts.Add(review.AttemptId);
                    return PublishedPlanUnavailable(review, wait);
                }

                // AGT-3077: the queue filter judged this attempt from the same
                // project facts. Only a visibility or URL change between that
                // selection and this hand-out lands here; the deferred attempt is
                // skipped by the next poll's filter, so it cannot hold the queue.
                var missingRepositoryAccess = Contract.ReviewRepositoryAccessPolicy.MissingCapabilities(
                    subject.Plan, subject.RepositoryUrl, executor.Capabilities);
                if (missingRepositoryAccess.Count > 0)
                {
                    if (!Defer(Contract.ReviewRepositoryAccessPolicy.RefusalMessage(missingRepositoryAccess[0])))
                        return Results.Conflict(new Contract.ApiError(
                            "review-capability-defer-failed",
                            "The claim could not be relinquished after repository access admission failed."));
                    Contract.ReviewUnclaimableAttemptDto[] unclaimable =
                    [
                        new(review.AttemptId, review.TaskKey, review.CreatedAt, missingRepositoryAccess),
                    ];
                    unclaimableLog.Record(runnerId, unclaimable);
                    RecordEvidence(unclaimable[0], review.Subject.Plan);
                    return Results.Ok(Contract.ReviewClaimEmptyResponses.ForQueue(
                        unclaimable,
                        Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements,
                        Contract.ReviewRepositoryAccessPolicy.RefusalMessage(missingRepositoryAccess[0])));
                }
                if (!Contract.ReviewLibraryStepPolicy.Supports(subject.Plan, executor.Capabilities, routePending: true))
                {
                    var missing = Contract.ReviewLibraryStepPolicy.MissingCapabilities(subject.Plan, executor.Capabilities, routePending: true);
                    if (!Defer("Review executor lacks required capabilities: " + string.Join(", ", missing)))
                        return Results.Conflict(new Contract.ApiError(
                            "review-capability-defer-failed",
                            "The claim could not be relinquished after capability admission failed."));
                    Contract.ReviewUnclaimableAttemptDto[] unclaimable =
                    [
                        new(
                            review.AttemptId,
                            review.TaskKey,
                            review.CreatedAt,
                            missing),
                    ];
                    unclaimableLog.Record(runnerId, unclaimable);
                    RecordEvidence(unclaimable[0], review.Subject.Plan);
                    return Results.Ok(Contract.ReviewClaimEmptyResponses.ForQueue(
                        unclaimable,
                        Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements,
                        "Review executor lacks a required library-step capability."));
                }
                CorrectOutdatedIntegrationBranch(
                    subjectTask,
                    baseline,
                    review.AttemptId,
                    mutations,
                    timeline,
                    loggerFactory.CreateLogger(LoggerName));
                var canaryType = subjectTask is null ? null : PipelineTypes.Resolve(subjectTask);
                if (subjectTask is not null && canaryType is not null &&
                    subject.Plan.Commands.Any(command => command.RouteCanaryOccurrence is not null))
                    subject = subject with
                    {
                        Plan = settings.SelectReviewCanaries(subjectTask.ProjectName, canaryType, runnerId, subject.Plan,
                            (cli, model) => registry.ModelAdmission(runnerId, request.InstanceId, cli, model)
                                == Contract.ModelAcceptanceAdmission.Accepted, DateTimeOffset.UtcNow),
                    };
                // Library plans remain immutable. Check their frozen deep-review
                // route against live quota before handing out the lease.
                string? quotaDeferredReason;
                string? hostCapabilityDeferredCode;
                var checkoutRouteUnavailable = false;
                var deniedSteps = new List<ReviewStepRequirement>();
                var missingModelAcceptance = new Dictionary<string, string>(StringComparer.Ordinal);
                if (subjectTask is not null)
                    subject = ApplyQuotaFallbackToAspects(
                        subject,
                        subjectTask,
                        quotaAdmission,
                        quotaAdmissionRecorder,
                        (provider, model) =>
                        {
                            var admission = registry.ModelAdmission(runnerId, request.InstanceId, provider, model);
                            if (admission is not (Contract.ModelAcceptanceAdmission.Accepted or Contract.ModelAcceptanceAdmission.Legacy)
                                && !string.IsNullOrWhiteSpace(model))
                                missingModelAcceptance[Contract.CapabilityProtocol.ModelAcceptance(provider, model)] =
                                    admission.ToString().ToLowerInvariant();
                            return admission;
                        },
                        runnerId,
                        executor.Capabilities,
                        out quotaDeferredReason,
                        out hostCapabilityDeferredCode,
                        out checkoutRouteUnavailable,
                        deniedSteps,
                        immutablePlan: subject.Plan.Commands.Any(command => command.LibraryStep is not null),
                        decisionIdentity: review.AttemptId);
                else
                {
                    quotaDeferredReason = null;
                    hostCapabilityDeferredCode = null;
                }
                if (!string.IsNullOrWhiteSpace(quotaDeferredReason))
                {
                    var modelAcceptanceDeferred = hostCapabilityDeferredCode is not null;
                    if (!Defer(quotaDeferredReason))
                    {
                        return Results.Conflict(new Contract.ApiError(
                            "review-quota-defer-failed",
                            "Review quota admission deferred the claim, but its lease could not be relinquished."));
                    }
                    if (checkoutRouteUnavailable)
                        deferredAttempts.Add(review.AttemptId);
                    if (modelAcceptanceDeferred)
                    {
                        var missing = missingModelAcceptance.Keys
                            .Concat(checkoutRouteUnavailable
                                ? [Contract.ReviewCapabilities.CodexCheckoutRead] : [])
                            .Order(StringComparer.Ordinal).ToArray();
                        var reason = quotaDeferredReason;
                        Contract.ReviewUnclaimableAttemptDto[] unclaimable =
                            [new(review.AttemptId, review.TaskKey, review.CreatedAt, missing)];
                        unclaimableLog.Record(runnerId, unclaimable, reason);
                        var requiredKeys = deniedSteps.Select(step => step.CapabilityKey)
                            .Distinct(StringComparer.Ordinal).ToArray();
                        RecordEvidence(unclaimable[0] with { MissingCapabilities = requiredKeys },
                            review.Subject.Plan, hostCapabilityDeferredCode!, deniedSteps);
                        return Results.Ok(new Contract.ReviewClaimResponse(
                            "empty", Message: reason,
                            Reason: hostCapabilityDeferredCode,
                            MissingCapabilities: missing,
                            UnclaimableAttempts: unclaimable));
                    }
                    var quotaRefusal = new Contract.ReviewUnclaimableAttemptDto(
                        review.AttemptId, review.TaskKey, review.CreatedAt, [quotaDeferredReason]);
                    unclaimableLog.Record(runnerId, [quotaRefusal], Contract.ReviewClaimEmptyReasons.QuotaDeferred);
                    RecordEvidence(quotaRefusal with { MissingCapabilities = [] }, review.Subject.Plan,
                        Contract.ReviewClaimEmptyReasons.QuotaDeferred);
                    return Results.Ok(Contract.ReviewClaimEmptyResponses.Empty(
                        Contract.ReviewClaimEmptyReasons.QuotaDeferred,
                        quotaDeferredReason));
                }
                if (subject.Plan.Commands.Any(command => !Contract.ReviewCheckoutReadPolicy.Allows(
                        command, command.CliType ?? command.FileName, executor.Capabilities)))
                {
                    if (!Defer($"Codex checkout reads are unavailable on host '{executor.HostId}'."))
                        return Results.Conflict(new Contract.ApiError(
                            "review-capability-defer-failed", "The checkout-read claim could not be relinquished."));
                    deferredAttempts.Add(review.AttemptId);
                    Contract.ReviewUnclaimableAttemptDto[] unclaimable =
                        [new(review.AttemptId, review.TaskKey, review.CreatedAt, [Contract.ReviewCapabilities.CodexCheckoutRead])];
                    unclaimableLog.Record(runnerId, unclaimable);
                    RecordEvidence(unclaimable[0], review.Subject.Plan);
                    return Results.Ok(Contract.ReviewClaimEmptyResponses.ForQueue(unclaimable,
                        Contract.ReviewClaimEmptyReasons.UnclaimablePlanRequirements,
                        $"Codex checkout reads are unavailable on host '{executor.HostId}'."));
                }
                if (subjectTask is not null && canaryType is not null &&
                    !settings.TryClaimReviewCanaries(subjectTask.ProjectName, canaryType, runnerId, review.AttemptId,
                        subject.Plan, context.RequestServices.GetRequiredService<TimeProvider>()))
                {
                    const string reason = "The scoped review route changed before claim. Retry the claim.";
                    return Defer(reason)
                        ? Results.Ok(Contract.ReviewClaimEmptyResponses.Empty("review-route-changed", reason))
                        : Results.Conflict(new Contract.ApiError("review-route-defer-failed", reason));
                }
                unclaimableLog.Clear(review.AttemptId);
                var lease = ToLease(authority, review);
                context.Response.OnCompleted(() =>
                {
                    if (context.Response.StatusCode == StatusCodes.Status200OK && !ct.IsCancellationRequested)
                        queueEvidence.RecordDelivery(review.TaskKey, lease);
                    return Task.CompletedTask;
                });
                return Results.Ok(new Contract.ReviewClaimResponse(
                    "claimed",
                    ToAttempt(review),
                    subject,
                    lease,
                    Placement: admittedPlacements.GetValueOrDefault(review.AttemptId)));
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim).WithReviewClaimReprobes();

        api.MapGet("/reviews/attempts/{attemptId}", (
            HttpContext context,
            string attemptId,
            AttemptAuthorityService authority,
            TaskScannerService scanner,
            ProjectRegistry projects) =>
        {
            var review = authority.GetReview(attemptId);
            if (review is null)
                return Results.NotFound(new Contract.ApiError("not-found", "ReviewAttempt was not found."));
            // SM-9: a runner reads only the review attempt it claimed.
            if (RunnerProjectBinding.Runner(context) is { } reader
                && !string.Equals(review.Lease?.ExecutorId, reader.RunnerId, StringComparison.Ordinal))
                return Results.Json(new Contract.ApiError("runner-not-claimant",
                    "A runner may act on a review attempt only when it holds that claim."), statusCode: StatusCodes.Status403Forbidden);
            if (context.Items[AccessSecurityMiddleware.RequestAccessItem] is RequestAccess access
                && !access.Allows(IamPermissions.ProjectRead, PermissionTarget.WorkspaceWide))
            {
                var project = ReviewAttemptProject(review.TaskKey, projects, scanner);
                if (project is null || !ProjectAccessAuthorization.AllowsTasks(
                        context, [project], IamPermissions.ProjectRead, projects))
                    return Results.NotFound(new Contract.ApiError("not-found", "ReviewAttempt was not found."));
            }
            return Results.Ok(ToAttempt(review));
        });

        api.MapPost("/reviews/attempts/{attemptId}/lease/renew", (
            HttpContext context,
            string attemptId,
            Contract.ReviewLeaseRenewRequest request,
            AttemptAuthorityService authority) =>
        {
            if (!RunnerMatches(context, request.ExecutorId))
                return Results.Unauthorized();
            if (!TryValidateLease(
                    authority,
                    attemptId,
                    request.ExecutorId,
                    request.InstanceId,
                    request.LeaseId,
                    request.Fence,
                    request.AuthorityEpoch,
                    out var review,
                    out var error))
                return error!;

            var renewed = authority.RenewReview(
                new AttemptWriteReference(
                    attemptId,
                    request.Fence,
                    request.AuthorityEpoch,
                    request.IdempotencyKey),
                request.ExecutorId,
                request.RequestedTtlSeconds);
            return renewed.Accepted && renewed.ReviewAttempt is not null
                ? Results.Ok(ToLease(authority, renewed.ReviewAttempt))
                : AttemptError(renewed);
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        // Planned-restart takeover. The adopting daemon proved its detached
        // worker alive but had the handed-off lease refused; re-fencing here is
        // what keeps thirty to sixty minutes of gate work instead of dropping
        // the report. Selection is not involved: this route can only touch the
        // one attempt whose recorded authority is the caller's own handed-off
        // lease.
        api.MapPost("/reviews/attempts/{attemptId}/reclaim", (
            HttpContext context,
            string attemptId,
            Contract.ReviewReClaimRequest request,
            V1ReviewExecutorRegistry registry,
            AttemptAuthorityService authority,
            ILoggerFactory loggerFactory) =>
        {
            if (string.IsNullOrWhiteSpace(attemptId)
                || string.IsNullOrWhiteSpace(request.ExecutorId)
                || string.IsNullOrWhiteSpace(request.InstanceId)
                || string.IsNullOrWhiteSpace(request.PreviousLeaseId)
                || request.PreviousFence <= 0
                || string.IsNullOrWhiteSpace(request.IdempotencyKey))
            {
                return Results.BadRequest(new Contract.ApiError(
                    "invalid-request",
                    "AttemptId, ExecutorId, InstanceId, previous lease identity, and IdempotencyKey are required."));
            }
            if (!RunnerMatches(context, request.ExecutorId))
                return Results.Unauthorized();

            // Authentication remains the outer boundary, but an exact
            // committed response belongs to the executor across daemon
            // generations. Resolve only that replay before requiring the old
            // request instance to still be the current registry generation.
            var replay = authority.LookupReviewReClaimReplay(
                attemptId,
                request.ExecutorId,
                request.InstanceId,
                request.PreviousLeaseId,
                request.PreviousFence,
                request.IdempotencyKey,
                request.RequestedTtlSeconds);
            if (replay.Status == ReviewReClaimReplayStatus.Conflict)
            {
                return Results.Conflict(new Contract.ApiError(
                    "idempotency-conflict",
                    replay.Message ?? "Review reclaim idempotency payload does not match."));
            }
            if (replay.Status == ReviewReClaimReplayStatus.Replayed)
                return Results.Ok(ToReClaimResponse(replay));

            if (!registry.TryGetReviewExecutor(request.ExecutorId, request.InstanceId, out var executor))
                return Results.Conflict(new Contract.ApiError(
                    "review-executor-not-registered",
                    "Register this identity with the review-executor capability before re-claiming."));

            var reclaimed = authority.ReClaimReview(
                attemptId,
                request.ExecutorId,
                executor.HostId,
                request.InstanceId,
                request.PreviousLeaseId,
                request.PreviousFence,
                request.RequestedTtlSeconds,
                request.IdempotencyKey);
            if (!reclaimed.Accepted || reclaimed.ReviewAttempt is null)
                return AttemptError(reclaimed);

            loggerFactory.CreateLogger(LoggerName).LogWarning(
                "review-lease-re-claimed attempt={AttemptId} executor={ExecutorId} instance={InstanceId} "
                + "previousFence={PreviousFence} fence={Fence}",
                attemptId,
                request.ExecutorId,
                request.InstanceId,
                request.PreviousFence,
                reclaimed.ReviewAttempt.LastFence);
            // The immutable subject is deliberately absent: the running worker
            // already materialized it, and handing back a rebuilt plan would
            // invite a mid-flight plan swap.
            return Results.Ok(new Contract.ReviewClaimResponse(
                "claimed",
                ToAttempt(reclaimed.ReviewAttempt),
                Lease: ToLease(authority, reclaimed.ReviewAttempt)));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        api.MapPost("/reviews/attempts/{attemptId}/report", async (
            HttpContext context,
            string attemptId,
            Contract.ReviewReportRequest request,
            AttemptAuthorityService authority,
            TaskScannerService scanner,
            AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Projects.ProjectSettingsService settings,
            RemoteReviewPlanBuilder remoteReviewPlans,
            TaskTransitionService transitions,
            TaskMutationService mutations,
            TaskSessionLog sessions,
            HumanReviewEscalation escalation,
            RemoteDeliveryIntegrationCoordinator remoteIntegration,
            BatchGatePilotService batchPilot,
            TimelineLog timeline,
            FailureInterventionService failureInterventions,
            CauseBreakerService causeBreakers,
            IntegrationBranchGateReporter integrationGates,
            IRemoteReviewEvidenceProjectionQueue evidenceQueue,
            AgentStudio.Review.ReviewProjectionService projections,
            MonolithOrchestrationStore orchestration,
            ReviewInputDecisionGateway reviewInputDecisions,
            TimeProvider time,
            IConfiguration configuration,
            ILoggerFactory loggerFactory,
            RemoteReviewChangeSizeMeter changeSizes,
            CancellationToken ct) =>
        {
            var reportStopwatch = Stopwatch.StartNew();
            var logger = loggerFactory.CreateLogger(LoggerName);
            if (!RunnerMatches(context, request.ExecutorId))
                return Results.Unauthorized();
            if (!TryValidateReportLease(
                    authority,
                    attemptId,
                    request.ExecutorId,
                    request.InstanceId,
                    request.LeaseId,
                    request.Fence,
                    request.AuthorityEpoch,
                    request.IdempotencyKey,
                    time.GetUtcNow().UtcDateTime,
                    out var current,
                    out var error))
                return error!;
            var currentReview = current!;
            var authoritativeLease = currentReview.Lease!;
            // SM-11: a verdict counts only from a review executor other than the delivery's coding executor.
            var separation = Contract.ReviewPrincipalSeparationPolicy.Decide(
                new Contract.DeliveryCodingPrincipal(authority.GetRun(currentReview.SourceRunAttemptId)?.Lease?.ExecutorId, null),
                new Contract.ReviewVerdictReporter(authoritativeLease.ExecutorId, null, null));
            if (!separation.Accepted)
                return Results.Conflict(new Contract.ApiError(separation.Code!, separation.Message!));
            // AGT-3016: an executor that still reads verdict markers out of
            // command output must not downgrade a command that exited 0.
            request = Contract.ReviewCommandVerdictPolicy.NormalizeReport(
                request, currentReview.Subject.Plan);
            request = Contract.ReviewVerdictCitationPolicy.NormalizeReport(
                request,
                currentReview.Subject.Plan?.Commands
                    .Where(command => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind))
                    .Select(command => command.Aspect)
                ?? [], currentReview.Subject.Plan);
            var acceptedReport = currentReview.Reports.FirstOrDefault(report => report.AuthorityStatus == AttemptWriteStatus.Accepted
                && string.Equals(report.IdempotencyKey, request.IdempotencyKey, StringComparison.Ordinal));
            request = MonolithTransitionAdapter.ReviewMeasurements(request, currentReview.Subject.Plan,
                replayInfrastructureOutcome: acceptedReport is
                {
                    Outcome: ReviewTerminalOutcome.InfrastructureFailure,
                    FailureClassification: Contract.ReviewRequiredTestPolicy.Incomplete,
                });
            if (!string.Equals(request.Environment.ExecutorId, authoritativeLease.ExecutorId, StringComparison.Ordinal)
                || !string.Equals(request.Environment.InstanceId, authoritativeLease.ClientId, StringComparison.Ordinal)
                || !string.Equals(request.Environment.HostId, authoritativeLease.HostId, StringComparison.Ordinal)
                || request.Commands.Any(command =>
                    !string.Equals(command.ExecutionLocation, "remote", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(command.ExecutorId)
                        && !string.Equals(command.ExecutorId, authoritativeLease.ExecutorId, StringComparison.Ordinal))
                    || (!string.IsNullOrWhiteSpace(command.HostId)
                        && !string.Equals(command.HostId, authoritativeLease.HostId, StringComparison.Ordinal))
                    || (!string.IsNullOrWhiteSpace(command.AttemptId)
                        && !string.Equals(command.AttemptId, currentReview.AttemptId, StringComparison.Ordinal))))
            {
                return Results.Conflict(new Contract.ApiError(
                    "review-execution-attribution-mismatch",
                    "Remote command placement does not match the authoritative ReviewAttempt lease."));
            }
            var materializableRepository = MaterializableRepository(
                currentReview, scanner, projects, settings);
            if (!string.Equals(
                    request.Workspace.RepositoryId,
                    materializableRepository.RepositoryId,
                    StringComparison.Ordinal)
                || !string.Equals(
                    request.Workspace.ExpectedResultSha,
                    currentReview.Subject.ExpectedResultSha,
                    StringComparison.OrdinalIgnoreCase))
            {
                return Results.Conflict(new Contract.ApiError(
                    "review-subject-mismatch",
                    "Review workspace does not identify the immutable ReviewSubject."));
            }
            if (request.Outcome.Equals(Contract.ReviewOutcomeKinds.DeliveryMergeConflict, StringComparison.OrdinalIgnoreCase)
                && (request.Outcome != Contract.ReviewOutcomeKinds.DeliveryMergeConflict
                    || !Contract.ReviewTargetMergeConflictDto.IsValid(request, currentReview.Subject.Plan)
                    || !string.Equals(request.Workspace.ActualHead, currentReview.Subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
                    || request.Workspace.DirtyBefore || request.Workspace.DirtyAfter
                    || string.IsNullOrWhiteSpace(request.Workspace.TreeHash)))
                return Results.BadRequest(new Contract.ApiError("invalid-target-merge-conflict",
                    "A target merge conflict report requires a clean delivery proof, the integration tip and the conflicted files."));
            if (currentReview.Subject.Plan is { } immutablePlan
                && immutablePlan.Commands.Any(command => command.LibraryStep is not null)
                && !Contract.ReviewLibraryStepPolicy.ValidReport(
                    immutablePlan, request.Commands, request.Outcome))
            {
                return Results.Conflict(new Contract.ApiError(
                    "review-step-digest-mismatch",
                    "Review command evidence does not match the leased library step digest."));
            }

            if (!Contract.ReviewCheckoutReadPolicy.IsFailure(request)
                && Contract.ReviewToolchainFailurePolicy.IsUnavailable(
                    request.Commands, request.Artifacts))
            {
                request = request with
                {
                    Outcome = "ReviewInfra",
                    FailureClassification = "ToolUnavailable",
                    Summary = request.Summary
                              ?? "A verification command could not use its declared toolchain.",
                };
            }

            var submittedReportHash = RemoteReviewSettlementJournal.Hash(request);
            // The idempotency hash above binds the payload as submitted; everything
            // Studio stores or projects from here on carries the masked report.
            request = ReviewReportRedaction.Redact(request);
            var reviewTask = FindTask(scanner, currentReview.TaskKey);
            var frozenPlan = currentReview.Subject.Plan;
            var acceptedReplay = acceptedReport is not null;
            var priorReport = acceptedReplay && reviewTask is not null
                ? RemoteReviewSettlementJournal.Read(reviewTask.FolderPath, attemptId).Entry
                : null;
            if (priorReport is not null
                && RemoteReviewSettlementJournal.SubmittedReportHash(priorReport) is { } originalHash)
            {
                if (!string.Equals(originalHash, submittedReportHash, StringComparison.Ordinal))
                    return Results.Conflict(new Contract.ApiError(
                        "idempotency-conflict", "The review report key is bound to a different payload."));
                request = priorReport.Report;
            }
            if (reviewTask is not null && !acceptedReplay)
            {
                if (TaskModes.IsConcept(reviewTask.Mode) && request.Outcome != Contract.ReviewOutcomeKinds.DeliveryMergeConflict)
                {
                    var currentBriefHash = BriefVersionStore.ReadCurrent(reviewTask.FolderPath);
                    request = frozenPlan is null
                        ? request with
                        {
                            Outcome = "Inconclusive",
                            FailureClassification = "ConceptReviewIncomplete",
                            Summary = "The concept ReviewSubject has no frozen aspect plan; build and lint alone cannot pass this delivery.",
                        }
                        : Contract.ConceptRemoteReviewPolicy.Enforce(
                            frozenPlan,
                            currentReview.Subject.TaskRequirementsHash,
                            currentBriefHash,
                            request);
                }
                else if (frozenPlan is not null)
                {
                    request = request with { SkippedAspects = frozenPlan.SkippedAspects };
                }
            }

            var reviewOccurrenceKey = $"review-report:{attemptId}:{request.IdempotencyKey}";
            var priorReviewOccurrence = orchestration.GetByIdempotencyKey(reviewOccurrenceKey);
            var pendingReviewOccurrence = priorReviewOccurrence is not null
                && priorReviewOccurrence.Status is ("pending" or "leased" or "applying")
                && orchestration.GetOccurrence(priorReviewOccurrence.RunId)?.Shadow == false;

            var useEngine = MonolithTransitionSwitch.For(configuration, "ReviewReport") == OrchestrationExecutionMode.Engine
                || pendingReviewOccurrence;
            var oversizeFallback = false;
        PrepareSettlement:
            // A size refusal occurs before the authority write. Prepare the replacement
            // through the same route so the budget, continuation and verdict all agree.
            if (useEngine)
            {
                if (reviewTask is null)
                    return Results.NotFound(new Contract.ApiError("task-not-found", "Review task was not found."));
                var exhaustedAspects = request.Verdicts.Where(verdict =>
                    string.Equals(verdict.Classification, "review:unparseable", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(verdict.Classification, "ReviewInfra", StringComparison.OrdinalIgnoreCase))
                    .Select(verdict => verdict.Aspect).ToArray();
                if (exhaustedAspects.Length > 0 && !Contract.ReviewCheckoutReadPolicy.IsFailure(request))
                    request = request with
                    {
                        Outcome = "ReviewInfra",
                        FailureClassification = "AspectVerdictUnparseable",
                        Summary = $"Aspect verdict infrastructure failed for {string.Join(", ", exhaustedAspects)}; the aspect retry was exhausted.",
                    };
                if (MonolithTransitionAdapter.TransitionDecisionPolicyIsDeferredAcceptance(
                        currentReview.Subject.Plan?.BuildTestDeferredToBatch == true, request.Outcome)
                    && !request.Verdicts.Any(verdict =>
                        string.Equals(verdict.Aspect, "build-tests", StringComparison.Ordinal)
                        && string.Equals(verdict.Classification, "DeferredToBatch", StringComparison.Ordinal)))
                    request = request with
                    {
                        Verdicts = request.Verdicts.Append(new Contract.ReviewVerdictDto(
                            "build-tests", "deferred-to-batch", "DeferredToBatch",
                            "The complete suite is owned by the batch gate; per-card verification ran separately.")).ToArray(),
                    };
                if (!TryOutcome(request.Outcome, out var engineOutcome))
                    return Results.BadRequest(new Contract.ApiError("invalid-review-outcome", "Review outcome is invalid."));
                if (!acceptedReplay)
                    request = RecordFindingRound(request, reviewTask, currentReview, authority, engineOutcome)
                        .WithMeasuredCost(context.RequestServices.GetRequiredService<ITokenPricing>());
                var engineDiagnosis = acceptedReplay ? null
                    : RepeatedReviewDiagnosis(authority, reviewTask, currentReview, request);
                if (engineDiagnosis is not null) request = request with { Summary = engineDiagnosis.Summary };
                var engineReportHash = acceptedReplay && priorReport is { Version: >= RemoteReviewSettlementJournal.CurrentVersion }
                    ? RemoteReviewSettlementJournal.ReportHash(priorReport)
                    : RemoteReviewSettlementJournal.Hash(request);
                var engineSettleRequest = new SettleReviewAttemptRequest(
                    new AttemptWriteReference(attemptId, request.Fence, request.AuthorityEpoch,
                        request.IdempotencyKey), request.Workspace.ActualHead, engineOutcome,
                    request.FailureClassification, request.Summary,
                    DiagnosisRetryAllowed: DiagnosisRetryAllowed(request, engineDiagnosis));
                var rounds = projections.Read(reviewTask).Attempts.Where(round => round.AttemptId != attemptId).ToArray();
                var engineCardBudget = CardRoundBudget.Evaluate(
                    ReviewDecisionLog.ReadAll(configuration["TaskRepository"]!, reviewTask.ProjectName),
                    timeline.ReadAll(reviewTask.FolderPath), reviewTask.Id,
                    CardRoundBudget.ResolveAllowed(configuration));
                var payload = new StagePayload(
                    ReviewOutcome: request.Outcome,
                    ReviewSummary: request.Summary,
                    RunAttemptId: currentReview.SourceRunAttemptId,
                    ReviewSubjectId: currentReview.Subject.SubjectId,
                    ReviewAttemptId: attemptId,
                    ResultSha: currentReview.Subject.ExpectedResultSha,
                    ResultRef: currentReview.Subject.ResultRef,
                    Verdicts: request.Verdicts,
                    ReviewPlan: currentReview.Subject.Plan,
                    FailureClassification: request.FailureClassification,
                    AutomaticRoundsUsed: engineCardBudget.Used,
                    MaximumCardRounds: engineCardBudget.Allowed,
                    ConcernRoundsUsed: ReviewConcernRoundStore.Read(reviewTask.FolderPath)?.Used ?? 0,
                    MaximumConcernRounds: settings.Get(reviewTask.ProjectName).MaxReviewConcernRounds,
                    InfrastructureRetryAvailable: engineDiagnosis is null
                        && authority.HasReviewInfrastructureRetryBudget(attemptId),
                    DiagnosisRepeat: engineDiagnosis,
                    MaximumReissues: settings.Get(reviewTask.ProjectName).MaxAutoReissueAttempts
                        ?? configuration.GetValue("ReviewDecisionOrchestrator:MaxAutoReissueAttempts", 2),
                    ReissuesUsed: CountPriorAutomaticReissues(configuration["TaskRepository"],
                        reviewTask.ProjectName, reviewTask.Id),
                    DeliveredRounds: ReviewRoundBudgetStore.Read(reviewTask.FolderPath, rounds),
                    MaximumDeliveredRounds: settings.Get(reviewTask.ProjectName).MaxDeliveredReviewRounds);
                Contract.OrchestrationRunDto GetOrCreateOccurrence(bool replaceUnactivated = false)
                {
                    var existing = orchestration.GetByIdempotencyKey(reviewOccurrenceKey);
                    if (replaceUnactivated && existing is { Status: "pending" })
                    {
                        // A server interrupted before settling may have prepared an
                        // occurrence for the original report on an older release.
                        orchestration.CancelUnactivated(existing.RunId, "review-report-oversize");
                        existing = orchestration.GetByIdempotencyKey(reviewOccurrenceKey);
                    }
                    return existing is { Status: not "cancelled" }
                        ? existing
                        : orchestration.Create(reviewTask.ProjectName, reviewTask.Id,
                            Contract.OrchestrationStage.ReviewDecision,
                            JsonSerializer.Serialize(payload, Json),
                            reviewOccurrenceKey,
                            reviewTask.State, attemptId, request.Fence, request.AuthorityEpoch,
                            claimable: false, profile: "ReviewReport");
                }

                Contract.OrchestrationRunDto? occurrence = null;
                AttemptWriteResult engineSettled;
                try
                {
                    var contentBudget = acceptedReplay ? null
                        : MonolithTransitionAdapter.ReviewBudget(new ReviewBudgetFacts(
                            request.Outcome, request.Verdicts.SelectMany(Contract.ReviewFollowUpFinding.FromVerdict).ToArray(),
                            payload.ConcernRoundsUsed, payload.MaximumConcernRounds, engineCardBudget,
                            payload.DeliveredRounds ?? ReviewRoundBudgetLedger.Empty, attemptId,
                            payload.MaximumDeliveredRounds, ReviewRoundBudgetPolicy.DefaultConsecutiveBlockRounds,
                            payload.ReissuesUsed ?? 0, payload.MaximumReissues));
                    engineSettled = acceptedReplay
                        ? authority.SettleReview(engineSettleRequest)
                        : RemoteReviewSettlementJournal.PrepareAndSettle(reviewTask.FolderPath,
                            new RemoteReviewSettlementEntry
                            {
                                AttemptId = attemptId,
                                TaskKey = currentReview.TaskKey,
                                IdempotencyKey = request.IdempotencyKey,
                                ReportSha256 = engineReportHash,
                                SubmittedReportSha256 = submittedReportHash,
                                Report = request,
                                ReceivedAtUtc = DateTime.UtcNow,
                                ChangeSize = changeSizes.Measure(reviewTask, request, currentReview),
                            },
                            () => authority.GetReview(attemptId)?.Reports
                                .LastOrDefault(report => report.AuthorityStatus == AttemptWriteStatus.Accepted)
                                ?.IdempotencyKey,
                            () =>
                            {
                                // The journal's per-attempt gate also fences the receipt.
                                // A competing or rejected replay cannot replace it.
                                if (authority.GetReview(attemptId)?.Reports.Any(item =>
                                        item.AuthorityStatus == AttemptWriteStatus.Accepted) != true)
                                {
                                    occurrence = GetOrCreateOccurrence(oversizeFallback);
                                    CompletionContentEvidence.WriteAdmission(reviewTask.FolderPath, attemptId,
                                        request, engineReportHash, contentBudget?.RoundBudget.ContentAdmissions, occurrence.RunId,
                                        currentReview.Subject.Plan?.BriefSha256);
                                }
                                return authority.SettleReview(engineSettleRequest);
                            });
                }
                catch (RemoteReviewSettlementSizeException)
                {
                    if (oversizeFallback) return OversizeReviewIdentity();
                    request = OversizeReviewReport(request, logger, attemptId);
                    oversizeFallback = true;
                    goto PrepareSettlement;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (occurrence is not null && authority.GetReview(attemptId)?.Reports.Any(item =>
                            item.AuthorityStatus == AttemptWriteStatus.Accepted
                            && item.IdempotencyKey == request.IdempotencyKey) != true)
                    {
                        orchestration.CancelUnactivated(occurrence.RunId, "review-settlement-failed");
                        EngineDecisionWaitMarker.Clear(reviewTask.FolderPath, occurrence.RunId);
                        scanner.InvalidateCache();
                        scanner.PublishCoreFromKnownFolder(reviewTask.FolderPath);
                    }
                    logger.LogError(exception, "engine-review-settlement-failed attempt={AttemptId}", attemptId);
                    return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                        "The review report could not be journaled."),
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (RemoteReviewSettlementJournal.IsIdempotencyConflict(engineSettled))
                {
                    return Results.Conflict(new Contract.ApiError("idempotency-conflict",
                        "The review report key is bound to a different payload."));
                }
                if (!engineSettled.Accepted || engineSettled.ReviewAttempt is null)
                {
                    if (occurrence is not null)
                    {
                        orchestration.CancelUnactivated(occurrence.RunId, "review-settlement-rejected");
                        EngineDecisionWaitMarker.Clear(reviewTask.FolderPath, occurrence.RunId);
                        scanner.InvalidateCache();
                        scanner.PublishCoreFromKnownFolder(reviewTask.FolderPath);
                    }
                    return AttemptError(engineSettled);
                }
                occurrence ??= GetOrCreateOccurrence();
                try
                {
                    ReviewRoundBudgetStore.RecordAcceptedEngineReview(reviewTask.FolderPath, payload);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogError(exception, "engine-review-round-budget-write-failed attempt={AttemptId}", attemptId);
                    return Results.Json(new Contract.ApiError("review-round-budget-write-failed",
                        "The accepted review round could not be written."),
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                orchestration.Activate(occurrence.RunId);
                if (occurrence.Status is "pending" or "leased" or "applying")
                    EngineDecisionWaitMarker.Write(reviewTask.FolderPath, occurrence.RunId);
                scanner.InvalidateCache();
                scanner.PublishCoreFromKnownFolder(reviewTask.FolderPath);
                var engineReceivedAt = engineSettled.ReviewAttempt.Reports.LastOrDefault(report =>
                    report.IdempotencyKey == request.IdempotencyKey)?.ReceivedAt ?? DateTime.UtcNow;
                evidenceQueue.Enqueue(new RemoteReviewEvidenceProjectionRequest(
                    attemptId, engineSettled.ReviewAttempt.TaskKey, engineSettled.ReviewAttempt, request,
                    RemoteReviewReportEvidence.EvidenceFileName(attemptId), engineReportHash,
                    engineReceivedAt, DateTime.UtcNow));
                return Results.Ok(new Contract.ReviewReportDto(
                    "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                    attemptId, engineSettled.ReviewAttempt.Subject.SubjectId,
                    request.Outcome, request.FailureClassification, request.Summary,
                    engineReportHash, engineReceivedAt, RetryScheduled: false,
                    reviewTask.State,
                    EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Queued));
            }

            var reviewFollowUp = MonolithTransitionAdapter.ReviewFollowUp(
                request.Verdicts.Select(verdict => new Contract.ReviewFollowUpFinding(
                    verdict.Aspect,
                    verdict.Status,
                    verdict.Summary,
                    verdict.EvidenceChecked,
                    verdict.Missing,
                    verdict.Classification)),
                concernRoundsUsed: 0,
                maxConcernRounds: 1);
            var aspectRetryExhausted =
                reviewFollowUp.Action == Contract.ReviewFollowUpAction.RetryAspect
                && !Contract.ReviewCheckoutReadPolicy.IsFailure(request);
            if (aspectRetryExhausted)
            {
                // RemoteReviewWorkspace already reran each malformed aspect once.
                // A surviving RetryAspect result is review infrastructure, not a
                // concern about the delivered code and not another coding round.
                request = ClassifyRetryAspectExhaustion(request, reviewFollowUp);
            }
            if (!TryOutcome(request.Outcome, out var outcome))
                return Results.BadRequest(new Contract.ApiError(
                    "invalid-review-outcome",
                    "Outcome must be Pass, ProductFailure, IntegrationBranchDefect, ReviewInfra, "
                    + "Inconclusive, or Cancellation."));

            var batchDeferred = currentReview.Subject.Plan?.BuildTestDeferredToBatch == true;
            var batchDeferredAccepted = MonolithTransitionAdapter.TransitionDecisionPolicyIsDeferredAcceptance(batchDeferred, request.Outcome);
            // A replay restores the journaled report, which already carries the
            // deferred verdict; appending it again would change the payload hash.
            if (batchDeferredAccepted && !request.Verdicts.Any(verdict =>
                    string.Equals(verdict.Aspect, "build-tests", StringComparison.Ordinal)
                    && string.Equals(verdict.Classification, "DeferredToBatch", StringComparison.Ordinal)))
            {
                request = request with
                {
                    Verdicts = request.Verdicts.Append(new Contract.ReviewVerdictDto(
                        "build-tests", "deferred-to-batch", "DeferredToBatch",
                        "The complete suite is owned by the batch gate; per-card verification ran separately.")).ToArray(),
                };
            }

            // Prepare the canonical payload before the authority can become terminal.
            // A killed process between SettleReview and any projection can then be
            // recovered without accepting a second review or guessing a gate verdict.
            var preparedTask = FindTask(scanner, currentReview.TaskKey);
            if (preparedTask is null)
                return Results.Json(new Contract.ApiError("task-not-found", "Review task was not found in the monolith store."),
                    statusCode: StatusCodes.Status404NotFound);
            if (!acceptedReplay)
                request = RecordFindingRound(request, preparedTask, currentReview, authority, outcome)
                    .WithMeasuredCost(context.RequestServices.GetRequiredService<ITokenPricing>());
            request = request with { Verdicts = MonolithTransitionAdapter.MergeReviewVerdicts(request.Verdicts) };
            var originalVerdicts = request.Verdicts;
            var previousRounds = projections.Read(preparedTask).Attempts
                .Where(round => round.AttemptId != attemptId).ToArray();
            var roundSeed = ReviewRoundBudgetStore.Read(preparedTask.FolderPath, previousRounds);
            var cardBudget = CardRoundBudget.Evaluate(
                ReviewDecisionLog.ReadAll(configuration["TaskRepository"]!, preparedTask.ProjectName),
                timeline.ReadAll(preparedTask.FolderPath), preparedTask.Id,
                CardRoundBudget.ResolveAllowed(configuration));
            var budgetDecision = MonolithTransitionAdapter.ReviewBudget(new ReviewBudgetFacts(
                outcome.ToString(),
                originalVerdicts.SelectMany(Contract.ReviewFollowUpFinding.FromVerdict).ToArray(),
                ReviewConcernRoundStore.Read(preparedTask.FolderPath)?.Used ?? 0,
                settings.Get(preparedTask.ProjectName).MaxReviewConcernRounds,
                cardBudget, roundSeed, attemptId,
                settings.Get(preparedTask.ProjectName).MaxDeliveredReviewRounds,
                ReviewRoundBudgetPolicy.DefaultConsecutiveBlockRounds,
                CountPriorAutomaticReissues(configuration["TaskRepository"], preparedTask.ProjectName, preparedTask.Id),
                settings.Get(preparedTask.ProjectName).MaxAutoReissueAttempts
                    ?? configuration.GetValue("ReviewDecisionOrchestrator:MaxAutoReissueAttempts", 2), acceptedReplay));
            var roundBudget = budgetDecision.RoundBudget;
            var blockingAspects = budgetDecision.BlockingAspects;
            var cardAction = budgetDecision.CardAction;
            var shouldDegrade = budgetDecision.ShouldDegrade;
            reviewFollowUp = budgetDecision.FollowUp;
            // A deferred build/test gate cannot admit this delivery to a batch
            // while a concrete review concern still owns a coding fix round.
            // The later concern path moves the card to Ready; its next review
            // may enter the batch after that fix is checked.
            var preAdmission = MonolithTransitionAdapter.ReviewPreAdmission(
                batchDeferredAccepted, reviewFollowUp.Action);
            var waitForConcernFix = preAdmission.WaitForFixRound;
            var deferToBatch = preAdmission.DeferToBatch;
            if (shouldDegrade)
            {
                request = MonolithTransitionAdapter.ReviewRoundBudgetPolicyApplyRemoteReport(request, roundBudget);
                if (string.Equals(request.Outcome, "Pass", StringComparison.OrdinalIgnoreCase))
                    outcome = ReviewTerminalOutcome.Pass;
            }
            var deliveredRound = outcome is ReviewTerminalOutcome.Pass or ReviewTerminalOutcome.ProductFailure
                or ReviewTerminalOutcome.IntegrationBranchDefect
                ? new DeliveredReviewRound(
                    attemptId, blockingAspects, shouldDegrade ? roundBudget.DegradedAspects : [],
                    SpentBy: roundBudget.SpentBy,
                    BlockingFindingKeys: MonolithTransitionAdapter.BlockingReviewFindingKeys(originalVerdicts))
                : null;
            RemoteReviewContinuation? continuation = null;
            var repeatedDiagnosis = acceptedReplay ? null
                : RepeatedReviewDiagnosis(authority, preparedTask, currentReview, request);
            if (!acceptedReplay && string.Equals(preparedTask.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
            {
                if (repeatedDiagnosis is not null)
                {
                    request = request with { Summary = repeatedDiagnosis.Summary };
                    var fix = repeatedDiagnosis.TaskState == TaskStates.Ready;
                    continuation = new RemoteReviewContinuation(
                        fix ? RemoteReviewContinuationKind.DiagnosisFixRound : RemoteReviewContinuationKind.DiagnosisEscalation,
                        repeatedDiagnosis.Summary, [], 0, cardBudget,
                        Base: fix ? ReviewFixRoundBase.ForReview(
                            currentReview, ReviewSubjectStore.Read(preparedTask.FolderPath), DateTime.UtcNow) : null);
                }
                else if (outcome == ReviewTerminalOutcome.DeliveryPredatesReviewPlan)
                {
                    var mergeBase = ReviewFixRoundBase.ForReview(
                        currentReview, ReviewSubjectStore.Read(preparedTask.FolderPath), DateTime.UtcNow);
                    if (mergeBase is not null)
                    {
                        var skewPlan = currentReview.Subject.Plan is { PlanCommitSha: { } planCommit } plan
                            && ReviewSubjectStore.IsValidResultSha(planCommit)
                            ? new ReviewPlanSkewPlan(planCommit, plan.BuildProfileFingerprint, plan.BriefSha256)
                            : ReviewSubjectStore.IsValidResultSha(request.Workspace.IntegrationTipSha)
                                ? new ReviewPlanSkewPlan(request.Workspace.IntegrationTipSha!,
                                    currentReview.Subject.Plan?.BuildProfileFingerprint, currentReview.Subject.Plan?.BriefSha256)
                                : null;
                        continuation = new RemoteReviewContinuation(
                            RemoteReviewContinuationKind.PlanMergeRound,
                            $"{request.Summary}\n\nStart from the full result ref `{mergeBase.Ref}` "
                            + $"at `{mergeBase.CommitSha}`. Prepare the recovery against plan commit `{skewPlan?.CommitSha}`. "
                            + "The platform owns Git and workspace mutations. Resolve any content conflicts on the assigned base, "
                            + "and submit the prepared result for review. "
                            + "Do not treat the previous review as a product failure.",
                            [], settings.Get(preparedTask.ProjectName).MaxReviewConcernRounds,
                            cardBudget, Base: mergeBase, SkewPlan: skewPlan);
                    }
                }
                else if (budgetDecision.Escalate)
                    continuation = new RemoteReviewContinuation(
                        RemoteReviewContinuationKind.BudgetEscalation, string.Empty,
                        blockingAspects, settings.Get(preparedTask.ProjectName).MaxReviewConcernRounds,
                        cardBudget, deliveredRound, roundSeed);
                else if (RemoteReviewContinuationPolicy.OpensFindingRound(outcome, reviewFollowUp.Action))
                {
                    // AGT-3056: the round continues on the delivery this review graded.
                    var fixRoundBase = ReviewFixRoundBase.ForReview(
                        currentReview, ReviewSubjectStore.Read(preparedTask.FolderPath), DateTime.UtcNow);
                    continuation = new RemoteReviewContinuation(
                        RemoteReviewContinuationKind.FindingRound,
                        BuildRemoteFindingFollowUp(reviewFollowUp.Findings, attemptId, fixRoundBase is not null),
                        reviewFollowUp.Findings.Select(item => item.Aspect).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                        settings.Get(preparedTask.ProjectName).MaxReviewConcernRounds,
                        cardBudget with { Used = cardBudget.Used + 1 }, deliveredRound, roundSeed,
                        fixRoundBase);
                }
            }
            // A format-3 replay restores the bounded stored report above. Its
            // accepted hash still identifies the full report that was settled.
            var preparedHash = acceptedReplay && priorReport is { Version: >= RemoteReviewSettlementJournal.CurrentVersion }
                ? RemoteReviewSettlementJournal.ReportHash(priorReport)
                : RemoteReviewSettlementJournal.Hash(request);
            // Only an accepted report owns a journal; a replayed rejected key is
            // answered by the authority like any other unaccepted report.
            var replay = currentReview.Reports.Any(report => report.AuthorityStatus == AttemptWriteStatus.Accepted
                && string.Equals(report.IdempotencyKey, request.IdempotencyKey, StringComparison.Ordinal));
            if (replay)
            {
                var replayJournal = RemoteReviewSettlementJournal.Read(preparedTask.FolderPath, attemptId);
                if (replayJournal.Status == RemoteReviewSettlementReadStatus.Repair
                    || replayJournal.Status == RemoteReviewSettlementReadStatus.Missing
                       && !File.Exists(Path.Combine(preparedTask.FolderPath,
                           RemoteReviewReportEvidence.EvidenceFileName(attemptId))))
                    return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                        replayJournal.Reason ?? "The settled report has no recoverable journal or evidence."),
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                if (replayJournal.Entry is { } prior
                    && RemoteReviewSettlementJournal.ReportHash(prior) != preparedHash)
                    return Results.Conflict(new Contract.ApiError("idempotency-conflict",
                        "The review report key is bound to a different payload."));
            }
            RemoteDeliverySettlementRecord? preparedDelivery = null;
            // A batch-deferred pass owes no per-card integration: the batch gate
            // publishes it, so no delivery record may tell recovery to integrate
            // or to settle it as a failed gate.
            if (!replay && continuation is null && outcome is not (
                    ReviewTerminalOutcome.InfrastructureFailure or ReviewTerminalOutcome.DeliveryPredatesReviewPlan
                    or ReviewTerminalOutcome.DeliveryMergeConflict)
                && !deferToBatch && !waitForConcernFix
                && string.Equals(preparedTask.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
            {
                var sourceRun = authority.GetRun(currentReview.SourceRunAttemptId);
                var plan = currentReview.Subject.Plan
                    ?? ToSubject(currentReview, scanner, projects, settings, remoteReviewPlans, out _, out _).Plan;
                // The authority settles the parsed outcome; the journaled decision
                // carries that spelling, never the raw report string.
                var decision = MonolithTransitionAdapter.RemoteDeliveryIntegration(
                    HasSettledResultEnvelope(sourceRun), outcome.ToString(), plan, request.Verdicts);
                var projectSettings = settings.Get(preparedTask.ProjectName);
                var subject = ReviewSubjectStore.Read(preparedTask.FolderPath);
                preparedDelivery = new RemoteDeliverySettlementRecord
                {
                    TaskKey = currentReview.TaskKey,
                    ReviewAttemptId = attemptId,
                    JournalRequired = true,
                    Outcome = outcome.ToString(),
                    ShouldIntegrate = decision.ShouldIntegrate,
                    BuildTestGate = decision.BuildTestGate.ToString(),
                    GateReason = decision.Reason,
                    IntegrationBranch = TaskIntegrationBranch.Resolve(preparedTask, projectSettings.IntegrationBranch),
                    IntegrationStrategy = projectSettings.IntegrationStrategy,
                    PipelineType = PipelineTypes.Resolve(preparedTask),
                    DeliveredAtUtc = subject?.CompletedAtUtc
                        ?? (sourceRun?.TerminalAt is { } terminalAt
                            ? new DateTimeOffset(DateTime.SpecifyKind(terminalAt, DateTimeKind.Utc))
                            : DateTimeOffset.UtcNow),
                    Stage = RemoteDeliverySettlementStage.IntegrationPending,
                    RecordedAtUtc = DateTimeOffset.UtcNow,
                };
            }
            var settleRequest = new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    attemptId,
                    request.Fence,
                    request.AuthorityEpoch,
                    request.IdempotencyKey),
                request.Workspace.ActualHead,
                outcome,
                request.FailureClassification,
                request.Summary, DiagnosisRetryAllowed(request, repeatedDiagnosis));
            AttemptWriteResult settled;
            try
            {
                settled = replay
                    ? authority.SettleReview(settleRequest)
                    : RemoteReviewSettlementJournal.PrepareAndSettle(
                        preparedTask.FolderPath,
                        new RemoteReviewSettlementEntry
                        {
                            AttemptId = attemptId,
                            TaskKey = currentReview.TaskKey,
                            IdempotencyKey = request.IdempotencyKey,
                            ReportSha256 = preparedHash,
                            SubmittedReportSha256 = submittedReportHash,
                            Report = request,
                            Delivery = preparedDelivery,
                            ReviewBudgetDecision = shouldDegrade ? roundBudget : null,
                            ReviewBudgetOriginalVerdicts = shouldDegrade ? originalVerdicts : null,
                            CardBudget = shouldDegrade && cardAction == CardRoundBudgetAction.DegradeToFollowUp
                                ? cardBudget : null,
                            Continuation = continuation,
                            ReceivedAtUtc = DateTime.UtcNow,
                            ChangeSize = changeSizes.Measure(preparedTask, request, currentReview),
                        },
                        () => authority.GetReview(attemptId)?.Reports
                            .LastOrDefault(report => report.AuthorityStatus == AttemptWriteStatus.Accepted)
                            ?.IdempotencyKey,
                        () =>
                        {
                            if (authority.GetReview(attemptId)?.Reports.Any(item =>
                                    item.AuthorityStatus == AttemptWriteStatus.Accepted) != true)
                                CompletionContentEvidence.WriteAdmission(preparedTask.FolderPath, attemptId,
                                    request, preparedHash, roundBudget.ContentAdmissions,
                                    reviewBriefVersion: currentReview.Subject.Plan?.BriefSha256);
                            return authority.SettleReview(settleRequest);
                        });
            }
            catch (RemoteReviewSettlementSizeException)
            {
                if (oversizeFallback) return OversizeReviewIdentity();
                request = OversizeReviewReport(request, logger, attemptId);
                oversizeFallback = true;
                goto PrepareSettlement;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "review-settlement-journal-write-failed attempt={AttemptId}", attemptId);
                return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                    "The review settlement journal could not be written."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            // Only a journal bound to the accepted key may back the acknowledgement;
            // an accepted report without it is a typed repair state, never a pass.
            if (settled.Status == AttemptWriteStatus.Accepted
                && RemoteReviewSettlementJournal.Read(preparedTask.FolderPath, attemptId).Entry?.IdempotencyKey
                   != request.IdempotencyKey)
            {
                logger.LogError("review-settlement-repair-required attempt={AttemptId} reason=accepted-without-journal",
                    attemptId);
                return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                    "The accepted report has no matching settlement journal."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            if (RemoteReviewSettlementJournal.IsIdempotencyConflict(settled))
                return Results.Conflict(new Contract.ApiError("idempotency-conflict",
                    "The review report key is bound to a different payload."));
            if (!settled.Accepted || settled.ReviewAttempt is null)
                return AttemptError(settled);

            if (!acceptedReplay
                && preparedTask.State == TaskStates.AutoReview
                && MonolithTransitionSwitch.For(configuration, "ReviewReport") == OrchestrationExecutionMode.Shadow)
            {
                var shadowPayload = new StagePayload(
                    ReviewOutcome: request.Outcome,
                    ReviewSummary: request.Summary,
                    RunAttemptId: currentReview.SourceRunAttemptId,
                    ReviewSubjectId: currentReview.Subject.SubjectId,
                    ReviewAttemptId: attemptId,
                    ResultSha: currentReview.Subject.ExpectedResultSha,
                    ResultRef: currentReview.Subject.ResultRef,
                    Verdicts: request.Verdicts,
                    ReviewPlan: currentReview.Subject.Plan,
                    FailureClassification: request.FailureClassification,
                    AutomaticRoundsUsed: cardBudget.Used,
                    MaximumCardRounds: cardBudget.Allowed,
                    ConcernRoundsUsed: ReviewConcernRoundStore.Read(preparedTask.FolderPath)?.Used ?? 0,
                    MaximumConcernRounds: settings.Get(preparedTask.ProjectName).MaxReviewConcernRounds,
                    InfrastructureRetryAvailable: authority.HasReviewInfrastructureRetryBudget(attemptId),
                    DiagnosisRepeat: repeatedDiagnosis,
                    MaximumReissues: settings.Get(preparedTask.ProjectName).MaxAutoReissueAttempts
                        ?? configuration.GetValue("ReviewDecisionOrchestrator:MaxAutoReissueAttempts", 2),
                    ReissuesUsed: CountPriorAutomaticReissues(configuration["TaskRepository"],
                        preparedTask.ProjectName, preparedTask.Id),
                    DeliveredRounds: roundSeed,
                    MaximumDeliveredRounds: settings.Get(preparedTask.ProjectName).MaxDeliveredReviewRounds);
                var shadowJson = JsonSerializer.Serialize(shadowPayload, Json);
                var shadowDecision = MonolithTransitionAdapter.Decide(
                    MonolithTransitionAdapter.StageDecisionPolicyFacts(preparedTask.Id, 0, shadowPayload));
                orchestration.Create(preparedTask.ProjectName, preparedTask.Id,
                    Contract.OrchestrationStage.ReviewDecision, shadowJson,
                    $"review-report:{attemptId}:{request.IdempotencyKey}",
                    preparedTask.State, attemptId, request.Fence, request.AuthorityEpoch,
                    profile: "ReviewReport", shadow: true,
                    monolithAction: shadowDecision.Action.ToString(),
                    monolithReason: shadowDecision.Reason);
            }
            var executionLedger = context.RequestServices.GetRequiredService<IModelSelectionService>();
            foreach (var command in request.Commands)
                if (command.ModelSelection?.LedgerId is { } selectionId) executionLedger.RecordExecution(
                    selectionId, command.CliType ?? command.ModelSelection.Route.CliType, command.ExitCode is not null and not 0);


            // The authority verdict is durable here. Closing the exact probe
            // cannot depend on the later delivery lane transition succeeding.
            if (settled.ReviewAttempt.Outcome == ReviewTerminalOutcome.Pass)
                causeBreakers.ObserveGreen(settled.ReviewAttempt.TaskKey, settled.ReviewAttempt.AttemptId);

            var task = FindTask(scanner, settled.ReviewAttempt.TaskKey);
            if (task is null)
                return Results.Json(
                    new Contract.ApiError("task-not-found", "Review task was not found in the monolith store."),
                    statusCode: StatusCodes.Status404NotFound);

            if (settled.Status == AttemptWriteStatus.Accepted)
                DeliveryFailureEvidence.RecordReview(task.FolderPath, request);

            // Count the review-side build and test minutes before batch
            // admission, so a failed admission still reports them. Replays
            // find the fact written by the first settlement.
            batchPilot.RecordReviewVerification(task.ProjectName, settled.ReviewAttempt,
                request.Commands);

            // Record only accepted deliveries, keyed by the fenced attempt id.
            // A report replay repairs this projection without charging twice.
            // Charge the round while the card is still in the folder resolved
            // above: the batch-gate fallback below can move it to another lane.
            try
            {
                if (deliveredRound is not null)
                {
                    ReviewRoundBudgetStore.Record(task.FolderPath, roundSeed, deliveredRound);
                    if (authority.GetTaskProjection(settled.ReviewAttempt.TaskKey).CurrentReviewAttempt?.AttemptId == attemptId)
                        ReviewPlanSkewAllowance.ReleasePlan(task.FolderPath);
                }
                if (shouldDegrade && CreateReviewBudgetFollowUpCard(
                        task, attemptId, originalVerdicts, roundBudget, mutations, scanner) is null)
                    return Results.Json(new Contract.ApiError(
                        "review-budget-follow-up-create-failed",
                        "The review report was recorded, but its budget follow-up card could not be created."),
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                if (shouldDegrade && cardAction == CardRoundBudgetAction.DegradeToFollowUp)
                    CardRoundBudgetReceipt.RecordDispositionOnce(
                        timeline, task.FolderPath, attemptId, cardBudget,
                        roundBudget.DegradedAspects, CardRoundBudgetAction.DegradeToFollowUp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "review-round-budget-write-failed attempt={AttemptId}", attemptId);
                return Results.Json(new Contract.ApiError(
                    "review-round-budget-write-failed",
                    "The review report was recorded, but its lifetime round budget could not be written."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (context.RequestServices.GetService<IGateFailureFingerprintCounter>() is { } fingerprints)
                foreach (var command in Contract.ReviewFlakeEvidencePolicy.UnprovenFailures(request))
                    await fingerprints.RecordAndReadCardsAsync(
                        Contract.FailureItemFingerprint.Compute(command.NewFailures!), task.Key ?? task.Id,
                        $"review-unproven-flake:{attemptId}:{command.StepId}", ct);

            var receivedAt = settled.ReviewAttempt.Reports
                .LastOrDefault(report => string.Equals(
                    report.IdempotencyKey,
                    request.IdempotencyKey,
                    StringComparison.Ordinal))
                ?.ReceivedAt
                ?? DateTime.UtcNow;
            string? emergencyBatchState = task.State == TaskStates.AutoReview ? null : task.State;
            if (deferToBatch && task.State == TaskStates.AutoReview)
            {
                var batchSource = authority.GetRun(settled.ReviewAttempt.SourceRunAttemptId);
                if (batchSource is null)
                {
                    batchPilot.ReportAdmissionFailure(task, settled.ReviewAttempt,
                        "The batch source run is missing.");
                    return Results.Json(new Contract.ApiError(
                        "batch-gate-evidence-missing", "The batch source run is missing."),
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                var hostStopping = context.RequestServices
                    .GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
                try
                {
                    await batchPilot.EnqueueAsync(task, settled.ReviewAttempt, batchSource,
                        new DateTimeOffset(DateTime.SpecifyKind(receivedAt, DateTimeKind.Utc)),
                        hostStopping).ConfigureAwait(false);
                    batchPilot.ClearAdmissionFailure(task, settled.ReviewAttempt);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "batch-gate-enqueue-failed attempt={AttemptId}", attemptId);
                    Exception? fallbackFailure = null;
                    try
                    {
                        await batchPilot.RunEmergencyFallbackAsync(task,
                            settled.ReviewAttempt, batchSource,
                            new DateTimeOffset(DateTime.SpecifyKind(receivedAt, DateTimeKind.Utc)),
                            hostStopping).ConfigureAwait(false);
                        emergencyBatchState = FindTask(scanner, task.Id)?.State;
                    }
                    catch (Exception fallbackError)
                    {
                        logger.LogError(fallbackError,
                            "batch-gate-emergency-fallback-failed attempt={AttemptId}", attemptId);
                        fallbackFailure = fallbackError;
                    }
                    // AGT-3219: a queue overrun of the emergency gate admits the
                    // review to the batch queue; the card stays in Auto Review.
                    if (emergencyBatchState is not (TaskStates.HumanReview or TaskStates.Escalated)
                        && !batchPilot.IsQueuedForBatch(settled.ReviewAttempt.AttemptId))
                    {
                        batchPilot.ReportAdmissionFailure(task, settled.ReviewAttempt,
                            $"Queue: {ex.Message}; per-task gate: "
                            + $"{fallbackFailure?.Message ?? "did not finish"}.");
                        return Results.Json(new Contract.ApiError(
                            "batch-gate-evidence-missing",
                            "The settled review could not enter the durable batch queue or finish its per-task gate."),
                            statusCode: StatusCodes.Status503ServiceUnavailable);
                    }
                    batchPilot.ClearAdmissionFailure(task, settled.ReviewAttempt);
                }
            }
            var reportHash = replay && priorReport is not null
                ? RemoteReviewSettlementJournal.ReportHash(priorReport)
                : preparedHash;

            // The authority already settled this delivery. Requeue unfinished
            // journaled evidence, then return without repeating integration.
            if (settled.Status == AttemptWriteStatus.Duplicate)
            {
                // A replay can arrive after settlement but before the volatile
                // evidence handoff. The durable journal remains the recovery owner.
                if (RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId).Entry is
                    { EvidenceComplete: false, RepairReason: null } pending
                    && pending.NextEvidenceAttemptUtc <= DateTime.UtcNow)
                    evidenceQueue.Enqueue(new RemoteReviewEvidenceProjectionRequest(
                        attemptId, settled.ReviewAttempt.TaskKey, settled.ReviewAttempt, request,
                        RemoteReviewReportEvidence.EvidenceFileName(attemptId), reportHash,
                        receivedAt, DateTime.UtcNow));
                logger.LogInformation(
                    "review-report-duplicate attempt={AttemptId} outcome={Outcome} roundTripMs={RoundTripMs}",
                    attemptId, request.Outcome, (long)reportStopwatch.Elapsed.TotalMilliseconds);
                return Results.Ok(new Contract.ReviewReportDto(
                    "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                    attemptId,
                    settled.ReviewAttempt.Subject.SubjectId,
                    request.Outcome,
                    request.FailureClassification,
                    request.Summary,
                    reportHash,
                    receivedAt,
                    RetryScheduled: false,
                    emergencyBatchState ?? task.State,
                    EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Duplicate));
            }

            // AGT-2819: every deterministic gate was measured on the merge base
            // before its failure was attributed, so this report also carries the
            // integration branch's own health. Record it and alert the operator
            // feed on the day a gate turns red, naming the step and the commits
            // it turned red between.
            var branchGateFindings = await integrationGates.RecordAsync(
                task,
                settled.ReviewAttempt.Subject.Plan,
                request.Commands,
                settled.ReviewAttempt.Subject.Plan?.IntegrationRef,
                settled.ReviewAttempt.AttemptId,
                receivedAt,
                ct).ConfigureAwait(false);
            if (branchGateFindings.Count > 0)
            {
                logger.LogWarning(
                    "review-integration-branch-gate-red attempt={AttemptId} branch={Branch} steps={Steps}",
                    attemptId,
                    settled.ReviewAttempt.Subject.Plan?.IntegrationRef,
                    string.Join(", ", branchGateFindings.Select(finding => finding.StepId)));
            }

            if (settled.ReviewAttempt.Outcome == ReviewTerminalOutcome.Pass && !batchDeferred)
            {
                settings.MarkBuildProfileRemotelyValidated(
                    task.ProjectName,
                    settled.ReviewAttempt.Subject.Plan?.BuildProfileFingerprint,
                    settled.ReviewAttempt.AttemptId,
                    request.ExecutorId,
                    request.Workspace.ActualHead,
                    receivedAt);
            }

            // Two-phase report (AGT-2762): the settlement above is durable and
            // fenced; task-folder evidence (grade markdown, aspect files,
            // timeline entries) is projected afterwards on a background queue
            // so a slow host cannot hold this request open past the runner's
            // report timeout. Enqueueing is deferred until after the lane
            // transition below (on every path, including its error returns)
            // so the worker's own fresh task-folder lookup never races this
            // same request's synchronous lane move; enqueueing at settlement
            // instead would win that race often enough to force retries, and
            // every path still enqueues exactly once because a replay of this
            // idempotency key answers Duplicate before reaching here again.
            var evidenceFile = RemoteReviewReportEvidence.EvidenceFileName(attemptId);
            void EnqueueEvidenceProjection() => evidenceQueue.Enqueue(new RemoteReviewEvidenceProjectionRequest(
                attemptId,
                settled.ReviewAttempt.TaskKey,
                settled.ReviewAttempt,
                request,
                evidenceFile,
                reportHash,
                receivedAt,
                EnqueuedAtUtc: DateTime.UtcNow));

            if (outcome == ReviewTerminalOutcome.DeliveryMergeConflict)
            {
                // The settlement reconciler owns the handoff after this acknowledged report.
                // Git attribution and the lane move can run after the executor releases its slot.
                EnqueueEvidenceProjection();
                return Results.Ok(new Contract.ReviewReportDto(
                    "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                    attemptId, settled.ReviewAttempt.Subject.SubjectId,
                    request.Outcome, request.FailureClassification, request.Summary,
                    reportHash, receivedAt, RetryScheduled: false, task.State));
            }

            if (continuation is not null)
            {
                var journaled = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId).Entry;
                if (journaled is null || !await RemoteReviewContinuationProjection.ApplyAsync(
                        task, journaled, scanner, transitions, mutations, timeline, logger,
                        () => MonolithTransitionSwitch.For(configuration, "ReviewReport")
                            != OrchestrationExecutionMode.Engine, ct))
                {
                    EnqueueEvidenceProjection();
                    return Results.Json(new Contract.ApiError("review-continuation-write-failed",
                        "The review report was recorded, but its journaled continuation is still pending."),
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                EnqueueEvidenceProjection();
                return Results.Ok(new Contract.ReviewReportDto(
                    "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                    attemptId, settled.ReviewAttempt.Subject.SubjectId,
                    request.Outcome, request.FailureClassification, request.Summary,
                    reportHash, receivedAt, RetryScheduled: false,
                    (scanner.FindJob(task.Id, task.WatchPath) ?? task).State,
                    EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Queued));
            }

            if (deferToBatch)
            {
                EnqueueEvidenceProjection();
                return Results.Ok(new Contract.ReviewReportDto(
                    "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                    attemptId, settled.ReviewAttempt.Subject.SubjectId,
                    request.Outcome, request.FailureClassification, request.Summary,
                    reportHash, receivedAt, RetryScheduled: false,
                    emergencyBatchState ?? TaskStates.AutoReview,
                    EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Queued));
            }

            var infrastructureFailure = string.Equals(
                request.Outcome,
                "ReviewInfra",
                StringComparison.OrdinalIgnoreCase);
            // AGT-3089: a worker that predates the diagnosis contract gives the
            // same report on every retry of the unchanged subject. It escalates
            // at once instead of feeding the cause breaker or the retry budget.
            var diagnosisContractUnsupported = infrastructureFailure
                && !Contract.ReviewReportDiagnosisPolicy.RetriesOnUnchangedSubject(request.FailureClassification);
            var probeFailed = false;
            FailureInterventionResult? intervention = null;
            CauseBreakerOutcome? causeBreaker = null;
            var interventionStep = PipelineCatalogue.FindStep(PipelineCatalogue.FailureInterventionStepId)!;
            var breakerEnabled = causeBreakers.IsEnabled(task.ProjectName);
            if (infrastructureFailure
                && !string.Equals(request.FailureClassification, "DiskFull", StringComparison.OrdinalIgnoreCase)
                && !aspectRetryExhausted
                && repeatedDiagnosis is null
                && !diagnosisContractUnsupported
                && (breakerEnabled
                    || PipelineStepConfigResolver.IsEnabled(settings.Get(task.ProjectName), interventionStep)))
            {
                var failedCommand = request.Commands.FirstOrDefault(command => command.ExitCode is not null and not 0)
                    ?? request.Commands.FirstOrDefault();
                var stdoutTail = ReviewArtifactTail(request.Artifacts, failedCommand?.StdoutSha256)
                    ?? request.Summary;
                var stderrTail = ReviewArtifactTail(request.Artifacts, failedCommand?.StderrSha256)
                    ?? request.Summary;
                var evidencePointers = request.Artifacts
                    .Where(artifact => failedCommand is not null
                        && (string.Equals(artifact.Sha256, failedCommand.StdoutSha256, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(artifact.Sha256, failedCommand.StderrSha256, StringComparison.OrdinalIgnoreCase)))
                    .Select(artifact => artifact.Name)
                    .Prepend(evidenceFile)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var failureEvidence = new FailureCommandEvidence(
                    request.FailureClassification ?? request.Outcome,
                    request.Outcome,
                    failedCommand?.ExitCode,
                    failedCommand is null ? null : (long)(failedCommand.FinishedAt - failedCommand.StartedAt).TotalMilliseconds,
                    stdoutTail,
                    stderrTail,
                    failedCommand?.StepId,
                    evidencePointers);
                if (breakerEnabled)
                {
                    // AGT-W57: count the cause fleet-wide. Below the threshold
                    // the ordinary bounded retry applies; at it, one cause card
                    // is raised and this card waits on it.
                    var planned = settled.ReviewAttempt.Subject.Plan?.Commands.FirstOrDefault(command =>
                        failedCommand is not null
                        && string.Equals(command.StepId, failedCommand.StepId, StringComparison.OrdinalIgnoreCase));
                    var failureText = string.Join("\n", new[] { request.Summary, stderrTail, stdoutTail }
                        .Where(text => !string.IsNullOrWhiteSpace(text))
                        .Distinct(StringComparer.Ordinal));
                    var fingerprint = CauseFingerprintPolicy.Compute(
                        request.Outcome,
                        request.FailureClassification,
                        failureText,
                        failedCommand?.ExitCode,
                        CauseFingerprintPolicy.Toolchain(planned, failedCommand?.FileName));
                    causeBreaker = causeBreakers.Observe(
                        task,
                        settled.ReviewAttempt.TaskKey,
                        settled.ReviewAttempt.AttemptId,
                        fingerprint,
                        failureEvidence,
                        failureText);
                    intervention = causeBreaker.Intervention;
                }
                else
                {
                    intervention = await failureInterventions.RaiseAsync(task, failureEvidence, ct);
                }
            }
            if (repeatedDiagnosis is null && breakerEnabled && request.FailureClassification != "DiskFull"
                && settled.ReviewAttempt.Outcome != ReviewTerminalOutcome.Pass)
                probeFailed = causeBreakers.ObserveProbeFailure(task,
                    settled.ReviewAttempt.TaskKey, settled.ReviewAttempt.AttemptId, request.Outcome);
            var retry = infrastructureFailure && MonolithTransitionAdapter.TransitionDecisionPolicyRetryInfrastructure(
                authority.HasReviewInfrastructureRetryBudget(settled.ReviewAttempt.AttemptId),
                aspectRetryExhausted, intervention is not null, probeFailed, !diagnosisContractUnsupported,
                request.FailureClassification);
            var repeatDiagnosis = infrastructureFailure
                ? RecordInfrastructureRepeatDiagnosis(authority, timeline, task, settled.ReviewAttempt)
                : null;
            var taskState = TaskStates.AutoReview;
            if (retry)
            {
                // AGT-2841: the successor attempt used to be minted in the same
                // instant as this report, so a host outage that took a few
                // minutes to clear burned the whole retry budget in one breath
                // and, once the FailureIntervention step withheld a retry, left
                // the card sitting in Auto Review with no automatic next attempt
                // at all. ReviewInfrastructureRetryScheduler creates the
                // successor once the bounded backoff elapses; this request only
                // records when that is and why.
                var review = settled.ReviewAttempt;
                var scheduleReason = string.IsNullOrWhiteSpace(request.Summary)
                    ? request.FailureClassification ?? request.Outcome
                    : $"{request.FailureClassification ?? request.Outcome}: {request.Summary}";
                var schedule = authority.ScheduleReviewInfrastructureRetry(review.AttemptId, scheduleReason);
                if (!schedule.Accepted)
                    return AttemptError(new AttemptWriteResult(schedule.Status, schedule.AttemptId, schedule.Message));

                timeline.Append(
                    task.FolderPath,
                    TimelineEventKinds.ReviewInfrastructureRetryScheduled,
                    TimelineActors.System,
                    $"Review infrastructure retry {schedule.RetryNumber}/{schedule.RetryBudget} scheduled in "
                    + $"{FormatRetryDelay(schedule.Delay!.Value)}: {schedule.Reason}",
                    runId: review.AttemptId,
                    details: new Dictionary<string, string>
                    {
                        ["attemptId"] = review.AttemptId,
                        ["retryNumber"] = schedule.RetryNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["retryBudget"] = schedule.RetryBudget.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["dueAtUtc"] = schedule.DueAtUtc!.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        ["failureClassification"] = request.FailureClassification ?? string.Empty,
                        ["reason"] = schedule.Reason ?? string.Empty,
                    });
            }
            else if (!infrastructureFailure && !probeFailed)
            {
                var projectSettingsForFollowUp = settings.Get(task.ProjectName);
                var concernLedger = ReviewConcernRoundStore.Read(task.FolderPath);
                reviewFollowUp = MonolithTransitionAdapter.ReviewFollowUp(
                    request.Verdicts.Select(verdict => new Contract.ReviewFollowUpFinding(
                        verdict.Aspect,
                        verdict.Status,
                        verdict.Summary,
                        verdict.EvidenceChecked,
                        verdict.Missing,
                        verdict.Classification)),
                    concernLedger?.Used ?? 0,
                    projectSettingsForFollowUp.MaxReviewConcernRounds);
                if (shouldDegrade && outcome == ReviewTerminalOutcome.Pass)
                    reviewFollowUp = MonolithTransitionAdapter.ReviewRoundBudgetPolicyApplyFollowUp(reviewFollowUp, roundBudget);
                if (concernLedger is { StillOpen: true }
                    && !string.Equals(
                        concernLedger.ReviewAttemptId,
                        settled.ReviewAttempt.AttemptId,
                        StringComparison.Ordinal))
                {
                    var stillOpen = request.Verdicts.Any(verdict =>
                        concernLedger.AspectIds.Contains(verdict.Aspect, StringComparer.OrdinalIgnoreCase)
                        && !string.Equals(verdict.Status, "pass", StringComparison.OrdinalIgnoreCase));
                    ReviewConcernRoundStore.MarkReviewed(
                        task.FolderPath,
                        sessions.ReadSessionEvents(task.Id, task.WatchPath).Count,
                        stillOpen);
                }
                if (reviewFollowUp.Action == Contract.ReviewFollowUpAction.ReviewConcernRound
                    && ReviewConcernRoundStore.TryConsume(
                        task.FolderPath,
                        projectSettingsForFollowUp.MaxReviewConcernRounds,
                        settled.ReviewAttempt.AttemptId,
                        reviewFollowUp.Findings.Select(item => item.Aspect),
                        request.Workspace.ExpectedResultSha,
                        request.Workspace.IntegrationTipSha,
                        request.Verdicts,
                        out var consumedConcernRound))
                {
                    var followUp = BuildRemoteConcernFollowUp(reviewFollowUp.Findings, settled.ReviewAttempt.AttemptId);
                    if (!string.Equals(task.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
                    {
                        var followUpId = mutations.CreateReviewFollowUp(ReviewFollowUpCards.Concerns(task.Key ?? task.Id,
                            settled.ReviewAttempt.AttemptId, reviewFollowUp.Findings).Apply(new CreateTaskRequest
                        {
                            Title = $"Follow-up: review concerns in {task.Key ?? task.Id}",
                            Agent = task.Agent,
                            CliType = task.CliType,
                            Model = task.Model,
                            ThinkingLevel = task.ThinkingLevel,
                            WatchPath = task.WatchPath,
                            TargetState = TaskStates.Ready,
                            TaskType = TaskTypes.Bug,
                            OwnerClientId = task.OwnerClientId,
                            CreationSource = "review-concern-follow-up",
                            CreatedBy = "pipeline",
                        }), task);
                        var created = followUpId is null ? null : scanner.FindJob(followUpId, task.WatchPath);
                        if (created is not null)
                        {
                            var sourceKey = task.Key ?? task.Id;
                            var createdKey = created.Key ?? created.Id;
                            mutations.SetTaskReferences(created.Id, (created.References ?? new TaskReferences()) with
                            {
                                FollowUpOf = [sourceKey],
                                DependsOn = created.References.DependsOn.Append(new TaskDependencyReference(sourceKey)).ToList(),
                            }, created.WatchPath);
                            mutations.SetTaskReferences(task.Id, (task.References ?? new TaskReferences()) with
                            {
                                RaisedFollowUps = (task.References?.RaisedFollowUps ?? [])
                                    .Append(createdKey)
                                    .Distinct(StringComparer.OrdinalIgnoreCase)
                                    .ToList(),
                            }, task.WatchPath);
                            mutations.AppendContinuationNote(
                                task.Id,
                                $"Review {settled.ReviewAttempt.AttemptId} found actionable concerns after this card had left Auto Review. Fix work was created as linked follow-up {createdKey}; this accepted delivery was not reopened.",
                                task.WatchPath);
                            mutations.AppendContinuationNote(
                                created.Id,
                                $"Linked source: {sourceKey}. Review concern round {consumedConcernRound.Used} of {consumedConcernRound.Maximum} was charged to the source card.",
                                created.WatchPath);
                            timeline.Append(
                                task.FolderPath,
                                TimelineEventKinds.QualityLoopReopened,
                                TimelineActors.QualityLoop,
                                $"Review concerns were moved to linked follow-up {createdKey} because the source card was already accepted or integrated.",
                                runId: settled.ReviewAttempt.AttemptId,
                                details: new Dictionary<string, string>
                                {
                                    ["cause"] = "post-acceptance-review-concern",
                                    ["followUpTaskId"] = created.Id,
                                    ["followUpTaskKey"] = createdKey,
                                    ["reviewAttemptId"] = settled.ReviewAttempt.AttemptId,
                                });
                            EnqueueEvidenceProjection();
                            return Results.Ok(new Contract.ReviewReportDto(
                                "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                                attemptId,
                                settled.ReviewAttempt.Subject.SubjectId,
                                request.Outcome,
                                request.FailureClassification,
                                $"{request.Summary} Fix work created as linked follow-up {createdKey}.",
                                reportHash,
                                receivedAt,
                                RetryScheduled: false,
                                task.State,
                                EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Queued));
                        }

                        logger.LogError(
                            "review-concern-follow-up-create-failed attempt={AttemptId} task={TaskKey} state={State}",
                            settled.ReviewAttempt.AttemptId,
                            settled.ReviewAttempt.TaskKey,
                            task.State);
                        ReviewConcernRoundStore.RollBackUnstartedRound(
                            task.FolderPath,
                            settled.ReviewAttempt.AttemptId);
                        EnqueueEvidenceProjection();
                        return Results.Json(
                            new Contract.ApiError(
                                "review-concern-follow-up-create-failed",
                                "The review report was recorded, but its post-acceptance follow-up card could not be created."),
                            statusCode: StatusCodes.Status500InternalServerError);
                    }

                    mutations.AppendContinuationNote(task.Id, followUp, task.WatchPath);
                    await ReviewDecisionOrchestrator.WriteFollowUpFilesAsync(
                        task.FolderPath,
                        followUp,
                        new ReviewDecisionOrchestrator.SteeringContext(
                            "multi-aspect-concern",
                            "concerns",
                            consumedConcernRound.Used,
                            Reason: $"Remote Review {settled.ReviewAttempt.AttemptId}"),
                        task.Id,
                        logger,
                        ct);
                    var moved = await transitions.MoveAsync(
                        task.Id,
                        TaskStates.Ready,
                        task.WatchPath,
                        ct,
                        cause: $"remote-review-concern:{attemptId}",
                        reason: $"Concern round {consumedConcernRound.Used} of {consumedConcernRound.Maximum} used.",
                        authorityWrite: new AttemptWriteReference(
                            attemptId,
                            request.Fence,
                            request.AuthorityEpoch,
                            $"concern-round:{request.IdempotencyKey}"),
                        suppressProductExecution: true,
                        expectedSourceState: TaskStates.AutoReview,
                        transitionCause: LaneChangeCauses.QualityLoop,
                        transitionDetail: "multi-aspect-concern");
                    if (moved.Status == MoveJobStatus.Success)
                    {
                        var movedPath = moved.NewFolderPath ?? task.FolderPath;
                        TaskJsonFile.UpdateOrder(movedPath, 0, logger);
                        ConcernTagWriter.MergeConcernTags(
                            movedPath,
                            [
                                ReviewDecisionOrchestrator.ReissueTagId,
                                ReviewDecisionOrchestrator.ConcernRoundUsedTag(
                                    consumedConcernRound.Used,
                                    consumedConcernRound.Maximum),
                            ],
                            logger);
                        timeline.Append(
                            movedPath,
                            TimelineEventKinds.QualityLoopReopened,
                            TimelineActors.QualityLoop,
                            $"Review concern round {consumedConcernRound.Used} of {consumedConcernRound.Maximum} used.",
                            runId: settled.ReviewAttempt.AttemptId,
                            details: new Dictionary<string, string>
                            {
                                ["cause"] = "multi-aspect-concern",
                                ["reviewAttemptId"] = settled.ReviewAttempt.AttemptId,
                                ["aspects"] = string.Join(",", consumedConcernRound.AspectIds),
                                ["followUpPrompt"] = RunTriggerMetadata.PromptPreview(followUp),
                            });
                        EnqueueEvidenceProjection();
                        return Results.Ok(new Contract.ReviewReportDto(
                            "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                            attemptId,
                            settled.ReviewAttempt.Subject.SubjectId,
                            request.Outcome,
                            request.FailureClassification,
                            request.Summary,
                            reportHash,
                            receivedAt,
                            RetryScheduled: false,
                            TaskStates.Ready,
                            EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Queued));
                    }
                    if (moved.Status == MoveJobStatus.SourceStateMismatch)
                    {
                        var racedTask = FindTask(scanner, settled.ReviewAttempt.TaskKey);
                        if (racedTask is not null
                            && !string.Equals(racedTask.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
                        {
                            var createdKey = CreateRemoteConcernFollowUpCard(
                                racedTask,
                                reviewFollowUp.Findings,
                                consumedConcernRound,
                                settled.ReviewAttempt.AttemptId,
                                mutations,
                                scanner,
                                timeline);
                            if (createdKey is not null)
                            {
                                EnqueueEvidenceProjection();
                                return Results.Ok(new Contract.ReviewReportDto(
                                    "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                                    attemptId,
                                    settled.ReviewAttempt.Subject.SubjectId,
                                    request.Outcome,
                                    request.FailureClassification,
                                    $"{request.Summary} Fix work created as linked follow-up {createdKey}.",
                                    reportHash,
                                    receivedAt,
                                    RetryScheduled: false,
                                    racedTask.State,
                                    EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Queued));
                            }
                        }
                    }
                    ReviewConcernRoundStore.RollBackUnstartedRound(
                        task.FolderPath,
                        settled.ReviewAttempt.AttemptId);
                    EnqueueEvidenceProjection();
                    return Results.Ok(new Contract.ReviewReportDto(
                        "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                        attemptId,
                        settled.ReviewAttempt.Subject.SubjectId,
                        request.Outcome,
                        request.FailureClassification,
                        $"{request.Summary} Concern round could not be queued; the card remains in Auto Review for reconciliation.",
                        reportHash,
                        receivedAt,
                        RetryScheduled: false,
                        task.State,
                        EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Queued));
                }

                var sourceRun = authority.GetRun(settled.ReviewAttempt.SourceRunAttemptId);
                var settledReviewPlan = settled.ReviewAttempt.Subject.Plan
                                        ?? ToSubject(
                                            settled.ReviewAttempt,
                                            scanner,
                                            projects,
                                            settings,
                                            remoteReviewPlans,
                                            out _,
                                            out _).Plan;
                var integrationDecision = preparedDelivery is { } prepared
                    ? new RemoteDeliveryIntegrationDecision(
                        prepared.ShouldIntegrate,
                        Enum.Parse<RemoteBuildTestGateClass>(prepared.BuildTestGate),
                        prepared.GateReason)
                    : MonolithTransitionAdapter.RemoteDeliveryIntegration(
                        HasSettledResultEnvelope(sourceRun),
                        settled.ReviewAttempt.Outcome?.ToString(),
                        settledReviewPlan,
                        request.Verdicts);
                // Carried onto the Human Review lane row as the verdict's
                // qualifier: the integration outcome behind the park.
                string? integrationOutcome = null;
                string? integrationParkReason = null;
                RemoteDeliverySettlementRecord? deliverySettlement = null;
                // AGT-2839: record what this review actually verified - the
                // integration ref, the merge base on it, and the immutable
                // result SHA - beside the task, synchronously, before any
                // integration is triggered. The local gate reads it to tell an
                // unchanged base from a moved one instead of repeating the
                // suite the review just ran. Evidence projection is async and
                // would race the merge.
                WriteReviewVerification(
                    task,
                    settled.ReviewAttempt,
                    request,
                    integrationDecision.BuildTestGate,
                    receivedAt);
                if (string.Equals(task.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
                {
                    var projectSettings = settings.Get(task.ProjectName);
                    var subject = ReviewSubjectStore.Read(task.FolderPath);
                    var integrationRequest = new RemoteDeliveryIntegrationRequest(
                        task.ProjectName,
                        task.Id,
                        task.FolderPath,
                        task.WatchPath,
                        preparedDelivery?.IntegrationBranch
                            ?? TaskIntegrationBranch.Resolve(task, projectSettings.IntegrationBranch),
                        preparedDelivery?.IntegrationStrategy ?? projectSettings.IntegrationStrategy,
                        preparedDelivery?.PipelineType ?? PipelineTypes.Resolve(task),
                        preparedDelivery?.DeliveredAtUtc
                            ?? subject?.CompletedAtUtc
                            ?? (sourceRun?.TerminalAt is { } terminalAt
                                ? new DateTimeOffset(DateTime.SpecifyKind(terminalAt, DateTimeKind.Utc))
                                : DateTimeOffset.UtcNow),
                        attemptId,
                        settled.ReviewAttempt.Subject.ExpectedResultSha);
                    // AGT-2860: the durable resume point. Everything from here
                    // to the lane move lives in this request and dies with the
                    // process; the aspect verdicts that decided the gate live
                    // only in the report payload. Writing the decision down
                    // before the first side effect is what lets a restarted
                    // backend finish the sequence instead of demanding a second
                    // 45-minute review of an already passed subject.
                    if (authority.GetTaskProjection(settled.ReviewAttempt.TaskKey).CurrentReviewAttempt?.AttemptId
                        != attemptId)
                        return Results.Conflict(new Contract.ApiError("superseded-review-generation",
                            "A successor review generation owns this task."));
                    var existingSettlement = RemoteDeliverySettlementStore.Read(task.FolderPath);
                    deliverySettlement = existingSettlement;
                    if (!RemoteDeliverySettlementStore.MatchesAttempt(existingSettlement, attemptId))
                    {
                        if (preparedDelivery is null)
                            return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                                "The delivery decision is missing from the report journal."),
                                statusCode: StatusCodes.Status503ServiceUnavailable);
                        try
                        {
                            deliverySettlement = RemoteDeliverySettlementStore.TryWrite(
                                task.FolderPath, existingSettlement, preparedDelivery);
                            if (deliverySettlement is null)
                                return Results.Conflict(new Contract.ApiError("superseded-delivery-settlement",
                                    "The delivery settlement changed while the report was being recorded."));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            logger.LogError(ex, "review-delivery-settlement-write-failed attempt={AttemptId}", attemptId);
                            return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                                "The delivery settlement could not be written."),
                                statusCode: StatusCodes.Status503ServiceUnavailable);
                        }
                    }
                    if (integrationDecision.ShouldIntegrate)
                    {
                        if (authority.GetTaskProjection(settled.ReviewAttempt.TaskKey).CurrentReviewAttempt?.AttemptId
                            != attemptId)
                            return Results.Conflict(new Contract.ApiError("superseded-review-generation",
                                "A successor review generation owns this task."));
                        // The merge runner's publication fence is the commit point: a
                        // published merge is recorded as such, and the lane move below
                        // is what a successor still refuses.
                        var integrated = await remoteIntegration.EnqueueAsync(integrationRequest).ConfigureAwait(false);
                        integrationOutcome = integrated.Outcome.ToString();
                        integrationParkReason = RemoteDeliveryParkReason.For(integrated);
                        deliverySettlement = AdvanceDeliverySettlement(
                            task.FolderPath,
                            deliverySettlement!,
                            RemoteDeliverySettlementStage.IntegrationSettled,
                            integrationOutcome,
                            integrationParkReason,
                            logger);
                        if (deliverySettlement is null)
                            return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                                "The delivery settlement changed or could not be persisted. Recovery will reconcile it."),
                                statusCode: StatusCodes.Status503ServiceUnavailable);
                        if (reviewInputDecisions.EngineDecides
                            && integrated.AutomaticRecoveryBudgetUsed is { } used
                            && integrated.AutomaticRecoveryBudgetLimit is { } limit
                            && MonolithTransitionAdapter.LoopSignal(
                                "integration.attribution-agent-round", used, limit,
                                "per-delivery-chain", attemptId,
                                ["retry", "prepare conflict resolution", "ask"]) is { } signal)
                        {
                            var summary = JsonSerializer.Serialize(new
                            {
                                integrated.Outcome,
                                integrated.Error,
                                integrated.ConflictedFiles,
                                used,
                                limit,
                            });
                            var digest = "sha256:" + Convert.ToHexStringLower(
                                SHA256.HashData(Encoding.UTF8.GetBytes(summary)));
                            var pending = reviewInputDecisions.Submit(new ReviewInputDecisionRequest(
                                "loop-exhaustion", task.ProjectName, task.Id, task.State,
                                $"integration-attribution:{attemptId}", summary, digest, [], attemptId,
                                request.Fence, request.AuthorityEpoch, signal));
                            EngineDecisionWaitMarker.Write(task.FolderPath, pending.RunId);
                            integrationParkReason = $"Waiting for engine decision {pending.RunId}.";
                            deliverySettlement = AdvanceDeliverySettlement(
                                task.FolderPath, deliverySettlement,
                                RemoteDeliverySettlementStage.IntegrationSettled,
                                integrationOutcome, integrationParkReason, logger);
                            if (deliverySettlement is null)
                                return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                                    "The delivery settlement changed or could not be persisted. Recovery will reconcile it."),
                                    statusCode: StatusCodes.Status503ServiceUnavailable);
                        }
                    }
                    else
                    {
                        remoteIntegration.RecordGateFailure(
                            integrationRequest,
                            integrationDecision.Reason);
                        integrationOutcome = integrationDecision.VerifyDefinitionMissing
                            ? AcceptedIntegrationFailureCodes.VerifyDefinitionMissing
                            : AcceptedIntegrationFailureCodes.DeliveryGateFailed;
                        integrationParkReason = RemoteDeliveryParkReason.ForCode(integrationOutcome);
                        deliverySettlement = AdvanceDeliverySettlement(
                            task.FolderPath,
                            deliverySettlement!,
                            RemoteDeliverySettlementStage.IntegrationSettled,
                            integrationOutcome,
                            integrationParkReason,
                            logger);
                        if (deliverySettlement is null)
                            return Results.Json(new Contract.ApiError("review-settlement-repair-required",
                                "The delivery settlement changed or could not be persisted. Recovery will reconcile it."),
                                statusCode: StatusCodes.Status503ServiceUnavailable);
                    }
                }

                if (string.Equals(task.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase)
                    && !(EngineDecisionWaitMarker.Read(task.FolderPath) is { } waitingRunId
                        && orchestration.GetOccurrence(waitingRunId)?.Run.CurrentStage
                            == Contract.OrchestrationStage.ReviewInputDecision))
                {
                    if (authority.GetTaskProjection(settled.ReviewAttempt.TaskKey).CurrentReviewAttempt?.AttemptId
                        != attemptId)
                        return Results.Conflict(new Contract.ApiError("superseded-review-generation",
                            "A successor review generation owns this task."));
                    var target = RemoteDeliveryParkReason.ReviewLane(integrationOutcome, TaskStates.HumanReview);
                    var moved = await transitions.MoveAsync(
                        task.Id,
                        target,
                        task.WatchPath,
                        ct,
                        cause: $"remote-review:{attemptId}",
                        reason: integrationParkReason
                            ?? RemoteDeliveryParkReason.ForReview(
                                settled.ReviewAttempt.Outcome == ReviewTerminalOutcome.Pass, request),
                        authorityWrite: new AttemptWriteReference(
                            attemptId,
                            request.Fence,
                            request.AuthorityEpoch,
                            $"lane:{request.IdempotencyKey}"),
                        suppressProductExecution: true,
                        expectedSourceState: TaskStates.AutoReview,
                        transitionCause: target == TaskStates.Escalated ? LaneChangeCauses.Escalated : LaneChangeCauses.ReviewVerdict,
                        transitionDetail: integrationOutcome ?? request.Outcome);
                    if (moved.Status == MoveJobStatus.SourceStateMismatch)
                    {
                        var racedTask = FindTask(scanner, settled.ReviewAttempt.TaskKey);
                        if (racedTask is null)
                        {
                            return Results.Json(
                                new Contract.ApiError(
                                    "task-not-found",
                                    "Review task disappeared while its report was being recorded."),
                                statusCode: StatusCodes.Status503ServiceUnavailable);
                        }
                        taskState = racedTask.State;
                        RecordPostAcceptanceReportIfTerminal(timeline, racedTask, attemptId, request, evidenceFile);
                    }
                    else if (moved.Status == MoveJobStatus.IntegrationFailed)
                    {
                        // The review verdict is durable. Integration is a
                        // separate phase in Auto Review, including PR approval
                        // and a pushed merge that has not appeared on the
                        // target ref yet. The reconciler advances or escalates.
                        taskState = TaskStates.AutoReview;
                        EnqueueEvidenceProjection();
                    }
                    else if (moved.Status != MoveJobStatus.Success)
                    {
                        // The lane write failed, not the task-folder location -
                        // still enqueue so the settled report's evidence is not
                        // permanently stranded behind this 503.
                        EnqueueEvidenceProjection();
                        return Results.Json(
                            new Contract.ApiError(
                                "review-lane-write-failed",
                                $"Review grade is durable, but the Human Review lane write failed: {moved.Status} {moved.Message}"),
                            statusCode: StatusCodes.Status503ServiceUnavailable);
                    }
                    else
                    {
                        taskState = target;
                        if (deliverySettlement is not null) AdvanceDeliverySettlement(
                            moved.NewFolderPath ?? task.FolderPath,
                            deliverySettlement,
                            RemoteDeliverySettlementStage.LaneSettled,
                            integrationOutcome,
                            integrationParkReason,
                            logger);
                        // Board contract: the human-review park needs a journal
                        // verdict, or the boot-time verdict-less backfill later
                        // escalates the freshly reviewed card as pre-funnel
                        // legacy (observed 28.07. after a backend restart).
                        // The move relocated the card folder; the epoch sidecar
                        // must be read from the NEW path or it stamps epoch 0.
                        if (target == TaskStates.HumanReview)
                            escalation.RecordRemoteReviewParkVerdict(
                                task.ProjectName,
                                task.Id,
                                moved.NewFolderPath ?? task.FolderPath,
                                request.Outcome,
                                request.Summary ?? string.Empty,
                                BuildAttemptChainSummary(authority, settled.ReviewAttempt.TaskKey));
                    }
                }
                else if (string.Equals(task.State, TaskStates.HumanReview, StringComparison.OrdinalIgnoreCase))
                {
                    taskState = TaskStates.HumanReview;
                }
                else
                {
                    taskState = task.State;
                    RecordPostAcceptanceReportIfTerminal(timeline, task, attemptId, request, evidenceFile);
                }
            }
            else
            {
                var review = settled.ReviewAttempt;
                if ((causeBreaker is { Parked: true } || probeFailed)
                    && string.Equals(task.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
                {
                    // AGT-W57: the card waits in its lane on the cause card
                    // ("waiting for <key>"), not in Escalated. The breaker
                    // releases it with a freshly planned review when it closes.
                    taskState = TaskStates.AutoReview;
                    var causeWait = causeBreaker is null
                        ? CauseWaitMarker.TryRead(task.FolderPath)
                        : null;
                    logger.LogInformation(
                        "review-cause-waiting attempt={AttemptId} task={TaskKey} cause={CauseKey} fingerprint={Fingerprint}",
                        attemptId, review.TaskKey,
                        causeBreaker?.Breaker.CauseKey ?? causeWait?.CauseKey,
                        causeBreaker?.Breaker.Fingerprint ?? causeWait?.Fingerprint);
                }
                else if (string.Equals(task.State, TaskStates.AutoReview, StringComparison.OrdinalIgnoreCase))
                {
                    // The budget constant alone described the chain by its size.
                    // The chain summary describes it by its NEWEST cause and by
                    // every distinct classification it produced, so a late,
                    // harder failure cannot be hidden behind the majority class
                    // (AGT-2220).
                    var chain = BuildAttemptChainSummary(authority, review.TaskKey);
                    // AGT-3690: a chain lost to review host restarts names the
                    // restarts. "Cannot be materialized" sent the operator after
                    // the subject (and parked the card on a git-ancestry
                    // condition) when the host was what kept failing.
                    var hostRestarts = chain.HostRestartSentence(AttemptAuthorityService.ReviewInfrastructureRetryBudget);
                    var checkoutFailure = request.FailureClassification == Contract.ReviewCheckoutReadPolicy.FailureClassification;
                    var exhausted = DescribeInfrastructureExhaustion(request);
                    var (category, reason) = (intervention, checkoutFailure, aspectRetryExhausted,
                        diagnosisContractUnsupported, hostRestarts) switch
                    {
                        ({ } active, _, _, _, _) => (HumanReviewEscalationCategories.FailureIntervention, active.WaitReason),
                        (_, true, _, _, _) => (HumanReviewEscalationCategories.Environmental,
                            $"{request.Summary} The checkout-read retry budget is exhausted."),
                        (_, _, true, _, _) => (HumanReviewEscalationCategories.Environmental,
                            "Remote Review retried the malformed aspect once, but it still produced no parseable verdict."),
                        (_, _, _, true, _) => (HumanReviewEscalationCategories.Environmental,
                            Contract.ReviewReportDiagnosisPolicy.DiagnosisContractUnsupportedReason(
                                request.ExecutorId, request.Environment.Worker?.WorkerReleaseId)),
                        (_, _, _, _, { } restartReason) => (HumanReviewEscalationCategories.Environmental, restartReason),
                        _ => exhausted,
                    };
                    var escalationReason = $"{reason} {chain.Headline}";
                    var moved = await escalation.EscalateAsync(
                        task.Id,
                        task.WatchPath,
                        task.ProjectName,
                        category,
                        escalationReason,
                        ct,
                        authorityWrite: checkoutFailure ? new AttemptWriteReference(attemptId,
                            request.Fence, request.AuthorityEpoch, $"checkout-read-park:{request.IdempotencyKey}") : null,
                        statusDetail: chain.Detail,
                        expectedSourceState: TaskStates.AutoReview,
                        parkDetail: checkoutFailure ? Contract.ReviewCheckoutReadPolicy.FailureClassification : null);
                    if (moved.Status != MoveJobStatus.Success)
                    {
                        // The lane write failed, not the task-folder location -
                        // still enqueue so the settled report's evidence is not
                        // permanently stranded behind this 503.
                        EnqueueEvidenceProjection();
                        return Results.Json(
                            new Contract.ApiError(
                                "review-subject-escalation-failed",
                                $"Review result is durable, but the Escalated lane write failed: {moved.Status} {moved.Message}"),
                            statusCode: StatusCodes.Status503ServiceUnavailable);
                    }
                    taskState = TaskStates.Escalated;
                }
                else if (string.Equals(task.State, TaskStates.Escalated, StringComparison.OrdinalIgnoreCase))
                {
                    taskState = TaskStates.Escalated;
                }
                else
                {
                    taskState = task.State;
                    RecordPostAcceptanceReportIfTerminal(timeline, task, attemptId, request, evidenceFile);
                }
            }

            EnqueueEvidenceProjection();
            logger.LogInformation(
                "review-report-accepted attempt={AttemptId} outcome={Outcome} taskState={TaskState} "
                + "roundTripMs={RoundTripMs} evidenceProjection=queued",
                attemptId, request.Outcome, taskState, (long)reportStopwatch.Elapsed.TotalMilliseconds);
            return Results.Ok(new Contract.ReviewReportDto(
                "rrpt_" + HashId($"{attemptId}:{request.IdempotencyKey}"),
                attemptId,
                settled.ReviewAttempt.Subject.SubjectId,
                request.Outcome,
                request.FailureClassification,
                request.Summary,
                reportHash,
                receivedAt,
                retry,
                taskState,
                EvidenceProjection: Contract.ReviewEvidenceProjectionStatus.Queued));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Review);

        api.MapPost("/reviews/attempts/{attemptId}/cleanup", (
            HttpContext context,
            string attemptId,
            Contract.ReviewCleanupRequest request,
            AttemptAuthorityService authority) =>
        {
            if (!RunnerMatches(context, request.ExecutorId))
                return Results.Unauthorized();
            if (!TryValidateLease(
                    authority,
                    attemptId,
                    request.ExecutorId,
                    request.InstanceId,
                    request.LeaseId,
                    request.Fence,
                    request.AuthorityEpoch,
                    out var review,
                    out var error,
                    allowTerminal: true))
                return error!;
            return Results.Ok(new Contract.ReviewCleanupResponse(
                request.WorkspaceRemoved ? "cleaned" : "cleanup-failed",
                attemptId,
                DateTime.UtcNow,
                !request.WorkspaceRemoved
                && review!.Outcome == ReviewTerminalOutcome.InfrastructureFailure));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        api.MapGet("/runs/{runId}/result-handoff", (
            string runId,
            AttemptAuthorityService authority) =>
            authority.GetResultHandoff(runId) is { } handoff
                ? Results.Ok(handoff)
                : Results.NotFound(new Contract.ApiError(
                    "result-envelope-not-found",
                    "This run has no persisted immutable result envelope.")));
    }

    private static Contract.ProtocolRangeDto Protocol()
    {
        var version = typeof(V1ReviewPlaneEndpoints).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        return new Contract.ProtocolRangeDto(
            Contract.TaskServerProtocol.Current,
            Contract.TaskServerProtocol.MinimumSupported,
            Contract.TaskServerProtocol.MaximumSupported,
            version,
            "orchestrator-monolith",
            ["runner", "review-runner", Contract.TaskServerProtocol.EngineClientKind],
            ["review-plane", "capability-advertisement", "orchestration-plane"]);
    }

    private static RemoteDeliverySettlementRecord? AdvanceDeliverySettlement(
        string jobFolderPath,
        RemoteDeliverySettlementRecord expected,
        RemoteDeliverySettlementStage stage,
        string? integrationOutcome,
        string? integrationDetail,
        ILogger logger)
    {
        try
        {
            return stage == RemoteDeliverySettlementStage.IntegrationSettled && integrationOutcome is not null
                ? RemoteDeliverySettlementStore.RecordIntegration(
                    jobFolderPath, expected, integrationOutcome, integrationDetail)
                : RemoteDeliverySettlementStore.Advance(
                    jobFolderPath, expected, stage, integrationOutcome, integrationDetail);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "remote-delivery-settlement-advance-failed stage={Stage} job={JobFolder}",
                stage,
                jobFolderPath);
            return null;
        }
    }

    internal static bool HasSettledResultEnvelope(RunAttemptDto? run)
    {
        if (run is not
            {
                State: AttemptLifecycleState.Completed,
                ResultEnvelope: not null,
                ResultEnvelopeDigest: not null,
            })
        {
            return false;
        }

        try
        {
            Contract.ResultEnvelopeDigest.Validate(run.ResultEnvelope);
            return string.Equals(
                Contract.ResultEnvelopeDigest.Compute(run.ResultEnvelope),
                run.ResultEnvelopeDigest,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Persists what this settled review verified so the local integration gate
    /// can reuse the verdict instead of repeating the suite (AGT-2839). The
    /// triple that carries the decision - integration ref, merge base, result
    /// SHA - comes from the executor's own workspace proof; a report that does
    /// not carry a merge base is written as-is with a null base, and the gate
    /// then runs in full rather than guessing one.
    /// </summary>
    internal static void WriteReviewVerification(
        TaskInfo task,
        ReviewAttemptDto review,
        Contract.ReviewReportRequest request,
        RemoteBuildTestGateClass buildTestGate,
        DateTime receivedAt)
    {
        try
        {
            ReviewVerificationStore.Write(task.FolderPath, new ReviewVerificationRecord
            {
                TaskKey = review.TaskKey,
                AttemptId = review.AttemptId,
                SubjectId = review.Subject.SubjectId,
                Outcome = review.Outcome?.ToString() ?? request.Outcome,
                ResultSha = review.Subject.ExpectedResultSha,
                IntegrationRef = request.Workspace.IntegrationRef
                                 ?? review.Subject.Plan?.IntegrationRef,
                MergeBaseSha = request.Workspace.MergeBaseSha,
                IntegrationTipSha = request.Workspace.IntegrationTipSha,
                TestedTreeSha = request.Workspace.TreeHash,
                VerifiedRequirements = review.Subject.Plan is { } plan
                    ? Contract.ReviewLibraryStepPolicy.RequiredCapabilities(plan)
                    : [],
                TestLevel = review.Subject.Plan?.TestLevel,
                BuildTestGate = buildTestGate switch
                {
                    RemoteBuildTestGateClass.Passed => ReviewBuildTestGateClasses.Passed,
                    RemoteBuildTestGateClass.NotApplicable => ReviewBuildTestGateClasses.NotApplicable,
                    RemoteBuildTestGateClass.NonBlocking => ReviewBuildTestGateClasses.NonBlocking,
                    _ => ReviewBuildTestGateClasses.Failed,
                },
                VerifiedAtUtc = new DateTimeOffset(
                    DateTime.SpecifyKind(receivedAt, DateTimeKind.Utc)),
            });
        }
        catch (Exception exception)
        {
            // The record is an optimization, never a gate authority. A task
            // folder that cannot take it keeps the full integration gate.
            SilentCatch.Note(exception, "V1ReviewPlaneEndpoints: review-verification record is best-effort");
        }
    }

    private static void RecordPostAcceptanceReportIfTerminal(
        TimelineLog timeline,
        TaskInfo task,
        string attemptId,
        Contract.ReviewReportRequest request,
        string evidenceFile)
    {
        if (task.State is not (TaskStates.Completed or TaskStates.Archive))
            return;
        if (timeline.ReadAll(task.FolderPath).Any(item =>
                item.Kind == TimelineEventKinds.PostAcceptanceReviewReportRecorded
                && string.Equals(item.RunId, attemptId, StringComparison.Ordinal)))
        {
            return;
        }

        timeline.Append(
            task.FolderPath,
            TimelineEventKinds.PostAcceptanceReviewReportRecorded,
            TimelineActors.System,
            "post-acceptance review report recorded",
            runId: attemptId,
            payloadRef: evidenceFile,
            details: new Dictionary<string, string>
            {
                ["attemptId"] = attemptId,
                ["fence"] = request.Fence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["authorityEpoch"] = request.AuthorityEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["outcome"] = request.Outcome,
                ["lane"] = task.State,
            });
    }

    private static bool CanServeReviewPlanOnHost(
        Contract.ReviewPlanDto? plan,
        IReadOnlySet<string> capabilities)
    {
        if (!capabilities.Contains(Contract.ReviewCapabilities.GitMaterialization)
            || !capabilities.Contains(Contract.ReviewCapabilities.BaselineComparison)
            || !capabilities.Contains(Contract.ReviewCapabilities.DependencyPreparation))
            return false;
        if (plan is null) return true;
        if (plan.RequiresVisualReview
            && !capabilities.Contains(Contract.ReviewCapabilities.VisionReview))
            return false;
        if (plan.RequiredAspects.Any(aspect =>
                aspect is "completion" or "requirements" or "code-quality" or "documentation" or "evidence")
            && !capabilities.Contains(Contract.ReviewCapabilities.SemanticReview))
            return false;
        return Contract.ReviewLibraryStepPolicy.Supports(plan, capabilities, routePending: true)
            && plan.Commands.All(command => Contract.ReviewCheckoutReadPolicy.Allows(
                command, command.CliType ?? command.FileName, capabilities));
    }

    private static IResult PublishedPlanUnavailable(ReviewAttemptDto review, string reason)
        => Results.Ok(Contract.ReviewClaimEmptyResponses.Empty(Contract.ReviewClaimEmptyReasons.PublishedPlanUnavailable,
            $"Review {review.AttemptId} waits for a published plan. {reason}"));

    internal static string? PreparePublishedPlan(
        TaskInfo task, ReviewAttemptDto pending, string? repository, string integrationRef, ProjectSettings settings,
        GitService git, RemoteReviewPlanBuilder plans, AttemptAuthorityService authority, CancellationToken ct,
        out ReviewAttemptDto prepared, out string? published)
    {
        prepared = pending;
        var branch = TaskIntegrationBranch.Name(integrationRef);
        published = repository is null ? null : git.ObservePublishedIntegrationTip(repository, branch, ct).Tip;
        if (published is null || repository is null) return $"Could not fetch origin/{branch} for the review plan.";

        lock (PlanSkewPreparationGate)
        {
            // Concurrent polls replan one observed attempt at most once.
            if (authority.GetReview(pending.AttemptId) is not { State: AttemptLifecycleState.Pending } current
                || !authority.IsReviewedDeliveryCurrent(pending.AttemptId))
                return $"Review {pending.AttemptId} is no longer pending.";
            prepared = pending = current;
            return ReplanAtPublishedCommit(task, pending, repository, integrationRef, settings, git, plans, authority,
                published, ct, out prepared);
        }
    }

    private static string? ReplanAtPublishedCommit(
        TaskInfo task, ReviewAttemptDto pending, string repository, string integrationRef, ProjectSettings settings,
        GitService git, RemoteReviewPlanBuilder plans, AttemptAuthorityService authority, string published,
        CancellationToken ct, out ReviewAttemptDto prepared)
    {
        prepared = pending;
        var previous = pending.Subject.Plan;
        // A stored plan commit that origin cannot reach (for example a local
        // developer-checkout commit that was never pushed) would never become
        // claimable; replan at the newest published commit instead of waiting.
        if (previous?.PlanCommitSha is { } commit
            && git.IsObservedDeliveryPublished(repository, commit, published, exactCommit: true,
                publicationBranch: TaskIntegrationBranch.Name(integrationRef)))
            return null;

        // A plan reader hold is checked against the same inventory bytes the plan reads.
        var plan = plans.BuildForReviewAttempt(pending, task, repository, settings, integrationRef,
            RemoteReviewPlanBuilder.DeliveryChangedFiles(git, repository, published, pending.Subject.ExpectedResultSha),
            pending.Subject.ResultRef, publishedCommit: published, ct: ct);
        if (plan.PublishedPlanWaitReason is { } wait) return wait;
        var replanned = authority.ReplanPendingReview(pending, plan with
        {
            VerifyReuseFromAttemptIds = previous?.VerifyReuseFromAttemptIds,
        }, planReaderValidated: true);
        if (!replanned.Accepted || replanned.ReviewAttempt is null)
            return replanned.Message ?? "Could not save the published review plan.";
        prepared = replanned.ReviewAttempt;
        return null;
    }

    internal static bool PreparePlanSkewReview(
        TaskInfo task, ReviewAttemptDto pending, AttemptAuthorityService authority,
        TimelineLog timeline, Func<string, Contract.ReviewPlanDto> buildPlan)
    {
        var pin = ReviewPlanSkewAllowance.ReadPlan(task.FolderPath);
        if (pin is null) return true;
        var currentPlan = pending.Subject.Plan;
        if (currentPlan is null) return false;
        if (pin.BuildProfileFingerprint != currentPlan.BuildProfileFingerprint
            || pin.BriefSha256 != currentPlan.BriefSha256)
        {
            if (!ReviewSubjectStore.IsValidResultSha(currentPlan.PlanCommitSha)) return false;
            pin = new ReviewPlanSkewPlan(currentPlan.PlanCommitSha!, currentPlan.BuildProfileFingerprint,
                currentPlan.BriefSha256);
            if (!ReviewPlanSkewAllowance.ReplacePlan(task.FolderPath, pin, pending.AttemptId, timeline)) return false;
        }
        var plan = buildPlan(pin.CommitSha);
        if (!string.Equals(plan.PlanCommitSha, pin.CommitSha, StringComparison.OrdinalIgnoreCase)) return false;
        return authority.ReplanPendingReview(pending, plan, planReaderValidated: true).Accepted;
    }

    private static IResult PlanReaderRefusal(ReviewAttemptDto review, string capability)
        => Results.Ok(new Contract.ReviewClaimResponse(
            "empty",
            Message: $"Update the Task Server review plan reader to support '{capability}'.",
            Reason: Contract.ReviewClaimEmptyReasons.PlanReaderIncompatible,
            MissingCapabilities: [capability],
            UnclaimableAttempts: [new(review.AttemptId, review.TaskKey, review.CreatedAt, [capability])]));

    private static Contract.ReviewReportRequest RecordFindingRound(
        Contract.ReviewReportRequest report, TaskInfo task, ReviewAttemptDto review,
        AttemptAuthorityService authority, ReviewTerminalOutcome outcome)
        => Contract.ReviewFindingIdentity.Record(report, task.Id, PreviousFindingRound(task, review, authority),
            outcome.ToString());

    private static Contract.ReviewFindingRound? PreviousFindingRound(
        TaskInfo task, ReviewAttemptDto current, AttemptAuthorityService authority)
    {
        return PreviousFindingRound(task, current, authority.GetTaskProjection(current.TaskKey, includeArchived: true));
    }

    private static Contract.ReviewFindingRound? PreviousFindingRound(
        TaskInfo task, ReviewAttemptDto current, AttemptAuthorityProjection projection)
    {
        var settled = projection.ReviewAttempts
            .Where(review => review.AttemptId != current.AttemptId
                && review.Outcome is ReviewTerminalOutcome.Pass or ReviewTerminalOutcome.ProductFailure
                    or ReviewTerminalOutcome.IntegrationBranchDefect)
            .OrderByDescending(review => review.TerminalAt);
        foreach (var review in settled)
        {
            if (RemoteReviewSettlementJournal.Read(task.FolderPath, review.AttemptId).Entry is { } entry
                && review.Reports.Any(delivery => delivery.AuthorityStatus == AttemptWriteStatus.Accepted
                    && delivery.IdempotencyKey == entry.IdempotencyKey)
                && entry.Report.FindingRound is { } round)
                return round;
        }
        return null;
    }

    private static Contract.ReviewSubjectDto ToSubject(
        ReviewAttemptDto review,
        TaskScannerService scanner,
        AgentStudio.Registry.ProjectRegistry projects,
        AgentStudio.Projects.ProjectSettingsService settings,
        RemoteReviewPlanBuilder remoteReviewPlans,
        out TaskInfo? subjectTask,
        out ReviewBaselineBranchDecision? baseline,
        AttemptAuthorityService? authority = null)
    {
        var materializableRepository = MaterializableRepository(
            review, scanner, projects, settings);
        var task = FindTask(scanner, review.TaskKey);
        var project = task is null
            ? null
            : projects.FindByStorageLocation(task.WatchPath)
              ?? projects.FindByIdOrDisplayName(task.ProjectName);
        subjectTask = task;
        baseline = task is null ? null : ResolveBaselineBranch(task, project, settings);
        var integrationRef = baseline?.IntegrationRef;
        var taskSettings = task is null ? null : settings.Get(task.ProjectName);
        var plan = review.Subject.Plan
                   ?? (remoteReviewPlans.BuildForReviewAttempt(
                       review,
                       task,
                       project?.RepositoryPath,
                       taskSettings,
                       integrationRef) with { LibraryVersion = 0 });
        // Legacy plans retain the AGT-2220 integration-ref correction at
        // hand-out. Versioned library plans keep the ref sealed at creation;
        // correcting it requires a pending replan or a new eligible attempt.
        if (integrationRef is not null
            && !plan.Commands.Any(command => command.LibraryStep is not null)
            && !string.Equals(plan.IntegrationRef, integrationRef, StringComparison.Ordinal))
        {
            plan = plan with { IntegrationRef = integrationRef };
        }
        if (plan.LibraryVersion == 0)
            plan = Contract.ReviewPlanResourcePolicy.Apply(plan);
        var projection = task is null ? null : authority?.GetTaskProjection(review.TaskKey, includeArchived: true);
        var subject = new Contract.ReviewSubjectDto(
            review.Subject.SubjectId,
            task?.Id ?? review.TaskKey,
            review.SourceRunAttemptId,
            materializableRepository.RepositoryId,
            materializableRepository.RepositoryUrl,
            review.Subject.ExpectedResultSha,
            review.Subject.ResultRef ?? review.Subject.ExpectedResultSha,
            null,
            null,
            review.Subject.CodingHostId
                ?? authority?.GetRun(review.SourceRunAttemptId)?.Lease?.HostId,
            review.Subject.ReviewPolicyHash,
            plan,
            review.Subject.CreatedAt)
        {
            OpenFindings = task is not null && projection is not null
                ? PreviousFindingRound(task, review, projection)?.OpenFindings : null,
        };
        return task is null || projection is null ? subject : subject with
        {
            DeliveryRange = ReviewedDeliveryRange(subject, task, projection),
        };
    }

    internal static Contract.ReviewDeliveryRange? ReviewedDeliveryRange(
        Contract.ReviewSubjectDto subject, TaskInfo task, AttemptAuthorityProjection projection)
    {
        var run = projection.CurrentRunAttempt;
        if (projection.CurrentReviewSubject?.SubjectId != subject.SubjectId
            || run?.State != AttemptLifecycleState.Completed || run.AttemptId != subject.SourceRunId
            || run.RepositoryId != subject.RepositoryId
            || !string.Equals(run.ResultSha, subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var prior in projection.ReviewAttempts.Where(review =>
                     review.Subject.SubjectId == subject.SubjectId && review.SourceRunAttemptId == run.AttemptId
                     && (review.Subject.ResultRef ?? review.Subject.ExpectedResultSha) == subject.ResultRef
                     && review.Outcome is ReviewTerminalOutcome.Pass or ReviewTerminalOutcome.ProductFailure
                         or ReviewTerminalOutcome.IntegrationBranchDefect).OrderBy(review => review.TerminalAt))
        {
            var entry = RemoteReviewSettlementJournal.Read(task.FolderPath, prior.AttemptId).Entry;
            if (entry is not null && RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, prior)
                && Contract.ReviewDeliveryRange.FromReviewedWorkspace(subject, prior.AttemptId, entry.Report.Workspace) is { } range)
                return range;
        }
        return HasSettledResultEnvelope(run) ? Contract.ReviewDeliveryRange.FromHandoff(subject, run.ResultEnvelope) : null;
    }

    /// <summary>
    /// AGT-2751: rewrite the <c>agent-aspect</c> commands of a just-claimed
    /// review plan against the live quota routing
    /// (<see cref="QuotaAdmissionService"/>), the same source the local
    /// coding-run launch path and the remote coding claim path resolve
    /// against. Deterministic <c>tool</c> commands are untouched - they do
    /// not spawn a coding-agent CLI. When any aspect switched, the switch is
    /// documented (timeline + chat + load-distribution feed) and a durable
    /// marker is written so the task-card badge reflects it exactly like a
    /// local fallback would, since a review-executor claim has no
    /// long-lived <c>ProjectRunner</c> to hold the fact in memory.
    /// </summary>
    private static Contract.ReviewSubjectDto ApplyQuotaFallbackToAspects(
        Contract.ReviewSubjectDto subject,
        TaskInfo task,
        QuotaAdmissionService quotaAdmission,
        QuotaAdmissionRecorder recorder,
        Func<string, string?, Contract.ModelAcceptanceAdmission> modelAdmission,
        string claimingHost,
        IReadOnlySet<string> checkoutCapabilities,
        out string? deferredReason,
        out string? hostCapabilityDeferredCode,
        out bool checkoutRouteUnavailable,
        List<ReviewStepRequirement> deniedSteps,
        bool immutablePlan = false,
        string? decisionIdentity = null)
    {
        var switched = false;
        string? deferred = null;
        string? capabilityDeferred = null;
        var checkoutUnavailable = false;
        QuotaAdmissionPlan? deferredPlan = null;
        QuotaAdmissionPlan? launchedPlan = null;
        QuotaAdmissionPlan? lastSwitch = null;
        string? lastPrimaryCli = null;
        string? lastPrimaryModel = null;
        var resolvedCommands = subject.Plan.Commands.Select(command =>
        {
            if (!Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)) return command;
            bool CheckoutAvailable(string provider)
                => Contract.ReviewCheckoutReadPolicy.Allows(command, provider, checkoutCapabilities);
            var operatorSwitch = quotaAdmission.IsOperatorSwitchActive(command.CliType);
            var fallbackCheckoutBlocked = false;
            string? deniedFallbackKey = null;
            Contract.ModelAcceptanceAdmission? deniedFallbackDecision = null;
            var plan = quotaAdmission.Plan(new QuotaAdmissionRequest(
                command.CliType,
                command.Model,
                command.ThinkingLevel,
                task.ProjectName,
                OccupiedSlots: 0,
                ExecutionPath: "remote-review-claim",
                ModelAccepted: (provider, model) => CheckoutAvailable(provider)
                    && modelAdmission(provider, model)
                        is Contract.ModelAcceptanceAdmission.Accepted or Contract.ModelAcceptanceAdmission.Legacy,
                ClaimingHost: claimingHost,
                SameClassOnly: true,
                PinMode: command.RouteCanaryPin == "hard" ? Contract.SelectionPinMode.Hard : Contract.SelectionPinMode.Preference,
                StepId: command.StepId,
                TaskKey: task.Key ?? task.TaskKey ?? task.Id,
                WorkClass: command.Aspect == "deep-review" ? Contract.SelectionWorkClasses.Analysis : Contract.SelectionWorkClasses.Review,
                FallbackModelAccepted: (provider, model) =>
                {
                    if (!CheckoutAvailable(provider))
                    {
                        fallbackCheckoutBlocked = true;
                        return false;
                    }
                    var decision = modelAdmission(provider, model);
                    if (decision != Contract.ModelAcceptanceAdmission.Accepted
                        && deniedFallbackKey is null && !string.IsNullOrWhiteSpace(model))
                    {
                        deniedFallbackKey = Contract.CapabilityProtocol.ModelAcceptance(provider, model);
                        deniedFallbackDecision = decision;
                    }
                    return decision == Contract.ModelAcceptanceAdmission.Accepted;
                }));
            var needsCheckoutProof = !CheckoutAvailable(command.CliType ?? command.FileName);
            if (!plan.ShouldLaunch)
            {
                var checkoutBlocked = needsCheckoutProof || fallbackCheckoutBlocked;
                checkoutUnavailable |= checkoutBlocked;
                if (plan.Outcome == QuotaAdmissionOutcome.HostCapabilityMissing)
                {
                    var modelDecision = checkoutBlocked
                        ? Contract.ModelAcceptanceAdmission.Unavailable
                        : deniedFallbackDecision ?? modelAdmission(plan.CliType, plan.Model);
                    var capabilityKey = checkoutBlocked
                        ? Contract.ReviewCapabilities.CodexCheckoutRead
                        : deniedFallbackKey ?? Contract.CapabilityProtocol.ModelAcceptance(plan.CliType, plan.Model!);
                    deniedSteps.Add(new(command.StepId, capabilityKey));
                    capabilityDeferred = modelDecision == Contract.ModelAcceptanceAdmission.Unavailable
                        ? Contract.ReviewClaimEmptyReasons.HostModelUnavailable
                        : Contract.ReviewClaimEmptyReasons.HostCapabilityMissing;
                    deferred ??= Contract.ModelAcceptanceAdmissionPolicy.Refusal(
                        claimingHost,
                        capabilityKey,
                        modelDecision);
                }
                else deferred ??= plan.Reason;
                deferredPlan ??= plan;
                return command;
            }
            launchedPlan ??= plan;
            if (!plan.IsFallback) return command with { ModelSelection = plan.Selection };
            if (!operatorSwitch
                && string.Equals(command.Aspect, "deep-review", StringComparison.OrdinalIgnoreCase))
            {
                // This plan froze the deep-review correctness floor. A quota
                // sibling may be useful for ordinary aspects, but accepting a
                // lower route here would silently invalidate its receipt.
                checkoutUnavailable |= needsCheckoutProof;
                deferred ??= "Deep review requires its planned model and reasoning level; quota fallback is deferred.";
                return command;
            }
            switched = true;
            lastSwitch = plan;
            lastPrimaryCli = command.CliType;
            lastPrimaryModel = command.Model;
            return command with
            {
                // FileName carries the CLI type for an agent-aspect command
                // (there is no on-disk executable for an in-process aspect
                // call); keep it in lockstep with CliType so a reader of
                // either field sees the same resolved CLI.
                FileName = plan.CliType,
                CliType = plan.CliType,
                Model = plan.Model,
                ThinkingLevel = plan.ThinkingLevel,
                ModelSelection = plan.Selection,
            };
        }).ToList();
        deferredReason = deferred;
        hostCapabilityDeferredCode = capabilityDeferred;
        checkoutRouteUnavailable = checkoutUnavailable;
        if (deferredPlan is { Outcome: not QuotaAdmissionOutcome.HostCapabilityMissing })
            recorder.EmitAdmissionDecision(task, deferredPlan, source: "review-claim", decisionIdentity: decisionIdentity,
                host: claimingHost, attemptId: decisionIdentity);
        else if (launchedPlan is not null)
            recorder.EmitAdmissionDecision(task, launchedPlan, source: "review-claim", decisionIdentity: decisionIdentity,
                host: claimingHost, attemptId: decisionIdentity);

        if (!string.IsNullOrWhiteSpace(deferredReason))
        {
            QuotaFallbackMarker.Clear(task.FolderPath);
            return subject;
        }
        if (!switched) { QuotaFallbackMarker.Clear(task.FolderPath); return subject; }

        QuotaFallbackMarker.Write(task.FolderPath, new QuotaFallbackRecord
        {
            CliType = lastSwitch!.CliType,
            Model = lastSwitch.Model,
            ThinkingLevel = lastSwitch.ThinkingLevel,
            Reason = lastSwitch.Reason,
            ModelFallback = lastSwitch.ModelFallback,
        });
        recorder.EmitFallbackActivated(
            task,
            lastPrimaryCli,
            lastPrimaryModel,
            new CliRouteDecision(
                lastSwitch.CliType,
                lastSwitch.Model,
                lastSwitch.ThinkingLevel,
                true,
                lastSwitch.Reason,
                CapEvaluation.NotBlocked),
            source: "review-claim",
            modelFallback: lastSwitch.ModelFallback);
        return subject with { Plan = subject.Plan with { Commands = resolvedCommands } };
    }

    /// <summary>
    /// AGT-3177: workspace quota refusals per open review task. Each card is
    /// admitted from one task snapshot; without any quota limit nothing is read.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> WorkspaceQuotaBlockedReviews(
        IReadOnlyList<string> taskKeys,
        TaskScannerService scanner,
        AgentStudio.Quota.WorkspaceQuotaService workspaceQuota)
    {
        var blocked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (taskKeys.Count == 0 || !workspaceQuota.HasLimits()) return blocked;
        var wanted = taskKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var task in scanner.ScanAllJobsWithArchive())
        {
            var key = new[] { task.TaskKey, task.Key, task.Id }
                .FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate) && wanted.Contains(candidate));
            if (key is null) continue;
            var verdict = workspaceQuota.Admit(task);
            if (!verdict.Allowed) blocked.TryAdd(key, verdict.Message ?? "Workspace quota reached.");
        }
        return blocked;
    }

    /// <summary>
    /// AGT-3077: per open review task, the project visibility and the
    /// repository URL <see cref="ToSubject"/> would hand out. A task the scanner
    /// cannot find gets no fact; its subject then has no project either.
    /// </summary>
    internal static IReadOnlyDictionary<string, ReviewClaimRepositoryFact> ClaimRepositoryFacts(
        IReadOnlyList<string> taskKeys,
        TaskScannerService scanner,
        AgentStudio.Registry.ProjectRegistry projects,
        AgentStudio.Projects.ProjectSettingsService settings,
        AgentStudio.Projects.ProjectRepositoryVisibility? repositoryVisibility = null)
    {
        var facts = new Dictionary<string, ReviewClaimRepositoryFact>(StringComparer.OrdinalIgnoreCase);
        if (taskKeys.Count == 0) return facts;
        var wanted = taskKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var task in scanner.ScanAllJobsWithArchive())
        {
            var key = new[] { task.TaskKey, task.Key, task.Id }
                .FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate)
                                             && wanted.Contains(candidate) && !facts.ContainsKey(candidate));
            if (key is null) continue;
            var project = projects.FindByStorageLocation(task.WatchPath)
                          ?? projects.FindByIdOrDisplayName(task.ProjectName);
            var projectSetting = settings.Get(task.ProjectName).RepositoryVisibility;
            facts[key] = new ReviewClaimRepositoryFact(
                Contract.ReviewRepositoryAccessPolicy.IsPrivate(repositoryVisibility is null
                    ? projectSetting
                    : repositoryVisibility.Effective(project, projectSetting)),
                RemoteProjectRepositoryResolver.ResolveRepositoryUrl(project));
        }
        return facts;
    }

    private static (string RepositoryId, string? RepositoryUrl) MaterializableRepository(
        ReviewAttemptDto review,
        TaskScannerService scanner,
        AgentStudio.Registry.ProjectRegistry projects,
        AgentStudio.Projects.ProjectSettingsService settings)
    {
        var task = FindTask(scanner, review.TaskKey);
        var project = task is null
            ? null
            : projects.FindByStorageLocation(task.WatchPath)
              ?? projects.FindByIdOrDisplayName(task.ProjectName);
        var repository = task is null
            ? null
            : RemoteProjectRepositoryResolver.Resolve(
                project,
                ResolveBaselineBranch(task, project, settings).Branch);
        var repositoryUrl = review.Subject.RepositoryUrl ?? repository?.RepositoryUrl;
        var repositoryId = Contract.RepositoryIdentityContract.FromUrl(repositoryUrl)
                           ?? review.RepositoryId;
        return (repositoryId, repositoryUrl);
    }

    /// <summary>
    /// The integration line this review's baseline is computed against. Project
    /// and repository truth outrank the card's recorded branch, which is only a
    /// snapshot from worktree preparation and goes stale.
    /// </summary>
    internal static ReviewBaselineBranchDecision ResolveBaselineBranch(
        TaskInfo task,
        AgentStudio.Shared.ProjectRecord? project,
        AgentStudio.Projects.ProjectSettingsService settings)
        => ReviewBaselineBranchPolicy.Decide(
            task.IntegrationBranch,
            settings.Get(task.ProjectName).IntegrationBranch,
            RemoteProjectRepositoryResolver.ReadRepositoryDefaultBranch(project));

    /// <summary>
    /// Ceiling the review library and the runner enforce on every review
    /// command; a declared stage timeout above it is clamped, never raised.
    /// </summary>
    internal const int ReviewCommandTimeoutCeilingSeconds = 7200;

    /// <summary>The declared stage timeout within the ceiling, or the ceiling when none is declared.</summary>
    internal static int CommandTimeoutSeconds(Contract.ProjectExecutionStage? stage)
        => stage?.TimeoutSeconds is { } seconds
            ? Math.Clamp(seconds, 1, ReviewCommandTimeoutCeilingSeconds)
            : ReviewCommandTimeoutCeilingSeconds;

    /// <summary>
    /// AGT-4990: the declared memory and environment of the command's execution
    /// stage, so the review executor admits and starts it as the Integration
    /// check does. A command without a stage, or a stage without them, is unchanged.
    /// </summary>
    internal static Contract.ReviewCommandDto WithStageDeclarations(
        Contract.ReviewCommandDto command, Contract.ProjectExecutionStage? stage)
        => command with
        {
            StageMemory = Contract.ReviewStageMemoryDto.From(stage?.Resources),
            // Ordinal order keeps the sealed library payload independent of declaration order.
            StageEnvironment = stage?.Environment is { Count: > 0 } environment
                ? new SortedDictionary<string, string>(environment.ToDictionary(StringComparer.Ordinal), StringComparer.Ordinal)
                : null,
        };

    internal static Contract.ReviewPlanDto FallbackPlan(
        string? repositoryPath,
        string? projectName,
        AgentStudio.Projects.ProjectSettingsService settings,
        string? integrationRef)
    {
        var profile = string.IsNullOrWhiteSpace(projectName)
            ? null
            : settings.Get(projectName).BuildProfile;
        return FallbackPlan(repositoryPath, profile, integrationRef);
    }

    internal static Contract.ReviewPlanDto FallbackPlan(
        string? repositoryPath,
        BuildProfile? profile,
        string? integrationRef,
        IReadOnlyList<string>? changedFiles = null,
        VerifyPlan? verifyOverride = null,
        IReadOnlyList<string>? dotNetReviewReasons = null,
        VerifyPlan? declaredOverride = null)
    {
        var declared = declaredOverride ?? VerifyCommandPlanner.Plan(repositoryPath ?? string.Empty, profile);
        var shared = ProjectAffectedVerifyPlanner.TryPlan(repositoryPath ?? string.Empty,
            declared, changedFiles, "remote-review", TestExecutionLevels.WorkPackage);
        var fixedChecks = verifyOverride?.Commands.Any(command => command.TestScope
            is ReviewBaseChecks.Scope or FrontendWorkPackagePlanner.ReviewScope or PerCardVerifyPlanner.DotNetReviewScope) == true;
        var verify = fixedChecks || shared is null
            ? VerifyCommandPlanner.WithCompiledBuild(repositoryPath ?? string.Empty,
                verifyOverride ?? declared, changedFiles)
            : declared with { Commands = shared.Commands };
        if (shared is null && !fixedChecks
            && changedFiles?.Any(path => path.Replace('\\', '/').StartsWith("backend/", StringComparison.OrdinalIgnoreCase)) == true)
        {
            // Class selection can omit every inventory test, or all test commands.
            // Review always runs the declared .NET guards for a backend change.
            var guards = GuardFirstGatePlan.Apply(declared.Commands)
                .Where(GuardFirstGatePlan.IsGuardStep).ToArray();
            var firstTest = verify.Commands.ToList().FindIndex(command => command.Kind == VerifyCommandKind.Test);
            if (firstTest < 0) firstTest = verify.Commands.Count;
            verify = verify with
            {
                Commands = verify.Commands.Take(firstTest).Concat(guards)
                    .Concat(verify.Commands.Skip(firstTest)).ToArray(),
            };
        }
        var preparationPlan = GatePreparationPlanner.PlanWithSkips(
                repositoryPath ?? string.Empty,
                profile,
                verify.Commands);
        var preparation = preparationPlan.Commands
            .Select((command, index) => new Contract.ReviewPreparationCommandDto(
                $"prepare-{index + 1}",
                "bash",
                ["-lc", command.Command],
                command.WorkingSubdir,
                // Preparation is not bound to an execution stage, so it keeps the default.
                TimeoutSeconds: CommandTimeoutSeconds(null),
                command.DependencyScopes
                    .Select(scope => new Contract.ReviewDependencyScopeDto(
                        scope.WorkingSubdir,
                        scope.Lockfiles))
                    .ToArray(),
                CoveredByDependencyScopes: command.CoveredByDependencyScopes))
            .ToArray();
        const string toolsContractCommand = "node tools/studio-op/tools-contract.mjs";
        var toolsContract = declared.Commands.FirstOrDefault(command => command.Kind == VerifyCommandKind.Test
            && command.Command == toolsContractCommand);
        var reviewCommands = verify.Commands.Where(command => command.Command != toolsContractCommand)
            .Select((command, index) => (Command: command, Index: index));
        if (toolsContract is not null && (changedFiles is null || changedFiles.Select(path => path.Replace('\\', '/')).Any(path =>
                Contract.ProjectTestSelectionPolicy.Matches(path, "tools/studio-op/")
                || path is ".nvmrc" or ".agent-studio/project.yml"
                    or "frontend/package.json" or "frontend/package-lock.json"
                    or "contracts/TaskServer.Contracts/TaskStates.cs"
                    or "scripts/release/promotion-full-gate.sh" or ".github/workflows/release.yml")))
            reviewCommands = reviewCommands.Prepend((toolsContract, 0));
        var commands = reviewCommands
            .Select(entry =>
            {
                var (command, index) = entry;
                // AGT-2446 root cause: the contract default of 1800s starved
                // dotnet build/test on the review host once several attempts ran
                // in parallel - the killed process surfaced as
                // ReviewInfra/BaselineUnavailable (baseline) or the bogus
                // "<unparsed failure in verify-2>" ProductFailure (subject).
                // Build/test verify commands get the full clamp window instead;
                // the runner-side hard clamp (7200s) stays the ceiling.
                // AGT-4989: a command whose execution stage declares
                // TimeoutSeconds carries that value, clamped to the ceiling.
                // AGT-2819: every deterministic gate is compared against the
                // merge base before its failure is charged to the delivery. A
                // lint or build gate has no failure names to diff, so it is
                // compared on exit status; a test gate keeps failure-name
                // diffing so a new failure inside an already-red suite still
                // blocks the card.
                // Branch-health observations use the step ID across deliveries.
                // Required selections keep their identity when surrounding steps change.
                var isToolsContract = command == toolsContract;
                var stepId = isToolsContract ? "tools-contract" : command.RequiredTests is null ? $"verify-{index + 1}"
                    : "verify-required-" + HashId(command.WorkingSubdir + "\n" + command.Command);
                var stage = command.Stage ?? declared.Listed(command)?.Stage;
                return WithStageDeclarations(new Contract.ReviewCommandDto(
                    stepId,
                    command.Kind == VerifyCommandKind.Lint ? "lint" : "build-tests",
                    "sh",
                    ["-lc", command.Command],
                    TimeoutSeconds: CommandTimeoutSeconds(stage),
                    CompareToBaseline: !isToolsContract,
                    BaselineMode: command.Kind == VerifyCommandKind.Test
                        ? Contract.ReviewBaselineModes.TestFailures
                        : Contract.ReviewBaselineModes.ExitStatus,
                    WorkingSubdir: command.WorkingSubdir,
                    RequiredTests: command.RequiredTests), stage);
            })
            .ToList();
        // AGT-2981: a delivery that can change the Compose stack renders it.
        // The command text carries the compose-render host requirement, so
        // claim admission routes the attempt to an executor that can run
        // `docker compose config`. Compared on exit status: a render that is
        // already red on the merge base is not charged to this delivery. A
        // declared script the delivery removed fails its step (exit 1), so the
        // plan never loses a render step to a missing script.
        commands.AddRange(Contract.ComposeRenderGatePolicy
            .OwedScripts([repositoryPath], changedFiles)
            .Select((script, index) => new Contract.ReviewCommandDto(
                $"compose-render-{index + 1}",
                "build-tests",
                "sh",
                ["-lc", Contract.ComposeRenderGatePolicy.GuardedCommand(script)],
                TimeoutSeconds: 1800,
                CompareToBaseline: true,
                BaselineMode: Contract.ReviewBaselineModes.ExitStatus)));
        if (commands.Count == 0)
            commands.Add(CompletionOnlyCommand());
        var suiteAudit = shared?.Audit;
        if (suiteAudit is not null && (fixedChecks || toolsContract is not null))
            suiteAudit = suiteAudit with
            {
                SelectedSuites = suiteAudit.SuiteCommands.Where(suite => commands.Any(command => command.Arguments.Contains(suite.Value)))
                    .Select(suite => suite.Key).ToArray(),
                OmittedSuites = suiteAudit.SuiteCommands.Where(suite => !commands.Any(command => command.Arguments.Contains(suite.Value)))
                    .Select(suite => suite.Key).ToArray(),
                Reasons = [.. suiteAudit.Reasons, .. dotNetReviewReasons ?? [],
                    .. (fixedChecks ? ["Fast review runs fixed checks; narrowed checks do not complete routine suites."]
                        : Array.Empty<string>())],
            };
        else if (suiteAudit is not null && dotNetReviewReasons is { Count: > 0 })
            suiteAudit = suiteAudit with { Reasons = [.. suiteAudit.Reasons, .. dotNetReviewReasons] };
        return new Contract.ReviewPlanDto(
            commands,
            commands.Select(command => command.Aspect)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            IntegrationRef: integrationRef,
            Preparation: preparation,
            PreparationSkips: preparationPlan.Skips
                .Select(skip => new Contract.ReviewPreparationSkipDto(skip.WorkingSubdir, skip.Reason))
                .ToArray(),
            PreserveGlobs: profile?.PreserveGlobs,
            BuildProfileFingerprint: BuildProfileValidationFingerprint.Create(profile),
            LibraryVersion: Contract.ReviewLibraryStepPolicy.Version) with
        {
            SuiteSelection = suiteAudit is null ? null : new Contract.ReviewSuiteSelectionDto(
                suiteAudit.SelectedSuites, suiteAudit.OmittedSuites, suiteAudit.Reasons)
                {
                    SuiteCommands = suiteAudit.SuiteCommands,
                    SuiteSteps = suiteAudit.SuiteCommands.Where(suite => commands.Any(command =>
                        command.Arguments.Contains(suite.Value)))
                        .ToDictionary(suite => suite.Key, suite => commands.First(command =>
                            command.Arguments.Contains(suite.Value)).StepId, StringComparer.Ordinal),
                },
        };
    }

    /// <summary>
    /// The command a plan carries when it has nothing else to run, so a frozen
    /// plan is never empty: it only proves the subject SHA materialized.
    /// </summary>
    internal static Contract.ReviewCommandDto CompletionOnlyCommand()
        => new("verify-subject", "completion", "git", ["rev-parse", "--verify", "HEAD"]);

    /// <summary>
    /// Writes the resolved integration line back onto a card whose recorded
    /// <c>integrationBranch</c> no longer matches project truth, so every later
    /// consumer (delivery, merge backstops, the next review) reads the same
    /// branch the baseline just used.
    /// </summary>
    private static void CorrectOutdatedIntegrationBranch(
        TaskInfo? task,
        ReviewBaselineBranchDecision? baseline,
        string attemptId,
        TaskMutationService mutations,
        TimelineLog timeline,
        ILogger logger)
    {
        if (task is null || baseline is not { CardOutdated: true }) return;
        if (!mutations.SetRunIntegrationBranchOnFolder(task.FolderPath, baseline.Branch))
        {
            logger.LogWarning(
                "Review baseline: could not correct outdated integrationBranch on {TaskId} ({Rationale}).",
                task.Id,
                baseline.Rationale);
            return;
        }

        logger.LogInformation(
            "Review baseline: corrected integrationBranch on {TaskId} to {Branch} ({Rationale}).",
            task.Id,
            baseline.IntegrationRef,
            baseline.Rationale);
        timeline.Append(
            task.FolderPath,
            TimelineEventKinds.IntegrationBranchCorrected,
            TimelineActors.System,
            $"Integration branch corrected to {baseline.IntegrationRef} before review: {baseline.Rationale}.",
            runId: attemptId,
            details: new Dictionary<string, string>
            {
                ["attemptId"] = attemptId,
                ["previousBranch"] = baseline.CardBranch ?? string.Empty,
                ["integrationRef"] = baseline.IntegrationRef,
                ["source"] = baseline.Source.ToString(),
            });
    }

    private static bool IsInvalidDiagnosis(Contract.ReviewReportRequest report)
        => report is { Outcome: Contract.ReviewOutcomeKinds.ReviewInfra,
            FailureClassification: ReviewDiagnosisRepeatPolicy.Classification };

    private static bool? DiagnosisRetryAllowed(Contract.ReviewReportRequest report,
        ReviewDiagnosisRepeatDecision? decision)
        => IsInvalidDiagnosis(report) ? decision is null : null;

    private static ReviewDiagnosisRepeatDecision? RepeatedReviewDiagnosis(
        AttemptAuthorityService authority, TaskInfo task, ReviewAttemptDto review, Contract.ReviewReportRequest report)
    {
        if (!IsInvalidDiagnosis(report)) return null;
        var current = MonolithTransitionAdapter.CaptureInvalidReviewDiagnosis(review.AttemptId, report, review.Subject.Plan);
        var previous = authority.GetTaskProjection(review.TaskKey, includeArchived: true).ReviewAttempts
            .Where(prior => prior.AttemptId != review.AttemptId
                && prior.FailureClassification == ReviewDiagnosisRepeatPolicy.Classification
                && string.Equals(prior.Subject.ExpectedResultSha, review.Subject.ExpectedResultSha,
                    StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(prior => prior.TerminalAt)
            .Select(prior => (Attempt: prior, Journal: RemoteReviewSettlementJournal.Read(task.FolderPath, prior.AttemptId).Entry))
            .Where(item => item.Journal is { } entry && RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, item.Attempt)
                && IsInvalidDiagnosis(entry.Report))
            .Select(item => MonolithTransitionAdapter.CaptureInvalidReviewDiagnosis(
                item.Attempt.AttemptId, item.Journal!.Report, item.Attempt.Subject.Plan));
        return MonolithTransitionAdapter.RepeatedReviewDiagnosis(current, previous);
    }

    /// <summary>
    /// Names a repeating infrastructure cause on the card. Without it a drained
    /// retry budget leaves only N identical classifications and no statement of
    /// which base or command kept failing (AGT-2220).
    /// </summary>
    private static ReviewInfrastructureRepeatDiagnosis? RecordInfrastructureRepeatDiagnosis(
        AttemptAuthorityService authority,
        TimelineLog timeline,
        TaskInfo task,
        ReviewAttemptDto review)
    {
        var diagnosis = MonolithTransitionAdapter.ReviewInfrastructureRepeatPolicyDiagnose(
            authority.ReviewInfrastructureChain(review.AttemptId),
            review.Subject.Plan?.IntegrationRef);
        if (diagnosis is null) return null;
        if (timeline.ReadAll(task.FolderPath).Any(item =>
                item.Kind == TimelineEventKinds.ReviewInfrastructureRepeatDiagnosed
                && string.Equals(item.RunId, review.AttemptId, StringComparison.Ordinal)))
        {
            return diagnosis;
        }

        timeline.Append(
            task.FolderPath,
            TimelineEventKinds.ReviewInfrastructureRepeatDiagnosed,
            TimelineActors.System,
            diagnosis.Summary,
            runId: review.AttemptId,
            details: new Dictionary<string, string>
            {
                ["classification"] = diagnosis.Classification,
                ["repeatCount"] = diagnosis.RepeatCount.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                ["attemptIds"] = string.Join(",", diagnosis.AttemptIds),
                ["integrationRef"] = diagnosis.IntegrationRef ?? string.Empty,
                ["baselineSha"] = diagnosis.BaselineSha ?? string.Empty,
                ["step"] = diagnosis.Step ?? string.Empty,
                ["command"] = diagnosis.Command ?? string.Empty,
            });
        return diagnosis;
    }

    private static Contract.ReviewAttemptDto ToAttempt(ReviewAttemptDto review)
    {
        var attemptNumber = 1;
        if (!string.IsNullOrWhiteSpace(review.SourceReviewAttemptId)) attemptNumber = 2;
        return new Contract.ReviewAttemptDto(
            review.AttemptId,
            review.Subject.SubjectId,
            review.TaskKey,
            attemptNumber,
            review.State.ToString().ToLowerInvariant(),
            review.Lease?.ExecutorId,
            review.Lease?.HostId,
            review.LastFence,
            review.CreatedAt,
            review.TerminalAt,
            null,
            review.Outcome?.ToString(),
            review.FailureClassification);
    }

    private static Contract.ReviewLeaseDto ToLease(
        AttemptAuthorityService authority,
        ReviewAttemptDto review)
    {
        var lease = review.Lease
                    ?? throw new InvalidOperationException("Claimed ReviewAttempt has no lease.");
        var isolation = authority.GetReviewLeaseIsolation(review.AttemptId, lease.LeaseId)
                        ?? throw new InvalidOperationException(
                            "Claimed ReviewAttempt has no physical isolation authority.");
        return ToLease(review, isolation);
    }

    private static Contract.ReviewClaimResponse ToReClaimResponse(
        ReviewReClaimReplayLookup replay)
    {
        var review = replay.ReviewAttempt
                     ?? throw new InvalidOperationException(
                         "Committed review reclaim replay has no attempt response.");
        var isolation = replay.Isolation
                        ?? throw new InvalidOperationException(
                            "Committed review reclaim replay has no isolation response.");
        return new Contract.ReviewClaimResponse(
            "claimed",
            ToAttempt(review),
            Lease: ToLease(review, isolation));
    }

    private static Contract.ReviewLeaseDto ToLease(
        ReviewAttemptDto review,
        ReviewLeaseIsolation isolation)
    {
        var lease = review.Lease
                    ?? throw new InvalidOperationException("Claimed ReviewAttempt has no lease.");
        return new Contract.ReviewLeaseDto(
            lease.LeaseId,
            review.AttemptId,
            review.Subject.SubjectId,
            lease.ExecutorId,
            lease.ClientId ?? lease.ExecutorId,
            lease.HostId,
            review.LastFence,
            lease.AcquiredAt,
            lease.ExpiresAt,
            "active",
            isolation.ResourceNamespace,
            isolation.PortBase,
            review.AuthorityEpoch);
    }

    internal static bool TryValidateLease(
        AttemptAuthorityService authority,
        string attemptId,
        string executorId,
        string instanceId,
        string leaseId,
        long fence,
        long authorityEpoch,
        out ReviewAttemptDto? review,
        out IResult? error,
        bool allowTerminal = false)
    {
        review = authority.GetReview(attemptId);
        if (review is null)
        {
            error = Results.NotFound(new Contract.ApiError("not-found", "ReviewAttempt was not found."));
            return false;
        }
        var lease = review.Lease;
        if (lease is null
            || !string.Equals(lease.ExecutorId, executorId, StringComparison.Ordinal)
            || !string.Equals(lease.ClientId, instanceId, StringComparison.Ordinal)
            || !string.Equals(lease.LeaseId, leaseId, StringComparison.Ordinal)
            || review.LastFence != fence
            || review.AuthorityEpoch != authorityEpoch)
        {
            error = Results.Conflict(new Contract.ApiError(
                "stale-review-authority",
                "AttemptId, lease, executor, instance, fence, or authority epoch is stale."));
            return false;
        }
        if (!allowTerminal && review.State != AttemptLifecycleState.Leased)
        {
            error = Results.Conflict(new Contract.ApiError(
                "review-attempt-not-leased",
                "ReviewAttempt is not currently leased."));
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryValidateReportLease(
        AttemptAuthorityService authority,
        string attemptId,
        string executorId,
        string instanceId,
        string leaseId,
        long fence,
        long authorityEpoch,
        string idempotencyKey,
        DateTime nowUtc,
        out ReviewAttemptDto? review,
        out IResult? error)
    {
        review = authority.GetReview(attemptId);
        if (review is null)
        {
            error = ReportLeaseExpired(
                "ReviewAttempt authority is no longer available for this report.");
            return false;
        }

        var isSettlementReplay = review.Reports.Any(report => string.Equals(
            report.IdempotencyKey,
            idempotencyKey,
            StringComparison.Ordinal));
        if (review.Lease is null
            || review.State != AttemptLifecycleState.Leased && !isSettlementReplay)
        {
            error = ReportLeaseExpired(
                "ReviewAttempt no longer has report authority; its lease expired.");
            return false;
        }

        var lease = review.Lease;
        if (!string.Equals(lease.ExecutorId, executorId, StringComparison.Ordinal)
            || !string.Equals(lease.ClientId, instanceId, StringComparison.Ordinal)
            || !string.Equals(lease.LeaseId, leaseId, StringComparison.Ordinal)
            || review.LastFence != fence
            || review.AuthorityEpoch != authorityEpoch)
        {
            error = Results.Conflict(new Contract.ApiError(
                "stale-review-authority",
                "AttemptId, lease, executor, instance, fence, or authority epoch is stale."));
            return false;
        }

        if (!isSettlementReplay && lease.ExpiresAt <= nowUtc)
        {
            error = ReportLeaseExpired("ReviewAttempt report authority expired.");
            return false;
        }

        error = null;
        return true;
    }

    private static IResult ReportLeaseExpired(string message)
        => Results.Conflict(new Contract.ApiError(
            AttemptWriteStatus.LeaseExpired.ToString(),
            message));

    /// <summary>
    /// Collects the task's full ReviewAttempt history (archived epochs included,
    /// so a chain that outlived a compaction is still described completely) and
    /// reduces it to the operator summary. Park and escalation are rare, so the
    /// archive read is affordable here; completeness is the point.
    /// </summary>
    private static ReviewAttemptChainSummary BuildAttemptChainSummary(
        AttemptAuthorityService authority, string taskKey)
        => ReviewAttemptChainSummary.Build(authority
            .GetTaskProjection(taskKey, includeArchived: true)
            .ReviewAttempts
            .Select(ReviewAttemptChainEntry.From));

    // The placeholder report uses the expected SHA as HEAD even when checkout
    // never succeeded, so workspace proof also requires a measured tree.
    internal static (string Category, string Reason) DescribeInfrastructureExhaustion(
        Contract.ReviewReportRequest report)
    {
        var cause = report.FailureClassification ?? "unclassified infrastructure failure";
        var workspaceProven = ReviewSubjectStore.IsValidResultSha(report.Workspace.TreeHash)
            && string.Equals(report.Workspace.ActualHead, report.Workspace.ExpectedResultSha,
                StringComparison.OrdinalIgnoreCase);
        var (category, phase) = cause switch
        {
            "SourceUnavailable" or "RepositoryMismatch" or "ShaMismatch" =>
                (ParkedBlockerCatalog.ReviewSourceUnavailable, "source materialization"),
            "SnapshotUnavailable" when !workspaceProven =>
                (ParkedBlockerCatalog.ReviewSourceUnavailable, "source materialization"),
            "BaselineUnavailable" => (ParkedBlockerCatalog.ReviewBaselineUnavailable, "baseline verification"),
            "WorkspacePreparationFailed" or "PreparedWorkspaceMissing" or "PreparationFailed"
                or "DirtyBefore" or "DependencyDirectoryMissing" =>
                (ParkedBlockerCatalog.ReviewInfrastructureExhausted, "preparation"),
            "ToolUnavailable" or "CommandStalled" or "CleanRepeatUnavailable" or "TestEnvelopeInconclusive" =>
                (ParkedBlockerCatalog.ReviewInfrastructureExhausted, "verification"),
            _ => (ParkedBlockerCatalog.ReviewInfrastructureExhausted, ReportedFailurePhase(report)),
        };
        var detail = string.IsNullOrWhiteSpace(report.Summary) ? "" : $" {report.Summary.Trim()}";
        var budget = $"Remote Review exhausted its budget of {AttemptAuthorityService.ReviewInfrastructureRetryBudget} infrastructure retries.";
        var source = category == ParkedBlockerCatalog.ReviewSourceUnavailable
            ? " The immutable review source cannot be materialized." : "";
        var location = phase is not null ? $"during {phase}"
            : workspaceProven ? "after workspace materialization" : "during an unrecorded phase";
        return (category, $"{budget} The last attempt failed {location} ({cause}).{source}{detail}");
    }

    private static string? ReportedFailurePhase(Contract.ReviewReportRequest report)
    {
        if (string.IsNullOrWhiteSpace(report.FailureClassification)) return null;
        // Candidate, baseline and repeat commands can fail in a single
        // report. A nonzero exit alone does not identify the terminal cause.
        return report.Commands
            .Where(command => command.Diagnosis?.Classification == report.FailureClassification
                && !string.IsNullOrWhiteSpace(command.Phase))
            .Select(command => command.Phase)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToArray() is [var phase] ? phase : null;
    }

    private static string BuildRemoteConcernFollowUp(
        IReadOnlyList<Contract.ReviewFollowUpFinding> findings,
        string reviewAttemptId)
    {
        var lines = new List<string>
        {
            $"# Remote Review concern fix round ({reviewAttemptId})",
            "",
            "Fix exactly the actionable concerns below and nothing else. Preserve unrelated behavior. Run the relevant deterministic verification, then end with [[TASK_DONE]].",
            "",
        };
        lines.Add(AgentStudio.Review.ReviewFindingDataBlock.RenderAspectFindings(findings));
        return string.Join('\n', lines).TrimEnd();
    }

    internal static Contract.ReviewReportRequest ClassifyRetryAspectExhaustion(
        Contract.ReviewReportRequest request,
        Contract.ReviewFollowUpDecision decision)
        => request with
        {
            Outcome = "ReviewInfra",
            FailureClassification = "AspectVerdictUnparseable",
            Summary = decision.Reason,
        };

    private static Contract.ReviewReportRequest OversizeReviewReport(
        Contract.ReviewReportRequest request, ILogger logger, string attemptId)
    {
        logger.LogWarning("review-report-oversize attempt={AttemptId} originalOutcome={Outcome}",
            attemptId, request.Outcome);
        return new Contract.ReviewReportRequest(
            request.ExecutorId, request.InstanceId, request.LeaseId, request.Fence, request.IdempotencyKey,
            "ReviewInfra", "ReviewReportOversize",
            "The review report exceeded the 512 KiB settlement journal limit after compaction.",
            request.Workspace with
            {
                TreeHash = ReviewSubjectStore.IsValidResultSha(request.Workspace.TreeHash)
                    ? request.Workspace.TreeHash : "unknown",
                WorkspaceIdentity = string.Empty,
                ResourceNamespace = string.Empty,
                IntegrationRef = null,
                MergeBaseSha = ReviewSubjectStore.IsValidResultSha(request.Workspace.MergeBaseSha)
                    ? request.Workspace.MergeBaseSha : null,
                IntegrationTipSha = ReviewSubjectStore.IsValidResultSha(request.Workspace.IntegrationTipSha)
                    ? request.Workspace.IntegrationTipSha : null,
                ChangedPaths = null,
                DeliveryChangedPaths = null,
            },
            new Contract.ReviewEnvironmentDto(
                request.Environment.HostId, request.ExecutorId, request.InstanceId,
                string.Empty, string.Empty, string.Empty,
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], [], request.AuthorityEpoch);
    }

    private static IResult OversizeReviewIdentity()
        => Results.BadRequest(new Contract.ApiError("review-settlement-identity-too-large",
            "The report identity or workspace proof exceeds the settlement journal limit."));

    internal static string? CreateReviewBudgetFollowUpCard(
        TaskInfo source,
        string reviewAttemptId,
        IReadOnlyList<Contract.ReviewVerdictDto> originalVerdicts,
        ReviewRoundBudgetDecision budget,
        TaskMutationService mutations,
        TaskScannerService scanner)
    {
        lock (ReviewBudgetFollowUpGates.GetOrAdd(Path.GetFullPath(source.FolderPath), _ => new object()))
            return CreateReviewBudgetFollowUpCardCore(
                source, reviewAttemptId, originalVerdicts, budget, mutations, scanner);
    }

    private static string? CreateReviewBudgetFollowUpCardCore(
        TaskInfo source,
        string reviewAttemptId,
        IReadOnlyList<Contract.ReviewVerdictDto> originalVerdicts,
        ReviewRoundBudgetDecision budget,
        TaskMutationService mutations,
        TaskScannerService scanner)
    {
        var title = $"Follow-up: review budget in {source.Key ?? source.Id}";
        var created = scanner.ScanAllJobs().FirstOrDefault(task =>
            task.CreationSource == "review-budget-follow-up"
            && string.Equals(task.Title, title, StringComparison.Ordinal));
        var findings = string.Join("\n", originalVerdicts
            .Where(verdict => !string.Equals(verdict.Status, "pass", StringComparison.OrdinalIgnoreCase))
            .Select(verdict =>
                $"- **{verdict.Aspect}**: {verdict.Summary}"
                + (string.IsNullOrWhiteSpace(verdict.Missing) ? "" : $" Missing: {verdict.Missing}")
                + (string.IsNullOrWhiteSpace(verdict.EvidenceChecked) ? "" : $" Evidence: {verdict.EvidenceChecked}")));
        if (created is null)
        {
            var id = mutations.CreateReviewFollowUp(ReviewFollowUpCards.Budget(source.Key ?? source.Id, budget, findings)
                .Apply(new CreateTaskRequest
            {
                Title = title,
                Agent = source.Agent,
                CliType = source.CliType,
                Model = source.Model,
                ThinkingLevel = source.ThinkingLevel,
                WatchPath = source.WatchPath,
                TargetState = TransitionDecisionPolicy.LinkedFollowUpLane,
                TaskType = TaskTypes.Bug,
                OwnerClientId = source.OwnerClientId,
                CreationSource = "review-budget-follow-up",
                CreatedBy = "pipeline",
            }), source);
            created = id is null ? null : scanner.FindJob(id, source.WatchPath);
        }
        else if (ReviewRoundBudgetStore.Read(source.FolderPath).Rounds
                     .All(round => round.AttemptId != reviewAttemptId || round.FollowUpTaskKey is null))
        {
            mutations.AppendContinuationNote(created.Id,
                $"Review attempt {reviewAttemptId} added open findings:\n\n{findings}", created.WatchPath);
        }
        if (created is null) return null;
        var sourceKey = source.Key ?? source.Id;
        var createdKey = created.Key ?? created.Id;
        if (!mutations.SetTaskReferences(created.Id, (created.References ?? new TaskReferences()) with
        {
            FollowUpOf = [sourceKey],
            DependsOn = created.References.DependsOn.Append(new TaskDependencyReference(sourceKey)).ToList(),
        }, created.WatchPath)) throw new IOException("The review-budget follow-up source link could not be written.");
        var latestSource = scanner.FindJob(source.Id, source.WatchPath) ?? source;
        if (!mutations.SetTaskReferences(source.Id, (latestSource.References ?? new TaskReferences()) with
        {
            RaisedFollowUps = (latestSource.References?.RaisedFollowUps ?? [])
                .Append(createdKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        }, source.WatchPath)) throw new IOException("The review-budget source follow-up link could not be written.");
        ReviewRoundBudgetStore.MarkFollowUp(latestSource.FolderPath, reviewAttemptId, createdKey);
        return createdKey;
    }

    private static string? CreateRemoteConcernFollowUpCard(
        TaskInfo source,
        IReadOnlyList<Contract.ReviewFollowUpFinding> findings,
        ReviewConcernRoundLedger concernRound,
        string reviewAttemptId,
        TaskMutationService mutations,
        TaskScannerService scanner,
        TimelineLog timeline)
    {
        var followUpId = mutations.CreateReviewFollowUp(ReviewFollowUpCards.Concerns(source.Key ?? source.Id,
            reviewAttemptId, findings).Apply(new CreateTaskRequest
        {
            Title = $"Follow-up: review concerns in {source.Key ?? source.Id}",
            Agent = source.Agent,
            CliType = source.CliType,
            Model = source.Model,
            ThinkingLevel = source.ThinkingLevel,
            WatchPath = source.WatchPath,
            TargetState = TaskStates.Ready,
            TaskType = TaskTypes.Bug,
            OwnerClientId = source.OwnerClientId,
            CreationSource = "review-concern-follow-up",
            CreatedBy = "pipeline",
        }), source);
        var created = followUpId is null ? null : scanner.FindJob(followUpId, source.WatchPath);
        if (created is null) return null;

        var sourceKey = source.Key ?? source.Id;
        var createdKey = created.Key ?? created.Id;
        mutations.SetTaskReferences(created.Id, (created.References ?? new TaskReferences()) with
        {
            FollowUpOf = [sourceKey],
            DependsOn = created.References.DependsOn.Append(new TaskDependencyReference(sourceKey)).ToList(),
        }, created.WatchPath);
        mutations.SetTaskReferences(source.Id, (source.References ?? new TaskReferences()) with
        {
            RaisedFollowUps = (source.References?.RaisedFollowUps ?? [])
                .Append(createdKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
        }, source.WatchPath);
        mutations.AppendContinuationNote(
            source.Id,
            $"Review {reviewAttemptId} found actionable concerns after this card had left Auto Review. Fix work was created as linked follow-up {createdKey}; this accepted delivery was not reopened.",
            source.WatchPath);
        mutations.AppendContinuationNote(
            created.Id,
            $"Linked source: {sourceKey}. Review concern round {concernRound.Used} of {concernRound.Maximum} was charged to the source card.",
            created.WatchPath);
        timeline.Append(
            source.FolderPath,
            TimelineEventKinds.QualityLoopReopened,
            TimelineActors.QualityLoop,
            $"Review concerns were moved to linked follow-up {createdKey} because the source card was already accepted or integrated.",
            runId: reviewAttemptId,
            details: new Dictionary<string, string>
            {
                ["cause"] = "post-acceptance-review-concern",
                ["followUpTaskId"] = created.Id,
                ["followUpTaskKey"] = createdKey,
                ["reviewAttemptId"] = reviewAttemptId,
            });
        return createdKey;
    }

    internal static string BuildRemoteFindingFollowUp(
        IReadOnlyList<Contract.ReviewFollowUpFinding> findings,
        string reviewAttemptId,
        bool continuesReviewedDelivery)
        => Contract.ReviewFindingRoundPrompt.Build(findings, reviewAttemptId, continuesReviewedDelivery);

    internal static bool TryOutcome(string value, out ReviewTerminalOutcome outcome)
    {
        outcome = value.Trim().ToLowerInvariant() switch
        {
            "pass" => ReviewTerminalOutcome.Pass,
            "productfailure" => ReviewTerminalOutcome.ProductFailure,
            "integrationbranchdefect" => ReviewTerminalOutcome.IntegrationBranchDefect,
            "deliverypredatesreviewplan" => ReviewTerminalOutcome.DeliveryPredatesReviewPlan,
            "deliverymergeconflict" => ReviewTerminalOutcome.DeliveryMergeConflict,
            "reviewinfra" => ReviewTerminalOutcome.InfrastructureFailure,
            "inconclusive" => ReviewTerminalOutcome.Inconclusive,
            "cancellation" => ReviewTerminalOutcome.Cancellation,
            _ => (ReviewTerminalOutcome)(-1),
        };
        return Enum.IsDefined(outcome);
    }

    private static IResult AttemptError(AttemptWriteResult result)
    {
        var error = new Contract.ApiError(
            result.Status.ToString(),
            result.Message ?? $"Review authority rejected the write as {result.Status}.");
        return result.Status switch
        {
            AttemptWriteStatus.NotFound => Results.NotFound(error),
            AttemptWriteStatus.Invalid => Results.BadRequest(error),
            _ => Results.Conflict(error),
        };
    }

    /// <summary>Whole-minute delays only (see <see cref="AttemptAuthorityService.ReviewInfrastructureRetryBackoff"/>),
    /// so this never needs to fall back to a sub-minute unit.</summary>
    internal static string FormatRetryDelay(TimeSpan delay)
        => $"{(int)Math.Round(delay.TotalMinutes, MidpointRounding.AwayFromZero)}m";

    // Canonical and legacy task keys carry a registered project address. The
    // published index handles old bare slugs without scanning every archived
    // task folder for each scoped attempt read.
    internal static string? ReviewAttemptProject(string taskKey, ProjectRegistry projects, TaskScannerService scanner)
    {
        var separator = taskKey.IndexOf("::", StringComparison.Ordinal);
        if (separator > 0)
        {
            var prefix = taskKey[..separator];
            var project = TaskKeyResolver.IsCanonical(taskKey)
                ? projects.FindById(prefix)
                : projects.FindByStorageLocation(prefix);
            return project?.DisplayName;
        }
        return scanner.FindPublishedJob(taskKey)?.ProjectName;
    }

    internal static TaskInfo? FindTask(TaskScannerService scanner, string taskKey)
    {
        var inspected = 0;
        foreach (var task in scanner.ScanAllJobsWithArchive())
        {
            inspected++;
            if (string.Equals(task.TaskKey, taskKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(task.Key, taskKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(task.Id, taskKey, StringComparison.OrdinalIgnoreCase))
            {
                TaskIndexWork.IdentityRows(inspected);
                return task;
            }
        }
        TaskIndexWork.IdentityRows(inspected);
        return null;
    }

    private static void AppendReviewRestartAdvisories(
        string runnerId,
        string instanceId,
        DateTime restartedAt,
        IReadOnlyList<Contract.RunnerAttemptAdoption> adoptions,
        TaskScannerService scanner,
        OrchestratorChatLog chat,
        ILogger logger)
    {
        var reviewAdoptions = adoptions
            .Where(item => string.Equals(
                item.Kind,
                Contract.RunnerAttemptKinds.Review,
                StringComparison.Ordinal))
            .ToArray();
        foreach (var adoption in reviewAdoptions.Where(ReviewRestartOutcomePolicy.IsDefinitiveLoss))
        {
            logger.LogWarning(
                "review-attempt-lost-on-restart runner={RunnerId} instance={InstanceId} attempt={AttemptId} card={TaskKey} status={Status} cause={Cause}",
                runnerId,
                instanceId,
                adoption.AttemptId,
                adoption.TaskKey,
                adoption.Status,
                adoption.Message ?? "no server detail");
        }
        foreach (var card in reviewAdoptions.GroupBy(item => item.TaskKey, StringComparer.OrdinalIgnoreCase))
        {
            var task = FindTask(scanner, card.Key);
            if (task is null)
            {
                logger.LogWarning(
                    "review-daemon-restart-advisory-unroutable runner={RunnerId} instance={InstanceId} card={TaskKey} attempts={Attempts}",
                    runnerId,
                    instanceId,
                    card.Key,
                    string.Join(',', card.Select(item => item.AttemptId)));
                continue;
            }

            var adopted = card.Count(item => string.Equals(
                item.Status,
                "adopted",
                StringComparison.Ordinal));
            var lost = card.Count(ReviewRestartOutcomePolicy.IsDefinitiveLoss);
            var recoveryPending = card.Count() - adopted - lost;
            var attempts = string.Join(
                ", ",
                card.Select(item => $"{item.AttemptId}:{item.Status}"));
            chat.AppendSupervisor(
                task,
                "review-daemon-restart",
                $"Review daemon '{runnerId}' restarted at {restartedAt:O} as instance "
                 + $"'{instanceId}' while review work for card {card.Key} was active. "
                + $"Attempts={attempts}; adopted={adopted}, recoveryPending={recoveryPending}, lost={lost}; "
                + "cause=runner instance generation changed.");

            foreach (var adoption in card.Where(ReviewRestartOutcomePolicy.IsDefinitiveLoss))
            {
                var cause = (adoption.Message ?? "no server detail").Trim().TrimEnd('.');
                chat.AppendSupervisor(
                    task,
                    "review-lost-on-restart",
                    $"Review attempt {adoption.AttemptId} for card {adoption.TaskKey} was lost "
                    + $"during daemon restart. status={adoption.Status}; "
                    + $"cause={cause}.");
            }
        }
    }

    /// <summary>Named primary and fallback models a host must probe before admission.</summary>
    internal static IReadOnlyList<Contract.ConfiguredModelRouteDto> ConfiguredModelRoutes(
        IEnumerable<CliModelRouteProfile> profiles)
        => profiles
            .SelectMany(profile => new[]
            {
                (Cli: profile.CliType, Model: profile.PrimaryModel),
                (Cli: profile.FallbackCliType ?? profile.CliType, Model: profile.FallbackModel),
            })
            .Where(route => !string.IsNullOrWhiteSpace(route.Cli) && !string.IsNullOrWhiteSpace(route.Model))
            .Select(route => new Contract.ConfiguredModelRouteDto(
                route.Cli.Trim().ToLowerInvariant(), route.Model!.Trim()))
            .Distinct()
            .ToArray();

    internal static IReadOnlyList<Contract.ConfiguredModelRouteDto> CodingConfiguredModelRoutes(
        IEnumerable<CliModelRouteProfile> profiles, IEnumerable<TaskInfo> tasks)
        => ConfiguredModelRoutes(profiles)
            .Concat(tasks.Where(task => task.State == TaskStates.Ready
                && !string.IsNullOrWhiteSpace(task.Model))
                .Select(task => new Contract.ConfiguredModelRouteDto(
                    (task.CliType ?? CliTypes.Claude).Trim().ToLowerInvariant(),
                    task.Model!.Trim())))
            .Distinct().ToArray();

    /// <summary>Models the review executor can be assigned from its current queue.</summary>
    internal static IReadOnlyList<Contract.ConfiguredModelRouteDto> ReviewConfiguredModelRoutes(
        IEnumerable<ReviewAttemptDto> pending, IConfiguration configuration,
        IEnumerable<CliModelRouteProfile>? profiles = null)
    {
        var hostDefault = ReviewAspectModelPolicy.ResolveHost(configuration);
        var routes = new List<Contract.ConfiguredModelRouteDto>
        {
            new(hostDefault.CliType, hostDefault.Model),
        };
        if (configuration["DeepReview:Mode"] == DeepReviewPolicy.Active)
            routes.Add(new Contract.ConfiguredModelRouteDto("codex", DeepReviewPolicy.Model));
        routes.AddRange(pending.SelectMany(attempt => attempt.Subject.Plan?.Commands ?? [])
            .Where(command => Contract.ReviewCommandKinds.IsAgent(command.ExecutionKind)
                && !string.IsNullOrWhiteSpace(command.CliType)
                && !string.IsNullOrWhiteSpace(command.Model))
            .Select(command => new Contract.ConfiguredModelRouteDto(
                command.CliType!.Trim().ToLowerInvariant(), command.Model!.Trim())));
        // Quota admission can move an aspect to this CLI's configured fallback.
        // Profiles for unrelated coding routes never reach a review daemon.
        var routedClis = routes.Select(route => route.CliType)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        routes.AddRange(ConfiguredModelRoutes((profiles ?? [])
            .Where(profile => routedClis.Contains(profile.CliType))));
        return routes.Distinct().ToArray();
    }

    internal static bool RunnerMatches(HttpContext context, string runnerId)
        => context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not RunnerPrincipal principal
           || string.Equals(principal.RunnerId, runnerId, StringComparison.Ordinal);

    private static string? ReviewArtifactTail(
        IReadOnlyList<Contract.ReviewArtifactEvidenceDto> artifacts,
        string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256)) return null;
        var encoded = artifacts.FirstOrDefault(artifact =>
            string.Equals(artifact.Sha256, sha256, StringComparison.OrdinalIgnoreCase))?.ContentBase64;
        if (string.IsNullOrWhiteSpace(encoded)) return null;
        try
        {
            const int maxTailLength = 4_000;
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            return text.Length <= maxTailLength ? text : text[^maxTailLength..];
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string HashId(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant()[..24];
}

public sealed class V1ReviewExecutorRegistry : IGateExecutorDirectory
{
    public IReadOnlySet<string> HealthyQuotaHosts(string provider)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            return _registrations.Where(entry =>
                    HoldsQuotaCapabilityLocked(entry.Key, entry.Value.InstanceId,
                        provider, healthyOnly: true, now))
                .Select(entry => entry.Key)
                .ToHashSet(StringComparer.Ordinal);
        }
    }

    public bool HoldsQuotaCapability(string runnerId, string instanceId, string provider,
        bool healthyOnly)
    {
        lock (_gate) return HoldsQuotaCapabilityLocked(runnerId, instanceId,
            provider, healthyOnly, _time.GetUtcNow().UtcDateTime);
    }

    private bool HoldsQuotaCapabilityLocked(string runnerId, string instanceId, string provider,
        bool healthyOnly, DateTime now)
    {
        if (!_registrations.TryGetValue(runnerId, out var registration)
            || registration.InstanceId != instanceId
            || !_capabilityStates.TryGetValue(runnerId, out var state)
            || state.InstanceId != instanceId) return false;
        return state.Capabilities.Any(capability => capability.Key == "provider-auth:" + provider
            && (!healthyOnly || registration.LastSeenAt > now.AddMinutes(-3)
                && capability.FreshUntil > now && capability.AdvertisedStatus is ("ready" or "limited")
                && capability.HealthOutcome is not ("credential_invalid" or "provider_incident" or "indeterminate")));
    }

    public event Action<string, DateTime>? CapabilitySnapshotAdvertised;
    /// <summary>Consecutive failures that turn a suspect capability into a drained one.</summary>
    private const int CapabilityFailureThreshold = 2;
    private const int CapabilityBaseCooldownSeconds = 120;
    private const int DiagnosticRetention = 256;

    /// <summary>
    /// Capabilities whose loss takes the whole host down rather than a single
    /// capability - one report drains immediately (Task Server reference set).
    /// </summary>
    private static readonly HashSet<string> WholeHostCapabilities = new(StringComparer.Ordinal)
    {
        Contract.CapabilityProtocol.Disk,
        Contract.CapabilityProtocol.LeaseAuthority,
        Contract.CapabilityProtocol.HostNetwork,
        Contract.CapabilityProtocol.RepositoryFileSystem,
        Contract.CapabilityProtocol.TaskServerAuthority,
    };

    private readonly ConcurrentDictionary<string, Registration> _registrations =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, CapabilityState> _capabilityStates =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReviewClaimEmptyObservation> _lastEmptyReviewClaims =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, CapabilityFailureState>> _capabilityFailures =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, CapabilityFailureDelivery> _capabilityFailureDeliveries =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, OutboxStatusEntry> _outboxStatuses =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReviewRestartStatus> _reviewRestarts =
        new(StringComparer.Ordinal);
    private readonly List<Contract.ClaimGateEventDto> _claimGateEvents = [];
    private readonly Dictionary<string, HashSet<string>> _reprobeRequests = new(StringComparer.Ordinal);
    private const int MaxQueuedReprobesPerRunner = 32;
    private long _claimGateSequence;
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly AgentStudio.Watcher.ProviderRouteExclusions? _routeExclusions;

    public V1ReviewExecutorRegistry(TimeProvider? time = null,
        AgentStudio.Watcher.ProviderRouteExclusions? routeExclusions = null)
    {
        _time = time ?? TimeProvider.System;
        _routeExclusions = routeExclusions;
    }

    public Contract.RunnerDto Register(string runnerId, Contract.RegisterRunnerRequest request)
        => RegisterWithRestartObservation(runnerId, request).Runner;

    public int? GetCodingRunTimeoutSeconds(string? runnerId)
        => runnerId is not null && _registrations.TryGetValue(runnerId, out var registration)
            && registration.Capabilities.Contains(Contract.ReviewCapabilities.CodingExecutor)
            ? registration.RunTimeoutSeconds : null;

    public IReadOnlyList<int> GetCodingRunTimeoutSecondsForClass(string classCapability)
    {
        var timeouts = ListCapabilitySnapshots()
            .Where(snapshot => EvaluateCodingAdmission(snapshot.RunnerId, snapshot.InstanceId,
                [Contract.CapabilityProtocol.CodingExecutor, classCapability]).Eligible)
            .Select(snapshot => GetCodingRunTimeoutSeconds(snapshot.RunnerId))
            .ToArray();
        return timeouts.Any(timeout => timeout is null) ? [] : timeouts.OfType<int>().ToArray();
    }

    public RunnerRegistrationResult RegisterWithRestartObservation(
        string runnerId,
        Contract.RegisterRunnerRequest request)
    {
        if (!Contract.TaskServerProtocol.Supports(request.ProtocolVersion))
            throw new ArgumentException("Runner protocol is not supported.");
        if (string.IsNullOrWhiteSpace(runnerId)
            || string.IsNullOrWhiteSpace(request.HostId)
            || string.IsNullOrWhiteSpace(request.InstanceId))
            throw new ArgumentException("Runner, host, and instance ids are required.");
        var capabilities = request.Capabilities ?? [];
        var reviewExecutor =
            capabilities.Contains(Contract.ReviewCapabilities.ReviewExecutor, StringComparer.Ordinal);
        var codingExecutor =
            capabilities.Contains(Contract.ReviewCapabilities.CodingExecutor, StringComparer.Ordinal);
        // AGT-3055: gate executors claim batch suites on the monolith authority.
        var gateExecutor =
            capabilities.Contains(Contract.GateCapabilities.Executor, StringComparer.Ordinal);
        if ((reviewExecutor ? 1 : 0) + (codingExecutor ? 1 : 0) + (gateExecutor ? 1 : 0) != 1)
            throw new InvalidOperationException(
                "A runner identity must advertise exactly one coding, review, or gate executor role.");
        var activeAttempts = request.ActiveAttempts ?? [];
        if (activeAttempts.Count > 256)
            throw new ArgumentException("At most 256 active attempts may be reported during registration.");
        if (gateExecutor && activeAttempts.Count > 0)
            throw new ArgumentException("A gate runner reports its claim through gate containment, not registration.");
        var expectedAttemptKind = reviewExecutor
            ? Contract.RunnerAttemptKinds.Review
            : Contract.RunnerAttemptKinds.Coding;
        if (activeAttempts.Any(attempt => !string.Equals(
                attempt.Kind, expectedAttemptKind, StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"A {expectedAttemptKind} runner may report only {expectedAttemptKind} attempts.");
        }
        if (activeAttempts
            .Select(attempt => attempt.AttemptId)
            .Distinct(StringComparer.Ordinal)
            .Count() != activeAttempts.Count)
        {
            throw new ArgumentException("Active attempt ids must be unique within a registration.");
        }

        Registration registration;
        DateTime? reviewRestartedAt = null;
        string? previousInstanceId = null;
        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            registration = _registrations.AddOrUpdate(
                runnerId,
                _ => new Registration(
                    request.Name,
                    request.HostId,
                    request.InstanceId,
                    request.RunnerVersion,
                    request.ProtocolVersion,
                    capabilities.ToHashSet(StringComparer.Ordinal),
                    request.BootstrapMaxParallelism,
                    now,
                    now,
                    request.Release,
                    codingExecutor && request.RunTimeoutSeconds > 0 ? request.RunTimeoutSeconds : null,
                    now,
                    reviewExecutor ? new CheckoutReadProbeChallenge(Guid.NewGuid().ToString("N"), now) : null),
                (_, existing) =>
                {
                    var existingReview =
                        existing.Capabilities.Contains(Contract.ReviewCapabilities.ReviewExecutor);
                    var existingGate =
                        existing.Capabilities.Contains(Contract.GateCapabilities.Executor);
                    if (existingReview != reviewExecutor || existingGate != gateExecutor)
                        throw new InvalidOperationException(
                            "A coding or review identity cannot change its executor role.");
                    if (!string.Equals(existing.InstanceId, request.InstanceId, StringComparison.Ordinal))
                        previousInstanceId = existing.InstanceId;
                    if (reviewExecutor
                        && !string.Equals(
                            existing.InstanceId,
                            request.InstanceId,
                            StringComparison.Ordinal))
                    {
                        reviewRestartedAt = now;
                        _reviewRestarts[runnerId] = new ReviewRestartStatus(
                            now,
                            request.InstanceId,
                            0);
                    }
                    return existing with
                    {
                        Name = request.Name,
                        HostId = request.HostId,
                        InstanceId = request.InstanceId,
                        RunnerVersion = request.RunnerVersion,
                        ProtocolVersion = request.ProtocolVersion,
                        Capabilities = capabilities.ToHashSet(StringComparer.Ordinal),
                        RoleMaxParallelism = request.BootstrapMaxParallelism,
                        LastSeenAt = now,
                        InstanceStartedAt = string.Equals(existing.InstanceId, request.InstanceId, StringComparison.Ordinal)
                            ? existing.InstanceStartedAt : now,
                        CheckoutReadProbe = reviewExecutor
                            && (previousInstanceId is not null || existing.HostId != request.HostId)
                            ? new CheckoutReadProbeChallenge(Guid.NewGuid().ToString("N"), now)
                            : existing.CheckoutReadProbe,
                        RunTimeoutSeconds = codingExecutor && request.RunTimeoutSeconds > 0
                            ? request.RunTimeoutSeconds : null,
                        // A heartbeat-style re-registration from the same daemon
                        // may omit the field. A replacement daemon must establish
                        // its own identity so a legacy rollback cannot inherit the
                        // release reported by the process it replaced.
                        Release = request.Release
                                  ?? (string.Equals(
                                          existing.InstanceId,
                                          request.InstanceId,
                                          StringComparison.Ordinal)
                                      ? existing.Release
                                      : null),
                    };
                });
            if (_capabilityStates.TryGetValue(runnerId, out var capabilityState)
                && !string.Equals(
                    capabilityState.InstanceId,
                    registration.InstanceId,
                    StringComparison.Ordinal))
            {
                _capabilityStates.Remove(runnerId);
            }
            if (previousInstanceId is not null)
            {
                _reprobeRequests.Remove(runnerId);
                _lastEmptyReviewClaims.Remove(runnerId);
            }
            // A new instance re-declares its health. A registration from the
            // same instance preserves its checkout failure and its scope.
            var checkoutFailure = previousInstanceId is null
                ? _capabilityFailures.GetValueOrDefault(runnerId)?.GetValueOrDefault(Contract.ReviewCapabilities.CodexCheckoutRead)
                : null;
            ClearCapabilityFailures(runnerId);
            if (checkoutFailure is not null)
                _capabilityFailures[runnerId] = new(StringComparer.Ordinal)
                {
                    [Contract.ReviewCapabilities.CodexCheckoutRead] = checkoutFailure,
                };
        }
        return new RunnerRegistrationResult(
            new Contract.RunnerDto(
                runnerId,
                registration.Name,
                registration.HostId,
                registration.InstanceId,
                registration.RunnerVersion,
                registration.ProtocolVersion,
                "active",
                registration.RegisteredAt,
                registration.LastSeenAt)
            {
                CheckoutReadProbeToken = registration.CheckoutReadProbe?.Token,
            },
            reviewRestartedAt,
            previousInstanceId);
    }

    public bool RecordReviewRestartOutcome(
        string runnerId,
        string instanceId,
        DateTime restartedAt,
        IReadOnlyList<Contract.RunnerAttemptAdoption> adoptions)
    {
        lock (_gate)
        {
            if (!_reviewRestarts.TryGetValue(runnerId, out var restart)
                || !string.Equals(restart.InstanceId, instanceId, StringComparison.Ordinal)
                || restart.RestartedAt != restartedAt)
            {
                return false;
            }

            var lost = adoptions.Count(ReviewRestartOutcomePolicy.IsDefinitiveLoss);
            _reviewRestarts[runnerId] = restart with { ReviewsLost = lost };
            return true;
        }
    }

    public bool RestoreReviewRestartOutcome(
        string runnerId,
        string instanceId,
        DateTime restartedAt,
        int reviewsLost)
    {
        if (reviewsLost < 0) return false;
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var registration)
                || !string.Equals(registration.InstanceId, instanceId, StringComparison.Ordinal))
            {
                return false;
            }
            _reviewRestarts[runnerId] = new ReviewRestartStatus(
                restartedAt.ToUniversalTime(),
                instanceId,
                reviewsLost);
            return true;
        }
    }

    public Contract.RunnerCapabilitySnapshotDto AdvertiseCapabilities(
        string runnerId,
        Contract.CapabilityAdvertisementRequest request)
    {
        if (request.SchemaVersion is not (
            Contract.CapabilityProtocol.LegacySchemaVersion or
            Contract.CapabilityProtocol.CurrentSchemaVersion))
            throw new ArgumentException(
                $"Capability schema {request.SchemaVersion} is unsupported; expected 1 or " +
                $"{Contract.CapabilityProtocol.CurrentSchemaVersion}.");
        if (request.FreshForSeconds is < 30 or > 900)
            throw new ArgumentException("Capability freshness must be between 30 and 900 seconds.");
        if (request.Generation <= 0 || request.Capabilities.Count == 0)
            throw new ArgumentException(
                "Capability generation and at least one capability are required.");

        var advertisedAt = request.AdvertisedAt.ToUniversalTime();
        var now = _time.GetUtcNow().UtcDateTime;
        if (advertisedAt > now.AddMinutes(2))
            throw new ArgumentException("Capability advertisement time is too far in the future.");
        var freshUntil = advertisedAt.AddSeconds(request.FreshForSeconds);
        var capabilities = request.Capabilities
            .Select(capability =>
            {
                var key = capability.Key.Trim().ToLowerInvariant();
                if (key.Length == 0 || string.IsNullOrWhiteSpace(capability.Category))
                    throw new ArgumentException("Capability key and category are required.");
                return new Contract.CapabilityHealthDto(
                    key,
                    capability.Category.Trim().ToLowerInvariant(),
                    capability.Status.Trim().ToLowerInvariant(),
                    Contract.CapabilityHealthStates.Healthy,
                    null,
                    advertisedAt,
                    freshUntil,
                    freshUntil > now,
                    null,
                    null,
                    null,
                    null,
                    0,
                    capability.Version,
                    capability.Identity,
                    capability.Detail,
                    [],
                    [],
                    capability.Signal,
                    capability.ExpiresAt,
                    capability.LimitedUntil,
                    capability.CredentialModifiedAt,
                    capability.EvidenceId,
                    capability.EvidenceExcerpt,
                    capability.SupportedModels,
                    CredentialGeneration: capability.CredentialGeneration,
                    CredentialObservedAt: capability.CredentialObservedAt,
                    HealthOutcome: request.CredentialHealthVersion == 2 ? capability.HealthOutcome : null,
                    ServiceAvailability: request.CredentialHealthVersion == 2 ? capability.ServiceAvailability : null,
                    CredentialHealth: request.CredentialHealthVersion == 2 ? capability.CredentialHealth : null,
                    Since: capability.Since,
                    StatusSessionActive: capability.StatusSessionActive);
            })
            .GroupBy(capability => capability.Key, StringComparer.Ordinal)
            .Select(group => group.Last())
            .OrderBy(capability => capability.Category, StringComparer.Ordinal)
            .ThenBy(capability => capability.Key, StringComparer.Ordinal)
            .ToArray();

        Contract.RunnerCapabilitySnapshotDto result;
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var registration))
                throw new InvalidOperationException(
                    "Register this runner identity before advertising capabilities.");
            if (!string.Equals(registration.InstanceId, request.InstanceId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Capability advertisement instance does not match the registered runner.");
            if (request.CheckoutReadProbeToken is { } probeToken
                && probeToken != registration.CheckoutReadProbe?.Token)
                throw new InvalidOperationException("The checkout-read probe token does not match the current registration.");
            if (_capabilityStates.TryGetValue(runnerId, out var existing)
                && request.Generation < existing.Generation)
            {
                throw new InvalidOperationException(
                    $"Capability generation {request.Generation} is older than {existing.Generation}.");
            }

            if (existing is not null)
            {
                capabilities = capabilities
                    .Select(capability =>
                    {
                        if (!capability.Key.StartsWith("provider-auth:", StringComparison.Ordinal))
                            return capability;
                        var previous = existing.Capabilities.FirstOrDefault(item =>
                            string.Equals(item.Key, capability.Key, StringComparison.Ordinal));
                        if (previous is null) return capability;
                        var history = previous.RecoveryHistory;
                        if (!string.Equals(
                                previous.AdvertisedStatus,
                                capability.AdvertisedStatus,
                                StringComparison.Ordinal))
                        {
                            history = history
                                .Append(new Contract.CapabilityRecoveryEventDto(
                                    advertisedAt,
                                    previous.AdvertisedStatus,
                                    capability.AdvertisedStatus,
                                    $"Provider authentication probe changed from {previous.AdvertisedStatus} to {capability.AdvertisedStatus}."))
                                .TakeLast(20)
                                .ToArray();
                        }
                        var failure = _capabilityFailures
                            .GetValueOrDefault(runnerId)?
                            .GetValueOrDefault(capability.Key);
                        if (failure is not null && IsPositiveProviderAuthRecovery(capability))
                        {
                            history = history
                                .Append(new Contract.CapabilityRecoveryEventDto(
                                    advertisedAt,
                                    failure.HealthState,
                                    Contract.CapabilityHealthStates.Healthy,
                                    "Provider authentication probe confirmed recovery."))
                                .TakeLast(20)
                                .ToArray();
                        }
                        return capability with { RecoveryHistory = history };
                    })
                    .ToArray();
            }

            registration = registration with
            {
                LastSeenAt = now,
                Release = request.Release ?? registration.Release,
            };
            _registrations[runnerId] = registration;
            capabilities = capabilities.Select(capability =>
            {
                if (!capability.Key.StartsWith("model-acceptance:", StringComparison.Ordinal))
                    return capability;
                var rejectedKey = $"{registration.HostId}|{capability.Key}";
                if (!_rejectedModels.TryGetValue(rejectedKey, out var rejection))
                    return capability;
                var sequence = request.Capabilities.LastOrDefault(item => string.Equals(
                    item.Key.Trim().ToLowerInvariant(), capability.Key, StringComparison.Ordinal))?.ProbeSequence;
                var (cleared, acknowledged) = Contract.ModelAcceptanceRecovery.Evaluate(
                    rejection, request.InstanceId, capability.AdvertisedStatus, sequence);
                if (cleared)
                {
                    _rejectedModels.Remove(rejectedKey);
                    return capability;
                }
                _rejectedModels[rejectedKey] = acknowledged;
                return capability with
                {
                    AdvertisedStatus = "unavailable",
                    Detail = "The provider refused this model for the host login.",
                };
            }).ToArray();
            RecordClaimGateTransitionLocked(runnerId, registration.HostId,
                existing?.Telemetry, request.Telemetry);
            _capabilityStates[runnerId] = new CapabilityState(
                request.InstanceId,
                request.Generation,
                capabilities,
                request.Telemetry,
                (existing is not null && existing.InstanceId == request.InstanceId
                    && existing.ModelAcceptanceAdvertised)
                || capabilities.Any(item => item.Key.StartsWith("model-acceptance:", StringComparison.Ordinal)),
                request.CheckoutReadProbeToken);
            // A generic advertisement is not a recovery verdict. Provider auth
            // is the deliberate exception: an explicit successful status probe
            // is stronger evidence than the earlier run failure and clears only
            // that provider's circuit without a daemon restart. Retained
            // last-good and transient probe states do not clear a cooldown.
            ClearRecoveredProviderAuthFailuresLocked(runnerId, capabilities);
            var checkoutRead = Contract.ReviewCapabilities.CodexCheckoutRead;
            if (registration.CheckoutReadProbe is { } challenge
                && request.CheckoutReadProbeToken == challenge.Token
                && _capabilityFailures.TryGetValue(runnerId, out var failures)
                && failures.TryGetValue(checkoutRead, out var failure)
                && failure.Classification == Contract.ReviewCheckoutReadPolicy.FailureClassification
                && challenge.IssuedAt > failure.ReceivedAt
                && capabilities.Any(item => item.Key == checkoutRead && item.AdvertisedStatus == "ready"))
                failures.Remove(checkoutRead);
            if (!HasActiveCapabilityCooldownLocked(runnerId, now))
                ClearCapabilityFailures(runnerId, preserveCheckoutReadDeliveries: true);
            var restart = RecentReviewRestartLocked(runnerId, now);
            result = new Contract.RunnerCapabilitySnapshotDto(
                runnerId,
                registration.Name,
                registration.HostId,
                registration.InstanceId,
                registration.RunnerVersion,
                registration.ProtocolVersion,
                "active",
                registration.RegisteredAt,
                registration.LastSeenAt,
                new Contract.RemoteHostAdmissionDto(
                    registration.HostId,
                    "open",
                    null,
                    null,
                    null,
                    null),
                capabilities,
                request.Telemetry,
                RoleMaxParallelism: registration.RoleMaxParallelism,
                RestartedAt: restart?.RestartedAt,
                ReviewsLost: restart?.ReviewsLost ?? 0,
                Release: registration.Release,
                Containers: request.Telemetry?.Containers);
        }
        CapabilitySnapshotAdvertised?.Invoke(runnerId, advertisedAt);
        return result;
    }

    /// <summary>
    /// Claim gate transitions seen in this process, newest first. The
    /// standalone Task Server keeps the durable copy in its audit log.
    /// </summary>
    public IReadOnlyList<Contract.ClaimGateEventDto> ListClaimGateEvents(int days)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime.AddDays(-Math.Clamp(days, 1, 90));
        lock (_gate)
            return _claimGateEvents.Where(item => item.OccurredAt >= cutoff).Reverse().ToArray();
    }

    private void RecordClaimGateTransitionLocked(
        string runnerId,
        string? hostId,
        Contract.HostTelemetrySnapshotDto? previous,
        Contract.HostTelemetrySnapshotDto? current)
    {
        var before = previous?.ClaimLoadGate;
        if (current?.ClaimLoadGate is not { } gate || gate.State == before?.State
            || (gate.State != "closed" && before?.State != "closed"))
            return;
        var stopped = gate.State == "closed";
        var duration = stopped ? gate.SustainedSeconds
            : before?.Since is { } since ? Math.Max(0, (long)(current.ObservedAt - since).TotalSeconds) : 0;
        _claimGateEvents.Add(new Contract.ClaimGateEventDto(
            ++_claimGateSequence, current.ObservedAt.ToUniversalTime(), runnerId, hostId,
            stopped ? "claim-stopped" : "claim-resumed",
            gate.LoadPerCore, gate.Threshold, duration, gate.ActiveSlots));
        if (_claimGateEvents.Count > 200) _claimGateEvents.RemoveAt(0);
    }

    public void RecordReAdoptedSlots(string runnerId, string instanceId, int activeSlots)
    {
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var registration)
                || !string.Equals(registration.InstanceId, instanceId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Attempt slot telemetry requires the current registered runner instance.");
            }
            _capabilityStates.TryGetValue(runnerId, out var existing);
            var now = _time.GetUtcNow().UtcDateTime;
            _capabilityStates[runnerId] = new CapabilityState(
                instanceId,
                existing?.Generation ?? 0,
                existing?.Capabilities ?? [],
                new Contract.HostTelemetrySnapshotDto(
                    now,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    0,
                    activeSlots,
                    TaskServerConnectionStatus: "connected",
                    TaskServerConnectionObservedAt: now,
                    OneShotClaimRoute: existing?.Telemetry?.OneShotClaimRoute),
                existing?.ModelAcceptanceAdvertised ?? false,
                existing?.CheckoutReadProbeToken);
        }
    }

    /// <summary>
    /// Records one capability failure against this runner and returns the
    /// resulting health verdict. Delivery is idempotent per idempotency key; a
    /// replayed key returns its first verdict without advancing the state
    /// machine, and the same key bound to a different payload is a conflict.
    /// </summary>
    public Contract.CapabilityFailureResponse ReportCapabilityFailure(
        string runnerId,
        Contract.CapabilityFailureRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.CapabilityKey)
            || string.IsNullOrWhiteSpace(request.Classification)
            || string.IsNullOrWhiteSpace(request.Reason)
            || string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            throw new ArgumentException(
                "Capability key, classification, reason, and idempotency key are required.");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var occurredAt = request.OccurredAt.ToUniversalTime();
        if (occurredAt > now.AddMinutes(2))
            throw new ArgumentException("Capability failure time is too far in the future.");

        var capabilityKey = request.CapabilityKey.Trim().ToLowerInvariant();
        var deliveryKey = DiagnosticKey(runnerId, request.IdempotencyKey);
        var payloadHash = HashPayload(request);
        lock (_gate)
        {
            // An unregistered id is still accepted and recorded for compatibility;
            // only a stale instance of a known id is rejected, because that report
            // describes a runner that no longer exists.
            if (_registrations.TryGetValue(runnerId, out var registration)
                && !string.Equals(registration.InstanceId, request.InstanceId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "Capability failure instance does not match the registered runner.");
            }
            if (_capabilityFailureDeliveries.TryGetValue(deliveryKey, out var delivered))
            {
                if (!string.Equals(delivered.PayloadHash, payloadHash, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "Capability failure idempotency key is bound to another payload.");
                return delivered.Response;
            }

            if (!_capabilityFailures.TryGetValue(runnerId, out var failures))
            {
                failures = new Dictionary<string, CapabilityFailureState>(StringComparer.Ordinal);
                _capabilityFailures[runnerId] = failures;
            }
            failures.TryGetValue(capabilityKey, out var previous);
            if (previous is not null && occurredAt < previous.LastFailureAt)
                throw new InvalidOperationException(
                    "Capability failure is older than the current failure state.");

            var wholeHost = WholeHostCapabilities.Contains(capabilityKey);
            var consecutive = (previous?.ConsecutiveFailures ?? 0) + 1;
            var unauthorizedProvider = capabilityKey.StartsWith("provider-auth:", StringComparison.Ordinal)
                && request.Classification is ("ProviderUnauthorized" or nameof(Contract.ExecutionOutcomeKind.ProviderSignInExpired));
            var sandboxUnavailable = capabilityKey == Contract.ReviewCapabilities.CodexCheckoutRead
                && request.Classification == Contract.ReviewCheckoutReadPolicy.FailureClassification;
            var state = sandboxUnavailable || unauthorizedProvider || previous?.HealthState == Contract.CapabilityHealthStates.Draining
                        || wholeHost
                        || consecutive >= CapabilityFailureThreshold
                ? Contract.CapabilityHealthStates.Draining
                : Contract.CapabilityHealthStates.Suspect;
            DateTime? cooldownUntil = unauthorizedProvider || sandboxUnavailable ? DateTime.MaxValue
                : state == Contract.CapabilityHealthStates.Draining
                ? now.AddSeconds(
                    CapabilityBaseCooldownSeconds * (1 << Math.Min(Math.Max(0, consecutive - 2), 4)))
                : null;
            failures[capabilityKey] = new CapabilityFailureState(
                capabilityKey,
                state,
                request.Classification,
                request.Reason,
                previous?.FirstFailureAt ?? occurredAt,
                occurredAt,
                cooldownUntil,
                consecutive,
                wholeHost,
                _time.GetUtcNow().UtcDateTime);

            var response = new Contract.CapabilityFailureResponse(
                "accepted",
                capabilityKey,
                state,
                cooldownUntil,
                wholeHost,
                state == Contract.CapabilityHealthStates.Draining
                    ? PausesWholeExecutor(capabilityKey)
                        ? "Claims for this runner are paused until the cooldown expires or it "
                          + "registers again."
                        : "Only attempts that need this capability are held until the cooldown "
                          + "expires or the runner registers again."
                    : null);
            _capabilityFailureDeliveries[deliveryKey] = new CapabilityFailureDelivery(
                payloadHash, response, now);
            TrimOldest(_capabilityFailureDeliveries, entry => entry.ReceivedAt);
            return response;
        }
    }

    /// <summary>
    /// True while a drained capability holds this runner's claims. The pause is
    /// self-healing but not free: it lifts when the cooldown expires, or when the
    /// runner re-registers with a new instance. AGT-4653: only a capability that
    /// every review attempt needs pauses the whole executor. A drained model or
    /// aspect capability (<see cref="IsAttemptScopedCapability"/>) is removed from
    /// <see cref="AdmittedReviewCapabilities"/> instead, so only attempts that need
    /// it wait and the executor keeps claiming the rest.
    /// </summary>
    public bool TryGetCapabilityPause(string runnerId, out CapabilityPause pause)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            if (_capabilityFailures.TryGetValue(runnerId, out var failures))
            {
                var drained = failures.Values
                    .Where(state => state.CooldownUntil > now && PausesWholeExecutor(state.Key))
                    .OrderByDescending(state => state.CooldownUntil)
                    .FirstOrDefault();
                if (drained is not null)
                {
                    pause = new CapabilityPause(
                        drained.Key,
                        drained.Classification,
                        drained.Reason,
                        drained.CooldownUntil!.Value,
                        drained.WholeHost);
                    return true;
                }
            }
        }
        pause = default!;
        return false;
    }

    internal void ObserveReviewClaim(string runnerId, string instanceId, Contract.ReviewClaimResponse response)
    {
        lock (_gate)
        {
            if (!TryGetReviewExecutor(runnerId, instanceId, out _)) return;
            if (response.Status == "empty")
                _lastEmptyReviewClaims[runnerId] = new(runnerId, instanceId, response.Reason ?? "unspecified",
                    response.AdmissionReason, _time.GetUtcNow().UtcDateTime);
            else if (response.Status == "claimed")
                _lastEmptyReviewClaims.Remove(runnerId);
        }
    }

    internal IReadOnlyList<ReviewClaimEmptyObservation> ReadRecentEmptyReviewClaims(DateTime now)
    {
        lock (_gate)
            return _lastEmptyReviewClaims.Values
                .Where(answer => answer.ObservedAt >= now - ReviewExecutorHeartbeatStaleAfter)
                .OrderByDescending(answer => answer.ObservedAt)
                .ThenBy(answer => answer.ExecutorId, StringComparer.Ordinal)
                .ToArray();
    }

    /// <summary>
    /// AGT-4653: capabilities that only some review attempts need: a model
    /// route (<c>cli-execution:*</c>, <c>provider-auth:*</c>,
    /// <c>model-acceptance:*</c>) or an aspect feature (vision, Codex checkout
    /// reads). A drained one holds only the attempts that need it. Semantic
    /// review stays executor-wide: the runner reports any <c>ToolUnavailable</c>
    /// against it, which can be a missing tool every review needs.
    /// </summary>
    internal static bool IsAttemptScopedCapability(string key)
        => key.StartsWith("cli-execution:", StringComparison.Ordinal)
           || key.StartsWith("provider-auth:", StringComparison.Ordinal)
           || key.StartsWith("model-acceptance:", StringComparison.Ordinal)
           || key is Contract.ReviewCapabilities.CodexCheckoutRead
               or Contract.ReviewCapabilities.VisionReview;

    private static bool PausesWholeExecutor(string key)
        => WholeHostCapabilities.Contains(key) || !IsAttemptScopedCapability(key);

    /// <summary>
    /// Accepts one runner outbox snapshot for diagnosis. Sanity and monotonicity
    /// are enforced as in the Task Server reference; only the latest snapshot per
    /// run is kept, in memory, because the authoritative handoff travels through
    /// the completion and result-handoff routes.
    /// </summary>
    public Contract.RunnerOutboxStatusDto RecordOutboxStatus(
        string runnerId,
        Contract.RunnerOutboxStatusRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.InstanceId))
            throw new ArgumentException("Outbox status instance id is required.");
        if (string.IsNullOrWhiteSpace(request.RunId))
            throw new ArgumentException("Outbox status runId is required.");
        if (request.LastAcknowledgedSequence > request.LastSequence)
            throw new ArgumentException("Outbox acknowledgement cannot exceed its last sequence.");
        if (request.BacklogCount < 0)
            throw new ArgumentException("Outbox backlog cannot be negative.");
        if ((request.BacklogCount == 0) != (request.OldestUnacknowledgedSequence is null))
            throw new ArgumentException(
                "Oldest unacknowledged sequence must be present exactly when backlog is non-zero.");

        var status = new Contract.RunnerOutboxStatusDto(
            runnerId,
            request.InstanceId,
            request.LastSequence,
            request.LastAcknowledgedSequence,
            request.BacklogCount,
            request.OldestUnacknowledgedSequence,
            request.FinalHandoffState,
            request.RunId,
            request.EnvelopeDigest,
            request.ObservedAt.ToUniversalTime());
        var key = DiagnosticKey(runnerId, request.RunId);
        lock (_gate)
        {
            if (_outboxStatuses.TryGetValue(key, out var existing)
                && request.LastSequence < existing.Status.LastSequence)
            {
                throw new InvalidOperationException(
                    $"Outbox status sequence {request.LastSequence} is older than "
                    + $"{existing.Status.LastSequence}.");
            }
            _outboxStatuses[key] = new OutboxStatusEntry(status, _time.GetUtcNow().UtcDateTime);
            TrimOldest(_outboxStatuses, entry => entry.ReceivedAt);
        }
        return status;
    }

    /// <summary>Latest recorded outbox snapshot for one run, for diagnosis.</summary>
    public Contract.RunnerOutboxStatusDto? GetOutboxStatus(string runnerId, string runId)
    {
        lock (_gate)
        {
            return _outboxStatuses.TryGetValue(DiagnosticKey(runnerId, runId), out var entry)
                ? entry.Status
                : null;
        }
    }

    public Contract.RunnerClaimHoldDto? CurrentClaimHold(string runnerId, DateTime now)
    {
        lock (_gate)
        {
            return _registrations.TryGetValue(runnerId, out var registration)
                && _capabilityStates.TryGetValue(runnerId, out var state)
                && state.InstanceId == registration.InstanceId
                && state.Telemetry?.ClaimHold is { } hold && hold.IsFresh(now) ? hold : null;
        }
    }

    /// <summary>
    /// Returns the latest in-memory capability advertisement for every local-v1
    /// runner identity. The standalone Task Server exposes the same wire shape
    /// from its durable store at GET /api/v1/management/remote-hosts.
    /// </summary>
    public IReadOnlyList<Contract.RunnerCapabilitySnapshotDto> ListCapabilitySnapshots()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            return _registrations
                .OrderBy(entry => entry.Value.HostId, StringComparer.Ordinal)
                .ThenBy(entry => entry.Value.Name, StringComparer.Ordinal)
                .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry =>
                {
                    var runnerId = entry.Key;
                    var registration = entry.Value;
                    _capabilityStates.TryGetValue(runnerId, out var state);
                    _capabilityFailures.TryGetValue(runnerId, out var failures);
                    var capabilities = (state?.Capabilities ?? [])
                        .Select(capability =>
                        {
                            var failure = failures?.GetValueOrDefault(capability.Key);
                            return capability with
                            {
                                HealthState = failure?.HealthState
                                              ?? Contract.CapabilityHealthStates.Healthy,
                                Reason = failure?.Reason,
                                IsFresh = capability.FreshUntil > now,
                                FirstFailureAt = failure?.FirstFailureAt,
                                LastFailureAt = failure?.LastFailureAt,
                                CooldownUntil = failure?.CooldownUntil,
                                ConsecutiveFailures = failure?.ConsecutiveFailures ?? 0,
                            };
                        })
                        .ToArray();
                    var automaticDrain = failures?.Values
                        .Where(failure => failure.WholeHost && failure.CooldownUntil > now)
                        .OrderByDescending(failure => failure.CooldownUntil)
                        .FirstOrDefault();
                    var restart = RecentReviewRestartLocked(runnerId, now);
                    return new Contract.RunnerCapabilitySnapshotDto(
                        runnerId,
                        registration.Name,
                        registration.HostId,
                        registration.InstanceId,
                        registration.RunnerVersion,
                        registration.ProtocolVersion,
                        "active",
                        registration.RegisteredAt,
                        registration.LastSeenAt,
                        new Contract.RemoteHostAdmissionDto(
                            registration.HostId,
                            automaticDrain is null ? "open" : "automatic-drain",
                            automaticDrain?.Reason,
                            automaticDrain?.LastFailureAt,
                            null,
                            null),
                        capabilities,
                        state?.Telemetry,
                        RoleMaxParallelism: registration.RoleMaxParallelism,
                        RestartedAt: restart?.RestartedAt,
                        ReviewsLost: restart?.ReviewsLost ?? 0,
                        InstalledClis: Contract.InstalledCliProjection.FromCapabilities(capabilities),
                        Release: registration.Release,
                        Containers: state?.Telemetry?.Containers);
                })
                .ToArray();
        }
    }

    /// <summary>
    /// The host snapshot carrying the freshest review-role cgroup budget, for
    /// readers that want one fleet-wide host view (live status, stranding).
    /// Multiple review identities are combined fail-safe by selecting the
    /// smallest CPU plane; ties prefer the newest observation. The parallelism
    /// advisor reads <see cref="ReviewHostCapacityReadings"/> instead (AGT-4653).
    /// </summary>
    public Contract.HostTelemetrySnapshotDto? LatestReviewHostTelemetry(DateTime nowUtc)
    {
        lock (_gate)
        {
            return _registrations
                .Where(entry => entry.Value.Capabilities.Contains(Contract.ReviewCapabilities.ReviewExecutor))
                .Select(entry => _capabilityStates.GetValueOrDefault(entry.Key)?.Telemetry)
                .Where(telemetry => telemetry?.ReviewPlane is { } budget
                                    && nowUtc.ToUniversalTime() - budget.ObservedAt.ToUniversalTime()
                                    <= ReviewHostTelemetryFreshFor)
                .OrderBy(telemetry => telemetry!.ReviewPlane!.PlaneCpuCores)
                .ThenByDescending(telemetry => telemetry!.ReviewPlane!.ObservedAt)
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// AGT-4653: every registered review executor with its own host snapshot,
    /// so the advisor evaluates each host from its own telemetry instead of one
    /// global number read from the smallest plane. <c>Telemetry</c> is null when
    /// the executor has no review plane budget fresher than three minutes.
    /// <c>MachineKey</c> joins executors that share one kernel (containers on one
    /// VM); <c>GateColocated</c> is true when a gate executor reports from the
    /// same machine, so review raises there keep a reserve for merge checks.
    /// </summary>
    public IReadOnlyList<ReviewHostCapacityReading> ReviewHostCapacityReadings(DateTime nowUtc)
    {
        var now = nowUtc.ToUniversalTime();
        lock (_gate)
        {
            var gateMachines = _registrations
                .Where(entry => entry.Value.Capabilities.Contains(Contract.GateCapabilities.Executor))
                .Select(entry => (RunnerId: entry.Key,
                    Telemetry: _capabilityStates.GetValueOrDefault(entry.Key)?.Telemetry))
                .Where(item => item.Telemetry is { } telemetry
                    && now - telemetry.ObservedAt.ToUniversalTime() <= ReviewHostTelemetryFreshFor)
                .Select(item => MachineKey(item.RunnerId, item.Telemetry))
                .ToHashSet(StringComparer.Ordinal);
            return _registrations
                .Where(entry => entry.Value.Capabilities.Contains(Contract.ReviewCapabilities.ReviewExecutor))
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry =>
                {
                    var telemetry = _capabilityStates.GetValueOrDefault(entry.Key)?.Telemetry;
                    var machine = MachineKey(entry.Key, telemetry);
                    var fresh = telemetry?.ReviewPlane is { } budget
                                && now - budget.ObservedAt.ToUniversalTime() <= ReviewHostTelemetryFreshFor
                        ? telemetry
                        : null;
                    return new ReviewHostCapacityReading(entry.Key, entry.Value.HostId, machine, fresh,
                        gateMachines.Contains(machine));
                })
                .ToArray();
        }
    }

    private static readonly TimeSpan ReviewHostTelemetryFreshFor = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Only a reported placement joins executors: without one each executor is
    /// its own machine, so no share is assumed that the host never reported.
    /// </summary>
    private static string MachineKey(string runnerId, Contract.HostTelemetrySnapshotDto? telemetry)
        => telemetry?.Placement?.KernelId is { Length: > 0 } kernel ? "kernel:" + kernel
            : telemetry?.Placement?.ParentMachineId is { Length: > 0 } parent ? "machine:" + parent
            : "runner:" + runnerId;

    public bool TryGetReviewExecutor(string runnerId, string instanceId, out ReviewExecutor executor)
    {
        if (_registrations.TryGetValue(runnerId, out var registration)
            && string.Equals(registration.InstanceId, instanceId, StringComparison.Ordinal)
            && registration.Capabilities.Contains(Contract.ReviewCapabilities.ReviewExecutor))
        {
            executor = new ReviewExecutor(registration.HostId, registration.Capabilities);
            return true;
        }
        executor = default!;
        return false;
    }

    private static bool IsRepositoryReadKey(string key)
        => key.StartsWith(Contract.ReviewRepositoryAccessPolicy.ReadCapabilityPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Gate executor identity and its admitted capabilities: the registered
    /// role keys plus every fresh, claimable advertised capability.
    /// </summary>
    public Contract.PostMergeHostAvailability PostMergeHosts()
    {
        lock (_gate)
        {
            var fresh = _registrations.Values.Where(item =>
                item.LastSeenAt > _time.GetUtcNow().UtcDateTime.AddMinutes(-3)).ToArray();
            return new(fresh.Any(item => item.Capabilities.Contains(Contract.GateCapabilities.Executor)
                && item.Capabilities.Contains(Contract.GateCapabilities.PostMerge)),
                fresh.Any(item => item.Capabilities.Contains(Contract.CapabilityProtocol.CodingPostMerge)));
        }
    }

    public bool TryGetGateExecutor(string runnerId, string instanceId,
        out string hostId, out IReadOnlySet<string> capabilities)
    {
        lock (_gate)
        {
            hostId = "";
            capabilities = new HashSet<string>(StringComparer.Ordinal);
            if (!_registrations.TryGetValue(runnerId, out var registration)
                || registration.InstanceId != instanceId
                || !registration.Capabilities.Contains(Contract.GateCapabilities.Executor))
                return false;
            var admitted = registration.Capabilities.ToHashSet(StringComparer.Ordinal);
            if (_capabilityStates.TryGetValue(runnerId, out var state) && state.InstanceId == instanceId)
            {
                var now = _time.GetUtcNow().UtcDateTime;
                admitted.UnionWith(state.Capabilities
                    .Where(item => item.FreshUntil > now && Claimable(item.AdvertisedStatus))
                    .Select(item => item.Key));
            }
            _registrations[runnerId] = registration with { LastSeenAt = _time.GetUtcNow().UtcDateTime };
            hostId = registration.HostId;
            capabilities = admitted;
            return true;
        }
    }

    public IReadOnlySet<string> AdmittedReviewCapabilities(string runnerId, string instanceId)
    {
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var registration)
                || registration.InstanceId != instanceId) return new HashSet<string>(StringComparer.Ordinal);
            var now = _time.GetUtcNow().UtcDateTime;
            var admitted = registration.Capabilities.ToHashSet(StringComparer.Ordinal);
            foreach (var hold in CapabilityHoldsLocked(runnerId, registration, now))
                admitted.Remove(hold.Key);
            // AGT-4653: a drained attempt-scoped capability holds only the
            // attempts whose plan needs it; claim selection skips those.
            if (_capabilityFailures.TryGetValue(runnerId, out var drained))
                foreach (var failure in drained.Values.Where(failure =>
                             failure.CooldownUntil > now && IsAttemptScopedCapability(failure.Key)))
                    admitted.Remove(failure.Key);
            admitted.Remove(Contract.ReviewCapabilities.CodexCheckoutRead);
            if (_capabilityStates.TryGetValue(runnerId, out var state) && state.InstanceId == instanceId
                && state.Capabilities.Any(item => item.Key == Contract.ReviewCapabilities.CodexCheckoutRead
                    && item.AdvertisedStatus == "ready" && item.FreshUntil > now)
                && _capabilityFailures.GetValueOrDefault(runnerId)?.ContainsKey(
                    Contract.ReviewCapabilities.CodexCheckoutRead) != true)
                admitted.Add(Contract.ReviewCapabilities.CodexCheckoutRead);
            return admitted;
        }
    }

    /// <summary>
    /// Authority time at which the executor received its current probe challenge.
    /// A legacy ready advertisement admits ordinary claims but cannot order a
    /// probe relative to an earlier failure.
    /// </summary>
    public DateTime? CheckoutReadProbeIssuedAt(string runnerId, string instanceId)
    {
        lock (_gate)
        {
            if (!AdmittedReviewCapabilities(runnerId, instanceId).Contains(Contract.ReviewCapabilities.CodexCheckoutRead))
                return null;
            return _registrations.GetValueOrDefault(runnerId)?.CheckoutReadProbe is { } challenge
                && _capabilityStates.GetValueOrDefault(runnerId)?.CheckoutReadProbeToken == challenge.Token
                ? challenge.IssuedAt
                : null;
        }
    }

    internal string? RenewCheckoutReadProbe(string runnerId, string instanceId)
    {
        lock (_gate)
        {
            if (!TryGetReviewExecutor(runnerId, instanceId, out _)) return null;
            var challenge = new CheckoutReadProbeChallenge(Guid.NewGuid().ToString("N"), _time.GetUtcNow().UtcDateTime);
            _registrations[runnerId] = _registrations[runnerId] with { CheckoutReadProbe = challenge };
            return challenge.Token;
        }
    }

    /// <summary>The keys this review role registered, including keys currently held by a probe.</summary>
    public IReadOnlySet<string> RegisteredReviewCapabilities(string runnerId, string instanceId)
    {
        lock (_gate)
        {
            return _registrations.TryGetValue(runnerId, out var registration)
                && registration.InstanceId == instanceId
                ? registration.Capabilities.ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
        }
    }

    public string? InstanceIdOf(string runnerId)
    {
        lock (_gate)
            return _registrations.TryGetValue(runnerId, out var registration) ? registration.InstanceId : null;
    }

    /// <summary>
    /// AGT-3840: the keys <see cref="AdmittedReviewCapabilities"/> withholds
    /// from this identity, each with its cause and the probe's own detail.
    /// Empty for an unknown identity.
    /// </summary>
    public IReadOnlyList<Contract.HeldCapabilityDto> HeldCapabilities(string runnerId)
    {
        lock (_gate)
        {
            return _registrations.TryGetValue(runnerId, out var registration)
                ? CapabilityHoldsLocked(runnerId, registration, _time.GetUtcNow().UtcDateTime)
                : [];
        }
    }

    /// <summary>
    /// AGT-3840: queue an operator re-probe of one capability. The runner
    /// receives it on its next claim answer and refreshes that probe before
    /// it advertises again. False for an unknown identity.
    /// </summary>
    public ReprobeRequestResult RequestReprobe(string runnerId, string capability)
    {
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var registration)) return ReprobeRequestResult.RunnerNotRegistered;
            if (!registration.Capabilities.Contains(capability)
                && !CapabilityHoldsLocked(runnerId, registration, _time.GetUtcNow().UtcDateTime)
                    .Any(hold => string.Equals(hold.Key, capability, StringComparison.Ordinal)))
                return ReprobeRequestResult.UnknownCapability;
            if (!_reprobeRequests.TryGetValue(runnerId, out var keys))
                _reprobeRequests[runnerId] = keys = new HashSet<string>(StringComparer.Ordinal);
            if (!keys.Contains(capability) && keys.Count >= MaxQueuedReprobesPerRunner)
                return ReprobeRequestResult.QueueFull;
            keys.Add(capability);
            return ReprobeRequestResult.Queued;
        }
    }

    public void ClearReprobeRequests(string runnerId)
    {
        lock (_gate) _reprobeRequests.Remove(runnerId);
    }

    public enum ReprobeRequestResult { Queued, RunnerNotRegistered, UnknownCapability, QueueFull }

    /// <summary>Hands out and forgets the re-probe requests queued for this identity.</summary>
    public IReadOnlyList<string>? TakeReprobeRequests(string runnerId)
    {
        lock (_gate)
        {
            if (!_reprobeRequests.Remove(runnerId, out var keys) || keys.Count == 0) return null;
            return keys.Order(StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>
    /// The one rule set behind claim admission and the Execution Hosts hold
    /// list, so the page cannot show a key as usable that claims refuse.
    /// </summary>
    private IReadOnlyList<Contract.HeldCapabilityDto> CapabilityHoldsLocked(
        string runnerId, Registration registration, DateTime now)
    {
        var holds = new Dictionary<string, Contract.HeldCapabilityDto>(StringComparer.Ordinal);
        // AGT-3207: the AI Operator rerouted this provider away from the host
        // until its login works again, whether or not the host advertised yet.
        if (_routeExclusions is not null)
            foreach (var key in registration.Capabilities.Where(key =>
                         key.StartsWith("provider-auth:", StringComparison.Ordinal)
                         && _routeExclusions.IsExcluded(registration.HostId, runnerId, key["provider-auth:".Length..])))
                holds[key] = new(key, Contract.HeldCapabilityStates.Held, Contract.HeldCapabilityCauses.RouteExcluded,
                    "The AI Operator routed this provider away from the host until its sign-in works again.", null);
        if (!_capabilityStates.TryGetValue(runnerId, out var state)
            || state.InstanceId != registration.InstanceId)
        {
            // AGT-3077: no read proof advertised yet for this instance.
            foreach (var key in registration.Capabilities.Where(IsRepositoryReadKey))
                holds.TryAdd(key, new(key, Contract.HeldCapabilityStates.Indeterminate,
                    Contract.HeldCapabilityCauses.NoReadProof,
                    "This instance has not advertised a read proof yet.", null));
            return holds.Values.OrderBy(hold => hold.Key, StringComparer.Ordinal).ToArray();
        }
        foreach (var capability in state.Capabilities.Where(item =>
                     item.Key.StartsWith("provider-auth:", StringComparison.Ordinal)))
        {
            var outcome = capability.HealthOutcome ?? capability.Signal;
            var hold = capability.FreshUntil <= now
                ? (Contract.HeldCapabilityStates.Indeterminate, Contract.HeldCapabilityCauses.Stale)
                : !Claimable(capability.AdvertisedStatus)
                    ? (Contract.HeldCapabilityStates.Held, Contract.HeldCapabilityCauses.NotReady)
                    : outcome switch
                    {
                        "credential_invalid" => (Contract.HeldCapabilityStates.Held, Contract.HeldCapabilityCauses.CredentialInvalid),
                        "provider_incident" => (Contract.HeldCapabilityStates.Held, Contract.HeldCapabilityCauses.ProviderIncident),
                        "indeterminate" => (Contract.HeldCapabilityStates.Indeterminate, Contract.HeldCapabilityCauses.ProbeIndeterminate),
                        _ => ((string, string)?)null,
                    };
            if (hold is not { } held) continue;
            holds.TryAdd(capability.Key, new(capability.Key, held.Item1, held.Item2,
                HoldDetail(capability, held.Item2), capability.AdvertisedAt));
        }
        // AGT-3077: a registered repository-read key names a configured
        // credential, not a working one. Admit it only while the current
        // advertisement reports a fresh read proof for it.
        foreach (var key in registration.Capabilities.Where(IsRepositoryReadKey))
        {
            var advertised = state.Capabilities.FirstOrDefault(item => item.Key == key);
            if (advertised is null || advertised.FreshUntil <= now || !Claimable(advertised.AdvertisedStatus))
                holds.TryAdd(key, new(key,
                    advertised is null || advertised.FreshUntil <= now
                        ? Contract.HeldCapabilityStates.Indeterminate
                        : Contract.HeldCapabilityStates.Held,
                    Contract.HeldCapabilityCauses.NoReadProof,
                    advertised is null ? "No read proof advertised for this credential." : HoldDetail(advertised, Contract.HeldCapabilityCauses.NoReadProof),
                    advertised?.AdvertisedAt));
        }
        return holds.Values.OrderBy(hold => hold.Key, StringComparer.Ordinal).ToArray();
    }

    private static string HoldDetail(Contract.CapabilityHealthDto capability, string cause)
    {
        var detail = capability.Detail?.Trim() is { Length: > 0 } text ? text : capability.Reason?.Trim();
        if (cause == Contract.HeldCapabilityCauses.Stale)
            return $"Advertisement expired at {capability.FreshUntil:yyyy-MM-dd HH:mm} UTC"
                   + (string.IsNullOrEmpty(detail) ? "." : $"; last probe: {detail}");
        return string.IsNullOrEmpty(detail) ? $"Advertised {capability.AdvertisedStatus}." : detail;
    }

    /// <summary>
    /// Heartbeat staleness budget for <see cref="EvaluateReviewExecutorAvailability"/>.
    /// Generous relative to the daemon's registration/advertisement cadence
    /// (default 30s) so ordinary jitter or a slow tick never reads as "no
    /// executor" - the same 2-minute convention already used to decide whether a
    /// coding runner counts as live for ready-queue starvation
    /// (<see cref="RemoteQueueStarvationPolicy.Evaluate"/>).
    /// </summary>
    internal static readonly TimeSpan ReviewExecutorHeartbeatStaleAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Coarse, immediate answer to "is there a review-role identity this
    /// backend can expect to claim a canonical ReviewAttempt soon". This is
    /// deliberately looser than <see cref="EvaluateCodingAdmission"/>: it does
    /// not require a matching claim instance id, a specific advertised
    /// capability key (the review role advertises a different capability set
    /// than coding, so requiring one of the coding keys would always read as
    /// unavailable), or a capability-advertisement freshness window tighter
    /// than the review daemon's own heartbeat cadence. Registered, heartbeating,
    /// and not paused by a whole-host capability drain is enough to call the
    /// canonical-review-executor wait healthy (AGT-2842).
    /// </summary>
    public ReviewExecutorAvailability EvaluateReviewExecutorAvailability(DateTime? nowUtc = null)
    {
        var now = (nowUtc ?? _time.GetUtcNow().UtcDateTime).ToUniversalTime();
        lock (_gate)
        {
            var reviewRunners = _registrations
                .Where(entry => entry.Value.Capabilities.Contains(Contract.ReviewCapabilities.ReviewExecutor))
                .OrderBy(entry => entry.Value.Name, StringComparer.Ordinal)
                .ToList();
            if (reviewRunners.Count == 0)
                return new ReviewExecutorAvailability(false, false, "no review executor is registered");

            string? blockedDetail = null;
            foreach (var entry in reviewRunners)
            {
                var runnerId = entry.Key;
                var registration = entry.Value;
                var heartbeatAge = now - registration.LastSeenAt;
                if (heartbeatAge > ReviewExecutorHeartbeatStaleAfter)
                {
                    blockedDetail ??=
                        $"{registration.Name} heartbeat is stale ({(int)heartbeatAge.TotalSeconds}s since last contact)";
                    continue;
                }
                var draining = _capabilityFailures.TryGetValue(runnerId, out var failures)
                    ? failures.Values.FirstOrDefault(failure => failure.WholeHost && failure.CooldownUntil > now)
                    : null;
                if (draining is not null)
                {
                    blockedDetail ??= $"{registration.Name} is drained ({draining.Reason})";
                    continue;
                }
                return new ReviewExecutorAvailability(true, true, $"{registration.Name} is registered and active");
            }
            return new ReviewExecutorAvailability(
                true, false, blockedDetail ?? "registered review executor is not currently active");
        }
    }

    /// <summary>
    /// Applies the published capability-admission contract to a legacy coding
    /// claim. The monolith still owns card selection, but it consumes the same
    /// fresh, ready advertisement used by the separated Task Server instead of
    /// maintaining a second scheduler-specific host inventory.
    /// </summary>
    public CodingCapabilityAdmission EvaluateCodingAdmission(
        string runnerId,
        string? instanceId,
        IReadOnlyList<string> requestedCapabilities)
    {
        var required = requestedCapabilities
            .Select(key => key.Trim().ToLowerInvariant())
            .Where(key => key.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var registration)
                || !registration.Capabilities.Contains(Contract.ReviewCapabilities.CodingExecutor))
            {
                return CodingCapabilityAdmission.Blocked(
                    required,
                    "Runner has not registered a coding-executor capability identity.");
            }
            if (string.IsNullOrWhiteSpace(instanceId)
                || !string.Equals(registration.InstanceId, instanceId, StringComparison.Ordinal))
            {
                return CodingCapabilityAdmission.Blocked(
                    required,
                    "Claim capability instance does not match the registered coding runner.");
            }
            if (!_capabilityStates.TryGetValue(runnerId, out var state)
                || !string.Equals(state.InstanceId, instanceId, StringComparison.Ordinal))
            {
                return CodingCapabilityAdmission.Blocked(
                    required,
                    "Runner has no capability advertisement for this coding instance.");
            }

            foreach (var key in required)
            {
                var capability = state.Capabilities.FirstOrDefault(item =>
                    string.Equals(item.Key, key, StringComparison.Ordinal));
                if (capability is null)
                    return CodingCapabilityAdmission.Blocked(
                        required,
                        $"Required capability '{key}' was not advertised.", key);
                if (capability.FreshUntil <= now)
                    return CodingCapabilityAdmission.Blocked(
                        required,
                        $"Required capability '{key}' is stale since {capability.FreshUntil:O}.", key);
                if (key.StartsWith("provider-auth:", StringComparison.Ordinal)
                    && (capability.HealthOutcome ?? capability.Signal) is
                        "credential_invalid" or "provider_incident" or "indeterminate")
                    return CodingCapabilityAdmission.Blocked(required,
                        $"Required capability '{key}' is held for {capability.HealthOutcome ?? capability.Signal}.", key);
                if (!Claimable(capability.AdvertisedStatus))
                    return CodingCapabilityAdmission.Blocked(
                        required,
                        CapabilityMismatchMessage(key, capability), key);
            }

            if (_capabilityFailures.TryGetValue(runnerId, out var failures))
            {
                var draining = failures.Values
                    .Where(failure =>
                        failure.CooldownUntil > now
                        && (failure.WholeHost || required.Contains(failure.Key, StringComparer.Ordinal)))
                    .OrderByDescending(failure => failure.CooldownUntil)
                    .FirstOrDefault();
                if (draining is not null)
                {
                    return CodingCapabilityAdmission.Blocked(
                        required,
                        $"Required capability '{draining.Key}' is draining until {draining.CooldownUntil:O}.",
                        draining.WholeHost ? null : draining.Key);
                }
            }
        }
        return new CodingCapabilityAdmission(true, null, required);
    }

    /// <summary>
    /// Returns the model-admission evidence advertised by the current coding
    /// runner instance. A null model list means discovery was inconclusive and
    /// callers must leave the post-run mismatch guard responsible for safety.
    /// </summary>
    public CliModelCapability? CliModelCapabilityFor(
        string runnerId,
        string? instanceId,
        string cliType)
    {
        var key = Contract.CapabilityProtocol.CliExecution(cliType);
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(instanceId)
                || !_registrations.TryGetValue(runnerId, out var registration)
                || !string.Equals(registration.InstanceId, instanceId, StringComparison.Ordinal)
                || !_capabilityStates.TryGetValue(runnerId, out var state)
                || !string.Equals(state.InstanceId, instanceId, StringComparison.Ordinal))
                return null;

            var capability = state.Capabilities.FirstOrDefault(item =>
                string.Equals(item.Key, key, StringComparison.Ordinal));
            return capability is null
                ? null
                : new CliModelCapability(capability.Version, capability.SupportedModels);
        }
    }

    public bool ProviderReadyForRouting(string runnerId, string? instanceId, string provider)
    {
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var registration)
                || registration.InstanceId != instanceId) return false;
            if (!_capabilityStates.TryGetValue(runnerId, out var state) || !state.ModelAcceptanceAdvertised)
                return true;
            var now = _time.GetUtcNow().UtcDateTime;
            var required = new[] { Contract.CapabilityProtocol.CliExecution(provider),
                Contract.CapabilityProtocol.ProviderAuthentication(provider) };
            foreach (var key in required)
            {
                var capability = state.Capabilities.FirstOrDefault(item => item.Key == key);
                if (capability is null || capability.FreshUntil <= now || !Claimable(capability.AdvertisedStatus)
                    || (capability.HealthOutcome ?? capability.Signal) is "credential_invalid" or "provider_incident" or "indeterminate")
                    return false;
            }
            return !_capabilityFailures.TryGetValue(runnerId, out var failures)
                || !failures.Values.Any(failure => failure.CooldownUntil > now
                    && (failure.WholeHost || required.Contains(failure.Key, StringComparer.Ordinal)));
        }
    }

    public Contract.ModelAcceptanceAdmission ModelAdmission(
        string runnerId, string? instanceId, string cliType, string? model)
    {
        if (!ProviderReadyForRouting(runnerId, instanceId, cliType)) return Contract.ModelAcceptanceAdmission.Unavailable;
        if (string.IsNullOrWhiteSpace(model)) return Contract.ModelAcceptanceAdmission.Accepted;
        var key = Contract.CapabilityProtocol.ModelAcceptance(cliType, model);
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(instanceId)
                || !_registrations.TryGetValue(runnerId, out var registration)
                || !string.Equals(registration.InstanceId, instanceId, StringComparison.Ordinal))
                return Contract.ModelAcceptanceAdmission.Refused;
            if (_capacityModels.TryGetValue($"{registration.HostId}|{key}", out var capacityUntil)
                && capacityUntil > _time.GetUtcNow().UtcDateTime)
                return Contract.ModelAcceptanceAdmission.Unavailable;
            if (_capabilityFailures.TryGetValue(runnerId, out var failures)
                && failures.TryGetValue(key, out var failure)
                && failure.CooldownUntil > _time.GetUtcNow().UtcDateTime)
                return Contract.ModelAcceptanceAdmission.Unavailable;
            _capabilityStates.TryGetValue(runnerId, out var state);
            var capabilities = state?.InstanceId == instanceId ? state.Capabilities : [];
            var now = _time.GetUtcNow().UtcDateTime;
            var gatedClaude = cliType == CliTypes.Claude
                && Contract.ClaudeCliRelease.MinimumVersionForModel(model) is not null;
            if (gatedClaude)
            {
                var cli = capabilities.FirstOrDefault(item => item.Key == Contract.CapabilityProtocol.CliExecution(cliType));
                if (cli is null || cli.FreshUntil <= now || !Claimable(cli.AdvertisedStatus)
                    || !Contract.ClaudeCliRelease.Offers(model, cli.Version))
                    return Contract.ModelAcceptanceAdmission.Unavailable;
            }
            var entry = capabilities.FirstOrDefault(item => item.Key == key);
            return Contract.ModelAcceptanceAdmissionPolicy.Evaluate(model,
                gatedClaude || state is not null && state.InstanceId == instanceId && state.ModelAcceptanceAdvertised,
                entry?.AdvertisedStatus, entry?.FreshUntil,
                _rejectedModels.ContainsKey($"{registration.HostId}|{key}"),
                registration.InstanceStartedAt ?? registration.RegisteredAt,
                now);
        }
    }

    /// <summary>Primary-route compatibility check; fallback callers require <see cref="ModelAdmission"/> to be Accepted.</summary>
    public bool AcceptsModel(string runnerId, string? instanceId, string cliType, string? model)
        => ModelAdmission(runnerId, instanceId, cliType, model)
            is Contract.ModelAcceptanceAdmission.Accepted or Contract.ModelAcceptanceAdmission.Legacy;

    public string ModelAcceptanceStatus(string runnerId, string? instanceId, string cliType, string model)
    {
        var key = Contract.CapabilityProtocol.ModelAcceptance(cliType, model);
        lock (_gate)
        {
            if (_capacityModels.TryGetValue($"{HostIdOf(runnerId)}|{key}", out var capacityUntil)
                && capacityUntil > _time.GetUtcNow().UtcDateTime)
                return "unavailable";
            if (_rejectedModels.ContainsKey($"{HostIdOf(runnerId)}|{key}")) return "unavailable";
            if (string.IsNullOrWhiteSpace(instanceId)
                || !_registrations.TryGetValue(runnerId, out var registration)
                || !string.Equals(registration.InstanceId, instanceId, StringComparison.Ordinal)
                || !_capabilityStates.TryGetValue(runnerId, out var state)
                || !string.Equals(state.InstanceId, instanceId, StringComparison.Ordinal))
                return "unknown";
            var capability = state.Capabilities.FirstOrDefault(item =>
                string.Equals(item.Key, key, StringComparison.Ordinal)
                && item.FreshUntil > _time.GetUtcNow().UtcDateTime);
            return capability?.AdvertisedStatus ?? "unknown";
        }
    }

    public string? CurrentInstanceId(string runnerId)
    {
        lock (_gate)
            return _registrations.TryGetValue(runnerId, out var registration)
                ? registration.InstanceId : null;
    }

    /// <summary>The host a registered runner identity reported, or null for an unregistered runner.</summary>
    public string? HostIdOf(string runnerId)
    {
        lock (_gate)
            return _registrations.TryGetValue(runnerId, out var registration)
                ? registration.HostId : null;
    }

    /// <summary>True when at least one registered runner identity runs on <paramref name="hostId"/>.</summary>
    public bool HasHost(string hostId)
    {
        lock (_gate)
            return _registrations.Values.Any(registration =>
                string.Equals(registration.HostId, hostId, StringComparison.Ordinal));
    }

    private readonly Dictionary<string, Contract.ModelRejectionAcknowledgement> _rejectedModels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _capacityModels = new(StringComparer.Ordinal);

    public void MarkModelCapacity(string runnerId, string cliType, string model, DateTime? retryAt = null)
    {
        var key = Contract.CapabilityProtocol.ModelAcceptance(cliType, model);
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var registration)) return;
            var now = _time.GetUtcNow().UtcDateTime;
            var until = retryAt is { } hint && hint > now ? hint : now.AddMinutes(15);
            _capacityModels[$"{registration.HostId}|{key}"] = until;
        }
    }

    public bool HasModelCapacity(string runnerId, string cliType, string model)
    {
        var key = Contract.CapabilityProtocol.ModelAcceptance(cliType, model);
        lock (_gate)
        {
            if (_capacityModels.TryGetValue($"{HostIdOf(runnerId)}|{key}", out var until))
                return until > _time.GetUtcNow().UtcDateTime;
            if (!_capabilityStates.TryGetValue(runnerId, out var state)) return false;
            return state.Capabilities.Any(capability => capability.Key == key
                && capability.FreshUntil > _time.GetUtcNow().UtcDateTime
                && capability.AdvertisedStatus == "unavailable"
                && capability.Detail?.Contains("at capacity until", StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    public bool TakeExpiredModelCapacity(string runnerId, string cliType, string model)
    {
        var key = $"{HostIdOf(runnerId)}|{Contract.CapabilityProtocol.ModelAcceptance(cliType, model)}";
        lock (_gate)
        {
            if (!_capacityModels.TryGetValue(key, out var until)
                || until > _time.GetUtcNow().UtcDateTime) return false;
            _capacityModels.Remove(key);
            return true;
        }
    }

    public void MarkModelRejected(string runnerId, string cliType, string model)
    {
        var key = Contract.CapabilityProtocol.ModelAcceptance(cliType, model);
        lock (_gate)
        {
            _rejectedModels[$"{HostIdOf(runnerId)}|{key}"] = Contract.ModelRejectionAcknowledgement.None;
            if (!_capabilityStates.TryGetValue(runnerId, out var state)) return;
            _capabilityStates[runnerId] = state with
            {
                Capabilities = state.Capabilities.Select(item => item.Key == key
                    ? item with
                    {
                        AdvertisedStatus = "unavailable",
                        Detail = "The provider refused this model for the host login.",
                    }
                    : item).ToArray(),
            };
        }
    }

    /// <summary>
    /// Test seam: backdates this runner's recorded capability failures so the
    /// cooldown-expiry path can be exercised without waiting out the real
    /// two-minute backoff. Never called in production.
    /// </summary>
    internal void AgeCapabilityFailuresForTests(string runnerId, TimeSpan age)
    {
        lock (_gate)
        {
            if (!_capabilityFailures.TryGetValue(runnerId, out var failures)) return;
            foreach (var key in failures.Keys.ToList())
            {
                var state = failures[key];
                failures[key] = state with
                {
                    LastFailureAt = state.LastFailureAt - age,
                    CooldownUntil = state.CooldownUntil - age,
                };
            }
        }
    }

    /// <summary>Caller must hold <see cref="_gate"/>.</summary>
    private bool HasActiveCapabilityCooldownLocked(string runnerId, DateTime now)
        => _capabilityFailures.TryGetValue(runnerId, out var failures)
           && failures.Values.Any(state => state.CooldownUntil > now);

    public bool IsProviderUnauthorized(string runnerId, string provider)
    {
        var key = Contract.CapabilityProtocol.ProviderAuthentication(provider);
        lock (_gate)
        {
            if (!_registrations.TryGetValue(runnerId, out var runner)) return false;
            return _registrations.Any(entry => entry.Value.HostId == runner.HostId
                && _capabilityFailures.TryGetValue(entry.Key, out var failures)
                && failures.TryGetValue(key, out var state)
                && state.Classification is ("ProviderUnauthorized" or nameof(Contract.ExecutionOutcomeKind.ProviderSignInExpired))
                && state.CooldownUntil > _time.GetUtcNow().UtcDateTime)
                || _registrations.Any(entry => entry.Value.HostId == runner.HostId
                    && _capabilityStates.TryGetValue(entry.Key, out var snapshot)
                    && snapshot.Capabilities.Any(capability => capability.Key == key
                        && capability.FreshUntil > _time.GetUtcNow().UtcDateTime
                        && (capability.HealthOutcome == "credential_invalid"
                            || capability.Signal == "signed-out")));
        }
    }

    /// <summary>Caller must hold <see cref="_gate"/>.</summary>
    private ReviewRestartStatus? RecentReviewRestartLocked(string runnerId, DateTime now)
        => _reviewRestarts.TryGetValue(runnerId, out var restart)
           && restart.RestartedAt >= now.AddHours(-24)
            ? restart
            : null;

    /// <summary>Caller must hold <see cref="_gate"/>.</summary>
    private void ClearRecoveredProviderAuthFailuresLocked(
        string runnerId,
        IReadOnlyList<Contract.CapabilityHealthDto> capabilities)
    {
        if (!_capabilityFailures.TryGetValue(runnerId, out var failures)) return;
        foreach (var capability in capabilities.Where(IsPositiveProviderAuthRecovery))
            failures.Remove(capability.Key);
        if (failures.Count == 0) _capabilityFailures.Remove(runnerId);
    }

    private static bool IsPositiveProviderAuthRecovery(Contract.CapabilityHealthDto capability)
        => capability.Key.StartsWith("provider-auth:", StringComparison.Ordinal)
           && Claimable(capability.AdvertisedStatus)
           && capability.Signal is "ok" or "credentials-expiring";

    private static bool Claimable(string status)
        => string.Equals(status, "ready", StringComparison.Ordinal)
           || string.Equals(status, "degraded", StringComparison.Ordinal);

    private static string CapabilityMismatchMessage(
        string key,
        Contract.CapabilityHealthDto capability)
    {
        if (!string.Equals(capability.AdvertisedStatus, "limited", StringComparison.Ordinal))
            return $"Required capability '{key}' is advertised as {capability.AdvertisedStatus}.";
        var until = capability.LimitedUntil is { } reset
            ? $" until {reset.ToUniversalTime():HH:mm} UTC"
            : string.Empty;
        var evidence = string.IsNullOrWhiteSpace(capability.EvidenceId)
            ? string.Empty
            : $" (evidence: run {capability.EvidenceId}, '{capability.EvidenceExcerpt ?? "no excerpt"}')";
        return $"Required capability '{key}' is limited{until}{evidence}.";
    }

    /// <summary>Caller must hold <see cref="_gate"/>.</summary>
    private void ClearCapabilityFailures(string runnerId, bool preserveCheckoutReadDeliveries = false)
    {
        _capabilityFailures.Remove(runnerId);
        var prefix = DiagnosticKey(runnerId, string.Empty);
        foreach (var key in _capabilityFailureDeliveries
                     .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal)
                         && !(preserveCheckoutReadDeliveries
                             && entry.Value.Response.CapabilityKey == Contract.ReviewCapabilities.CodexCheckoutRead
                             && entry.Value.Response.CooldownUntil == DateTime.MaxValue))
                     .Select(entry => entry.Key)
                     .ToList())
        {
            _capabilityFailureDeliveries.Remove(key);
        }
    }

    private static void TrimOldest<TValue>(
        Dictionary<string, TValue> entries,
        Func<TValue, DateTime> receivedAt)
    {
        if (entries.Count <= DiagnosticRetention) return;
        foreach (var key in entries
                     .OrderBy(entry => receivedAt(entry.Value))
                     .Take(entries.Count - DiagnosticRetention)
                     .Select(entry => entry.Key)
                     .ToList())
        {
            entries.Remove(key);
        }
    }

    /// <summary>
    /// Composite diagnostic key. The unit separator cannot occur in a runner id,
    /// idempotency key, or run id, so keys never collide across runners.
    /// </summary>
    private static string DiagnosticKey(string runnerId, string suffix)
        => $"{runnerId}{suffix}";

    private static string HashPayload(Contract.CapabilityFailureRequest request)
        => Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(request, PayloadJson)))
            .ToLowerInvariant();

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    private sealed record Registration(
        string Name,
        string HostId,
        string InstanceId,
        string RunnerVersion,
        int ProtocolVersion,
        IReadOnlySet<string> Capabilities,
        int RoleMaxParallelism,
        DateTime RegisteredAt,
        DateTime LastSeenAt,
        Contract.RunnerReleaseIdentityDto? Release = null,
        int? RunTimeoutSeconds = null,
        DateTime? InstanceStartedAt = null,
        CheckoutReadProbeChallenge? CheckoutReadProbe = null);

    private sealed record CheckoutReadProbeChallenge(string Token, DateTime IssuedAt);

    private sealed record CapabilityState(
        string InstanceId,
        long Generation,
        IReadOnlyList<Contract.CapabilityHealthDto> Capabilities,
        Contract.HostTelemetrySnapshotDto? Telemetry,
        bool ModelAcceptanceAdvertised,
        string? CheckoutReadProbeToken);

    private sealed record ReviewRestartStatus(
        DateTime RestartedAt,
        string InstanceId,
        int ReviewsLost);

    private sealed record CapabilityFailureState(
        string Key,
        string HealthState,
        string Classification,
        string Reason,
        DateTime FirstFailureAt,
        DateTime LastFailureAt,
        DateTime? CooldownUntil,
        int ConsecutiveFailures,
        bool WholeHost,
        DateTime ReceivedAt);

    private sealed record CapabilityFailureDelivery(
        string PayloadHash,
        Contract.CapabilityFailureResponse Response,
        DateTime ReceivedAt);

    private sealed record OutboxStatusEntry(
        Contract.RunnerOutboxStatusDto Status,
        DateTime ReceivedAt);

    public sealed record ReviewHostCapacityReading(
        string RunnerId,
        string HostId,
        string MachineKey,
        Contract.HostTelemetrySnapshotDto? Telemetry,
        bool GateColocated);

    public sealed record CapabilityPause(
        string CapabilityKey,
        string Classification,
        string Reason,
        DateTime CooldownUntil,
        bool WholeHost);

    public sealed record RunnerRegistrationResult(
        Contract.RunnerDto Runner,
        DateTime? ReviewRestartedAt,
        string? PreviousInstanceId);

    public sealed record CodingCapabilityAdmission(
        bool Eligible,
        string? Message,
        IReadOnlyList<string> Required,
        // AGT-3840: the key that blocked admission, so a pickup hold can open it.
        string? Capability = null)
    {
        public static CodingCapabilityAdmission Blocked(
            IReadOnlyList<string> required,
            string message,
            string? capability = null)
            => new(false, message, required, capability);
    }

    public sealed record CliModelCapability(
        string? InstalledVersion,
        IReadOnlyList<string>? SupportedModels);

    public sealed record ReviewExecutor(string HostId, IReadOnlySet<string> Capabilities);

    /// <summary>
    /// Result of <see cref="EvaluateReviewExecutorAvailability"/>.
    /// <see cref="AnyRegistered"/> is true the moment any review-role identity
    /// has ever registered, regardless of its current health; <see cref="Available"/>
    /// additionally requires a fresh heartbeat and no active whole-host drain.
    /// <see cref="Detail"/> is a human-readable sentence naming the specific
    /// runner and state, meant for the operator-facing queue reason rather than
    /// machine matching.
    /// </summary>
    public sealed record ReviewExecutorAvailability(bool AnyRegistered, bool Available, string Detail);
}
