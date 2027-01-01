using Microsoft.AspNetCore.Http;
using static AgentStudio.Review.V1ReviewPlaneEndpoints;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>
/// POST and PUT /api/v1/runners/{runnerId}/capabilities: accepts the minutely capability
/// advertisement and answers with the effective capability snapshot.
/// </summary>
internal sealed class ReportRunnerCapabilitiesHandler(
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
    AgentStudio.Cli.CombinedOneShotJobs oneShotJobs)
{
    public async Task<IResult> HandleAsync(
        HttpContext context,
        string runnerId,
        Contract.CapabilityAdvertisementRequest request,
        CancellationToken ct)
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
    }
}
