using AgentStudio.Git;
using AgentStudio.Security;
using Microsoft.AspNetCore.Routing;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Counts every request by route template, method, status class and caller
/// class (AGT-4739). It runs right after routing, so the template comes from
/// the selected endpoint, including the legacy handler a
/// <c>StudioV1LegacyRouteAlias</c> rewrite reached. The caller class is read
/// after the rest of the pipeline ran, once the access middleware has
/// established the principal. Nothing from the path values, the query, the
/// body or the principal's identity is stored.
/// </summary>
public sealed class RouteUsageMiddleware(RequestDelegate next, RouteUsageStore store, ILogger<RouteUsageMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var template = context.GetEndpoint() is RouteEndpoint endpoint
            ? GitReadRouteKey.Template(endpoint)
            : Counted(context.Request.Path) ? RouteUsageStore.UnmatchedTemplate : null;
        if (template is null)
        {
            await next(context);
            return;
        }
        var faulted = false;
        try { await next(context); }
        catch
        {
            faulted = true;
            throw;
        }
        finally
        {
            try
            {
                var status = faulted ? StatusCodes.Status500InternalServerError : context.Response.StatusCode;
                store.Record(context.Request.Method, template, RouteUsageCallerClassifier.Classify(context, status), status,
                    context.Items.ContainsKey(AgentStudio.Host.StudioV1LegacyRouteAlias.OriginalPathItem));
            }
            catch (Exception error)
            {
                // Counting must never fail a request.
                logger.LogWarning(error, "route_usage_record_failed template={Template}", template);
            }
        }
    }

    private static bool Counted(PathString path)
        => path.StartsWithSegments("/api") || path.StartsWithSegments("/hubs");
}

/// <summary>Derives the <see cref="RouteUsageCallerClasses"/> value of a finished request.</summary>
public static class RouteUsageCallerClassifier
{
    /// <summary><c>X-Client-Id</c> values the operator tools send.</summary>
    public static readonly IReadOnlySet<string> OperatorClientIds =
        new HashSet<string>(["operator-session", "studio-op"], StringComparer.OrdinalIgnoreCase);

    public static string Classify(HttpContext context, int status)
    {
        var account = context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] as ServiceAccountPrincipal;
        if (account?.Operator is not null) return RouteUsageCallerClasses.OperatorTool;
        var clientId = context.Request.Headers["X-Client-Id"].FirstOrDefault()?.Trim();
        if (clientId is not null && OperatorClientIds.Contains(clientId)) return RouteUsageCallerClasses.OperatorTool;
        var bearer = Bearer(context.Request.Headers.Authorization.FirstOrDefault());
        // The operator batch, renew and status routes check the session bearer themselves.
        if (bearer?.StartsWith(AccessSecurityStore.OperatorSessionTokenPrefix + ".", StringComparison.Ordinal) == true)
            return RouteUsageCallerClasses.OperatorTool;
        if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal) return RouteUsageCallerClasses.Runner;
        // An API token also carries a projected human principal; the token decides.
        if (account is not null) return RouteUsageCallerClasses.Token;
        if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal) return RouteUsageCallerClasses.Browser;
        if (status >= 400) return RouteUsageCallerClasses.Unauthenticated;
        // Deploy reporter, telemetry ingest and quota admission bearers are checked by their handlers.
        if (bearer is not null) return RouteUsageCallerClasses.Token;
        // The local profile establishes no principal; a handler reads the session cookie itself.
        return context.Request.Cookies.ContainsKey(AccessSecurityStore.SessionCookieName)
               || context.Request.Cookies.ContainsKey(AccessSecurityStore.InsecureSessionCookieName)
            ? RouteUsageCallerClasses.Browser
            : RouteUsageCallerClasses.Unauthenticated;
    }

    private static string? Bearer(string? header)
        => header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
           && header[7..].Trim() is { Length: > 0 } value ? value : null;
}
