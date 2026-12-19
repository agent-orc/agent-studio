namespace AgentStudio.TaskServer.Contracts;

public sealed record ModelProviderAuthentication(
    string Mode, string? Target = null, string? Audience = null,
    string? IssuerId = null, string? OrganizationId = null, string? RuleId = null,
    string? ServiceAccountId = null, string? WorkspaceId = null, int LifetimeSeconds = 600,
    string? TokenEndpoint = null, string? ApiBaseUrl = null)
{
    public const string Federated = "federated";
    public const string Default = "default";
    public const string OpenAI = "openai";
    public const string Anthropic = "anthropic";
    public const string Route = "/api/runner/workload-identity/provider";
    public const string IssueRoute = "/api/runner/workload-identity/token";
    public const string Capability = "provider-federation:api";

    public object OpenAIExchange(string assertion) => new
    {
        grant_type = "urn:ietf:params:oauth:grant-type:token-exchange",
        subject_token_type = "urn:ietf:params:oauth:token-type:jwt",
        subject_token = assertion,
        identity_provider_id = IssuerId,
        service_account_id = ServiceAccountId
    };
}
