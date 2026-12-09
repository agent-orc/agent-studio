using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace AgentStudio.Security;

internal sealed record WorkloadProbeResult(bool Accepted, string Reason, int? TargetStatus = null);

internal sealed class WorkloadProbeExchange(IHttpClientFactory clients)
{
    internal const string ClientName = "workload-identity-probe";
    private const string ExchangeGrant = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string JwtTokenType = "urn:ietf:params:oauth:token-type:jwt";
    private const string JwtBearerGrant = "urn:ietf:params:oauth:grant-type:jwt-bearer";

    // Match known vendor codes exactly. Details, messages, headers and unknown codes can echo submitted credentials.
    private static readonly HashSet<string> SafeCodes = new(StringComparer.Ordinal)
    {
        "AccessDenied", "ExpiredToken", "IDPCommunicationError", "IDPRejectedClaim", "InvalidIdentityToken",
        "MalformedPolicyDocument", "PackedPolicyTooLarge", "RegionDisabled", "ValidationError",
        "invalid_request", "invalid_grant", "invalid_client", "invalid_target", "invalid_scope", "invalid_subject_token",
        "unauthorized_client", "unsupported_grant_type", "temporarily_unavailable", "server_error", "access_denied",
        "authentication_error", "permission_error", "invalid_request_error", "not_found_error", "rate_limit_error",
        "api_error", "overloaded_error", "Unauthorized", "Forbidden", "BadRequest", "TooManyRequests"
    };

    internal bool IsConfigured(WorkloadFederationTarget target)
        => target.Kind switch
        {
            WorkloadFederationKind.Aws => target.Get("RoleArn") is not null,
            WorkloadFederationKind.GoogleCloud => WorkloadTrustSetup.GoogleResource(target) is not null,
            WorkloadFederationKind.Azure => Guid.TryParse(target.Get("TenantId"), out _)
                && Guid.TryParse(target.Get("ClientId"), out _),
            WorkloadFederationKind.Kubernetes => ClusterEndpoint(target) is not null,
            WorkloadFederationKind.Anthropic => target.Get("RuleId") is not null && target.Get("OrganizationId") is not null,
            WorkloadFederationKind.OpenAI => target.Get("IssuerId") is not null && target.Get("ServiceAccountId") is not null,
            _ => false
        };

    internal async Task<WorkloadProbeResult> ProbeAsync(WorkloadFederationTarget target, string subject, string token,
        CancellationToken ct)
    {
        using var request = BuildRequest(target, token);
        using var client = clients.CreateClient(ClientName);
        try
        {
            // HTTP client bounds the response and the time spent reading it. Dispose it without retaining credentials.
            using var response = await client.SendAsync(request, ct);
            if ((int)response.StatusCode is >= 300 and < 400)
                return new(false, "target-redirect", (int)response.StatusCode);
            var (accepted, code) = target.Kind == WorkloadFederationKind.Aws
                ? await ReadAwsAsync(response, ct)
                : await ReadJsonAsync(target.Kind, response, subject, ct);
            var reason = response.IsSuccessStatusCode
                ? accepted ? "accepted" : "invalid-target-response"
                : code is not null && SafeCodes.Contains(code) ? code : "target-http-" + (int)response.StatusCode;
            return new(response.IsSuccessStatusCode && accepted, reason, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, "target-timeout");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return new(false, "target-unreachable");
        }
    }

