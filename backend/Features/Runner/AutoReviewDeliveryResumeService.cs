using System.Collections.Concurrent;
using AgentStudio.Pipeline;

namespace AgentStudio.Runner;

/// <param name="Action">What the policy decided for this card.</param>
/// <param name="Reason">Why, as a stable token.</param>
/// <param name="Resumed">True when this pass actually moved the card forward.</param>
/// <param name="Detail">Operator-facing detail, e.g. the integration outcome or the lane-write failure.</param>
public sealed record AutoReviewResumeOutcome(
    AutoReviewResumeAction Action,
    string Reason,
    bool Resumed,
    string? Detail = null);

/// <param name="Scanned">Cards in <c>4-auto-review</c> the sweep looked at.</param>
/// <param name="Integrated">Cards whose <c>remote-delivery-integration</c> this sweep started.</param>
/// <param name="Completed">Cards whose pending lane transition this sweep finished.</param>
/// <param name="Failed">Cards whose resume was attempted and did not land.</param>
public sealed record AutoReviewResumeReport(int Scanned, int Integrated, int Completed, int Failed);

/// <summary>
/// Restart-safe resume of the post-review delivery sequence (AGT-2860).
///
/// <para>
/// Boundary validation (is this an Auto Review card with a current attempt),
/// application coordination (read the authority projection, the integration
/// verdict and the settlement sidecar), pure decision
/// (<see cref="AutoReviewResumePolicy"/>), then bounded side effects: at most
/// one integration enqueue and one lane transition per card, both idempotent.
/// </para>
/// <para>
/// It never creates a ReviewAttempt and never re-reviews a subject. A card that
/// already passed has earned its verdict; the only thing a restart can lose is
/// the work that was supposed to follow it, and that is exactly what this
/// replays. The 45-minute re-review an operator had to trigger by hand for
/// AGT-2855 is the cost this exists to remove.
/// </para>
/// </summary>
public sealed class AutoReviewDeliveryResumeService
{
    public static class Reasons
    {
        /// <summary>
        /// The reviewed RunAttempt is no longer the task's current settled
        /// delivery: a reissue leased a new run, without a new review generation
        /// (AGT-3091).
        /// </summary>
        public const string ReviewedDeliverySuperseded = "reviewed-delivery-superseded";

        /// <summary>
        /// Another caller (the report request, or an earlier pass) is already
        /// driving this card's integration; this pass does not wait for it.
        /// </summary>
        public const string IntegrationInFlight = "integration-in-flight";

        public const string IntegrationOwnedWait = "integration-owned-wait";

        /// <summary>
        /// The Orchestrator Engine owns delivery, so this monolith pass does
        /// nothing. The stranding watchdog asks the engine instead (AGT-3883).
        /// </summary>
        public const string EngineOwned = "engine-owned";
    }

    private readonly TaskScannerService _scanner;
    private readonly AttemptAuthorityService _authority;
    private readonly TaskIntegrationStatusService _integrationStatus;
    private readonly ProjectSettingsService _settings;
    private readonly RemoteDeliveryIntegrationCoordinator _integration;
    private readonly TaskTransitionService _transitions;
    private readonly HumanReviewEscalation _escalation;
    private readonly ILogger<AutoReviewDeliveryResumeService> _logger;
    private readonly CauseBreakerService? _causeBreakers;
    private readonly AutoReviewPostProcessingQueue? _queue;
    private readonly TimeProvider _time;
    private readonly IConfiguration? _configuration;
    // A superseded delivery is logged once per task and review generation, not
    // on every sweep.
    private readonly ConcurrentDictionary<string, string> _reportedSupersessions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _resumeGates =
        new(StringComparer.OrdinalIgnoreCase);

    public AutoReviewDeliveryResumeService(
        TaskScannerService scanner,
        AttemptAuthorityService authority,
        TaskIntegrationStatusService integrationStatus,
        ProjectSettingsService settings,
        RemoteDeliveryIntegrationCoordinator integration,
        TaskTransitionService transitions,
        HumanReviewEscalation escalation,
        ILogger<AutoReviewDeliveryResumeService> logger,
        CauseBreakerService? causeBreakers = null,
        AutoReviewPostProcessingQueue? queue = null,
        TimeProvider? time = null,
        IConfiguration? configuration = null)
    {
        _scanner = scanner;
        _authority = authority;
        _integrationStatus = integrationStatus;
        _settings = settings;
        _integration = integration;
        _transitions = transitions;
        _escalation = escalation;
        _logger = logger;
        _causeBreakers = causeBreakers;
        _queue = queue;
        _time = time ?? TimeProvider.System;
        _configuration = configuration;
    }

