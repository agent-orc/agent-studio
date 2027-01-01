using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Runner;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>Why a requested retry could not start.</summary>
public enum GateEnvironmentRetryStatus
{
    /// <summary>The integration replay ran; <see cref="GateEnvironmentRetryResult.Outcome"/> carries its verdict.</summary>
    Replayed,
    Queued,

    /// <summary>The card is not in a gate-environment retry state.</summary>
    NotApplicable,

    /// <summary>The card's current delivery SHA has no reusable review admission.</summary>
    NoPassedReview,

    /// <summary>Another replay for the same card is already running.</summary>
    AlreadyRunning,
}

/// <summary>
/// Reads historical continuation receipts. These remain readable for older
/// engine facts; host faults no longer authorize a product continuation.
/// </summary>
public static class GateEnvironmentContinuationRounds
{
    private const string Source = "gate-environment-continuation";

    public static int CountPriorRounds(IEnumerable<TimelineEvent> entries, string deliverySha)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(deliverySha);
        return entries.Count(entry =>
            entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
            && entry.Details?.GetValueOrDefault("source") == Source
            && string.Equals(entry.Details.GetValueOrDefault("deliverySha"),
                deliverySha, StringComparison.OrdinalIgnoreCase));
    }
}

/// <param name="DeliverySha">Delivery SHA whose review clearance was reused.</param>
/// <param name="Rung">
/// 1-based ladder rung this replay spent, or 0 for an operator replay, which
/// restarts the ladder instead of occupying a rung in it.
/// </param>
/// <param name="Code">
/// The <see cref="GateEnvironmentRetryReasons"/> slug the policy decided on, so
/// a refusal names the rule that refused it instead of a generic category.
/// </param>
/// <param name="ComparedDeliverySha">Full SHA used to find a matching review attempt.</param>
/// <param name="LatestAttempt">Latest review for that SHA, or null when none was found or consulted.</param>
public sealed record GateEnvironmentRetryResult(
    GateEnvironmentRetryStatus Status,
    string Reason,
    string? DeliverySha = null,
    string? IntegrationBranch = null,
    int Rung = 0,
    MergeIntoIntegrationOutcome? Outcome = null,
    string? Code = null,
    string? ComparedDeliverySha = null,
    GateEnvironmentReviewAttempt? LatestAttempt = null,
    string? PostStepParkReason = null,
    GateEnvironmentAdmissionReceipt? AdmissionReceipt = null,
    string ReplayState = "refused",
    string? RepairTaskKey = null,
    string? RepairTaskState = null,
    string? ReplayId = null)
{
    /// <summary>
    /// The replay landed the delivery and no post-step (a concept card's
    /// Dossier placement or concept review) parked it.
    /// </summary>
    public bool Integrated => Status == GateEnvironmentRetryStatus.Replayed
        && Outcome?.IsSuccessfulIntegration() == true
        && string.IsNullOrWhiteSpace(PostStepParkReason);
}

public sealed record GateEnvironmentReviewAttempt(
    string Id,
    ReviewTerminalOutcome? Outcome,
    DateTime? TerminalAt);

public sealed record GateEnvironmentAdmissionReceipt(
    string ReviewAttemptId,
    string Disposition,
    string IntegrationBranch,
    string? DecisionRunId = null,
    string? FollowUpTaskKey = null,
    string? Reason = null);

internal sealed record GateEnvironmentReviewLookup(
    bool Passed,
    GateEnvironmentReviewAttempt? LatestAttempt,
    string? FailureReason = null,
    GateEnvironmentAdmissionReceipt? Receipt = null,
    string? RefusalCode = null);

/// <summary>Counters of one sweep, published for logging and tests.</summary>
public sealed record GateEnvironmentRetrySweep(
    int Candidates,
    int Retried,
    int Waiting,
    int Parked);

/// <summary>
/// Bounded automatic recovery from a gate environment failure (AGT-2824).
/// <para>
/// A gate environment failure rolls the merge back and leaves the card in Human
/// Review saying it "will be retried", but until this service existed nothing
/// did: the accepted-integration backstop only re-drives accepted cards, and the
/// acceptance rail only reacts to <c>conflict-skipped</c>, which CAC-18
/// deliberately keeps this failure out of. The only operator path left was a
/// full new remote review for a delivery whose review had already passed.
/// </para>
/// <para>
/// This service replays the integration alone. It never creates a review
/// attempt: it verifies the admission for the current delivery and target, or
/// the legacy <c>Pass</c> in attempt authority, and then re-runs
/// <see cref="MergeIntoDevelopRunner"/> against that same SHA. Scheduling,
/// bounds, and parking are decided by the AI Operator in the Orchestrator
/// Engine (AGT-3060); this class owns only the reads, the serialization, and
/// the writes of each receipt.
/// </para>
/// </summary>
public sealed class GateEnvironmentRetryService : AgentStudio.Runner.IAiOperatorEffect
{
    private const string VerifiedHostRepairKey = "verifiedHostRepair";

    private static readonly JsonSerializerOptions AdmissionJson = new(JsonSerializerDefaults.Web);
    private readonly TaskScannerService _scanner;
    private readonly ProjectSettingsService _settings;
    private readonly TaskIntegrationStatusService _integrationStatus;
    private readonly PipelineExecutionLog _pipelineLog;
    private readonly MergeIntoDevelopRunner _runner;
    private readonly TimelineLog _timeline;
    private readonly AttemptAuthorityService _authority;
    private readonly TaskProvenanceService _provenance;
    private readonly IConfiguration _configuration;
    private readonly ILogger<GateEnvironmentRetryService> _logger;
    private readonly TimeProvider _time;
    private readonly TaskMutationService? _mutations;
    private readonly AgentStudio.Runner.AiOperatorDecisionGateway _decisions;
    private readonly TaskTransitionService? _transitions;
    private readonly GateHostOutageMonitor? _hostHealth;
    private readonly ConceptDeliveryPostSteps? _conceptDelivery;
    // Resolving the store lazily avoids the store/applier/decision-effect cycle.
    private readonly IServiceProvider? _services;

    // One replay per card at a time. A sweep rung and the operator action run
    // the same merge against the same branch, so letting both in would spend two
    // rungs on one host fault and race two merges into one integration branch.
    private readonly ConcurrentDictionary<string, byte> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public GateEnvironmentRetryService(
        TaskScannerService scanner,
        ProjectSettingsService settings,
        TaskIntegrationStatusService integrationStatus,
        PipelineExecutionLog pipelineLog,
        MergeIntoDevelopRunner runner,
        TimelineLog timeline,
        AttemptAuthorityService authority,
        TaskProvenanceService provenance,
        IConfiguration configuration,
        ILogger<GateEnvironmentRetryService> logger,
        TimeProvider? time = null,
        TaskRunnerService? continuations = null,
        AgentStudio.Runner.AiOperatorDecisionGateway? decisions = null,
        TaskTransitionService? transitions = null,
        GateHostOutageMonitor? hostHealth = null,
        ConceptDeliveryPostSteps? conceptDelivery = null,
        TaskMutationService? mutations = null,
        IServiceProvider? services = null)
    {
        _scanner = scanner;
        _settings = settings;
        _integrationStatus = integrationStatus;
        _pipelineLog = pipelineLog;
        _runner = runner;
        _timeline = timeline;
        _authority = authority;
        _provenance = provenance;
        _configuration = configuration;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _mutations = mutations;
        _decisions = decisions ?? AgentStudio.Runner.AiOperatorDecisionGateway.ForTestHost(configuration);
        _transitions = transitions;
        _hostHealth = hostHealth;
        _conceptDelivery = conceptDelivery;
        _services = services;
    }

    internal bool IsReplayInFlight(TaskInfo job) => _inFlight.ContainsKey(job.TaskKey);

    public string Decider => AiOperatorDeciders.GateEnvironmentRetry;

    public GateEnvironmentRetryOptions Options
        => GateEnvironmentRetryOptions.FromConfiguration(_configuration);

