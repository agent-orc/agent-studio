using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentRunner.DeployAdapters;

internal sealed class FederationFailure(string code) : Exception(code)
{
    internal string Code { get; } = code;
}

/// <summary>Separate transport for target calls. The Studio bearer and lease never enter this client.</summary>
internal sealed class DeployTargetTransport(HttpClient client)
{
    internal static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct,
        bool exchange = false)
    {
        try
        {
            var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return response;
            var status = response.StatusCode;
            response.Dispose();
            throw new FederationFailure((int)status is >= 300 and < 400 ? "federation-target-redirect"
                : status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    || exchange && status == HttpStatusCode.BadRequest ? "federation-token-refused"
                : "federation-target-refused");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FederationFailure("federation-target-timeout");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            throw new FederationFailure("federation-target-unreachable");
        }
    }

    internal async Task<JsonDocument> JsonAsync(HttpRequestMessage request, CancellationToken ct, bool exchange = false)
    {
        using var response = await SendAsync(request, ct, exchange);
        try
        {
            return await response.Content.ReadFromJsonAsync<JsonDocument>(ct)
                ?? throw new FederationFailure("federation-response-invalid");
        }
        catch (JsonException)
        {
            throw new FederationFailure("federation-response-invalid");
        }
    }

    internal static HttpRequestMessage Bearer(HttpMethod method, string url, string token)
    {
        if (token.Length == 0 || token.Any(ch => ch <= ' ' || ch >= 127))
            throw new FederationFailure("federation-response-invalid");
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    internal static JsonElement Field(JsonElement element, string key)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    internal static string? ReadString(JsonElement element, string key)
        => Field(element, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    internal static string RequireString(JsonElement element, string key)
        => ReadString(element, key) is { Length: > 0 } value ? value
            : throw new FederationFailure("federation-response-invalid");

    internal static string OAuthToken(JsonDocument exchange)
    {
        var root = exchange.RootElement;
        var lifetime = Field(root, "expires_in");
        if (!(lifetime.ValueKind == JsonValueKind.Number ? lifetime.TryGetInt32(out var seconds)
                : int.TryParse(ReadString(root, "expires_in"), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out seconds))
            || seconds is <= 0 or > 3600)
            throw new FederationFailure("federation-credential-lifetime-invalid");
        return RequireString(root, "access_token");
    }

    internal static void RequireExpiration(string? value, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        if (!DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var expiry)
            || expiry <= now || expiry > now.AddHours(1))
            throw new FederationFailure("federation-credential-lifetime-invalid");
    }
}
