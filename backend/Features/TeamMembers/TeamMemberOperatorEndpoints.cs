using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal sealed record TeamMemberSteeringChangePreview(string ProjectId, string Area, string Confirmation);

internal sealed record TeamMemberOperatorChangeRequest(string? Action, string? Reason = null,
    TeamMemberAttributesOverrideV1? Attributes = null, TeamMemberSteeringChangePreview? Steering = null);

internal static class TeamMemberOperatorEndpoints
{
    internal static void Map(RouteGroupBuilder teamMembers)
    {
        teamMembers.MapGet("/steering/operator-activation-preview", (string id, TeamMemberActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(new { steering = store.PreviewOperatorSteering(id) })))
            .RequirePermission(IamPermissions.WorkspaceOperate);

        teamMembers.MapPost("/{teamMemberId}/change-requests", Apply)
            .RequirePermission(IamPermissions.WorkspaceOperate);
    }

    private static IResult Apply(string id, string teamMemberId, TeamMemberOperatorChangeRequest request, HttpContext context,
        TeamMemberActivationStore store) => AccessSecurityEndpoints.Execute(() =>
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not ServiceAccountPrincipal
                { Origin: ServiceAccountOrigins.ApiToken or ServiceAccountOrigins.OperatorAgent } ||
            context.Items[AccessSecurityMiddleware.OperatorPolicyItem] is not OperatorPolicyDecision
                { Admitted: true, ApprovedBy: { } ownerId, ApprovalId: { } redeemed,
                    Operation.Id: OperatorOperationIds.TeamMemberChangeRequest } ||
            context.Items[AccessSecurityMiddleware.OperatorApprovalItem] as string != redeemed)
            return Results.Json(new { error = "owner-approval-required",
                message = "A team member change request needs the Owner's approval of this exact request." }, statusCode: 403);

        return Results.Ok(store.ApplyApprovedChange(id, teamMemberId, request, ownerId));
    });
}
