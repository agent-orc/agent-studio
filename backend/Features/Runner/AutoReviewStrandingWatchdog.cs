using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Watcher;

namespace AgentStudio.Runner;

/// <summary>Recovers cards that have no owner left in Auto Review.</summary>
public sealed class AutoReviewStrandingWatchdog : BackgroundService
{
    /// <summary>The watchdog decides once per tick, so a park lands up to one interval after it is due.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public const int DefaultThresholdMinutes = 30;
    public const int DefaultRetryOverdueMinutes = 5;
    private const string TestReportUnavailable = "TestReportUnavailable";

    private readonly TaskScannerService _scanner;
    private readonly AttemptAuthorityService _authority;
    private readonly ReviewAttemptTaskLifecycleService _reviews;
    private readonly BatchGateStore _batches;
    private readonly BatchGatePilotService _batchPilot;
    private readonly ProjectSettingsService _settings;
    private readonly PipelineExecutionLog _pipeline;
    private readonly AutoReviewPostProcessingQueue _queue;
    private readonly TaskTransitionService _transitions;
    private readonly AutoReviewDeliveryResumeService _resume;
    private readonly HumanReviewEscalation _escalation;
    private readonly StallInterventionStore _records;
    private readonly StallInterventionReceipts _receipts;
    private readonly IConfiguration _configuration;
    private readonly RemoteDeliveryIntegrationCoordinator? _integration;
    private readonly V1ReviewExecutorRegistry? _reviewExecutors;
    private readonly IEngineDeliveryIntegration? _engine;
    private readonly EngineReportReviewService? _reportReviews;
    private readonly ILogger<AutoReviewStrandingWatchdog> _logger;
    private readonly TimeProvider _time;
    private readonly TimelineLog? _timeline;
    private readonly ReviewInfrastructureRetryScheduler? _retryScheduler;

