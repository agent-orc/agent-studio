using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using AgentStudio.Git;

namespace AgentStudio.Tasks;

public static class BatchMoveJobStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";

    public static bool IsTerminal(string status) => status is Completed or Failed;
}

public sealed record BatchMoveJobItemResult
{
    public int Index { get; init; }
    public string JobId { get; init; } = "";
    public string Status { get; init; } = "";
    public string? Message { get; init; }
    public double DurationMs { get; init; }
    /// <summary>The written reason the item carried (AGT-4309 receipt).</summary>
    public string? Reason { get; init; }
    /// <summary>The caller correlation the item carried, for example a desk occurrence id.</summary>
    public string? Correlation { get; init; }
}

public sealed record BatchMoveJobMetrics
{
    public double TotalDurationMs { get; init; }
    public double ItemMoveDurationMs { get; init; }
    public int LaneLockAcquisitions { get; init; }
    public double LaneLockWaitMs { get; init; }
    public double LaneLockHeldMs { get; init; }
    public int ScannerInvalidations { get; init; }
    public int ScannerRefreshes { get; init; }
    public double ScannerRefreshMs { get; init; }
    public int GitProcesses { get; init; }
    public double GitProcessMs { get; init; }
}

public sealed record BatchMoveJobResponse
{
    public string Id { get; init; } = "";
    public string Status { get; init; } = BatchMoveJobStates.Queued;
    public int Total { get; init; }
    public int Completed { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    /// <summary>Items not applied because the card changed after the caller's preview.</summary>
    public int Skipped { get; init; }
    public IReadOnlyList<BatchMoveJobItemResult> Results { get; init; } = [];
    public BatchMoveJobMetrics Metrics { get; init; } = new();
    public string? Message { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}

internal sealed class BatchMoveJob
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<BatchMoveJobItemResult> _results = [];
    private string _status = BatchMoveJobStates.Queued;
    private int _succeeded;
    private int _failed;
    private int _skipped;
    private BatchMoveJobMetrics _metrics = new();
    private string? _message;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _finishedAt;

    public BatchMoveJob(
        string id,
        IReadOnlyList<BatchMoveItem> items,
        IReadOnlyList<string?> projectNames,
        string cause,
        string? idempotencyKey = null)
    {
        Id = id;
        IdempotencyKey = idempotencyKey;
        Items = items;
        ProjectNames = projectNames;
        Cause = cause;
        CreatedAt = DateTimeOffset.UtcNow;
        Operator = OperatorActorScope.Current;
    }

    /// <summary>The operator agent session that queued the job, so its moves stay attributed to it.</summary>
    public OperatorActor? Operator { get; }

    public string Id { get; }
    public IReadOnlyList<BatchMoveItem> Items { get; }
    public IReadOnlyList<string?> ProjectNames { get; }
    public string Cause { get; }
    public string? IdempotencyKey { get; }
    public DateTimeOffset CreatedAt { get; }
    public Task Completion => _completion.Task;

    public void SignalCompletion() => _completion.TrySetResult();

    public void Start()
    {
        lock (_gate)
        {
            _status = BatchMoveJobStates.Running;
            _startedAt = DateTimeOffset.UtcNow;
        }
    }

    public void Record(BatchMoveJobItemResult result)
    {
        lock (_gate)
        {
            _results.Add(result);
            if (string.Equals(result.Status, BatchMoveItemStatuses.Moved, StringComparison.Ordinal)) _succeeded++;
            else if (string.Equals(result.Status, BatchMoveItemStatuses.Skipped, StringComparison.Ordinal)) _skipped++;
            else _failed++;
        }
    }

    public void Finish(BatchMoveJobMetrics metrics)
    {
        lock (_gate)
        {
            _metrics = metrics;
            _status = BatchMoveJobStates.Completed;
            _finishedAt = DateTimeOffset.UtcNow;
        }
    }

    public void Fail(string message, BatchMoveJobMetrics? metrics = null)
    {
        lock (_gate)
        {
            _message = message;
            if (metrics is not null) _metrics = metrics;
            _status = BatchMoveJobStates.Failed;
            _finishedAt = DateTimeOffset.UtcNow;
        }
    }

    public BatchMoveJobResponse Snapshot()
    {
        lock (_gate)
        {
            return new BatchMoveJobResponse
            {
                Id = Id,
                Status = _status,
                Total = Items.Count,
                Completed = _results.Count,
                Succeeded = _succeeded,
                Failed = _failed,
                Skipped = _skipped,
                Results = _results.ToArray(),
                Metrics = _metrics,
                Message = _message,
                CreatedAt = CreatedAt,
                StartedAt = _startedAt,
                FinishedAt = _finishedAt,
            };
        }
    }
}

public interface IBatchMoveItemExecutor
{
    Task<BatchMoveItemResult> ExecuteAsync(
        BatchMoveItem item,
        CancellationToken cancellationToken,
        string cause);
}

public sealed class BatchMoveItemExecutor(
    TaskTransitionService transitions,
    TaskScannerService scanner,
    RunLeaseService leases,
    AttemptAuthorityService authority,
    TimelineLog timeline,
    AgentStudio.Gates.BatchIsolationGuard isolation) : IBatchMoveItemExecutor
{
    internal SemaphoreSlim ClaimGate { get; init; } = LeaseEndpoints.ClaimGate;

    public async Task<BatchMoveItemResult> ExecuteAsync(
        BatchMoveItem item,
        CancellationToken cancellationToken,
        string cause)
    {
        await ClaimGate.WaitAsync(cancellationToken);
        try
        {
            var card = scanner.FindJob(item.JobId, item.WatchPath);
            if (card is not null
                && AgentStudio.Gates.BatchIsolationGuardPolicy.IsRequeue(card.State, item.TargetState)
                && isolation.Find(card) is { } isolating)
                return new BatchMoveItemResult
                {
                    JobId = item.JobId,
                    Status = "rejected",
                    Message = $"{AgentStudio.Gates.BatchIsolationGuardPolicy.Code}: flight {isolating.FlightId}",
                };
            var held = card is null ? null : leases.FindLive(card);
            var live = item.TargetState != card?.State ? held?.Lease : null;
            var intent = RunDispositionPolicy.ParseMoveIntent(item.RunIntent);
            if (live is not null && intent is null)
                return new BatchMoveItemResult { JobId = item.JobId, Status = "rejected", Message = "run-intent-required" };
            if (live is not null && intent == RunMoveIntent.Steer
                && card!.PendingIntent?.RunIntent != "steer")
                return new BatchMoveItemResult { JobId = item.JobId, Status = "rejected", Message = "steer-follow-up-required" };

            // A settled delivery can still own the engine handoff after its
            // lease ended. Capture the attempt under the claim gate before moving.
            var revokeToBacklog = intent == RunMoveIntent.Revoke && item.TargetState == TaskStates.Backlog;
            var current = revokeToBacklog && live is null && card is not null && held is not null
                ? authority.GetTaskProjection(held.Key).CurrentRunAttempt
                    ?? authority.GetTaskProjection(card.TaskKey).CurrentRunAttempt
                : null;
            // On retry the lane write may have survived without the revoke.
            // The engine handoff receipt still names the lane where the run settled.
            var interruptedHandoff = card?.State == TaskStates.Backlog
                && current?.CompletionReceipt?.TargetState == TaskStates.Progress;
            var revokeRun = current is not null && (current.State == AttemptLifecycleState.Leased
                || current.CompletionPending || card?.State == TaskStates.Progress || interruptedHandoff) ? current : null;

            var result = await transitions.MoveBatchItemAsync(item, cancellationToken, cause);
            if (result.Status == "moved" && held is not null && item.TargetState == TaskStates.Ready
                && scanner.FindJob(item.JobId, item.WatchPath) is { } readied)
                TaskCrudEndpoints.WarnReadyWithPendingCompletion(leases, timeline, held.Key, readied.FolderPath, cause);
            if (result.Status == "moved" && intent == RunMoveIntent.Revoke
                && (revokeRun?.AttemptId ?? live?.AttemptId) is { } attemptId
                && authority.RevokeRunForOperatorMove(revokeRun?.TaskKey ?? live!.TaskKey, attemptId,
                    item.Reason ?? "Operator batch move revoked the run.", revokeToBacklog))
            {
                var moved = scanner.FindJob(item.JobId, item.WatchPath);
                if (moved is not null)
                    timeline.Append(moved.FolderPath, TimelineEventKinds.RunAttemptRevoked, cause,
                        $"Run {attemptId} was revoked by the operator batch move. Its result remains reference material; it cannot deliver this card.",
                        attemptId,
                        details: new Dictionary<string, string>
                        {
                            ["attemptId"] = attemptId,
                            ["fence"] = (revokeRun?.LastFence ?? live!.FencingToken).ToString(),
                            ["runIntent"] = "revoke",
                        });
            }
            return result;
        }
        finally
        {
            ClaimGate.Release();
        }
    }
}

/// <summary>
/// Owns the in-memory batch-move queue and its progress snapshots. One reader
/// processes a batch item at a time, so a 55-card UI action occupies one
/// background worker instead of 55 HTTP request threads. Each item still uses
/// <see cref="TaskTransitionService"/> independently and therefore acquires
/// the project lane mutex only for that card's bounded state mutation.
/// </summary>
public sealed class BatchMoveJobCoordinator : BackgroundService
{
    private const int RetainedJobLimit = 256;
    private readonly Channel<BatchMoveJob> _queue = Channel.CreateUnbounded<BatchMoveJob>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly ConcurrentDictionary<string, BatchMoveJob> _jobs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _idempotent = new(StringComparer.Ordinal);
    private readonly object _enqueueGate = new();
    private readonly IBatchMoveItemExecutor _executor;
    private readonly ILogger<BatchMoveJobCoordinator> _logger;

