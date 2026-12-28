using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.Speech;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5605: POST /api/workspace/gemini/test, with the key stored through the real secret routes.</summary>
public sealed class GeminiKeyEndpointTests : IDisposable
{
    private const string TestRoute = "/api/workspace/gemini/test";
    private const string SecretsRoute = "/api/secrets/workspace";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gemini-key-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero));
    private readonly Google _google = new();
    private readonly Logs _logs = new();
    private readonly string _key = "fake-gemini-" + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Without_an_active_key_the_test_says_so_and_does_not_ask_google()
    {
        using var factory = Factory(SecurityProfiles.Local);
        using var client = LocalClient(factory);
        await AssertMissing();

        await Store(client, _key);
        using (var revoked = await client.PostAsJsonAsync($"{SecretsRoute}/{SecretAccessPolicy.GeminiApiKeyName}/revoke", new { }))
            Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        await AssertMissing();

        async Task AssertMissing()
        {
            using var response = await client.PostAsync(TestRoute, null);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains("gemini-key-missing", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Empty(_google.Requests);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "ok")]
    [InlineData(HttpStatusCode.BadRequest, "refused")]
    [InlineData(HttpStatusCode.Unauthorized, "refused")]
    [InlineData(HttpStatusCode.Forbidden, "refused")]
    [InlineData(HttpStatusCode.TooManyRequests, "quota")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "unreachable")]
    [InlineData(HttpStatusCode.Redirect, "unreachable")]
    public async Task Googles_status_becomes_one_of_four_answers_and_its_text_stays_out(HttpStatusCode status, string expected)
    {
        // Google repeats the key in the body of an error.
        _google.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent($"API key not valid: {_key}"),
        });
        using var factory = Factory(SecurityProfiles.Local);
        using var client = LocalClient(factory);
        await Store(client, _key);

        Assert.Equal(expected, await Result(client));

        var sent = Assert.Single(_google.Requests);
        Assert.Equal((HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models", _key, false), sent);
        await AssertKeyStaysSecret(client);
        using var record = JsonDocument.Parse(await client.GetStringAsync($"{SecretsRoute}/{SecretAccessPolicy.GeminiApiKeyName}"));
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, record.RootElement.GetProperty("lastUsedAt").GetDateTime());
        Assert.Equal("gemini-key-test", record.RootElement.GetProperty("lastUsedPurpose").GetString());
    }

    [Fact]
    public async Task A_failed_connection_that_names_the_key_is_unreachable_and_leaks_nothing()
    {
        _google.Answer = (_, _) => throw new HttpRequestException($"Connection refused for {_key}");
        using var factory = Factory(SecurityProfiles.Local);
        using var client = LocalClient(factory);
        await Store(client, _key);

        Assert.Equal("unreachable", await Result(client));
        await AssertKeyStaysSecret(client);
    }

    [Fact]
    public async Task Google_gets_ten_seconds()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _google.Answer = async (_, ct) =>
        {
            asked.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The request was not stopped.");
        };
        using var factory = Factory(SecurityProfiles.Local);
        using var client = LocalClient(factory);
        await Store(client, _key);

        var result = Result(client);
        await asked.Task;
        _clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(result.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("unreachable", await result);
    }

    [Fact]
    public async Task A_key_that_cannot_be_a_header_is_refused_without_a_request()
    {
        using var factory = Factory(SecurityProfiles.Local);
        using var client = LocalClient(factory);
        await Store(client, _key + "\nX-Other: 1");

        Assert.Equal("refused", await Result(client));
        Assert.Empty(_google.Requests);
        await AssertKeyStaysSecret(client);
    }

    [Fact]
    public async Task Only_the_owner_tests_the_key()
    {
        using var factory = Factory(SecurityProfiles.Networked);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false,
        });
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        using (var stored = await Send(SecretsRoute, new { name = SecretAccessPolicy.GeminiApiKeyName, value = _key }, owner.SessionToken, owner.CsrfToken))
            Assert.Equal(HttpStatusCode.Created, stored.StatusCode);

        using (var anonymous = await Send(TestRoute, null, null, null))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        foreach (var role in new[] { StudioRoles.Operator, StudioRoles.Contributor, StudioRoles.Viewer })
        {
            // A contributor needs named projects.
            string[] projects = role == StudioRoles.Contributor ? ["demo"] : ["*"];
            var invitation = store.InviteUser(new InviteUserRequest(role + ".person", role, role, projects));
            var person = store.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, "another long password for a person!"));
            using var refused = await Send(TestRoute, null, person.SessionToken, person.CsrfToken);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        Assert.Empty(_google.Requests);

        using var allowed = await Send(TestRoute, null, owner.SessionToken, owner.CsrfToken);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Single(_google.Requests);

        async Task<HttpResponseMessage> Send(string path, object? body, string? session, string? csrf)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
                request.Headers.Add("X-CSRF-Token", csrf);
                request.Headers.Add("Sec-Fetch-Site", "same-origin");
            }
            return await client.SendAsync(request);
        }
    }

    private static HttpClient LocalClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private static async Task Store(HttpClient client, string key)
    {
        using var response = await client.PostAsJsonAsync(SecretsRoute, new { name = SecretAccessPolicy.GeminiApiKeyName, value = key });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.DoesNotContain(key, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private async Task<string?> Result(HttpClient client)
    {
        using var response = await client.PostAsync(TestRoute, null);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(body);
        // The answer has one field, so Google's text has no place in it.
        return Assert.Single(json.RootElement.EnumerateObject()).Value.GetString();
    }

    /// <summary>Not in the audit answer, not in a trace log line, not in a file of the installation.</summary>
    private async Task AssertKeyStaysSecret(HttpClient client)
    {
        var audit = await client.GetStringAsync("/api/secrets/audit");
        Assert.Contains("gemini-key-test", audit, StringComparison.Ordinal);
        Assert.DoesNotContain(_key, audit, StringComparison.Ordinal);
        Assert.NotEmpty(_logs.Lines);
        Assert.DoesNotContain(_logs.Lines, line => line.Contains(_key, StringComparison.Ordinal));
        Assert.DoesNotContain(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), file =>
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Contains(_key, StringComparison.Ordinal);
        });
    }

    private WebApplicationFactory<Program> Factory(string profile) => new TestHostFactory().WithWebHostBuilder(host =>
    {
        host.UseEnvironment("Test");
        host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:Profile"] = profile,
            ["AllowedHosts"] = "*",
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["Secrets:KeyFile"] = Path.Combine(_root, "keys", "secrets.kek"),
            ["Secrets:KeyEnvironmentVariable"] = "AGENT_STUDIO_TEST_UNSET_KEK_" + Guid.NewGuid().ToString("N"),
        }));
        host.ConfigureTestServices(services =>
        {
            TestHostFactory.RemoveBackgroundHostedServices(services);
            services.RemoveAll<AccessSecurityStore>();
            services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddHttpClient(GeminiKeyCheck.ClientName).ConfigurePrimaryHttpMessageHandler(() => _google);
            services.AddLogging(logging => logging.AddProvider(_logs).AddFilter<Logs>(null, LogLevel.Trace));
        });
    });

    private sealed class Google : HttpMessageHandler
    {
        public ConcurrentQueue<(HttpMethod Method, string Address, string Key, bool HasBody)> Requests { get; } = [];
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Answer { get; set; } =
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue((request.Method, request.RequestUri!.ToString(),
                Assert.Single(request.Headers.GetValues("x-goog-api-key")), request.Content is not null));
            return Answer(request, ct);
        }
    }

    [ProviderAlias("GeminiKeyTest")]
    private sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);
        public void Dispose() { }
    }
}
