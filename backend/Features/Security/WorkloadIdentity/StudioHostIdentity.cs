using AgentStudio.Secrets;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.HostIdentity;
using Microsoft.AspNetCore.Mvc;

namespace AgentStudio.Security;

internal static class StudioHostIdentity
{
    internal static void AddStudioHostIdentity(this IServiceCollection services)
    {
        services.AddSingleton(provider => CreateAuthority(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<TimeProvider>()));
        HostIdentityAuthority.ConfigureTransport(services);
    }

    private static HostIdentityAuthority CreateAuthority(IConfiguration configuration, TimeProvider clock)
    {
        var file = SecurityProfiles.IsNetworked(configuration) && !SecurityProfiles.IsPublicDemo(configuration)
            ? configuration["HostCertificates:AuthorityFile"] : null;
        return new(file, SecretStorePaths.WorkspaceRoot(configuration), clock,
            file is null ? null : configuration["WorkloadIdentity:PublicHostName"]);
    }

    internal static void MapStudioHostIdentity(this WebApplication app)
    {
        app.MapPost(HostCertificateProtocol.Path, Issue)
            .RequirePermission(IamPermissions.RunnerService)
            .WithMetadata(new RequestSizeLimitAttribute(8192));
    }

    internal static HostIdentityAuthority? PresentedAuthority(HttpContext context)
        => context.Request.IsHttps && context.Connection.ClientCertificate is not null
            && context.RequestServices.GetService<HostIdentityAuthority>() is { Enabled: true } authority ? authority : null;

    internal static RunnerPrincipal? Authenticate(HttpContext context, AccessSecurityStore store, HostIdentityAuthority authority)
    {
        if (context.Connection.ClientCertificate is not { } certificate || authority.Read(certificate) is not { } identity)
            return null;
        try
        {
            return store.AuthenticateRunnerCertificate(identity, TrustDomain(context, authority));
        }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
        {
            return null;
        }
    }

    private static IResult Issue(HostSvidRequest request, HttpContext context, AccessSecurityStore store,
        HostIdentityAuthority authority, ControlPlaneAuditLog audit, ILogger<HostIdentityAuthority> logger)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps)
            return Error(426, "https-required");
        if (!authority.Enabled)
            return Error(503, "host-certificate-disabled");
        if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not RunnerPrincipal runner)
            return Error(401, "runner-authentication-required");
        try
        {
            var domain = TrustDomain(context, authority);
            var issue = authority.Issue(request.SigningRequest, domain, runner.RunnerId, runner.CredentialId);
            if (issue is null)
                return Error(400, "host-certificate-invalid-request");
            return store.RecordRunnerCertificateIssue(runner, issue, audit)
                ? Results.Ok(issue.Response) : Error(401, "runner-authentication-required");
        }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
        {
            logger.LogWarning("Host certificate issuance failed ({ErrorType}).", exception.GetType().Name);
            return Error(503, "host-certificate-unavailable");
        }
    }

    private static string TrustDomain(HttpContext context, HostIdentityAuthority authority)
    {
        var services = context.RequestServices;
        var configuration = services.GetRequiredService<IConfiguration>();
        return authority.PublicTrustDomain ?? WorkloadIdentityOptions.InstallationDomain(configuration)
            ?? HostCertificateProtocol.InstallationDomain(services.GetRequiredService<IWorkloadSigner>().InstallationId);
    }

    private static IResult Error(int status, string code)
        => Results.Json(new { error = code }, statusCode: status);
}
