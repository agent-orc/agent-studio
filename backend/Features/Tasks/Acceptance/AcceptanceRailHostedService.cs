using System.Collections.Concurrent;
using AgentStudio.DecisionRecords;
using AgentStudio.Integration;
using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

public sealed record AcceptanceRailSnapshot
{
    public bool Enabled { get; init; }
    public DateTime? LastRunAtUtc { get; init; }
    public int HumanReviewDepth { get; init; }
    public int EscalatedDepth { get; init; }
    public int Held { get; init; }
    public int Accepted { get; init; }
    public int Requeued { get; init; }
    public int Escalated { get; init; }
    public int Failed { get; init; }

    /// <summary>
    /// Cards the rail deliberately did not act on this pass because their facts
    /// are unchanged since the attempt that was refused (AGT-2856).
    /// </summary>
    public int Suppressed { get; init; }
    public int BounceEligible { get; init; }
    public int BounceDeferred { get; init; }
    public int BounceShadowed { get; init; }
    public int BounceFalseEligibility { get; init; }
    public string? PlatformProblem { get; init; }
}

/// <summary>
/// Durable deterministic owner for routine Human Review acceptance and
/// integration-conflict requeue. It runs independently of every orchestrator
/// session and makes no model calls. AGT-3060: the rule is the AI Operator
/// decider <c>acceptance-rail</c> (<see cref="AcceptanceRailDecisionPolicy"/>);
/// the <c>OperatorDecision</c> switch selects whether the monolith decides it in
/// process or the engine does. This service collects the facts and applies the
/// decision or the engine receipt.
/// </summary>
public sealed class AcceptanceRailHostedService : BackgroundService, IAiOperatorEffect
{
    private static readonly object BounceClaimGate = new();
    private readonly TaskScannerService _scanner;
    private readonly ProjectSettingsService? _projectSettings;
    private readonly StudioDecisionStore? _decisionRecords;
    private readonly IServiceProvider? _services;
    private readonly AcceptanceTeamDecisions? _teamAcceptance;
    private readonly IntegrationGenerationReconcileSweep? _generationReconcile;
    private readonly AttemptAuthorityService? _attemptAuthority;
    private readonly TaskIntegrationStatusService _integrationStatus;
    private readonly TaskTransitionService _transitions;
    private readonly TaskIntegrationRecoveryService _recovery;
    private readonly HumanReviewEscalation _humanReviewEscalation;
    private readonly TimelineLog _timeline;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AcceptanceRailHostedService> _logger;
    private readonly AiOperatorDecisionGateway _decisions;
    private readonly AgentStudio.Registry.OrchestratorDefaultsProvider? _orchestratorDefaults;
    private readonly object _snapshotGate = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;

    /// <summary>
    /// Per card, the fingerprint of the last attempt that was refused. The rail
    /// re-attempts only when a new fact changes the fingerprint (AGT-2856), so
    /// a refusal stays a decision instead of becoming a per-interval retry. In
    /// memory on purpose: a backend restart is a new fact too and costs exactly
    /// one re-evaluation per card.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _refusedAttempts = new(StringComparer.Ordinal);
    private AcceptanceRailSnapshot _current = new()
    {
        Enabled = AcceptanceRailDefaults.Enabled,
    };

    public AcceptanceRailHostedService(
        TaskScannerService scanner,
        TaskIntegrationStatusService integrationStatus,
        TaskTransitionService transitions,
        TaskIntegrationRecoveryService recovery,
        HumanReviewEscalation humanReviewEscalation,
        TimelineLog timeline,
        IConfiguration configuration,
        ILogger<AcceptanceRailHostedService> logger,
        IntegrationGenerationReconcileSweep? generationReconcile = null,
        AttemptAuthorityService? attemptAuthority = null,
        AiOperatorDecisionGateway? decisions = null,
        AgentStudio.Registry.OrchestratorDefaultsProvider? orchestratorDefaults = null,
        ProjectSettingsService? projectSettings = null,
        StudioDecisionStore? decisionRecords = null,
        IServiceProvider? services = null,
        AcceptanceTeamDecisions? teamAcceptance = null)
    {
        _decisions = decisions ?? AiOperatorDecisionGateway.ForTestHost(configuration);
        _orchestratorDefaults = orchestratorDefaults;
        _scanner = scanner;
        _projectSettings = projectSettings;
        _decisionRecords = decisionRecords;
        _services = services;
        _teamAcceptance = teamAcceptance;
        _generationReconcile = generationReconcile;
        _attemptAuthority = attemptAuthority;
        _integrationStatus = integrationStatus;
        _transitions = transitions;
        _recovery = recovery;
        _humanReviewEscalation = humanReviewEscalation;
        _timeline = timeline;
        _configuration = configuration;
        _logger = logger;
    }

    public AcceptanceRailSnapshot Current
    {
        get
        {
            lock (_snapshotGate)
            {
                var last = _current.LastRunAtUtc ?? _startedAtUtc;
                return _current.Enabled && DateTime.UtcNow - last > TimeSpan.FromMinutes(5)
                    ? _current with { PlatformProblem = "integration-bounce-worker-unavailable" }
                    : _current;
            }
        }
    }

    public string Decider => AiOperatorDeciders.AcceptanceRail;

    public async Task<AcceptanceRailSnapshot> RunOnceAsync(CancellationToken ct = default)
    {
        await _runGate.WaitAsync(ct);
        try { return await RunCoreAsync(ct); }
        finally { _runGate.Release(); }
    }

    /// <summary>Counters of one rail pass or one applied receipt.</summary>
    private sealed class RailTally
    {
        public int Held;
        public int Accepted;
        public int Requeued;
        public int Escalated;
        public int Failed;
        public int Suppressed;
        public int BounceEligible;
        public int BounceDeferred;
        public int BounceShadowed;
        public int BounceFalseEligibility;
        public int WaitingForEngine;
    }