    private bool OwnsDelivery()
        => _configuration is null || MonolithTransitionSwitch.OwnsAutoReview(_configuration);

    /// <summary>
    /// One pass over every card in <c>4-auto-review</c>. Runs at boot and from
    /// the post-processing backstop; a card that needs nothing costs one
    /// authority lookup and one cached integration read. Never throws - one
    /// unresumable card must not stop the rest.
    /// </summary>
    public async Task<AutoReviewResumeReport> RunOnceAsync(string source, CancellationToken ct = default)
    {
        if (!OwnsDelivery()) return new AutoReviewResumeReport(0, 0, 0, 0);
        var cards = _scanner.ScanAllAutomationJobs()
            .Where(task => string.Equals(task.State, TaskStates.AutoReview, StringComparison.Ordinal)
                           && !task.Fixture)
            .ToList();

        var integrated = 0;
        var completed = 0;
        var failed = 0;
        var stackedProjects = cards.GroupBy(card => card.ProjectName, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Cards: group, Queue: _settings.Get(group.Key).StackedIntegrationQueue ?? new StackedIntegrationQueueSettings()))
            .Where(item => item.Queue.AllowsLookAhead)
            .ToDictionary(item => item.Cards.Key, StringComparer.OrdinalIgnoreCase);
        var resumedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            if (!stackedProjects.TryGetValue(card.ProjectName, out var project))
            {
                Count(await ResumeCardAsync(card).ConfigureAwait(false));
                continue;
            }

