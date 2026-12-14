using System.Net.Http.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.DeployAdapters;

internal static class FederatedDeployExecutor
{
    private sealed record TokenResponse(string? Token, DateTimeOffset ExpiresAt);
    private sealed record RefusalResponse(string? Error);

    internal static async Task DeployAsync(HttpClient studio, HttpClient? targetClient, TimeProvider clock,
        FederatedDeployTarget? target, string project, string jobId, string leaseToken, string image, CancellationToken ct)
    {
        if (target is null || !target.IsValid())
            throw new FederationFailure("federation-target-invalid");

        // Unix creates the directory with owner-only permissions. The subject
        // file inherits that boundary. Unlink it while held open on Unix so
        // terminating the runner also drops the file. Exchanges stay in memory.
        var workspace = Directory.CreateTempSubdirectory("studio-federated-deploy-");
        try
        {
            var token = await IssueAsync(studio, target, project, jobId, leaseToken, clock, ct);
            var subjectFile = Path.Combine(workspace.FullName, "subject.jwt");
            await using var file = new FileStream(subjectFile, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            if (!OperatingSystem.IsWindows()) File.Delete(subjectFile);
            await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(token), ct);
            file.Position = 0;
            using var subjectFileReader = new StreamReader(file, leaveOpen: true);
            var subject = await subjectFileReader.ReadToEndAsync(ct);

            using var ownedClient = targetClient is null ? DeployTargetTransport.CreateClient() : null;
            var transport = new DeployTargetTransport(targetClient ?? ownedClient!);
            if (target.Kind == "google-cloud")
            {
                await new CloudRunDeployAdapter(transport, clock).DeployAsync(target, subject, image, ct);
                return;
            }

            var bearer = target.Kind switch
            {
                "aws" => await new EksDeployIdentity(transport, clock).ExchangeAsync(target, subject, ct),
                "azure" => await ExchangeAzureAsync(transport, target, subject, ct),
                _ => subject
            };
            await new KubernetesDeployAdapter(transport).DeployAsync(target, bearer, image, ct);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static async Task<string> IssueAsync(HttpClient studio, FederatedDeployTarget target, string project,
        string jobId, string leaseToken, TimeProvider clock, CancellationToken ct)
    {
        using var response = await studio.PostAsJsonAsync(FederatedDeployCredentials.IssuePath, new
        {
            target = target.Id, audience = target.Audience,
            workload = new { kind = "deploy-job", project, jobId, leaseToken }
        }, ct);
        if (!response.IsSuccessStatusCode)
        {
            string? refusal = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                try { refusal = (await response.Content.ReadFromJsonAsync<RefusalResponse>(ct))?.Error; }
                catch (System.Text.Json.JsonException) { throw new FederationFailure("federation-issuer-refused"); }
            }
            throw new FederationFailure(FederatedDeployCredentials.IsIssuerRefusal(refusal) ? refusal! : "federation-issuer-refused");
        }

        var issued = await response.Content.ReadFromJsonAsync<TokenResponse>(ct);
        var now = clock.GetUtcNow();
        if (issued?.Token is not { Length: > 0 } token || issued.ExpiresAt <= now || issued.ExpiresAt > now.AddMinutes(10))
            throw new FederationFailure("federation-response-invalid");
        return token;
    }

    private static async Task<string> ExchangeAzureAsync(DeployTargetTransport transport,
        FederatedDeployTarget target, string token, CancellationToken ct)
    {
        using var request = WorkloadFederationRequests.Azure(Guid.Parse(target.TenantId!),
            Guid.Parse(target.ClientId!), target.Scope!, token);
        using var result = await transport.JsonAsync(request, ct, exchange: true);
        return DeployTargetTransport.OAuthToken(result);
    }
}
