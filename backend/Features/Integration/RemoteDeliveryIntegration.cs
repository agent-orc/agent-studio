using AgentStudio.Shared;
using AgentStudio.Runner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>
/// The Human Review park reason for a Remote integration result. A failed
/// integration uses its typed cause to name the blocked step and next action.
/// A spent recovery budget is described in the same terms. Required concept
/// post-steps name their own failure and take precedence over the merge result.
/// </summary>
public static class RemoteDeliveryParkReason
{
    public const string Prefix = "Delivery integration is blocked: ";

    /// <summary>Null for a successful or deliberately deferred integration whose post-steps completed.</summary>
    public static string? For(MergeIntoIntegrationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Outcome == MergeIntoIntegrationOutcome.RuntimeCatalogTimedOut)
            return $"[{RuntimeAssetPublicationPolicy.CatalogTimedOut}] {result.Error}";
        if (!string.IsNullOrWhiteSpace(result.PostStepParkReason))
            return result.PostStepParkReason;
        if (!string.IsNullOrWhiteSpace(result.AutomaticRecoveryDetail))
            return $"Delivery integration stopped after automatic recovery: {result.AutomaticRecoveryDetail.Trim().TrimEnd('.')}. Review the integration evidence and retry or send the task for correction.";
        if (result.FailureCode == AcceptedIntegrationFailureCodes.GitCommandTimeout && result.Error is { } timeout)
            return ForGitCommandTimeout(timeout);
        if (result.FailureCode == AcceptedIntegrationFailureCodes.RebaseAttributionFailed
            && ReplayableRebaseAttribution(result.Error) is { } attribution)
            return attribution;
        if (result.FailureCode == AcceptedIntegrationFailureCodes.ReviewedAttributionPending)
            return Prefix + result.Error;
        if (AcceptedIntegrationFailureCodes.For(result) == AcceptedIntegrationFailureCodes.ProjectDefinitionIncompatible)
            return result.Error ?? Contract.ProjectDefinitionIssueText.CompatibilityRecovery;
        if (result.FailureCode == AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit)
            return $"[{AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit}] {result.Error}";
        return AcceptedIntegrationFailureCodes.For(result) is { } code ? ForCode(code) : null;
    }

    internal static string ReviewLane(string? integrationOutcome, string defaultLane)
        => integrationOutcome == nameof(MergeIntoIntegrationOutcome.RuntimeCatalogTimedOut)
            ? MonolithTransitionAdapter.IntegrationResult(RuntimeAssetPublicationPolicy.CatalogTimedOut, 0).TaskState!
            : defaultLane;

    internal static string ForGitCommandTimeout(string reason)
        => ForReplay(AcceptedIntegrationFailureCodes.GitCommandTimeout, reason);

    /// <summary>
    /// AGT-4802: the park reason of a rolled-back attribution write names its
    /// code and logged cause and offers Retry integration. Null when the
    /// rollback failed: that card needs manual repair, not a replay.
    /// </summary>
    internal static string? ReplayableRebaseAttribution(string? reason)
        => string.IsNullOrWhiteSpace(reason)
           || reason.Contains(AcceptedIntegrationFailureCodes.RebaseAttributionManualRepair, StringComparison.OrdinalIgnoreCase)
            ? null
            : ForReplay(AcceptedIntegrationFailureCodes.RebaseAttributionFailed, reason);

    private static string ForReplay(string code, string reason)
        => $"[{code}] {reason.Trim().TrimEnd('.')}. Use Retry integration to replay the reviewed delivery.";

    public static string ForCode(string failureCode)
    {
        var step = failureCode switch
        {
            AcceptedIntegrationFailureCodes.SourceNeedsRebase => "the source branch needs a rebase",
            AcceptedIntegrationFailureCodes.MergeConflict => "the merge has conflicts",
            AcceptedIntegrationFailureCodes.BranchSyncFailed => "the integration branch could not sync with origin",
            AcceptedIntegrationFailureCodes.IntegrationPushBlocked => "the integration branch could not be pushed",
            AcceptedIntegrationFailureCodes.BuildGateFailed or AcceptedIntegrationFailureCodes.DeliveryGateFailed => "the build and test gate failed",
            AcceptedIntegrationFailureCodes.VerifyDefinitionMissing => "the build and test commands are missing",
            _ => failureCode.Replace('-', ' '),
        };
        return Prefix + step + ". Review the integration evidence and retry or send the task for correction.";
    }

    public const string CompletedReviewPark =
        "Remote Review passed and delivery integration completed. Human Review is waiting for a decision; review the task and accept or requeue it.";

    public const string ReviewDecisionPark =
        "Remote Review finished with a finding. Human Review is waiting for a decision; inspect the review evidence and accept or requeue the task.";

    /// <summary>
    /// The park reason for a review verdict that reached Human Review without an
    /// integration failure. A review that found the integration branch red
    /// names the branch and the decision instead of the generic finding text
    /// (AGT-3812).
    /// </summary>
    public static string ForReview(bool passed, Contract.ReviewReportRequest? report)
        => (report is null ? null : AgentStudio.Review.IntegrationBranchRedFinding.ParkReason(
               AgentStudio.Review.IntegrationBranchRedFinding.FromReport(report)))
           ?? (passed ? CompletedReviewPark : ReviewDecisionPark);

    public static string? NormalizeStoredDetail(string? detail)
        => detail?.StartsWith("automatic recovery budget used:", StringComparison.OrdinalIgnoreCase) == true
            ? $"Delivery integration stopped after {detail.Trim().TrimEnd('.')}. Review the integration evidence and retry or send the task for correction."
            : detail;
}

/// <param name="ReviewAttemptId">
/// The settled ReviewAttempt that earned this integration; null for a batch
/// member. The lane rule (<see cref="DeliveryLaneRule"/>) holds for both.
/// </param>
/// <param name="ReviewedResultSha">
/// The exact Result-SHA that review passed (AGT-3091). The merge runner refuses
/// a delivery that resolves to any other SHA; null keeps the unpinned merge.
/// </param>
public sealed record RemoteDeliveryIntegrationRequest(
    string Project,
    string JobId,
    string JobFolderPath,
    string? WatchPath,
    string IntegrationBranch,
    string IntegrationStrategy,
    string PipelineType,
    DateTimeOffset DeliveredAtUtc,
    string? ReviewAttemptId = null,
    string? ReviewedResultSha = null,
    bool MonolithOwnedResume = false,
    string? CatalogRetrySourceLane = null);

/// <summary>
/// Serializes immediately eligible fenced deliveries per project in delivery
/// order, then delegates every mutation to <see cref="MergeIntoDevelopRunner"/>.
/// The caller awaits the result before moving the card to Human Review. This
/// is the merge every live Remote delivery takes, so it is also the
/// after-integration trigger of <see cref="BranchReclaimTriggerService"/>.
/// </summary>
public sealed class RemoteDeliveryIntegrationCoordinator
{
    private static readonly TimeSpan CompletedReplayRetention = TimeSpan.FromMinutes(15);
    private readonly object _gate = new();
    private readonly Dictionary<string, ProjectQueue> _projectQueues =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeliveryReplay> _deliveryReplays =
        new(StringComparer.Ordinal);
    private readonly Func<RemoteDeliveryIntegrationRequest, Task<MergeIntoIntegrationResult>> _integrate;
    private readonly Func<RemoteDeliveryIntegrationRequest, bool, Task<MergeIntoIntegrationResult?>>? _checkCatalogWait;
    private readonly Func<RemoteDeliveryIntegrationRequest, MergeIntoIntegrationResult, Task<IntegrationAgentRoundStartResult>> _startAgentRound;
    private readonly Action<RemoteDeliveryIntegrationRequest, string, string, string> _recordFailure;
    private readonly ILogger<RemoteDeliveryIntegrationCoordinator> _logger;
    private readonly Func<RemoteDeliveryIntegrationRequest, bool> _isCurrentReview;
    private readonly Func<RemoteDeliveryIntegrationRequest, bool> _isAdmissibleDelivery;
    private readonly DeliveryLaneRule? _laneRule;
    private readonly Action<RemoteDeliveryIntegrationRequest> _reclaimAfterIntegration;
    private readonly Func<IReadOnlyList<RemoteDeliveryIntegrationRequest>, Task>? _planTrain;
    private readonly Func<RemoteDeliveryIntegrationRequest, StackedIntegrationCandidate?, IntegrationLookAhead?, Task<MergeIntoIntegrationResult>>? _integrateWithLookAhead;
    private readonly DeliveryIntegrationQueueBoard _board;
    private long _sequence;
    private readonly IntegrationConflictRecovery? _conflictRecovery;
    private readonly Func<TaskInfo, (RemoteDeliveryIntegrationRequest Request, RemoteDeliverySettlementRecord Settlement)?>? _pendingIntegration;
    private readonly Func<RemoteDeliveryIntegrationRequest, IntegrationRedDevelopFacts> _redDevelop;
    private readonly Func<RemoteDeliveryIntegrationRequest, string?> _quarantineHold;
    private readonly Func<RemoteDeliveryIntegrationRequest, string, QueuedDeliveryPrecheck>? _precheck;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _precheckGates =
        new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource? _startupHold;
    private DateTimeOffset _startupHoldUntil;

    /// <summary>Lane row of one read-only conflict check of a queued delivery against a published tip (AGT-4657).</summary>
    public const string ConflictPrecheckEvent = "conflict-precheck";

    /// <summary>Error prefix of a review-driven delivery refused at dequeue because its card was reissued (AGT-3091).</summary>
    public const string ReviewedDeliverySupersededError = "reviewed-delivery-superseded";