    public BatchMoveJobCoordinator(
        IBatchMoveItemExecutor executor,
        ILogger<BatchMoveJobCoordinator> logger)
    {
        _executor = executor;
        _logger = logger;
    }

    /// <summary>
    /// Queues a job, or returns the job this actor already queued under
    /// <paramref name="idempotencyKey"/> so a caller that lost the response can
    /// resubmit without moving any card twice (AGT-4309).
    /// </summary>
    public (BatchMoveJobResponse Job, bool Replayed) EnqueueOnce(
        IReadOnlyList<BatchMoveItem> items,
        IReadOnlyList<string?> projectNames,
        string cause,
        string? idempotencyKey)
    {
        var key = IdempotentKey(cause, idempotencyKey);
        lock (_enqueueGate)
        {
            if (key is not null && _idempotent.TryGetValue(key, out var existingId)
                && _jobs.TryGetValue(existingId, out var existing))
                return (existing.Snapshot(), true);

            PruneCompletedJobs();
            var id = $"batch-{Guid.NewGuid():N}";
            var job = new BatchMoveJob(id, items.ToArray(), projectNames.ToArray(), cause, key);
            if (!_jobs.TryAdd(id, job) || !_queue.Writer.TryWrite(job))
            {
                _jobs.TryRemove(id, out _);
                throw new InvalidOperationException("The batch move queue is unavailable.");
            }
            if (key is not null) _idempotent[key] = id;

            _logger.LogInformation("batch-move-queued batchId={BatchId} total={Total}", id, items.Count);
            return (job.Snapshot(), false);
        }
    }

