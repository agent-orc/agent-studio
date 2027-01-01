using AgentStudio.Git;
using AgentStudio.DecisionRecords;
using AgentStudio.Gates;
using AgentStudio.OrchestrationDecisions;

using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Watcher;

namespace AgentStudio.Tasks;

/// <summary>Rechecks parked blockers and dispatches eligible automatic recalls on the background tick.</summary>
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
    private readonly IConfiguration? _configuration;
    private readonly TaskRunnerService? _runner;
    private readonly MonolithOrchestrationStore? _orchestration;
    private readonly StudioDecisionStore? _ownerDecisions;
    private readonly PickupLockFile? _pickupLock;
    private readonly BatchIsolationGuard? _isolation;
    private readonly ParkedCardAutoRecall? _receipts;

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
        AiOperatorDecisionGateway? decisions = null,
        IConfiguration? configuration = null,
        TaskRunnerService? runner = null,
        MonolithOrchestrationStore? orchestration = null,
        StudioDecisionStore? ownerDecisions = null,
        PickupLockFile? pickupLock = null,
        BatchIsolationGuard? isolation = null)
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
        _configuration = configuration;
        _runner = runner;
        _orchestration = orchestration;
        _ownerDecisions = ownerDecisions;
        _pickupLock = pickupLock;
        _isolation = isolation;
        _receipts = timeline is null ? null : new ParkedCardAutoRecall(timeline, scanner);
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
        var mode = ParkedCardAutoRecall.Mode(_configuration);
        var candidates = new List<TaskInfo>();
        SweepCore(candidates, ct);
        if (mode == StallInterventionModes.Off || _decisions is null || _attempts is null || _receipts is null)
            return;

        foreach (var task in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var observed = ReadRecallFacts(task);
                if (observed is null) continue;
                var facts = observed.Value.Facts;
                var payload = new AiOperatorDecisionPayload(Decider,
                    AiOperatorDecisionGateway.FactsSubjectKey(Decider, task.Id, facts), ParkedReviewRecall: facts);
                var preview = _decisions.Preview(payload);
                if (!AllowsRecall(preview)) continue;
                if (mode == StallInterventionModes.Observe)
                {
                    await ApplyRecallAsync(task.ProjectName, task.Id, facts, preview, mode, ct);
                    continue;
                }
                var submission = _decisions.Submit(new AiOperatorDecisionRequest(task.ProjectName, task.Id,
                    task.State, payload, Period: null, facts.RunAttemptId, facts.RunFence, facts.RunAuthorityEpoch));
                if (submission.MonolithDecision is { } decision && AllowsRecall(decision))
                    await ApplyRecallAsync(task.ProjectName, task.Id, facts, decision, mode, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "parked-card-recall: retry failed for {Project}/{JobId}",
                    task.ProjectName, task.Id);
            }
        }
    }

    public Task ApplyAsync(AiOperatorApplication application, CancellationToken ct)
    {
        if (!AllowsRecall(application.Decision)
            || application.Payload.ParkedReviewRecall is not { } facts
            || !ParkedBlockerCatalog.IsParkedLane(application.ExpectedSourceState)
            || application.ExpectedSourceState != facts.SourceState
            || application.AuthorityAttemptId != facts.RunAttemptId
            || application.AuthorityFence != facts.RunFence
            || application.AuthorityEpoch != facts.RunAuthorityEpoch
            || application.Payload.SubjectKey != AiOperatorDecisionGateway.FactsSubjectKey(Decider, application.TaskId, facts))
            throw new OrchestrationSourceStateMismatchException(application.ExpectedSourceState);

        return ApplyRecallAsync(application.ProjectId, application.TaskId, facts, application.Decision,
            StallInterventionModes.Act, ct);
    }

    private bool AllowsRecall(AiOperatorDecision decision)
        => decision.Decider == Decider && decision is
            { Disposition: AiOperatorDisposition.Act, Autonomy: AutonomyClass.A1,
                Effect: AiOperatorEffects.ReturnToAutoReview or AiOperatorEffects.StartContinuation };

    private async Task ApplyRecallAsync(string project, string id, ParkedReviewRecallFacts frozen,
        AiOperatorDecision decision, string mode, CancellationToken ct)
    {
        // Serialize the budget check, receipt and owning action with other
        // recalls and with runner claims and completion.
        await LeaseEndpoints.ClaimGate.WaitAsync(ct);
        try
        {
            var watchPath = _scanner.GetWatchPaths().FirstOrDefault(entry => entry.Name == project)?.Path;
            var task = watchPath is null ? null : _scanner.FindJob(id, watchPath);
            if (task is null || _receipts is null || _decisions is null || frozen.CauseKey is not { } causeKey)
                throw new OrchestrationSourceStateMismatchException(task?.State);

            if (mode == StallInterventionModes.Act
                && (_receipts.HasReceipt(task, causeKey, ParkedCardAutoRecall.Sent)
                    || _receipts.HasReceipt(task, causeKey, ParkedCardAutoRecall.Saved)))
                return;

            var observed = ReadRecallFacts(task);
            if (ParkedCardAutoRecall.Mode(_configuration) != mode || observed is null
                || observed.Value.Facts != frozen || !frozen.BlockerResolved
                || frozen.HasHumanHold || !frozen.HasRetryBudget
                || _decisions.Preview(new AiOperatorDecisionPayload(Decider, decision.SubjectKey,
                    ParkedReviewRecall: frozen)).Effect != decision.Effect)
                throw new OrchestrationSourceStateMismatchException(task.State);

            var (_, record, evaluation) = observed.Value;
            var now = _clock.GetUtcNow().UtcDateTime;
            if (mode == StallInterventionModes.Observe)
            {
                if (_receipts.HasReceipt(task, causeKey, ParkedCardAutoRecall.WouldSend)) return;
                _receipts.Record(task, causeKey, decision.Effect, ParkedCardAutoRecall.WouldSend,
                    record, evaluation, now);
                return;
            }

            // Persist the dispatch before the mutation. A restart during an
            // ambiguous write must never send a second round for this park.
            _receipts.Record(task, causeKey, decision.Effect, ParkedCardAutoRecall.Dispatching,
                record, evaluation, now);
            string status;
            string outcome;
            try
            {
                if (decision.Effect == AiOperatorEffects.ReturnToAutoReview)
                {
                    var result = await _reviewRetry!.RetryParkedReviewAsync(task, ct);
                    status = result.Started ? ParkedCardAutoRecall.Sent : ParkedCardAutoRecall.Failed;
                    outcome = result.Reason;
                }
                else
                {
                    var result = await _runner!.ContinueJobAsync(task.Id,
                        ParkedCardAutoRecall.RoundText(record, evaluation), task.WatchPath,
                        mode: ContinueModes.Continue, author: ParkedCardAutoRecall.Actor, ct: ct,
                        reason: "parked-card-recall", triggeredBy: ParkedCardAutoRecall.Actor, operationId: causeKey);
                    status = result.Status switch
                    {
                        "queued" => ParkedCardAutoRecall.Sent,
                        "saved" => ParkedCardAutoRecall.Saved,
                        _ => ParkedCardAutoRecall.Failed,
                    };
                    outcome = result.Status;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var current = _scanner.FindJob(id, watchPath);
                if (current is not null)
                    _receipts.Record(current, causeKey, decision.Effect, ParkedCardAutoRecall.Failed,
                        record, evaluation, now, "The owning operation failed; inspect the card before retrying.");
                throw;
            }

            var refreshed = _scanner.FindJob(id, watchPath)
                ?? throw new OrchestrationSourceStateMismatchException(null);
            _receipts.Record(refreshed, causeKey, decision.Effect, status, record, evaluation, now, outcome);
            if (status == ParkedCardAutoRecall.Failed)
                throw new InvalidOperationException($"Parked recall failed for {task.TaskKey}: {outcome}.");
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }
    }

    private (ParkedReviewRecallFacts Facts, ParkedBlockerRecord Record, ParkedBlockerEvaluation Evaluation)?
        ReadRecallFacts(TaskInfo task)
    {
        if (!ParkedBlockerCatalog.IsParkedLane(task.State) || _attempts is null || _receipts is null
            || ParkedBlockerMarker.TryRead(task.FolderPath, _logger) is not { } record
            || record.Lane != task.State || !ParkedCardRecallPolicy.HasAutomaticCondition(record))
            return null;

        var reviewRetry = record.Condition.Kind == ParkedBlockerConditionKinds.ReviewRetryAvailable;
        if (reviewRetry && (_reviewRetry is null || _interventions is null)
            || !reviewRetry && (_runner is null || !_runner.QueuesFollowUp(task)))
            return null;

        var context = BuildContext(task, reviewRetry ? null : ResolveRepositoryRoot(task, new()));
        if (string.IsNullOrWhiteSpace(context.TaskKey)) return null;
        var projection = _attempts.GetTaskProjection(context.TaskKey);
        var run = projection.CurrentRunAttempt;
        var review = projection.CurrentReviewAttempt;
        var causeKey = ParkedCardAutoRecall.CauseKey(task, record);
        var evaluation = Evaluate(record, task, context.RepositoryRoot, _clock.GetUtcNow().UtcDateTime);
        var parks = reviewRetry ? _interventions!.All().Where(item =>
            item.Kind == HumanReviewEscalationCategories.AutoReviewStranded
            && item.Project == task.ProjectName && item.AffectedCards.Contains(task.Id)) : [];
        var unused = reviewRetry && run is { State: AttemptLifecycleState.Completed,
            ResultSha: { } sha, ResultEnvelope: not null }
            ? ParkedCardRecallPolicy.UnusedRetryReceiptId(parks, run.AttemptId, sha,
                review?.AttemptId, task.EnteredLaneAt, task.TaskJsonWriteTicks)
            : null;

        var facts = new ParkedReviewRecallFacts(run?.AttemptId ?? task.Id, run?.LastFence ?? 0,
            run?.AuthorityEpoch ?? 0, run?.ResultSha ?? "", review?.AttemptId, unused,
            BlockerResolved: evaluation.Status == ParkedBlockerStatuses.Recallable,
            HasHumanHold: HasHumanHold(task, record)
                || run?.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased
                || review?.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased
                || _receipts.HasReceipt(task, causeKey, ParkedCardAutoRecall.Dispatching),
            HasRetryBudget: (!reviewRetry || review?.Outcome != ReviewTerminalOutcome.InfrastructureFailure
                || _attempts.HasReviewInfrastructureRetryBudget(review.AttemptId))
                && _receipts.HasBudget(task.ProjectName, _clock.GetUtcNow().UtcDateTime),
            ConditionKind: record.Condition.Kind, CauseKey: causeKey, SourceState: task.State,
            TaskWriteTicks: task.TaskJsonWriteTicks);
        return (facts, record, evaluation);
    }

    private bool HasHumanHold(TaskInfo task, ParkedBlockerRecord record)
    {
        if (task.PendingIntent is not null || task.PickupHold is not null
            || ParkedBlockerCatalog.RequiresDecisionCard(record.BlockerType)
            || record.NeedsInputFile is not null
            || record.Decision is { Stated: true } or { Options.Count: > 0 }
                or { Documents.Count: > 0 } or { DecisionCardKey: not null }
            || _pickupLock?.HasLiveOwner(task.FolderPath) == true
            || _isolation?.Find(task) is not null
            || _orchestration?.OpenLaneDecisionIds(task.ProjectName, task.Id).Count > 0)
            return true;

        var key = AutoReviewStrandingWatchdog.CardKey(task);
        if (_ownerDecisions?.List("card", key).Any(item => item.Status == StudioDecisionStatuses.Open) == true)
            return true;
        var active = _runner?.GetStatus().Projects.GetValueOrDefault(task.ProjectName);
        if (active?.ActiveJobId == task.Id || active?.ActiveRuns.Any(run => run.JobId == task.Id) == true)
            return true;

        return _scanner.ScanAllAutomationJobs().Any(card =>
            card.WatchPath == task.WatchPath && TaskKinds.IsDecision(card.Kind)
            && card.Decision is { } owner && DecisionStatuses.IsOpen(owner.Status)
            && (owner.AppliesTo.Contains(key, StringComparer.OrdinalIgnoreCase)
                || owner.Dependants.Contains(key, StringComparer.OrdinalIgnoreCase)
                || task.References?.DependsOn.Any(edge =>
                    string.Equals(edge.Key, card.Key ?? card.Id, StringComparison.OrdinalIgnoreCase)) == true));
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
            if (ParkedCardRecallPolicy.HasAutomaticCondition(record) && recall.IsRecallable)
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
                    : $"Parked blocker resolved after {days}d. The owning retry path is available. {recall.Detail}",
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
