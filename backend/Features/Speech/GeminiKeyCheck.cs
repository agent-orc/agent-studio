using System.Net;

namespace AgentStudio.Speech;

/// <summary>What Google said about a key, in the words of the test route.</summary>
public static class GeminiKeyResults
{
    public const string Ok = "ok";
    public const string Refused = "refused";
    public const string Quota = "quota";
    public const string Unreachable = "unreachable";

    /// <summary>Google answers 400 to a malformed or unknown key, 401 or 403 to one without the right.</summary>
    public static string From(HttpStatusCode status) => status switch
    {
        HttpStatusCode.OK => Ok,
        HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Refused,
        HttpStatusCode.TooManyRequests => Quota,
        _ => Unreachable,
    };
}

/// <summary>
/// Lists the models of a key at Google. The request carries the key and nothing
/// of the workspace. Only the status is used: Google's text can repeat the key,
/// so neither its body nor an exception message is read, returned or logged.
/// </summary>
public sealed class GeminiKeyCheck(IHttpClientFactory clients, TimeProvider clock)
{
    public const string ClientName = "gemini-key-check";
    public const string ModelsUrl = "https://generativelanguage.googleapis.com/v1beta/models";
    public const string KeyHeader = "x-goog-api-key";
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    public async Task<string> RunAsync(string key, CancellationToken ct)
    {
        // Such a key cannot be sent as a header, and the exception would name it.
        if (key.Length == 0 || key.Any(character => character is <= ' ' or > '~')) return GeminiKeyResults.Refused;

        using var limit = new CancellationTokenSource(Limit, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelsUrl);
        request.Headers.Add(KeyHeader, key);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
            return GeminiKeyResults.From(response.StatusCode);
        }
        catch (HttpRequestException) { return GeminiKeyResults.Unreachable; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return GeminiKeyResults.Unreachable; }
    }
}
