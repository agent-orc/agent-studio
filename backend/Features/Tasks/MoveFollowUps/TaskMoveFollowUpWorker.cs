using System.Text.Json;

namespace AgentStudio.Tasks;

/// <summary>
/// Single reader of <see cref="TaskMoveFollowUpQueue"/>. One at a time, in
/// sequence order, so the follow-ups of one card keep the order of its moves.
/// A failed follow-up is retried with a growing pause and holds the ones after
/// it; after <see cref="TaskMoveFollowUpPolicy.MaxAttempts"/> failures it is
/// parked under <c>failed/</c> so it cannot hold the queue for good. A file the
/// policy rejects is parked at once.
/// </summary>
public sealed class TaskMoveFollowUpWorker(
    TaskMoveFollowUpQueue queue,
    TaskMoveFollowUpHandler handler,
    TaskScannerService scanner,
    ILogger<TaskMoveFollowUpWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (queue.Directory is null) return;
        // Off the host start path: the follow-ups look cards up in the index,
        // whose first publication must not wait for this worker.
        await Task.Yield();
        try { await scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        // An enqueue in flight during start is younger than this.
        queue.RemoveAbandonedTemporaryFiles(TimeSpan.FromMinutes(1));
        while (!stoppingToken.IsCancellationRequested)
        {
            var retry = await RunPendingAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                var wake = queue.Wake.WaitToReadAsync(stoppingToken).AsTask();
                // A retry runs after its pause, or earlier when a new move wakes the worker.
                if (retry is { } pause)
                    await Task.WhenAny(wake, Task.Delay(pause, stoppingToken)).ConfigureAwait(false);
                else
                    await wake.ConfigureAwait(false);
                while (queue.Wake.TryRead(out _)) { }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private readonly Dictionary<string, int> _attempts = new(StringComparer.Ordinal);

    /// <summary>Runs every pending follow-up; returns the pause before a retry, or null when none is left.</summary>
    internal async Task<TimeSpan?> RunPendingAsync(CancellationToken ct)
    {
        foreach (var path in queue.Pending())
        {
            if (ct.IsCancellationRequested) return null;
            TaskMoveFollowUp? item;
            try
            {
                item = JsonSerializer.Deserialize<TaskMoveFollowUp>(
                    await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), TaskMoveFollowUpQueue.Json);
            }
            catch (FileNotFoundException ex)
            {
                // Another worker pass already finished it.
                _attempts.Remove(path);
                SilentCatch.Note(ex, "TaskMoveFollowUpWorker: follow-up file vanished before it was read.");
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "move-follow-up-read-failed file={File}", Path.GetFileName(path));
                if (Retry(path) is { } pause) return pause;
                continue;
            }
            catch (JsonException ex)
            {
                queue.Park(path, "unreadable: " + ex.Message);
                continue;
            }
            var invalid = TaskMoveFollowUpPolicy.Invalid(item);
            if (invalid is not null || item is null)
            {
                queue.Park(path, invalid ?? "empty");
                continue;
            }

            bool done;
            try { done = handler.Handle(item, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "move-follow-up-failed kind={Kind} job={JobId}", item.Kind, item.JobId);
                done = false;
            }

            if (done)
            {
                _attempts.Remove(path);
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The follow-ups are idempotent; a replay rewrites nothing.
                    logger.LogWarning(ex, "move-follow-up-delete-failed file={File}", Path.GetFileName(path));
                }
                continue;
            }

            if (Retry(path) is { } retry) return retry;
        }
        return null;
    }

    private TimeSpan? Retry(string path)
    {
        var attempts = _attempts[path] = _attempts.GetValueOrDefault(path) + 1;
        var retry = TaskMoveFollowUpPolicy.AfterFailure(attempts);
        if (retry.Park)
        {
            _attempts.Remove(path);
            queue.Park(path, $"failed {attempts} times");
            return null;
        }
        // Later follow-ups wait, so one card's work keeps its order.
        logger.LogWarning("move-follow-up-retry file={File} attempt={Attempt} inSeconds={Seconds}",
            Path.GetFileName(path), attempts, retry.Pause.TotalSeconds);
        return retry.Pause;
    }
}
