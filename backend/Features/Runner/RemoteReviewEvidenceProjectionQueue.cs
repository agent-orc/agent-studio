using System.Diagnostics;
using System.Threading.Channels;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>
/// Point-in-time throughput read of the evidence-projection queue over a
/// trailing window, mirroring <see cref="AutoReviewQueueTelemetry"/>. Computed
/// by the pure <see cref="Summarize"/> function so the windowing and median
/// math have direct matrix test coverage.
/// </summary>
public sealed record RemoteReviewEvidenceProjectionThroughput
{
    public double DrainRatePerMinute { get; init; }
    public double? MedianDurationMs { get; init; }
    public int SampleCount { get; init; }
    public double WindowMinutes { get; init; }
}

public readonly record struct RemoteReviewEvidenceProjectionSample(
    DateTime CompletedAtUtc,
    double ElapsedMs,
    bool Succeeded);

/// <summary>
/// Bounded rolling record of completed evidence-projection passes. Same shape
/// as <see cref="AutoReviewQueueTelemetry"/>; kept as a separate type because
/// the two queues drain independently and a shared instance would blend their
/// throughput.
/// </summary>
public sealed class RemoteReviewEvidenceProjectionTelemetry
{
    public const int DefaultCapacity = 500;

    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Queue<RemoteReviewEvidenceProjectionSample> _samples = new();

    public RemoteReviewEvidenceProjectionTelemetry(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(1, capacity);
    }

    public void RecordCompletion(DateTime completedAtUtc, TimeSpan elapsed, bool succeeded)
    {
        lock (_gate)
        {
            _samples.Enqueue(new RemoteReviewEvidenceProjectionSample(
                completedAtUtc.ToUniversalTime(), elapsed.TotalMilliseconds, succeeded));
            while (_samples.Count > _capacity) _samples.Dequeue();
        }
    }

    public RemoteReviewEvidenceProjectionThroughput Summarize(DateTime nowUtc, TimeSpan window)
    {
        List<RemoteReviewEvidenceProjectionSample> snapshot;
        lock (_gate) snapshot = [.. _samples];
        return Summarize(snapshot, nowUtc.ToUniversalTime(), window);
    }

    /// <summary>Pure projection: no I/O, no locking - takes a snapshot and a point in time so it is directly matrix-testable.</summary>
    internal static RemoteReviewEvidenceProjectionThroughput Summarize(
        IReadOnlyList<RemoteReviewEvidenceProjectionSample> samples,
        DateTime nowUtc,
        TimeSpan window)
    {
        var cutoff = nowUtc - window;
        var inWindow = samples.Where(s => s.CompletedAtUtc >= cutoff).ToList();
        var windowMinutes = Math.Max(window.TotalMinutes, 1e-9);

        double? median = null;
        if (inWindow.Count > 0)
        {
            var durations = inWindow.Select(s => s.ElapsedMs).OrderBy(x => x).ToList();
            var mid = durations.Count / 2;
            median = durations.Count % 2 == 1
                ? durations[mid]
                : (durations[mid - 1] + durations[mid]) / 2.0;
        }

        return new RemoteReviewEvidenceProjectionThroughput
        {
            DrainRatePerMinute = Math.Round(inWindow.Count / windowMinutes, 2),
            MedianDurationMs = median.HasValue ? Math.Round(median.Value, 0) : null,
            SampleCount = inWindow.Count,
            WindowMinutes = window.TotalMinutes,
        };
    }
}

/// <summary>
/// One settled report's evidence-projection work: the task-folder grade
/// markdown, aspect files, tool-gate pipeline step, and timeline entries
/// (<see cref="RemoteReviewReportEvidence"/> and
/// <see cref="RemotePipelineReviewEvidenceProjector"/>). The report endpoint
/// enqueues this after settling the attempt authority and lane work. The
/// journal retains the payload when the process dies before this handoff.
/// </summary>
public sealed record RemoteReviewEvidenceProjectionRequest(
    string AttemptId,
    string TaskKey,
    ReviewAttemptDto Review,
    Contract.ReviewReportRequest Report,
    string EvidenceFile,
    string ReportSha256,
    DateTime ReceivedAt,
    DateTime EnqueuedAtUtc,
    int Attempt = 0);

