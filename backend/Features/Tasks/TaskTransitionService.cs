using System.Text.Json;
using AgentStudio.Magazine;
using MagazinePublication = AgentStudio.TaskServer.Contracts.MagazinePublication;
using MagazineDeliverableContract = AgentStudio.TaskServer.Contracts.MagazineDeliverableContract;

namespace AgentStudio.Tasks;

/// <summary>
/// Application-owned job state transitions that need side effects around the
/// raw folder move. Manual API moves and automatic runner completion both use
/// this service so lifecycle policy stays in code, not in agent prompts.
/// </summary>
public sealed class TaskTransitionService
{
    internal const string ResultScaffoldMarker = "<!-- agent-studio:result-scaffold -->";
    private const string OperatorBackfillMarker = "<!-- agent-studio:operator-result-backfill -->";
    private static readonly object ArchiveOverrideEvidenceLock = new();
    private static readonly HashSet<string> ResultRequiredStates = new(StringComparer.Ordinal)
    {
        TaskStates.AutoReview,
        TaskStates.HumanReview,
        TaskStates.Escalated,
        TaskStates.Completed,
    };

    private readonly TaskScannerService _scanner;
    private readonly TaskStateMachine _states;
    private readonly TaskMutationService _mutations;
    private readonly GitService _git;
    private readonly ProjectSettingsService _settings;
    private readonly ILogger<TaskTransitionService> _logger;
    private readonly TaskSessionLog? _sessions;
    private readonly CompletedPushQueue? _pushQueue;
    private readonly AgentStudio.Drift.DriftPostStepRunner? _driftRunner;
    private readonly CliRouter? _cliRouter;
    private readonly IAutoReviewPostProcessingQueue? _autoReviewQueue;
    private readonly TaskProvenanceService? _provenance;
    private readonly AgentStudio.Bus.AgentMessageBusBridge? _bus;
    private readonly TaskIntegrationStatusService? _integrationStatus;
    private readonly TimelineLog? _timeline;
    private readonly OperatorReviewRequeueService? _operatorReviewRequeue;
    private readonly AgentStudio.Pipeline.PipelineExecutionLog? _pipelineLog;
    private readonly AttemptAuthorityService? _attemptAuthority;
    private PostWorkSubjectCoordinator? _postWork
        => _services?.GetService(typeof(PostWorkSubjectCoordinator)) as PostWorkSubjectCoordinator;
    private readonly ReviewAttemptTaskLifecycleService? _reviewAttemptLifecycle;
    private readonly ResultVersionStore? _resultVersions;
    private readonly BranchReclaimTriggerService? _branchReclaim;
    private readonly AgentStudio.Gates.BatchGateStore? _batchGateStore;
    private readonly AgentStudio.Gates.FailureInterventionService? _failureInterventions;
    private readonly IServiceProvider? _services;
    private readonly TimeProvider _time;
    private readonly bool _guardedDelivery;
    private long _resultScaffoldCreatedCount;

    /// <summary>
    /// Process-local recurrence counter for honest result scaffolds. Each
    /// successful creation is also written to the structured application log
    /// with its provenance so operators can spot a transport regression.
    /// Refreshing an already-owned scaffold does not increment the counter.
    /// </summary>
    public long ResultScaffoldCreatedCount => Interlocked.Read(ref _resultScaffoldCreatedCount);

    /// <summary>
    /// Fires after a successful folder move with the resolved project name,
    /// the job id, the source state (the lane the job was in before the move),
    /// and the target state. Subscribers must be cheap and side-effect-only;
    /// the move itself is already on disk by the time this fires. The
    /// load-bearing subscriber is the runner-active-state clearer wired in
    /// <c>Program.cs</c>: when the moved job was the active one for that
    /// project, the runner's in-memory <c>_activeJobId</c> is reconciled
    /// atomically so the next pickup tick is unblocked.
    /// </summary>
    public event Action<string, string, string, string>? OnJobMoved;

    internal AgentStudio.Runner.ReviewedRoundBase PrepareReviewedRoundBase(
        TaskInfo card, AgentStudio.Runner.ContinuationBaseRecord delivery)
        => AgentStudio.Runner.ReviewedRoundBase.Prepare(_git, card, delivery);

    public TaskTransitionService(
        TaskScannerService scanner,
        TaskStateMachine states,
        TaskMutationService mutations,
        GitService git,
        ProjectSettingsService settings,
        ILogger<TaskTransitionService> logger,
        TaskSessionLog? sessions = null,
        CompletedPushQueue? pushQueue = null,
        AgentStudio.Drift.DriftPostStepRunner? driftRunner = null,
        CliRouter? cliRouter = null,
        IAutoReviewPostProcessingQueue? autoReviewQueue = null,
        TaskProvenanceService? provenance = null,
        AgentStudio.Bus.AgentMessageBusBridge? bus = null,
        TaskIntegrationStatusService? integrationStatus = null,
        TimelineLog? timeline = null,
        OperatorReviewRequeueService? operatorReviewRequeue = null,
        AgentStudio.Pipeline.PipelineExecutionLog? pipelineLog = null,
        AttemptAuthorityService? attemptAuthority = null,
        ReviewAttemptTaskLifecycleService? reviewAttemptLifecycle = null,
        ResultVersionStore? resultVersions = null,
        BranchReclaimTriggerService? branchReclaim = null,
        TimeProvider? timeProvider = null,
        IConfiguration? configuration = null,
        AgentStudio.Gates.BatchGateStore? batchGateStore = null,
        AgentStudio.Gates.FailureInterventionService? failureInterventions = null,
        IServiceProvider? services = null)
    {
        _scanner = scanner;
        _states = states;
        _mutations = mutations;
        _git = git;
        _settings = settings;
        _logger = logger;
        _sessions = sessions;
        _pushQueue = pushQueue;
        _driftRunner = driftRunner;
        _cliRouter = cliRouter;
        _autoReviewQueue = autoReviewQueue;
        _provenance = provenance;
        _bus = bus;
        _integrationStatus = integrationStatus;
        _timeline = timeline;
        _operatorReviewRequeue = operatorReviewRequeue;
        _pipelineLog = pipelineLog;
        _attemptAuthority = attemptAuthority;
        _reviewAttemptLifecycle = reviewAttemptLifecycle;
        _resultVersions = resultVersions;
        _branchReclaim = branchReclaim;
        _batchGateStore = batchGateStore;
        _failureInterventions = failureInterventions;
        _services = services;
        _time = timeProvider ?? TimeProvider.System;
        _guardedDelivery = configuration?.GetValue("DeliveryChain:Guarded", true) ?? true;
    }

    /// <inheritdoc cref="TaskStateMachine.DeliveryLaneRefusal"/>
    internal string? DeliveryLaneRefusal(TaskInfo card, string targetState)
        => _states.DeliveryLaneRefusal(card, targetState);

    /// <summary>
    /// Returns an agent-reported integration prerequisite to Ready under the
    /// existing dependency hold. Pickup rechecks published delivery integration;
    /// no operator round or separate polling state is needed.
    /// </summary>
    internal async Task<MoveJobOutcome?> TryWaitForIntegrationAsync(
        string jobId, string watchPath, string category, string reason,
        CancellationToken ct, AttemptWriteReference? authorityWrite, string? expectedSourceState)
    {
        var key = MonolithTransitionAdapter.IntegrationBlockerDependency(category, reason);
        if (key is null) return null;
        var task = _scanner.FindJob(jobId, watchPath);
        if (task is null || (expectedSourceState is not null && task.State != expectedSourceState)) return null;
        var index = _scanner.GetReferenceIndex();
        var parent = index.Resolve(key);
        var proposed = task.References with
        {
            DependsOn = task.References.DependsOn.Append(new TaskDependencyReference(key)).ToList(),
        };
        var validDependency = TaskReferenceValidator.Validate(task.Key ?? task.Id, proposed, index.KnownKeys,
            index.DependsOnGraph, task.References.Workbenches.ToHashSet(StringComparer.OrdinalIgnoreCase)).IsValid;
        // Fulfillment belongs to the existing pickup evaluator. A report that
        // arrives after the parent integrates must also return to Ready.
        if (!MonolithTransitionAdapter.MayWaitForIntegration(new AgentStudio.OrchestrationDecisions.IntegrationBlockerFacts(
                parent is not null && !TaskModes.IsReadOnly(parent.Mode) && !TaskKinds.IsDecision(parent.Kind),
                validDependency))) return null;
        if (!_mutations.SetTaskReferences(task.Id, proposed, watchPath, task.References))
            return new MoveJobOutcome(MoveJobStatus.Failure, "The integration dependency could not be persisted.");
        return await MoveAsync(jobId, MonolithTransitionAdapter.IntegrationBlockerWaitLane, watchPath, ct,
            cause: TimelineActors.System, reason: $"Waiting for {key} delivery integration: {reason}",
            authorityWrite: authorityWrite, suppressProductExecution: authorityWrite is not null,
            expectedSourceState: expectedSourceState ?? task.State,
            transitionCause: LaneChangeCauses.Promoted, transitionDetail: LaneChangeCauses.DetailWaitingForIntegration);
    }