    /// <summary>
    /// One bounded ladder sweep over the delivered lanes. Never throws: a single
    /// unhealthy card must not stop the others from being retried.
    /// </summary>
    public async Task<GateEnvironmentRetrySweep> RunOnceAsync(CancellationToken ct = default)
    {
        var options = Options;
        // AGT-5438: disabled retries still end a gate host wait, whose replay is
        // then refused for good. Nothing else runs while they are disabled.
        await ResumeHostWaitsAsync(ct).ConfigureAwait(false);
        if (!options.Enabled) return new GateEnvironmentRetrySweep(0, 0, 0, 0);
        var recoveredHosts = await ReconcileHostRepairsAsync(ct).ConfigureAwait(false);
        await ReturnTransportEscalationsAsync(ct).ConfigureAwait(false);
        // AGT-3792: a replay cannot reach an unreachable gate host; it would
        // only spend a rung. The ladder waits for the outage probe.
        if (_hostHealth?.HoldsGateReplay == true) return new GateEnvironmentRetrySweep(0, 0, 0, 0);

        var jobs = _scanner.ScanAllAutomationJobs()
            .Where(job => GateEnvironmentRetryFactsReader.Lanes.Contains(job.State))
            .OrderBy(job => job.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(job => job.EnteredLaneAt)
            .ThenBy(job => job.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (jobs.Count == 0) return new GateEnvironmentRetrySweep(0, 0, 0, 0);

        // Preserve custody order even when the cards entered their lanes in a different order.
        var recoveryOrder = recoveredHosts.SelectMany(item => item.Host.HeldDeliveries
                .Select((identity, index) => (path: item.Path, identity, index)))
            .ToLookup(item => (item.path, item.identity), item => item.index);
        jobs = jobs.OrderBy(job => recoveryOrder[(job.WatchPath, DeliveryIdentity(job,
            ReviewSubjectStore.Read(job.FolderPath)))].DefaultIfEmpty(int.MaxValue).Min()).ToList();
        var pendingRecoveryHosts = new HashSet<(string Path, string Host, string Fingerprint)>();
        var statusByKey = _integrationStatus.BuildLookup(jobs);
        var candidates = 0;
        var retried = 0;
        var waiting = 0;
        var parked = 0;

        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            if (!_settings.Get(job.ProjectName).AutomaticFailureContinuationsEnabled) continue;
            try
            {
                statusByKey.TryGetValue(job.TaskKey, out var status);
                // Trigger signal only: a card without a gate-environment failure
                // raises no occurrence. The AI Operator decides the ladder.
                if (!GateEnvironmentRetryFactsReader.IsGateEnvironmentFailure(status)
                    && !GateEnvironmentRetryFactsReader.IsGateEvidenceFailure(status)) continue;
                var evaluation = Evaluate(job, status, options);
                if (MonolithTransitionAdapter.GateEnvironmentRetryPolicyOperatorReplayRefusal(evaluation.Facts) is { } refusal)
                {
                    LogRefusal(job, evaluation, refusal);
                    continue;
                }

                var recovery = evaluation.Host is { Quarantined: false } recoveredHost
                    && evaluation.Facts.HostRepairSucceeded
                    && (!evaluation.Facts.HostRecoverySpent || evaluation.Facts.HostReplayReserved)
                    ? (job.WatchPath, recoveredHost.Host, recoveredHost.Fingerprint) : default;
                if (recovery != default && (!recoveryOrder.Contains((job.WatchPath, DeliveryIdentity(job, evaluation.Subject)))
                    || !pendingRecoveryHosts.Add(recovery))) continue;
                candidates++;
                var payload = new AiOperatorDecisionPayload(Decider,
                    EvaluationSubjectKey(evaluation),
                    GateEnvironmentRetry: OperatorFacts(job, evaluation));
                var submission = _decisions.Submit(new AgentStudio.Runner.AiOperatorDecisionRequest(
                    job.ProjectName, job.Id, job.State, payload, options.SweepInterval));
                if (submission.MonolithDecision is not { } decision)
                {
                    waiting++;
                    continue;
                }
                switch (await ApplyDecisionAsync(job, evaluation, decision, ct).ConfigureAwait(false))
                {
                    case GateEnvironmentRetryAction.Wait:
                        waiting++;
                        break;
                    case GateEnvironmentRetryAction.Park:
                        parked++;
                        break;
                    case GateEnvironmentRetryAction.Retry:
                        retried++;
                        if (recovery != default) pendingRecoveryHosts.Remove(recovery);
                        break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "gate-environment-retry item failed project={Project} job={JobId}",
                    job.ProjectName,
                    job.Id);
            }
        }

        if (retried > 0 || parked > 0)
        {
            _logger.LogInformation(
                "gate-environment-retry sweep candidates={Candidates} retried={Retried} waiting={Waiting} parked={Parked}",
                candidates,
                retried,
                waiting,
                parked);
        }
        return new GateEnvironmentRetrySweep(candidates, retried, waiting, parked);
    }

    /// <summary>
    /// The explicit "Retry integration" operator action. Same semantics as a
    /// ladder rung - the passed review for the unchanged delivery SHA is reused
    /// and no review attempt is created - but it ignores the remaining backoff,
    /// while the host/fingerprint budget remains authoritative. The operator's
    /// delivery ledger can restart, but an exhausted host fault waits for its
    /// separate repair and cannot gain new rungs from a button or result SHA.
    /// <para>
    /// The button overrides the ladder's <em>timing</em>, never its
    /// <em>eligibility</em>: the very same <see cref="GateEnvironmentRetryPolicy"/>
    /// evaluation the sweep uses decides whether there is anything to replay,
    /// and every <see cref="GateEnvironmentRetryAction.Ignore"/> is honoured.
    /// Replaying past <c>acceptance-integration-in-flight</c>, for instance,
    /// would race a second merge against the acceptance transaction that is
    /// already driving this card into the integration branch.
    /// </para>
    /// </summary>
    public Task<GateEnvironmentRetryResult> RetryNowAsync(
        TaskInfo job,
        CancellationToken ct = default,
        string? operatorActor = null)
        => RequestRetryAsync(job, operatorActor, ct);

    internal Task<GateEnvironmentRetryResult> QueueOperatorRetryAsync(
        TaskInfo job,
        string? operatorActor,
        TaskTransitionService transitions,
        CancellationToken applicationStopping)
        => RequestRetryAsync(job, operatorActor, applicationStopping, transitions);

    private async Task<GateEnvironmentRetryResult> RequestRetryAsync(
        TaskInfo job,
        string? operatorActor,
        CancellationToken ct,
        TaskTransitionService? backgroundTransitions = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        // The guard is taken before anything is read. A replay already in flight
        // has merged into the integration branch and not yet run its gate, so the
        // card's integration verdict is mid-transaction; deciding from it would
        // answer "nothing to retry" for a card that is being retried right now.
        if (!_inFlight.TryAdd(job.TaskKey, 0))
        {
            var branch = TaskIntegrationBranch.Resolve(job, _settings.Get(job.ProjectName).IntegrationBranch);
            var review = ReadReviewAdmission(job, ReviewSubjectStore.Read(job.FolderPath), branch);
            return new GateEnvironmentRetryResult(
                GateEnvironmentRetryStatus.AlreadyRunning,
                "A gate-environment integration retry for this task is already running.",
                Code: GateEnvironmentRetryReasons.AlreadyRunning,
                LatestAttempt: review.LatestAttempt, AdmissionReceipt: review.Receipt, ReplayState: "running");
        }

        var handedOff = false;
        try
        {
            // Admission still records a queued replay during shutdown. Recovery
            // reconciliation can wait for the next sweep once shutdown begins.
            if (!ct.IsCancellationRequested)
                await ReconcileHostRepairsAsync(job.WatchPath, CancellationToken.None).ConfigureAwait(false);
            var status = backgroundTransitions is null
                ? _integrationStatus.BuildLookup([job]).GetValueOrDefault(job.TaskKey)
                : _integrationStatus.ReadForRetryAdmission(job);
            var evaluation = Evaluate(job, status, Options);
            // The operator intent overrides the ladder's timing; the authority
            // only validates that there is something to replay, and the sweep
            // and the button must agree about that.
            if (MonolithTransitionAdapter.GateEnvironmentRetryPolicyOperatorReplayRefusal(
                    evaluation.Facts with { OperatorRequest = true }) is { } refusal)
            {
                var review = evaluation.ReviewLookup.LatestAttempt is not null || evaluation.ReviewLookup.FailureReason is not null
                    ? evaluation.ReviewLookup
                    : ReadReviewAdmission(job, evaluation.Subject, evaluation.IntegrationBranch);
                return Refused(evaluation with { ReviewLookup = review }, refusal,
                    IntegrationStatuses.IsMerged(status?.Status) ? "settled" : "refused");
            }

            var catalogRetry = GateEnvironmentRetryFactsReader.IsRuntimeCatalogRetry(status);
            if (backgroundTransitions is null)
                return await ExecuteOperatorReplayAsync(job, evaluation, catalogRetry, operatorActor, ct)
                    .ConfigureAwait(false);

            var replayId = evaluation.Reservation?.Id ?? Guid.NewGuid().ToString("N");
            var attribution = OperatorActorScope.Current;
            // The singleton owns the card guard and the work after admission.
            // Schedule even during shutdown so the worker can release the guard.
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(async () =>
                {
                    using var actorScope = OperatorActorScope.Enter(attribution);
                    await RunQueuedReplayAsync(
                        job, evaluation, catalogRetry, replayId, operatorActor, backgroundTransitions, ct)
                        .ConfigureAwait(false);
                });
            handedOff = true;
            return new(GateEnvironmentRetryStatus.Queued,
                "Integration retry queued. Follow the result in the card timeline.",
                evaluation.DeliverySha, evaluation.IntegrationBranch, LatestAttempt: evaluation.ReviewLookup.LatestAttempt,
                AdmissionReceipt: evaluation.ReviewLookup.Receipt, ReplayState: "queued", ReplayId: replayId);
        }
        finally
        {
            if (!handedOff) _inFlight.TryRemove(job.TaskKey, out _);
        }
    }

    private async Task<GateEnvironmentRetryResult> ExecuteOperatorReplayAsync(
        TaskInfo job, GateEnvironmentRetryEvaluation evaluation, bool catalogRetry,
        string? operatorActor, CancellationToken ct, string? replayId = null)
    {
        ct.ThrowIfCancellationRequested();
        if (catalogRetry)
            return await RetryRuntimeCatalogAsync(job, evaluation, operatorActor, ct, replayId).ConfigureAwait(false);

        var replay = await ReplayAsync(job, evaluation, GateEnvironmentRetrySources.Operator, ct, replayId)
            .ConfigureAwait(false);
        // "Repair the gate transport, then retry the gate": the retry the
        // escalation asked for returns the card as the recovery replay does.
        if (replay.Status == GateEnvironmentRetryStatus.Replayed
            && job.State == TaskStates.Escalated && EscalatedByTransport(job))
            await ReturnToLaneAsync(job, replay, GateEnvironmentRetrySources.Operator, ct).ConfigureAwait(false);
        return replay;
    }

    private async Task RunQueuedReplayAsync(
        TaskInfo job, GateEnvironmentRetryEvaluation evaluation, bool catalogRetry, string replayId,
        string? operatorActor, TaskTransitionService transitions, CancellationToken ct)
    {
        try
        {
            var result = await ExecuteOperatorReplayAsync(job, evaluation, catalogRetry, operatorActor, ct, replayId)
                .ConfigureAwait(false);
            if (result.Integrated && job.State == TaskStates.Escalated && !catalogRetry)
                await transitions.MoveAsync(job.Id, TaskStates.HumanReview, job.WatchPath, ct,
                    cause: operatorActor,
                    reason: "Retry integration merged the reviewed delivery; the card returns to Human Review.",
                    expectedSourceState: TaskStates.Escalated,
                    transitionCause: LaneChangeCauses.OperatorMove,
                    transitionDetail: "integration-retry").ConfigureAwait(false);

            if (catalogRetry || result.Status != GateEnvironmentRetryStatus.Replayed)
                RecordQueuedReplayOutcome(job, evaluation, replayId, result.Integrated, result.Reason, result.Code,
                    result.Status == GateEnvironmentRetryStatus.Replayed ? "settled" : "refused");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RecordQueuedReplayOutcome(job, evaluation, replayId, false,
                "Studio stopped during the integration retry.", "shutdown", "interrupted");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "integration-retry failed project={Project} job={JobId} replay={ReplayId}",
                job.ProjectName, job.Id, replayId);
            RecordQueuedReplayOutcome(job, evaluation, replayId, false,
                "The integration retry could not be completed.", null, "interrupted");
        }
        finally
        {
            _inFlight.TryRemove(job.TaskKey, out _);
        }
    }

    private void RecordQueuedReplayOutcome(
        TaskInfo job, GateEnvironmentRetryEvaluation evaluation, string replayId, bool integrated,
        string reason, string? code, string replayState)
    {
        if (_scanner.FindJob(job.Id, job.WatchPath) is not { } current) return;
        var details = AdmissionDetails(evaluation, replayState);
        details[GateEnvironmentRetryReceipts.ReplayIdKey] = replayId;
        details[GateEnvironmentRetryReceipts.SourceKey] = GateEnvironmentRetrySources.Operator;
        details[GateEnvironmentRetryReceipts.DeliveryShaKey] = evaluation.DeliverySha!;
        if (code is not null) details["code"] = code;
        _timeline.Append(current.FolderPath, new TimelineEvent
        {
            Ts = _time.GetUtcNow().UtcDateTime,
            Kind = integrated ? TimelineEventKinds.IntegrationSucceeded : TimelineEventKinds.IntegrationFailed,
            Actor = TimelineActors.System,
            Summary = reason,
            Details = details,
        }, entry => IsSettledReplayReceipt(entry, replayId));
    }

    private async Task<GateEnvironmentRetryResult> RetryRuntimeCatalogAsync(
        TaskInfo job, GateEnvironmentRetryEvaluation evaluation, string? operatorActor, CancellationToken ct, string? replayId)
    {
        if (_services?.GetService<RemoteDeliveryIntegrationCoordinator>() is not { } integration
            || _scanner.FindJob(job.Id, job.WatchPath) is not { } current
            || current.State != job.State || current.FolderPath != job.FolderPath)
            return Refused(evaluation, GateEnvironmentRetryReasons.ReplayChanged);

        var status = _integrationStatus.BuildLookup([current]).GetValueOrDefault(current.TaskKey);
        var fresh = Evaluate(current, status, Options);
        if (!GateEnvironmentRetryFactsReader.IsRuntimeCatalogRetry(status)
            || fresh.DeliverySha != evaluation.DeliverySha)
            return Refused(fresh, GateEnvironmentRetryReasons.ReplayChanged);
        if (MonolithTransitionAdapter.GateEnvironmentRetryPolicyOperatorReplayRefusal(
                fresh.Facts with { OperatorRequest = true }) is { } refusal)
            return Refused(fresh, refusal);

        var reviewId = fresh.ReviewLookup.Receipt?.ReviewAttemptId ?? fresh.ReviewLookup.LatestAttempt?.Id;
        if (reviewId is null || _authority.GetReview(reviewId) is not { } review
            || !_authority.IsReviewedDeliveryCurrent(reviewId))
            return Refused(fresh, GateEnvironmentRetryReasons.ReplayChanged);

        ct.ThrowIfCancellationRequested();
        if (replayId is not null && !GateEnvironmentRetryReceipts.RecordRetry(
                _timeline, current.FolderPath, fresh.DeliverySha!, GateEnvironmentRetrySources.Operator, 0,
                "Retrying publication of the reviewed delivery after a runtime catalog refusal.",
                AdmissionDetails(fresh, "started"), replayId))
            return Refused(fresh, GateEnvironmentRetryReasons.ReplayReceiptUnavailable);

        var settlement = RemoteDeliverySettlementStore.Read(job.FolderPath);
        var owned = integration.HoldsDelivery(job.ProjectName, job.Id)
            || fresh.ReviewLookup.Receipt?.DecisionRunId is { } runId
                && _services.GetService<MonolithOrchestrationStore>()?.Get(runId)?.Status == "applying";
        if (!owned && job.State == TaskStates.AutoReview
            && RemoteDeliverySettlementStore.MatchesAttempt(settlement, reviewId)
            && settlement is { ShouldIntegrate: true, Stage: >= RemoteDeliverySettlementStage.IntegrationSettled })
        {
            settlement = RemoteDeliverySettlementStore.ReopenForRetry(job.FolderPath, settlement);
            if (settlement is null) return Refused(fresh, GateEnvironmentRetryReasons.ReplayChanged);
        }
        var request = RemoteDeliverySettlementStore.MatchesAttempt(settlement, reviewId)
            ? AutoReviewDeliveryResumeService.BuildIntegrationRequest(job, settlement!, review, _settings,
                monolithOwned: false)
            : new RemoteDeliveryIntegrationRequest(job.ProjectName, job.Id, job.FolderPath, job.WatchPath,
                fresh.IntegrationBranch, fresh.IntegrationStrategy, PipelineTypes.Resolve(job),
                fresh.Subject!.CompletedAtUtc, reviewId, fresh.DeliverySha);
        var replay = integration.EnqueueAsync(request with { CatalogRetrySourceLane = job.State },
            discardCompletedReplay: !owned);
        return await FinishCatalogRetryAsync(job, fresh, replay, owned, reviewId, operatorActor, ct).ConfigureAwait(false);
    }

