using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.BatchGate;

namespace AgentStudio.Gates;

public sealed partial class BatchGatePilotService
{
    private const int PublicationRecoveryAttempts = 3;

    private Func<BatchGateSubject, bool> SettledMembers(IBatchGateStateRecords? records = null, TaskIndexPublication? publication = null)
    {
        records ??= _store;
        var integrated = records.ListAllPending().Where(item =>
                records.ReadPendingOutcome(item.ReviewAttemptId) is "published" or "already-integrated" or "per-task-gate" or "strategy-handoff-integrated" or "member-already-settled")
            .Select(item => (item.Subject.TaskKey, item.Subject.RunAttempt)).ToHashSet();
        var cache = new Dictionary<(string, string), bool>();
        return member =>
        {
            var key = (member.TaskKey, member.RunAttempt);
            if (cache.TryGetValue(key, out var settled)) return settled;
            var task = publication is null ? _scanner.FindJob(member.TaskKey)
                : _scanner.FindJobInPublication(publication, member.TaskKey);
            var ownership = task is null ? null : BatchGateOwnershipStore.Read(task.FolderPath);
            settled = task?.State is TaskStates.Completed or TaskStates.Archive
                || integrated.Contains(key)
                || task?.State == TaskStates.HumanReview
                    && ownership?.Subject.RunAttempt == member.RunAttempt && ownership.FallbackIntegrated;
            cache[key] = settled;
            return settled;
        };
    }

    // Runs before ownership repair and formation on the first startup tick and
    // remains idempotent when cards finish while the host stays up.
    private void SettleCompletedPending()
    {
        var settled = SettledMembers();
        foreach (var pending in _store.ListPending().Where(item => settled(item.Subject)))
        {
            _store.ResolvePending(pending.ReviewAttemptId, "member-already-settled");
            _store.ClearQueueWait(pending.ReviewAttemptId);
            // A settled generation keeps its receipt for Human Review and
            // Completed acceptance. Removing queue work does not supersede it.
        }
    }

    private void SettlePublicationRecovery(BatchGateManifest manifest, int attempts, string reason)
    {
        BatchPublicationRecovery? settlement;
        try
        {
            settlement = _store.RecordPublicationRecovery(manifest.BatchId,
                new(attempts, reason, _time.GetUtcNow(), true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex,
                "batch-gate-publication-recovery-settlement-write-failed batch={BatchId} project={Project} reason={Reason}",
                manifest.BatchId, manifest.Scope.Project, reason);
            return;
        }
        if (settlement is null) return;
        _logger.Log(reason.StartsWith("terminal-", StringComparison.Ordinal) ? LogLevel.Information : LogLevel.Error,
            "batch-gate-publication-recovery-settled batch={BatchId} project={Project} reason={Reason} attempts={Attempts}",
            manifest.BatchId, manifest.Scope.Project, reason, settlement.Attempts);
    }
}