    public RemoteDeliveryIntegrationCoordinator(
        MergeIntoDevelopRunner runner,
        TaskScannerService scanner,
        TaskProvenanceService provenance,
        PipelineExecutionLog pipelineLog,
        TimelineLog timeline,
        IntegrationAgentRoundService agentRounds,
        ILogger<RemoteDeliveryIntegrationCoordinator> logger,
        AttemptAuthorityService authority,
        GitService? git = null,
        BranchReclaimTriggerService? branchReclaim = null,
        IConfiguration? configuration = null,
        ConceptDeliveryPostSteps? conceptDelivery = null,
        DeliveryIntegrationQueueBoard? queueBoard = null,
        PostMergeRunStore? postMergeRuns = null,
        ProjectRegistry? projects = null,
        AgentStudio.Projects.ProjectSettingsService? settings = null,
        BatchGateStore? batches = null,
        TaskStateMachine? taskStates = null)
        : this(
            request => IntegrateWithRunnerAsync(request, runner, scanner, provenance, timeline,
                authority, configuration, conceptDelivery, null, null),
            logger,
            (request, failureCode, summary, detail) => RecordPreReviewFailure(
                request,
                failureCode,
                summary,
                detail,
                pipelineLog,
                timeline),
            agentRounds.TryStartAsync,
            request => request.ReviewAttemptId is null
                || authority.GetReview(request.ReviewAttemptId) is { } review
                   && authority.GetTaskProjection(review.TaskKey).CurrentReviewAttempt?.AttemptId
                       == request.ReviewAttemptId,
            request => OwnsRequest(request, configuration)
                && IsReviewedDeliveryAdmissible(request, scanner, authority),
            request => ReclaimBranchesAfterIntegration(request, scanner, git, branchReclaim),
            configuration: null,
            planTrain: queue => PlanTrainAsync(runner, queue),
            queueBoard: queueBoard,
            conflictRecovery: git is null ? null : new IntegrationConflictRecovery(git, scanner, timeline),
            redDevelop: request => runner.ReadQueuePriorityFacts(request.Project) ?? ReadRedDevelop(request, postMergeRuns, projects),
            quarantineHold: runner.QueuedQuarantineHoldReason,
            precheck: git is null ? null : (request, tip) => PrecheckDelivery(git, request, tip),
            integrateWithLookAhead: (request, candidate, lookAhead) => IntegrateWithRunnerAsync(request, runner, scanner,
                provenance, timeline, authority, configuration, conceptDelivery, candidate, lookAhead),
            pendingIntegration: settings is null || batches is null ? null : card =>
                AutoReviewStrandingWatchdog.PendingIntegration(card, authority, batches, settings,
                    configuration is not null && MonolithTransitionSwitch.OwnsAutoReview(configuration)),
            checkCatalogWait: runner.CheckRuntimeCatalogWaitAsync,
            laneRule: new DeliveryLaneRule(scanner, timeline, taskStates))
    {
        runner.Published += SchedulePrecheck;
    }

    /// <summary>
    /// AGT-4657: the read-only lane check of one queued delivery, inside the
    /// same conflict-evidence scope the lane merge opens for its card.
    /// </summary>
    private static QueuedDeliveryPrecheck PrecheckDelivery(GitService git, RemoteDeliveryIntegrationRequest request, string tip)
    {
        var deliverySha = IntegrationConflictRecovery.DeliverySha(request);
        var subject = ReviewSubjectStore.Read(request.JobFolderPath);
        var review = ReviewVerificationStore.Read(request.JobFolderPath);
        using var capture = IntegrationConflictCapture.Begin(request.Project, subject?.TaskKey ?? request.JobId,
            request.IntegrationBranch, deliverySha, subject?.BaseSha,
            reviewedAt: review is { Outcome: "Pass" } && review.VerifiedAtUtc != default
                && string.Equals(review.ResultSha, deliverySha, StringComparison.OrdinalIgnoreCase)
                ? review.VerifiedAtUtc : null);
        return git.PrecheckQueuedDelivery(
            git.ResolveRepoRootForWatchPath(request.WatchPath) ?? request.WatchPath ?? string.Empty,
            request.IntegrationBranch, tip, deliverySha);
    }

    /// <summary>
    /// AGT-4656: the red-develop facts of the delivery's project, from the post-merge record that
    /// registers each incident's repair card. Without a record nothing is a red-develop repair.
    /// </summary>
    private static IntegrationRedDevelopFacts ReadRedDevelop(RemoteDeliveryIntegrationRequest request,
        PostMergeRunStore? postMergeRuns, ProjectRegistry? projects)
    {
        if (postMergeRuns is null || projects is null) return IntegrationRedDevelopFacts.None;
        var project = projects.FindByStorageLocation(request.WatchPath) ?? projects.FindByIdOrDisplayName(request.Project);
        return project is null ? IntegrationRedDevelopFacts.None : RedDevelopFacts(postMergeRuns.Read(project.Id));
    }

    internal static IntegrationRedDevelopFacts RedDevelopFacts(Contract.PostMergeProjectState state, DateTimeOffset? now = null)
        => new(state.DevelopState, !string.IsNullOrWhiteSpace(state.LineStop),
            (state.Incidents ?? []).Select(incident => new RedDevelopRepairRegistration(
                incident.RepairCardId, incident.Fingerprint, incident.ResolvedAtUtc is not null)).ToArray())
        { ActiveQuarantines = MonolithTransitionAdapter.ActiveQuarantineHolds(state.Quarantines, now ?? DateTimeOffset.UtcNow) };

    /// <summary>
    /// AGT-4020: hands the head and every delivery waiting behind it on the
    /// same integration branch to the runner's post-merge train, which compiles
    /// their combined tree once in strategy fast and does nothing otherwise.
    /// </summary>
    private static Task PlanTrainAsync(MergeIntoDevelopRunner runner, IReadOnlyList<RemoteDeliveryIntegrationRequest> queue)
        => runner.PlanPostMergeTrainAsync(
            queue[0].Project,
            queue[0].WatchPath,
            queue[0].IntegrationBranch,
            queue.Select(request => new PostMergeTrainRequest(
                request.JobId, request.JobFolderPath, request.ReviewedResultSha)).ToArray(),
            CancellationToken.None);

    private static Task<MergeIntoIntegrationResult> IntegrateWithRunnerAsync(
        RemoteDeliveryIntegrationRequest request, MergeIntoDevelopRunner runner, TaskScannerService scanner,
        TaskProvenanceService provenance, TimelineLog timeline, AttemptAuthorityService authority,
        IConfiguration? configuration, ConceptDeliveryPostSteps? conceptDelivery, StackedIntegrationCandidate? candidate, IntegrationLookAhead? lookAhead)
        => IntegrateDeliveryAsync(request, conceptDelivery,
            () => IntegrateAndRecordAsync(request, runner, scanner, provenance, timeline,
                apply => OwnsRequest(request, configuration)
                    && (request.ReviewAttemptId is { } reviewAttemptId
                        ? authority.TryApplyForCurrentReviewedDelivery(reviewAttemptId, apply)
                        : Applied(apply)),
                candidate, lookAhead));

    // A batch member has no review to fence on. The runner's lane check inside
    // the fence is what can still refuse it.
    private static bool Applied(Action apply)
    {
        apply();
        return true;
    }

    /// <summary>
    /// A concept card takes the same task-branch merge, bracketed by its
    /// Dossier placement check and concept post-steps
    /// (<see cref="ConceptDeliveryPostSteps"/>). Every other card merges as is.
    /// </summary>
    private static Task<MergeIntoIntegrationResult> IntegrateDeliveryAsync(
        RemoteDeliveryIntegrationRequest request,
        ConceptDeliveryPostSteps? conceptDelivery,
        Func<Task<MergeIntoIntegrationResult>> merge)
        => conceptDelivery?.ConceptCard(request) is { } card
            ? conceptDelivery.IntegrateAsync(card, request, merge)
            : merge();

    internal static bool OwnsRequest(RemoteDeliveryIntegrationRequest request, IConfiguration? configuration)
        => !request.MonolithOwnedResume || configuration is null
            || MonolithTransitionSwitch.OwnsAutoReview(configuration);

    /// <summary>
    /// A delivery is still owed only while its card sits in
    /// <c>4-auto-review</c>, or in the source lane of a catalog retry. That
    /// holds for a batch member too: until AGT-5487 a request without a review
    /// passed unread, and the second card of a train was merged four minutes
    /// after an operator had escalated it. A review-driven delivery also needs
    /// its reviewed RunAttempt to be the task's current settled one. A concern
    /// or finding reissue changes neither the
    /// review generation nor the queued request, so the review check alone let
    /// AGT-2951's superseded delivery hold the gate for 11.6 minutes.
    /// </summary>
    internal static bool IsReviewedDeliveryAdmissible(
        RemoteDeliveryIntegrationRequest request,
        TaskScannerService scanner,
        AttemptAuthorityService authority)
        => scanner.FindJob(request.JobId, request.WatchPath) is { } card
           && MonolithTransitionAdapter.QueuedDeliveryLane(new QueuedDeliveryLaneFacts(
               card.State, request.CatalogRetrySourceLane,
               ReviewedDeliveryCurrent: request.ReviewAttemptId is not { } reviewAttemptId
                   || authority.IsReviewedDeliveryCurrent(reviewAttemptId),
               LeftByPersonOrOperator: false)) == QueuedDeliveryLaneAction.Integrate;

    internal RemoteDeliveryIntegrationCoordinator(
        Func<RemoteDeliveryIntegrationRequest, Task<MergeIntoIntegrationResult>> integrate,
        ILogger<RemoteDeliveryIntegrationCoordinator> logger,
        Action<RemoteDeliveryIntegrationRequest, string, string, string>? recordFailure = null,
        Func<RemoteDeliveryIntegrationRequest, MergeIntoIntegrationResult, Task<IntegrationAgentRoundStartResult>>? startAgentRound = null,
        Func<RemoteDeliveryIntegrationRequest, bool>? isCurrentReview = null,
        Func<RemoteDeliveryIntegrationRequest, bool>? isAdmissibleDelivery = null,
        Action<RemoteDeliveryIntegrationRequest>? reclaimAfterIntegration = null,
        IConfiguration? configuration = null,
        Func<IReadOnlyList<RemoteDeliveryIntegrationRequest>, Task>? planTrain = null,
        DeliveryIntegrationQueueBoard? queueBoard = null,
        IntegrationConflictRecovery? conflictRecovery = null,
        Func<RemoteDeliveryIntegrationRequest, IntegrationRedDevelopFacts>? redDevelop = null,
        Func<RemoteDeliveryIntegrationRequest, string, QueuedDeliveryPrecheck>? precheck = null,
        Func<RemoteDeliveryIntegrationRequest, StackedIntegrationCandidate?, IntegrationLookAhead?, Task<MergeIntoIntegrationResult>>? integrateWithLookAhead = null,
        Func<TaskInfo, (RemoteDeliveryIntegrationRequest Request, RemoteDeliverySettlementRecord Settlement)?>? pendingIntegration = null,
        Func<RemoteDeliveryIntegrationRequest, bool, Task<MergeIntoIntegrationResult?>>? checkCatalogWait = null,
        Func<RemoteDeliveryIntegrationRequest, string?>? quarantineHold = null,
        DeliveryLaneRule? laneRule = null)
    {
        _laneRule = laneRule;
        _integrateWithLookAhead = integrateWithLookAhead;
        _conflictRecovery = conflictRecovery;
        _pendingIntegration = pendingIntegration;
        _redDevelop = redDevelop ?? (_ => IntegrationRedDevelopFacts.None);
        _quarantineHold = quarantineHold ?? (_ => null);
        _precheck = precheck;
        _planTrain = planTrain;
        _board = queueBoard ?? new DeliveryIntegrationQueueBoard();
        _integrate = integrate;
        _checkCatalogWait = checkCatalogWait;
        _startAgentRound = startAgentRound ?? ((_, _) => Task.FromResult(
            new IntegrationAgentRoundStartResult(false, "No automatic agent-round boundary was configured.")));
        _recordFailure = recordFailure ?? ((_, _, _, _) => { });
        _isCurrentReview = isCurrentReview ?? (_ => true);
        _isAdmissibleDelivery = request => OwnsRequest(request, configuration)
            && (isAdmissibleDelivery?.Invoke(request) ?? true);
        _reclaimAfterIntegration = reclaimAfterIntegration ?? (_ => { });
        _logger = logger;
    }

