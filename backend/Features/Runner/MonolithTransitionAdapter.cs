using Contract = AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.BatchGate;
using AgentStudio.Pipeline;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>Host boundary for the shared decision library. No transition rules belong here.</summary>
public static class MonolithTransitionAdapter
{
    internal static RunSkillAdmissionFailure? SkillContextAdmission(RunSkillSelection selection,
        IEnumerable<RunSkillCandidate> candidates) => RunSkillPolicy.Admit(selection, candidates);

    internal static IReadOnlyList<RunSkillCandidate> RequireSkills(RunSkillSelection selection)
        => RunSkillPolicy.ApplyRequirements(selection);

    internal static bool MatchesSkill(RunSkillPackage package, string mode, IEnumerable<string> paths)
        => RunSkillPolicy.Matches(package, mode, paths);

    internal static IReadOnlyList<RunSkillCandidate> BudgetSkills(RunSkillSelection selection)
        => RunSkillPolicy.ApplyBudget(selection);

    internal static IReadOnlyList<RunSkillCandidate> CheckSkillDelivery(
        RunSkillSelection selection, IReadOnlyList<string> paths) => RunSkillPolicy.Delivery(selection, paths);

    internal static int? NextSkillExtension(RunSkillSelection selection) => RunSkillPolicy.NextExtension(selection);

    internal static string SkillDeliveryFailure(string reason, IEnumerable<RunSkillCandidate> entries,
        RunSkillAdmissionFailure? failure = null) => RunSkillPolicy.DeliveryFailure(reason, entries, failure);

    internal static IReadOnlyList<RunSkillCandidate> SessionKindSkills(IReadOnlyList<TeamMemberSkillDeclaration>? declarations,
        string roleId, IReadOnlyList<TeamMemberSkillEntry> catalogue, string sessionKind)
        => TeamMemberSkillPolicy.Select(declarations, roleId, catalogue, sessionKind);

    internal static bool ParksIncompatibleProjectDefinition(string? outcome)
        => ProjectDefinitionCompatibilityPolicy.ParksPrelaunchRelease(outcome);

    internal static bool ParksInvalidCardDefinition(string? outcome)
        => ProjectDefinitionCompatibilityPolicy.ParksCardDefinitionRelease(outcome);

    internal static bool ParksProjectDefinitionReview(IReadOnlyList<ProjectDefinitionIssue> issues,
        int priorReissues, int maxReissues)
        => ProjectDefinitionCompatibilityPolicy.ParksReviewRefusal(issues, priorReissues, maxReissues);

    internal static TimeSpan? ReviewLeaseRecoveryDelay(int retriesSpent, int retryBudget,
        bool previouslyExpired, IReadOnlyList<TimeSpan> retryBackoff)
        => ReviewLeaseExpiryPolicy.RecoveryDelay(retriesSpent, retryBudget, previouslyExpired, retryBackoff);

    internal static bool IsInstallationAssignment(string creationSource)
        => AssignmentCardPolicy.IsAssignment(creationSource);

    internal static bool AssignmentAllowsLane(string creationSource, string targetState)
        => AssignmentCardPolicy.AllowsLane(creationSource, targetState);

    internal static int AssignmentOutputLimit(long tokens, decimal usd, long inputTokens,
        decimal inputUsd, decimal outputUsdPerMillion, int maximumOutput)
        => AssignmentCardPolicy.OutputLimit(tokens, usd, inputTokens, inputUsd, outputUsdPerMillion, maximumOutput);

    internal static bool IsSteeringCard(string? creationSource) => SteeringCardPolicy.IsSteering(creationSource);

    internal static bool SteeringCardOpen(string state) => SteeringCardPolicy.IsOpen(state);

    internal static SteeringCardDecision SteeringCard(SteeringCardFacts facts) => SteeringCardPolicy.Decide(facts);

    internal static SteeringDiffVerdict SteeringDiff(SteeringDiffFacts facts) => SteeringDiffPolicy.Evaluate(facts);

    internal static SteeringOutcomeDecision SteeringOutcome(SteeringOutcomeFacts facts) => SteeringOutcomePolicy.Decide(facts);

    internal static IReadOnlyList<string> SteeringOutcomeDenominators(SteeringOutcomeRule rule) => SteeringOutcomePolicy.Denominators(rule);

    internal static IReadOnlyList<string> SteeringOutcomeStopRules(SteeringOutcomeRule rule) => SteeringOutcomePolicy.StopRules(rule);

    internal static SteeringRevertDecision SteeringRevert(SteeringRevertFacts facts) => SteeringRevertPolicy.Decide(facts);

    internal static IReadOnlyList<string> MissingReviewFleetCapabilities(IReadOnlyList<IReadOnlyList<string>> refusals)
        => ReviewCapabilityBlockerPolicy.MissingFromEveryHost(refusals);

    internal static Contract.ReviewCapabilityBlockerDto DescribeReviewCapabilityBlocker(
        string attemptId, string taskKey, DateTime since, IReadOnlyList<string> missing)
        => ReviewCapabilityBlockerPolicy.Describe(attemptId, taskKey, since, missing);

    internal static string ReviewCapabilityBlockerReason(IReadOnlyList<string> missing)
        => ReviewCapabilityBlockerPolicy.Reason(missing);

    internal static ProviderSignInRun NextProviderSignIn(ProviderSignInRun? run, CapabilityHealthDto report)
        => ProviderSignInPolicy.Next(run, ProviderSignInPolicy.Classify(report), report.AdvertisedAt, report.FreshUntil);

    internal static (ProviderSignInState State, DateTime SinceUtc) HostSignIn(
        IReadOnlyCollection<ProviderSignInRun> roles, DateTime nowUtc) => ProviderSignInPolicy.Host(roles, nowUtc);

    internal static IReadOnlyList<IReadOnlyList<StallSignInHost>> GroupSignIns(IEnumerable<StallSignInHost> hosts)
        => ProviderSignInPolicy.Group(hosts);

    internal static IReadOnlyList<StallSignInHost> ExtendSignIns(IReadOnlyList<StallSignInHost> open,
        IEnumerable<StallSignInHost> unnamed) => ProviderSignInPolicy.Extend(open, unnamed);

    internal static bool SignInsRecovered(IEnumerable<ProviderSignInState> named) => ProviderSignInPolicy.Recovered(named);

    internal static string SignInTitle(string provider, IReadOnlyList<StallSignInHost> hosts)
        => ProviderSignInPolicy.Title(provider, hosts);

    internal static StallInterventionPlan SignInRequest(StallSignInFacts facts) => ProviderSignInPolicy.Plan(facts);

    internal static bool IsCheckoutIncidentCandidate(string project, string state)
        => CheckoutIncidentRecoveryPolicy.IsCandidate(project, state);

    internal static bool MatchesCheckoutIncident(CheckoutIncidentRecoveryFacts facts)
        => CheckoutIncidentRecoveryPolicy.Matches(facts);

    internal static bool AutomaticAcceptancePermits(int autonomyLevel)
        => AutomaticAcceptancePolicy.Permits(autonomyLevel);

    public static Contract.ReviewReportRequest ReviewMeasurements(
        Contract.ReviewReportRequest request, Contract.ReviewPlanDto? plan, bool replayInfrastructureOutcome = false)
        => ReviewMeasurementPolicy.NormalizeReport(request, plan, replayInfrastructureOutcome);

    internal static bool ReviewPlanReaderMayBuild(
        ReviewPlanReaderHold hold, int readerVersion, string? inputRevision)
        => ReviewPlanCompatibilityPolicy.MayBuild(hold, readerVersion, inputRevision);

    public static bool MayClaimMergeCheck(bool integration, int regularActive, int integrationActive, int regularSlots)
        => MergeCheckAdmissionPolicy.MayClaim(integration, regularActive, integrationActive, regularSlots);
    public static int MergeCheckQueuePriority(bool integration, bool quickCheck = false)
        => MergeCheckAdmissionPolicy.Priority(integration, quickCheck);
    public static bool MayReclaimExpiredGate(bool quickCheck) => MergeCheckAdmissionPolicy.MayReclaimExpired(quickCheck);
    public static PostMergeNightlySchedule PostMergeNightly(PostMergeProjectState state, DateTimeOffset now)
        => PostMergeNightlySchedule.Decide(state, now);

