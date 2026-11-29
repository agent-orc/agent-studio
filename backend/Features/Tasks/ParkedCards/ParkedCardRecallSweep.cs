using AgentStudio.Git;

using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Watcher;

namespace AgentStudio.Tasks;

/// <summary>Rechecks parked blockers and retries an eligible watchdog park on the background tick.</summary>
public sealed class ParkedCardRecallSweep : IAiOperatorEffect
{
    private readonly TaskScannerService _scanner;
    private readonly IParkedBlockerProbe _probe;
    private readonly TimelineLog? _timeline;
    private readonly GitService? _git;
    private readonly ILogger<ParkedCardRecallSweep> _logger;
    private readonly TimeProvider _clock;
    private readonly AutoReviewStrandingWatchdog? _reviewRetry;
    private readonly AttemptAuthorityService? _attempts;
    private readonly StallInterventionStore? _interventions;
    private readonly AiOperatorDecisionGateway? _decisions;

    public ParkedCardRecallSweep(
        TaskScannerService scanner,
        IParkedBlockerProbe probe,
        ILogger<ParkedCardRecallSweep> logger,
        TimelineLog? timeline = null,
        GitService? git = null,
        TimeProvider? clock = null,
        AutoReviewStrandingWatchdog? reviewRetry = null,
        AttemptAuthorityService? attempts = null,
        StallInterventionStore? interventions = null,
        AiOperatorDecisionGateway? decisions = null)
    {
        _scanner = scanner;
        _probe = probe;
        _logger = logger;
        _timeline = timeline;
        _git = git;
        _clock = clock ?? TimeProvider.System;
        _reviewRetry = reviewRetry;
        _attempts = attempts;
        _interventions = interventions;
        _decisions = decisions;
    }

    public string Decider => AiOperatorDeciders.ParkedReviewRecall;

