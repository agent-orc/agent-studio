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
            var project = AddressedTaskProject(context);
            var card = scanner.FindCurrentJob(jobId, project?.WatchPath);
            if (card is null) return Results.NotFound();
            if (project is null && !ProjectAccessAuthorization.AllowsTasks(context, [card.ProjectName],
                    IamPermissions.ProjectCardsWrite, projects))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var owner = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                && human.User.Role == StudioRoles.Owner;
            var actor = OperatorEndpoints.Actor(context);
            // A lease nobody else holds takes nothing from a write in flight,
            // so it does not wait for the claim gate (AGT-5691).
            CardAttentionLease? lease;
            using (TaskSwitchTrace.Span("attention.write"))
                lease = store.Acquire(card.TaskKey, actor, owner: false);
            if (lease is not null) return Granted(lease);
            if (!owner)
                return Results.Conflict(new { error = "attention-held", holder = store.Current(card.TaskKey)?.Holder });

            // The Owner takes the card over from another holder. A write of
            // that holder which already passed its lease check ends first.
            using (TaskSwitchTrace.Span("lock.claim-gate"))
                await LeaseEndpoints.ClaimGate.WaitAsync(ct);
            try
            {
                using var write = TaskSwitchTrace.Span("attention.write");
                await store.OwnerActionAsync(card.TaskKey, project?.Id ?? card.ProjectName, actor, ct);
                return Granted(store.Acquire(card.TaskKey, actor, owner: true)!);
            }
            finally { LeaseEndpoints.ClaimGate.Release(); }

            // The card can move between its lookup and the lease, so the
            // revision comes from where the card is now.
            IResult Granted(CardAttentionLease granted)
                => scanner.FindCurrentJob(jobId, project?.WatchPath) is { } current
                    ? Results.Ok(new { lease = granted, revision = OperatorCoordinationStore.Revision(current.FolderPath) })
                    : Results.NotFound();
        }).RequirePermission(IamPermissions.ProjectCardsWrite)
            .WithTaskProjectAddress(IamPermissions.ProjectCardsWrite);
    }
}