    private async Task<AcceptanceRailSnapshot> RunCoreAsync(CancellationToken ct)
    {
        var options = AcceptanceRailOptions.FromConfiguration(_configuration);
        try { _teamAcceptance?.ReconcilePending(); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Team acceptance reconciliation failed.");
        }
        var allJobs = _scanner.ScanAllAutomationJobs();
        foreach (var ready in allJobs.Where(job => job.State == TaskStates.Ready))
            ReconcileReadyBounce(ready);
        var jobs = allJobs
            .Where(job => job.State is TaskStates.HumanReview or TaskStates.Escalated)
            .OrderBy(job => job.ProjectName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(job => job.EnteredLaneAt)
            .ThenBy(job => job.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!options.Enabled)
            return Publish(new AcceptanceRailSnapshot { Enabled = false, LastRunAtUtc = DateTime.UtcNow });

        var humanReviewDepth = jobs.Count(job => job.State == TaskStates.HumanReview);
        var escalatedDepth = jobs.Count(job => job.State == TaskStates.Escalated);
        var statusByKey = _integrationStatus.BuildLookup(jobs);
        var tally = new RailTally();
        ForgetCardsOutsideRailLanes(jobs);

        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                statusByKey.TryGetValue(job.TaskKey, out var status);
                var deliveryChainOwns = DeliveryChainOwns(job, status);
                if (!deliveryChainOwns && status is not null && _generationReconcile?.Reconcile(job, status) == false)
                {
                    _logger.LogWarning("integration-generation-reconcile write failed for {TaskKey}", job.TaskKey);
                    tally.Failed++;
                    continue;
                }
                var recoveryBudget = CountConflictRequeues(job);
                var infrastructureUsed = CountInfrastructureRequeues(job);
                var facts = Facts(job, status, deliveryChainOwns, recoveryBudget, infrastructureUsed, options,
                    AutonomyLevel(job), ct);
                var generation = AcceptanceReadinessService.GenerationFence(job, _attemptAuthority);
                var submission = _decisions.Submit(new AiOperatorDecisionRequest(job.ProjectName, job.Id, job.State,
                    new AiOperatorDecisionPayload(Decider, SubjectKey(job, facts, generation), AcceptanceRail: facts),
                    Period: null));
                if (submission.WaitsForEngine) { tally.WaitingForEngine++; continue; }
                await ApplyDecisionAsync(job, status, RailDecision(submission.MonolithDecision!), recoveryBudget,
                    infrastructureUsed, options, tally, generation, facts, ct);
            }
            catch (Exception ex)
            {
                tally.Failed++;
                _logger.LogError(
                    ex,
                    "acceptance-rail-item-failed project={Project} job={JobId}",
                    job.ProjectName,
                    job.Id);
            }
        }

