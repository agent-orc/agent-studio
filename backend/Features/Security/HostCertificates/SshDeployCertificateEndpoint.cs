using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

internal static class SshDeployCertificateEndpoint
{
    internal static async Task<IResult> IssueAsync(HttpContext context, AccessSecurityStore security,
        WorkloadIdentityBinding binding, HostCertificateAuthority authority, ControlPlaneAuditLog audit,
        IConfiguration configuration, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        RunnerPrincipal? runner = null;
        WorkloadIdentityFacts? facts = null;
        IResult Refuse(string reason, int status) => Complete(audit, runner, facts?.JobId,
            null, null, null, reason, Results.Json(new { error = reason }, statusCode: status));

        if (WorkloadIdentityEndpoints.RequiresHttps(context, configuration)) return Refuse("https-required", 426);
        if (SecurityProfiles.IsPublicDemo(configuration)) return Refuse("issuer-disabled", 503);
        runner = WorkloadIdentityEndpoints.AuthenticateRunner(context, security);
        if (runner is null) return Refuse("runner-authentication-required", 401);
        if (!context.Request.HasJsonContentType()) return Refuse("workload-invalid", 400);

        SshDeployCertificateRequest? request;
        try { request = await context.Request.ReadFromJsonAsync<SshDeployCertificateRequest>(ct); }
        catch (JsonException) { return Refuse("workload-invalid", 400); }
        if (request is null) return Refuse("workload-invalid", 400);

        try
        {
            string? refusal;
            (facts, refusal) = binding.BindDeploy(runner, request.Project, request.JobId, request.LeaseToken, out var job);
            if (refusal is not null) return Refuse(refusal, refusal == "workload-invalid" ? 400 : 403);
            if (job is null || job.SshCredentialMode != SshDeployCredentials.Certificate || job.SshSteps.Count == 0
                || job.RetryStep is not null || job.IsStop || job.RunbookName is not null
                || job.Kind is "preview" or "preview-remove")
                return Refuse("ssh-certificate-mode-required", 403);
            if (HostCertificateAuthority.NormalizeEd25519Key(request.PublicKey) is not { } publicKey)
                return Refuse("invalid-ssh-public-key", 400);
            if (SshDeployTargetSettings.Read(configuration, job.HostId) is not { } target)
                return Refuse("ssh-target-unavailable", 503);

            var hostKey = target.TrustHostCertificate
                ? await authority.ReadPublicKeyAsync(ct) : target.HostPublicKey;
            var revocations = await authority.ReadRevocationListAsync(ct);
            var receipt = await authority.IssueDeployUserAsync(job.HostId, runner.RunnerId, publicKey,
                target.Login, job.Id, ct);
            var keyId = HostCertificateAuthority.DeployKeyIdPrefix(job.Id) + receipt.Id;
            return Complete(audit, runner, job.Id, target.Login, receipt, keyId, null,
                Results.Ok(new SshDeployCertificate(receipt.Certificate, receipt.Id, keyId, receipt.ExpiresAt,
                    target.Login, target.Address, target.Port, target.TrustHostCertificate, hostKey, revocations)));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Refuse("ssh-certificate-issuer-unavailable", 503);
        }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception)
            || exception is HttpRequestException or InvalidOperationException or InvalidDataException
                or System.ComponentModel.Win32Exception)
        {
            return Refuse("ssh-certificate-issuer-unavailable", 503);
        }
    }

    private static IResult Complete(ControlPlaneAuditLog audit, RunnerPrincipal? runner, string? jobId, string? principal,
        HostCertificateReceipt? receipt, string? keyId, string? reason, IResult response)
    {
        try
        {
            audit.Append(new(ControlPlaneAuditStreams.Run, runner?.RunnerId ?? "anonymous", "deploy-ssh-certificate-issue",
                receipt is null ? "refused" : "issued", receipt?.HostId,
                Details: new { jobId, principal, issuedAt = receipt?.IssuedAt, expiresAt = receipt?.ExpiresAt,
                    keyId, certificateId = receipt?.Id, reason }));
            return response;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Results.Json(new { error = "audit-unavailable" }, statusCode: 503);
        }
    }
}
