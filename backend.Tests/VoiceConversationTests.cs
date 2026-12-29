using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Cli;
using AgentStudio.MorningRound.Voice;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5520: the setting and the token of the voice conversation through the real routes and the real
/// secret store. Only Google's endpoint and the members' models are fakes.
/// </summary>
public sealed class VoiceConversationTests : IDisposable
{
    private const string Setting = "/api/projects/alpha/voice-conversation";
    private const string Session = "/api/projects/alpha/morning-round/voice-session";
    private const string Password = "correct horse battery staple";
    private const string Lead = "prs_000000000001", Paused = "prs_000000000002";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "voice-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 7, 0, 0, TimeSpan.Zero));
    private readonly FakeGoogle _google = new();
    private readonly CapturedLogs _log = new();
    /// <summary>A stand-in for the Google key, new in every run.</summary>
    private readonly string _key = "test-key-" + Guid.NewGuid().ToString("N");

    public VoiceConversationTests() => Directory.CreateDirectory(Board);

    private string Board => Path.Combine(_root, "projects", "alpha");

    public void Dispose()
    {
        foreach (var folder in new[] { _root, _root + "-keys" })
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (IOException exception) { SilentCatch.Note(exception, "test cleanup"); }
        }
    }

    [Fact]
    public async Task A_session_returns_a_single_use_token_that_is_bound_to_the_whole_setup()
    {
        await using var host = Factory();
        await StoreKey(host);
        Enable(host);
        using var client = Client(host);

        using var response = await Start(client, Lead, "Two cards wait for the Owner.");

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl!.NoStore);
        var session = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(_google.Token, session["token"]!.GetValue<string>());
        Assert.Equal(_clock.GetUtcNow().AddMinutes(15), session["expiresAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(ModelIds.ClaudeSonnet55, session["lookupModel"]!.GetValue<string>());

        var call = Assert.Single(_google.Calls);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/auth_tokens", call.Address);
        Assert.Equal(_key, call.Key);
        Assert.Equal(1, call.Body["uses"]!.GetValue<int>());
        Assert.Equal("2026-12-28T07:15:00Z", call.Body["expireTime"]!.GetValue<string>());
        Assert.Equal("2026-12-28T07:01:00Z", call.Body["newSessionExpireTime"]!.GetValue<string>());
        // With a field mask Google would let the browser fill the fields that the mask leaves out.
        Assert.False(call.Body.ContainsKey("fieldMask"));
        var bound = call.Body["bidiGenerateContentSetup"]!;
        Assert.True(JsonNode.DeepEquals(bound, session["setup"]), "The token is bound to another setup than the browser gets.");
        Assert.Equal("models/gemini-live-1", bound["model"]!.GetValue<string>());
        var instructions = bound["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("Two cards wait for the Owner.", instructions, StringComparison.Ordinal);
        Assert.Contains("Quality Lead", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("alpha", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", instructions, StringComparison.Ordinal);
        AssertNoKey(await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("today", "page Today open", true)]
    [InlineData("question", "one question open", true)]
    [InlineData("team", "whole team", false)]
    [InlineData("member", "your own work", false)]
    public async Task The_server_builds_the_instructions_from_the_page_the_conversation_starts_on(string place, string about, bool proposes)
    {
        await using var host = Factory();
        await StoreKey(host);
        Enable(host);
        using var client = Client(host);

        using var response = await client.PostAsJsonAsync(Session, new { instanceId = Lead, pageText = "Two cards wait.", place, pageTitle = "When do we move?" });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var bound = Assert.Single(_google.Calls).Body["bidiGenerateContentSetup"]!;
        var instructions = bound["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains(about, instructions, StringComparison.Ordinal);
        Assert.Contains("When do we move?\nTwo cards wait.", instructions.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.DoesNotContain("morning round", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("{{", instructions, StringComparison.Ordinal);
        Assert.Equal(proposes, instructions.Contains("call propose_answer", StringComparison.Ordinal));
        Assert.Equal(proposes, bound["tools"]!.ToJsonString().Contains("propose_answer", StringComparison.Ordinal));
        // The rights and the limits of time are those of the morning round.
        Assert.Equal(1, _google.Calls[0].Body["uses"]!.GetValue<int>());
        Assert.Equal("2026-12-28T07:15:00Z", _google.Calls[0].Body["expireTime"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_morning_round_sends_no_place_and_keeps_its_own_instructions()
    {
        await using var host = Factory();
        await StoreKey(host);
        Enable(host);
        using var client = Client(host);

        using var response = await Start(client);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var setup = Assert.Single(_google.Calls).Body["bidiGenerateContentSetup"]!.ToJsonString();
        Assert.Contains("talks with you in the morning round", setup, StringComparison.Ordinal);
        Assert.DoesNotContain("propose_answer", setup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_team_of_the_phone_names_the_project_a_member_answers_in()
    {
        await using var host = Factory();
        using var client = Client(host);
        var workspace = host.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock).Id;
        var address = $"/api/workspaces/{workspace}/team-members/brief";

        var members = (await client.GetFromJsonAsync<JsonElement>(address)).GetProperty("members").EnumerateArray()
            .ToDictionary(member => member.GetProperty("id").GetString()!);

        var chat = members[Lead].GetProperty("chat");
        Assert.Equal(("@quality", "alpha"), (chat.GetProperty("handle").GetString(), chat.GetProperty("projectName").GetString()));
        Assert.Equal(chat.GetRawText(), (await client.GetFromJsonAsync<JsonElement>($"{address}/members/{Lead}")).GetProperty("chat").GetRawText());
        Assert.False(members[Paused].TryGetProperty("chat", out _), "a paused member does not answer");
        Assert.All((await client.GetFromJsonAsync<JsonElement>(address + "?view=work")).GetProperty("members").EnumerateArray(),
            member => Assert.False(member.TryGetProperty("chat", out _)));
    }

    [Fact]
    public async Task A_project_without_a_value_has_the_conversation_off_and_google_is_not_asked()
    {
        await using var host = Factory();
        await StoreKey(host);
        using var client = Client(host);

        Assert.Equal((false, true, true), State(await client.GetFromJsonAsync<JsonElement>(Setting)));
        await AssertRefused(await Start(client), HttpStatusCode.Conflict, "voice-off");

        Assert.Empty(_google.Calls);
    }

    [Fact]
    public async Task A_missing_key_is_named_with_its_place_and_google_is_not_asked()
    {
        await using var host = Factory();
        Enable(host);
        using var client = Client(host);

        Assert.Equal((true, false, true), State(await client.GetFromJsonAsync<JsonElement>(Setting)));
        var error = await AssertRefused(await Start(client), HttpStatusCode.Conflict, "voice-key-missing");
        Assert.Equal("No Google key is stored. Store it in Settings, on the card Google Gemini.", error);

        // A revoked key is as good as none.
        await StoreKey(host);
        Assert.Equal((true, true, true), State(await client.GetFromJsonAsync<JsonElement>(Setting)));
        var secrets = host.Services.GetRequiredService<ISecretProvider>();
        await secrets.RevokeAsync(SecretScope.Workspace, SecretAccessPolicy.GeminiApiKeyName, version: null, SecretActor.Human("first.owner"));
        Assert.Equal((true, false, true), State(await client.GetFromJsonAsync<JsonElement>(Setting)));
        await AssertRefused(await Start(client), HttpStatusCode.Conflict, "voice-key-missing");
        Assert.Empty(_google.Calls);
    }

    /// <summary>AGT-5624: the name is written out, because the card in Settings stores the key under exactly this one.</summary>
    [Fact]
    public async Task One_key_stored_as_the_settings_card_does_serves_the_conversation_and_reading_aloud()
    {
        await using var host = Factory();
        Enable(host);
        using var client = Client(host);
        async Task<(bool Voice, bool Speech)> KeyStored() => (
            State(await client.GetFromJsonAsync<JsonElement>(Setting)).KeyStored,
            (await client.GetFromJsonAsync<JsonElement>("/api/workspace/speech")).GetProperty("keyStored").GetBoolean());
        Assert.Equal((false, false), await KeyStored());

        using var stored = await client.PostAsJsonAsync("/api/secrets/workspace", new { name = "gemini-api-key", value = _key });
        Assert.True(stored.IsSuccessStatusCode, await stored.Content.ReadAsStringAsync());

        Assert.Equal((true, true), await KeyStored());
        using var started = await Start(client);
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        Assert.Equal(_key, Assert.Single(_google.Calls).Key);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "Google refused the conversation (HTTP 403).")]
    [InlineData(HttpStatusCode.TooManyRequests, "Google refused the conversation (HTTP 429).")]
    [InlineData(HttpStatusCode.OK, "Google answered without a token.")]
    [InlineData(null, "Google could not be reached.")]
    public async Task An_error_of_google_reaches_neither_the_answer_nor_the_log_with_the_key(HttpStatusCode? status, string expected)
    {
        await using var host = Factory();
        await StoreKey(host);
        Enable(host);
        using var client = Client(host);
        // The error text of a provider can repeat the key it was called with.
        _google.Answer = () => status is { } code
            ? new HttpResponseMessage(code) { Content = JsonContent.Create(new { error = new { message = $"API key {_key} is not valid." } }) }
            : throw new HttpRequestException($"Connection with {_key} failed.");

        var error = await AssertRefused(await Start(client), HttpStatusCode.BadGateway, "voice-provider-failed");

        Assert.Equal(expected, error);
        Assert.Single(_google.Calls);
        Assert.Contains(_log.Lines, line => line.StartsWith("voice-token-", StringComparison.Ordinal));
        Assert.All(_log.Lines, AssertNoKey);
    }

    [Fact]
    public async Task A_member_who_cannot_answer_and_an_invalid_request_start_nothing()
    {
        await using var host = Factory();
        await StoreKey(host);
        Enable(host);
        using var client = Client(host);

        await AssertRefused(await Start(client, Paused), HttpStatusCode.Conflict, "voice-member-paused");
        await AssertRefused(await Start(client, Lead, " "), HttpStatusCode.BadRequest, "voice-invalid");
        await AssertRefused(await Start(client, Lead, new string('x', 12_001)), HttpStatusCode.BadRequest, "voice-invalid");
        await AssertRefused(await Start(client, ""), HttpStatusCode.BadRequest, "voice-invalid");
        foreach (var body in new object[]
        {
            new { instanceId = Lead, pageText = "Text", place = "board" },
            new { instanceId = Lead, pageText = "Text", place = "today", pageTitle = new string('x', 301) },
        })
            await AssertRefused(await client.PostAsJsonAsync(Session, body), HttpStatusCode.BadRequest, "voice-invalid");
        await AssertRefused(await Start(client, new string('m', 201)), HttpStatusCode.BadRequest, "voice-invalid");
        // The browser cannot bring its own instructions.
        using var extra = await client.PostAsJsonAsync(Session, new { instanceId = Lead, pageText = "Text", setup = new { model = "other" } });
        Assert.Equal(HttpStatusCode.BadRequest, extra.StatusCode);
        Assert.DoesNotContain("errorCode", await extra.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var unknown = await client.PostAsJsonAsync("/api/projects/unknown/morning-round/voice-session", new { instanceId = Lead, pageText = "Text" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        Assert.Empty(_google.Calls);
    }

    [Fact]
    public async Task Only_the_owner_as_a_person_changes_the_setting_and_starts_a_session()
    {
        await using var host = Factory(networked: true);
        await StoreKey(host);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var bootstrap = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        (string Session, string Csrf) Invite(string name, string role, IamScope scope)
        {
            var invite = security.InviteUser(new InviteUserRequest(name, name, "", null, [new IamGrantRequest(role, scope)]), bootstrap.User.Id);
            var accepted = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
            return (accepted.SessionToken, accepted.CsrfToken);
        }
        var developer = Invite("developer", IamRoles.Developer, IamScope.ForProject("alpha"));
        var admin = Invite("admin", IamRoles.Admin, IamScope.Workspace);
        var token = security.CreateApiToken(new("operator", StudioRoles.Operator, ["*"], null), bootstrap.User.Id).Secret;
        using var developerClient = Client(host, developer.Session, developer.Csrf);
        using var adminClient = Client(host, admin.Session, admin.Csrf);
        using var bearer = Client(host);
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var owner = Client(host, bootstrap.SessionToken, bootstrap.CsrfToken);

        foreach (var refused in new[] { developerClient, adminClient, bearer })
            Assert.Equal(HttpStatusCode.Forbidden, (await refused.PutAsJsonAsync(Setting, new { enabled = true })).StatusCode);
        Assert.False(host.Services.GetRequiredService<ProjectSettingsService>().Get("alpha").VoiceConversation);

        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(Setting, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.PutAsJsonAsync("/api/projects/unknown/voice-conversation", new { enabled = true })).StatusCode);
        using var saved = await owner.PutAsJsonAsync(Setting, new { enabled = true });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.Equal((true, true, true), State(await saved.Content.ReadFromJsonAsync<JsonElement>()));
        // A new reader of the settings store sees the value, so it survives a restart.
        Assert.True(new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance,
            host.Services.GetRequiredService<IConfiguration>()).Get("alpha").VoiceConversation);
        Assert.Equal(["requested", "applied"], host.Services.GetRequiredService<ControlPlaneAuditLog>()
            .ReadNewest(entry => entry.Operation == "project.voice-conversation.set", 5)
            .OrderBy(entry => entry.Sequence).Select(entry => entry.Outcome));

        foreach (var refused in new[] { developerClient, adminClient, bearer })
        {
            using var answer = await Start(refused);
            Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
        }
        Assert.Equal((true, true, false), State(await developerClient.GetFromJsonAsync<JsonElement>(Setting)));
        Assert.Equal((true, true, false), State(await adminClient.GetFromJsonAsync<JsonElement>(Setting)));
        Assert.Empty(_google.Calls);

        using var started = await Start(owner);
        Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
        Assert.Single(_google.Calls);
        Assert.All(_log.Lines, AssertNoKey);
    }

    [Fact]
    public void The_key_is_for_the_studio_server_only()
        => Assert.True(SecretAccessPolicy.IsPlatformOnly(SecretAccessPolicy.GeminiApiKeyName));

    private void AssertNoKey(string text) => Assert.DoesNotContain(_key, text, StringComparison.Ordinal);

    private async Task<string> AssertRefused(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(status == response.StatusCode, $"{(int)response.StatusCode}: {text}");
            AssertNoKey(text);
            using var body = JsonDocument.Parse(text);
            Assert.Equal(code, body.RootElement.GetProperty("errorCode").GetString());
            return body.RootElement.GetProperty("error").GetString()!;
        }
    }

    private static (bool Enabled, bool KeyStored, bool CanEdit) State(JsonElement state) =>
        (state.GetProperty("enabled").GetBoolean(), state.GetProperty("keyStored").GetBoolean(), state.GetProperty("canEdit").GetBoolean());

    private static Task<HttpResponseMessage> Start(HttpClient client, string member = Lead, string text = "The text of the page.")
        => client.PostAsJsonAsync(Session, new { instanceId = member, pageText = text });

    private Task StoreKey(WebApplicationFactory<Program> host) => host.Services.GetRequiredService<ISecretProvider>()
        .PutAsync(SecretScope.Workspace, SecretAccessPolicy.GeminiApiKeyName, _key, SecretActor.Human("first.owner"));

    private static void Enable(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<ProjectSettingsService>().SetVoiceConversation("alpha", true);

    private static HttpClient Client(WebApplicationFactory<Program> host, string? session = null, string? csrf = null)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        if (session is null) return client;
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        return client;
    }

    private WebApplicationFactory<Program> Factory(bool networked = false)
    {
        SeedMembers();
        return new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = networked ? "networked" : "local",
                ["AllowedHosts"] = "studio.test",
                ["Secrets:KeyFile"] = Path.Combine(_root + "-keys", "secrets.kek"),
                ["WatchPaths:0:Name"] = "alpha",
                ["WatchPaths:0:Path"] = Board,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
                services.Replace(ServiceDescriptor.Singleton<ITeamMemberChatModels>(new Models()));
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
                services.AddHttpClient(GeminiLiveTokens.ClientName).ConfigurePrimaryHttpMessageHandler(() => _google);
                services.AddSingleton<ILoggerProvider>(_log);
            });
        });
    }

    private void SeedMembers()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var workspace = new WorkspaceRegistry(config, NullLogger<WorkspaceRegistry>.Instance).EnsureDefaultWorkspace(_clock);
        var project = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance)
            .EnsureProjectForStorage(Board, "alpha", workspace.Id, _clock);
        var catalogue = new TeamMemberCatalogue();
        var at = _clock.GetUtcNow().UtcDateTime;
        TeamMemberActivationV1[] members =
        [
            Member("quality-lead", Lead, "@quality", TeamMemberStates.Active),
            Member("design-lead", Paused, "@design", TeamMemberStates.Paused),
        ];
        var directory = Path.Combine(_root, ".metadata", "team-members");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, workspace.Id + ".json"),
            JsonSerializer.Serialize(new TeamMemberWorkspaceStateV1(1, workspace.Id, members, []), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        TeamMemberActivationV1 Member(string role, string id, string handle, string state)
        {
            var descriptor = catalogue.Find(role)!.Descriptor;
            return new(id, TeamMemberSources.Catalogue, state, 1, descriptor.Revision,
                TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null), descriptor.Attributes,
                descriptor.Budget, new([project.Id], descriptor.Scope.Areas), descriptor.Operations, at, "fixture-owner", at, null, null, [])
            {
                InstanceId = id, RoleId = role, Name = descriptor.Title, Handle = handle,
                Place = new(TeamMemberPlaces.Project, project.Id),
            };
        }
    }

    private sealed class Models : ITeamMemberChatModels
    {
        public ChatModelChoice? Find(string workspaceId, string? projectId, string instanceId)
            => new(CliTypes.Claude, ModelIds.ClaudeSonnet55, "medium");
    }

    /// <summary>Google's token endpoint. It keeps what it was asked and answers with a new token unless told otherwise.</summary>
    private sealed class FakeGoogle : HttpMessageHandler
    {
        internal sealed record Call(string Address, string? Key, JsonObject Body);

        public List<Call> Calls { get; } = [];
        public string Token { get; } = "auth_tokens/test-" + Guid.NewGuid().ToString("N");
        public Func<HttpResponseMessage>? Answer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(new(request.RequestUri!.AbsoluteUri, request.Headers.GetValues("x-goog-api-key").Single(),
                JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject()));
            return Answer?.Invoke() ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { name = Token }) };
        }
    }
}
