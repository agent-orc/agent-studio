using AgentStudio.Security;

namespace AgentStudio.Diagnostics;

/// <summary>
/// The Owner's route usage report (AGT-4739): counts per route and caller
/// class, the routes without any call since the earliest data point, and the
/// studio-op and v1 alias marks. Under <c>/api/auth/audit</c>, so no service
/// account, API token or operator session reads it; the handler also requires
/// a signed-in Owner. Read only; nothing here changes a count.
/// </summary>
public static class RouteUsageEndpoints
{
    public const string ReportPath = "/api/auth/audit/route-usage";
    public const string CsvPath = "/api/auth/audit/route-usage.csv";

    public static void MapRouteUsageEndpoints(this WebApplication app)
    {
        app.MapGet(ReportPath, (HttpContext context, AccessSecurityStore store, RouteUsageReportBuilder reports, bool? unusedOnly)
            => AccessSecurityEndpoints.Execute(() =>
            {
                RequireOwner(context, store);
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(reports.Build(unusedOnly == true));
            }));

        app.MapGet(CsvPath, (HttpContext context, AccessSecurityStore store, RouteUsageReportBuilder reports, bool? unusedOnly)
            => AccessSecurityEndpoints.Execute(() =>
            {
                RequireOwner(context, store);
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers.ContentDisposition = "attachment; filename=\"route-usage.csv\"";
                return Results.Text(RouteUsageReportBuilder.Csv(reports.Build(unusedOnly == true)), "text/csv; charset=utf-8");
            }));
    }

    private static void RequireOwner(HttpContext context, AccessSecurityStore store)
    {
        if (context.Items.ContainsKey(AccessSecurityMiddleware.ServiceAccountPrincipalItem))
            throw new SecurityOperationException(403, "owner-required", "Owner role is required.");
        var owner = AccessSecurityEndpoints.RequireHuman(context, store);
        if (owner.User.Role != StudioRoles.Owner)
            throw new SecurityOperationException(403, "owner-required", "Owner role is required.");
    }
}