    /// <summary>
    /// Evaluates every parked card once. Returns one entry per parked card,
    /// including the ones that stay blocked, so callers and tests can assert the
    /// full picture rather than re-deriving it from the markers.
    /// </summary>
    public IReadOnlyList<ParkedCardRecall> Sweep(CancellationToken ct = default) => SweepCore(null, ct);

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        var candidates = new List<TaskInfo>();
        SweepCore(candidates, ct);
        if (candidates.Count == 0 || _decisions is null || _reviewRetry is null
            || _attempts is null || _interventions is null) return;
        var parks = _interventions.All().Where(record => record.Kind == HumanReviewEscalationCategories.AutoReviewStranded)
            .SelectMany(record => record.AffectedCards.Select(card => (card, record)))
            .ToLookup(item => (item.record.Project, item.card), item => item.record);
        foreach (var task in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var facts = ReadRetryFacts(task, parks[(task.ProjectName, task.Id)]);
                if (facts is null) continue;
                var payload = new AiOperatorDecisionPayload(Decider,
                    AiOperatorDecisionGateway.FactsSubjectKey(Decider, task.Id, facts), ParkedReviewRecall: facts);
                if (_decisions.Preview(payload).Disposition == AiOperatorDisposition.Hold) continue;
                var submission = _decisions.Submit(new AiOperatorDecisionRequest(task.ProjectName, task.Id,
                    task.State, payload, Period: null, facts.RunAttemptId, facts.RunFence, facts.RunAuthorityEpoch));
                if (submission.MonolithDecision is { } decision && AllowsRecall(decision))
                    await ApplyRecallAsync(task.ProjectName, task.Id, facts, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "parked-card-recall: review retry failed for {Project}/{JobId}",
                    task.ProjectName, task.Id);
            }
        }
    }

    public Task ApplyAsync(AiOperatorApplication application, CancellationToken ct)
    {
        if (!AllowsRecall(application.Decision)
            || application.Payload.ParkedReviewRecall is not { } facts
            || application.ExpectedSourceState != TaskStates.Escalated
            || application.AuthorityAttemptId != facts.RunAttemptId
            || application.AuthorityFence != facts.RunFence
            || application.AuthorityEpoch != facts.RunAuthorityEpoch
            || application.Payload.SubjectKey != AiOperatorDecisionGateway.FactsSubjectKey(Decider, application.TaskId, facts))
            throw new InvalidDataException("The parked review recall receipt does not match its subject.");

        return ApplyRecallAsync(application.ProjectId, application.TaskId, facts, ct);
    }

    private bool AllowsRecall(AiOperatorDecision decision)
        => decision.Decider == Decider && decision is
            { Disposition: AiOperatorDisposition.Act, Autonomy: AutonomyClass.A1, Effect: AiOperatorEffects.ReturnToAutoReview };

    private async Task ApplyRecallAsync(string project, string id, ParkedReviewRecallFacts frozen, CancellationToken ct)
    {
        var watchPath = _scanner.GetWatchPaths().FirstOrDefault(entry => entry.Name == project)?.Path;
        var task = watchPath is null ? null : _scanner.FindJob(id, watchPath);
        if (task is null || _reviewRetry is null || _interventions is null || _attempts is null)
            throw new OrchestrationSourceStateMismatchException(task?.State);

        var parks = _interventions.All().Where(record => record.Kind == HumanReviewEscalationCategories.AutoReviewStranded
            && record.Project == project && record.AffectedCards.Contains(id));
        if (ReadRetryFacts(task, parks) != frozen)
            throw new OrchestrationSourceStateMismatchException(task.State);

        // The retry writer independently fences the lane, task file and
        // current attempt before restoring the exact immutable delivery.
        var result = await _reviewRetry.RetryParkedReviewAsync(task, ct);
        if (!result.Started && result.Reason != "review-attempt-could-not-start")
            throw new InvalidOperationException($"Parked review recall failed for {task.TaskKey}: {result.Reason}.");
    }

    private ParkedReviewRecallFacts? ReadRetryFacts(TaskInfo task, IEnumerable<StallInterventionRecord> parks)
    {
        if (task.State != TaskStates.Escalated || _attempts is null
            || ParkedBlockerMarker.TryRead(task.FolderPath, _logger) is not { } record
            || !ParkedCardRecallPolicy.HasMachineRetryCondition(record))
            return null;

        var context = BuildContext(task, repositoryRoot: null);
        if (string.IsNullOrWhiteSpace(context.TaskKey)) return null;
        var projection = _attempts.GetTaskProjection(context.TaskKey);
        if (projection.CurrentRunAttempt is not { State: AttemptLifecycleState.Completed,
                ResultSha: { } resultSha, ResultEnvelope: not null } run) return null;

        var review = projection.CurrentReviewAttempt;
        return new ParkedReviewRecallFacts(run.AttemptId, run.LastFence, run.AuthorityEpoch, resultSha, review?.AttemptId,
            ParkedCardRecallPolicy.UnusedRetryReceiptId(parks, run.AttemptId, resultSha, review?.AttemptId,
                task.EnteredLaneAt, task.TaskJsonWriteTicks),
            BlockerResolved: Evaluate(record, task, repositoryRoot: null, _clock.GetUtcNow().UtcDateTime)
                .Status == ParkedBlockerStatuses.Recallable
                && review?.State is not (AttemptLifecycleState.Pending or AttemptLifecycleState.Leased),
            HasHumanHold: task.PendingIntent is not null || task.PickupHold is not null,
            HasRetryBudget: review?.Outcome != ReviewTerminalOutcome.InfrastructureFailure
                || _attempts.HasReviewInfrastructureRetryBudget(review.AttemptId));
    }

    private IReadOnlyList<ParkedCardRecall> SweepCore(List<TaskInfo>? candidates, CancellationToken ct)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var results = new List<ParkedCardRecall>();
        // One resolution per project, not per card: the lookup walks the watch
        // paths and can shell out to git, and this runs on the request path of
        // GET /api/parked-cards as well as on the timer.
        var repositoryRoots = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var task in _scanner.ScanAllAutomationJobs())
        {
            ct.ThrowIfCancellationRequested();
            if (!ParkedBlockerCatalog.IsParkedLane(task.State)) continue;
            if (string.IsNullOrWhiteSpace(task.FolderPath)) continue;

            // A card parked before this feature existed has no marker. Backfill
            // one from the lane-entry stamp so legacy parks age visibly instead
            // of staying invisible - the AGT-2220 card itself is in this class.
            var stored = ParkedBlockerMarker.TryRead(task.FolderPath, _logger);
            var record = stored
                ?? ParkedBlockerCatalog.Build(task.State, reason: null, parkedAt: task.EnteredLaneAt)!;

            var evaluation = Evaluate(record, task, ResolveRepositoryRoot(task, repositoryRoots), now);
            var announced = ParkedCardRecallPolicy.ShouldAnnounce(record, evaluation);
            var recall = ParkedCardRecallPolicy.Decide(ToCandidate(task), record, evaluation, now);

            var machineRetry = ParkedCardRecallPolicy.HasMachineRetryCondition(record);
            if (machineRetry && recall.IsRecallable)
                candidates?.Add(task);
            if (announced) Announce(task, recall, machineRetry);

            var folded = ParkedCardRecallPolicy.Fold(record, evaluation, announced, now);
            if (ParkedCardRecallPolicy.NeedsPersist(stored, folded))
                ParkedBlockerMarker.Write(task.FolderPath, folded, _logger);

            results.Add(recall);
        }

        return results;
    }

    private ParkedBlockerEvaluation Evaluate(
        ParkedBlockerRecord record, TaskInfo task, string? repositoryRoot, DateTime now)
    {
        try
        {
            return _probe.Evaluate(record.Condition, BuildContext(task, repositoryRoot), now);
        }
        catch (Exception ex)
        {
            // A probe fault must never drop the card out of the report: an
            // unreported parked card is the failure mode this sweep exists to
            // remove.
            _logger.LogWarning(ex,
                "parked-card-recall: probe failed for {Project}/{JobId} (condition={Kind})",
                task.ProjectName, task.Id, record.Condition.Kind);
            return new ParkedBlockerEvaluation
            {
                Status = ParkedBlockerStatuses.Undeterminable,
                At = now,
                Detail = "The blocker condition could not be evaluated on this pass.",
            };
        }
    }

    private string? ResolveRepositoryRoot(TaskInfo task, Dictionary<string, string?> memo)
    {
        var key = task.WatchPath ?? string.Empty;
        if (memo.TryGetValue(key, out var cached)) return cached;

        string? root = null;
        try { root = _git?.ResolveRepoRootForWatchPath(task.WatchPath); }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "parked-card-recall: optional repository-root resolution for the blocker context.");
        }

        memo[key] = root;
        return root;
    }

    private static ParkedBlockerContext BuildContext(TaskInfo task, string? repositoryRoot)
    {
        var taskBranch = task.Provenance?.Branch;
        if (string.IsNullOrWhiteSpace(taskBranch))
            taskBranch = task.Commits.Select(commit => commit.Branch).FirstOrDefault(b => !string.IsNullOrWhiteSpace(b));

        return new ParkedBlockerContext(
            repositoryRoot,
            string.IsNullOrWhiteSpace(taskBranch) ? null : taskBranch,
            TaskIntegrationBranch.Name(task.IntegrationBranch),
            !string.IsNullOrWhiteSpace(task.Key) ? task.Key : task.TaskKey);
    }

    private static ParkedCardCandidate ToCandidate(TaskInfo task)
        => new(task.ProjectName, task.Id, task.TaskKey, task.Title, task.State, task.EnteredLaneAt);

    private void Announce(TaskInfo task, ParkedCardRecall recall, bool machineRetry)
    {
        var days = Math.Round(recall.ParkedForSeconds / 86400d, 1);
        try
        {
            _timeline?.Append(
                task.FolderPath,
                TimelineEventKinds.ParkedBlockerResolved,
                TimelineActors.System,
                summary: machineRetry
                    ? $"Parked blocker resolved after {days}d. Review retry is available for the same delivery. {recall.Detail}"
                    : $"Parked blocker resolved after {days}d - ready for a human to re-queue: {recall.Detail}",
                details: new Dictionary<string, string>
                {
                    ["lane"] = recall.Lane,
                    ["blockerType"] = recall.BlockerType,
                    ["conditionKind"] = recall.ConditionKind,
                    ["parkedForSeconds"] = recall.ParkedForSeconds
                        .ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["detail"] = recall.Detail,
                });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "parked-card-recall: failed to append the recall ledger row for {Project}/{JobId}",
                task.ProjectName, task.Id);
        }

        _logger.LogInformation(
            "parked-card-recall: {Project}/{JobId} is recallable after {Days}d in {Lane} ({BlockerType}): {Detail}",
            task.ProjectName, task.Id, days, recall.Lane, recall.BlockerType, recall.Detail);
    }
}
