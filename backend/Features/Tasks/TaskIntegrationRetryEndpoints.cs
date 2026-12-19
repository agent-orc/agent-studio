using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>
/// Operator action for a delivery whose integration failed on the gate
/// environment, inconclusive merge-gate evidence, a server checkout that now
/// exists, or a refused concept Dossier placement. It replays the integration
/// of the unchanged delivery SHA and reuses the review that already passed.
/// </summary>
public static class TaskIntegrationRetryEndpoints
{
    public static void MapTaskIntegrationRetryEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/{jobId}/integration/retry", async (
            string jobId,
            string? project,
            string? watchPath,
            HttpContext context,
            TaskScannerService scanner,
            ProjectRegistry projects,
            GateEnvironmentRetryService retries,
            TaskTransitionService transitions,
            IHostApplicationLifetime lifetime) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var job = scanner.FindJob(jobId, watchPath);
            if (job is null) return Results.NotFound(new { error = "Task not found." });

            // Eligibility - lane, delivery, failure code, passed review, and an
            // acceptance integration already in flight - belongs to
            // GateEnvironmentRetryPolicy alone, so the button and the automatic
            // ladder can never disagree about the same card. The refusal carries
            // the policy's reason slug next to its operator-facing sentence.
            var result = await retries.QueueOperatorRetryAsync(
                job, TaskCrudEndpoints.OperatorActor(context), transitions, lifetime.ApplicationStopping);
            return result.Status switch
            {
                GateEnvironmentRetryStatus.Queued => Results.Accepted(value: new
                {
                    status = "queued",
                    replayId = result.ReplayId,
                    outcome = (string?)null,
                    movedTo = (string?)null,
                    reason = result.Reason,
                    rung = result.Rung,
                    deliverySha = result.DeliverySha,
                    integrationBranch = result.IntegrationBranch,
                    reviewReused = true,
                    latestAttempt = result.LatestAttempt,
                    admissionReceipt = result.AdmissionReceipt,
                    replayState = result.ReplayState,
                }),
                GateEnvironmentRetryStatus.AlreadyRunning => Results.Conflict(new
                {
                    error = result.Reason,
                    status = "already-running",
                    code = result.Code,
                    comparedDeliverySha = result.ComparedDeliverySha,
                    latestAttempt = result.LatestAttempt,
                    admissionReceipt = result.AdmissionReceipt,
                    replayState = result.ReplayState,
                }),
                GateEnvironmentRetryStatus.NoPassedReview => Results.Conflict(new
                {
                    error = result.Reason,
                    status = "no-passed-review",
                    code = result.Code,
                    deliverySha = result.DeliverySha,
                    comparedDeliverySha = result.ComparedDeliverySha,
                    latestAttempt = result.LatestAttempt,
                    admissionReceipt = result.AdmissionReceipt,
                    replayState = result.ReplayState,
                }),
                _ => Results.Conflict(new
                {
                    error = result.Reason,
                    status = "not-applicable",
                    code = result.Code,
                    state = job.State,
                    repairTaskKey = result.RepairTaskKey,
                    repairTaskState = result.RepairTaskState,
                    comparedDeliverySha = result.ComparedDeliverySha,
                    latestAttempt = result.LatestAttempt,
                    admissionReceipt = result.AdmissionReceipt,
                    replayState = result.ReplayState,
                }),
            };
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
    }
}
