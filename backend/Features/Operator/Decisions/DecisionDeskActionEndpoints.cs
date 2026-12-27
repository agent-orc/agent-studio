using AgentStudio.DecisionRecords;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

internal static class DecisionDeskActionEndpoints
{
    internal const string Prefix = "/api/operator/attention/";
    internal const string AcceptanceDispositionPath = "/attention/acceptance-disposition";
    internal const string Accept = "accept";
    internal const string Override = "accept-with-reason";
    internal const string MoveGap = "accept-and-move-gap";
    internal const string OverrideGap = "accept-and-move-gap-with-override";
    internal const string SendBack = "send-back";

    // The action is part of the route so IAM can classify the requested effect
    // before a grant is used or an exact-request approval is opened.
    internal sealed record Command(string Action, string Permission, string OperatorPermission)
    {
        public bool TransfersGap => Action is MoveGap or OverrideGap;
        public bool OverridesAcceptance => Action is Override or OverrideGap;
    }

    internal static void MapDecisionDeskActionEndpoints(this RouteGroupBuilder group)
    {
        Command[] commands =
        [
            new(Accept, IamPermissions.ProjectCardsReview, IamPermissions.ProjectCardsWrite),
            new(Override, IamPermissions.ProjectCardsWrite, IamPermissions.ProjectCardsWrite),
            new(MoveGap, IamPermissions.ProjectCardsWrite, IamPermissions.ProjectCardsWrite),
            new(OverrideGap, IamPermissions.ProjectCardsWrite, IamPermissions.ProjectCardsWrite),
            new(SendBack, IamPermissions.ProjectCardsReview, IamPermissions.ProjectRunsOperate),
        ];
        foreach (var command in commands)
        {
            group.MapPost("/attention/{project}/cards/{jobId}/" + command.Action,
                (HttpContext context, DecisionDeskActions desk, CancellationToken ct) => desk.Submit(context, command, ct))
                .WithMetadata(command).RequirePermission(command.Permission)
                .WithPublicDemoExecutionDenied(command.Action == SendBack
                    ? ExecutionAdmissionPath.Continue : ExecutionAdmissionPath.Start);
        }
        group.MapPost(AcceptanceDispositionPath, (HttpContext context, AcceptanceDispositionRequest request,
            DecisionDeskActions desk, CancellationToken ct) => desk.Disposition(context, request, ct))
            .RequirePermission(IamPermissions.ProjectRead);
        group.MapPost("/attention/{project}/receipts/{receiptId}/withdraw", (string project, string receiptId,
            HttpContext context, DecisionDeskActions desk, CancellationToken ct) => desk.Withdraw(context, project, receiptId, ct))
            .RequirePermission(IamPermissions.ProjectCardsOverride);
        group.MapPost("/attention/{project}/receipts/{receiptId}/corrective-follow-up", (string project, string receiptId,
            AcceptanceCorrection request, HttpContext context, DecisionDeskActions desk, CancellationToken ct) =>
                desk.RecordCorrection(context, project, receiptId, request, ct))
            .RequirePermission(IamPermissions.ProjectCardsOverride);
        group.MapGet("/attention/{project}/receipts/{receiptId}", (string project, string receiptId, HttpContext context,
            DecisionDeskActions desk, CancellationToken ct) => desk.Read(context, project, receiptId, ct))
            .WithMetadata(new OperatorJournalRoute()).RequirePermission(IamPermissions.ProjectRead);
    }
}

internal sealed record AcceptanceCorrection(string Reason, string FollowUp);

