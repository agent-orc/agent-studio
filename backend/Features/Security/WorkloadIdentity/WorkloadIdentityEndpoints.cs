using System.Net.Http.Headers;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

internal static class WorkloadIdentityEndpoints
{
    internal const string IssuePath = "/api/runner/workload-identity/token";

    // AccessSecurityMiddleware delegates these selected routes to their own
    // service authentication and audit boundary.
    private sealed class OwnAccessBoundary;

    internal static bool OwnsAccess(HttpContext context)
        => context.GetEndpoint()?.Metadata.GetMetadata<OwnAccessBoundary>() is not null;

    internal static IServiceCollection AddWorkloadIdentity(this IServiceCollection services)
    {
        services.AddSingleton(sp => WorkloadIdentityOptions.Read(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<IWorkloadSigner, FileWorkloadSigner>();
        services.AddSingleton<WorkloadIdentityBinding>();
        services.AddSingleton<WorkloadIdentityIssuer>();
        services.AddHostedService<WorkloadKeyRotation>();
        return services;
    }

    internal static void MapWorkloadIdentityEndpoints(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<WorkloadIdentityOptions>();
        app.MapPost(IssuePath, IssueAsync)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new OwnAccessBoundary());
        app.MapPost(SshDeployCredentials.IssuePath, SshDeployCertificateEndpoint.IssueAsync)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new OwnAccessBoundary());

        if (options.Issuer is null) return;
        var routes = app.MapGroup(options.PathPrefix)
            .RequirePermission(IamPermissions.Anonymous)
            .WithMetadata(new OwnAccessBoundary());

        routes.MapGet(WorkloadIdentityOptions.DiscoverySuffix, (HttpContext context) => Metadata(context, app.Configuration,
            () => Results.Ok(new
            {
                issuer = options.Issuer,
                jwks_uri = options.Issuer + WorkloadIdentityOptions.JwksSuffix,
                subject_types_supported = new[] { "public" },
                id_token_signing_alg_values_supported = new[] { FileWorkloadSigner.Algorithm }
            })));

        routes.MapGet(WorkloadIdentityOptions.JwksSuffix, (HttpContext context, IWorkloadSigner signer) =>
            Metadata(context, app.Configuration, () => Results.Ok(new { keys = signer.GetPublicKeys() })));
    }

    private static IResult Metadata(HttpContext context, IConfiguration configuration, Func<IResult> response)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RequiresHttps(context, configuration))
            return Results.Json(new { error = "https-required" }, statusCode: StatusCodes.Status426UpgradeRequired);
        try { return response(); }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
        {
            return Results.Json(new { error = "issuer-unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> IssueAsync(HttpContext context, AccessSecurityStore security,
        WorkloadIdentityIssuer issuer, IConfiguration configuration, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (RequiresHttps(context, configuration))
            return issuer.Refuse(null, "https-required", StatusCodes.Status426UpgradeRequired);
        if (SecurityProfiles.IsPublicDemo(configuration))
            return issuer.Refuse(null, "issuer-disabled", StatusCodes.Status503ServiceUnavailable);
        var runner = AuthenticateRunner(context, security);
        if (runner is null) return issuer.Refuse(null, "runner-authentication-required", StatusCodes.Status401Unauthorized);
        if (!context.Request.HasJsonContentType())
            return issuer.Refuse(runner, "workload-invalid", StatusCodes.Status400BadRequest);

        WorkloadIdentityRequest? request;
        try { request = await context.Request.ReadFromJsonAsync<WorkloadIdentityRequest>(ct); }
        catch (JsonException)
        {
            return issuer.Refuse(runner, "workload-invalid", StatusCodes.Status400BadRequest);
        }

        return request is null ? issuer.Refuse(runner, "workload-invalid", StatusCodes.Status400BadRequest)
            : issuer.Issue(runner, request);
    }

    internal static RunnerPrincipal? AuthenticateRunner(HttpContext context, AccessSecurityStore security)
    {
        if (StudioHostIdentity.PresentedAuthority(context) is { } authority)
            return StudioHostIdentity.Authenticate(context, security, authority);

        var headers = context.Request.Headers.Authorization;
        return headers.Count == 1 && AuthenticationHeaderValue.TryParse(headers[0], out var header)
            && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            ? security.AuthenticateRunner(header.Parameter) : null;
    }

    internal static bool RequiresHttps(HttpContext context, IConfiguration configuration)
        => SecurityProfiles.IsNetworked(configuration) && !context.Request.IsHttps;
}
