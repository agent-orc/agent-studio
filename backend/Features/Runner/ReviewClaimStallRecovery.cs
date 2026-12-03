using System.Text.Json;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Replays review-claim repair receipts that an earlier release journaled
/// when it lifted a whole-executor pause after a checkout-read failure. Since
/// AGT-4653 a checkout-read (or any model or aspect) failure never pauses the
/// whole executor, so no new receipt is written; receipts already on disk are
/// still published to the card timeline and the operations feed once.
/// </summary>
public sealed class ReviewClaimStallRecovery(
    TaskScannerService scanner,
    TimelineLog timeline,
    OrchestratorLog operations,
    IConfiguration configuration,
    ILogger<ReviewClaimStallRecovery> logger)
{
    internal const string ReceiptIdKey = "receiptId";
    internal const string ExecutorsKey = "executorIds";
    private readonly object _gate = new();
    private readonly string _directory = Path.Combine(
        configuration["TaskRepository"] is { Length: > 0 } root && !string.IsNullOrWhiteSpace(root)
            ? root : Contract.LocalStateRoot.Combine("agent-studio"),
        ".metadata", "review-claim-recovery");

    // Called by the hosted watchdog tick; the queue snapshot no longer starts a repair.
    internal void Repair(AutoReviewQueueSnapshot _)
    {
        lock (_gate)
            ReplayPending();
    }

    private void ReplayPending()
    {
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

    private sealed record RecoveryReceipt(
        string Id, string TaskKey, string AttemptId, string? WatchPath, string? JobId, DateTime At, string Summary, string[]? ExecutorIds = null);
}
