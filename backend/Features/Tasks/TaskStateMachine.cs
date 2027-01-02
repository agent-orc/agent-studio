using System.Text.Json;

namespace AgentStudio.Tasks;

/// <summary>
/// State transitions for tasks in the flat storage layout: a lane change is
/// a metadata + index mutation (<c>task.json.state</c> + <c>id/by-state</c>),
/// not a folder move; plus deleting a task folder, copying a task to a
/// different watched workspace, ensuring the storage folders exist and
/// rebuilding the derived index at boot, and the bulk reorder-within-lane
/// operation.
///
/// All operations on disk; no callers should write to the storage folders
/// directly. Reads still go through <see cref="TaskScannerService"/>.
/// </summary>
public class TaskStateMachine
{
    private const int DirectoryMoveMaxAttempts = 8;
    private static readonly int[] DirectoryMoveBackoffMs = [50, 100, 200, 400, 800, 1200, 1600];

    private readonly TaskScannerService _scanner;
    private readonly LaneMutexRegistry _laneMutex;
    private readonly ILogger<TaskStateMachine> _logger;
    private readonly ProjectRegistry? _projectRegistry;
    // Optional so the many tests that construct TaskStateMachine with the
    // original 2/3-arg signature keep compiling. Production DI always
    // supplies it; when null the SignalR push is simply skipped (the
    // coarse file-watcher jobsChanged event still covers the change).
    private readonly TaskChangeNotifier? _notifier;
    // T2b (ASS-1740): tee a lane_changed row into the per-task ledger on every
    // transition so the lane-move HISTORY is captured append-only, not just the
    // enteredLaneAt of the latest move. Optional for the same test-compat reason
    // as _notifier; when null the move still lands, just without a ledger row.
    private readonly TimelineLog? _timeline;
    // Transition-Committer hook: every successful lane crossing enqueues a
    // workspace evidence-commit wish onto this queue. The commit itself is done
    // debounced, off-thread, by WorkspaceEvidenceWorker — NEVER synchronously in
    // this move path. Optional for the same test-compat reason as the others;
    // when null the move still lands, just without an evidence nudge.
    private readonly AgentStudio.Integration.WorkspaceEvidenceQueue? _evidenceQueue;

    private static bool DecisionGuardApplies(TaskInfo task, string targetState) =>
        TaskKinds.IsDecision(task.Kind)
        || (targetState is TaskStates.Ready or TaskStates.Progress
            && task.References?.DependsOn.Count is > 0);
    private readonly TaskIntegrationStatusService? _integrationStatus;
    private readonly AgentStudio.Review.AttemptAuthorityService? _attemptAuthority;
    private readonly AgentStudio.Gates.TaskGateCancellationRegistry? _gateCancellation;
    private readonly TaskMutationService? _mutations;
    private readonly bool _guardedDelivery;
    private readonly CliRouter? _cliRouter;
    private readonly AgentStudio.Gates.BatchGateStore? _batchStore;
    // Checks Ready entry eligibility under the lane lock.
    private readonly BriefCheckEntry? _briefCheck;

    public TaskStateMachine(
        TaskScannerService scanner,
        ILogger<TaskStateMachine> logger,
        LaneMutexRegistry? laneMutex = null,
        TaskChangeNotifier? notifier = null,
        ProjectRegistry? projectRegistry = null,
        TimelineLog? timeline = null,
        AgentStudio.Integration.WorkspaceEvidenceQueue? evidenceQueue = null,
        TaskIntegrationStatusService? integrationStatus = null,
        IConfiguration? configuration = null,
        AgentStudio.Review.AttemptAuthorityService? attemptAuthority = null,
        AgentStudio.Gates.TaskGateCancellationRegistry? gateCancellation = null,
        TaskMutationService? mutations = null,
        CliRouter? cliRouter = null,
        AgentStudio.Gates.BatchGateStore? batchStore = null,
        BriefCheckEntry? briefCheck = null)
    {
        _scanner = scanner;
        _logger = logger;
        // F21: tolerate a missing registry so existing tests that
        // construct TaskStateMachine with the original two-arg signature
        // keep compiling. Production wiring always passes the singleton.
        _laneMutex = laneMutex ?? LaneMutexRegistry.NullSingleton;
        _notifier = notifier;
        _projectRegistry = projectRegistry;
        _timeline = timeline;
        _evidenceQueue = evidenceQueue;
        _integrationStatus = integrationStatus;
        _attemptAuthority = attemptAuthority;
        _gateCancellation = gateCancellation;
        _mutations = mutations;
        _cliRouter = cliRouter;
        _batchStore = batchStore;
        _briefCheck = briefCheck;
        _guardedDelivery = configuration?.GetValue("DeliveryChain:Guarded", true) ?? true;
    }

    /// <summary>
    /// Transition-Committer hook. Best-effort, non-blocking: a channel write
    /// that must never throw into — and therefore never break — the lane move
    /// that already landed on disk. The actual git commit is debounced and runs
    /// on <see cref="AgentStudio.Integration.WorkspaceEvidenceWorker"/>.
    /// </summary>
    private void EnqueueEvidence(string? watchPath, string? project, string? slug, string? fromState, string? toState)
    {
        if (_evidenceQueue == null || string.IsNullOrWhiteSpace(watchPath)) return;
        try
        {
            _evidenceQueue.Enqueue(new AgentStudio.Integration.WorkspaceEvidenceRequest(
                watchPath!, project ?? string.Empty, slug ?? string.Empty,
                fromState ?? string.Empty, toState ?? string.Empty));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace-evidence enqueue failed for {Slug} ({From}->{To})", slug, fromState, toState);
        }
    }

    /// <summary>
    /// The delivery chain's reason against an ordinary move of this card, or
    /// null when the lane rule admits it. Reads only; <see cref="MoveJob"/>
    /// decides again under the lane lock.
    /// </summary>
    internal string? DeliveryLaneRefusal(TaskInfo card, string targetState)
    {
        if (!_guardedDelivery || _integrationStatus is null || card.State == targetState) return null;
        var status = ReadDeliveryStatus(_integrationStatus, card, targetState);
        var admission = DeliveryLanePolicy.Decide(card.State, targetState,
            AcceptanceIntegrationPolicy.IsIntegrationRequired(card), status?.Status);
        return admission.Allowed ? null : DescribeRefusal(admission, status);
    }

    private static TaskIntegrationStatus? ReadDeliveryStatus(
        TaskIntegrationStatusService integration, TaskInfo card, string targetState)
        => targetState is TaskStates.Completed or TaskStates.Archive
            ? integration.BuildForCompletion(card)
            : integration.BuildLookup([card]).GetValueOrDefault(card.TaskKey);

    // AGT-5876: a card in a queue lane has no board projection. An operator
    // move to Human Review asks Git instead of refusing an unknown status.
    private static TaskIntegrationStatus? ReadMoveStatus(TaskIntegrationStatusService integration,
        TaskInfo card, string targetState, string? actor)
        => ReadDeliveryStatus(integration, card, targetState)
            ?? (targetState == TaskStates.HumanReview && TimelineActors.IsOperator(actor)
                && card.State is TaskStates.Ready or TaskStates.Preparation or TaskStates.AutoReview
                ? integration.BuildForCompletion(card) : null);

    private static string DescribeRefusal(DeliveryLaneDecision admission, TaskIntegrationStatus? status)
        => $"{admission.Category}: {admission.RecoveryAction} Current status: {status?.Status ?? "unknown"}.";