    public static bool PostMergeHostHasCapacity(int occupiedSlots, int slots, double? load, double maxLoad)
        => PostMergeSchedulingPolicy.CodingHostHasCapacity(occupiedSlots, slots, load, maxLoad);
    public static bool PostMergeClaimGateHoldsWindow(Contract.ClaimLoadGateDto? gate, double maxLoad)
        => PostMergeSchedulingPolicy.ClaimGateHoldsWindow(gate, maxLoad);
    public static bool PostMergeLeftToDedicatedHost(DateTimeOffset? dedicatedAskedAt, DateTimeOffset now)
        => PostMergeSchedulingPolicy.LeftToDedicatedHost(dedicatedAskedAt, now);
    public static bool PostMergeDrainRefusesWindow(bool drained, bool runsCheck, bool ownsGrant, bool recovering)
        => PostMergeSchedulingPolicy.DrainRefusesWindow(drained, runsCheck, ownsGrant, recovering);
    public static bool PostMergeMayClaimWindow(bool grantLive, bool ownsGrant, bool mayRecover, bool mayReplace,
        bool codingHasCapacity, bool mayObserveAndPlace)
        => PostMergeSchedulingPolicy.MayClaimWindow(grantLive, ownsGrant, mayRecover, mayReplace,
            codingHasCapacity, mayObserveAndPlace);
    public static bool PostMergeCustodyMayWrite(string? owner, long fence, string currentOwner,
        long currentFence, DateTimeOffset expires, DateTimeOffset now, bool acquiring, bool settling = false)
        => PostMergeCustodyPolicy.MayWrite(owner, fence, currentOwner, currentFence, expires, now, acquiring, settling);
    public static bool PostMergeCustodyMayRecover(string owner, long fence, string currentOwner, long currentFence)
        => PostMergeCustodyPolicy.MayRecover(owner, fence, currentOwner, currentFence);
    public static bool PostMergeCustodyMaySettleWithoutExecution(PostMergeRunRecord receipt, PostMergeRunRecord? active,
        string grantHostId, string? owner, long fence, string? custodyRunId, string? currentOwner, long currentFence)
        => PostMergeCustodyPolicy.MaySettleWithoutExecution(receipt, active, grantHostId, owner, fence,
            custodyRunId, currentOwner, currentFence);
    public static bool PostMergeCustodyMayReplace(DateTimeOffset started, string kind,
        DateTimeOffset? expires, DateTimeOffset now)
        => PostMergeCustodyPolicy.MayReplace(started, kind, expires, now);
    public static bool PostMergeCustodyNeedsVerdict(string status) => PostMergeCustodyPolicy.NeedsVerdict(status);
    public static bool PostMergeCustodyAdvancesWindow(string status, string kind)
        => PostMergeCustodyPolicy.AdvancesWindow(status, kind);

    public static bool PostMergeDeadlineReached(DateTimeOffset? opened, int minutes, DateTimeOffset now)
        => PostMergeSchedulingPolicy.DeadlineReached(opened, minutes, now);

    public static bool PostMergeNeedsOwner(DateTimeOffset? opened, int minutes, DateTimeOffset now)
        => PostMergeSchedulingPolicy.NeedsOwner(opened, minutes, now);

    public static bool PostMergeMaySupersede(string phase) => PostMergeSchedulingPolicy.MaySupersede(phase);
    public static bool PostMergeMayShareGateLane(string? active, string? candidate)
        => PostMergeSchedulingPolicy.MayShareGateLane(active, candidate);
    public static int PostMergeQueuePriority(string? kind) => PostMergeSchedulingPolicy.QueuePriority(kind);
    public static bool PostMergeHostMayExecute(string? advertisedEnvelope, string? lastReceiptEnvelope)
        => PostMergeEnvironmentFaultPolicy.HostMayExecute(advertisedEnvelope, lastReceiptEnvelope);
    public static bool PostMergeProvidesReferenceEnvelope(string? cgroupKind)
        => PostMergeEnvironmentFaultPolicy.ProvidesReferenceEnvelope(cgroupKind);
    public static string PostMergeTerminalStatus(string status, bool envelopeUnavailable, bool canaryFailed)
        => PostMergeEnvironmentFaultPolicy.TerminalStatus(status, envelopeUnavailable, canaryFailed);
    public static string PostMergeEnvironmentReason(bool envelopeUnavailable, bool canaryFailed)
        => PostMergeEnvironmentFaultPolicy.EnvironmentReason(envelopeUnavailable, canaryFailed);
    public static string? PostMergeMemoryFailure(PostMergeRunRecord run)
        => PostMergeEnvironmentFaultPolicy.FirstMemoryFailure(run.CommandMemory)?.Reason;
    public static string? PostMergeStopLiftRefusal(bool developStopped, string? runStatus, bool newerRedReceipt)
        => PostMergeEnvironmentFaultPolicy.LiftRefusal(developStopped, runStatus, newerRedReceipt);

    public static MachineBlockerDisposition ResolveIntegrationBlocker(IntegrationResolutionFacts facts)
        => IntegrationBlockerPolicy.Resolve(facts);

    public static MachineBlockerDisposition ResolveVerificationBlocker(VerificationResolutionFacts facts)
        => IntegrationBlockerPolicy.Verification(facts);

    public static bool IsVerificationBlocker(string reason) => IntegrationBlockerPolicy.IsVerificationBlocker(reason);

    public static bool MayWaitForIntegration(IntegrationBlockerFacts facts)
        => IntegrationBlockerPolicy.MayWait(facts);

    public static string IntegrationBlockerWaitLane => IntegrationBlockerPolicy.WaitLane;

    public static string? IntegrationBlockerDependency(string category, string reason)
        => IntegrationBlockerPolicy.Dependency(category, reason);

    public static IntegrationConflictAction IntegrationConflictRound(string outcome, int used, int maximum)
        => IntegrationConflictPolicy.Round(outcome, used, maximum);
    public static QueuedConflictPrecheckAction QueuedConflictPrecheck(QueuedConflictPrecheckFacts facts)
        => IntegrationConflictPolicy.Precheck(facts);
    internal static QueuedRoundMoveAction QueuedRoundMove(QueuedRoundMoveFacts facts)
        => IntegrationConflictPolicy.QueuedRoundMove(facts);
    public static QueuedDeliveryLaneAction QueuedDeliveryLane(QueuedDeliveryLaneFacts facts)
        => QueuedDeliveryLanePolicy.Decide(facts);
    public static string QueuedDeliveryExpectedLane(string? catalogRetrySourceLane)
        => QueuedDeliveryLanePolicy.ExpectedLane(catalogRetrySourceLane);
    public static bool IntegrationConflictRetry(bool deliveryChanged, bool targetChanged, bool pathsChanged)
        => IntegrationConflictPolicy.MayRetry(deliveryChanged, targetChanged, pathsChanged);
    public static IReadOnlyList<string> IntegrationConflictReservationPaths(IReadOnlyList<string> paths,
        IReadOnlySet<string>? registeredPaths = null)
        => IntegrationConflictPolicy.ReservationPaths(paths, registeredPaths);
    public static IEnumerable<IntegrationRecoveryReservation> IntegrationConflictBlockers(string card, string target, DateTimeOffset at, DateTimeOffset now,
        IReadOnlyList<string>? paths, IReadOnlyList<IntegrationRecoveryReservation> reservations)
        => IntegrationConflictPolicy.BlockingReservations(card, target, at, now, paths, reservations);
    public static DateTimeOffset IntegrationConflictOrder(string card, string target, DateTimeOffset at,
        IReadOnlyList<IntegrationRecoveryReservation> reservations)
        => IntegrationConflictPolicy.OrderAt(card, target, at, reservations);
    public static IntegrationQueuePlacement IntegrationQueuePlace(string card, bool holdsConflictReservation,
        IntegrationRedDevelopFacts redDevelop)
        => IntegrationQueuePriorityPolicy.Place(card, holdsConflictReservation, redDevelop);
    public static int IntegrationQueueRank(IntegrationQueueClass placement, bool redRepairWaiting)
        => IntegrationQueuePriorityPolicy.Rank(placement, redRepairWaiting);

    internal static ConflictClaimAction ClaimIntegrationConflict(ConflictOwner? owner, ConflictOwner claimant,
        bool previousAttemptRetired, bool hasPublication, bool usesRecordedResolution)
        => IntegrationConflictPolicy.Claim(owner, claimant, previousAttemptRetired, hasPublication, usesRecordedResolution);

    internal static bool OwnsIntegrationConflict(ConflictOwner? owner, string cardId, string attemptId, long fence)
        => IntegrationConflictPolicy.Owns(owner, cardId, attemptId, fence);

    internal static ConflictOwnerReleaseReason? ReleaseIntegrationConflictOwner(string? lane, bool integrated,
        bool accepted = false, bool deliverySuperseded = false, bool sourceRecoveryActive = false,
        bool retiredAttempt = false, bool repairOwner = false)
        => IntegrationConflictPolicy.ReleaseOwner(lane, integrated, accepted, deliverySuperseded, sourceRecoveryActive,
            retiredAttempt, repairOwner);

    internal static bool MaySettlePublishedRepair(string originalLane, bool originalDeliveryContained)
        => IntegrationConflictPolicy.MaySettlePublishedRepair(originalLane, originalDeliveryContained);

    public static int DispatchWaveOrder(int requested, int allocated, string? wave)
        => DispatchWavePolicy.InitialOrder(requested, allocated, wave);
    public static bool DispatchNeedsWave(int count) => DispatchWavePolicy.NeedsWave(count);
    public static string DispatchWaveLanding(string requested, string? wave, string mode, bool decision)
        => DispatchWavePolicy.Landing(requested, wave, mode, decision);
    public static DispatchPickupDecision DispatchWavePickup(DispatchPickupDecision planned, string? wave, bool complete)
        => DispatchWavePolicy.Pickup(planned, wave, complete);
    public static bool DispatchWaveRelease(string mode, bool lease, bool planned, bool packerSettled)
        => DispatchWavePolicy.MayRelease(mode, lease, planned, packerSettled);

    public static DispatchRecutPlan DispatchRecut(DispatchRecutFacts facts) => DispatchRecutPolicy.Plan(facts);
    public static bool DispatchRecutArchive(DispatchRecutArchiveFacts facts) => DispatchRecutPolicy.MayArchive(facts);
    public static string DispatchSourceKind(string source) => DispatchRecutPolicy.SourceKind(source);
    public static double? DispatchSizePrior(IReadOnlyList<int> counts) => DispatchRecutPolicy.Median(counts);
    public static bool DispatchRecutUndo(string state, DateTimeOffset? until, DateTimeOffset now)
        => DispatchRecutPolicy.MayUndo(state, until, now);

