using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed record ModelIdentityLease(string Kind, string TaskKey, string AttemptId, string LeaseId);
internal sealed record ModelIdentity(string Token, DateTimeOffset ExpiresAt);

internal sealed class ProviderFederationClient(
    HttpClient studio, ModelIdentityLease workload, TimeProvider clock)
{
    public async Task<ModelProviderAuthentication?> ReadModeAsync(string provider, CancellationToken ct)
    {
        using var response = await studio.PostAsJsonAsync(ModelProviderAuthentication.Route + "/" + provider,
            new { workload }, ct);
        // A Studio predating WI-6 has no project federation configuration.
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode)
            throw Refused("configuration", response.StatusCode);
        var mode = await response.Content.ReadFromJsonAsync<ModelProviderAuthentication>(cancellationToken: ct);
        return mode?.Mode switch
        {
            ModelProviderAuthentication.Default => null,
            ModelProviderAuthentication.Federated when mode.Target is not null && mode.Audience is not null
                && mode.LifetimeSeconds is >= 60 and <= 3600 => mode,
            _ => throw new InvalidDataException("Studio returned invalid provider authentication metadata.")
        };
    }

    public async Task<ModelIdentity> IssueAsync(ModelProviderAuthentication mode, CancellationToken ct)
    {
        using var response = await studio.PostAsJsonAsync(ModelProviderAuthentication.IssueRoute,
            new { mode.Target, mode.Audience, workload }, ct);
        if (!response.IsSuccessStatusCode)
            throw Refused("issuance", response.StatusCode);
        var identity = await response.Content.ReadFromJsonAsync<ModelIdentity>(cancellationToken: ct);
        var now = clock.GetUtcNow();
        if (identity is null || string.IsNullOrWhiteSpace(identity.Token) || identity.Token.Any(char.IsWhiteSpace)
            || identity.ExpiresAt <= now || identity.ExpiresAt > now.AddMinutes(10))
            throw new InvalidDataException("Studio returned an invalid workload identity.");
        CredentialRedactor.RegisterLiteral(identity.Token);
        return identity;
    }

    private static InvalidOperationException Refused(string stage, HttpStatusCode status)
        => new($"Provider federation {stage} refused (HTTP {(int)status}).");
}

internal sealed class OpenAIProviderExchange(HttpClient provider, TimeProvider clock)
{
    public async Task<string> ExchangeAsync(ModelProviderAuthentication mode, string assertion, CancellationToken ct)
    {
        var began = clock.GetUtcNow();
        using var response = await provider.PostAsJsonAsync(mode.TokenEndpoint, mode.OpenAIExchange(assertion), ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Provider token exchange refused (HTTP {(int)response.StatusCode}).");
        using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: ct);
        if (json?.RootElement is not { ValueKind: JsonValueKind.Object } body
            || !body.TryGetProperty("access_token", out var value) || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { Length: > 0 and <= 8192 } token || token.Any(char.IsWhiteSpace)
            || !body.TryGetProperty("token_type", out var tokenType) || tokenType.ValueKind != JsonValueKind.String
            || !string.Equals(tokenType.GetString(), "Bearer", StringComparison.OrdinalIgnoreCase)
            || !body.TryGetProperty("expires_in", out var lifetime) || lifetime.ValueKind != JsonValueKind.Number
            || !lifetime.TryGetInt32(out var seconds) || seconds <= 0 || seconds > mode.LifetimeSeconds
            || began.AddSeconds(seconds) <= clock.GetUtcNow())
            throw new InvalidDataException("Provider returned an invalid access token or lifetime.");
        CredentialRedactor.RegisterLiteral(token);
        return token;
    }
}
