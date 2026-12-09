namespace AgentStudio.Security;

/// <summary>
/// The confirmation levels API (Owner decision 06.12.2026, AGT-4747).
/// <list type="bullet">
/// <item><c>GET /api/auth/iam/operator-confirmation-levels</c>: every level-gated operation with its level (access.read).</item>
/// <item><c>PUT /api/auth/iam/operator-confirmation-levels/{operation}</c>: the Owner sets one level with a fresh step-up.</item>
/// <item><c>PUT /api/auth/iam/operator-confirmation-levels</c>: the Owner saves several levels with one fresh step-up (AGT-4748).</item>
/// <item><c>GET /api/operator/access</c>: the calling operator token or session, its roles and the levels.</item>
/// <item><c>GET /api/operator/approvals/{id}</c>: the caller's own approval request, so its CLI waits for the Owner.</item>
/// </list>
/// The <c>/api/auth/iam</c> routes stay Owner territory: no service account,
/// API token or operator session reaches them.
/// </summary>
public static class OperatorConfirmationLevelEndpoints
{
    public const string LevelsPath = "/operator-confirmation-levels";
    public const string AccessPath = "/api/operator/access";
    public const string OwnApprovalPath = "/api/operator/approvals/{id}";

    public static void MapOperatorConfirmationLevelOwnerEndpoints(this RouteGroupBuilder iam)
    {
        iam.MapGet(LevelsPath, (HttpContext context, AccessSecurityStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            IamEndpoints.Require(context, store, IamPermissions.AccessRead);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(store.ListOperatorConfirmationLevels());
        })).RequirePermission(IamPermissions.AccessRead);

        iam.MapPut(LevelsPath + "/{operation}", (string operation, SetOperatorConfirmationLevelRequest? request, HttpContext context,
            AccessSecurityStore store) => AccessSecurityEndpoints.Execute(() =>
        {
            var owner = RequireOwnerSession(context, store);
            return Results.Ok(store.SetOperatorConfirmationLevel(operation,
                request ?? new SetOperatorConfirmationLevelRequest(null, null), owner));
        })).RequirePermission(IamPermissions.AccessManage);

        iam.MapPut(LevelsPath, (SetOperatorConfirmationLevelsRequest? request, HttpContext context, AccessSecurityStore store) =>
            AccessSecurityEndpoints.Execute(() =>
            {
                var owner = RequireOwnerSession(context, store);
                return Results.Ok(store.SetOperatorConfirmationLevels(request ?? new SetOperatorConfirmationLevelsRequest(null, null), owner));
            })).RequirePermission(IamPermissions.AccessManage);
    }

    private static HumanPrincipal RequireOwnerSession(HttpContext context, AccessSecurityStore store)
    {
        // A bearer principal never changes a level, even if a route floor in front of this one were lifted.
        if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null)
            throw new SecurityOperationException(403, "human-session-required",
                "Only the Owner's Studio session changes a confirmation level.");
        IamEndpoints.Require(context, store, IamPermissions.AccessManage);
        return AccessSecurityEndpoints.RequireHuman(context, store);
    }

    public static void MapOperatorConfirmationLevelEndpoints(this WebApplication app)
    {
        app.MapGet(AccessPath, (HttpContext context, AccessSecurityStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal principal)
                return Results.Ok(store.OperatorAccess(principal));
            var actor = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                ? AgentStudio.Shared.TimelineActors.Human(human.User.Id) : "local";
            return Results.Ok(new OperatorAccessView(actor, actor == "local" ? "local" : "user", null, [],
                store.ListOperatorConfirmationLevels(), OperatorConfirmationLevels.Switch));
        }).RequirePermission(IamPermissions.WorkspaceRead);

        app.MapGet(OwnApprovalPath, (string id, HttpContext context, AccessSecurityStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not ServiceAccountPrincipal principal)
                return Results.Json(new { error = "operator-principal-required", message = "Only the requesting operator reads its approval request here." },
                    statusCode: StatusCodes.Status403Forbidden);
            var approval = store.OwnOperatorApproval(id, principal.AccountId, principal.Operator?.SessionId ?? principal.TokenId);
            return approval is null
                ? Results.NotFound(new { error = OperatorApprovalReasons.NotFound, message = "No approval with this id belongs to this operator token or session." })
                : Results.Ok(approval with
                {
                    Link = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}{approval.Link}",
                });
        }).RequirePermission(IamPermissions.WorkspaceRead);
    }
}
