using System.Net.Http.Json;
using System.Security.Cryptography;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.RunTargets;

/// <summary>The control plane as the run-target role sees it.</summary>
public interface IRunTargetControlPlane
{
    Task<RunTargetDesiredState> GetDesiredStateAsync(CancellationToken ct);
    Task PostObservedStateAsync(RunTargetObservedReport report, CancellationToken ct);
    Task<bool> ReportJobAsync(RunTargetJobReport report, CancellationToken ct);
}

/// <summary>
/// Outbound-only protocol: the host calls these routes on Studio and
/// opens no listener. Studio cannot reach the host; it answers polls. The
/// secret route issues only the managed database credentials of environments
/// placed on this host (AGT-3877).
/// </summary>
public sealed class RunTargetClient(HttpClient http, string hostId) : IRunTargetControlPlane, IRunTargetCredentialSource,
    IRunTargetIdentitySource
{
    public const string CredentialPurpose = "run-target:managed-database";

    public static readonly IReadOnlyList<string> RouteTemplates =
    [
        "GET api/deploy/run-targets/{hostId}/desired-state",
        "POST api/deploy/run-targets/{hostId}/observed-state",
        "POST api/deploy/jobs/{project}/{jobId}/report",
        "POST api/deploy/jobs/claim",
        "POST api/deploy/jobs/{project}/{jobId}/renew",
        "POST api/runner/secrets/resolve",
        "POST " + HostedAppIdentityProtocol.IssuePath.TrimStart('/'),
    ];

    private string HostPath => "api/deploy/run-targets/" + Uri.EscapeDataString(hostId);

    public async Task<RunTargetDesiredState> GetDesiredStateAsync(CancellationToken ct)
    {
        using var response = await http.GetAsync(HostPath + "/desired-state", ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RunTargetDesiredState>(ct)
            ?? throw new InvalidDataException("Studio returned an empty desired state.");
    }

    public async Task PostObservedStateAsync(RunTargetObservedReport report, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(HostPath + "/observed-state", report, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<string?> ReadAsync(string project, string environmentId, string reference, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("api/runner/secrets/resolve", new
        {
            reference, purpose = CredentialPurpose,
            workload = new { kind = "run-target", project, environmentId },
        }, ct);
        // A refusal is an answer: this host does not get the value.
        if ((int)response.StatusCode is >= 400 and < 500) return null;
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IssuedCredential>(ct))?.Value;
    }

    private sealed record IssuedCredential(string? Value);

    public async Task<string?> IssueAsync(string project, string environment, string artifact, CancellationToken ct)
    {
        using var recipient = RSA.Create(2048);
        var request = new HostedAppIdentityRequest(project, environment, artifact,
            Convert.ToBase64String(recipient.ExportSubjectPublicKeyInfo()));
        using var response = await http.PostAsJsonAsync(HostedAppIdentityProtocol.IssuePath.TrimStart('/'), request, ct);
        if ((int)response.StatusCode is >= 400 and < 500) return null;
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<HostedAppIdentityEnvelope>(ct))?.Open(recipient);
    }

    /// <returns>False when Studio no longer accepts the job's lease.</returns>
    public async Task<bool> ReportJobAsync(RunTargetJobReport report, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/deploy/jobs/{Uri.EscapeDataString(report.Project)}/{Uri.EscapeDataString(report.JobId)}/report",
            new { report.LeaseToken, report.Healthy, report.Evidence, report.DeployedHostnames }, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }
}