    /// <summary>
    /// Moves a job between states. When auto-commit is enabled and the
    /// transition is <c>3-progress -> 4-auto-review</c>, commits the target
    /// working tree first and stamps the produced SHA onto the moved job.
    /// (Post-ADR-0025 the lane is 4-auto-review; the orchestrator's
    /// review-decision pass then decides whether to promote to
    /// 5-human-review.)
    /// </summary>
    /// <param name="transitionCause">
    /// Why the lane changes, one of <see cref="LaneChangeCauses"/>; stamped onto
    /// the <c>lane_changed</c> ledger row (see <see cref="TaskStateMachine.MoveJob"/>).
    /// </param>
    /// <param name="transitionDetail">Short qualifier for <paramref name="transitionCause"/>.</param>
    /// <param name="batchWithdrawalId">
    /// The active batch an operator explicitly withdraws this card from. The
    /// caller has already requested the eject; any other operator move of an
    /// active batch member out of Auto Review is refused (AGT-3719).
    /// </param>
    public async Task<MoveJobOutcome> MoveAsync(
        string jobId,
        string targetState,
        string? watchPath,
        CancellationToken ct = default,
        int? targetIndex = null,
        string? cause = null,
        string? reason = null,
        AttemptWriteReference? authorityWrite = null,
        bool suppressProductExecution = false,
        string? expectedSourceState = null,
        bool suppressIntegrationTrigger = false,
        bool operatorOverride = false,
        string? transitionCause = null,
        string? transitionDetail = null,
        DecisionReopenPermit? decisionReopenPermit = null,
        bool archiveOverride = false,
        bool acceptOlderBriefDelivery = false,
        bool engineDecisionRequeue = false,
        AgentStudio.Runner.ContinuationBaseRecord? engineContinuationBase = null,
        bool operatorDecisionPark = false,
        OperatorReissueInstructions? reissueInstructions = null,
        string? automaticAcceptanceBy = null,
        string? batchWithdrawalId = null,
        DateTime? expectedSourceEnteredLaneAt = null,
        long? expectedSourceTaskJsonWriteTicks = null,
        AgentStudio.Dispatch.DispatchRecutArchivePermit? recutArchive = null,
        string? operationId = null,
        bool requireCoveringPublicationProof = false,
        bool requireVerifiedPublication = false,
        Func<TaskInfo, IDisposable?>? acquireMoveGuard = null,
        PreparedPublication? preparedPublication = null,
        bool revokeRun = false,
        FreeArchiveAdmission? archiveAdmission = null)
    {
        // AGT-5318: self time of this span is the preflight; the lane write
        // and the follow-up work have spans of their own.
        using var admissionSpan = TaskSwitchTrace.Span("move.admission");
        var info = _scanner.FindCurrentJob(jobId, watchPath);
        if (info == null) return new MoveJobOutcome(MoveJobStatus.NotFound);
        if (!AgentStudio.Runner.MonolithTransitionAdapter.AssignmentAllowsLane(info.CreationSource, targetState))
            return new MoveJobOutcome(MoveJobStatus.Failure, AgentStudio.OrchestrationDecisions.AssignmentCardPolicy.Refusal);
        if (ActiveBatchMemberRefusal(info, targetState, cause, batchWithdrawalId) is { } batchRefusal)
            return batchRefusal;
        if (reissueInstructions is not null
            && (info.State != TaskStates.Escalated || targetState != TaskStates.Ready
                || !TimelineActors.IsHuman(cause)
                || !OperatorReviewRequeueService.ValidInstructions(reissueInstructions)))
            return new MoveJobOutcome(MoveJobStatus.Failure,
                "Reissue instructions require an Escalated to Ready operator move, with up to 12 findings of 500 characters and an optional note of 2000 characters.");
        if (TaskKinds.IsDecision(info.Kind)
            && DecisionLaneGuard.Refusal(info, targetState, _scanner.GetReferenceIndex(), decisionReopenPermit) is { } refusal)
            return new MoveJobOutcome(MoveJobStatus.Failure, refusal);
        if (operatorOverride && targetState != TaskStates.Completed)
        {
            return new MoveJobOutcome(
                MoveJobStatus.Failure,
                "operatorOverride is valid only for a move to 6-completed.");
        }
        if (archiveOverride && (targetState != TaskStates.Archive
            || !ArchiveOverrideActorPolicy.Admits(cause, archiveAdmission)
            || !CompletionContractPolicy.IsUsableReason(reason?.Trim())))
            return new MoveJobOutcome(MoveJobStatus.ArchiveOverrideRefused, ArchiveOverrideActorPolicy.Refusal);
        // A repeated archive changes nothing, so it writes no second override record.
        archiveOverride = archiveOverride && info.State != TaskStates.Archive;

        if (engineContinuationBase is not null && !engineDecisionRequeue)
            return new MoveJobOutcome(MoveJobStatus.Failure, "A continuation base requires an engine requeue.");
        // An unverified delivery settles Failed without an envelope; the model
        // may retry it, while salvage still needs a completed immutable result.
        if (engineDecisionRequeue && (!string.Equals(info.State, TaskStates.Progress, StringComparison.Ordinal)
            || targetState != TaskStates.Ready || cause != "engine-decision"
            || authorityWrite is null || expectedSourceState != TaskStates.Progress
            || _attemptAuthority?.GetRun(authorityWrite.AttemptId) is not { } decisionRun
            || decisionRun.State is not (AttemptLifecycleState.Completed or AttemptLifecycleState.Failed)
            || engineContinuationBase is not null
                && (decisionRun.State != AttemptLifecycleState.Completed
                    || decisionRun.ResultEnvelope is null)
            || !new[] { info.Key, info.TaskKey, info.Id }
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Any(key => _attemptAuthority.GetTaskProjection(key!).CurrentRunAttempt?.AttemptId
                    == decisionRun.AttemptId)
            || decisionRun.LastFence != authorityWrite.Fence
            || decisionRun.AuthorityEpoch != authorityWrite.AuthorityEpoch
            || _attemptAuthority.CurrentFence(decisionRun.TaskKey) != authorityWrite.Fence
            || _attemptAuthority.GetTaskProjection(decisionRun.TaskKey).AuthorityEpoch != authorityWrite.AuthorityEpoch
            || engineContinuationBase is not null
                && (engineContinuationBase.AttemptId != authorityWrite.AttemptId
                    || engineContinuationBase.CommitSha != decisionRun.ResultSha
                    || engineContinuationBase.Ref != decisionRun.ResultEnvelope!.ImmutableRemoteRef)))
            return new MoveJobOutcome(MoveJobStatus.Failure, "The engine requeue has no current settled-run authority.");

        var settledRunRecovery = engineDecisionRequeue
            ? SettledRunRecoveryPreparation.None
            : TaskSwitchTrace.Run("admission.recovery",
                () => PrepareSettledRunRecovery(info, targetState, cause, acceptOlderBriefDelivery));
        if (settledRunRecovery.Error is not null)
        {
            return new MoveJobOutcome(
                MoveJobStatus.Failure,
                settledRunRecovery.Error,
                info.FolderPath);
        }
        if (settledRunRecovery.Run is not null)
        {
            targetState = TaskStates.AutoReview;
            authorityWrite = new AttemptWriteReference(
                settledRunRecovery.Run.AttemptId,
                settledRunRecovery.Run.LastFence,
                settledRunRecovery.Run.AuthorityEpoch,
                $"settled-run-recovery:{settledRunRecovery.Run.AttemptId}");
            reason = $"Recovered completed RunAttempt {settledRunRecovery.Run.AttemptId} from its immutable result envelope; requeue was suppressed.";
            // The requested requeue became a delivery hand-off: the ledger names
            // the hand-off, not the cause the caller had in mind for the requeue.
            transitionCause = LaneChangeCauses.Delivered;
            transitionDetail = "settled-run-recovery";
        }

        var settings = _settings.Get(info.ProjectName);
        var autoPushStrategy = AutoPushStrategies.Normalize(settings.AutoPushStrategy);

        // Read-only modes (planning / research) skip every git side effect on the
        // transition: no auto-commit, no immediate push, no commit-attribution,
        // no completed-push. Such a run produces only a report; the runner
        // reports any stray working-tree diff as a containment violation rather
        // than committing it. See TaskModes / ParallelSlotPolicy and ADR-0052.
        var isReadOnly = TaskModes.IsReadOnly(info.Mode);
        var integrationRequired = IsCompletionIntegrationRequired(info, targetState);

        var deliveringFromProgress = info.State == TaskStates.Progress && targetState == TaskStates.AutoReview;
        var hasRemoteDelivery = deliveringFromProgress && !isReadOnly && IsRemoteDelivery(info);
        var shouldAutoCommit =
            !suppressProductExecution &&
            settledRunRecovery.Run is null &&
            !isReadOnly &&
            deliveringFromProgress &&
            !hasRemoteDelivery &&
            settings.AutoCommit;

        TaskCommitInfo? commitToStamp = null;
        if (shouldAutoCommit)
        {
            commitToStamp = await TryAutoCommitAsync(info, ct);
            if (commitToStamp != null
                && autoPushStrategy == AutoPushStrategies.AlwaysImmediate
                && _pushQueue == null)
            {
                // Compatibility fallback for isolated fixtures. Production always
                // supplies the queue so network work never blocks this transition.
                await TryPushCommitAsync(commitToStamp.Sha, info.WatchPath, info.ProjectName, jobId, "auto-commit", ct);
            }
        }

        var fromState = info.State;
        var queuedAcceptance = requireCoveringPublicationProof && fromState == TaskStates.Ready
            && info.PendingIntent is not null && targetState == TaskStates.Completed;
        var acceptsIntegratedDelivery = (requireCoveringPublicationProof || _guardedDelivery || !suppressIntegrationTrigger
                && !suppressProductExecution && !operatorOverride)
            && integrationRequired
            && (fromState == TaskStates.HumanReview || queuedAcceptance)
            && targetState == TaskStates.Completed;
        var designBlockers = targetState == TaskStates.HumanReview && targetState != fromState
            ? _services?.GetService<DesignReviewDecisions>()?.ForDelivery(info, _attemptAuthority)
                .Where(item => item.BlocksAcceptance).ToArray()
            : null;
        var admission = AdmitTransition(info, jobId, watchPath, targetState, settings, integrationRequired,
            acceptsIntegratedDelivery, operatorOverride, reason, cause, preview: false, ct,
            requireCoveringPublicationProof: requireCoveringPublicationProof,
            requireVerifiedPublication: requireVerifiedPublication, queuedRound: queuedAcceptance,
            preparedPublication: preparedPublication);
        if (admission.Refusal is not null) return admission.Refusal;
        info = admission.Info;
        var projectName = info.ProjectName;
        var acceptanceLineage = admission.Lineage;
        var contentEvidence = admission.ContentEvidence;
        var contentDecision = admission.ContentDecision;
        var completionIntegrationStatus = admission.IntegrationStatus;
        var boundCompletionClaim = admission.BoundClaim;
        // AGT-5228: read before the lane write, while the review files sit in
        // the Human Review folder; recorded once the acceptance has landed.
        var docsOnlyEvidence = fromState == TaskStates.HumanReview && targetState == TaskStates.Completed
            ? TaskSwitchTrace.Run("admission.evidence", () => ReadDocsOnlyEvidence(info, completionIntegrationStatus)) : null;

        var checksOperatorAcceptance = operatorOverride
            && (fromState == TaskStates.HumanReview || queuedAcceptance)
            && targetState == TaskStates.Completed
            && integrationRequired;
        var operatorAcceptance = checksOperatorAcceptance
            ? TaskSwitchTrace.Run("admission.evidence", () => BuildDurableOperatorAcceptance(info, cause, reason,
                completionIntegrationStatus, boundCompletionClaim))
            : null;
        if (checksOperatorAcceptance && operatorAcceptance is null
            && NeedsDurableOperatorAcceptance(completionIntegrationStatus))
            return new MoveJobOutcome(MoveJobStatus.IntegrationFailed, OperatorAcceptanceRefusal(completionIntegrationStatus),
                info.FolderPath);

        // Hide a queued follow-up while the terminal move is in flight. The
        // move can still be refused by the state machine, so do not record a
        // completion receipt or delete the prompt until the lane write lands.
        // A refused move restores the queued file; a landed move supersedes the
        // stash, which remains non-replayable if history persistence fails.
        var enteringTerminalState = targetState is TaskStates.Completed or TaskStates.Archive;
        var hasPendingIntent = info.PendingIntent is not null
            || _mutations.ReadStashedPendingIntent(info.FolderPath) is not null;
        var stagedPendingIntent = false;
        if (enteringTerminalState && info.PendingIntent is not null)
        {
            if (_mutations.ReadAndStashPendingIntent(info.FolderPath) is null)
                return new MoveJobOutcome(
                    MoveJobStatus.PendingIntentSupersedeFailed,
                    "The queued follow-up could not be staged, so the terminal transition was not applied.",
                    info.FolderPath);
            stagedPendingIntent = true;
        }

        ReleaseCliOutputResourcesBeforeMove(info);
        var laneReason = fromState == TaskStates.Progress
            && targetState is TaskStates.AutoReview or TaskStates.HumanReview
            && ReportDeliverable.DeliverySummaryNotice(info) is { } summaryNotice
                ? string.IsNullOrWhiteSpace(reason) ? summaryNotice : $"{reason} {summaryNotice}"
                : reason;
        var magazinePublisher = (targetState is TaskStates.HumanReview or TaskStates.Completed)
            && MagazineDeliverableContract.IsResearch(info.Mode, info.Kind)
            ? _services?.GetService<AcceptedResearchArticlePublisher>() : null;
        var magazineFields = magazinePublisher is null ? null : new Dictionary<string, object>();
        MagazinePublication? magazinePublication = null;
        MoveJobOutcome MoveCore()
        {
            MoveJobOutcome? EnsureResultAfterAdmission(TaskInfo admitted)
            {
                if (!ResultRequiredStates.Contains(targetState)) return null;
                if (!TryEnsureResultDocument(admitted, targetState,
                    operatorBackfill: false, refreshOwnedScaffold: true,
                    atUtc: _time.GetUtcNow().UtcDateTime, integrationReferenceOverride: null,
                    out var resultError))
                    return new MoveJobOutcome(MoveJobStatus.Failure,
                        $"Cannot move task to {targetState} because status.md could not be ensured: {resultError}");

                if (magazinePublisher is null || !MagazineDeliverableContract.IsResearch(admitted.Mode, admitted.Kind))
                    return null;
                try
                {
                    if (targetState == TaskStates.HumanReview)
                        magazineFields![AcceptedResearchArticlePublisher.ReviewField] = magazinePublisher.CaptureReview(admitted);
                    else if (targetState == TaskStates.Completed && admitted.State == TaskStates.HumanReview
                        && admitted.MagazineDeliverable is { } declaration)
                    {
                        if (fromState != admitted.State || info.EnteredLaneAt != admitted.EnteredLaneAt)
                            return new(MoveJobStatus.SourceStateMismatch, "The card entered a new Human Review generation.");
                        magazinePublication = magazinePublisher.StageAcceptance(admitted, declaration);
                        magazineFields![AcceptedResearchArticlePublisher.PublicationField] =
                            JsonSerializer.SerializeToElement(magazinePublication, AcceptedResearchArticlePublisher.Json);
                    }
                }
                catch (MagazineException ex)
                {
                    return new(MoveJobStatus.MagazinePublicationRefused, $"{admitted.Key ?? admitted.Id}: {ex.Message}", admitted.FolderPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    _logger.LogWarning(ex, "Could not stage Magazine evidence for {TaskKey}", admitted.Key ?? admitted.Id);
                    return new(MoveJobStatus.Failure, $"{admitted.Key ?? admitted.Id}: Magazine evidence could not be staged.",
                        admitted.FolderPath);
                }
                return null;
            }
            using var laneWrite = TaskSwitchTrace.Span("move.lane-write");
            var moved = _states.MoveJob(
                jobId,
                targetState,
                magazineFields is null ? watchPath : info.WatchPath,
                cause,
                authorityWrite,
                expectedSourceState,
                laneReason,
                transitionCause,
                transitionDetail,
                decisionReopenPermit, archiveOverride,
                operatorDecisionPark: operatorDecisionPark,
                beforeMove: EnsureResultAfterAdmission,
                expectedSourceEnteredLaneAt: expectedSourceEnteredLaneAt,
                expectedSourceTaskJsonWriteTicks: expectedSourceTaskJsonWriteTicks,
                recutArchive: recutArchive, operationId: operationId,
                acquireMoveGuard: acquireMoveGuard, acceptedResearchFields: magazineFields,
                designBlockers: designBlockers, revokeRun: revokeRun,
                archiveAdmission: archiveAdmission);
            if (!archiveOverride || moved.Status != MoveJobStatus.Success)
                return moved;

            // Keep evidence and its rollback inside the terminal lifecycle
            // callback. A failed override must not supersede ReviewAttempts.
            lock (ArchiveOverrideEvidenceLock)
            {
                var archived = _scanner.FindJob(jobId, watchPath)
                    ?? info with { FolderPath = moved.NewFolderPath ?? info.FolderPath };
                var timelinePath = TaskPaths.TimelineLog(archived.FolderPath);
                var auditPath = Path.Combine(archived.WatchPath, ".audit", "archive-overrides.jsonl");
                var timelineLength = 0L;
                var auditLength = 0L;
                var evidenceSnapshotTaken = false;
                try
                {
                    timelineLength = File.Exists(timelinePath) ? new FileInfo(timelinePath).Length : 0;
                    auditLength = File.Exists(auditPath) ? new FileInfo(auditPath).Length : 0;
                    evidenceSnapshotTaken = true;
                    if (RecordArchiveOverride(archived, archived.FolderPath, cause!, reason!, archiveAdmission)
                        && WriteArchiveOverrideAudit(archived, cause!, reason!))
                        return moved;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "archive-override-evidence-failed task={TaskKey}", info.TaskKey);
                }

                if (evidenceSnapshotTaken)
                {
                    TruncateOverrideEvidence(timelinePath, timelineLength);
                    TruncateOverrideEvidence(auditPath, auditLength);
                }
                var restored = _states.MoveJob(archived.Id, fromState,
                    archived.WatchPath, "system", expectedSourceState: TaskStates.Archive,
                    archiveOverrideRollback: true);
                if (restored.Status == MoveJobStatus.Success)
                {
                    _scanner.InvalidateCache();
                    _scanner.PublishCoreFromKnownFolder(restored.NewFolderPath ?? archived.FolderPath);
                }
                else
                    _logger.LogCritical("archive-override-rollback-failed task={TaskKey} status={Status}",
                        info.TaskKey, restored.Status);
                return new MoveJobOutcome(MoveJobStatus.Failure,
                    restored.Status == MoveJobStatus.Success
                        ? $"Archive override evidence could not be persisted; the card remains in {fromState}."
                        : "Archive override evidence failed and the archive rollback needs operator recovery.",
                    restored.NewFolderPath ?? archived.FolderPath);
            }
        }
        // AGT-3098: the claim lands before the lane. The delivery-chain
        // reconciler reads Completed cards on its own schedule; a card it read
        // between the lane write and a later claim write had no ground, so it
        // counted as stale and a fresh acceptance was reopened seconds after
        // it landed. A refused move restores the claim the card had before.
        var stampedCompletionClaim = boundCompletionClaim is null
            ? null
            : boundCompletionClaim with
            {
                RecordedAtUtc = _time.GetUtcNow().UtcDateTime,
                OperationId = operationId,
                // AGT-3621: only a system actor accepts automatically.
                AcceptedAutomaticallyBy = TimelineActors.IsHuman(cause) || string.IsNullOrWhiteSpace(automaticAcceptanceBy)
                    ? null
                    : automaticAcceptanceBy.Trim(),
            };
        var completionClaimStaged = stampedCompletionClaim is not null
            && _mutations.SetCompletionClaimOnFolder(info.FolderPath, stampedCompletionClaim);
        if (operationId is not null && stampedCompletionClaim is not null && !completionClaimStaged)
        {
            if (stagedPendingIntent) _mutations.RollbackStashedPendingIntent(info.FolderPath);
            return new MoveJobOutcome(MoveJobStatus.Failure, "The correlated completion claim could not be staged.");
        }
        var acceptanceWrite = operatorAcceptance is null
            ? new IntegrationRecordWriteResult(true, false)
            : _mutations.AppendIntegrationRecordOnFolder(info.FolderPath, operatorAcceptance);
        if (!acceptanceWrite.Succeeded)
        {
            if (completionClaimStaged) RestoreCompletionClaim(info);
            if (stagedPendingIntent) _mutations.RollbackStashedPendingIntent(info.FolderPath);
            return new MoveJobOutcome(MoveJobStatus.Failure,
                "Operator acceptance evidence could not be persisted; the card remains in Human Review.",
                info.FolderPath);
        }
        // The base is present before Ready becomes claimable. On a refused move,
        // restore the prior base so another claim cannot consume this decision.
        var priorContinuationBase = engineContinuationBase is null
            ? null : AgentStudio.Runner.ContinuationBaseStore.Read(info.FolderPath);
        if (engineContinuationBase is not null
            && !AgentStudio.Runner.ContinuationBaseStore.Save(info.FolderPath, engineContinuationBase))
        {
            if (completionClaimStaged) RestoreCompletionClaim(info);
            if (stagedPendingIntent) _mutations.RollbackStashedPendingIntent(info.FolderPath);
            if (acceptanceWrite.Appended) _mutations.RemoveIntegrationRecordOnFolder(info.FolderPath, operatorAcceptance!.Id);
            return new MoveJobOutcome(MoveJobStatus.Failure, "The engine continuation base could not be staged.");
        }
        MoveJobOutcome MoveWithTerminalLifecycle()
            => _reviewAttemptLifecycle is not null
                && targetState is TaskStates.Completed or TaskStates.Archive
                ? _reviewAttemptLifecycle.ExecuteTerminalTransition(info, targetState, MoveCore)
                : MoveCore();
        var occurrenceStore = cause is "engine-decision" or "engine-review-decision"
            ? null : _services?.GetService<AgentStudio.Runner.MonolithOrchestrationStore>();
        if (occurrenceStore?.IsApplyingCard(projectName, info.Id) == true)
            occurrenceStore = null;
        var outcome = occurrenceStore is null || fromState == targetState
            ? MoveWithTerminalLifecycle()
            : await occurrenceStore.WithCardMoveAsync(projectName, info.Id, fromState, targetState,
                () => Task.FromResult(MoveWithTerminalLifecycle()), ct);
        using var followUpSpan = TaskSwitchTrace.Span("move.follow-up");
        if (outcome.Status == MoveJobStatus.Success && magazinePublication is not null)
            magazinePublisher!.Complete(magazinePublication);

        if (engineContinuationBase is not null && outcome.Status != MoveJobStatus.Success)
        {
            if (priorContinuationBase is null)
                AgentStudio.Runner.ContinuationBaseStore.Clear(info.FolderPath);
            else
                AgentStudio.Runner.ContinuationBaseStore.Save(info.FolderPath, priorContinuationBase);
        }
        if (completionClaimStaged && outcome.Status != MoveJobStatus.Success)
            RestoreCompletionClaim(info);
        if (acceptanceWrite.Appended && outcome.Status != MoveJobStatus.Success)
            _mutations.RemoveIntegrationRecordOnFolder(info.FolderPath, operatorAcceptance!.Id);
        if (enteringTerminalState && stagedPendingIntent && outcome.Status != MoveJobStatus.Success)
            _mutations.RollbackStashedPendingIntent(info.FolderPath);
        var pendingIntentSupersedeFailed = enteringTerminalState
            && hasPendingIntent
            && outcome.Status == MoveJobStatus.Success
            && !TrySupersedePendingIntent(
                outcome.NewFolderPath ?? info.FolderPath,
                resolution: "superseded-by-completion",
                source: targetState == TaskStates.Archive ? "archive-transition" : "completion-transition");
        var operatorRequeue = outcome.Status == MoveJobStatus.Success
            && OperatorReviewRequeueService.IsOperatorRequeue(fromState, targetState, cause);
        var supersedeFailedDelivery = operatorRequeue && HasFailedIntegrationRound(
            outcome.NewFolderPath ?? info.FolderPath);
        if (operatorRequeue && _operatorReviewRequeue != null)
        {
            var movedFolder = outcome.NewFolderPath
                ?? _scanner.FindJob(jobId, watchPath)?.FolderPath
                ?? info.FolderPath;
            _operatorReviewRequeue.Apply(
                movedFolder,
                jobId,
                projectName,
                fromState,
                targetState,
                reason,
                cause!,
                reissueInstructions);
            _scanner.InvalidateCache();
            _scanner.PublishCoreFromKnownFolder(movedFolder);
        }
        if (supersedeFailedDelivery)
        {
            var movedFolder = outcome.NewFolderPath
                ?? _scanner.FindJob(jobId, watchPath)?.FolderPath
                ?? info.FolderPath;
            var supersession = _mutations.SupersedeCurrentDeliveryOnFolder(
                movedFolder,
                TaskCommitSupersession.PendingAttempt);
            if (!supersession.Succeeded)
            {
                _logger.LogError(
                    "integration-requeue commit supersession failed project={Project} job={JobId} folder={Folder}",
                    projectName,
                    jobId,
                    movedFolder);
            }
            else if (supersession.MarkedCommits > 0)
            {
                _logger.LogInformation(
                    "integration-requeue superseded commits project={Project} job={JobId} count={Count}",
                    projectName,
                    jobId,
                    supersession.MarkedCommits);
            }
        }
        if (outcome.Status == MoveJobStatus.Success && commitToStamp != null)
        {
            var moved = _scanner.FindJob(jobId, watchPath);
            if (moved != null)
            {
                _mutations.SetJobCommitOnFolder(moved.FolderPath, commitToStamp);
                if (autoPushStrategy == AutoPushStrategies.AlwaysImmediate && _pushQueue != null)
                {
                    var stamped = _scanner.FindJob(jobId, watchPath) ?? moved;
                    if (!_pushQueue.Enqueue(new CompletedPushRequest(
                            stamped,
                            autoPushStrategy,
                            RequireCompletedState: false)))
                    {
                        _logger.LogWarning(
                            "Immediate auto-push enqueue failed for {JobId}; completion backstop will retry",
                            jobId);
                    }
                }
            }
        }

        if (outcome.Status == MoveJobStatus.Success && cause != "engine-decision"
            && info.State != targetState
            && ResultRequiredStates.Contains(targetState))
        {
            // A refused move never touches status.md or its version metadata.
            // The landed card supplies the target-lane integration projection.
            var moved = _scanner.FindJob(jobId, watchPath);
            if (moved != null
                && !TryEnsureResultDocument(
                    moved,
                    targetState,
                    operatorBackfill: false,
                    refreshOwnedScaffold: true,
                    DateTime.UtcNow,
                    integrationReferenceOverride: null,
                    out var refreshError))
            {
                // The lane already landed. Keep it and report the missing result
                // for operator repair instead of pretending the move was refused.
                _logger.LogError(
                    "result-scaffold-write-failed-after-move project={Project} job={JobId} state={State} error={Error}",
                    moved.ProjectName,
                    moved.Id,
                    targetState,
                    refreshError);
            }
        }

        if (outcome.Status == MoveJobStatus.Success
            && string.Equals(info.State, TaskStates.AutoReview, StringComparison.Ordinal)
            && !string.Equals(targetState, TaskStates.AutoReview, StringComparison.Ordinal))
        {
            var terminalFolder = outcome.NewFolderPath ?? info.FolderPath;
            var completed = targetState is TaskStates.HumanReview or TaskStates.Completed;
            PostProcessingLifecycleStore.Terminalize(
                terminalFolder,
                DateTime.UtcNow,
                failed: !completed,
                detail: completed
                    ? $"Post Processing completed and moved the task to {targetState}."
                    : $"Post Processing stopped and moved the task to {targetState}.",
                _logger);
        }

        // Deterministic commit-attribution post-step (ADR "Commit-Attribution-Regel").
        // Runs on local 3-progress -> 4-auto-review transitions, after the
        // auto-commit stamp, so the task's commit set is pinned to its own
        // work and noise that landed in its run windows (crash-recovery for
        // another task, update-stable bumps, merges) is excluded before the
        // review lane renders it. No LLM, no tokens; same git + windows in,
        // same result out, so re-running is a no-op.
        if (outcome.Status == MoveJobStatus.Success
            && targetState == TaskStates.AutoReview
            && (info.State == TaskStates.Progress || operatorRequeue)
            && (!suppressProductExecution || settledRunRecovery.Run is not null))
        {
            var attributed = _scanner.FindJob(jobId, watchPath);
            if (attributed != null) EnterPostProcessingPhase(attributed);
            // Commit-attribution is a git step; skip it for read-only runs (they
            // produce no commits to attribute). Drift below is not a git step and
            // self-gates, so it still runs.
            if (attributed != null && !isReadOnly && !hasRemoteDelivery && info.State == TaskStates.Progress)
                RunCommitAttribution(attributed, watchPath);

            // DRIFT Nachtrag: fire the enabled drift dimensions as automatic
            // post-steps once the task has settled into auto-review. Fire-and-
            // forget and fully guarded - a drift failure (or the absence of any
            // enabled dimension; the runner self-gates default-OFF) must never
            // affect the lane transition that already completed above.
            if (attributed != null && _driftRunner != null)
            {
                TriggerDriftPostSteps(
                    attributed,
                    AgentStudio.Pipeline.PipelineTypeSettings.ForTask(settings, attributed)!);
            }

            if (attributed != null)
            {
                EnqueueAutoReviewPostProcessing(attributed);
            }
        }

        if (outcome.Status == MoveJobStatus.Success && settledRunRecovery.Run is not null)
        {
            var recovered = _scanner.FindJob(jobId, watchPath);
            if (recovered is not null)
            {
                _timeline?.Append(
                    recovered.FolderPath,
                    TimelineEventKinds.SettledRunRecovered,
                    TimelineActors.System,
                    $"Recovered completed run {settledRunRecovery.Run.AttemptId}; no replacement run was queued.",
                    runId: settledRunRecovery.Run.AttemptId,
                    details: new Dictionary<string, string>
                    {
                        ["requestedTarget"] = TaskStates.Ready,
                        ["recoveryTarget"] = TaskStates.AutoReview,
                        ["trigger"] = string.IsNullOrWhiteSpace(cause) ? TimelineActors.System : cause,
                        ["resultSha"] = settledRunRecovery.Run.ResultSha!,
                        ["resultEnvelopeDigest"] = settledRunRecovery.Run.ResultEnvelopeDigest!,
                    });
            }
        }

        // Drag-and-drop carries a desired slot in the target lane. Without
        // it the moved folder keeps its source-lane order value, so the
        // card snaps to whatever position that value sorts to in the new
        // lane - not where the user dropped it. Apply the slot after the
        // folder is on disk so the lane scan sees the moved job in its
        // new state when it rewrites every sibling's order field.
        // Inside a lane the slot is the whole request (AGT-5452): a slot that
        // could not be applied is an error there. After a change of lane the
        // move itself has landed, so its answer stays a success.
        // MoveJob returns early without checking the guard when the target
        // lane was already reached, including by a move that won the race.
        var guarded = acquireMoveGuard is not null && outcome.EnteredLaneAtUtc is null;
        if (outcome.Status == MoveJobStatus.Success && (targetIndex.HasValue || guarded))
        {
            var insideLane = outcome.EnteredLaneAtUtc is null;
            using var laneLock = guarded ? _states.TryAcquireLaneMutation(info.WatchPath) : null;
            if (guarded && laneLock is null)
                return new MoveJobOutcome(MoveJobStatus.DirectoryLocked, "The lane is busy. Retry the reorder.");
            var current = guarded ? _states.FindJobForLaneMutation(jobId, info.WatchPath) : info;
            using var orderGuard = guarded && current?.State == targetState ? acquireMoveGuard!(current) : null;
            if (guarded && orderGuard is null)
                return new MoveJobOutcome(MoveJobStatus.SourceStateMismatch, "The card changed before the reorder.");
            if (targetIndex is { } index)
            {
                var placed = _states.SetOrderInLane(jobId, watchPath, index,
                    expectedState: insideLane ? targetState : null);
                if (!placed && insideLane)
                    return new MoveJobOutcome(MoveJobStatus.Failure,
                        $"{info.Key ?? info.Id} could not be placed at position {index} in {targetState}.",
                        info.FolderPath);
            }
        }

        if (outcome.Status == MoveJobStatus.Success && fromState != targetState)
        {
            if (TaskModes.IsConcept(info.Mode)
                && fromState == TaskStates.HumanReview
                && targetState == TaskStates.Completed)
            {
                RecordConceptSightReviewCompletion(info, watchPath);
            }

            if ((fromState == TaskStates.HumanReview || queuedAcceptance) && targetState == TaskStates.Completed
                && info.Dossier is not null)
                _services?.GetService<AgentStudio.Docs.DocumentDecisionAcceptance>()
                    ?.Record(info, cause, _time.GetUtcNow().UtcDateTime);

            if (fromState == TaskStates.HumanReview && targetState == TaskStates.Completed)
            {
                var accepted = _scanner.FindJob(jobId, watchPath);
                if (accepted != null)
                {
                    if (operatorOverride)
                    {
                        RecordOperatorIntegrationOverride(accepted, cause, reason);
                    }
                    else
                        ClearAcceptanceIntegrationMarkers(accepted);
                    if (acceptanceLineage?.Admission == AcceptanceLineageAdmission.AcceptOnDeliveryEvidence)
                        RecordAcceptanceWithoutRunAttempt(
                            accepted, cause, reason, acceptanceLineage, completionIntegrationStatus);
                    if (docsOnlyEvidence is { Satisfied: true } && _timeline is not null)
                        DocsOnlyAcceptanceEvidenceReader.Record(_timeline, accepted.FolderPath, docsOnlyEvidence,
                            cause ?? TimelineActors.System);
                }
            }

            // AGT-2817 - the card records which ground it completed on, so
            // "delivered" can be read back as a checkable statement. It was
            // staged before the lane write (AGT-3098); writing it again after
            // the move keeps it with the folder's new location and can never
            // undo the transition.
            if (stampedCompletionClaim is not null)
                RecordCompletionClaim(
                    jobId,
                    watchPath,
                    stampedCompletionClaim,
                    completionIntegrationStatus);
            if (contentDecision?.Overridden == true && contentEvidence is not null)
            {
                var moved = _scanner.FindJob(jobId, watchPath);
                if (moved is not null)
                    _timeline?.Append(moved.FolderPath, TimelineEventKinds.CompletionContentOverridden,
                        cause ?? "operator:unspecified", contentDecision.Message,
                        details: new Dictionary<string, string>
                        {
                            ["reason"] = reason?.Trim() ?? "",
                            ["currentBriefVersion"] = contentEvidence.CurrentBriefVersion,
                            ["deliveryBriefVersion"] = contentEvidence.DeliveryBriefVersion ?? "unknown",
                            ["reviewBriefVersion"] = contentEvidence.ReviewBriefVersion ?? "unknown",
                            ["contentAspect"] = contentEvidence.RequiredAspect,
                            ["contentStatus"] = contentEvidence.ContentStatus ?? "missing",
                        });
            }

            // ASS-1724: the ONE commit-provenance recording hook. Anchor the
            // task/<id> tip + integration head at this lane crossing so the board
            // can graph "where does this work live" historically. Best-effort and
            // fully guarded inside the service - it runs after the move has landed,
            // so it can never undo the transition. AGT-5318: the request pins the
            // refs from the ref files; the Git reads and the task.json write run
            // after the answer, in move order, through the durable follow-up queue.
            if (_provenance != null && !suppressProductExecution)
            {
                using var provenanceSpan = TaskSwitchTrace.Span("move.provenance");
                // A folder that kept its path (flat layout) needs no lookup.
                var movedFolder = outcome.NewFolderPath ?? info.FolderPath;
                var anchored = WatchPathComparison.PathsEqual(movedFolder, info.FolderPath)
                    ? info with { State = targetState }
                    : _scanner.FindJob(jobId, watchPath);
                if (anchored != null)
                {
                    var anchor = _provenance.CaptureAnchor(anchored, targetState,
                        outcome.EnteredLaneAtUtc ?? _time.GetUtcNow().UtcDateTime);
                    if (!EnqueueFollowUp(anchored, TaskMoveFollowUpKinds.Provenance, targetState, anchor.AtUtc, anchor))
                        _provenance.CompleteTransition(anchored, anchor);
                }
            }

            if (targetState == TaskStates.Completed && autoPushStrategy != AutoPushStrategies.Never && !isReadOnly)
            {
                var moved = _scanner.FindJob(jobId, watchPath);
                if (moved != null)
                {
                    // Offload the network push (git fetch + git push, ~2-3 s)
                    // to the background worker so the move-to-complete request
                    // returns immediately. The SHAs are immutable, so the
                    // deferred push is always still correct; the periodic
                    // backstop covers anything dropped on shutdown. When no
                    // queue is wired (unit-test fixtures) we fall back to the
                    // synchronous push so the behaviour is still exercised.
                    if (_pushQueue != null)
                        _pushQueue.Enqueue(new CompletedPushRequest(moved, autoPushStrategy));
                    else
                        await PushCompletedJobCommitsAsync(moved, autoPushStrategy, ct);
                }
            }

            try
            {
                using var events = TaskSwitchTrace.Span("move.events");
                OnJobMoved?.Invoke(projectName, jobId, fromState, targetState);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "OnJobMoved subscriber threw for {JobId} ({From} -> {To})", jobId, fromState, targetState);
            }

            if (targetState == TaskStates.Archive)
                TriggerBranchReclaimAfterArchive(jobId, watchPath, projectName, info);

            // AGT-5487: the lane is written, so the publication of this card's
            // delivery either sees the new lane or has recorded its start.
            outcome = outcome with
            {
                Notice = AgentStudio.Integration.DeliveryLaneRule.MoveNotice(
                    info, targetState, cause, outcome.NewFolderPath ?? info.FolderPath, _timeline),
            };
        }

