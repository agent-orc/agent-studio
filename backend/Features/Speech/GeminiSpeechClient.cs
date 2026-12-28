using System.Net;
using System.Text.Json;

namespace AgentStudio.Speech;

/// <summary>The answer to one request: the sound, or why there is none.</summary>
internal sealed record SpeechAnswer(SpeechAudio? Audio, SpeechFailure Failure = default, TimeSpan? RetryAfter = null);

/// <summary>
/// One request to the Gemini Interactions API. The key travels in a header only, and no part of an answer is
/// logged: an error of Google may repeat what was sent.
/// </summary>
internal sealed class GeminiSpeechClient(IHttpClientFactory clients, TimeProvider clock, ILogger<GeminiSpeechClient> logger)
{
    internal const string HttpClientName = "gemini-speech";
    internal const string KeyHeader = "x-goog-api-key";
    internal const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/interactions";

    internal async Task<SpeechAnswer> SpeakAsync(string model, SpeechRequest speech, string key, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = JsonContent.Create(Body(model, speech)) };
            if (!request.Headers.TryAddWithoutValidation(KeyHeader, key)) return new(null, SpeechFailure.KeyRefused);
            using var client = clients.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            if (response.IsSuccessStatusCode)
                return Audio(body) is { } audio ? new(audio) : new(null, SpeechFailure.NoSound);
            var failure = Failure(response.StatusCode, body);
            logger.LogWarning("speech-request-refused model={Model} status={Status} failure={Failure}", model, (int)response.StatusCode, failure);
            return new(null, failure, RetryAfter(response));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException
            || exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("speech-request-failed model={Model} error={Error}", model, exception.GetType().Name);
            return new(null, SpeechFailure.Unavailable);
        }
    }

    private static object Body(string model, SpeechRequest speech) => new
    {
        model,
        input = new[]
        {
            new
            {
                type = "user_input",
                content = new[]
                {
                    new { type = "text", text = speech.Text, annotations = new[] { new { type = "speech_metadata", style = speech.Style } } },
                },
            },
        },
        response_format = new { type = "audio" },
        generation_config = new { speech_config = new[] { new { voice = speech.Voice } } },
    };

    private static SpeechFailure Failure(HttpStatusCode status, byte[] body) => (int)status switch
    {
        429 => SpeechFailure.Quota,
        401 or 403 => SpeechFailure.KeyRefused,
        // Google answers an unknown key with 400 and this reason.
        400 when body.AsSpan().IndexOf("API_KEY_INVALID"u8) >= 0 => SpeechFailure.KeyRefused,
        408 or >= 500 => SpeechFailure.Unavailable,
        _ => SpeechFailure.Rejected,
    };

    private TimeSpan? RetryAfter(HttpResponseMessage response)
        => response.Headers.RetryAfter is { } header ? header.Delta ?? header.Date - clock.GetUtcNow() : null;

    /// <summary>The sound in <c>steps[].content[]</c>; null when the answer holds none that can be read.</summary>
    private static SpeechAudio? Audio(byte[] body)
    {
        try
        {
            using var answer = JsonDocument.Parse(body);
            var pieces = new List<SpeechAudio>();
            foreach (var step in Items(answer.RootElement, "steps"))
                foreach (var content in Items(step, "content"))
                {
                    if (Text(content, "type") != "audio") continue;
                    if (!content.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String
                        || !data.TryGetBytesFromBase64(out var bytes)
                        || SpeechAudio.Read(Text(content, "mime_type"), bytes) is not { } piece) return null;
                    pieces.Add(piece);
                }
            return SpeechAudio.Join(pieces);
        }
        catch (JsonException exception)
        {
            SilentCatch.Note(exception, "GeminiSpeechClient: the answer is not JSON");
            return null;
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray() : [];

    private static string? Text(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