internal sealed class DecisionDeskActions(DecisionDeskReceiptStore store, DecisionDeskReadModel desk,
    ProjectRegistry projects, TaskScannerService scanner, OperatorCoordinationStore attention, TimelineLog timeline,
    TaskTransitionService transitions, RunLeaseService leases, AttemptAuthorityService authority,
    AgentStudio.Gates.BatchIsolationGuard isolation, TaskMutationService mutations, MonolithOrchestrationStore orchestration,
    DecisionDeskGapTransfer gaps, AccessSecurityStore security, TimeProvider clock, DecisionDeskJournal journal,
    ILogger<DecisionDeskActions> logger, AcceptanceDispositionAdapter dispositions,
    StudioDecisionStore decisions, OperatorDecisionLog decisionLog)
{
    private static readonly object PreparedItem = new();
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    internal sealed class Submission(SemaphoreSlim gate) : IDisposable
    {
        internal DecisionDeskReceipt? Receipt { get; set; }
        internal IResult? Response { get; set; }
        internal string? Reason { get; set; }
        internal string? Instruction { get; set; }
        internal bool RequiresExactApproval => Receipt?.Intent.Acceptance is not null;
        internal DeskGapRequest? Gap { get; set; }
        public void Dispose() => gate.Release();
    }

    // Operator-session middleware opens the same submission before it consumes
    // a grant or approval. A replay only reads the already admitted effect.
    internal async Task<Submission> Open(HttpContext context, DecisionDeskActionEndpoints.Command command, CancellationToken ct)
    {
        await store.Gate.WaitAsync(ct);
        var submission = new Submission(store.Gate);
        try
        {
            submission.Response = await Prepare(context, command, submission, ct);
            context.Items[PreparedItem] = submission;
            return submission;
        }
        catch
        {
            submission.Dispose();
            throw;
        }
    }

    private async Task<IResult?> Prepare(HttpContext context, DecisionDeskActionEndpoints.Command command,
        Submission submission, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var project = Project(context.Request.RouteValues["project"] as string);
        if (project is null || !CanRead(context, project)) return Results.NotFound();
        var subjectKey = context.Request.RouteValues["jobId"] as string;
        DecisionDeskActionRequest? request;
        try { request = await context.Request.ReadFromJsonAsync<DecisionDeskActionRequest>(ct); }
        catch (JsonException) { return Results.BadRequest(new { status = "refused", error = "invalid-decision-command" }); }
        catch (InvalidOperationException) { return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType); }
        var reason = request?.Reason?.Trim() ?? "";
        var instruction = request?.Instruction?.Trim();
        if (request?.OccurrenceId is not { Length: > 0 and <= 512 } occurrence || string.IsNullOrWhiteSpace(occurrence)
            || request.Revision is not { Length: > 0 and <= 128 } revision || string.IsNullOrWhiteSpace(revision)
            || request.IdempotencyKey is not { Length: > 0 and <= 128 } key || string.IsNullOrWhiteSpace(key)
            || (request.Acceptance is not null && command.Action != DecisionDeskActionEndpoints.Override)
            || (command.TransfersGap ? !DecisionDeskGapTransfer.Valid(request.Gap) : request.Gap is not null)
            || subjectKey is null || reason.Length > HumanReviewDecisionEndpoints.MaxNoteLength
            || (command.Action == DecisionDeskActionEndpoints.SendBack
                ? string.IsNullOrEmpty(instruction) || instruction.Length > HumanReviewDecisionEndpoints.MaxNoteLength
                : instruction is not null))
            return Results.BadRequest(new { status = "refused", error = "invalid-decision-command" });

        var intent = new DecisionDeskIntent(project.Id, subjectKey.ToUpperInvariant(), occurrence, revision,
            context.Request.Headers.IfMatch.ToString(), command.Action, OperatorCoordinationStore.Redact(reason),
            instruction is null ? null : OperatorCoordinationStore.Redact(instruction))
        { Acceptance = request.Acceptance };
        var actor = OperatorEndpoints.Actor(context);
        var id = DecisionDeskReceiptStore.Id(actor, key);
        // Redacted receipt prose remains distinct when callers change the raw command.
        var rawIntent = intent with { Reason = reason, Instruction = instruction };
        var digest = ControlPlaneAuditLog.Sha256Hex(command.TransfersGap
            ? JsonSerializer.Serialize(new { Intent = rawIntent, request.Gap })
            : JsonSerializer.Serialize(rawIntent));
        var receipt = store.Read(id);
        if (receipt is not null && receipt.IntentDigest != digest)
            return Results.Conflict(new { status = "refused", error = "idempotency-key-reused" });
        if (receipt is not null)
        {
            var known = await Reconcile(project, receipt, ct);
            if (known.Status != "pending-approval") return Reply(known);
            var approvalHeader = context.Request.Headers[OperatorApprovalHeaders.Approval].ToString().Trim();
            if (approvalHeader.Length == 0) return Reply(known);
            if (approvalHeader != known.ApprovalId)
                return Results.Conflict(new { status = "refused", error = "decision-approval-mismatch" });
            receipt = known;
        }

        receipt ??= new DecisionDeskReceipt(id, intent, actor, clock.GetUtcNow())
        {
            IntentDigest = digest,
            GapFindingId = request.Gap?.FindingId,
            TargetLane = command.Action == DecisionDeskActionEndpoints.SendBack ? TaskStates.Ready : TaskStates.Completed,
            DelegatedBy = OperatorActorScope.Current?.DelegatedBy,
            Operation = command.Action switch
            {
                DecisionDeskActionEndpoints.Accept or DecisionDeskActionEndpoints.MoveGap => HumanReviewDecisionEndpoints.AcceptOperation,
                DecisionDeskActionEndpoints.SendBack => HumanReviewDecisionEndpoints.SendBackOperation,
                _ => OperatorOperationIds.CardAcceptOverride,
            },
        };
        submission.Receipt = receipt;
        submission.Reason = reason;
        if (command.OverridesAcceptance)
            context.Items[OperatorRequestClassifier.OverrideReasonItem] = reason;
        submission.Instruction = instruction;
        submission.Gap = request.Gap;

        if (intent.Acceptance is not null && reason != intent.Reason)
            return Finish(receipt, Results.BadRequest(new { error = "acceptance-reason-must-be-redacted" }));
        if (command.OverridesAcceptance && !CompletionContractPolicy.IsUsableReason(reason))
            return Finish(receipt, Results.BadRequest(new { error = TaskCrudEndpoints.OverrideReasonRequired }));
        if (reason.Length == 0)
            return Finish(receipt, Results.BadRequest(new { error = "reason-required" }));

        if (scanner.FindJob(intent.SubjectKey, project.StorageLocation) is not { } card)
            return Finish(receipt, StaleEvidence());
        DecisionDeskDetail? verified = null;
        if (await CheckEvidence(context, receipt, card, ct, detail => verified = detail)
            is { } refusal)
            return Finish(receipt, refusal);
        if (request.Gap is { } gap && ValidateGap(context, command, card, project, verified!, gap, reason, out _) is { } gapRefusal)
            return Finish(receipt, gapRefusal);
        submission.Receipt = receipt with
        {
            SourceLane = card.State,
            Subject = verified?.Title ?? card.Title,
            Evidence = verified?.Evidence.Take(12).ToArray() ?? [],
            Timeline = "/api/tasks/" + Uri.EscapeDataString(card.Id) + "/timeline?project=" + Uri.EscapeDataString(project.Id),
        };
        return null;
    }

    internal IResult PendingApproval(HttpContext context, OperatorPolicyDecision decision)
    {
        var submission = (Submission)context.Items[PreparedItem]!;
        var receipt = submission.Receipt! with { Status = "pending-approval", ApprovalId = decision.ApprovalId };
        store.Save(receipt);
        return Reply(receipt);
    }

    internal async Task<IResult> Submit(HttpContext context, DecisionDeskActionEndpoints.Command command, CancellationToken ct)
    {
        var prepared = context.Items[PreparedItem] as Submission;
        using var local = prepared is null ? await Open(context, command, ct) : null;
        var submission = prepared ?? local!;
        if (submission.Response is { } response) return response;
        var receipt = submission.Receipt!;
        var project = Project(receipt.Intent.Project)!;
        if (command.OverridesAcceptance
            && TaskCrudEndpoints.CheckAcceptanceOverride(context, project.Id, submission.Reason) is { } refusal)
            return Finish(receipt, refusal);

        var admission = context.Items[AccessSecurityMiddleware.OperatorPolicyItem] as OperatorPolicyDecision;
        if (receipt.Intent.Acceptance is not null && !IsHuman(context)
            && admission is not { Admitted: true, ApprovalId: not null, ApprovedBy: not null })
            return Finish(receipt, Results.StatusCode(StatusCodes.Status403Forbidden));
        var accepted = receipt with
        {
            Status = "recorded",
            ApprovalId = admission?.ApprovalId,
            ApprovedBy = admission?.ApprovedBy,
            GrantId = admission?.GrantId,
            ArmingId = admission?.ArmingId,
        };
        // Use the host lifetime after admission. Losing the HTTP response must
        // not cancel a move whose effects have started.
        var applying = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        Task<IResult?> Begin(TaskInfo card) => BeginApply(context, command, submission, project, accepted, card,
            applying, updated => accepted = updated);
        async Task RecordSendBack(TaskInfo card, HumanReviewDecisionResponse response)
        {
            var effect = response.FollowUp == "queued"
                ? new DecisionDeskEffect(TaskStates.Ready, "queued", accepted.Id)
                : RecoverSendBackEffect(card, accepted) ?? new DecisionDeskEffect(response.State, response.FollowUp, accepted.Id);
            accepted = CheckpointSendBack(accepted, effect);
            await CompleteSendBack(card, accepted, applying);
        }
        IResult result;
        try
        {
            result = command.Action switch
            {
                DecisionDeskActionEndpoints.Accept or DecisionDeskActionEndpoints.MoveGap =>
                    await HumanReviewDecisionEndpoints.AcceptAsync(receipt.Intent.SubjectKey,
                    project.StorageLocation, submission.Reason, context, applying, Begin, receipt.Id),
                DecisionDeskActionEndpoints.SendBack => await HumanReviewDecisionEndpoints.SendBackAsync(receipt.Intent.SubjectKey,
                    project.StorageLocation, submission.Instruction, context, applying, Begin, receipt.Id, RecordSendBack,
                    () => accepted.DecisionId),
                _ => await TaskCrudEndpoints.MoveOperatorWithRunIntentAsync(receipt.Intent.SubjectKey, project.StorageLocation,
                    new MoveJobRequest { TargetState = TaskStates.Completed, OperatorOverride = true, Reason = submission.Reason },
                    context, transitions, scanner, leases, authority, timeline, isolation, applying,
                    expectedState: receipt.Intent.Acceptance is null ? TaskStates.HumanReview : receipt.SourceLane,
                    beforeMove: Begin, operationId: receipt.Id,
                    requireCoveringPublicationProof: true, fenceSourceGeneration: receipt.Intent.Acceptance is not null,
                    requireVerifiedPublication: command.TransfersGap),
            };
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Decision desk command {ReceiptId} interrupted", receipt.Id);
            result = Results.Json(new { error = "decision-apply-interrupted" }, statusCode: 500);
        }

        if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK })
        {
            return await PersistApplied(Applied(accepted, accepted.Effect ?? new DecisionDeskEffect(TaskStates.Completed)), applying);
        }
        if (command.Action == DecisionDeskActionEndpoints.SendBack)
        {
            var recovered = await RecoverSendBack(project, accepted, applying);
            return recovered is null ? Finish(accepted, result) : await PersistApplied(recovered, applying);
        }
        var effect = RecoverAcceptanceEffect(project, accepted);
        return effect is null ? Finish(accepted, result) : await PersistApplied(Applied(accepted, effect), applying);
    }

    private async Task<IResult?> BeginApply(HttpContext context, DecisionDeskActionEndpoints.Command command,
        Submission submission, ProjectRecord project, DecisionDeskReceipt receipt, TaskInfo card,
        CancellationToken ct, Action<DecisionDeskReceipt> onRecorded)
    {
        DecisionDeskDetail? verified = null;
        if (await CheckEvidence(context, receipt, card, ct, detail => verified = detail) is { } refusal) return refusal;
        DeskGapFinding? finding = null;
        if (submission.Gap is { } gap
            && ValidateGap(context, command, card, project, verified!, gap, submission.Reason!, out finding) is { } gapRefusal)
            return gapRefusal;
        var runs = orchestration.OpenLaneDecisionIds(card.ProjectName, card.Id);
        var sourceIds = runs.Select(run => decisions.FindId(StudioDecisionWriter.Source("orchestrator-receipt", run)))
            .Append(decisionLog.FindDecisionId(receipt.Intent.OccurrenceId)).OfType<string>().Distinct().ToArray();
        receipt = receipt with
        {
            SourceRunIds = runs,
            SourceDecisionIds = sourceIds,
            SourceTaskId = card.Id,
            Reviewer = receipt.Intent.Action == DecisionDeskActionEndpoints.SendBack
                ? HumanReviewDecisionEndpoints.Reviewer(context) : null,
        };
        receipt = store.Record(receipt);
        onRecorded(receipt);
        var audit = security.ControlPlaneAudit.Append(new ControlPlaneAuditRecord(
            ControlPlaneAuditStreams.Operator, receipt.Actor, "decision-desk.command", "recorded",
            Target: $"project:{receipt.Intent.Project}/task:{receipt.Intent.SubjectKey}",
            ParameterDigest: receipt.IntentDigest,
            Details: new { operationId = receipt.Id, receipt.Operation, receipt.ApprovalId, receipt.ApprovedBy, receipt.GrantId }));
        receipt = receipt with { AuditSequence = audit.Sequence };
        store.Save(receipt);
        onRecorded(receipt);
        if (finding is null) return null;

        if (gaps.Link(card, project, finding, submission.Gap!, submission.Reason!, link =>
            {
                receipt = receipt with { Gap = link };
                onRecorded(receipt);
                store.Save(receipt);
            }, receipt.DecisionId) is { } linkRefusal) return linkRefusal;

        // The link is a durable effect before the parent starts moving. Read
        // the same evidence again after it and let the usual completion owner
        // enforce all admission checks under the original claim gate.
        if (await CheckEvidence(context, receipt, card, ct, detail => verified = detail) is { } changed) return changed;
        if (verified!.Delivery!.GapTransfer?.Findings.Any(current => current.Id == finding.Id
            && current.Target?.Key == receipt.Gap!.TargetKey) != true)
            return StaleEvidence();
        var delivery = verified.Delivery;
        if (AcceptanceIntegrationPolicy.IsIntegrationRequired(card)
            && !IntegrationVerificationStates.PermitsCompletion(delivery.CoveringProof.Value))
            return Results.Conflict(new { error = "publication-verification-required",
                message = delivery.CoveringProof.Value?.Reason ?? "Verify the published delivery before accepting.",
                uncoveredPublication = delivery.CoveringProof.Value?.UncoveredPublication });
        return null;
    }

    private IResult? ValidateGap(HttpContext context, DecisionDeskActionEndpoints.Command command, TaskInfo card,
        ProjectRecord project, DecisionDeskDetail detail, DeskGapRequest gap, string reason, out DeskGapFinding? finding)
    {
        finding = null;
        if (!ProjectAccessAuthorization.AllowsTasks(context, [project.Id], IamPermissions.ProjectCardsWrite, projects)
            || !ProjectAccessAuthorization.AllowsTasks(context, [project.Id], IamPermissions.ProjectCardsReview, projects))
            return Results.Forbid();
        finding = detail.Delivery?.GapTransfer?.Findings.SingleOrDefault(current => current.Id == gap.FindingId);
        if (finding is null || finding.RequiresOverride != command.OverridesAcceptance) return StaleEvidence();
        return gaps.Validate(card, project, finding, gap, reason);
    }

    private async Task<IResult?> CheckEvidence(HttpContext context, DecisionDeskReceipt receipt, TaskInfo card,
        CancellationToken ct, Action<DecisionDeskDetail>? onVerified = null)
    {
        var intent = receipt.Intent;
        if (card.Fixture) return StaleEvidence();
        if (TaskCrudEndpoints.CheckCardWriteCoordination(context, card, attention, requireRevision: true) is { } refusal)
            return refusal;
        if (intent.Acceptance is { } exception)
        {
            var project = Project(intent.Project)!;
            var fresh = dispositions.Evaluate(project, card,
                new(intent.Project, intent.SubjectKey, intent.OccurrenceId, intent.Reason, exception.ResidualGap, exception.FollowUp),
                ct, exception.ExpiresAtUtc, receipt.Id);
            return fresh is { Kind: AcceptanceDispositionKind.DraftOverride, Command: { } command }
                && command.Acceptance == exception && command.Revision == intent.SourceRevision
                && fresh.CardRevision == intent.CardRevision ? null : StaleEvidence();
        }
        if (card.State != TaskStates.HumanReview) return StaleEvidence();
        var detail = await desk.Read(context, new DecisionDeskQuery(intent.OccurrenceId, "card", intent.SubjectKey, intent.Project,
            AllEntries: true), ct);
        if (detail?.Delivery is not { } delivery || detail.Revision != intent.SourceRevision
            || delivery.CardRevision != intent.CardRevision) return StaleEvidence();
        onVerified?.Invoke(detail);
        return null;
    }

    internal IResult Disposition(HttpContext context, AcceptanceDispositionRequest request, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (string.IsNullOrWhiteSpace(request.Project) || string.IsNullOrWhiteSpace(request.Card)
            || request.OpportunityId is not { Length: > 0 and <= 128 })
            return Results.BadRequest(new { error = "invalid-acceptance-opportunity" });
        var project = Project(request.Project);
        if (project is null || !CanRead(context, project)
            || scanner.FindJob(request.Card, project.StorageLocation) is not { Fixture: false } card)
            return Results.NotFound();
        return Results.Ok(dispositions.Evaluate(project, card, request, ct));
    }

    internal async Task<IResult> Withdraw(HttpContext context, string project, string receiptId, CancellationToken ct)
    {
        var registered = Project(project);
        if (registered is null || !CanRead(context, registered)) return Results.NotFound();
        if (!IsHuman(context) || !ProjectAccessAuthorization.HoldsCardOverride(context, registered.Id))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        await store.Gate.WaitAsync(ct);
        try
        {
            var receipt = store.Read(receiptId);
            if (receipt?.Intent.Project != registered.Id || receipt.Intent.Acceptance is null)
                return Results.NotFound();
            var actor = OperatorEndpoints.Actor(context);
            if (receipt.Status == "withdrawn") return Reply(receipt);
            if (receipt is not { Status: "pending-approval", ApprovalId: { } id }
                || !security.WithdrawPendingAcceptanceApproval(id, actor))
                return Results.Conflict(new { error = "acceptance-exception-already-decided" });
            return Persist(receipt with { Status = "withdrawn", ResolvedAtUtc = clock.GetUtcNow() });
        }
        finally { store.Gate.Release(); }
    }

    internal async Task<IResult> RecordCorrection(HttpContext context, string project, string receiptId,
        AcceptanceCorrection request, CancellationToken ct)
    {
        var registered = Project(project);
        if (registered is null || !CanRead(context, registered)) return Results.NotFound();
        if (!IsHuman(context) || !ProjectAccessAuthorization.HoldsCardOverride(context, registered.Id))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        var reason = request.Reason?.Trim();
        var followUp = request.FollowUp?.Trim();
        if (!CompletionContractPolicy.IsUsableReason(reason) || reason!.Length > HumanReviewDecisionEndpoints.MaxNoteLength
            || followUp is not { Length: > 0 and <= HumanReviewDecisionEndpoints.MaxNoteLength })
            return Results.BadRequest(new { error = "correction-reason-and-follow-up-required" });
        await store.Gate.WaitAsync(ct);
        try
        {
            var receipt = store.Read(receiptId);
            if (receipt?.Intent.Project != registered.Id || receipt.Intent.Action != DecisionDeskActionEndpoints.Override)
                return Results.NotFound();
            receipt = await Reconcile(registered, receipt, ct);
            if (receipt.Status != "applied")
                return Results.Conflict(new { error = "acceptance-exception-not-applied" });
            await LeaseEndpoints.ClaimGate.WaitAsync(ct);
            try
            {
                if (scanner.FindJob(receipt.Intent.SubjectKey, registered.StorageLocation) is not { } card)
                    return Results.NotFound();
                return AcceptanceRailReceipts.RecordCorrection(timeline, card, receipt.Id, TaskCrudEndpoints.OperatorActor(context),
                    OperatorCoordinationStore.Redact(reason), OperatorCoordinationStore.Redact(followUp), clock.GetUtcNow())
                    ? Results.Ok(new { receiptId, status = "corrective-follow-up-recorded" })
                    : Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
            finally { LeaseEndpoints.ClaimGate.Release(); }
        }
        finally { store.Gate.Release(); }
    }

    private static bool IsHuman(HttpContext context)
        => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal
            && context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is null
            && context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess
                { Subject.Kind: IamPrincipalKind.ServiceAccount }
            && context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is null;

    internal async Task<IResult> Read(HttpContext context, string project, string receiptId, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (Project(project) is not { } registered || !CanRead(context, registered)) return Results.NotFound();
        // Receipts are atomically replaced. Readers can see the recorded
        // command while the owner is still applying it.
        var acquired = !attention.UsesTaskServer && await store.Gate.WaitAsync(0, ct);
        try
        {
            var receipt = store.Read(receiptId);
            return receipt?.Intent.Project == registered.Id
                ? Results.Ok(acquired ? await Reconcile(registered, receipt, ct) : receipt)
                : Results.NotFound();
        }
        finally { if (acquired) store.Gate.Release(); }
    }

    private async Task<DecisionDeskReceipt> Reconcile(ProjectRecord project, DecisionDeskReceipt receipt, CancellationToken ct)
    {
        var reconciled = await ReconcileCore(project, receipt, ct);
        if (reconciled != receipt) store.Save(reconciled);
        return await journal.ProjectAsync(reconciled, ct);
    }

    private async Task<DecisionDeskReceipt> ReconcileCore(ProjectRecord project, DecisionDeskReceipt receipt, CancellationToken ct)
    {
        if (receipt is { Status: "pending-approval", ApprovalId: { } id })
        {
            var approval = security.ListOperatorApprovals().FirstOrDefault(candidate => candidate.Id == id);
            var state = approval is null ? OperatorApprovalStates.Expired
                : OperatorApprovalPolicy.State(approval, clock.GetUtcNow().UtcDateTime);
            if (receipt.Intent.Acceptance is not null && approval?.CancelReason == AccessSecurityStore.AcceptanceWithdrawalReason)
                return receipt with { Status = "withdrawn", ResolvedAtUtc = approval.CancelledAt };
            receipt = receipt with { ApprovedBy = approval is { Approved: true } ? approval.DecidedBy : null };
            return state is OperatorApprovalStates.Pending or OperatorApprovalStates.Approved ? receipt
                : receipt with
                {
                    Status = state == OperatorApprovalStates.Used ? "failed" : "refused",
                    HttpStatus = StatusCodes.Status409Conflict,
                    ResolvedAtUtc = clock.GetUtcNow(),
                    Failure = JsonSerializer.SerializeToElement(new { error = "approval-" + state }),
                };
        }
        if (receipt.Status != "recorded") return receipt;
        if (receipt is { Gap: null, GapFindingId: { } findingId }
            && scanner.FindJob(receipt.Intent.SubjectKey, project.StorageLocation) is { } source)
            receipt = receipt with { Gap = gaps.Recover(source, project, findingId) };
        var applied = receipt.Intent.Action == DecisionDeskActionEndpoints.SendBack
            ? await RecoverSendBack(project, receipt, ct)
            : RecoverAcceptanceEffect(project, receipt) is { } effect ? Applied(receipt, effect) : null;
        return applied ?? receipt with
        {
            Status = "failed",
            HttpStatus = StatusCodes.Status500InternalServerError,
            ResolvedAtUtc = clock.GetUtcNow(),
            Failure = JsonSerializer.SerializeToElement(new { error = "decision-effect-unconfirmed" }),
        };
    }

    private DecisionDeskEffect? RecoverAcceptanceEffect(ProjectRecord project, DecisionDeskReceipt receipt)
    {
        var card = scanner.FindJob(receipt.Intent.SubjectKey, project.StorageLocation);
        if (card is null) return null;
        var entries = timeline.ReadAll(card.FolderPath);
        var moved = entries.Any(row => row.Kind == TimelineEventKinds.LaneChanged
            && row.Details?.GetValueOrDefault("operationId") == receipt.Id
            && row.Details.GetValueOrDefault("to") == receipt.TargetLane);
        return moved || card.CompletionClaim?.OperationId == receipt.Id && card.State is TaskStates.Completed or TaskStates.Archive
            ? new DecisionDeskEffect(TaskStates.Completed) : null;
    }

    private async Task<DecisionDeskReceipt?> RecoverSendBack(ProjectRecord project, DecisionDeskReceipt receipt, CancellationToken ct)
    {
        await LeaseEndpoints.ClaimGate.WaitAsync(ct);
        try
        {
            var card = scanner.FindJob(receipt.Intent.SubjectKey, project.StorageLocation);
            var effect = receipt.Effect ?? (card is null ? null : RecoverSendBackEffect(card, receipt));
            if (effect is null) return null;
            receipt = CheckpointSendBack(receipt, effect);
            if (card is null) return receipt;
            await CompleteSendBack(card, receipt, ct);
            return Applied(receipt, effect);
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }
    }

    private DecisionDeskReceipt CheckpointSendBack(DecisionDeskReceipt receipt, DecisionDeskEffect effect)
    {
        if (receipt.Effect is not null) return receipt;
        // Retain the historical result even if pickup or another decision
        // removes its pending intent before the final receipt can be written.
        receipt = receipt with { Effect = effect, ResolvedAtUtc = clock.GetUtcNow() };
        store.Save(receipt);
        return receipt;
    }

    private async Task CompleteSendBack(TaskInfo card, DecisionDeskReceipt receipt, CancellationToken ct)
    {
        var reviewer = receipt.Reviewer ?? new(receipt.Actor, receipt.Actor, receipt.Actor, receipt.Actor);
        using var attribution = OperatorActorScope.Enter(reviewer.Operator);
        await HumanReviewDecisionEndpoints.CompleteSendBackAsync(timeline, security, orchestration, card,
            receipt.SourceTaskId ?? card.Id, receipt.SourceRunIds ?? receipt.SourceDecisionIds, receipt.Effect!.Lane,
            reviewer, receipt.Intent.Instruction!, receipt.Id, ct);
    }

    private DecisionDeskEffect? RecoverSendBackEffect(TaskInfo card, DecisionDeskReceipt receipt)
    {
        var entries = timeline.ReadAll(card.FolderPath);
        if (TaskStateMachine.HasCorrelatedReadyMove(card, receipt.Id, logger)
            || entries.Any(row => row.Kind == TimelineEventKinds.LaneChanged
            && row.Details?.GetValueOrDefault("operationId") == receipt.Id
            && row.Details.GetValueOrDefault("to") == TaskStates.Ready))
            return new DecisionDeskEffect(TaskStates.Ready, "queued", receipt.Id);
        var saved = card.PendingIntent?.IntentId == receipt.Id
            || mutations.ReadStashedPendingIntent(card.FolderPath)?.IntentId == receipt.Id
            || entries.Any(row => row.Kind is TimelineEventKinds.FollowUpConsumed or TimelineEventKinds.FollowUpSuperseded
                && row.Details?.GetValueOrDefault("intentId") == receipt.Id)
            || entries.Any(row => row.Kind == TimelineEventKinds.HumanReviewDecided
                && row.Details?.GetValueOrDefault("operationId") == receipt.Id
                && row.Details.GetValueOrDefault("decision") == DecisionDeskActionEndpoints.SendBack);
        return saved ? new DecisionDeskEffect(receipt.SourceLane ?? TaskStates.HumanReview, "saved", receipt.Id) : null;
    }

    private DecisionDeskReceipt Applied(DecisionDeskReceipt receipt, DecisionDeskEffect effect) => receipt with
    {
        Status = "applied",
        Effect = effect,
        ResolvedAtUtc = receipt.ResolvedAtUtc ?? clock.GetUtcNow(),
    };

    private IResult Finish(DecisionDeskReceipt receipt, IResult result)
    {
        var httpStatus = (result as IStatusCodeHttpResult)?.StatusCode ?? 500;
        var value = (result as IValueHttpResult)?.Value;
        var failure = value is null ? JsonSerializer.SerializeToElement(new { error = "decision-refused" })
            : JsonSerializer.SerializeToElement(value, WireJson);
        var uncovered = failure.ValueKind == JsonValueKind.Object && failure.TryGetProperty("uncoveredPublication", out var sha)
            ? sha.GetString() : null;
        return Persist(receipt with
        {
            Status = httpStatus >= 500 ? "failed" : "refused",
            HttpStatus = httpStatus,
            Failure = failure,
            ResolvedAtUtc = clock.GetUtcNow(),
            UncoveredPublication = uncovered,
            ProofRoute = uncovered is null ? null
                : OperatorCandidateVerificationEndpoints.RecordPath(receipt.Intent.Project),
        });
    }

    private async Task<IResult> PersistApplied(DecisionDeskReceipt receipt, CancellationToken ct)
    {
        store.Save(receipt);
        return Reply(await journal.ProjectAsync(receipt, ct));
    }

    private IResult Persist(DecisionDeskReceipt receipt)
    {
        store.Save(receipt);
        return Reply(receipt);
    }

    private static IResult Reply(DecisionDeskReceipt receipt)
        => Results.Json(receipt, statusCode: receipt.Status is "pending-approval" or "recorded" ? 202 : receipt.HttpStatus);

    private ProjectRecord? Project(string? project)
        => project is null ? null : (projects.FindByIdOrDisplayName(project) ?? projects.FindByShortCode(project))
            is { Archived: false } registered ? registered : null;

    private bool CanRead(HttpContext context, ProjectRecord project)
        => ProjectAccessAuthorization.AllowsTasks(context, [project.Id], IamPermissions.ProjectRead, projects);

    private static IResult StaleEvidence()
        => Results.Json(new { error = "stale-decision-evidence" }, statusCode: StatusCodes.Status412PreconditionFailed);
}
