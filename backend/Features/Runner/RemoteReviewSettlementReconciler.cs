using System.Collections.Concurrent;
using AgentStudio.Pipeline;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

public enum RemoteReviewSettlementReconcileStatus
{
    NoWork, PendingAuthority, PendingEvidence, Complete, Repair, DeferredOwnership,
}

/// <summary>Replays only derived work belonging to the current, settled review generation.</summary>
public sealed class RemoteReviewSettlementReconciler : BackgroundService
{
    private readonly TaskScannerService _scanner;
    private readonly AttemptAuthorityService _authority;
    private readonly RemoteReviewEvidenceProjectionQueue _queue;
    private readonly AutoReviewDeliveryResumeService _resume;
    private readonly ILogger<RemoteReviewSettlementReconciler> _logger;
    private readonly TaskMutationService? _mutations;
    private readonly TaskTransitionService? _transitions;
    private readonly TimelineLog? _timeline;
    private readonly IConfiguration? _configuration;
    private readonly ReviewTargetMergeConflictHandoff? _targetMergeConflicts;
    private readonly RemoteReviewChangeSizeMeter? _changeSizes;
    private readonly StableReleaseIdentity? _stable;

    // Keyed by task key; the value is the review generation it was observed for.
    // An archived card has no lane continuation: once its current review settled
    // (Complete, NoWork or Repair), only a new generation can change the answer,
    // so ordinary ticks skip its folder. A fresh process reconciles it once.
    private readonly ConcurrentDictionary<string, string> _settledArchive = new(StringComparer.OrdinalIgnoreCase);
    // A repair is logged once per task and review generation, not on every tick.
    private readonly ConcurrentDictionary<string, string> _reportedRepairs = new(StringComparer.OrdinalIgnoreCase);
    // Keyed by task key; the value is the settled review generation whose
    // grade files the Engine-mode backfill already wrote or found.
    private readonly ConcurrentDictionary<string, string> _gradeEvidenceChecked = new(StringComparer.OrdinalIgnoreCase);
    // At most one Auto Review resume pass runs at a time, beside the ticks
    // rather than inside them (AGT-3091): a pass can await a whole merge gate.
    private readonly object _resumeGate = new();
    private Task _resumePass = Task.CompletedTask;
    internal Action? BeforeReconcile { get; set; }

    public RemoteReviewSettlementReconciler(
        TaskScannerService scanner,
        AttemptAuthorityService authority,
        RemoteReviewEvidenceProjectionQueue queue,
        AutoReviewDeliveryResumeService resume,
        ILogger<RemoteReviewSettlementReconciler> logger,
        TaskMutationService? mutations = null,
        TaskTransitionService? transitions = null,
        TimelineLog? timeline = null,
        IConfiguration? configuration = null,
        ReviewTargetMergeConflictHandoff? targetMergeConflicts = null,
        RemoteReviewChangeSizeMeter? changeSizes = null,
        StableReleaseIdentity? stable = null)
    {
        _changeSizes = changeSizes;
        _stable = stable;
        _scanner = scanner;
        _authority = authority;
        _queue = queue;
        _resume = resume;
        _logger = logger;
        _mutations = mutations;
        _transitions = transitions;
        _timeline = timeline;
        _configuration = configuration;
        _targetMergeConflicts = targetMergeConflicts;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "remote-review-settlement-reconcile-failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        await ResumePass.ConfigureAwait(false);
    }

