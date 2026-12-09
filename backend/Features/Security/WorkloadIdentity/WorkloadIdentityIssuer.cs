using AgentStudio.TaskServer.Contracts;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

internal sealed record WorkloadIssuance(WorkloadSignature? Signature, DateTimeOffset? ExpiresAt,
    string? Subject, string? Error, int Status)
{
    internal IResult RefusalResponse() => Results.Json(new { error = Error }, statusCode: Status);
}

internal sealed class WorkloadIdentityIssuer(WorkloadIdentityOptions options, IWorkloadSigner signer,
    WorkloadIdentityBinding binding, ControlPlaneAuditLog audit, TimeProvider clock, ILogger<WorkloadIdentityIssuer> logger)
{
    internal const string Operation = "workload-identity-issue";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    internal string Subject(string path)
        => $"spiffe://{options.TrustDomain ?? HostCertificateProtocol.InstallationDomain(signer.InstallationId)}{path}";

    internal WorkloadIssuance Issue(RunnerPrincipal runner, WorkloadIdentityRequest request,
        Func<WorkloadIdentityFacts, bool>? targetAllows = null)
    {
        if (options.Issuer is null) return Refuse(runner, "issuer-disabled", StatusCodes.Status503ServiceUnavailable);

        WorkloadIdentityFacts? facts = null;
        string? subject = null;
        DateTimeOffset? expiresAt = null;
        WorkloadSignature? signed = null;
        string? refusal = null;
        string? audience = null;
        try
        {
            (facts, refusal) = binding.Bind(runner, request.Workload);
            var allowedAudience = request.Target is not null && request.Audience is not null
                && options.Targets.TryGetValue(request.Target, out var audiences) && audiences.Contains(request.Audience);
            if (allowedAudience) audience = request.Audience;
            refusal ??= allowedAudience ? null : "audience-denied";
            if (facts is not null)
            {
                if (options.TrustDomain is { } domain) subject = $"spiffe://{domain}{facts.Path}";
                if (refusal is null && targetAllows is not null && !targetAllows(facts))
                    refusal = "target-workload-mismatch";
                if (refusal is null)
                {
                    subject ??= Subject(facts.Path);
                    var now = clock.GetUtcNow().ToUnixTimeSeconds();
                    expiresAt = DateTimeOffset.FromUnixTimeSeconds(now + (long)Lifetime.TotalSeconds);
                    signed = signer.Sign(Claims(facts, subject, audience!, now, expiresAt.Value), expiresAt.Value);
                }
            }
        }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
        {
            logger.LogWarning("Workload identity issuance could not access its authority records or signing key.");
            return Refuse(runner, "issuer-unavailable", StatusCodes.Status503ServiceUnavailable,
                subject, audience, facts);
        }

        if (refusal is not null)
            return Refuse(runner, refusal, refusal == "workload-invalid" ? StatusCodes.Status400BadRequest : StatusCodes.Status403Forbidden,
                subject, audience, facts, audience is null ? Digest(request.Audience) : null);

        return Complete(runner, subject, audience, facts, signed, expiresAt, null, null, StatusCodes.Status200OK);
    }

    internal WorkloadIssuance Refuse(RunnerPrincipal? runner, string reason, int status, string? subject = null,
        string? audience = null, WorkloadIdentityFacts? facts = null, string? audienceDigest = null)
        => Complete(runner, subject, audience, facts, null, null, reason, audienceDigest, status);

    internal WorkloadIssuance IssueApp(RunnerPrincipal runner, WorkloadIdentityFacts facts, string audience)
    {
        if (options.Issuer is null) return Refuse(runner, "issuer-disabled", StatusCodes.Status503ServiceUnavailable);
        try
        {
            var subject = Subject(facts.Path);
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            var expiry = DateTimeOffset.FromUnixTimeSeconds(now).Add(HostedAppIdentityProtocol.Lifetime);
            var signed = signer.Sign(Claims(facts, subject, audience, now, expiry), expiry);
            return Complete(runner, subject, audience, facts, signed, expiry, null, null, StatusCodes.Status200OK);
        }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
        {
            logger.LogWarning("Hosted app identity signing is unavailable.");
            return Refuse(runner, "issuer-unavailable", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private WorkloadIssuance Complete(RunnerPrincipal? runner, string? subject, string? audience,
        WorkloadIdentityFacts? facts, WorkloadSignature? signature, DateTimeOffset? expiresAt, string? reason,
        string? audienceDigest, int status)
    {
        try
        {
            audit.Append(new(ControlPlaneAuditStreams.Run, runner?.RunnerId ?? "anonymous", Operation,
                signature is null ? "refused" : "issued", subject, Details: new
                {
                    subject, audience, audienceDigest, leaseId = facts?.LeaseId, jobId = facts?.JobId,
                    expiresAt, keyId = signature?.KeyId, reason
                }));
            return new(signature, expiresAt, subject, reason, status);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Workload identity issuance could not append to the control plane audit.");
            return new(null, null, null, "audit-unavailable", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private byte[] Claims(WorkloadIdentityFacts facts, string subject, string audience, long now, DateTimeOffset expiresAt)
    {
        var claims = new Dictionary<string, object>
        {
            ["iss"] = options.Issuer!,
            ["sub"] = subject,
            ["aud"] = audience,
            ["iat"] = now,
            ["exp"] = expiresAt.ToUnixTimeSeconds(),
            ["jti"] = Guid.NewGuid().ToString("N")
        };
        foreach (var (name, value) in new (string, string?)[]
        {
            ("studio_project", facts.Project), ("studio_environment", facts.Environment),
            ("studio_release", facts.Release), ("studio_card", facts.Card),
            ("studio_run", facts.Run), ("studio_approval", facts.Approval),
            ("studio_host", facts.Host), ("studio_artifact", facts.Artifact)
        })
            if (!string.IsNullOrEmpty(value)) claims.Add(name, value);
        return JsonSerializer.SerializeToUtf8Bytes(claims);
    }

    // A refused audience is untrusted text and may itself contain a credential.
    private static string? Digest(string? value) => value is null ? null
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