    public static DispatchCompetitionEvaluation DispatchCompetition(DispatchCompetitionFacts facts)
        => DispatchCompetitionPolicy.Evaluate(facts);

    public static DispatchLeaseDecision DispatchLease(DispatchLeaseState state, DispatchLeaseFacts facts)
        => DispatchLeasePolicy.Decide(state, facts);
    public static string DispatchWindow(string? wave, DateTimeOffset now) => DispatchLeasePolicy.Window(wave, now);
    public static string? DispatchLaterCard(IReadOnlyList<(string Card, DateTimeOffset At)> admissions)
        => DispatchLeasePolicy.LaterCard(admissions);

    public static bool DispatchDependencyRemoval(string teamMember, string? origin, bool redeemedT2)
        => DispatcherAuthorityPolicy.MayRemoveDependency(teamMember, origin, redeemedT2);

    internal static IReadOnlyList<string> ToolUseClasses => ToolUseOutlierPolicy.Classes;

    internal static IReadOnlyList<ToolUseShare> ToolUseMeasures(double reruns, double status, double failed, double checkTime)
        => ToolUseOutlierPolicy.Measures(reruns, status, failed, checkTime);

    internal static IReadOnlyList<ToolUseShare> ToolUseCrossings(int attempts, IReadOnlyList<ToolUseShare> measures)
        => ToolUseOutlierPolicy.Crossings(attempts, measures);

    internal static bool ToolUseRecordingOnly(DateTime deployedAt, DateTime now)
        => ToolUseOutlierPolicy.RecordingOnly(deployedAt, now);

    internal static bool MayAdmitToolUseAlarm(int sessions) => ToolUseOutlierPolicy.MayAdmit(sessions);

    public static bool GuardianShadowWeekComplete(DateTimeOffset? since, DateTimeOffset now)
        => LineGuardianPolicy.ShadowWeekComplete(since, now);

    public static bool GuardianComputeExhausted(GuardianBudgetFacts facts) => LineGuardianPolicy.ComputeExhausted(facts);
    public static bool GuardianMayClassify(GuardianBudgetFacts facts) => LineGuardianPolicy.MayClassify(facts);
    public static GuardianPermission GuardianOperation(GuardianOperationFacts facts) => LineGuardianPolicy.Authorize(facts);

    public static bool DispatcherOperation(DispatcherOperationFacts facts)
        => DispatcherAuthorityPolicy.Admits(facts);

    public static bool DispatcherLease(string teamMember, bool active, bool grants, bool shadowGate,
        bool expired, long expectedFence, long fence)
        => DispatcherAuthorityPolicy.MayAcquireLease(teamMember, active, grants, shadowGate, expired, expectedFence, fence);

    public static DispatchPlan DispatchExclusive(DispatchPlan plan, IReadOnlyList<DispatchExclusiveMark> prior,
        IReadOnlySet<string> present) => DispatchPickupPolicy.PreserveExclusive(plan, prior, present);

    public static DispatchPickupDecision DispatchPickup(DispatchPlan? plan, string card, DateTimeOffset now,
        bool authority, IReadOnlySet<string> satisfied)
        => DispatchPickupPolicy.Decide(plan, card, now, authority, satisfied);

    public static DistributionDecision QuotaDistribution(DistributionFacts facts) => QuotaDistributionPolicy.Decide(facts);

    public static string? DistributionCardGuard(DistributionCard card) => QuotaDistributionPolicy.CardGuard(card);

    public static DistributionRoundPlan DistributionRound(string? mode, DistributionDecision decision)
        => QuotaDistributionRoundPolicy.Plan(mode, decision);

    public static bool DistributionRoundDue(DateTime? lastRoundAt, DateTime now, bool signalled, bool awaitingMember = false)
        => QuotaDistributionRoundPolicy.Due(lastRoundAt, now, signalled, awaitingMember);

    public static DistributionMemberPlanCheck DistributionMemberPlan(string roundId, IReadOnlyList<DistributionAction> allowed,
        string? proposedRoundId, IReadOnlyList<DistributionPlanMove?>? moves)
        => QuotaDistributionRoundPolicy.CheckMemberPlan(roundId, allowed, proposedRoundId, moves);

    public static string DistributionMoveId(int index) => QuotaDistributionRoundPolicy.MoveId(index);

    public static string? DistributionMoveId(IReadOnlyList<DistributionAction> allowed, DistributionAction action)
        => QuotaDistributionRoundPolicy.MoveId(allowed, action);

    public static bool DistributionMemberTimedOut(DateTime? deadline, DateTime now)
        => QuotaDistributionRoundPolicy.MemberTimedOut(deadline, now);

    public static IReadOnlyList<DistributionWindowSignal> DistributionSignals(IReadOnlyList<DistributionWindow> windows,
        IReadOnlyList<DistributionWindowSignal> previous, DateTime now)
        => QuotaDistributionRoundPolicy.Signals(windows, previous, now);

    public static (IReadOnlyList<QuotaOrderHint> Hints, IReadOnlyList<QuotaHold> Holds) DistributionDispatchTerms(
        DistributionRoundTermsFacts facts) => QuotaDistributionRoundPolicy.DispatchTerms(facts);

    /// <summary>AGT-5281: a Ready card of a paused Outcome is held; running cards finish.</summary>
    public static GoalPickupDecision GoalPickup(GoalPickupFacts facts) => GoalPausePickupPolicy.Decide(facts);

    /// <summary>AGT-5878: a reviewed delivery that only has to merge again does not wait for its dependencies.</summary>
    public static bool MergeRoundStartsWithOpenDependencies(MergeRoundDependencyFacts facts)
        => MergeRoundDependencyPolicy.StartsWithOpenDependencies(facts);

    /// <summary>AGT-5537: whether a prepared version of Studio may be switched now.</summary>
    public static StudioVersionStartDecision StudioVersionStart(StudioVersionStartFacts facts) => StudioVersionStartPolicy.Decide(facts);

    /// <summary>AGT-5481: a Codex card starts only on a host with a free, valid Codex sign-in.</summary>
    public static CodexSignInDecision CodexSignIn(CodexSignInFacts facts) => CodexSignInAdmissionPolicy.Decide(facts);

    public static ProviderFitTable ProviderFitTableOrFallback(ProviderFitTable? table, out string? error)
        => ProviderFitPolicy.AcceptTable(table, out error);

    public static ProviderFitResult ProviderFit(ProviderFitTable table, string cardKey,
        IReadOnlyList<string> declaredScope, DispatchForecast forecast, string taskType, string title)
        => ProviderFitPolicy.Classify(table, cardKey, declaredScope, forecast, taskType, title);

    /// <summary>AGT-5249: fit outcomes per rule, provider and month, and the table changes they support.</summary>
    public static FitOutcomeReport FitOutcomes(ProviderFitTable table, IReadOnlyList<FitOutcomeCard> cards,
        DateTime from, DateTime to) => ProviderFitOutcomePolicy.Report(table, cards, from, to);

    public static DispatchPlan DispatchPlan(DispatchFacts facts, DispatchStrategy strategy)
        => DispatchPlanPolicy.Plan(facts, strategy);

    public static bool DispatchSemanticPair(bool deterministicRed, bool sameWindow, int members,
        bool namedByIsolation, IReadOnlyList<string> forecastOverlap)
        => DispatchConflictPolicy.IsSemanticPair(deterministicRed, sameWindow, members,
            namedByIsolation, forecastOverlap);

    public static AutoReviewStrandingAction AutoReviewStranding(AutoReviewStrandingFacts facts)
        => AutoReviewStrandingPolicy.Decide(facts);
    public static AutoReviewStrandingAction AutoReviewBatchRoute(AutoReviewStrandingAction decided,
        AutoReviewStrandingFacts facts, AutoReviewBatchRouteFacts route)
        => AutoReviewStrandingPolicy.RouteBatch(decided, facts, route);
    public static EngineDeliveryIntegrationAction EngineDeliveryIntegration(EngineDeliveryIntegrationFacts facts)
        => EngineDeliveryIntegrationPolicy.Decide(facts);
    public static bool EngineDeliveryIntegrationRetryable(string? integrationOutcome)
        => EngineDeliveryIntegrationPolicy.IsRetryableOutcome(integrationOutcome);
    public static bool EngineDeliveryIntegrationPublished(string? integrationOutcome)
        => EngineDeliveryIntegrationPolicy.IsPublishedOutcome(integrationOutcome);

    public static TransitionDecision Decide(TransitionFacts facts) => TransitionDecisionPolicy.Decide(facts);
    public static FailureRecoveryAction FailureRecovery(FailureRecoveryFacts facts)
        => FailureRecoveryPolicy.Decide(facts);

    public static bool ConfirmedRedHandoff(bool red, bool currentReceipt, bool namedTest, bool sameTipFailure,
        bool provenRegression, bool existingRepair)
        => RedDevelopRepairPolicy.ConfirmedHandoff(red, currentReceipt, namedTest, sameTipFailure,
            provenRegression, existingRepair);

    public static string RedRepairDraftLane => RedDevelopRepairPolicy.DraftLane;

