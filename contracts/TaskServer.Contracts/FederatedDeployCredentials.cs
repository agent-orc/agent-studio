using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

public static class FederatedDeployCredentials
{
    public const string Federated = "federated";
    public const string StoredSecret = "stored-secret";
    public const string Capability = "federated-deploy-v1";
    public const string IssuePath = "api/runner/workload-identity/token";

    public static bool IsIssuerRefusal(string? code) => code is
        "runner-authentication-required" or "runner-scope-denied" or "runner-project-denied"
        or "workload-invalid" or "workload-lease-invalid" or "workload-identity-denied"
        or "production-approval-required" or "audience-denied" or "target-workload-mismatch"
        or "https-required" or "issuer-disabled" or "issuer-unavailable" or "audit-unavailable";

    public static bool IsFailure(string? code) => IsIssuerRefusal(code) || code is
        "federation-target-invalid" or "federation-workload-unsupported" or "federation-issuer-refused"
        or "federation-token-refused" or "federation-target-refused" or "federation-target-redirect"
        or "federation-target-unreachable" or "federation-target-timeout" or "federation-response-invalid"
        or "federation-credential-lifetime-invalid" or "federation-rollout-failed";
}

/// <summary>Non-secret operator settings selected by Studio for one claimed deploy job.</summary>
public sealed record FederatedDeployTarget(string Id, string Kind, string Audience, string? Region = null,
    string? RoleArn = null, string? ClusterName = null, string? ClusterUrl = null, string? Namespace = null,
    string? Deployment = null, string? Container = null, string? TenantId = null, string? ClientId = null,
    string? Scope = null, string? ProviderResource = null, string? CloudProject = null,
    string? CloudService = null, string? CloudServiceAccount = null)
{
    public bool IsValid() => !string.IsNullOrWhiteSpace(Id) && !string.IsNullOrWhiteSpace(Audience) && Kind switch
    {
        "aws" => IsClusterValid() && Matches(Region, @"\A[a-z0-9-]{1,63}\z") && Identifier(ClusterName)
            && Matches(RoleArn, @"\Aarn:aws:iam::[0-9]{12}:role/[A-Za-z0-9+=,.@_/-]{1,512}\z"),
        "azure" => IsClusterValid() && Guid.TryParse(TenantId, out _) && Guid.TryParse(ClientId, out _)
            && Scope is { } scope && Regex.IsMatch(scope, @"\A[^\s]+/\.default\z"),
        "kubernetes" => IsClusterValid(),
        "google-cloud" => Identifier(CloudProject) && Identifier(CloudService) && Identifier(Region)
            && (Container is null || Identifier(Container))
            && Matches(ProviderResource,
                @"\A//iam\.googleapis\.com/projects/[0-9]+/locations/global/workloadIdentityPools/[a-z0-9-]+/providers/[a-z0-9-]+\z")
            && Matches(CloudServiceAccount,
                @"\A[a-z0-9-]+@[a-z0-9.-]+\.iam\.gserviceaccount\.com\z"),
        _ => false
    };

    private bool IsClusterValid()
        => Uri.TryCreate(ClusterUrl, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
            && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && Identifier(Namespace) && Identifier(Deployment) && Identifier(Container);

    private static bool Identifier(string? value) => Matches(value, @"\A[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?\z");

    private static bool Matches(string? value, string pattern) => value is not null && Regex.IsMatch(value, pattern);
}