        return pendingIntentSupersedeFailed
            ? new MoveJobOutcome(
                MoveJobStatus.PendingIntentSupersedeFailed,
                "The terminal transition landed, but the follow-up receipt could not be saved. Startup reconciliation will retry it.",
                outcome.NewFolderPath ?? info.FolderPath)
            : outcome;
    }

    /// <summary>
    /// Fires once, synchronously, on the archive transition itself, and
    /// covers the broader task/runner/delivery + salvage/quarantine ref
    /// namespace for this one task (<see cref="BranchReclaimTriggerService.ReclaimAfterArchive"/>).
    /// This is a different job from <see cref="ArchivedResultRefPruner"/>,
    /// which instead runs on the periodic retention sweep across every
    /// archived card and only prunes the local remote-tracking copies of
    /// results/quarantine refs already known to that card's review subject;
    /// it never contacts origin. Best-effort: failures are logged inside
    /// the trigger service and never affect the already-landed archive move.
    /// </summary>
    private void TriggerBranchReclaimAfterArchive(
        string jobId, string? watchPath, string projectName, TaskInfo info)
    {
        if (_branchReclaim == null) return;
        var repoRoot = _git.ResolveRepoRootForWatchPath(watchPath)
            ?? (string.IsNullOrWhiteSpace(watchPath) ? null : watchPath);
        if (string.IsNullOrWhiteSpace(repoRoot)) return;
        var taskKey = !string.IsNullOrWhiteSpace(info.Key)
            ? info.Key!
            : !string.IsNullOrWhiteSpace(info.TaskKey)
                ? info.TaskKey
                : info.Id;
        // info.FolderPath is the pre-move location; the archive transition
        // already relocated the folder, so re-resolve it post-move for the
        // timeline echo.
        var archivedFolderPath = _scanner.FindJob(jobId, watchPath)?.FolderPath;
        // AGT-5318: the reclaim deletes refs (and may reach origin); it runs
        // after the answer, behind this card's provenance anchor.
        if (EnqueueFollowUp(info with { FolderPath = archivedFolderPath ?? info.FolderPath, State = TaskStates.Archive },
                TaskMoveFollowUpKinds.BranchReclaim, TaskStates.Archive, _time.GetUtcNow().UtcDateTime,
                repositoryRoot: repoRoot, taskKey: taskKey))
            return;
        _branchReclaim.ReclaimAfterArchive(projectName, repoRoot, taskKey, archivedFolderPath);
    }

    /// <summary>
    /// Hands lane-move work that does not decide about the move to the durable
    /// follow-up queue (AGT-5318). False without a queue or when the follow-up
    /// could not be written; the caller then runs the work in the request.
    /// </summary>
    private bool EnqueueFollowUp(TaskInfo card, string kind, string lane, DateTime atUtc,
        TaskProvenanceAnchor? anchor = null, string? repositoryRoot = null, string? taskKey = null)
    {
        using var span = TaskSwitchTrace.Span("move.deferred-enqueue");
        return _services?.GetService<TaskMoveFollowUpQueue>() is { } queue
            && queue.TryEnqueue(new TaskMoveFollowUp(Guid.NewGuid().ToString("N"), 0, kind,
                card.ProjectName, card.WatchPath, card.Id, taskKey ?? card.Key ?? card.TaskKey, card.FolderPath,
                lane, atUtc, anchor, repositoryRoot));
    }

    private bool HasFailedIntegrationRound(string folderPath)
    {
        if (_pipelineLog is null) return false;
        try
        {
            var step = _pipelineLog.Read(folderPath)?.Steps.LastOrDefault(candidate =>
                string.Equals(
                    candidate.StepId,
                    AgentStudio.Pipeline.PipelineCatalogue.MergeIntoDevelopStepId,
                    StringComparison.Ordinal));
            return step is not null
                && AgentStudio.Integration.AcceptedIntegrationFailurePolicy.Classify(
                    step.Status,
                    step.Verdict,
                    step.Reason,
                    step.VerdictSummary,
                    step.FailureCode) is not null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "integration-requeue could not inspect the prior integration round folder={Folder}",
                folderPath);
            return false;
        }
    }

    /// <summary>
    /// BP-09 guard for every Progress-to-Ready requeue, regardless of whether
    /// the caller is an operator, a periodic sweep, or a liveness detector.
    /// Authority, not lane residue, decides whether the coding run already
    /// completed. A valid immutable envelope is driven forward through the
    /// idempotent review handoff instead of allowing a second coding attempt.
    /// </summary>
    private SettledRunRecoveryPreparation PrepareSettledRunRecovery(
        TaskInfo info,
        string targetState,
        string? trigger,
        bool acceptOlderBriefDelivery)
    {
        var acceptingOlderBrief = acceptOlderBriefDelivery
            && string.Equals(info.State, TaskStates.Escalated, StringComparison.Ordinal)
            && string.Equals(targetState, TaskStates.AutoReview, StringComparison.Ordinal);
        if (_attemptAuthority is null
            || !acceptingOlderBrief
               && (!string.Equals(info.State, TaskStates.Progress, StringComparison.Ordinal)
                   || !string.Equals(targetState, TaskStates.Ready, StringComparison.Ordinal)))
        {
            return SettledRunRecoveryPreparation.None;
        }

        var taskKey = !string.IsNullOrWhiteSpace(info.Key)
            ? info.Key
            : !string.IsNullOrWhiteSpace(info.TaskKey)
                ? info.TaskKey
                : info.Id;
        var run = _attemptAuthority.GetTaskProjection(taskKey).CurrentRunAttempt;
        if (run is not { State: AttemptLifecycleState.Completed, ResultEnvelope: not null })
            return SettledRunRecoveryPreparation.None;
        if (!IsRecoverableSettledRun(run))
        {
            return new SettledRunRecoveryPreparation(
                null,
                $"Completed run {run.AttemptId} has a result envelope, so requeue is forbidden, but the immutable envelope or its digest is invalid.");
        }

        try
        {
            if (!TaskModes.IsReportOnly(info.Mode))
            {
                var requirementsPath = Path.Combine(info.FolderPath, "prompt.md");
                var requirements = File.Exists(requirementsPath)
                    ? File.ReadAllText(requirementsPath)
                    : info.Id;
                var envelope = run!.ResultEnvelope!;
                var review = _attemptAuthority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                    taskKey,
                    run.RepositoryId,
                    run.ResultSha!,
                    run.AttemptId,
                    AttemptAuthorityService.Hash(requirements),
                    AttemptAuthorityService.Hash("remote-review-policy:v1"),
                    run.EvidenceDigests,
                    $"review-subject:{run.AttemptId}:{run.ResultSha}",
                    RepositoryUrl: envelope.RepositoryUrl,
                    ResultRef: envelope.ImmutableRemoteRef));
                if (!review.Accepted)
                {
                    return new SettledRunRecoveryPreparation(
                        null,
                        $"Completed run {run.AttemptId} has an immutable result envelope, so requeue is forbidden, but review recovery failed: {review.Status} {review.Message}");
                }

                var existing = AgentStudio.Review.ReviewSubjectStore.Read(info.FolderPath);
                if (existing is null
                    || !string.Equals(existing.ResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(existing.ImmutableResultRef, envelope.ImmutableRemoteRef, StringComparison.Ordinal))
                {
                    AgentStudio.Review.ReviewSubjectStore.Write(
                        info.FolderPath,
                        new AgentStudio.Review.ReviewSubjectRecord
                        {
                            TaskKey = taskKey,
                            RunAttemptId = run.AttemptId,
                            Project = info.ProjectName,
                            Repository = envelope.RepositoryUrl ?? string.Empty,
                            ResultSha = run.ResultSha!,
                            AttemptChainId = run.Lease?.LeaseId ?? run.AttemptId,
                            Executor = run.Lease?.ExecutorId ?? "authority-recovery",
                            LeaseId = run.Lease?.LeaseId ?? run.AttemptId,
                            FencingToken = run.LastFence,
                            ImmutableResultRef = envelope.ImmutableRemoteRef,
                            ResultRef = envelope.ImmutableRemoteRef,
                            IntegrationBranch = existing?.IntegrationBranch,
                            CompletedAtUtc = run.TerminalAt ?? DateTimeOffset.UtcNow,
                        });
                }
            }

            _logger.LogWarning(
                "settled-run-requeue-suppressed project={Project} task={TaskKey} attempt={AttemptId} resultSha={ResultSha} trigger={Trigger}",
                info.ProjectName,
                taskKey,
                run!.AttemptId,
                run.ResultSha,
                string.IsNullOrWhiteSpace(trigger) ? TimelineActors.System : trigger);
            return new SettledRunRecoveryPreparation(run, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "settled-run-recovery-failed project={Project} task={TaskKey} attempt={AttemptId}",
                info.ProjectName,
                taskKey,
                run!.AttemptId);
            return new SettledRunRecoveryPreparation(
                null,
                $"Completed run {run.AttemptId} has an immutable result envelope, so requeue is forbidden, but its recovery handoff failed: {ex.Message}");
        }
    }

    private static bool IsRecoverableSettledRun(RunAttemptDto? run)
    {
        if (run is not
            {
                State: AttemptLifecycleState.Completed,
                ResultEnvelope: not null,
                ResultEnvelopeDigest: not null,
                ResultSha: not null,
            })
        {
            return false;
        }

        try
        {
            AgentStudio.TaskServer.Contracts.ResultEnvelopeDigest.Validate(run.ResultEnvelope);
            return string.Equals(run.ResultEnvelope.SourceRunAttemptId, run.AttemptId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(run.ResultEnvelope.RepositoryId, run.RepositoryId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(run.ResultEnvelope.ResultSha, run.ResultSha, StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    AgentStudio.TaskServer.Contracts.ResultEnvelopeDigest.Compute(run.ResultEnvelope),
                    run.ResultEnvelopeDigest,
                    StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            return false;
        }
    }

    private sealed record SettledRunRecoveryPreparation(RunAttemptDto? Run, string? Error)
    {
        public static SettledRunRecoveryPreparation None { get; } = new(null, null);
    }

    // Only the historical boot migration uses a receipt. The explicit operator
    // repair still checks every eligible document. Include watched roots so an
    // installation adding a legacy project runs the migration for it too.
    internal void BackfillResultsOnBoot(string? root)
    {
        var receipt = new StartupMigrationReceipt(root, _scanner, "result-document-backfill-v1");
        if (receipt.Completed)
        {
            _logger.LogInformation("result-document-backfill already complete");
            return;
        }
        var result = BackfillMissingResultDocuments();
        if (result.Failures.Count > 0)
            throw new IOException($"Result migration left {result.Failures.Count} card(s) to retry.");
        receipt.Complete();
    }

    /// <summary>
    /// One-time, idempotent operator repair for legacy accepted cards whose
    /// Result tab is empty or still shows a scaffold over a real prior result.
    /// Existing non-scaffold status documents are preserved.
    /// Startup records completion only after all candidates succeeded.
    /// </summary>
    public ResultDocumentBackfillOutcome BackfillMissingResultDocuments(DateTime? nowUtc = null)
    {
        var repaired = 0;
        var failures = new List<string>();
        var missing = new List<TaskInfo>();
        var staleScaffolds = new List<TaskInfo>();
        var candidates = _scanner.ScanAllAutomationJobsWithArchive()
            .Where(task => task.State is
                TaskStates.HumanReview or TaskStates.Completed or TaskStates.Archive)
            .OrderBy(task => task.EnteredLaneAt)
            .ThenBy(task => task.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var at = (nowUtc ?? DateTime.UtcNow).ToUniversalTime();

        foreach (var task in candidates)
        {
            var path = Path.Combine(task.FolderPath, "status.md");
            try
            {
                if (File.Exists(path))
                {
                    var existing = File.ReadAllText(path);
                    if (!string.IsNullOrWhiteSpace(existing))
                    {
                        if (task.State == TaskStates.Completed && _resultVersions is not null
                            && existing.TrimStart().StartsWith(ResultScaffoldMarker, StringComparison.Ordinal)
                            && _resultVersions.ReadLocalVersions(task.FolderPath).Any(version =>
                                !version.Markdown.TrimStart().StartsWith(ResultScaffoldMarker, StringComparison.Ordinal)))
                            staleScaffolds.Add(task);
                        continue;
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{task.TaskKey}: {ex.Message}");
                continue;
            }

            missing.Add(task);
        }

        var integrationByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_integrationStatus != null && missing.Count > 0)
        {
            try
            {
                foreach (var (key, status) in _integrationStatus.BuildLookup(missing))
                    integrationByKey[key] = FormatIntegrationReference(status);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "result-document-backfill integration batch failed");
            }
        }

        foreach (var (task, stale) in missing.Select(task => (task, false))
                     .Concat(staleScaffolds.Select(task => (task, true))))
        {
            // The state may have changed since the background pass batched its
            // integration lookup. Respect the same lane and Result locks as a
            // foreground transition. Contention keeps this boot retryable.
            using var lane = _states.TryAcquireLaneMutation(task.WatchPath);
            if (lane is null || !TaskJsonFile.TryReadStringField(task.FolderPath, "state", _logger, out var current)
                || (current is not null && current != task.State))
            {
                failures.Add($"{task.TaskKey}: lane changed or unavailable");
                continue;
            }

            var integration = stale ? null : integrationByKey.GetValueOrDefault(
                task.TaskKey,
                _integrationStatus == null
                    ? "Not computed (integration projection unavailable)"
                    : "Unknown (integration projection unavailable for this card)");
            lock (ResultVersionStore.StatusLock(Path.Combine(task.FolderPath, "status.md")))
            {
                if (TryEnsureResultDocument(task, task.State,
                        operatorBackfill: !stale, refreshOwnedScaffold: stale,
                        at, integration, out var error))
                    repaired++;
                else
                    failures.Add($"{task.TaskKey}: {error}");
            }
        }

        if (repaired > 0)
        {
            _logger.LogInformation(
                "result-document-backfill repaired={Repaired} scanned={Scanned}",
                repaired,
                candidates.Count);
        }
        foreach (var failure in failures)
            _logger.LogWarning("result-document-backfill-failed task={Failure}", failure);

        return new ResultDocumentBackfillOutcome(candidates.Count, repaired, failures);
    }

    /// <summary>
    /// One-off startup repair for follow-ups left canonical by the historical
    /// remote claim path. Exact prompt-hash acknowledgement proves delivery.
    /// Legacy rows require a coding run start plus its later terminal outcome;
    /// unrelated or incomplete activity remains queued and is reported as
    /// undecided. Terminal cards supersede any remainder.
    /// </summary>
    public PendingIntentReconciliationOutcome ReconcilePendingIntents()
    {
        var inspected = 0;
        var delivered = 0;
        var superseded = 0;
        var failures = new List<string>();
        var undecided = new List<string>();
        foreach (var task in _scanner.ScanAllAutomationJobsWithArchive())
        {
            var intent = task.PendingIntent;
            var stashedIntent = _mutations.ReadStashedPendingIntent(task.FolderPath);
            if (intent is null && stashedIntent is null)
            {
                if (!DeliveryFailureEvidence.FinishDeferredClear(task.FolderPath))
                    failures.Add($"{task.TaskKey}: gate-receipt-cleanup-failed");
                continue;
            }
            inspected++;
            var stashedForReconciliation = false;
            try
            {
                if (task.State is TaskStates.Completed or TaskStates.Archive)
                {
                    if (TrySupersedePendingIntent(
                            task.FolderPath,
                            "superseded-by-completion",
                            source: "startup-reconciliation"))
                    {
                        superseded++;
                    }
                    else
                    {
                        failures.Add($"{task.TaskKey}: pending-intent-supersede-failed");
                    }
                    continue;
                }

                // A stash can also remain after a confirmed local process start
                // whose timeline acknowledgement failed. Resolve it only from a
                // later coding run start carrying this exact prompt hash. A
                // claim without a confirmed start remains recoverable by its
                // lease owner and must not be consumed here.
                if (intent is null)
                {
                    var startedRun = FindHashAcknowledgedRun(
                        stashedIntent!,
                        _sessions?.ReadSessionEvents(task.Id, task.WatchPath) ?? []);
                    if (startedRun is null)
                    {
                        undecided.Add($"{task.TaskKey}: stashed intent awaits confirmed start or claim resolution");
                        continue;
                    }

                    var startedRunId = startedRun.RunAttemptId
                        ?? startedRun.CapturedSessionId
                        ?? startedRun.InputSessionId
                        ?? startedRun.Ts.ToString("O");
                    var acknowledged = _mutations.AcknowledgeStashedPendingIntent(
                        task.FolderPath,
                        AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(stashedIntent!.Prompt),
                        startedRunId,
                        source: "startup-reconciliation");
                    if (acknowledged is PendingIntentAcknowledgeResult.Consumed
                        or PendingIntentAcknowledgeResult.AlreadyResolved)
                        delivered++;
                    else
                        failures.Add($"{task.TaskKey}: {acknowledged}");
                    continue;
                }

                var consumingRun = FindConsumingRun(
                    intent,
                    _sessions?.ReadSessionEvents(task.Id, task.WatchPath) ?? []);
                if (consumingRun is null)
                {
                    undecided.Add($"{task.TaskKey}: no acknowledged or terminal coding run proves delivery");
                    continue;
                }

                var stashed = _mutations.ReadAndStashPendingIntent(task.FolderPath);
                if (stashed is null) continue;
                stashedForReconciliation = true;
                var runId = consumingRun.RunAttemptId
                    ?? consumingRun.CapturedSessionId
                    ?? consumingRun.InputSessionId
                    ?? consumingRun.Ts.ToString("O");
                var result = _mutations.AcknowledgeStashedPendingIntent(
                    task.FolderPath,
                    AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(stashed.Prompt),
                    runId,
                    source: "startup-reconciliation");
                if (result is PendingIntentAcknowledgeResult.Consumed
                    or PendingIntentAcknowledgeResult.AlreadyResolved)
                {
                    delivered++;
                    stashedForReconciliation = false;
                }
                else
                {
                    _mutations.RollbackStashedPendingIntent(task.FolderPath);
                    stashedForReconciliation = false;
                    failures.Add($"{task.TaskKey}: {result}");
                }
            }
            catch (Exception ex)
            {
                if (stashedForReconciliation)
                    _mutations.RollbackStashedPendingIntent(task.FolderPath);
                failures.Add($"{task.TaskKey}: {ex.Message}");
            }
        }

        if (delivered > 0 || superseded > 0 || failures.Count > 0 || undecided.Count > 0)
            _logger.LogInformation(
                "pending-intent-reconciliation inspected={Inspected} delivered={Delivered} superseded={Superseded} undecided={Undecided} failures={Failures}",
                inspected, delivered, superseded, undecided.Count, failures.Count);
        foreach (var item in undecided)
            _logger.LogInformation("pending-intent-reconciliation-undecided task={Task}", item);
        return new PendingIntentReconciliationOutcome(inspected, delivered, superseded, undecided, failures);
    }

    private bool TrySupersedePendingIntent(
        string jobFolder,
        string resolution,
        string source)
    {
        if (_mutations.SupersedePendingIntent(jobFolder, resolution, source: source))
            return true;

        _logger.LogWarning(
            "pending-intent-supersede-retrying folder={Folder} source={Source}",
            jobFolder,
            source);
        if (_mutations.SupersedePendingIntent(jobFolder, resolution, source: source))
            return true;

        _logger.LogError(
            "pending-intent-supersede-failed folder={Folder} source={Source}",
            jobFolder,
            source);
        return false;
    }

    internal static SessionEvent? FindConsumingRun(
        PendingIntent intent,
        IEnumerable<SessionEvent> events)
    {
        var savedAt = intent.SavedAt.ToUniversalTime();
        var promptHash = AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(intent.Prompt);
        var starts = events
            .Where(IsCodingRunStart)
            .Where(evt => evt.Ts.ToUniversalTime() > savedAt)
            .OrderBy(evt => evt.Ts)
            .ToList();

        var acknowledged = starts.FirstOrDefault(evt => string.Equals(
            evt.StartedPromptSha256,
            promptHash,
            StringComparison.OrdinalIgnoreCase));
        if (acknowledged is not null) return acknowledged;

        return starts.FirstOrDefault(evt =>
            string.IsNullOrWhiteSpace(evt.StartedPromptSha256)
            && evt.FinishedAt is DateTime finishedAt
            && finishedAt.ToUniversalTime() > evt.Ts.ToUniversalTime()
            && (!string.IsNullOrWhiteSpace(evt.Result) || !string.IsNullOrWhiteSpace(evt.Status)));
    }

    private static SessionEvent? FindHashAcknowledgedRun(
        PendingIntent intent,
        IEnumerable<SessionEvent> events)
    {
        var savedAt = intent.SavedAt.ToUniversalTime();
        var promptHash = AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(intent.Prompt);
        return events
            .Where(IsCodingRunStart)
            .Where(evt => evt.Ts.ToUniversalTime() > savedAt)
            .OrderBy(evt => evt.Ts)
            .FirstOrDefault(evt => string.Equals(
                evt.StartedPromptSha256,
                promptHash,
                StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsCodingRunStart(SessionEvent evt)
    {
        if (evt.Kind is not ("start" or "continue" or "recovery")) return false;
        return string.Equals(evt.Cli, "remote-runner", StringComparison.OrdinalIgnoreCase)
               || CliTypes.IsValid(evt.Cli);
    }

    private bool TryEnsureResultDocument(
        TaskInfo task,
        string targetState,
        bool operatorBackfill,
        bool refreshOwnedScaffold,
        DateTime atUtc,
        string? integrationReferenceOverride,
        out string? error)
    {
        var path = Path.Combine(task.FolderPath, "status.md");
        try
        {
            var refreshingOwnedScaffold = false;
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path);
                if (!ResultScaffoldPolicy.ShouldWrite(existing, refreshOwnedScaffold))
                {
                    error = null;
                    return true;
                }
                // On acceptance, an earlier generated Result is more useful
                // than another scaffold describing only the new lane. The
                // scaffold stays in version history when we restore it.
                if (targetState == TaskStates.Completed && _resultVersions is not null
                    && existing.TrimStart().StartsWith(ResultScaffoldMarker, StringComparison.Ordinal))
                {
                    var lastReal = _resultVersions.ReadLocalVersions(task.FolderPath)
                        .FirstOrDefault(version => !version.Markdown.TrimStart()
                            .StartsWith(ResultScaffoldMarker, StringComparison.Ordinal));
                    if (lastReal.Markdown is not null)
                    {
                        _resultVersions.Replace(task.FolderPath, lastReal.Markdown,
                            lastReal.Version.Producer,
                            targetState, lastReal.Version.ProducedAtUtc, TimelineActors.System);
                        error = null;
                        return true;
                    }
                }
                refreshingOwnedScaffold = !string.IsNullOrWhiteSpace(existing)
                    && existing.Contains(ResultScaffoldMarker, StringComparison.Ordinal);
            }

            Directory.CreateDirectory(task.FolderPath);
            var scaffold = BuildResultScaffold(
                    task,
                    targetState,
                    operatorBackfill,
                    atUtc,
                    integrationReferenceOverride);
            if (_resultVersions is not null)
            {
                _resultVersions.Replace(
                    task.FolderPath,
                    scaffold,
                    ResultProducer.Scaffold(),
                    targetState,
                    atUtc,
                    TimelineActors.System);
            }
            else
            {
                File.WriteAllText(
                    path,
                    scaffold,
                    new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            if (refreshingOwnedScaffold)
            {
                _logger.LogDebug(
                    "result-scaffold-refreshed project={Project} job={JobId} state={State}",
                    task.ProjectName,
                    task.Id,
                    targetState);
            }
            else
            {
                var provenance = operatorBackfill
                    ? "operator-backfill"
                    : string.Equals(task.State, targetState, StringComparison.Ordinal)
                        ? "transition-landed"
                        : "transition-preflight";
                var count = Interlocked.Increment(ref _resultScaffoldCreatedCount);
                _logger.LogWarning(
                    "result-scaffold-created project={Project} job={JobId} state={State} provenance={Provenance} count={Count}",
                    task.ProjectName,
                    task.Id,
                    targetState,
                    provenance,
                    count);
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "result-scaffold-write-failed project={Project} job={JobId} state={State} path={Path}",
                task.ProjectName,
                task.Id,
                targetState,
                path);
            error = ex.Message;
            return false;
        }
    }

    private string BuildResultScaffold(
        TaskInfo task,
        string targetState,
        bool operatorBackfill,
        DateTime atUtc,
        string? integrationReferenceOverride)
    {
        var landed = string.Equals(task.State, targetState, StringComparison.Ordinal);
        var result = ResolveScaffoldResult(task, targetState);
        var grade = ResolveGradeReference(task);
        var deliverables = ResolveDeliverablesReference(task);
        // Do not put a cold Git projection on the transition's preflight path.
        // Before the move, the target-lane projection is not authoritative
        // anyway. The post-move refresh and the startup backfill run against the
        // landed state and write the actual computed integration verdict.
        var integration = integrationReferenceOverride
            ?? (landed || operatorBackfill
                ? ResolveIntegrationReference(task)
                : "Pending target-lane computation");
        var provenance = operatorBackfill
            ? $"Operator backfill on {atUtc:yyyy-MM-ddTHH:mm:ssZ} from existing task artifacts."
            : landed
                ? $"Synthesized by Agent Studio after entering `{targetState}` because no generated status.md was available."
                : $"Prepared by Agent Studio for a transition into `{targetState}` because no generated status.md was available.";
        var title = SingleLine(task.Title);
        if (title.Length == 0) title = task.TaskKey;
        var nl = Environment.NewLine;
        var sb = new System.Text.StringBuilder();
        sb.Append(ResultScaffoldMarker).Append(nl);
        if (operatorBackfill) sb.Append(OperatorBackfillMarker).Append(nl);
        sb.Append("# Status").Append(nl).Append(nl);
        sb.Append("- Result: ").Append(result).Append(nl);
        sb.Append("- Case: ").Append(result is "Success" or "NoOp" ? "generic" : "blocked").Append(nl);
        sb.Append("- Grade: ").Append(grade).Append(nl);
        sb.Append("- Deliverables: ").Append(deliverables).Append(nl);
        sb.Append("- Integration: ").Append(integration).Append(nl);
        sb.Append("- Provenance: ").Append(provenance).Append(nl).Append(nl);
        sb.Append("## Overview").Append(nl).Append(nl);
        sb.Append("- Problem: `status.md` was missing ")
            .Append(landed ? "when" : "before")
            .Append(" task `")
            .Append(SingleLine(task.TaskKey))
            .Append(landed ? "` reached `" : "` could move into `")
            .Append(targetState)
            .Append("`.").Append(nl);
        sb.Append("- Solution: This honest scaffold exposes the recorded outcome and existing evidence for ")
            .Append(title)
            .Append(".").Append(nl).Append(nl);
        sb.Append("## What Was Done").Append(nl).Append(nl);
        sb.Append(landed ? "- The task reached `" : "- A transition is pending into `")
            .Append(targetState)
            .Append("`.").Append(nl);
        sb.Append("- Grade, deliverables, and integration facts are linked or stated above when available.")
            .Append(nl).Append(nl);
        // AGT-2816: a card that parked itself has an open item by definition.
        // The scaffold is one of the two places a summary stub is produced, so
        // the park is named here rather than by rewriting an agent's own text.
        var park = ResolveScaffoldPark(task, targetState, atUtc);
        if (park is not null)
        {
            sb.Append(ParkedOpenItems.Heading).Append(nl).Append(nl);
            foreach (var item in ParkedOpenItems.Items(park))
                sb.Append("- [ ] ").Append(item).Append(nl);
            sb.Append(nl);
        }
        else
        {
            sb.Append("## Open Items").Append(nl).Append(nl);
            sb.Append("- None recorded in this synthesized scaffold.").Append(nl).Append(nl);
        }
        sb.Append("## Notes").Append(nl).Append(nl);
        sb.Append("- This document does not infer work that is absent from task.json and the task artifact folder.")
            .Append(nl);
        return sb.ToString();
    }

    /// <summary>
    /// The park this scaffold is being written for. Prefers the durable marker
    /// in the folder, falls back to the projection already on the task, and
    /// finally to a lane-only park for a transition whose marker is written by
    /// the move that has not happened yet. Null when the card is not parking.
    /// </summary>
    private static ParkedBlockerStatus? ResolveScaffoldPark(
        TaskInfo task, string targetState, DateTime atUtc)
    {
        if (!ParkedBlockerCatalog.IsParkedLane(targetState)) return null;
        var fromMarker = ParkedBlockerMarker.ToStatus(
            ParkedBlockerMarker.TryRead(task.FolderPath), atUtc);
        var park = fromMarker ?? task.ParkedBlocker ?? ParkedBlockerMarker.ToStatus(
            ParkedBlockerCatalog.Build(targetState, reason: null, parkedAt: atUtc), atUtc);
        // Human Review is also the ordinary acceptance lane. An unexplained
        // synthetic park there is not an operator question and must not add a
        // false open item to a missing-result scaffold.
        if (targetState == TaskStates.HumanReview
            && park?.Reason?.Contains("Parked with no recorded cause.", StringComparison.Ordinal) == true
            && string.IsNullOrWhiteSpace(park.Decision?.Question))
            return null;
        return park;
    }

    private static string ResolveScaffoldResult(TaskInfo task, string targetState)
    {
        if (targetState == TaskStates.Escalated) return "NeedsInput";

        try
        {
            var logPath = TaskPaths.CliOutputLog(task.FolderPath);
            if (File.Exists(logPath))
            {
                var classified = TerminalRunOutcomeClassifier.TryClassifyRenderedLog(
                    File.ReadAllText(logPath));
                var result = classified?.Outcome.ProtocolResult;
                if (result is "Success" or "Failed" or "NoOp" or "Blocked" or "NeedsInput" or "Partial")
                {
                    return result;
                }
            }
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "TaskTransitionService: scaffold outcome log read is best-effort");
            // The lane fallback below is deliberately conservative.
        }

        return targetState == TaskStates.Completed ? "Success" : "Partial";
    }

    private static string ResolveGradeReference(TaskInfo task)
    {
        var gradeTag = (task.Tags ?? [])
            .FirstOrDefault(tag =>
                tag.StartsWith("code-review:grade-", StringComparison.OrdinalIgnoreCase));
        var grade = gradeTag?["code-review:grade-".Length..].Trim().ToUpperInvariant();
        string? artifact = null;
        try
        {
            artifact = Directory.EnumerateFiles(
                    task.FolderPath,
                    "code-review-grade*.md",
                    SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ThenByDescending(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
                .Select(Path.GetFileName)
                .FirstOrDefault();
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "TaskTransitionService: scaffold grade artifact enumeration is best-effort");
            // A tag still supplies the recorded grade when enumeration fails.
        }

        if (!string.IsNullOrWhiteSpace(grade) && !string.IsNullOrWhiteSpace(artifact))
            return $"{grade} ([{artifact}]({artifact}))";
        if (!string.IsNullOrWhiteSpace(grade))
            return $"{grade} (grade artifact not found)";
        if (!string.IsNullOrWhiteSpace(artifact))
            return $"See [{artifact}]({artifact})";
        return "Not recorded";
    }

    private static string ResolveDeliverablesReference(TaskInfo task)
    {
        // Research cards deliver one primary HTML report (AGT-2417 convention);
        // the scaffold links it so the Result tab names the actual deliverable.
        var report = Path.Combine(TaskPaths.ResultsDir(task.FolderPath), "report.html");
        if (TaskModes.IsReportOnly(task.Mode) && File.Exists(report))
            return "[results/report.html](results/report.html)";

        var path = Path.Combine(TaskPaths.ResultsDir(task.FolderPath), "deliverables.md");
        return File.Exists(path)
            ? "[results/deliverables.md](results/deliverables.md)"
            : "Not recorded";
    }

    private string ResolveIntegrationReference(TaskInfo task)
    {
        if (_integrationStatus == null)
            return "Not computed (integration projection unavailable)";

        try
        {
            var lookup = _integrationStatus.BuildLookup([task]);
            if (!lookup.TryGetValue(task.TaskKey, out var status))
                return $"Not applicable in `{task.State}`";
            return FormatIntegrationReference(status);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "result-scaffold-integration-read-failed project={Project} job={JobId}",
                task.ProjectName,
                task.Id);
            return "Unknown (integration projection failed)";
        }
    }

    private static string FormatIntegrationReference(TaskIntegrationStatus status)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append('`').Append(SingleLine(status.Status)).Append("` on `")
            .Append(SingleLine(status.IntegrationBranch)).Append('`');
        if (!string.IsNullOrWhiteSpace(status.Sha))
            sb.Append(" at `").Append(SingleLine(status.Sha)).Append('`');
        if (!string.IsNullOrWhiteSpace(status.Detail))
            sb.Append(" (").Append(SingleLine(status.Detail)).Append(')');
        return sb.ToString();
    }

    private static string SingleLine(string? value)
        => (value ?? string.Empty)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

    /// <summary>
    /// AGT-3564 - the admission checks of a Human Review to Completed move
    /// without an override, run through <see cref="AdmitTransition"/> like the
    /// move itself, so the first refusal named here is the one the move
    /// answers. The preview writes nothing: it reports no unusable settlement,
    /// and it neither records nor repairs a batch-gate containment. A card the
    /// move could still repair reads as refused here; a card refused by the
    /// move never reads as admitted.
    /// </summary>
    public CompletionAdmissionPreview PreviewCompletion(TaskInfo info, CancellationToken ct = default)
        => PreviewCompletion(info, overrideReason: null, ct);

    internal CompletionAdmissionPreview PreviewCandidateCompletion(TaskInfo info, CancellationToken ct)
        => PreviewCompletion(info, overrideReason: null, ct, includeQueuedRound: true);

    internal CompletionAdmissionPreview PreviewCandidateCompletion(TaskInfo info, string overrideReason, CancellationToken ct)
        => PreviewCompletion(info, overrideReason, ct, includeQueuedRound: true);

    internal CompletionAdmissionPreview PreviewCompletion(TaskInfo info, string? overrideReason, CancellationToken ct)
        => PreviewCompletion(info, overrideReason, ct, includeQueuedRound: false);

    private CompletionAdmissionPreview PreviewCompletion(
        TaskInfo info, string? overrideReason, CancellationToken ct, bool includeQueuedRound)
    {
        var queuedRound = includeQueuedRound && info.State == TaskStates.Ready && info.PendingIntent is not null;
        if (info.State != TaskStates.HumanReview && !queuedRound)
            return CompletionAdmissionPreview.Refused(CompletionAdmissionStages.Lane,
                $"The card is in {info.State}, not in Human Review.");
        if (TaskKinds.IsDecision(info.Kind)
            && DecisionLaneGuard.Refusal(info, TaskStates.Completed, _scanner.GetReferenceIndex()) is { } refusal)
            return CompletionAdmissionPreview.Refused(CompletionAdmissionStages.Decision, refusal);

        var operatorOverride = overrideReason is not null;
        var integrationRequired = IsCompletionIntegrationRequired(info, TaskStates.Completed);
        var admission = AdmitTransition(info, info.Id, info.WatchPath, TaskStates.Completed,
            _settings.Get(info.ProjectName), integrationRequired, acceptsIntegratedDelivery: integrationRequired,
            operatorOverride, reason: overrideReason, cause: null, preview: true, ct, queuedRound: queuedRound);
        // The verification names the merged tree an admitted card or an
        // integration refusal is about; an integrated delivery that the check
        // still refuses lacks a gate on that tree.
        var status = admission.IntegrationStatus;
        if (status is null && integrationRequired
            && admission.RefusalStage is null or CompletionAdmissionStages.IntegrationMissing
            && _integrationStatus is not null)
            status = _integrationStatus.ReadForAcceptance(info);
        var verification = status?.Verification;
        var integration = includeQueuedRound && integrationRequired
            ? status ?? _integrationStatus?.ReadForAcceptance(info)
            : null;
        if (admission.Refusal is { } refused)
            return CompletionAdmissionPreview.Refused(
                IsIntegratedForAcceptance(status) ? CompletionAdmissionStages.IntegrationUnverified : admission.RefusalStage!,
                refused.Message ?? "Acceptance refused by the integration check.", admission.ContentEvidence, verification)
                with { Integration = integration };
        if (operatorOverride && integrationRequired
            && NeedsDurableOperatorAcceptance(admission.IntegrationStatus)
            && BuildDurableOperatorAcceptance(info, null, overrideReason, admission.IntegrationStatus,
                admission.BoundClaim) is null)
            return CompletionAdmissionPreview.Refused(CompletionAdmissionStages.IntegrationMissing,
                OperatorAcceptanceRefusal(admission.IntegrationStatus),
                admission.ContentEvidence, admission.IntegrationStatus?.Verification);
        return CompletionAdmissionPreview.Admitted(admission.ContentDecision!.Message, admission.ContentEvidence, verification)
            with { Integration = integration };
    }

    /// <summary>
    /// Legacy intervention follow-ups were stored as bug cards. The ledger
    /// supplies their code-free intent without rewriting task metadata at
    /// completion. Delivery evidence still outranks that intent.
    /// </summary>
    private bool IsCompletionIntegrationRequired(TaskInfo info, string targetState)
        => AcceptanceIntegrationPolicy.IsIntegrationRequired(targetState == TaskStates.Completed
            && info.RequiresIntegration is null
            && _failureInterventions?.IsInterventionFollowUp(info) == true
            ? info with { NoBranchExpected = true }
            : info);

    /// <summary>
    /// The admission facts of a lane move, or the first refusal with the stage
    /// that gave it (<see cref="CompletionAdmissionStages"/>).
    /// </summary>
    private sealed record TransitionAdmission(
        TaskInfo Info,
        AcceptanceLineageDecision? Lineage,
        CompletionContentFacts? ContentEvidence,
        CompletionContentDecision? ContentDecision,
        TaskIntegrationStatus? IntegrationStatus,
        TaskCompletionClaim? BoundClaim,
        string? RefusalStage = null,
        MoveJobOutcome? Refusal = null);

    /// <summary>
    /// The admission checks of a lane move, in the order the move answers
    /// them: acceptance lineage, content verdict, batch gate, integration,
    /// escalation, completion contract, and claim binding. <see cref="MoveAsync"/>
    /// applies the result; <see cref="PreviewCompletion"/> runs the same checks
    /// with <paramref name="preview"/> set, which skips every write.
    /// </summary>
    private TransitionAdmission AdmitTransition(
        TaskInfo info,
        string jobId,
        string? watchPath,
        string targetState,
        ProjectSettings settings,
        bool integrationRequired,
        bool acceptsIntegratedDelivery,
        bool operatorOverride,
        string? reason,
        string? cause,
        bool preview,
        CancellationToken ct,
        bool requireCoveringPublicationProof = false,
        bool requireVerifiedPublication = false,
        bool queuedRound = false,
        PreparedPublication? preparedPublication = null)
    {
        var fromState = info.State;
        var acceptanceLineage = acceptsIntegratedDelivery
            ? TaskSwitchTrace.Run("admission.lineage", () => DecideAcceptanceLineage(info, operatorOverride))
            : null;
        CompletionContentFacts? contentEvidence = null;
        CompletionContentDecision? contentDecision = null;
        TransitionAdmission Refuse(string stage, MoveJobOutcome outcome)
            => new(info, acceptanceLineage, contentEvidence, contentDecision, null, null, stage, outcome);

        if (targetState == TaskStates.Completed && targetState != fromState
            && _services?.GetService<DesignReviewDecisions>() is { } design
            && TaskSwitchTrace.Run("admission.design", () => design.ForDelivery(info, _attemptAuthority))
                .FirstOrDefault(item => item.BlocksAcceptance) is { } blocker)
            return Refuse(CompletionAdmissionStages.Decision,
                new MoveJobOutcome(MoveJobStatus.DesignDecisionRequired, blocker.Message) { DesignDecision = blocker });

        // AGT-3076: the content verdict lives in the same authority store as
        // the lost RunAttempt, so the content gaps would only be symptoms.
        // Name the cause instead.
        if (acceptanceLineage is
            { Admission: AcceptanceLineageAdmission.Refuse, Check: AgentStudio.Review.ReviewSubjectAttemptCheck.NoCurrentRunAttempt })
            return Refuse(CompletionAdmissionStages.Lineage,
                new MoveJobOutcome(MoveJobStatus.IntegrationFailed, acceptanceLineage.Message, info.FolderPath));
        if (targetState == TaskStates.Completed && fromState != TaskStates.Completed)
        {
            contentEvidence = TaskSwitchTrace.Run("admission.content",
                () => CompletionContentEvidence.Read(info, _attemptAuthority));
            contentDecision = CompletionContentPolicy.Decide(contentEvidence with
            {
                OperatorOverride = operatorOverride,
                OverrideReason = reason,
            });
            if (!preview && contentEvidence.Settlement is { } settlement)
                ReportUnusableSettlement(info, settlement, contentDecision);
            if (!contentDecision.Accepted)
            {
                if (!preview)
                    _timeline?.Append(info.FolderPath, TimelineEventKinds.CompletionContentRefused,
                        cause ?? TimelineActors.System, contentDecision.Message,
                        details: new Dictionary<string, string>
                        {
                            ["code"] = "completion-content-gap",
                            ["text"] = contentDecision.Message,
                            ["currentBriefVersion"] = contentEvidence.CurrentBriefVersion,
                            ["deliveryBriefVersion"] = contentEvidence.DeliveryBriefVersion ?? "unknown",
                            ["reviewBriefVersion"] = contentEvidence.ReviewBriefVersion ?? "unknown",
                        });
                return Refuse(CompletionAdmissionStages.Content,
                    new MoveJobOutcome(MoveJobStatus.IntegrationFailed, contentDecision.Message, info.FolderPath)
                    { ContentReview = contentEvidence });
            }
        }
        var recordedContainment = false;
        if ((targetState == TaskStates.HumanReview && fromState == TaskStates.AutoReview
             || targetState == TaskStates.Completed && (fromState == TaskStates.HumanReview || queuedRound))
            && TaskSwitchTrace.Run("admission.batch-gate", () => BatchGateReleaseFailure(info, ct, out recordedContainment,
                repairContainedFallback: !preview && fromState == TaskStates.HumanReview, preview, preparedPublication)) is { } batchFailure)
            return Refuse(CompletionAdmissionStages.BatchGate,
                new MoveJobOutcome(MoveJobStatus.IntegrationFailed, batchFailure, info.FolderPath));
        // AGT-3139: the containment mapping is integration evidence. The status
        // checks below and the delivery reconciler read it from the card.
        if (recordedContainment && _scanner.FindJob(jobId, watchPath) is { } contained
            && contained.State == fromState)
            info = contained;

        // AGT-5691: every check of this admission reads the same integration
        // status; nothing between them writes to the card or the repository.
        TaskIntegrationStatus? integrationStatus = null;
        var integrationRead = false;
        TaskIntegrationStatus? Integration()
        {
            if (integrationRead) return integrationStatus;
            integrationStatus = TaskSwitchTrace.Run("admission.integration", () => ReadIntegrationForAcceptance(info, preview));
            integrationRead = true;
            return integrationStatus;
        }

        // Human acceptance is a quality decision, never an integration trigger.
        // Coding deliveries must already be present in the effective integration
        // branch. This check retains current-attempt lineage validation and
        // refuses a stale, failed, or pending delivery without invoking Git.
        if (acceptsIntegratedDelivery
            && ValidateIntegratedAcceptance(info, settings, operatorOverride, acceptanceLineage, Integration, requireCoveringPublicationProof,
                requireVerifiedPublication) is { } integrationRefusal)
            return Refuse(acceptanceLineage?.Admission == AcceptanceLineageAdmission.Refuse
                    ? CompletionAdmissionStages.Lineage : CompletionAdmissionStages.IntegrationMissing,
                integrationRefusal);

        if (fromState == TaskStates.Escalated
            && targetState == TaskStates.Completed
            && !operatorOverride
            && !CanCompleteEscalatedJob(info, settings))
        {
            return Refuse(CompletionAdmissionStages.Contract, new MoveJobOutcome(
                MoveJobStatus.Failure,
                $"Escalated tasks can only be accepted after their latest task commit is integrated into "
                + $"{ResolveIntegrationBranch(info, settings)}."));
        }

        // AGT-2817 - the completion contract. Entering the delivered lane is
        // the moment the card starts claiming a delivery, so this is where the
        // claim is checked and recorded: a delivery contained in the
        // published integration branch, or a named deliverable without code.
        // The same rule applies to operator and automated moves.
        CompletionContractDecision? completionContract = null;
        TaskIntegrationStatus? completionIntegrationStatus = null;
        if (targetState == TaskStates.Completed
            && fromState != TaskStates.Completed)
        {
            completionIntegrationStatus = Integration();
            completionContract = TaskSwitchTrace.Run("admission.contract", () => DecideCompletionContract(
                info,
                settings,
                integrationRequired,
                operatorOverride,
                reason,
                cause ?? (operatorOverride ? "operator:unspecified" : null),
                completionIntegrationStatus));
            // Every completion needs a delivery claim, including automated
            // transitions when the legacy guarded-delivery setting is off.
            if (!completionContract.Accepted || completionContract.Claim is null)
            {
                return Refuse(CompletionAdmissionStages.Contract, new MoveJobOutcome(
                    MoveJobStatus.IntegrationFailed,
                    completionContract.Message ?? "Completion has no delivery claim.",
                    info.FolderPath));
            }
        }
        var contentClaim = completionContract?.Claim;
        if (contentClaim is not null && contentEvidence is not null)
        {
            // A code-free operator resolution already names its evidence.
            // Record the content gap below without replacing that claim with
            // wording about an unproven repository delivery.
            var replaceClaimForContent = contentDecision?.Overridden == true
                && !(contentClaim.Basis == CompletionClaimBases.DeliverableWithoutCode
                    && contentClaim.Reason is not null);
            contentClaim = contentClaim with
            {
                Basis = replaceClaimForContent
                    ? CompletionClaimBases.OperatorOverride : contentClaim.Basis,
                Evidence = AppendLineageEvidence(
                    replaceClaimForContent ? contentDecision!.Message : contentClaim.Evidence,
                    acceptanceLineage),
                Reason = contentDecision?.Overridden == true ? reason?.Trim() : contentClaim.Reason,
                CurrentBriefVersion = contentEvidence.CurrentBriefVersion,
                DeliveryBriefVersion = contentEvidence.DeliveryBriefVersion,
                ReviewBriefVersion = contentEvidence.ReviewBriefVersion,
                ContentAspect = contentEvidence.RequiredAspect,
                ContentStatus = contentEvidence.ContentStatus,
                ContentSummary = contentEvidence.ContentSummary,
                ContentEvidenceChecked = contentEvidence.EvidenceChecked,
                ContentMissing = contentEvidence.Missing,
                RanAspects = contentEvidence.RanAspects,
                SkippedAspects = contentEvidence.SkippedAspects,
            };
        }
        if (contentClaim?.Basis == CompletionClaimBases.IntegratedDelivery
            && completionIntegrationStatus?.Verification is { State: IntegrationVerificationStates.Verified } gate)
        {
            var gateStep = string.Equals(completionIntegrationStatus.IntegrationBranch, "main", StringComparison.OrdinalIgnoreCase)
                ? "pre-main-test-gate" : AgentStudio.Integration.IntegrationGateJournal.PreDevelopBuildGateStep;
            var gateName = gate.Evidence == IntegrationVerificationEvidence.PublishedGate
                ? gate.Reason
                : gate.Evidence is IntegrationVerificationEvidence.MergeGate
                    or IntegrationVerificationEvidence.GateRun
                    or IntegrationVerificationEvidence.GateReceipt
                    ? $"Gate {gateStep} of {info.Key ?? info.TaskKey} returned {gate.GateVerdict ?? "verified"} on "
                      + $"{completionIntegrationStatus.IntegrationBranch} tree {gate.Sha}."
                    : $"Verification record {gate.Evidence} on {completionIntegrationStatus.IntegrationBranch} "
                      + $"tree {gate.Sha}: {gate.Reason}";
            contentClaim = contentClaim with
            {
                Evidence = $"{contentClaim.Evidence} {gateName}"
                    + (gate.GateNeutralCommits.Count == 0 ? string.Empty
                        : $" Verification-neutral commits: {string.Join(", ", gate.GateNeutralCommits)}."),
            };
        }
        var boundCompletionClaim = contentClaim is null
            ? null : TaskSwitchTrace.Run("admission.claim",
                () => BindCompletionClaim(info, contentClaim, preview, completionIntegrationStatus));
        if (_guardedDelivery && targetState == TaskStates.Completed && integrationRequired
            && contentDecision?.Overridden != true
            && (boundCompletionClaim?.Basis != CompletionClaimBases.IntegratedDelivery
                || string.IsNullOrWhiteSpace(boundCompletionClaim.ResultSha)
                || string.IsNullOrWhiteSpace(boundCompletionClaim.DeliveryEpoch)))
            return Refuse(CompletionAdmissionStages.Binding, new MoveJobOutcome(MoveJobStatus.IntegrationFailed,
                "The integrated delivery cannot be bound to a result SHA and delivery epoch. Recover its delivery evidence before acceptance."));
        return new(info, acceptanceLineage, contentEvidence, contentDecision, completionIntegrationStatus, boundCompletionClaim);
    }

    /// <summary>
    /// Matches the card's review subject against the attempt authority store.
    /// Null when there is no subject or no authority to match against.
    /// </summary>
    /// <summary>
    /// AGT-3467: completion and the acceptance backstop name the settlement
    /// that gave no content verdict. A journal that reads as repair also
    /// leaves one timeline diagnostic on the card.
    /// </summary>
    private void ReportUnusableSettlement(
        TaskInfo info, CompletionSettlementProblem settlement, CompletionContentDecision decision)
    {
        _logger.LogWarning(
            "completion-content-settlement-unusable job={JobId} review={ReviewAttemptId} kind={Kind} reason={Reason} accepted={Accepted}",
            info.Id, settlement.ReviewAttemptId, settlement.Kind, settlement.Reason, decision.Accepted);
        if (settlement.Kind != CompletionSettlementProblem.JournalRepair
            || settlement.ReviewAttemptId is not { } attemptId || _timeline is null) return;
        try
        {
            RemoteReviewSettlementDiagnostics.RecordRepairOnce(_timeline, info.FolderPath, attemptId, settlement.Reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "TaskTransitionService: the settlement repair diagnostic is best-effort");
        }
    }

    internal AcceptanceLineageDecision? DecideAcceptanceLineage(TaskInfo reviewed, bool operatorOverride)
    {
        var reviewSubject = TaskIntegrationStatusService.CurrentReviewSubject(reviewed);
        if (reviewSubject is null || _attemptAuthority is null) return null;
        var check = AgentStudio.Review.ReviewSubjectStore.CheckCurrentAttempt(
            reviewed.FolderPath,
            reviewSubject,
            _attemptAuthority,
            out var subjectError);
        return AcceptanceAttemptLineagePolicy.Decide(
            check,
            operatorOverride,
            reviewed.TaskKey,
            reviewSubject.RunAttemptId,
            _attemptAuthority.AuthorityEpoch,
            subjectError);
    }

    private MoveJobOutcome? ValidateIntegratedAcceptance(
        TaskInfo reviewed,
        ProjectSettings settings,
        bool operatorOverride,
        AcceptanceLineageDecision? lineage,
        Func<TaskIntegrationStatus?> integration,
        bool requireCoveringPublicationProof, bool requireVerifiedPublication)
    {
        // A lineage refusal is a decision about this card, never a server
        // fault: it answers 409 with the reason.
        if (lineage?.Admission == AcceptanceLineageAdmission.Refuse)
        {
            return new MoveJobOutcome(
                MoveJobStatus.IntegrationFailed,
                lineage.Message,
                reviewed.FolderPath);
        }

        var status = integration();
        var verification = status?.Verification;
        if (IsIntegratedForAcceptance(status))
        {
            // AGT-3002: a contained delivery whose tree never passed a gate is
            // not accepted on containment alone. The operator may still take
            // that responsibility explicitly with an override.
            if ((!operatorOverride || requireCoveringPublicationProof) && verification?.UncoveredPublication is { } uncovered)
                return new MoveJobOutcome(MoveJobStatus.IntegrationFailed, verification.Reason, reviewed.FolderPath)
                { UncoveredPublication = uncovered };
            if (operatorOverride && !requireCoveringPublicationProof && !requireVerifiedPublication
                || IntegrationVerificationStates.PermitsCompletion(verification))
                return null;
            return new MoveJobOutcome(
                MoveJobStatus.IntegrationFailed,
                AgentStudio.Gates.VerifyDefinitionPolicy.DescribesMissingDefinition(verification?.Reason)
                    ? "Acceptance needs verification, but `.agent-studio/project.yml` is missing a usable `commands.build` or `commands.test` setting; ask a project Admin or Owner to configure it and rerun verification."
                    : DescribeVerificationRefusal(verification),
                reviewed.FolderPath);
        }

        var integrationBranch = ResolveIntegrationBranch(reviewed, settings);
        var detail = string.IsNullOrWhiteSpace(status?.Detail)
            ? "The current delivery is not an ancestor of the integration branch."
            : status.Detail;
        return new MoveJobOutcome(
            MoveJobStatus.IntegrationFailed,
            $"Acceptance does not integrate deliveries. The task remains in Human Review because its current delivery is "
            + $"'{status?.Status ?? IntegrationStatuses.Pending}' on '{integrationBranch}'. {detail}",
            reviewed.FolderPath);
    }

    /// <summary>
    /// The shared active-batch membership guard (AGT-3719). It runs before any
    /// side effect of the move, for every operator cause, so the single move,
    /// the batch move and every other operator route refuse the same move.
    /// </summary>
    private MoveJobOutcome? ActiveBatchMemberRefusal(TaskInfo info, string targetState,
        string? cause, string? batchWithdrawalId)
    {
        if (_batchGateStore is null
            || !AgentStudio.Gates.ActiveBatchMemberGuardPolicy.IsOperatorCause(cause)
            || !AgentStudio.Gates.ActiveBatchMemberGuardPolicy.LeavesAutoReview(info.State, targetState))
            return null;
        var membership = new AgentStudio.Gates.ActiveBatchMemberGuard(_batchGateStore).Find(info, targetState);
        if (membership is null
            || string.Equals(membership.BatchId, batchWithdrawalId, StringComparison.Ordinal))
            return null;
        return new MoveJobOutcome(MoveJobStatus.ActiveBatchMember,
            AgentStudio.Gates.ActiveBatchMemberGuardPolicy.Message(membership), info.FolderPath)
        {
            ActiveBatch = membership,
        };
    }

    internal bool HasAcceptanceBatchGateRefusal(TaskInfo task, CancellationToken ct)
        => BatchGateReleaseFailure(task, ct, out _, repairContainedFallback: false, preview: true) is not null;

    private string? BatchGateReleaseFailure(TaskInfo task, CancellationToken ct,
        out bool recordedContainment, bool repairContainedFallback, bool preview = false, PreparedPublication? prepared = null)
    {
        recordedContainment = false;
        var failure = ReadBatchGateFailure(task, out var ownership, out var projection, out var authorityKey);
        if (ownership is null || projection is null) return failure;
        if (failure is null)
        {
            if (!preview && ownership.ContainedInSha is not null
                && AgentStudio.Gates.BatchGateOwnershipStore.IsCurrentGeneration(ownership, projection))
                recordedContainment = RecordContainmentMapping(task, ownership);
            return null;
        }
        // Batch publication recovery owns Auto Review release. Repairing its
        // marker here can move a card before the published batch is recovered.
        if (!repairContainedFallback) return failure;
        if (!AgentStudio.Gates.BatchGateOwnershipStore.IsCurrentGeneration(
                ownership, projection)) return failure;
        try
        {
            var repo = _git.ResolveRepoRootForWatchPath(task.WatchPath);
            if (repo is null) return failure;
            // A branch fetched before the claim gate needs no network call under it.
            var branch = ownership.Subject.IntegrationBranch;
            var tip = PublishedTipPolicy.Decide(prepared, branch) switch
            {
                PublishedTipSource.Remote => _git.FetchBatchIntegrationTip(repo, branch, ct),
                PublishedTipSource.LastFetch => _git.GetBranchTip(repo, $"origin/{branch}"),
                _ => null,
            };
            if (tip is null || !_git.IsDeliveryPublished(repo, ownership.Subject.ResultSha, tip))
                return failure;
            // The review and marker can both change while the network fetch runs.
            projection = _attemptAuthority!.GetTaskProjection(authorityKey);
            if (!AgentStudio.Gates.BatchGateOwnershipStore.IsCurrentGeneration(
                    ownership, projection)) return failure;
            var contained = AgentStudio.Gates.BatchGateOwnershipStore.TryRecordContainment(
                task.FolderPath, ownership, tip, _time);
            if (contained is null) return failure;
            var release = AgentStudio.Gates.BatchGateOwnershipStore.ReleaseFailure(
                contained, projection, _batchGateStore!, task.FolderPath);
            if (release is null) recordedContainment = RecordContainmentMapping(task, contained);
            return release;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Batch gate containment repair failed for {TaskKey}", task.TaskKey);
            return failure;
        }
    }

    /// <summary>
    /// The release failure of the card's batch gate as its files and the attempt
    /// authority say it. Null facts mean that the card has no readable marker.
    /// </summary>
    private string? ReadBatchGateFailure(TaskInfo task, out AgentStudio.Gates.BatchGateOwnership? ownership,
        out AttemptAuthorityProjection? projection, out string authorityKey)
    {
        (ownership, projection, authorityKey) = (null, null, task.Key ?? task.Id);
        try { ownership = AgentStudio.Gates.BatchGateOwnershipStore.Read(task.FolderPath); }
        catch { return "batch-gate-evidence-missing"; }
        if (ownership is null) return null;
        if (_attemptAuthority is null || _batchGateStore is null)
            return "batch-gate-evidence-missing";
        // Same identity rule as the batch gate: the first key the authority knows.
        var attempts = _attemptAuthority;
        authorityKey = new[] { task.Key, task.TaskKey, task.Id }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(value => !attempts.GetTaskProjection(value!).LegacyTask)
            ?? task.Key ?? task.Id;
        projection = attempts.GetTaskProjection(authorityKey);
        return AgentStudio.Gates.BatchGateOwnershipStore.ReleaseFailure(
            ownership, projection, _batchGateStore, task.FolderPath);
    }

    /// <summary>
    /// Persists a containment record as the card's epoch-bound mapping to the
    /// published SHA. Containment by an equivalent tree has no ancestry, so
    /// without it the integration status, and therefore the delivery
    /// reconciler, would read the accepted delivery as missing. True when a
    /// record was added.
    /// </summary>
    private bool RecordContainmentMapping(TaskInfo task,
        AgentStudio.Gates.BatchGateOwnership contained)
    {
        var mapping = AgentStudio.Gates.BatchGateOwnershipStore.ContainmentMapping(
            contained, _time.GetUtcNow());
        if (task.IntegrationRecords.Any(record =>
                string.Equals(record.Id, mapping.Id, StringComparison.OrdinalIgnoreCase)))
            return false;
        var written = _mutations.AppendIntegrationRecordOnFolder(task.FolderPath, mapping);
        if (!written.Succeeded)
            _logger.LogWarning("Batch containment mapping could not be recorded for {TaskKey}",
                task.TaskKey);
        return written.Appended;
    }

    /// <summary>
    /// AGT-2817 - collects the completion-contract facts for one card and runs
    /// the pure decision. Containment is asked of Git through the shared
    /// status service; a missing or unreadable answer becomes
    /// <see cref="CompletionContractPolicy.ContainmentUnknown"/> and is never
    /// reported as "not integrated".
    /// </summary>
    private CompletionContractDecision DecideCompletionContract(
        TaskInfo info,
        ProjectSettings settings,
        bool integrationRequired,
        bool operatorOverride,
        string? reason,
        string? actor,
        TaskIntegrationStatus? status)
    {
        var attributed = info.Commits ?? [];
        var deliverable = NamedDeliverableReader.Read(info);
        var facts = new CompletionContractFacts(
            IntegrationRequired: integrationRequired,
            HasAttributedCommits: attributed.Count > 0,
            HasEffectiveCommits: attributed.Any(TaskCommitSupersession.IsEffectiveDelivery),
            ContainmentStatus: status?.ReachUnavailable == true
                ? CompletionContractPolicy.ContainmentUnknown
                : status?.Status ?? CompletionContractPolicy.ContainmentUnknown,
            ContainmentCommitSha: status?.Sha,
            IntegrationBranch: status?.IntegrationBranch ?? ResolveIntegrationBranch(info, settings),
            OperatorOverride: operatorOverride,
            OverrideReason: reason,
            DeliverablePath: deliverable.Path,
            DeliverableKey: deliverable.Key,
            Actor: actor);
        return CompletionContractPolicy.Decide(facts, _guardedDelivery);
    }

    /// <summary>
    /// Persists the claim onto the moved card and, when the claim rests on
    /// containment, resolves the <c>next-attempt</c> placeholder the shipped
    /// commits should no longer carry. The claim was already staged before the
    /// lane write; this write keeps it with the folder's final location.
    /// Best-effort: the move has already landed and is never undone from here.
    /// </summary>
    private void RecordCompletionClaim(
        string jobId,
        string? watchPath,
        TaskCompletionClaim stamped,
        TaskIntegrationStatus? integrationStatus)
    {
        var moved = _scanner.FindJob(jobId, watchPath);
        if (moved is null) return;

        if (!_mutations.SetCompletionClaimOnFolder(moved.FolderPath, stamped))
        {
            _logger.LogWarning(
                "completion-claim-write-failed project={Project} job={JobId} basis={Basis}",
                moved.ProjectName,
                moved.Id,
                stamped.Basis);
            return;
        }

        if (stamped.Basis != CompletionClaimBases.IntegratedDelivery) return;
        ResolveContainedSupersessionPlaceholders(moved, integrationStatus);
    }

    /// <summary>
    /// AGT-5228: the <c>docs-only</c> acceptance evidence of a Human Review
    /// card, or null when it cannot be read. The operator accept path, the
    /// acceptance rail and the team acceptance right read it here.
    /// </summary>
    internal DocsOnlyAcceptanceEvidence? ReadDocsOnlyEvidence(TaskInfo info, TaskIntegrationStatus? integration = null)
    {
        try
        {
            // Only a documentation page is read from the reviewed commit.
            return DocsOnlyAcceptanceEvidenceReader.Read(info, _attemptAuthority,
                integration ?? _integrationStatus?.ReadForAcceptance(info),
                (sha, path) => _git.ResolveRepoRootForWatchPath(info.WatchPath) is { } repository
                    ? _git.GetFileAtCommitCached(repository, sha, path) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception)
        {
            // The evidence class only annotates an admitted acceptance; it never decides this move.
            _logger.LogWarning(ex, "docs-only-evidence-read-failed project={Project} job={JobId}", info.ProjectName, info.Id);
            return null;
        }
    }

    /// <summary>
    /// AGT-3098 - undoes a claim staged for a move that did not land. The card
    /// keeps the claim it had before, or none.
    /// </summary>
    private void RestoreCompletionClaim(TaskInfo info)
    {
        if (info.CompletionClaim is not null)
        {
            _mutations.SetCompletionClaimOnFolder(info.FolderPath, info.CompletionClaim);
            return;
        }
        TaskJsonFile.RemoveField(info.FolderPath, "completionClaim", _logger);
        _scanner.PublishRoutingFromKnownFolder(info.FolderPath);
    }

    private TaskCompletionClaim BindCompletionClaim(TaskInfo reviewed, TaskCompletionClaim claim,
        bool preview, TaskIntegrationStatus? admittedStatus)
    {
        var subject = TaskIntegrationStatusService.CurrentReviewSubject(reviewed);
        // The admission has just read this status for a card in Human Review.
        var status = preview || reviewed.State == TaskStates.HumanReview
            ? admittedStatus
            : _integrationStatus?.BuildLookup([reviewed]).GetValueOrDefault(reviewed.TaskKey);
        var latest = reviewed.Commits
            .Where(TaskCommitSupersession.IsEffectiveDelivery)
            .OrderBy(commit => commit.DeliveryGeneration ?? 0)
            .ThenBy(commit => commit.At)
            .LastOrDefault();
        return claim with
        {
            ResultSha = subject?.ResultSha ?? latest?.ResultSha ?? latest?.Sha,
            DeliveryEpoch = subject?.RunAttemptId ?? latest?.RunAttemptId
                ?? latest?.DeliveryGeneration?.ToString() ?? latest?.Sha,
            TargetRefFingerprint = status?.TargetRefFingerprint,
        };
    }

    private bool WriteArchiveOverrideAudit(TaskInfo card, string actor, string reason)
    {
        try
        {
            var status = _integrationStatus?.BuildLookup([card]).GetValueOrDefault(card.TaskKey);
            var subject = AgentStudio.Review.ReviewSubjectStore.Read(card.FolderPath);
            var path = Path.Combine(card.WatchPath, ".audit", "archive-overrides.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var row = new
            {
                taskKey = card.TaskKey,
                reason = reason.Trim(),
                actor,
                // ES-2: an operator session's override names the approval and the approving Owner.
                approvalId = OperatorActorScope.Current?.ApprovalId,
                batchId = OperatorActorScope.Current?.BatchId,
                approvedBy = OperatorActorScope.Current?.ApprovedBy is { } approvedBy ? TimelineActors.Human(approvedBy) : null,
                at = _time.GetUtcNow(),
                deliveryEpoch = subject?.RunAttemptId ?? card.CompletionClaim?.DeliveryEpoch,
                resultSha = subject?.ResultSha ?? card.CompletionClaim?.ResultSha,
                targetBranch = status?.IntegrationBranch ?? card.IntegrationBranch,
                targetRefFingerprint = status?.TargetRefFingerprint,
                integrationStatus = status?.Status ?? "unknown",
                recoveryReference = status?.DeliveryRef,
            };
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(System.Text.Json.JsonSerializer.Serialize(row));
            writer.Flush();
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "archive-override-audit-failed task={TaskKey}", card.TaskKey);
            return false;
        }
    }

    private bool RecordArchiveOverride(TaskInfo card, string folder, string actor, string reason,
        FreeArchiveAdmission? admission)
    {
        var status = _integrationStatus?.BuildLookup([card]).GetValueOrDefault(card.TaskKey);
        return _timeline?.Append(folder, "archive_override", actor,
            admission is not null
                ? "An operator principal archived this card with a written reason at confirmation level free. "
                    + $"{OperatorArchivePolicy.DescribeDelivery(status)}"
                : ArchiveOverrideActorPolicy.IsApprovedOperatorSession(actor)
                ? "Operator session archived this card with a written override the Owner approved."
                : "Owner requested a written archive override for this card.",
            details: new Dictionary<string, string>
            {
                ["reason"] = reason.Trim(),
                ["deliveryEpoch"] = card.CompletionClaim?.DeliveryEpoch ?? "unknown",
                ["resultSha"] = card.CompletionClaim?.ResultSha ?? "unknown",
                ["targetBranch"] = status?.IntegrationBranch ?? "unknown",
                ["integrationStatus"] = status?.Status ?? "unknown",
                ["recoveryReference"] = status?.DeliveryRef ?? "unknown",
            }) == true;
    }

    private void TruncateOverrideEvidence(string path, long originalLength)
    {
        try
        {
            if (!File.Exists(path)) return;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
            stream.SetLength(originalLength);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "archive-override-evidence-rollback-failed path={Path}", path);
        }
    }

    /// <summary>
    /// AGT-2817 - a delivery contained in the integration branch is not
    /// superseded. The <c>next-attempt</c> placeholder only ever meant
    /// "requeued, replacement not published yet"; once the commit has shipped,
    /// no replacement is coming, so the placeholder is cleared here as well as
    /// on the reconciliation pass. A named successor is never touched.
    /// </summary>
    private void ResolveContainedSupersessionPlaceholders(
        TaskInfo task,
        TaskIntegrationStatus? status)
    {
        if (status is null) return;
        var contained = status.Repositories
            .SelectMany(repository => repository.Commits)
            .Where(commit => commit.OnIntegrationBranch)
            .Select(commit => commit.Sha)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (contained.Count == 0) return;

        var cleared = _mutations.ResolvePendingSupersessionOnFolder(
            task.FolderPath,
            commit => contained.Contains(commit.Sha));
        if (cleared.Succeeded && cleared.MarkedCommits > 0)
        {
            _logger.LogInformation(
                "supersession-placeholder-resolved project={Project} job={JobId} commits={Count}",
                task.ProjectName,
                task.Id,
                cleared.MarkedCommits);
        }
    }

    private void ClearAcceptanceIntegrationMarkers(TaskInfo accepted)
    {
        _mutations.SetJobPhase(accepted.FolderPath, null);
        var tags = (accepted.Tags ?? [])
            .Where(tag => !IntegrationStatuses.IsPendingTag(tag))
            .ToList();
        if (tags.Count != (accepted.Tags?.Count ?? 0))
            _mutations.SetJobTags(accepted.Id, tags, accepted.WatchPath);
        TryClearAcceptanceIntegrationStatus(accepted);
    }

    /// <summary>
    /// AGT-3756: the refusal names the check that did not pass, the tree it
    /// expected and what it found, like the later-publication refusal of
    /// AGT-3753. Only a verdict without any reason keeps the settings hint.
    /// </summary>
    internal static string DescribeVerificationRefusal(TaskIntegrationVerification? verification)
    {
        const string settingsHint = "ask a project Admin or Owner to check the `commands.build` and `commands.test` settings in `.agent-studio/project.yml` and rerun verification.";
        if (verification is null || string.IsNullOrWhiteSpace(verification.Reason))
            return $"Acceptance needs a passing verification gate for this delivery; {settingsHint}";
        var found = $"state {verification.State ?? "none"}, evidence {verification.Evidence ?? "none"}"
            + (string.IsNullOrWhiteSpace(verification.GateVerdict) ? string.Empty : $", gate verdict {verification.GateVerdict}")
            + (ReviewSubjectStore.IsValidResultSha(verification.Sha) ? $" on {verification.Sha}" : string.Empty);
        return "Acceptance needs a passing verification gate for this delivery; the integration verification check expected "
            + $"{IntegrationVerificationStates.Verified} gate evidence for a tree that contains it and found {found}. "
            + verification.Reason.Trim();
    }

    /// <summary>
    /// The slow reads of an acceptance, done before the caller takes the claim
    /// gate (AGT-5691). The integration facts are cached for the refs they were
    /// read from. A card whose batch evidence does not match its delivery needs
    /// the published branch from the remote; the result of that fetch is returned
    /// for <see cref="MoveAsync"/>. Decides and writes nothing; the admission
    /// checks every fact itself.
    /// </summary>
    internal PreparedPublication? PrepareAcceptance(TaskInfo card, CancellationToken ct)
    {
        if (card.State is not (TaskStates.HumanReview or TaskStates.Ready or TaskStates.Escalated)) return null;
        try
        {
            ReadIntegrationForAcceptance(card, preview: true);
            if (card.State != TaskStates.HumanReview
                || ReadBatchGateFailure(card, out var ownership, out var projection, out _) is null
                || ownership is null || projection is null
                || !AgentStudio.Gates.BatchGateOwnershipStore.IsCurrentGeneration(ownership, projection)
                || _git.ResolveRepoRootForWatchPath(card.WatchPath) is not { } repo) return null;
            var branch = ownership.Subject.IntegrationBranch;
            return new PreparedPublication(branch, _git.FetchBatchIntegrationTip(repo, branch, ct) is not null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "acceptance-preparation-failed task={TaskKey}", card.TaskKey);
            return null;
        }
    }

    private TaskIntegrationStatus? ReadIntegrationForAcceptance(TaskInfo job, bool preview)
        => preview ? _integrationStatus?.ReadForAcceptance(job) : _integrationStatus?.BuildForAcceptance(job);

    private bool IsIntegratedForAcceptance(TaskIntegrationStatus? status)
        =>
        // AGT-2849: the merge is the acceptance boundary; publishing it is the
        // push step's job and is recovered by the integration push backstop. A
        // delivery that is merged but not pushed yet must therefore not be sent
        // back to Human Review - its badge says merged-locally until the push
        // lands, which is exactly the honesty this distinction is for.
        _guardedDelivery
            ? status?.Status == IntegrationStatuses.Integrated
            : IntegrationStatuses.IsMerged(status?.Status);

    private string ResolveIntegrationBranch(TaskInfo job, ProjectSettings settings)
    {
        var candidate = TaskIntegrationBranch.Name(
            settings.IntegrationBranch,
            fallback: string.Empty);
        var repoRoot = _git.ResolveRepoRootForWatchPath(job.WatchPath)
            ?? (string.IsNullOrWhiteSpace(job.WatchPath) ? null : job.WatchPath);
        return string.IsNullOrWhiteSpace(repoRoot)
            ? candidate
            : _git.ResolveIntegrationBranch(repoRoot, candidate);
    }

    private static string? AppendLineageEvidence(string? evidence, AcceptanceLineageDecision? lineage)
    {
        if (lineage?.Admission != AcceptanceLineageAdmission.AcceptOnDeliveryEvidence) return evidence;
        return string.IsNullOrWhiteSpace(evidence) ? lineage.Message : $"{evidence} {lineage.Message}";
    }

    /// <summary>
    /// AGT-3076 - the override accepted a card whose RunAttempt the authority
    /// store no longer holds. The timeline names that and the delivery
    /// evidence the acceptance rests on instead.
    /// </summary>
    private void RecordAcceptanceWithoutRunAttempt(
        TaskInfo accepted,
        string? actor,
        string? reason,
        AcceptanceLineageDecision lineage,
        TaskIntegrationStatus? integration)
    {
        var subject = AgentStudio.Review.ReviewSubjectStore.Read(accepted.FolderPath);
        var commits = (accepted.Commits ?? [])
            .Where(TaskCommitSupersession.IsEffectiveDelivery)
            .Select(commit => commit.Sha)
            .Where(sha => !string.IsNullOrWhiteSpace(sha))
            .ToArray();
        _timeline?.Append(
            accepted.FolderPath,
            TimelineEventKinds.AcceptedWithoutRunAttempt,
            actor ?? "operator:unspecified",
            lineage.Message ?? "Accepted without a run attempt in the current authority epoch.",
            details: new Dictionary<string, string>
            {
                ["reason"] = reason?.Trim() ?? "",
                ["authorityEpoch"] = _attemptAuthority?.AuthorityEpoch.ToString(
                    System.Globalization.CultureInfo.InvariantCulture) ?? "unknown",
                ["subjectRunAttemptId"] = subject?.RunAttemptId ?? "unknown",
                ["integrationStatus"] = integration?.Status ?? "unknown",
                ["integrationBranch"] = integration?.IntegrationBranch ?? "unknown",
                ["integrationSha"] = integration?.Sha ?? "unknown",
                ["deliveryRef"] = integration?.DeliveryRef
                    ?? subject?.ImmutableResultRef ?? subject?.ResultRef ?? "unknown",
                ["resultSha"] = subject?.ResultSha ?? "unknown",
                ["commits"] = commits.Length == 0 ? "none" : string.Join(",", commits),
            });
    }

    private bool NeedsDurableOperatorAcceptance(TaskIntegrationStatus? status)
        => _guardedDelivery || IntegrationStatuses.IsMerged(status?.Status);

    private static string OperatorAcceptanceRefusal(TaskIntegrationStatus? status)
        => status?.Verification is { UncoveredPublication: not null, Reason: { } remedy }
            ? remedy : "Operator acceptance needs a published tree that contains the current delivery.";

    private TaskIntegrationRecord? BuildDurableOperatorAcceptance(
        TaskInfo accepted, string? actor, string? reason,
        TaskIntegrationStatus? status, TaskCompletionClaim? claim)
    {
        var root = _git.ResolveRepoRootForWatchPath(accepted.WatchPath);
        if (root is null) return null;
        var branch = TaskIntegrationBranch.Name(status?.IntegrationBranch
            ?? _settings.Get(accepted.ProjectName).IntegrationBranch);
        var published = _git.GetBranchTip(root, _git.HasOriginRemote(root)
            ? $"refs/remotes/origin/{branch}" : $"refs/heads/{branch}");
        var delivery = claim?.ResultSha;
        if (!ReviewSubjectStore.IsValidResultSha(delivery))
            delivery = status?.Sha;
        if (!ReviewSubjectStore.IsValidResultSha(published) || !ReviewSubjectStore.IsValidResultSha(delivery)) return null;
        var verifiedTree = status?.Status == IntegrationStatuses.Integrated
            && status.Verification is { State: IntegrationVerificationStates.Verified } verified
                ? verified.GateNeutralCommits.FirstOrDefault() ?? verified.Sha : null;
        if (verifiedTree is not null && (!ReviewSubjectStore.IsValidResultSha(verifiedTree)
                || !_git.IsAncestor(root, verifiedTree, published!))) return null;
        if (verifiedTree is null && !_git.IsDeliveryPublished(root, delivery!, published!)) return null;

        var subject = ReviewSubjectStore.Read(accepted.FolderPath);
        var baseSha = subject is not null
            && string.Equals(subject.ResultSha, delivery, StringComparison.OrdinalIgnoreCase)
            && ReviewSubjectStore.IsValidResultSha(subject.BaseSha)
                ? subject.BaseSha : null;
        var commits = DeliveryGenerationPolicy.CurrentDeliveryCommits(
                accepted.Commits ?? [], delivery!, baseSha,
                (ancestor, descendant) => _git.IsAncestor(root, ancestor, descendant))
            .Select(commit => commit.Sha)
            .ToList();
        if (verifiedTree is null && commits.Any(commit => !_git.IsDeliveryPublished(root, commit, published!))) return null;
        var external = AgentStudio.Integration.ExternalPublishedVerificationStore.Read(accepted.WatchPath)
            .FirstOrDefault(item => AgentStudio.Integration.IntegrationVerificationProjection.SameBranch(item.IntegrationBranch, branch)
                && _git.IsAncestor(root, item.CandidateSha, published!)
                && _git.IsDeliveryPublished(root, delivery!, item.CandidateSha));
        var record = new TaskIntegrationRecord
        {
            Id = $"operator-acceptance-{(verifiedTree ?? published!)[..12]}-{delivery![..12]}",
            Classification = IntegrationRecordClasses.IntegratedVerified,
            RecordedAtUtc = _time.GetUtcNow().UtcDateTime,
            AcceptedAtUtc = _time.GetUtcNow().UtcDateTime,
            IntegrationBranch = branch,
            IntegrationSha = verifiedTree ?? published,
            SourceSha = delivery,
            CommitShas = commits,
            Actor = actor ?? "operator:unspecified",
            Reason = reason?.Trim(),
            VerificationHost = external?.VerificationHost,
            SuiteSummary = external?.SuiteSummary,
            LogHash = external?.LogHash,
            Evidence = external is null
                ? "Operator accepted the published containing tree with a written override."
                : $"Operator accepted the published containing tree with external suite verification on {external.CandidateSha}.",
        };
        return record;
    }

    private void RecordOperatorIntegrationOverride(
        TaskInfo accepted,
        string? actor,
        string? reason)
    {
        var tags = (accepted.Tags ?? [])
            .Where(tag => !IntegrationStatuses.IsPendingTag(tag))
            .ToList();
        if (tags.Count != (accepted.Tags?.Count ?? 0))
        {
            _mutations.SetJobTags(accepted.Id, tags, accepted.WatchPath);
            accepted = _scanner.FindJob(accepted.Id, accepted.WatchPath) ?? accepted;
        }

        var now = DateTime.UtcNow;
        _pipelineLog?.RecordStep(accepted.FolderPath, new PipelineStepExecution
        {
            StepId = AgentStudio.Pipeline.PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Skipped,
            StartedAt = now,
            CompletedAt = now,
            Verdict = "operator-override",
            VerdictSummary = "Operator explicitly completed acceptance without integration.",
            Reason = reason,
        });
        try
        {
            AcceptanceIntegrationStatusDocument.WriteOperatorOverride(
                accepted.FolderPath,
                reason,
                now);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "acceptance-integration-status-write-failed project={Project} job={JobId} outcome=OperatorOverride",
                accepted.ProjectName,
                accepted.Id);
        }
        RecordIntegrationEvent(
            accepted,
            TimelineEventKinds.IntegrationOverridden,
            actor,
            "Operator explicitly completed acceptance without integration.",
            "OperatorOverride",
            reason);
    }

    private void TryClearAcceptanceIntegrationStatus(TaskInfo task)
    {
        try
        {
            AcceptanceIntegrationStatusDocument.Clear(task.FolderPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "acceptance-integration-status-clear-failed project={Project} job={JobId}",
                task.ProjectName,
                task.Id);
        }
    }

    private void RecordIntegrationEvent(
        TaskInfo job,
        string kind,
        string? actor,
        string summary,
        string outcome,
        string? detail = null)
    {
        _timeline?.Append(
            job.FolderPath,
            new TimelineEvent
            {
                Ts = DateTime.UtcNow,
                Kind = kind,
                Actor = string.IsNullOrWhiteSpace(actor) ? TimelineActors.System : actor,
                Summary = summary,
                Details = new Dictionary<string, string>
                {
                    ["outcome"] = outcome,
                    ["integrationBranch"] = ResolveIntegrationBranch(
                        job,
                        _settings.Get(job.ProjectName)),
                    ["detail"] = detail ?? string.Empty,
                },
            });
    }

    private void RecordConceptSightReviewCompletion(
        TaskInfo original,
        string? watchPath)
    {
        var moved = _scanner.FindJob(original.Id, watchPath);
        var folder = moved?.FolderPath;
        if (string.IsNullOrWhiteSpace(folder)) return;

        var now = DateTime.UtcNow;
        _pipelineLog?.RecordStep(folder, new PipelineStepExecution
        {
            StepId = AgentStudio.Pipeline.PipelineCatalogue.ConceptSightReviewGateStepId,
            Kind = StepKind.Orchestrator,
            Status = PipelineStepStatus.Passed,
            StartedAt = now,
            CompletedAt = now,
            Verdict = "sight-review-approved",
            VerdictSummary = "Human sight review approved the concept.",
        });
        // Promotion is its own action and records the promotion step itself.
        // Only an acceptance with no promoted slice marks the step skipped.
        if (!AgentStudio.Concept.ConceptPromotionService.HasPromotedSlices(folder, _logger))
        {
            _pipelineLog?.RecordStep(folder, new PipelineStepExecution
            {
                StepId = AgentStudio.Pipeline.PipelineCatalogue.ConceptPromotionStepId,
                Kind = StepKind.Tool,
                Status = PipelineStepStatus.Skipped,
                StartedAt = now,
                CompletedAt = now,
                Verdict = "no-implementation",
                VerdictSummary = "Sight review completed without promoting implementation cards.",
                Reason = "The operator completed the concept without promotion.",
            });
        }
        _pipelineLog?.Complete(folder, now);
        SteerPendingMarker.Clear(folder, _logger);
        _scanner.InvalidateCache(changedPath: SteerPendingMarker.PathFor(folder));
        // A successful lane move owns acceptance. Promotion can happen earlier
        // and must not mark the Dossier accepted while the concept stays in review.
        if (_scanner.BuildPromoteConceptPlan(original.Id, watchPath) is { } plan)
        {
            try
            {
                _services?.GetService<AgentStudio.Concept.ConceptPromotionService>()
                    ?.MarkDossierAccepted(moved ?? original, plan);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Concept Dossier acceptance update failed after the card moved: {JobId}", original.Id);
            }
        }
    }

    private bool CanCompleteEscalatedJob(TaskInfo info, ProjectSettings settings)
    {
        // Read-only/no-code escalations have nothing to integrate; they can be
        // accepted once the operator has made the decision.
        if (TaskModes.IsReadOnly(info.Mode)) return true;
        if (info.Commits.Count == 0 && !info.CodeActivityDetected) return true;
        if (string.IsNullOrWhiteSpace(info.WatchPath) || !Directory.Exists(info.WatchPath)) return false;

        var latest = info.Commits.LastOrDefault()?.Sha ?? info.Commit?.Sha;
        if (string.IsNullOrWhiteSpace(latest)) return false;

        // The task's commits live in the project's CODE repository, which is not
        // necessarily WatchPath: in the dogfooding split WatchPath is the workspace
        // task-store (a separate git repo that does not contain the code SHA).
        // Passing WatchPath straight to IsAncestor checks the wrong repo, so the
        // ancestor probe always fails (rc=128, SHA absent) and NO escalated coding
        // task can ever be accepted. Resolve the real code repo root first.
        var repoRoot = _git.ResolveRepoRootForWatchPath(info.WatchPath) ?? info.WatchPath;
        var integrationBranch = _git.ResolveIntegrationBranch(
            repoRoot,
            settings.IntegrationBranch);
        return _git.IsAncestor(repoRoot, latest, integrationBranch);
    }

    private void EnterPostProcessingPhase(TaskInfo info)
    {
        _mutations.SetJobPhase(info.FolderPath, LifecyclePhases.PostProcessingRunning);
        try
        {
            var now = DateTime.UtcNow;
            PostProcessingLifecycleStore.BeginPostProcessing(
                info.FolderPath,
                now,
                "orchestrator-post-processing",
                "Task execution finished; orchestrator post-processing is running before human review.",
                _logger,
                replaceChecks: true);
            PostProcessingOutcomeLog.Append(info.FolderPath, new PostProcessingOutcomeRecord
            {
                At = now,
                JobId = info.Id,
                Project = info.ProjectName,
                Outcome = PostProcessingOutcomes.FindingsAdded,
                Performer = PostProcessingPerformers.Orchestrator,
                StepId = AgentStudio.Pipeline.PipelineCatalogue.GitCommitAttributionStepId,
                Summary = "Entered orchestrator post-processing after task execution.",
                EvidenceRef = "lifecycle.json"
            }, _logger);
            _logger.LogInformation(
                "post-processing-entered project={Project} job={JobId} performer={Performer}",
                info.ProjectName, info.Id, PostProcessingPerformers.Orchestrator);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write post-processing lifecycle evidence for {JobId}", info.Id);
        }
    }

    /// <summary>
    /// Per-item-atomic batch move. Each item independently routes through
    /// <see cref="MoveAsync"/>, so a failure on one item never rolls back
    /// items that already moved. The result list mirrors the input order
    /// one-for-one with a typed per-item status (<c>moved</c> / <c>not-found</c>
    /// / <c>conflict</c> / <c>rejected</c> / <c>refused</c> / <c>failed</c>). This is the
    /// endpoint backing <c>POST /api/tasks/batch-move</c> and exists so the
    /// LLM never has to fall back to shell <c>mv</c> for a multi-job
    /// restore - the 2026-05-08 incident that motivated this method.
    /// </summary>
    public async Task<IReadOnlyList<BatchMoveItemResult>> BatchMoveAsync(
        IEnumerable<BatchMoveItem> items,
        CancellationToken ct = default,
        string? cause = null)
    {
        var results = new List<BatchMoveItemResult>();
        foreach (var item in items)
        {
            results.Add(await MoveBatchItemAsync(item, ct, cause).ConfigureAwait(false));
        }
        return results;
    }

    /// <summary>
    /// Executes one independently reportable item from a batch. Both the
    /// compatibility <see cref="BatchMoveAsync"/> loop and the background-job
    /// worker use this boundary so validation, outcome mapping and failure
    /// isolation cannot drift between synchronous service callers and HTTP
    /// jobs.
    /// </summary>
    public async Task<BatchMoveItemResult> MoveBatchItemAsync(
        BatchMoveItem item,
        CancellationToken ct = default,
        string? cause = null)
    {
        if (string.IsNullOrWhiteSpace(item.JobId))
        {
            return new BatchMoveItemResult
            {
                JobId = item.JobId ?? "",
                Status = "rejected",
                Message = "jobId is required"
            };
        }

        if (!TaskStates.All.Contains(item.TargetState))
        {
            var msg = TaskStates.NumberedLegacyMap.TryGetValue(item.TargetState, out var renamed)
                ? $"Lane '{item.TargetState}' was renamed in ADR-0025. Use '{renamed}' instead."
                : $"Invalid state. Allowed: {string.Join(", ", TaskStates.All)}";
            return new BatchMoveItemResult
            {
                JobId = item.JobId,
                Status = "rejected",
                Message = msg
            };
        }

        MoveJobOutcome outcome;
        // AGT-4309: compare-and-apply. The revision is compared on the lane-locked
        // recheck, right before the move writes, so a change after the caller's
        // preview skips this item instead of applying a stale answer.
        var revisionChanged = false;
        Func<TaskInfo, IDisposable?>? revisionGuard = string.IsNullOrWhiteSpace(item.ExpectedRevision) ? null : card =>
        {
            if (string.Equals(AgentStudio.Operator.OperatorCoordinationStore.Revision(card.FolderPath),
                    item.ExpectedRevision, StringComparison.Ordinal))
                return RevisionMatched.Instance;
            revisionChanged = true;
            return null;
        };
        try
        {
            outcome = await MoveAsync(
                item.JobId,
                item.TargetState,
                item.WatchPath,
                ct,
                item.TargetIndex,
                cause: string.IsNullOrWhiteSpace(cause) ? TimelineActors.Human("") : cause,
                reason: item.Reason,
                acquireMoveGuard: revisionGuard,
                revokeRun: RunDispositionPolicy.ParseMoveIntent(item.RunIntent) == RunMoveIntent.Revoke).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Batch move item failed for {JobId} -> {Target}", item.JobId, item.TargetState);
            return new BatchMoveItemResult
            {
                JobId = item.JobId,
                Status = "failed",
                Message = ex.Message
            };
        }

        if (revisionChanged && outcome.Status == MoveJobStatus.SourceStateMismatch)
            return new BatchMoveItemResult
            {
                JobId = item.JobId,
                Status = BatchMoveItemStatuses.Skipped,
                Message = $"{BatchMoveItemStatuses.RevisionChanged}: The card changed after the preview; nothing was applied.",
            };

        return outcome.Status switch
        {
            MoveJobStatus.Success =>
                new BatchMoveItemResult { JobId = item.JobId, Status = "moved", Message = outcome.Notice },
            MoveJobStatus.NotFound =>
                new BatchMoveItemResult { JobId = item.JobId, Status = "not-found" },
            MoveJobStatus.TargetFolderExists =>
                new BatchMoveItemResult { JobId = item.JobId, Status = "conflict", Message = outcome.Message },
            MoveJobStatus.DirectoryLocked =>
                new BatchMoveItemResult { JobId = item.JobId, Status = "locked", Message = outcome.Message },
            MoveJobStatus.IntegrationFailed =>
                new BatchMoveItemResult { JobId = item.JobId, Status = "integration-failed", Message = outcome.Message },
            MoveJobStatus.ActiveBatchMember =>
                new BatchMoveItemResult
                {
                    JobId = item.JobId,
                    Status = "refused",
                    Message = $"{AgentStudio.Gates.ActiveBatchMemberGuardPolicy.Code}: {outcome.Message}",
                },
            _ =>
                new BatchMoveItemResult { JobId = item.JobId, Status = "failed", Message = outcome.Message }
        };
    }

    private sealed class RevisionMatched : IDisposable
    {
        public static readonly RevisionMatched Instance = new();
        public void Dispose() { }
    }

    private void ReleaseCliOutputResourcesBeforeMove(TaskInfo info)
    {
        if (_cliRouter == null) return;
        try
        {
            _cliRouter.Get(info.CliType).ReleaseOutputResources(info.TaskKey);
            _logger.LogDebug(
                "task-transition-released-cli-output jobId={JobId} cliType={CliType} target={TaskKey}",
                info.Id, info.CliType, info.TaskKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "task-transition-release-cli-output-failed jobId={JobId} cliType={CliType}",
                info.Id, info.CliType);
        }
    }

    /// <summary>
    /// Deterministic commit-attribution post-step. Gathers the commits in the
    /// task's run SHA-windows (plus the platform auto-commit), runs the pure
    /// <see cref="CommitAttributionService"/> rule engine, and persists the
    /// attributed chain + exclusions via <see cref="TaskMutationService"/>
    /// (never a direct file write). Best-effort: any failure is logged and
    /// swallowed so attribution never blocks the lane transition.
    /// </summary>
    private void RunCommitAttribution(TaskInfo moved, string? watchPath)
    {
        try
        {
            if (_sessions == null) return;

            // Pre-attribution candidate set: the aggregate the runner builds is
            // the raw union of run-range commits and the just-stamped
            // auto-commit - exactly the noisy input the rule engine is meant to
            // clean up.
            var result = CommitAttributionRunner.Run(moved, watchPath, _sessions, _git);
            if (result == null) return;

            _mutations.SetCommitAttributionOnFolder(moved.FolderPath, result.Attributed);
            _logger.LogInformation(
                "commit-attribution jobId={JobId} attributed={Attributed} excluded={Excluded}",
                moved.Id, result.Attributed.Count, result.Excluded.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "commit-attribution post-step failed for {JobId}", moved.Id);
        }
    }

    /// <summary>
    /// Fire-and-forget trigger for the opt-in drift post-steps (DRIFT Nachtrag).
    /// The transition has already committed on disk, so this runs on a detached
    /// task and swallows every failure: a drift run is an expensive extra pass
    /// whose outcome must never feed back into the lane move. The runner itself
    /// self-gates (default-OFF), so when no drift dimension is enabled for the
    /// project this returns almost immediately.
    /// </summary>
    private void TriggerDriftPostSteps(TaskInfo moved, ProjectSettings settings)
    {
        var runner = _driftRunner;
        if (runner == null) return;

        // Detached work: its writes are not the requesting client's own.
        using var detached = AgentStudio.Clients.AmbientClient.Detach();
        _ = Task.Run(async () =>
        {
            try
            {
                await runner.RunAsync(moved.ProjectName, moved.Id, moved.FolderPath, settings, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "drift post-step trigger failed for {JobId}", moved.Id);
            }
        });
    }

    /// <summary>
    /// Re-drives auto-review post-processing for a card the startup-recovery
    /// scan found parked in <c>4-auto-review</c> with unfinished post-processing.
    /// The queue is process-local, so a backend restart can lose its item after
    /// the durable lane transition. The downstream worker re-scans and
    /// self-gates, which makes a redundant recovery enqueue harmless.
    /// </summary>
    public bool RequeueAutoReviewPostProcessing(
        TaskInfo info,
        string source = "startup-recovery",
        DateTime? restartedAtUtc = null)
    {
        if (info.Fixture || !string.Equals(info.State, TaskStates.AutoReview, StringComparison.Ordinal))
            return false;

        var startedAt = (restartedAtUtc ?? DateTime.UtcNow).ToUniversalTime();
        if (!PostProcessingLifecycleStore.BeginPostProcessing(
                info.FolderPath,
                startedAt,
                "orchestrator-post-processing",
                "Post Processing restarted after backend recovery.",
                _logger,
                replaceChecks: true))
        {
            return false;
        }
        _mutations.SetJobPhase(info.FolderPath, LifecyclePhases.PostProcessingRunning);

        try
        {
            var accepted = EnqueueAutoReviewPostProcessing(info, source);
            if (!accepted)
                FailRecoveredPostProcessingAttempt(info, startedAt);
            return accepted;
        }
        catch
        {
            FailRecoveredPostProcessingAttempt(info, startedAt);
            throw;
        }
    }

    /// <summary>
    /// Repairs the durable lifecycle projection when the startup sweep finds a
    /// terminal decision outcome but an older active Post Processing phase or
    /// check survived the process restart.
    /// </summary>
    internal bool ReconcileCompletedAutoReviewPostProcessing(
        TaskInfo info,
        PostProcessingOutcomeRecord decision)
    {
        if (info.Fixture || !string.Equals(info.State, TaskStates.AutoReview, StringComparison.Ordinal))
            return false;

        var failed = !string.Equals(
            decision.Outcome,
            PostProcessingOutcomes.PassToHumanReview,
            StringComparison.Ordinal);
        var finishedAt = decision.At == default ? DateTime.UtcNow : decision.At;
        var detail = string.IsNullOrWhiteSpace(decision.Summary)
            ? $"Recovered terminal Post Processing outcome {decision.Outcome}."
            : decision.Summary;
        var updated = PostProcessingLifecycleStore.Terminalize(
            info.FolderPath,
            finishedAt,
            failed,
            detail!,
            _logger);
        if (updated)
        {
            _mutations.SetJobPhase(
                info.FolderPath,
                failed ? LifecyclePhases.PostProcessingBlocked : LifecyclePhases.AwaitingReview);
        }
        return updated;
    }

    private void FailRecoveredPostProcessingAttempt(TaskInfo info, DateTime startedAtUtc)
    {
        var finishedAt = DateTime.UtcNow < startedAtUtc ? startedAtUtc : DateTime.UtcNow;
        const string detail = "Post Processing recovery could not enqueue a replacement attempt.";
        PostProcessingLifecycleStore.Terminalize(
            info.FolderPath,
            finishedAt,
            failed: true,
            detail,
            _logger,
            onlyWhenActive: true);
        _mutations.SetJobPhase(info.FolderPath, LifecyclePhases.PostProcessingBlocked);
    }

    private bool EnqueueAutoReviewPostProcessing(TaskInfo moved, string source = "progress-to-auto-review")
    {
        var queue = _autoReviewQueue;
        if (queue == null) return false;
        // DP-S8: the transition and the startup recovery (backfill) both pass
        // here, so every unfinished auto-review lane entry gets one subject.
        _postWork?.MaterializeInBackground(moved, source);

        var accepted = queue.Enqueue(new AutoReviewPostProcessingRequest(
            ProjectName: moved.ProjectName,
            JobId: moved.Id,
            WatchPath: moved.WatchPath,
            EnqueuedAtUtc: DateTime.UtcNow,
            Source: source));

        if (accepted)
        {
            _logger.LogInformation(
                "auto-review-postprocessing-enqueued project={Project} job={JobId} source={Source}",
                moved.ProjectName, moved.Id, source);
        }
        else
        {
            _logger.LogWarning(
                "auto-review-postprocessing-enqueue-failed project={Project} job={JobId} source={Source}",
                moved.ProjectName, moved.Id, source);
        }
        return accepted;
    }

    private bool IsRemoteDelivery(TaskInfo task)
    {
        var subject = ReviewSubjectStore.Read(task.FolderPath);
        if (!string.IsNullOrWhiteSpace(subject?.ImmutableResultRef ?? subject?.ResultRef)) return true;

        var key = !string.IsNullOrWhiteSpace(task.Key) ? task.Key
            : !string.IsNullOrWhiteSpace(task.TaskKey) ? task.TaskKey : task.Id;
        var run = _attemptAuthority?.GetTaskProjection(key).CurrentRunAttempt;
        return !string.IsNullOrWhiteSpace(run?.ResultEnvelope?.ImmutableRemoteRef);
    }

    private async Task<TaskCommitInfo?> TryAutoCommitAsync(TaskInfo task, CancellationToken ct)
    {
        var jobId = task.Id;
        var watchPath = task.WatchPath;
        try
        {
            var pathspecs = AttributableAutoCommitPaths(task);
            if (pathspecs.Count == 0) return null;

            var (result, message) = await _git.AutoCommitAsync(jobId, watchPath, ct, pathspecs);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Sha))
            {
                _logger.LogInformation("Auto-commit skipped for {JobId}: {Error}", jobId, result.Error);
                return null;
            }

            var files = _git.GetCommitFiles(jobId, watchPath, result.Sha);
            return new TaskCommitInfo
            {
                Sha = result.Sha,
                ShortSha = result.Sha.Length > 7 ? result.Sha[..7] : result.Sha,
                Message = message,
                FilesChanged = files.Count,
                Files = files.Select(f => f.Path).ToList(),
                At = DateTime.UtcNow
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-commit threw for {JobId}. Moving without a recorded SHA.", jobId);
            return null;
        }
    }

    public async Task<CompletedPushCommitsResult> PushCompletedJobCommitsDetailedAsync(
        TaskInfo job, string strategy, CancellationToken ct = default, CompletedPushCycle? cycle = null)
        => await PushJobCommitsDetailedAsync(job, strategy, requireCompletedState: true, ct, cycle);

    internal CompletedPushCycle PrepareCompletedPushCycle(IReadOnlyCollection<TaskInfo> jobs)
        => new()
        {
            IntegrationStatuses = _integrationStatus?.BuildLookup(jobs
                .Where(job => PushCommits(job).Any(commit => !string.IsNullOrWhiteSpace(commit.Sha)))
                .ToArray()),
        };

    private static IReadOnlyList<TaskCommitInfo> PushCommits(TaskInfo job)
        => job.Commits.Count > 0 ? job.Commits : job.Commit is null ? [] : [job.Commit];

    public async Task<int> PushCompletedJobCommitsAsync(TaskInfo job, string strategy, CancellationToken ct = default)
        => (await PushCompletedJobCommitsDetailedAsync(job, strategy, ct)).Pushed;

    public async Task<int> PushJobCommitsAsync(
        TaskInfo job,
        string strategy,
        bool requireCompletedState,
        CancellationToken ct = default)
        => (await PushJobCommitsDetailedAsync(job, strategy, requireCompletedState, ct)).Pushed;

    /// <summary>
    /// Pushes a job's commits toward the completed-job target branch
    /// (<c>main</c>). Only commits reachable from the card's integrated result
    /// (its <see cref="TaskIntegrationStatus"/> anchor, or its reviewed-result
    /// SHA when no integration verdict exists yet) and not already on the
    /// remote are attempted; anything else is marked
    /// <see cref="CommitPushStatuses.Superseded"/> and never attempted again.
    /// A non-fast-forward rejection backs off through
    /// <see cref="CompletedPushSelectionPolicy.RejectionBackoff"/> before
    /// becoming <see cref="CommitPushStatuses.Rejected"/> and permanently
    /// skipped. A card whose integrated result is already on the remote is
    /// skipped entirely - no per-commit push calls at all (AGT-2761).
    /// <para>AGT-3337: a card whose integration verdict already proves the
    /// delivery on the published integration branch is skipped before any git
    /// call. Every other card reads the remote through one fetch of the
    /// integration branch refspec per repository and <paramref name="cycle"/>,
    /// never a full <c>fetch --prune</c>; the shortcut checks
    /// <c>origin/&lt;integration branch&gt;</c>, not <c>origin/main</c>.</para>
    /// </summary>
    public async Task<CompletedPushCommitsResult> PushJobCommitsDetailedAsync(
        TaskInfo job,
        string strategy,
        bool requireCompletedState,
        CancellationToken ct = default,
        CompletedPushCycle? cycle = null)
    {
        if (AutoPushStrategies.Normalize(strategy) == AutoPushStrategies.Never)
            return CompletedPushCommitsResult.Empty;
        if (requireCompletedState && job.State != TaskStates.Completed)
            return CompletedPushCommitsResult.Empty;

        var pending = PushCommits(job)
            .Where(c => !string.IsNullOrWhiteSpace(c.Sha))
            .OrderBy(c => c.At)
            .ToList();
        if (pending.Count == 0) return CompletedPushCommitsResult.Empty;

        var integrationStatuses = cycle?.IntegrationStatuses ?? _integrationStatus?.BuildLookup([job]);
        var integrationStatus = integrationStatuses?.GetValueOrDefault(job.TaskKey)?.Status;
        if (CompletedPushSelectionPolicy.IsIntegratedByLocalEvidence(integrationStatus))
            return new CompletedPushCommitsResult(0, 0, 0, CardSkippedIntegrated: true);

        var reason = requireCompletedState ? "completed" : "auto-commit";
        var root = _git.ResolveRepoRootForWatchPath(job.WatchPath);
        if (string.IsNullOrWhiteSpace(root))
        {
            // Selection needs git to prove reachability. Without a resolvable
            // repo, fall back to the previous unconditional per-commit attempt
            // so a misconfigured watch path still surfaces its own error.
            var legacyPushed = 0;
            foreach (var commit in pending)
                if (await TryPushCommitAsync(commit.Sha, job.WatchPath, job.ProjectName, job.Id, reason, ct))
                    legacyPushed++;
            return new CompletedPushCommitsResult(legacyPushed, 0, 0, CardSkippedIntegrated: false);
        }

        var integrationBranch = ResolveIntegrationBranch(job, _settings.Get(job.ProjectName));
        if (string.IsNullOrWhiteSpace(integrationBranch)) integrationBranch = "main";
        if ((cycle ?? new CompletedPushCycle()).TryClaimFetch(root))
            _git.FetchIntegrationBranch(root, integrationBranch, ct);

        var anchorSha = ResolveIntegratedAnchorSha(job, pending, integrationStatus, out var isIntegrated);
        var integrationAncestors = _git.GetAncestorShaSet(root, $"origin/{integrationBranch}");
        if (isIntegrated && anchorSha is not null && integrationAncestors.Contains(anchorSha))
            return new CompletedPushCommitsResult(0, 0, 0, CardSkippedIntegrated: true);

        // The push target stays main; PushShaAsync refreshes origin/main itself
        // before it pushes, so a stale mirror here costs at most one no-op check.
        var remoteAncestors = string.Equals(integrationBranch, "main", StringComparison.Ordinal)
            ? integrationAncestors
            : _git.GetAncestorShaSet(root, "origin/main");

        var integratedAncestors = anchorSha is not null
            ? _git.GetAncestorShaSet(root, anchorSha)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var now = _time.GetUtcNow();
        var pushed = 0;
        var skippedSuperseded = 0;
        var rejected = 0;
        var outcomes = new Dictionary<string, CommitPushOutcome>(StringComparer.OrdinalIgnoreCase);

        foreach (var commit in pending)
        {
            bool? reachableFromIntegration = anchorSha is null
                ? null
                : string.Equals(commit.Sha, anchorSha, StringComparison.OrdinalIgnoreCase)
                    || integratedAncestors.Contains(commit.Sha);

            var action = CompletedPushSelectionPolicy.Classify(
                commit,
                isAncestorOfRemote: remoteAncestors.Contains(commit.Sha),
                isAncestorOfIntegration: reachableFromIntegration,
                nowUtc: now);

            if (action == CompletedPushSelectionPolicy.Action.AlreadyRemote)
            {
                if (commit.PushAttempts > 0 || commit.PushNextRetryAtUtc is not null || commit.PushStatus is not null)
                    outcomes[commit.Sha] = CommitPushOutcome.Cleared;
                continue;
            }
            if (action == CompletedPushSelectionPolicy.Action.Superseded)
            {
                skippedSuperseded++;
                if (!string.Equals(commit.PushStatus, CommitPushStatuses.Superseded, StringComparison.Ordinal))
                    outcomes[commit.Sha] = CommitPushOutcome.Superseded(commit);
                continue;
            }
            if (action == CompletedPushSelectionPolicy.Action.Terminal)
            {
                rejected++;
                continue;
            }
            if (action == CompletedPushSelectionPolicy.Action.WaitingBackoff) continue;

            var result = await _git.PushShaAsync(commit.Sha, job.WatchPath, ct);
            if (result.Success)
            {
                _logger.LogInformation("Auto-push {Status} for {JobId} at {Sha} ({Reason})", result.Status, job.Id, commit.Sha, reason);
                if (result.Status == "pushed") pushed++;
                if (commit.PushAttempts > 0 || commit.PushNextRetryAtUtc is not null)
                    outcomes[commit.Sha] = CommitPushOutcome.Cleared;
                continue;
            }

            if (!string.Equals(result.Status, "remote-rejected", StringComparison.Ordinal))
            {
                _logger.LogWarning("Auto-push skipped for {JobId} at {Sha} ({Reason}): {Status} {Error}",
                    job.Id, commit.Sha, reason, result.Status, result.Error);
                if (_bus != null)
                    await _bus.EmitManagedRepoPushFailureAsync(
                        job.ProjectName, job.Id, job.WatchPath, "main", result.Status, result.Error, 1, ct);
                continue;
            }

            // Non-fast-forward: back off instead of retrying every cycle. A
            // single bus event fires only once, at the moment the commit
            // becomes permanently terminal - not on every intermediate
            // rejection, so a diverged remote no longer floods the operator
            // feed the way it flooded the backend log before this fix.
            var outcome = CompletedPushSelectionPolicy.NextRejectionOutcome(commit.PushAttempts, now, result.Error);
            outcomes[commit.Sha] = outcome;
            if (outcome.PushStatus == CommitPushStatuses.Rejected)
            {
                rejected++;
                _logger.LogWarning(
                    "Auto-push permanently rejected for {JobId} at {Sha} after {Attempts} non-fast-forward attempts: {Error}",
                    job.Id, commit.Sha, outcome.PushAttempts, result.Error);
                if (_bus != null)
                    await _bus.EmitManagedRepoPushFailureAsync(
                        job.ProjectName, job.Id, job.WatchPath, "main", result.Status, result.Error, outcome.PushAttempts, ct);
            }
        }

        if (outcomes.Count > 0)
            _mutations.MarkCommitPushOutcomesOnFolder(job.FolderPath, outcomes);

        return new CompletedPushCommitsResult(pushed, skippedSuperseded, rejected, CardSkippedIntegrated: false);
    }

    /// <summary>
    /// The SHA that proves this card's delivery is integrated: the newest
    /// non-superseded pending commit when <see cref="TaskIntegrationStatusService"/>
    /// already proved every attributed commit landed, otherwise the reviewed
    /// fenced delivery's result SHA. Null when neither signal is available, in
    /// which case the caller falls back to attempting every pending commit
    /// unconditionally rather than guessing a commit is superseded.
    /// </summary>
    private static string? ResolveIntegratedAnchorSha(
        TaskInfo job,
        IReadOnlyList<TaskCommitInfo> pending,
        string? integrationStatus,
        out bool isIntegrated)
    {
        isIntegrated = IntegrationStatuses.IsMerged(integrationStatus);
        if (isIntegrated)
        {
            var anchor = pending.LastOrDefault(c => !TaskCommitSupersession.IsSuperseded(c)) ?? pending[^1];
            return anchor.Sha;
        }

        var subject = ReviewSubjectStore.Read(job.FolderPath);
        return subject is not null && ReviewSubjectStore.IsValidResultSha(subject.ResultSha)
            ? subject.ResultSha
            : null;
    }

    private IReadOnlyList<string> AttributableAutoCommitPaths(TaskInfo task)
    {
        var root = _git.ResolveRepoRootForWatchPath(task.WatchPath);
        if (root is null) return [];

        var events = TaskSessionLog.ReadSessionEventsInFolder(task.FolderPath, requireComplete: true);
        if (events.LastOrDefault() is not { RunAttemptId: null, AutoCommitBaseline: { } latest }
            || !WatchPathComparison.PathsEqual(latest.RepositoryRoot, root))
        {
            _logger.LogInformation(
                "Auto-commit skipped for {JobId}: the last run has no baseline for this checkout", task.Id);
            return [];
        }

        // A legacy local session with an unknown checkout could have run here.
        // Its missing baseline cannot establish which paths were clean.
        var first = events.First(e => e.RunAttemptId is null &&
            (e.AutoCommitBaseline is { } baseline
                ? WatchPathComparison.PathsEqual(baseline.RepositoryRoot, root)
                : string.IsNullOrWhiteSpace(e.Cwd) || WatchPathComparison.PathsEqual(GitService.ResolveToplevelOrNull(e.Cwd), root)));
        if (first.AutoCommitBaseline is not { DirtyPaths: { } preExisting })
        {
            _logger.LogInformation(
                "Auto-commit skipped for {JobId}: the first run on this checkout has no dirty-path baseline", task.Id);
            return [];
        }

        if (CommitCandidateGate.ReadDirtyPaths(root) is not { Count: > 0 } dirty) return [];
        var foreign = preExisting.ToHashSet(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var scoped = dirty.Select(entry => entry.Path).Where(path => !foreign.Contains(path)).ToArray();
        if (scoped.Length == 0)
            _logger.LogInformation(
                "Auto-commit skipped for {JobId}: working-tree dirty paths predate the task's first run", task.Id);
        else if (scoped.Length < dirty.Count)
            _logger.LogInformation(
                "Auto-commit for {JobId}: scoping commit to {Count} task-attributable path(s); foreign dirty changes left untouched",
                task.Id, scoped.Length);
        return scoped;
    }

    private async Task<bool> TryPushCommitAsync(string sha, string watchPath, string project, string jobId, string reason, CancellationToken ct)
    {
        try
        {
            var result = await _git.PushShaAsync(sha, watchPath, ct);
            if (result.Success)
            {
                _logger.LogInformation("Auto-push {Status} for {JobId} at {Sha} ({Reason})", result.Status, jobId, sha, reason);
                return result.Status == "pushed";
            }

            _logger.LogWarning("Auto-push skipped for {JobId} at {Sha} ({Reason}): {Status} {Error}",
                jobId, sha, reason, result.Status, result.Error);
            if (_bus != null)
                await _bus.EmitManagedRepoPushFailureAsync(
                    project, jobId, watchPath, "main", result.Status, result.Error, 1, ct);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-push threw for {JobId} at {Sha} ({Reason})", jobId, sha, reason);
            if (_bus != null)
                await _bus.EmitManagedRepoPushFailureAsync(
                    project, jobId, watchPath, "main", "error", ex.Message, 1, ct);
            return false;
        }
    }
}

public sealed record ResultDocumentBackfillOutcome(
    int Scanned,
    int Repaired,
    IReadOnlyList<string> Failures);

public sealed record PendingIntentReconciliationOutcome(
    int Inspected,
    int Delivered,
    int Superseded,
    IReadOnlyList<string> Undecided,
    IReadOnlyList<string> Failures);
