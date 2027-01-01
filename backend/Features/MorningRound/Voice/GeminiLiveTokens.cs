using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentStudio.MorningRound.Voice;

/// <summary>A token, or why there is none. Neither the key nor Google's answer text is part of a failure.</summary>
internal sealed record VoiceToken(string? Value, DateTimeOffset ExpiresAt, string? Failure = null);

/// <summary>Requests single-use tokens of the Gemini Live API (<c>auth_tokens</c>).</summary>
internal sealed class GeminiLiveTokens(IHttpClientFactory clients, TimeProvider clock, ILogger<GeminiLiveTokens> logger)
{
    internal const string ClientName = "gemini-live-tokens";
    internal const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/auth_tokens";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    /// <summary>The browser connects right after the answer; a token that was not used by then is worthless.</summary>
    internal static readonly TimeSpan StartWithin = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A token for one session. It carries the whole setup and no field mask, so Google takes the setup from the
    /// token and ignores the one a browser sends.
    /// </summary>
    internal async Task<VoiceToken> CreateAsync(string apiKey, JsonObject setup, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var expiresAt = now + Lifetime;
        try
        {
            using var client = clients.CreateClient(ClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(new JsonObject
                {
                    ["uses"] = 1,
                    ["expireTime"] = Timestamp(expiresAt),
                    ["newSessionExpireTime"] = Timestamp(now + StartWithin),
                    ["bidiGenerateContentSetup"] = setup.DeepClone(),
                }),
            };
            request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey.Trim());
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("voice-token-refused status={Status}", (int)response.StatusCode);
                return Failed($"Google refused the conversation (HTTP {(int)response.StatusCode}).");
            }
            using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (answer.RootElement.ValueKind == JsonValueKind.Object && answer.RootElement.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } token)
                return new(token, expiresAt);
            logger.LogWarning("voice-token-missing");
            return Failed("Google answered without a token.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or FormatException
            || exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // The type is enough to act on; a message could repeat a part of the request or of the answer.
            logger.LogWarning("voice-token-failed error={Error}", exception.GetType().Name);
            return Failed(exception is OperationCanceledException ? "Google did not answer in time." : "Google could not be reached.");
        }

        VoiceToken Failed(string reason) => new(null, expiresAt, reason);
    }

    private static string Timestamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