    public static string RedRepairCreationLane => RedDevelopRepairPolicy.CreationLane;
    public static RedTestModelRung SharedRedRepairRung(RedTestModelRung requested, IEnumerable<RedTestModelRung> active)
        => RedDevelopRepairPolicy.SharedRepairRung(requested, active);
    public static bool QueuedRedRepair(string lane) => RedDevelopRepairPolicy.QueuedRepair(lane);
    public static bool SameRedRepair(IReadOnlyCollection<string> previous, IReadOnlyCollection<string> current)
        => RedDevelopRepairPolicy.SameRedState(previous, current);
    public static bool CloseUnusedRedRepair(string lane, bool hasRun)
        => RedDevelopRepairPolicy.CloseUnusedOnGreen(lane, hasRun);
    public static bool RedRepairPickupOverdue(TimeSpan age, string? lane)
        => RedDevelopRepairPolicy.PickupOverdue(age, lane);
    public static RedDevelopRepairDecision RedDevelopRepair(RedDevelopRepairFacts facts)
        => RedDevelopRepairPolicy.Decide(facts);
    public static RecurringRepairCardAction RecurringRepairCard(string? lane)
        => RedDevelopRepairPolicy.RecurringCard(lane);
    public static ReviewRedTestDecision ReviewRedTest(ReviewRedTestFacts facts) => ReviewRedTestPolicy.Decide(facts);
    public static bool ReviewIncidentClosesWithRepair(string? repairLane)
        => ReviewRedTestPolicy.ClosesWithRepair(repairLane);
    public static bool MayCreateRelease(bool developRed)
        => RedDevelopRepairPolicy.MayCreateRelease(developRed);
    public static RedTestTriageDecision RedTestTriage(RedTestTriageFacts facts) => RedTestTriagePolicy.Decide(facts);
    public static bool QuarantineActive(AgentStudio.TaskServer.Contracts.ProjectTestQuarantine entry, DateTimeOffset now)
        => TestQuarantineLifecyclePolicy.Active(entry, now);
    public static string? QuarantineStartRefusal(IReadOnlyList<AgentStudio.TaskServer.Contracts.ProjectTestQuarantine> active,
        string kind, bool baseTest) => TestQuarantineLifecyclePolicy.StartRefusal(active, kind, baseTest);
    public static string? QuarantineRenewRefusal(AgentStudio.TaskServer.Contracts.ProjectTestQuarantine entry,
        bool owner, string? lane, DateTimeOffset now) => TestQuarantineLifecyclePolicy.RenewRefusal(entry, owner, lane, now);
    public static string? QuarantineLiftRefusal(bool owner, IReadOnlyList<RedTestLiftRun> runs)
        => TestQuarantineLifecyclePolicy.LiftRefusal(owner, runs);
    public static int? QuarantineAwaitedCheck(IReadOnlyList<RedTestLiftRun> runs)
        => TestQuarantineCheckPolicy.AwaitedCheck(runs);
    public static IReadOnlyList<HeldQuarantineCheckFacts> QuarantineCheckRequest(DevelopCheckFacts develop,
        IReadOnlyList<HeldQuarantineCheckFacts> held) => TestQuarantineCheckPolicy.Request(develop, held);
    public static string? QuarantineNightlySuite(AgentStudio.TaskServer.Contracts.PostMergeProjectState state,
        AgentStudio.TaskServer.Contracts.ProjectTestQuarantine entry)
        => TestQuarantineCheckPolicy.NightlySuite(state, entry);
    public static bool QuarantineCheckRequested(AgentStudio.TaskServer.Contracts.PostMergeProjectState state,
        AgentStudio.TaskServer.Contracts.PostMergeQuarantineCheck check)
        => TestQuarantineCheckPolicy.Requested(state, check);
    public static string DescribeQuarantineCheck(int? awaited, bool repairInTip, bool running, bool requested,
        string? nightlySuiteId, string? admissionReason)
        => TestQuarantineCheckPolicy.Describe(awaited, repairInTip, running, requested, nightlySuiteId, admissionReason);
    public static bool PostMergeWindowPending(AgentStudio.TaskServer.Contracts.PostMergeWindowObservation? window)
        => TestQuarantineCheckPolicy.WindowPending(window);
    public static string QuarantineDevelopState(string? lineStop) => TestQuarantineLifecyclePolicy.DevelopState(lineStop);
    public static bool MayReleaseQuarantines(string? lineStop, bool held)
        => TestQuarantineLifecyclePolicy.MayCreateRelease(lineStop, held);
    public static IReadOnlyList<TestQuarantineHoldFact> ActiveQuarantineHolds(
        IReadOnlyList<ProjectTestQuarantine> entries, DateTimeOffset now) => HoldScopePolicy.ActiveHolds(entries, now);
    public static IReadOnlyList<TestQuarantineHoldFact> ActiveQuarantineHolds(
        AgentStudio.TaskServer.Contracts.PostMergeProjectState? state, DateTimeOffset now) => HoldScopePolicy.ActiveHolds(state, now);
    public static string? QuarantineIntegrationBlock(IReadOnlyCollection<string> paths,
        IReadOnlyList<TestQuarantineHoldFact> holds, string cardId, IReadOnlyList<string>? aliases = null)
        => HoldScopePolicy.IntegrationBlock(paths, holds, cardId, aliases);
    public static IReadOnlyList<string> QuarantineUnprovenByFallback(IReadOnlyList<TestQuarantineHoldFact> holds)
        => HoldScopePolicy.UnprovenByFallback(holds);
    public static IntegrationResultDecision IntegrationResult(string outcome, int attemptsUsed)
        => IntegrationResultPolicy.Decide(outcome, attemptsUsed);
    public static TimeSpan IntegrationHoldRecheckInterval => IntegrationResultPolicy.HoldRecheckInterval;
    public static bool PublicationAwaitsCatalog(string? status)
        => RuntimeAssetPublicationPolicy.AwaitsCatalog(status);
    public static bool RuntimeCatalogWaitExpired(DateTimeOffset since, DateTimeOffset now)
        => RuntimeAssetPublicationPolicy.CatalogWaitExpired(since, now);
    public static TimeSpan MissingRuntimeCatalogRetryDelay(int attempts)
        => RuntimeAssetPublicationPolicy.MissingCatalogRetryDelay(attempts);
    public static bool MayIntegrateLineStop(string? lineStop, string cardId, IReadOnlyList<string> repairs)
        => TestQuarantineLifecyclePolicy.MayIntegrateLineStop(lineStop, cardId, repairs);
    public static ReviewBudgetDecision ReviewBudget(ReviewBudgetFacts facts) => ReviewBudgetPolicy.Decide(facts);
    public static DeepReviewDecision DeepReview(DeepReviewGrounds facts, string mode,
        string? ruleVersionId = null, bool? ruleSelection = null, string? ruleModel = null,
        string? ruleThinkingLevel = null)
        => DeepReviewPolicy.Decide(facts, mode, ruleVersionId, ruleSelection,
            ruleModel, ruleThinkingLevel);

    public static IReadOnlyList<ReviewFollowUpFinding> MergeReviewFindings(
        IEnumerable<ReviewFollowUpFinding> findings)
        => ReviewFindingMergePolicy.Merge(findings);
    public static IReadOnlyList<ReviewVerdictDto> MergeReviewVerdicts(
        IEnumerable<ReviewVerdictDto> verdicts)
        => ReviewFindingMergePolicy.MergeVerdicts(verdicts);
    public static ReviewConcernActionability ClassifyReviewFinding(ReviewFollowUpFinding finding)
        => ReviewFollowUpPolicy.Classify(finding);
    public static ReviewPreAdmissionDecision ReviewPreAdmission(bool batchDeferredAccepted,
        ReviewFollowUpAction followUp)
        => ReviewPreAdmissionPolicy.Decide(batchDeferredAccepted, followUp);
    public static IReadOnlyList<string> BlockingReviewFindingKeys(
        IEnumerable<ReviewFollowUpFinding> findings)
        => ReviewFindingMergePolicy.BlockingFingerprints(findings);
    public static IReadOnlyList<string> BlockingReviewFindingKeys(
        IEnumerable<ReviewVerdictDto> verdicts)
        => BlockingReviewFindingKeys(verdicts.SelectMany(ReviewFollowUpFinding.FromVerdict));
    public static OperatorSweepDecision Sweep(string sweep, OperatorSweepTrigger? trigger, OperatorSweepGuardFacts facts)
        => OperatorSweepPolicy.Decide(sweep, trigger, facts);

    public static TransitionDecision StageCoding(string taskId, string attemptId, string? targetState)
        => StageDecisionPolicy.Coding(taskId, attemptId, targetState);

    public static bool AbandonsCodingCompletion(string currentState)
        => StageDecisionPolicy.AbandonsCodingCompletion(currentState);

    public static bool ReportReviewHostRuns(bool reportOnly, bool monolithOwnsAutoReview)
        => ReportReviewPolicy.HostRunsReportReview(reportOnly, monolithOwnsAutoReview);

    public static ReportReviewDecision ReportReviewSettle(ReportReviewOutcomeFacts facts)
        => ReportReviewPolicy.Settle(facts);

    public static StagePolicyDecision StageGateTransition(string taskId, string attemptId,
        int failed, int roundsUsed, int roundsAllowed,
        bool infrastructureFailure = false, bool interventionRequired = false)
        => StageDecisionPolicy.GateTransition(taskId, attemptId, failed, roundsUsed,
            roundsAllowed, infrastructureFailure, interventionRequired);

    public static ReviewFollowUpDecision ReviewFollowUp(
        IEnumerable<ReviewFollowUpFinding> findings, int concernRoundsUsed, int maxConcernRounds)
        => ReviewFollowUpPolicy.Decide(findings, concernRoundsUsed, maxConcernRounds);

