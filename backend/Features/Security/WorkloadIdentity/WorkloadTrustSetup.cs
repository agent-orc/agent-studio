using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentStudio.Security;

internal sealed record WorkloadSetupText(string Label, string Text);

internal static class WorkloadTrustSetup
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static IReadOnlyList<WorkloadSetupText> Render(WorkloadFederationTarget target, string issuer,
        string subject, string audience, Func<IReadOnlyList<WorkloadPublicKey>> keys)
    {
        IReadOnlyList<WorkloadSetupText> setup = target.Kind switch
        {
            WorkloadFederationKind.Aws => Aws(target, issuer, subject, audience),
            WorkloadFederationKind.GoogleCloud => Google(target, issuer, subject, audience),
            WorkloadFederationKind.Azure => [Block("Federated identity credential",
                new { name = "studio-" + target.Id, issuer, subject, audiences = new[] { audience } })],
            WorkloadFederationKind.Kubernetes => Kubernetes(target, issuer, subject, audience),
            WorkloadFederationKind.Anthropic => Anthropic(target, issuer, subject, audience),
            WorkloadFederationKind.OpenAI => OpenAI(target, issuer, subject, audience),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        return target.InlineJwks
            ? [.. setup, new("Inline JWKS", JsonSerializer.Serialize(WorkloadMetadata.Jwks(keys()), WorkloadMetadata.JwksJson))]
            : setup;
    }

    private static WorkloadSetupText[] Aws(WorkloadFederationTarget target, string issuer, string subject, string audience)
    {
        var resource = issuer["https://".Length..];
        var role = target.Get("RoleArn")?.Split(':');
        var partition = role is ["arn", _, "iam", "", _, _] ? role[1] : "aws";
        var account = role is ["arn", _, "iam", "", _, _] ? role[4] : "<account-id>";
        return
        [
            Block("IAM OIDC provider (create-open-id-connect-provider)", new { Url = issuer, ClientIDList = new[] { audience } }),
            Block("IAM role trust policy", new
            {
                Version = "2012-10-17",
                Statement = new[]
                {
                    new
                    {
                        Effect = "Allow",
                        Principal = new { Federated = $"arn:{partition}:iam::{account}:oidc-provider/{resource}" },
                        Action = "sts:AssumeRoleWithWebIdentity",
                        Condition = new { StringEquals = new Dictionary<string, string>
                        {
                            [resource + ":sub"] = subject, [resource + ":aud"] = audience
                        } }
                    }
                }
            })
        ];
    }

    private static WorkloadSetupText[] Google(WorkloadFederationTarget target, string issuer, string subject, string audience)
    {
        var resource = GoogleResource(target);
        var project = resource?.Project ?? "<project-number>";
        var pool = resource?.Pool ?? "<pool-id>";
        var provider = resource?.Provider ?? "<provider-id>";
        var condition = $"assertion.sub == {Literal(subject)} && assertion.aud == {Literal(audience)}";
        var command = $"""
            gcloud iam workload-identity-pools providers create-oidc {Shell(provider)} \
              --location=global --project={Shell(project)} --workload-identity-pool={Shell(pool)} \
              --issuer-uri={Shell(issuer)} --allowed-audiences={Shell(audience)} \
              --attribute-mapping='google.subject=assertion.sub,attribute.environment=assertion.studio_environment' \
              --attribute-condition={Shell(condition)}
            """;
        if (target.InlineJwks) command += " \\\n  --jwk-json-path=jwks.json";
        return [new("Workload identity pool provider (gcloud)", command)];
    }

    internal static (string Project, string Pool, string Provider)? GoogleResource(WorkloadFederationTarget target)
        => target.Get("ProviderResource")?.Split('/') is ["", "", "iam.googleapis.com", "projects", var project, "locations", "global",
            "workloadIdentityPools", var pool, "providers", var provider] && project.Length > 0 && pool.Length > 0 && provider.Length > 0
            ? (project, pool, provider) : null;

    private static WorkloadSetupText[] Kubernetes(WorkloadFederationTarget target, string issuer, string subject, string audience)
        =>
        [
            Block("API server AuthenticationConfiguration", new
            {
                apiVersion = "apiserver.config.k8s.io/v1beta1", kind = "AuthenticationConfiguration",
                jwt = new[]
                {
                    new
                    {
                        issuer = new { url = issuer, audiences = new[] { audience } },
                        claimValidationRules = new[] { new { claim = "sub", requiredValue = subject } },
                        claimMappings = new { username = new { claim = "sub", prefix = "" } }
                    }
                }
            }),
            Block("Namespace RoleBinding", new
            {
                apiVersion = "rbac.authorization.k8s.io/v1", kind = "RoleBinding",
                metadata = new { name = "studio-deploy", @namespace = target.Get("Namespace") ?? "<namespace>" },
                subjects = new[] { new { kind = "User", name = subject, apiGroup = "rbac.authorization.k8s.io" } },
                roleRef = new { kind = "Role", name = target.Get("RoleName") ?? "<role-name>", apiGroup = "rbac.authorization.k8s.io" }
            })
        ];

    private static WorkloadSetupText[] Anthropic(WorkloadFederationTarget target, string issuer, string subject, string audience)
        =>
        [
            Block("Anthropic federation issuer", new { issuer_url = issuer, jwks = new { type = target.InlineJwks ? "inline" : "discovery" } }),
            Block("Anthropic federation rule", new
            {
                issuer_id = target.Get("IssuerId") ?? "<issuer-id>",
                match = new { subject_prefix = subject, audience },
                service_account_id = target.Get("ServiceAccountId") ?? "<service-account-id>",
                workspace_id = target.Get("WorkspaceId") ?? "<workspace-id>",
                scope = "workspace:developer",
                token_lifetime_seconds = target.FederatesAttempts
                    && int.TryParse(target.Get("ProviderTokenLifetimeSeconds"), out var lifetime)
                    && lifetime is >= 60 and <= 3600 ? lifetime : 600
            })
        ];

    private static WorkloadSetupText[] OpenAI(WorkloadFederationTarget target, string issuer, string subject, string audience)
        =>
        [
            Block("OpenAI workload identity provider", target.FederatesAttempts ? (object)new
            {
                provider_type = "OIDC", oidc_issuer_url = issuer, audience,
                jwks_source = target.InlineJwks ? "uploaded" : "discovery",
                attribute_transformations = new[]
                {
                    new { attribute = "openai.studio_project_run", expression = $"assertion.sub.startsWith({Literal(subject)})" }
                }
            } : new
            {
                provider_type = "OIDC", oidc_issuer_url = issuer, audience,
                jwks_source = target.InlineJwks ? "uploaded" : "discovery"
            }),
            Block("OpenAI service account mapping", new
            {
                identity_provider_id = target.Get("IssuerId") ?? "<identity-provider-id>",
                service_account_id = target.Get("ServiceAccountId") ?? "<service-account-id>",
                match = target.FederatesAttempts
                    ? (object)new Dictionary<string, string> { ["openai.studio_project_run"] = "true" }
                    : new { sub = subject }
            })
        ];

    private static WorkloadSetupText Block(string label, object value) => new(label, JsonSerializer.Serialize(value, Json));
    private static string Literal(string value) => JsonSerializer.Serialize(value, Json);
    private static string Shell(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}
