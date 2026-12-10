using AgentStudio.Pipeline;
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
            CancellationToken ct) =>
        {
            watchPath = ResolveWatchPath(projects, project, watchPath);
            var job = scanner.FindJob(jobId, watchPath);
            if (job is null) return Results.NotFound(new { error = "Task not found." });

            // Eligibility - lane, delivery, failure code, passed review, and an
            // acceptance integration already in flight - belongs to
            // GateEnvironmentRetryPolicy alone, so the button and the automatic
            // ladder can never disagree about the same card. The refusal carries
            // the policy's reason slug next to its operator-facing sentence.
            var result = await retries.RetryNowAsync(job, ct, TaskCrudEndpoints.OperatorActor(context));
            // AGT-3964: a concept replay whose Dossier placement or concept
            // review parked it did not integrate, whatever the merge said.
            var integrated = result.Integrated;
            // AGT-3810: an Escalated card was parked only because its passed
            // delivery could not integrate. Once the replay landed it, the
            // card returns to Human Review for the owner's acceptance instead
            // of waiting on a decision the integration already answered.
            var movedTo = result.MovedTo;
            if (movedTo is null && integrated && job.State == TaskStates.Escalated
                && result.Code != RuntimeAssetPublicationPolicy.CatalogWaiting)
            {
                var moved = await transitions.MoveAsync(job.Id, TaskStates.HumanReview, job.WatchPath, ct,
                    cause: TaskCrudEndpoints.OperatorActor(context),
                    reason: "Retry integration merged the reviewed delivery; the card returns to Human Review.",
                    expectedSourceState: TaskStates.Escalated,
                    transitionCause: LaneChangeCauses.OperatorMove,
                    transitionDetail: "integration-retry");
                if (moved.Status == MoveJobStatus.Success) movedTo = TaskStates.HumanReview;
            }
            return result.Status switch
            {
                GateEnvironmentRetryStatus.Replayed or GateEnvironmentRetryStatus.Queued => Results.Ok(new
                {
                    status = result.Status == GateEnvironmentRetryStatus.Queued ? "queued"
                        : integrated ? "integrated" : "failed",
                    movedTo,
                    reason = result.Reason,
                    outcome = result.Outcome?.ToString(),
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