    public static RemoteDeliveryIntegrationDecision RemoteDeliveryIntegration(
        bool hasSettledResultEnvelope, string? reviewOutcome, ReviewPlanDto? reviewPlan,
        IReadOnlyList<ReviewVerdictDto> verdicts)
        => RemoteDeliveryIntegrationPolicy.Decide(hasSettledResultEnvelope, reviewOutcome, reviewPlan, verdicts);

    public static bool RemoteDeliveryEngineAdmits(TransitionAction? action)
        => RemoteDeliveryIntegrationPolicy.AdmitsEngineTransition(action?.ToString());

    public static string? RemoteDeliveryReplayRefusal(RemoteDeliveryReplayAdmissionFacts facts)
        => RemoteDeliveryIntegrationPolicy.ReplayRefusal(facts);

    public static string ExplainRemoteDeliveryReplayRefusal(string code)
        => RemoteDeliveryIntegrationPolicy.ExplainReplayRefusal(code);

    public static ReviewRoundBudgetDecision ReviewRoundBudget(
        ReviewRoundBudgetLedger ledger, string attemptId, IEnumerable<string> blockedAspects,
        int maximumRounds, int consecutiveBlockRounds,
        int? priorAutomaticReissues = null, int? maximumAutomaticReissues = null)
        => ReviewRoundBudgetPolicy.Decide(ledger, attemptId, blockedAspects, maximumRounds,
            consecutiveBlockRounds, priorAutomaticReissues, maximumAutomaticReissues);

    public static CardRoundBudgetAction CardRoundBudget(CardRoundBudgetState budget,
        IEnumerable<string> blockingAspects)
        => CardRoundBudgetPolicy.Decide(budget, blockingAspects);

    public static CardRoundBudgetAction CardRoundBudgetForReview(CardRoundBudgetState budget,
        IReadOnlyCollection<string> blockingAspects, bool opensConcernRound)
        => CardRoundBudgetPolicy.DecideForReview(budget, blockingAspects, opensConcernRound);

    public static string GateCancellation(string? expectedSha, string? currentSha,
        string? expectedLane, string? currentLane, bool continuePending,
        bool shuttingDown, string? reportedReason = null)
        => GateCancellationPolicy.Decide(expectedSha, currentSha, expectedLane, currentLane,
            continuePending, shuttingDown, reportedReason);

    public static int GateStartsAfterCancellation(int startsBeforeThisRun, string? reason, bool serviceStopping)
        => GateCancellationPolicy.ChargedStartsAfterCancellation(startsBeforeThisRun, reason, serviceStopping);

    public static int GateStartsAfterServiceRestart(int chargedStarts, string? runByInstance, string currentInstance)
        => GateCancellationPolicy.ChargedStartsAfterServiceRestart(chargedStarts, runByInstance, currentInstance);

    public static PerTaskFallbackWaitDecision PerTaskFallbackEngineWait(EngineDecisionWaitFacts facts)
        => PerTaskFallbackWaitPolicy.EngineDecision(facts);

    public static PerTaskFallbackWaitDecision PerTaskFallbackFlight(FallbackFlightFacts facts)
        => PerTaskFallbackWaitPolicy.Flight(facts);

    public static bool PerTaskFallbackCancelsStalledStage(string stage)
        => PerTaskFallbackWaitPolicy.CancelsStalledStage(stage);

    public static bool PerTaskFallbackDetachesCancelledFlight(DateTimeOffset cancelledAtUtc, DateTimeOffset nowUtc)
        => PerTaskFallbackWaitPolicy.DetachesCancelledFlight(cancelledAtUtc, nowUtc);

    public static bool GateCancellationOwnsResult(string? expectedSha, string? currentSha,
        string? expectedAttempt, string? currentAttempt,
        string? expectedLane, string? currentLane, bool continuePending)
        => GateCancellationPolicy.OwnsResult(expectedSha, currentSha,
            expectedAttempt, currentAttempt, expectedLane, currentLane, continuePending);

    public static BatchPlanStep BatchPlan(BatchPlanFacts facts)
        => BatchPlanDecisionPolicy.Decide(facts);

    /// <summary>AGT-3563: every batch phase change is a compare-and-swap through this rule.</summary>
    public static BatchPhaseTransitionDecision BatchPhaseTransition(BatchPhaseTransitionFacts facts)
        => BatchPhaseTransitionPolicy.Decide(facts);

    public static IReadOnlyList<BatchMemberClaim> BatchMemberDispositions(BatchPhase phase,
        IReadOnlyList<BatchMemberClaim> members, IReadOnlyDictionary<string, string> replayOutcomes)
        => BatchPhaseTransitionPolicy.Dispositions(phase, members, replayOutcomes);

    public static IReadOnlyList<BatchInvariantFinding> BatchGateInvariants(BatchInvariantFacts facts)
        => BatchGateInvariantPolicy.Assess(facts);

    public static BatchPendingRecoveryAction BatchPendingRecovery(BatchPendingRecoveryFacts facts)
        => BatchPendingRecoveryPolicy.Decide(facts);

    public static GateQueueOverrunAction GateQueueOverrun(string? budgetName, string? budgetPhase,
        string? lane, bool currentGeneration, TimeSpan totalQueueWait = default, TimeSpan? queueWaitCap = null)
        => GateQueueStallPolicy.Decide(budgetName, budgetPhase, lane, currentGeneration,
            totalQueueWait, queueWaitCap);

    public static TimeSpan GateQueueWaitCap(TimeSpan queueBudget) => GateQueueStallPolicy.QueueWaitCap(queueBudget);

    public static bool RetryIntegrationAdmission(string? budgetName, string? phase, int attempts)
        => GateQueueStallPolicy.RetryIntegrationAdmission(budgetName, phase, attempts);

    public static bool IsGateQueueOverrun(string? budgetName, string? budgetPhase)
        => GateQueueStallPolicy.IsQueueOverrun(budgetName, budgetPhase);

    public static bool GateHostUnavailable(bool failed, bool cancelled, string? evidence, int failingItems)
        => GateHostOutagePolicy.IsHostUnavailable(failed, cancelled, evidence, failingItems);

    public static bool GateHostMayStartRun(DateTimeOffset? outageSinceUtc, DateTimeOffset lastAttemptUtc,
        int failedProbes, DateTimeOffset nowUtc)
        => GateHostOutagePolicy.MayStartRun(outageSinceUtc, lastAttemptUtc, failedProbes, nowUtc);

    public static bool GateHostMayStartRun(DateTimeOffset? outageSinceUtc, DateTimeOffset lastAttemptUtc,
        int failedProbes, DateTimeOffset nowUtc, bool transportProbe)
        => GateHostOutagePolicy.MayStartRun(outageSinceUtc, lastAttemptUtc, failedProbes, nowUtc, transportProbe);

    public static bool GateHostProbeDue(DateTimeOffset? outageSinceUtc, DateTimeOffset lastAttemptUtc,
        int failedProbes, DateTimeOffset nowUtc)
        => GateHostOutagePolicy.ProbeDue(outageSinceUtc, lastAttemptUtc, failedProbes, nowUtc);

    public static string? GateTransportFailureKind(string? evidence)
        => GateHostOutagePolicy.TransportFailureKind(evidence);

    public static bool GateHostMarksUnreachable(int sameKindFailures, int threshold)
        => GateHostOutagePolicy.MarksUnreachable(sameKindFailures, threshold);

    public static bool GateTransportEscalationReturns(bool escalatedByTransport, DateTimeOffset escalatedAtUtc,
        DateTimeOffset? hostReachedAtUtc, bool outageOpen)
        => GateHostOutagePolicy.ReturnsTransportEscalation(escalatedByTransport, escalatedAtUtc,
            hostReachedAtUtc, outageOpen);

    public static bool GateHostHoldsReplay(bool outageOpen) => GateHostOutagePolicy.HoldsGateReplay(outageOpen);

    public static string GateHostOwnerAdvice(string? host) => GateHostOutagePolicy.OwnerAdvice(host);

    public static string GateTransportFailureKindText(string? kind) => GateHostOutagePolicy.DescribeKind(kind);

    public static bool GateHostOutageEscalates(DateTimeOffset outageSinceUtc, DateTimeOffset nowUtc,
        TimeSpan escalateAfter, bool alreadyEscalated)
        => GateHostOutagePolicy.EscalatesGate(outageSinceUtc, nowUtc, escalateAfter, alreadyEscalated);

    public static string GateHostWaitingReason(DateTimeOffset outageSinceUtc)
        => GateHostOutagePolicy.WaitingReason(outageSinceUtc);

    public static bool GateQueueStallReminds(DateTimeOffset lastRaisedAtUtc, DateTimeOffset nowUtc)
        => GateQueueStallPolicy.RemindsStall(lastRaisedAtUtc, nowUtc);

    public static bool BatchBacklogAgedOut(DateTimeOffset readyAtUtc, DateTimeOffset nowUtc, int deadlineMinutes)
        => BatchGateLookAheadPlanner.AgedOut(readyAtUtc, nowUtc, deadlineMinutes);

    public static bool BatchGateHostIdle(bool loadClear, bool batchRunning, int perTaskGates,
        int slotsBusy, int slotsTotal)
        => BatchGateLookAheadPlanner.GateHostIdle(loadClear, batchRunning, perTaskGates, slotsBusy, slotsTotal);