    /// <summary>
    /// Persists a Remote delivery gate rejection before the card enters Human
    /// Review. The card therefore projects a typed failure instead of a silent
    /// integration-pending state, and acceptance has no reason to retry it.
    /// </summary>
    /// <remarks>
    /// AGT-3428: a refusal for a missing verify definition is no gate failure;
    /// it keeps its own code so the gate failure router never classifies it.
    /// </remarks>
    public void RecordGateFailure(
        RemoteDeliveryIntegrationRequest request,
        string detail)
        => _recordFailure(
            request,
            VerifyDefinitionPolicy.DescribesMissingDefinition(detail)
                ? AcceptedIntegrationFailureCodes.VerifyDefinitionMissing
                : AcceptedIntegrationFailureCodes.DeliveryGateFailed,
            VerifyDefinitionPolicy.DescribesMissingDefinition(detail)
                ? "The repository defines no verify commands, so the delivery was not integrated."
                : "Remote delivery gate failed before integration.",
            detail);

    /// <param name="request">The delivery to integrate.</param>
    /// <param name="discardCompletedReplay">
    /// True when the caller knows the last completed result for this delivery
    /// is stale - an operator moved the card out of its integration park
    /// (AGT-2995). An in-flight integration is still coalesced; only a finished
    /// one is no longer handed back.
    /// </param>
    /// <param name="discardReplayCompletedBefore">
    /// A durable reopen can discard the older result while preserving any
    /// result produced by the retry itself.
    /// </param>
    public Task<MergeIntoIntegrationResult> EnqueueAsync(
        RemoteDeliveryIntegrationRequest request,
        bool discardCompletedReplay = false,
        DateTimeOffset? discardReplayCompletedBefore = null)
        => Enqueue(request, discardCompletedReplay, joinInFlight: true, discardReplayCompletedBefore)!;

    /// <summary>
    /// Like <see cref="EnqueueAsync"/>, but never joins an integration of the
    /// same card that another caller is already driving (AGT-3091). Returns
    /// false and no task in that case. A recovery sweep that coalesced onto the
    /// report request's integration waited out that whole gate, and every card
    /// behind it was then judged on a lane snapshot that old.
    /// </summary>
    public bool TryEnqueueUnlessInFlight(
        RemoteDeliveryIntegrationRequest request,
        bool discardCompletedReplay,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Task<MergeIntoIntegrationResult>? result,
        DateTimeOffset? discardReplayCompletedBefore = null)
    {
        result = Enqueue(request, discardCompletedReplay, joinInFlight: false, discardReplayCompletedBefore);
        return result is not null;
    }

    /// <summary>
    /// AGT-4693: the pending queue lives only in memory, so a restart loses
    /// every delivery that waited for the lane. Until
    /// <see cref="ReleaseStartupRecovery"/> (or <paramref name="maxHold"/>),
    /// no project queue picks its first delivery. Recovery paths that rebuild
    /// the queue at boot (the stranding watchdog from the durable settlement
    /// records, the engine's applying decisions) can then enqueue in any
    /// order, and the lane still starts with the oldest delivery.
    /// </summary>
    public void HoldForStartupRecovery(TimeSpan maxHold)
    {
        lock (_gate)
        {
            if (_startupHold is not null) return;
            _startupHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _startupHoldUntil = DateTimeOffset.UtcNow + maxHold;
        }
    }

    /// <summary>Ends the hold of <see cref="HoldForStartupRecovery"/>; idempotent.</summary>
    public void ReleaseStartupRecovery()
    {
        TaskCompletionSource? hold;
        lock (_gate)
        {
            hold = _startupHold;
            _startupHold = null;
        }
        hold?.TrySetResult();
    }

    /// <summary>
    /// AGT-4693: true while a delivery of this card waits in the lane or is
    /// being integrated. That queued request owns the card in Auto Review.
    /// </summary>
    public bool HoldsDelivery(string project, string jobId)
    {
        lock (_gate)
            return _deliveryReplays.Values.Any(replay => replay.CompletedAtUtc is null
                && string.Equals(replay.Request.Project, project, StringComparison.OrdinalIgnoreCase)
                && string.Equals(replay.Request.JobId, jobId, StringComparison.Ordinal));
    }

