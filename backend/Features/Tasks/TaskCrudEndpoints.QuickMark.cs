using AgentStudio.Deploy;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

public static partial class TaskCrudEndpoints
{
    /// <summary>
    /// AGT-5565: marks a card as a quick change for Beta or Master, or removes
    /// the mark. Setting it also needs the right to deploy to the target; each
    /// change appends one timeline row.
    /// </summary>
    private static void MapQuickMark(RouteGroupBuilder group)
        => group.MapPut("/{jobId}/quick", (HttpContext context, string jobId, SetQuickMarkRequest request,
            TaskMutationService mutations, TaskScannerService scanner, QuickChangeService quick,
            AttemptAuthorityService attempts) =>
        {
            var target = request.Target;
            if (target is not null && !QuickMarkTargets.IsValid(target))
                return Results.BadRequest(new { error = "quick-target-invalid",
                    message = "Send target: \"beta\" or \"master\" to mark the card, or target: null to remove the mark." });
            var watchPath = AddressedTaskProject(context)?.WatchPath;
            if (scanner.FindJob(jobId, watchPath) is not { } card) return Results.NotFound();
            if (target is not null)
            {
                if (!MayDeployTo(context, card.ProjectName, target))
                    return Results.Json(new { error = "quick-deploy-right-required",
                        message = $"You may not deploy to {(target == QuickMarkTargets.Master ? "Master" : "Beta")}." },
                        statusCode: StatusCodes.Status403Forbidden);
                if (quick.Refusal(card, target) is { } refusal)
                    return Results.Conflict(new { error = "quick-refused", message = refusal });
            }
            return QuickMarkResult(context, mutations.SetQuickMark(jobId, watchPath, target, OperatorActor(context),
                current => attempts.GetTaskProjection(TaskIdentity.AuthorityKey(current)).CurrentRunAttempt
                    is { State: AttemptLifecycleState.Completed, ResultSha: not null },
                quick.CancelWaiting));
        }).WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);

    /// <summary>Without sign-in the middleware records no access, and the installation has no rights to check.</summary>
    internal static bool MayDeployTo(HttpContext context, string project, string target)
        => context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
            || (target == QuickMarkTargets.Master
                ? access.Allows(IamPermissions.EnvironmentProductionDeploy,
                    PermissionTarget.ForProject(project, IamEnvironments.Production))
                : access.Allows(IamPermissions.EnvironmentDeploy,
                    PermissionTarget.ForProject(project, IamEnvironments.Stage)));

    private static IResult QuickMarkResult(HttpContext context, QuickMarkOutcome outcome)
    {
        var card = outcome.Card;
        if (card is not null && outcome.Status is QuickMarkStatus.Done or QuickMarkStatus.Unchanged)
            context.Response.Headers.ETag = AgentStudio.Operator.OperatorCoordinationStore.Revision(card.FolderPath);
        return outcome.Status switch
        {
            QuickMarkStatus.Done or QuickMarkStatus.Unchanged => Results.Ok(new
            {
                key = card!.Key ?? card.Id,
                state = card.State,
                quick = outcome.Mark,
                changed = outcome.Status == QuickMarkStatus.Done,
            }),
            QuickMarkStatus.NotFound => Results.NotFound(),
            QuickMarkStatus.Busy => Results.Conflict(new { error = "card-quick-busy", message = outcome.Message }),
            QuickMarkStatus.Delivered => Results.Conflict(new { error = "card-delivered", message = outcome.Message }),
            _ => TaskWriteError(outcome.Write),
        };
    }
}
