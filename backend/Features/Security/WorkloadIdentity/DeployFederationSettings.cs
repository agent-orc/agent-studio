using AgentStudio.Projects.Environments;
using AgentStudio.Secrets;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

internal static class DeployFederationSettings
{
    internal static FederatedDeployTarget? ForClaim(IConfiguration configuration, SecretProjectKeys projects, DeployJob job)
    {
        if (job.FederationTarget is { } previous) return previous;
        if (job.Kind != "standard" || job.RunbookName is not null || job.IsStop) return null;
        var project = projects.Canonical(job.Project);
        var matches = configuration.GetSection("WorkloadIdentity:Targets").GetChildren()
            .Where(target => target["CredentialMode"] == FederatedDeployCredentials.Federated
                && projects.Canonical(target["Project"] ?? "") == project
                && target["Environment"] == job.EnvironmentId)
            .Take(2).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 => Read(matches[0]),
            _ => throw new InvalidOperationException("An environment can have only one federated deploy target.")
        };
    }

    internal static FederatedDeployTarget Read(IConfigurationSection section)
    {
        var audiences = section.GetSection("Audiences").GetChildren().Select(value => value.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
        var audience = section["DeployAudience"] ?? (audiences is [var only] ? only : null);
        var target = new FederatedDeployTarget(section.Key, section["Kind"] ?? "", audience ?? "",
            section["Region"], section["RoleArn"], section["ClusterName"], section["ClusterUrl"],
            section["Namespace"], section["Deployment"], section["Container"], section["TenantId"],
            section["ClientId"], section["Scope"], section["ProviderResource"], section["CloudProject"],
            section["CloudService"], section["CloudServiceAccount"]);
        if (string.IsNullOrWhiteSpace(section["Project"]) || string.IsNullOrWhiteSpace(section["Environment"])
            || !target.IsValid() || !audiences.Contains(audience, StringComparer.Ordinal))
            throw new InvalidOperationException("Federated deploy target settings or deploy audience are invalid.");
        return target;
    }
}