    /// <summary>The job <paramref name="cause"/> already queued under <paramref name="idempotencyKey"/>.</summary>
    public bool TryGetIdempotent(string cause, string? idempotencyKey, out BatchMoveJobResponse? response)
    {
        response = IdempotentKey(cause, idempotencyKey) is { } key
            && _idempotent.TryGetValue(key, out var id) && _jobs.TryGetValue(id, out var job)
            ? job.Snapshot() : null;
        return response is not null;
    }

    private static string? IdempotentKey(string cause, string? idempotencyKey)
        => string.IsNullOrWhiteSpace(idempotencyKey) ? null : $"{cause}\n{idempotencyKey.Trim()}";

    public bool TryGet(string id, out BatchMoveJobResponse? response)
    {
        if (_jobs.TryGetValue(id, out var job))
        {
            response = job.Snapshot();
            return true;
        }

        response = null;
        return false;
    }

    internal Task GetCompletion(string id) => _jobs[id].Completion;

    public bool TryGetProjectNames(string id, out IReadOnlyList<string?> projectNames)
    {
        if (_jobs.TryGetValue(id, out var job))
        {
            projectNames = job.ProjectNames;
            return true;
        }

        projectNames = [];
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            await RunJobAsync(job, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task RunJobAsync(BatchMoveJob job, CancellationToken stoppingToken)
    {
        using var operatorScope = job.Operator is { } operatorActor ? OperatorActorScope.Enter(operatorActor) : null;
        job.Start();
        var total = Stopwatch.StartNew();
        var itemMoveMs = 0.0;
        using var operationTelemetry = BatchMoveOperationTelemetry.Begin();
        using var gitTelemetry = GitProcessTelemetry.BeginRequest(
            $"tasks/batch-move/{job.Id}", _logger, includeNested: true);

        try
        {
            for (var index = 0; index < job.Items.Count; index++)
            {
                stoppingToken.ThrowIfCancellationRequested();
                var item = job.Items[index];
                var itemTimer = Stopwatch.StartNew();
                BatchMoveItemResult result;
                try
                {
                    result = await _executor
                        .ExecuteAsync(item, stoppingToken, job.Cause)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "batch-move-item-unhandled batchId={BatchId} index={Index} jobId={JobId}",
                        job.Id,
                        index,
                        item.JobId);
                    result = new BatchMoveItemResult
                    {
                        JobId = item.JobId,
                        Status = "failed",
                        Message = ex.Message,
                    };
                }
                itemTimer.Stop();
                itemMoveMs += itemTimer.Elapsed.TotalMilliseconds;
                job.Record(new BatchMoveJobItemResult
                {
                    Index = index,
                    JobId = result.JobId,
                    Status = result.Status,
                    Message = result.Message,
                    DurationMs = itemTimer.Elapsed.TotalMilliseconds,
                    Reason = item.Reason,
                    Correlation = item.Correlation,
                });

                if (!string.Equals(result.Status, "moved", StringComparison.Ordinal))
                {
                    _logger.LogWarning(
                        "batch-move-item-failed batchId={BatchId} index={Index} jobId={JobId} status={Status} message={Message}",
                        job.Id,
                        index,
                        result.JobId,
                        result.Status,
                        result.Message);
                }

                // MoveAsync is predominantly synchronous for archive moves.
                // Yield between cards so unrelated request continuations are
                // never monopolized by a long batch on a single worker turn.
                await Task.Yield();
            }

            total.Stop();
            var metrics = BuildMetrics(total, itemMoveMs);
            job.Finish(metrics);
            var snapshot = job.Snapshot();
            _logger.LogInformation(
                "batch-move-completed batchId={BatchId} completed={Completed} succeeded={Succeeded} failed={Failed} totalMs={TotalMs:0.###} itemMs={ItemMs:0.###} lockWaitMs={LockWaitMs:0.###} lockHeldMs={LockHeldMs:0.###} scannerInvalidations={ScannerInvalidations} scannerRefreshes={ScannerRefreshes} scannerRefreshMs={ScannerRefreshMs:0.###} gitProcesses={GitProcesses} gitMs={GitMs:0.###}",
                job.Id,
                snapshot.Completed,
                snapshot.Succeeded,
                snapshot.Failed,
                metrics.TotalDurationMs,
                metrics.ItemMoveDurationMs,
                metrics.LaneLockWaitMs,
                metrics.LaneLockHeldMs,
                metrics.ScannerInvalidations,
                metrics.ScannerRefreshes,
                metrics.ScannerRefreshMs,
                metrics.GitProcesses,
                metrics.GitProcessMs);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            total.Stop();
            job.Fail("The server stopped before the batch completed.", BuildMetrics(total, itemMoveMs));
        }
        catch (Exception ex)
        {
            total.Stop();
            job.Fail(ex.Message, BuildMetrics(total, itemMoveMs));
            _logger.LogError(ex, "batch-move-failed batchId={BatchId}", job.Id);
        }
        finally
        {
            job.SignalCompletion();
        }

        BatchMoveJobMetrics BuildMetrics(Stopwatch timer, double moveMs)
        {
            var operation = BatchMoveOperationTelemetry.CurrentTally();
            var git = GitProcessTelemetry.CurrentTally();
            return new BatchMoveJobMetrics
            {
                TotalDurationMs = timer.Elapsed.TotalMilliseconds,
                ItemMoveDurationMs = moveMs,
                LaneLockAcquisitions = operation?.LaneLockAcquisitions ?? 0,
                LaneLockWaitMs = operation?.LaneLockWaitMs ?? 0,
                LaneLockHeldMs = operation?.LaneLockHeldMs ?? 0,
                ScannerInvalidations = operation?.ScannerInvalidations ?? 0,
                ScannerRefreshes = operation?.ScannerRefreshes ?? 0,
                ScannerRefreshMs = operation?.ScannerRefreshMs ?? 0,
                GitProcesses = git?.Spawns ?? 0,
                GitProcessMs = git?.GitMs ?? 0,
            };
        }
    }

    private void PruneCompletedJobs()
    {
        if (_jobs.Count < RetainedJobLimit) return;
        var removable = _jobs.Values
            .Select(job => job.Snapshot())
            .Where(snapshot => BatchMoveJobStates.IsTerminal(snapshot.Status))
            .OrderBy(snapshot => snapshot.FinishedAt)
            .Take(Math.Max(1, _jobs.Count - RetainedJobLimit + 1));
        foreach (var snapshot in removable)
            if (_jobs.TryRemove(snapshot.Id, out var removed) && removed.IdempotencyKey is { } key)
                _idempotent.TryRemove(key, out _);
    }
}
