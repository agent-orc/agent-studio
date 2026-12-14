using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

internal sealed class HostedAppIdentity(WorkloadIdentityOptions options, IWorkloadSigner signer,
    WorkloadIdentityIssuer issuer, ProjectEnvironmentService environments, ProjectRegistry projects,
    IConfiguration configuration, TimeProvider clock)
{
    internal WorkloadIssuance Issue(RunnerPrincipal host, HostedAppIdentityRequest request)
    {
        if (options.Issuer is null) return issuer.Refuse(host, "issuer-disabled", StatusCodes.Status503ServiceUnavailable);
        if (!host.Scopes.Contains(RunnerScopes.Deploy))
            return issuer.Refuse(host, "runner-scope-denied", StatusCodes.Status403Forbidden);
        if (request.Project is not { Length: > 0 and <= 200 } || request.Environment is not { Length: > 0 and <= 100 }
            || request.Artifact is not { Length: > 0 and <= 1024 })
            return issuer.Refuse(host, "workload-invalid", StatusCodes.Status400BadRequest);
        try
        {
            var project = projects.FindByIdOrDisplayName(request.Project);
            var projectName = project?.DisplayName ?? request.Project;
            if (!RunnerProjectBinding.Allows(host, projectName, projects)
                || environments.HostedAppDeployment(projectName, request.Environment, request.Artifact, host.RunnerId) is not { } job)
                return issuer.Refuse(host, "app-deployment-denied", StatusCodes.Status403Forbidden);

            var id = project?.Id ?? job.Project;
            return issuer.IssueApp(host, new(WorkloadIdentityBinding.AppPath(id, job.EnvironmentId),
                Project: id, Environment: job.EnvironmentId, JobId: job.Id, Host: host.RunnerId, Artifact: job.Artifact),
                Audience(id, job.EnvironmentId));
        }
        catch (Exception exception) when (WorkloadIdentityUnavailableException.IsExpected(exception))
        {
            return issuer.Refuse(host, "issuer-unavailable", StatusCodes.Status503ServiceUnavailable);
        }
    }

    internal (string Subject, DeployJob Job)? Authenticate(string? token)
    {
        if (options.Issuer is null || token is not { Length: > 0 and <= 8192 }) return null;
        try
        {
            var segments = token.Split('.');
            if (segments.Length != 3) return null;
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(segments[0]));
            if (header.RootElement.GetProperty("alg").GetString() != "RS256") return null;
            var kid = header.RootElement.GetProperty("kid").GetString();
            if (signer.GetPublicKeys().SingleOrDefault(key => key.Kid == kid && key.Alg == "RS256") is not { } key)
                return null;

            using var rsa = RSA.Create(new RSAParameters
            {
                Modulus = Base64Url.DecodeFromChars(key.N),
                Exponent = Base64Url.DecodeFromChars(key.E)
            });
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(segments[0] + "." + segments[1]),
                    Base64Url.DecodeFromChars(segments[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                return null;

            using var claims = HostedAppIdentityProtocol.ReadClaims(token);
            string Claim(string name) => claims.RootElement.GetProperty(name).GetString() ?? "";
            var now = clock.GetUtcNow();
            var (issued, expires) = HostedAppIdentityProtocol.ReadLifetime(claims.RootElement);
            var projectId = Claim("studio_project");
            var environment = Claim("studio_environment");
            var subject = Claim("sub");
            if (issued > now || expires <= now || Claim("iss") != options.Issuer
                || Claim("aud") != Audience(projectId, environment)
                || subject != issuer.Subject(WorkloadIdentityBinding.AppPath(projectId, environment)))
                return null;

            var project = projects.FindByIdOrDisplayName(projectId);
            if (project is not null && project.Id != projectId) return null;
            var job = environments.HostedAppDeployment(project?.DisplayName ?? projectId, environment,
                Claim("studio_artifact"), Claim("studio_host"));
            return job is null ? null : (subject, job);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException or
            InvalidOperationException or KeyNotFoundException or JsonException or CryptographicException)
        {
            return null;
        }
    }

    private string Audience(string project, string environment)
        => configuration[$"WorkloadIdentity:Apps:{project}:{environment}:Audience"]?.Trim() is { Length: > 0 } audience
            ? audience : "studio:app-secrets";
}