        var snapshot = Publish(new AcceptanceRailSnapshot
        {
            Enabled = true,
            LastRunAtUtc = DateTime.UtcNow,
            HumanReviewDepth = humanReviewDepth,
            EscalatedDepth = escalatedDepth,
            Held = tally.Held,
            Accepted = tally.Accepted,
            Requeued = tally.Requeued,
            Escalated = tally.Escalated,
            Failed = tally.Failed,
            Suppressed = tally.Suppressed,
            BounceEligible = tally.BounceEligible,
            BounceDeferred = tally.BounceDeferred,
            BounceShadowed = tally.BounceShadowed,
            BounceFalseEligibility = tally.BounceFalseEligibility,
        });
        _logger.LogInformation(
            "acceptance-rail-run humanReviewDepth={HumanReviewDepth} escalatedDepth={EscalatedDepth} held={Held} accepted={Accepted} requeued={Requeued} escalated={Escalated} failed={Failed} suppressed={Suppressed} waitingForEngine={WaitingForEngine} lastRunAtUtc={LastRunAtUtc}",
            snapshot.HumanReviewDepth,
            snapshot.EscalatedDepth,
            snapshot.Held,
            snapshot.Accepted,
            snapshot.Requeued,
            snapshot.Escalated,
            snapshot.Failed,
            snapshot.Suppressed,
            tally.WaitingForEngine,
            snapshot.LastRunAtUtc);
        return snapshot;
    }

    /// <summary>
    /// Applies the engine's <c>acceptance-rail</c> receipt under the rail's run
    /// gate. A card that left its lane or whose facts changed after submission
    /// is settled without an effect; the next pass asks again. A refused
    /// attempt is remembered like an in-process one (AGT-2856).
    /// </summary>
    public async Task ApplyAsync(AiOperatorApplication application, CancellationToken ct)
    {
        await _runGate.WaitAsync(ct);
        try
        {
            var options = AcceptanceRailOptions.FromConfiguration(_configuration);
            var job = _scanner.ScanAllAutomationJobs().FirstOrDefault(candidate =>
                string.Equals(candidate.ProjectName, application.ProjectId, StringComparison.Ordinal)
                && string.Equals(candidate.Id, application.TaskId, StringComparison.Ordinal));
            if (job is null || job.State != application.ExpectedSourceState) return;
            _integrationStatus.BuildLookup([job]).TryGetValue(job.TaskKey, out var status);
            var recoveryBudget = CountConflictRequeues(job);
            var infrastructureUsed = CountInfrastructureRequeues(job);
            var facts = Facts(job, status, DeliveryChainOwns(job, status), recoveryBudget, infrastructureUsed, options,
                AutonomyLevel(job), ct);
            var generation = AcceptanceReadinessService.GenerationFence(job, _attemptAuthority);
            if (SubjectKey(job, facts, generation) != application.Payload.SubjectKey) return;
            await ApplyDecisionAsync(job, status, RailDecision(application.Decision), recoveryBudget,
                infrastructureUsed, options, new RailTally(), generation, facts, ct);
        }
        finally { _runGate.Release(); }
    }

    private bool DeliveryChainOwns(TaskInfo job, TaskIntegrationStatus? status)
        => _configuration.GetValue("DeliveryChain:Guarded", true)
            && job.State == TaskStates.HumanReview
            && AcceptanceIntegrationPolicy.IsIntegrationRequired(job)
            && status?.Status != IntegrationStatuses.Integrated;

    /// <summary>The project's effective autonomy level; the platform default without a resolver.</summary>
    private int AutonomyLevel(TaskInfo job)
        => _orchestratorDefaults?.ResolveAutonomyLevel(job.ProjectName, AutomaticAcceptancePolicy.DefaultAutonomyLevel)
           ?? AutomaticAcceptancePolicy.DefaultAutonomyLevel;

    private AcceptanceRailOperatorFacts Facts(TaskInfo job, TaskIntegrationStatus? status,
        bool deliveryChainOwns, IntegrationRecoveryBudgetUsage recoveryBudget,
        (int Count, DateTimeOffset? LastAt) infrastructureUsed, AcceptanceRailOptions options,
        int autonomyLevel, CancellationToken ct)
        => AcceptanceRailFacts.From(
            job,
            status,
            recoveryBudget.Used,
            options,
            DateTimeOffset.UtcNow,
            infrastructureUsed.Count,
            infrastructureUsed.LastAt,
            // The provider reset instant is not carried on the card, so the
            // rail backs off exponentially instead of waiting for a known
            // reset. The facts take the instant for the callers that know it.
            quotaResetAt: null,
            deliveryChainOwns: deliveryChainOwns,
            autonomyLevel: autonomyLevel) with
        {
            ReviewPathsShortened = RemoteReviewSettlementPolicy.CurrentReviewPathsShortened(job, _attemptAuthority),
            GuardedAcceptance = _configuration.GetValue("DeliveryChain:Guarded", true)
                && job.State == TaskStates.HumanReview && IntegrationStatuses.IsMerged(status?.Status)
                ? ReadGuardedAcceptance(job, ct) : null,
        };

    private static string SubjectKey(TaskInfo job, AcceptanceRailOperatorFacts facts, string generation)
        => AiOperatorDecisionGateway.FactsSubjectKey("acceptance-rail", job.Id, new { facts, generation });

    /// <summary>The rail's action vocabulary for one AI Operator decision.</summary>
    internal static AcceptanceRailDecision RailDecision(AiOperatorDecision decision)
        => new(decision.Effect switch
        {
            AiOperatorEffects.AcceptDelivery => AcceptanceRailAction.Accept,
            AiOperatorEffects.RequeueRebase => AcceptanceRailAction.Requeue,
            AiOperatorEffects.RequeueInfrastructure => AcceptanceRailAction.RequeueInfrastructure,
            AiOperatorEffects.Escalate => AcceptanceRailAction.Escalate,
            _ => AcceptanceRailAction.Ignore,
        }, decision.ReasonCode);

    private async Task ApplyDecisionAsync(TaskInfo job, TaskIntegrationStatus? status,
        AcceptanceRailDecision decision, IntegrationRecoveryBudgetUsage recoveryBudget,
        (int Count, DateTimeOffset? LastAt) infrastructureUsed, AcceptanceRailOptions options,
        RailTally tally, string generation, AcceptanceRailOperatorFacts facts, CancellationToken ct)
    {
        var used = recoveryBudget.Used;
        if (decision.Reason == AcceptanceRailReasons.ReviewPathsShortened)
        {
            tally.Held++;
            _logger.LogInformation("acceptance-rail-held project={Project} job={JobId} reason={Reason}",
                job.ProjectName, job.Id, decision.Reason);
            return;
        }
        if (decision.Reason.StartsWith(AcceptanceRailReasons.GuardedHoldPrefix, StringComparison.Ordinal))
        {
            tally.Held++;
            _logger.LogInformation("acceptance-rail-held project={Project} job={JobId} reason={Reason}",
                job.ProjectName, job.Id, decision.Reason);
            if (_teamAcceptance is not null) await _teamAcceptance.ConsiderAsync(job, decision.Reason, ct);
            return;
        }
        if (decision.Reason == AcceptanceRailReasons.DeliveryChainOwned)
        {
            tally.Held++;
            return;
        }
        if (decision.Reason == AcceptanceRailReasons.OperatorHold)
        {
            if (status?.Status == IntegrationStatuses.ConflictSkipped
                && status.Failure?.RebaseRecoveryAvailable == true
                && ReviewSubjectStore.Read(job.FolderPath) is { } heldSubject)
            {
                IntegrationBounceObligationStore.Ensure(job.FolderPath,
                    IntegrationBounceObligationStore.Project(
                        job, heldSubject, status,
                        OperatorReviewRequeueService.ReadEpoch(job.FolderPath),
                        used, "operator-hold", "operator-hold",
                        status.Failure.Reason));
                tally.BounceDeferred++;
            }
            tally.Held++;
            if (_teamAcceptance is not null) await _teamAcceptance.ConsiderAsync(job, decision.Reason, ct);
            return;
        }

        // A guarded acceptance is revalidated under the claim gate on each
        // pass, including receipts from the Engine. Settings and budget changes
        // must not be hidden by the refusal cache.
        if (decision.Action == AcceptanceRailAction.Accept
            && _configuration.GetValue("DeliveryChain:Guarded", true))
        {
            // An older Engine can return the legacy Accept reason when it
            // does not yet understand the guarded evidence payload.
            var refusal = decision.Reason != AcceptanceRailReasons.GuardedIntegrated
                ? "The decision did not establish guarded acceptance."
                : await AcceptAsync(job, generation, facts.AutonomyLevel, facts, ct);
            if (refusal is null) tally.Accepted++;
            else
            {
                tally.Held++;
                _logger.LogInformation("acceptance-rail-held project={Project} job={JobId} reason={Reason}",
                    job.ProjectName, job.Id, refusal);
                if (_teamAcceptance is not null) await _teamAcceptance.ConsiderAsync(job, refusal, ct);
            }
            return;
        }

        // AGT-2856: the same facts always produce the same outcome, so a
        // refused attempt is not retried until a new fact arrives. This
        // is what keeps a card that cannot be accepted from re-running
        // the move - and re-logging the refusal - on every interval.
        var fingerprint = AcceptanceRailAttemptPolicy.Fingerprint(
            job, status, decision, _integrationStatus.ReadLatestMergeStep(job)?.Reason);
        if (decision.Action != AcceptanceRailAction.Ignore
            && !AcceptanceRailAttemptPolicy.ShouldAttempt(fingerprint, LastRefusal(job)))
        {
            tally.Suppressed++;
            if (decision.Action == AcceptanceRailAction.Accept && _teamAcceptance is not null)
                await _teamAcceptance.ConsiderAsync(job, decision.Reason, ct);
            return;
        }

        switch (decision.Action)
        {
            case AcceptanceRailAction.Accept:
                var refusal = await AcceptAsync(job, generation, AutonomyLevel(job), null, ct);
                if (refusal is null) tally.Accepted++;
                else
                {
                    _logger.LogWarning("acceptance-rail-accept-refused project={Project} job={JobId} message={Message}",
                        job.ProjectName, job.Id, refusal);
                    tally.Failed++;
                    RememberRefusal(job, fingerprint);
                    if (_teamAcceptance is not null) await _teamAcceptance.ConsiderAsync(job, refusal, ct);
                }
                break;
            case AcceptanceRailAction.Ignore:
                if (_teamAcceptance is not null) await _teamAcceptance.ConsiderAsync(job, decision.Reason, ct);
                break;
            case AcceptanceRailAction.Requeue:
                if (status is null) { tally.Failed++; RememberRefusal(job, fingerprint); break; }
                var bounce = ProcessBounce(job, status, used + 1);
                if (bounce == "queued") { tally.Requeued++; tally.BounceEligible++; }
                else if (bounce == "shadow") { tally.BounceEligible++; tally.BounceShadowed++; }
                else if (bounce == "deferred") { tally.BounceEligible++; tally.BounceDeferred++; }
                else
                {
                    if (bounce == "false-eligibility") tally.BounceFalseEligibility++;
                    tally.Failed++;
                    RememberRefusal(job, fingerprint);
                }
                break;
            case AcceptanceRailAction.RequeueInfrastructure:
                if (status is not null
                    && await RequeueInfrastructureAsync(
                        job,
                        status,
                        infrastructureUsed.Count + 1,
                        options.MaxInfrastructureRequeues,
                        ct))
                {
                    tally.Requeued++;
                }
                else { tally.Failed++; RememberRefusal(job, fingerprint); }
                break;
            case AcceptanceRailAction.Escalate:
                if (job.State == TaskStates.Escalated && HasExhaustionReceipt(job))
                    break;
                if (decision.Reason == AcceptanceRailReasons.InfrastructureBudgetExhausted)
                {
                    if (await EscalateInfrastructureAsync(
                            job,
                            status,
                            infrastructureUsed.Count,
                            options.MaxInfrastructureRequeues,
                            ct))
                    {
                        tally.Escalated++;
                    }
                    else { tally.Failed++; RememberRefusal(job, fingerprint); }
                    break;
                }
                if (await EscalateAsync(job, recoveryBudget, options.MaxRequeues, ct)) tally.Escalated++;
                else { tally.Failed++; RememberRefusal(job, fingerprint); }
                break;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _scanner.WaitForFirstPublicationAsync(stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            var options = AcceptanceRailOptions.FromConfiguration(_configuration);
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "acceptance-rail-run-failed");
            }

            await Task.Delay(options.Interval, stoppingToken);
        }
    }

    private string? LastRefusal(TaskInfo job)
        => _refusedAttempts.GetValueOrDefault(job.TaskKey);

    private void RememberRefusal(TaskInfo job, string fingerprint)
        => _refusedAttempts[job.TaskKey] = fingerprint;

    /// <summary>
    /// Drops ledger entries for cards that left the rail's lanes. Leaving the
    /// lane is itself a new fact, and it also keeps the ledger bounded by the
    /// current Human Review / Escalated depth.
    /// </summary>
    private void ForgetCardsOutsideRailLanes(IReadOnlyCollection<TaskInfo> jobs)
    {
        if (_refusedAttempts.IsEmpty) return;
        var present = jobs.Select(job => job.TaskKey).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _refusedAttempts.Keys)
            if (!present.Contains(key)) _refusedAttempts.TryRemove(key, out _);
    }

    private GuardedAcceptanceFacts ReadGuardedAcceptance(TaskInfo current, CancellationToken ct)
    {
        var settings = _projectSettings?.Get(current.ProjectName);
        if (settings?.AcceptanceRailMayAccept != true)
            return new(false, false, false, false, false, false);
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        var used = settings.AcceptanceRailUsageDay == day ? settings.AcceptanceRailUsedToday : 0;
        var projection = _attemptAuthority?.GetTaskProjection(TaskIdentity.AuthorityKey(current));
        var review = AutoReviewStrandingWatchdog.ReviewForCurrentDelivery(
            projection?.CurrentReviewAttempt, projection?.CurrentRunAttempt);
        var settlement = review is null ? null : RemoteReviewSettlementPolicy.ReadAcceptedEntry(current.FolderPath, review);
        var currentPass = review is { State: AttemptLifecycleState.Completed, Outcome: ReviewTerminalOutcome.Pass }
            && settlement is not null;
        var changeSize = settlement?.ChangeSize;
        var docsOnly = changeSize is not null
            && string.Equals(changeSize.ResultSha, review?.TestedResultSha, StringComparison.OrdinalIgnoreCase)
            ? changeSize.DocsOnly : null;
        var deliveryPaths = settlement?.Report.Workspace.PathsShortened == true
            ? null : settlement?.Report.Workspace.DeliveryChangedPaths;
        var codingDelivery = current.Mode == TaskModes.Coding
            && !TaskKinds.IsDecision(current.Kind)
            && (docsOnly == false || docsOnly is null && deliveryPaths is { Count: > 0 }
                && !DocsOnlyDeliveryPolicy.IsDocsOnly(deliveryPaths));
        var options = AcceptanceRailOptions.FromConfiguration(_configuration);
        // The normal review handoff writes an operator-decision marker even
        // when there is no question for the Owner. Keep genuine decision parks.
        var park = current.ParkedBlocker;
        var routineReviewPark = park is { BlockerType: ParkedBlockerCatalog.OperatorDecision }
            && (park.Cause == LaneChangeCauses.ReviewVerdict
                || park is { Cause: LaneChangeCauses.Promoted, CauseDetail: DeliveryChainReasons.Integrated }
                || park is { Cause: LaneChangeCauses.Delivered, CauseDetail: nameof(TransitionAction.HumanReview) })
            && current.NeedsInput is null
            && string.IsNullOrWhiteSpace(park.Decision?.Question)
            && (park.Decision?.Options.Count ?? 0) == 0
            && string.IsNullOrWhiteSpace(park.Decision?.DecisionCardKey);
        var decisionPark = routineReviewPark ? null : park;
        var heldForOwner = AcceptanceRailFacts.IsHeld(current, options.HoldList)
            || current.NeedsInput is not null
            || decisionPark is { RequiresDecisionCard: true } or { Decision: not null }
            || DecisionLaneGuard.Refusal(current, TaskStates.Ready, _scanner.GetReferenceIndex()) is not null
            || _services?.GetService<MonolithOrchestrationStore>()?.OpenLaneDecisionIds(current.ProjectName, current.Id).Count > 0
            || _decisionRecords?.ListCardExceptSourcePrefix(current.Key ?? current.Id, OperatorDecisionLog.ReviewRequestSourcePrefix)
                .Any(record => record.Status == StudioDecisionStatuses.Open) == true;
        var status = _integrationStatus.ReadForAcceptance(current);
        // AGT-5228: a documentation-only delivery without an applicable gate
        // carries docs-only evidence in place of a gate on the merged tree.
        var docsOnlyEvidence = _transitions.ReadDocsOnlyEvidence(current, status)?.Satisfied == true;
        var verified = status?.Status == IntegrationStatuses.Integrated
            && IntegrationVerificationStates.PermitsCompletion(status.Verification)
            && (status.Verification?.Evidence != IntegrationVerificationEvidence.GateNotApplicable || docsOnlyEvidence);
        var admission = _transitions.PreviewCompletion(current, ct);
        var ready = AcceptanceReadinessPolicy.Classify(new(admission, current.Mode, decisionPark)).Readiness
            == AcceptanceReadinessClasses.Ready;
        return new GuardedAcceptanceFacts(true, codingDelivery, currentPass, verified, heldForOwner, ready,
            review?.AttemptId, status?.Verification?.Sha, settings.AcceptanceRailDailyCap, used, day,
            DocsOnlyEvidence: docsOnlyEvidence);
    }

    /// <summary>Returns the refusal reason, or null once the completion move succeeds.</summary>
    private async Task<string?> AcceptAsync(TaskInfo job, string generation, int autonomyLevel,
        AcceptanceRailOperatorFacts? guarded, CancellationToken ct)
    {
        await LeaseEndpoints.ClaimGate.WaitAsync(ct);
        try
        {
            var current = _scanner.FindJob(job.Id, job.WatchPath);
            if (current is not null)
                current = _scanner.ScanJobFolder(current.FolderPath,
                    new WatchPathEntry { Name = current.ProjectName, Path = current.WatchPath }, current.State, bypassMemo: true);
            if (current is null || AcceptanceReadinessService.GenerationFence(current, _attemptAuthority) != generation)
                return "The delivery changed.";

            if (RemoteReviewSettlementPolicy.CurrentReviewPathsShortened(current, _attemptAuthority))
                return AcceptanceRailReasons.ReviewPathsShortened;

            GuardedAcceptanceFacts? evidence = null;
            if (guarded is not null)
            {
                evidence = ReadGuardedAcceptance(current, ct);
                if (evidence != guarded.GuardedAcceptance || evidence.UtcDay is null
                    || AutonomyLevel(current) != autonomyLevel
                    || !AcceptanceRailOptions.FromConfiguration(_configuration).Enabled)
                    return "Acceptance evidence changed.";
            }

            // A legacy card's lane-entry fallback changes when the completion
            // claim is staged. Preserve the observed entry before that write.
            if (current.RecordedLaneEntryAt is null)
            {
                lock (TaskJsonFile.SyncRoot(current.FolderPath))
                {
                    if (!TaskJsonFile.TryReadStringField(current.FolderPath, "enteredLaneAt", _logger, out var recorded)
                        || recorded is not null
                        || !TaskJsonFile.UpdateField(current.FolderPath, "enteredLaneAt", current.EnteredLaneAt, _logger))
                        return "The lane entry could not be preserved.";
                    _scanner.InvalidateCache();
                }
            }

            var day = evidence?.UtcDay;
            if (day is { } reservedDay
                && _projectSettings!.ReserveAcceptanceRailSlot(current.ProjectName, reservedDay) is { } capRefusal)
                return capRefusal;

            var acceptedBy = AutomaticAcceptanceText.AcceptedBy(autonomyLevel);
            var reason = evidence is null
                ? $"Accepted automatically by {acceptedBy}: the delivery is integrated and its gate evidence permits completion."
                : $"Accepted automatically by {acceptedBy}. Review {evidence.ReviewId}, integration {evidence.IntegrationSha}.";
            var outcome = await _transitions.MoveAsync(
                current.Id, TaskStates.Completed, current.WatchPath, ct,
                cause: evidence is null ? TimelineActors.System : TaskIntegrationRecoveryService.AcceptanceRailSource,
                reason: reason,
                expectedSourceState: TaskStates.HumanReview,
                // The fallback was stamped above for legacy cards before staging the claim.
                expectedSourceEnteredLaneAt: current.RecordedLaneEntryAt ?? current.EnteredLaneAt,
                transitionCause: LaneChangeCauses.Accepted, transitionDetail: TaskIntegrationRecoveryService.AcceptanceRailSource,
                automaticAcceptanceBy: acceptedBy,
                operationId: evidence is null ? null : $"acceptance-rail:{generation}",
                requireVerifiedPublication: evidence is not null);
            if (outcome.Status != MoveJobStatus.Success)
            {
                if (day is { } refusedDay && _scanner.FindJob(current.Id, current.WatchPath)?.State == TaskStates.HumanReview)
                    _projectSettings!.ReleaseAcceptanceRailSlot(current.ProjectName, refusedDay);
                return outcome.Message ?? $"Completion was refused ({outcome.Status}).";
            }

            if (evidence is null)
            {
                var moved = _scanner.FindJob(job.Id, job.WatchPath);
                if (moved is not null)
                    AppendAction(moved, "accepted", $"Accepted automatically by {acceptedBy}.");
            }
            else
            {
                _timeline.Append(outcome.NewFolderPath!, TimelineEventKinds.AcceptanceRailActed,
                    TaskIntegrationRecoveryService.AcceptanceRailSource, reason,
                    details: new Dictionary<string, string>
                    {
                        ["action"] = "accepted",
                        ["source"] = TaskIntegrationRecoveryService.AcceptanceRailSource,
                        ["reviewId"] = evidence.ReviewId!,
                        ["integrationSha"] = evidence.IntegrationSha!,
                    });
            }
            return null;
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }
    }

    private string ProcessBounce(
        TaskInfo job, TaskIntegrationStatus status, int retryNumber)
    {
        lock (BounceClaimGate)
            return ProcessBounceUnderClaim(job, status, retryNumber);
    }

    private string ProcessBounceUnderClaim(
        TaskInfo job, TaskIntegrationStatus status, int retryNumber)
    {
        var live = _scanner.FindJob(job.Id, job.WatchPath);
        if (live is null || live.State != job.State)
            return "deferred";
        var subject = ReviewSubjectStore.Read(job.FolderPath);
        if (subject is null || string.IsNullOrWhiteSpace(subject.ResultRef)
            || string.IsNullOrWhiteSpace(subject.RunAttemptId)
            || !ReviewSubjectStore.IsValidResultSha(subject.ResultSha)
            || !string.Equals(subject.TaskKey, job.Key ?? job.Id, StringComparison.OrdinalIgnoreCase)
            || (_attemptAuthority is not null
                && !ReviewSubjectStore.TryValidateCurrentAttempt(
                    job.FolderPath, subject, _attemptAuthority, out _))
            || (!string.IsNullOrWhiteSpace(status.DeliveryRef)
                && !string.Equals(subject.ResultRef, status.DeliveryRef, StringComparison.Ordinal)
                && !string.Equals(subject.ImmutableResultRef, status.DeliveryRef, StringComparison.Ordinal))
            || !job.Commits.Any(commit => string.Equals(
                commit.Sha, subject.ResultSha, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogWarning("acceptance-rail-requeue-refused project={Project} job={JobId} error={Error}",
                job.ProjectName, job.Id, "Reviewed delivery evidence is stale or incomplete.");
            return "false-eligibility";
        }

        var epoch = OperatorReviewRequeueService.ReadEpoch(job.FolderPath);
        var alreadyUsedEpoch = _timeline.ReadAll(job.FolderPath).Any(entry =>
            entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
            && entry.Details?.GetValueOrDefault("automatic") == "true"
            && entry.Details?.GetValueOrDefault("attemptEpoch") == epoch.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
        var bounceConfig = _configuration.GetSection(AcceptanceRailDefaults.BounceConfigurationSection);
        var globallyEnabled = bounceConfig.GetValue<bool?>("Enabled") ?? true;
        var projectEnabled = bounceConfig.GetSection("Projects").GetSection(job.ProjectName)
            .GetValue<bool?>("Enabled") ?? true;
        var shadowOnly = bounceConfig.GetValue<bool?>("ShadowOnly") ?? false;
        var route = alreadyUsedEpoch ? "guardian-required"
            : !globallyEnabled || !projectEnabled ? "operator-disabled"
            : shadowOnly ? "shadow" : "automatic";
        var proposal = IntegrationBounceObligationStore.Project(
            job, subject, status, epoch, retryNumber - 1, "none", route,
            status.Failure?.Reason);
        if (proposal.MechanicalRoute == "operator") return "false-eligibility";
        var obligation = IntegrationBounceObligationStore.Ensure(job.FolderPath, proposal);
        if (obligation.State == "queued") return "deferred";
        if (route == "shadow") return "shadow";
        if (route != "automatic")
        {
            IntegrationBounceObligationStore.Update(job.FolderPath,
                obligation with { State = "deferred", RouteDecision = route });
            return "deferred";
        }

        var result = _recovery.Queue(job, status,
            status.Failure?.Code ?? AcceptedIntegrationFailureCodes.MergeConflict,
            TaskIntegrationRecoveryService.AcceptanceRailSource, retryNumber, obligation);
        if (!result.Queued)
        {
            _logger.LogWarning("integration-bounce-refused task={TaskKey} error={Error}", job.TaskKey, result.Error);
            var liveAfterFailure = _scanner.FindJob(job.Id, job.WatchPath);
            if (liveAfterFailure?.State == TaskStates.Ready)
                return "deferred"; // A restart pass repairs the post-move receipt.
            if (liveAfterFailure is not null)
            {
                var latestPath = Path.Combine(TaskPaths.LogsDir(liveAfterFailure.FolderPath),
                    "integration-bounce", obligation.IdempotencyKey + ".json");
                var latest = IntegrationBounceObligationStore.Read(latestPath) ?? obligation;
                IntegrationBounceObligationStore.Update(liveAfterFailure.FolderPath,
                    latest with { State = "deferred", RouteDecision = "operator-error" });
            }
            return "failed";
        }
        var moved = _scanner.FindJob(job.Id, job.WatchPath);
        if (moved is null) return "failed";
        var routedObligation = IntegrationBounceObligationStore.Read(Path.Combine(
            TaskPaths.LogsDir(moved.FolderPath), "integration-bounce",
            obligation.IdempotencyKey + ".json"));
        if (routedObligation is null) return "failed";
        IntegrationBounceObligationStore.Update(moved.FolderPath, routedObligation with
        {
            State = "queued",
            RouteDecision = "automatic",
            ClaimedAtUtc = DateTimeOffset.UtcNow,
        });
        AppendAction(moved, "requeued", $"Queued deterministic integration recovery retry {retryNumber}.", retryNumber);
        return "queued";
    }

    private void ReconcileReadyBounce(TaskInfo ready)
    {
        if (ready.PendingIntent?.SavedReason?.StartsWith(
                TaskIntegrationRecoveryService.AcceptanceRailSource + ":",
                StringComparison.Ordinal) != true)
            return;
        var directory = Path.Combine(TaskPaths.LogsDir(ready.FolderPath), "integration-bounce");
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var obligation = IntegrationBounceObligationStore.Read(path);
            if (obligation is null || obligation.State == "queued"
                || obligation.RouteDecision is not ("automatic" or "shadow")
                || ready.PendingIntent?.Prompt?.Contains(
                    obligation.ResultSha, StringComparison.OrdinalIgnoreCase) != true
                || ready.PendingIntent?.Prompt?.Contains(
                    obligation.ResultRef, StringComparison.Ordinal) != true)
                continue;
            var events = _timeline.ReadAll(ready.FolderPath);
            var recorded = events.Any(entry =>
                entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
                && entry.Details?.GetValueOrDefault("attemptEpoch")
                    == obligation.OperatorReviewEpoch.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)
                && entry.Details?.GetValueOrDefault("resultSha") == obligation.ResultSha);
            if (!recorded)
            {
                _timeline.Append(ready.FolderPath,
                    TimelineEventKinds.IntegrationRecoveryQueued,
                    TimelineActors.System,
                    "Recovered the queued integration bounce after a backend restart.",
                    details: new Dictionary<string, string>
                    {
                        ["automatic"] = "true",
                        ["source"] = TaskIntegrationRecoveryService.AcceptanceRailSource,
                        ["attemptEpoch"] = obligation.OperatorReviewEpoch.ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                        ["resultSha"] = obligation.ResultSha,
                        ["deliveryRef"] = obligation.ResultRef,
                        ["reason"] = obligation.FailureCode,
                        ["previousRoute"] = obligation.PreviousRoute ?? "unknown",
                        ["selectedRoute"] = obligation.SelectedRoute ?? "unknown",
                        ["routeReason"] = obligation.RouteReason ?? "receipt unavailable",
                        ["policyVersion"] = obligation.PolicyVersion ?? "unknown",
                        ["operatorPinPresent"] = obligation.OperatorPinPresent.ToString().ToLowerInvariant(),
                    });
            }
            IntegrationBounceObligationStore.Update(ready.FolderPath, obligation with
            {
                State = "queued",
                RouteDecision = "automatic",
                ClaimedAtUtc = DateTimeOffset.UtcNow,
            });
            AppendAction(ready, "requeued", "Recovered queued integration bounce after restart.");
        }
    }

    /// <summary>
    /// Replays a card whose last failure was attributed to the host or the
    /// provider account (AGT-2749). The delivery is unchanged, so this path must
    /// not write a rebase steer: the card only goes back to
    /// <see cref="TaskStates.AutoReview"/> to be verified again.
    /// </summary>
    private async Task<bool> RequeueInfrastructureAsync(
        TaskInfo job,
        TaskIntegrationStatus status,
        int retryNumber,
        int maximum,
        CancellationToken ct)
    {
        var failureClass = status.Failure?.FailureClass ?? RunFailureClass.Unknown;
        var signature = status.Failure?.FailureSignature ?? RunFailureSignatures.Unclassified;
        var reason = $"The last integration failure is {ClassText(failureClass)} ({signature}), not a verdict on the change. "
                     + $"Requeued to {TaskStates.AutoReview} as retry {retryNumber}/{maximum}.";

        // Open the durable resume point before exposing the card in Auto Review.
        // Keep the failed verdict so a refused move can restore it.
        var previousSettlement = RemoteDeliverySettlementStore.Read(job.FolderPath);
        var reopenedSettlement = previousSettlement is null ? null
            : RemoteDeliverySettlementStore.RequeueInfrastructure(job.FolderPath, previousSettlement);
        if (reopenedSettlement is null)
        {
            _logger.LogWarning("acceptance-rail-infrastructure-settlement-reset-failed project={Project} job={JobId}",
                job.ProjectName, job.Id);
            return false;
        }

        var movedToAutoReview = false;
        try
        {
            var outcome = await _transitions.MoveAsync(
                job.Id,
                TaskStates.AutoReview,
                job.WatchPath,
                ct,
                cause: TimelineActors.System,
                reason: reason,
                expectedSourceState: job.State,
                transitionCause: LaneChangeCauses.ReviewInfrastructure,
                transitionDetail: TaskIntegrationRecoveryService.AcceptanceRailSource);
            movedToAutoReview = outcome.Status == MoveJobStatus.Success;
            if (!movedToAutoReview)
            {
                _logger.LogWarning(
                    "acceptance-rail-infrastructure-requeue-refused project={Project} job={JobId} status={Status} message={Message}",
                    job.ProjectName,
                    job.Id,
                    outcome.Status,
                    outcome.Message);
                return false;
            }
        }
        finally
        {
            if (!movedToAutoReview && previousSettlement is not null)
            {
                // A failed MoveAsync can still have moved the folder before a
                // later write failed. Leave that card pending for the resume
                // sweep; restore the error only while it is in Human Review.
                try
                {
                    var current = _scanner.FindJob(job.Id, job.WatchPath);
                    if (current?.State == TaskStates.HumanReview
                        && Directory.Exists(current.FolderPath))
                    {
                        RemoteDeliverySettlementStore.TryWrite(
                            current.FolderPath, reopenedSettlement, previousSettlement);
                    }
                    else if (current?.State != TaskStates.AutoReview)
                    {
                        _logger.LogCritical(
                            "acceptance-rail-infrastructure-settlement-rollback-unavailable project={Project} job={JobId} state={State}",
                            job.ProjectName, job.Id, current?.State ?? "missing");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogCritical(ex,
                        "acceptance-rail-infrastructure-settlement-rollback-failed project={Project} job={JobId}",
                        job.ProjectName, job.Id);
                }
            }
        }

        var moved = _scanner.FindJob(job.Id, job.WatchPath);
        if (moved is null) return false;
        if (previousSettlement is not null)
            AgentStudio.Runner.AutoReviewResumeRetryStore.Clear(
                moved.FolderPath, previousSettlement.ReviewAttemptId);
        AppendAction(moved, AcceptanceRailReceipts.InfrastructureRequeueAction, reason, retryNumber);
        return true;
    }

    private async Task<bool> EscalateInfrastructureAsync(
        TaskInfo job,
        TaskIntegrationStatus? status,
        int used,
        int maximum,
        CancellationToken ct)
    {
        var failureClass = status?.Failure?.FailureClass ?? RunFailureClass.Unknown;
        var signature = status?.Failure?.FailureSignature ?? RunFailureSignatures.Unclassified;
        var reason = $"Integration recovery stopped after {used}/{maximum} {ClassSlug(failureClass)} requeues ({signature}). "
                     + "Fix the host or the account, then requeue the card.";
        var category = failureClass == RunFailureClass.Quota
            ? HumanReviewEscalationCategories.QuotaExhausted
            : HumanReviewEscalationCategories.Environmental;
        var outcome = await _humanReviewEscalation.EscalateAsync(
            job.Id,
            job.WatchPath,
            job.ProjectName,
            category,
            reason,
            ct);
        if (outcome.Status != MoveJobStatus.Success) return false;

        var moved = _scanner.FindJob(job.Id, job.WatchPath);
        if (moved is not null)
            AppendAction(moved, "escalated", reason, used);
        return true;
    }

    private static string ClassText(RunFailureClass failureClass) => failureClass switch
    {
        RunFailureClass.Quota => "a provider quota fault",
        RunFailureClass.Infrastructure => "an infrastructure fault",
        _ => "an unclassified fault",
    };

    private static string ClassSlug(RunFailureClass failureClass)
        => failureClass.ToString().ToLowerInvariant();

    private async Task<bool> EscalateAsync(
        TaskInfo job,
        IntegrationRecoveryBudgetUsage budget,
        int maximum,
        CancellationToken ct)
    {
        var reason = budget.ExhaustedReason(maximum);
        var outcome = await _humanReviewEscalation.EscalateAsync(
            job.Id,
            job.WatchPath,
            job.ProjectName,
            HumanReviewEscalationCategories.IntegrationRecoveryExhausted,
            reason,
            ct);
        if (outcome.Status != MoveJobStatus.Success) return false;

        var moved = _scanner.FindJob(job.Id, job.WatchPath);
        if (moved is not null)
            AppendAction(moved, "escalated", reason, budget.Used);
        return true;
    }

    private IntegrationRecoveryBudgetUsage CountConflictRequeues(TaskInfo job)
    {
        var subject = ReviewSubjectStore.Read(job.FolderPath);
        return IntegrationRecoveryBudget.Count(
            _timeline.ReadAll(job.FolderPath),
            subject,
            subject?.IntegrationBranch ?? job.IntegrationBranch);
    }

    /// <summary>
    /// Infrastructure replays already spent on this card, plus the instant of the
    /// last one. An infrastructure requeue writes no recovery intent, so the rail
    /// counts its own receipts instead of the recovery-queued events.
    /// </summary>
    private (int Count, DateTimeOffset? LastAt) CountInfrastructureRequeues(TaskInfo job)
        => AcceptanceRailReceipts.CountInfrastructureRequeues(_timeline, job.FolderPath);

    private bool HasExhaustionReceipt(TaskInfo job)
        => _timeline.ReadAll(job.FolderPath).Any(entry =>
            entry.Kind == TimelineEventKinds.AcceptanceRailActed
            && entry.Details?.GetValueOrDefault("action") == "escalated");

    private void AppendAction(
        TaskInfo job,
        string action,
        string summary,
        int? retryNumber = null)
    {
        var details = new Dictionary<string, string>
        {
            ["action"] = action,
            ["source"] = TaskIntegrationRecoveryService.AcceptanceRailSource,
        };
        if (retryNumber is not null)
            details["retryNumber"] = retryNumber.Value.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        _timeline.Append(
            job.FolderPath,
            TimelineEventKinds.AcceptanceRailActed,
            TimelineActors.System,
            summary,
            details: details);
    }

    private AcceptanceRailSnapshot Publish(AcceptanceRailSnapshot snapshot)
    {
        lock (_snapshotGate)
        {
            _current = snapshot;
            return _current;
        }
    }
}

public static class AcceptanceRailEndpoints
{
    public static void MapAcceptanceRailEndpoints(this WebApplication app)
    {
        app.MapGet("/api/pipeline/acceptance-rail", (
            AcceptanceRailHostedService rail) => Results.Ok(rail.Current));
        app.MapGet("/api/pipeline/integration-bounce/metrics", (
            TaskScannerService scanner, AcceptanceRailHostedService rail) => Results.Ok(
                IntegrationBounceObligationStore.Measure(
                    scanner.ScanAllAutomationJobsWithArchive(),
                    rail.Current.BounceFalseEligibility)));
    }
}