            if (!resumedProjects.Add(card.ProjectName)) continue;
            var ordered = project.Cards.OrderBy(candidate =>
                RemoteDeliverySettlementStore.Read(candidate.FolderPath)?.DeliveredAtUtc ?? DateTimeOffset.MaxValue);
            foreach (var batch in ordered.Chunk(2))
            {
                var outcomes = await Task.WhenAll(batch.Select(ResumeCardAsync)).ConfigureAwait(false);
                foreach (var outcome in outcomes) Count(outcome);
            }
        }

        async Task<AutoReviewResumeOutcome?> ResumeCardAsync(TaskInfo card)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await ResumeAsync(card, source, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "auto-review-delivery-resume-failed project={Project} job={JobId} source={Source}",
                    card.ProjectName, card.Id, source);
                return null;
            }
        }

        void Count(AutoReviewResumeOutcome? outcome)
        {
            if (outcome is null || !outcome.Resumed && outcome.Action != AutoReviewResumeAction.None) failed++;
            else if (outcome.Resumed)
            {
                if (outcome.Action == AutoReviewResumeAction.StartIntegration) integrated++;
                else completed++;
            }
        }

        var report = new AutoReviewResumeReport(cards.Count, integrated, completed, failed);
        if (integrated > 0 || completed > 0 || failed > 0)
        {
            _logger.LogInformation(
                "auto-review-delivery-resume source={Source} scanned={Scanned} integrated={Integrated} completed={Completed} failed={Failed}",
                source, report.Scanned, report.Integrated, report.Completed, report.Failed);
        }
        return report;
    }

    /// <summary>
    /// Resumes one card. Safe to call on every deferral pass: a card the policy
    /// has nothing to say about returns <see cref="AutoReviewResumeAction.None"/>
    /// without a single write.
    /// </summary>
    public async Task<AutoReviewResumeOutcome> ResumeAsync(
        TaskInfo task,
        string source,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (!OwnsDelivery())
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, Reasons.EngineOwned, Resumed: false);
        var gate = _resumeGates.GetOrAdd(task.ProjectName + "/" + task.Id,
            _ => new SemaphoreSlim(1, 1));
        // An existing resume may own the gate for an entire integration.
        // Keep duplicate callers and the cards behind them moving (AGT-3091).
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false))
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                Reasons.IntegrationInFlight, Resumed: false);
        try
        {
            if (!OwnsDelivery())
                return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, Reasons.EngineOwned, Resumed: false);
            return await ResumeCoreAsync(task, source, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private async Task<AutoReviewResumeOutcome> ResumeCoreAsync(
        TaskInfo task, string source, CancellationToken ct)
    {
        var settledProbe = CanonicalKey(task) is { } key
            ? _authority.GetTaskProjection(key).CurrentReviewAttempt
            : null;
        if (settledProbe is { Outcome: ReviewTerminalOutcome.Pass, TerminalAt: not null })
            _causeBreakers?.ObserveGreen(settledProbe.TaskKey, settledProbe.AttemptId);

        // AGT-3091: the sweep's snapshot can be a whole gate old. AGT-2951 was
        // reissued to 2-ready at 18:09 and integrated from a 4-auto-review
        // snapshot at 18:12. Every decision and write below uses the lane as
        // it is now.
        if (CurrentAutoReviewCard(task) is not { } current)
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                AutoReviewResumePolicy.Reasons.OutsideAutoReview, Resumed: false);
        task = current;

        var taskKey = CanonicalKey(task);
        var review = string.IsNullOrWhiteSpace(taskKey)
            ? null
            : _authority.GetTaskProjection(taskKey!).CurrentReviewAttempt;
        if (review is not null && review.Reports.Any(report => report.AuthorityStatus == AttemptWriteStatus.Accepted))
        {
            var journal = RemoteReviewSettlementJournal.Read(task.FolderPath, review.AttemptId);
            var recorded = RemoteDeliverySettlementStore.Read(task.FolderPath);
            if (journal.Status == RemoteReviewSettlementReadStatus.Repair
                || journal.Status == RemoteReviewSettlementReadStatus.Missing
                   && recorded?.JournalRequired == true)
                return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                    "review-settlement-repair-required", Resumed: false, journal.Reason);
            if (journal.Entry is { } journalEntry
                && !RemoteReviewSettlementPolicy.MatchesAcceptedReview(journalEntry, review))
                return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                    "review-settlement-repair-required", Resumed: false, "review-journal-authority-mismatch");
            if (journal.Entry is { } restorable
                && RemoteReviewSettlementPolicy.WouldRestoreDeliverySidecar(task, restorable))
                RemoteDeliverySettlementStore.TryWrite(task.FolderPath, recorded, restorable.Delivery!);
        }
        var settlement = RemoteDeliverySettlementStore.Read(task.FolderPath);
        if (!RemoteDeliverySettlementStore.MatchesAttempt(settlement, review?.AttemptId))
            settlement = null;

        var integrationStatus = ReadIntegrationStatus(task);
        var deliveryMerged = integrationStatus == IntegrationStatuses.Integrated;
        var decision = AutoReviewResumePolicy.Decide(
            task.State,
            task.Fixture,
            review?.State,
            review?.Outcome,
            deliveryMerged,
            settlement?.Stage,
            settlement?.ShouldIntegrate ?? false,
            IntegrationGateJournal.Read(task.FolderPath) is not null);

        if (decision.Action == AutoReviewResumeAction.None)
            return new AutoReviewResumeOutcome(decision.Action, decision.Reason, Resumed: false);

        if (!IsCurrent(review!))
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, "superseded-review-generation", Resumed: false);
        if (Superseded(task, review!) is { } superseded)
            return superseded;

        if (decision.Reason == AutoReviewResumePolicy.Reasons.OperatorReentry && settlement is not null)
        {
            settlement = RemoteDeliverySettlementStore.ReopenForRetry(task.FolderPath, settlement);
            if (settlement is null)
                return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                    "superseded-delivery-settlement", Resumed: false);
        }

        // A changed integration or settlement verdict is fresh progress. In
        // particular, a later gate ladder rung or push backstop must be able
        // to resume a card whose earlier transition was refused.
        var progressKey = string.Join("|", decision.Action, decision.Reason,
            integrationStatus, settlement?.Stage, settlement?.IntegrationOutcome,
            settlement?.IntegrationDetail);
        var now = _time.GetUtcNow();
        var retry = AutoReviewResumeRetryStore.Read(task.FolderPath, review!.AttemptId);
        if (retry is not null && retry.ProgressKey != progressKey)
        {
            AutoReviewResumeRetryStore.Clear(task.FolderPath, review.AttemptId);
            retry = null;
            _queue?.ClearWaitState(task.ProjectName, task.Id);
        }
        var resumeAttempts = retry?.Attempts ?? 0;
        var nextResumeAt = retry?.NextAtUtc;
        var resumeReason = retry?.Reason;
        if (retry?.WaitingForIntegration == true && nextResumeAt > now)
        {
            ShowResumeWait(task, resumeAttempts, nextResumeAt, resumeReason, integrationOwned: true);
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                Reasons.IntegrationOwnedWait, false, resumeReason);
        }
        if (resumeAttempts >= AutoReviewResumeRetryPolicy.MaxAttempts)
        {
            ShowResumeWait(task, resumeAttempts, nextResumeAt, resumeReason);
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                "delivery-resume-exhausted", false, resumeReason);
        }
        if (!AutoReviewResumeRetryPolicy.CanStart(resumeAttempts, nextResumeAt, now))
        {
            ShowResumeWait(task, resumeAttempts, nextResumeAt, resumeReason);
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                "delivery-resume-backoff", false, resumeReason);
        }

        if (!OwnsDelivery())
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, Reasons.EngineOwned, Resumed: false);
        AutoReviewResumeRetryStore.Write(task.FolderPath, new AutoReviewResumeRetryRecord(
            review.AttemptId, resumeAttempts + 1,
            now + AutoReviewResumeRetryPolicy.Delay(resumeAttempts + 1),
            "resume interrupted before progress", progressKey));

        Task<MergeIntoIntegrationResult>? pendingIntegration = null;
        if (decision.Action == AutoReviewResumeAction.StartIntegration)
        {
            // The coordinator coalesces a replay of the same delivery key and
            // the merge runner answers AlreadyMerged for a delivery the branch
            // already contains, so re-entering here cannot double-merge. After
            // an operator re-entry the last completed result is exactly the
            // stale verdict being replaced, so it is not handed back. An
            // integration another caller is still driving is not waited for
            // (AGT-3091): it would hold this pass, and the lane snapshot of
            // every card behind it, for that caller's whole gate.
            if (!_integration.TryEnqueueUnlessInFlight(
                    BuildIntegrationRequest(task, settlement!, review!, _settings, monolithOwned: true),
                    discardCompletedReplay: !settlement!.DiscardCompletedReplay
                        && decision.Reason == AutoReviewResumePolicy.Reasons.OperatorReentry,
                    out var started,
                    discardReplayCompletedBefore: settlement.DiscardCompletedReplay ? settlement.RecordedAtUtc : null))
            {
                if (retry is null) AutoReviewResumeRetryStore.Clear(task.FolderPath, review.AttemptId);
                else AutoReviewResumeRetryStore.Write(task.FolderPath, retry);
                return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                    Reasons.IntegrationInFlight, Resumed: false);
            }
            pendingIntegration = started;
        }

        _logger.LogInformation(
            "auto-review-delivery-resume-started project={Project} job={JobId} attempt={AttemptId} action={Action} reason={Reason} source={Source}",
            task.ProjectName, task.Id, review!.AttemptId, decision.Action, decision.Reason, source);

        var integrationOutcome = decision.Reason == AutoReviewResumePolicy.Reasons.DeliveryGateFailed
            ? AcceptedIntegrationFailureCodes.DeliveryGateFailed
            : settlement?.IntegrationOutcome;
        // A merged delivery owes no failure detail, whatever an earlier
        // integration attempt recorded as its park reason.
        var integrationDetail = deliveryMerged ? null : settlement?.IntegrationDetail;

        try
        {
            if (pendingIntegration is not null)
            {
                var result = await pendingIntegration.ConfigureAwait(false);
                if (!OwnsDelivery())
                {
                    AutoReviewResumeRetryStore.Clear(task.FolderPath, review.AttemptId);
                    return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, Reasons.EngineOwned, Resumed: false);
                }
                if (!IsCurrent(review!))
                    return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, "superseded-review-generation", Resumed: false);
                // A reissue during the gate: the coordinator or the publication
                // fence refused the delivery, and the card is not owed this park.
                if (Superseded(task, review!) is { } supersededDuringGate)
                    return supersededDuringGate;
                // AGT-5487: a delivery whose card was taken out keeps its pending
                // settlement and spends no resume attempt, so it joins the queue
                // again when the card returns, even within this pass.
                var withdrawn = result.FailureCode == AcceptedIntegrationFailureCodes.CardLeftLane;
                if (withdrawn) ClearResumeFailure(task, review!.AttemptId);
                if (withdrawn || CurrentAutoReviewCard(task) is null)
                    return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                        AutoReviewResumePolicy.Reasons.OutsideAutoReview, Resumed: false);
                integrationOutcome = result.Outcome.ToString();
                integrationDetail = RemoteDeliveryParkReason.For(result);
                settlement = RemoteDeliverySettlementStore.RecordIntegration(
                    task.FolderPath,
                    settlement!,
                    integrationOutcome,
                    integrationDetail);
                if (settlement is null)
                    return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                        "superseded-delivery-settlement", Resumed: false);
            }
            else if (decision.Reason == AutoReviewResumePolicy.Reasons.DeliveryGateFailed)
            {
                _integration.RecordGateFailure(
                    BuildIntegrationRequest(task, settlement!, review!, _settings, monolithOwned: true),
                    settlement!.GateReason);
                settlement = RemoteDeliverySettlementStore.Advance(
                    task.FolderPath,
                    settlement!,
                    RemoteDeliverySettlementStage.IntegrationSettled,
                    integrationOutcome);
                if (settlement is null)
                    return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
                        "superseded-delivery-settlement", Resumed: false);
            }

            var completed = await CompleteTransitionAsync(
                    task,
                    review,
                    decision,
                    settlement,
                    integrationOutcome,
                    integrationDetail,
                    source,
                    ct)
                .ConfigureAwait(false);
            if (completed.Resumed)
                ClearResumeFailure(task, review.AttemptId);
            else if (completed.Reason == Reasons.IntegrationOwnedWait)
                RecordResumeFailure(task, review.AttemptId,
                    completed.Detail ?? completed.Reason, waitingForIntegration: true);
            else if (CurrentAutoReviewCard(task) is null)
                ClearResumeFailure(task, review.AttemptId);
            else if (completed.Action != AutoReviewResumeAction.None)
                RecordResumeFailure(task, review.AttemptId, completed.Detail ?? completed.Reason);
            return completed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            RecordResumeFailure(task, review.AttemptId, ex.Message);
            _logger.LogWarning(ex,
                "auto-review-delivery-resume-failed project={Project} job={JobId} attempt={AttemptId}",
                task.ProjectName, task.Id, review.AttemptId);
            return new AutoReviewResumeOutcome(decision.Action,
                "delivery-resume-failed", false, ex.Message);
        }
    }

    private void RecordResumeFailure(TaskInfo task, string attemptId, string reason,
        bool waitingForIntegration = false)
    {
        var retry = AutoReviewResumeRetryStore.Read(task.FolderPath, attemptId);
        if (retry is null) return;
        var recorded = retry with
        {
            Reason = reason,
            WaitingForIntegration = waitingForIntegration,
            Attempts = waitingForIntegration ? Math.Max(0, retry.Attempts - 1) : retry.Attempts,
            NextAtUtc = waitingForIntegration
                ? _time.GetUtcNow() + AutoReviewResumeRetryPolicy.Delay(1)
                : retry.NextAtUtc,
        };
        AutoReviewResumeRetryStore.Write(task.FolderPath, recorded);
        ShowResumeWait(task, recorded.Attempts, recorded.NextAtUtc, reason, waitingForIntegration);
        _logger.LogWarning(
            "auto-review-delivery-resume-deferred project={Project} job={JobId} attempt={AttemptId} tries={Tries} next={Next} reason={Reason}",
            task.ProjectName, task.Id, attemptId, recorded.Attempts, recorded.NextAtUtc, reason);
    }

    private void ShowResumeWait(TaskInfo task, int attempts, DateTimeOffset? nextAt, string? reason,
        bool integrationOwned = false)
    {
        var exhausted = attempts >= AutoReviewResumeRetryPolicy.MaxAttempts;
        _queue?.SetWaitState(task.ProjectName, task.Id, new AutoReviewQueueWaitState(
            integrationOwned ? Reasons.IntegrationOwnedWait
                : exhausted ? "delivery-resume-exhausted" : "delivery-resume-backoff",
            reason, attempts,
            (nextAt ?? _time.GetUtcNow()).UtcDateTime));
    }

    private void ClearResumeFailure(TaskInfo task, string attemptId)
    {
        var current = _scanner.FindJob(task.Id, task.WatchPath) ?? task;
        AutoReviewResumeRetryStore.Clear(current.FolderPath, attemptId);
        _queue?.ClearWaitState(task.ProjectName, task.Id);
    }

    /// <summary>The card as the scanner holds it now, or null when it is not a live Auto Review card.</summary>
    private TaskInfo? CurrentAutoReviewCard(TaskInfo task)
        => _scanner.FindJob(task.Id, task.WatchPath) is { Fixture: false } current
           && string.Equals(current.State, TaskStates.AutoReview, StringComparison.Ordinal)
            ? current
            : null;

    private bool IsCurrent(ReviewAttemptDto review)
        => string.Equals(_authority.GetTaskProjection(review.TaskKey).CurrentReviewAttempt?.AttemptId,
            review.AttemptId, StringComparison.Ordinal);

    /// <summary>
    /// Only the reviewed RunAttempt may integrate or leave Auto Review on this
    /// review's verdict (AGT-3091). A concern or finding reissue leases a new
    /// RunAttempt without a new review generation, so <see cref="IsCurrent"/>
    /// stays true for the old verdict until the next delivery is reviewed.
    /// Null while the reviewed delivery is still current.
    /// </summary>
    private AutoReviewResumeOutcome? Superseded(TaskInfo task, ReviewAttemptDto review)
    {
        if (_authority.IsReviewedDeliveryCurrent(review.AttemptId))
        {
            _reportedSupersessions.TryRemove(review.TaskKey, out _);
            return null;
        }
        if (!_reportedSupersessions.TryGetValue(review.TaskKey, out var reported)
            || !string.Equals(reported, review.AttemptId, StringComparison.Ordinal))
        {
            _reportedSupersessions[review.TaskKey] = review.AttemptId;
            _logger.LogInformation(
                "auto-review-delivery-resume-skipped project={Project} job={JobId} attempt={AttemptId} reason={Reason}",
                task.ProjectName, task.Id, review.AttemptId, Reasons.ReviewedDeliverySuperseded);
        }
        return new AutoReviewResumeOutcome(AutoReviewResumeAction.None,
            Reasons.ReviewedDeliverySuperseded, Resumed: false);
    }

    /// <summary>
    /// The normal <c>4-auto-review -&gt; 5-human-review</c> transition the
    /// interrupted request never reached. It is the same move the report
    /// endpoint makes, with the same park verdict. Human acceptance happens
    /// only after the published delivery reaches this lane.
    /// </summary>
    private async Task<AutoReviewResumeOutcome> CompleteTransitionAsync(
        TaskInfo task,
        ReviewAttemptDto review,
        AutoReviewResumeDecision decision,
        RemoteDeliverySettlementRecord? settlement,
        string? integrationOutcome,
        string? integrationDetail,
        string source,
        CancellationToken ct)
    {
        if (!OwnsDelivery())
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, Reasons.EngineOwned, Resumed: false);
        var outcomeLabel = review.Outcome?.ToString() ?? "Pass";
        if (!IsCurrent(review))
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, "superseded-review-generation", Resumed: false);
        var target = RemoteDeliveryParkReason.ReviewLane(integrationOutcome, TaskStates.HumanReview);
        var moved = await _transitions.MoveAsync(
            task.Id,
            target,
            task.WatchPath,
            ct,
            cause: $"remote-review-resume:{review.AttemptId}",
            reason: RemoteDeliveryParkReason.NormalizeStoredDetail(integrationDetail)
                ?? (integrationOutcome == AcceptedIntegrationFailureCodes.DeliveryGateFailed
                    ? RemoteDeliveryParkReason.ForCode(integrationOutcome)
                    : RemoteDeliveryParkReason.ForReview(
                        review.Outcome == ReviewTerminalOutcome.Pass,
                        RemoteReviewSettlementJournal.Read(task.FolderPath, review.AttemptId).Entry?.Report)),
            authorityWrite: new AttemptWriteReference(
                review.AttemptId, review.LastFence, review.AuthorityEpoch,
                $"lane:resume:{review.AttemptId}"),
            suppressProductExecution: true,
            expectedSourceState: TaskStates.AutoReview,
            transitionCause: target == TaskStates.Escalated ? LaneChangeCauses.Escalated : LaneChangeCauses.ReviewVerdict,
            transitionDetail: integrationOutcome ?? outcomeLabel).ConfigureAwait(false);

        if (moved.Status == MoveJobStatus.SourceStateMismatch)
        {
            // Another pass won the race and already moved the card. That is the
            // intended end state, so it is not a failure - only nothing left to
            // do here.
            return new AutoReviewResumeOutcome(
                decision.Action, decision.Reason, Resumed: false, moved.Message);
        }
        if (moved.Status == MoveJobStatus.IntegrationFailed)
            return new AutoReviewResumeOutcome(AutoReviewResumeAction.None, Reasons.IntegrationOwnedWait,
                Resumed: false, moved.Message);
        if (moved.Status != MoveJobStatus.Success)
        {
            _logger.LogWarning(
                "auto-review-delivery-resume-lane-write-failed project={Project} job={JobId} status={Status} message={Message}",
                task.ProjectName, task.Id, moved.Status, moved.Message);
            return new AutoReviewResumeOutcome(
                decision.Action, decision.Reason, Resumed: false, moved.Message);
        }

        var folder = moved.NewFolderPath ?? task.FolderPath;
        if (target == TaskStates.HumanReview)
            _escalation.RecordRemoteReviewParkVerdict(
                task.ProjectName,
                task.Id,
                folder,
                outcomeLabel,
                review.TerminalReason ?? $"Remote Review settled {outcomeLabel} before the backend restarted.",
                ReviewAttemptChainSummary.Build(_authority
                    .GetTaskProjection(review.TaskKey, includeArchived: true)
                    .ReviewAttempts
                    .Select(ReviewAttemptChainEntry.From)));
        if (settlement is not null) RemoteDeliverySettlementStore.Advance(
            folder,
            settlement,
            RemoteDeliverySettlementStage.LaneSettled,
            integrationOutcome,
            integrationDetail);

        _logger.LogInformation(
            "auto-review-delivery-resumed project={Project} job={JobId} attempt={AttemptId} action={Action} reason={Reason} integration={Integration} source={Source}",
            task.ProjectName, task.Id, review.AttemptId, decision.Action, decision.Reason,
            integrationOutcome ?? "none", source);
        return new AutoReviewResumeOutcome(
            decision.Action, decision.Reason, Resumed: true, integrationOutcome);
    }

    internal static RemoteDeliveryIntegrationRequest BuildIntegrationRequest(
        TaskInfo task,
        RemoteDeliverySettlementRecord settlement,
        ReviewAttemptDto review,
        ProjectSettingsService settings, bool monolithOwned)
        => new(
            task.ProjectName,
            task.Id,
            task.FolderPath,
            task.WatchPath,
            string.IsNullOrWhiteSpace(settlement.IntegrationBranch)
                ? TaskIntegrationBranch.Resolve(task, settings.Get(task.ProjectName).IntegrationBranch)
                : settlement.IntegrationBranch,
            string.IsNullOrWhiteSpace(settlement.IntegrationStrategy)
                ? settings.Get(task.ProjectName).IntegrationStrategy
                : settlement.IntegrationStrategy,
            string.IsNullOrWhiteSpace(settlement.PipelineType)
                ? PipelineTypes.Resolve(task)
                : settlement.PipelineType,
            settlement.DeliveredAtUtc,
            settlement.ReviewAttemptId,
            review.Subject.ExpectedResultSha,
            MonolithOwnedResume: monolithOwned);

    /// <summary>
    /// Git-derived integration verdict for one card. Never throws: an
    /// unavailable repository reads as "not merged", which at worst re-enters
    /// the idempotent integration path instead of skipping a real transition.
    /// </summary>
    private string? ReadIntegrationStatus(TaskInfo task)
    {
        try
        {
            return _integrationStatus.BuildLookup([task]).Values.FirstOrDefault()?.Status;
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "AutoReviewDeliveryResumeService: integration verdict is best-effort");
            return null;
        }
    }

    private string? CanonicalKey(TaskInfo task)
    {
        var keys = new[] { task.Key, task.TaskKey, task.Id }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return keys.FirstOrDefault(key =>
                   _authority.GetTaskProjection(key).CurrentReviewAttempt is not null)
               ?? keys.FirstOrDefault();
    }
}
