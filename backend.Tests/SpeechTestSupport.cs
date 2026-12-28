using System.Net;
using System.Text;
using System.Text.Json;
using AgentStudio.Speech;
using Microsoft.Extensions.Logging;

namespace AgentStudio.Tests;

/// <summary>Google's endpoint: keeps every request and answers one second of sound unless the test says otherwise.</summary>
internal sealed class FakeGoogle : HttpMessageHandler
{
    internal sealed record Request(string Url, string Key, string Body);
    private readonly List<Request> _requests = [];
    internal IReadOnlyList<Request> Requests { get { lock (_requests) return _requests.ToArray(); } }
    internal IEnumerable<string?> Models => Requests.Select(request => JsonDocument.Parse(request.Body).RootElement.GetProperty("model").GetString());
    internal Func<int, HttpResponseMessage> Answer { get; set; } = _ => Pcm();

    internal async Task Requested(int count)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (Requests.Count < count) await Task.Delay(20, limit.Token);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = await request.Content!.ReadAsStringAsync(ct);
        int number;
        lock (_requests)
        {
            _requests.Add(new(request.RequestUri!.ToString(), request.Headers.GetValues(GeminiSpeechClient.KeyHeader).Single(), body));
            number = _requests.Count;
        }
        return Answer(number);
    }

    internal static HttpResponseMessage Pcm() => Json(JsonSerializer.Serialize(new
    {
        steps = new object[]
        {
            new { type = "user_input" },
            new
            {
                type = "model_output",
                content = new[] { new { type = "audio", mime_type = "audio/L16;codec=pcm;rate=24000", data = Convert.ToBase64String(SpeechAudioTests.Tone(24_000, 0.5)) } },
            },
        },
    }));

    internal static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    internal static HttpResponseMessage Error(HttpStatusCode status, string body = "{}") => new(status) { Content = new StringContent(body) };
}

/// <summary>Every line the host logs, with the headers of its HTTP requests.</summary>
internal sealed class CapturedLog : ILoggerProvider, ILogger
{
    private readonly List<string> _lines = [];
    internal IReadOnlyList<string> Lines { get { lock (_lines) return _lines.ToArray(); } }
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_lines) _lines.Add(formatter(state, exception) + exception);
    }
    public void Dispose() { }
}
