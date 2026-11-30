using System.Text.Json;
using AgentStudio.Persistence;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>Scopes a checkout-read failure to its capability when it stalls review claims.</summary>
public sealed class ReviewClaimStallRecovery(
    AttemptAuthorityService authority,
    V1ReviewExecutorRegistry executors,
    TaskScannerService scanner,
    TimelineLog timeline,
    OrchestratorLog operations,
    IConfiguration configuration,
    IAtomicJsonFileWriter writer,
    ILogger<ReviewClaimStallRecovery> logger)
{
    internal const string ReceiptIdKey = "receiptId";
    internal const string ExecutorsKey = "executorIds";
    private readonly object _gate = new();
    private readonly string _directory = Path.Combine(
        configuration["TaskRepository"] is { Length: > 0 } root && !string.IsNullOrWhiteSpace(root)
            ? root : Contract.LocalStateRoot.Combine("agent-studio"),
        ".metadata", "review-claim-recovery");
    private string? _unconfirmedPath;

    // Called by the hosted watchdog tick. Queue status reads only observe the stall.
    internal void Repair(AutoReviewQueueSnapshot queue)
    {
        lock (_gate)
        {
            ReplayPending();
            TryRepairPause(queue);
        }
    }

    private void TryRepairPause(AutoReviewQueueSnapshot queue)
    {
        // The queue snapshot displays claim priority. Address the recovery
        // receipt to the card that has waited the longest.
        if (!queue.ReviewClaimStagnant || !queue.LastEmptyReviewClaims.Any(answer =>
                answer.AdmissionReason == Contract.ReviewCapabilities.CodexCheckoutRead)
            || authority.ListPendingReviewAttempts().OrderBy(attempt => attempt.CreatedAt)
                .ThenBy(attempt => attempt.AttemptId, StringComparer.Ordinal).FirstOrDefault() is not { } oldest)
            return;

        var task = V1ReviewPlaneEndpoints.FindTask(scanner, oldest.TaskKey);
        RecoveryReceipt? receipt = null;
        executors.ScopeReviewCheckoutPauses(queue.LastEmptyReviewClaims, resumed =>
        {
            var ids = string.Join(", ", resumed.Order(StringComparer.Ordinal));
            var summary = $"Lifted the review claim pause on {ids} after "
                + $"the queue passed {queue.StagnantThresholdMinutes} minutes without a claim. "
                + "Codex checkout reads remain blocked on those executors.";
            receipt = new(Guid.NewGuid().ToString("N"), oldest.TaskKey, oldest.AttemptId,
                task?.WatchPath, task?.Id, queue.ObservedAt, summary, resumed.Order(StringComparer.Ordinal).ToArray());
            Persist(receipt);
        });
        if (receipt is null) return;

        logger.LogInformation("review-claim-pause-scoped task={TaskKey} attempt={AttemptId} summary={Summary}",
            receipt.TaskKey, receipt.AttemptId, receipt.Summary);
        Publish(PathFor(receipt.Id), receipt, task);
    }

    private void Persist(RecoveryReceipt receipt)
    {
        var path = PathFor(receipt.Id);
        Directory.CreateDirectory(_directory);
        AtomicJsonFileWriter.FlushDirectory(_directory);
        try
        {
            // Journal the action under the executor lock before exposing the
            // scoped pause. A process exit also clears the old in-memory pause.
            writer.WriteJson(path, receipt, JsonSerializerOptions.Web);
        }
        catch (DirectoryDurabilityException)
        {
            // A visible but unconfirmed rename must not be replayed in this
            // process: the registry kept its pause and will retry the repair.
            _unconfirmedPath = path;
            throw;
        }
    }

    private void ReplayPending()
    {
        if (_unconfirmedPath is { } unconfirmed)
        {
            File.Delete(unconfirmed);
            AtomicJsonFileWriter.FlushDirectory(unconfirmed);
            _unconfirmedPath = null;
        }
        if (!Directory.Exists(_directory)) return;
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            try
            {
                var receipt = JsonSerializer.Deserialize<RecoveryReceipt>(File.ReadAllText(path), JsonSerializerOptions.Web)
                    ?? throw new JsonException("Review claim repair receipt is empty.");
                Publish(path, receipt, V1ReviewPlaneEndpoints.FindTask(scanner, receipt.TaskKey));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(ex, "Could not replay review claim repair receipt {ReceiptPath}", path);
            }
        }
    }

    private void Publish(string path, RecoveryReceipt receipt, TaskInfo? task)
    {
        var cardWritten = task is not null && Directory.Exists(task.FolderPath)
            && timeline.Append(task.FolderPath, new TimelineEvent
            {
                Ts = receipt.At,
                Kind = TimelineEventKinds.ReviewClaimPauseScoped,
                Actor = TimelineActors.System,
                Summary = receipt.Summary,
                RunId = receipt.AttemptId,
                Details = new()
                {
                    [ReceiptIdKey] = receipt.Id,
                    [ExecutorsKey] = JsonSerializer.Serialize(receipt.ExecutorIds ?? []),
                },
            }, entry => entry.Kind == TimelineEventKinds.ReviewClaimPauseScoped
                && entry.Details?.GetValueOrDefault(ReceiptIdKey) == receipt.Id);
        var watchPath = task?.WatchPath ?? receipt.WatchPath;
        var operationsWritten = watchPath is not null && operations.Append(watchPath, new OrchestratorLogEntry
        {
            Ts = receipt.At,
            Kind = OrchestratorLogKinds.Action,
            Topic = OrchestratorLogTopics.Recovery,
            JobId = task?.Id ?? receipt.JobId,
            Summary = receipt.Summary,
            ReceiptId = receipt.Id,
        }, entry => entry.ReceiptId == receipt.Id);
        if (cardWritten && operationsWritten)
            File.Delete(path);
    }

    private string PathFor(string id) => Path.Combine(_directory, id + ".json");

    private sealed record RecoveryReceipt(
        string Id, string TaskKey, string AttemptId, string? WatchPath, string? JobId, DateTime At, string Summary, string[]? ExecutorIds = null);
}
