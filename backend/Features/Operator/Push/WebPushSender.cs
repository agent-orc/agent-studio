using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using AgentStudio.Secrets;

namespace AgentStudio.Operator;

internal enum PushOutcome
{
    Delivered,
    /// <summary>The push service no longer knows the registration.</summary>
    Gone,
    /// <summary>A later attempt can succeed.</summary>
    Retry,
    Rejected,
}

/// <summary><see cref="Error"/> is a short code a person may see, never an address or a text from the push service.</summary>
internal sealed record PushSendResult(PushOutcome Outcome, string? Error = null, TimeSpan? RetryAfter = null);

/// <summary>
/// Encrypts one message and posts it to the phone's push service. The log line has the phone id and the
/// status; the client is registered without the HTTP loggers, which would write the endpoint.
/// </summary>
internal sealed class WebPushSender(IHttpClientFactory clients, VapidKeyStore keys, TimeProvider clock,
    ILogger<WebPushSender> logger)
{
    internal const string ClientName = "operator-push";
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const int TimeToLiveSeconds = 43_200;

    internal async Task<PushSendResult> SendAsync(PushDevice device, PushMessage message, CancellationToken ct)
    {
        var result = await PostAsync(device, message, ct);
        logger.LogInformation("Push message to phone {PhoneId}: {Status}", device.Id, result.Error ?? "delivered");
        return result;
    }

    private async Task<PushSendResult> PostAsync(PushDevice device, PushMessage message, CancellationToken ct)
    {
        try
        {
            if (await keys.FindAsync(ct) is not { } key) return new(PushOutcome.Rejected, "signing-key-missing");
            var endpoint = new Uri(device.Endpoint);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Content = new ByteArrayContent(WebPushEncryption.Encrypt(message.ToPayload(), device.P256dh, device.Auth));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.TryAddWithoutValidation("Authorization", key.Authorization(endpoint, clock.GetUtcNow()));
            request.Headers.Add("TTL", TimeToLiveSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add("Urgency", "normal");
            request.Headers.Add("Topic", "decide");
            using var client = clients.CreateClient(ClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return Read(response);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(PushOutcome.Retry, "timeout");
        }
        catch (HttpRequestException)
        {
            return new(PushOutcome.Retry, "unreachable");
        }
        catch (Exception exception) when (exception is SecretKeyUnavailableException or SecretBackendException
            or SecretIntegrityException or CryptographicException or ArgumentException or FormatException)
        {
            // The type only: the message could repeat a part of the registration.
            logger.LogWarning("Push message to phone {PhoneId} could not be prepared ({FailureType})", device.Id,
                exception.GetType().Name);
            return new(exception is SecretBackendException ? PushOutcome.Retry : PushOutcome.Rejected, "not-prepared");
        }
    }

    private PushSendResult Read(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return new(PushOutcome.Delivered);
        var status = (int)response.StatusCode;
        var error = $"http-{status}";
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return new(PushOutcome.Gone, error);
        if (response.StatusCode is not HttpStatusCode.TooManyRequests && status < 500) return new(PushOutcome.Rejected, error);
        var asked = response.Headers.RetryAfter;
        return new(PushOutcome.Retry, error, asked?.Delta ?? (asked?.Date is { } date ? date - clock.GetUtcNow() : null));
    }
}
