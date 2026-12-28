using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.MorningRound;
using AgentStudio.Secrets;
using AgentStudio.Speech;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5606: from a stored text to a sound that can be played, against a fake Google endpoint.</summary>
public sealed class RoundSpeechEndpointTests : IDisposable
{
    private const string Route = "/api/projects/Harbor/morning-round/speech";
    private const string Budget = "/api/workspace/speech";
    private readonly PauseClock _clock = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "round-speech-" + Guid.NewGuid().ToString("N"));
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "round-speech-keys-" + Guid.NewGuid().ToString("N"));
    // Built at run time: no key-shaped value stands in the source.
    private readonly string _key = "key-" + Guid.NewGuid().ToString("N");
    private readonly FakeGoogle _google = new();
    private readonly CapturedLog _log = new();

    public RoundSpeechEndpointTests() => _clock.SetUtcNow(new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task A_written_text_is_spoken_once_and_played_from_the_store()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Write(factory);
        Assert.Equal("preparing", (await Read(client)).GetProperty("state").GetString());

        await Prepare(factory);
        var answer = await Read(client);
        Assert.Equal("ready", answer.GetProperty("state").GetString());
        var member = Assert.Single(answer.GetProperty("members").EnumerateArray());
        Assert.Equal(("quality-lead-agt", "quality-lead", "Kore", 1.0), (member.GetProperty("instanceId").GetString(),
            member.GetProperty("roleId").GetString(), member.GetProperty("voice").GetString(), member.GetProperty("rate").GetDouble()));
        Assert.Equal(JsonValueKind.Null, member.GetProperty("fixedParts").ValueKind);
        var parts = member.GetProperty("parts").EnumerateArray().ToArray();
        Assert.Equal(["12 bugs are open.", "A G T 12 waits for a decision."], parts.Select(part => part.GetProperty("text").GetString()));
        Assert.All(parts, part => Assert.Equal((1.0, 12), (part.GetProperty("seconds").GetDouble(), part.GetProperty("levels").GetArrayLength())));

        // The request is the one that was tried against Google.
        var sent = _google.Requests[0];
        Assert.Equal((GeminiSpeechClient.Endpoint, _key), (sent.Url, sent.Key));
        using var expected = JsonDocument.Parse("""
            {"model": "gemini-3.8-flash-tts", "input": [{"type": "user_input", "content": [{"type": "text", "text": "12 bugs are open.",
             "annotations": [{"type": "speech_metadata", "style": "calm, friendly, clear"}]}]}], "response_format": {"type": "audio"},
             "generation_config": {"speech_config": [{"voice": "Kore"}]}}
            """);
        using var body = JsonDocument.Parse(sent.Body);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, body.RootElement), sent.Body);

        // The same text again, after a restart and on another pass, sends nothing.
        Write(factory);
        await Prepare(factory);
        await Prepare(factory);
        Assert.Equal(2, _google.Requests.Count);

        var url = parts[0].GetProperty("url").GetString()!;
        using var whole = await client.GetAsync(url);
        Assert.Equal("audio/wav", whole.Content.Headers.ContentType!.MediaType);
        Assert.True(whole.Headers.CacheControl!.Private);
        var wav = await whole.Content.ReadAsByteArrayAsync();
        Assert.Equal(44 + 48_000, wav.Length);
        using var range = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new RangeHeaderValue(44, 143) } };
        using var part = await client.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(new ContentRangeHeaderValue(44, 143, wav.Length), part.Content.Headers.ContentRange);
        Assert.Equal(wav[44..144], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Budget + "/sounds/" + new string('0', 64))).StatusCode);

        var budget = await Json(client, Budget);
        Assert.True(budget.GetProperty("calculated").GetBoolean());
        Assert.InRange(budget.GetProperty("usedUsd").GetDouble(), 0.00045, 0.00048);
        await KeyAppearsNowhere(client, url);
    }

    [Fact]
    public async Task The_voice_of_the_team_file_speaks_and_a_new_one_is_prepared_when_the_page_asks()
    {
        var team = new StoredVoice();
        using var factory = Factory(host: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<ITeamMemberPresentations>(team));
            services.AddHostedService<RoundSpeechWorker>();
        });
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        team.Speech = """{ "voice": "Puck", "rate": 1.15 }""";
        Write(factory);
        var member = await Spoken("Puck");
        Assert.Equal((1.15, 2), (member.GetProperty("rate").GetDouble(), member.GetProperty("fixedParts").GetInt32()));
        Assert.Equal(2, _google.Requests.Count);

        // Speed alone needs no new sound, and the clock of the worker stands still: the read wakes it.
        team.Speech = """{ "voice": "Leda", "rate": 0.9 }""";
        Assert.Equal(0.9, (await Spoken("Leda")).GetProperty("rate").GetDouble());
        Assert.Equal(4, _google.Requests.Count);

        async Task<JsonElement> Spoken(string voice)
        {
            await Eventually(async () => (await Read(client)).GetProperty("state").GetString() == "ready");
            var spoken = Assert.Single((await Read(client)).GetProperty("members").EnumerateArray());
            Assert.Equal((voice, 2), (spoken.GetProperty("voice").GetString(), spoken.GetProperty("parts").GetArrayLength()));
            return spoken;
        }
    }

    /// <summary>A published team file with one voice for the member of the round.</summary>
    private sealed class StoredVoice : ITeamMemberPresentations
    {
        internal string Speech { get; set; } = "{}";

        public TeamMemberPresentationLookup For(string workspaceId, string? projectId) => new(new Dictionary<string, string>
        {
            [new TeamScope(workspaceId, projectId).Path] = $$"""
                { "schemaVersion": 1, "members": ["quality-lead-agt"], "relations": [], "rights": [], "memberSettings": {
                  "quality-lead-agt": { "presentation": { "answerLength": { "chat": 2, "alert": 1, "round": 2 }, "speech": {{Speech}} } } } }
                """,
        }, workspaceId, projectId);
    }

    [Fact]
    public async Task With_the_setting_off_nothing_is_sent()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await StoreKey(factory);
        Write(factory);
        await Prepare(factory);
        var answer = await Read(client);
        Assert.Equal("off", answer.GetProperty("state").GetString());
        Assert.Equal(0, answer.GetProperty("members").GetArrayLength());
        Assert.False((await Json(client, Route + "/setting")).GetProperty("enabled").GetBoolean());
        Assert.Empty(_google.Requests);
    }

    [Fact]
    public async Task Switching_the_setting_off_stops_the_next_request()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Write(factory);
        _google.Answer = _ =>
        {
            factory.Services.GetRequiredService<ProjectSettingsService>().SetReadMorningRoundAloud("Harbor", false);
            return FakeGoogle.Pcm();
        };
        await Prepare(factory);
        Assert.Single(_google.Requests);
    }

    [Fact]
    public async Task Without_a_key_the_state_says_so_and_a_new_key_continues()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        Write(factory);
        await Prepare(factory);
        Assert.Equal("no-key", (await Read(client)).GetProperty("state").GetString());
        Assert.Empty(_google.Requests);
        using var sample = await client.PostAsJsonAsync(Budget + "/sample", new { voice = "Puck" });
        Assert.Equal((HttpStatusCode.Conflict, "no-key"), (sample.StatusCode, await ErrorCode(sample)));

        // A key that Google refuses is asked once, not once per text.
        await StoreKey(factory);
        _google.Answer = _ => FakeGoogle.Error(HttpStatusCode.BadRequest, """{"error":{"details":[{"reason":"API_KEY_INVALID"}]}}""");
        await Prepare(factory);
        await Prepare(factory);
        Assert.Single(_google.Requests);
        Assert.Equal("no-key", (await Read(client)).GetProperty("state").GetString());

        _google.Answer = _ => FakeGoogle.Pcm();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await StoreKey(factory);
        await Prepare(factory);
        Assert.Equal("ready", (await Read(client)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task At_the_monthly_limit_nothing_is_sent_until_the_next_month()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Assert.Equal(5, (await Json(client, Budget)).GetProperty("monthlyLimitUsd").GetDecimal());
        foreach (var wrong in new object[] { new { monthlyLimitUsd = -1 }, new { monthlyLimitUsd = 1_001 }, new { } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Budget + "/limit", wrong)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Budget + "/limit", new { monthlyLimitUsd = 0.0002m })).StatusCode);

        Write(factory);
        await Prepare(factory);
        // The first sound reaches the limit; the second is not requested, and the first stays playable.
        Assert.Single(_google.Requests);
        var answer = await Read(client);
        Assert.Equal("limit", answer.GetProperty("state").GetString());
        Assert.Equal(1, answer.GetProperty("members")[0].GetProperty("parts").GetArrayLength());
        using var sample = await client.PostAsJsonAsync(Budget + "/sample", new { voice = "Puck" });
        Assert.Equal((HttpStatusCode.Conflict, "limit"), (sample.StatusCode, await ErrorCode(sample)));

        _clock.Advance(TimeSpan.FromDays(4));
        Assert.Equal("preparing", (await Read(client)).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(Budget + "/limit", new { monthlyLimitUsd = 5 })).StatusCode);
        await Prepare(factory);
        Assert.Equal("ready", (await Read(client)).GetProperty("state").GetString());
        // From January Google charges twice as much.
        Assert.InRange((await Json(client, Budget)).GetProperty("usedUsd").GetDouble(), 0.00045, 0.00048);
    }

    [Fact]
    public async Task An_unreadable_budget_sends_nothing()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Write(factory);
        Directory.CreateDirectory(Path.Combine(_root, ".metadata", "speech"));
        File.WriteAllText(Path.Combine(_root, ".metadata", "speech", "budget.json"), "{ broken");
        await Prepare(factory);
        Assert.Empty(_google.Requests);
        using var response = await client.GetAsync(Route);
        Assert.Equal((HttpStatusCode.InternalServerError, "speech-unreadable"), (response.StatusCode, await ErrorCode(response)));
    }

    [Fact]
    public async Task A_quota_answer_uses_the_second_model_and_waits_for_the_minute_limit()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Write(factory, details: []);
        _google.Answer = number => number < 3 ? FakeGoogle.Error(HttpStatusCode.TooManyRequests) : FakeGoogle.Pcm();
        var pass = Prepare(factory);
        await PassPause(TimeSpan.FromSeconds(60));
        await pass;
        Assert.Equal(["gemini-3.8-flash-tts", "gemini-3.8-flash-lite-tts", "gemini-3.8-flash-lite-tts"], _google.Models);
        Assert.Equal("ready", (await Read(client)).GetProperty("state").GetString());
        // The sound of the second model counts for the text.
        await Prepare(factory);
        Assert.Equal(3, _google.Requests.Count);
    }

    [Fact]
    public async Task An_answer_without_sound_ends_after_three_tries_and_leaves_the_round()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Write(factory, details: []);
        _google.Answer = _ => FakeGoogle.Json("""{"steps":[{"type":"model_output","content":[{"type":"text","text":"Hello."}]}]}""");
        var pass = Prepare(factory);
        await PassPause(TimeSpan.FromSeconds(5));
        await PassPause(TimeSpan.FromSeconds(5));
        await pass;
        await Prepare(factory);
        Assert.Equal(3, _google.Requests.Count);
        Assert.Equal("none", (await Read(client)).GetProperty("state").GetString());
        Assert.Equal("written", (await Json(client, "/api/projects/Harbor/morning-round")).GetProperty("members")[0].GetProperty("state").GetString());

        // Switching the setting on again is the Owner's retry.
        _google.Answer = _ => FakeGoogle.Pcm();
        await SwitchOn(client);
        await Prepare(factory);
        Assert.Equal("ready", (await Read(client)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_sample_is_spoken_once_and_counts_against_the_limit()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await StoreKey(factory);
        foreach (var wrong in new object[] { new { voice = "Nobody" }, new { }, new { voice = "Puck", style = new string('x', 201) }, new { voice = "Puck", style = "a\nb" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Budget + "/sample", wrong)).StatusCode);
        Assert.Empty(_google.Requests);

        async Task<JsonElement> Sample(object request)
        {
            using var response = await client.PostAsJsonAsync(Budget + "/sample", request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            return JsonDocument.Parse(body).RootElement.Clone();
        }

        // The project setting is off: a sample needs the key only.
        var first = await Sample(new { voice = "Puck" });
        Assert.Equal((1.0, SpeechEndpoints.SampleText), (first.GetProperty("seconds").GetDouble(), first.GetProperty("text").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(first.GetProperty("url").GetString())).StatusCode);
        Assert.Equal(first.GetProperty("url").GetString(), (await Sample(new { voice = "Puck", style = " " })).GetProperty("url").GetString());
        Assert.Single(_google.Requests);
        Assert.Contains(SpeechEndpoints.SampleText, _google.Requests[0].Body);
        await Sample(new { voice = "Puck", style = "excited" });
        Assert.Equal(2, _google.Requests.Count);
        Assert.True((await Json(client, Budget)).GetProperty("usedUsd").GetDecimal() > 0);

        // A person waits for the answer, so there is no pause.
        _google.Answer = _ => FakeGoogle.Error(HttpStatusCode.TooManyRequests);
        using var busy = await client.PostAsJsonAsync(Budget + "/sample", new { voice = "Leda" });
        Assert.Equal((HttpStatusCode.BadGateway, "speech-failed"), (busy.StatusCode, await ErrorCode(busy)));
        Assert.Equal(4, _google.Requests.Count);
    }

    [Fact]
    public async Task A_sound_goes_when_no_round_of_the_last_seven_days_uses_it()
    {
        using var factory = Factory();
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Write(factory);
        await Prepare(factory);
        var parts = (await Read(client)).GetProperty("members")[0].GetProperty("parts").EnumerateArray()
            .Select(part => part.GetProperty("url").GetString()!).ToArray();
        var orphan = Path.Combine(_root, ".metadata", "speech", "sounds", new string('a', 64) + ".wav");
        File.WriteAllText(orphan, "interrupted");
        File.SetLastWriteTimeUtc(orphan, _clock.GetUtcNow().UtcDateTime.AddDays(-2));

        // Six days later another round says only the first sentence again.
        _clock.Advance(TimeSpan.FromDays(6));
        Write(factory, details: [], day: 6);
        await Prepare(factory);
        Assert.False(File.Exists(orphan));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(parts[1])).StatusCode);

        _clock.Advance(TimeSpan.FromDays(3));
        await Prepare(factory);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(parts[0])).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(parts[1])).StatusCode);

        // An old round is not spoken again.
        _clock.Advance(TimeSpan.FromDays(6));
        await Prepare(factory);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(parts[0])).StatusCode);
        Assert.Equal("none", (await Read(client)).GetProperty("state").GetString());
        Assert.Equal(2, _google.Requests.Count);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, ".metadata", "speech", "sounds")));
    }

    [Fact]
    public async Task The_worker_speaks_what_a_restart_left_and_every_new_text()
    {
        using var factory = Factory(host: services => services.AddHostedService<RoundSpeechWorker>());
        using var client = Client(factory);
        await SwitchOn(client);
        await StoreKey(factory);
        Write(factory);
        await _google.Requested(2);
        await Eventually(async () => (await Read(client)).GetProperty("state").GetString() == "ready");
    }

    [Fact]
    public async Task Only_the_owner_reads_plays_and_changes_the_sound()
    {
        using var factory = Factory(SecurityProfiles.Networked);
        var project = Project(factory);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var first = store.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        var owner = (first.SessionToken, first.CsrfToken);
        await StoreKey(factory);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

        async Task<HttpStatusCode> Send((string Session, string Csrf)? person, HttpMethod method, string route, object? body = null)
        {
            using var request = new HttpRequestMessage(method, route);
            if (person is { } signedIn)
            {
                request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={signedIn.Session}");
                request.Headers.Add("X-CSRF-Token", signedIn.Csrf);
                request.Headers.Add("Sec-Fetch-Site", "same-origin");
            }
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await Send(owner, HttpMethod.Put, Route + "/setting", new { enabled = true }));
        Write(factory);
        await Prepare(factory);
        var sound = Directory.GetFiles(Path.Combine(_root, ".metadata", "speech", "sounds"), "*.wav")
            .Select(path => SpeechEndpoints.SoundPrefix + Path.GetFileNameWithoutExtension(path)).First();
        (HttpMethod Method, string Route, object? Body)[] routes =
        [
            (HttpMethod.Get, Route, null), (HttpMethod.Get, sound, null), (HttpMethod.Get, Budget, null),
            (HttpMethod.Put, Budget + "/limit", new { monthlyLimitUsd = 50 }), (HttpMethod.Post, Budget + "/sample", new { voice = "Kore" }),
            (HttpMethod.Put, Route + "/setting", new { enabled = false }),
        ];
        foreach (var role in new[] { StudioRoles.Operator, StudioRoles.Contributor })
        {
            var invitation = store.InviteUser(new InviteUserRequest(role + ".person", role, role, [project.Id]));
            var person = store.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, "another long password for a person!"));
            foreach (var (method, route, body) in routes)
                Assert.Equal((route, HttpStatusCode.Forbidden), (route, await Send((person.SessionToken, person.CsrfToken), method, route, body)));
        }
        foreach (var (method, route, _) in routes.Where(route => route.Body is null))
            Assert.Equal((route, HttpStatusCode.Unauthorized), (route, await Send(null, method, route)));
        Assert.Equal(2, _google.Requests.Count);
        foreach (var (method, route, body) in routes)
            Assert.Equal((route, HttpStatusCode.OK), (route, await Send(owner, method, route, body)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/setting")]
    public async Task An_unknown_project_is_not_found(string suffix)
    {
        using var factory = Factory();
        using var client = Client(factory);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/projects/unknown-project/morning-round/speech" + suffix)).StatusCode);
    }

    /// <summary>The local Owner; a write names the client, as the app does.</summary>
    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private static ProjectRecord Project(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Harbor")!;

    private static void Write(WebApplicationFactory<Program> factory, IReadOnlyList<string>? details = null, int day = 0)
    {
        var text = MorningRoundTextValidatorTests.Valid();
        text = text with { Date = text.Date.AddDays(day), Details = details ?? text.Details };
        Assert.Empty(factory.Services.GetRequiredService<MorningRoundService>().WriteText(Project(factory), text, MorningRoundTextValidatorTests.Facts));
    }

    private static Task Prepare(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<RoundSpeechService>().PrepareAsync(CancellationToken.None);

    private Task<SecretRecord> StoreKey(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ISecretProvider>().PutAsync(SecretScope.Workspace, SecretAccessPolicy.GeminiApiKeyName, _key, SecretActor.Human("owner"));

    private static async Task SwitchOn(HttpClient client)
    {
        using var response = await client.PutAsJsonAsync(Route + "/setting", new { enabled = true });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Waits until the pause is armed, then lets it pass. Timers of the host are skipped.</summary>
    private async Task PassPause(TimeSpan pause)
    {
        while (await _clock.NextPauseAsync() != pause) { }
        _clock.Advance(pause);
    }

    private static async Task Eventually(Func<Task<bool>> holds)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (!await holds()) await Task.Delay(20, limit.Token);
    }

    private static Task<JsonElement> Read(HttpClient client) => Json(client, Route);

    private static async Task<JsonElement> Json(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<string?> ErrorCode(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("errorCode").GetString();

    private async Task KeyAppearsNowhere(HttpClient client, string sound)
    {
        foreach (var route in new[] { Route, Route + "/setting", Budget, sound })
            Assert.DoesNotContain(_key, await client.GetStringAsync(route));
        Assert.Contains(_log.Lines, line => line.Contains(GeminiSpeechClient.KeyHeader, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_log.Lines, line => line.Contains(_key, StringComparison.Ordinal));
        var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToArray();
        Assert.Contains(files, file => file.EndsWith("budget.json", StringComparison.Ordinal));
        foreach (var file in files)
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.Latin1);
            Assert.False((await reader.ReadToEndAsync()).Contains(_key, StringComparison.Ordinal), file);
        }
    }

    private WebApplicationFactory<Program> Factory(string profile = SecurityProfiles.Local, Action<IServiceCollection>? host = null)
    {
        var tasks = Path.Combine(_root, "projects", "harbor");
        Directory.CreateDirectory(tasks);
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
                // The host writes no HTTP headers at its own log level; here it would, so the test sees what they hold.
                services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(_ => LoggerFactory.Create(logging =>
                    logging.AddProvider(_log).AddFilter("System.Net.Http.HttpClient", LogLevel.Trace))));
                services.AddHttpClient(GeminiSpeechClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _google);
                host?.Invoke(services);
            });
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = profile,
                ["Secrets:KeyFile"] = Path.Combine(_keys, "secrets.kek"),
                ["AllowedHosts"] = profile == SecurityProfiles.Networked ? "studio.test" : "*",
                ["WatchPaths:0:Name"] = "Harbor",
                ["WatchPaths:0:Path"] = tasks,
                ["WatchPaths:0:RootPath"] = tasks,
            }));
        });
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(tasks, "Harbor", DefaultWorkspace.Id);
        return factory;
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _keys })
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>Google's endpoint: keeps every request and answers one second of sound unless the test says otherwise.</summary>
    private sealed class FakeGoogle : HttpMessageHandler
    {
        internal sealed record Request(string Url, string Key, string Body);
        private readonly List<Request> _requests = [];
        internal IReadOnlyList<Request> Requests { get { lock (_requests) return _requests.ToArray(); } }
        internal IEnumerable<string?> Models => Requests.Select(request => JsonDocument.Parse(request.Body).RootElement.GetProperty("model").GetString());
        internal Func<int, HttpResponseMessage> Answer { get; set; } = _ => Pcm();

        internal async Task Requested(int count) => await Eventually(() => Task.FromResult(Requests.Count >= count));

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

    private sealed class CapturedLog : ILoggerProvider, ILogger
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
}
