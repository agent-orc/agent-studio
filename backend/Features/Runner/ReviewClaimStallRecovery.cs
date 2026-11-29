using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>Scopes a checkout-read failure to its capability when it stalls review claims.</summary>
public sealed class ReviewClaimStallRecovery(
    AttemptAuthorityService authority,
    V1ReviewExecutorRegistry executors,
    TaskScannerService scanner,
    TimelineLog timeline,
    OrchestratorLog operations,
    ILogger<ReviewClaimStallRecovery> logger)
{
    private readonly List<RecoveryReceipt> _receipts = [];

    // Called by the hosted watchdog tick. Queue status reads only observe the stall.
    internal void Repair(AutoReviewQueueSnapshot queue)
    {
        // The queue snapshot displays claim priority. Address the recovery
        // receipt to the card that has waited the longest.
        if (queue.ReviewClaimStagnant && queue.LastEmptyReviewClaims.Any(answer =>
                answer.AdmissionReason == Contract.ReviewCapabilities.CodexCheckoutRead)
            && authority.ListPendingReviewAttempts().OrderBy(attempt => attempt.CreatedAt)
                .ThenBy(attempt => attempt.AttemptId, StringComparer.Ordinal).FirstOrDefault() is { } oldest)
        {
            var resumed = queue.LastEmptyReviewClaims.Where(executors.ScopeReviewCheckoutPause)
                .Select(answer => answer.ExecutorId).Order(StringComparer.Ordinal).ToArray();
            if (resumed.Length > 0)
            {
                var summary = $"Lifted the review claim pause on {string.Join(", ", resumed)} after "
                    + $"the queue passed {queue.StagnantThresholdMinutes} minutes without a claim. "
                    + "Codex checkout reads remain blocked on those executors.";
                _receipts.Add(new(oldest.TaskKey, oldest.AttemptId, queue.ObservedAt, summary));
                logger.LogInformation(
                    "review-claim-pause-scoped task={TaskKey} attempt={AttemptId} executors={Executors}",
                    oldest.TaskKey, oldest.AttemptId, string.Join(",", resumed));
            }
        }

        _receipts.RemoveAll(Publish);
    }

    private bool Publish(RecoveryReceipt receipt)
    {
        var task = V1ReviewPlaneEndpoints.FindTask(scanner, receipt.TaskKey);
        if (task is null) return false;
        if (!receipt.CardWritten && Directory.Exists(task.FolderPath))
            receipt.CardWritten = timeline.Append(task.FolderPath, new TimelineEvent
            {
                Ts = receipt.At,
                Kind = TimelineEventKinds.ReviewClaimPauseScoped,
                Actor = TimelineActors.System,
                Summary = receipt.Summary,
                RunId = receipt.AttemptId,
            });
        if (!receipt.OperationsWritten)
            receipt.OperationsWritten = operations.Append(task.WatchPath, new OrchestratorLogEntry
            {
                Ts = receipt.At,
                Kind = OrchestratorLogKinds.Action,
                Topic = OrchestratorLogTopics.Recovery,
                JobId = task.Id,
                Summary = receipt.Summary,
            });
        return receipt.CardWritten && receipt.OperationsWritten;
    }

    private sealed record RecoveryReceipt(string TaskKey, string AttemptId, DateTime At, string Summary)
    {
        public bool CardWritten { get; set; }
        public bool OperationsWritten { get; set; }
    }
}
