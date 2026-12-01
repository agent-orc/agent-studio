using AgentStudio.Prompts;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>
/// The Human Review decision (AGT-3670): accept a delivered card, or send it
/// back to Ready with a note that becomes the next run's follow-up prompt.
/// Both routes declare <see cref="IamPermissions.ProjectCardsReview"/>, the one
/// write the Reviewer role holds, so a reviewer decides the review and nothing
/// else. Each decision lands on the card timeline and in the control-plane
/// audit with the deciding person as actor.
/// </summary>
public static class HumanReviewDecisionEndpoints
{
    public const int MaxNoteLength = 4000;
    public const string AcceptOperation = "card.review.accept";
    public const string SendBackOperation = "card.review.send-back";
    public const string SendBackReason = "human-review-send-back";

    public static void MapHumanReviewDecisionEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/{jobId}/human-review/accept", (string jobId, string? project, string? watchPath,
            HumanReviewDecisionRequest? request, HttpContext context, AgentStudio.Registry.ProjectRegistry projects,
            CancellationToken ct) =>
            AcceptAsync(jobId, ResolveWatchPath(projects, project, watchPath), request?.Note, context, ct))
            .RequirePermission(IamPermissions.ProjectCardsReview)
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        group.MapPost("/{jobId}/human-review/send-back", (string jobId, string? project, string? watchPath,
            HumanReviewDecisionRequest? request, HttpContext context, AgentStudio.Registry.ProjectRegistry projects,
            CancellationToken ct) =>
            SendBackAsync(jobId, ResolveWatchPath(projects, project, watchPath), request?.Note, context, ct))
            .RequirePermission(IamPermissions.ProjectCardsReview)
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
    }

    internal static async Task<IResult> AcceptAsync(string jobId, string? watchPath, string? note,
        HttpContext context, CancellationToken ct, Func<TaskInfo, Task<IResult?>>? beforeMove = null,
        string? operationId = null, Func<TaskInfo, string?>? compareCompletion = null)
    {
        note = note?.Trim();
        if (note?.Length > MaxNoteLength) return NoteTooLong();
        var services = context.RequestServices;
        var scanner = services.GetRequiredService<TaskScannerService>();
        var timeline = services.GetRequiredService<TimelineLog>();
        var card = scanner.FindJob(jobId, watchPath);
        if (card is null) return Results.NotFound();
        if (card.State != TaskStates.HumanReview) return NotInHumanReview(card.State);

        var moved = await TaskCrudEndpoints.MoveOperatorWithRunIntentAsync(jobId, watchPath,
            new MoveJobRequest { TargetState = TaskStates.Completed, Reason = string.IsNullOrEmpty(note) ? null : note },
            context, services.GetRequiredService<TaskTransitionService>(), scanner,
            services.GetRequiredService<RunLeaseService>(), services.GetRequiredService<AttemptAuthorityService>(),
            timeline, services.GetRequiredService<AgentStudio.Pipeline.BatchIsolationGuard>(), ct,
            expectedState: TaskStates.HumanReview, beforeMove: beforeMove, operationId: operationId,
            compareCompletion: compareCompletion);
        if (moved is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK }) return moved;

        var folder = scanner.FindJob(jobId, watchPath)?.FolderPath ?? card.FolderPath;
        var reviewer = Reviewer(context);
        Record(timeline, services.GetRequiredService<AccessSecurityStore>(), folder, card, reviewer, "accept",
            AcceptOperation, "accepted",
            string.IsNullOrEmpty(note) ? $"{reviewer.Name} accepted the delivery." : $"{reviewer.Name} accepted the delivery: {note}",
            note, operationId);
        return Results.Ok(new HumanReviewDecisionResponse("accept", TaskStates.Completed, null));
    }

    internal static async Task<IResult> SendBackAsync(string jobId, string? watchPath, string? note,
        HttpContext context, CancellationToken ct, Func<TaskInfo, Task<IResult?>>? beforeContinue = null,
        string? operationId = null, Func<TaskInfo, HumanReviewDecisionResponse, Task>? afterContinue = null)
    {
        note = note?.Trim();
        if (string.IsNullOrEmpty(note))
            return Results.BadRequest(new { error = "note-required", message = "Write what the next run should change." });
        if (note.Length > MaxNoteLength) return NoteTooLong();

        var services = context.RequestServices;
        var scanner = services.GetRequiredService<TaskScannerService>();
        var orchestration = services.GetRequiredService<MonolithOrchestrationStore>();
        var reviewer = Reviewer(context);
        // From Human Review the follow-up is saved for pickup without starting a process.
        await LeaseEndpoints.ClaimGate.WaitAsync(ct);
        try
        {
            var card = scanner.FindJob(jobId, watchPath);
            if (card is null) return Results.NotFound();
            if (beforeContinue is not null && await beforeContinue(card) is { } refusal) return refusal;
            if (card.State != TaskStates.HumanReview) return NotInHumanReview(card.State);
            if (services.GetRequiredService<AgentStudio.Pipeline.BatchIsolationGuard>().Find(card) is { } isolating)
                return Results.Json(AgentStudio.Pipeline.BatchIsolationGuardPolicy.Body(isolating),
                    statusCode: StatusCodes.Status409Conflict);
            var openDecisions = orchestration.OpenLaneDecisionIds(card.ProjectName, card.Id);
            ContinueJobResponse queued;
            try
            {
                queued = await services.GetRequiredService<TaskRunnerService>().ContinueJobAsync(jobId,
                    FollowUpPrompt(reviewer.Name, note), watchPath, mode: ContinueModes.Continue,
                    author: reviewer.TimelineActor, ct: ct, reason: SendBackReason, triggeredBy: reviewer.Id,
                    operationId: operationId);
            }
            catch (TaskOperationException ex)
            {
                return Results.Json(new { error = ex.Code ?? "send-back-refused", message = ex.Message },
                    statusCode: ex.Status);
            }
            var current = scanner.FindJob(jobId, watchPath);
            var response = new HumanReviewDecisionResponse("send-back", current?.State ?? TaskStates.Ready, queued.Status);
            if (afterContinue is not null)
                await afterContinue(current ?? card, response);
            else
                await CompleteSendBackAsync(services.GetRequiredService<TimelineLog>(),
                    services.GetRequiredService<AccessSecurityStore>(), orchestration, current ?? card, card.Id,
                    openDecisions, current?.State, reviewer, note, operationId, ct);
            return Results.Ok(response);
        }
        finally { LeaseEndpoints.ClaimGate.Release(); }
    }

    internal static async Task CompleteSendBackAsync(TimelineLog timeline, AccessSecurityStore security,
        MonolithOrchestrationStore orchestration, TaskInfo card, string sourceTaskId, IReadOnlyList<string> openDecisions,
        string? observedLane, ReviewerIdentity reviewer, string note, string? operationId, CancellationToken ct)
    {
        if (observedLane is not null)
            await orchestration.SupersedeRunsAsync(card.ProjectName, sourceTaskId, openDecisions, observedLane,
                SendBackReason, ct);
        Record(timeline, security, card.FolderPath, card, reviewer, "send-back", SendBackOperation, "sent-back",
            $"{reviewer.Name} sent the card back: {note}", note, operationId);
    }

    /// <summary>The follow-up the next run receives; the reviewer's note is quoted unchanged.</summary>
    public static string FollowUpPrompt(string reviewer, string note)
        => $"{reviewer} reviewed this delivery in Human Review and sent the card back with this note:"
            + PromptText.NewLine + PromptText.NewLine
            + string.Join(PromptText.NewLine, note.Split('\n').Select(line => "> " + line.TrimEnd('\r')))
            + PromptText.NewLine + PromptText.NewLine
            + "Address the note in this run, then deliver again.";

    private static void Record(TimelineLog timeline, AccessSecurityStore security, string folder, TaskInfo card,
        ReviewerIdentity reviewer, string decision, string operation, string outcome, string summary, string? note, string? operationId)
    {
        var details = new Dictionary<string, string> { ["decision"] = decision, ["reviewer"] = reviewer.Name };
        if (!string.IsNullOrEmpty(note)) details["note"] = note;
        if (operationId is not null) details["operationId"] = operationId;
        var recoverable = operation == SendBackOperation && operationId is not null;
        if (!recoverable || !timeline.ReadAll(folder).Any(row => row.Kind == TimelineEventKinds.HumanReviewDecided
            && row.Details?.GetValueOrDefault("operationId") == operationId))
        {
            if (!timeline.Append(folder, TimelineEventKinds.HumanReviewDecided, reviewer.TimelineActor, summary,
                    details: details) && recoverable)
                throw new IOException("The send-back decision could not be recorded in the timeline.");
        }
        if (recoverable && security.ControlPlaneAudit.ReadNewest(entry => entry.Operation == operation
            && entry.Details is { ValueKind: System.Text.Json.JsonValueKind.Object } auditDetails
            && auditDetails.TryGetProperty("operationId", out var id) && id.GetString() == operationId, 1).Count != 0)
            return;
        security.ControlPlaneAudit.Append(new ControlPlaneAuditRecord(
            ControlPlaneAuditStreams.Review, reviewer.AuditActor, operation, outcome,
            Target: $"project:{card.ProjectName}/task:{card.Key ?? card.Id}",
            ParameterDigest: string.IsNullOrEmpty(note) ? null : ControlPlaneAuditLog.Sha256Hex(note),
            Details: new { decision, taskKey = card.Key ?? card.Id, project = card.ProjectName, reviewer = reviewer.Name,
                noteLength = note?.Length ?? 0, operationId }));
    }

    /// <summary>
    /// The deciding person. The timeline shows the display name, as every
    /// operator move does; the audit names the stable user id.
    /// </summary>
    internal static ReviewerIdentity Reviewer(HttpContext context)
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not ServiceAccountPrincipal
            && context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
            return new(human.User.Id, human.User.DisplayName, TimelineActors.Human(human.User.DisplayName),
                TimelineActors.Human(human.User.Id));
        var actor = TaskCrudEndpoints.OperatorActor(context);
        var name = TimelineActors.IsHuman(actor) ? actor["human:".Length..] : actor;
        return new(name, string.IsNullOrWhiteSpace(name) ? "The operator" : name, actor, actor, OperatorActorScope.Current);
    }

    private static IResult NotInHumanReview(string state) => Results.Json(new
    {
        error = "not-in-human-review",
        message = "Only a card in Human Review can be accepted or sent back.",
        state,
    }, statusCode: StatusCodes.Status409Conflict);

    private static IResult NoteTooLong() => Results.BadRequest(new
    {
        error = "note-too-long",
        message = $"Keep the note under {MaxNoteLength} characters.",
    });

    internal sealed record ReviewerIdentity(string Id, string Name, string TimelineActor, string AuditActor,
        OperatorActor? Operator = null);
}

public sealed record HumanReviewDecisionRequest(string? Note);

/// <summary><paramref name="FollowUp"/> is the queued follow-up status of a send back (queued or saved).</summary>
public sealed record HumanReviewDecisionResponse(string Decision, string State, string? FollowUp);