    private async Task<GateEnvironmentRetryResult> FinishCatalogRetryAsync(
        TaskInfo job, GateEnvironmentRetryEvaluation evaluation, Task<MergeIntoIntegrationResult> replay,
        bool owned, string reviewId, string? operatorActor, CancellationToken ct)
    {
        try
        {
            var result = await replay.WaitAsync(ct).ConfigureAwait(false);
            // AGT-5487: a delivery whose card left its lane has no result to record.
            if (!owned && result.FailureCode != AcceptedIntegrationFailureCodes.CardLeftLane
                && _transitions is not null && _authority.GetReview(reviewId) is { } review
                && _authority.IsReviewedDeliveryCurrent(reviewId)
                && _scanner.FindJob(job.Id, job.WatchPath) is { } current && current.State == job.State)
            {
                var settlement = RemoteDeliverySettlementStore.Read(current.FolderPath);
                if (RemoteDeliverySettlementStore.MatchesAttempt(settlement, reviewId))
                    settlement = RemoteDeliverySettlementStore.RecordIntegration(current.FolderPath, settlement!,
                        result.Outcome.ToString(), RemoteDeliveryParkReason.For(result));
                else
                    settlement = null;
                var target = result.Outcome.IsSuccessfulIntegration() && result.PostStepParkReason is null
                    ? TaskStates.HumanReview
                    : RemoteDeliveryParkReason.ReviewLane(result.Outcome.ToString(), current.State);
                if (target != current.State)
                {
                    var moved = await _transitions.MoveAsync(job.Id, target, job.WatchPath, ct,
                        cause: operatorActor, reason: RemoteDeliveryParkReason.For(result) ?? "Retry integration published the reviewed delivery.",
                        expectedSourceState: current.State, suppressProductExecution: true,
                        authorityWrite: new AttemptWriteReference(reviewId, review.LastFence, review.AuthorityEpoch,
                            $"lane:catalog-retry:{reviewId}:{current.EnteredLaneAt.Ticks}:{target}"),
                        transitionCause: target == TaskStates.Escalated ? LaneChangeCauses.Escalated : LaneChangeCauses.OperatorMove)
                        .ConfigureAwait(false);
                    if (moved.Status == MoveJobStatus.Success && settlement is not null)
                        RemoteDeliverySettlementStore.Advance(moved.NewFolderPath ?? current.FolderPath,
                            settlement, RemoteDeliverySettlementStage.LaneSettled);
                }
            }
            var reason = RemoteDeliveryParkReason.For(result) ?? result.Error
                ?? (result.Outcome.IsSuccessfulIntegration() ? "Reviewed delivery published."
                    : $"Publication replay ended with outcome {result.Outcome}.");
            return new(GateEnvironmentRetryStatus.Replayed, reason,
                evaluation.DeliverySha, evaluation.IntegrationBranch, Outcome: result.Outcome,
                LatestAttempt: evaluation.ReviewLookup.LatestAttempt, PostStepParkReason: result.PostStepParkReason,
                Code: result.FailureCode,
                AdmissionReceipt: evaluation.ReviewLookup.Receipt, ReplayState: "settled");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "runtime-catalog-retry failed project={Project} job={JobId}", job.ProjectName, job.Id);
            return new(GateEnvironmentRetryStatus.Replayed, "The publication replay could not be completed.",
                evaluation.DeliverySha, evaluation.IntegrationBranch, Outcome: MergeIntoIntegrationOutcome.Error,
                LatestAttempt: evaluation.ReviewLookup.LatestAttempt, AdmissionReceipt: evaluation.ReviewLookup.Receipt,
                ReplayState: "settled");
        }
    }

    /// <summary>
    /// Replays current transport waits in park order after the monitor confirms
    /// reachability. Re-reading the receipt under the existing replay guard
    /// keeps a settled or superseded delivery from being replayed again. A
    /// refused replay is recorded on the wait, and a final refusal ends it.
    /// </summary>
    private async Task<int> ResumeHostWaitsAsync(CancellationToken ct)
    {
        if (_hostHealth is null || _hostHealth.Current is not null) return 0;
        var waiting = _scanner.ScanAllAutomationJobs()
            .Where(job => job.State == TaskStates.AutoReview && job.PendingIntent is null)
            .Select(job => (Job: job, Wait: GateFailureRouter.ReadHostWait(job, _integrationStatus.ReadLatestMergeStep(job))))
            .Where(item => item.Wait is not null)
            .OrderBy(item => item.Wait!.RoutedAt)
            .ThenBy(item => item.Job.TaskKey, StringComparer.Ordinal)
            .ToArray();
        var resumed = 0;
        foreach (var (job, wait) in waiting)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!await _hostHealth.ConfirmReachableSinceAsync(wait!.Route!.GateHostOutageSinceUtc!.Value, ct)
                        .ConfigureAwait(false)) break;
                if (await ReplayTransportAsync(job, ct, wait).ConfigureAwait(false)) resumed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "gate-host-wait replay failed project={Project} job={JobId}", job.ProjectName, job.Id);
            }
        }
        return resumed;
    }

    /// <summary>
    /// AGT-3792: a card the merge gate escalated as <c>gate-environment-exhausted</c>
    /// because of the gate transport asked for "repair the gate transport,
    /// then retry the gate". Once the gate host answered after the escalation,
    /// this is that retry: the integration is replayed with the passed review
    /// (restarting the bounded ladder), and the card returns to the lane it was
    /// escalated from, where the delivery chain takes the new verdict. A card
    /// escalated for any other gate failure is left alone.
    /// </summary>
    public async Task<int> ReturnTransportEscalationsAsync(CancellationToken ct = default)
    {
        if (_hostHealth is null || _transitions is null) return 0;
        var escalated = _scanner.ScanAllAutomationJobs()
            .Where(job => job.State == TaskStates.Escalated && EscalatedByTransport(job))
            .OrderBy(job => job.EnteredLaneAt)
            .ToList();
        var returned = 0;
        foreach (var job in escalated)
        {
            ct.ThrowIfCancellationRequested();
            var escalatedAt = AsOffset(job.EnteredLaneAt) ?? _time.GetUtcNow();
            // Without an answer from the host since this escalation, none of the later ones returns either.
            if (!await _hostHealth.ConfirmReachableSinceAsync(escalatedAt, ct).ConfigureAwait(false)) break;
            if (!_hostHealth.ReturnsTransportEscalation(escalatedAt)) continue;
            try
            {
                if (await ReplayTransportAsync(job, ct).ConfigureAwait(false)) returned++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "gate-transport-recovery failed project={Project} job={JobId}",
                    job.ProjectName, job.Id);
            }
        }
        return returned;
    }

    /// <summary>
    /// The escalation parked the card on a transport failure of its merge gate.
    /// The triage receipt names the class; the park reason the card carries
    /// names it too, so a receipt a later routing replaced does not hide it.
    /// </summary>
    internal static bool EscalatedByTransport(TaskInfo job)
        => job.ParkedBlocker?.BlockerType == GateFailureParkCategories.EnvironmentExhausted
           && (GateFailureRouter.ReadReceipt(job.FolderPath) is { Triage.Kind: GateEnvironmentKinds.Transport }
               || job.ParkedBlocker.Reason?.Contains(TransportParkClass, StringComparison.Ordinal) == true);

    private static readonly string TransportParkClass =
        $"Merge gate class {GateFailureClasses.Environment}/{GateEnvironmentKinds.Transport} ";

    private async Task<bool> ReplayTransportAsync(TaskInfo job, CancellationToken ct,
        GateFailureTriageReceipt? wait = null)
    {
        if (!_inFlight.TryAdd(job.TaskKey, 0)) return false;
        GateEnvironmentRetryResult replay;
        try
        {
            if (wait is not null)
            {
                var current = _scanner.FindJob(job.Id, job.WatchPath);
                if (_hostHealth?.Current is not null || current is null || current.State != TaskStates.AutoReview
                    || current.PendingIntent is not null || current.EnteredLaneAt != job.EnteredLaneAt
                    || GateFailureRouter.ReadHostWait(current, _integrationStatus.ReadLatestMergeStep(current)) is not { } liveWait
                    || liveWait.LogName != wait.LogName || liveWait.DeliverySha != wait.DeliverySha
                    || liveWait.MergeCompletedAt != wait.MergeCompletedAt || liveWait.Route != wait.Route)
                    return false;
                job = current;
                wait = liveWait;
            }
            var status = _integrationStatus.BuildLookup([job]).GetValueOrDefault(job.TaskKey);
            if (wait is not null && !GateEnvironmentRetryFactsReader.IsTransportFailure(status)) return false;
            // Judged as the Auto Review card it returns as: the integrating phase
            // an escalated card keeps is no running acceptance. A merge that is
            // really running still holds the replay back through its gate journal.
            var evaluation = Evaluate(job with { State = TaskStates.AutoReview }, status, Options);
            if (MonolithTransitionAdapter.GateEnvironmentRetryPolicyOperatorReplayRefusal(evaluation.Facts) is { } refusal)
            {
                LogRefusal(job, evaluation, refusal);
                if (wait is not null)
                    GateFailureRouter.RecordReplayRefusal(job.FolderPath, wait,
                        MonolithTransitionAdapter.GateEnvironmentRetryPolicyRefusalKind(refusal) == GateReplayRefusalKind.Final,
                        Refused(evaluation, refusal).Reason!, _time.GetUtcNow().UtcDateTime);
                return false;
            }
            var replayId = wait is null ? null : $"host-wait:{wait.RoutedAt.Ticks}:{wait.MergeCompletedAt?.Ticks}";
            replay = await ReplayAsync(job, evaluation, GateEnvironmentRetrySources.TransportRecovered, ct, replayId)
                .ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(job.TaskKey, out _);
        }
        return replay.Status == GateEnvironmentRetryStatus.Replayed
            && (wait is not null || await ReturnToLaneAsync(job, replay, GateEnvironmentRetrySources.TransportRecovered, ct)
            .ConfigureAwait(false));
    }

    /// <summary>
    /// Returns a card the gate transport escalated to the lane it was escalated
    /// from, after its integration was replayed with the passed review. The
    /// delivery chain takes the replayed merge verdict there as usual, so a red
    /// gate on the replay is routed like any other.
    /// </summary>
    private async Task<bool> ReturnToLaneAsync(
        TaskInfo job, GateEnvironmentRetryResult replay, string source, CancellationToken ct, string? opening = null)
    {
        if (_transitions is null) return false;
        // The replay met the outage again: the card waits for the next recovery.
        if (_hostHealth?.Current is not null) return false;

        var current = _scanner.FindJob(job.Id, job.WatchPath);
        if (current is null || current.State != TaskStates.Escalated) return false;
        var target = LaneBeforeEscalation(current) ?? TaskStates.AutoReview;
        opening ??= source == GateEnvironmentRetrySources.Operator
            ? "The operator retried the integration after the gate transport failure."
            : "The gate transport answers again.";
        var reason = $"{opening} The integration was replayed with the passed review "
            + $"({replay.Outcome?.ToString() ?? "no verdict"}) and the card returned to "
            + $"{TaskStates.DisplayName(target)}, where its merge verdict is taken as usual.";
        var moved = await _transitions.MoveAsync(current.Id, target, current.WatchPath, ct,
            cause: TimelineActors.System,
            reason: reason,
            expectedSourceState: TaskStates.Escalated,
            suppressProductExecution: true,
            transitionCause: LaneChangeCauses.IntegrationRecovery,
            transitionDetail: source).ConfigureAwait(false);
        if (moved.Status != MoveJobStatus.Success)
        {
            _logger.LogWarning(
                "gate-transport-recovery move failed project={Project} job={JobId} target={Target} status={Status} message={Message}",
                current.ProjectName, current.Id, target, moved.Status, moved.Message);
            return false;
        }
        var returnedCard = _scanner.FindJob(current.Id, current.WatchPath) ?? current;
        _timeline.Append(returnedCard.FolderPath, TimelineEventKinds.IntegrationRecoveryQueued, TimelineActors.System,
            reason, details: new Dictionary<string, string>
            {
                ["automatic"] = source == GateEnvironmentRetrySources.Operator ? "false" : "true",
                ["source"] = source,
                ["returnedTo"] = target,
                ["outcome"] = replay.Outcome?.ToString() ?? string.Empty,
                [GateEnvironmentRetryReceipts.DeliveryShaKey] = replay.DeliverySha ?? string.Empty,
            });
        if (target == TaskStates.AutoReview && _scanner.FindJob(current.Id, current.WatchPath) is { } returned)
        {
            // As the delivery chain does: the card is in the integration phase
            // of Auto Review, so an integrated delivery advances to Human Review.
            TaskJsonFile.UpdateField(returned.FolderPath, "phase", LifecyclePhases.Integrating, _logger);
            _scanner.InvalidateCache();
            _scanner.PublishCoreFromKnownFolder(returned.FolderPath);
        }
        _logger.LogInformation(
            "gate-transport-recovery returned project={Project} job={JobId} target={Target} source={Source} outcome={Outcome}",
            current.ProjectName, current.Id, target, source, replay.Outcome);
        return true;
    }

    /// <summary>The lane the card was escalated from, read from its last lane change into Escalated.</summary>
    private string? LaneBeforeEscalation(TaskInfo job)
    {
        var from = _timeline.ReadAll(job.FolderPath)
            .LastOrDefault(entry => entry.Kind == TimelineEventKinds.LaneChanged
                && entry.Details?.GetValueOrDefault("to") == TaskStates.Escalated)
            ?.Details?.GetValueOrDefault("from");
        return from is TaskStates.AutoReview or TaskStates.HumanReview ? from : null;
    }

    /// <summary>
    /// AGT-3060: applies the engine's gate-environment receipt. The facts are
    /// read again; a card whose failure, delivery or spent rungs changed since
    /// the occurrence was frozen is settled without an effect.
    /// </summary>
    public async Task ApplyAsync(AgentStudio.Runner.AiOperatorApplication application, CancellationToken ct)
    {
        var job = _scanner.ScanAllAutomationJobs().FirstOrDefault(candidate =>
            candidate.ProjectName == application.ProjectId
            && (candidate.Id == application.TaskId || candidate.TaskKey == application.TaskId));
        if (job is null || job.State != application.ExpectedSourceState) return;
        await ReconcileHostRepairsAsync(job.WatchPath, ct).ConfigureAwait(false);
        var status = _integrationStatus.BuildLookup([job]).GetValueOrDefault(job.TaskKey);
        var evaluation = Evaluate(job, status, Options);
        if (MonolithTransitionAdapter.GateEnvironmentRetryPolicyOperatorReplayRefusal(evaluation.Facts) is { } refusal)
        {
            LogRefusal(job, evaluation, refusal);
            return;
        }
        if (application.Payload.SubjectKey != EvaluationSubjectKey(evaluation))
            return;
        await ApplyDecisionAsync(job, evaluation, application.Decision, ct).ConfigureAwait(false);
    }

    private async Task<GateEnvironmentRetryAction> ApplyDecisionAsync(TaskInfo job,
        GateEnvironmentRetryEvaluation evaluation, AiOperatorDecision decision, CancellationToken ct)
    {
        if (decision.Effect is not (AiOperatorEffects.ParkIntegration or AiOperatorEffects.ParkAndContinue
            or AiOperatorEffects.ReplayIntegration))
            return GateEnvironmentRetryAction.Wait;
        if (!_inFlight.TryAdd(job.TaskKey, 0)) return GateEnvironmentRetryAction.Ignore;
        try
        {
            if (decision.Effect != AiOperatorEffects.ReplayIntegration)
                return await ParkAsync(job, evaluation, ct).ConfigureAwait(false)
                    ? GateEnvironmentRetryAction.Park : GateEnvironmentRetryAction.Ignore;
            var source = evaluation.Facts.GateEvidenceFailure
                ? GateEnvironmentRetrySources.GateEvidence
                : decision.ReasonCode == GateEnvironmentRetryReasons.HostRecovered
                    ? GateEnvironmentRetryReasons.HostRecovered : GateEnvironmentRetrySources.Sweep;
            var result = await ReplayAsync(job, evaluation, source, ct)
                .ConfigureAwait(false);
            // AGT-5316: the one attempt after a changed subject returns the
            // parked card, so its merge verdict is taken in its lane as usual.
            if (result.Status == GateEnvironmentRetryStatus.Replayed && evaluation.Facts.RunBudgetStop
                && job.State == TaskStates.Escalated)
                await ReturnToLaneAsync(job, result, source, ct,
                    "The integration branch or the gate-run budget changed after the gate used up its budget.")
                    .ConfigureAwait(false);
            return result.Status == GateEnvironmentRetryStatus.Replayed
                ? GateEnvironmentRetryAction.Retry : GateEnvironmentRetryAction.Ignore;
        }
        finally
        {
            _inFlight.TryRemove(job.TaskKey, out _);
        }
    }

    private GateEnvironmentRetryOperatorFacts OperatorFacts(TaskInfo job, GateEnvironmentRetryEvaluation evaluation)
        => new(evaluation.Facts, evaluation.Ledger.Parked && !evaluation.NeedsHostCustody,
            _settings.Get(job.ProjectName).AutomaticFailureContinuationsEnabled,
            evaluation.DeliverySha is null ? 0 : GateEnvironmentContinuationRounds.CountPriorRounds(
                _timeline.ReadAll(job.FolderPath), evaluation.DeliverySha));

    /// <summary>
    /// The facts the ladder needs plus the facts the writes need, read once so
    /// the sweep and the operator action cannot disagree about the same card.
    /// </summary>
    internal GateEnvironmentRetryEvaluation Evaluate(
        TaskInfo job,
        TaskIntegrationStatus? status,
        GateEnvironmentRetryOptions options)
    {
        var subject = ReviewSubjectStore.Read(job.FolderPath);
        var deliverySha = ReviewSubjectStore.IsValidResultSha(subject?.ResultSha)
            ? subject!.ResultSha
            : null;
        var projectSettings = _settings.Get(job.ProjectName);
        var integrationBranch = status?.IntegrationBranch
                                ?? TaskIntegrationBranch.Resolve(job, projectSettings.IntegrationBranch);
        var mergeStep = _integrationStatus.ReadLatestMergeStep(job);
        var ledger = GateEnvironmentRetryReceipts.Read(_timeline, job.FolderPath, deliverySha, mergeStep?.CompletedAt);
        // TaskKey is a path-qualified scanner identity. Attempt authority uses
        // the card's stable public key, as GET /api/attempts/tasks/{key} does.
        var now = _time.GetUtcNow();
        var inFlight = IntegrationGateJournal.Read(job.FolderPath) is not null;
        var withoutReview = GateEnvironmentRetryFactsReader.Facts(
            job,
            status,
            false,
            ledger.AttemptsSpent,
            ledger.LastAttemptAt,
            AsOffset(mergeStep?.CompletedAt ?? mergeStep?.StartedAt),
            options,
            now,
            inFlight) with { EvidenceReplaySpent = ledger.EvidenceReplaySpent };
        // AGT-5316: a used-up run budget replays only once its subject changed.
        var (runBudgetStop, budgetReceipt) = GateRunBudgetStops.Read(
            job.FolderPath, status, deliverySha, mergeStep?.CompletedAt);
        if (runBudgetStop)
            withoutReview = withoutReview with
            {
                RunBudgetStop = true,
                RunBudgetSubjectChanged = GateRunBudgetStops.Changed(budgetReceipt?.RunBudgetSubject,
                    GateRunBudgetStops.Current(status, _configuration, projectSettings.BuildTestGateTimeoutSeconds)),
            };
        // Stale-verdict recovery integrates before requesting its fresh review.
        // Its durable custody must match the authority's exact settled delivery;
        // it grants retry ownership, never a passed review or a green gate.
        var staleRecovery = StaleVerdictRecovery.Read(job);
        if (!withoutReview.GateEvidenceFailure && job.State == TaskStates.AutoReview && subject is not null
            && staleRecovery is { Phase: "waiting-retry" or "integrating" }
            && staleRecovery.Delivery == $"{subject.RunAttemptId}:{deliverySha}")
        {
            var run = _authority.GetTaskProjection(job.Key ?? job.TaskKey).CurrentRunAttempt;
            withoutReview = withoutReview with
            {
                IntegrationBeforeFreshReview = run is { State: AttemptLifecycleState.Completed }
                    && run.AttemptId == subject.RunAttemptId
                    && string.Equals(run.ResultSha, deliverySha, StringComparison.OrdinalIgnoreCase),
            };
        }
        // Load review archives only when every other eligibility fact holds.
        // Most cards in these lanes have no gate failure to retry.
        var reviewLookup = MonolithTransitionAdapter.GateEnvironmentRetryPolicyOperatorReplayRefusal(withoutReview)
            == GateEnvironmentRetryReasons.NoPassedReview
            ? ReadReviewAdmission(job, subject, integrationBranch, GateEnvironmentRetryFactsReader.IsRuntimeCatalogRetry(status))
            : new GateEnvironmentReviewLookup(false, null);

        GateEnvironmentHostRepair? host = null;
        TaskInfo? repair = null;
        var needsHostCustody = false;
        GateEnvironmentReplayReservation? reservation = null;
        string? relocationSection = null;
        if (GateEnvironmentRetryFactsReader.IsPersistentHostFailure(status))
        {
            // Custody is pinned before the merge reason is annotated. Neither a
            // new result SHA nor a rewritten display reason resets a host fault.
            var entries = _timeline.ReadAll(job.FolderPath);
            var custody = entries.LastOrDefault(entry =>
                entry.Details?.GetValueOrDefault("source") == "gate-host-custody"
                && entry.Details.GetValueOrDefault("runAttemptId") == subject?.RunAttemptId
                && entry.Details.GetValueOrDefault("deliverySha") == deliverySha);
            var identity = custody?.Details?.GetValueOrDefault("host")
                ?? mergeStep?.ExecutionHostId ?? _configuration["RemoteGate:SshHost"] ?? "unidentified-gate-host";
            var fingerprint = custody?.Details?.GetValueOrDefault("fingerprint")
                ?? (GateFailureRouter.ReadReceipt(job.FolderPath) is { } triage
                    && triage.DeliverySha == deliverySha ? triage.Triage?.Fingerprint : null)
                ?? GateFailureTriagePolicy.ItemFingerprint([mergeStep?.Reason ?? status?.Failure?.Reason ?? "gate environment"]);
            host = GateEnvironmentHostRepairs.Read(job.WatchPath, identity, fingerprint);
            var repairTask = host.RepairTaskId is null ? null : _scanner.FindJob(host.RepairTaskId, job.WatchPath);
            var deliveryIdentity = DeliveryIdentity(job, subject);
            // Import legacy delivery rungs once, without treating a new SHA as a
            // new host budget. New receipts spend the host budget before execution.
            if (host.RepairGeneration == 0)
                host = host with { AttemptsSpent = Math.Max(host.AttemptsSpent, ledger.AttemptsSpent) };
            else
                ledger = ledger with
                {
                    AttemptsSpent = host.AttemptsSpent,
                    LastAttemptAt = host.LastAttemptAt,
                    Parked = host.Quarantined && ledger.Parked,
                };
            repair = repairTask;
            var held = host.HeldDeliveries.Contains(deliveryIdentity, StringComparer.Ordinal);
            needsHostCustody = host.Quarantined && !held;
            var hostRepairSucceeded = repair?.State == TaskStates.Completed && (host.Quarantined || held)
                || !host.Quarantined && host.RepairGeneration > 0 && held
                    && (host.LastSuccessfulGateAt is null || withoutReview.FailedAt is null
                        || withoutReview.FailedAt <= host.LastSuccessfulGateAt);
            if (host.ReplayReservations.TryGetValue(deliveryIdentity, out var existing)
                && (existing.Quarantined
                    ? existing.RelocationSection is null ? hostRepairSucceeded
                        && (existing.RepairGeneration == host.RepairGeneration || existing.RepairGeneration is null) : host.Quarantined
                    : !host.Quarantined && existing.RepairGeneration == host.RepairGeneration)
                && existing.SubjectKey == ReplaySubjectKey(subject, integrationBranch, reviewLookup, mergeStep)
                && !entries.Any(entry => IsSettledReplayReceipt(entry, existing.Id)))
                reservation = existing;
            // Keep the reserved destination first while it still passes the host eligibility checks.
            relocationSection = _configuration.GetSection("RemoteGate:ShardHosts").GetChildren()
                .OrderByDescending(section => section.Path == reservation?.RelocationSection
                    && reservation.RelocationHost is not null && string.Equals(section["SshHost"]?.Trim(),
                        reservation.RelocationHost, StringComparison.OrdinalIgnoreCase))
                .ThenBy(section => section.Key, StringComparer.Ordinal)
                .FirstOrDefault(section => !string.IsNullOrWhiteSpace(section["SshHost"])
                    && !string.Equals(section["SshHost"]!.Trim(), host.Host, StringComparison.OrdinalIgnoreCase)
                    && !GateEnvironmentHostRepairs.IsQuarantined(job.WatchPath, section["SshHost"]!.Trim()))?.Path;
            // AGT-4694: without another configured gate host, the lane's own gate
            // route (bridge or claimed) is the destination once it has passed an
            // executed integration gate for another delivery after this failure.
            // A reservation already pinned to the lane route keeps it.
            if (host.Quarantined
                && (relocationSection is null || reservation?.RelocationSection == GateEnvironmentLaneRoute.Section)
                && LaneRoutePassedSince(job, AsOffset(mergeStep?.CompletedAt ?? mergeStep?.StartedAt)))
                relocationSection = GateEnvironmentLaneRoute.Section;
            withoutReview = withoutReview with
            {
                HostRelocationAvailable = relocationSection is not null && held,
                HostRelocationSpent = host.RelocatedDeliveries.Contains(deliveryIdentity, StringComparer.Ordinal),
                AttemptsSpent = host.AttemptsSpent,
                HostAttemptsSpent = host.AttemptsSpent,
                HostQuarantined = host.Quarantined,
                HostRepairSucceeded = hostRepairSucceeded,
                HostRecoverySpent = host.ReplayedDeliveries.Contains(deliveryIdentity, StringComparer.Ordinal),
                HostReplayReserved = reservation is not null,
                LastAttemptAt = host.LastAttemptAt ?? ledger.LastAttemptAt,
            };
        }
        withoutReview = withoutReview with
        {
            HumanHold = IsReplayHeld(ParkedBlockerMarker.TryRead(job.FolderPath),
                withoutReview.GateEvidenceFailure, status?.Failure?.Code),
        };
        return new GateEnvironmentRetryEvaluation(
            withoutReview with
            {
                ReviewPassed = reviewLookup.Passed,
                ReviewAdmissionSatisfied = reviewLookup.Receipt is not null && reviewLookup.RefusalCode is null,
                ReviewAdmissionRefusal = reviewLookup.RefusalCode,
            },
            ledger,
            deliverySha,
            integrationBranch,
            projectSettings.IntegrationStrategy,
            mergeStep,
            reviewLookup,
            GateEnvironmentRetryFactsReader.IsServiceShutdownInterruption(status),
            host,
            subject,
            relocationSection,
            reservation,
            repair,
            needsHostCustody,
            GateEnvironmentRetryFactsReader.IsHandoffHold(status));
    }

    /// <summary>
    /// True when the <em>latest</em> review for exactly the delivery SHA
    /// the card would integrate ended in <c>Pass</c>.
    /// <para>
    /// Two SHAs of scoping matter here. A review that passed for an older SHA is
    /// not reusable - it did not look at this delivery. And any passed review
    /// for this SHA is not enough either: a delivery can be re-reviewed without
    /// changing, and an older <c>Pass</c> that a later <c>ProductFailure</c>
    /// overturned is not a green light. Only the last word on this delivery
    /// counts, exactly as the integration rail treats it. An unfinished newer
    /// review also refuses replay.
    /// </para>
    /// </summary>
    internal GateEnvironmentReviewLookup HasPassedReview(string taskKey, string? deliverySha)
        => HasPassedReview(_authority, _logger, taskKey, deliverySha);

    internal static GateEnvironmentReviewLookup HasPassedReview(
        AttemptAuthorityService authority,
        ILogger logger,
        string taskKey,
        string? deliverySha)
    {
        if (string.IsNullOrWhiteSpace(deliverySha)) return new(false, null);
        try
        {
            // The attempts API includes compacted history. A settled review can
            // leave the live authority file while its delivery remains retryable.
            var projection = authority.GetTaskProjection(taskKey, includeArchived: true);
            return MatchReview(projection, deliverySha);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "gate-environment-retry passed-review lookup failed task={TaskKey} deliverySha={DeliverySha}",
                taskKey, deliverySha);
            return new(false, null, $"Review lookup failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// AGT-4694: another delivery of the same project passed an executed
    /// integration gate through the lane's own route after
    /// <paramref name="since"/>. A replay relocated to a shard host proves
    /// that host, not the lane route, so it does not count.
    /// </summary>
    private bool LaneRoutePassedSince(TaskInfo job, DateTimeOffset? since)
        => since is { } from && ProjectGatePassedSince(job.ProjectName, job.WatchPath, from,
            card => card.Id != job.Id);

    private bool ProjectGatePassedSince(string project, string watchPath, DateTimeOffset since,
        Func<TaskInfo, bool> eligible, string? host = null)
    {
        try
        {
            return _scanner.ScanAllAutomationJobs().Any(card =>
                string.Equals(card.ProjectName, project, StringComparison.OrdinalIgnoreCase)
                && string.Equals(card.WatchPath, watchPath, StringComparison.Ordinal)
                && IntegrationGateReceipts.PassedSince(card.FolderPath,
                    IntegrationGateJournal.PreDevelopBuildGateStep, since, host)
                && eligible(card)
                && !_timeline.ReadAll(card.FolderPath).Any(entry =>
                    entry.Details?.GetValueOrDefault("source") == GateEnvironmentLaneRoute.ShardRelocationSource
                    && Utc(entry.Ts) > since.UtcDateTime));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Gate route proof unreadable for {Project} at {WatchPath}", project, watchPath);
            return false;
        }
    }

    private GateEnvironmentHostRepair ReleaseProvenHost(string watchPath, GateEnvironmentHostRepair host,
        IReadOnlyList<TaskInfo> cards, DateTimeOffset ledgerWrittenAt)
    {
        if (!host.Quarantined && host.AttemptsSpent == 0) return host;
        try
        {
            var repair = FindRepairCard(host, cards);
            // Legacy parked records may lack an attempt timestamp. Use their custody
            // evidence or repair creation time to fence historical gate passes.
            var since = host.LastAttemptAt ?? cards
                .Where(card => host.HeldDeliveries.Contains(DeliveryIdentity(card,
                    ReviewSubjectStore.Read(card.FolderPath)), StringComparer.Ordinal))
                .Select(card => AsOffset(_integrationStatus.ReadLatestMergeStep(card)?.CompletedAt))
                .Max() ?? AsOffset(repair?.CreatedAt);
            // Older relocation quarantines recorded neither a retry time nor a held
            // delivery. The ledger snapshot is the conservative freshness boundary.
            if (since is null || since == default(DateTimeOffset)) since = ledgerWrittenAt;
            if (host.LastSuccessfulGateAt is { } priorPass && priorPass > since) since = priorPass;
            var proof = cards.SelectMany(card => new[] { IntegrationGateJournal.PreDevelopBuildGateStep, "pre-main-test-gate" }
                    .Select(prefix => (Card: card, Pass: IntegrationGateReceipts.ReadPassedSince(
                        card.FolderPath, prefix, since.Value, host.Host))))
                .Where(candidate => candidate.Pass is not null)
                .OrderByDescending(candidate => candidate.Pass!.Value.PassedAt).FirstOrDefault();
            if (proof.Pass is not { } pass) return host;
            var subject = ReviewSubjectStore.Read(proof.Card.FolderPath);
            lock (GateEnvironmentHostRepairs.Sync)
            {
                var released = ReleaseQuarantine(host) with
                {
                    RepairTaskId = null,
                    Cause = null,
                    LastSuccessfulGateAt = pass.PassedAt,
                    // A reserved repair wake whose gate has not started yet still owns its replay ID.
                    // Move it to the released generation so the existing receipt can resume it.
                    ReplayReservations = host.ReplayReservations.ToDictionary(entry => entry.Key, entry =>
                        entry.Value.Quarantined && entry.Value.RelocationSection is null
                            && entry.Value.RepairGeneration == host.RepairGeneration
                            ? entry.Value with { RepairGeneration = null } : entry.Value),
                    PendingRecoveries = [.. host.PendingRecoveries, new GateEnvironmentHostRecovery(
                        host.RepairGeneration + 1, proof.Card.Id, proof.Card.Key ?? proof.Card.Id,
                        subject is not null && subject.CompletedAtUtc <= pass.PassedAt ? subject.ResultSha : pass.TestedSha,
                        pass.TestedSha, pass.PassedAt, repair?.Id)],
                };
                return GateEnvironmentHostRepairs.TryWrite(watchPath, host, released)
                        ? released with { Version = host.Version + 1 }
                        : GateEnvironmentHostRepairs.Read(watchPath, host.Host, host.Fingerprint);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not release gate host {Host} at {WatchPath}", host.Host, watchPath);
            return host;
        }
    }

    private static TaskInfo? FindRepairCard(GateEnvironmentHostRepair host, IReadOnlyList<TaskInfo> cards)
        => cards.FirstOrDefault(card => card.Id == host.RepairTaskId && card.State != TaskStates.Archive)
            ?? cards.FirstOrDefault(card => card.State != TaskStates.Archive
                && !host.PendingRecoveries.Any(recovery => recovery.RepairTaskId == card.Id)
                && (host.LastSuccessfulGateAt is null || card.CreatedAt > host.LastSuccessfulGateAt.Value.UtcDateTime)
                && card.CreationSource == "gate-host-repair:" + GateEnvironmentHostRepairs.Key(host.Host, host.Fingerprint));

    private GateEnvironmentReviewLookup ReadReviewAdmission(
        TaskInfo job, ReviewSubjectRecord? subject, string integrationBranch, bool catalogRetry = false)
    {
        var taskKey = job.Key ?? job.TaskKey;
        var deliverySha = subject?.ResultSha;
        if (!ReviewSubjectStore.IsValidResultSha(deliverySha)) return new(false, null);
        try
        {
            // Compacted attempts remain authoritative for settled deliveries.
            var projection = _authority.GetTaskProjection(taskKey, includeArchived: true);
            var review = LatestReview(projection, deliverySha!);
            var literal = DescribeReview(review);
            var recorded = RemoteDeliverySettlementStore.Read(job.FolderPath);
            var store = _services?.GetService<MonolithOrchestrationStore>();
            var occurrences = review is null ? [] : store?.ForAuthorityAttempt(job.ProjectName, review.AttemptId)
                .Where(item => (item.Run.TaskId == job.Id || item.Run.TaskId == job.TaskKey)
                    && item.Run.CurrentStage == Contract.OrchestrationStage.ReviewDecision
                    && !item.Shadow && item.Run.Status != "cancelled").ToArray() ?? [];
            var occurrence = occurrences.LastOrDefault(item => IsPending(item.Run.Status))
                ?? occurrences.LastOrDefault();
            var action = occurrence?.EngineReceipt?.Action;
            var journaled = review is not null && !RemoteDeliverySettlementStore.MatchesAttempt(recorded, review.AttemptId)
                ? RemoteReviewSettlementPolicy.AcceptedDelivery(
                    RemoteReviewSettlementPolicy.ReadAcceptedEntry(job.FolderPath, review), review) : null;
            var settlement = journaled ?? recorded;
            if (settlement is null && action is null && File.Exists(RemoteDeliverySettlementStore.PathFor(job.FolderPath)))
                return new(false, literal.LatestAttempt, "The delivery admission receipt is unreadable.",
                    RefusalCode: "review-admission-unreadable");
            var waitRunId = EngineDecisionWaitMarker.Read(job.FolderPath);
            // An applying review decision with a durable admission may already be
            // waiting on this publication. Retry joins that exact delivery.
            var applyingCatalogWait = catalogRetry && occurrence?.Run.Status == "applying"
                && action is not null && settlement?.ShouldIntegrate == true;
            var decisionPending = !applyingCatalogWait && IsPending(occurrence?.Run.Status)
                || (waitRunId is not null && (!applyingCatalogWait || waitRunId != occurrence?.Run.RunId)
                    && IsPending(store?.Get(waitRunId)?.Status ?? "pending"))
                || !catalogRetry && settlement?.Stage == RemoteDeliverySettlementStage.IntegrationPending
                    && (journaled is null || action is null)
                || review is { TerminalAt: null };
            if (settlement is null && occurrence is null && !decisionPending)
                return literal;

            var followUp = occurrence is null ? null : _timeline.ReadAll(job.FolderPath)
                .LastOrDefault(entry => entry.Kind == TimelineEventKinds.ReviewFollowUpRouted
                    && entry.Details?.GetValueOrDefault("orchestrationRunId") == occurrence.Run.RunId)
                ?.Details?.GetValueOrDefault("followUpTaskKey");
            var matchingSettlement = settlement?.ReviewAttemptId == review?.AttemptId ? settlement : null;
            var receipt = occurrence is not null
                ? new GateEnvironmentAdmissionReceipt(review!.AttemptId, action ?? occurrence.Run.Status,
                    matchingSettlement?.IntegrationBranch ?? integrationBranch, occurrence.Run.RunId, followUp,
                    occurrence.EngineReceipt?.Reason ?? matchingSettlement?.GateReason)
                : settlement is not null
                    ? new GateEnvironmentAdmissionReceipt(settlement.ReviewAttemptId,
                        settlement.ShouldIntegrate ? "admitted" : "refused", settlement.IntegrationBranch,
                        Reason: settlement.GateReason)
                    : null;

            var current = review is not null
                && review.AttemptId == projection.CurrentReviewAttempt?.AttemptId
                && string.Equals(subject!.TaskKey, review.TaskKey, StringComparison.OrdinalIgnoreCase)
                && review.SourceRunAttemptId == subject.RunAttemptId
                && projection.CurrentRunAttempt is { State: AttemptLifecycleState.Completed } run
                && run.AttemptId == subject.RunAttemptId
                && string.Equals(run.ResultSha, deliverySha, StringComparison.OrdinalIgnoreCase)
                && (run.ResultEnvelope?.ImmutableRemoteRef is not { } resultRef || resultRef == subject.ImmutableResultRef)
                && string.Equals(review.TestedResultSha, deliverySha, StringComparison.OrdinalIgnoreCase)
                && (settlement is null || (settlement.TaskKey == review.TaskKey
                    && settlement.ReviewAttemptId == review.AttemptId
                    && settlement.Outcome == review.Outcome?.ToString()
                    && settlement.IntegrationBranch == integrationBranch));
            if (current && occurrence is not null && action is not null)
            {
                var payload = JsonSerializer.Deserialize<StagePayload>(occurrence.Run.PayloadJson, AdmissionJson);
                current = payload?.ReviewAttemptId == review!.AttemptId
                    && payload.RunAttemptId == subject!.RunAttemptId
                    && payload.ReviewSubjectId == review.Subject.SubjectId
                    && occurrence.AuthorityFence == review.LastFence
                    && occurrence.AuthorityEpoch == review.AuthorityEpoch
                    && string.Equals(payload.ResultSha, deliverySha, StringComparison.OrdinalIgnoreCase);
            }

            var refusal = MonolithTransitionAdapter.RemoteDeliveryReplayRefusal(new(
                literal.Passed, current, decisionPending, settlement is not null,
                settlement?.ShouldIntegrate == true, occurrence is not null, action,
                !string.IsNullOrWhiteSpace(followUp), journaled is not null));
            return new(literal.Passed && refusal is null, literal.LatestAttempt,
                refusal is null ? null : MonolithTransitionAdapter.ExplainRemoteDeliveryReplayRefusal(refusal),
                receipt, refusal);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "gate-environment-retry admission lookup failed task={TaskKey} deliverySha={DeliverySha}",
                taskKey, deliverySha);
            return new(false, null, $"Review admission lookup failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static GateEnvironmentReviewLookup MatchReview(
        AttemptAuthorityProjection projection, string deliverySha)
        => DescribeReview(LatestReview(projection, deliverySha));

    private static ReviewAttemptDto? LatestReview(AttemptAuthorityProjection projection, string deliverySha)
        => projection.ReviewAttempts.Where(attempt => string.Equals(
                attempt.Subject.ExpectedResultSha, deliverySha, StringComparison.Ordinal))
            .OrderBy(attempt => Utc(attempt.CreatedAt))
            .LastOrDefault();

    private static GateEnvironmentReviewLookup DescribeReview(ReviewAttemptDto? latest)
        => new(
            latest is { Outcome: ReviewTerminalOutcome.Pass, TerminalAt: not null },
            latest is null ? null : new(latest.AttemptId, latest.Outcome, latest.TerminalAt));

    private static GateEnvironmentRetryResult Refused(
        GateEnvironmentRetryEvaluation evaluation, string code, string replayState = "refused")
    {
        var lookup = evaluation.ReviewLookup;
        var reviewRefused = code == GateEnvironmentRetryReasons.NoPassedReview || code == lookup.RefusalCode;
        var repairKey = code == GateEnvironmentRetryReasons.HostQuarantined
            ? evaluation.RepairCard?.Key ?? evaluation.Host?.RepairTaskId : null;
        var repairState = code == GateEnvironmentRetryReasons.HostQuarantined ? evaluation.RepairCard?.State : null;
        return new(
            reviewRefused ? GateEnvironmentRetryStatus.NoPassedReview : GateEnvironmentRetryStatus.NotApplicable,
            (reviewRefused ? lookup.FailureReason : null)
                ?? (code == GateEnvironmentRetryReasons.HostQuarantined && evaluation.Host is { } host
                    ? $"Waiting for gate host {host.Host}: quarantined for gate-environment fault {host.Fingerprint} "
                      + $"({host.Cause ?? QuarantineCause(evaluation.MergeStep?.Reason)}). "
                      + "No other gate route can take the replay. "
                      + GateEnvironmentRetryReasons.Explain(code, repairKey, repairState)
                    : GateEnvironmentRetryReasons.Explain(code, repairKey, repairState)),
            evaluation.DeliverySha, evaluation.IntegrationBranch, Code: code,
            ComparedDeliverySha: evaluation.DeliverySha, LatestAttempt: lookup.LatestAttempt,
            AdmissionReceipt: lookup.Receipt, ReplayState: replayState,
            RepairTaskKey: repairKey, RepairTaskState: repairState);
    }

    private void LogRefusal(TaskInfo job, GateEnvironmentRetryEvaluation evaluation, string code)
        => _logger.LogInformation(
            "gate-environment-retry refused project={Project} job={JobId} delivery={DeliverySha} branch={Branch} "
            + "decision={Decision} review={Review} disposition={Disposition} code={Code} reason={Reason} replayState=refused",
            job.ProjectName, job.Id, evaluation.DeliverySha, evaluation.IntegrationBranch,
            evaluation.ReviewLookup.Receipt?.DecisionRunId,
            evaluation.ReviewLookup.Receipt?.ReviewAttemptId ?? evaluation.ReviewLookup.LatestAttempt?.Id,
            evaluation.ReviewLookup.Receipt?.Disposition, code, Refused(evaluation, code).Reason);

    /// <summary>
    /// Runs one integration replay. The caller owns the in-flight guard for this
    /// task key, so the merge, its gate, and its possible rollback are the only
    /// ones touching the integration branch for this card.
    /// </summary>
    private async Task<GateEnvironmentRetryResult> ReplayAsync(
        TaskInfo job,
        GateEnvironmentRetryEvaluation evaluation,
        string source,
        CancellationToken ct,
        string? replayId = null)
    {
        var current = _scanner.FindJob(job.Id, job.WatchPath);
        if (current is null || current.State != job.State || current.FolderPath != job.FolderPath)
            return Refused(evaluation, GateEnvironmentRetryReasons.ReplayChanged);
        // A sweep or an engine application may have read its facts before an
        // operator replay acquired and released the guard. Read again inside
        // the guard before accepting the old decision or charging the host.
        var status = _integrationStatus.BuildLookup([current]).GetValueOrDefault(current.TaskKey);
        var fresh = Evaluate(source == GateEnvironmentRetrySources.TransportRecovered
            ? current with { State = TaskStates.AutoReview } : current, status, Options);
        if (MonolithTransitionAdapter.GateEnvironmentRetryPolicyOperatorReplayRefusal(
            fresh.Facts with { OperatorRequest = source == GateEnvironmentRetrySources.Operator }) is { } refusal)
            return Refused(fresh, refusal, IntegrationStatuses.IsMerged(status?.Status) ? "settled" : "refused");
        if (fresh.Subject is not { } subject || EvaluationSubjectKey(evaluation) != EvaluationSubjectKey(fresh))
            return Refused(fresh, GateEnvironmentRetryReasons.ReplayChanged);
        ct.ThrowIfCancellationRequested();
        evaluation = fresh;
        var deliverySha = evaluation.DeliverySha!;
        if (source == GateEnvironmentRetrySources.GateEvidence)
        {
            var completedAt = _integrationStatus.ReadLatestMergeStep(current)?.CompletedAt;
            if (current.State == TaskStates.Escalated
                || IntegrationGateJournal.Read(current.FolderPath) is not null
                || completedAt != evaluation.MergeStep?.CompletedAt
                || GateEnvironmentRetryReceipts.Read(_timeline, current.FolderPath, deliverySha, completedAt).EvidenceReplaySpent)
                return new(GateEnvironmentRetryStatus.NotApplicable, "The automatic gate evidence replay is no longer due.");
        }
        var reservation = evaluation.Reservation;
        if (replayId is not null && reservation is not null && reservation.Id != replayId)
            return Refused(evaluation, GateEnvironmentRetryReasons.ReplayChanged);
        var repairReplay = evaluation.Facts.HostRepairSucceeded && !evaluation.Facts.HostRecoverySpent;
        var relocationSection = reservation is not null ? reservation.RelocationSection
            : evaluation.Host is { Quarantined: true } && !repairReplay
            ? evaluation.RelocationSection : null;
        // The reservation pins the destination host, not only its configuration
        // section: a section whose SshHost was replaced is a different host and
        // must not run under the original reservation and budget charge. A
        // reservation saved before the pin names no host and cannot prove it.
        var laneRoute = relocationSection == GateEnvironmentLaneRoute.Section;
        var relocationHost = relocationSection is null ? null
            : laneRoute ? GateEnvironmentLaneRoute.Host
            : _configuration[relocationSection + ":SshHost"]?.Trim();
        if (relocationSection is not null && (relocationSection != evaluation.RelocationSection
            || string.IsNullOrEmpty(relocationHost)
            || reservation is not null && (reservation.RelocationHost is not { } pinnedHost
                || !string.Equals(pinnedHost, relocationHost, StringComparison.OrdinalIgnoreCase))))
            return Refused(evaluation, GateEnvironmentRetryReasons.ReplayChanged);
        if (reservation is not null) source = reservation.Source;
        else if (repairReplay && source != GateEnvironmentRetrySources.Operator)
            source = GateEnvironmentRetryReasons.HostRecovered;
        if (!GateEnvironmentRetrySources.RestartsLadder(source) && evaluation.ShutdownInterruption)
            source = GateEnvironmentRetrySources.Shutdown;
        else if (!GateEnvironmentRetrySources.RestartsLadder(source) && evaluation.HandoffHold)
            source = GateEnvironmentRetrySources.HandoffHold;
        var isOperator = source == GateEnvironmentRetrySources.Operator;
        var evidenceReplay = evaluation.Facts.GateEvidenceFailure;
        if (evidenceReplay && isOperator) source = GateEnvironmentRetrySources.GateEvidenceOperator;
        var restartsLadder = GateEnvironmentRetrySources.RestartsLadder(source);
        var isShutdown = source == GateEnvironmentRetrySources.Shutdown;
        var isHandoffHold = source == GateEnvironmentRetrySources.HandoffHold;
        var rung = reservation?.Rung ?? (isOperator || repairReplay || restartsLadder || isShutdown || isHandoffHold ? 0
            : evidenceReplay ? 1 : evaluation.Facts.AttemptsSpent + 1);
        var maximum = evidenceReplay ? 1 : evaluation.Facts.Backoff.Count;
        var deliveryIdentity = DeliveryIdentity(job, subject);
        if (reservation is null && evaluation.Host is { } host)
        {
            // Reserve the replay in the same write as its charge. While the
            // original failure is current, either caller can resume this ID.
            reservation = new(replayId ?? Guid.NewGuid().ToString("N"),
                ReplaySubjectKey(subject, evaluation.IntegrationBranch, evaluation.ReviewLookup, evaluation.MergeStep),
                source, rung, host.Quarantined || repairReplay, relocationSection, relocationHost,
                repairReplay && !host.Quarantined ? null : host.RepairGeneration, job.Id);
            var next = reservation.Quarantined
                ? relocationSection is not null
                    ? host with { RelocatedDeliveries = [.. host.RelocatedDeliveries, deliveryIdentity] }
                    : host with
                    {
                        HeldDeliveries = evaluation.NeedsHostCustody
                            ? [.. host.HeldDeliveries, deliveryIdentity] : host.HeldDeliveries,
                        ReplayedDeliveries = [.. host.ReplayedDeliveries, deliveryIdentity],
                    }
                : host with { AttemptsSpent = host.AttemptsSpent + 1, LastAttemptAt = _time.GetUtcNow() };
            if (!GateEnvironmentHostRepairs.TryWrite(job.WatchPath, host, next with
                {
                    ReplayReservations = new(host.ReplayReservations) { [deliveryIdentity] = reservation },
                }))
                return Refused(evaluation, GateEnvironmentRetryReasons.ReplayChanged);
        }
        var recorded = GateEnvironmentRetryReceipts.RecordRetry(
            _timeline,
            job.FolderPath,
            deliverySha,
            source,
            rung,
            isOperator && evaluation.MergeStep?.FailureCode == AcceptedIntegrationFailureCodes.GitCommandTimeout
                ? $"Operator retried integration of {Short(deliverySha)} into {evaluation.IntegrationBranch} "
                  + "after a Git command timeout, reusing review clearance."
                : isOperator && evaluation.MergeStep?.FailureCode == AcceptedIntegrationFailureCodes.RebaseAttributionFailed
                ? $"Operator retried integration of {Short(deliverySha)} into {evaluation.IntegrationBranch} "
                  + $"after [{AcceptedIntegrationFailureCodes.RebaseAttributionFailed}] "
                  + $"{MergeIntoDevelopRunner.OneLine(evaluation.MergeStep?.Reason)}, reusing review clearance."
                : evidenceReplay
                ? $"Replaying the integration of {Short(deliverySha)} into {evaluation.IntegrationBranch} "
                  + "after inconclusive gate evidence, reusing the passed review."
                : isOperator
                ? $"Operator replayed the integration of {Short(deliverySha)} into {evaluation.IntegrationBranch} "
                  + "after a gate environment failure, reusing review clearance and restarting the bounded ladder."
                : restartsLadder
                ? $"The gate transport answers again: replayed the integration of {Short(deliverySha)} into "
                  + $"{evaluation.IntegrationBranch}, reusing review clearance and restarting the bounded ladder."
                : source == GateEnvironmentRetryReasons.HostRecovered
                ? $"Replaying integration of {Short(deliverySha)} into {evaluation.IntegrationBranch} after the gate host recovered, reusing review clearance."
                : isShutdown
                ? $"Resumed the integration of {Short(deliverySha)} into {evaluation.IntegrationBranch} after the "
                  + "service's own stop interrupted its gate, reusing review clearance without spending a retry."
                : isHandoffHold
                ? $"Resumed the integration of {Short(deliverySha)} into {evaluation.IntegrationBranch} after "
                  + "another delivery's integration handoff held the ref, reusing review clearance without spending a retry."
                : $"Gate-environment retry {rung}/{maximum} replayed the integration of "
                  + $"{Short(deliverySha)} into {evaluation.IntegrationBranch}, reusing review clearance.",
            AdmissionDetails(evaluation, "started"), reservation?.Id ?? replayId);
        if (!recorded)
            return Refused(evaluation, GateEnvironmentRetryReasons.ReplayReceiptUnavailable,
                reservation is null ? "refused" : "pending");
        ct.ThrowIfCancellationRequested();

        var now = _time.GetUtcNow();
        var prior = IntegrationLaneEvents.Read(job.FolderPath);
        var sequence = Math.Max(now.UtcTicks, prior.Select(e => e.Sequence).DefaultIfEmpty(0).Max() + 1);
        using var deliveryScope = IntegrationLaneEvents.BeginDelivery(sequence);
        var deliveredAt = ReviewSubjectStore.Read(job.FolderPath)?.CompletedAtUtc;
        IntegrationLaneEvents.Append(job.FolderPath, job.ProjectName, job.Id, "enqueued",
            deliveredAtUtc: deliveredAt, reason: "gate-environment-retry", atUtc: now);
        IntegrationLaneEvents.Append(job.FolderPath, job.ProjectName, job.Id, "dequeued", atUtc: now);
        // The lane route is the default gate transport: no placement scope.
        using var relocation = relocationSection is null || laneRoute ? null
            : new GateEnvironmentRelocationScope(relocationSection, relocationHost!, job.ProjectName, job.Id);
        MergeIntoIntegrationResult result;
        try
        {
            Task<MergeIntoIntegrationResult> Merge() => _runner.RunAsync(
                job.ProjectName,
                job.Id,
                job.FolderPath,
                job.WatchPath,
                evaluation.IntegrationBranch,
                ct,
                evaluation.IntegrationStrategy,
                PipelineTypes.Resolve(job),
                reviewedResultSha: evidenceReplay || DeliveryRefResolver.Resolve(job.Id, job.FolderPath).IsRemote
                    ? deliverySha : null);
            // AGT-3964: a concept card integrates bracketed by its Dossier
            // placement, exactly as the Remote delivery does, so a replay
            // re-checks the Dossier and writes its placement record and
            // sight-review marker instead of merging around them.
            var conceptRequest = new RemoteDeliveryIntegrationRequest(
                job.ProjectName, job.Id, job.FolderPath, job.WatchPath,
                evaluation.IntegrationBranch, evaluation.IntegrationStrategy, PipelineTypes.Resolve(job),
                now, ReviewedResultSha: deliverySha);
            result = await (_conceptDelivery?.ConceptCard(conceptRequest) is { } conceptCard
                ? _conceptDelivery.IntegrateAsync(conceptCard, conceptRequest, Merge)
                : Merge()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            IntegrationLaneEvents.Append(job.FolderPath, job.ProjectName, job.Id, "ejected",
                outcome: "error", reason: ex.Message, atUtc: _time.GetUtcNow());
            throw;
        }
        IntegrationLaneEvents.Append(job.FolderPath, job.ProjectName, job.Id,
            result.Outcome.IsSuccessfulIntegration() ? "ready-to-publish" : "ejected",
            outcome: result.Outcome.ToString(), reason: result.Error,
            receipt: result.MergedSha, atUtc: _time.GetUtcNow());

        if (relocationSection is not null && !laneRoute
            && result.Outcome == MergeIntoIntegrationOutcome.GateEnvironmentFailure)
        {
            var relocatedStatus = _integrationStatus.BuildLookup([job]).GetValueOrDefault(job.TaskKey);
            if (GateEnvironmentRetryFactsReader.IsPersistentHostFailure(relocatedStatus, result.Error))
            {
                var failedHost = relocationHost!;
                lock (GateEnvironmentHostRepairs.Sync)
                {
                    var failed = GateEnvironmentHostRepairs.Read(job.WatchPath, failedHost, evaluation.Host!.Fingerprint);
                    GateEnvironmentHostRepairs.TryWrite(job.WatchPath, failed, failed with { Quarantined = true, LastAttemptAt = _time.GetUtcNow() });
                }
                _logger.LogWarning("gate-relocation-closed host={Host}: alternative also failed; quarantined without another ladder", failedHost);
            }
        }
        if (relocationSection is not null)
            _timeline.Append(job.FolderPath, TimelineEventKinds.IntegrationRecoveryQueued, TimelineActors.System,
                laneRoute
                    ? $"Relocated exact delivery {deliverySha} from quarantined gate host {evaluation.Host?.Host} "
                      + "to the gate route the integration lane currently uses; passed review retained."
                    : $"Relocated exact delivery {deliverySha} to {relocationHost}; passed review retained.",
                details: new Dictionary<string, string>
                {
                    ["source"] = laneRoute ? GateEnvironmentLaneRoute.RelocationSource
                        : GateEnvironmentLaneRoute.ShardRelocationSource,
                    ["deliverySha"] = deliverySha,
                });
        var verifiedRepair = reservation is { Quarantined: true, RelocationSection: null, RepairGeneration: not null }
            && result.Outcome.IsSuccessfulIntegration() && !result.VerificationPending;
        try
        {
            await RecordOutcomeAsync(job, evaluation, result, rung, maximum, source, reservation?.Id ?? replayId,
                verifiedRepair, ct).ConfigureAwait(false);
        }
        finally
        {
            if (reservation is not null && evaluation.Host is { } replayHost)
                FinishReservation(job, replayHost, deliveryIdentity, reservation, verifiedRepair);
        }
        return new GateEnvironmentRetryResult(
            GateEnvironmentRetryStatus.Replayed,
            result.PostStepParkReason is { Length: > 0 } parked
                ? parked
                : result.Outcome.IsSuccessfulIntegration()
                ? "The delivery integrated without a new review round."
                : $"The replayed integration ended with {result.Outcome}.",
            deliverySha,
            evaluation.IntegrationBranch,
            rung,
            result.Outcome,
            PostStepParkReason: result.PostStepParkReason,
            LatestAttempt: evaluation.ReviewLookup.LatestAttempt,
            AdmissionReceipt: evaluation.ReviewLookup.Receipt, ReplayState: "settled");
    }

    private async Task<List<(string Path, GateEnvironmentHostRepair Host)>> ReconcileHostRepairsAsync(CancellationToken ct)
    {
        var recovered = new List<(string, GateEnvironmentHostRepair)>();
        foreach (var project in _scanner.GetWatchPaths())
        {
            var hosts = await ReconcileHostRepairsAsync(project.Path, ct).ConfigureAwait(false);
            recovered.AddRange(hosts.Where(host => !host.Quarantined && host.RepairGeneration > 0)
                .Select(host => (project.Path, host)));
        }
        return recovered;
    }

    private async Task<IReadOnlyList<GateEnvironmentHostRepair>> ReconcileHostRepairsAsync(string watchPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            GateEnvironmentHostRepair[] hosts;
            DateTimeOffset ledgerWrittenAt;
            lock (GateEnvironmentHostRepairs.Sync)
            {
                hosts = GateEnvironmentHostRepairs.ReadEntries(watchPath);
                ledgerWrittenAt = new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(watchPath,
                    GateEnvironmentHostRepairs.FileName)));
            }
            if (!hosts.Any(host => host.Quarantined || host.AttemptsSpent > 0
                    || host.PendingRecoveries.Length > 0 || host.ReplayReservations.Count > 0))
                return hosts;
            var cards = _scanner.ScanAutomationJobsWithArchive(watchPath);
            foreach (var host in hosts)
            {
                ct.ThrowIfCancellationRequested();
                var latest = ReleaseProvenHost(watchPath, host, cards, ledgerWrittenAt);
                // A settled timeline receipt can outlive a failed host ledger write or restart.
                foreach (var (identity, reservation) in latest.ReplayReservations)
                {
                    var job = cards.FirstOrDefault(card => card.Id == reservation.TaskId);
                    if (job is null) continue;
                    var settled = _timeline.ReadAll(job.FolderPath).LastOrDefault(entry =>
                        IsSettledReplayReceipt(entry, reservation.Id));
                    if (settled is not null)
                        FinishReservation(job, latest, identity, reservation,
                            verifiedRepair: settled.Kind == TimelineEventKinds.IntegrationSucceeded
                                && settled.Details?.GetValueOrDefault(VerifiedHostRepairKey) == "true");
                }
                foreach (var recovery in latest.PendingRecoveries)
                {
                    try
                    {
                        await SettleRecoveryAsync(watchPath, latest, recovery, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Could not settle gate host recovery {Host} generation {Generation}",
                            latest.Host, recovery.Generation);
                    }
                }
            }
            return GateEnvironmentHostRepairs.ReadEntries(watchPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not reconcile gate host repairs for {WatchPath}", watchPath);
            return [];
        }
    }

    private async Task SettleRecoveryAsync(string watchPath, GateEnvironmentHostRepair host,
        GateEnvironmentHostRecovery recovery, CancellationToken ct)
    {
        using var actor = OperatorActorScope.Enter(null);
        var reason = $"host {host.Host} passed the gate of {recovery.TaskKey} at {recovery.PassedAt:O}";
        var proof = _scanner.ScanAutomationJobsWithArchive(watchPath).FirstOrDefault(card => card.Id == recovery.TaskId);
        var receiptId = $"{GateEnvironmentHostRepairs.Key(host.Host, host.Fingerprint)}:{recovery.Generation}";
        if (proof is null || !_timeline.Append(proof.FolderPath, new TimelineEvent
            {
                Ts = _time.GetUtcNow().UtcDateTime,
                Kind = TimelineEventKinds.IntegrationRecoveryQueued,
                Actor = TimelineActors.System,
                Summary = $"Released gate host {host.Host} for {host.Fingerprint} after {recovery.TaskKey} passed the gate at {recovery.PassedAt:O}.",
                Details = new()
                {
                    ["source"] = GateEnvironmentRetryReasons.HostRecovered,
                    ["host"] = host.Host, ["fingerprint"] = host.Fingerprint,
                    ["deliverySha"] = recovery.DeliverySha, ["testedSha"] = recovery.TestedSha,
                    ["recoveryId"] = receiptId,
                },
            }, entry => entry.Details?.GetValueOrDefault("recoveryId") == receiptId)) return;

        if (recovery.RepairTaskId is { } repairId && _scanner.FindJob(repairId, watchPath) is { } repair
            && repair.State != TaskStates.Archive && repair.State != TaskStates.Completed)
        {
            if (_transitions is null || !_timeline.Append(repair.FolderPath, new TimelineEvent
                {
                    Ts = _time.GetUtcNow().UtcDateTime,
                    Kind = TimelineEventKinds.IntegrationRecoveryQueued,
                    Actor = TimelineActors.System,
                    Summary = reason,
                    Details = new() { ["recoveryId"] = receiptId, ["reason"] = reason },
                }, entry => entry.Details?.GetValueOrDefault("recoveryId") == receiptId)) return;
            var moved = await _transitions.MoveAsync(repair.Id, TaskStates.Archive, watchPath, ct,
                cause: TimelineActors.System, reason: reason, expectedSourceState: repair.State).ConfigureAwait(false);
            if (moved.Status != MoveJobStatus.Success)
            {
                _logger.LogWarning("Could not archive gate host repair {TaskId}: {Reason}", repair.Id, moved.Message);
                return;
            }
        }
        lock (GateEnvironmentHostRepairs.Sync)
        {
            var latest = GateEnvironmentHostRepairs.Read(watchPath, host.Host, host.Fingerprint);
            if (latest.PendingRecoveries.Any(item => item.Generation == recovery.Generation))
                GateEnvironmentHostRepairs.TryWrite(watchPath, latest, latest with
                {
                    PendingRecoveries = latest.PendingRecoveries.Where(item => item.Generation != recovery.Generation).ToArray(),
                });
        }
    }

    private void FinishReservation(TaskInfo job, GateEnvironmentHostRepair host, string deliveryIdentity,
        GateEnvironmentReplayReservation reservation, bool verifiedRepair)
    {
        try
        {
            lock (GateEnvironmentHostRepairs.Sync)
            {
                var latest = GateEnvironmentHostRepairs.Read(job.WatchPath, host.Host, host.Fingerprint);
                if (latest.ReplayReservations.GetValueOrDefault(deliveryIdentity)?.Id != reservation.Id) return;
                var reservations = new Dictionary<string, GateEnvironmentReplayReservation>(latest.ReplayReservations);
                reservations.Remove(deliveryIdentity);
                var next = latest with { ReplayReservations = reservations };
                if (verifiedRepair && latest.Quarantined && latest.RepairGeneration == reservation.RepairGeneration)
                    next = ReleaseQuarantine(next);
                GateEnvironmentHostRepairs.TryWrite(job.WatchPath, latest, next);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not close gate replay reservation {ReplayId} for {JobId}", reservation.Id, job.Id);
        }
    }

    private static GateEnvironmentHostRepair ReleaseQuarantine(GateEnvironmentHostRepair host)
        => host with
        {
            Quarantined = false,
            AttemptsSpent = 0,
            LastAttemptAt = null,
            RepairGeneration = host.RepairGeneration + 1,
        };

    private async Task RecordOutcomeAsync(
        TaskInfo job,
        GateEnvironmentRetryEvaluation evaluation,
        MergeIntoIntegrationResult result,
        int rung,
        int maximum,
        string source,
        string? replayId,
        bool verifiedRepair,
        CancellationToken ct)
    {
        var success = result.Outcome.IsSuccessfulIntegration();
        var current = _scanner.FindJob(job.Id, job.WatchPath) ?? job;
        if (success && result.Outcome.IsFreshMerge() && !string.IsNullOrWhiteSpace(result.MergedSha))
        {
            _provenance.RecordMerge(current, result.MergedSha);
            current = _scanner.FindJob(job.Id, job.WatchPath) ?? current;
        }

        var details = AdmissionDetails(evaluation, "settled");
        details["outcome"] = result.Outcome.ToString();
        details["detail"] = result.Error ?? string.Empty;
        details[GateEnvironmentRetryReceipts.DeliveryShaKey] = evaluation.DeliverySha!;
        details[GateEnvironmentRetryReceipts.SourceKey] = source;
        details[GateEnvironmentRetryReceipts.RungKey] = rung.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (replayId is not null) details[GateEnvironmentRetryReceipts.ReplayIdKey] = replayId;
        if (verifiedRepair) details[VerifiedHostRepairKey] = "true";
        _timeline.Append(current.FolderPath,
            success ? TimelineEventKinds.IntegrationSucceeded : TimelineEventKinds.IntegrationFailed,
            TimelineActors.System,
            Outcome(success, rung, maximum, evaluation.IntegrationBranch, result.Outcome, source),
            details: details);
        if (success && result.Outcome.IsFreshMerge() && !result.VerificationPending && !ct.IsCancellationRequested)
            await ReconcileHostRepairsAsync(job.WatchPath, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the parked reason onto the durable merge step so the card's
    /// integration chip, its tooltip, and the Evidence tab all name the
    /// environment failure the ladder gave up on. Written once per ladder; the
    /// receipt makes the repeat sweeps idempotent.
    /// </summary>
    private Task<bool> ParkAsync(
        TaskInfo job, GateEnvironmentRetryEvaluation evaluation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (evaluation.Ledger.Parked && !evaluation.NeedsHostCustody) return Task.FromResult(false);
        var current = _scanner.FindJob(job.Id, job.WatchPath);
        if (current is null || current.State != job.State
            || ParkedBlockerMarker.TryRead(current.FolderPath) is { } blocker
                && blocker.BlockerType != GateFailureParkCategories.EnvironmentExhausted)
            return Task.FromResult(false);
        var step = evaluation.MergeStep;
        var subject = ReviewSubjectStore.Read(job.FolderPath);
        if (step is null || evaluation.DeliverySha is null || subject is null
            || subject.RunAttemptId != evaluation.Subject?.RunAttemptId
            || subject.ResultSha != evaluation.DeliverySha) return Task.FromResult(false);

        if (evaluation.Facts.OomKilled)
        {
            var oomReason = $"The gate was stopped by host memory pressure after its automatic replay. {step.Reason}";
            _pipelineLog.RecordStep(job.FolderPath, step with { Reason = oomReason });
            GateEnvironmentRetryReceipts.RecordParked(_timeline, job.FolderPath, evaluation.DeliverySha, 1, oomReason);
            _logger.LogWarning("gate-environment-oom-exhausted project={Project} job={JobId}", job.ProjectName, job.Id);
            return Task.FromResult(true);
        }

        string repair;
        if (evaluation.Host is { } host)
        {
            // Serialize the obligation with card creation. CreationSource also
            // recovers the identity after a crash between create and receipt.
            lock (GateEnvironmentHostRepairs.Sync)
            {
                var latest = GateEnvironmentHostRepairs.Read(job.WatchPath, host.Host, host.Fingerprint);
                if (latest.Version != host.Version) return Task.FromResult(false);
                var source = "gate-host-repair:" + GateEnvironmentHostRepairs.Key(host.Host, host.Fingerprint);
                var repairCard = FindRepairCard(latest, _scanner.ScanAutomationJobsWithArchive(job.WatchPath));
                if (repairCard is null && _mutations is not null
                    && TaskStorageLayout.EnumerateJobDirs(job.WatchPath).Any())
                {
                    var id = _mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
                    {
                        WatchPath = job.WatchPath,
                        Title = $"Repair gate host {host.Host}",
                        PromptMarkdown = $"Repair the gate host fault {host.Fingerprint} on {host.Host}. "
                            + "Execute the repair from a healthy failure domain. Diagnose and repair only the host toolchain or runtime. "
                            + "Do not change product code, result refs, delivery SHAs, or the source card's review. "
                            + "Git and workspace mutations remain platform-owned. Verify the failing host operation before completing.\n\n"
                            + $"Source: {job.Key ?? job.Id}; run: {subject.RunAttemptId}; result: {subject.ResultSha}; "
                            + $"immutable ref: {subject.ImmutableResultRef ?? subject.ResultRef}; target: {evaluation.IntegrationBranch}.\n"
                            + $"Evidence: {step.EvidenceRef ?? "pipeline-execution.json"}\n{step.Reason}",
                        TargetState = TaskStates.Ready,
                        CreationSource = source,
                        RequiresIntegration = false,
                        NoBranchExpected = true,
                        TaskType = TaskTypes.Bug,
                        CreatedBy = TimelineActors.System,
                    }) ?? throw new IOException("The gate host repair obligation could not be created.");
                    repairCard = _scanner.FindJob(id, job.WatchPath)
                        ?? throw new IOException("The gate host repair obligation could not be read back.");
                }
                // A completed repair grants this held delivery one verification replay.
                // Record the returning fault and completed repair on the delivery so the operator can see both.
                var held = host.HeldDeliveries.Append(DeliveryIdentity(job, subject)).Distinct(StringComparer.Ordinal).ToArray();
                var next = host with
                {
                    Quarantined = true, RepairTaskId = repairCard?.Id, HeldDeliveries = held,
                    LastAttemptAt = latest.LastAttemptAt ?? evaluation.Ledger.LastAttemptAt ?? evaluation.Facts.FailedAt,
                    Cause = host.Cause ?? QuarantineCause(step.Reason),
                };
                if (!GateEnvironmentHostRepairs.TryWrite(job.WatchPath, host, next)) return Task.FromResult(false);
                repair = repairCard?.Key ?? repairCard?.Id
                    ?? "closed automatically: host quarantined; repair task creation unavailable in this storage layout";
                if (repairCard?.State == TaskStates.Completed)
                    repair += " (Completed; the fault recurred and this delivery can verify the repair once)";
            }
            var custodyRecorded = _timeline.Append(job.FolderPath,
                TimelineEventKinds.IntegrationRecoveryQueued, TimelineActors.System,
                $"Quarantined host {host.Host}; repair obligation: {repair}. Product delivery and passed review retained.",
                details: new Dictionary<string, string>
                {
                    ["source"] = "gate-host-custody", ["host"] = host.Host, ["fingerprint"] = host.Fingerprint,
                    ["runAttemptId"] = subject.RunAttemptId, ["deliverySha"] = subject.ResultSha,
                    ["repair"] = repair,
                });
            if (!custodyRecorded) return Task.FromResult(false);
        }
        else repair = "closed automatically: no replayable host fault";

        if (evaluation.Ledger.Parked) return Task.FromResult(false);
        var attempts = Math.Clamp(Math.Max(evaluation.Ledger.AttemptsSpent, evaluation.Host?.AttemptsSpent ?? 0),
            0, evaluation.Facts.Backoff.Count);
        // AGT-4694: the card names the host it waits for and why that host is quarantined.
        var reason = (evaluation.Host is { } waitedHost
                ? $"Waiting for gate host {waitedHost.Host}: quarantined for gate-environment fault "
                  + $"{waitedHost.Fingerprint} ({waitedHost.Cause ?? QuarantineCause(step.Reason)}). "
                : string.Empty)
            + MonolithTransitionAdapter.GateEnvironmentRetryPolicyParkedReason(
            attempts, evaluation.IntegrationBranch, step.Reason)
            + (evaluation.RelocationSection is null
                ? " No healthy alternative gate host is configured outside the quarantined failure domain, and the "
                  + "lane's gate route has not passed an integration gate since this failure; relocation is unavailable."
                : evaluation.RelocationSection == GateEnvironmentLaneRoute.Section
                ? " Exact delivery relocation is available via the gate route the integration lane currently uses."
                : $" Exact delivery relocation is available via {evaluation.RelocationSection}.")
            + $" Repair: {repair}. Gate evidence: post-steps/pre-develop-build-gate-*.log (resource measurements and slow tests).";
        _pipelineLog.RecordStep(job.FolderPath, step with { Reason = reason });
        GateEnvironmentRetryReceipts.RecordParked(_timeline, job.FolderPath, evaluation.DeliverySha, attempts, reason);
        _logger.LogWarning("gate-environment-host-quarantined project={Project} job={JobId} repair={Repair}",
            job.ProjectName, job.Id, repair);
        return Task.FromResult(true);
    }

    /// <summary>First sentence of the gate failure that quarantined the host, bounded for the card chip.</summary>
    internal static string QuarantineCause(string? gateReason)
    {
        if (string.IsNullOrWhiteSpace(gateReason)) return "no gate reason was recorded";
        var text = gateReason.Trim().ReplaceLineEndings(" ");
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        if (end > 0) text = text[..end];
        return text.Length <= 240 ? text.TrimEnd('.') : text[..237] + "...";
    }

    private static bool IsReplayHeld(ParkedBlockerRecord? blocker, bool gateEvidenceFailure, string? failureCode)
        => blocker is not null
           && blocker.BlockerType != GateFailureParkCategories.EnvironmentExhausted
           && blocker.BlockerType != GateFailureParkCategories.RunBudget
           && !(failureCode == RuntimeAssetPublicationPolicy.CatalogTimedOut
                && blocker.BlockerType == RuntimeAssetPublicationPolicy.CatalogTimedOut)
           && !(gateEvidenceFailure && blocker.BlockerType == GateFailureParkCategories.Undecidable
                && blocker.Cause == LaneChangeCauses.AcceptanceIntegrationFailed)
           && !(failureCode is AcceptedIntegrationFailureCodes.GitCommandTimeout
                    or AcceptedIntegrationFailureCodes.RebaseAttributionFailed
                && (blocker.BlockerType == failureCode
                    // AGT-4802: parks from before the typed reason carry the code as their detail.
                    || failureCode == AcceptedIntegrationFailureCodes.RebaseAttributionFailed
                        && blocker.CauseDetail == failureCode)
                && blocker.Cause is LaneChangeCauses.AcceptanceIntegrationFailed or LaneChangeCauses.ReviewVerdict);

    private static string EvaluationSubjectKey(GateEnvironmentRetryEvaluation evaluation)
        => $"gate-environment:{evaluation.Subject?.RunAttemptId}:{evaluation.DeliverySha}:"
            + $"{evaluation.Ledger.AttemptsSpent}:{evaluation.Host?.Version}:{evaluation.RelocationSection}:"
            + $"{evaluation.Facts.HostRepairSucceeded}:{evaluation.Facts.HumanHold}:"
            + $"{evaluation.IntegrationBranch}:{evaluation.ReviewLookup.LatestAttempt?.Id}:"
            + $"{evaluation.ReviewLookup.Receipt?.DecisionRunId}:{evaluation.ReviewLookup.Receipt?.Disposition}:"
            + $"{evaluation.Ledger.LastAttemptAt?.UtcTicks}:{evaluation.Facts.FailedAt?.UtcTicks}"
            + (evaluation.Facts.OomKilled ? ":" + GateEnvironmentKinds.OomKilled : string.Empty)
            + (evaluation.Facts.RunBudgetStop
                ? $":{GateEnvironmentKinds.RunBudget}:{evaluation.Facts.RunBudgetSubjectChanged}" : string.Empty)
            + (evaluation.Facts.GateEvidenceFailure
                ? $":gate-evidence:{evaluation.MergeStep?.CompletedAt?.Ticks}:{evaluation.Ledger.EvidenceReplaySpent}"
                : string.Empty);

    private static string ReplaySubjectKey(ReviewSubjectRecord? subject, string branch,
        GateEnvironmentReviewLookup review, PipelineStepExecution? step)
        => JsonSerializer.Serialize(new
        {
            RunAttemptId = subject?.RunAttemptId, ResultSha = subject?.ResultSha,
            ImmutableResultRef = subject?.ImmutableResultRef, ResultRef = subject?.ResultRef, branch,
            ReviewAttemptId = review.LatestAttempt?.Id, DecisionRunId = review.Receipt?.DecisionRunId,
            Disposition = review.Receipt?.Disposition, StartedAt = step?.StartedAt, CompletedAt = step?.CompletedAt,
        });

    private static Dictionary<string, string> AdmissionDetails(GateEnvironmentRetryEvaluation evaluation, string state)
    {
        var details = new Dictionary<string, string>
        {
            ["replayState"] = state,
            ["integrationBranch"] = evaluation.IntegrationBranch,
        };
        if (evaluation.ReviewLookup.LatestAttempt is { } review)
            details["reviewAttemptId"] = review.Id;
        if (evaluation.ReviewLookup.Receipt is { } receipt)
        {
            details["admissionDisposition"] = receipt.Disposition;
            if (receipt.DecisionRunId is not null) details["admissionDecisionRunId"] = receipt.DecisionRunId;
            if (receipt.FollowUpTaskKey is not null) details["followUpTaskKey"] = receipt.FollowUpTaskKey;
        }
        return details;
    }

    // An interrupted or refused request never settles a reserved host replay.
    private static bool IsSettledReplayReceipt(TimelineEvent entry, string replayId)
        => (entry.Kind is TimelineEventKinds.IntegrationSucceeded or TimelineEventKinds.IntegrationFailed)
            && entry.Details is { } details
            && details.GetValueOrDefault(GateEnvironmentRetryReceipts.ReplayIdKey) == replayId
            && details.GetValueOrDefault("replayState") is not ("interrupted" or "refused");

    private static string DeliveryIdentity(TaskInfo job, ReviewSubjectRecord? subject)
        => $"{job.Key ?? job.TaskKey}:{subject?.RunAttemptId}:{subject?.ResultSha}";

    private static DateTime Utc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

    private static bool IsPending(string? status) => status is "pending" or "leased" or "applying";

    private static DateTimeOffset? AsOffset(DateTime? value)
        => value is not { } instant
            ? null
            : new DateTimeOffset(instant.Kind == DateTimeKind.Utc ? instant : instant.ToUniversalTime());

    private static string Outcome(
        bool success,
        int rung,
        int maximum,
        string integrationBranch,
        MergeIntoIntegrationOutcome outcome,
        string source)
    {
        var attempt = source == GateEnvironmentRetrySources.Shutdown
            ? "The resumed integration after a service stop"
            : source == GateEnvironmentRetrySources.HandoffHold
            ? "The resumed integration after another delivery's handoff hold"
            : source == GateEnvironmentRetrySources.TransportRecovered
            ? "The integration replay after the gate transport recovered"
            : source == GateEnvironmentRetryReasons.HostRecovered
            ? "The integration replay after the gate host recovered"
            : rung == 0
            ? "The operator integration replay"
            : $"Gate-environment retry {rung}/{maximum}";
        return success
            ? $"{attempt} integrated the reviewed delivery into {integrationBranch} without a new review round."
            : $"{attempt} failed again ({outcome}); the reviewed delivery is still not integrated.";
    }

    private static string Short(string sha)
        => sha.Length <= 10 ? sha : sha[..10];
}

/// <summary>One card's gate-environment retry facts, read once per evaluation.</summary>
internal sealed record GateEnvironmentRetryEvaluation(
    GateEnvironmentRetryFacts Facts,
    GateEnvironmentRetryLedger Ledger,
    string? DeliverySha,
    string IntegrationBranch,
    string IntegrationStrategy,
    PipelineStepExecution? MergeStep,
    GateEnvironmentReviewLookup ReviewLookup,
    bool ShutdownInterruption = false,
    GateEnvironmentHostRepair? Host = null,
    ReviewSubjectRecord? Subject = null,
    string? RelocationSection = null,
    GateEnvironmentReplayReservation? Reservation = null,
    TaskInfo? RepairCard = null,
    bool NeedsHostCustody = false,
    bool HandoffHold = false);

/// <summary>
/// AGT-4694: the relocation destination that is no configured shard host but
/// the gate route the integration lane itself uses (bridge or claimed).
/// </summary>
internal static class GateEnvironmentLaneRoute
{
    /// <summary>Stored as the reservation's section; never a configuration path.</summary>
    internal const string Section = "gate-lane-route";

    /// <summary>Pinned as the reservation's host so the reservation check stays exact.</summary>
    internal const string Host = "integration-lane-gate-route";

    internal const string RelocationSource = "gate-lane-route-relocation";
    internal const string ShardRelocationSource = "gate-host-relocation";
}

internal sealed record GateEnvironmentReplayReservation(
    string Id, string SubjectKey, string Source, int Rung, bool Quarantined, string? RelocationSection,
    // Null on reservations written before the host pin; such a relocation replay is refused.
    string? RelocationHost = null,
    // A held replay reserved after release cannot lift a subsequent quarantine.
    int? RepairGeneration = 0,
    string? TaskId = null);

/// <summary>Durable host/fingerprint budget. Product delivery identities only fence the single repair wake.</summary>
internal sealed record GateEnvironmentHostRepair(string Host, string Fingerprint)
{
    public int Version { get; init; }
    public int RepairGeneration { get; init; }
    public int AttemptsSpent { get; init; }
    public DateTimeOffset? LastSuccessfulGateAt { get; init; }
    public GateEnvironmentHostRecovery[] PendingRecoveries { get; init; } = [];
    public DateTimeOffset? LastAttemptAt { get; init; }
    public bool Quarantined { get; init; }
    public string? RepairTaskId { get; init; }
    /// <summary>AGT-4694: the gate failure that quarantined the host; null on records written before it.</summary>
    public string? Cause { get; init; }
    public string[] HeldDeliveries { get; init; } = [];
    public string[] RelocatedDeliveries { get; init; } = [];
    public string[] ReplayedDeliveries { get; init; } = [];
    public Dictionary<string, GateEnvironmentReplayReservation> ReplayReservations { get; init; } = [];
}

internal sealed record GateEnvironmentHostRecovery(int Generation, string TaskId, string TaskKey,
    string DeliverySha, string TestedSha, DateTimeOffset PassedAt, string? RepairTaskId);

/// <summary>Platform-owned atomic receipts shared by all deliveries of a project across restart.</summary>
internal static class GateEnvironmentHostRepairs
{
    internal static readonly object Sync = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    internal const string FileName = "gate-host-repairs.json";

    internal static string Key(string host, string fingerprint)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(host.Trim().ToLowerInvariant() + "\n" + fingerprint)));

    internal static GateEnvironmentHostRepair Read(string watchPath, string host, string fingerprint)
    {
        lock (Sync)
            return ReadAll(watchPath).GetValueOrDefault(Key(host, fingerprint)) ?? new(host, fingerprint);
    }

    internal static bool IsQuarantined(string watchPath, string host)
    {
        lock (Sync)
            return ReadAll(watchPath).Values.Any(record => record.Quarantined
                && string.Equals(record.Host, host, StringComparison.OrdinalIgnoreCase));
    }

    internal static GateEnvironmentHostRepair[] ReadEntries(string watchPath)
    {
        lock (Sync)
            return ReadAll(watchPath).Values.ToArray();
    }

    internal static bool TryWrite(string watchPath, GateEnvironmentHostRepair expected, GateEnvironmentHostRepair next)
    {
        lock (Sync)
        {
            var records = ReadAll(watchPath);
            var key = Key(expected.Host, expected.Fingerprint);
            if ((records.GetValueOrDefault(key)?.Version ?? 0) != expected.Version) return false;
            records[key] = next with { Version = expected.Version + 1 };
            var path = Path.Combine(watchPath, FileName);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(records, Json));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
    }

    private static Dictionary<string, GateEnvironmentHostRepair> ReadAll(string watchPath)
    {
        var path = Path.Combine(watchPath, FileName);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, GateEnvironmentHostRepair>>(File.ReadAllText(path), Json)
                ?? throw new InvalidDataException("Gate host repair receipts are empty; replay refused.")
            : new(StringComparer.Ordinal);
    }
}