public interface IRemoteReviewEvidenceProjectionQueue
{
    void Enqueue(RemoteReviewEvidenceProjectionRequest request);
}

/// <summary>
/// Volatile fast handoff to the evidence worker. Pending work lives in
/// RemoteReviewSettlementJournal and is re-enqueued after a restart.
/// </summary>
public sealed class RemoteReviewEvidenceProjectionQueue : IRemoteReviewEvidenceProjectionQueue
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pending = new();
    private readonly Channel<RemoteReviewEvidenceProjectionRequest> _channel =
        Channel.CreateUnbounded<RemoteReviewEvidenceProjectionRequest>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });

    public RemoteReviewEvidenceProjectionTelemetry Telemetry { get; } = new();

    public ChannelReader<RemoteReviewEvidenceProjectionRequest> Reader => _channel.Reader;

    public void Enqueue(RemoteReviewEvidenceProjectionRequest request)
    {
        if (_pending.TryAdd(request.AttemptId, 0) && !_channel.Writer.TryWrite(request))
            _pending.TryRemove(request.AttemptId, out _);
    }

    public void Release(string attemptId) => _pending.TryRemove(attemptId, out _);
}

/// <summary>
/// Drains the evidence-projection queue, one report at a time per card but
/// concurrently across cards. A failure retries with bounded exponential
/// backoff; the retry is re-enqueued rather than blocking the reader, so one
/// stuck card cannot stall every other pending projection.
/// </summary>
public sealed class RemoteReviewEvidenceProjectionWorker : BackgroundService
{
    /// <summary>Highest number of automatic retries for a failed projection write.</summary>
    internal const int MaxRetries = 5;

    /// <summary>First retry delay; doubles per attempt.</summary>
    internal static readonly TimeSpan RetryBaseDelay = TimeSpan.FromSeconds(5);

    /// <summary>Cap for the doubling.</summary>
    internal static readonly TimeSpan RetryMaxDelay = TimeSpan.FromMinutes(2);

    /// <summary>Projection passes slower than this log a warning (Changes item 5).</summary>
    internal static readonly TimeSpan SlowProjectionThreshold = TimeSpan.FromSeconds(30);

    private readonly RemoteReviewEvidenceProjectionQueue _queue;
    private readonly TaskScannerService _scanner;
    private readonly AttemptAuthorityService _authority;
    private readonly RemotePipelineReviewEvidenceProjector _projector;
    private readonly ILogger<RemoteReviewEvidenceProjectionWorker> _logger;
    private readonly CauseBreakerService? _causeBreakers;
    private readonly IConfiguration? _configuration;
    private readonly StableReleaseIdentity? _stable;
    private readonly PostMergeIncidentService? _incidents;
    private readonly ProjectRegistry? _projects;

    /// <summary>Test seam: replaces the retry backoff so tests do not wait out the real schedule. Null in production.</summary>
    internal Func<int, TimeSpan>? RetryDelayOverride { get; set; }

    /// <summary>Test seam: runs after the evidence write, before the generation fence.</summary>
    internal Action? BeforeFencedProjection { get; set; }

    public RemoteReviewEvidenceProjectionWorker(
        RemoteReviewEvidenceProjectionQueue queue,
        TaskScannerService scanner,
        AttemptAuthorityService authority,
        RemotePipelineReviewEvidenceProjector projector,
        ILogger<RemoteReviewEvidenceProjectionWorker> logger,
        CauseBreakerService? causeBreakers = null,
        IConfiguration? configuration = null,
        StableReleaseIdentity? stable = null,
        PostMergeIncidentService? incidents = null,
        ProjectRegistry? projects = null)
    {
        _incidents = incidents;
        _projects = projects;
        _stable = stable;
        _queue = queue;
        _scanner = scanner;
        _authority = authority;
        _projector = projector;
        _logger = logger;
        _causeBreakers = causeBreakers;
        _configuration = configuration;
    }