    public static bool PerTaskGateSlotFree(int perTaskGates, int slotsTotal)
        => BatchGateLookAheadPlanner.PerTaskGateSlotFree(perTaskGates, slotsTotal);

    public static string? BatchCompanionSuiteRefusal(int batchGatesRunning, int companionSuitesRunning)
        => BatchGateLookAheadPlanner.CompanionSuiteRefusal(batchGatesRunning, companionSuitesRunning);

    public static bool BatchPartnerMissingRoute(string? planEvent)
        => BatchGateLookAheadPlanner.PartnerMissingRoute(planEvent);

    public static string? PerTaskSuiteRefusal(PerTaskSuiteFacts facts)
        => BatchGateLookAheadPlanner.PerTaskSuiteRefusal(facts);

    public static IReadOnlyList<string> BatchStartOrder(IEnumerable<BatchGateStartCandidate> formed,
        DateTimeOffset nowUtc)
        => BatchGateStartPolicy.Order(formed, nowUtc);

    public static BatchRepackDecision BatchRepack(BatchRepackFacts facts)
        => BatchFormationPolicy.Repack(facts);

    public static (bool Overlap, string Detail) BatchRepackExclusion(BatchPlannerCard card,
        IReadOnlyList<BatchPlannerCard> selected, int maximumSize, string overlap)
        => BatchFormationPolicy.RepackExclusion(card, selected, maximumSize, overlap);

    public static IReadOnlyList<BatchPlannerCard> BatchLargestCompatible(IReadOnlyList<BatchPlannerCard> ordered,
        int maximumSize, string overlap)
        => BatchFormationPolicy.LargestCompatible(ordered, maximumSize, overlap);

    public static IReadOnlyList<string> BatchConflictingFiles(BatchPlannerCard left, BatchPlannerCard right)
        => BatchFormationPolicy.ConflictingFiles(left, right);

    public static BatchCloseSelection BatchCloseSelection(IReadOnlyCollection<string> eligibleKeys,
        IReadOnlyList<string> proposedKeys, int minimumSize, int maximumSize)
        => BatchFormationPolicy.CloseSelection(eligibleKeys, proposedKeys, minimumSize, maximumSize);

    public static BatchFormationRoute BatchLookAheadRoute(string decision)
        => BatchFormationPolicy.LookAheadRoute(decision);

    public static bool BatchConsumesCloseNow(BatchFormationRoute route)
        => BatchFormationPolicy.ConsumesCloseNow(route);

    public static IReadOnlyList<string> BatchLookAheadCloseKeys(IEnumerable<string> provenGreenKeys,
        IEnumerable<string> proposedMembers)
        => BatchFormationPolicy.LookAheadCloseKeys(provenGreenKeys, proposedMembers);

    public static IReadOnlyList<string> BatchSnapshotEligible(IEnumerable<(string TaskKey, bool Excluded)> members)
        => BatchFormationPolicy.SnapshotEligible(members);

    public static AgentStudio.TaskServer.Contracts.BatchGate.BatchPlanDecision BatchPlanWithExcluded(
        AgentStudio.TaskServer.Contracts.BatchGate.BatchPlanDecision plan,
        IReadOnlyList<AgentStudio.TaskServer.Contracts.BatchGate.BatchPlanExcludedMember> excluded)
        => BatchFormationPolicy.WithExcluded(plan, excluded);

    public static BatchThresholdPlan BatchThresholdPlan(bool closed, bool perTask, string? formationReason,
        int queuedPartners, int eligibleCount, int currentCount)
        => BatchFormationPolicy.ThresholdPlan(closed, perTask, formationReason, queuedPartners, eligibleCount,
            currentCount);

    public static BatchAdmissionVerdict BatchAdmitMember(bool generationSuperseded, bool policyExcluded,
        bool operatorEject)
        => BatchFormationPolicy.AdmitMember(generationSuperseded, policyExcluded, operatorEject);

    public static BatchAdmissionReplay BatchAdmitReplay(int conflictedFiles, bool success, bool hasTip,
        bool mappingComplete, bool unattributableFailure)
        => BatchFormationPolicy.AdmitReplay(conflictedFiles, success, hasTip, mappingComplete, unattributableFailure);

    public static BatchAdmissionOutcome BatchAdmissionOutcome(bool baseMoved, bool replacement, int rejected,
        int admitted, int minimumSize)
        => BatchFormationPolicy.AdmissionOutcome(baseMoved, replacement, rejected, admitted, minimumSize);

    public static BatchIntentDecision BatchIntent(BatchIntentFacts facts)
        => BatchFormationPolicy.Decide(facts);

    public static BatchIntentStep BatchIntentRecovery(BatchIntentRecoveryFacts facts)
        => BatchFormationPolicy.Recover(facts);

    public static bool BatchMayRetirePredecessors(BatchPhase? successorPhase)
        => BatchFormationPolicy.MayRetirePredecessors(successorPhase);

    public static bool BatchPhaseIsTerminal(BatchPhase phase)
        => BatchPhaseTransitionPolicy.IsTerminal(phase);

    public static bool BatchFlightLeaseDeadlinePassed(DateTimeOffset startedAtUtc, bool leaseClaimed,
        DateTimeOffset nowUtc, int deadlineMinutes)
        => BatchGateStartPolicy.LeaseDeadlinePassed(startedAtUtc, leaseClaimed, nowUtc, deadlineMinutes);

    public static bool BatchFlightStartsNext(bool cancelledAtLeaseDeadline, bool batchStillFormed,
        bool batchRetired, bool gateRan, bool reformedIntoSuccessor, bool followsCompletedFlight)
        => BatchGateStartPolicy.StartsNextAfterFlight(cancelledAtLeaseDeadline, batchStillFormed,
            batchRetired, gateRan, reformedIntoSuccessor, followsCompletedFlight);

    public static bool BatchEndInterruptedIsolation(bool red, bool flightActive,
        bool hasPendingMember, bool allMembersHaveFindings)
        => BatchGateStartPolicy.EndInterruptedIsolation(red, flightActive,
            hasPendingMember, allMembersHaveFindings);

    // AGT-3858: a red cohort that no isolation child reproduced.
    public static bool BatchRedIsFlakySuspect(int childRuns, bool everyChildPassed, bool everyChildOnCohortCode)
        => BatchFlakySuspectPolicy.IsFlakySuspect(childRuns, everyChildPassed, everyChildOnCohortCode);

    public static bool BatchRegatesFlakySuspectCohort(bool flakySuspect, bool alreadyRegated,
        bool isolationRetry, int remainingMembers)
        => BatchFlakySuspectPolicy.RegatesCohort(flakySuspect, alreadyRegated, isolationRetry, remainingMembers);

    public static string BatchFlightLeaseDeadlineReason(int deadlineMinutes)
        => BatchGateStartPolicy.LeaseDeadlineReason(deadlineMinutes);

    // AGT-3569: the durable flight claim of a batch scope.
    public static BatchFlightClaimDecision BatchFlightClaim(BatchFlightClaimFacts? current)
        => BatchFlightClaimPolicy.Decide(current);

    public static BatchFlightClaimExpiry? BatchFlightClaimExpiryOf(BatchFlightClaimFacts claim)
        => BatchFlightClaimPolicy.Expiry(claim);

    public static bool BatchFlightClaimLive(BatchFlightClaimFacts claim) => BatchFlightClaimPolicy.IsLive(claim);

    public static bool BatchFlightClaimRenews(BatchFlightClaimFacts claim) => BatchFlightClaimPolicy.Renews(claim);

    public static BatchFlightExpiryOutcome BatchFlightOutcomeOnExpiry(BatchFlightStage stage,
        BatchFlightClaimExpiry expiry, int priorExpiries)
        => BatchFlightClaimPolicy.Outcome(stage, expiry, priorExpiries);

    public static DateTimeOffset BatchFlightStageDeadline(BatchFlightStage stage, DateTimeOffset nowUtc,
        int reservationDeadlineMinutes, int gateTimeoutMinutes)
        => BatchFlightClaimPolicy.StageDeadline(stage, nowUtc, reservationDeadlineMinutes, gateTimeoutMinutes);

    public static int BatchFlightStageDeadlineMinutes(BatchFlightStage stage, int reservationDeadlineMinutes,
        int gateTimeoutMinutes)
        => BatchFlightClaimPolicy.DeadlineMinutes(stage, reservationDeadlineMinutes, gateTimeoutMinutes);

    public static string BatchFlightExpiryReason(BatchFlightStage stage, BatchFlightClaimExpiry expiry,
        BatchFlightExpiryOutcome outcome, int deadlineMinutes, string? heldBy = null)
        => BatchFlightClaimPolicy.ExpiryReason(stage, expiry, outcome, deadlineMinutes, heldBy);

    public static BatchFlightClaimExpiry BatchFlightClaimExpiryClassified(BatchFlightStage stage,
        BatchFlightClaimExpiry expiry, bool perTaskJobHoldsReservation)
        => BatchFlightClaimPolicy.Classify(stage, expiry, perTaskJobHoldsReservation);

    public static GateQueueAssessment GateQueue(GateQueueFacts facts) => GateQueueStallPolicy.Assess(facts);

    /// <summary>AGT-3400 S4: shadow review package formation; no lane, verdict or settlement effect.</summary>
    public static IReadOnlyList<ReviewPackageFormationDecision> ReviewPackageFormation(ReviewPackageFormationInput input)
        => ReviewPackageFormationPolicy.Plan(input);

