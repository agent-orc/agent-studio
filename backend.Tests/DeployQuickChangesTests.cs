using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Deploy;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>The quick changes and Beta release choices in the deploy settings of a project (AGT-5563, AGT-5572), through the real routes.</summary>
public sealed class DeployQuickChangesTests : IDisposable
{
    private const string Existing = "demo";
    private const string Note = "This application has no Beta. Declare one in the deploy settings.";
    private const string Container = "Quick changes work only for applications with static files.";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-quick-changes-" + Guid.NewGuid().ToString("N"));

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Server_scope_is_an_audited_Owner_choice_for_the_Studio_project_only()
    {
        await using var factory = Factory(studio: true);
        using var owner = await OwnerClient(factory);
        Assert.Equal("interface", (await Read(owner, Existing)).GetProperty("quickScope").GetString());
        var change = new { quickScope = "interface-and-server" };
        using var guest = Client(factory);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(guest, change)).StatusCode);
        (await Put(owner, change)).EnsureSuccessStatusCode();
        Assert.Equal("interface-and-server", (await Read(owner, Existing)).GetProperty("quickScope").GetString());
        var audit = factory.Services.GetRequiredService<DeployStore>().ReadAudit(Existing, 20);
        Assert.Contains(audit!, entry => entry.Detail.Contains("Quick scope interface to interface-and-server"));
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(owner, new { quickScope = "all" })).StatusCode);
    }

    [Fact]
    public async Task Another_project_cannot_enable_the_server()
    {
        await using var factory = Factory();
        using var owner = await OwnerClient(factory);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(owner, new { quickScope = "interface-and-server" })).StatusCode);
    }

    public void Dispose() => TestTempRoot.TryDelete(_root);

    [Fact]
    public async Task Owner_saves_each_value_with_its_note_and_an_unknown_value_is_refused()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        foreach (var (value, note) in new[] { ("beta", Note), ("beta-and-master", Note), ("off", null) })
        {
            using var saved = await Put(client, new { deployClass = "K2", quickChanges = value });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            AssertQuick(await saved.Content.ReadFromJsonAsync<JsonElement>(), value, note);
            AssertQuick(await Read(client, Existing), value, note);
        }

        foreach (var unknown in new[] { "production", "Beta", "" })
        {
            using var refused = await Put(client, new { deployClass = "K1", quickChanges = unknown });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("off, beta or beta-and-master", await refused.Content.ReadAsStringAsync());
        }
        var kept = await Read(client, Existing);
        AssertQuick(kept, "off", null);
        Assert.Equal("K2", kept.GetProperty("deployClass").GetString());
    }

    /// <summary>"Beta" speaks about the declared Beta, "Beta and Master" about the declared Master.</summary>
    [Theory]
    [InlineData("static", "static", null, null)]
    [InlineData("static", "container", null, Container)]
    [InlineData("container", "static", Container, null)]
    [InlineData("static", null, null, "This application has no Master. Declare one in the deploy settings.")]
    [InlineData(null, "static", Note, null)]
    public async Task The_note_follows_the_declared_Beta_and_Master(string? beta, string? master, string? betaNote, string? masterNote)
    {
        var declarations = Path.Combine(_root, "repo", "docs", "deployments", "environments");
        Directory.CreateDirectory(declarations);
        foreach (var (id, kind, template) in new[] { ("stage", "stage", beta), ("live", "production", master) })
            if (template is not null)
                await File.WriteAllTextAsync(Path.Combine(declarations, id + ".json"), JsonSerializer.Serialize(new
                {
                    id, name = id, kind, targetHostId = id + "-host", address = $"https://{id}.example",
                    template, destination = template == "static" ? "/srv/www/" + id : "8081",
                    healthUrl = $"https://{id}.example/health", approval = "person", secretRefs = Array.Empty<string>(),
                }));
        await using var factory = Factory(Path.Combine(_root, "repo"));
        using var client = await OwnerClient(factory);
        foreach (var (value, note) in new[] { ("beta", betaNote), ("beta-and-master", masterNote), ("off", null) })
        {
            using var saved = await Put(client, new { deployClass = "K2", quickChanges = value });
            AssertQuick(await saved.Content.ReadFromJsonAsync<JsonElement>(), value, note);
            AssertQuick(await Read(client, Existing), value, note);
        }
    }

    [Fact]
    public async Task The_note_of_Studio_itself_asks_for_the_program_until_it_has_asked_for_work()
    {
        await using var factory = Factory(studio: true);
        using var client = await OwnerClient(factory);
        const string missing = "Quick changes need the program studio-quick on the Studio host.";
        AssertQuick(await Read(client, Existing), "off", missing);
        (await Put(client, new { deployClass = "K2", quickChanges = "beta-and-master" })).EnsureSuccessStatusCode();
        AssertQuick(await Read(client, Existing), "beta-and-master", missing);

        // A refused question says nothing about the program.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Quick(client, "/claim", null)).StatusCode);
        AssertQuick(await Read(client, Existing), "beta-and-master", missing);
        var quick = await Token(client, "quick");
        Assert.Equal(HttpStatusCode.NoContent, (await Quick(client, "/claim", quick)).StatusCode);
        AssertQuick(await Read(client, Existing), "beta-and-master", null);
        _clock.Advance(TimeSpan.FromMinutes(2));
        AssertQuick(await Read(client, Existing), "beta-and-master", null);
        _clock.Advance(TimeSpan.FromSeconds(1));
        AssertQuick(await Read(client, Existing), "beta-and-master", missing);

        // The program does not depend on the setting, so its note does not either.
        using var off = await Put(client, new { deployClass = "K2", quickChanges = "off" });
        AssertQuick(await off.Content.ReadFromJsonAsync<JsonElement>(), "off", missing);
        AssertQuick(await Read(client, Existing), "off", missing);
        Assert.Equal(HttpStatusCode.NoContent, (await Quick(client, "/claim", quick)).StatusCode);
        AssertQuick(await Read(client, Existing), "off", null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_quick_routes_accept_only_a_token_with_the_scope_quick(bool networked)
    {
        await using var factory = Factory(studio: true, networked: networked);
        var tokens = factory.Services.GetRequiredService<AccessSecurityStore>();
        string Issue(params string[] scopes) => tokens.CreateDeployReporterToken("scripts", null, "owner", scopes).Secret;
        var (quick, report, old) = (Issue("quick"), Issue("deploy.report"), Issue());
        await using var restarted = Factory(studio: true, networked: networked);
        WithoutScopes();
        using var client = Client(restarted);

        foreach (var (path, get) in new[] { ("/claim", false), ("/x/report", false), ("/x/site", true) })
            foreach (var token in new[] { null, report, old, "dpr.x.y" })
                Assert.Equal(HttpStatusCode.Unauthorized, (await Quick(client, path, token, get)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await Quick(client, "/claim", quick)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Quick(client, "/x/report", quick)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Quick(client, "/x/site", quick, get: true)).StatusCode);
        // The other way round: the quick token reports no normal deploy, and the old tokens still do.
        async Task<HttpStatusCode> Start(string token) => (await Send(client, HttpMethod.Post, "/api/instance/deploy/runs", token,
            new { runId = "run-1", targetCommit = new string('a', 40), version = "1.0" })).StatusCode;
        Assert.Equal(HttpStatusCode.Unauthorized, await Start(quick));
        Assert.Equal(HttpStatusCode.OK, await Start(report));
        Assert.Equal(HttpStatusCode.OK, await Start(old));

        // A file from before the scopes. Only the token for quick changes gets its scope back, as nothing else can have one.
        void WithoutScopes()
        {
            var file = Directory.EnumerateFiles(_root, "access-state.json", SearchOption.AllDirectories).Single();
            var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            var stored = state.AsObject().Single(item => item.Key.Equals("deployReporterTokens", StringComparison.OrdinalIgnoreCase)).Value!.AsArray();
            foreach (var token in stored.Select(item => item!.AsObject()))
                if (token.Single(item => item.Key.Equals("scope", StringComparison.OrdinalIgnoreCase)) is { Value: { } scope, Key: var key }
                    && scope.GetValue<string>() != "quick") token.Remove(key);
            File.WriteAllText(file, state.ToJsonString());
        }
    }

    [Fact]
    public async Task A_token_has_one_known_scope()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        foreach (var scopes in new[] { new[] { "deploy" }, new[] { "deploy.report", "quick" } })
        {
            using var refused = await client.PostAsJsonAsync("/api/instance/deploy/reporter-tokens", new { name = "x", scopes });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("invalid-scope", await refused.Content.ReadAsStringAsync());
        }
        await Token(client, "quick");
        await Token(client, null);
        var listed = await client.GetFromJsonAsync<JsonElement>("/api/instance/deploy/reporter-tokens");
        Assert.Equal(["quick", "deploy.report"], listed.EnumerateArray().Select(token => Assert.Single(token.GetProperty("scopes").EnumerateArray()).GetString()));

        Assert.True(QuickMasterEndpoints.IsQuickRoute("POST", "/api/instance/quick/claim"));
        Assert.True(QuickMasterEndpoints.IsQuickRoute("POST", "/api/instance/quick/x/report"));
        Assert.True(QuickMasterEndpoints.IsQuickRoute("GET", "/api/instance/quick/x/site"));
        Assert.True(QuickMasterEndpoints.IsQuickRoute("GET", "/api/instance/quick/x/bundle"));
        Assert.False(QuickMasterEndpoints.IsQuickRoute("POST", "/api/instance/quick/x/bundle"));
        Assert.False(QuickMasterEndpoints.IsQuickRoute("GET", "/api/instance/quick/claim"));
        Assert.False(QuickMasterEndpoints.IsQuickRoute("POST", "/api/instance/quick/x/site"));
        Assert.False(QuickMasterEndpoints.IsQuickRoute("POST", "/api/instance/quick"));
        Assert.False(QuickMasterEndpoints.IsQuickRoute("POST", "/api/instance/quickly/claim"));
    }

    private static async Task<string> Token(HttpClient client, string? scope)
    {
        using var created = await client.PostAsJsonAsync("/api/instance/deploy/reporter-tokens",
            new { name = scope ?? "old", scopes = scope is null ? null : new[] { scope } });
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!;
    }

    private static Task<HttpResponseMessage> Quick(HttpClient client, string path, string? token, bool get = false)
        => Send(client, get ? HttpMethod.Get : HttpMethod.Post, "/api/instance/quick" + path, token, get ? null : new { state = "switching" });

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? token, object? body)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        return client.SendAsync(request);
    }

    [Fact]
    public async Task Missing_file_and_old_file_read_as_off_and_the_old_request_keeps_the_stored_value()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        Assert.False(File.Exists(SettingsFile(Existing)));
        AssertQuick(await Read(client, Existing), "off", null);

        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile(Existing))!);
        await File.WriteAllTextAsync(SettingsFile(Existing),
            """{"deployClass":"K3","holdAutomatic":true,"changes":[]}""");
        var old = await Read(client, Existing);
        AssertQuick(old, "off", null);
        Assert.Equal("K3", old.GetProperty("deployClass").GetString());
        Assert.True(old.GetProperty("holdAutomatic").GetBoolean());

        (await Put(client, new { deployClass = "K3", quickChanges = "beta-and-master" })).EnsureSuccessStatusCode();
        (await Put(client, new { deployClass = "K1", holdAutomatic = false })).EnsureSuccessStatusCode();
        var updated = await Read(client, Existing);
        AssertQuick(updated, "beta-and-master", Note);
        Assert.Equal("K1", updated.GetProperty("deployClass").GetString());
    }

    [Fact]
    public async Task A_change_writes_one_audit_entry_and_a_repeat_writes_none()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        for (var i = 0; i < 2; i++)
            (await Put(client, new { deployClass = "K2", quickChanges = "beta" })).EnsureSuccessStatusCode();

        var entry = Assert.Single(factory.Services.GetRequiredService<DeployStore>().ReadAudit(Existing, 20));
        Assert.Equal("deploy-settings-changed", entry.Action);
        Assert.Contains("Quick changes off to beta.", entry.Detail);
        Assert.False(string.IsNullOrWhiteSpace(entry.Actor));
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, entry.AtUtc);
    }

    [Fact]
    public async Task Someone_who_is_not_the_Owner_is_refused_and_nothing_is_stored()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        using var refused = await Put(client, new { deployClass = "K2", quickChanges = "beta" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var maintainer = factory.Services.GetRequiredService<DeployService>().SaveDeploySettings(Existing,
            new("K2", null, "beta"), new("maintainer", true, "Maintainer"));
        Assert.Equal(DeployOutcomeKind.Forbidden, maintainer.Kind);

        Assert.False(File.Exists(SettingsFile(Existing)));
        var settings = await Read(client, Existing);
        AssertQuick(settings, "off", null);
        Assert.False(settings.GetProperty("canEdit").GetBoolean());
    }

    [Fact]
    public async Task A_created_project_reads_beta_and_a_name_the_deploy_store_cannot_hold_is_still_created()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var created = await Create(client, "Fresh App");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        AssertQuick(await Read(client, "Fresh App"), "beta", Note);
        AssertQuick(await Read(client, Existing), "off", null);
        Assert.Empty(factory.Services.GetRequiredService<DeployStore>().ReadAudit("Fresh App", 20));

        using var slash = await Create(client, "Web/App");
        Assert.Equal(HttpStatusCode.Created, slash.StatusCode);
    }

    [Fact]
    public async Task The_Beta_release_stays_with_the_Owner_until_the_Owner_changes_it_with_one_audit_entry()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        Assert.Equal("owner", ReleaseBy(await Read(client, Existing)));
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile(Existing))!);
        await File.WriteAllTextAsync(SettingsFile(Existing),
            """{"deployClass":"K2","holdAutomatic":false,"quickChanges":"beta","changes":[]}""");
        Assert.Equal("owner", ReleaseBy(await Read(client, Existing)));

        for (var i = 0; i < 2; i++)
            (await Put(client, new { deployClass = "K2", betaReleaseBy = "release-manager" })).EnsureSuccessStatusCode();
        // The hold of the deploy area sends no other value, and an older request keeps the stored one.
        (await Put(client, new { holdAutomatic = true })).EnsureSuccessStatusCode();
        var held = await Read(client, Existing);
        Assert.Equal(("release-manager", "K2", true), (ReleaseBy(held), held.GetProperty("deployClass").GetString(),
            held.GetProperty("holdAutomatic").GetBoolean()));

        var entry = Assert.Single(factory.Services.GetRequiredService<DeployStore>().ReadAudit(Existing, 20),
            item => item.Detail.Contains("Beta release by owner to release-manager."));
        Assert.Equal("deploy-settings-changed", entry.Action);
        Assert.False(string.IsNullOrWhiteSpace(entry.Actor));

        using var unknown = await Put(client, new { deployClass = "K2", betaReleaseBy = "maintainer" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("owner or release-manager", await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Only_the_Owner_changes_who_releases_the_Beta()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        using var refused = await Put(client, new { deployClass = "K2", betaReleaseBy = "release-manager" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(DeployOutcomeKind.Forbidden, factory.Services.GetRequiredService<DeployService>().SaveDeploySettings(
            Existing, new("K2", null, null, "release-manager"), new("maintainer", true, "Maintainer")).Kind);
        Assert.False(File.Exists(SettingsFile(Existing)));
        Assert.Equal("owner", ReleaseBy(await Read(client, Existing)));
    }

    [Fact]
    public async Task A_created_project_lets_the_release_manager_release_and_class_K3_returns_it_to_the_Owner()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        using var created = await Create(client, "Fresh App");
        Assert.Equal("release-manager", ReleaseBy(await Read(client, "Fresh App")));
        Assert.Equal("owner", ReleaseBy(await Read(client, Existing)));

        (await Put(client, new { deployClass = "K2", betaReleaseBy = "release-manager" })).EnsureSuccessStatusCode();
        (await Put(client, new { deployClass = "K3" })).EnsureSuccessStatusCode();
        Assert.Equal("owner", ReleaseBy(await Read(client, Existing)));
        using var refused = await Put(client, new { deployClass = "K3", betaReleaseBy = "release-manager" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        // The earlier choice does not come back with the class.
        (await Put(client, new { deployClass = "K2" })).EnsureSuccessStatusCode();
        Assert.Equal("owner", ReleaseBy(await Read(client, Existing)));
    }

    [Fact]
    public async Task The_Owner_sets_the_goal_and_the_hold_line_and_the_change_is_audited()
    {
        await using var factory = Factory();
        using var client = await OwnerClient(factory);
        Assert.Equal((95, 90), Limits(await Read(client, Existing)));

        using var saved = await Put(client, new { quickChangeGoal = 97, quickChangeHoldLine = 93 });
        Assert.Equal((97, 93), Limits(await saved.Content.ReadFromJsonAsync<JsonElement>()));
        // An older request and a repeat keep the stored values, and only the change is audited.
        (await Put(client, new { deployClass = "K2" })).EnsureSuccessStatusCode();
        (await Put(client, new { quickChangeGoal = 97 })).EnsureSuccessStatusCode();
        Assert.Equal((97, 93), Limits(await Read(client, Existing)));
        var entry = Assert.Single(factory.Services.GetRequiredService<DeployStore>().ReadAudit(Existing, 20));
        Assert.Equal("deploy-settings-changed", entry.Action);
        Assert.Contains("Quick change goal 95 to 97. Hold line 90 to 93.", entry.Detail);
        Assert.False(string.IsNullOrWhiteSpace(entry.Actor));

        foreach (var (body, error) in new (object, string)[]
                 {
                     (new { quickChangeGoal = 95, quickChangeHoldLine = 95 }, "lower than the goal"),
                     (new { quickChangeHoldLine = 97 }, "lower than the goal"),
                     (new { quickChangeGoal = 93 }, "lower than the goal"),
                     (new { quickChangeGoal = 100 }, "between 50 and 99"),
                     (new { quickChangeHoldLine = 49 }, "between 50 and 99"),
                 })
        {
            using var refused = await Put(client, body);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains(error, await refused.Content.ReadAsStringAsync());
        }
        using var bounds = await Put(client, new { quickChangeGoal = 99, quickChangeHoldLine = 50 });
        Assert.Equal((99, 50), Limits(await bounds.Content.ReadFromJsonAsync<JsonElement>()));
    }

    [Fact]
    public async Task Only_the_Owner_sets_the_goal_and_a_pair_that_cannot_be_used_reads_as_the_default()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        using var refused = await Put(client, new { quickChangeGoal = 97, quickChangeHoldLine = 93 });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(DeployOutcomeKind.Forbidden, factory.Services.GetRequiredService<DeployService>().SaveDeploySettings(
            Existing, new(null, null, QuickChangeGoal: 97), new("maintainer", true, "Maintainer")).Kind);
        Assert.False(File.Exists(SettingsFile(Existing)));

        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile(Existing))!);
        await File.WriteAllTextAsync(SettingsFile(Existing),
            """{"deployClass":"K2","holdAutomatic":false,"changes":[],"quickChangeGoal":80}""");
        Assert.Equal((95, 90), Limits(await Read(client, Existing)));
    }

    private static (int Goal, int HoldLine) Limits(JsonElement settings)
        => (settings.GetProperty("quickChangeGoal").GetInt32(), settings.GetProperty("quickChangeHoldLine").GetInt32());

    private static string? ReleaseBy(JsonElement settings) => settings.GetProperty("betaReleaseBy").GetString();

    private static void AssertQuick(JsonElement settings, string value, string? note)
    {
        Assert.Equal(value, settings.GetProperty("quickChanges").GetString());
        Assert.Equal(note, settings.GetProperty("quickChangesNote").GetString());
    }

    private string SettingsFile(string project)
        => Path.Combine(_root, "workspace", "deployments", "projects", project, "deploy-settings.json");

    private static Task<JsonElement> Read(HttpClient client, string project)
        => client.GetFromJsonAsync<JsonElement>($"/api/projects/{Uri.EscapeDataString(project)}/deploy/settings");

    private static Task<HttpResponseMessage> Put(HttpClient client, object body)
        => client.PutAsJsonAsync($"/api/projects/{Existing}/deploy/settings", body);

    private static Task<HttpResponseMessage> Create(HttpClient client, string name)
        => client.PostAsJsonAsync("/api/projects", new { displayName = name, workspaceId = DefaultWorkspace.Id });

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            // The networked security profile accepts only https.
            HandleCookies = true, BaseAddress = new Uri("https://localhost"),
        });
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    private static async Task<HttpClient> OwnerClient(WebApplicationFactory<Program> factory)
    {
        var client = Client(factory);
        using var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "local.owner", password = $"test-{Guid.NewGuid():N}!", displayName = "Local Owner",
        });
        bootstrap.EnsureSuccessStatusCode();
        var auth = await bootstrap.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", auth.GetProperty("csrfToken").GetString());
        return client;
    }

    /// <summary>One project exists before Studio starts: a watch path the first start registers.</summary>
    private WebApplicationFactory<Program> Factory(string? repository = null, bool studio = false, bool networked = false)
    {
        var tasks = Path.Combine(_root, "demo-tasks");
        Directory.CreateDirectory(tasks);
        Directory.CreateDirectory(Path.Combine(_root, "workspace"));
        return new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("WatchPaths:0:Name", Existing);
            builder.UseSetting("WatchPaths:0:Path", tasks);
            if (studio) builder.UseSetting("InstanceDeploy:SourceProject", Existing);
            if (networked)
            {
                builder.UseSetting("Security:Profile", SecurityProfiles.Networked);
                builder.UseSetting("AllowedHosts", "*");
            }
            if (repository is not null)
            {
                builder.UseSetting("WatchPaths:0:RootPath", repository);
                builder.UseSetting("WatchPaths:0:RepositoryPath", repository);
            }
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
            });
        });
    }
}
