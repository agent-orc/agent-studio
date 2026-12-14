namespace AgentStudio.TaskServer.Contracts;

/// <summary>Provider wire requests shared by the Studio trust probe and the deploy runner.</summary>
public static class WorkloadFederationRequests
{
    public const string GoogleCloudScope = "https://www.googleapis.com/auth/cloud-platform";
    public const string JwtTokenType = "urn:ietf:params:oauth:token-type:jwt";
    public const string ExchangeGrant = "urn:ietf:params:oauth:grant-type:token-exchange";

    public static HttpRequestMessage Aws(string stsHost, string roleArn, string session, string duration, string token)
        => Form($"https://{stsHost}/", new()
        {
            ["Action"] = "AssumeRoleWithWebIdentity", ["Version"] = "2011-06-15",
            ["RoleArn"] = roleArn, ["RoleSessionName"] = session,
            ["DurationSeconds"] = duration, ["WebIdentityToken"] = token
        });

    public static HttpRequestMessage Google(string providerResource, string token)
        => Form("https://sts.googleapis.com/v1/token", new()
        {
            ["grant_type"] = ExchangeGrant, ["subject_token_type"] = JwtTokenType, ["subject_token"] = token,
            ["audience"] = providerResource, ["requested_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["scope"] = GoogleCloudScope
        });

    public static HttpRequestMessage Azure(Guid tenant, Guid client, string scope, string token)
        => Form($"https://login.microsoftonline.com/{tenant:D}/oauth2/v2.0/token", new()
        {
            ["grant_type"] = "client_credentials", ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = token, ["client_id"] = client.ToString("D"), ["scope"] = scope
        });

    private static HttpRequestMessage Form(string url, Dictionary<string, string> fields)
        => new(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields) };
}
