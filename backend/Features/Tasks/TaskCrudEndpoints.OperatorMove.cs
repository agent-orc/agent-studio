using AgentStudio.Review;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

public static partial class TaskCrudEndpoints
{
    /// <param name="expectedState">
    /// When set, the move happens only from this lane, checked under the claim
    /// gate (the Human Review decision, AGT-3670); another lane answers 409.
    /// </param>
    internal static async Task<IResult> MoveOperatorWithRunIntentAsync(
        string jobId, string? watchPath, MoveJobRequest request, HttpContext context,
        TaskTransitionService transitions, TaskScannerService scanner, RunLeaseService leases,
        AttemptAuthorityService authority, TimelineLog timeline,
        AgentStudio.Gates.BatchIsolationGuard isolation, CancellationToken ct, string? expectedState = null, Func<TaskInfo, IResult?>? approvalItemGuard = null,
        Func<TaskInfo, Task<IResult?>>? beforeMove = null, string? operationId = null,
        bool requireCoveringPublicationProof = false, bool fenceSourceGeneration = false,
        bool requireVerifiedPublication = false)
    {
        expectedState ??= request.ExpectedSourceState;
        var attention = context.RequestServices.GetRequiredService<AgentStudio.Operator.OperatorCoordinationStore>();
        // The slow Git reads of an acceptance run before the gate. The admission
        // under the gate decides from its own reads, which then cost only what
        // changed in between (AGT-5691). A move that the lane or the card's
        // lease refuses anyway prepares nothing; the gate gives that answer.
        PreparedPublication? preparedPublication = null;
        if (request.TargetState == TaskStates.Completed)
            using (TaskSwitchTrace.Span("move.prepare"))
                if (scanner.FindCurrentJob(jobId, watchPath) is { } ahead
                    && (expectedState is null || ahead.State == expectedState)
                    && CheckCardWriteCoordination(context, ahead, attention, requireRevision: false) is null)
                    preparedPublication = transitions.PrepareAcceptance(ahead, ct);
        // Completion and claim use this same gate. Keep the lane move and its
        // authority decision in one ordering so neither can settle in between.
        using (TaskSwitchTrace.Span("lock.claim-gate"))
            await LeaseEndpoints.ClaimGate.WaitAsync(ct);
        // AGT-5318: the stage breakdown of the timing line names each part.
        var checks = TaskSwitchTrace.Span("move.checks");
        try
        {
            var card = scanner.FindCurrentJob(jobId, watchPath);
            if (card is null) return Results.NotFound();
            if (approvalItemGuard?.Invoke(card) is { } batchRefusal) return batchRefusal;
            if (beforeMove is not null && await beforeMove(card) is { } refusal) return refusal;
            if (request.RequireUnstarted && (card.ExecutionLocation?.StartedAt is not null || card.SessionChain.Count > 0
                || card.SessionName is not null || card.LastUsage is not null || card.Commits.Count > 0
                || authority.GetTaskProjection(card.Key ?? card.TaskKey).CurrentRunAttempt is not null))
                return Results.Conflict(new { error = "card-started" });
            if (expectedState is not null && card.State != expectedState)
                return Results.Json(new { error = "lane-changed", message = $"The card left {expectedState}.", state = card.State },
                    statusCode: StatusCodes.Status409Conflict);
            AgentStudio.Dispatch.DispatchRecutArchivePermit? recutPermit = null;
            if (request.DispatchRecutId is not null)
            {
                recutPermit = context.RequestServices.GetRequiredService<AgentStudio.Dispatch.DispatchRecutService>()
                    .ArchivePermit(card, request.DispatchRecutId);
                if (request.TargetState != TaskStates.Archive || !request.RequireUnstarted || recutPermit is null)
                    return Results.Conflict(new { error = "recut-archive-refused" });
            }
            var actor = AgentStudio.Operator.OperatorEndpoints.Actor(context);
            var owner = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                && human.User.Role == StudioRoles.Owner;
            if (CheckCardWriteCoordination(context, card, attention, requireRevision: false) is { } coordinationRefusal)
                return coordinationRefusal;
            // AGT-4743, AGT-5883: an operator archives with a reason; the Owner's confirmation
            // level decides whether it may discard unintegrated delivery;
            // after the lease check, because a refusal may record the request on the card.
            var operatorArchive = OperatorArchivePolicy.Applies(context, request, card.ProjectName);
            var archiveLogger = operatorArchive ? context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger(typeof(OperatorArchivePolicy)) : null;
            var archive = operatorArchive ? OperatorArchivePolicy.Decide(context, card, request, timeline, archiveLogger!) : null;
            if (archive?.Refusal is { } archiveRefusal) return archiveRefusal;
            if (archive is not null) request = request with { ArchiveOverride = archive.Admission is not null };
            // AGT-3483: a requeue would replace the delivery an isolating batch
            // is probing. Eject is the member action until isolation ends.
            if (AgentStudio.Gates.BatchIsolationGuardPolicy.IsRequeue(card.State, request.TargetState)
                && isolation.Find(card) is { } isolating)
                return Results.Json(AgentStudio.Gates.BatchIsolationGuardPolicy.Body(isolating),
                    statusCode: StatusCodes.Status409Conflict);
            // AGT-3612, AGT-3719: the shared guard in MoveAsync refuses this
            // move too; the route checks first so a withdrawal can request the
            // eject before the move.
            var batchStore = context.RequestServices.GetRequiredService<AgentStudio.Gates.BatchGateStore>();
            var batchGuard = new AgentStudio.Gates.ActiveBatchMemberGuard(batchStore);
            var activeBatch = batchGuard.Find(card, request.TargetState);
            if (activeBatch is not null && !request.WithdrawFromBatch)
                return Results.Json(AgentStudio.Gates.ActiveBatchMemberGuardPolicy.Body(activeBatch),
                    statusCode: StatusCodes.Status409Conflict);
            if (activeBatch is not null && string.IsNullOrWhiteSpace(request.Reason))
                return Results.BadRequest(new { error = "withdrawal-reason-required",
                    message = "Withdrawing from an active batch requires a written reason." });
            var intent = RunDispositionPolicy.ParseMoveIntent(request.RunIntent);
            var toBacklog = request.TargetState == TaskStates.Backlog;
            var revokeToBacklog = toBacklog && intent == RunMoveIntent.Revoke;
            // AGT-5331: a move out of Progress takes the card's run with it,
            // whatever the target lane is.
            var revokeFromProgress = intent == RunMoveIntent.Revoke
                && card.State == TaskStates.Progress && request.TargetState != card.State;
            var held = leases.FindLive(card);
            var live = request.TargetState != card.State ? held.Lease : null;
            var currentRun = revokeToBacklog || revokeFromProgress
                ? authority.GetTaskProjection(held.Key).CurrentRunAttempt
                    ?? authority.GetTaskProjection(card.TaskKey).CurrentRunAttempt
                : null;
            if (live is not null && intent is null)
            {
                // Report the stale delivery before asking for intent that acceptance cannot supply.
                if (request.TargetState == TaskStates.Completed
                    && transitions.DecideAcceptanceLineage(card, request.OperatorOverride)
                        is { Check: ReviewSubjectAttemptCheck.Stale } lineage)
                    return MoveResult(new MoveJobOutcome(MoveJobStatus.IntegrationFailed, lineage.Message, card.FolderPath));
                return Results.BadRequest(new { error = "Moving a card with a live remote run requires runIntent: revoke or steer." });
            }
            if (live is not null && intent == RunMoveIntent.Steer
                && card.PendingIntent?.RunIntent != "steer")
                return Results.BadRequest(new { error = "Steer requires a queued follow-up." });

            // AGT-3617: the owner accepting a code-free intervention card is
            // the decision that its shared cause is resolved; the claim records
            // it instead of refusing the move for a delivery it never had.
            if (InterventionOwnerDecisionPolicy.Applies(new InterventionOwnerDecisionFacts(
                    request.TargetState,
                    request.OperatorOverride,
                    ProjectAccessAuthorization.HasOperatorAuthority(context),
                    context.RequestServices.GetService<AgentStudio.Gates.FailureInterventionService>()
                        ?.IsInterventionFollowUp(card) == true,
                    HasAttributedCommits: card.Commits is { Count: > 0 },
                    HasRunAttempt: new[] { card.Key, card.TaskKey, card.Id }
                        .Where(key => !string.IsNullOrWhiteSpace(key))
                        .Any(key => authority.GetTaskProjection(key!).CurrentRunAttempt is not null))))
                request = request with
                {
                    OperatorOverride = true,
                    Reason = InterventionOwnerDecisionPolicy.Reason(request.Reason),
                };

            // Preserve service-account attribution for legacy operator API
            // tokens and accounts that hold operator authority.
            var transitionCause = request.TargetState == TaskStates.Ready
                && card.State is TaskStates.Backlog or TaskStates.Preparation
                && context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem]
                    is ServiceAccountPrincipal serviceAccount
                && (serviceAccount.Origin == ServiceAccountOrigins.ApiToken
                    || ProjectAccessAuthorization.HasOperatorAuthority(context))
                    ? LaneChangeCauses.Promoted
                    : null;
            Task<MoveJobOutcome> Move() => transitions.MoveAsync(
                jobId, request.TargetState, watchPath, ct, request.TargetIndex,
                cause: OperatorActor(context), reason: request.Reason,
                transitionCause: transitionCause,
                expectedSourceState: expectedState,
                recutArchive: recutPermit,
                operatorOverride: request.OperatorOverride,
                archiveOverride: request.ArchiveOverride,
                reissueInstructions: request.ReissueInstructions,
                batchWithdrawalId: activeBatch?.BatchId,
                operationId: operationId, requireCoveringPublicationProof: requireCoveringPublicationProof,
                expectedSourceEnteredLaneAt: fenceSourceGeneration ? card.EnteredLaneAt : null,
                requireVerifiedPublication: requireVerifiedPublication,
                preparedPublication: preparedPublication,
                revokeRun: intent == RunMoveIntent.Revoke,
                archiveAdmission: archive?.Admission);
            checks.Dispose();
            var moved = activeBatch is null ? await Move()
                : await batchGuard.WithdrawAsync(activeBatch, Move);
            using var followUp = TaskSwitchTrace.Span("move.follow-up");
            if (moved.Status != MoveJobStatus.Success
                && TimelineActors.IsHuman(OperatorActor(context)))
                timeline.Append(card.FolderPath, TimelineEventKinds.OwnerMoveRefused,
                    OperatorActor(context),
                    $"Move to {request.TargetState} refused: {moved.Message ?? moved.Status.ToString()}",
                    details: new Dictionary<string, string>
                    {
                        ["target"] = request.TargetState,
                        ["reason"] = moved.Message ?? moved.Status.ToString(),
                    });
            if (activeBatch is not null && moved.Status == MoveJobStatus.Success)
            {
                var actorName = OperatorActor(context);
                var explanation = request.Reason!.Trim();
                batchStore.RecordWithdrawal(new AgentStudio.Gates.BatchGateWithdrawal(
                    activeBatch.BatchId, activeBatch.TaskKey, actorName, explanation, DateTimeOffset.UtcNow));
                batchStore.RequestCloseNow(activeBatch.Project);
                var folder = moved.NewFolderPath ?? scanner.FindJob(jobId, watchPath)?.FolderPath ?? card.FolderPath;
                timeline.Append(folder, TimelineEventKinds.BatchWithdrawn, actorName,
                    $"Withdrew {activeBatch.TaskKey} from batch {activeBatch.BatchId}: {explanation}",
                    details: new Dictionary<string, string>
                    {
                        ["batchId"] = activeBatch.BatchId,
                        ["reason"] = explanation,
                    });
            }
            // A lease can expire before the move while retaining finalization
            // custody. A settled run in Progress can still own the engine handoff.
            var revokeRun = currentRun is not null && (currentRun.State == AttemptLifecycleState.Leased
                || currentRun.CompletionPending || card.State == TaskStates.Progress) ? currentRun : null;
            if (moved.Status == MoveJobStatus.Success && (revokeRun?.AttemptId ?? live?.AttemptId) is { } attemptId
                && intent == RunMoveIntent.Revoke)
            {
                if (authority.RevokeRunForOperatorMove(revokeRun?.TaskKey ?? live!.TaskKey, attemptId,
                        request.Reason ?? "Operator moved a card with a live run.", revokeToBacklog))
                {
                    var folder = moved.NewFolderPath ?? scanner.FindJob(jobId, watchPath)?.FolderPath ?? card.FolderPath;
                    timeline.Append(folder, TimelineEventKinds.RunAttemptRevoked, OperatorActor(context),
                        $"Run {attemptId} was revoked by the operator move. Its result remains reference material; it cannot deliver this card.",
                        attemptId,
                        details: new Dictionary<string, string>
                        {
                            ["attemptId"] = attemptId,
                            ["fence"] = (revokeRun?.LastFence ?? live!.FencingToken).ToString(),
                            ["runIntent"] = "revoke",
                        });
                }
            }
            if (moved.Status == MoveJobStatus.Success && owner)
                await attention.OwnerActionAsync(card.TaskKey, card.ProjectName, actor, ct);
            if (moved.Status == MoveJobStatus.Success && request.TargetState == TaskStates.Ready)
                WarnReadyWithPendingCompletion(leases, timeline, held.Key,
                    moved.NewFolderPath ?? scanner.FindJob(jobId, watchPath)?.FolderPath ?? card.FolderPath,
                    OperatorActor(context));
            if (archive is not null && moved.Status == MoveJobStatus.Success && card.State != TaskStates.Archive)
                await OperatorArchivePolicy.LogAsync(context, card, request.Reason!.Trim(), archive, archiveLogger!);
            return MoveResult(moved);
        }
        finally
        {
            checks.Dispose();
            LeaseEndpoints.ClaimGate.Release();
        }
    }

    /// <summary>
    /// AGT-4774: a move to Ready stays allowed while the earlier attempt owns a
    /// pending completion. The card names that attempt so the operator sees why
    /// it does not run; the claim scan skips it and takes the cards behind it.
    /// </summary>
    internal static void WarnReadyWithPendingCompletion(RunLeaseService leases, TimelineLog timeline,
        string taskKey, string folderPath, string actor)
    {
        if (leases.PendingCompletion(taskKey) is not { } pending) return;
        timeline.Append(folderPath, TimelineEventKinds.ReadyWithPendingCompletion, actor,
            $"Moved to Ready while run {pending.AttemptId} owns a pending completion since " +
            $"{pending.Since.ToUniversalTime():O}. Remote dispatch skips this card until the server acknowledges that completion.",
            pending.AttemptId,
            details: new Dictionary<string, string>
            {
                ["attemptId"] = pending.AttemptId,
                ["pendingSince"] = pending.Since.ToUniversalTime().ToString("O"),
            });
    }
}