    public static bool GateQueueStallRaisesEvent(bool episodeOpen) => GateQueueStallPolicy.RaisesStallEvent(episodeOpen);

    public static bool GateQueueEpisodeDrained(int queueDepth) => GateQueueStallPolicy.EpisodeDrained(queueDepth);

    public static GateQueueReleaseRefusal? GateQueueStallReleaseRefusal(GateQueueReleaseFacts facts)
        => GateQueueStallPolicy.ReleaseRefusal(facts);

    public static RemoteReviewContinuationStep ContinuationReplay(IEnumerable<RoundTimelineFact> ledger,
        string attemptId, string cause, string moveKey, string currentState)
        => ContinuationReplayPolicy.Decide(ledger, attemptId, cause, moveKey, currentState);

    /// <summary>The AI Operator decision while the <c>OperatorDecision</c> switch selects Monolith.</summary>
    public static AiOperatorDecision Operator(AiOperatorDecisionPayload payload) => AiOperatorDecisionPolicy.Decide(payload);

    internal static string? CapacityTrialPressure(double? load, double? localLimit, string? gate, double stopLimit)
        => CapacityTrialPolicy.PressureRefusal(load, localLimit, gate, stopLimit);

    internal static string? CapacityTrialStop(CapacityTrialStopFacts facts)
        => CapacityTrialPolicy.StopReason(facts);

    internal static string CapacityTrialThroughput(CapacityTrialComparison? comparison, string workloadMix,
        DateTimeOffset started, DateTimeOffset? stopped)
        => CapacityTrialPolicy.Assess(comparison, workloadMix, started, stopped);

    internal static OperatorAdmissionDecision OperatorAdmission(OperatorAdmissionFacts facts)
        => OperatorAdmissionPolicy.Decide(facts);

    internal static string? ConfirmExactOperatorChange(OperatorExactChangeFacts facts)
        => OperatorAdmissionPolicy.ConfirmExactChange(facts);

    internal static OperatorReviewScore OperatorFamilyReview(IReadOnlyList<OperatorReviewCase> cases, DateTimeOffset now)
        => OperatorAdmissionPolicy.Review(cases, now);

    /// <summary>A measured loop boundary, without selecting a terminal action.</summary>
    public static LoopExhaustionSignalV1? LoopSignal(string id, int count, int limit,
        string window, string attempt, IReadOnlyList<string> candidates)
        => LoopExhaustionPolicy.Signal(id, count, limit, window, attempt, candidates);

    public static OrchestratorDecisionVerdict? ReviewText(string output)
        => LegacyReviewDecisionPolicy.Parse(output) is { } choice
            ? new OrchestratorDecisionVerdict(choice.Action switch
            {
                "reissue" => OrchestratorDecisionAction.Reissue,
                "escalate" => OrchestratorDecisionAction.Escalate,
                _ => OrchestratorDecisionAction.AcceptAsDone,
            }, choice.Reason)
            : null;

    /// <summary>The transition an admitted active coding-completion choice maps to (AGT-3064).</summary>
    public static TransitionDecision? ActiveCodingTransition(DecisionChoiceV1 choice, string cardKey, string attemptId)
        => ActiveDecisionPolicy.CodingTransition(choice, cardKey, attemptId);
    // Every backend call into a pure decision policy crosses this boundary.
    public static bool BatchPlanDecisionPolicyAdmissible(BatchPlanFacts facts, BatchPlanDecision decision, out string error)
        => BatchPlanDecisionPolicy.Admissible(facts, decision, out error);

    public static BatchPlanDecision BatchPlanDecisionPolicyAdvise(BatchPlanFacts facts, BatchPlanDecision deterministic, BatchAdvisorReply reply)
        => BatchPlanDecisionPolicy.Advise(facts, deterministic, reply);

    public static string BatchPlanDecisionPolicyAdvisorInput(BatchPlanInput snapshot, BatchPlanDecision deterministic)
        => BatchPlanDecisionPolicy.AdvisorInput(snapshot, deterministic);

    public static string BatchPlanDecisionPolicySignature(BatchPlanDecision decision)
        => BatchPlanDecisionPolicy.Signature(decision);

    public static CardRunLedgerResult CardRunLedgerPolicyBuild(IReadOnlyList<RunLedgerRowV1> rows, IReadOnlyList<RunLedgerRoundInputV1> rounds, IReadOnlyList<string> verifiedTrees, Func<RunLedgerRowV1, DecisionTokenUsageV1, DecisionPriceV1> price)
        => CardRunLedgerPolicy.Build(rows, rounds, verifiedTrees, price);

    public static DecisionUsageTotals CardRunLedgerPolicyDeduplicate(IReadOnlyList<DecisionUsageFrameV1> frames)
        => CardRunLedgerPolicy.Deduplicate(frames);

    public static CouncilReviewReaction CouncilDecisionPolicyDerive(string reviewFileName, string gradeToken, IReadOnlyList<string> findings, int priorReissues, int maxReissues, string jobId, int? targetRunAttempt = null, string? executionError = null, DateTime now = default)
        => CouncilDecisionPolicy.Derive(reviewFileName, gradeToken, findings, priorReissues, maxReissues, jobId, targetRunAttempt, executionError, now);

    public static CouncilReviewReaction CouncilDecisionPolicyEscalateBecause(CouncilReviewReaction reaction, string reason)
        => CouncilDecisionPolicy.EscalateBecause(reaction, reason);

    public static string? DecisionCostCapPolicyCallEnvelopeReason(int input, int output)
        => DecisionCostCapPolicy.CallEnvelopeReason(input, output);

    public static string? DecisionCostCapPolicyCardReason(DecisionSpendSnapshot card, decimal estimatedUsd = 0)
        => DecisionCostCapPolicy.CardReason(card, estimatedUsd);

    public static bool DecisionCostCapPolicyChargesCard(GroundsScopeV1 scope)
        => DecisionCostCapPolicy.ChargesCard(scope);

    public static (int Input, int Output) DecisionCostCapPolicyEnvelope(int requestedInput, int requestedOutput)
        => DecisionCostCapPolicy.Envelope(requestedInput, requestedOutput);

    public static string DecisionCostCapPolicyHostDayKey(GroundsScopeV1 scope, DateTime at)
        => DecisionCostCapPolicy.HostDayKey(scope, at);

    public static string? DecisionCostCapPolicyHostDayReason(DecisionSpendSnapshot scheduled, DecisionSpendSnapshot events, bool scheduledTrigger, int input, int output, decimal estimatedUsd = 0)
        => DecisionCostCapPolicy.HostDayReason(scheduled, events, scheduledTrigger, input, output, estimatedUsd);

    public static bool DecisionCostCapPolicyIsScheduled(GroundsTriggerV1 trigger)
        => DecisionCostCapPolicy.IsScheduled(trigger);

    public static string? DecisionCostCapPolicyMeasuredOverrunReason(DecisionTokenUsageV1 tokens, int input, int output)
        => DecisionCostCapPolicy.MeasuredOverrunReason(tokens, input, output);

    public static IReadOnlyList<GroundsAlternativeV1> DecisionGroundsPolicyCodingCompletionAlternatives(TransitionDecision deterministic, bool hasSettledEnvelope, string? lastVerifiedTreeSha = null, string? resultSha = null, string? resultRef = null)
        => DecisionGroundsPolicy.CodingCompletionAlternatives(deterministic, hasSettledEnvelope, lastVerifiedTreeSha, resultSha, resultRef);

    public static DecisionChoiceV1 DecisionGroundsPolicyCodingCompletionChoice(TransitionDecision deterministic)
        => DecisionGroundsPolicy.CodingCompletionChoice(deterministic);

    public static DecisionGroundsV1 DecisionGroundsPolicyFreeze(DecisionGroundsInputV1 input)
        => DecisionGroundsPolicy.Freeze(input);

    public static bool DecisionGroundsPolicyIsIntact(DecisionGroundsV1 grounds)
        => DecisionGroundsPolicy.IsIntact(grounds);

    public static string DecisionReceiptPolicyEvidenceRef(string receiptId)
        => DecisionReceiptPolicy.EvidenceRef(receiptId);

    public static DecisionModelResponse DecisionReceiptPolicyParse(string? text, DecisionGroundsV1 grounds)
        => DecisionReceiptPolicy.Parse(text, grounds);

    public static string DecisionReceiptPolicyReceiptId(string occurrenceId, string groundsDigest)
        => DecisionReceiptPolicy.ReceiptId(occurrenceId, groundsDigest);

    public static IReadOnlyList<GroundsAlternativeV1> DecisionRulePolicyApply(IReadOnlyList<DecisionRuleV1> rules, string trigger, string profile, IReadOnlyList<GroundsFactV1> facts, IReadOnlyList<GroundsAlternativeV1> alternatives, DateTime observedAt)
        => DecisionRulePolicy.Apply(rules, trigger, profile, facts, alternatives, observedAt);

    public static DecisionRuleReplaySignals DecisionRulePolicyReplay(IReadOnlyList<DecisionRuleV1> rules, OrchestratorDecisionReceiptV1 receipt)
        => DecisionRulePolicy.Replay(rules, receipt);

    public static IReadOnlyList<GroundsFactV1> DecisionRulePolicySignals(IReadOnlyList<DecisionRuleV1> rules, string trigger, IReadOnlyList<GroundsFactV1> facts, string policyVersion, DateTime observedAt)
        => DecisionRulePolicy.Signals(rules, trigger, facts, policyVersion, observedAt);