    private async Task WaitForStartupRecoveryAsync(string project)
    {
        Task hold;
        TimeSpan remaining;
        lock (_gate)
        {
            if (_startupHold is null) return;
            hold = _startupHold.Task;
            remaining = _startupHoldUntil - DateTimeOffset.UtcNow;
        }
        try
        {
            if (remaining > TimeSpan.Zero)
            {
                await hold.WaitAsync(remaining).ConfigureAwait(false);
                return;
            }
        }
        catch (TimeoutException ex)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "RemoteDeliveryIntegrationCoordinator: the startup hold expired.");
        }
        _logger.LogWarning(
            "remote-delivery-integration startup hold expired project={Project}; the lane starts without a completed queue rebuild",
            project);
        ReleaseStartupRecovery();
    }

    private Task<MergeIntoIntegrationResult>? Enqueue(
        RemoteDeliveryIntegrationRequest request,
        bool discardCompletedReplay,
        bool joinInFlight,
        DateTimeOffset? discardReplayCompletedBefore)
    {
        ArgumentNullException.ThrowIfNull(request);
        var deliveryKey = DeliveryKey(request);
        DeliveryReplay? conflictReplay = null;
        if (!discardCompletedReplay && discardReplayCompletedBefore is null && _conflictRecovery is not null)
        {
            lock (_gate)
            {
                if (_deliveryReplays.TryGetValue(deliveryKey, out var cached)
                    && cached.CompletedAtUtc is not null && cached.Completion.Task.IsCompletedSuccessfully
                    && cached.Completion.Task.Result.Outcome is (MergeIntoIntegrationOutcome.Conflict or MergeIntoIntegrationOutcome.AgentRoundRequired))
                    conflictReplay = cached;
            }
        }
        // Git can wait on a repository. Never hold the shared queue lock while
        // collecting retry facts, and only retire the replay we inspected.
        var changedConflict = conflictReplay is not null && _conflictRecovery!.Replay(request) is null;
        ProjectQueue projectQueue;
        var startDrain = false;
        TaskCompletionSource<MergeIntoIntegrationResult> completion;
        long sequence;
        lock (_gate)
        {
            PruneCompletedReplays(DateTimeOffset.UtcNow);
            if (_deliveryReplays.TryGetValue(deliveryKey, out var finished)
                && finished.CompletedAtUtc is { } completedAt
                && (discardCompletedReplay || completedAt < discardReplayCompletedBefore
                    || discardReplayCompletedBefore is null && changedConflict && ReferenceEquals(finished, conflictReplay)))
            {
                _deliveryReplays.Remove(deliveryKey);
            }
            if (!joinInFlight
                && _deliveryReplays.Values.Any(inFlight => inFlight.CompletedAtUtc is null
                                                           && IsSameCard(inFlight.Request, request)))
            {
                return null;
            }
            if (_deliveryReplays.TryGetValue(deliveryKey, out var replay))
            {
                if (request.CatalogRetrySourceLane is not null
                    && _projectQueues.TryGetValue(request.Project, out var existingQueue))
                {
                    var index = existingQueue.Pending.FindIndex(item => item.DeliveryKey == deliveryKey);
                    if (index >= 0)
                    {
                        existingQueue.Pending[index] = existingQueue.Pending[index] with { NotBeforeUtc = DateTimeOffset.MinValue };
                        existingQueue.Revision++;
                        existingQueue.WakeDrain();
                    }
                }
                _logger.LogInformation(
                    "remote-delivery-integration replay coalesced project={Project} job={JobId} sequence={Sequence}",
                    request.Project,
                    request.JobId,
                    replay.Sequence);
                return replay.Completion.Task;
            }

            completion = new TaskCompletionSource<MergeIntoIntegrationResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            sequence = NextSequence();
            _deliveryReplays[deliveryKey] = new DeliveryReplay(
                sequence,
                completion,
                CompletedAtUtc: null,
                request);
            if (!_projectQueues.TryGetValue(request.Project, out projectQueue!))
            {
                projectQueue = new ProjectQueue();
                _projectQueues[request.Project] = projectQueue;
            }
            projectQueue.Pending.Add(new QueuedDelivery(
                request,
                deliveryKey,
                sequence,
                completion));
            projectQueue.Revision++;
            projectQueue.WakeDrain();
            if (!projectQueue.Running)
            {
                projectQueue.Running = true;
                startDrain = true;
            }
        }
        try
        {
            var reenter = (discardCompletedReplay || discardReplayCompletedBefore is not null)
                && IntegrationLaneEvents.Read(request.JobFolderPath)
                    .Any(e => e.Kind == "ejected" && e.Outcome is ("AgentRoundRequired" or "Conflict"));
            var reviewTiming = ReviewVerificationStore.Read(request.JobFolderPath);
            IntegrationLaneEvents.Append(request.JobFolderPath, request.Project, request.JobId,
                reenter ? "agent-round-re-entry" : "enqueued",
                sequence: sequence, deliveredAtUtc: request.DeliveredAtUtc,
                reviewPassedAtUtc: reviewTiming is { Outcome: "Pass" } && reviewTiming.VerifiedAtUtc != default
                    && reviewTiming.AttemptId == request.ReviewAttemptId
                    && string.Equals(reviewTiming.ResultSha, request.ReviewedResultSha, StringComparison.OrdinalIgnoreCase)
                    ? reviewTiming.VerifiedAtUtc : null);
            PublishBoard(request.Project, projectQueue);
        }
        finally
        {
            if (startDrain)
            {
                // Later deliveries cannot inherit the first card's application context.
                using (ExecutionContext.SuppressFlow())
                    _ = Task.Run(() => DrainProjectAsync(request.Project, projectQueue));
            }
        }
        return completion.Task;
    }

    private async Task DrainProjectAsync(string project, ProjectQueue projectQueue)
    {
        await WaitForStartupRecoveryAsync(project).ConfigureAwait(false);
        IntegrationLookAhead? incoming = null;
        var loggedHolds = new Dictionary<ConflictHoldKey, DateTimeOffset>();
        while (true)
        {
            QueuedDelivery? delivery;
            TimeSpan wait = TimeSpan.Zero;
            QueuedDelivery[] candidates;
            RemoteDeliveryIntegrationRequest[] active;
            Task queueChanged;
            long revision;
            lock (_gate)
            {
                if (projectQueue.Pending.Count == 0)
                {
                    projectQueue.Running = false;
                    projectQueue.Current = null;
                    _board.Clear(project);
                    LogHoldChanges(project, loggedHolds, []);
                    if (_projectQueues.TryGetValue(project, out var current)
                        && ReferenceEquals(current, projectQueue))
                    {
                        _projectQueues.Remove(project);
                    }
                    break;
                }

                revision = projectQueue.Revision;
                queueChanged = projectQueue.Changed.Task;
                var now = DateTimeOffset.UtcNow;
                var pending = projectQueue.Pending.OrderBy(item => item, QueuedDeliveryComparer.Instance).ToArray();
                candidates = pending.Where(item => item.NotBeforeUtc <= now).ToArray();
                active = ActiveDeliveries(project);
            }
            // File admission can invoke Git. Recheck the snapshot after that
            // work so an enqueue during the read participates in selection.
            var placements = new Dictionary<RemoteDeliveryIntegrationRequest, IntegrationQueuePlacement>(
                ReferenceEqualityComparer.Instance);
            var requests = candidates.Select(item => item.Request).ToArray();
            QueueAdmission admission;
            try
            {
                admission = ReadQueueAdmission(requests, active, Tiering(requests, placements), TryRecoverReservationOwner);
            }
            catch (Exception ex)
            {
                // No delivery has been dequeued. Keep the queue and retry its
                // admission facts rather than leaving a faulted drain as owner.
                _logger.LogWarning(ex, "remote-delivery-integration admission-retry project={Project}", project);
                await Task.Delay(HoldRetryDelay).ConfigureAwait(false);
                continue;
            }
            var eligible = admission.Eligible;
            Dictionary<ConflictHoldKey, DateTimeOffset> holdStarts;
            IReadOnlyList<LaneWaitAppend> laneWaits;
            lock (_gate)
            {
                if (revision != projectQueue.Revision) continue;
                projectQueue.Revision++;
                var now = DateTimeOffset.UtcNow;
                delivery = candidates.FirstOrDefault(item => ReferenceEquals(item.Request, eligible.FirstOrDefault()));
                if (delivery is null)
                {
                    var retryAt = projectQueue.Pending.Where(item => item.NotBeforeUtc > now)
                        .Select(item => item.NotBeforeUtc).DefaultIfEmpty(now + HoldRetryDelay).Min();
                    wait = TimeSpan.FromTicks(Math.Min((retryAt - now).Ticks, HoldRetryDelay.Ticks));
                }
                else
                {
                    projectQueue.Pending.Remove(delivery);
                    projectQueue.Current = delivery;
                    projectQueue.CurrentSinceUtc = _board.ObservationTime;
                }
                laneWaits = PublishBoardSnapshot(project, projectQueue, admission);
                holdStarts = projectQueue.HoldStarts;
            }
            AppendLaneWaits(laneWaits);
            LogHoldChanges(project, loggedHolds, holdStarts);
            loggedHolds = holdStarts;
            if (delivery is null)
            {
                if (incoming is not null)
                    await incoming.FinishAsync("The speculative delivery is no longer next in the queue.").ConfigureAwait(false);
                incoming = null;
                using var timer = new CancellationTokenSource();
                await Task.WhenAny(queueChanged, Task.Delay(wait, timer.Token)).ConfigureAwait(false);
                timer.Cancel();
                continue;
            }

            var prior = incoming;
            incoming = null;
            IntegrationLookAhead? outgoing = null;
            StackedIntegrationCandidate? candidate = null;
            var dispositionReason = "The speculative delivery was superseded or its base changed.";
            var used = false;
            try
            {
                if (!_isCurrentReview(delivery.Request))
                {
                    CompleteDelivery(delivery, MergeIntoIntegrationResult.Of(
                        MergeIntoIntegrationOutcome.Error,
                        error: MergeIntoDevelopRunner.SupersededReviewGenerationError));
                    AppendSuperseded(delivery);
                    continue;
                }
                // AGT-3091: a delivery may wait here behind a whole gate. A
                // reissue in that time moves the card and leases a new run
                // without a new review generation, so both are re-read now.
                if (!_isAdmissibleDelivery(delivery.Request))
                {
                    if (TryWithdraw(project, delivery)) continue;
                    _logger.LogInformation(
                        "remote-delivery-integration skipped project={Project} job={JobId} sequence={Sequence} reason={Reason}",
                        delivery.Request.Project,
                        delivery.Request.JobId,
                        delivery.Sequence,
                        ReviewedDeliverySupersededError);
                    CompleteDelivery(delivery, MergeIntoIntegrationResult.Of(
                        MergeIntoIntegrationOutcome.Error,
                        error: $"{ReviewedDeliverySupersededError}: the card left Auto Review or its reviewed RunAttempt is no longer current; nothing was merged."));
                    AppendSuperseded(delivery);
                    continue;
                }
                var queueWait = Math.Max(0, (long)(DateTimeOffset.UtcNow - delivery.Request.DeliveredAtUtc).TotalMilliseconds);
                _logger.LogInformation(
                    "remote-delivery-integration started project={Project} job={JobId} sequence={Sequence} deliveredAt={DeliveredAt} queueWaitMs={QueueWaitMs}",
                    delivery.Request.Project,
                    delivery.Request.JobId,
                    delivery.Sequence,
                    delivery.Request.DeliveredAtUtc, queueWait);
                var reordered = PriorityReason(delivery, candidates, eligible, placements);
                if (reordered is not null)
                    _logger.LogInformation(
                        "remote-delivery-integration prioritized project={Project} job={JobId} sequence={Sequence} reason={Reason}",
                        delivery.Request.Project,
                        delivery.Request.JobId,
                        delivery.Sequence,
                        reordered);
                IntegrationLaneEvents.Append(delivery.Request.JobFolderPath,
                    delivery.Request.Project, delivery.Request.JobId, "dequeued",
                    sequence: delivery.Sequence, reason: reordered, queueWaitMs: queueWait);
                MergeIntoIntegrationResult result;
                using (IntegrationLaneEvents.BeginDelivery(delivery.Sequence))
                {
                    var catalogWait = _checkCatalogWait is null ? null
                        : await _checkCatalogWait(delivery.Request, delivery.CatalogOperatorProbe).ConfigureAwait(false);
                    var replay = catalogWait ?? _conflictRecovery?.Replay(delivery.Request);
                    if (replay is not null)
                        result = replay;
                    else
                    {
                        if (prior is not null && ReferenceEquals(prior.Item?.Request, delivery.Request))
                        {
                            candidate = await prior.Candidate!.ConfigureAwait(false);
                            if (!_isCurrentReview(delivery.Request) || !_isAdmissibleDelivery(delivery.Request))
                            {
                                if (TryWithdraw(project, delivery)) continue;
                                CompleteDelivery(delivery, MergeIntoIntegrationResult.Failed(
                                    AcceptedIntegrationFailureCodes.StaleAttempt, ReviewedDeliverySupersededError));
                                AppendSuperseded(delivery);
                                continue;
                            }
                        }
                        if (candidate is null)
                        {
                            if (prior is not null)
                                await prior.FinishAsync(dispositionReason).ConfigureAwait(false);
                            prior = null;
                            await PlanTrainBehindAsync(project, projectQueue, delivery).ConfigureAwait(false);
                            if (_integrateWithLookAhead is not null)
                                outgoing = new(() => NextSpeculativeDelivery(project, projectQueue));
                        }
                        result = _integrateWithLookAhead is null
                            ? await _integrate(delivery.Request).ConfigureAwait(false)
                            : await _integrateWithLookAhead(delivery.Request, candidate, outgoing).ConfigureAwait(false);
                        used = candidate is { VerdictApplied: true }
                            && result.FailureCode is not (MergeIntoDevelopRunner.StackedCandidateInvalidated
                                or AcceptedIntegrationFailureCodes.StaleAttempt);
                        if (used) dispositionReason = "The preceding delivery published the exact base.";
                        if (result.FailureCode != MergeIntoDevelopRunner.StackedCandidateInvalidated)
                            result = RecordConflictReceipt(delivery.Request, result);
                    }
                }
                if (prior is not null)
                {
                    await prior.FinishAsync(dispositionReason, used).ConfigureAwait(false);
                    prior = null;
                }
                if (outgoing?.Candidate is not null && result.Outcome.IsFreshMerge()
                    && string.Equals(result.MergedSha, outgoing.Parent, StringComparison.OrdinalIgnoreCase))
                {
                    incoming = outgoing;
                    outgoing = null;
                }
                if (outgoing is not null)
                {
                    await outgoing.FinishAsync("The preceding delivery did not publish the tested base.").ConfigureAwait(false);
                    outgoing = null;
                }
                if (result.FailureCode == AcceptedIntegrationFailureCodes.CardLeftLane)
                {
                    EndLeftDelivery(project, projectQueue, delivery);
                    continue;
                }
                var rebuild = result.FailureCode == MergeIntoDevelopRunner.StackedCandidateInvalidated;
                var outcome = rebuild ? Contract.IntegrationOutcomeKinds.StaleBase
                    : result.Outcome == MergeIntoIntegrationOutcome.RuntimeCatalogWaiting
                        ? Contract.IntegrationOutcomeKinds.RuntimeCompatibilityHeld
                        : result.Outcome.ToString();
                if (MonolithTransitionAdapter.IntegrationResult(outcome, delivery.CandidateRebuilds).Action
                    == IntegrationResultAction.Requeue)
                {
                    _board.RecordOutcome(project, delivery.Request.JobId, result.Error);
                    IntegrationLaneEvents.Append(delivery.Request.JobFolderPath, project, delivery.Request.JobId,
                        "held", sequence: delivery.Sequence, outcome: result.Outcome.ToString(), reason: result.Error);
                    lock (_gate)
                    {
                        projectQueue.Pending.Add(delivery with
                        {
                            NotBeforeUtc = rebuild ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow + HoldRetryDelay,
                            CandidateRebuilds = delivery.CandidateRebuilds + (rebuild ? 1 : 0),
                            CatalogOperatorProbe = false,
                            CatalogWaitReason = result.Outcome == MergeIntoIntegrationOutcome.RuntimeCatalogWaiting
                                ? result.Error : null,
                            LastHeldOutcome = result.Outcome.ToString(),
                            LastHeldReason = result.Error,
                        });
                        projectQueue.Revision++;
                        projectQueue.Current = null;
                    }
                    PublishBoard(project, projectQueue);
                    continue;
                }
                if (rebuild)
                {
                    _recordFailure(delivery.Request, AcceptedIntegrationFailureCodes.IntegrationPushBlocked,
                        "The stacked integration candidate could not be published.", result.Error!);
                    result = result with { FailureCode = AcceptedIntegrationFailureCodes.IntegrationPushBlocked };
                }
                await ConcludeAsync(project, delivery, result).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailDelivery(project, delivery, ex);
            }
            finally
            {
                if (prior is not null) await prior.FinishAsync(dispositionReason, used).ConfigureAwait(false);
                if (outgoing is not null)
                    await outgoing.FinishAsync("The preceding delivery did not publish the tested base.").ConfigureAwait(false);
            }
        }
        if (incoming is not null)
            await incoming.FinishAsync("The speculative delivery left the queue.").ConfigureAwait(false);
    }

    private StackedIntegrationItem? NextSpeculativeDelivery(string project, ProjectQueue queue)
    {
        QueuedDelivery[] pending;
        RemoteDeliveryIntegrationRequest[] active;
        long revision;
        lock (_gate)
        {
            revision = queue.Revision;
            active = ActiveDeliveries(project);
            pending = queue.Pending.Where(item => item.CatalogWaitReason is null && item.NotBeforeUtc <= DateTimeOffset.UtcNow)
                .OrderBy(item => item, QueuedDeliveryComparer.Instance).ToArray();
        }
        var requests = pending.Select(item => item.Request).ToArray();
        var next = ReadQueueAdmission(requests, active, Tiering(requests)).Eligible.FirstOrDefault();
        if (next is null || !_isCurrentReview(next) || !_isAdmissibleDelivery(next)) return null;
        lock (_gate)
        {
            if (queue.Revision != revision) return null;
            return new(next, pending.First(item => ReferenceEquals(next, item.Request)).Sequence);
        }
    }

    /// <summary>
    /// Saves the conflict receipt of a merge result. A receipt that cannot be
    /// saved turns the result into an integration error, so no round starts
    /// without its retry guard.
    /// </summary>
    private MergeIntoIntegrationResult RecordConflictReceipt(
        RemoteDeliveryIntegrationRequest request, MergeIntoIntegrationResult result)
    {
        if (_conflictRecovery?.Record(request, result) is not { } persistenceError) return result;
        _recordFailure(request, AcceptedIntegrationFailureCodes.IntegrationError,
            "The integration conflict recovery receipt could not be saved.", persistenceError);
        return result with
        {
            Outcome = MergeIntoIntegrationOutcome.Error,
            FailureCode = AcceptedIntegrationFailureCodes.IntegrationError,
            Error = persistenceError,
        };
    }

    /// <summary>
    /// Ends a delivery that left the queue with a final result: starts the
    /// automatic conflict round it owes, records the lane row and hands the
    /// result to its caller. The lane head and the publication precheck
    /// (AGT-4657) share this path, so both produce the same receipt and round.
    /// </summary>
    private async Task ConcludeAsync(string project, QueuedDelivery delivery, MergeIntoIntegrationResult result)
    {
        // The runner's publication fence already decided a merge; its
        // result stays true. Only an unmerged delivery could still start
        // a stale repair round, so recheck card and profile ownership.
        if (result.Outcome is MergeIntoIntegrationOutcome.AgentRoundRequired or MergeIntoIntegrationOutcome.Conflict
            && (!_isCurrentReview(delivery.Request) || !_isAdmissibleDelivery(delivery.Request)))
        {
            if (TryWithdraw(project, delivery)) return;
            _logger.LogInformation(
                "remote-delivery-integration continuation project={Project} job={JobId} started=False reason={Reason}",
                delivery.Request.Project,
                delivery.Request.JobId,
                MergeIntoDevelopRunner.SupersededReviewGenerationError);
        }
        else if (result.Outcome is MergeIntoIntegrationOutcome.AgentRoundRequired or MergeIntoIntegrationOutcome.Conflict)
        {
            var continuation = await _startAgentRound(
                delivery.Request,
                result).ConfigureAwait(false);
            if (continuation.BudgetExhausted)
            {
                result = result with
                {
                    AutomaticRecoveryDetail = continuation.Reason,
                    AutomaticRecoveryBudgetUsed = continuation.BudgetUsed,
                    AutomaticRecoveryBudgetLimit = continuation.BudgetLimit,
                };
            }
            _logger.LogInformation(
                "remote-delivery-integration continuation project={Project} job={JobId} started={Started} reason={Reason}",
                delivery.Request.Project,
                delivery.Request.JobId,
                continuation.Started,
                continuation.Reason);
        }
        IntegrationLaneEvents.Append(delivery.Request.JobFolderPath,
            delivery.Request.Project, delivery.Request.JobId,
            result.Outcome.IsSuccessfulIntegration() ? "ready-to-publish" : "ejected",
            sequence: delivery.Sequence, outcome: result.Outcome.ToString(),
            reason: result.Error,
            receipt: result.Outcome.IsSuccessfulIntegration() ? result.MergedSha : null);
        _board.RecordOutcome(project, delivery.Request.JobId,
            result.Outcome.IsSuccessfulIntegration() ? null : result.Error ?? result.Outcome.ToString());
        CompleteDelivery(delivery, result);
        if (result.Outcome.IsSuccessfulIntegration()) ReclaimAfterIntegration(delivery);
    }

    private void FailDelivery(string project, QueuedDelivery delivery, Exception ex)
    {
        _logger.LogWarning(
            ex,
            "remote-delivery-integration failed project={Project} job={JobId} sequence={Sequence}",
            delivery.Request.Project,
            delivery.Request.JobId,
            delivery.Sequence);
        try
        {
            _recordFailure(delivery.Request, AcceptedIntegrationFailureCodes.IntegrationError,
                "Immediate Remote delivery integration failed.", ex.Message);
        }
        catch (Exception recordError)
        {
            _logger.LogWarning(recordError,
                "remote-delivery-integration failure-record-unavailable project={Project} job={JobId}",
                project, delivery.Request.JobId);
        }
        _board.RecordOutcome(project, delivery.Request.JobId, ex.Message);
        CompleteDelivery(delivery, MergeIntoIntegrationResult.Failed(
            AcceptedIntegrationFailureCodes.IntegrationError,
            ex.Message));
        IntegrationLaneEvents.Append(delivery.Request.JobFolderPath,
            delivery.Request.Project, delivery.Request.JobId, "ejected",
            sequence: delivery.Sequence, outcome: "error", reason: ex.Message);
    }

    /// <summary>
    /// AGT-4657: observer of <see cref="MergeIntoDevelopRunner.Published"/>.
    /// It runs on the push path, so the check starts on its own task without
    /// the publishing delivery's ambient lane sequence or conflict capture.
    /// </summary>
    internal void SchedulePrecheck(IntegrationPublication publication)
    {
        if (_precheck is null) return;
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await PrecheckQueuedDeliveriesAsync(publication).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "remote-delivery-integration conflict precheck failed project={Project} branch={Branch} tip={Tip}",
                        publication.Project, publication.IntegrationBranch, publication.Sha);
                }
            });
        }
    }

    /// <summary>
    /// AGT-4657: checks every queued delivery of the published target against
    /// the new tip with the read-only <see cref="GitService.PrecheckQueuedDelivery"/>.
    /// A delivery that now conflicts leaves the queue at once through the same
    /// path as a conflict at the lane head (<see cref="ConcludeAsync"/>): the
    /// same receipt, which keeps its original delivery time as its queue
    /// position, and the same budgeted round. A clean or undecided delivery
    /// stays where it is. One row per tip and delivery SHA makes a repeated
    /// publication of the same tip, also after a restart, check nothing again.
    /// </summary>
    internal async Task PrecheckQueuedDeliveriesAsync(IntegrationPublication publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        if (_precheck is null || !ReviewSubjectStore.IsValidResultSha(publication.Sha)) return;
        var gate = _precheckGates.GetOrAdd(publication.Project, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ProjectQueue? projectQueue;
            QueuedDelivery[] queued;
            RemoteDeliveryIntegrationRequest[] active;
            lock (_gate)
            {
                if (!_projectQueues.TryGetValue(publication.Project, out projectQueue)) return;
                queued = projectQueue.Pending.OrderBy(item => item, QueuedDeliveryComparer.Instance).ToArray();
                active = ActiveDeliveries(publication.Project);
            }
            var target = AgentStudio.Tasks.TaskIntegrationBranch.Name(publication.IntegrationBranch);
            var sameTarget = queued.Where(item => string.Equals(
                    AgentStudio.Tasks.TaskIntegrationBranch.Name(item.Request.IntegrationBranch), target,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (sameTarget.Length == 0) return;
            // One conflict owner: a delivery that waits behind an older
            // recovery reservation on its paths is that owner's to clear.
            var requests = sameTarget.Select(item => item.Request).Where(request =>
                _isCurrentReview(request) && _isAdmissibleDelivery(request) && _quarantineHold(request) is null).ToArray();
            var eligible = new HashSet<RemoteDeliveryIntegrationRequest>(
                _conflictRecovery?.Eligible(requests, active: active, recover: TryRecoverReservationOwner) ?? requests, ReferenceEqualityComparer.Instance);
            foreach (var item in sameTarget)
                await PrecheckAsync(publication, projectQueue, item, eligible.Contains(item.Request)).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task PrecheckAsync(IntegrationPublication publication, ProjectQueue projectQueue,
        QueuedDelivery item, bool eligible)
    {
        var request = item.Request;
        var deliverySha = IntegrationConflictRecovery.DeliverySha(request);
        var current = ReviewSubjectStore.IsValidResultSha(deliverySha)
            && _isCurrentReview(request) && _isAdmissibleDelivery(request);
        var facts = new QueuedConflictPrecheckFacts(
            SameTarget: true,
            ReleaseTarget: string.Equals(AgentStudio.Tasks.TaskIntegrationBranch.Name(request.IntegrationBranch),
                "main", StringComparison.OrdinalIgnoreCase),
            CurrentDelivery: current,
            CheckedAtTip: current && IntegrationLaneEvents.Read(request.JobFolderPath).Any(row =>
                row.Kind == ConflictPrecheckEvent
                && string.Equals(row.Receipt, publication.Sha, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.DeliverySha, deliverySha, StringComparison.OrdinalIgnoreCase)),
            ConflictReceiptForDelivery: current && IntegrationConflictRecovery.HoldsConflict(request, deliverySha),
            Quarantined: File.Exists(Path.Combine(request.JobFolderPath, IntegrationAgentRoundService.QuarantineFileName)),
            HeldByOlderOwner: !eligible);
        var action = MonolithTransitionAdapter.QueuedConflictPrecheck(facts);
        if (action != QueuedConflictPrecheckAction.Check)
        {
            _logger.LogDebug(
                "remote-delivery-integration conflict precheck skipped project={Project} job={JobId} tip={Tip} reason={Reason}",
                request.Project, request.JobId, publication.Sha, action);
            return;
        }

        var verdict = _precheck!(request, publication.Sha);
        IntegrationLaneEvents.Append(request.JobFolderPath, request.Project, request.JobId, ConflictPrecheckEvent,
            sequence: item.Sequence, outcome: verdict.Verdict.ToString(), reason: verdict.Detail,
            receipt: publication.Sha, deliverySha: deliverySha);
        _logger.LogInformation(
            "remote-delivery-integration conflict precheck project={Project} job={JobId} tip={Tip} delivery={Delivery} verdict={Verdict} detail={Detail}",
            request.Project, request.JobId, publication.Sha, deliverySha, verdict.Verdict, verdict.Detail);
        if (verdict is not { Verdict: QueuedDeliveryPrecheckVerdict.Conflict, Result: { } conflict }) return;

        // The drain may have taken the delivery meanwhile; then its own merge decides.
        lock (_gate)
        {
            if (!projectQueue.Pending.Remove(item)) return;
            projectQueue.Revision++;
        }
        PublishBoard(request.Project, projectQueue);
        try
        {
            await ConcludeAsync(request.Project, item, RecordConflictReceipt(request, conflict)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailDelivery(request.Project, item, ex);
        }
    }

    /// <summary>
    /// Runs after <see cref="CompleteDelivery"/>, so the caller's move to Human
    /// Review never waits on ref deletion, and still inside the per-project
    /// drain, so the reclaim never races the next merge into the same
    /// repository. Only a landed or already-contained merge reaches here; a
    /// gate failure, conflict, agent round, or superseded review never does.
    /// A reclaim failure is logged and retried by the periodic sweep; it never
    /// becomes an integration failure.
    /// </summary>
    private void ReclaimAfterIntegration(QueuedDelivery delivery)
    {
        try
        {
            _reclaimAfterIntegration(delivery.Request);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "remote-delivery-integration branch reclaim failed project={Project} job={JobId}",
                delivery.Request.Project,
                delivery.Request.JobId);
        }
    }

    private static void ReclaimBranchesAfterIntegration(
        RemoteDeliveryIntegrationRequest request,
        TaskScannerService scanner,
        GitService? git,
        BranchReclaimTriggerService? branchReclaim)
    {
        if (git is null || branchReclaim is null) return;
        var job = scanner.FindJob(request.JobId, request.WatchPath);
        if (job is null) return;
        var repoPath = git.ResolveRepoRootForWatchPath(job.WatchPath);
        if (string.IsNullOrWhiteSpace(repoPath)) return;
        var taskKey = !string.IsNullOrWhiteSpace(job.Key)
            ? job.Key!
            : !string.IsNullOrWhiteSpace(job.TaskKey)
                ? job.TaskKey
                : job.Id;
        branchReclaim.ReclaimAfterIntegration(
            request.Project, repoPath, taskKey, request.IntegrationBranch, job.FolderPath);
    }

    private void CompleteDelivery(
        QueuedDelivery delivery,
        MergeIntoIntegrationResult result)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_projectQueues.TryGetValue(delivery.Request.Project, out var queue))
            {
                if (ReferenceEquals(queue.Current, delivery))
                {
                    queue.Current = null;
                    _board.RecordCompletion(delivery.Request.Project);
                }
                queue.Revision++;
                queue.WakeDrain();
            }
            if (_deliveryReplays.TryGetValue(delivery.DeliveryKey, out var replay)
                && ReferenceEquals(replay.Completion, delivery.Completion))
            {
                // A withdrawn delivery has no result to hand back: the same
                // delivery queues again as soon as its card returns.
                if (result.FailureCode == AcceptedIntegrationFailureCodes.CardLeftLane)
                    _deliveryReplays.Remove(delivery.DeliveryKey);
                else
                    _deliveryReplays[delivery.DeliveryKey] = replay with
                    {
                        CompletedAtUtc = now,
                    };
            }
        }
        // A caller can retry as soon as it observes completion. Publish the
        // finished replay first so discardCompletedReplay cannot join the old
        // refusal while the drain is still unwinding.
        delivery.Completion.TrySetResult(result);
    }

    private void PruneCompletedReplays(DateTimeOffset nowUtc)
    {
        foreach (var key in _deliveryReplays
                     .Where(pair => pair.Value.CompletedAtUtc is { } completedAt
                                    && nowUtc - completedAt >= CompletedReplayRetention)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _deliveryReplays.Remove(key);
        }
    }

    private static string DeliveryKey(RemoteDeliveryIntegrationRequest request)
        => string.Join(
            '\u001f',
            request.Project,
            request.JobId,
            request.IntegrationBranch,
            request.IntegrationStrategy,
            request.PipelineType,
            request.ReviewAttemptId ?? string.Empty,
            request.ReviewedResultSha?.ToLowerInvariant() ?? string.Empty,
            request.DeliveredAtUtc.ToUniversalTime().Ticks.ToString(
                System.Globalization.CultureInfo.InvariantCulture));

    private static bool IsSameCard(RemoteDeliveryIntegrationRequest left, RemoteDeliveryIntegrationRequest right)
        => string.Equals(left.Project, right.Project, StringComparison.OrdinalIgnoreCase)
           && string.Equals(left.JobId, right.JobId, StringComparison.Ordinal);

    /// <summary>
    /// AGT-5487: ends a delivery whose card a person or an operator moved out of
    /// its lane. The card gets one timeline entry that names the move. It is no
    /// failed integration, so nothing starts and no budget is charged. False
    /// when the card is still in its lane or the engine moved it.
    /// </summary>
    private bool TryWithdraw(string project, QueuedDelivery delivery)
    {
        if (_laneRule?.Withdrawal(delivery.Request) is not { } withdrawal) return false;
        Withdraw(project, delivery, withdrawal);
        return true;
    }

    private void Withdraw(string project, QueuedDelivery delivery, DeliveryWithdrawal withdrawal)
    {
        _logger.LogInformation(
            "remote-delivery-integration withdrawn project={Project} job={JobId} sequence={Sequence} from={From} to={To}",
            project, delivery.Request.JobId, delivery.Sequence, withdrawal.From, withdrawal.To);
        _laneRule!.Record(delivery.Request, withdrawal);
        IntegrationLaneEvents.Append(withdrawal.Folder, project, delivery.Request.JobId, "ejected",
            sequence: delivery.Sequence, outcome: DeliveryLaneRule.WithdrawnOutcome, reason: withdrawal.Reason);
        _board.RecordOutcome(project, delivery.Request.JobId, null);
        CompleteDelivery(delivery, MergeIntoIntegrationResult.Failed(
            AcceptedIntegrationFailureCodes.CardLeftLane, withdrawal.Reason));
    }

    /// <summary>
    /// The runner published nothing because the card was out of its lane. The
    /// delivery leaves the queue, unless the card has returned meanwhile: then
    /// the same delivery joins the queue again.
    /// </summary>
    private void EndLeftDelivery(string project, ProjectQueue projectQueue, QueuedDelivery delivery)
    {
        if (TryWithdraw(project, delivery)) return;
        if (!_isCurrentReview(delivery.Request) || !_isAdmissibleDelivery(delivery.Request))
        {
            CompleteDelivery(delivery, MergeIntoIntegrationResult.Failed(
                AcceptedIntegrationFailureCodes.StaleAttempt, ReviewedDeliverySupersededError));
            AppendSuperseded(delivery);
            return;
        }
        const string returned = "The card returned to its lane; the delivery joins the queue again.";
        IntegrationLaneEvents.Append(delivery.Request.JobFolderPath, project, delivery.Request.JobId,
            "held", sequence: delivery.Sequence, outcome: DeliveryLaneRule.WithdrawnOutcome, reason: returned);
        lock (_gate)
        {
            projectQueue.Pending.Add(delivery with { NotBeforeUtc = DateTimeOffset.MinValue });
            projectQueue.Revision++;
            projectQueue.Current = null;
        }
        PublishBoard(project, projectQueue);
    }

    /// <summary>
    /// AGT-5487: called after a card moved. A waiting delivery whose card was
    /// taken out leaves the queue at once instead of at its turn, so the train
    /// behind the head is planned without it. The delivery the lane is working
    /// on is decided by the runner's publication fence.
    /// </summary>
    internal void WithdrawMovedDeliveries(string project)
    {
        if (_laneRule is null) return;
        ProjectQueue? queue;
        QueuedDelivery[] waiting;
        lock (_gate)
        {
            if (!_projectQueues.TryGetValue(project, out queue)) return;
            waiting = queue.Pending.ToArray();
        }
        var withdrawn = false;
        foreach (var item in waiting)
        {
            if (_laneRule.Withdrawal(item.Request) is not { } withdrawal) continue;
            lock (_gate)
            {
                // The drain may have taken it meanwhile and decides then.
                if (!queue.Pending.Remove(item)) continue;
                queue.Revision++;
                queue.WakeDrain();
            }
            Withdraw(project, item, withdrawal);
            withdrawn = true;
        }
        if (withdrawn) PublishBoard(project, queue);
    }

    // A delivery dropped before it reached the runner still ends its lane
    // sequence, so it never counts as waiting.
    private static void AppendSuperseded(QueuedDelivery delivery)
        => IntegrationLaneEvents.Append(delivery.Request.JobFolderPath,
            delivery.Request.Project, delivery.Request.JobId, "ejected",
            sequence: delivery.Sequence, outcome: "Superseded");

    private long NextSequence()
    {
        while (true)
        {
            var current = Volatile.Read(ref _sequence);
            var next = Math.Max(DateTime.UtcNow.Ticks, current + 1);
            if (Interlocked.CompareExchange(ref _sequence, next, current) == current)
                return next;
        }
    }

    // Called under _gate. A prechecked delivery is still in flight while
    // its conflict round is being prepared outside the pending list.
    private RemoteDeliveryIntegrationRequest[] ActiveDeliveries(string project)
        => _deliveryReplays.Values.Where(replay => replay.CompletedAtUtc is null
                && string.Equals(replay.Request.Project, project, StringComparison.OrdinalIgnoreCase))
            .Select(replay => replay.Request).ToArray();

    private bool TryRecoverReservationOwner(TaskInfo card, string target)
    {
        try
        {
            if (_pendingIntegration?.Invoke(card) is not { } pending || pending.Request.IntegrationBranch != target
                || !TryEnqueueUnlessInFlight(pending.Request, discardCompletedReplay: false, out var result,
                    discardReplayCompletedBefore: pending.Settlement.DiscardCompletedReplay
                        ? pending.Settlement.RecordedAtUtc : null)
                || result.IsCompleted)
                return false;
            _logger.LogInformation(
                "remote-delivery-integration reservation owner requeued project={Project} job={JobId} target={Target}",
                pending.Request.Project, card.Id, target);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "remote-delivery-integration reservation owner recovery failed project={Project} job={JobId}",
                card.ProjectName, card.Id);
            return false;
        }
    }

    private sealed record ConflictHoldKey(RemoteDeliveryIntegrationRequest Request, string Owner, string Target,
        string? ReceiptSha, DateTimeOffset ReservedAtUtc);

    private void LogHoldChanges(string project, Dictionary<ConflictHoldKey, DateTimeOffset> previous,
        Dictionary<ConflictHoldKey, DateTimeOffset> current)
    {
        if (previous.Count == current.Count && current.Keys.All(previous.ContainsKey)) return;
        var pairs = current.Select(item =>
            $"{item.Key.Request.JobId} held by {item.Key.Owner} on {item.Key.Target} since {item.Value:O}");
        _logger.LogInformation("remote-delivery-integration conflict holds changed project={Project} holds={Holds}",
            project, current.Count == 0 ? "none" : string.Join(", ", pairs));
    }

    internal TimeSpan HoldRetryDelay { get; set; } = MonolithTransitionAdapter.IntegrationHoldRecheckInterval;

    private sealed class ProjectQueue
    {
        public List<QueuedDelivery> Pending { get; } = [];
        public TaskCompletionSource Changed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void WakeDrain()
        {
            Changed.TrySetResult();
            Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public long Revision { get; set; }
        public bool Running { get; set; }
        public QueuedDelivery? Current { get; set; }
        public DateTimeOffset? CurrentSinceUtc { get; set; }
        public string CurrentActivity { get; set; } = DeliveryIntegrationQueueBoard.Integrating;
        public Dictionary<ConflictHoldKey, DateTimeOffset> HoldStarts { get; set; } = new();
        public Dictionary<string, LaneWaitTrack> LaneWaits { get; } = new(StringComparer.Ordinal);
    }

    private sealed record QueueAdmission(IReadOnlyList<RemoteDeliveryIntegrationRequest> Eligible,
        IReadOnlyDictionary<RemoteDeliveryIntegrationRequest, IReadOnlyList<ObservedConflictHold>> Holds,
        IReadOnlyList<IntegrationConflictReservationStatus> Reservations, DateTimeOffset ObservedAtUtc,
        IReadOnlyDictionary<RemoteDeliveryIntegrationRequest, string> QuarantineHolds);

    private QueueAdmission ReadQueueAdmission(RemoteDeliveryIntegrationRequest[] pending,
        RemoteDeliveryIntegrationRequest[] active, Func<RemoteDeliveryIntegrationRequest, bool, IntegrationQueuePlacement> tier,
        Func<TaskInfo, string, bool>? recover = null)
    {
        var observedAt = _board.ObservationTime;
        var holds = new Dictionary<RemoteDeliveryIntegrationRequest, IReadOnlyList<ObservedConflictHold>>(
            ReferenceEqualityComparer.Instance);
        IReadOnlyList<IntegrationConflictReservationStatus> reservations = [];
        var quarantineHolds = new Dictionary<RemoteDeliveryIntegrationRequest, string>(ReferenceEqualityComparer.Instance);
        foreach (var request in pending)
        {
            // Superseded deliveries must still reach the existing dequeue cleanup.
            if (_isCurrentReview(request) && _isAdmissibleDelivery(request)
                && _quarantineHold(request) is { } reason)
                quarantineHolds.Add(request, reason);
        }
        pending = pending.Where(request => !quarantineHolds.ContainsKey(request)).ToArray();
        var eligible = _conflictRecovery?.Eligible(pending, (request, blockers) => holds.Add(request, blockers),
            tier, active, recover, observed => reservations = observed) ?? OrderByTier(pending, tier);
        return new(eligible, holds, reservations, observedAt, quarantineHolds);
    }

    // Receipt and path reads can block on disk and Git. The revision fences publication
    // against enqueues, completions and changes made while these reads were in flight.
    private void PublishBoard(string project, ProjectQueue queue)
    {
        while (true)
        {
            long revision;
            RemoteDeliveryIntegrationRequest[] pending;
            RemoteDeliveryIntegrationRequest[] active;
            lock (_gate)
            {
                if (!_projectQueues.TryGetValue(project, out var current) || !ReferenceEquals(current, queue)) return;
                revision = queue.Revision;
                var now = DateTimeOffset.UtcNow;
                pending = queue.Pending.Where(item => item.NotBeforeUtc <= now)
                    .OrderBy(item => item, QueuedDeliveryComparer.Instance).Select(item => item.Request).ToArray();
                active = ActiveDeliveries(project);
            }

            QueueAdmission? admission = null;
            try
            {
                admission = ReadQueueAdmission(pending, active, Tiering(pending));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "remote-delivery-integration board-order-unavailable project={Project}", project);
            }
            IReadOnlyList<LaneWaitAppend> laneWaits;
            lock (_gate)
            {
                if (!_projectQueues.TryGetValue(project, out var current) || !ReferenceEquals(current, queue)) return;
                if (revision != queue.Revision) continue;
                laneWaits = PublishBoardSnapshot(project, queue, admission);
            }
            AppendLaneWaits(laneWaits);
            return;
        }
    }

    private IReadOnlyList<LaneWaitAppend> PublishBoardSnapshot(string project, ProjectQueue queue, QueueAdmission? admission)
    {
        var rows = new List<DeliveryIntegrationQueueRow>();
        var nextHoldStarts = new Dictionary<ConflictHoldKey, DateTimeOffset>();
        var current = queue.Current;
        if (current is not null)
            rows.Add(BoardRow(current.Request, queue.CurrentActivity, queue.CurrentSinceUtc));
        var eligible = admission?.Eligible ?? [];
        rows.AddRange(eligible.Where(request => !ReferenceEquals(request, current?.Request))
            .Select(request => BoardRow(request, DeliveryIntegrationQueueBoard.Waiting, request.DeliveredAtUtc)));

        var admitted = new HashSet<RemoteDeliveryIntegrationRequest>(eligible, ReferenceEqualityComparer.Instance);
        foreach (var item in queue.Pending.Where(item => !admitted.Contains(item.Request)))
        {
            var request = item.Request;
            var holds = admission?.Holds.GetValueOrDefault(request);
            rows.Add(BoardRow(request, DeliveryIntegrationQueueBoard.Waiting, request.DeliveredAtUtc) with
            {
                Holds = holds?.Select(hold =>
                {
                    var key = new ConflictHoldKey(request, hold.Holder, hold.Target, hold.ReceiptDeliverySha, hold.SinceUtc);
                    var since = queue.HoldStarts.GetValueOrDefault(key, admission!.ObservedAtUtc);
                    nextHoldStarts[key] = since;
                    return hold with { HeldSinceUtc = since };
                }).ToArray() ?? [],
                HoldsObservedAtUtc = holds is null ? null : admission!.ObservedAtUtc,
                WaitReason = admission?.QuarantineHolds.GetValueOrDefault(request) ?? item.CatalogWaitReason ?? (holds is not null ? null : admission is null
                    ? "waiting for delivery integration admission" : "waiting to retry delivery integration"),
            });
        }
        // An unsuccessful observation cannot establish that a previous hold has ended.
        if (admission is not null) queue.HoldStarts = nextHoldStarts;
        _board.Publish(project, rows, admission?.Reservations ?? []);
        return admission is null ? [] : LaneWaitChanges(queue, admission);
    }

    /// <summary>
    /// AGT-5393: the lane wait of every queued delivery whose reason changed
    /// since the last stored one. The caller appends them outside <c>_gate</c>.
    /// A failed admission read establishes no reason, so it stores nothing.
    /// </summary>
    private static IReadOnlyList<LaneWaitAppend> LaneWaitChanges(ProjectQueue queue, QueueAdmission admission)
    {
        var changes = new List<LaneWaitAppend>();
        var current = queue.Current;
        var eligible = admission.Eligible.Where(request => !ReferenceEquals(request, current?.Request)).ToArray();
        var now = DateTimeOffset.UtcNow;
        var live = new HashSet<string>(StringComparer.Ordinal);
        if (current is not null && queue.LaneWaits.TryGetValue(current.DeliveryKey, out var running))
        {
            // Dequeued: the next waiting stint stores its reason again, within the same bound.
            queue.LaneWaits[current.DeliveryKey] = running with { Wait = null };
            live.Add(current.DeliveryKey);
        }
        foreach (var item in queue.Pending)
        {
            var request = item.Request;
            var index = Array.FindIndex(eligible, candidate => ReferenceEquals(candidate, request));
            var holder = admission.Holds.GetValueOrDefault(request)?.FirstOrDefault()?.CardKey;
            var wait = IntegrationLaneWaitReasons.Classify(new IntegrationLaneWaitFacts(
                QuarantineHold: admission.QuarantineHolds.GetValueOrDefault(request),
                CatalogWait: item.CatalogWaitReason,
                ConflictHolder: holder,
                RetryBackoff: item.NotBeforeUtc > now,
                LastHeldOutcome: item.LastHeldOutcome,
                LastHeldReason: item.LastHeldReason,
                Eligible: index >= 0,
                AheadJobId: current?.Request.JobId ?? (index > 0 ? eligible[0].JobId : null)));
            live.Add(item.DeliveryKey);
            var track = queue.LaneWaits.GetValueOrDefault(item.DeliveryKey) ?? new LaneWaitTrack(null, 0);
            if (IntegrationLaneWaitReasons.NextToStore(wait, track.Wait, track.Stored) is not { } store) continue;
            queue.LaneWaits[item.DeliveryKey] = new LaneWaitTrack(store, track.Stored + 1);
            changes.Add(new LaneWaitAppend(item, store));
        }
        foreach (var key in queue.LaneWaits.Keys.Where(key => !live.Contains(key)).ToArray())
            queue.LaneWaits.Remove(key);
        return changes;
    }

    private static DeliveryIntegrationQueueRow BoardRow(RemoteDeliveryIntegrationRequest request,
        string activity, DateTimeOffset? since)
        => new(request.JobId, activity, since)
        {
            ReviewAttemptId = request.ReviewAttemptId,
            ResultSha = request.ReviewedResultSha,
            Target = request.IntegrationBranch,
        };

    /// <summary>
    /// AGT-4020: before the head merges, the deliveries waiting behind it on
    /// the same branch are offered to the post-merge train, so their combined
    /// tree compiles once instead of once per card. A train failure never
    /// blocks the head; every card then keeps its own compile.
    /// </summary>
    private async Task PlanTrainBehindAsync(string project, ProjectQueue projectQueue, QueuedDelivery head)
    {
        if (_planTrain is null) return;
        RemoteDeliveryIntegrationRequest[] behind = [];
        var compiling = false;
        try
        {
            if (_quarantineHold(head.Request) is not null) return;
            RemoteDeliveryIntegrationRequest[] active;
            lock (_gate)
            {
                active = ActiveDeliveries(project);
                behind = projectQueue.Pending.Where(item => item.CatalogWaitReason is null && item.NotBeforeUtc <= DateTimeOffset.UtcNow)
                    .OrderBy(item => item, QueuedDeliveryComparer.Instance)
                    .Select(item => item.Request)
                    .Where(request => string.Equals(request.IntegrationBranch, head.Request.IntegrationBranch,
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }
            behind = behind.Where(request => _isCurrentReview(request) && _isAdmissibleDelivery(request)
                && _quarantineHold(request) is null).ToArray();
            var tier = Tiering(behind);
            behind = _conflictRecovery?.Eligible(behind, tier: tier, active: active).ToArray() ?? OrderByTier(behind, tier);
            if (behind.Length == 0) return;
            lock (_gate)
            {
                projectQueue.CurrentActivity = DeliveryIntegrationQueueBoard.CompilingTrain(behind.Length + 1);
                projectQueue.Revision++;
                compiling = true;
            }
            PublishBoard(project, projectQueue);
            await _planTrain([head.Request, .. behind]).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "remote-delivery-integration post-merge train failed project={Project} head={JobId} waiting={Waiting}",
                project, head.Request.JobId, behind.Length);
        }
        finally
        {
            if (compiling)
            {
                lock (_gate)
                {
                    projectQueue.CurrentActivity = DeliveryIntegrationQueueBoard.Integrating;
                    projectQueue.Revision++;
                }
                PublishBoard(project, projectQueue);
            }
        }
    }

    /// <summary>
    /// AGT-4656: the queue tier of each request, decided by the decision library from the project's
    /// red-develop record. Read outside <c>_gate</c>: the record is a file. A failed read only costs the
    /// priority; the lane then keeps delivery order.
    /// </summary>
    private Func<RemoteDeliveryIntegrationRequest, bool, IntegrationQueuePlacement> Tiering(
        IReadOnlyList<RemoteDeliveryIntegrationRequest> queue,
        Dictionary<RemoteDeliveryIntegrationRequest, IntegrationQueuePlacement>? placements = null)
    {
        var redDevelop = IntegrationRedDevelopFacts.None;
        if (queue.Count > 0)
        {
            try
            {
                redDevelop = _redDevelop(queue[0]);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "remote-delivery-integration red-develop facts unavailable project={Project}; delivery order kept",
                    queue[0].Project);
            }
        }
        return (request, holdsConflictReservation) =>
        {
            var placement = MonolithTransitionAdapter.IntegrationQueuePlace(
                request.JobId, holdsConflictReservation, redDevelop);
            if (placements is not null) placements[request] = placement;
            return placement;
        };
    }

    private static RemoteDeliveryIntegrationRequest[] OrderByTier(
        IReadOnlyList<RemoteDeliveryIntegrationRequest> queue,
        Func<RemoteDeliveryIntegrationRequest, bool, IntegrationQueuePlacement> tier)
        => queue.OrderBy(request => tier(request, false).Class).ToArray();

    /// <summary>
    /// The lane-event reason of a delivery its tier moved ahead of older waiting deliveries. "Older" is
    /// the order the lane keeps without red-develop priority: the reservation-adjusted recovery order,
    /// so a repair that already leads by its conflict-recovery reservation reports no reordering.
    /// </summary>
    private string? PriorityReason(QueuedDelivery delivery, IReadOnlyList<QueuedDelivery> candidates,
        IReadOnlyList<RemoteDeliveryIntegrationRequest> eligible,
        IReadOnlyDictionary<RemoteDeliveryIntegrationRequest, IntegrationQueuePlacement> placements)
    {
        if (!placements.TryGetValue(delivery.Request, out var placement)
            || placement.RedDevelopRepairReason is not { } reason) return null;
        // Only deliveries that could have run count; a delivery held by a reservation was not passed.
        var passable = candidates.Where(item => eligible.Contains(item.Request, ReferenceEqualityComparer.Instance))
            .Select(item => item.Request).ToArray();
        var untiered = _conflictRecovery?.Order(passable) ?? passable;
        var position = untiered.ToList().FindIndex(request => ReferenceEquals(request, delivery.Request));
        var passed = Math.Max(position, 0);
        return passed == 0 ? null
            : $"{reason.TrimEnd('.')}; dequeued ahead of {passed} older waiting deliver{(passed == 1 ? "y" : "ies")}.";
    }

    private sealed record QueuedDelivery(
        RemoteDeliveryIntegrationRequest Request,
        string DeliveryKey,
        long Sequence,
        TaskCompletionSource<MergeIntoIntegrationResult> Completion)
    {
        public int CandidateRebuilds { get; init; }
        public bool CatalogOperatorProbe { get; init; } = Request.CatalogRetrySourceLane is not null;
        public string? CatalogWaitReason { get; init; }
        public DateTimeOffset NotBeforeUtc { get; init; } = DateTimeOffset.MinValue;
        public string? LastHeldOutcome { get; init; }
        public string? LastHeldReason { get; init; }
    }

    /// <summary>The last stored lane wait of one delivery and how many changes it stored (AGT-5393).</summary>
    private sealed record LaneWaitTrack(IntegrationLaneWait? Wait, int Stored);

    private sealed record LaneWaitAppend(QueuedDelivery Delivery, IntegrationLaneWait Wait);

    private static void AppendLaneWaits(IReadOnlyList<LaneWaitAppend> waits)
    {
        foreach (var (delivery, wait) in waits)
            IntegrationLaneEvents.Append(delivery.Request.JobFolderPath, delivery.Request.Project,
                delivery.Request.JobId, IntegrationLaneWaitReasons.EventKind, sequence: delivery.Sequence,
                reason: wait.Detail, wait: wait);
    }

    private sealed record DeliveryReplay(
        long Sequence,
        TaskCompletionSource<MergeIntoIntegrationResult> Completion,
        DateTimeOffset? CompletedAtUtc,
        RemoteDeliveryIntegrationRequest Request);

    private sealed class QueuedDeliveryComparer : IComparer<QueuedDelivery>
    {
        public static QueuedDeliveryComparer Instance { get; } = new();

        public int Compare(QueuedDelivery? left, QueuedDelivery? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            var delivered = left.Request.DeliveredAtUtc.CompareTo(right.Request.DeliveredAtUtc);
            return delivered != 0 ? delivered : left.Sequence.CompareTo(right.Sequence);
        }
    }

    /// <summary>Value of <c>details.stage</c> on the integration rows of integrate-on-delivery.</summary>
    public const string PreHumanReviewStage = "pre-human-review";

    private static async Task<MergeIntoIntegrationResult> IntegrateAndRecordAsync(
        RemoteDeliveryIntegrationRequest request,
        MergeIntoDevelopRunner runner,
        TaskScannerService scanner,
        TaskProvenanceService provenance,
        TimelineLog timeline,
        Func<Action, bool>? publicationFence,
        StackedIntegrationCandidate? candidate, IntegrationLookAhead? lookAhead)
    {
        // The start row pairs with the outcome row below, so the integration
        // span is read from the ledger instead of from the merge step whose
        // end happens to lie near the outcome. Written to the folder the
        // request names: the card does not move while the merge runs.
        timeline.Append(
            request.JobFolderPath,
            TimelineEventKinds.IntegrationStarted,
            TimelineActors.System,
            $"Remote delivery integration into {request.IntegrationBranch} started before Human Review.",
            details: new Dictionary<string, string>
            {
                ["integrationBranch"] = request.IntegrationBranch,
                ["integrationStrategy"] = request.IntegrationStrategy,
                ["pipelineType"] = request.PipelineType,
                ["stage"] = PreHumanReviewStage,
            });

        var result = await runner.RunWithCandidateAsync(
            request.Project,
            request.JobId,
            request.JobFolderPath,
            request.WatchPath,
            request.IntegrationBranch,
            CancellationToken.None,
            request.IntegrationStrategy,
            request.PipelineType,
            publicationFence,
            request.ReviewedResultSha,
            candidate, request, lookAhead).ConfigureAwait(false);

        if (result.FailureCode == MergeIntoDevelopRunner.StackedCandidateInvalidated
            || result.Outcome == MergeIntoIntegrationOutcome.RuntimeCatalogWaiting) return result;
        var job = scanner.FindJob(request.JobId, request.WatchPath);
        if (job is null) return result;
        if (result.FailureCode is AcceptedIntegrationFailureCodes.StaleAttempt
            or AcceptedIntegrationFailureCodes.CardLeftLane)
            return result;
        if (result.Outcome.IsFreshMerge()
            && !string.IsNullOrWhiteSpace(result.MergedSha))
        {
            provenance.RecordMerge(job, result.MergedSha);
            job = scanner.FindJob(request.JobId, request.WatchPath) ?? job;
        }

        var success = result.Outcome.IsSuccessfulIntegration();
        if (result.Outcome is MergeIntoIntegrationOutcome.AgentRoundRequired or MergeIntoIntegrationOutcome.Conflict)
            return result;

        timeline.Append(
            job.FolderPath,
            success ? TimelineEventKinds.IntegrationSucceeded : TimelineEventKinds.IntegrationFailed,
            TimelineActors.System,
            success
                ? $"Remote delivery integrated into {request.IntegrationBranch} before Human Review."
                : $"Immediate Remote delivery integration failed ({result.Outcome}); the task remains reviewable with a visible integration failure.",
            details: new Dictionary<string, string>
            {
                ["outcome"] = result.Outcome.ToString(),
                ["integrationBranch"] = request.IntegrationBranch,
                ["detail"] = result.Error ?? string.Empty,
                ["stage"] = PreHumanReviewStage,
            });
        if (success) new IntegrationConflictOwnership(scanner).ReleaseSettledOwner(job);
        return result;
    }

    private static void RecordPreReviewFailure(
        RemoteDeliveryIntegrationRequest request,
        string failureCode,
        string summary,
        string detail,
        PipelineExecutionLog pipelineLog,
        TimelineLog timeline)
    {
        var now = DateTime.UtcNow;
        pipelineLog.RecordStep(request.JobFolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            StartedAt = now,
            CompletedAt = now,
            Verdict = failureCode,
            VerdictSummary = summary,
            Reason = detail,
            FailureCode = failureCode,
        });
        timeline.Append(
            request.JobFolderPath,
            TimelineEventKinds.IntegrationFailed,
            TimelineActors.System,
            $"{summary} The task remains available for review and delivery recovery.",
            details: new Dictionary<string, string>
            {
                ["outcome"] = failureCode,
                ["integrationBranch"] = request.IntegrationBranch,
                ["detail"] = detail,
                ["stage"] = PreHumanReviewStage,
            });
    }
}