    internal static TimeSpan RetryDelay(int attempt)
    {
        var factor = Math.Pow(2, Math.Max(0, attempt));
        var seconds = RetryBaseDelay.TotalSeconds * factor;
        return seconds >= RetryMaxDelay.TotalSeconds ? RetryMaxDelay : TimeSpan.FromSeconds(seconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        try
        {
            await foreach (var request in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await ProcessAsync(request, stoppingToken);
                }
                catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
                {
                    SilentCatch.Note(ex, "RemoteReviewEvidenceProjectionWorker: projection cancelled on graceful shutdown.");
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(
                        exception,
                        "remote-review-evidence-projection-worker-task-failed attempt={AttemptId}",
                        request.AttemptId);
                }
                finally { _queue.Release(request.AttemptId); }
            }
        }
        catch (OperationCanceledException ex) when (stoppingToken.IsCancellationRequested)
        {
            SilentCatch.Note(ex, "RemoteReviewEvidenceProjectionWorker: graceful shutdown.");
        }
    }

    /// <summary>Processes one queued projection. Exposed for deterministic tests.</summary>
    internal async Task ProcessAsync(RemoteReviewEvidenceProjectionRequest request, CancellationToken ct)
    {
        // AGT-4801: while the engine owns ReviewReport this worker still writes
        // the attempt-named grade file, the inert record the review projection
        // reads. It skips the cause breakers and the shared task projection.
        var engineOwned = EngineOwnsReviewReport();
        var settledProbe = _authority.GetReview(request.AttemptId);
        if (!engineOwned && settledProbe is { Outcome: ReviewTerminalOutcome.Pass, TerminalAt: not null }
            && settledProbe.Reports.Any(report => report.AuthorityStatus == AttemptWriteStatus.Accepted))
            _causeBreakers?.ObserveGreen(settledProbe.TaskKey, settledProbe.AttemptId);

        var task = _scanner.ScanAllJobsWithArchive().FirstOrDefault(candidate =>
            string.Equals(candidate.TaskKey, request.TaskKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.Key, request.TaskKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.Id, request.TaskKey, StringComparison.OrdinalIgnoreCase));
        if (task is null)
        {
            _logger.LogWarning(
                "remote-review-evidence-projection-task-missing attempt={AttemptId} task={TaskKey}",
                request.AttemptId, request.TaskKey);
            return;
        }

        var journal = RemoteReviewSettlementJournal.Read(task.FolderPath, request.AttemptId);
        if (journal.Status != RemoteReviewSettlementReadStatus.Ready || journal.Entry is null)
        {
            _logger.LogWarning("remote-review-settlement-repair-required attempt={AttemptId} reason={Reason}",
                request.AttemptId, journal.Reason ?? "missing-review-settlement-journal");
            return;
        }
        var entry = journal.Entry;
        // AGT-5621: the integration branch is red whether or not a newer review replaced this one,
        // and whichever side owns the review report. A failure must not hold back the evidence below.
        var redBranchFailure = ReportRedIntegrationBranch(task, settledProbe, entry, ct);
        var current = _authority.GetTaskProjection(entry.TaskKey).CurrentReviewAttempt;
        if (current is null || !RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, current))
        {
            RetryRedIntegrationBranch(request, task, entry, redBranchFailure);
            return;
        }
        if (!engineOwned && current.Outcome == ReviewTerminalOutcome.Pass)
            _causeBreakers?.ObserveGreen(current.TaskKey, current.AttemptId);
        if (entry.EvidenceComplete || entry.RepairReason is not null) return;