    /// <summary>The resume pass the latest tick started or found running; completed when none is.</summary>
    internal Task ResumePass
    {
        get { lock (_resumeGate) return _resumePass; }
    }

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        var ownsReviewReport = OwnsReviewReport();
        if (!ownsReviewReport)
        {
            await WriteMissingGradeEvidenceAsync(ownsReviewReport, ct).ConfigureAwait(false);
            return;
        }
        Func<bool> passOwnsReviewReport = () => ownsReviewReport;
        foreach (var task in _scanner.ScanAllJobsWithArchive().Where(task => !task.Fixture))
        {
            ct.ThrowIfCancellationRequested();
            if (TaskKeyOf(task) is not { } taskKey) continue;
            var generation = _authority.GetTaskProjection(taskKey).CurrentReviewAttempt?.AttemptId ?? string.Empty;
            var archived = string.Equals(task.State, TaskStates.Archive, StringComparison.Ordinal);
            if (archived && _settledArchive.TryGetValue(taskKey, out var settled) && settled == generation) continue;
            var status = RemoteReviewSettlementReconcileStatus.Repair;
            Exception? failure = null;
            try
            {
                BeforeReconcile?.Invoke();
                status = Reconcile(task, passOwnsReviewReport);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failure = ex; }
            if (archived && failure is null && status is RemoteReviewSettlementReconcileStatus.Complete
                    or RemoteReviewSettlementReconcileStatus.NoWork or RemoteReviewSettlementReconcileStatus.Repair)
                _settledArchive[taskKey] = generation;
            if (status != RemoteReviewSettlementReconcileStatus.Repair)
            {
                _reportedRepairs.TryRemove(taskKey, out _);
            }
            else if (!_reportedRepairs.TryGetValue(taskKey, out var reported) || reported != generation)
            {
                _reportedRepairs[taskKey] = generation;
                _logger.LogWarning(failure,
                    "remote-review-settlement-repair-required task={TaskKey} attempt={AttemptId}", taskKey, generation);
            }
        }
        // AGT-3091: on 12.10.2026 the inline pass held every tick for 20.3
        // minutes behind two gates. A tick now starts a pass only when none is
        // running and never waits for it.
        StartResumePass(ct);
    }

    private bool OwnsReviewReport()
        => _configuration is null || MonolithTransitionSwitch.For(_configuration, "ReviewReport")
            != OrchestrationExecutionMode.Engine;

    private void StartResumePass(CancellationToken ct)
    {
        lock (_resumeGate)
        {
            if (!_resumePass.IsCompleted) return;
            _resumePass = Task.Run(() => RunResumePassAsync(ct), CancellationToken.None);
        }
    }

    private async Task RunResumePassAsync(CancellationToken ct)
    {
        try { await _resume.RunOnceAsync("review-settlement-reconcile", ct).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            SilentCatch.Note(ex, "RemoteReviewSettlementReconciler: host shutdown ends the resume pass");
        }
        catch (Exception ex) { _logger.LogWarning(ex, "remote-review-settlement-resume-failed"); }
    }

    /// <summary>
    /// AGT-4660: a review settled before its size was measured gets it on
    /// replay, whatever its outcome. Only a completed entry is touched: the
    /// evidence worker no longer writes it, so this write cannot lose an
    /// update. An unmeasurable delivery is stored as unavailable with its
    /// reason. A transient failure (Git failed, repository not resolved) is
    /// measured again with a doubling backoff up to
    /// <see cref="RemoteReviewChangeSize.MaxAttempts"/> tries; a final reason
    /// is never retried. A failed write stays derived evidence and never turns
    /// the card into a repair.
    /// </summary>
    private void RecordChangeSize(TaskInfo task, ReviewAttemptDto review, RemoteReviewSettlementEntry entry)
    {
        if (_changeSizes is null) return;
        try
        {
            var measured = _changeSizes.Measure(task, entry.Report, review);
            if (entry.ChangeSize is { } previous)
                measured = measured with { Attempts = previous.Attempts + 1 };
            RemoteReviewSettlementJournal.Write(task.FolderPath, entry with { ChangeSize = measured });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "remote-review-change-size-write-failed task={TaskKey} attempt={AttemptId}",
                review.TaskKey, review.AttemptId);
        }
    }

    /// <summary>
    /// AGT-4801: while the engine owns ReviewReport nothing here replays a
    /// settlement, and before AGT-4801 the evidence worker wrote no grade file
    /// either. The review projection reads only those files, so an
    /// engine-settled card such as AGT-4744 showed no review attempt although
    /// the attempt authority held two. This pass writes the missing
    /// attempt-named grade file of every journaled report the authority
    /// accepted. It writes nothing else: no lane, timeline, pipeline step or
    /// journal state, so the engine keeps sole ownership of the transition.
    /// </summary>
    internal Task<int> WriteMissingGradeEvidenceAsync(CancellationToken ct = default)
        => WriteMissingGradeEvidenceAsync(OwnsReviewReport(), ct);

    private async Task<int> WriteMissingGradeEvidenceAsync(bool ownsReviewReport, CancellationToken ct)
    {
        if (ownsReviewReport) return 0;
        var written = 0;
        foreach (var task in _scanner.ScanAllJobsWithArchive().Where(task => !task.Fixture))
        {
            ct.ThrowIfCancellationRequested();
            if (TaskKeyOf(task) is not { } taskKey || string.IsNullOrWhiteSpace(task.FolderPath)) continue;
            if (_gradeEvidenceChecked.TryGetValue(taskKey, out var checkedGeneration)
                && checkedGeneration == _authority.GetCurrentReviewAttemptId(taskKey)) continue;
            var current = _authority.GetTaskProjection(taskKey).CurrentReviewAttempt;
            // A generation is checked once it has an accepted report; an
            // unreported one is checked again on the next tick.
            if (current?.Reports.Any(report => report.AuthorityStatus == AttemptWriteStatus.Accepted) != true) continue;
            try
            {
                written += await WriteMissingGradeFilesAsync(task, ct).ConfigureAwait(false);
                _gradeEvidenceChecked[taskKey] = current.AttemptId;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "remote-review-grade-evidence-backfill-failed task={TaskKey}", taskKey);
            }
        }
        return written;
    }

    private async Task<int> WriteMissingGradeFilesAsync(TaskInfo task, CancellationToken ct)
    {
        var logs = TaskPaths.LogsDir(task.FolderPath);
        if (!Directory.Exists(logs)) return 0;
        var written = 0;
        foreach (var path in Directory.EnumerateFiles(logs, "remote-review-settlement-*.json"))
        {
            var attemptId = Path.GetFileNameWithoutExtension(path)["remote-review-settlement-".Length..];
            if (File.Exists(Path.Combine(task.FolderPath, RemoteReviewReportEvidence.EvidenceFileName(attemptId))))
                continue;
            RemoteReviewSettlementRead read;
            try { read = RemoteReviewSettlementJournal.Read(task.FolderPath, attemptId); }
            catch (ArgumentException) { continue; }
            if (read.Status != RemoteReviewSettlementReadStatus.Ready || read.Entry is not { } entry) continue;
            var review = _authority.GetReview(attemptId);
            if (!RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, review)) continue;
            var accepted = review!.Reports.Last(report => report.AuthorityStatus == AttemptWriteStatus.Accepted
                && report.IdempotencyKey == entry.IdempotencyKey);
            await RemoteReviewReportEvidence.WriteAsync(task.FolderPath, attemptId, review.Subject.SubjectId,
                entry.Report, RemoteReviewSettlementJournal.ReportHash(entry), accepted.ReceivedAt, ct, _stable)
                .ConfigureAwait(false);
            _logger.LogInformation("remote-review-grade-evidence-backfilled task={TaskKey} attempt={AttemptId}",
                review.TaskKey, attemptId);
            written++;
        }
        return written;
    }

    private static string? TaskKeyOf(TaskInfo task)
        => new[] { task.Key, task.TaskKey, task.Id }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    public RemoteReviewSettlementReconcileStatus Reconcile(TaskInfo task)
        => Reconcile(task, OwnsReviewReport);

    private RemoteReviewSettlementReconcileStatus Reconcile(TaskInfo task, Func<bool> ownsReviewReport)
    {
        if (!ownsReviewReport()) return RemoteReviewSettlementReconcileStatus.DeferredOwnership;
        var taskKey = TaskKeyOf(task);
        if (taskKey is null) return RemoteReviewSettlementReconcileStatus.NoWork;
        var review = _authority.GetTaskProjection(taskKey).CurrentReviewAttempt;
        if (review is null) return RemoteReviewSettlementReconcileStatus.NoWork;
        var accepted = review.Reports.LastOrDefault(report => report.AuthorityStatus == AttemptWriteStatus.Accepted);
        if (accepted is null)
        {
            // An unaccepted journal binds nothing. Once the attempt is terminal no
            // report can accept it any more, so the orphan is released.
            if (review.TerminalAt is null) return RemoteReviewSettlementReconcileStatus.PendingAuthority;
            RemoteReviewSettlementJournal.Release(task.FolderPath, review.AttemptId);
            return RemoteReviewSettlementReconcileStatus.NoWork;
        }

        var read = RemoteReviewSettlementJournal.Read(task.FolderPath, review.AttemptId);
        if (read.Status == RemoteReviewSettlementReadStatus.Repair && _timeline is not null
            && RemoteReviewSettlementDiagnostics.RecordRepairOnce(
                _timeline, task.FolderPath, review.AttemptId, read.Reason))
            _logger.LogWarning("remote-review-settlement-journal-repair task={TaskKey} attempt={AttemptId} reason={Reason}",
                review.TaskKey, review.AttemptId, read.Reason);
        if (read.Status != RemoteReviewSettlementReadStatus.Ready || read.Entry is null)
        {
            // Older reports can have fully projected evidence without this new
            // journal. An unfinished report cannot be reconstructed from a verdict.
            if (read.Status == RemoteReviewSettlementReadStatus.Missing
                && RemoteDeliverySettlementStore.Read(task.FolderPath) is { JournalRequired: false } legacy
                && legacy.ReviewAttemptId == review.AttemptId)
                return RemoteReviewSettlementReconcileStatus.NoWork;
            return read.Status == RemoteReviewSettlementReadStatus.Missing
                   && File.Exists(Path.Combine(task.FolderPath,
                       RemoteReviewReportEvidence.EvidenceFileName(review.AttemptId)))
                ? RemoteReviewSettlementReconcileStatus.Complete
                : RemoteReviewSettlementReconcileStatus.Repair;
        }
        var entry = read.Entry;
        if (!RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, review))
            return RemoteReviewSettlementReconcileStatus.Repair;

        if (entry.Continuation is { DeliveredRound: { } deliveredRound,
                DeliveredRoundSeed: { } deliveredSeed })
            ReviewRoundBudgetStore.Record(task.FolderPath, deliveredSeed, deliveredRound);

        if (entry.ReviewBudgetDecision is not null
            && (_mutations is null || !RemoteReviewSettlementPolicy.RestoreReviewBudgetSideEffects(
                task, entry, _mutations, _scanner)))
            return RemoteReviewSettlementReconcileStatus.Repair;
        if (entry.ReviewBudgetDecision is { } budgetDecision
            && entry.CardBudget is { } cardBudget && _timeline is not null)
            CardRoundBudgetReceipt.RecordDispositionOnce(
                _timeline, task.FolderPath, entry.AttemptId, cardBudget,
                budgetDecision.DegradedAspects, CardRoundBudgetAction.DegradeToFollowUp);

        DeliveryFailureEvidence.RecordReview(task.FolderPath, entry.Report);

        if (review.Outcome == ReviewTerminalOutcome.DeliveryMergeConflict && task.State == TaskStates.AutoReview)
        {
            if (_targetMergeConflicts is null) return RemoteReviewSettlementReconcileStatus.Repair;
            _targetMergeConflicts.ApplyAsync(task, review, entry, ownsReviewReport, CancellationToken.None)
                .GetAwaiter().GetResult();
            task = _scanner.FindJob(task.Id, task.WatchPath) ?? task;
        }

        if (entry.Continuation is not null)
        {
            if (_mutations is null || _transitions is null || _timeline is null)
                return RemoteReviewSettlementReconcileStatus.Repair;
            if (!RemoteReviewContinuationProjection.ApplyAsync(
                    task, entry, _scanner, _transitions, _mutations, _timeline, _logger,
                    ownsReviewReport,
                    CancellationToken.None).GetAwaiter().GetResult())
                return ownsReviewReport()
                    ? RemoteReviewSettlementReconcileStatus.Repair
                    : RemoteReviewSettlementReconcileStatus.DeferredOwnership;
            task = _scanner.FindJob(task.Id, task.WatchPath) ?? task;
        }

        // The scan behind this tick can be older than the lane: a concern or
        // finding reissue may have moved the card since (AGT-3091). Re-read it
        // only when the restore would write, so a settled card costs nothing.
        if (RemoteReviewSettlementPolicy.WouldRestoreDeliverySidecar(task, entry))
        {
            task = _scanner.FindJob(task.Id, task.WatchPath) ?? task with { State = string.Empty };
            RemoteReviewSettlementPolicy.RestoreDeliverySidecar(task, entry);
        }
        if (entry.Delivery is null
            && !RemoteReviewSettlementPolicy.IsBatchDeferredPass(entry)
            && AutoReviewResumePolicy.IsAdmissibleOutcome(review.Outcome)
            && string.Equals(task.State, TaskStates.AutoReview, StringComparison.Ordinal))
            return RemoteReviewSettlementReconcileStatus.Repair;

        if (entry.RepairReason is not null) return RemoteReviewSettlementReconcileStatus.Repair;
        if (entry.EvidenceComplete && !File.Exists(Path.Combine(task.FolderPath,
                RemoteReviewReportEvidence.EvidenceFileName(review.AttemptId))))
            return RemoteReviewSettlementReconcileStatus.Repair;
        if (entry.EvidenceComplete
            && (entry.ChangeSize is null || entry.ChangeSize.ShouldRemeasure(DateTime.UtcNow)))
            RecordChangeSize(task, review, entry);
        if (!entry.EvidenceComplete && entry.NextEvidenceAttemptUtc <= DateTime.UtcNow)
            _queue.Enqueue(new RemoteReviewEvidenceProjectionRequest(
                review.AttemptId, review.TaskKey, review, entry.Report,
                RemoteReviewReportEvidence.EvidenceFileName(review.AttemptId),
                entry.ReportSha256, accepted.ReceivedAt, DateTime.UtcNow));
        if (review.Outcome == ReviewTerminalOutcome.InfrastructureFailure
            && string.Equals(task.State, TaskStates.AutoReview, StringComparison.Ordinal)
            && !_authority.HasScheduledReviewInfrastructureRetry(review.AttemptId))
            return RemoteReviewSettlementReconcileStatus.Repair;
        return entry.EvidenceComplete
            ? RemoteReviewSettlementReconcileStatus.Complete
            : RemoteReviewSettlementReconcileStatus.PendingEvidence;
    }
}
