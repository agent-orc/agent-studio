using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TestSupport;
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

/// <summary>AGT-5446: registered phones and their messages over the real host, a test clock and a stub push service.</summary>
public sealed class OperatorPushTests : IDisposable
{
    private const string Route = "/api/operator/push";
    private const string Current = Route + "/devices/current";
    private const string Endpoint = "https://fcm.googleapis.com/fcm/send/secret-endpoint";
    // clock-independent: the host runs on this test clock. 10:00 in Berlin.
    private static readonly DateTimeOffset At = new(2026, 12, 27, 9, 0, 0, TimeSpan.Zero);

    private readonly TempWorkspace _workspace = new("operator-push");
    // The secret store refuses a key file inside the workspace.
    private readonly TempWorkspace _keys = new("operator-push-keys");
    private readonly FakeTimeProvider _clock = new(At);
    private readonly PushServiceStub _push = new();
    private readonly LogLines _log = new();
    private WebApplicationFactory<Program>? _factory;

    [Fact]
    public async Task Questions_three_minutes_apart_become_one_message_now_and_one_after_ten_minutes()
    {
        WriteQuestion("ALPHA-1", "An old question?");
        Start();
        using var owner = Owner(out _);
        await Register(owner);
        await Pass();
        Assert.Empty(_push.Requests);

        WriteQuestion("ALPHA-2", "Which restore path?");
        await PassAfter(minutes: 1);
        var first = Assert.Single(_push.Requests);
        Assert.Equal(("A question waits for you", "Which restore path?"), Text(first));
        Assert.Equal(("43200", "normal", "decide"), (first.Header("TTL"), first.Header("Urgency"), first.Header("Topic")));
        Assert.Equal("aes128gcm", first.Encoding);

        WriteQuestion("ALPHA-3", "Which host?");
        WriteCard("ALPHA-4", TaskStates.Escalated, "The host is gone");
        for (var minute = 0; minute < 9; minute++) await PassAfter(minutes: 1);
        Assert.Single(_push.Requests);
        await PassAfter(minutes: 1);
        Assert.Equal(2, _push.Requests.Count);
        Assert.Equal(("2 things wait for you", "1 question, 1 stuck card"), Text(_push.Requests[1]));

        await PassAfter(minutes: 10);
        Assert.Equal(2, _push.Requests.Count);
        Assert.DoesNotContain("secret-endpoint", _log.Text);
        Assert.DoesNotContain("Which restore path?", _log.Text);
        Assert.Contains("Push message to phone", _log.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_question_in_the_quiet_time_waits_until_seven_and_an_answered_one_is_left_out(bool answered)
    {
        Start();
        using var owner = Owner(out _);
        await Register(owner);
        await Pass();

        // 23:10 in Berlin.
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 27, 22, 10, 0, TimeSpan.Zero));
        var card = WriteQuestion("ALPHA-2", "Which restore path?");
        await Pass();
        _clock.SetUtcNow(new DateTimeOffset(2026, 12, 28, 5, 50, 0, TimeSpan.Zero));
        if (answered) Directory.Delete(card, recursive: true);
        await Pass();
        await PassAfter(minutes: 9);
        Assert.Empty(_push.Requests);
        await PassAfter(minutes: 1);
        if (answered) Assert.Empty(_push.Requests);
        else Assert.Equal("Which restore path?", Text(Assert.Single(_push.Requests)).Body);
    }