    /// <param name="cause">
    /// T2b: coarse trigger for the lane-change ledger row (the "ausloeser").
    /// One of <see cref="TimelineActors"/> (or <c>human:&lt;email&gt;</c>);
    /// null is recorded as <see cref="TimelineActors.System"/>. Threaded from
    /// the caller that knows who initiated the move (operator drag, orchestrator
    /// decision, runner pickup); the default keeps every existing call site
    /// compiling.
    /// </param>
    /// <param name="transitionCause">
    /// Why the lane changed, as one of <see cref="LaneChangeCauses"/>; written
    /// to <c>lane_changed.details.cause</c> so the cycle-time analysis reads the
    /// taxonomy exactly instead of inferring it from neighbouring rows. Null
    /// for a human actor derives the operator cause from the lane pair; null
    /// for any other actor leaves the field absent (legacy row, inferred).
    /// </param>
    /// <param name="transitionDetail">
    /// Short qualifier for the cause (quality-loop cause id, integration
    /// outcome, escalation category, retry counter); written to
    /// <c>lane_changed.details.causeDetail</c>.
    /// </param>
    public MoveJobOutcome MoveJob(
        string jobId,
        string targetState,
        string? watchPath = null,
        string? cause = null,
        AttemptWriteReference? authorityWrite = null,
        string? expectedSourceState = null,
        string? reason = null,
        string? transitionCause = null,
        string? transitionDetail = null,
        DecisionReopenPermit? decisionReopenPermit = null,
        bool archiveOverride = false,
        bool archiveOverrideRollback = false,
        bool historicalAcceptanceRepair = false,
        bool operatorDecisionPark = false,
        Func<TaskInfo, MoveJobOutcome?>? beforeMove = null,
        DateTime? expectedSourceEnteredLaneAt = null,
        long? expectedSourceTaskJsonWriteTicks = null,
        AgentStudio.Dispatch.DispatchRecutArchivePermit? recutArchive = null,
        string? operationId = null,
        Func<TaskInfo, IDisposable?>? acquireMoveGuard = null,
        IReadOnlyDictionary<string, object>? acceptedResearchFields = null,
        TaskCompletionClaim? checkoutIncidentAcceptance = null,
        IReadOnlyList<TaskDesignDecision>? designBlockers = null,
        bool revokeRun = false,
        FreeArchiveAdmission? archiveAdmission = null)
    {
        if (!TaskStates.All.Contains(targetState))
            return new MoveJobOutcome(MoveJobStatus.Failure, $"Invalid state: {targetState}");

        // When the caller supplied the project path, take its lane lock before
        // the first scan. An uncached scan enumerates every lane separately;
        // without this early lock it can miss a different task that another
        // writer moves between those enumerations.
        IDisposable? acquiredPathLock;
        using (TaskSwitchTrace.Span("lock.lane"))
            acquiredPathLock = string.IsNullOrWhiteSpace(watchPath)
                ? null
                : acceptedResearchFields is null
                    ? _laneMutex.Acquire(watchPath)
                    : _laneMutex.TryAcquireStrict(watchPath);
        using var requestedPathLock = acquiredPathLock;
        if (acceptedResearchFields is not null && requestedPathLock is null)
            return new MoveJobOutcome(MoveJobStatus.DirectoryLocked, "The card is moving. Retry the Magazine review transition.");
        var info = FindJobForLaneMutation(jobId, watchPath);
        if (info == null) return new MoveJobOutcome(MoveJobStatus.NotFound);
        if (!AgentStudio.Runner.MonolithTransitionAdapter.AssignmentAllowsLane(info.CreationSource, targetState))
            return new MoveJobOutcome(MoveJobStatus.Failure, AgentStudio.OrchestrationDecisions.AssignmentCardPolicy.Refusal);
        if (DecisionGuardApplies(info, targetState)
            && DecisionLaneGuard.Refusal(info, targetState, _scanner.GetReferenceIndex(), decisionReopenPermit) is { } refusal)
            return new MoveJobOutcome(MoveJobStatus.Failure, refusal);
        if (!string.IsNullOrWhiteSpace(expectedSourceState)
            && !string.Equals(info.State, expectedSourceState, StringComparison.OrdinalIgnoreCase))
        {
            return new MoveJobOutcome(
                MoveJobStatus.SourceStateMismatch,
                $"Expected source state {expectedSourceState}, current state is {info.State}.");
        }
        if (info.State == targetState) return new MoveJobOutcome(MoveJobStatus.Success, NewFolderPath: info.FolderPath);

        // A path-less internal caller still needs the original resolve-then-lock
        // flow. Re-check existence inside the mutex because another writer may
        // have moved the source while that caller resolved its project.
        using var resolvedPathLock = requestedPathLock is null
            ? _laneMutex.Acquire(info.WatchPath)
            : null;

        var recheck = requestedPathLock is null
            ? FindJobForLaneMutation(jobId, watchPath)
            : info;
        if (recheck == null) return new MoveJobOutcome(MoveJobStatus.NotFound);
        if (!AgentStudio.Runner.MonolithTransitionAdapter.AssignmentAllowsLane(recheck.CreationSource, targetState))
            return new MoveJobOutcome(MoveJobStatus.Failure, AgentStudio.OrchestrationDecisions.AssignmentCardPolicy.Refusal);
        if (DecisionGuardApplies(recheck, targetState)
            && DecisionLaneGuard.Refusal(recheck, targetState, _scanner.GetReferenceIndex(), decisionReopenPermit) is { } recheckRefusal)
            return new MoveJobOutcome(MoveJobStatus.Failure, recheckRefusal);
        if (!string.IsNullOrWhiteSpace(expectedSourceState)
            && !string.Equals(recheck.State, expectedSourceState, StringComparison.OrdinalIgnoreCase))
        {
            return new MoveJobOutcome(
                MoveJobStatus.SourceStateMismatch,
                $"Expected source state {expectedSourceState}, current state is {recheck.State}.");
        }
        if (expectedSourceEnteredLaneAt is { } expectedEntered
            && recheck.EnteredLaneAt != expectedEntered)
            return new MoveJobOutcome(MoveJobStatus.SourceStateMismatch,
                "The card entered this lane again after the intervention.");
        if (expectedSourceTaskJsonWriteTicks is { } expectedWriteTicks
            && recheck.TaskJsonWriteTicks != expectedWriteTicks)
            return new MoveJobOutcome(MoveJobStatus.SourceStateMismatch,
                "The card changed after the intervention.");
        if (recheck.State == targetState) return new MoveJobOutcome(MoveJobStatus.Success, NewFolderPath: recheck.FolderPath);

        // AGT-4727: a claim that raced the pickup filters cannot start a card
        // whose brief check is still open. The hold expires on its own.
        if (targetState == TaskStates.Progress && !archiveOverrideRollback && BriefCheckGate.Holds(recheck))
            return new MoveJobOutcome(MoveJobStatus.Failure,
                "brief-check-pending: the brief check of this card has not finished. Wait for it, or skip the check.");

        if (archiveOverrideRollback && recheck.State != TaskStates.Archive)
            return new MoveJobOutcome(MoveJobStatus.Failure,
                "Archive override rollback is valid only from Archive.");

        if (historicalAcceptanceRepair && (recheck.State != TaskStates.HumanReview
            || targetState != TaskStates.Completed
            || recheck.CompletionClaim?.Basis != CompletionClaimBases.OperatorOverride
            || !CompletionContractPolicy.IsUsableReason(recheck.CompletionClaim?.Reason?.Trim())
            || !string.Equals(_integrationStatus?.ReadLatestMergeStep(recheck)?.Verdict,
                "operator-override", StringComparison.OrdinalIgnoreCase)))
            return new MoveJobOutcome(MoveJobStatus.Failure,
                "Historical acceptance repair requires a written operator override on a Human Review card.");

        var checkoutIncidentRepair = checkoutIncidentAcceptance is not null
            && targetState == TaskStates.Completed && cause == TimelineActors.System
            && _timeline is not null && _mutations is not null
            && checkoutIncidentAcceptance.IntegrationBranch is { Length: > 0 } checkoutBranch
            && AgentStudio.Integration.CheckoutIncidentAcceptanceRecovery.ReadClaim(recheck, _timeline, checkoutBranch)
                == checkoutIncidentAcceptance;
        if (checkoutIncidentAcceptance is not null && !checkoutIncidentRepair)
            return new MoveJobOutcome(MoveJobStatus.Failure, "Checkout incident acceptance repair no longer matches the card.");

        var roundTakeBack = _integrationStatus is null || _mutations is null || _timeline is null ? null
            : new AgentStudio.Integration.IntegrationRoundTakeBack(
                _integrationStatus, _mutations, _timeline, _attemptAuthority, _logger);
        var takenBackRound = roundTakeBack?.Prepare(recheck, targetState, cause, revokeRun);
        if (_guardedDelivery && _integrationStatus is not null && !archiveOverrideRollback
            && !(targetState == TaskStates.Archive && recutArchive?.Allows(recheck) == true))
        {
            // Archive reads the card's own status in every lane: a queue-lane
            // card has no board projection, and the guard must still see
            // whether it ever delivered (AGT-4743).
            var status = takenBackRound?.Status ?? ReadMoveStatus(_integrationStatus, recheck, targetState, cause);
            var authorizedPark = operatorDecisionPark && cause == "engine-decision"
                && authorityWrite is not null && expectedSourceState == TaskStates.AutoReview
                && recheck.State == TaskStates.AutoReview && targetState == TaskStates.HumanReview;
            var admission = DeliveryLanePolicy.Decide(recheck.State, targetState,
                AcceptanceIntegrationPolicy.IsIntegrationRequired(recheck), status?.Status,
                archiveOverride, authorizedPark);
            if (!admission.Allowed && !historicalAcceptanceRepair && !checkoutIncidentRepair)
            {
                if (recheck.State == TaskStates.AutoReview && targetState == TaskStates.HumanReview
                    && recheck.Phase != LifecyclePhases.Integrating)
                {
                    TaskJsonFile.UpdateField(recheck.FolderPath, "phase", LifecyclePhases.Integrating, _logger);
                    _scanner.InvalidateCache();
                    _scanner.PublishCoreFromKnownFolder(recheck.FolderPath);
                }
                return new MoveJobOutcome(MoveJobStatus.IntegrationFailed, DescribeRefusal(admission, status));
            }
            if (targetState == TaskStates.Archive && !archiveOverride
                && DeliveryLanePolicy.RefusesStaleArchive(recheck, status))
                return new MoveJobOutcome(MoveJobStatus.IntegrationFailed,
                    "The accepted delivery changed or is no longer integrated. Reintegrate and review the current delivery.");
            if (archiveOverride && (targetState != TaskStates.Archive
                || !ArchiveOverrideActorPolicy.Admits(cause, archiveAdmission)
                || !CompletionContractPolicy.IsUsableReason(reason?.Trim())))
                return new MoveJobOutcome(MoveJobStatus.ArchiveOverrideRefused, ArchiveOverrideActorPolicy.Refusal);
        }

        using var moveGuard = acquireMoveGuard?.Invoke(recheck);
        if (acquireMoveGuard is not null && moveGuard is null)
            return new MoveJobOutcome(MoveJobStatus.SourceStateMismatch, "The attempt changed before the lane move.");

        // The admission guard has accepted the move. Keep the result write
        // inside the lane lock so a failed write leaves the source lane intact.
        if (beforeMove?.Invoke(recheck) is { } resultFailure)
            return resultFailure;
        if (takenBackRound is not null && roundTakeBack!.Apply(recheck, takenBackRound, cause!) is { } takeBackFailure)
            return new MoveJobOutcome(MoveJobStatus.Failure, takeBackFailure);
        if (checkoutIncidentRepair && !_mutations!.SetCompletionClaimOnFolder(recheck.FolderPath, checkoutIncidentAcceptance))
            return new MoveJobOutcome(MoveJobStatus.Failure, "The earlier acceptance could not be recorded.");

        // BP-03: Ready opens a reissue generation and Progress opens an
        // execution generation. A folder-scoped remote review subject belongs
        // to the delivery that preceded either transition and must stop being
        // canonical before the new attempt can start. The store retains one
        // invalidated copy for diagnosis; review and integration only read the
        // canonical filename.
        // A rolled back archive override restores the lane the card had; it
        // opens no new attempt, so the delivery's review subject stays.
        if (!archiveOverrideRollback && targetState is (TaskStates.Ready or TaskStates.Progress))
        {
            try
            {
                AgentStudio.Review.ReviewSubjectStore.InvalidateForNewAttempt(recheck.FolderPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "review-subject-invalidation-failed job={JobId} from={From} to={To}",
                    jobId,
                    recheck.State,
                    targetState);
                return new MoveJobOutcome(
                    MoveJobStatus.Failure,
                    "The previous review subject could not be invalidated before starting a new attempt.");
            }
        }

        if (IsFlatLayoutJobDir(recheck.FolderPath))
        {
            try
            {
                var key = FlatStorageKey(recheck);
                if (string.IsNullOrWhiteSpace(key))
                    return new MoveJobOutcome(MoveJobStatus.Failure, "Flat-layout task has no key");

                // If the index is missing or stale after a crash, rebuild it
                // before applying the metadata-only transition.
                var byKey = TaskLayoutIndex.ReadByKey(recheck.WatchPath);
                if (!byKey.ContainsKey(key))
                    TaskLayoutIndex.Rebuild(recheck.WatchPath, _logger);

                // Diagnostic (19.07., temporary): an unidentified caller keeps
                // re-escalating 5-human-review cards with actor "system" and no
                // matching log line or decision record. Capture the full stack
                // for every system-side move INTO 5e so the next flip names its
                // caller. Remove once the source is found.
                if (string.Equals(targetState, TaskStates.Escalated, StringComparison.Ordinal))
                    _logger.LogWarning(
                        "escalation-diagnostic key={Key} from={From} to={To} stack={Stack}",
                        key, recheck.State, targetState, Environment.StackTrace);

                var result = TaskLayoutTransition.ChangeState(recheck.WatchPath, key, targetState, _logger,
                    targetState == TaskStates.Ready ? operationId : null, acceptedResearchFields);
                if (result.Location == null) return new MoveJobOutcome(MoveJobStatus.NotFound);
                DateTime? enteredLaneAt = null;
                if (result.Changed)
                {
                    enteredLaneAt = DateTime.UtcNow;
                    TaskJsonFile.UpdateField(recheck.FolderPath, "enteredLaneAt", enteredLaneAt.Value.ToString("o"), _logger);
                    if (recheck.State == TaskStates.Completed && targetState != TaskStates.Archive)
                        TaskJsonFile.RemoveField(recheck.FolderPath, "completionClaim", _logger);
                    ClearIncompatiblePhase(recheck.FolderPath, targetState, recheck.State);
                    if (targetState == TaskStates.Ready && !archiveOverrideRollback
                        && _briefCheck?.OnReadyEntry(recheck.FolderPath, recheck, cause, transitionCause) is { } briefCheckDetail)
                        transitionDetail ??= briefCheckDetail;
                    RecordLaneChange(recheck.FolderPath, recheck.State, targetState, cause, authorityWrite, reason,
                        transitionCause, transitionDetail, operationId, designBlockers);
                    RecordParkedBlocker(recheck.FolderPath, recheck.State, targetState, cause, reason, transitionCause, transitionDetail);
                    // AGT-5318: the folder stays, so the move publishes the card
                    // instead of sending the next lookup to a full workspace scan.
                    using (TaskSwitchTrace.Span("move.board-projection"))
                        _scanner.PublishMovedFromFolder(recheck.FolderPath, recheck.WatchPath, recheck.ProjectName, targetState);
                    EnqueueEvidence(recheck.WatchPath, recheck.ProjectName, recheck.Id, recheck.State, targetState);
                    ClearReviewPriorityOnExit(recheck, targetState);
                    UpdateCompletionGateCancellation(recheck, targetState);
                    ReleaseSettledConflict(recheck, targetState, recheck.FolderPath);
                }
                return new MoveJobOutcome(MoveJobStatus.Success, NewFolderPath: recheck.FolderPath)
                {
                    EnteredLaneAtUtc = enteredLaneAt,
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to metadata-move job {JobId} to {State}", jobId, targetState);
                return new MoveJobOutcome(MoveJobStatus.Failure, ex.Message);
            }
        }

        var jobFolderName = Path.GetFileName(recheck.FolderPath);
        var targetSlug = jobFolderName;
        var targetDir = Path.Combine(recheck.WatchPath, targetState, targetSlug);

        // Layer 2 of the duplicate-slug root-cause fix (belt-and-suspenders).
        // A pre-existing target folder means a stale duplicate of this slug was
        // left behind in the target lane. Hard-failing here (the old 409 /
        // TargetFolderExists) stranded Archive-all and forced an operator to
        // fall back to a manual mv/rename. Instead, give the moved folder a
        // globally-unique suffixed slug and proceed. The folder name is the
        // canonical task id, so the scanner self-heals the id field to match
        // the new folder — we also rewrite it eagerly below to avoid a
        // transient divergence warning on the next scan.
        if (Directory.Exists(targetDir))
        {
            var identities = _scanner.GetResidentIdentityFacts()
                .Where(other => !WatchPathComparison.PathsEqual(other.FolderPath, recheck.FolderPath))
                .SelectMany(other => new[] { other.Id, other.Key, other.TaskKey, TaskCoreRecord.Limit(other.Id, 128) })
                .Where(identity => !string.IsNullOrWhiteSpace(identity))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var suffix = 2; ; suffix++)
            {
                var candidate = $"{jobFolderName}-{suffix}";
                if (identities.Contains(candidate) || _mutations?.IsReservedIdentity(candidate) == true
                    || LaneSlug.IsTaken(recheck.WatchPath, candidate)) continue;
                targetSlug = candidate;
                break;
            }
            targetDir = Path.Combine(recheck.WatchPath, targetState, targetSlug);
            _logger.LogWarning(
                "move-slug-deduped jobId={JobId} targetState={State} baseSlug={BaseSlug} resolvedSlug={ResolvedSlug}",
                jobId, targetState, jobFolderName, targetSlug);
        }
        else if (File.Exists(targetDir))
        {
            _logger.LogWarning(
                "Cannot move job {JobId} to {State}/{Slug}: target path already exists as a file at {Target}",
                jobId, targetState, targetSlug, targetDir);
            return new MoveJobOutcome(
                MoveJobStatus.TargetFolderExists,
                $"A non-folder path named '{targetSlug}' already exists in {targetState}.");
        }

        var endCoreMove = _scanner.BeginCoreMove(recheck);
        try
        {
            if (!StageLegacyReadyMove(recheck, targetState, operationId))
                return new MoveJobOutcome(MoveJobStatus.Failure, "Could not record the correlated Ready move.");
            var moveFailure = MoveDirectoryWithRetry(
                recheck.FolderPath,
                targetDir,
                operation: "move-job",
                subject: jobId,
                targetState);
            if (moveFailure != null) return moveFailure with { NewFolderPath = null };

            var stagedResearchMetadata = acceptedResearchFields is { Count: > 0 };
            if (stagedResearchMetadata)
                WriteLegacyLaneMetadata(targetDir, targetState, acceptedResearchFields!);
            else
                TaskJsonFile.UpdateField(targetDir, "state", targetState, _logger);
            // Lane-entry sort anchor: the task just entered targetState, so
            // re-stamp its entry time. Drives the lane-entry default sort
            // (newest entry on top). Migration paths deliberately skip this.
            var enteredLaneAt = DateTime.UtcNow;
            if (!stagedResearchMetadata)
                TaskJsonFile.UpdateField(targetDir, "enteredLaneAt", enteredLaneAt.ToString("o"), _logger);
            if (recheck.State == TaskStates.Completed && targetState != TaskStates.Archive)
                TaskJsonFile.RemoveField(targetDir, "completionClaim", _logger);
            ClearIncompatiblePhase(targetDir, targetState, recheck.State);
            if (targetState == TaskStates.Ready && !archiveOverrideRollback
                && _briefCheck?.OnReadyEntry(targetDir, recheck, cause, transitionCause) is { } briefCheckDetail)
                transitionDetail ??= briefCheckDetail;
            // T2b: write the lane-change ledger row to the *new* folder (the
            // source folder is gone after the move above).
            RecordLaneChange(targetDir, recheck.State, targetState, cause, authorityWrite, reason,
                transitionCause, transitionDetail, operationId, designBlockers);
            RecordParkedBlocker(targetDir, recheck.State, targetState, cause, reason, transitionCause, transitionDetail);
            // Keep the canonical id in lockstep with the (possibly suffixed)
            // folder name so FindJob resolves the moved folder immediately,
            // without waiting for the scanner's self-heal pass.
            if (!string.Equals(targetSlug, jobFolderName, StringComparison.Ordinal))
                TaskJsonFile.UpdateField(targetDir, "id", targetSlug, _logger);
            // Cycle 2: invalidate the cache synchronously so a POST-then-GET
            // sequence (e.g. drag a card, frontend re-polls) never sees the
            // pre-move snapshot. The 250 ms FileSystemWatcher debounce alone
            // is too slow for that round-trip.
            using (TaskSwitchTrace.Span("move.board-projection"))
            {
                _scanner.InvalidateCache();
                _scanner.MoveCoreFromFolder(recheck.FolderPath, targetDir,
                    recheck.WatchPath, recheck.ProjectName, targetState);
            }
            EnqueueEvidence(recheck.WatchPath, recheck.ProjectName, targetSlug, recheck.State, targetState);
            ClearReviewPriorityOnExit(recheck, targetState);
            UpdateCompletionGateCancellation(recheck, targetState);
            ReleaseSettledConflict(recheck, targetState, targetDir);
            // Hand the post-move path back to the caller so chat-log writes
            // and follow-up files cannot land in the now-vanished source
            // folder via a stale FindJob result (see MoveJobOutcome docs).
            return new MoveJobOutcome(MoveJobStatus.Success, NewFolderPath: targetDir)
            {
                EnteredLaneAtUtc = enteredLaneAt,
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to move job {JobId} to {State}", jobId, targetState);
            return new MoveJobOutcome(MoveJobStatus.Failure, ex.Message);
        }
        finally { endCoreMove(); }
    }

    internal const string ReadyOperationField = "readyMoveOperationId";
    private const string StagedReadyOperationField = "stagedReadyMoveOperationId";

    internal static bool HasCorrelatedReadyMove(TaskInfo card, string operationId, ILogger logger)
    {
        if (TaskJsonFile.TryReadStringField(card.FolderPath, ReadyOperationField, logger, out var committed)
            && committed == operationId) return true;
        // In the legacy layout, the Ready directory is the commit point.
        return Path.GetFileName(Path.GetDirectoryName(card.FolderPath)) == TaskStates.Ready
            && TaskJsonFile.TryReadStringField(card.FolderPath, StagedReadyOperationField, logger, out var staged)
            && staged == operationId;
    }

    private bool StageLegacyReadyMove(TaskInfo source, string target, string? operationId)
    {
        if (source.State != TaskStates.Ready && target != TaskStates.Ready) return true;
        if (!TaskJsonFile.TryReadStringField(source.FolderPath, StagedReadyOperationField, _logger, out var staged))
            return false;
        if (source.State == TaskStates.Ready)
        {
            if (string.IsNullOrEmpty(staged)) return true;
            // Retain the completed rename's identity before leaving Ready.
            return TaskJsonFile.UpdateFields(source.FolderPath, new Dictionary<string, object>
            {
                [ReadyOperationField] = staged,
                [StagedReadyOperationField] = string.Empty,
            }, _logger);
        }
        if (operationId is null && string.IsNullOrEmpty(staged)) return true;
        return TaskJsonFile.UpdateField(source.FolderPath, StagedReadyOperationField, operationId ?? string.Empty, _logger);
    }

    // Keep the registry and the lane mutation atomic with respect to reopen.
    private void UpdateCompletionGateCancellation(TaskInfo card, string targetState)
    {
        if (targetState == TaskStates.Completed && card.State != TaskStates.Completed)
            _gateCancellation?.CancelOnCompletion(card.ProjectName, card.Id);
        if (card.State == TaskStates.Completed && targetState != TaskStates.Completed)
            _gateCancellation?.Reopen(card.ProjectName, card.Id);
    }

    private void ClearReviewPriorityOnExit(TaskInfo card, string targetState)
    {
        if (card.State == TaskStates.AutoReview && targetState != TaskStates.AutoReview)
            _attemptAuthority?.ClearReviewPriority(card.Key ?? card.TaskKey ?? card.Id);
    }

    private void ReleaseSettledConflict(TaskInfo card, string targetState, string folder)
    {
        if (targetState is TaskStates.Completed or TaskStates.Archive)
            new AgentStudio.Integration.IntegrationConflictOwnership(_scanner)
                .ReleaseSettledOwner(card with { State = targetState, FolderPath = folder });
    }

    internal IDisposable? TryAcquireLaneMutation(string watchPath) => _laneMutex.TryAcquireStrict(watchPath);

    /// <summary>Apply a review side effect while holding the same lane mutex as operator moves.</summary>
    public async Task<bool> ApplyIfCurrentAsync(
        string jobId,
        string watchPath,
        Func<TaskInfo, bool> ownsResult,
        Func<TaskInfo, Task> apply)
    {
        using var lane = _laneMutex.Acquire(watchPath);
        var live = FindJobForLaneMutation(jobId, watchPath);
        if (live is null || !ownsResult(live)) return false;
        await apply(live);
        return true;
    }

    // Legacy cards commit the lane with a directory rename. Finish the
    // accompanying metadata in one write, including on restart recovery.
    internal bool WriteLegacyLaneMetadata(string folder, string targetState,
        IReadOnlyDictionary<string, object> transitionFields)
    {
        if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), targetState, StringComparison.Ordinal))
            return false;
        var fields = new Dictionary<string, object>(transitionFields)
        {
            ["state"] = targetState,
            ["enteredLaneAt"] = DateTime.UtcNow.ToString("o"),
        };
        return TaskJsonFile.UpdateFields(folder, fields, _logger);
    }

    internal TaskInfo? FindJobForLaneMutation(string jobId, string? watchPath)
    {
        if (!string.IsNullOrWhiteSpace(watchPath)
            && string.Equals(Path.GetFileName(jobId), jobId, StringComparison.Ordinal)
            && jobId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
        {
            var entry = _scanner.GetWatchPaths()
                .FirstOrDefault(candidate => WatchPathComparison.PathsEqual(candidate.Path, watchPath));
            if (entry is not null)
            {
                foreach (var state in TaskStates.All)
                {
                    var folder = Path.Combine(entry.Path, state, jobId);
                    if (!File.Exists(Path.Combine(folder, "task.json"))) continue;
                    var direct = _scanner.ScanJobFolder(folder, entry, state);
                    if (direct is not null) return direct;
                }
            }
        }

        return _scanner.FindCurrentJob(jobId, watchPath);
    }

    /// <summary>
    /// Move a job to <c>2-ready</c> and reorder it to position 1 (next pickup).
    /// Used by the busy-project queue path: when a follow-up arrives for a
    /// non-active job, this promotes the target so the auto-pickup loop will
    /// run it next.
    ///
    /// <para>Other queued jobs that already carry a <see cref="TaskInfo.PendingIntent"/>
    /// keep their relative order in front of this one, so the user's earlier
    /// queued intents are not overtaken. Plain queued jobs (no pending
    /// intent) shuffle down by one.</para>
    /// </summary>
    /// <param name="cause">Ledger actor of the lane change when the task is not yet in <c>2-ready</c> (see <see cref="MoveJob"/>).</param>
    /// <param name="transitionCause">Ledger cause id of that lane change, one of <see cref="LaneChangeCauses"/>.</param>
    /// <param name="transitionDetail">Short qualifier for <paramref name="transitionCause"/>.</param>
    /// <returns>The 1-based position of the target in the new <c>2-ready</c> ordering, or 0 on failure.</returns>
    public int PromoteToReadyTop(
        string jobId,
        string? watchPath = null,
        string? cause = null,
        string? transitionCause = null,
        string? transitionDetail = null,
        string? expectedSourceState = null,
        bool beforePendingIntents = false, string? operationId = null)
    {
        var info = _scanner.FindCurrentJob(jobId, watchPath);
        if (info == null) return 0;

        if (operationId is not null && info.State != expectedSourceState) return 0;
        if (info.State != TaskStates.Ready)
        {
            var moved = MoveJob(jobId, TaskStates.Ready, watchPath, cause,
                expectedSourceState: expectedSourceState,
                transitionCause: transitionCause, transitionDetail: transitionDetail, operationId: operationId);
            if (moved.Status != MoveJobStatus.Success) return 0;
        }

        // Recompute order across the 2-ready jobs in the same project, with
        // the rule above. We only need to bump the moved job; everyone else
        // keeps relative order. AGT-3587: the lane is read in its displayed
        // order (placed cards by order, then key), and cards nobody placed
        // keep the unpinned sentinel so they keep flowing by lane entry
        // below the placed head instead of being frozen in scan order.
        var ready = _scanner.ReadCurrentLane(info.WatchPath, TaskStates.Ready);
        ready.Sort(LaneSortStrategies.GetComparer(LaneSortStrategies.LaneEntry));

        // Build the new ordering: existing pending-intent jobs first (keep
        // their relative order), then the promoted job, then the other
        // placed jobs.
        // AGT-4775: compare the resolved card id; jobId may be the card key.
        var id = info.Id;
        var pendingHead = ready.Where(j => j.Id != id && j.PendingIntent != null).ToList();
        var rest = ready.Where(j => j.Id != id && j.PendingIntent == null
                                    && j.Order != LaneSortStrategies.UnpinnedOrder).ToList();
        var target = ready.FirstOrDefault(j => j.Id == id)
                     ?? _scanner.FindJob(jobId, watchPath); // post-move re-fetch
        if (target == null) return 0;

        var ordered = new List<TaskInfo>();
        if (beforePendingIntents) ordered.Add(target);
        ordered.AddRange(pendingHead);
        if (!beforePendingIntents) ordered.Add(target);
        ordered.AddRange(rest);

        var step = 10;
        WriteOrders(ordered.Select((card, i) => (card, (i + 1) * step)));
        _notifier?.PublishBulkChanged();

        return ordered.FindIndex(j => j.Id == id) + 1;
    }

    /// <summary>
    /// Archive a job folder by absolute source path under <c>7-archive/</c>
    /// with a new folder slug. Used by the boot-time stale-progress sweep
    /// (ADR-0020 follow-up) for the residual case where a folder is genuinely
    /// nothing but a directory entry (no <c>task.json</c>, no
    /// <c>cli-output.log</c>): see <see cref="MoveFolderToFailedPickup"/> for
    /// the loud path that handles real orphans.
    /// </summary>
    /// <remarks>
    /// Takes a folder path rather than a jobId because empty stale folders have
    /// no task.json and therefore are not visible to <see cref="TaskScannerService"/>.
    /// Still routes the move + state-field update through this state machine so
    /// callers never write to the state folders directly.
    /// </remarks>
    public MoveJobOutcome ArchiveFolder(string sourceFolder, string newSlug)
        => MoveFolderToState(
            sourceFolder, newSlug, TaskStates.Archive,
            transitionCause: LaneChangeCauses.Archived, transitionDetail: "stale-folder-archive");

    /// <summary>
    /// Move a stale <c>3-progress</c> folder into <c>3a-failed-pickup</c> with
    /// a new folder slug. ADR-0028: pickup failures are loud, not silent;
    /// orphan and empty folders that the boot sweep used to hide in
    /// <c>7-archive</c> now land in the visible failed-pickup lane so the
    /// user sees what the runner could not finish.
    /// </summary>
    /// <remarks>
    /// Same shape as <see cref="ArchiveFolder"/> but targets
    /// <see cref="TaskStates.FailedPickup"/>. Empty stale folders may not have
    /// a <c>task.json</c>; in that case a placeholder is written so the lane
    /// can render a card and the state-field invariant holds.
    /// </remarks>
    public MoveJobOutcome MoveFolderToFailedPickup(string sourceFolder, string newSlug)
        => MoveFolderToState(
            sourceFolder, newSlug, TaskStates.FailedPickup, writePlaceholderJobJson: true,
            transitionCause: LaneChangeCauses.SystemMove, transitionDetail: "dead-letter-failed-pickup");

    /// <summary>
    /// Inverse of <see cref="MoveFolderToFailedPickup"/>: lift a folder
    /// out of <c>3a-failed-pickup</c> back into a live lane (default
    /// <c>2-ready</c>) and rename it back to its pre-dead-letter slug.
    /// Surfaced as <c>POST /api/tasks/{id}/restore-from-failed-pickup</c>
    /// to close the gap that previously forced an operator to fall back
    /// to <c>mv</c> + manual rename - exactly the bypass the
    /// <see cref="AgentStudio.Tests.TaskFolderAccessIsolationTest"/>
    /// and the AGENTS.md "API first" rule are meant to stop.
    ///
    /// <para>Single-state-machine principle: the move + the slug rewrite
    /// both flow through <see cref="MoveFolderToState"/>, the same helper
    /// the dead-letter path uses. No new <see cref="Directory.Move"/>
    /// call site, so the architecture test stays green.</para>
    ///
    /// <para>Idempotency: if the slug is not in
    /// <see cref="TaskStates.FailedPickup"/> the call returns
    /// <see cref="RestoreFromFailedPickupStatus.NoOp"/> when the original
    /// slug already exists in <paramref name="targetState"/> (the
    /// expected "already restored" case) and
    /// <see cref="RestoreFromFailedPickupStatus.NotFound"/> when the
    /// slug is genuinely unknown.</para>
    ///
    /// <para>The pickup-attempt counter is held in
    /// <c>ProjectRunner._pickupAttempts</c> and was already cleared at
    /// dead-letter time (see <c>DeadLetterUnrecoverableFolder</c>), so
    /// the next pickup attempt on the restored slug starts at 0 without
    /// any extra reset here. If a future schema adds a persisted counter
    /// to <c>task.json</c>, reset it inside this method.</para>
    /// </summary>
    /// <param name="jobId">The dead-letter slug under
    /// <c>3a-failed-pickup</c>, e.g. <c>foo-pickup-failed-2026-05-08</c>.</param>
    /// <param name="watchPath">Workspace root that disambiguates the slug
    /// when the same id appears in two projects.</param>
    /// <param name="keepDeadLetterSlug">When <c>true</c>, keep the
    /// <c>-pickup-failed-&lt;utc&gt;</c> suffix on the restored folder.
    /// Useful when the operator wants the trail visible in the slug
    /// itself.</param>
    /// <param name="targetState">Target lane. Defaults to
    /// <see cref="TaskStates.Ready"/>.</param>
    public RestoreFromFailedPickupOutcome RestoreFromFailedPickup(
        string jobId,
        string? watchPath,
        bool keepDeadLetterSlug,
        string? targetState = null)
    {
        var resolvedTargetState = string.IsNullOrWhiteSpace(targetState) ? TaskStates.Ready : targetState!;
        if (!TaskStates.All.Contains(resolvedTargetState))
        {
            return new RestoreFromFailedPickupOutcome(
                RestoreFromFailedPickupStatus.Failure,
                Message: $"Invalid target state: {resolvedTargetState}");
        }

        // Parse the original slug back out of the dead-letter name. When
        // the input does not match the dead-letter shape the call may
        // still be a legitimate restore (operator renamed manually before
        // calling this); fall back to the input slug as both source and
        // original so the move can still proceed.
        var hasDeadLetterShape = PickupFailureLog.TryParseFailedPickupSlug(jobId, out var parsedOriginal);
        var originalSlug = hasDeadLetterShape ? parsedOriginal : jobId;
        var restoredSlug = keepDeadLetterSlug ? jobId : originalSlug;

        var info = _scanner.FindJob(jobId, watchPath);

        // Idempotency: nothing to restore in 3a-failed-pickup; check
        // whether the original slug is already in the target lane.
        if (info == null || info.State != TaskStates.FailedPickup)
        {
            var existing = _scanner.FindJob(restoredSlug, watchPath);
            if (existing != null && existing.State == resolvedTargetState)
            {
                return new RestoreFromFailedPickupOutcome(
                    RestoreFromFailedPickupStatus.NoOp,
                    RestoredSlug: restoredSlug,
                    OriginalSlug: originalSlug,
                    SourceSlug: jobId,
                    Message: $"Folder is already in {resolvedTargetState} under '{restoredSlug}'.");
            }

            return new RestoreFromFailedPickupOutcome(
                RestoreFromFailedPickupStatus.NotFound,
                OriginalSlug: originalSlug,
                SourceSlug: jobId,
                Message: $"No folder found in {TaskStates.FailedPickup} with slug '{jobId}'.");
        }

        if (!hasDeadLetterShape && !keepDeadLetterSlug)
        {
            // The folder is in 3a-failed-pickup but its slug does not
            // match the auto-generated dead-letter pattern. Refuse to
            // guess at a rename; surface the slug-shape problem to the
            // caller, who can retry with keepDeadLetterSlug=true.
            return new RestoreFromFailedPickupOutcome(
                RestoreFromFailedPickupStatus.InvalidSlug,
                OriginalSlug: originalSlug,
                SourceSlug: jobId,
                Message: $"Slug '{jobId}' does not match the dead-letter shape '<slug>-pickup-failed-<yyyy-mm-dd>'. " +
                         "Retry with keepDeadLetterSlug=true to restore without a rename.");
        }

        var outcome = MoveFolderToState(
            info.FolderPath, restoredSlug, resolvedTargetState,
            transitionCause: LaneChangeCauses.OperatorMove, transitionDetail: "restore-from-failed-pickup",
            restoredCard: info);
        return outcome.Status switch
        {
            MoveJobStatus.Success => new RestoreFromFailedPickupOutcome(
                RestoreFromFailedPickupStatus.Success,
                RestoredSlug: restoredSlug,
                OriginalSlug: originalSlug,
                SourceSlug: jobId),
            MoveJobStatus.NotFound => new RestoreFromFailedPickupOutcome(
                RestoreFromFailedPickupStatus.NotFound,
                OriginalSlug: originalSlug,
                SourceSlug: jobId,
                Message: outcome.Message),
            MoveJobStatus.TargetFolderExists => new RestoreFromFailedPickupOutcome(
                RestoreFromFailedPickupStatus.TargetFolderExists,
                RestoredSlug: restoredSlug,
                OriginalSlug: originalSlug,
                SourceSlug: jobId,
                Message: outcome.Message),
            _ => new RestoreFromFailedPickupOutcome(
                RestoreFromFailedPickupStatus.Failure,
                OriginalSlug: originalSlug,
                SourceSlug: jobId,
                Message: outcome.Message)
        };
    }

    private MoveJobOutcome MoveFolderToState(
        string sourceFolder,
        string newSlug,
        string targetState,
        bool writePlaceholderJobJson = false,
        string? transitionCause = null,
        string? transitionDetail = null,
        TaskInfo? restoredCard = null)
    {
        if (string.IsNullOrWhiteSpace(newSlug))
            return new MoveJobOutcome(MoveJobStatus.Failure, "Slug must not be empty");
        if (!TaskStates.All.Contains(targetState))
            return new MoveJobOutcome(MoveJobStatus.Failure, $"Invalid state: {targetState}");
        if (!Directory.Exists(sourceFolder))
            return new MoveJobOutcome(MoveJobStatus.NotFound);

        var stateDir = Path.GetDirectoryName(sourceFolder);
        var watchPath = stateDir != null ? Path.GetDirectoryName(stateDir) : null;
        if (string.IsNullOrEmpty(watchPath))
            return new MoveJobOutcome(MoveJobStatus.Failure, "Source folder is not under a state directory");

        // F21: serialise lane writers on this watch path. Re-check the
        // source existence inside the mutex because the StaleProgressArchiver
        // and the runner pickup loop can both target the same folder at boot.
        using var _ = _laneMutex.Acquire(watchPath);
        if (!Directory.Exists(sourceFolder))
            return new MoveJobOutcome(MoveJobStatus.NotFound);

        var targetDir = Path.Combine(watchPath, targetState, newSlug);
        if (Directory.Exists(targetDir))
        {
            _logger.LogWarning(
                "Cannot move {Source} to {State}/{Slug}: target folder already exists at {Target}",
                sourceFolder, targetState, newSlug, targetDir);
            return new MoveJobOutcome(
                MoveJobStatus.TargetFolderExists,
                $"A folder named '{newSlug}' already exists in {targetState}.");
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetDir)!);
            var moveFailure = MoveDirectoryWithRetry(
                sourceFolder,
                targetDir,
                operation: "move-folder-to-state",
                subject: newSlug,
                targetState);
            if (moveFailure != null) return moveFailure;

            var jobJsonPath = Path.Combine(targetDir, "task.json");
            var enteredLaneAt = DateTime.UtcNow.ToString("o");
            if (File.Exists(jobJsonPath))
            {
                TaskJsonFile.UpdateField(targetDir, "state", targetState, _logger);
                // Lane-entry anchor: archive/failed-pickup/restore are genuine
                // lane changes, so re-stamp the entry time like a normal move.
                TaskJsonFile.UpdateField(targetDir, "enteredLaneAt", enteredLaneAt, _logger);
                ClearIncompatiblePhase(targetDir, targetState, Path.GetFileName(stateDir));
                if (targetState == TaskStates.Ready && restoredCard is not null)
                    _briefCheck?.OnReadyEntry(targetDir, restoredCard, actor: null, transitionCause: transitionCause);
                // T2b: archive / dead-letter / restore are real lane crossings;
                // record them in the ledger like a normal move. From-lane is the
                // source folder's parent directory name.
                RecordLaneChange(targetDir, Path.GetFileName(stateDir) ?? "", targetState, cause: null,
                    transitionCause: transitionCause, transitionDetail: transitionDetail);
            }
            else if (writePlaceholderJobJson)
            {
                // The empty-stale path lacks any metadata. Synthesize a minimal
                // task.json so the scanner sees the card and the state-field
                // invariant ("every job folder has a state field on disk") holds.
                var placeholder = $"{{\"id\":\"{newSlug}\",\"title\":\"{newSlug}\",\"state\":\"{targetState}\",\"order\":1,\"agent\":\"unknown\",\"enteredLaneAt\":\"{enteredLaneAt}\"}}";
                File.WriteAllText(jobJsonPath, placeholder);
            }
            _scanner.InvalidateCache();
            _scanner.MoveCoreFromKnownFolder(sourceFolder, targetDir, watchPath, targetState);
            // Archive / dead-letter / restore are real lane crossings: capture
            // their evidence too. Project label falls back to the watch-path
            // leaf since this path has no TaskInfo/ProjectName.
            EnqueueEvidence(watchPath, Path.GetFileName(watchPath), newSlug, Path.GetFileName(stateDir) ?? string.Empty, targetState);
            return new MoveJobOutcome(MoveJobStatus.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to move {Source} to {State}/{Slug}", sourceFolder, targetState, newSlug);
            return new MoveJobOutcome(MoveJobStatus.Failure, ex.Message);
        }
    }

    public bool DeleteJob(string jobId, string? watchPath = null)
        => DeleteJobChecked(jobId, watchPath).Status == DeleteJobStatus.Success;

    /// <summary>
    /// Hard deletion is for unstarted drafts only. Work with execution or
    /// delivery evidence must use the guarded archive path, which retains the
    /// evidence and owns discard permissions, written reasons and approvals.
    /// </summary>
    public DeleteJobOutcome DeleteJobChecked(string jobId, string? watchPath = null)
    {
        var info = _scanner.FindJob(jobId, watchPath);
        if (info is null) return new(DeleteJobStatus.NotFound);

        // Deletion orders itself against the admission of this card only, not
        // behind the process-wide ClaimGate that every claim, completion and
        // operator move of every project holds. A local pickup moves to
        // Progress under the lane mutex. A remote claim or lease acquire holds
        // the card's admission mark from its selection until the card is in
        // Progress; the attempt authority below then shows the run.
        try
        {
            using var lane = _laneMutex.TryAcquireStrict(info.WatchPath, DeleteLaneWait);
            if (lane is null)
                return new(DeleteJobStatus.Conflict, "card-delete-busy", "The card's lane is busy. Retry deletion later.");
            lock (TaskJsonFile.SyncRoot(info.FolderPath))
            {
                using var admission = LeaseEndpoints.TryEnterCardAdmission(info, "deletion", out var admittedBy);
                if (admission is null)
                    return new(DeleteJobStatus.Conflict, "card-delete-busy",
                        $"Run admission of this card is in progress ({admittedBy}). Retry deletion later.");
                var recheck = FindJobForLaneMutation(jobId, watchPath);
                if (recheck is null) return new(DeleteJobStatus.NotFound);
                if (!WatchPathComparison.PathsEqual(recheck.FolderPath, info.FolderPath))
                    return new(DeleteJobStatus.Conflict, "card-delete-changed", "The card moved. Reload it before deleting.");

                // A published snapshot or a folder memo can precede the lock.
                // Read the actual metadata and evidence under the deletion locks.
                var entry = new WatchPathEntry { Path = recheck.WatchPath, Name = recheck.ProjectName };
                recheck = _scanner.ScanJobFolder(recheck.FolderPath, entry, recheck.State, bypassMemo: true);
                if (recheck is null) return new(DeleteJobStatus.NotFound);
                // Flat storage keeps the same path across lane changes. Guard
                // the lane generation and metadata stamp as well as the path.
                if (recheck.State != info.State || recheck.EnteredLaneAt != info.EnteredLaneAt
                    || recheck.TaskJsonWriteTicks != info.TaskJsonWriteTicks)
                    return new(DeleteJobStatus.Conflict, "card-delete-changed", "The card changed. Reload it before deleting.");

                var evidence = GetDeletionProtectionEvidence(recheck);
                if (evidence is not null)
                    return new(DeleteJobStatus.Conflict, "card-delete-protected",
                        $"Hard deletion is limited to unstarted drafts. Evidence: {evidence}. "
                        + "Stop active runs and wait for active batches. Retain work through the guarded archive move: "
                        + $"POST /api/tasks/{Uri.EscapeDataString(jobId)}/move with targetState={TaskStates.Archive}; "
                        + "discarding unintegrated work requires "
                        + "project.cards.override and a usable written reason.");

                Directory.Delete(recheck.FolderPath, true);
                if (IsUnderFlatLayout(recheck.FolderPath))
                    TaskLayoutIndex.Rebuild(recheck.WatchPath, _logger);
                _scanner.InvalidateCache();
                _scanner.RemoveCore(recheck);
                _notifier?.PublishDeleted(recheck.ProjectName, recheck.Id, recheck.WatchPath);
                ClearReviewPriorityOnExit(recheck, string.Empty);
                return new(DeleteJobStatus.Success);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete job {JobId}", jobId);
            return new(DeleteJobStatus.Failure, Message: "Card deletion failed.");
        }
    }

    // Lane writes are short file moves; a longer wait means a wedged writer.
    private static readonly TimeSpan DeleteLaneWait = TimeSpan.FromSeconds(5);

    private string? GetDeletionProtectionEvidence(TaskInfo card)
    {
        if (card.State is not (TaskStates.Backlog or TaskStates.Preparation or TaskStates.Ready))
            return $"lane {card.State}";
        if (_cliRouter?.All.Any(cli => cli.GetExecution(card.TaskKey) is not null) == true)
            return "local CLI execution";
        // Both local and remote authority have used these identities. A past
        // attempt is evidence too, including an attempt compacted to history.
        if (_attemptAuthority is not null && new[] { card.Key, card.TaskKey, card.Id }
            .Where(key => !string.IsNullOrWhiteSpace(key)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Any(key => !_attemptAuthority.GetTaskProjection(key!).LegacyTask))
            return "run attempt";
        // Deletion ends membership regardless of the card's current lane, so
        // inspect even a member whose lane was changed outside the batch path.
        if (_batchStore is not null && new AgentStudio.Gates.ActiveBatchMemberGuard(_batchStore)
            .Find(card with { State = TaskStates.AutoReview }, TaskStates.Archive) is not null)
            return "active batch membership";
        if (card.Commit is not null) return "task.json commit";
        if (card.Commits.Count > 0) return "task.json commits";
        if (card.CompletionClaim is not null) return "task.json completionClaim";
        if (card.LastUsage is not null) return "task.json lastUsage";
        if (!string.IsNullOrWhiteSpace(card.SessionName)) return "task.json sessionName";
        if (card.SessionChain.Count > 0) return "task.json sessionChain";
        var pickupLock = Path.Combine(card.FolderPath, AgentStudio.Runner.PickupLockFile.LockFileName);
        if (File.Exists(pickupLock)) return Path.GetRelativePath(card.FolderPath, pickupLock);
        var reviewSubject = AgentStudio.Review.ReviewSubjectStore.PathFor(card.FolderPath);
        if (File.Exists(reviewSubject)) return Path.GetRelativePath(card.FolderPath, reviewSubject);
        if (AgentStudio.Gates.BatchGateOwnershipStore.Read(card.FolderPath) is not null)
            return "batch gate ownership";
        if (File.Exists(TaskPaths.CliOutputLog(card.FolderPath))) return "logs/cli-output.log";
        if (File.Exists(TaskPaths.SessionEventsLog(card.FolderPath))) return "logs/session-events.jsonl";
        if (File.Exists(Path.Combine(card.FolderPath, "status.md"))) return "status.md";
        var result = TaskPaths.ResultArtifacts(card.FolderPath).FirstOrDefault();
        return result is null ? null : Path.GetRelativePath(card.FolderPath, result);
    }

    /// <summary>
    /// Delete a scanner-invisible residue folder from a terminal lane.
    /// </summary>
    public OrphanFolderDeleteResult DeleteOrphanFolder(string watchPath, string lane, string folder)
    {
        if (string.IsNullOrWhiteSpace(watchPath)
            || string.IsNullOrWhiteSpace(lane)
            || string.IsNullOrWhiteSpace(folder)
            || folder.Contains('/') || folder.Contains('\\')
            || folder.Contains("..", StringComparison.Ordinal)
            || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return new OrphanFolderDeleteResult(OrphanFolderDeleteStatus.InvalidRequest, "watchPath, lane, and folder are required; folder must be a single folder name.");
        }

        if (!IsOrphanDeleteLane(lane))
        {
            return new OrphanFolderDeleteResult(OrphanFolderDeleteStatus.NonTerminalLane, "Orphan folder deletion is only allowed under terminal lanes.");
        }

        var entry = _scanner.GetWatchPaths()
            .FirstOrDefault(e => WatchPathComparison.PathsEqual(e.Path, watchPath));
        if (entry == null)
        {
            return new OrphanFolderDeleteResult(OrphanFolderDeleteStatus.NotFound, "Watch path not found.");
        }

        var lanePath = Path.GetFullPath(Path.Combine(entry.Path, lane));
        var target = Path.GetFullPath(Path.Combine(lanePath, folder));
        var lanePrefix = lanePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(lanePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new OrphanFolderDeleteResult(OrphanFolderDeleteStatus.InvalidRequest, "Folder must resolve inside the requested lane.");
        }

        using var _ = _laneMutex.Acquire(entry.Path);
        if (!Directory.Exists(target))
            return new OrphanFolderDeleteResult(OrphanFolderDeleteStatus.NotFound, "Folder not found.");
        if (File.Exists(Path.Combine(target, "task.json")))
            return new OrphanFolderDeleteResult(OrphanFolderDeleteStatus.HasJobJson, "Folder contains task.json; use normal task deletion.");

        try
        {
            Directory.Delete(target, true);
            _scanner.InvalidateCache();
            _notifier?.PublishDeleted(entry.Name, folder, entry.Path);
            _logger.LogInformation(
                "task-orphan-folder-deleted watchPath={WatchPath} lane={Lane} folder={Folder} path={Path}",
                entry.Path, lane, folder, target);
            return new OrphanFolderDeleteResult(OrphanFolderDeleteStatus.Success);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "task-orphan-folder-delete-failed watchPath={WatchPath} lane={Lane} folder={Folder} path={Path}",
                entry.Path, lane, folder, target);
            return new OrphanFolderDeleteResult(OrphanFolderDeleteStatus.Failure, ex.Message);
        }
    }

    private static bool IsOrphanDeleteLane(string lane)
        => string.Equals(lane, TaskStates.Archive, StringComparison.Ordinal)
           || string.Equals(lane, TaskStates.Completed, StringComparison.Ordinal);

    /// <summary>
    /// Drops a phase the target lane does not allow. AGT-3621: the integration
    /// phase never crosses a lane change. It marks a transaction of the lane
    /// that wrote it; carried from Auto Review into Human Review it read as a
    /// legacy operator acceptance, and the backstop accepted the card.
    /// </summary>
    private void ClearIncompatiblePhase(string folderPath, string targetState, string? sourceState)
    {
        var jobJsonPath = Path.Combine(folderPath, "task.json");
        if (!File.Exists(jobJsonPath)) return;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jobJsonPath));
            if (!doc.RootElement.TryGetProperty("phase", out var phaseEl)
                || phaseEl.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var phase = phaseEl.GetString();
            if (string.IsNullOrWhiteSpace(phase)) return;
            var crossesLane = !string.Equals(sourceState, targetState, StringComparison.Ordinal);
            if (LifecyclePhases.IsAllowed(targetState, phase)
                && !(crossesLane && string.Equals(phase, LifecyclePhases.Integrating, StringComparison.Ordinal)))
                return;

            TaskJsonFile.UpdateField(folderPath, "phase", "", _logger);
            _logger.LogInformation(
                "task-phase-cleared jobFolder={Folder} targetState={State} previousPhase={Phase}",
                folderPath, targetState, phase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear incompatible phase in {Folder}", folderPath);
        }
    }

    /// <summary>
    /// T2b (ASS-1740): append one <see cref="TimelineEventKinds.LaneChanged"/> row
    /// to the task's ledger for a lane crossing. This is the append-only HISTORY
    /// the task.json <c>enteredLaneAt</c> field could only ever hold for the latest
    /// move. The row carries from / to / when (the event <c>Ts</c>) and the trigger
    /// (the <see cref="TimelineEvent.Actor"/>); the ASS-1724 branch-tip /
    /// work-branch-head anchors are recorded alongside in <c>task.json.provenance</c>
    /// and meshed back in at read time by the unified task reader. Best-effort and
    /// fully guarded - a ledger write must never undo the move that already landed.
    ///
    /// <para>The row also names WHY the lane changed (<c>details.cause</c>, one of
    /// <see cref="LaneChangeCauses"/>, plus an optional <c>details.causeDetail</c>
    /// qualifier) when the caller knows; a human actor without an explicit cause
    /// gets the operator cause derived from the lane pair. Rows without the
    /// field are legacy rows, which the analysis still classifies from the
    /// neighbouring rows. Additive: readers tolerate absence.</para>
    /// </summary>
    private void RecordLaneChange(
        string jobFolderPath,
        string fromState,
        string toState,
        string? cause,
        AttemptWriteReference? authorityWrite = null,
        string? reason = null,
        string? transitionCause = null,
        string? transitionDetail = null,
        string? operationId = null,
        IReadOnlyList<TaskDesignDecision>? designBlockers = null)
    {
        if (_timeline == null) return;
        try
        {
            var actor = string.IsNullOrWhiteSpace(cause) ? TimelineActors.System : cause!.Trim();
            var details = new Dictionary<string, string>
            {
                ["from"] = fromState ?? "",
                ["to"] = toState ?? "",
            };
            if (operationId is not null) details["operationId"] = operationId;
            if (!string.IsNullOrWhiteSpace(reason))
                details["reason"] = reason.Trim();
            if (designBlockers is { Count: > 0 })
            {
                details["designDecisionIds"] = string.Join(",", designBlockers.Select(item => item.Id));
                details["designDecisionReason"] = string.Join(" ", designBlockers.Select(item =>
                    $"Acceptance depended on {item.Id} ({item.Kind}). {item.Question}"));
            }
            var resolvedCause = ResolveTransitionCause(actor, fromState, toState, transitionCause);
            if (resolvedCause is not null)
                details[LaneChangeCauses.DetailKey] = resolvedCause;
            if (!string.IsNullOrWhiteSpace(transitionDetail))
                details[LaneChangeCauses.DetailQualifierKey] = transitionDetail.Trim();
            if (authorityWrite is not null)
            {
                details["attemptId"] = authorityWrite.AttemptId;
                details["fence"] = authorityWrite.Fence.ToString(System.Globalization.CultureInfo.InvariantCulture);
                details["authorityEpoch"] = authorityWrite.AuthorityEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
                details["idempotencyKey"] = authorityWrite.IdempotencyKey;
            }
            _timeline.Append(
                jobFolderPath,
                TimelineEventKinds.LaneChanged,
                actor,
                summary: $"{fromState} → {toState}",
                runId: authorityWrite?.AttemptId,
                details: details);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record lane-change ledger row for {Folder}", jobFolderPath);
        }
    }

    /// <summary>
    /// The cause id written onto the ledger row: the explicit one when the
    /// transition site supplied it, the lane-pair derived operator cause for a
    /// human actor, and nothing for an automatic move whose site does not (yet)
    /// name its cause - that row stays inferable by the analysis instead of
    /// carrying a generic id that would hide the real cause.
    /// </summary>
    internal static string? ResolveTransitionCause(string actor, string? fromState, string? toState, string? transitionCause)
    {
        if (!string.IsNullOrWhiteSpace(transitionCause)) return transitionCause.Trim();
        return IsHumanActor(actor) ? LaneChangeCauses.ForOperatorMove(fromState, toState) : null;
    }

    private static bool IsHumanActor(string actor)
        => actor.StartsWith("human", StringComparison.OrdinalIgnoreCase)
           && (actor.Length == 5 || actor[5] == ':');

    /// <summary>
    /// AGT-2492: keep the machine-readable park marker in step with the lane.
    /// Entering a human-decision lane records WHAT the card waits for (blocker
    /// type plus a condition a sweep can re-check); leaving one clears the
    /// marker. Doing it here, at the single lane-change choke point, means every
    /// park path gets the marker - the escalation funnel, the remote review
    /// park, the UI-iteration gate, an operator drag - without each of the
    /// ~15 call sites having to remember.
    ///
    /// <para>The marker records the same cause id as the ledger row, so the
    /// park copy can say who parked the card (AGT-3586).</para>
    ///
    /// <para>Best-effort by design: the move has already landed when this runs,
    /// so a marker write must never undo it.</para>
    /// </summary>
    private void RecordParkedBlocker(
        string jobFolderPath,
        string fromState,
        string toState,
        string? cause,
        string? reason,
        string? transitionCause = null,
        string? transitionDetail = null)
    {
        try
        {
            var actor = string.IsNullOrWhiteSpace(cause) ? TimelineActors.System : cause!.Trim();
            var resolvedCause = ResolveTransitionCause(actor, fromState, toState, transitionCause);
            var record = ParkedBlockerCatalog.Build(
                toState, reason, DateTime.UtcNow, transitionCause, transitionDetail);
            if (record is not null && resolvedCause is not null) record = record with { Cause = resolvedCause };
            if (record is null) ParkedBlockerMarker.Clear(jobFolderPath, _logger);
            else ParkedBlockerMarker.Write(jobFolderPath, record, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record parked-blocker marker for {Folder}", jobFolderPath);
        }
    }

    public bool ChangeProject(string jobId, string targetWatchPath, string? watchPath = null)
    {
        var entries = _scanner.GetWatchPaths();
        // Path-aware target resolution, and carry the RESOLVED entry path
        // forward so the copy lands under the canonical project directory even
        // when the caller passed a differently-spelled watchPath (D1: change
        // project by PROJ-ID/path). A raw ordinal `==` matched no entry when
        // the spelling differed. See WatchPathComparison (AGT-1940).
        var targetEntry = entries.FirstOrDefault(e => WatchPathComparison.PathsEqual(e.Path, targetWatchPath));
        if (targetEntry == null) return false;
        var canonicalTarget = targetEntry.Path;

        var info = _scanner.FindJob(jobId, watchPath);
        if (info == null) return false;
        if (WatchPathComparison.PathsEqual(info.WatchPath, canonicalTarget)) return true;

        // F21: take both source and target lane mutexes. Lock order is
        // ordinal-lowercased ascending so two simultaneous cross-project
        // moves (A->B and B->A) cannot deadlock.
        var (firstKey, secondKey) = string.CompareOrdinal(
            info.WatchPath.ToLowerInvariant(),
            canonicalTarget.ToLowerInvariant()) <= 0
            ? (info.WatchPath, canonicalTarget)
            : (canonicalTarget, info.WatchPath);
        using var _outerLock = _laneMutex.Acquire(firstKey);
        using var _innerLock = _laneMutex.Acquire(secondKey);

        var recheck = _scanner.FindJob(jobId, watchPath);
        if (recheck == null) return false;
        if (WatchPathComparison.PathsEqual(recheck.WatchPath, canonicalTarget)) return true;

        var destinationProject = _projectRegistry?.FindByStorageLocation(canonicalTarget);
        if (destinationProject == null)
        {
            _logger.LogWarning("change-project-rejected job={JobId} reason=destination-not-in-registry target={Target}", jobId, canonicalTarget);
            return false;
        }

        // A cross-project move is a re-key, not a raw folder copy. Reserve a
        // fresh destination key before touching the source. The monotonic
        // counter may advance on a failed attempt, which is intentional: keys
        // are never re-used.
        var existingAliases = _scanner.GetResidentIdentityFacts()
            .Where(task => !WatchPathComparison.PathsEqual(task.FolderPath, recheck.FolderPath))
            .SelectMany(task => new[] { task.Id, task.Key, task.TaskKey, TaskCoreRecord.Limit(task.Id, 128) })
            .Where(identity => !string.IsNullOrWhiteSpace(identity))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string destinationKey;
        int destinationNumber;
        string targetDir;
        do
        {
            var destinationSeq = _projectRegistry!.IssueNextTaskKey(destinationProject.Id);
            destinationKey = $"{destinationProject.ShortCode}-{destinationSeq}";
            TaskStorageLayout.TryParseKeyNumber(destinationKey, out destinationNumber);
            targetDir = TaskStorageLayout.JobDir(canonicalTarget, destinationNumber, destinationKey);
        } while (Directory.Exists(targetDir) || existingAliases.Contains(destinationKey));

        var operationId = Guid.NewGuid().ToString("N");
        var sourceParent = Path.GetDirectoryName(recheck.FolderPath)!;
        var sourceStage = Path.Combine(sourceParent,
            ChangeProjectRecoveryPolicy.SourceStageName(Path.GetFileName(recheck.FolderPath), operationId));
        var targetParent = Path.GetDirectoryName(targetDir)!;
        var targetStage = Path.Combine(targetParent, ChangeProjectRecoveryPolicy.TargetStageName(destinationKey, operationId));
        var sourceStaged = false;
        var targetPromoted = false;
        var referenceUpdates = BuildReferenceUpdates(recheck.Key, destinationKey, recheck.FolderPath, targetDir);
        var appliedReferenceUpdates = new List<TaskReferenceUpdate>();

        try
        {
            Directory.CreateDirectory(targetParent);
            // Rename first on the source volume. If any later step fails the
            // original folder can be restored atomically, so no task can land
            // as an archived orphan or disappear between copy and delete.
            Directory.Move(recheck.FolderPath, sourceStage);
            sourceStaged = true;
            CopyDirectory(sourceStage, targetStage);
            TaskJsonFile.UpdateFieldOrThrow(targetStage, "key", destinationKey);
            TaskJsonFile.UpdateFieldOrThrow(targetStage, "previousKey", recheck.Key ?? "");
            Directory.Move(targetStage, targetDir);
            targetPromoted = true;

            // References are part of the migration transaction. Apply every
            // rewrite before retiring the source so a failed write can restore
            // the old references, remove the destination, and rename the
            // staged source back into place.
            foreach (var update in referenceUpdates)
            {
                TaskJsonFile.UpdateFieldOrThrow(update.FolderPath, "references", update.Rewritten);
                appliedReferenceUpdates.Add(update);
            }

            // This is the commit point. Nothing after the source deletion may
            // roll the operation back because the original tree no longer
            // exists.
            Directory.Delete(sourceStage, true);
            sourceStaged = false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "change-project-rollback job={JobId} oldKey={OldKey} attemptedKey={NewKey} target={Target}",
                jobId, recheck.Key, destinationKey, canonicalTarget);
            try
            {
                foreach (var update in appliedReferenceUpdates.AsEnumerable().Reverse())
                    TaskJsonFile.UpdateFieldOrThrow(update.FolderPath, "references", update.Original);
                if (targetPromoted && Directory.Exists(targetDir)) Directory.Delete(targetDir, true);
                if (Directory.Exists(targetStage)) Directory.Delete(targetStage, true);
                if (sourceStaged && Directory.Exists(sourceStage) && !Directory.Exists(recheck.FolderPath))
                    Directory.Move(sourceStage, recheck.FolderPath);
                TaskLayoutIndex.Rebuild(recheck.WatchPath, _logger);
                TaskLayoutIndex.Rebuild(canonicalTarget, _logger);
                _scanner.InvalidateCache();
                _scanner.PublishCoreFromKnownFolder(recheck.FolderPath);
                foreach (var update in appliedReferenceUpdates)
                    _scanner.PublishCoreFromKnownFolder(update.FolderPath);
            }
            catch (Exception rollbackEx)
            {
                _logger.LogCritical(rollbackEx,
                    "change-project-rollback-failed job={JobId} sourceStage={SourceStage} target={Target}",
                    jobId, sourceStage, targetDir);
            }
            return false;
        }

        try
        {
            TaskLayoutIndex.Rebuild(recheck.WatchPath, _logger);
            TaskLayoutIndex.Rebuild(canonicalTarget, _logger);
            _scanner.InvalidateCache();
            _scanner.MoveCoreFromFolder(recheck.FolderPath, targetDir,
                canonicalTarget, destinationProject.DisplayName, recheck.State);
            foreach (var update in appliedReferenceUpdates)
                _scanner.PublishCoreFromKnownFolder(update.FolderPath);
            _notifier?.PublishMoved(destinationProject.DisplayName, jobId, canonicalTarget, recheck.State, recheck.State);
        }
        catch (Exception ex)
        {
            // The move and its reference rewrites are already committed. A
            // cache, index, or notification failure must not delete the only
            // durable task copy.
            _logger.LogError(ex,
                "change-project-post-commit-refresh-failed job={JobId} newKey={NewKey} destinationProject={DestinationProject}",
                jobId, destinationKey, destinationProject.Id);
            _scanner.InvalidateCache();
            _scanner.MoveCoreFromFolder(recheck.FolderPath, targetDir,
                canonicalTarget, destinationProject.DisplayName, recheck.State);
        }

        _logger.LogInformation(
            "change-project-complete job={JobId} oldKey={OldKey} newKey={NewKey} source={Source} destinationProject={DestinationProject}",
            jobId, recheck.Key, destinationKey, recheck.WatchPath, destinationProject.Id);
        return true;
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
    }

    private List<TaskReferenceUpdate> BuildReferenceUpdates(
        string? oldKey,
        string newKey,
        string movedSourceFolder,
        string movedDestinationFolder)
    {
        var updates = new List<TaskReferenceUpdate>();
        if (string.IsNullOrWhiteSpace(oldKey)) return updates;
        foreach (var task in _scanner.ScanAllJobsWithArchive())
        {
            var refs = task.References;
            if (refs == null || !refs.Enumerate().Any(edge =>
                    string.Equals(edge.Target, oldKey, StringComparison.OrdinalIgnoreCase))) continue;
            var rewritten = new TaskReferences
            {
                DependsOn = ReplaceDependencies(refs.DependsOn, oldKey, newKey),
                RelatedTo = Replace(refs.RelatedTo, oldKey, newKey),
                BlockedBy = Replace(refs.BlockedBy, oldKey, newKey),
                Supersedes = Replace(refs.Supersedes, oldKey, newKey),
                Workbenches = [.. refs.Workbenches],
            };
            var folder = string.Equals(task.FolderPath, movedSourceFolder, StringComparison.OrdinalIgnoreCase)
                ? movedDestinationFolder
                : task.FolderPath;
            updates.Add(new TaskReferenceUpdate(folder, refs, rewritten));
        }
        return updates;
    }

    private static List<string> Replace(IEnumerable<string> values, string oldKey, string newKey)
        => values.Select(value => string.Equals(value, oldKey, StringComparison.OrdinalIgnoreCase) ? newKey : value).ToList();

    private static List<TaskDependencyReference> ReplaceDependencies(
        IEnumerable<TaskDependencyReference> values,
        string oldKey,
        string newKey)
        => values.Select(value => string.Equals(value.Key, oldKey, StringComparison.OrdinalIgnoreCase)
            ? value with { Key = newKey }
            : value).ToList();

    private sealed record TaskReferenceUpdate(
        string FolderPath,
        TaskReferences Original,
        TaskReferences Rewritten);

    public void EnsureStateFoldersAndMigrate()
        => RebuildLaneMaps(PrepareStateFolders(), null);

    internal IReadOnlyList<string> PrepareStateFolders()
    {
        var watchPaths = _scanner.GetWatchPaths().Select(entry => entry.Path).ToList();
        foreach (var watchPath in watchPaths)
        {
            if (!Directory.Exists(watchPath))
            {
                Directory.CreateDirectory(watchPath);
            }

            Directory.CreateDirectory(TaskStorageLayout.JobsRoot(watchPath));
            Directory.CreateDirectory(TaskStorageLayout.IndexRoot(watchPath));
        }

        // A stopped project change leaves the card in a dot-prefixed staging
        // folder that the index rebuild skips. Bring it back first; a failed
        // recovery must not stop the start.
        try
        {
            RecoverInterruptedProjectChanges(watchPaths);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "change-project-recovery-failed; staged project changes stay hidden until the next start");
        }

        return watchPaths;
    }

    internal void RebuildLaneMaps(IReadOnlyList<string> watchPaths, TaskIndexPublication? publication)
    {
        var cards = new Dictionary<string, TaskInfo>(FileSystemPathComparer.Instance);
        if (publication is not null)
        {
            foreach (var task in publication.Live.Concat(publication.Archive))
                cards[task.FolderPath] = task;
        }
        foreach (var watchPath in watchPaths)
        {
            // Derived index (id/by-key.json + by-state.json) is rebuilt from
            // the task.json source-of-truth so it always reflects on-disk state.
            // No data-moving migration runs at boot: the layout is fixed and
            // there is a single local instance (an auto-migrating boot against
            // the shared workspace is exactly what corrupted it twice).
            TaskLayoutIndex.Rebuild(watchPath, _logger, cards);
        }
    }

    /// <summary>
    /// Start-time recovery for <see cref="ChangeProject"/> runs that stopped
    /// before their commit point. A staged source whose copy never became
    /// visible in the destination is renamed back to its own folder. A staged
    /// source whose copy is already live, or whose name is taken, stays hidden.
    /// Nothing is deleted: kept staging folders and partial destination copies
    /// are reported for the operator. Runs only at start, before any move can
    /// hold a staging folder.
    /// </summary>
    internal IReadOnlyList<ChangeProjectRecoveryReport> RecoverInterruptedProjectChanges(IReadOnlyList<string> watchPaths)
    {
        var reports = new List<ChangeProjectRecoveryReport>();
        // The global key conflict check protects a staged source. Most boots
        // have no staging folders, so first probe only the bucket names.
        if (!watchPaths.Select(TaskStorageLayout.JobsRoot).Where(Directory.Exists)
                .SelectMany(root => Directory.EnumerateDirectories(root))
                .Where(bucket => !Path.GetFileName(bucket).StartsWith('.'))
                .Any(bucket => Directory.EnumerateDirectories(bucket, ".*").Any()))
            return reports;

        var visibleKeys = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var previousKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var watchPath in watchPaths)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var jobDir in TaskStorageLayout.EnumerateJobDirs(watchPath))
            {
                var (key, previousKey) = ReadKeys(jobDir);
                if (!string.IsNullOrWhiteSpace(key)) keys.Add(key);
                if (!string.IsNullOrWhiteSpace(previousKey)) previousKeys.Add(previousKey);
            }
            visibleKeys[watchPath] = keys;
        }

        foreach (var watchPath in watchPaths)
        {
            var jobsRoot = TaskStorageLayout.JobsRoot(watchPath);
            if (!Directory.Exists(jobsRoot)) continue;
            foreach (var bucketDir in Directory.EnumerateDirectories(jobsRoot))
            {
                if (Path.GetFileName(bucketDir).StartsWith('.')) continue;
                foreach (var stageDir in Directory.EnumerateDirectories(bucketDir, ".*").Order(StringComparer.Ordinal).ToList())
                {
                    var stageName = Path.GetFileName(stageDir);
                    if (ChangeProjectRecoveryPolicy.IsTargetStage(stageName))
                    {
                        _logger.LogWarning(
                            "change-project-recovery-incoming-kept path={Path}; a partial destination copy of a stopped project change, safe to delete",
                            stageDir);
                        reports.Add(new(stageDir, null, ChangeProjectRecoveryAction.KeepIncoming));
                        continue;
                    }
                    if (!ChangeProjectRecoveryPolicy.TryParseSourceStage(stageName, out var folderName)) continue;

                    var stagedKey = ReadKeys(stageDir).Key;
                    if (string.IsNullOrWhiteSpace(stagedKey)) stagedKey = folderName;
                    var originalDir = Path.Combine(bucketDir, folderName);
                    var action = ChangeProjectRecoveryPolicy.Decide(new StagedSourceFacts(
                        VisibleFolderExists: Directory.Exists(originalDir),
                        VisibleKeyExists: visibleKeys[watchPath].Contains(stagedKey),
                        PromotedInOtherProject: previousKeys.Contains(stagedKey)));
                    if (action == ChangeProjectRecoveryAction.Restore)
                    {
                        try
                        {
                            Directory.Move(stageDir, originalDir);
                            visibleKeys[watchPath].Add(stagedKey);
                            _logger.LogWarning(
                                "change-project-recovery-restored key={Key} path={Path}; a stopped project change left the card hidden",
                                stagedKey, originalDir);
                            reports.Add(new(originalDir, stagedKey, action));
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex,
                                "change-project-recovery-restore-failed key={Key} stage={Stage}", stagedKey, stageDir);
                            reports.Add(new(stageDir, stagedKey, ChangeProjectRecoveryAction.RestoreFailed));
                        }
                        continue;
                    }
                    if (action == ChangeProjectRecoveryAction.KeepPromoted)
                        _logger.LogWarning(
                            "change-project-recovery-promoted-stage-kept key={Key} stage={Stage}; the card lives in its destination project, the staged source is safe to delete",
                            stagedKey, stageDir);
                    else
                        _logger.LogError(
                            "change-project-recovery-conflict key={Key} stage={Stage}; a visible card already holds this name or key, compare both before deleting",
                            stagedKey, stageDir);
                    reports.Add(new(stageDir, stagedKey, action));
                }
            }
        }
        return reports;
    }

    private (string? Key, string? PreviousKey) ReadKeys(string jobDir)
    {
        var path = Path.Combine(jobDir, "task.json");
        if (!File.Exists(path)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return (StringProperty(doc.RootElement, "key"), StringProperty(doc.RootElement, "previousKey"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "change-project-recovery: unreadable task.json at {Dir}", jobDir);
            return (null, null);
        }

        static string? StringProperty(JsonElement root, string name) =>
            root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    internal static bool IsFlatLayoutJobDir(string jobDir)
        => IsUnderFlatLayout(jobDir) && File.Exists(Path.Combine(jobDir, "task.json"));

    private static bool IsUnderFlatLayout(string jobDir)
    {
        var bucketDir = Path.GetDirectoryName(jobDir);
        var jobsDir = bucketDir == null ? null : Path.GetDirectoryName(bucketDir);
        return string.Equals(Path.GetFileName(jobsDir), TaskStorageLayout.JobsDirName, StringComparison.Ordinal);
    }

    private static string FlatStorageKey(TaskInfo info)
        => !string.IsNullOrWhiteSpace(info.Key) ? info.Key! : Path.GetFileName(info.FolderPath);

    /// <summary>
    /// Place <paramref name="jobId"/> at slot <paramref name="targetIndex"/>
    /// in its current lane (within the same project / watch path) and
    /// rewrite every job's <c>order</c> field to a dense 1..N sequence so
    /// the resulting order is stable. Used by the move endpoint when a
    /// move carries a desired insertion slot, for a change of lane and
    /// inside the lane: without this a card that changed lanes keeps its
    /// source-lane <c>order</c> value and snaps to a position the user did
    /// not choose.
    /// </summary>
    /// <returns><c>true</c> when the job was found and the lane was
    /// rewritten; <c>false</c> when the job cannot be located, is no longer in
    /// <paramref name="expectedState"/>, or an <c>order</c> value could not be
    /// saved.</returns>
    public bool SetOrderInLane(string jobId, string? watchPath, int targetIndex, string? expectedState = null)
    {
        var info = _scanner.FindCurrentJob(jobId, watchPath);
        if (info == null) return false;
        if (expectedState is not null && info.State != expectedState) return false;

        var laneJobs = _scanner.ReadCurrentLane(info.WatchPath, info.State)
            .OrderBy(j => j.Order)
            .ThenBy(j => j.Id, StringComparer.Ordinal)
            .ToList();

        // AGT-4775: callers may address the card by key; FindJob resolves
        // either, the lane rows carry the card id.
        var moved = laneJobs.FirstOrDefault(j => j.Id == info.Id);
        if (moved == null) return false;

        var others = laneJobs.Where(j => j.Id != info.Id).ToList();
        var slot = Math.Clamp(targetIndex, 0, others.Count);
        var ordered = new List<TaskInfo>(others.Count + 1);
        ordered.AddRange(others.Take(slot));
        ordered.Add(moved);
        ordered.AddRange(others.Skip(slot));

        var placed = WriteOrders(ordered.Select((card, i) => (card, i + 1)));
        // A sibling that left the lane since the scan no longer affects its order.
        return ordered.All(card => placed.Contains(card.FolderPath)
            || (card != moved && !Directory.Exists(card.FolderPath)));
    }

    /// <summary>
    /// Saves the lane positions of cards just read from their files and
    /// publishes those cards only (AGT-5691). A card already in its place is
    /// not written. Returns the folders whose card has its position.
    /// </summary>
    private HashSet<string> WriteOrders(IEnumerable<(TaskInfo Card, int Order)> positions)
    {
        using var trace = TaskSwitchTrace.Span("lane.order");
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var changed = new List<TaskInfo>();
        foreach (var (card, order) in positions)
        {
            if (card.Order != order)
            {
                changed.Add(card);
                if (!TaskJsonFile.UpdateOrder(card.FolderPath, order, _logger)) continue;
            }
            placed.Add(card.FolderPath);
        }
        _scanner.PublishRouting(changed);
        return placed;
    }

    internal void OrderReadyByGoal(string watchPath, IReadOnlyList<AgentStudio.Goals.GoalView> goals,
        AgentStudio.RunnerProtocol.RunLeaseService leases)
    {
        using var lane = _laneMutex.Acquire(watchPath);
        var ready = _scanner.ScanAllAutomationJobs()
            .Where(card => WatchPathComparison.PathsEqual(card.WatchPath, watchPath) && card.State == TaskStates.Ready)
            .OrderBy(card => card.Order).ThenBy(card => card.Id, StringComparer.Ordinal).ToArray();
        if (ready.Length < 2 || ready.Any(card => leases.Peek(card.TaskKey).Lease is not null)) return;
        var ordered = AgentStudio.TeamMembers.TeamMemberGoals.OrderReady(ready, goals);
        if (ready.SequenceEqual(ordered)) return;
        var written = true;
        for (var index = 0; index < ordered.Length; index++)
        {
            var card = ordered[index];
            written &= TaskJsonFile.UpdateOrder(card.FolderPath, index + 1, _logger);
            _scanner.PublishCoreFromKnownFolder(card.FolderPath, onBoard: false);
        }
        _scanner.InvalidateCache();
        _notifier?.PublishBulkChanged();
        if (!written) throw new IOException("Ready goal ordering could not be saved.");
    }

    public bool ReorderJobs(List<TaskOrderItem> jobs)
    {
        if (jobs.Count == 0) return true;

        // One scan, then dict lookup per item. The previous shape called
        // _scanner.FindJob(jobId, watchPath) inside the loop, and FindJob
        // re-runs ScanAllJobs (full disk walk) every time — O(N x M) for an
        // N-card reorder on an M-job board, which made consecutive drags
        // and the click-after-drop interaction lag visibly. Lookup key is
        // (watchPath, jobId) so the same id in two workspaces still resolves
        // to the right folder. Case-insensitive watchPath match mirrors
        // FindJob's own comparison.
        var byKey = new Dictionary<(string watchPath, string jobId), string>();
        foreach (var info in _scanner.ScanAllJobs())
        {
            byKey[(info.WatchPath.ToLowerInvariant(), info.Id)] = info.FolderPath;
            // AGT-4775: an operator client addresses cards by key.
            if (!string.IsNullOrWhiteSpace(info.Key))
                byKey.TryAdd((info.WatchPath.ToLowerInvariant(), info.Key), info.FolderPath);
        }

        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            var watchKey = (job.WatchPath ?? string.Empty).ToLowerInvariant();
            string? folder;
            if (!byKey.TryGetValue((watchKey, job.JobId), out folder))
            {
                // Fall back to id-only lookup when the caller omits watchPath
                // (legacy clients) — pick the first match in a deterministic
                // order so the operation is still useful.
                folder = byKey
                    .Where(kv => kv.Key.jobId == job.JobId)
                    .Select(kv => kv.Value)
                    .FirstOrDefault();
                if (folder == null) continue;
            }
            TaskJsonFile.UpdateOrder(folder, i + 1, _logger);
            _scanner.PublishCoreFromKnownFolder(folder, onBoard: false);
        }
        _scanner.InvalidateCache();
        // A bulk reorder rewrites many order fields, possibly across lanes;
        // a single "re-pull suggested" nudge is cheaper and more robust than
        // emitting a per-row event for each touched card.
        _notifier?.PublishBulkChanged();
        return true;
    }

    /// <summary>
    /// One-shot maintenance sweep for the duplicate-slug root cause: finds
    /// folders that share the same slug across two or more lanes (the state
    /// that produced the recurring <c>409 … 'slug' already exists in
    /// 7-archive</c>), keeps the richest copy in place (largest on disk, with
    /// newest mtime as the tie-break), and neutralises every other copy by
    /// renaming it with a leading underscore. The scanner skips
    /// <c>_</c>-prefixed folders, so the stale shell drops off the board
    /// without deleting any data — an operator can inspect or remove it later.
    ///
    /// <para>Idempotent: a second run finds nothing because each survivor is
    /// the only un-prefixed folder for its slug. The rename routes through
    /// this state machine — the single <see cref="Directory.Move"/> owner — so
    /// the API-first folder-isolation contract holds. Lane mutex is held per
    /// watch path so the sweep cannot race a live move/create.</para>
    /// </summary>
    public SlugDedupeReport DedupeSlugFolders()
    {
        var groups = new List<SlugDedupeGroup>();
        var renamedTotal = 0;

        foreach (var entry in _scanner.GetWatchPaths())
        {
            var watchPath = entry.Path;
            if (!Directory.Exists(watchPath)) continue;

            using var _ = _laneMutex.Acquire(watchPath);

            // slug -> every live (un-neutralised) folder carrying that slug,
            // across all lanes of this watch path.
            var bySlug = new Dictionary<string, List<DedupeCandidate>>(StringComparer.Ordinal);
            foreach (var state in TaskStates.All)
            {
                var laneDir = Path.Combine(watchPath, state);
                if (!Directory.Exists(laneDir)) continue;
                foreach (var folder in Directory.GetDirectories(laneDir))
                {
                    var slug = Path.GetFileName(folder);
                    if (slug.StartsWith('_')) continue; // already neutralised / scanner-ignored
                    if (!bySlug.TryGetValue(slug, out var list))
                        bySlug[slug] = list = new List<DedupeCandidate>();
                    list.Add(new DedupeCandidate(folder, state, FolderSizeBytes(folder), FolderLastWriteUtc(folder)));
                }
            }

            var sweptHere = false;
            foreach (var (slug, candidates) in bySlug)
            {
                if (candidates.Count < 2) continue;

                var winner = candidates
                    .OrderByDescending(c => c.SizeBytes)
                    .ThenByDescending(c => c.LastWriteUtc)
                    .First();

                var neutralised = new List<string>();
                foreach (var loser in candidates.Where(c => !ReferenceEquals(c, winner)))
                {
                    var renamed = NeutralizeFolder(loser.FolderPath);
                    if (renamed != null)
                    {
                        _scanner.PublishCoreFromFolder(loser.FolderPath, entry.Path, entry.Name, loser.State);
                        neutralised.Add(renamed);
                        renamedTotal++;
                    }
                }

                if (neutralised.Count == 0) continue;
                sweptHere = true;
                groups.Add(new SlugDedupeGroup(slug, watchPath, winner.State, winner.SizeBytes, neutralised));
                _logger.LogWarning(
                    "slug-dedupe-sweep slug={Slug} watchPath={WatchPath} keptLane={KeptLane} keptBytes={KeptBytes} neutralised={Neutralised}",
                    slug, watchPath, winner.State, winner.SizeBytes, neutralised.Count);
            }

            if (sweptHere) _scanner.InvalidateCache();
        }

        return new SlugDedupeReport(groups.Count, renamedTotal, groups);
    }

    private sealed record DedupeCandidate(string FolderPath, string State, long SizeBytes, DateTime LastWriteUtc);

    private static long FolderSizeBytes(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
        }
        catch { return 0L; }
    }

    private static DateTime FolderLastWriteUtc(string folder)
    {
        try { return Directory.GetLastWriteTimeUtc(folder); }
        catch { return DateTime.MinValue; }
    }

    /// <summary>
    /// Rename <paramref name="folderPath"/> in place with a leading underscore
    /// so the scanner ignores it. Resolves an underscore-name collision with a
    /// numeric suffix. Returns the new folder name, or null on failure.
    /// </summary>
    private string? NeutralizeFolder(string folderPath)
    {
        var parent = Path.GetDirectoryName(folderPath);
        var name = Path.GetFileName(folderPath);
        if (string.IsNullOrEmpty(parent)) return null;

        var target = Path.Combine(parent, "_" + name);
        for (var n = 2; Directory.Exists(target); n++)
            target = Path.Combine(parent, $"_{name}-{n}");

        try
        {
            var moveFailure = MoveDirectoryWithRetry(
                folderPath,
                target,
                operation: "slug-dedupe-neutralize",
                subject: name,
                targetState: Path.GetFileName(parent));
            if (moveFailure != null) return null;
            return Path.GetFileName(target);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "slug-dedupe-sweep failed to neutralise {Folder}", folderPath);
            return null;
        }
    }

    private MoveJobOutcome? MoveDirectoryWithRetry(
        string source,
        string target,
        string operation,
        string subject,
        string targetState)
    {
        Exception? last = null;

        for (var attempt = 1; attempt <= DirectoryMoveMaxAttempts; attempt++)
        {
            try
            {
                Directory.Move(source, target);
                if (attempt > 1)
                {
                    _logger.LogInformation(
                        "task-folder-move-recovered operation={Operation} subject={Subject} targetState={TargetState} attempts={Attempts}",
                        operation, subject, targetState, attempt);
                }
                return null;
            }
            catch (Exception ex) when (IsRetriableDirectoryMoveException(ex) && attempt < DirectoryMoveMaxAttempts)
            {
                last = ex;
                var delayMs = DirectoryMoveBackoffMs[Math.Min(attempt - 1, DirectoryMoveBackoffMs.Length - 1)];
                _logger.LogWarning(
                    ex,
                    "task-folder-move-retry operation={Operation} subject={Subject} targetState={TargetState} attempt={Attempt}/{MaxAttempts} delayMs={DelayMs}",
                    operation, subject, targetState, attempt, DirectoryMoveMaxAttempts, delayMs);
                Thread.Sleep(delayMs);
            }
            catch (Exception ex)
            {
                if (Directory.Exists(target))
                {
                    return new MoveJobOutcome(
                        MoveJobStatus.TargetFolderExists,
                        $"A folder named '{Path.GetFileName(target)}' already exists in {targetState}.");
                }
                return FailureForMoveException(ex, operation, subject, targetState);
            }
        }

        return FailureForMoveException(last, operation, subject, targetState);
    }

    private MoveJobOutcome FailureForMoveException(Exception? ex, string operation, string subject, string targetState)
    {
        var message = ex?.Message ?? "unknown error";
        if (ex != null && IsRetriableDirectoryMoveException(ex))
        {
            _logger.LogWarning(
                ex,
                "task-folder-move-locked operation={Operation} subject={Subject} targetState={TargetState} attempts={Attempts}",
                operation, subject, targetState, DirectoryMoveMaxAttempts);
            return new MoveJobOutcome(
                MoveJobStatus.DirectoryLocked,
                $"Task folder is locked by another process after {DirectoryMoveMaxAttempts} move attempts. " +
                $"Close the active CLI/log handle and retry. Last error: {message}");
        }

        return new MoveJobOutcome(MoveJobStatus.Failure, message);
    }

    private static bool IsRetriableDirectoryMoveException(Exception ex)
        => ex is IOException or UnauthorizedAccessException;
}