    private static HttpRequestMessage BuildRequest(WorkloadFederationTarget target, string token)
        => target.Kind switch
        {
            WorkloadFederationKind.Aws => Form("https://sts.amazonaws.com/", new()
            {
                ["Action"] = "AssumeRoleWithWebIdentity", ["Version"] = "2011-06-15",
                ["RoleArn"] = target.Get("RoleArn")!, ["RoleSessionName"] = "studio-federation-probe",
                ["DurationSeconds"] = "900", ["WebIdentityToken"] = token
            }),
            WorkloadFederationKind.GoogleCloud => Form("https://sts.googleapis.com/v1/token", new()
            {
                ["grant_type"] = ExchangeGrant, ["subject_token_type"] = JwtTokenType, ["subject_token"] = token,
                ["audience"] = target.Get("ProviderResource")!,
                ["requested_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
                ["scope"] = "https://www.googleapis.com/auth/cloud-platform"
            }),
            WorkloadFederationKind.Azure => Form(
                $"https://login.microsoftonline.com/{Guid.Parse(target.Get("TenantId")!):D}/oauth2/v2.0/token", new()
                {
                    ["grant_type"] = "client_credentials", ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                    ["client_assertion"] = token, ["client_id"] = Guid.Parse(target.Get("ClientId")!).ToString("D"),
                    ["scope"] = target.Get("Scope") ?? "https://management.azure.com/.default"
                }),
            WorkloadFederationKind.Kubernetes => Cluster(target, token),
            WorkloadFederationKind.Anthropic => Json("https://api.anthropic.com/v1/oauth/token", new
            {
                grant_type = JwtBearerGrant, assertion = token,
                federation_rule_id = target.Get("RuleId"), organization_id = target.Get("OrganizationId"),
                service_account_id = target.Get("ServiceAccountId"), workspace_id = target.Get("WorkspaceId")
            }),
            WorkloadFederationKind.OpenAI => Json("https://auth.openai.com/oauth/token", new
            {
                grant_type = ExchangeGrant, subject_token_type = JwtTokenType, subject_token = token,
                identity_provider_id = target.Get("IssuerId"), service_account_id = target.Get("ServiceAccountId")
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };

    private static Uri? ClusterEndpoint(WorkloadFederationTarget target)
        => Uri.TryCreate(target.Get("ClusterUrl"), UriKind.Absolute, out var cluster)
            && cluster.Scheme == "https" && cluster.UserInfo.Length == 0
            && cluster.Query.Length == 0 && cluster.Fragment.Length == 0
            ? new Uri(cluster.AbsoluteUri.TrimEnd('/') + "/apis/authentication.k8s.io/v1/selfsubjectreviews") : null;

    private static HttpRequestMessage Cluster(WorkloadFederationTarget target, string token)
    {
        var request = Json(ClusterEndpoint(target)!.AbsoluteUri,
            new { apiVersion = "authentication.k8s.io/v1", kind = "SelfSubjectReview" });
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static HttpRequestMessage Form(string url, Dictionary<string, string> fields)
        => new(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields) };

    private static HttpRequestMessage Json(string url, object payload)
        => new(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload, options: new JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            })
        };

    private static async Task<(bool Accepted, string? Code)> ReadAwsAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var reader = XmlReader.Create(await response.Content.ReadAsStreamAsync(ct),
                new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit });
            var body = await XDocument.LoadAsync(reader, LoadOptions.None, ct);
            var elements = body.Descendants();
            return (elements.Any(node => node.Name.LocalName == "AssumeRoleWithWebIdentityResult"
                    && node.Elements().Any(child => child.Name.LocalName == "Credentials")),
                elements.FirstOrDefault(node => node.Name.LocalName == "Code")?.Value);
        }
        catch (XmlException)
        {
            return (false, null);
        }
    }

    private static async Task<(bool Accepted, string? Code)> ReadJsonAsync(WorkloadFederationKind kind,
        HttpResponseMessage response, string subject, CancellationToken ct)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = body.RootElement;
            if (response.IsSuccessStatusCode)
            {
                if (kind == WorkloadFederationKind.Kubernetes)
                    return (String(Field(Field(Field(root, "status"), "userInfo"), "username")) == subject, null);
                return (!string.IsNullOrEmpty(String(Field(root, "access_token"))), null);
            }

            var error = Field(root, "error");
            return (false, String(error) ?? String(Field(error, "type")) ?? String(Field(root, "reason")));
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    private static JsonElement Field(JsonElement element, string key)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static string? String(JsonElement element)
        => element.ValueKind == JsonValueKind.String ? element.GetString() : null;
}
