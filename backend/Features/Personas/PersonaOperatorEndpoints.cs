using AgentStudio.Security;

namespace AgentStudio.Personas;

internal sealed record PersonaSteeringChangePreview(string ProjectId, string Area, string Confirmation);

internal sealed record PersonaOperatorChangeRequest(string? Action, string? Reason = null,
    PersonaAttributesOverrideV1? Attributes = null, PersonaSteeringChangePreview? Steering = null);

internal static class PersonaOperatorEndpoints
{
    internal static void Map(RouteGroupBuilder personas)
    {
        personas.MapGet("/steering/operator-activation-preview", (string id, PersonaActivationStore store) =>
            AccessSecurityEndpoints.Execute(() => Results.Ok(new { steering = store.PreviewOperatorSteering(id) })))
            .RequirePermission(IamPermissions.WorkspaceOperate);

        personas.MapPost("/{personaId}/change-requests", Apply)
            .RequirePermission(IamPermissions.WorkspaceOperate);
    }

    private static IResult Apply(string id, string personaId, PersonaOperatorChangeRequest request, HttpContext context,
        PersonaActivationStore store) => AccessSecurityEndpoints.Execute(() =>
    {
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not ServiceAccountPrincipal
                { Origin: ServiceAccountOrigins.ApiToken or ServiceAccountOrigins.OperatorAgent } ||
            context.Items[AccessSecurityMiddleware.OperatorPolicyItem] is not OperatorPolicyDecision
                { Admitted: true, ApprovedBy: { } ownerId, ApprovalId: { } redeemed,
                    Operation.Id: OperatorOperationIds.PersonaChangeRequest } ||
            context.Items[AccessSecurityMiddleware.OperatorApprovalItem] as string != redeemed)
            return Results.Json(new { error = "owner-approval-required",
                message = "A persona change request needs the Owner's approval of this exact request." }, statusCode: 403);

        return Results.Ok(store.ApplyApprovedChange(id, personaId, request, ownerId));
    });
}