/// <summary>
/// Summary of a <see cref="TaskStateMachine.DedupeSlugFolders"/> run.
/// <paramref name="SlugsDeduped"/> is the number of slugs that had more than
/// one live folder; <paramref name="FoldersNeutralised"/> is the total number
/// of stale shells renamed with a leading underscore across all of them.
/// </summary>
public sealed record SlugDedupeReport(
    int SlugsDeduped,
    int FoldersNeutralised,
    IReadOnlyList<SlugDedupeGroup> Groups);

/// <summary>Per-slug detail for a dedup sweep: which copy was kept and which
/// shells were neutralised.</summary>
public sealed record SlugDedupeGroup(
    string Slug,
    string WatchPath,
    string KeptLane,
    long KeptSizeBytes,
    IReadOnlyList<string> Neutralised);

public sealed record OrphanFolderDeleteResult(
    OrphanFolderDeleteStatus Status,
    string? Message = null);

public enum OrphanFolderDeleteStatus
{
    Success,
    InvalidRequest,
    NonTerminalLane,
    NotFound,
    HasJobJson,
    Failure
}

public sealed record DeleteJobOutcome(DeleteJobStatus Status, string? Code = null, string? Message = null);

public enum DeleteJobStatus
{
    Success,
    NotFound,
    Conflict,
    Failure
}
