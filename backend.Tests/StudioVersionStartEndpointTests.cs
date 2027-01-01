using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Security;
using AgentStudio.Tags;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5537: who may hold, refuse and start a version of Studio, and what survives a restart.</summary>
public sealed partial class StudioVersionStartEndpointTests : IDisposable
{
    private const string Route = "/api/operations/studio-version";
    private const string Password = "fixture password for versions!";
    private static readonly string Live = new('a', 40);
    private static readonly string Next = new('b', 40);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-version-" + Guid.NewGuid().ToString("N"));
    // Far from the quiet time in UTC.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero));
    private string StatePath => Path.Combine(_root, "deployments", "studio-version.json");

    [Fact]
    public async Task Without_installation_rights_every_writing_route_is_forbidden_and_nothing_changes()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        await Ok(Ask(deploy, Question()));
        await Ok(Hold(owner, true, "release week"));
        await Ok(owner.PutAsJsonAsync($"{Route}/refused/{Live}", new { reason = "broken" }));
        var before = await File.ReadAllTextAsync(StatePath);

        using var admin = people.Member("admin", IamRoles.Admin, IamScope.Workspace);
        using var developer = people.Member("developer", IamRoles.Developer, IamScope.Workspace);
        using var viewer = people.Bearer(people.ApiToken(StudioRoles.Viewer));
        foreach (var client in new[] { admin, developer, viewer })
        {
            await Forbidden(Ask(client, Question()));
            await Forbidden(Hold(client, true));
            await Forbidden(Hold(client, false));
            await OtherWritesAreForbidden(client);
            var view = await View(client, Route);
            Assert.False(view.CanWrite);
            Assert.Equal("release week", view.Settings.Hold.Reason);
        }
        Assert.Equal(before, await File.ReadAllTextAsync(StatePath));
        using var unsigned = people.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Hold(unsigned, false)).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_deploy_service_turns_the_hold_on_and_nothing_else(bool serviceAccount)
    {
        await using var host = Factory();
        var people = new People(host);
        using var deploy = people.Bearer(serviceAccount ? people.ServiceAccountToken() : people.ApiToken(StudioRoles.Operator));
        await Ok(Ask(deploy, Question()));
        await Forbidden(Hold(deploy, false));
        await OtherWritesAreForbidden(deploy);

        await Ok(Hold(deploy, true, "two ways back within 24 h"));
        var hold = (await View(deploy, Route)).Settings.Hold;
        Assert.Equal((true, "two ways back within 24 h", serviceAccount ? "studio-deploy" : "deploy"), (hold.On, hold.Reason, hold.ByName));
        await Forbidden(Hold(deploy, false));
        Assert.True((await View(deploy, Route)).Settings.Hold.On);

        // The name and the reason of a person stay.
        using var owner = people.Owner();
        await Ok(Hold(owner, true, "release week"));
        await Ok(Hold(deploy, true, "two ways back within 24 h"));
        Assert.Equal("release week", (await View(deploy, Route)).Settings.Hold.Reason);
    }

    [Fact]
    public async Task Every_change_is_recorded_with_the_person()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        await Ok(Ask(deploy, Question()));
        await Ok(Hold(owner, true, "release week"));
        await Ok(Hold(owner, false));
        await Ok(owner.PostAsJsonAsync(Route + "/start", new { commit = Next }));
        await Ok(owner.PutAsJsonAsync($"{Route}/refused/{Next}", new { }));
        // Refusing again changes nothing.
        await Ok(owner.PutAsJsonAsync($"{Route}/refused/{Next}", new { reason = "again" }));
        await Ok(owner.DeleteAsync($"{Route}/refused/{Next}"));

        var entries = host.Services.GetRequiredService<ControlPlaneAuditLog>()
            .ReadNewest(entry => entry.Operation.StartsWith("studio-version."), 20).OrderBy(entry => entry.Sequence).ToArray();
        string[] changes = ["hold", "hold", "start", "refuse", "refusal-taken-back"];
        Assert.Equal(changes.SelectMany(change => new[] { $"studio-version.{change} requested", $"studio-version.{change} changed" }),
            entries.Select(entry => $"{entry.Operation} {entry.Outcome}"));
        Assert.All(entries, entry => Assert.Equal("human:" + people.OwnerId, entry.Actor));
    }

    [Fact]
    public async Task A_refused_commit_does_not_start_with_an_old_start()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        Assert.Equal("needs-owner", Result(await Answer(deploy, Question())));
        await Ok(owner.PostAsJsonAsync(Route + "/start", new { commit = Next.ToUpperInvariant() }));
        Assert.Equal("may-start", Result(await Answer(deploy, Question())));

        await Ok(owner.PutAsJsonAsync($"{Route}/refused/{Next}", new { reason = "broken" }));
        Assert.Equal("refused", (await Answer(deploy, Question())).Decision!.Reason);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(Route + "/start", new { commit = Next })).StatusCode);
        await Ok(owner.DeleteAsync($"{Route}/refused/{Next}"));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.DeleteAsync($"{Route}/refused/{Next}")).StatusCode);
        Assert.Equal("needs-owner", Result(await Answer(deploy, Question())));
    }

    [Fact]
    public async Task A_start_is_valid_for_the_next_version_only()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(Route + "/start", new { commit = Next })).StatusCode);
        await Ok(Ask(deploy, Question()));
        await Ok(owner.PostAsJsonAsync(Route + "/start", new { commit = Next }));
        Assert.Equal(Next, (await View(owner, Route)).Next!.Start?.Commit);

        var other = await Answer(deploy, Question(commit: new('c', 40)));
        Assert.Equal(("needs-owner", null), (Result(other), other.Next!.Start));
        // Only the deploy service sets the version that Studio shows.
        await Forbidden(Ask(owner, Question()));
        Assert.Equal(new string('c', 40), (await View(owner, Route)).Next!.Commit);
    }

    [Fact]
    public async Task Hold_refusal_and_start_survive_a_restart()
    {
        await using (var host = Factory())
        {
            var people = new People(host);
            using var owner = people.Owner();
            using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
            await Ok(Ask(deploy, Question()));
            await Ok(owner.PostAsJsonAsync(Route + "/start", new { commit = Next }));
            await Ok(owner.PutAsJsonAsync($"{Route}/refused/{Live}", new { reason = "broken" }));
            await Ok(Hold(deploy, true, "two ways back within 24 h"));
        }
        await using var restarted = Factory();
        var service = restarted.Services.GetRequiredService<StudioVersionService>();
        var view = service.View(canWrite: false);
        Assert.Equal((true, "two ways back within 24 h"), (view.Settings.Hold.On, view.Settings.Hold.Reason));
        Assert.Equal((Live, "broken"), Assert.Single(view.Settings.Refused) is var refused ? (refused.Commit, refused.Reason) : default);
        Assert.Equal((Next, Next, "hold"), (view.Next!.Commit, view.Next.Start!.Commit, view.Decision!.Reason));
        Assert.Equal((3, 3, "21:00", "07:00", "UTC"), (view.Settings.VersionsPerDay, view.Settings.DistanceHours,
            view.Settings.QuietFrom, view.Settings.QuietUntil, view.Settings.TimeZone));

        // A damaged file is an error and never a state without a hold.
        await File.WriteAllTextAsync(StatePath, "{");
        Assert.ThrowsAny<JsonException>(() => service.View(canWrite: false));
    }

    [Fact]
    public async Task Ways_back_count_once_from_the_journal_and_the_records_until_the_hold_is_turned_off()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        var now = _clock.GetUtcNow();
        await Ok(deploy.PostAsJsonAsync("/api/operations/deploy-records", new DeployRecordReport
        {
            Id = "first", StartedAtUtc = now.AddHours(-3), EndedAtUtc = now.AddHours(-2), FromCommit = Live, ToCommit = Next,
            Outcome = "rolled-back",
        }));
        object Asked(params string[] ids) => Question(switches: ids.Select(id => new { id, atUtc = now.AddHours(-1), wentBack = true }));
        Assert.Equal("needs-owner", Result(await Answer(deploy, Asked("first"))));
        Assert.Equal("two-ways-back", (await Answer(deploy, Asked("first", "second"))).Decision!.Reason);
        await Ok(Hold(owner, true));
        await Ok(Hold(owner, false));
        Assert.Equal("needs-owner", Result(await Answer(deploy, Asked("first", "second"))));
        Assert.Equal("hold", (await Answer(deploy, Question(holdFile: true))).Decision!.Reason);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_card_of_the_version_with_the_tag_waits_for_the_Owner()
    {
        using var repository = new CheckoutFileFixture("studio-version");
        string Commit(string message)
        {
            CheckoutFileFixture.Git(repository.Root, "commit", "--allow-empty", "-qm", message);
            return CheckoutFileFixture.Git(repository.Root, "rev-parse", "HEAD").Trim();
        }
        var live = Commit("Integrate DEMO-1: live");
        var plain = Commit("Integrate DEMO-2: no tag");
        var tagged = Commit("Integrate DEMO-3: tag");
        WriteCard("DEMO-1", TagRegistryService.WaitForOwner);
        WriteCard("DEMO-2", "bug");
        WriteCard("DEMO-3", TagRegistryService.WaitForOwner);
        await using var host = Factory(repository.Root);
        var people = new People(host);
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));

        var free = await Answer(deploy, Question(plain, live));
        Assert.Equal("may-start", Result(free));
        Assert.Equal(["DEMO-2"], free.Next!.Cards!);
        var waiting = await Answer(deploy, Question(tagged, live, ownerFacts: [new { rule = "roles", subject = "Admin", old = 1, @new = 2 }]));
        Assert.Equal("needs-owner", Result(waiting));
        Assert.Equal([("roles", "Admin"), ("card", "DEMO-3")], waiting.Decision!.Facts.Select(fact => (fact.Rule, fact.Subject)));
        // The version of a commit that the repository does not have cannot be read.
        var unknown = await Answer(deploy, Question(new('c', 40), live));
        Assert.Equal("cards", Assert.Single(unknown.Decision!.Facts).Rule);
    }

    [Fact]
    public async Task Invalid_input_changes_nothing()
    {
        await using var host = Factory();
        var people = new People(host);
        using var owner = people.Owner();
        using var deploy = people.Bearer(people.ApiToken(StudioRoles.Operator));
        object[] questions =
        [
            Question("abc"), Question(live: "abc"), new { commit = Next, liveCommit = Live, switches = Array.Empty<object>() },
            new { commit = Next, liveCommit = Live, ownerFacts = Array.Empty<object>() },
            Question(ownerFacts: [null]), Question(ownerFacts: [new { }]), Question(ownerFacts: ["text"]),
            Question(switches: [null]), Question(switches: [new { id = "first" }]),
        ];
        foreach (var question in questions)
            Assert.Equal(HttpStatusCode.BadRequest, (await Ask(deploy, question)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(Route + "/hold", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Hold(owner, true, new string('x', 501))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync(Route + "/refused/abc", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(Route + "/start", new { })).StatusCode);
        Assert.False(File.Exists(StatePath));
        var empty = await View(owner, Route);
        Assert.Equal((null, null, true), (empty.Next, empty.Decision, empty.CanWrite));
    }

    [Fact]
    public void A_record_counts_as_a_version_after_its_server_switch()
    {
        var started = _clock.GetUtcNow();
        var record = new DeployRecord
        {
            Id = "one", StartedAtUtc = started, EndedAtUtc = started.AddHours(1), FromCommit = Live, ToCommit = Next, Outcome = "partial",
            Steps = [new("Server switch", started.AddMinutes(30), null, "succeeded")],
        };
        Assert.Equal(new("one", started.AddMinutes(30), WentBack: false), StudioVersionService.SwitchOf(record));
        Assert.Equal(new("one", started.AddHours(1), WentBack: true),
            StudioVersionService.SwitchOf(record with { Outcome = "rolled-back" }));
        Assert.Equal(new("one", started, WentBack: false),
            StudioVersionService.SwitchOf(record with { Outcome = "succeeded", Steps = null }));
        DeployRecord[] others =
        [
            record with { Steps = null }, record with { FromCommit = Next }, record with { Project = "demo" },
            record with { EnvironmentId = "stage" },
        ];
        Assert.All(others, other => Assert.Null(StudioVersionService.SwitchOf(other)));
    }

    private static async Task OtherWritesAreForbidden(HttpClient client)
    {
        await Forbidden(client.PutAsJsonAsync($"{Route}/refused/{Next}", new { reason = "no" }));
        await Forbidden(client.DeleteAsync($"{Route}/refused/{Live}"));
        await Forbidden(client.PostAsJsonAsync(Route + "/start", new { commit = Next }));
    }

    private static Task<HttpResponseMessage> Hold(HttpClient client, bool on, string? reason = null)
        => client.PutAsJsonAsync(Route + "/hold", new { on, reason });

    private static async Task Ok(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task Forbidden(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static async Task<StudioVersionResponse> View(HttpClient client, string path)
        => (await client.GetFromJsonAsync<StudioVersionResponse>(path))!;

    private static string Result(StudioVersionResponse view) => JsonSerializer.SerializeToElement(view.Decision!.Result).GetString()!;

    private static Task<HttpResponseMessage> Ask(HttpClient client, object question)
        => client.PostAsJsonAsync(Route + "/question", question);

    private static async Task<StudioVersionResponse> Answer(HttpClient client, object question)
    {
        using var response = await Ask(client, question);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<StudioVersionResponse>())!;
    }

    private static object Question(string? commit = null, string? live = null, bool holdFile = false, object?[]? ownerFacts = null,
        IEnumerable<object?>? switches = null)
        => new
        {
            commit = commit ?? Next, liveCommit = live ?? Live, version = "0.9.5", attempt = "deploy-1", holdFile,
            ownerFacts = ownerFacts ?? [], switches = switches ?? [],
        };

    private void WriteCard(string key, string tag)
    {
        var folder = Path.Combine(_root, "projects", "demo", TaskStates.Completed, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state = TaskStates.Completed, order = 1, agent = "codex", kind = "task", tags = new[] { tag },
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture card.");
    }

    private WebApplicationFactory<Program> Factory(string? repository = null)
    {
        var watch = Path.Combine(_root, "projects", "demo");
        Directory.CreateDirectory(watch);
        return new TestHostFactory { SharedStateRoot = Path.Combine(_root, "state") }.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = "networked", ["AllowedHosts"] = "*",
                ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = watch, ["WatchPaths:0:RootPath"] = repository ?? watch,
                ["WatchPaths:0:RepositoryPath"] = repository ?? watch, ["InstanceDeploy:SourceProject"] = "demo",
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    /// <summary>The Owner, other members and the credentials of a networked installation.</summary>
    private sealed class People(WebApplicationFactory<Program> host)
    {
        private readonly AccessSecurityStore _security = host.Services.GetRequiredService<AccessSecurityStore>();
        private (StudioUser User, string SessionToken, string CsrfToken)? _owner;

        public string OwnerId => Bootstrapped.User.Id;
        private (StudioUser User, string SessionToken, string CsrfToken) Bootstrapped
            => _owner ??= _security.Bootstrap(new BootstrapRequest("first.owner", Password, null));

        public HttpClient Owner() => Session(Bootstrapped.SessionToken, Bootstrapped.CsrfToken);

        public HttpClient Member(string name, string role, IamScope scope)
        {
            var invitation = _security.InviteUser(new InviteUserRequest(name, name, "", null, [new IamGrantRequest(role, scope)]), OwnerId);
            var accepted = _security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
            return Session(accepted.SessionToken, accepted.CsrfToken);
        }

        public string ApiToken(string role) => _security.CreateApiToken(new("deploy", role, ["*"], null), OwnerId).Secret;

        public string ServiceAccountToken()
        {
            var account = _security.CreateServiceAccount(new CreateServiceAccountRequest("studio-deploy", null,
                [new IamGrantRequest(IamRoles.Admin, IamScope.Workspace)]), OwnerId);
            return _security.CreateServiceAccountToken(account.Id, new CreateServiceAccountTokenRequest(null, null), OwnerId).Secret;
        }

        public HttpClient Bearer(string token)
        {
            var client = Client();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        public HttpClient Client() => host.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

        private HttpClient Session(string session, string csrf)
        {
            var client = Client();
            client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
            client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
            client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
            return client;
        }
    }
}