        var sw = Stopwatch.StartNew();
        try
        {
            var evidenceFile = await RemoteReviewReportEvidence.WriteAsync(
                task.FolderPath,
                request.AttemptId,
                current.Subject.SubjectId,
                entry.Report,
                RemoteReviewSettlementJournal.ReportHash(entry),
                request.ReceivedAt,
                ct,
                _stable);
            // The attempt-named evidence file above is inert history. The shared
            // task projection is applied inside the generation fence, so a
            // successor created during this work is never overwritten.
            ct.ThrowIfCancellationRequested();
            BeforeFencedProjection?.Invoke();
            if (EngineOwnsReviewReport())
            {
                RetryRedIntegrationBranch(request, task, entry, redBranchFailure);
                _logger.LogInformation(
                    "remote-review-evidence-grade-only attempt={AttemptId} task={TaskKey} reason=engine-owns-review-report",
                    request.AttemptId, request.TaskKey);
                return;
            }
            if (!_authority.TryApplyForCurrentReview(current.AttemptId, () => _projector.Project(
                    task,
                    current,
                    entry.Report,
                    evidenceFile,
                    request.ReceivedAt)))
            {
                _logger.LogInformation(
                    "remote-review-evidence-projection-superseded attempt={AttemptId} task={TaskKey}",
                    request.AttemptId, request.TaskKey);
                RetryRedIntegrationBranch(request, task, entry, redBranchFailure);
                return;
            }
            if (RetryRedIntegrationBranch(request, task, entry, redBranchFailure))
            {
                sw.Stop();
                _queue.Telemetry.RecordCompletion(DateTime.UtcNow, sw.Elapsed, succeeded: false);
                return;
            }
            RemoteReviewSettlementJournal.Write(task.FolderPath, entry with { EvidenceComplete = true });
            sw.Stop();
            _queue.Telemetry.RecordCompletion(DateTime.UtcNow, sw.Elapsed, succeeded: true);
            var queueWaitMs = (long)Math.Max(0, (DateTime.UtcNow - request.EnqueuedAtUtc).TotalMilliseconds);
            _logger.LogInformation(
                "remote-review-evidence-projection-finished attempt={AttemptId} task={TaskKey} "
                + "queueWaitMs={QueueWaitMs} projectionMs={ProjectionMs}",
                request.AttemptId, request.TaskKey, queueWaitMs, sw.ElapsedMilliseconds);
            if (sw.Elapsed > SlowProjectionThreshold)
            {
                _logger.LogWarning(
                    "remote-review-evidence-projection-slow attempt={AttemptId} task={TaskKey} projectionMs={ProjectionMs}",
                    request.AttemptId, request.TaskKey, sw.ElapsedMilliseconds);
            }
        }
        catch (Exception exception) when (IsTransient(exception) && !ct.IsCancellationRequested)
        {
            sw.Stop();
            _queue.Telemetry.RecordCompletion(DateTime.UtcNow, sw.Elapsed, succeeded: false);
            ScheduleRetry(request, task, entry, exception, "review-evidence-projection-exhausted");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A defect does not heal on retry. Record the typed repair instead of
            // leaving the journal pending for the reconciler to replay forever.
            sw.Stop();
            _queue.Telemetry.RecordCompletion(DateTime.UtcNow, sw.Elapsed, succeeded: false);
            RemoteReviewSettlementJournal.Write(task.FolderPath, entry with
            {
                EvidenceFailures = entry.EvidenceFailures + 1,
                RepairReason = "review-evidence-projection-failed",
            });
            _logger.LogError(
                exception,
                "remote-review-evidence-projection-failed attempt={AttemptId} task={TaskKey}",
                request.AttemptId, request.TaskKey);
        }
    }

    /// <summary>
    /// Hands the red tests of a review that ended as IntegrationBranchDefect to the repair path.
    /// Returns the failure, so the evidence is written before the journaled retry.
    /// </summary>
    private Exception? ReportRedIntegrationBranch(TaskInfo task, ReviewAttemptDto? review,
        RemoteReviewSettlementEntry entry, CancellationToken ct)
    {
        if (_incidents is null || entry.EvidenceComplete || entry.RepairReason is not null
            || review is not { Outcome: ReviewTerminalOutcome.IntegrationBranchDefect }
            || !RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, review)) return null;
        var project = _projects?.FindByStorageLocation(task.WatchPath) ?? _projects?.FindByIdOrDisplayName(task.ProjectName);
        if (project is null)
        {
            _logger.LogWarning("remote-review-red-branch-project-missing attempt={AttemptId} project={Project}",
                entry.AttemptId, task.ProjectName);
            return null;
        }
        try
        {
            _incidents.ReportReviewFindings(project, entry.AttemptId, task.Key ?? task.Id,
                AgentStudio.Review.IntegrationBranchRedFinding.FromReport(entry.Report), ct);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "remote-review-red-branch-report-failed attempt={AttemptId} task={TaskKey}",
                entry.AttemptId, entry.TaskKey);
            return exception;
        }
    }

    /// <summary>
    /// Repeats a failed handoff with the bounded retry of the evidence projection; both steps are
    /// repeatable. Returns false when there is no failure.
    /// </summary>
    private bool RetryRedIntegrationBranch(RemoteReviewEvidenceProjectionRequest request, TaskInfo task,
        RemoteReviewSettlementEntry entry, Exception? failure)
    {
        if (failure is null) return false;
        ScheduleRetry(request, task, entry, failure, "review-red-branch-report-exhausted");
        return true;
    }

    private void ScheduleRetry(RemoteReviewEvidenceProjectionRequest request, TaskInfo task,
        RemoteReviewSettlementEntry entry, Exception exception, string exhaustedReason)
    {
        // The journaled failure count survives a restart, so it alone drives
        // the backoff, the log and exhaustion: MaxRetries retries follow the
        // first failed pass.
        var failures = entry.EvidenceFailures + 1;
        var retryAttempt = failures - 1;
        var exhausted = retryAttempt >= MaxRetries;
        var delay = exhausted
            ? TimeSpan.Zero
            : RetryDelayOverride?.Invoke(retryAttempt) ?? RetryDelay(retryAttempt);
        RemoteReviewSettlementJournal.Write(task.FolderPath, entry with
        {
            EvidenceFailures = failures,
            NextEvidenceAttemptUtc = DateTime.UtcNow.Add(delay),
            RepairReason = exhausted ? exhaustedReason : null,
        });
        if (exhausted)
        {
            _logger.LogWarning(
                exception,
                "remote-review-evidence-projection-exhausted attempt={AttemptId} task={TaskKey} attempts={Attempts} reason={Reason}",
                request.AttemptId, request.TaskKey, failures, exhaustedReason);
            return;
        }
        _logger.LogWarning(
            exception,
            "remote-review-evidence-projection-retry attempt={AttemptId} task={TaskKey} "
            + "retryAttempt={RetryAttempt} retryInMs={RetryInMs}",
            request.AttemptId, request.TaskKey, retryAttempt, (long)delay.TotalMilliseconds);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, CancellationToken.None);
                _queue.Enqueue(request with { Attempt = failures, EnqueuedAtUtc = DateTime.UtcNow });
            }
            catch (Exception retryException)
            {
                _logger.LogWarning(
                    retryException,
                    "remote-review-evidence-projection-retry-enqueue-failed attempt={AttemptId}",
                    request.AttemptId);
            }
        }, CancellationToken.None);
    }

    private bool EngineOwnsReviewReport()
        => _configuration is not null && MonolithTransitionSwitch.For(_configuration, "ReviewReport")
            == OrchestrationExecutionMode.Engine;

    /// <summary>Failures a later pass can outlive: disk, permission and timeout faults.</summary>
    private static bool IsTransient(Exception exception)
        => exception is IOException or UnauthorizedAccessException or OperationCanceledException;
}
