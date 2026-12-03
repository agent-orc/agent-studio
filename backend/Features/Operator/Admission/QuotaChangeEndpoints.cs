using AgentStudio.Security;

namespace AgentStudio.Operator;

internal static class QuotaChangeEndpoints
{
    internal static void MapQuotaChanges(this RouteGroupBuilder cli)
    {
        var routes = cli.MapGroup("/quota/changes").RequirePermission(IamPermissions.WorkspaceSettingsWrite)
            .WithMetadata(new LocalOperationEffectMetadata());
        routes.MapPost("", (HttpContext context, QuotaChangeInput request, QuotaChangeAdapter adapter) =>
            Owner(context, actor => Results.Ok(adapter.Preview(request, actor))));

        routes.MapGet("/restore-requests", (HttpContext context, QuotaChangeAdapter adapter) =>
            Owner(context, _ => Results.Ok(adapter.RestoreRequests())));

        routes.MapGet("/{id:guid}", (HttpContext context, Guid id, QuotaChangeAdapter adapter) =>
            Owner(context, _ => Results.Ok(adapter.Read(id))));

        routes.MapPost("/{id:guid}/restore", (HttpContext context, Guid id, QuotaRestoreInput request, QuotaChangeAdapter adapter) =>
            Owner(context, actor =>
            {
                var receipt = adapter.PreviewRestore(id, request, actor);
                return Results.Json(receipt, statusCode: receipt.Request.Plan.Id == id && receipt.RestoredBy is null ? 409 : 200);
            }));

        routes.MapPost("/{id:guid}/acknowledge", (HttpContext context, Guid id, QuotaChangeAcknowledgement acknowledgement,
            QuotaChangeAdapter adapter) => Owner(context, actor =>
            {
                var receipt = adapter.Acknowledge(id, acknowledgement, actor);
                return Results.Json(receipt, statusCode: receipt.Request.Plan.Id == id ? 200 : 409);
            }));
    }

    private static async Task<IResult> Owner(HttpContext context, Func<string, IResult> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        var config = context.RequestServices.GetRequiredService<IConfiguration>();
        try
        {
            if (SecurityProfiles.IsLocal(config) && ConnectionPeer.IsDirectLoopback(context))
                return action("local-installation-operator");

            if (context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is not null
                || context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal owner)
                return Results.Json(new { error = "installation-owner-required" }, statusCode: 403);

            var authority = context.RequestServices.GetRequiredService<OperatorFamilyAuthority>();
            return await authority.CommitAsync<IResult>(() =>
            {
                authority.RequireOwner(owner);
                return null;
            }, () => Task.FromResult(action(owner.User.Id)),
                Results.Json(new { error = "authority-changed" }, statusCode: 409), context.RequestAborted);
        }
        catch (OperatorAdmissionException error)
        {
            return Results.Json(new { error = error.Code }, statusCode: error.Status);
        }
        catch (SecurityOperationException error)
        {
            return Results.Json(new { error = error.Code }, statusCode: error.Status);
        }
    }
}
