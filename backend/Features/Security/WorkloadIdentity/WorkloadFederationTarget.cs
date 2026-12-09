using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Security;

internal enum WorkloadFederationKind { Aws, GoogleCloud, Azure, Kubernetes, Anthropic, OpenAI }

internal sealed record WorkloadFederationTarget(string Id, WorkloadFederationKind Kind, string Project,
    string Environment, bool InlineJwks, IReadOnlyDictionary<string, string?> Details)
{
    internal string? CredentialMode => Kind is WorkloadFederationKind.Anthropic or WorkloadFederationKind.OpenAI
        ? null : Get("CredentialMode") ?? FederatedDeployCredentials.StoredSecret;

    internal string? Get(string name) => Details.GetValueOrDefault(name) is { Length: > 0 } value ? value : null;

    internal static IReadOnlyDictionary<string, WorkloadFederationTarget> Read(IConfiguration configuration)
    {
        var targets = new Dictionary<string, WorkloadFederationTarget>(StringComparer.Ordinal);
        foreach (var target in configuration.GetSection("WorkloadIdentity:Targets").GetChildren())
        {
            var mode = target["CredentialMode"];
            if (mode is not (null or FederatedDeployCredentials.Federated or FederatedDeployCredentials.StoredSecret))
                throw new InvalidOperationException("Unsupported deploy target credential mode.");
            if (mode == FederatedDeployCredentials.Federated) _ = DeployFederationSettings.Read(target);
            if (target["Kind"] is null) continue; // An issuer-only audience allowlist from WI-2.
            var kind = target["Kind"] switch
            {
                "aws" => WorkloadFederationKind.Aws,
                "google-cloud" => WorkloadFederationKind.GoogleCloud,
                "azure" => WorkloadFederationKind.Azure,
                "kubernetes" => WorkloadFederationKind.Kubernetes,
                "anthropic" => WorkloadFederationKind.Anthropic,
                "openai" => WorkloadFederationKind.OpenAI,
                _ => throw new InvalidOperationException("Unsupported workload federation target kind.")
            };
            var project = target["Project"];
            var environment = target["Environment"];
            if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(environment))
                throw new InvalidOperationException("A federation target needs a project and environment.");
            var inline = target.GetValue("InlineJwks", false);
            if (inline && kind is not (WorkloadFederationKind.GoogleCloud or WorkloadFederationKind.Anthropic or WorkloadFederationKind.OpenAI))
                throw new InvalidOperationException("This target kind requires discovery through HTTPS.");
            var fields = target.GetChildren().ToDictionary(child => child.Key, child => child.Value,
                StringComparer.OrdinalIgnoreCase);
            targets.Add(target.Key, new(target.Key, kind, project, environment, inline, fields));
        }
        return targets;
    }

    internal bool FederatesAttempts => Get("AttemptAuthMode") == ModelProviderAuthentication.Federated;

    internal bool FederatesCli(string? cliType, string project, ProjectRegistry projects)
        => FederatesAttempts && ProjectId(projects) == (projects.FindByIdOrDisplayName(project)?.Id ?? project)
            && (cliType == "claude" && Kind == WorkloadFederationKind.Anthropic
                || cliType == "codex" && Kind == WorkloadFederationKind.OpenAI);

    internal string ProjectId(ProjectRegistry projects) => projects.FindByIdOrDisplayName(Project)?.Id ?? Project;
}