    [Fact]
    public async Task A_failing_push_service_gets_three_more_attempts_after_1_5_and_15_minutes()
    {
        Start();
        using var owner = Owner(out _);
        await Register(owner);
        await Pass();
        _push.Answer = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        WriteQuestion("ALPHA-2", "Which restore path?");

        var attempts = new List<int>();
        for (var minute = 0; minute <= 60; minute++)
        {
            var before = _push.Requests.Count;
            await (minute == 0 ? Pass() : PassAfter(minutes: 1));
            if (_push.Requests.Count > before) attempts.Add(minute);
        }
        Assert.Equal([0, 1, 6, 21], attempts);
        Assert.Equal("http-500", (string?)(await Phones(owner))[0]!["lastError"]);

        // The item is not lost: the next new one takes it along.
        _push.Answer = _ => new HttpResponseMessage(HttpStatusCode.Created);
        WriteQuestion("ALPHA-3", "Which host?");
        await Pass();
        Assert.Equal("2 questions", Text(_push.Requests[^1]).Body);
        var phone = (await Phones(owner))[0]!;
        Assert.Null(phone["lastError"]);
        Assert.NotNull(phone["lastSuccess"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task A_registration_the_push_service_no_longer_knows_is_deleted(HttpStatusCode status)
    {
        Start();
        using var owner = Owner(out _);
        await Register(owner);
        await Pass();
        _push.Answer = _ => new HttpResponseMessage(status);
        WriteQuestion("ALPHA-2", "Which restore path?");
        await Pass();
        Assert.Single(_push.Requests);
        Assert.Empty(Stored());
    }

    [Fact]
    public async Task Registration_has_defaults_can_change_and_never_returns_endpoint_or_keys()
    {
        Start();
        using var owner = Owner(out _);
        var before = JsonNode.Parse(await owner.GetStringAsync(Route))!;
        Assert.Equal(65, Base64Url.DecodeFromChars((string)before["publicKey"]!).Length);
        Assert.Empty(before["devices"]!.AsArray());

        var id = await Register(owner);
        var phone = (await Phones(owner))[0]!;
        Assert.Equal((id, "Phone", "question", true), ((string)phone["id"]!, (string)phone["name"]!, (string)phone["mode"]!, (bool)phone["current"]!));
        Assert.Equal("""{"from":"22:00","to":"07:00","enabled":true}""", phone["quietTime"]!.ToJsonString());

        using (var changed = await owner.PutAsJsonAsync(Current, new { name = "My phone", mode = "number", quietTime = new { from = "20:00", enabled = false } }))
            Assert.Equal(id, (string?)JsonNode.Parse(await changed.Content.ReadAsStringAsync())!["id"]);
        var answer = await owner.GetStringAsync(Route);
        Assert.Equal((string?)before["publicKey"], (string?)JsonNode.Parse(answer)!["publicKey"]);
        Assert.Contains("""{"from":"20:00","to":"07:00","enabled":false}""", answer);
        Assert.DoesNotContain("secret-endpoint", answer);
        Assert.DoesNotContain(_push.P256dh, answer);
        Assert.DoesNotContain(_push.Auth, answer);

        foreach (var endpoint in new[] { "http://fcm.googleapis.com/x", "https://localhost/x",
            "https://fcm.googleapis.com.example.org/x", "https://fcm.googleapis.com:8443/x" })
            await Refused(Subscription(endpoint), "push-endpoint-not-allowed");
        await Refused(new { endpoint = Endpoint, p256dh = Base64Url.EncodeToString(new byte[65]), auth = _push.Auth }, "push-keys-invalid");
        await Refused(new { mode = "all" }, "push-mode-invalid");
        await Refused(new { timeZone = "Mars/Base" }, "push-time-zone-invalid");
        await Refused(new { quietTime = new { from = "7", to = "8" } }, "push-quiet-time-invalid");
        Assert.Single(Stored());

        async Task Refused(object body, string code)
        {
            using var response = await owner.PutAsJsonAsync(Current, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(code, (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]);
        }
    }

    [Fact]
    public async Task A_test_message_goes_out_at_most_three_times_a_minute()
    {
        Start();
        using var owner = Owner(out _);
        await owner.GetStringAsync(Route);
        var test = $"{Route}/devices/{await Register(owner)}/test";
        for (var count = 0; count < 3; count++)
            Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsync(test, null)).StatusCode);
        Assert.Equal(("Agent Studio", "Messages reach this phone."), Text(_push.Requests[0]));
        using var limited = await owner.PostAsync(test, null);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(3, _push.Requests.Count);

        _clock.Advance(TimeSpan.FromMinutes(1));
        _push.Answer = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);
        using var failed = await owner.PostAsync(test, null);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Contains("http-403", await failed.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_person_reaches_only_the_own_phones_and_hears_only_of_readable_projects()
    {
        Start();
        using var owner = Owner(out var principal);
        var ownPhone = await Register(owner);
        using var viewer = Viewer(principal);
        var viewerPhone = await Register(viewer, "https://web.push.apple.com/viewer");
        await Pass();
        Assert.Equal(viewerPhone, (string?)Assert.Single(await Phones(viewer))!["id"]);

        using (var foreign = await viewer.DeleteAsync($"{Route}/devices/{ownPhone}")) Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        using (var foreign = await viewer.PostAsync($"{Route}/devices/{ownPhone}/test", null)) Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        // The viewer belongs to project beta; the escalated card lies in alpha.
        WriteCard("ALPHA-2", TaskStates.Escalated, "The host is gone");
        await PassAfter(minutes: 1);
        Assert.Equal("fcm.googleapis.com", Assert.Single(_push.Requests).Address.Host);
        WriteCard("BETA-1", TaskStates.Escalated, "The beta host is gone", "beta");
        await PassAfter(minutes: 1);
        Assert.Equal(2, _push.Requests.Count);
        Assert.Equal(("web.push.apple.com", "The beta host is gone"), (_push.Requests[1].Address.Host, Text(_push.Requests[1]).Body));

        using (var removed = await viewer.DeleteAsync($"{Route}/devices/{viewerPhone}")) Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal(ownPhone, Assert.Single(Stored()).Id);

        using var stranger = Client();
        using var refused = await stranger.GetAsync(Route);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Theory]
    [InlineData("sign-out")]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("disabled")]
    [InlineData("no-role")]
    public async Task The_registration_ends_with_the_session_the_person_or_the_permission(string cause)
    {
        Start(sessionMinutes: 60);
        using var owner = Owner(out var principal);
        using var viewer = Viewer(principal);
        await Register(viewer);
        await Pass();
        var security = Services.GetRequiredService<AccessSecurityStore>();
        var person = Assert.Single(Stored());
        Assert.NotNull(person.Delivery.Known);

        switch (cause)
        {
            case "sign-out":
                (await viewer.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
                break;
            case "revoked":
                (await viewer.DeleteAsync($"/api/auth/sessions/{person.SessionId}")).EnsureSuccessStatusCode();
                break;
            case "expired":
                _clock.Advance(TimeSpan.FromMinutes(61));
                break;
            case "disabled":
                security.UpdateUser(person.UserId, new UpdateUserRequest(null, null, null, true), principal.Id);
                break;
            case "no-role":
                foreach (var binding in security.ReadIamSnapshot().Bindings.Where(binding => binding.PrincipalId == person.UserId))
                    security.RemoveBinding(binding.Id, principal.Id);
                break;
        }
        WriteCard("BETA-1", TaskStates.Escalated, "The beta host is gone", "beta");
        await Pass();
        Assert.Empty(Stored());
        Assert.Empty(_push.Requests);
    }

    [Fact]
    public async Task A_new_sign_in_on_the_same_phone_replaces_the_old_registration()
    {
        Start();
        using var owner = Owner(out var principal);
        await Register(owner);
        using var viewer = Viewer(principal);
        var id = await Register(viewer);
        Assert.Equal(id, Assert.Single(Stored()).Id);
    }

    [Theory]
    [InlineData("networked")]
    [InlineData("public-demo-readonly")]
    public async Task Switched_off_the_routes_do_not_exist(string profile)
    {
        Start(profile: profile, enabled: profile != "networked");
        using var client = profile == "networked" ? Owner(out _) : Client();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Route)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(Current, Subscription(Endpoint))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{Route}/devices/x/test", null)).StatusCode);
    }

    private IServiceProvider Services => _factory!.Services;

    private void Start(int sessionMinutes = 100_000, string profile = "networked", bool enabled = true)
    {
        var repository = _workspace.Directory("repository");
        _factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("Security:Profile", profile);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace.Path,
                ["Security:Profile"] = profile,
                ["Security:Session:IdleMinutes"] = sessionMinutes.ToString(),
                ["Security:Session:AbsoluteMinutes"] = sessionMinutes.ToString(),
                ["Push:Enabled"] = enabled.ToString(),
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = _keys.Combine("secrets.kek"),
                ["WatchPaths:0:Name"] = "alpha",
                ["WatchPaths:0:Path"] = _workspace.Directory("alpha"),
                ["WatchPaths:0:RootPath"] = repository,
                ["WatchPaths:0:RepositoryPath"] = repository,
                ["WatchPaths:1:Name"] = "beta",
                ["WatchPaths:1:Path"] = _workspace.Directory("beta"),
                ["WatchPaths:1:RootPath"] = repository,
                ["WatchPaths:1:RepositoryPath"] = repository,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider, _clock));
                services.AddHttpClient(WebPushSender.ClientName).ConfigurePrimaryHttpMessageHandler(() => _push);
                services.AddSingleton<ILoggerProvider>(_log);
            });
        });
        if (profile != "networked") return;
        var projects = Services.GetRequiredService<ProjectRegistry>();
        foreach (var project in new[] { "alpha", "beta" })
            projects.EnsureProjectForStorage(_workspace.Combine(project), project, DefaultWorkspace.Id);
        Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
    }

    private async Task Pass()
    {
        // Only marks the board as changed; the pass itself has to read it again, as with no browser open.
        Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        // The decision facts are read again after their sweep interval of at most five seconds.
        _clock.Advance(TimeSpan.FromSeconds(6));
        await Services.GetRequiredService<OperatorPushService>().RunOnceAsync(CancellationToken.None);
    }

    private Task PassAfter(int minutes)
    {
        _clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(6));
        return Pass();
    }

    private IReadOnlyList<PushDevice> Stored() => Services.GetRequiredService<PushDeviceStore>().List();

    private async Task<string> Register(HttpClient person, string endpoint = Endpoint)
    {
        await person.GetStringAsync(Route);
        using var response = await person.PutAsJsonAsync(Current, Subscription(endpoint));
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, content);
        return (string)JsonNode.Parse(content)!["id"]!;
    }

    private object Subscription(string endpoint)
        => new { endpoint, p256dh = _push.P256dh, auth = _push.Auth, timeZone = "Europe/Berlin" };

    private static async Task<JsonArray> Phones(HttpClient person)
        => JsonNode.Parse(await person.GetStringAsync(Route))!["devices"]!.AsArray();

    private (string Title, string Body) Text(PushRequest request)
    {
        var notification = JsonNode.Parse(_push.Decrypt(request.Content))!["notification"]!;
        return ((string)notification["title"]!, (string)notification["body"]!);
    }

    private HttpClient Owner(out StudioUser user)
    {
        var owner = Services.GetRequiredService<AccessSecurityStore>()
            .Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        user = owner.User;
        return Session(owner.SessionToken, owner.CsrfToken);
    }

    private HttpClient Viewer(StudioUser owner)
    {
        var security = Services.GetRequiredService<AccessSecurityStore>();
        var invite = security.InviteUser(new InviteUserRequest("beta.viewer", "Beta Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("beta"))]), owner.Id);
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, "viewer password phrase!"));
        return Session(viewer.SessionToken, viewer.CsrfToken);
    }

    private HttpClient Session(string token, string csrf)
    {
        var http = Client();
        http.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={token}");
        http.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        return http;
    }

    private HttpClient Client()
    {
        var http = _factory!.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        http.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        return http;
    }

    private string WriteQuestion(string key, string question) => WriteCard(key, TaskStates.Preparation, key, decision: new
    {
        question, options = new[] { new { id = "cold", label = "Cold" }, new { id = "warm", label = "Warm" } },
    });

    private string WriteCard(string key, string state, string title, string project = "alpha", object? decision = null)
    {
        var folder = _workspace.Directory(project, state, key);
        var now = _clock.GetUtcNow().UtcDateTime;
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title, state, mode = TaskModes.Coding, kind = decision is null ? "task" : "decision",
            createdBy = "requester", enteredLaneAt = now, createdAt = now, decision,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "## Why\nA test card.");
        return folder;
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _workspace.Dispose();
        _keys.Dispose();
    }

    private sealed record PushRequest(Uri Address, IReadOnlyDictionary<string, string> Headers, string? Encoding, byte[] Content)
    {
        internal string Header(string name) => Headers[name];
    }

    /// <summary>A push service that keeps each request, with the key pair of the phone behind it.</summary>
    private sealed class PushServiceStub : HttpMessageHandler
    {
        private readonly ECDiffieHellman _phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _auth = RandomNumberGenerator.GetBytes(16);

        internal List<PushRequest> Requests { get; } = [];
        internal Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = _ => new(HttpStatusCode.Created);
        internal string P256dh => Base64Url.EncodeToString(WebPushEncryption.Point(_phone.ExportParameters(false)));
        internal string Auth => Base64Url.EncodeToString(_auth);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = await request.Content!.ReadAsByteArrayAsync(ct);
            lock (Requests)
                Requests.Add(new(request.RequestUri!, request.Headers.ToDictionary(header => header.Key,
                    header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase),
                    request.Content.Headers.ContentEncoding.SingleOrDefault(), content));
            return Answer(request);
        }

        /// <summary>The receiving side of RFC 8291.</summary>
        internal string Decrypt(byte[] body)
        {
            var salt = body[..16];
            var sender = body[21..86];
            using var key = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = sender[1..33], Y = sender[33..] },
            });
            var input = HKDF.DeriveKey(HashAlgorithmName.SHA256, _phone.DeriveRawSecretAgreement(key.PublicKey), 32, _auth,
                [.. "WebPush: info\0"u8, .. Base64Url.DecodeFromChars(P256dh), .. sender]);
            using var aes = new AesGcm(HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray()), 16);
            var plain = new byte[body.Length - 86 - 16];
            aes.Decrypt(HKDF.DeriveKey(HashAlgorithmName.SHA256, input, 12, salt, "Content-Encoding: nonce\0"u8.ToArray()),
                body[86..^16], body[^16..], plain);
            return Encoding.UTF8.GetString(plain[..^1]);
        }

        // The host's client factory disposes its handler; the test still reads the requests after that.
        protected override void Dispose(bool disposing) { }
    }

    private sealed class LogLines : ILoggerProvider, ILogger
    {
        private readonly StringBuilder _text = new();
        internal string Text { get { lock (_text) return _text.ToString(); } }
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_text) _text.AppendLine(formatter(state, exception) + exception);
        }
        public void Dispose() { }
    }
}
