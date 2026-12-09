namespace AgentStudio.Runner;

/// <summary>AGT-4790: one overdue pending completion, as the watchdog reports it.</summary>
public sealed record CompletionPendingAlarm(
    string TaskKey,
    string AttemptId,
    string ProjectName,
    string JobId,
    string? ExecutorId,
    DateTime PendingSince,
    string Summary,
    string Recovery);

/// <summary>
/// AGT-4790: a completion the server never acknowledges keeps its attempt
/// current, and every claim of the card is refused (AGT-4774). Seven cards sat
/// in that state for hours without a signal. This watchdog raises one
/// operator-feed alarm and one card timeline event per attempt whose completion
/// stays pending longer than <see cref="PendingCompletionRecoveryPolicy.Threshold"/>.
/// It reports only; the runner replay or the operator recovery settles it.
/// </summary>
public sealed class CompletionPendingWatchdog : BackgroundService
{
    public const int DefaultIntervalSeconds = 60;

    private readonly AttemptAuthorityService _authority;
    private readonly TaskScannerService _scanner;
    private readonly TimelineLog _timeline;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CompletionPendingWatchdog> _logger;
    private readonly TimeProvider _time;
    private readonly Func<CompletionPendingAlarm, CancellationToken, Task> _emit;
    /// <summary>Attempts already alarmed by this process; the card timeline keeps it across restarts.</summary>
    private readonly HashSet<string> _alarmed = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _sweepGate = new(1, 1);

    public CompletionPendingWatchdog(
        AttemptAuthorityService authority,
        TaskScannerService scanner,
        TimelineLog timeline,
        AgentMessageBusBridge bus,
        IConfiguration configuration,
        ILogger<CompletionPendingWatchdog> logger)
        : this(authority, scanner, timeline, configuration, logger, TimeProvider.System,
            (alarm, ct) => bus.EmitCompletionPendingOverdueAsync(alarm.ProjectName, alarm.JobId, alarm.TaskKey,
                alarm.AttemptId, alarm.ExecutorId, alarm.PendingSince, alarm.Summary, alarm.Recovery, ct))
    {
    }

    internal CompletionPendingWatchdog(
        AttemptAuthorityService authority,
        TaskScannerService scanner,
        TimelineLog timeline,
        IConfiguration configuration,
        ILogger<CompletionPendingWatchdog> logger,
        TimeProvider time,
        Func<CompletionPendingAlarm, CancellationToken, Task> emit)
    {
        _authority = authority;
        _scanner = scanner;
        _timeline = timeline;
        _configuration = configuration;
        _logger = logger;
        _time = time;
        _emit = emit;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        var interval = TimeSpan.FromSeconds(Math.Clamp(
            _configuration.GetValue<int?>("Runner:CompletionPendingIntervalSeconds") ?? DefaultIntervalSeconds,
            5, 15 * 60));
        using var timer = new PeriodicTimer(interval, _time);
        try
        {
            do
            {
                try
                {
                    await SweepAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(exception, "completion-pending-watchdog-failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogDebug("completion-pending-watchdog-stopped");
        }
    }

    /// <summary>Alarms every newly overdue pending completion and returns those alarms.</summary>
    internal async Task<IReadOnlyList<CompletionPendingAlarm>> SweepAsync(CancellationToken ct = default)
    {
        await _sweepGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var threshold = PendingCompletionRecoveryPolicy.Threshold(_configuration);
            var raised = new List<CompletionPendingAlarm>();
            var overdue = _authority.PendingCompletions()
                .Where(run => PendingCompletionRecoveryPolicy.IsOverdue(run, now, threshold)
                              && !_alarmed.Contains(run.AttemptId))
                .ToList();
            if (overdue.Count == 0) return raised;
            var cards = _scanner.ScanAllJobs();
            foreach (var run in overdue)
            {
                ct.ThrowIfCancellationRequested();
                var card = cards.FirstOrDefault(task =>
                    string.Equals(task.TaskKey, run.TaskKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(task.Key, run.TaskKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(task.Id, run.TaskKey, StringComparison.OrdinalIgnoreCase));
                if (card is not null && _timeline.ReadAll(card.FolderPath).Any(item =>
                        item.Kind == TimelineEventKinds.CompletionPendingOverdue
                        && string.Equals(item.RunId, run.AttemptId, StringComparison.Ordinal)))
                {
                    _alarmed.Add(run.AttemptId);
                    continue;
                }

                var alarm = Describe(run, card, now);
                try
                {
                    await _emit(alarm, ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // No timeline entry yet, so the next sweep retries the alarm.
                    _logger.LogWarning(exception, "completion-pending-alarm-failed task={TaskKey} attempt={AttemptId}",
                        run.TaskKey, run.AttemptId);
                    continue;
                }
                if (card is not null)
                    _timeline.Append(card.FolderPath, TimelineEventKinds.CompletionPendingOverdue,
                        TimelineActors.System, alarm.Summary, run.AttemptId, details: new Dictionary<string, string>
                        {
                            ["attemptId"] = run.AttemptId,
                            ["state"] = run.State.ToString().ToLowerInvariant(),
                            ["pendingSince"] = alarm.PendingSince.ToString("O"),
                            ["thresholdMinutes"] = ((int)threshold.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["recovery"] = alarm.Recovery,
                        });
                _logger.LogWarning(
                    "completion-pending-overdue task={TaskKey} attempt={AttemptId} state={State} executor={Executor} pendingSince={PendingSince} recovery={Recovery}",
                    run.TaskKey, run.AttemptId, run.State, run.Lease?.ExecutorId, alarm.PendingSince, alarm.Recovery);
                _alarmed.Add(run.AttemptId);
                raised.Add(alarm);
            }
            return raised;
        }
        finally
        {
            _sweepGate.Release();
        }
    }

    private static CompletionPendingAlarm Describe(RunAttemptDto run, TaskInfo? card, DateTime now)
    {
        var since = PendingCompletionRecoveryPolicy.PendingSince(run).ToUniversalTime();
        var minutes = (int)Math.Max(0, (now - since).TotalMinutes);
        var summary = $"Run {run.AttemptId} of {run.TaskKey} has owned a pending completion for {minutes} minutes "
                      + $"(since {since:yyyy-MM-dd HH:mm} UTC). Claims of this card are refused until the server acknowledges it.";
        var route = $"POST /api/attempts/runs/{run.AttemptId}/recover-completion";
        var recovery = run.State == AttemptLifecycleState.Leased
            ? $"The attempt never became terminal; its lease expires or expired at {run.Lease?.ExpiresAt:O}. "
              + $"When the runner no longer holds the completion, close it with {route} and a reason."
            : $"The attempt is {run.State.ToString().ToLowerInvariant()}; its runner should replay the completion. "
              + $"If it does not settle, record it from server evidence with {route} and a reason.";
        return new CompletionPendingAlarm(run.TaskKey, run.AttemptId, card?.ProjectName ?? string.Empty,
            card?.Id ?? run.TaskKey, run.Lease?.ExecutorId, since, summary, recovery);
    }
}
