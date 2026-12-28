using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>Body of the owner lift. <see cref="RunId"/> defaults to the latest red receipt.</summary>
public sealed record PostMergeStopLiftRequest(string? Reason, string? RunId = null);

public sealed record PostMergeFreshRunBody(string? Reason);

/// <summary>
/// AGT-4760: the owner's way out of a develop stop that an environment fault caused, and the
/// owner or operator request to measure the current tip again.
/// </summary>
public static class PostMergeStopEndpoints
{
    public const string LiftRoute = "/api/projects/{project}/develop-check/lift-environment-stop";
    public const string FreshRunRoute = "/api/projects/{project}/develop-check/fresh-run";

    public static string LiftPath(string project)
        => LiftRoute.Replace("{project}", Uri.EscapeDataString(project), StringComparison.Ordinal);

    public static void MapPostMergeStopEndpoints(this WebApplication app)
    {
        app.MapPost(LiftRoute, (string project, PostMergeStopLiftRequest request, HttpContext context,
            ProjectRegistry registry, PostMergeIncidentService incidents, AccessSecurityStore security,
            ControlPlaneAuditLog audit) =>
        {
            var record = Find(registry, project);
            if (record is null) return Results.NotFound();
            if (Reason(request.Reason) is not { } reason || request.RunId is { Length: > 80 })
                return Results.BadRequest(new { error = "invalid-lift", message = "A reason of at most 500 characters is required." });
            // Owner in Studio with a fresh second factor, or an operator request the Owner approved (T2).
            var policy = context.Items[AccessSecurityMiddleware.OperatorPolicyItem] as OperatorPolicyDecision;
            string? approvedBy;
            string? approvalId = null;
            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null)
            {
                if (policy is not { Admitted: true, ApprovedBy: { } by, ApprovalId: { } redeemed,
                        Operation.Id: OperatorOperationIds.PostMergeStopLift }
                    || context.Items[AccessSecurityMiddleware.OperatorApprovalItem] as string != redeemed)
                    return Refused(403, "owner-approval-required",
                        "Only the Owner lifts a develop stop. An operator request needs the Owner's approval of this exact request.");
                approvedBy = by;
                approvalId = redeemed;
            }
            else if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
            {
                try { security.ConsumeOwnerStepUp(human, StepUpActions.DevelopStopLift, "Verify a second factor before lifting a develop stop."); }
                catch (SecurityOperationException error) { return Refused(error.Status, error.Code, error.Message); }
                approvedBy = human.User.Id;
            }
            else if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is null)
                approvedBy = "owner"; // Local profile: the signed-in desktop user is the Owner.
            else return Refused(403, "owner-required", "Only the Owner lifts a develop stop.");

            var actor = AccessSecurityMiddleware.ActorId(context, "owner");
            var (lift, refusal) = incidents.LiftEnvironmentStop(record, request.RunId, actor, reason, approvedBy, approvalId);
            if (lift is null)
                return Refused(refusal == "run-not-found" ? 404 : 409, refusal!, refusal switch
                {
                    "develop-not-stopped" => "Develop is not stopped.",
                    "run-not-red" => "Only a red receipt can be marked as an environment fault.",
                    "newer-red-receipt" => "A newer red receipt holds the stop; lift that one.",
                    _ => "The red receipt was not found.",
                });
            audit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, actor,
                OperatorOperationIds.PostMergeStopLift, "lifted", record.Id,
                Details: new { project = record.Id, runId = lift.RunId, tip = lift.TipSha, lineStop = lift.LineStop,
                    reason, approvedBy, approvalId, resolvedIncidents = lift.ResolvedIncidents }));
            return Results.Ok(lift);
        }).RequirePermission(IamPermissions.ProjectRunsOperate);

        app.MapPost(FreshRunRoute, (string project, PostMergeFreshRunBody request, HttpContext context,
            ProjectRegistry registry, PostMergeRunStore store, TimeProvider clock, ControlPlaneAuditLog audit) =>
        {
            var record = Find(registry, project);
            if (record is null) return Results.NotFound();
            if (Reason(request.Reason) is not { } reason)
                return Results.BadRequest(new { error = "invalid-fresh-run", message = "A reason of at most 500 characters is required." });
            // Hosts measure; they never ask for their own repeat.
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not null)
                return Refused(403, "owner-or-operator-required", "Only the Owner or an operator requests a fresh run.");
            var actor = AccessSecurityMiddleware.ActorId(context, "owner");
            PostMergeProjectState state;
            try { state = store.RequestFreshRun(record.Id, actor, reason, clock.GetUtcNow()); }
            catch (InvalidOperationException error) { return Refused(409, "no-develop-tip", error.Message); }
            audit.Append(new ControlPlaneAuditRecord(ControlPlaneAuditStreams.Operator, actor,
                OperatorOperationIds.GateRerun, "fresh-run-requested", record.Id,
                Details: new { project = record.Id, tip = state.FreshRun!.TipSha, reason }));
            return Results.Ok(state.FreshRun);
        }).RequirePermission(IamPermissions.ProjectRunsOperate);
    }

    private static ProjectRecord? Find(ProjectRegistry registry, string project)
        => (registry.FindByIdOrDisplayName(project) ?? registry.FindByShortCode(project)) is { Archived: false } record
            ? record : null;

    private static string? Reason(string? reason)
        => reason?.Trim() is { Length: > 0 and <= 500 } text ? text : null;

    private static IResult Refused(int status, string code, string message)
        => Results.Json(new { error = code, message }, statusCode: status);
}
