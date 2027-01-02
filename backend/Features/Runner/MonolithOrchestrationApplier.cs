using AgentStudio.DecisionRecords;
using System.Text.Json;
using System.Collections.Concurrent;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Tasks;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Shared;

namespace AgentStudio.Runner;

/// <summary>Applies an engine decision through the existing keyed lane writer.</summary>
public sealed class MonolithOrchestrationApplier(
    TaskScannerService scanner,
    TaskTransitionService transitions,
    TaskMutationService mutations,
    TimelineLog timeline,
    AttemptAuthorityService authority,
    ReviewAttemptTaskLifecycleService reviewAttemptLifecycle,
    HumanReviewEscalation escalation,
    RemoteDeliveryIntegrationCoordinator integration,
    BatchGatePilotService batches,
    EngineBatchAdmission batchAdmission,
    AgentStudio.Projects.ProjectSettingsService settings,
    IOperatorSweepActions sweepActions,
    ActiveChoiceAdmissionAdapter activeDecisionAuthority,
    IAiOperatorDecisionQueue aiOperator,
    TimeProvider time,
    IConfiguration configuration,
    IServiceProvider services,
    OrchestratorLog operatorLog) : IMonolithOrchestrationApplier, IOrchestrationSupersessionAudit
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, object> FollowUpGates =
        new(StringComparer.OrdinalIgnoreCase);

    public void RecordSuperseded(MonolithOrchestrationOccurrence occurrence, string? observedState)
    {
        var watchPath = scanner.GetWatchPaths().FirstOrDefault(item =>
            item.Name == occurrence.Run.ProjectId)?.Path;
        var task = watchPath is null ? null
            : scanner.FindPublishedJob(occurrence.Run.TaskId, watchPath);
        if (task is null) return;
        EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
        timeline.Append(task.FolderPath, new TimelineEvent
        {
            Ts = time.GetUtcNow().UtcDateTime,
            Kind = TimelineEventKinds.OrchestrationDecisionSuperseded,
            Actor = TimelineActors.System,
            RunId = occurrence.Run.RunId,
            Summary = $"Engine decision {occurrence.Run.RunId} was superseded in {observedState ?? "missing"}.",
            Details = new Dictionary<string, string>
            {
                ["orchestrationRunId"] = occurrence.Run.RunId,
                ["expectedSourceState"] = occurrence.ExpectedSourceState,
                ["observedState"] = observedState ?? "missing",
                ["reason"] = occurrence.CancellationReason ?? "superseded",
            },
        });
        scanner.PublishCoreFromKnownFolder(task.FolderPath);
    }

    public Task ApplyAsync(MonolithOrchestrationOccurrence occurrence,
        CompleteOrchestrationStageRequest completion, CancellationToken ct)
    {
        if (occurrence.Run.CurrentStage == OrchestrationStage.BatchPlan)
        {
            ApplyBatchPlan(occurrence, completion);
            return Task.CompletedTask;
        }
        return ApplyTransitionAsync(occurrence, completion, ct);
    }

    /// <summary>
    /// A batch plan is project-scoped intent. The batch tick re-checks the
    /// authority floors against its current facts before it acts.
    /// </summary>
    private void ApplyBatchPlan(MonolithOrchestrationOccurrence occurrence,
        CompleteOrchestrationStageRequest completion)
    {
        using var output = JsonDocument.Parse(completion.OutputJson);
        if (!output.RootElement.TryGetProperty("batchPlan", out var plan)
            || plan.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The engine batch plan is missing its decision.");
        var decision = plan.Deserialize<AgentStudio.TaskServer.Contracts.BatchGate.BatchPlanDecision>(Json)
            ?? throw new InvalidDataException("The engine batch plan is empty.");
        // An older engine names no considered cards; the occurrence carries the snapshot it planned on.
        var payload = JsonSerializer.Deserialize<BatchPlanOccurrencePayload>(occurrence.Run.PayloadJson, Json);
        if (decision.Considered is null && payload is { Facts.Snapshot.Waiting: { } waiting })
            decision = decision with { Considered = waiting.Select(card => card.TaskKey).ToArray() };
        batches.AcceptEngineBatchPlan(occurrence.Run.RunId, occurrence.Run.TaskId, decision);
        services.GetService<BatchGateAdvisorService>()?.RecordDecision(payload?.Advisor?.DecisionId, decision,
            "orchestrator-engine");
    }

    private async Task ApplyTransitionAsync(MonolithOrchestrationOccurrence occurrence,
        CompleteOrchestrationStageRequest completion, CancellationToken ct)
    {
        if (occurrence.Run.CurrentStage == OrchestrationStage.OperatorDecision)
        {
            await ApplyOperatorDecisionAsync(occurrence, completion, ct);
            return;
        }
        if (occurrence.Run.CurrentStage == OrchestrationStage.ReviewInputDecision)
        {
            await ApplyReviewInputDecisionAsync(occurrence, completion, ct);
            return;
        }
        var task = scanner.ScanAllJobs().FirstOrDefault(candidate =>
            candidate.ProjectName == occurrence.Run.ProjectId
            && (candidate.Id == occurrence.Run.TaskId || candidate.TaskKey == occurrence.Run.TaskId))
            ?? scanner.ScanAllJobsWithArchive().FirstOrDefault(candidate =>
                candidate.ProjectName == occurrence.Run.ProjectId
                && (candidate.Id == occurrence.Run.TaskId || candidate.TaskKey == occurrence.Run.TaskId));
        if (task is null) throw new OrchestrationSourceStateMismatchException(null);
        // An older occurrence can already name Backlog as its source lane.
        // Re-check the actual lane before applying any coding decision effects.
        if (occurrence.Profile == "CodingCompletion"
            && MonolithTransitionAdapter.AbandonsCodingCompletion(task.State))
        {
            authority.AbandonSettledCodingCompletion(occurrence.AuthorityAttemptId);
            throw new OrchestrationSourceStateMismatchException(task.State, "coding-completion-abandoned");
        }
        var deliverySettlement = RemoteDeliverySettlementStore.Read(task.FolderPath);
        if (!RemoteDeliverySettlementStore.MatchesAttempt(deliverySettlement, occurrence.AuthorityAttemptId))
            deliverySettlement = null;
        if (occurrence.Run.CurrentStage == OrchestrationStage.OperatorSweep)
        {
            await ApplySweepAsync(task, occurrence, completion, ct);
            return;
        }
        using var output = JsonDocument.Parse(completion.OutputJson);
        var root = output.RootElement;
        TransitionDecision? decision = null;
        if (root.TryGetProperty("transition", out var transition)
            && transition.ValueKind == JsonValueKind.Object)
            decision = transition.Deserialize<TransitionDecision>(Json);
        var target = MonolithTransitionAdapter.TransitionDecisionPolicyTargetLane(decision?.Action,
            TargetFromPayload(occurrence.Run.PayloadJson), completion.Action);
        if (target is not null)
            target = RemoteDeliveryParkReason.ReviewLane(deliverySettlement?.IntegrationOutcome, target);
        var key = $"engine-decision:{occurrence.Run.RunId}:{completion.IdempotencyKey}";
        var priorEngineMove = target is not null && task.State == target
            && timeline.ReadAll(task.FolderPath).Any(entry => entry.Kind == TimelineEventKinds.LaneChanged
                && entry.Details?.GetValueOrDefault("idempotencyKey") == key);
        // A retry after this review's integration started an agent round finds
        // the card in Ready. That handoff is the decision's effect.
        if (decision?.Action is TransitionAction.AcceptAndIntegrate or TransitionAction.DegradeWithFollowUp
            && HandedToAgentRound(task, occurrence, firstPass: null))
        {
            SettleAgentRoundHandoff(task, occurrence, deliverySettlement);
            return;
        }
        if (decision?.Action == TransitionAction.IntegrationConflictRound)
        {
            var review = authority.GetReview(occurrence.AuthorityAttemptId)
                ?? throw new InvalidDataException("The review that reported the conflict was not found.");
            var entry = RemoteReviewSettlementJournal.Read(task.FolderPath, review.AttemptId).Entry
                ?? throw new InvalidDataException("The review conflict settlement was not found.");
            await services.GetRequiredService<ReviewTargetMergeConflictHandoff>()
                .ApplyAsync(task, review, entry, () => true, ct);
            task = scanner.FindJob(task.Id, task.WatchPath) ?? task;
            if (!ReviewTargetMergeConflictHandoff.WasHandled(timeline.ReadAll(task.FolderPath), review.AttemptId))
            {
                if (task.State != occurrence.ExpectedSourceState)
                    throw new OrchestrationSourceStateMismatchException(task.State);
                throw new OrchestrationApplicationRefusedException("The review conflict handoff lost its delivery generation.");
            }
            EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
            scanner.PublishCoreFromKnownFolder(task.FolderPath);
            return;
        }
        if (task.State != occurrence.ExpectedSourceState && !priorEngineMove)
            throw new OrchestrationSourceStateMismatchException(task.State);
        DecisionChoiceV1? activeChoice = null;
        if (root.TryGetProperty("activeChoice", out _))
        {
            try
            {
                activeChoice = activeDecisionAuthority.Validate(occurrence, task, completion.Action, root);
            }
            catch (Exception exception) when (exception is InvalidOperationException
                or InvalidDataException or JsonException or KeyNotFoundException)
            {
                activeChoice = new DecisionChoiceV1(DecisionActionKinds.Ask, "operator:ai",
                    "rejected:" + exception.Message);
                aiOperator.Enqueue(task, occurrence.Run.RunId, activeChoice);
                scanner.InvalidateCache();
                scanner.PublishCoreFromKnownFolder(task.FolderPath);
                return;
            }
        }
        else if (occurrence.Profile == "CodingCompletion"
            && completion.EngineId != "engine_rollback"
            && activeDecisionAuthority.HasActiveGrounds(occurrence.Run.RunId))
        {
            aiOperator.Enqueue(task, occurrence.Run.RunId,
                new DecisionChoiceV1(DecisionActionKinds.Ask, "operator:ai",
                    "rejected:active-decision-receipt-required"));
            scanner.InvalidateCache();
            scanner.PublishCoreFromKnownFolder(task.FolderPath);
            return;
        }
        if (decision is null && occurrence.Run.CurrentStage == OrchestrationStage.GateDispatch)
            throw new InvalidDataException("The engine gate decision is missing its transition.");
        if (decision is null && HasPayloadProperty(occurrence.Run.PayloadJson, "reviewOutcome"))
            throw new InvalidDataException("The engine review decision is missing its transition.");
        if (activeChoice is { Action: DecisionActionKinds.Ask or DecisionActionKinds.Defer })
        {
            aiOperator.Enqueue(task, occurrence.Run.RunId, activeChoice);
            scanner.InvalidateCache();
            scanner.PublishCoreFromKnownFolder(task.FolderPath);
            return;
        }
        if (activeChoice is { Action: DecisionActionKinds.Checkpoint })
        {
            var verified = activeDecisionAuthority.VerifiedTree(occurrence.Run.RunId);
            var directory = Path.Combine(task.FolderPath, "results");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "checkpoint.md");
            if (!File.Exists(path))
                File.WriteAllText(path, $"# Verified-tree checkpoint\n\nLast verified tree: `{verified}`\n"
                    + $"Decision occurrence: `{occurrence.Run.RunId}`\n");
            scanner.InvalidateCache();
            scanner.PublishCoreFromKnownFolder(task.FolderPath);
            return;
        }
        if (decision?.Action == TransitionAction.ReviewInfrastructureRetry)
        {
            if (!authority.HasScheduledReviewInfrastructureRetry(occurrence.AuthorityAttemptId))
            {
                var scheduled = authority.ScheduleReviewInfrastructureRetry(
                    occurrence.AuthorityAttemptId, decision.Reason);
                if (!scheduled.Accepted)
                    throw new InvalidOperationException($"Review retry could not be scheduled: {scheduled.Status}");
            }
        }
        if (target is null)
        {
            // DeferToBatch selects no lane, so its batch admission is the whole
            // effect. Until 17.10.2026 this branch returned before it, and every
            // engine decision left its card in Auto Review without an owner.
            if (decision?.Action == TransitionAction.DeferToBatch)
            {
                await batchAdmission.AdmitAsync(task, occurrence);
                // The per-task gate can move the card, and its wait marker with it.
                scanner.InvalidateCache();
                scanner.PublishCoreFromKnownFolder(task.FolderPath);
                task = scanner.FindJob(task.Id, task.WatchPath) ?? task;
            }
            EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
            scanner.InvalidateCache();
            scanner.PublishCoreFromKnownFolder(task.FolderPath);
            return;
        }
        if (decision?.Action == TransitionAction.DegradeWithFollowUp)
            EnsureLinkedFollowUp(task, occurrence, decision);
        if (decision is not null && MonolithTransitionAdapter.RemoteDeliveryEngineAdmits(decision.Action))
        {
            var review = authority.GetReview(occurrence.AuthorityAttemptId)
                ?? throw new InvalidOperationException("The reviewed attempt was not found.");
            if (authority.GetTaskProjection(review.TaskKey).CurrentReviewAttempt?.AttemptId != review.AttemptId)
                throw new OrchestrationApplicationRefusedException("A successor review generation owns this task.");
            var project = settings.Get(task.ProjectName);
            var subject = ReviewSubjectStore.Read(task.FolderPath);
            var request = new RemoteDeliveryIntegrationRequest(task.ProjectName, task.Id,
                task.FolderPath, task.WatchPath,
                TaskIntegrationBranch.Resolve(task, project.IntegrationBranch),
                project.IntegrationStrategy, PipelineTypes.Resolve(task),
                subject?.CompletedAtUtc ?? new DateTimeOffset(review.TerminalAt ?? occurrence.Run.CreatedAt),
                review.AttemptId, review.Subject.ExpectedResultSha);
            var recorded = RemoteDeliverySettlementStore.Read(task.FolderPath);
            var current = RemoteDeliverySettlementStore.MatchesAttempt(recorded, review.AttemptId) ? recorded : null;
            var journal = RemoteReviewSettlementPolicy.ReadAcceptedEntry(task.FolderPath, review);
            var measurement = journal is null ? null : MonolithTransitionAdapter.RemoteDeliveryIntegration(
                V1ReviewPlaneEndpoints.HasSettledResultEnvelope(authority.GetRun(review.SourceRunAttemptId)),
                review.Outcome?.ToString(), review.Subject.Plan, journal.Report.Verdicts);
            var prepared = current
                ?? RemoteReviewSettlementPolicy.AcceptedDelivery(journal, review)
                ?? new RemoteDeliverySettlementRecord
                {
                    TaskKey = review.TaskKey,
                    ReviewAttemptId = review.AttemptId,
                    JournalRequired = true,
                    Outcome = review.Outcome?.ToString() ?? "Pass",
                    BuildTestGate = measurement?.BuildTestGate.ToString() ?? "Passed",
                    GateReason = decision.Reason,
                    IntegrationBranch = request.IntegrationBranch,
                    IntegrationStrategy = request.IntegrationStrategy,
                    PipelineType = request.PipelineType,
                    DeliveredAtUtc = request.DeliveredAtUtc,
                    Stage = RemoteDeliverySettlementStage.IntegrationPending,
                    RecordedAtUtc = DateTimeOffset.UtcNow,
                };
            // A prepared journal entry is not the revisioned sidecar used by integration.
            deliverySettlement = current is { ShouldIntegrate: true } ? current
                : RemoteDeliverySettlementStore.TryWrite(task.FolderPath, recorded, prepared with { ShouldIntegrate = true });
            var settlement = deliverySettlement;
            if (!RemoteDeliverySettlementStore.MatchesAttempt(settlement, review.AttemptId))
                throw new OrchestrationApplicationRefusedException("The delivery settlement changed during engine application.");
            // AGT-3883: develop already carries this delivery, for example as a
            // net-change publication after develop moved on. Integrating it
            // again would publish a second, empty net change.
            if (settlement?.Stage < RemoteDeliverySettlementStage.IntegrationSettled
                && !integration.HoldsDelivery(request.Project, request.JobId)
                && services.GetService<TaskIntegrationStatusService>()?.BuildLookup([task])
                    .Values.FirstOrDefault()?.Status == IntegrationStatuses.Integrated)
            {
                deliverySettlement = RemoteDeliverySettlementStore.RecordIntegration(task.FolderPath,
                    settlement, nameof(MergeIntoIntegrationOutcome.AlreadyMerged), null);
                if (deliverySettlement is null)
                    throw new OrchestrationApplicationRefusedException("The delivery settlement changed during integration.");
            }
            else if (settlement?.Stage < RemoteDeliverySettlementStage.IntegrationSettled)
            {
                if (journal is not null && measurement is not null)
                    V1ReviewPlaneEndpoints.WriteReviewVerification(task, review, journal.Report,
                        measurement.BuildTestGate, journal.ReceivedAtUtc);
                // A retry the stranding watchdog reopened must not get the
                // failed result of the same delivery back from the replay cache.
                request = AutoReviewDeliveryResumeService.BuildIntegrationRequest(task, settlement, review,
                    settings, monolithOwned: false);
                var result = await WaitForIntegrationAsync(integration.EnqueueAsync(request,
                    discardReplayCompletedBefore: settlement.DiscardCompletedReplay ? settlement.RecordedAtUtc : null),
                    time, ct);
                // The integration can move the card, an agent round to Ready,
                // and its folder with it; read the card it left.
                scanner.InvalidateCache();
                task = scanner.FindJob(task.Id, task.WatchPath) ?? task;
                // AGT-5487: a person took the card out before the publication.
                // The settlement stays pending, so the next lane visit asks the
                // engine again and integrates without a new review.
                if (result.FailureCode == AcceptedIntegrationFailureCodes.CardLeftLane)
                    throw new OrchestrationSourceStateMismatchException(task.State);
                deliverySettlement = RemoteDeliverySettlementStore.RecordIntegration(task.FolderPath,
                    settlement, result.Outcome.ToString(), RemoteDeliveryParkReason.For(result));
                if (deliverySettlement is null)
                    throw new OrchestrationApplicationRefusedException("The delivery settlement changed during integration.");
                target = RemoteDeliveryParkReason.ReviewLane(deliverySettlement.IntegrationOutcome, target);
                var reviewInputs = services.GetRequiredService<ReviewInputDecisionGateway>();
                if (reviewInputs.EngineDecides
                    && result.AutomaticRecoveryBudgetUsed is { } used
                    && result.AutomaticRecoveryBudgetLimit is { } limit
                    && MonolithTransitionAdapter.LoopSignal(
                        "integration.attribution-agent-round", used, limit,
                        "per-delivery-chain", review.AttemptId,
                        ["retry", "prepare conflict resolution", "ask"]) is { } signal)
                {
                    var summary = JsonSerializer.Serialize(new
                    {
                        result.Outcome,
                        result.Error,
                        result.ConflictedFiles,
                        used,
                        limit,
                    });
                    var digest = "sha256:" + Convert.ToHexStringLower(
                        System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(summary)));
                    var pending = reviewInputs.Submit(new ReviewInputDecisionRequest(
                        "loop-exhaustion", task.ProjectName, task.Id, task.State,
                        $"integration-attribution:{review.AttemptId}", summary, digest, [],
                        review.AttemptId, occurrence.AuthorityFence, occurrence.AuthorityEpoch,
                        signal));
                    EngineDecisionWaitMarker.Write(task.FolderPath, pending.RunId);
                }
                if (HandedToAgentRound(task, occurrence, result))
                {
                    SettleAgentRoundHandoff(task, occurrence, deliverySettlement);
                    return;
                }
            }
        }
        if (EngineDecisionWaitMarker.Read(task.FolderPath) is { } waitingRunId
            && services.GetRequiredService<MonolithOrchestrationStore>()
                .GetOccurrence(waitingRunId)?.Run.CurrentStage
                == OrchestrationStage.ReviewInputDecision)
        {
            scanner.InvalidateCache();
            scanner.PublishCoreFromKnownFolder(task.FolderPath);
            return;
        }
        ReviewedRoundBase? reviewedBase = null;
        if (decision?.ContinuationBase is { } continuation
            && decision.Action is TransitionAction.FindingRound or TransitionAction.ConcernRound)
        {
            var baseRecord = ReviewFixRoundBase.Decide(
                continuation.AttemptId, continuation.ResultRef, continuation.ResultSha,
                DateTime.UtcNow);
            if (baseRecord is not null)
                reviewedBase = transitions.PrepareReviewedRoundBase(task, baseRecord);
        }
        var diagnosisRound = decision?.Action == TransitionAction.FindingRound
            && occurrence.Profile == "ReviewReport"
            && JsonSerializer.Deserialize<StagePayload>(occurrence.Run.PayloadJson, Json)
                ?.DiagnosisRepeat is { TaskState: TaskStates.Ready };
        if (diagnosisRound && task.State == occurrence.ExpectedSourceState)
            RemoteReviewContinuationProjection.WriteRoundPrompt(task.FolderPath, occurrence.AuthorityAttemptId,
                decision!.Reason, isPlanMerge: false);
        var structuredFindingRound = decision?.Action == TransitionAction.FindingRound
            && decision.Findings.Any(finding => ReviewFindingIdentity.IsId(finding.FindingId));
        if (structuredFindingRound && task.State == occurrence.ExpectedSourceState)
        {
            var entry = RemoteReviewSettlementJournal.Read(task.FolderPath, occurrence.AuthorityAttemptId).Entry
                ?? throw new IOException("The settled review for the finding round could not be read.");
            var followUp = ReviewFindingRoundPrompt.Build(decision!.Findings, entry.AttemptId,
                decision.ContinuationBase is not null);
            RemoteReviewContinuationProjection.PrepareFindingRound(task, entry.AttemptId, followUp,
                decision.Findings.Select(item => item.Aspect).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                entry.Report, settings.Get(task.ProjectName).MaxReviewConcernRounds,
                services.GetRequiredService<ILogger<MonolithOrchestrationApplier>>());
        }
        if (task.State == occurrence.ExpectedSourceState)
        {
            var isSalvage = activeChoice is { Action: DecisionActionKinds.Adapt,
                Target: "salvage-handoff" };
            AgentStudio.Runner.ContinuationBaseRecord? salvageBase = null;
            if (isSalvage)
            {
                using var payload = JsonDocument.Parse(occurrence.Run.PayloadJson);
                salvageBase = new ContinuationBaseRecord(
                    payload.RootElement.GetProperty("resultRef").GetString()!,
                    payload.RootElement.GetProperty("resultSha").GetString()!,
                    "model-selected-salvage-handoff", occurrence.AuthorityAttemptId,
                    time.GetUtcNow().UtcDateTime);
            }
            // The gate payload already carries the typed park reason. Preserve
            // it when the engine applies the escalation, even if the batch
            // member receipt was cleared before this decision arrived.
            var gateReason = target == TaskStates.Escalated ? GateReason(occurrence.Run.PayloadJson) : "";
            var batchParkCategory = target == TaskStates.Escalated
                ? new[] { HumanReviewEscalationCategories.GateInfrastructure, ProjectDefinitionIssueText.Incompatibility }
                    .FirstOrDefault(category => gateReason.StartsWith(
                        HumanReviewEscalation.FormatReason(category, ""), StringComparison.Ordinal))
                : null;
            if (reviewedBase is not null && !reviewedBase.TrySave(task.FolderPath))
                throw new IOException("The reviewed continuation base could not be saved.");
            var move = await transitions.MoveAsync(task.Id, target, task.WatchPath, ct,
                cause: "engine-decision",
                reason: deliverySettlement?.IntegrationOutcome == nameof(MergeIntoIntegrationOutcome.RuntimeCatalogTimedOut)
                    ? deliverySettlement.IntegrationDetail
                    : batchParkCategory is not null ? gateReason
                    : decision?.Reason ?? "Engine stage completed.",
                authorityWrite: new AttemptWriteReference(occurrence.AuthorityAttemptId,
                    occurrence.AuthorityFence, occurrence.AuthorityEpoch, key),
                suppressProductExecution: true,
                expectedSourceState: occurrence.ExpectedSourceState,
                transitionCause: target == TaskStates.Escalated ? LaneChangeCauses.Escalated
                    : decision?.Action is TransitionAction.FindingRound or TransitionAction.ConcernRound
                        ? LaneChangeCauses.QualityLoop : LaneChangeCauses.Delivered,
                transitionDetail: batchParkCategory ?? decision?.Action.ToString() ?? completion.Action.ToString(),
                engineDecisionRequeue: activeChoice is { Action: DecisionActionKinds.Retry,
                    Target: "card:ready" } or { Action: DecisionActionKinds.Adapt,
                    Target: "salvage-handoff" },
                engineContinuationBase: salvageBase,
                operatorDecisionPark: occurrence.Profile == "ReviewReport"
                    && decision?.Action == TransitionAction.HumanReview
                    && HasPayloadProperty(occurrence.Run.PayloadJson, "reviewOutcome"));
            if (move.Status != MoveJobStatus.Success)
            {
                if (reviewedBase is not null && !reviewedBase.Restore(task.FolderPath))
                    throw new IOException($"Engine lane move failed and the previous base could not be restored: {move.Message}");
                var reason = $"Engine lane move failed: {move.Status} {move.Message}";
                if (move.Status == MoveJobStatus.IntegrationFailed)
                    throw new OrchestrationApplicationRefusedException(reason);
                throw new InvalidOperationException(reason);
            }
            scanner.InvalidateCache();
            scanner.PublishCoreFromKnownFolder(task.FolderPath);
            task = scanner.FindJob(task.Id, task.WatchPath) ?? task with
            { FolderPath = move.NewFolderPath ?? task.FolderPath, State = target };
        }
        else if (task.State != target)
            throw new OrchestrationSourceStateMismatchException(task.State);

        reviewedBase?.RecordIfKept(timeline, task.FolderPath, ReviewFixRoundBase.SourceReviewPlane);
        if (deliverySettlement is not null && task.State != TaskStates.AutoReview)
            RemoteDeliverySettlementStore.Advance(task.FolderPath,
                deliverySettlement, RemoteDeliverySettlementStage.LaneSettled);

        if (target == TaskStates.HumanReview
            && HasPayloadProperty(occurrence.Run.PayloadJson, "reviewOutcome"))
        {
            using var reviewPayload = JsonDocument.Parse(occurrence.Run.PayloadJson);
            var outcome = reviewPayload.RootElement.GetProperty("reviewOutcome").GetString()
                ?? throw new InvalidDataException("The review outcome is missing.");
            var reviewAttemptId = reviewPayload.RootElement.TryGetProperty("reviewAttemptId", out var reviewId)
                && reviewId.ValueKind == JsonValueKind.String
                ? reviewId.GetString() : occurrence.AuthorityAttemptId;
            escalation.RecordRemoteReviewParkVerdict(task.ProjectName, task.Id,
                task.FolderPath, outcome, decision?.Reason ?? string.Empty,
                reviewAttemptId: reviewAttemptId,
                requireJournal: !HasPayloadProperty(occurrence.Run.PayloadJson, "monolithGateResult"));
        }

        // AGT-3234: a batch member's gate decision that does not release it
        // leaves the batch route like the monolith's red per-task gate.
        if (occurrence.Profile == "GateResult" && decision is { Action: not TransitionAction.Continue }
            && BatchMemberReview(occurrence.Run.PayloadJson) is { } batchReview)
            batches.LeaveAfterEngineGateDecision(task, batchReview, decision.Reason,
                HasTrueProperty(occurrence.Run.PayloadJson, "infrastructureFailure"));

        if (target == TaskStates.AutoReview)
        {
            using var payload = JsonDocument.Parse(occurrence.Run.PayloadJson);
            if (payload.RootElement.TryGetProperty("reviewAttemptRequest", out var requestElement)
                && requestElement.ValueKind == JsonValueKind.Object)
            {
                var request = requestElement.Deserialize<CreateReviewAttemptRequest>(Json)
                    ?? throw new InvalidDataException("The coding review attempt is missing.");
                var review = reviewAttemptLifecycle.CreateReviewAttemptInAutoReview(task, request);
                if (!review.Accepted || review.ReviewAttempt is null)
                    throw new InvalidOperationException($"Engine review attempt could not be created: {review.Status} {review.Message}");
                if (!payload.RootElement.TryGetProperty("reviewSubject", out var subjectElement)
                    || subjectElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("The coding review subject is missing.");
                var subject = subjectElement.Deserialize<ReviewSubjectRecord>(Json)
                    ?? throw new InvalidDataException("The coding review subject is invalid.");
                ReviewSubjectStore.Write(task.FolderPath, subject);
            }
            // AGT-3797: a report delivery mints no ReviewAttempt, so CreateReview
            // starts its report review; without one the card had no owner.
            else if (decision?.Action is null or TransitionAction.CreateReview
                && services.GetService<EngineReportReviewService>() is { } reportReviews
                && reportReviews.Owns(task))
            {
                var started = reportReviews.Start(task, "engine-create-review");
                if (!started.Started && !reportReviews.IsRunning(task))
                    operatorLog.Append(task.WatchPath, new OrchestratorLogEntry
                    {
                        Kind = OrchestratorLogKinds.Alert,
                        Topic = "report-review-not-started",
                        JobId = task.Id,
                        Summary = $"The report review of \"{task.Title ?? task.Id}\" did not start: {started.Reason}",
                    });
            }
        }

        if (!diagnosisRound && !structuredFindingRound && decision?.Action is
            (TransitionAction.FindingRound or TransitionAction.ConcernRound or TransitionAction.ReturnToReady))
        {
            var marker = $"<!-- engine-decision:{occurrence.Run.RunId} -->";
            var promptPath = Path.Combine(task.FolderPath, "prompt.md");
            var current = File.Exists(promptPath) ? File.ReadAllText(promptPath) : string.Empty;
            if (!current.Contains(marker, StringComparison.Ordinal))
            {
                var findings = decision.Action == TransitionAction.ReturnToReady
                    ? GateReason(occurrence.Run.PayloadJson)
                    : string.Join("\n", decision.Findings.Select(finding =>
                        $"- {finding.Aspect}: {finding.Summary}"));
                using var reviewPayload = JsonDocument.Parse(occurrence.Run.PayloadJson);
                var planSkew = reviewPayload.RootElement.TryGetProperty("reviewOutcome", out var reportedOutcome)
                    && reportedOutcome.GetString()
                        == AgentStudio.TaskServer.Contracts.ReviewOutcomeKinds.DeliveryPredatesReviewPlan;
                var followUp = planSkew
                    ? $"{decision.Reason} Start from the full result ref "
                      + $"{decision.ContinuationBase?.ResultRef ?? "missing"}, merge the target branch into it, "
                      + "resolve any conflicts, and submit the merged delivery for review."
                    : $"{(decision.Action == TransitionAction.ReturnToReady ? "Fix the build and test gate failure:" : "Fix the reviewed findings on the reviewed delivery:")}\n{findings}";
                if (!mutations.AppendContinuationNote(task.Id,
                    $"{marker}\n{followUp}", task.WatchPath))
                    throw new IOException("The engine follow-up prompt could not be appended.");
            }
        }
        EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
        if (decision?.Action is TransitionAction.FindingRound or TransitionAction.ConcernRound
            && !timeline.ReadAll(task.FolderPath).Any(entry => entry.Details is not null
            && entry.Details.TryGetValue("authorityWriteKey", out var recorded)
            && recorded == key))
            timeline.Append(task.FolderPath, TimelineEventKinds.QualityLoopReopened,
                TimelineActors.System, $"Engine decision {decision?.Action.ToString() ?? completion.Action.ToString()} applied.",
                occurrence.AuthorityAttemptId,
                details: new Dictionary<string, string>
                {
                    ["orchestrationRunId"] = occurrence.Run.RunId,
                    ["authorityWriteKey"] = key,
                    ["reviewAttemptId"] = occurrence.AuthorityAttemptId,
                    ["cause"] = decision.Action == TransitionAction.ConcernRound
                        ? "multi-aspect-concern" : "multi-aspect-block",
                });
        scanner.InvalidateCache();
        scanner.PublishCoreFromKnownFolder(task.FolderPath);
    }

    internal static async Task<MergeIntoIntegrationResult> WaitForIntegrationAsync(
        Task<MergeIntoIntegrationResult> result, TimeProvider time, CancellationToken ct)
    {
        using var budget = new CancellationTokenSource(MonolithOrchestrationStore.IntegrationWaitBudget, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try { return await result.WaitAsync(wait.Token); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new OrchestrationIntegrationPendingException();
        }
    }

    private bool HandedToAgentRound(AgentStudio.Shared.TaskInfo task, MonolithOrchestrationOccurrence occurrence,
        AgentStudio.Git.MergeIntoIntegrationResult? firstPass)
        => authority.GetReview(occurrence.AuthorityAttemptId) is { } review
            && IntegrationAgentRoundHandoff.Find(timeline, task, occurrence.ExpectedSourceState, review.AttemptId,
                review.Subject.ExpectedResultSha, firstPass) is not null;

    /// <summary>
    /// The agent round owns the card now: the delivery left Auto Review, so the
    /// journal settles and the wait marker clears, as at a review-input handoff.
    /// </summary>
    private void SettleAgentRoundHandoff(AgentStudio.Shared.TaskInfo task,
        MonolithOrchestrationOccurrence occurrence, RemoteDeliverySettlementRecord? settlement)
    {
        if (settlement is not null)
            RemoteDeliverySettlementStore.Advance(task.FolderPath, settlement, RemoteDeliverySettlementStage.LaneSettled);
        EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
        scanner.InvalidateCache();
    }

    internal void EnsureLinkedFollowUp(AgentStudio.Shared.TaskInfo task,
        MonolithOrchestrationOccurrence occurrence, TransitionDecision decision)
    {
        lock (FollowUpGates.GetOrAdd($"{task.ProjectName}:{task.Id}", _ => new object()))
            EnsureLinkedFollowUpCore(task, occurrence, decision);
    }

    private void EnsureLinkedFollowUpCore(AgentStudio.Shared.TaskInfo task,
        MonolithOrchestrationOccurrence occurrence, TransitionDecision decision)
    {
        var marker = $"engine-follow-up:{occurrence.Run.RunId}";
        var sourceKey = task.Key ?? task.Id;
        var title = $"Follow-up: review findings in {sourceKey}";
        var candidates = scanner.ScanAllJobs().Where(candidate =>
            candidate.ProjectName == task.ProjectName
            && candidate.CreationSource?.StartsWith("engine-follow-up:", StringComparison.Ordinal) == true)
            .ToArray();
        // The exact run marker also recovers a creation interrupted before references were written.
        var existing = candidates.FirstOrDefault(candidate => candidate.CreationSource == marker)
            ?? candidates.FirstOrDefault(candidate =>
                candidate.State is not (TaskStates.Completed or TaskStates.Archive)
                && (candidate.References.FollowUpOf.Contains(sourceKey, StringComparer.OrdinalIgnoreCase)
                    || candidate.References.FollowUpOf.Contains(task.Id, StringComparer.OrdinalIgnoreCase)
                    || candidate.Title == title));
        if (existing is null)
        {
            var prompt = $"Fix the remaining review findings from {sourceKey}.\n\n"
                + string.Join("\n", decision.Findings.Select(item => $"- {item.Aspect}: {item.Summary}")
                    .Distinct(StringComparer.Ordinal))
                + $"\n\nSource card: {sourceKey}.";
            var createdId = mutations.CreateReviewFollowUp(new AgentStudio.Shared.CreateTaskRequest
            {
                Title = title,
                Agent = task.Agent,
                CliType = task.CliType,
                Model = task.Model,
                ThinkingLevel = task.ThinkingLevel,
                WatchPath = task.WatchPath,
                PromptMarkdown = prompt,
                TargetState = TaskStates.Ready,
                TaskType = TaskTypes.Bug,
                OwnerClientId = task.OwnerClientId,
                CreationSource = marker,
                CreatedBy = "pipeline",
            }, task) ?? throw new IOException("The engine follow-up could not be created.");
            existing = scanner.FindJob(createdId, task.WatchPath)
                ?? throw new IOException("The engine follow-up could not be read.");
        }
        else if (existing.State is not (TaskStates.Completed or TaskStates.Archive))
        {
            var promptPath = Path.Combine(existing.FolderPath, "prompt.md");
            var listed = (File.Exists(promptPath) ? File.ReadAllLines(promptPath) : [])
                .Select(line => line.Trim()).ToHashSet(StringComparer.Ordinal);
            var newFindings = decision.Findings.Select(item => $"- {item.Aspect}: {item.Summary}")
                .Where(line => listed.Add(line)).ToArray();
            if (newFindings.Length > 0 && !mutations.AppendContinuationNote(existing.Id,
                    $"Additional review findings from {sourceKey}:\n{string.Join("\n", newFindings)}",
                    existing.WatchPath))
                throw new IOException("The engine follow-up findings could not be appended.");
        }
        var followUpKey = existing.Key ?? existing.Id;
        if (!mutations.SetTaskReferences(existing.Id,
                (existing.References ?? new AgentStudio.Shared.TaskReferences()) with
                { FollowUpOf = [sourceKey], DependsOn = existing.References.DependsOn
                    .Append(new AgentStudio.Shared.TaskDependencyReference(sourceKey)).ToList() }, existing.WatchPath))
            throw new IOException("The engine follow-up source link could not be written.");
        var latestSource = scanner.FindJob(task.Id, task.WatchPath) ?? task;
        if (!mutations.SetTaskReferences(task.Id, (latestSource.References ?? new AgentStudio.Shared.TaskReferences()) with
        {
            RaisedFollowUps = (latestSource.References?.RaisedFollowUps ?? [])
                .Append(followUpKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        }, task.WatchPath))
            throw new IOException("The engine source follow-up link could not be written.");
        if (!timeline.ReadAll(task.FolderPath).Any(entry =>
                entry.Kind == TimelineEventKinds.ReviewFollowUpRouted
                && entry.Details?.GetValueOrDefault("orchestrationRunId") == occurrence.Run.RunId)
            && !timeline.Append(task.FolderPath, TimelineEventKinds.ReviewFollowUpRouted,
                TimelineActors.System, $"Review findings routed to follow-up {followUpKey}.",
                occurrence.Run.RunId, details: new Dictionary<string, string>
                {
                    ["orchestrationRunId"] = occurrence.Run.RunId,
                    ["followUpTaskKey"] = followUpKey,
                    ["reviewAttemptId"] = occurrence.AuthorityAttemptId,
                    ["reason"] = decision.Reason,
                }))
            throw new IOException("The engine follow-up routing receipt could not be written.");
    }

    private async Task ApplySweepAsync(AgentStudio.Shared.TaskInfo task,
        MonolithOrchestrationOccurrence occurrence,
        CompleteOrchestrationStageRequest completion, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<OperatorSweepStagePayload>(occurrence.Run.PayloadJson, Json)
            ?? throw new InvalidDataException("Sweep occurrence payload is missing.");
        using var output = JsonDocument.Parse(completion.OutputJson);
        if (!output.RootElement.TryGetProperty("sweepDecision", out var element))
            throw new InvalidDataException("Engine sweep decision is missing.");
        var decision = element.Deserialize<OperatorSweepDecision>(Json)
            ?? throw new InvalidDataException("Engine sweep decision is invalid.");
        if (decision.Action == OperatorSweepAction.Act && payload.Sweep == OperatorSweepKinds.FixRounds
            && task.State == TaskStates.HumanReview && payload.ReviewAttemptId is { } reviewAttemptId
            && payload.Trigger is { } fixTrigger
            && OperatorSweepTriggers.ReadReviewBudgetReason(timeline.ReadAll(task.FolderPath), reviewAttemptId)
                is { } budgetReason)
        {
            decision = MonolithTransitionAdapter.Sweep(payload.Sweep,
                fixTrigger with { ReviewBudgetReason = budgetReason }, payload.Guard);
        }
        if (decision.Action == OperatorSweepAction.Act)
        {
            var trigger = payload.Trigger
                ?? throw new InvalidDataException("Acting sweep has no trigger.");
            var authorityWrite = new AttemptWriteReference(occurrence.AuthorityAttemptId,
                occurrence.AuthorityFence, occurrence.AuthorityEpoch,
                $"engine-sweep:{occurrence.Run.RunId}:{completion.IdempotencyKey}");
            OperatorSweepActionResult result = task.State != occurrence.ExpectedSourceState
                && task.State is (TaskStates.Ready or TaskStates.Progress)
                ? new OperatorSweepActionResult(true, "The sweep round already moved the card.")
                : payload.Sweep switch
            {
                OperatorSweepKinds.FixRounds => await sweepActions.OpenFixRoundAsync(task,
                    new OperatorSweepFixRound(payload.ReviewAttemptId
                        ?? throw new InvalidDataException("Review attempt is missing."),
                        payload.FollowUp ?? throw new InvalidDataException("Fix-round prompt is missing."),
                        ReviewFixRoundBase.Decide(payload.ReviewAttemptId!, payload.ResultRef,
                            payload.ResultSha, DateTime.UtcNow), authorityWrite), ct),
                OperatorSweepKinds.GateTriage => await sweepActions.ContinueGateFailureAsync(
                    task, trigger.SubjectKey, ct),
                OperatorSweepKinds.Salvage => await sweepActions.ContinueSalvageAsync(task,
                    new OperatorSweepSalvageFacts(new RunSalvageReference(
                        payload.SalvageBranch ?? throw new InvalidDataException("Salvage branch is missing."),
                        payload.SalvageSha ?? throw new InvalidDataException("Salvage SHA is missing.")),
                        occurrence.AuthorityAttemptId, payload.SalvageReason), ct),
                _ => throw new InvalidDataException("Unknown operator sweep."),
            };
            if (!result.Started) throw new InvalidOperationException(result.Detail);
            var moved = scanner.FindJob(task.Id, task.WatchPath) ?? task;
            result.ReviewedBase?.RecordIfKept(timeline, moved.FolderPath, ReviewFixRoundBase.SourceOperatorSweep);
            var workspace = configuration["TaskRepository"]
                ?? throw new InvalidOperationException("TaskRepository is unavailable.");
            if (!ReviewDecisionLog.ReadAll(workspace, task.ProjectName).Any(record =>
                record.JobId == task.Id && record.FailureKind == $"operator-sweep:{payload.Sweep}"
                && record.Response == trigger.SubjectKey))
                ReviewDecisionLog.Append(workspace, new ReviewDecisionRecord(
                    CreatedAt: DateTime.UtcNow, JobId: task.Id, Project: task.ProjectName,
                    Kind: ReviewDecisionKind.Reissue,
                    Reason: $"Operator sweep {payload.Sweep}: {decision.Reason}",
                    Prompt: $"(operator sweep {payload.Sweep})",
                    Response: trigger.SubjectKey, FollowUp: result.Detail)
                {
                    AttemptEpoch = OperatorReviewRequeueService.ReadEpoch(moved.FolderPath),
                    FailureKind = $"operator-sweep:{payload.Sweep}",
                }, services.GetService<StudioDecisionStore>());
            if (!timeline.ReadAll(moved.FolderPath).Any(entry => entry.Kind == TimelineEventKinds.OperatorSweepRoundStarted
                && entry.Details?.GetValueOrDefault(OperatorSweepTriggers.ReceiptSubjectKey) == trigger.SubjectKey
                && entry.Details?.GetValueOrDefault(OperatorSweepTriggers.ReceiptSweepKey) == payload.Sweep))
            {
                var receipt = CardRoundBudgetReceipt.Details(
                    payload.Guard.Budget with { Used = payload.Guard.Budget.Used + 1 },
                    [], $"operator-sweep:{payload.Sweep}");
                receipt[OperatorSweepTriggers.ReceiptSweepKey] = payload.Sweep;
                receipt[OperatorSweepTriggers.ReceiptSubjectKey] = trigger.SubjectKey;
                receipt["orchestrationRunId"] = occurrence.Run.RunId;
                timeline.Append(moved.FolderPath, TimelineEventKinds.OperatorSweepRoundStarted,
                    TimelineActors.System, $"Engine sweep {payload.Sweep} opened a round.",
                    details: receipt);
            }
            task = moved;
        }
        EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
        scanner.InvalidateCache();
        scanner.PublishCoreFromKnownFolder(task.FolderPath);
    }

    /// <summary>
    /// AGT-3060: an AI Operator receipt. Hold has no effect; Propose records an
    /// A2 proposal for a person; Act and Ask run the decider's keyed effect.
    /// </summary>
    private async Task ApplyOperatorDecisionAsync(MonolithOrchestrationOccurrence occurrence,
        CompleteOrchestrationStageRequest completion, CancellationToken ct)
    {
        var payload = AiOperatorDecisionGateway.ReadPayload(occurrence.Run.PayloadJson);
        var decision = AiOperatorDecisionGateway.ReadDecision(completion.OutputJson);
        if (decision.Decider != payload.Decider || decision.SubjectKey != payload.SubjectKey)
            throw new InvalidDataException("The AI Operator receipt does not match its occurrence.");
        if (decision.Disposition == AiOperatorDisposition.Hold) return;
        var effect = services.GetServices<IAiOperatorEffect>()
            .SingleOrDefault(candidate => candidate.Decider == decision.Decider);
        if (decision.Disposition == AiOperatorDisposition.Propose && effect is not IAiOperatorProposalEffect)
        {
            RecordOperatorDecision(occurrence, decision, "AI Operator proposal waits for a person");
            return;
        }
        if (effect is null)
            throw new InvalidOperationException($"No authority effect is registered for {decision.Decider}.");
        await effect.ApplyAsync(new AiOperatorApplication(occurrence.Run.RunId, occurrence.Run.ProjectId,
            occurrence.Run.TaskId, occurrence.ExpectedSourceState,
            $"engine-operator:{occurrence.Run.RunId}:{completion.IdempotencyKey}", payload, decision,
            occurrence.AuthorityAttemptId, occurrence.AuthorityFence, occurrence.AuthorityEpoch), ct);
        RecordOperatorDecision(occurrence, decision, decision.Disposition switch
        {
            AiOperatorDisposition.Ask => "AI Operator asked a person",
            AiOperatorDisposition.Propose => "AI Operator proposal waits for a person",
            _ => "AI Operator applied",
        });
    }

    private async Task ApplyReviewInputDecisionAsync(MonolithOrchestrationOccurrence occurrence,
        CompleteOrchestrationStageRequest completion, CancellationToken ct)
    {
        var task = scanner.ScanAllJobs().FirstOrDefault(candidate =>
            candidate.ProjectName == occurrence.Run.ProjectId
            && (candidate.Id == occurrence.Run.TaskId || candidate.TaskKey == occurrence.Run.TaskId))
            ?? scanner.ScanAllJobsWithArchive().FirstOrDefault(candidate =>
                candidate.ProjectName == occurrence.Run.ProjectId
                && (candidate.Id == occurrence.Run.TaskId || candidate.TaskKey == occurrence.Run.TaskId))
            ?? throw new OrchestrationSourceStateMismatchException(null);
        using var output = JsonDocument.Parse(completion.OutputJson);
        var root = output.RootElement;
        var decisions = services.GetRequiredService<OrchestratorDecisionStore>();
        var receiptId = root.GetProperty("receiptId").GetString()!;
        var receipt = decisions.GetReceipt(receiptId)
            ?? throw new InvalidOperationException("review-decision-receipt-missing");
        var input = decisions.GetInputs(occurrence.Run.RunId)
            ?? throw new InvalidOperationException("review-decision-grounds-missing");
        if (receipt.OccurrenceId != occurrence.Run.RunId
            || receipt.Mode != DecisionReceiptPolicy.ActiveMode
            || receipt.GroundsDigest != root.GetProperty("groundsDigest").GetString()
            || MonolithTransitionAdapter.DecisionGroundsPolicyFreeze(input.Grounds).ContentDigest != receipt.GroundsDigest
            || !MonolithTransitionAdapter.DecisionGroundsPolicyIsIntact(receipt.Grounds))
            throw new InvalidOperationException("review-decision-receipt-mismatch");
        var choice = root.GetProperty("activeChoice").Deserialize<DecisionChoiceV1>(Json)
            ?? throw new InvalidDataException("Review decision choice is missing.");
        var expectedAction = choice.Action switch
        {
            DecisionActionKinds.Retry => OrchestrationAction.Reissue,
            DecisionActionKinds.Ask => OrchestrationAction.Escalate,
            _ => OrchestrationAction.Continue,
        };
        if (completion.Action != expectedAction)
            throw new InvalidOperationException("review-decision-stage-action-mismatch");
        var recorded = receipt.Chosen.LastOrDefault(item => !item.Outcome.StartsWith("rejected:",
            StringComparison.Ordinal));
        if (recorded?.Action != choice.Action || recorded.Target != choice.Target
            || receipt.Grounds.Alternatives.SingleOrDefault(item => item.Action == choice.Action
                && item.Target == choice.Target) is not { Available: true, RequiredApproval: "A0" or "A1" })
            throw new InvalidOperationException("review-decision-choice-not-admitted");
        var payload = JsonSerializer.Deserialize<ReviewInputDecisionRequest>(
            occurrence.Run.PayloadJson, Json)
            ?? throw new InvalidDataException("Review decision input is missing.");
        var target = choice.Action == DecisionActionKinds.Retry
            ? TaskStates.Ready : payload.Kind == "needs-input"
                ? TaskStates.HumanReview : TaskStates.AutoReview;
        var writeKey = $"engine-review:{occurrence.Run.RunId}:{completion.IdempotencyKey}";
        if (choice.Action is DecisionActionKinds.Retry or DecisionActionKinds.Continue
            && task.State == target
            && (task.State == occurrence.ExpectedSourceState
                || occurrence.AuthorityFence > 0
                    && timeline.ReadAll(task.FolderPath).Any(entry => entry.Kind == TimelineEventKinds.LaneChanged
                        && entry.Details?.GetValueOrDefault("idempotencyKey") == writeKey)))
        {
            EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
            return;
        }
        if (task.State != occurrence.ExpectedSourceState)
            throw new OrchestrationSourceStateMismatchException(task.State);
        if (receipt.Call.Status == DecisionCallStatuses.Completed)
        {
            var parsed = MonolithTransitionAdapter.DecisionReceiptPolicyParse(receipt.ResponseContent, receipt.Grounds);
            if (!parsed.Valid || parsed.Chosen.Count != 1
                || parsed.Chosen[0].Action != choice.Action || parsed.Chosen[0].Target != choice.Target)
                throw new InvalidOperationException("review-decision-response-mismatch");
        }
        else if (choice is not { Action: DecisionActionKinds.Ask, Target: "operator:ai" })
            throw new InvalidOperationException("review-decision-degraded-must-ask");

        if (choice.Action == DecisionActionKinds.Ask)
        {
            aiOperator.Enqueue(task, occurrence.Run.RunId, choice);
            scanner.InvalidateCache();
            scanner.PublishCoreFromKnownFolder(task.FolderPath);
            return;
        }
        if (choice.Action == DecisionActionKinds.Observe)
        {
            var topic = "review-observation:" + occurrence.Run.RunId;
            if (!operatorLog.Read(task.WatchPath).Any(entry => entry.Topic == topic))
                operatorLog.Append(task.WatchPath, new OrchestratorLogEntry
                {
                    Kind = OrchestratorLogKinds.Decision,
                    Topic = topic,
                    JobId = task.Id,
                    Summary = receipt.Reasoning ?? "The engine observed the bounded review state.",
                    DecisionId = receipt.DecisionId,
                    Reasoning = receipt.Uncertainty,
                });
            EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
            return;
        }
        if (choice.Action == DecisionActionKinds.Retry)
        {
            var reason = receipt.Reasoning ?? "The engine selected another bounded attempt.";
            var saved = mutations.SavePendingIntent(task.Id, ContinueModes.Steer,
                "Engine review decision: " + reason,
                reason: "engine-review-decision", activeJobId: null, watchPath: task.WatchPath);
            if (saved is null)
                throw new InvalidOperationException("review-decision-intent-not-saved");
        }
        var move = await transitions.MoveAsync(task.Id, target, task.WatchPath, ct,
            cause: "engine-review-decision", reason: receipt.Reasoning ?? choice.Action,
            authorityWrite: occurrence.AuthorityFence > 0
                ? new AttemptWriteReference(occurrence.AuthorityAttemptId,
                    occurrence.AuthorityFence, occurrence.AuthorityEpoch, writeKey) : null,
            suppressProductExecution: true,
            expectedSourceState: occurrence.ExpectedSourceState);
        if (move.Status != MoveJobStatus.Success)
            throw new InvalidOperationException($"review-decision-move-{move.Status}");
        EngineDecisionWaitMarker.Clear(task.FolderPath, occurrence.Run.RunId);
        scanner.InvalidateCache();
        scanner.PublishCoreFromKnownFolder(task.FolderPath);
    }

    private void RecordOperatorDecision(MonolithOrchestrationOccurrence occurrence,
        AiOperatorDecision decision, string summary)
    {
        var task = scanner.ScanAllJobs().FirstOrDefault(candidate =>
            candidate.ProjectName == occurrence.Run.ProjectId
            && (candidate.Id == occurrence.Run.TaskId || candidate.TaskKey == occurrence.Run.TaskId));
        if (task is null) return;
        var topic = "ai-operator:" + occurrence.Run.RunId;
        if (operatorLog.Read(task.WatchPath).Any(entry => entry.Topic == topic)) return;
        var at = DateTime.UtcNow;
        var facts = StudioDecisionSource.Capture("typed-fact", decision.SubjectKey, occurrence.Run.PayloadJson);
        var decider = new StudioDecisionDecider("engine", decision.Decider, decision.Effect, at)
            .WithSources([facts], [new(facts.Ref, DecisionCitationV1.Decisive, decision.ReasonCode)]);
        operatorLog.Append(task.WatchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Decision,
            Topic = topic,
            Ts = at,
            JobId = task.Id,
            Summary = $"{summary}: {decision.Decider} {decision.Effect} on {task.Key ?? task.Id} ({decision.Autonomy}).",
            Reasoning = decision.Detail,
        }, null, decider);
    }

    private static string? TargetFromPayload(string payloadJson)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        if (payload.RootElement.TryGetProperty("targetState", out var state)
            && state.ValueKind == JsonValueKind.String)
            return state.GetString();
        return null;
    }

    private static bool HasPayloadProperty(string payloadJson, string property)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        return payload.RootElement.TryGetProperty(property, out _);
    }

    /// <summary>The review attempt of a batch member's gate outcome; the per-task gate payload names none.</summary>
    private static string? BatchMemberReview(string payloadJson)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        return payload.RootElement.TryGetProperty("monolithGateResult", out _)
            && payload.RootElement.TryGetProperty("reviewAttemptId", out var review)
            && review.ValueKind == JsonValueKind.String
                ? review.GetString() : null;
    }

    private static bool HasTrueProperty(string payloadJson, string property)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        return payload.RootElement.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.True;
    }

    private static string GateReason(string payloadJson)
    {
        using var payload = JsonDocument.Parse(payloadJson);
        return payload.RootElement.TryGetProperty("gateReason", out var reason)
            && reason.ValueKind == JsonValueKind.String
            ? reason.GetString() ?? "The build and test gate failed."
            : "The build and test gate failed.";
    }
}
