using System.Net;
using System.Text.Json;
using AgentStudio.MorningRound;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5543: GET /api/projects/{projectName}/morning-round.</summary>
public sealed class MorningRoundEndpointTests : IDisposable
{
    private const string Route = "/api/projects/Harbor/morning-round";
    // 23:30 UTC is already the next day in Berlin.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 23, 30, 0, TimeSpan.Zero));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "morning-round-route-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task The_newest_round_is_the_default_and_a_day_can_be_named()
    {
        using var factory = Factory(SecurityProfiles.Local);
        var project = Project(factory);
        using var client = factory.CreateClient();

        var empty = await Json(client, Route);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("date").ValueKind);
        Assert.Equal(0, empty.GetProperty("members").GetArrayLength());

        factory.Services.GetRequiredService<WorkspaceSettingsService>().SetUsageCalendar(project.WorkspaceId, "Europe/Berlin", DayOfWeek.Monday);
        var rounds = factory.Services.GetRequiredService<MorningRoundService>();
        var text = MorningRoundTextValidatorTests.Valid();
        Assert.True(rounds.WriteState(project, text.Date.AddDays(-3), "quality-lead", "quality-lead-agt", RoundMemberStates.Failed, "Timed out."));
        Assert.Empty(rounds.WriteText(project, text, MorningRoundTextValidatorTests.Facts));

        var newest = await Json(client, Route);
        Assert.Equal("2026-12-28", newest.GetProperty("date").GetString());
        Assert.Equal(project.Id, newest.GetProperty("projectId").GetString());
        var member = Assert.Single(newest.GetProperty("members").EnumerateArray());
        Assert.Equal("written", member.GetProperty("state").GetString());
        Assert.Equal("quality-lead-agt", member.GetProperty("instanceId").GetString());
        var stored = member.GetProperty("text");
        Assert.Equal("{f:bugs.open} bugs are open.", stored.GetProperty("say").GetString());
        Assert.Equal("12", Assert.Single(stored.GetProperty("facts").EnumerateArray()).GetProperty("value").GetString());

        var friday = await Json(client, Route + "?date=2026-12-25");
        Assert.Equal("Timed out.", Assert.Single(friday.GetProperty("members").EnumerateArray()).GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, (await Json(client, Route + "?date=2026-12-26")).GetProperty("date").ValueKind);
    }

    [Fact]
    public async Task The_answer_names_a_card_by_its_key_only()
    {
        using var factory = Factory(SecurityProfiles.Local);
        var rounds = factory.Services.GetRequiredService<MorningRoundService>();
        factory.Services.GetRequiredService<WorkspaceSettingsService>()
            .SetUsageCalendar(Project(factory).WorkspaceId, "Europe/Berlin", DayOfWeek.Monday);
        // Even a builder that puts the title into a card fact does not get it stored.
        var facts = MorningRoundTextValidatorTests.Facts
            .Select(fact => fact.Kind == RoundSourceKinds.Card ? fact with { Value = "Tide table export" } : fact).ToArray();
        Assert.Empty(rounds.WriteText(Project(factory), MorningRoundTextValidatorTests.Valid(), facts));
        using var client = factory.CreateClient();

        var body = await client.GetStringAsync(Route);
        Assert.Contains("AGT-12", body);
        Assert.DoesNotContain("Tide table export", body);
        using var json = JsonDocument.Parse(body);
        var source = json.RootElement.GetProperty("members")[0].GetProperty("text").GetProperty("questions")[0].GetProperty("sources")[0];
        Assert.Equal(["kind", "ref"], source.EnumerateObject().Select(property => property.Name));
    }

    [Theory]
    [InlineData("/api/projects/unknown-project/morning-round", HttpStatusCode.NotFound, "not-found")]
    [InlineData(Route + "?date=28.12.2026", HttpStatusCode.BadRequest, "invalid-date")]
    public async Task An_unknown_project_and_a_wrong_date_are_refused(string route, HttpStatusCode status, string code)
    {
        using var factory = Factory(SecurityProfiles.Local);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(route);
        Assert.Equal(status, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task An_unreadable_round_is_an_error_and_not_an_empty_round()
    {
        using var factory = Factory(SecurityProfiles.Local);
        var project = Project(factory);
        var folder = Path.Combine(_root, ".metadata", "morning-rounds", project.WorkspaceId, project.Id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "2026-12-27.json"), "{ broken");
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("round-unreadable", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Only_the_owner_reads_the_round()
    {
        Assert.Equal(IamPermissions.WorkspaceAdminister,
            RoutePermissionCatalog.Resolve("GET", "/api/projects/{}/morning-round")?.Permission);
        using var factory = Factory(SecurityProfiles.Networked);
        var project = Project(factory);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false,
        });

        async Task<HttpStatusCode> Get(string? session)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Route);
            if (session is not null) request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await Get(owner.SessionToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(null));
        foreach (var role in new[] { StudioRoles.Operator, StudioRoles.Contributor })
        {
            var invitation = store.InviteUser(new InviteUserRequest(role + ".person", role, role, [project.Id]));
            var person = store.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, "another long password for a person!"));
            Assert.Equal(HttpStatusCode.Forbidden, await Get(person.SessionToken));
        }
    }

    private static ProjectRecord Project(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Harbor")!;

    private static async Task<JsonElement> Json(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private WebApplicationFactory<Program> Factory(string profile)
    {
        var tasks = Path.Combine(_root, "projects", "harbor");
        Directory.CreateDirectory(tasks);
        var factory = new TestHostFactory().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Test");
            host.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
                if (profile == SecurityProfiles.Local)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(_clock);
                }
            });
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = profile,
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
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
