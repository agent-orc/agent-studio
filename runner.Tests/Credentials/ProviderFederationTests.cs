using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ProviderFederationTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
    private static readonly ModelProviderAuthentication Mode = new("federated", "openai-test", "urn:test:openai",
        "issuer-fixture", ServiceAccountId: "service-fixture", LifetimeSeconds: 120,
        TokenEndpoint: "https://provider.test/token", ApiBaseUrl: "https://provider.test/v1");

    [Fact]
    public async Task Exchange_uses_the_api_service_account_and_refuses_excessive_token_lifetime()
    {
        var assertion = Guid.NewGuid().ToString("N");
        var access = Guid.NewGuid().ToString("N");
        var expiresIn = Mode.LifetimeSeconds;
        using var provider = new HttpClient(new Handler(async request =>
        {
            using var json = await request.Content!.ReadFromJsonAsync<JsonDocument>();
            var body = json!.RootElement;
            Assert.Equal(Mode.TokenEndpoint, request.RequestUri!.AbsoluteUri);
            Assert.Equal("urn:ietf:params:oauth:grant-type:token-exchange", body.GetProperty("grant_type").GetString());
            Assert.Equal(assertion, body.GetProperty("subject_token").GetString());
            Assert.Equal(Mode.ServiceAccountId, body.GetProperty("service_account_id").GetString());
            return JsonResponse(new { access_token = access, token_type = "Bearer", expires_in = expiresIn });
        }));
        var exchange = new OpenAIProviderExchange(provider, _clock);
        Assert.Equal(access, await exchange.ExchangeAsync(Mode, assertion, CancellationToken.None));
        expiresIn++;
        await Assert.ThrowsAsync<InvalidDataException>(() => exchange.ExchangeAsync(Mode, assertion, CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Native_Claude_identity_path_recovers_after_invalid_issuance_and_delivers_fresh_assertions()
    {
        if (!OperatingSystem.IsLinux() || !ProviderFederationHost.IsAvailable()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var mode = new ModelProviderAuthentication("federated", "claude-test", "urn:test:claude",
            OrganizationId: "organization-fixture", RuleId: "rule-fixture");
        var count = 0;
        using var studio = new HttpClient(new Handler(request =>
        {
            Assert.Equal(ModelProviderAuthentication.IssueRoute, request.RequestUri!.AbsolutePath);
            var token = Guid.NewGuid().ToString("N");
            var now = _clock.GetUtcNow();
            var expiresAt = Interlocked.Increment(ref count) == 1 ? now : now.AddMinutes(10);
            return Task.FromResult(JsonResponse(new ModelIdentity(token, expiresAt)));
        })) { BaseAddress = new Uri("https://studio.test") };
        var client = new ProviderFederationClient(studio, new("task-run", "WI-1", "attempt", "lease"), _clock);
        var diagnostics = new List<string>();
        await using var host = new ProviderFederationHost("anthropic", mode, client, _clock, ct,
            CancellationToken.None, diagnostics.Add);
        var environment = new Dictionary<string, string?> { ["ANTHROPIC_API_KEY"] = Guid.NewGuid().ToString("N") };
        var arguments = new List<string>();
        ProviderAuthEnvironment.ConfigureFederation(environment, arguments, host.Launch);
        Assert.False(environment.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.Equal("rule-fixture", environment["ANTHROPIC_FEDERATION_RULE_ID"]);
        Assert.True(Directory.Exists(environment["CLAUDE_CONFIG_DIR"]));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.Combine(environment["ANTHROPIC_CONFIG_DIR"]!, "credentials")));
        Assert.Equal(["--setting-sources", ""], arguments);
        var identityPath = environment["ANTHROPIC_IDENTITY_TOKEN_FILE"]!;
        Assert.Equal(ProviderFederationHost.AssertionPath(host.Launch), identityPath);

        async Task<string> ReadAssertionAsync()
        {
            var read = Task.Run(() => File.ReadAllText(identityPath), ct);
            while (!read.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                _clock.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Yield();
            }
            return await read;
        }

        var rejected = await ReadAssertionAsync();
        Assert.Equal(0, rejected.Length);
        Assert.Equal(["Provider federation could not deliver an Anthropic identity."], diagnostics);
        var first = await ReadAssertionAsync();
        var second = await ReadAssertionAsync();
        Assert.Equal(3, count);
        Assert.True(Guid.TryParseExact(first, "N", out _));
        Assert.True(Guid.TryParseExact(second, "N", out _));
        Assert.True(first != second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "MachineBound")]
    public async Task Coding_helper_recovers_after_invalid_exchange_or_mode_reply(bool invalidModeReply)
    {
        if (!ProviderFederationHost.IsAvailable()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var rejectFirstRequest = true;
        var access = Guid.NewGuid().ToString("N");
        using var studio = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath == ModelProviderAuthentication.IssueRoute)
            {
                var identity = new ModelIdentity(Guid.NewGuid().ToString("N"), _clock.GetUtcNow().AddMinutes(10));
                return Task.FromResult(JsonResponse(identity));
            }
            Assert.Equal(ModelProviderAuthentication.Route + "/openai", request.RequestUri.AbsolutePath);
            return Task.FromResult(JsonResponse(rejectFirstRequest && invalidModeReply ? Mode with { LifetimeSeconds = 0 } : Mode));
        })) { BaseAddress = new Uri("https://studio.test") };
        using var provider = new HttpClient(new Handler(_ =>
        {
            var lifetime = Mode.LifetimeSeconds + (rejectFirstRequest && !invalidModeReply ? 1 : 0);
            return Task.FromResult(JsonResponse(new { access_token = access, token_type = "Bearer", expires_in = lifetime }));
        }));
        var client = new ProviderFederationClient(studio, new("task-run", "WI-1", "attempt", "lease"), _clock);
        var diagnostics = new List<string>();
        await using var host = new ProviderFederationHost("openai", Mode, client, _clock, ct,
            CancellationToken.None, diagnostics.Add, exchangeClient: provider);
        var socket = ProviderFederationHost.SocketPath(host.Launch);

        using var rejected = new StringWriter();
        Assert.Equal(1, await ProviderFederationHost.RunHelperAsync(socket, rejected, ct));
        Assert.Equal(0, rejected.GetStringBuilder().Length);
        Assert.Equal(["Provider federation could not deliver an OpenAI API access token."], diagnostics);
        Assert.False(File.Exists(ProviderFederationHost.AssertionPath(host.Launch)));

        rejectFirstRequest = false;
        using var recovered = new StringWriter();
        Assert.Equal(0, await ProviderFederationHost.RunHelperAsync(socket, recovered, ct));
        Assert.True(recovered.ToString() == access + "\n");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Coding_helper_reaches_the_model_api_and_gets_no_new_access_after_release()
    {
        if (!ProviderFederationHost.IsAvailable()) return;
        var live = true;
        var issued = new HashSet<string>();
        var exchanged = new HashSet<string>();
        var granted = new Dictionary<string, DateTimeOffset>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var studio = new HttpClient(new Handler(_ =>
        {
            var path = _.RequestUri!.AbsolutePath;
            if (!live) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (path == ModelProviderAuthentication.IssueRoute)
            {
                var token = Guid.NewGuid().ToString("N");
                issued.Add(token);
                return Task.FromResult(JsonResponse(new ModelIdentity(token, _clock.GetUtcNow().AddMinutes(10))));
            }
            Assert.Equal(ModelProviderAuthentication.Route + "/openai", path);
            return Task.FromResult(JsonResponse(Mode));
        })) { BaseAddress = new Uri("https://studio.test") };
        using var provider = new HttpClient(new Handler(async request =>
        {
            if (request.RequestUri!.AbsolutePath == "/token")
            {
                using var json = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken: ct);
                var assertion = json!.RootElement.GetProperty("subject_token").GetString()!;
                Assert.Contains(assertion, issued);
                Assert.True(exchanged.Add(assertion));
                var token = Guid.NewGuid().ToString("N");
                granted[token] = _clock.GetUtcNow().AddSeconds(Mode.LifetimeSeconds);
                return JsonResponse(new { access_token = token, token_type = "Bearer", expires_in = Mode.LifetimeSeconds });
            }
            Assert.Equal("/v1/responses", request.RequestUri.AbsolutePath);
            return new HttpResponseMessage(request.Headers.Authorization is { Scheme: "Bearer", Parameter: { } tokenValue }
                && granted.TryGetValue(tokenValue, out var expiry) && _clock.GetUtcNow() < expiry
                ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
        }));
        var client = new ProviderFederationClient(studio, new("task-run", "WI-1", "attempt", "lease"), _clock);
        var mode = Assert.IsType<ModelProviderAuthentication>(await client.ReadModeAsync("openai", ct));
        var diagnostics = new List<string>();
        await using var host = new ProviderFederationHost("openai", mode, client, _clock, ct,
            CancellationToken.None, diagnostics.Add, exchangeClient: provider);

        var start = new ProcessStartInfo { FileName = "codex", UseShellExecute = false, CreateNoWindow = true };
        var leftovers = new[] { "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN", "CODEX_ACCESS_TOKEN" };
        foreach (var name in leftovers) start.Environment[name] = Guid.NewGuid().ToString("N");
        Assert.Equal(leftovers.Order(), ProviderAuthEnvironment.RemoveOverrides(start.Environment).Order());
        ProviderAuthEnvironment.ConfigureFederation(start.Environment, start.ArgumentList, host.Launch);
        Assert.All(leftovers, name => Assert.False(start.Environment.ContainsKey(name)));
        Assert.True(Directory.Exists(start.Environment["CODEX_HOME"]));
        Assert.Contains("model_provider=\"studio-federated\"", start.ArgumentList);

        var helperSocket = ProviderFederationHost.SocketPath(host.Launch);
        using var first = new StringWriter();
        using var second = new StringWriter();
        Assert.Equal(0, await ProviderFederationHost.RunHelperAsync(helperSocket, first, ct));
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, await ProviderFederationHost.RunHelperAsync(helperSocket, second, ct));
        Assert.Equal(2, exchanged.Count);
        Assert.NotEqual(first.ToString(), second.ToString());
        Assert.False(File.Exists(ProviderFederationHost.AssertionPath(host.Launch)));
        Assert.Empty(Directory.GetFiles(start.Environment["HOME"]!, "*", SearchOption.AllDirectories));

        async Task<HttpStatusCode> CallModelAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Mode.ApiBaseUrl + "/responses");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", second.ToString().Trim());
            using var response = await provider.SendAsync(request, ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await CallModelAsync());
        live = false;
        using var denied = new StringWriter();
        Assert.Equal(1, await ProviderFederationHost.RunHelperAsync(helperSocket, denied, ct));
        Assert.Empty(denied.ToString());
        Assert.Equal(2, issued.Count);
        _clock.Advance(TimeSpan.FromSeconds(Mode.LifetimeSeconds));
        Assert.Equal(HttpStatusCode.Unauthorized, await CallModelAsync());
        Assert.All(granted.Keys, token => Assert.DoesNotContain(diagnostics, message => message.Contains(token)));
    }

    private static HttpResponseMessage JsonResponse<T>(T payload)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }
}
