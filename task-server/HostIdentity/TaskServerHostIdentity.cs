using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.HostIdentity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace AgentStudio.TaskServer;

internal static class TaskServerHostIdentityEndpoints
{
    internal static void AddTaskServerHostIdentity(this IServiceCollection services)
    {
        services.AddSingleton(provider => CreateAuthority(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<TaskServerBootstrapOptions>(),
            provider.GetRequiredService<TaskServerStartupExecutionAdmission>(),
            provider.GetRequiredService<TimeProvider>()));
        HostIdentityAuthority.ConfigureTransport(services);
    }

    private static HostIdentityAuthority CreateAuthority(IConfiguration configuration, TaskServerBootstrapOptions bootstrap,
        TaskServerStartupExecutionAdmission admission, TimeProvider clock)
    {
        var file = bootstrap.RequiresAuthentication && !admission.IsPublicDemo
            ? configuration["HostCertificates:AuthorityFile"] : null;
        return new(file, bootstrap.StorePath, clock, file is null ? null : configuration["WorkloadIdentity:PublicHostName"]);
    }

    internal static void MapTaskServerHostIdentity(this WebApplication app)
    {
        app.MapPost(HostCertificateProtocol.Path, IssueAsync)
            .RequireAnyTaskServerScope(TaskServerScopes.RunsWrite, TaskServerScopes.RunsClaim, TaskServerScopes.ReviewsWrite,
                TaskServerScopes.ReviewsClaim, TaskServerScopes.EventsWrite, TaskServerScopes.RepositoriesWrite)
            .WithMetadata(new RequestSizeLimitAttribute(8192));
    }

    private static async Task<IResult> IssueAsync(HostSvidRequest request, HttpContext context,
        TaskServerStore store, HostIdentityAuthority authority, ILogger<HostIdentityAuthority> logger, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps)
            return Error(426, "https-required", "Host certificate issuance requires HTTPS.");
        if (!authority.Enabled)
            return Error(503, "host-certificate-disabled", "The host certificate authority is disabled.");
        if (context.TaskServerPrincipal() is not { Kind: TaskServerPrincipalKinds.Runner } principal)
            return Error(403, "host-certificate-runner-required", "An enrolled host credential is required.");
        try
        {
            var binding = await store.ResolveRunnerBindingAsync(principal, ct);
            if (binding.HostId is not { } hostId)
                return Error(403, "host-certificate-unbound", "Register this runner with its host before issuing a certificate.");
            var domain = await store.HostCertificateTrustDomainAsync(authority, ct);
            var issue = authority.Issue(request.SigningRequest, domain, hostId, principal.PrincipalId);
            if (issue is null)
                return Error(400, "host-certificate-invalid-request", "Provide a signed P-256 certificate request.");
            return await store.RecordHostCertificateIssueAsync(principal, issue, ct)
                ? Results.Ok(issue.Response)
                : Error(401, "authentication-required", "The bound runner principal was revoked.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                             or CryptographicException or SqliteException)
        {
            logger.LogWarning("Host certificate issuance failed ({ErrorType}).", exception.GetType().Name);
            return Error(503, "host-certificate-unavailable", "Host certificate issuance is unavailable.");
        }
    }

    private static IResult Error(int status, string code, string message)
        => Results.Json(new ApiError(code, message), statusCode: status);
}

public sealed partial class TaskServerStore
{
    internal async Task<string> HostCertificateTrustDomainAsync(HostIdentityAuthority authority, CancellationToken ct)
    {
        if (authority.PublicTrustDomain is { } publicDomain) return publicDomain;
        await using var connection = await OpenReadyAsync(ct);
        var id = await ReadMetaAsync(connection, null, InstallationIdKey, ct)
            ?? throw new InvalidOperationException("Installation identity is not initialized.");
        return HostCertificateProtocol.InstallationDomain(id);
    }

    internal async Task<TaskServerPrincipal?> AuthenticateHostCertificateAsync(HostCertificateIdentity identity,
        HostIdentityAuthority authority, CancellationToken ct)
    {
        await using var connection = await OpenReadyAsync(ct);
        await using var command = Command(connection, """
            SELECT runner_id, scopes_json
              FROM principals WHERE principal_id = $id AND kind = $kind
                AND revoked_at IS NULL AND runner_id IS NOT NULL;
            """, ("$id", identity.GrantId), ("$kind", TaskServerPrincipalKinds.Runner));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        var principal = new TaskServerPrincipal(identity.GrantId, TaskServerPrincipalKinds.Runner,
            DeserializeScopes(reader.GetString(1)), reader.GetString(0), CredentialExpiresAt: identity.ExpiresAt);
        await reader.DisposeAsync();
        var binding = await ResolveRunnerBindingAsync(principal, ct);
        if (binding.HostId is not { } hostId
            || !identity.Matches(await HostCertificateTrustDomainAsync(authority, ct), hostId))
            return null;

        return await RecordPrincipalAuthenticationAsync(connection, principal, HostCertificateProtocol.Certificate, ct)
            ? principal : null;
    }

    internal async Task<bool> RecordHostCertificateIssueAsync(TaskServerPrincipal principal, HostCertificateIssue issue,
        CancellationToken ct)
    {
        var active = false;
        await InWriteTransactionAsync(async (connection, transaction) =>
        {
            if (principal.CredentialExpiresAt <= UtcNow || await ScalarAsync(connection, """
                SELECT 1 FROM principals WHERE principal_id = $id AND revoked_at IS NULL;
                """, ct, transaction, ("$id", principal.PrincipalId)) is null)
                return;
            await AuditAsync(connection, transaction, principal.PrincipalId, "principal.host-certificate-issued",
                "principal", principal.PrincipalId,
                JsonSerializer.Serialize(new { issue.Subject, issue.ExpiresAt, issue.Serial }), ct);
            active = true;
        }, ct);
        return active;
    }
}
