using AgentStudio.Operator;
using AgentStudio.Security;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-4743 (Owner decision 06.12.2026): archiving is a routine operation for
/// the operator role. An operator principal (an API token or an operator agent
/// session) archives a card with a written one-line reason when the archive
/// discards no work. A card whose delivery is not in the integration branch
/// stays with the Owner: the move is refused, and the request is recorded on
/// the card so the Owner confirms it there. People keep the existing path.
/// AGT-5016 (Owner decision 13.12.2026): a team member's occurrence session
/// archives by the same rule; overrides and acceptance stay with the Owner.
/// </summary>
public static class OperatorArchivePolicy
{
    public const string ReasonRequired = "archive-reason-required";
    public const string NeedsOwner = "archive-needs-owner";
    public const int MaxReasonLength = 500;

    /// <summary>
    /// The plain archive of an operator principal: an API token, an operator
    /// agent session, or a team member's occurrence session (AGT-5016), which
    /// carries an operator actor too. Overrides, recut archives, people and
    /// other service accounts keep their own rules.
    /// </summary>
    public static bool Applies(HttpContext context, MoveJobRequest request)
        => request.TargetState == TaskStates.Archive && !request.ArchiveOverride && request.DispatchRecutId is null
           && context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal account
           && (account.Operator is not null || account.Origin == ServiceAccountOrigins.ApiToken);

    /// <summary>
    /// A team member's occurrence session. It carries an operator actor (the
    /// team member and its session) but keeps the standing-grant
    /// path of the operator policy, so the access middleware admits its
    /// <c>card.archive</c> through <see cref="AdmitsTeamMemberArchive"/>.
    /// </summary>
    public static bool IsTeamMember(ServiceAccountPrincipal account)
        => account.Origin == ServiceAccountOrigins.TeamMember && account.Operator is not null;

    /// <summary>
    /// AGT-5016: a team member needs no standing grant for <c>card.archive</c>
    /// while the Owner keeps that operation at level <c>free</c>, as an
    /// operator token or session does (AGT-4747). The move handler then applies
    /// the reason rule and the delivery refusal of <see cref="Refusal"/>. At a
    /// raised level the team member keeps its grant path, which holds no
    /// archive, so the request is refused.
    /// </summary>
    public static bool AdmitsTeamMemberArchive(ServiceAccountPrincipal account, string? operationId, string? level)
        => IsTeamMember(account) && operationId == OperatorOperationIds.CardArchive
           && level == OperatorConfirmationLevels.Free;

    public static bool IsUsableReason(string? reason)
        => reason?.Trim() is { } text && CompletionContractPolicy.IsUsableReason(text)
           && text.Length <= MaxReasonLength && !text.Contains('\n') && !text.Contains('\r');

    /// <summary>
    /// True when archiving would discard delivered work that is not in the
    /// integration branch, or when that cannot be ruled out. It is the same
    /// delivery rule the lane guard applies to every archive.
    /// </summary>
    public static bool DiscardsDelivery(TaskInfo card, TaskIntegrationStatus status)
        => status.ReachUnavailable == true
           || !DeliveryLanePolicy.Decide(card.State, TaskStates.Archive,
               AcceptanceIntegrationPolicy.IsIntegrationRequired(card), status.Status).Allowed;

    /// <summary>The refusal of an operator archive, or null when it may run.</summary>
    internal static IResult? Refusal(HttpContext context, TaskInfo card, MoveJobRequest request, TimelineLog timeline,
        ILogger logger)
    {
        if (!IsUsableReason(request.Reason))
            return Results.BadRequest(new
            {
                error = ReasonRequired,
                message = $"Archiving needs a written one-line reason of {CompletionContractPolicy.MinimumOverrideReasonLength} "
                    + $"to {MaxReasonLength} characters. It is recorded on the card timeline and in the operator log.",
            });
        var status = context.RequestServices.GetRequiredService<TaskIntegrationStatusService>().BuildForCompletion(card);
        if (!DiscardsDelivery(card, status)) return null;
        var key = card.Key ?? card.Id;
        var requested = card.State == TaskStates.Completed && RecordRequest(context, card, request.Reason!.Trim(), status, timeline, logger);
        // AGT-4747: the refusal names the level and the switch of the archive override.
        var level = context.RequestServices.GetService<AccessSecurityStore>()?.OperatorConfirmationLevel(OperatorOperationIds.CardArchiveOverride)
            ?? OperatorConfirmationLevels.Click;
        return Results.Json(new
        {
            error = NeedsOwner,
            message = $"{key} has delivered work that is not in the integration branch ({status.Status ?? "unknown"}). "
                + "Archiving it would discard that work, so the Owner confirms it: "
                + OperatorConfirmationLevels.Describe(OperatorOperationIds.CardArchiveOverride, level) + " "
                + (requested
                    ? "The request is on the card: the Owner confirms it in the card detail or from the attention view."
                    : card.State == TaskStates.Completed
                        ? "Recording the request failed; submit it with studio-op archive --batch <items.json> for the Owner."
                        : "Integrate the delivery, or accept or send back the card first; the Owner can then confirm the archive."),
            integrationStatus = status.Status,
            requested,
            operation = OperatorOperationIds.CardArchiveOverride,
            level,
            levelSwitch = OperatorConfirmationLevels.Switch,
        }, statusCode: StatusCodes.Status409Conflict);
    }

    private static bool RecordRequest(HttpContext context, TaskInfo card, string reason, TaskIntegrationStatus status,
        TimelineLog timeline, ILogger logger)
    {
        var actor = TaskCrudEndpoints.OperatorActor(context);
        var request = new TaskArchiveRequest
        {
            RequestedBy = actor, Reason = reason, IntegrationStatus = status.Status,
            // The lane clock: enteredLaneAt is written from the wall clock, and OpenRequest compares the two.
            RequestedAt = DateTime.UtcNow,
        };
        if (!TaskJsonFile.UpdateField(card.FolderPath, "archiveRequest", request, logger)) return false;
        var scanner = context.RequestServices.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        scanner.PublishCoreFromKnownFolder(card.FolderPath);
        timeline.Append(card.FolderPath, TimelineEventKinds.ArchiveRequested, actor,
            $"Asked the Owner to archive this card: {reason}",
            details: new Dictionary<string, string>
            {
                ["reason"] = reason,
                ["integrationStatus"] = status.Status ?? "unknown",
            });
        return true;
    }

    /// <summary>The archive is on the card timeline already; the operator log names it beside the operator's other actions.</summary>
    internal static async Task LogAsync(HttpContext context, TaskInfo card, string reason, ILogger logger)
    {
        try
        {
            await context.RequestServices.GetRequiredService<OperatorCoordinationStore>().AppendAsync(
                TaskCrudEndpoints.OperatorActor(context),
                new OperatorLogRequest(card.ProjectName, "did", $"Archived {card.Key ?? card.Id}: {reason}",
                    [card.Key ?? card.TaskKey], []), CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The archive landed and its timeline row names actor and reason; a log failure must not undo it.
            logger.LogWarning(exception, "operator-archive-log-failed task={TaskKey}", card.TaskKey);
        }
    }

    /// <summary>
    /// The open request on a card, or null when there is none. The scanner
    /// drops a request made before the card entered its current lane.
    /// </summary>
    public static TaskArchiveRequest? OpenRequest(TaskInfo card)
        => card.State == TaskStates.Completed ? card.ArchiveRequest : null;
}