    public static DecisionRuleValidation DecisionRulePolicyValidate(IReadOnlyList<DecisionRuleV1> rules, bool projectOverlay, DecisionRuleModelCatalogue models)
        => DecisionRulePolicy.Validate(rules, projectOverlay, models);

    public static string? DecisionRulePolicyCardAlternativeRefusal(IReadOnlyList<DecisionRuleV1> rules)
        => DecisionRulePolicy.CardAlternativeRefusal(rules);

    public static string? DecisionRulePolicyModelRefusal(string model, DecisionRuleModelCatalogue models)
        => DecisionRulePolicy.ModelRefusal(model, models);

    public static string? GateEnvironmentRetryPolicyOperatorReplayRefusal(GateEnvironmentRetryFacts facts)
        => GateEnvironmentRetryPolicy.OperatorReplayRefusal(facts);

    public static GateReplayRefusalKind GateEnvironmentRetryPolicyRefusalKind(string code)
        => GateEnvironmentRetryPolicy.RefusalKind(code);

    public static bool GateEnvironmentRetryPolicyShouldReplayOomKill(string? terminationSignal, bool alreadyReplayed)
        => GateEnvironmentRetryPolicy.ShouldReplayOomKill(terminationSignal, alreadyReplayed);

    public static string GateEnvironmentRetryPolicyParkedReason(int attempts, string integrationBranch, string? gateReason)
        => GateEnvironmentRetryPolicy.ParkedReason(attempts, integrationBranch, gateReason);

    public static bool LocalLoopDecisionPolicyRepeatedNoProgress(int priorReissues, bool sawRecovery, int toolCalls, int fileChanges, int substantiveCharacters)
        => LocalLoopDecisionPolicy.RepeatedNoProgress(priorReissues, sawRecovery, toolCalls, fileChanges, substantiveCharacters);

    public static ReissueLoopBreaker.Decision ReissueLoopBreakerEvaluate(int priorReissues, int maxReissues, bool emptyFollowupDiff, bool stateAcceptable)
        => ReissueLoopBreaker.Evaluate(priorReissues, maxReissues, emptyFollowupDiff, stateAcceptable);

    public static RepeatedAspectBlockDiagnosis? RepeatedAspectDecisionPolicyDiagnose(IReadOnlyList<AgentStudio.TaskServer.Contracts.ReviewFollowUpFinding> verdicts, IEnumerable<RepeatedAspectRoundFact> records, string jobId, int attemptEpoch, int maximumRounds)
        => RepeatedAspectDecisionPolicy.Diagnose(verdicts, records, jobId, attemptEpoch, maximumRounds);

    public static string RepeatedAspectDecisionPolicyFingerprint(string value)
        => RepeatedAspectDecisionPolicy.Fingerprint(value);

    public static string? ReviewFollowUpPolicyExtractFindingSection(string? reportBody)
        => ReviewFollowUpPolicy.ExtractFindingSection(reportBody);

    public static bool ReviewCheckoutFailedOnHost(string? classification, string? failedHost, string claimingHost)
        => ReviewCheckoutRetryPolicy.FailedOnHost(classification, failedHost, claimingHost);

    public static bool ReviewCheckoutRetryExcludesHost(DateTime? lastFailureOnHostAt, DateTime? checkoutReadProbeIssuedAt)
        => ReviewCheckoutRetryPolicy.ExcludesHost(lastFailureOnHostAt, checkoutReadProbeIssuedAt);

    public static ReviewDiagnosisGrade CaptureInvalidReviewDiagnosis(string attemptId,
        Contract.ReviewReportRequest report, Contract.ReviewPlanDto? plan)
        => ReviewDiagnosisRepeatPolicy.Capture(attemptId, report, plan);

    public static ReviewDiagnosisRepeatDecision? RepeatedReviewDiagnosis(
        ReviewDiagnosisGrade current, IEnumerable<ReviewDiagnosisGrade> previous)
        => ReviewDiagnosisRepeatPolicy.Decide(current, previous);

    public static ReviewInfrastructureRepeatDiagnosis? ReviewInfrastructureRepeatPolicyDiagnose(IReadOnlyList<ReviewInfrastructureAttemptFact> chainOldestFirst, string? plannedIntegrationRef)
        => ReviewInfrastructureRepeatPolicy.Diagnose(chainOldestFirst, plannedIntegrationRef);

    public static AgentStudio.TaskServer.Contracts.ReviewFollowUpDecision ReviewRoundBudgetPolicyApplyFollowUp(AgentStudio.TaskServer.Contracts.ReviewFollowUpDecision followUp, ReviewRoundBudgetDecision decision)
        => ReviewRoundBudgetPolicy.ApplyFollowUp(followUp, decision);

    public static AgentStudio.TaskServer.Contracts.ReviewReportRequest ReviewRoundBudgetPolicyApplyRemoteReport(AgentStudio.TaskServer.Contracts.ReviewReportRequest request, ReviewRoundBudgetDecision decision)
        => ReviewRoundBudgetPolicy.ApplyRemoteReport(request, decision);

    public static IReadOnlyList<string> ReviewRoundBudgetPolicyCountedBlockingAspects(IEnumerable<AgentStudio.TaskServer.Contracts.ReviewFollowUpFinding> findings)
        => ReviewRoundBudgetPolicy.CountedBlockingAspects(findings);

    public static IReadOnlyList<string> ReviewRoundBudgetPolicyCountedBlockingAspects(IEnumerable<AgentStudio.TaskServer.Contracts.ReviewVerdictDto> verdicts)
        => ReviewRoundBudgetPolicy.CountedBlockingAspects(verdicts);

    public static bool ReviewRoundBudgetPolicyIsDeliveredOutcome(string? outcome)
        => ReviewRoundBudgetPolicy.IsDeliveredOutcome(outcome);

    public static int RoundCounterPolicyCount(IEnumerable<RoundDecisionFact> journal, IEnumerable<RoundTimelineFact> timeline, string jobId)
        => RoundCounterPolicy.Count(journal, timeline, jobId);

    public static string RunTimeoutSalvageContinuationPolicyComposeEscalationReason(string? reportedReason, RunSalvageReference? salvage, int automaticContinuationRoundsUsed)
        => RunTimeoutSalvageContinuationPolicy.ComposeEscalationReason(reportedReason, salvage, automaticContinuationRoundsUsed);

    public static bool RunTimeoutSalvageContinuationPolicyIsNonTerminalOutcome(string? outcome)
        => RunTimeoutSalvageContinuationPolicy.IsNonTerminalOutcome(outcome);

    public static TransitionFacts StageDecisionPolicyFacts(string taskId, int reissues, StagePayload payload)
        => StageDecisionPolicy.Facts(taskId, reissues, payload);

    public static OrchestrationAction StageDecisionPolicyToStageAction(TransitionAction action)
        => StageDecisionPolicy.ToStageAction(action);

    public static string TransitionDecisionPolicyCompletionLane(string outcome, bool providerRejected)
        => TransitionDecisionPolicy.CompletionLane(outcome, providerRejected);

    public static string TransitionDecisionPolicyConceptCompletionOutcome(string outcome, bool concept, bool delivered)
        => TransitionDecisionPolicy.ConceptCompletionOutcome(outcome, concept, delivered);

    public static bool TransitionDecisionPolicyCreateReview(string outcome, bool verifiedDelivery, bool reportOnly)
        => TransitionDecisionPolicy.CreateReview(outcome, verifiedDelivery, reportOnly);

    public static bool TransitionDecisionPolicyIsDeferredAcceptance(bool deferred, string outcome)
        => TransitionDecisionPolicy.IsDeferredAcceptance(deferred, outcome);

    public static bool TransitionDecisionPolicyOpensFindingRound(string outcome, ReviewFollowUpAction action)
        => TransitionDecisionPolicy.OpensFindingRound(outcome, action);

    public static bool TransitionDecisionPolicyRetryInfrastructure(bool budgetAvailable, bool aspectRetryExhausted, bool interventionActive, bool probeFailed, bool diagnosisSupported, string? failureClassification = null)
        => TransitionDecisionPolicy.RetryInfrastructure(budgetAvailable, aspectRetryExhausted, interventionActive, probeFailed, diagnosisSupported, failureClassification);

    public static string? TransitionDecisionPolicyTargetLane(TransitionAction? action, string? sourcePayloadTarget, OrchestrationAction stageAction)
        => TransitionDecisionPolicy.TargetLane(action, sourcePayloadTarget, stageAction);

    // AGT-5478: when a host is paused after failed environment preparations.
    internal static IReadOnlyList<int> FailuresThatPauseHost(
        IReadOnlyList<HostPreparationResult> results, HostPreparationPauseSettings settings, DateTime now)
        => HostPreparationPausePolicy.FailuresThatPause(results, settings, now);
    internal static TimeSpan NextHostPause(TimeSpan previous, HostPreparationPauseSettings settings)
        => HostPreparationPausePolicy.NextPause(previous, settings);
    internal static HostPreparationAdmission AdmitPausedHost(DateTime? pauseEndsAt, bool cardIsPreparing, DateTime now)
        => HostPreparationPausePolicy.Admit(pauseEndsAt, cardIsPreparing, now);
    internal static int AttemptsWithoutHostPause(int recorded, int causedByHost)
        => HostPreparationPausePolicy.RemainingAttempts(recorded, causedByHost);
}
