using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

public static class TaskAttentionEndpoints
{
    public static void MapTaskAttentionEndpoints(this RouteGroupBuilder group)
    {
        group.MapPost("/{jobId}/attention", async (string jobId, HttpContext context, TaskScannerService scanner,
            ProjectRegistry projects, OperatorCoordinationStore store, CancellationToken ct) =>
        {
            using (TaskSwitchTrace.Span("lock.claim-gate"))
                await LeaseEndpoints.ClaimGate.WaitAsync(ct);
            try
            {
                var project = AddressedTaskProject(context);
                var card = scanner.FindJob(jobId, project?.WatchPath);
                if (card is null) return Results.NotFound();
                if (project is null && !ProjectAccessAuthorization.AllowsTasks(context, [card.ProjectName],
                        IamPermissions.ProjectCardsWrite, projects))
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var owner = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                    && human.User.Role == StudioRoles.Owner;
                var actor = OperatorEndpoints.Actor(context);
                using var write = TaskSwitchTrace.Span("attention.write");
                if (owner) await store.OwnerActionAsync(card.TaskKey, project?.Id ?? card.ProjectName, actor, ct);
                var lease = store.Acquire(card.TaskKey, actor, owner);
                return lease is null
                    ? Results.Conflict(new { error = "attention-held", holder = store.Current(card.TaskKey)?.Holder })
                    : Results.Ok(new { lease, revision = OperatorCoordinationStore.Revision(card.FolderPath) });
            }
            finally { LeaseEndpoints.ClaimGate.Release(); }
        }).RequirePermission(IamPermissions.ProjectCardsWrite)
            .WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);
    }
}