    public AutoReviewStrandingWatchdog(TaskScannerService scanner, AttemptAuthorityService authority,
        ReviewAttemptTaskLifecycleService reviews, BatchGateStore batches, BatchGatePilotService batchPilot,
        ProjectSettingsService settings,
        PipelineExecutionLog pipeline, AutoReviewPostProcessingQueue queue, TaskTransitionService transitions,
        AutoReviewDeliveryResumeService resume, HumanReviewEscalation escalation,
        StallInterventionStore records, StallInterventionReceipts receipts, IConfiguration configuration,
        ILogger<AutoReviewStrandingWatchdog> logger,
        RemoteDeliveryIntegrationCoordinator? integration = null,
        V1ReviewExecutorRegistry? reviewExecutors = null, TimeProvider? time = null,
        IEngineDeliveryIntegration? engine = null,
        EngineReportReviewService? reportReviews = null, TimelineLog? timeline = null,
        ReviewInfrastructureRetryScheduler? retryScheduler = null)
    {
        _scanner = scanner;
        _authority = authority;
        _reviews = reviews;
        _batches = batches;
        _batchPilot = batchPilot;
        _settings = settings;
        _pipeline = pipeline;
        _queue = queue;
        _transitions = transitions;
        _resume = resume;
        _escalation = escalation;
        _records = records;
        _receipts = receipts;
        _configuration = configuration;
        _integration = integration;
        _reviewExecutors = reviewExecutors;
        _engine = engine;
        _reportReviews = reportReviews;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _timeline = timeline;
        _retryScheduler = retryScheduler;
    }

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        // The liveness floor applies in both modes. Record the active review
        // profile so the intervention names the owner that lost the card.
        var reviewMode = MonolithTransitionSwitch.For(_configuration, "ReviewReport");
        var threshold = Threshold(_configuration);
        var now = _time.GetUtcNow().UtcDateTime;
        var reviewHostHold = TaskLiveStatusProjection.ReviewHostHold(
            _reviewExecutors?.LatestReviewHostTelemetry(now));
        var pending = _batches.ListPending();
        var manifests = _batches.ListManifests();
        var activeBatchMembers = manifests
            .Where(manifest => IsActiveManifest(_batches, manifest))
            .SelectMany(manifest => manifest.Members.Select(member =>
                BatchMemberKey(member)))
            .ToHashSet(StringComparer.Ordinal);
        var interventions = _records.All().ToList();
        var count = await RecoverReportReviewsAsync(interventions, now, ct);
        foreach (var card in _scanner.ScanAllAutomationJobs().Where(item =>
                     item.State == TaskStates.AutoReview && !item.Fixture))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var key = CardKey(card);
                var projection = _authority.GetTaskProjection(key);
                var run = projection.CurrentRunAttempt;
                var currentReview = ReviewForCurrentDelivery(projection.CurrentReviewAttempt, run);
                // Missing-attempt recovery already owns this run through its plan backoff and park.
                if (currentReview is null && run is not null && _authority.PlanFailure(run.AttemptId) is not null)
                    continue;
                var hostCapacityHeld = (_queue.PositionOf(card.ProjectName, card.Id) is not null
                        || _queue.WaitStateOf(card.ProjectName, card.Id) is not null
                        || currentReview is { State: AttemptLifecycleState.Pending or AttemptLifecycleState.Leased })
                    && reviewHostHold is not null;
                var writePrefix = $"auto-review-stranding:{card.ProjectName}:{key}:{card.EnteredLaneAt.Ticks}:";
                var previous = interventions.Where(item => item.WriteKey.StartsWith(writePrefix, StringComparison.Ordinal)
                    && item.Status == StallInterventionStatuses.Verified).ToArray();
                var latest = previous.LastOrDefault();
                var lastUndo = interventions.Where(item => item.Kind == "auto-review-stranded"
                        && item.Project == card.ProjectName && item.AffectedCards.Contains(card.Id)
                        && item.Status == StallInterventionStatuses.Undone
                        && item.RunAttemptId == run?.AttemptId
                        && item.DeliveryResultSha == run?.ResultSha
                        && item.ReviewAttemptId == currentReview?.AttemptId
                        && item.UndoneAtUtc <= now)
                    .Max(item => item.UndoneAtUtc);
                var lastBatchEvent = run is null ? null : manifests
                    .Where(manifest => manifest.Scope.Project == card.ProjectName
                        && manifest.Members.Any(member => IsSubjectForDelivery(member, card.ProjectName, key, run)))
                    .Select(manifest => Directory.Exists(Path.Combine(_batches.BatchDirectory(manifest.BatchId), "state"))
                        ? (DateTime?)_batches.LatestState(manifest.BatchId).RecordedAtUtc.UtcDateTime : null)
                    .Max();
                var restoredOwnerLoss = interventions
                    .Where(item => item.Kind == "auto-review-stranded"
                        && item.Status == StallInterventionStatuses.Undone
                        && item.Project == card.ProjectName && item.AffectedCards.Contains(card.Id)
                        && item.RunAttemptId == run?.AttemptId
                        && item.ReviewAttemptId == currentReview?.AttemptId)
                    .Select(item => item.OwnerLostAtUtc).OfType<DateTime>()
                    .DefaultIfEmpty().Max();
                var withoutOwner = TimeWithoutOwner(now, card.EnteredLaneAt, run, currentReview,
                    lastBatchEvent, latest?.DecidedAtUtc,
                    restoredOwnerLoss == default ? null : restoredOwnerLoss);
                var gateJournal = IntegrationGateJournal.Read(card.FolderPath) is not null;
                var gateHostWait = gateJournal ? null : GateHostWait(card, run);
                if (gateHostWait is { } hostWait)
                    withoutOwner = now - hostWait.Since.UtcDateTime;
                var infraFailure = currentReview is
                    { State: AttemptLifecycleState.Failed, Outcome: ReviewTerminalOutcome.InfrastructureFailure };
                var waitingCapability = TaskModes.IsReportOnly(card.Mode)
                    ? _pipeline.Read(card.FolderPath)?.Steps
                        .FirstOrDefault(step => step.StepId == PipelineCatalogue.RequirementFitStepId
                            && step.Status == PipelineStepStatus.Pending
                            && step.Reason?.StartsWith("waiting for a host with ", StringComparison.Ordinal) == true)
                        ?.Reason?["waiting for a host with ".Length..]
                    : null;
                var waitingHostAvailable = waitingCapability is not null
                    && _reviewExecutors?.ListCapabilitySnapshots().Any(snapshot =>
                        snapshot.Status == "active"
                        && snapshot.Capabilities.Any(capability =>
                            capability.Key == waitingCapability && capability.IsFresh
                            && capability.AdvertisedStatus == "ready"
                            && capability.HealthState == "healthy")) == true;
                var facts = new AutoReviewStrandingFacts(withoutOwner, threshold,
                    _pipeline.Read(card.FolderPath)?.Steps.Any(step => step.Status == PipelineStepStatus.Running) == true
                        || _reportReviews?.IsRunning(card) == true
                        || gateJournal
                        // AGT-4694: a delivery parked on a quarantined gate host
                        // keeps the integrating phase, but nothing integrates it.
                        || card.Phase == LifecyclePhases.Integrating && gateHostWait is null
                        // AGT-3883: an engine decision that is still deciding or
                        // integrating owns the card, however long its gate runs.
                        || withoutOwner > threshold && EngineIntegration(card, currentReview) is
                            { State: EngineDeliveryIntegrationState.Running },
                    currentReview?.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased,
                    pending.Any(item => IsPendingForDelivery(item, card.ProjectName, key,
                        run, currentReview?.AttemptId))
                        || run is not null && activeBatchMembers.Contains(
                            BatchMemberKey(card.ProjectName, key, run.AttemptId, run.ResultSha)),
                    card.PendingIntent is not null
                        || CauseWaitMarker.TryRead(card.FolderPath, _logger) is { Probe: false },
                    _queue.PositionOf(card.ProjectName, card.Id) is not null,
                    TaskModes.IsReportOnly(card.Mode),
                    run is { State: AttemptLifecycleState.Completed, ResultEnvelope: not null },
                    currentReview is not null,
                    AutoReviewResumePolicy.IsAdmissibleOutcome(currentReview?.Outcome),
                    latest is null ? null : now - latest.DecidedAtUtc,
                    previous.Any(item => item.Action == AutoReviewStrandingAction.StartStep.ToString()),
                    previous.Any(item => item.Action == AutoReviewStrandingAction.ReenterBatch.ToString()),
                    // A terminal ReviewInfra attempt waiting out its backoff is
                    // owned by ReviewInfrastructureRetryScheduler (AGT-3691).
                    currentReview is null ? null
                        : _authority.ScheduledReviewInfrastructureRetryOverdue(currentReview.AttemptId),
                    CauseWaitMarker.TryRead(card.FolderPath, _logger) is not null,
                    infraFailure,
                    infraFailure && _authority.HasReviewInfrastructureRetryBudget(currentReview!.AttemptId),
                    infraFailure && _authority.HasScheduledReviewInfrastructureRetry(currentReview!.AttemptId),
                    hostCapacityHeld,
                    waitingCapability is not null,
                    waitingHostAvailable,
                    RetryOverdueLimit(_configuration),
                    lastUndo is null ? null : now - lastUndo.Value,
                    GateHostWait: gateHostWait is not null,
                    QueuedIntegration: _integration?.HoldsDelivery(card.ProjectName, card.Id) == true);
                var action = MonolithTransitionAdapter.AutoReviewStranding(facts);
                var route = new AutoReviewBatchRouteFacts(
                    currentReview?.Subject.Plan?.BuildTestDeferredToBatch == true,
                    previous.Any(item => item.Action == AutoReviewStrandingAction.IntegratePerTask.ToString()));
                action = MonolithTransitionAdapter.AutoReviewBatchRoute(action, facts, route);
                if (action == AutoReviewStrandingAction.Leave) continue;
                // A batch can form after the pass snapshot. Recheck before any
                // side effect so formation never races a recovery intervention.
                if (IsBatchMember(_batches, card.ProjectName, key, run, currentReview?.AttemptId)) continue;
                var writeKey = NextWriteKey(writePrefix, interventions);
                var repeated = action == AutoReviewStrandingAction.Escalate
                    && !facts.InfrastructureFailure
                    && (facts.StartedStepBefore || facts.ReenteredBatchBefore);
                repeated |= action == AutoReviewStrandingAction.Escalate && route.IntegratedPerTaskBefore
                    && facts.PassedReview && !route.BuildTestDeferredToBatch;
                var (done, deferred, detail) = gateHostWait is { } waited
                        && action == AutoReviewStrandingAction.Escalate
                    ? (false, false, waited.Reason)
                    : repeated
                    ? (false, false, "The previous automatic recovery did not keep an owner for this card."
                        + (EngineIntegration(card, currentReview) is { } engineState
                            ? $" Per-task integration owned by the engine is {engineState.Describe()}." : ""))
                    : await InterveneAsync(card, action, currentReview, run, ct);
                if (deferred) continue;
                var escalated = false;
                if (!done)
                {
                    // Formation can consume the pending entry while recovery is
                    // running. A closed batch now owns the card, even if the
                    // recovery call did not observe a pending entry itself.
                    if (IsBatchMember(_batches, card.ProjectName, key, run, currentReview?.AttemptId)) continue;
                    var parked = await _escalation.EscalateAsync(card.Id, card.WatchPath,
                        card.ProjectName, HumanReviewEscalationCategories.Environmental,
                        HumanReviewEscalation.FormatReason(HumanReviewEscalationCategories.Environmental,
                            ParkReason(facts, run, currentReview, detail)),
                        ct, expectedSourceState: TaskStates.AutoReview,
                        parkDetail: HumanReviewEscalationCategories.AutoReviewStranded);
                    done = parked.Status == MoveJobStatus.Success;
                    escalated = done;
                }
                interventions.Add(Publish(card, writeKey, action, done, escalated, detail, now,
                    reviewMode, run, currentReview, withoutOwner));
                count++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "auto-review-stranding-intervention-failed task={TaskKey}", card.TaskKey);
            }
        }
        return count;
    }

    public static TimeSpan Threshold(IConfiguration configuration)
        => TimeSpan.FromMinutes(Math.Clamp(
            configuration.GetValue<int?>("AutoReviewStranding:ThresholdMinutes") ?? DefaultThresholdMinutes, 1, 1440));

    /// <summary>
    /// AGT-3848: how long a scheduled review retry that no scheduler tick fired
    /// still owns its card. The scheduler ticks every 15 seconds, so an overdue
    /// retry is ownerless long before the stranding threshold; never above it.
    /// </summary>
    public static TimeSpan RetryOverdueLimit(IConfiguration configuration)
    {
        var limit = TimeSpan.FromMinutes(Math.Clamp(
            configuration.GetValue<int?>("AutoReviewStranding:RetryOverdueMinutes") ?? DefaultRetryOverdueMinutes,
            1, 1440));
        var threshold = Threshold(configuration);
        return limit < threshold ? limit : threshold;
    }

    /// <summary>
    /// AGT-3848: the latest instant the watchdog parks a card whose scheduled
    /// retry came due at <paramref name="dueAt"/> and never started: one tick
    /// after the overdue limit, rounded up to the minute the card names.
    /// </summary>
    public static DateTime ParkOverdueRetryBy(DateTime dueAt, TimeSpan retryOverdueLimit)
    {
        var parkAt = dueAt + retryOverdueLimit + Interval;
        var minute = TimeSpan.TicksPerMinute;
        return new DateTime((parkAt.Ticks + minute - 1) / minute * minute, parkAt.Kind);
    }

    /// <summary>Refreshes the immutable subject before checking current delivery reachability.</summary>
    internal bool PrepareCurrentDelivery(TaskInfo card)
    {
        var run = _authority.GetTaskProjection(CardKey(card)).CurrentRunAttempt;
        if (run is not { State: AttemptLifecycleState.Completed, ResultEnvelope: not null, ResultSha: not null })
            return false;
        var previous = ReviewSubjectStore.Read(card.FolderPath);
        if (previous?.RunAttemptId == run.AttemptId
            && previous.TaskKey == CardKey(card)
            && previous.ImmutableResultRef == run.ResultEnvelope.ImmutableRemoteRef
            && previous.ResultRef == run.ResultEnvelope.ImmutableRemoteRef
            && string.Equals(previous.ResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase)) return true;
        ReviewSubjectStore.Write(card.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = CardKey(card), RunAttemptId = run.AttemptId,
            Project = card.ProjectName, Repository = run.ResultEnvelope.RepositoryUrl ?? string.Empty,
            ResultSha = run.ResultSha, BaseSha = run.ResultEnvelope.BaseSha,
            AttemptChainId = run.Lease?.LeaseId ?? run.AttemptId,
            Executor = run.Lease?.ExecutorId ?? "authority-recovery",
            LeaseId = run.Lease?.LeaseId ?? run.AttemptId, FencingToken = run.LastFence,
            ImmutableResultRef = run.ResultEnvelope.ImmutableRemoteRef,
            ResultRef = run.ResultEnvelope.ImmutableRemoteRef,
            IntegrationBranch = previous?.IntegrationBranch,
            CompletedAtUtc = run.TerminalAt ?? DateTimeOffset.UtcNow,
        });
        _scanner.InvalidateCache();
        return true;
    }

    /// <summary>
    /// AGT-4693: rebuilds the delivery integration queue a restart lost, from
    /// durable card state only: an Auto Review card whose current completed
    /// delivery has a settled review that admits integration (Pass or
    /// IntegrationBranchDefect) and whose delivery settlement still waits for
    /// integration. Deliveries are enqueued oldest first, the order the lane
    /// had before the restart. The enqueue does not wait for the integration;
    /// the queued request owns the card, and the owner that settles the
    /// result (the delivery resume, or the engine decision being applied)
    /// coalesces onto the same delivery or reads its replay.
    /// </summary>
    /// <returns>The number of deliveries this call enqueued.</returns>
    public int RebuildIntegrationQueue(CancellationToken ct = default)
        => RebuildIntegrationQueue(ct, previouslyEnqueuedOnly: false);

    internal int RecoverPreviouslyEnqueuedDeliveries(CancellationToken ct)
        => RebuildIntegrationQueue(ct, previouslyEnqueuedOnly: true);

    private int RebuildIntegrationQueue(CancellationToken ct, bool previouslyEnqueuedOnly)
    {
        if (_integration is null) return 0;
        var monolithOwned = MonolithTransitionSwitch.OwnsAutoReview(_configuration);
        var waiting = new List<(RemoteDeliveryIntegrationRequest Request, RemoteDeliverySettlementRecord Settlement, DateTime EnteredLaneAt)>();
        foreach (var card in _scanner.ScanAllAutomationJobs().Where(item =>
                     item.State == TaskStates.AutoReview && !item.Fixture))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (_integration.HoldsDelivery(card.ProjectName, card.Id)
                    || PendingIntegration(card, _authority, _batches, _settings, monolithOwned) is not { } pending)
                    continue;
                if (previouslyEnqueuedOnly)
                {
                    // A stored wait reason (AGT-5393) is written while the delivery is still queued.
                    var last = IntegrationLaneEvents.Read(card.FolderPath)
                        .LastOrDefault(entry => entry.Kind != RemoteDeliveryIntegrationCoordinator.ConflictPrecheckEvent
                            && entry.Kind != IntegrationLaneWaitReasons.EventKind);
                    if (last is not { Kind: "enqueued" or "agent-round-re-entry" }
                        || last.DeliveredAtUtc != pending.Settlement.DeliveredAtUtc) continue;
                }
                waiting.Add((pending.Request, pending.Settlement, card.EnteredLaneAt));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "auto-review-integration-queue-rebuild-card-failed task={TaskKey}", card.TaskKey);
            }
        }

        var count = 0;
        foreach (var (request, settlement, _) in waiting
                     .OrderBy(item => item.Request.DeliveredAtUtc)
                     .ThenBy(item => item.EnteredLaneAt))
        {
            if (!_integration.TryEnqueueUnlessInFlight(request, discardCompletedReplay: false, out var started,
                discardReplayCompletedBefore: settlement.DiscardCompletedReplay ? settlement.RecordedAtUtc : null))
                continue;
            count++;
            _logger.LogInformation(
                "auto-review-integration-queue-rebuilt project={Project} job={JobId} review={ReviewAttemptId} deliveredAt={DeliveredAt} outcome={Outcome}",
                request.Project, request.JobId, request.ReviewAttemptId, request.DeliveredAtUtc, settlement.Outcome);
            _ = started.ContinueWith(task => _logger.LogWarning(task.Exception,
                    "auto-review-integration-queue-rebuild-integration-failed project={Project} job={JobId}",
                    request.Project, request.JobId),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        return count;
    }

    internal static (RemoteDeliveryIntegrationRequest Request, RemoteDeliverySettlementRecord Settlement)? PendingIntegration(
        TaskInfo card, AttemptAuthorityService authority, BatchGateStore batches,
        ProjectSettingsService settings, bool monolithOwned)
    {
        if (card.State != TaskStates.AutoReview || card.Fixture) return null;
        var key = CardKey(card);
        var projection = authority.GetTaskProjection(key);
        var run = projection.CurrentRunAttempt;
        var review = ReviewForCurrentDelivery(projection.CurrentReviewAttempt, run);
        if (review is not { State: AttemptLifecycleState.Completed }
            || !AutoReviewResumePolicy.IsAdmissibleOutcome(review.Outcome)) return null;
        var settlement = RemoteDeliverySettlementStore.Read(card.FolderPath);
        if (!RemoteDeliverySettlementStore.MatchesAttempt(settlement, review.AttemptId)
            || settlement is not { ShouldIntegrate: true, Stage: RemoteDeliverySettlementStage.IntegrationPending })
            return null;
        // An open gate journal belongs to gate recovery, and a batch to the batch gate.
        if (IntegrationGateJournal.Read(card.FolderPath) is not null
            || IsBatchMember(batches, card.ProjectName, key, run, review.AttemptId)
            || !authority.IsReviewedDeliveryCurrent(review.AttemptId)) return null;
        return (AutoReviewDeliveryResumeService.BuildIntegrationRequest(card, settlement, review, settings, monolithOwned),
            settlement);
    }

    public async Task<MergeIntoIntegrationResult?> IntegrateCurrentDeliveryAsync(TaskInfo card)
    {
        if (card.State != TaskStates.AutoReview || _integration is null
            || !PrepareCurrentDelivery(card)) return null;
        var run = _authority.GetTaskProjection(CardKey(card)).CurrentRunAttempt!;
        var project = _settings.Get(card.ProjectName);
        return await _integration.EnqueueAsync(new RemoteDeliveryIntegrationRequest(
            card.ProjectName, card.Id, card.FolderPath, card.WatchPath,
            TaskIntegrationBranch.Resolve(card, project.IntegrationBranch),
            project.IntegrationStrategy, PipelineTypes.Resolve(card),
            run.TerminalAt ?? DateTimeOffset.UtcNow,
            ReviewedResultSha: run.ResultSha), discardCompletedReplay: true);
    }

    internal string? CurrentDeliveryIdentity(TaskInfo card)
    {
        var run = _authority.GetTaskProjection(CardKey(card)).CurrentRunAttempt;
        return run is { State: AttemptLifecycleState.Completed, ResultSha: not null }
            ? $"{run.AttemptId}:{run.ResultSha}" : null;
    }

    internal string CurrentVerdictIdentity(TaskInfo card)
    {
        var review = _authority.GetTaskProjection(CardKey(card)).CurrentReviewAttempt;
        return review is null ? "unavailable"
            : $"{review.AttemptId}:{review.Outcome}:{review.TestedResultSha ?? review.Subject.ExpectedResultSha}";
    }

    internal IReadOnlyDictionary<string, DeliveryVerdictInput>? ReadDeliveryVerdictInputs()
        => _authority.ReadBoardAuthoritySnapshot().DeliveryVerdicts;

    internal bool HasSupersededVerdict(TaskInfo card) => ReadSupersededVerdict(card) == true;

    internal bool? ReadSupersededVerdict(TaskInfo card, DeliveryVerdictInput? input = null)
    {
        if (input is { } known && (known.Run.AttemptId is null || known.Review.AttemptId is null))
            return false;
        var projection = _authority.GetTaskProjection(CardKey(card));
        // A current ID can outlive a temporarily unreadable archive shard.
        // Match the existing false answer for this pass and retry on the next.
        if (input.HasValue && (projection.CurrentRunAttempt is null || projection.CurrentReviewAttempt is null))
            return null;
        return projection.CurrentRunAttempt is { State: AttemptLifecycleState.Completed, ResultSha: not null } run
            && projection.CurrentReviewAttempt is
                { State: AttemptLifecycleState.Completed or AttemptLifecycleState.Superseded } review
            && (review.State == AttemptLifecycleState.Superseded
                || ReviewForCurrentDelivery(review, run) is null);
    }

    /// <summary>Requests review after the current delivery has integrated.</summary>
    public bool RequestFreshReview(TaskInfo card) => RequestFreshReview(card, null);

    internal bool RequestFreshReview(TaskInfo card, string? expectedDeliveryIdentity)
    {
        if (card.State != TaskStates.AutoReview) return false;
        var projection = _authority.GetTaskProjection(CardKey(card));
        if (expectedDeliveryIdentity is not null
            && (projection.CurrentRunAttempt is not { } run
                || expectedDeliveryIdentity != $"{run.AttemptId}:{run.ResultSha}")) return false;
        if (ReviewForCurrentDelivery(projection.CurrentReviewAttempt, projection.CurrentRunAttempt) is
            { State: AttemptLifecycleState.Pending or AttemptLifecycleState.Leased })
        {
            MarkAwaitingReview(card);
            return true;
        }
        return CreateReview(card, projection.CurrentReviewAttempt, projection.CurrentRunAttempt,
            "delivery-verdict-stale");
    }

    /// <summary>A verdict can recover only the immutable result it reviewed.</summary>
    internal static ReviewAttemptDto? ReviewForCurrentDelivery(ReviewAttemptDto? review, RunAttemptDto? run)
        => run is { State: AttemptLifecycleState.Completed, ResultEnvelope: not null, ResultSha: not null }
            && review is not null
            && string.Equals(review.SourceRunAttemptId, run.AttemptId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(review.Subject.SourceRunAttemptId, run.AttemptId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(review.Subject.ExpectedResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase)
            && (review.State != AttemptLifecycleState.Completed
                || string.Equals(review.TestedResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase))
            ? review : null;

    internal static TimeSpan TimeWithoutOwner(DateTime now, DateTime enteredLaneAt,
        RunAttemptDto? run, ReviewAttemptDto? review, DateTime? lastBatchEvent,
        DateTime? lastIntervention, DateTime? ownerLostBeforeUndo = null)
    {
        var lastOwnerChange = new[] { ownerLostBeforeUndo ?? enteredLaneAt, run?.TerminalAt, review?.TerminalAt,
                lastBatchEvent, lastIntervention }
            .OfType<DateTime>().Max();
        return now > lastOwnerChange ? now - lastOwnerChange : TimeSpan.Zero;
    }

    private async Task<(bool Done, bool Deferred, string Detail)> InterveneAsync(TaskInfo card,
        AutoReviewStrandingAction action, ReviewAttemptDto? review, RunAttemptDto? run,
        CancellationToken ct)
    {
        if (action == AutoReviewStrandingAction.StartStep)
        {
            if (review is { State: AttemptLifecycleState.Failed,
                    Outcome: ReviewTerminalOutcome.InfrastructureFailure })
            {
                var current = _authority.GetTaskProjection(CardKey(card));
                if (current.CurrentReviewAttempt?.AttemptId != review.AttemptId
                    || ReviewForCurrentDelivery(current.CurrentReviewAttempt, current.CurrentRunAttempt) is null
                    || _authority.HasScheduledReviewInfrastructureRetry(review.AttemptId))
                    return (false, true, "The review retry is already owned or the delivery changed.");
                var reason = ReviewFailureDetail(review);
                var scheduled = _authority.ScheduleReviewInfrastructureRetry(review.AttemptId, reason);
                if (!scheduled.Accepted)
                    return (false, true, "The review retry state changed during recovery.");
                return (true, false,
                    $"Scheduled infrastructure retry {scheduled.RetryNumber}/{scheduled.RetryBudget}: {reason}");
            }
            if (TaskModes.IsReportOnly(card.Mode))
            {
                var report = StartReportReview(card, "auto-review-stranding");
                return (report.Started, false, report.Reason);
            }
            var started = CreateReview(card, review, run, "auto-review-stranding");
            return (started, false, started ? "Started the missing review step." : "The missing review step could not start.");
        }
        if (action == AutoReviewStrandingAction.IntegratePerTask && review is not null && run is not null)
            return await RoutePerTaskAsync(card, review, run, ct);
        if (action == AutoReviewStrandingAction.ReenterBatch && review is not null && run is not null)
        {
            // The projection can advance after the sweep snapshot. Never let a
            // passed review for an older delivery resume or enqueue this one.
            if (!CoversCurrentDelivery(card, review, run))
                return (false, true, "The review no longer covers the current delivery.");
            var resumed = await _resume.ResumeAsync(card, "auto-review-stranding", ct);
            if (resumed.Resumed) return (true, false, "Resumed delivery integration: " + resumed.Reason + ".");
            if (IsOwnedResume(resumed))
                return (false, true, "Delivery integration is owned: " + resumed.Reason + ".");
            try
            {
                if (!_authority.IsReviewedDeliveryCurrent(review.AttemptId))
                    return (false, true, "The reviewed delivery was superseded before batch admission.");
                if (_settings.Get(card.ProjectName).BatchGate.Enabled
                    && review.TerminalAt is { } reviewedAt)
                {
                    if (!CoversCurrentDelivery(card, review, run))
                        return (false, true, "The review no longer covers the current delivery.");
                    await _batchPilot.EnqueueAsync(card, review, run, new DateTimeOffset(reviewedAt), ct);
                    if (IsBatchMember(_batches, card.ProjectName, CardKey(card), run, review.AttemptId))
                        return (true, false, "Re-entered the batch gate for the passed review.");
                    return (false, false,
                        "The batch gate retained only a resolved record for this review attempt.");
                }
            }
            catch (Exception ex)
            {
                return (false, false, "Batch gate re-entry failed: " + ex.Message);
            }
            return (false, false, "The passed review has no resumable integration or batch entry."
                + (resumed.Reason == AutoReviewDeliveryResumeService.Reasons.EngineOwned
                   && EngineIntegration(card, review) is { } engineState
                    ? $" Per-task integration owned by the engine is {engineState.Describe()}." : ""));
        }
        // AGT-3848: a retry that came due and never started is not a spent budget.
        var dueRetry = review is null ? null : _authority.DueReviewInfrastructureRetries()
            .FirstOrDefault(item => item.AttemptId == review.AttemptId);
        return (false, false, dueRetry is not null
            ? $"Infrastructure retry {dueRetry.RetryNumber} of {dueRetry.RetryBudget} was due at "
                + $"{dueRetry.DueAtUtc.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC, is "
                + $"{Math.Max(0, (_time.GetUtcNow().UtcDateTime - dueRetry.DueAtUtc).TotalMinutes):0} minutes overdue; "
                + $"the retry scheduler did not start it. {ReviewFailureDetail(review!)}"
            : review is { Outcome: ReviewTerminalOutcome.InfrastructureFailure }
                && !_authority.HasReviewInfrastructureRetryBudget(review.AttemptId)
            ? $"Infrastructure retry limit reached. {ReviewFailureDetail(review)}"
            : review is { Outcome: ReviewTerminalOutcome.InfrastructureFailure }
                ? $"Infrastructure retry could not start. {ReviewFailureDetail(review)}"
            : TaskModes.IsReportOnly(card.Mode)
                ? "Concept post-processing has no active owner. Requeue the report step or move this card to Human Review for a decision."
                : run is { State: AttemptLifecycleState.Completed, ResultEnvelope: not null }
                    ? review is null
                        ? "The completed delivery has no review owner. Requeue the review step or send this card for an operator decision."
                        : "The last review is terminal with no automatic recovery owner. Requeue the review step or send this card for an operator decision."
                    : "Remote Review has no completed delivery or review step to recover. Requeue the review step or send this card for an operator decision.");
    }

    /// <summary>
    /// AGT-3797: while the engine owns Auto Review, the post-processing queue
    /// drops a requeued report step, so the requeue was recorded as started
    /// and nothing ran. The report review service owns the card instead, and a
    /// step that cannot start is never recorded as started.
    /// </summary>
    private (bool Started, string Reason) StartReportReview(TaskInfo card, string source)
    {
        if (MonolithTransitionSwitch.OwnsAutoReview(_configuration))
            return _transitions.RequeueAutoReviewPostProcessing(card, source)
                ? (true, "Started the missing review step.")
                : (false, "The missing review step could not start.");
        if (_reportReviews is null)
            return (false, "The report review could not start: no report review owner is registered while the engine owns Auto Review.");
        var start = _reportReviews.Start(card, source);
        return start.Started ? (true, start.Reason) : (false, "The report review could not start: " + start.Reason);
    }

    /// <summary>
    /// AGT-3797: report cards that were stranded before the engine path had a
    /// report review owner take that path once per delivery: a card still in
    /// Auto Review past the threshold without a verdict, and a card this
    /// watchdog parked as <c>auto-review-stranded</c> while the park is
    /// unchanged, which returns to Auto Review first. The receipt keyed by the
    /// run attempt keeps it to one pickup.
    /// </summary>
    private async Task<int> RecoverReportReviewsAsync(List<StallInterventionRecord> interventions,
        DateTime now, CancellationToken ct)
    {
        if (_reportReviews is null || MonolithTransitionSwitch.OwnsAutoReview(_configuration)) return 0;
        var threshold = Threshold(_configuration);
        var count = 0;
        foreach (var candidate in _scanner.ScanAllAutomationJobs().Where(item => !item.Fixture
                     && TaskModes.IsReportOnly(item.Mode)
                     && item.State is TaskStates.AutoReview or TaskStates.Escalated))
        {
            ct.ThrowIfCancellationRequested();
            var card = candidate;
            try
            {
                var key = CardKey(card);
                var run = _authority.GetTaskProjection(key).CurrentRunAttempt;
                if (run is not { State: AttemptLifecycleState.Completed }) continue;
                var writeKey = $"report-review-recovery:{card.ProjectName}:{key}:{run.AttemptId}";
                if (interventions.Any(item => item.WriteKey == writeKey)) continue;
                if (_reportReviews.IsRunning(card) || !_reportReviews.IsMissing(card)) continue;
                StallInterventionRecord? park = null;
                if (card.State == TaskStates.Escalated)
                {
                    park = interventions.Where(item => item.Kind == "auto-review-stranded"
                            && item.Project == card.ProjectName && item.AffectedCards.Contains(card.Id))
                        .OrderByDescending(item => item.DecidedAtUtc).FirstOrDefault();
                    if (park is null || !MatchesPark(park, card)) continue;
                }
                else if (now - card.EnteredLaneAt <= threshold
                    || _queue.PositionOf(card.ProjectName, card.Id) is not null
                    || WaitsForModelHost(card))
                    continue;

                var before = card.State;
                string detail;
                var started = false;
                if (park is not null)
                {
                    var moved = await _transitions.MoveAsync(card.Id, TaskStates.AutoReview, card.WatchPath, ct,
                        cause: "system:report-review-recovery", expectedSourceState: TaskStates.Escalated,
                        expectedSourceEnteredLaneAt: park.ParkedAtUtc,
                        expectedSourceTaskJsonWriteTicks: park.ParkedTaskWriteTicks,
                        transitionCause: LaneChangeCauses.Delivered, transitionDetail: "report-review-recovery");
                    if (moved.Status == MoveJobStatus.Success)
                    {
                        var restored = park with
                        {
                            Undoable = false, RevertedBy = "report-review-recovery",
                            Outcome = "Auto Review was restored to run the report review of the unchanged delivery.",
                        };
                        _records.Save(restored);
                        _receipts.Publish(restored, _records.All());
                    }
                    card = moved.Status == MoveJobStatus.Success
                        ? _scanner.FindJob(card.Id, card.WatchPath) ?? card
                        : card;
                    detail = moved.Status == MoveJobStatus.Success ? ""
                        : $"The parked card could not return to Auto Review: {moved.Status} {moved.Message}";
                }
                else detail = "";
                if (detail.Length == 0)
                {
                    var start = StartReportReview(card, "report-review-recovery");
                    started = start.Started;
                    detail = start.Reason;
                }
                var record = new StallInterventionRecord
                {
                    Id = StallInterventionStore.IdFor(writeKey), WriteKey = writeKey,
                    Subject = "auto-review:" + key, Kind = "report-review-recovery",
                    Host = "task-server", Action = "StartReportReview", Autonomy = "A1",
                    Disposition = "act", ReasonCode = "report-review-no-owner",
                    Status = started ? StallInterventionStatuses.Verified : StallInterventionStatuses.Failed,
                    Project = card.ProjectName, AffectedCards = [card.Id],
                    Observed = $"Report card in {before} had no report verdict for run {run.AttemptId}.",
                    Done = detail,
                    Why = "The engine's CreateReview decision gave this report delivery no review owner (AGT-3797).",
                    Before = before, After = started ? TaskStates.AutoReview : before,
                    Receipt = detail, DecidedAtUtc = now, ResolvedAtUtc = now,
                    RunAttemptId = run.AttemptId,
                };
                _records.Save(record);
                _receipts.Publish(record, _records.All());
                interventions.Add(record);
                count++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "report-review-recovery-failed task={TaskKey}", card.TaskKey);
            }
        }
        return count;
    }

    /// <summary>
    /// AGT-4694: the current delivery's integration parked on a quarantined
    /// gate host with no route to replay it. The wait starts at the later of
    /// the park and the last replay, so a replay that failed again restarts it.
    /// </summary>
    private (DateTimeOffset Since, string Reason)? GateHostWait(TaskInfo card, RunAttemptDto? run)
    {
        if (_timeline is null) return null;
        var deliverySha = ReviewSubjectStore.Read(card.FolderPath)?.ResultSha ?? run?.ResultSha;
        var ledger = GateEnvironmentRetryReceipts.Read(_timeline, card.FolderPath, deliverySha);
        if (!ledger.Parked || ledger.ParkedAt is not { } parkedAt) return null;
        var since = ledger.LastAttemptAt is { } attempt && attempt > parkedAt ? attempt : parkedAt;
        // A later integration that landed ends the wait, whichever path ran it.
        if (_timeline.ReadAll(card.FolderPath).Any(entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded
                && new DateTimeOffset(entry.Ts.Kind == DateTimeKind.Utc ? entry.Ts : entry.Ts.ToUniversalTime()) > parkedAt))
            return null;
        return (since, ledger.ParkedReason ?? "The integration waits for a quarantined gate host.");
    }

    /// <summary>A report review that waits for a model host is owned by the host-wait rule.</summary>
    private bool WaitsForModelHost(TaskInfo card)
        => _pipeline.Read(card.FolderPath)?.Steps.Any(step =>
            step.StepId == PipelineCatalogue.RequirementFitStepId
            && step.Status == PipelineStepStatus.Pending
            && step.Reason?.StartsWith("waiting for a host with ", StringComparison.Ordinal) == true) == true;

    internal static string ReviewFailureDetail(ReviewAttemptDto review)
        => $"{ReviewAttemptChainEntry.ClassificationLabel(review.Outcome, review.FailureClassification)}: "
            + (string.IsNullOrWhiteSpace(review.TerminalReason)
                ? "No review summary was recorded." : review.TerminalReason);

    internal static string ParkReason(AutoReviewStrandingFacts facts, RunAttemptDto? run,
        ReviewAttemptDto? review, string detail)
    {
        if (review?.LeaseExpiryRecovery is { Held: true } held)
            return ReviewAttemptChainSummary.DescribeLeaseRecovery(held);

        var runFact = run is { State: AttemptLifecycleState.Completed, TerminalAt: { } completed }
            ? $"Last run completed at {completed.ToUniversalTime():yyyy-MM-dd HH:mm} UTC."
            : "No completed run was recorded.";
        var reviewFact = review is null ? "No review attempt was recorded."
            : $"Last review ended as {review.FailureClassification ?? review.Outcome?.ToString() ?? review.State.ToString()}"
                + (review.TerminalAt is { } ended ? $" at {ended.ToUniversalTime():yyyy-MM-dd HH:mm} UTC." : ".");
        var retry = facts.InfrastructureRetryScheduled
            && facts.ScheduledRetryOverdue is { } overdue
            && overdue > (facts.ScheduledRetryOverdueLimit ?? facts.Threshold)
            ? "The scheduled infrastructure retry missed its due time."
            : facts.InfrastructureRetryScheduled ? "Infrastructure retry is scheduled."
            : facts.InfrastructureFailure && facts.InfrastructureRetryAvailable ? "Infrastructure retry is available."
            : facts.InfrastructureFailure ? "Infrastructure retry budget is exhausted."
            : "No infrastructure retry is scheduled.";
        return $"Auto Review had no active owner for {facts.WithoutOwner.TotalMinutes:0} minutes. "
            + $"{runFact} {reviewFact} {retry} {detail}";
    }

    internal static bool ReviewMatchesCurrentRun(ReviewAttemptDto? review, RunAttemptDto? run)
        => review is not null && run is not null
            && review.SourceRunAttemptId == run.AttemptId
            && review.Subject.SourceRunAttemptId == run.AttemptId
            && !string.IsNullOrWhiteSpace(run.ResultSha)
            && string.Equals(review.Subject.ExpectedResultSha, run.ResultSha,
                StringComparison.OrdinalIgnoreCase)
            && (review.TestedResultSha is null
                || string.Equals(review.TestedResultSha, run.ResultSha,
                    StringComparison.OrdinalIgnoreCase));

    /// <param name="replan">
    /// Seal a fresh plan instead of reusing the previous review's frozen plan
    /// for the same delivery (AGT-3740), so the batch deferral rules decide again.
    /// </param>
    private bool CreateReview(TaskInfo card, ReviewAttemptDto? previous, RunAttemptDto? run, string source,
        bool replan = false)
    {
        if (run is not { State: AttemptLifecycleState.Completed, ResultEnvelope: not null, ResultSha: not null })
            return false;
        var subject = previous?.Subject;
        var sameDelivery = subject is not null
            && subject.SourceRunAttemptId == run.AttemptId
            && string.Equals(subject.ExpectedResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase);
        var requirementsPath = Path.Combine(card.FolderPath, "prompt.md");
        var requirements = File.Exists(requirementsPath) ? File.ReadAllText(requirementsPath) : card.Id;
        var result = _reviews.CreateReviewAttemptInAutoReview(card, new CreateReviewAttemptRequest(
            CardKey(card), run.RepositoryId, run.ResultSha, run.AttemptId,
            sameDelivery ? subject!.TaskRequirementsHash : AttemptAuthorityService.Hash(requirements),
            sameDelivery ? subject!.ReviewPolicyHash : AttemptAuthorityService.Hash("remote-review-policy:v1"),
            run.EvidenceDigests, $"{source}:{run.AttemptId}:{card.EnteredLaneAt.Ticks}",
            RepositoryUrl: run.ResultEnvelope.RepositoryUrl,
            ResultRef: run.ResultEnvelope.ImmutableRemoteRef,
            Plan: sameDelivery && !replan ? subject!.Plan : null));
        if (!result.Accepted) return false;
        MarkAwaitingReview(card);
        return true;
    }

    private void MarkAwaitingReview(TaskInfo card)
    {
        TaskJsonFile.UpdateField(card.FolderPath, "phase", LifecyclePhases.AwaitingReview, _logger);
        _scanner.InvalidateCache();
        _scanner.PublishCoreFromKnownFolder(card.FolderPath);
    }

    internal static bool IsBatchMember(BatchGateStore batches, string project, string taskKey,
        RunAttemptDto? run, string? reviewAttemptId)
    {
        if (run is null || run.ResultSha is null) return false;
        if (batches.ListPending().Any(item => IsPendingForDelivery(item, project, taskKey,
            run, reviewAttemptId))) return true;
        return batches.ListManifests().Any(manifest =>
            manifest.Scope.Project == project
            && manifest.Members.Any(member => IsSubjectForDelivery(member, project, taskKey, run))
            && IsActiveManifest(batches, manifest));
    }

    private static bool IsPendingForDelivery(BatchGatePendingRecord pending, string project,
        string taskKey, RunAttemptDto? run, string? reviewAttemptId)
        => reviewAttemptId is not null
            && string.Equals(pending.ReviewAttemptId, reviewAttemptId, StringComparison.Ordinal)
            && run is not null && IsSubjectForDelivery(pending.Subject, project, taskKey, run);

    private static bool IsSubjectForDelivery(BatchGateSubject subject, string project,
        string taskKey, RunAttemptDto run)
        => string.Equals(subject.Project, project, StringComparison.Ordinal)
            && string.Equals(subject.TaskKey, taskKey, StringComparison.Ordinal)
            && string.Equals(subject.RunAttempt, run.AttemptId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(subject.ResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase);

    private static string BatchMemberKey(BatchGateSubject subject)
        => BatchMemberKey(subject.Project, subject.TaskKey, subject.RunAttempt, subject.ResultSha);

    private static string BatchMemberKey(string project, string taskKey, string runAttempt, string? resultSha)
        => string.Join('\u001f', project, taskKey, runAttempt.ToUpperInvariant(), resultSha?.ToUpperInvariant());

    private static bool IsActiveManifest(BatchGateStore batches, BatchGateManifest manifest)
    {
        // Until a state is visible, keep ownership with the batch so the
        // watchdog cannot send its members through review a second time.
        var phase = batches.LatestState(manifest.BatchId).Phase;
        return phase == BatchPhase.Unknown || IsActiveBatchPhase(phase);
    }

    internal static bool IsActiveBatchPhase(BatchPhase phase)
        => phase is BatchPhase.Formed or BatchPhase.Assembling or BatchPhase.Assembled
            or BatchPhase.Running or BatchPhase.Green or BatchPhase.Publishing;

    internal static string NextWriteKey(string prefix, IReadOnlyCollection<StallInterventionRecord> interventions)
        => prefix + interventions.Count(item => item.WriteKey.StartsWith(prefix, StringComparison.Ordinal));

    private StallInterventionRecord Publish(TaskInfo card, string writeKey, AutoReviewStrandingAction action,
        bool succeeded, bool escalated, string detail, DateTime now, OrchestrationExecutionMode reviewMode,
        RunAttemptDto? run, ReviewAttemptDto? review, TimeSpan withoutOwner)
    {
        var parked = escalated ? _scanner.FindJob(card.Id, card.WatchPath) : null;
        var record = new StallInterventionRecord
        {
            Id = StallInterventionStore.IdFor(writeKey), WriteKey = writeKey,
            Subject = "auto-review:" + CardKey(card), Kind = "auto-review-stranded",
            Host = "task-server", Action = action.ToString(), Autonomy = "A1",
            Disposition = "act", ReasonCode = "auto-review-no-owner",
            Status = escalated ? StallInterventionStatuses.Escalated
                : succeeded ? StallInterventionStatuses.Verified : StallInterventionStatuses.Failed,
            Project = card.ProjectName, AffectedCards = [card.Id],
            Observed = "Card had no active Auto Review owner beyond the configured threshold. "
                + $"Run: {run?.AttemptId ?? "none"}; review: {review?.AttemptId ?? "none"}"
                + (review?.FailureClassification is { } classification ? $" ({classification})." : "."),
            Done = detail,
            Why = review is not null && _authority.HasScheduledReviewInfrastructureRetry(review.AttemptId)
                ? $"In {reviewMode} mode, the scheduled retry passed its overdue limit without the retry scheduler starting it."
                : $"In {reviewMode} mode, no running step, review, scheduled retry, cause breaker wait, "
                    + "batch gate entry, queued delivery integration, or queued round owned the card.",
            Before = TaskStates.AutoReview, After = escalated ? TaskStates.Escalated : action.ToString(),
            Receipt = detail, DecidedAtUtc = now, ResolvedAtUtc = now,
            OwnerLostAtUtc = now - withoutOwner,
            ParkedAtUtc = parked?.EnteredLaneAt,
            ParkedTaskWriteTicks = parked?.TaskJsonWriteTicks,
            RunAttemptId = run?.AttemptId,
            ReviewAttemptId = _authority.GetTaskProjection(CardKey(card)).CurrentReviewAttempt?.AttemptId,
            DeliveryResultSha = run?.ResultSha,
            Undoable = escalated && parked is not null,
            Undo = escalated ? "Undo restores Auto Review for this unchanged delivery, but does not start a review. "
                + $"If the card still has no owner, the watchdog can park it again after {Threshold(_configuration).TotalMinutes:0} minutes. "
                + "Use Retry review to start a new review attempt." : "",
        };
        _records.Save(record);
        _receipts.Publish(record, _records.All());
        return record;
    }

    /// <summary>Restore only the exact park recorded by this watchdog receipt.</summary>
    public async Task<StallInterventionUndoResult> UndoParkAsync(string id, string actor,
        CancellationToken ct = default)
    {
        var record = _records.Find(id);
        if (record is null) return new(false, "intervention-not-found", null);
        if (record.Kind != "auto-review-stranded" || !record.Undoable || record.UndoneAtUtc is not null)
            return new(false, "intervention-not-undoable", record);
        var card = record.AffectedCards.Count == 1
            ? _scanner.ScanAllJobs().FirstOrDefault(item => item.Id == record.AffectedCards[0]
                && item.ProjectName == record.Project) : null;
        if (!MatchesPark(record, card)) return new(false, "card-changed-since-park", record);
        var moved = await _transitions.MoveAsync(card!.Id, TaskStates.AutoReview, card.WatchPath, ct,
            cause: "system:auto-review-stranding-undo", expectedSourceState: TaskStates.Escalated,
            expectedSourceEnteredLaneAt: record.ParkedAtUtc,
            expectedSourceTaskJsonWriteTicks: record.ParkedTaskWriteTicks,
            transitionCause: LaneChangeCauses.Delivered, transitionDetail: "auto-review-stranding-undo");
        if (moved.Status != MoveJobStatus.Success)
            return new(false, "card-changed-since-park", record);
        var updated = record with
        {
            Status = StallInterventionStatuses.Undone, UndoneAtUtc = _time.GetUtcNow().UtcDateTime,
            UndoneBy = actor, Undoable = false, RevertedBy = $"undo: {actor}",
            Outcome = $"{actor} restored Auto Review for the unchanged delivery.",
        };
        _records.Save(updated);
        _receipts.Publish(updated, _records.All());
        return new(true, "undone", updated);
    }

    /// <summary>Start a new review attempt for the same immutable delivery.</summary>
    public async Task<(bool Started, string Reason)> RetryParkedReviewAsync(TaskInfo card,
        CancellationToken ct = default)
    {
        var record = _records.All().Where(item => item.Kind == "auto-review-stranded"
            && item.Project == card.ProjectName && item.AffectedCards.Contains(card.Id))
            .OrderByDescending(item => item.DecidedAtUtc).FirstOrDefault();
        var projection = _authority.GetTaskProjection(CardKey(card));
        var watchdogPark = record is not null && MatchesPark(record, card) ? record : null;
        if (watchdogPark is null && !MatchesReviewSettlementPark(card, projection.CurrentReviewAttempt))
            return (false, "card-changed-since-park");
        var run = projection.CurrentRunAttempt;
        var review = projection.CurrentReviewAttempt;
        if (review?.LeaseExpiryRecovery is { Held: true } && ReviewMatchesCurrentRun(review, run))
            return (false, "review-lease-recovery-requires-new-delivery");
        if (run is not { State: AttemptLifecycleState.Completed, ResultEnvelope: not null, ResultSha: not null }
            || review?.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased
            || watchdogPark is null && !ReviewMatchesCurrentRun(review, run))
            return (false, "review-delivery-unavailable");
        var fresh = review is { FailureClassification: TestReportUnavailable } && ReviewMatchesCurrentRun(review, run)
            ? _retryScheduler?.PlanFreshSuccessor(review, card,
                $"operator-review-retry:{review.AttemptId}:{card.EnteredLaneAt.Ticks}", linkTerminalReview: false)
            : null;
        var moved = await _transitions.MoveAsync(card.Id, TaskStates.AutoReview, card.WatchPath, ct,
            cause: "system:auto-review-stranding-retry", expectedSourceState: TaskStates.Escalated,
            expectedSourceEnteredLaneAt: card.EnteredLaneAt,
            expectedSourceTaskJsonWriteTicks: card.TaskJsonWriteTicks,
            transitionCause: LaneChangeCauses.Delivered, transitionDetail: "auto-review-stranding-retry");
        if (moved.Status != MoveJobStatus.Success) return (false, "card-changed-since-park");
        var current = _scanner.FindJob(card.Id, card.WatchPath);
        var started = current is not null && (fresh is null
            ? CreateReview(current, review, run, "operator-review-retry")
            : _reviews.CreateReviewAttemptInAutoReview(current, fresh).Accepted);
        if (started && fresh is not null) MarkAwaitingReview(current!);
        if (watchdogPark is not null)
        {
            var updated = watchdogPark with { Undoable = false, RevertedBy = "review-retry",
                Outcome = started
                    ? "A fresh review attempt was started for the unchanged delivery."
                    : "Auto Review was restored, but the new review attempt could not start." };
            _records.Save(updated);
            _receipts.Publish(updated, _records.All());
        }
        return started ? (true, "review-started") : (false, "review-attempt-could-not-start");
    }

    private bool MatchesReviewSettlementPark(TaskInfo card, ReviewAttemptDto? review)
    {
        if (card.State != TaskStates.Escalated
            || review is not { State: AttemptLifecycleState.Failed, Outcome: ReviewTerminalOutcome.InfrastructureFailure })
            return false;
        var lastMove = _timeline?.ReadAll(card.FolderPath).LastOrDefault(entry => entry.Kind == TimelineEventKinds.LaneChanged);
        if (lastMove?.Details is not { } details
            || details.GetValueOrDefault("from") != TaskStates.AutoReview
            || details.GetValueOrDefault("to") != TaskStates.Escalated
            || lastMove.Ts < card.EnteredLaneAt)
            return false;

        var detail = details.GetValueOrDefault(LaneChangeCauses.DetailQualifierKey);
        var fencedPark = details.GetValueOrDefault("attemptId") == review.AttemptId
            && details.GetValueOrDefault("fence") == review.LastFence.ToString(System.Globalization.CultureInfo.InvariantCulture)
            && details.GetValueOrDefault("authorityEpoch") == review.AuthorityEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)
            && (lastMove.Actor == "engine-decision" && detail == nameof(TransitionAction.Escalate)
                || lastMove.Actor == TimelineActors.System
                && detail == AgentStudio.TaskServer.Contracts.ReviewCheckoutReadPolicy.FailureClassification);
        // Older test-report parks used an unfenced system move after settlement.
        // The accepted report and the unchanged lane entry identify that park.
        var exhaustedTestReport = lastMove.Actor == TimelineActors.System
            && detail == ParkedBlockerCatalog.ReviewInfrastructureExhausted
            && review.FailureClassification == TestReportUnavailable
            && review.Reports.Any(report => report.AuthorityStatus == AttemptWriteStatus.Accepted
                && report.FailureClassification == TestReportUnavailable && report.ReceivedAt <= lastMove.Ts);
        if (!fencedPark && !exhaustedTestReport)
            return false;

        var parkRecordedAt = lastMove.Ts;
        if (exhaustedTestReport && _configuration["TaskRepository"] is { Length: > 0 } workspace
            && details.GetValueOrDefault("reason") is { } reason)
        {
            // The monolith records provenance in task.json after the lane row.
            // Its escalation receipt lands after that owned write.
            var parkReason = HumanReviewEscalation.FormatReason(ParkedBlockerCatalog.ReviewInfrastructureExhausted, reason);
            parkRecordedAt = ReviewDecisionLog.ReadAll(workspace, card.ProjectName)
                .Where(record => record.JobId == card.Id && record.Kind == ReviewDecisionKind.Escalate
                    && record.CreatedAt >= lastMove.Ts && record.Reason == parkReason)
                .Min(record => (DateTime?)record.CreatedAt) ?? lastMove.Ts;
        }
        if (card.TaskJsonWriteTicks > parkRecordedAt.Ticks) return false;

        // The frozen brief and card write fence protect the immutable delivery.
        return review.Subject.Plan?.BriefSha256 is not { Length: > 0 } brief
            || string.Equals(brief, BriefVersionStore.ReadCurrent(card.FolderPath), StringComparison.OrdinalIgnoreCase);
    }

    private bool MatchesPark(StallInterventionRecord record, TaskInfo? card)
    {
        if (card is null || card.State != TaskStates.Escalated
            || record.ParkedAtUtc is null || card.EnteredLaneAt != record.ParkedAtUtc
            || record.ParkedTaskWriteTicks != card.TaskJsonWriteTicks) return false;
        var marker = ParkedBlockerMarker.TryRead(card.FolderPath, _logger);
        if (marker?.BlockerType != HumanReviewEscalationCategories.Environmental
            || marker.CauseDetail != HumanReviewEscalationCategories.AutoReviewStranded) return false;
        var projection = _authority.GetTaskProjection(CardKey(card));
        return projection.CurrentRunAttempt?.AttemptId == record.RunAttemptId
            && projection.CurrentRunAttempt?.ResultSha == record.DeliveryResultSha
            && projection.CurrentReviewAttempt?.AttemptId == record.ReviewAttemptId;
    }

    internal static string CardKey(TaskInfo card)
        => !string.IsNullOrWhiteSpace(card.Key) ? card.Key :
            !string.IsNullOrWhiteSpace(card.TaskKey) ? card.TaskKey : card.Id;

    /// <summary>Upper bound of the integration lane hold while the queue is rebuilt at boot.</summary>
    internal static readonly TimeSpan StartupRecoveryHold = TimeSpan.FromMinutes(2);

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // AGT-4693: hold the lane before anything else can enqueue after a
        // restart, so the rebuilt queue starts with the oldest delivery.
        _integration?.HoldForStartupRecovery(StartupRecoveryHold);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _scanner.WaitForFirstPublicationAsync(stoppingToken);
            // The first sweep must see the rebuilt queue as the owner.
            try { RebuildIntegrationQueue(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { _logger.LogWarning(ex, "auto-review-integration-queue-rebuild-failed"); }
        }
        finally { _integration?.ReleaseStartupRecovery(); }
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { RecoverPreviouslyEnqueuedDeliveries(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "auto-review-integration-queue-rebuild-failed"); }
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "auto-review-stranding-watchdog-failed"); }
            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    /// <summary>
    /// AGT-3740: the route of a passed review that ran its own build and tests.
    /// Batch admission refuses it (<c>BuildTestNotDeferred</c>), so it never
    /// tries the batch. It integrates through the per-task path with the
    /// review's own verdicts: the settlement record when one exists, else a
    /// record rebuilt from the journaled report. Only when no recorded verdict
    /// admits the delivery does it get a re-planned review, whose fresh plan
    /// can defer to the batch gate. The card and the batch gate state name the
    /// route either way.
    /// </summary>
    private async Task<(bool Done, bool Deferred, string Detail)> RoutePerTaskAsync(TaskInfo card,
        ReviewAttemptDto review, RunAttemptDto run, CancellationToken ct)
    {
        if (!CoversCurrentDelivery(card, review, run))
            return (false, true, "The review no longer covers the current delivery.");
        var rule = review.Subject.Plan?.BuildTestDeferralDisabledReason;
        var resumed = await _resume.ResumeAsync(card, "auto-review-stranding", ct);
        if (resumed.Reason == AutoReviewDeliveryResumeService.Reasons.EngineOwned && _engine is not null)
            return RouteThroughEngine(card, review, run, rule);
        if (resumed.Reason == AutoReviewResumePolicy.Reasons.NoSettlementRecord
            && RebuildSettlementFromReport(card, review, run))
            resumed = await _resume.ResumeAsync(card, "auto-review-stranding", ct);
        if (resumed.Resumed)
            return Routed(card, review, run, BatchAdmissionRoutes.PerTaskIntegration,
                $"Resumed delivery integration: {resumed.Reason}.");
        // A failed resume scheduled its own bounded retry; the backoff owns the
        // card until the retries are exhausted.
        if (IsOwnedResume(resumed) || resumed.Reason is AutoReviewResumePolicy.Reasons.OutsideAutoReview
                or "delivery-resume-failed")
            return (false, true, BatchGatePolicy.ReviewRanBuildTests(rule, BatchAdmissionRoutes.PerTaskIntegration)
                + " Delivery integration is owned: " + resumed.Reason + ".");
        if (!CoversCurrentDelivery(card, review, run))
            return (false, true, "The review no longer covers the current delivery.");
        // A per-task integration that ran keeps its own retry and park; only a
        // review without any usable recorded verdict re-plans.
        if (resumed.Action != AutoReviewResumeAction.None || !NeedsReplannedReview(resumed.Reason))
            return (false, false, BatchGatePolicy.ReviewRanBuildTests(rule, BatchAdmissionRoutes.PerTaskIntegration)
                + $" Per-task integration did not resume: {resumed.Reason}"
                + (resumed.Detail is { Length: > 0 } detail ? $" ({detail})." : "."));
        if (CreateReview(card, review, run, "batch-route-replan", replan: true))
            return Routed(card, review, run, BatchAdmissionRoutes.ReplannedReview,
                $"No recorded verdict admits per-task integration ({resumed.Reason}).");
        return (false, false, BatchGatePolicy.ReviewRanBuildTests(rule, BatchAdmissionRoutes.ReplannedReview)
            + $" No recorded verdict admits per-task integration ({resumed.Reason}) and the re-planned review could not start.");
    }

    /// <summary>
    /// AGT-3883: the per-task route when the engine owns delivery. The engine
    /// reports where the integration stands; a running one keeps the card, a
    /// published, unstarted or retryable one gets one fresh engine decision per
    /// lane visit, and anything else escalates with the engine's reason.
    /// </summary>
    private (bool Done, bool Deferred, string Detail) RouteThroughEngine(TaskInfo card,
        ReviewAttemptDto review, RunAttemptDto run, string? rule)
    {
        var route = BatchGatePolicy.ReviewRanBuildTests(rule, BatchAdmissionRoutes.PerTaskIntegration);
        var status = _engine!.Read(card, review);
        var action = MonolithTransitionAdapter.EngineDeliveryIntegration(
            new EngineDeliveryIntegrationFacts(status.State, status.Retryable));
        _logger.LogInformation(
            "auto-review-stranding-engine-integration project={Project} job={JobId} attempt={AttemptId} state={State} action={Action} reason={Reason}",
            card.ProjectName, card.Id, review.AttemptId, status.State, action, status.Reason);
        if (action == EngineDeliveryIntegrationAction.Wait)
            return (false, true, $"{route} Per-task integration owned by the engine is {status.Describe()}.");
        if (action == EngineDeliveryIntegrationAction.Escalate)
            return (false, false, $"{route} Per-task integration owned by the engine {status.Describe()}.");
        var asked = _engine.Request(card, review, status);
        return asked.Started
            ? Routed(card, review, run, BatchAdmissionRoutes.PerTaskIntegration,
                $"Per-task integration owned by the engine was {status.Describe()}; {asked.Detail}.")
            : (false, false, $"{route} Per-task integration owned by the engine is {status.Describe()}; "
                + $"no fresh engine decision started: {asked.Detail}");
    }

    /// <summary>
    /// The engine's integration state for a review that admits integration
    /// (Pass or IntegrationBranchDefect), when the engine owns delivery.
    /// </summary>
    private EngineDeliveryIntegrationStatus? EngineIntegration(TaskInfo card, ReviewAttemptDto? review)
    {
        if (_engine is null || !AutoReviewResumePolicy.IsAdmissibleOutcome(review?.Outcome)
            || MonolithTransitionSwitch.OwnsAutoReview(_configuration)) return null;
        try { return _engine.Read(card, review); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "auto-review-stranding-engine-read-failed task={TaskKey}", card.TaskKey);
            return null;
        }
    }

    internal static bool NeedsReplannedReview(string resumeReason)
        => resumeReason is AutoReviewResumePolicy.Reasons.NoSettlementRecord
            or "review-settlement-repair-required";

    /// <summary>
    /// Names the route in the batch gate state as well as on the card. State
    /// evidence only; a failed write never blocks the route.
    /// </summary>
    private (bool Done, bool Deferred, string Detail) Routed(TaskInfo card, ReviewAttemptDto review,
        RunAttemptDto run, string route, string detail)
    {
        var routeText = BatchGatePolicy.ReviewRanBuildTests(
            review.Subject.Plan?.BuildTestDeferralDisabledReason, route);
        try
        {
            _batches.RecordFallbackCause(new BatchGateFallbackCause(card.ProjectName, CardKey(card),
                review.AttemptId, run.AttemptId, PerTaskFallbackRules.ReviewRanBuildTests, routeText,
                null, DateTimeOffset.UtcNow));
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "auto-review-stranding-route-record-failed attempt={AttemptId}", review.AttemptId);
        }
        return (true, false, routeText + " " + detail);
    }

    /// <summary>
    /// Rebuilds the delivery settlement record of a passed review from its
    /// journaled report when the record is missing, for example because the
    /// review settled while the card was outside Auto Review. The same pure
    /// gate decides as at settlement; a delivery it does not admit gets no
    /// record and goes to a re-planned review instead.
    /// </summary>
    private bool RebuildSettlementFromReport(TaskInfo card, ReviewAttemptDto review, RunAttemptDto run)
    {
        if (RemoteDeliverySettlementStore.MatchesAttempt(
                RemoteDeliverySettlementStore.Read(card.FolderPath), review.AttemptId))
            return false;
        if (RemoteReviewSettlementJournal.Read(card.FolderPath, review.AttemptId).Entry is not { } entry
            || !RemoteReviewSettlementPolicy.MatchesAcceptedReview(entry, review)
            || RemoteReviewSettlementPolicy.IsBatchDeferredPass(entry))
            return false;
        var decision = MonolithTransitionAdapter.RemoteDeliveryIntegration(
            V1ReviewPlaneEndpoints.HasSettledResultEnvelope(run), review.Outcome?.ToString(),
            review.Subject.Plan, entry.Report.Verdicts);
        if (!decision.ShouldIntegrate) return false;
        var project = _settings.Get(card.ProjectName);
        RemoteDeliverySettlementStore.Write(card.FolderPath, new RemoteDeliverySettlementRecord
        {
            TaskKey = review.TaskKey,
            ReviewAttemptId = review.AttemptId,
            JournalRequired = true,
            Outcome = review.Outcome!.Value.ToString(),
            ShouldIntegrate = true,
            BuildTestGate = decision.BuildTestGate.ToString(),
            GateReason = decision.Reason,
            IntegrationBranch = TaskIntegrationBranch.Resolve(card, project.IntegrationBranch),
            IntegrationStrategy = project.IntegrationStrategy,
            PipelineType = PipelineTypes.Resolve(card),
            DeliveredAtUtc = ReviewSubjectStore.Read(card.FolderPath)?.CompletedAtUtc
                ?? (run.TerminalAt is { } terminalAt
                    ? new DateTimeOffset(DateTime.SpecifyKind(terminalAt, DateTimeKind.Utc))
                    : DateTimeOffset.UtcNow),
            Stage = RemoteDeliverySettlementStage.IntegrationPending,
            DiscardCompletedReplay = true,
            RecordedAtUtc = DateTimeOffset.UtcNow,
        });
        return true;
    }

    private bool CoversCurrentDelivery(TaskInfo card, ReviewAttemptDto review, RunAttemptDto run)
    {
        var current = _authority.GetTaskProjection(CardKey(card));
        return current.CurrentReviewAttempt?.AttemptId == review.AttemptId
            && ReviewForCurrentDelivery(current.CurrentReviewAttempt, current.CurrentRunAttempt) is not null
            && current.CurrentRunAttempt?.AttemptId == run.AttemptId
            && _authority.IsReviewedDeliveryCurrent(review.AttemptId);
    }

    private static bool IsOwnedResume(AutoReviewResumeOutcome resumed)
        => resumed.Reason is AutoReviewDeliveryResumeService.Reasons.IntegrationInFlight
            or AutoReviewDeliveryResumeService.Reasons.IntegrationOwnedWait
            or "delivery-resume-backoff" or AutoReviewResumePolicy.Reasons.GateRecoveryPending;
}
