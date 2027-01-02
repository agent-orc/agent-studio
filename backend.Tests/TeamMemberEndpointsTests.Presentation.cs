using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_portrait_is_stored_once_under_its_hash_and_served_without_any_right_to_run()
    {
        using var factory = BuildFactory();
        var project = RegisterAlpha(factory);
        using var owner = await OwnerClientAsync(factory);
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var name = TeamPortrait.NameOf(TeamPortraitTests.Picture);
        var path = TeamPortrait.UrlFor(project.WorkspaceId, name);

        using (var missing = await owner.GetAsync(path))
            Assert.Equal((HttpStatusCode.NotFound, "portrait-not-found"), (missing.StatusCode, await Code(missing)));

        await Refused(path, "<svg/>", HttpStatusCode.BadRequest, "portrait-hash-mismatch");
        const string script = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 9 9"><script>alert(1)</script></svg>""";
        await Refused(TeamPortrait.UrlFor(project.WorkspaceId, TeamPortrait.NameOf(script)), script, HttpStatusCode.BadRequest, "invalid-portrait");
        await Refused(path, TeamPortraitTests.Picture, HttpStatusCode.UnsupportedMediaType, "portrait-media-type", "text/html");
        await Refused(path, new string(' ', TeamPortrait.MaxBytes + 1), HttpStatusCode.RequestEntityTooLarge, "portrait-too-large");
        await Refused(TeamPortrait.UrlFor("ws-unknown", name), TeamPortraitTests.Picture, HttpStatusCode.NotFound, "workspace-not-found");
        Assert.Null(data.ReadSnapshot(refreshRemote: false).CommitSha);

        using (var viewer = Viewer(factory, project))
        using (var refused = await Put(viewer, path, TeamPortraitTests.Picture))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        using (var stored = await Put(owner, path, TeamPortraitTests.Picture))
        {
            Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
            var answer = await Body(stored);
            Assert.Equal((name, path), (answer.GetProperty("sha256").GetString(), answer.GetProperty("url").GetString()));
        }
        var snapshot = data.ReadSnapshot(refreshRemote: false);
        Assert.Equal(TeamPortraitTests.Picture, snapshot.Files[$"workspaces/{project.WorkspaceId}/portraits/{name}.svg"]);
        // The same picture again is the same file and no new commit.
        using (var again = await Put(owner, path, TeamPortraitTests.Picture)) Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(snapshot.CommitSha, data.ReadSnapshot(refreshRemote: false).CommitSha);

        using var served = await owner.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/svg+xml", served.Content.Headers.ContentType!.MediaType);
        Assert.Equal(["default-src 'none'"], served.Headers.GetValues("Content-Security-Policy"));
        Assert.Equal(["nosniff"], served.Headers.GetValues("X-Content-Type-Options"));
        Assert.Equal(TeamPortraitTests.Picture, await served.Content.ReadAsStringAsync());

        async Task Refused(string route, string content, HttpStatusCode status, string code, string type = "image/svg+xml")
        {
            using var response = await Put(owner, route, content, type);
            Assert.Equal((status, code), (response.StatusCode, await Code(response)));
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Publish_writes_look_and_voice_only_while_the_setting_is_on_and_every_page_reads_them()
    {
        using var factory = BuildFactory();
        var project = RegisterAlpha(factory);
        using var owner = await OwnerClientAsync(factory);
        var members = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var route = $"/api/projects/{project.Id}/team";
        var place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var member = await CreateNoteTeamMember(owner, members + "/instances", new("quality-lead", place));
        var other = await CreateNoteTeamMember(owner, members + "/instances", new("cost-controller", place));
        var name = TeamPortrait.NameOf(TeamPortraitTests.Picture);
        var bare = new TeamDefinition(1, [member.InstanceId!, other.InstanceId!], [], []);
        var drawn = Look(bare, new("Objects when a proof is missing.", Voice: "Calm.", AnswerLength: new(1, 1), Portrait: name)
        {
            Unknown = new() { ["later"] = JsonSerializer.SerializeToElement(1) },
        });

        // Off by default: an older Studio version could not read the file after a way back.
        Assert.Contains("presentation-off", (await Check(drawn)).Issues.Select(issue => issue.Code));
        Assert.Contains("presentation-off", (await Refused(drawn, null)).Issues.Select(issue => issue.Code));
        var first = (await Publish(bare, null)).Version;
        Assert.DoesNotContain("presentation", (await ReadOk(owner.GetAsync(members + "/instances"))).GetRawText());

        Write(factory, true);
        var missing = Assert.Single((await Refused(drawn, first)).Issues, issue => issue.Severity == "error");
        Assert.Equal("portrait-not-stored", missing.Code);
        Assert.Contains(member.DisplayName!, missing.Message);
        using (var stored = await Put(owner, TeamPortrait.UrlFor(project.WorkspaceId, name), TeamPortraitTests.Picture))
            Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        var published = await Publish(drawn, first);
        Assert.Equal("presentation-unknown-field", Assert.Single(published.Issues).Code);
        var active = await Read<TeamEditorState>(owner.PostAsync(route + "/load", null));
        Assert.Equal(1, active.Definition.MemberSettings![member.InstanceId!].Presentation!.Unknown!["later"].GetInt32());
        using (var stale = await owner.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(bare, first)))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var url = TeamPortrait.UrlFor(project.WorkspaceId, name);
        foreach (var address in new[] { "/instances", "/instances?projectId=" + project.Id, "" })
        {
            var answer = await ReadOk(owner.GetAsync(members + address));
            var rows = (address.Length == 0 ? answer.GetProperty("instances") : answer).EnumerateArray().ToArray();
            var look = Row(rows, member).GetProperty("presentation");
            Assert.Equal(("Objects when a proof is missing.", url), (look.GetProperty("line").GetString(), look.GetProperty("portraitUrl").GetString()));
            Assert.False(look.TryGetProperty("voice", out _));
            Assert.False(Row(rows, other).TryGetProperty("presentation", out _));
        }
        // A project without its own values does not show those of another project.
        Assert.DoesNotContain("portraitUrl", (await ReadOk(owner.GetAsync(members + "/instances?projectId=PROJ-404"))).GetRawText());

        // The switch goes off again: other edits still publish, the look can be taken away and not come back.
        Write(factory, false);
        var budget = (await Publish(drawn with { WeeklyBudgetUsd = 7 }, published.Version)).Version;
        var line = Look(bare, new("Another line."));
        Assert.Contains("presentation-off", (await Refused(line, budget)).Issues.Select(issue => issue.Code));
        await Publish(bare, budget);
        var removal = factory.Services.GetRequiredService<StudioDecisionStore>().TeamDecisions()
            .MaxBy(record => record.Timeline[0].AtUtc)!;
        var undo = new DecisionOverrideRequest(removal.Timeline.Count, "undo", "Reverse this test change.");
        using (var restored = await owner.PostAsJsonAsync($"/api/decision-records/{removal.Id}/override", undo))
            Assert.Equal((HttpStatusCode.Conflict, "presentation-off"), (restored.StatusCode, await Code(restored)));
        Write(factory, true);
        await ReadOk(owner.PostAsJsonAsync($"/api/decision-records/{removal.Id}/override", undo));
        Assert.Contains(url, (await ReadOk(owner.GetAsync(members + "/instances"))).GetRawText());

        TeamDefinition Look(TeamDefinition team, TeamMemberPresentation presentation) => team with
        {
            MemberSettings = new Dictionary<string, TeamMemberSettings> { [member.InstanceId!] = new(Presentation: presentation) },
        };
        Task<TeamEditorCheck> Check(TeamDefinition team) => Read<TeamEditorCheck>(owner.PostAsJsonAsync(route + "/check", team));
        async Task<TeamEditorPublication> Publish(TeamDefinition team, string? version)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            return await Read<TeamEditorPublication>(owner.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(team, version)));
        }
        async Task<TeamEditorPublication> Refused(TeamDefinition team, string? version)
        {
            using var response = await owner.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(team, version));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<TeamEditorPublication>())!;
        }
        static JsonElement Row(JsonElement[] rows, TeamMemberActivationV1 one) =>
            Assert.Single(rows, row => row.GetProperty("instanceId").GetString() == one.InstanceId);
        static async Task<T> Read<T>(Task<HttpResponseMessage> request)
        {
            using var response = await request;
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_team_top_cannot_change_look_or_voice()
    {
        using var factory = BuildFactory();
        Write(factory, true);
        var project = RegisterAlpha(factory);
        using var owner = await OwnerClientAsync(factory);
        var route = $"/api/projects/{project.Id}/team";
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var lead = await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new("cost-controller", new(TeamMemberPlaces.Project, project.Id)));
        _clock.Advance(TimeSpan.FromDays(2));
        using var current = await OwnerClientAsync(factory);
        var team = new TeamDefinition(1, [lead.InstanceId!], [], [new(TeamAuthority.Edit, TeamDecisionRight.Alone, lead.Handle!, scope)],
            MemberSettings: new Dictionary<string, TeamMemberSettings> { [lead.InstanceId!] = new(Presentation: new("Says what is measured.")) });
        var published = await ReadOk(current.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(team, null)));
        var version = published.GetProperty("version").GetString();
        var session = factory.Services.GetRequiredService<AccessSecurityStore>()
            .MintTeamMemberOccurrenceSession(scope.WorkspaceId, lead.InstanceId!, "look");
        using var top = BearerClient(factory, session.Secret, "look");

        foreach (var draft in new[] { team with { PresentationStyle = new("toys") }, team with { MemberSettings = null } })
        {
            using var refused = await top.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(draft, version));
            Assert.Equal((HttpStatusCode.Forbidden, "team-presentation-owner-only"), (refused.StatusCode, await Code(refused)));
        }
        await ReadOk(top.PostAsJsonAsync(route + "/publish",
            new TeamEditorDraft(team with { NamingStrategy = JsonSerializer.SerializeToElement("V1") }, version)));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task The_Owner_reads_the_last_ten_changes_of_look_and_voice()
    {
        using var factory = BuildFactory();
        var project = RegisterAlpha(factory);
        using var owner = await OwnerClientAsync(factory);
        var route = $"/api/projects/{project.Id}/team";
        var member = await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var team = new TeamDefinition(1, [member.InstanceId!], [], []);

        Assert.Empty(await Versions());
        Assert.False((await ReadOk(owner.PostAsync(route + "/load", null))).GetProperty("savesPresentation").GetBoolean());
        Write(factory, true);
        Assert.True((await ReadOk(owner.PostAsync(route + "/load", null))).GetProperty("savesPresentation").GetBoolean());

        var version = await Publish(team, null);
        Assert.Empty(await Versions());
        for (var number = 1; number <= 11; number++)
        {
            var settings = new Dictionary<string, TeamMemberSettings> { [member.InstanceId!] = new(Presentation: new($"Line {number}")) };
            version = await Publish(team with { PresentationStyle = new("birds"), MemberSettings = settings }, version);
            // A change of something else is no version of the look.
            if (number == 11) await Publish(team with { PresentationStyle = new("birds"), MemberSettings = settings, WeeklyBudgetUsd = 3 }, version);
        }

        var versions = await Versions();
        Assert.Equal(10, versions.Length);
        Assert.Equal(Enumerable.Range(2, 10).Reverse().Select(number => $"Line {number}"),
            versions.Select(row => row.GetProperty("members").GetProperty(member.InstanceId!).GetProperty("line").GetString()));
        Assert.Equal((version, "birds"), (versions[0].GetProperty("version").GetString(), versions[0].GetProperty("style").GetProperty("set").GetString()));
        var state = await ReadOk(owner.PostAsync(route + "/load", null));
        Assert.All(versions, row => Assert.Equal(state.GetProperty("owner").GetString(), row.GetProperty("person").GetString()));
        Assert.All(versions, row => Assert.Equal(DateTimeKind.Utc, row.GetProperty("atUtc").GetDateTime().Kind));

        using (var viewer = Viewer(factory, project))
        {
            using var history = await viewer.PostAsync(route + "/presentation/versions", null);
            Assert.Equal(HttpStatusCode.Forbidden, history.StatusCode);
            using var load = await viewer.PostAsync(route + "/load", null);
            Assert.Equal(HttpStatusCode.Forbidden, load.StatusCode);
            using var publish = await viewer.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(team, version));
            Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
        }
        using var unknown = await owner.PostAsync("/api/projects/PROJ-404/team/presentation/versions", null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        async Task<JsonElement[]> Versions() =>
            (await ReadOk(owner.PostAsync(route + "/presentation/versions", null))).GetProperty("versions").EnumerateArray().ToArray();
        async Task<string?> Publish(TeamDefinition draft, string? baseVersion) =>
            (await ReadOk(owner.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(draft, baseVersion)))).GetProperty("version").GetString();
    }

    /// <summary>
    /// AGT-5648: a stored portrait made the data repository refuse every later commit, so no voice reached the chat.
    /// Outside MachineBound on purpose: the card review runs it.
    /// </summary>
    [Fact]
    public async Task A_published_team_file_with_a_portrait_gives_the_chat_its_style_note()
    {
        using var factory = BuildFactory();
        var project = RegisterAlpha(factory);
        using var owner = await OwnerClientAsync(factory);
        var member = await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var presentations = factory.Services.GetRequiredService<ITeamMemberPresentations>();
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var name = TeamPortrait.NameOf(TeamPortraitTests.Picture);

        var bare = new TeamDefinition(1, [member.InstanceId!], [], []);
        var version = Store(null, scope.Path, JsonSerializer.Serialize(bare, TeamDefinition.Json));
        Assert.Null(Note());

        version = Store(version, TeamPortrait.PathFor(project.WorkspaceId, name), TeamPortraitTests.Picture);
        var styled = bare with
        {
            MemberSettings = new Dictionary<string, TeamMemberSettings>
            {
                [member.InstanceId!] = new(Presentation: new(Voice: "Calm and short.", AnswerLength: new(1, 2), Portrait: name)),
            },
        };
        version = Store(version, scope.Path, JsonSerializer.Serialize(styled, TeamDefinition.Json));
        Assert.Equal("Wording: Calm and short. Answer in one line. " + TeamMemberStyleNote.Limits, Note());

        Store(version, scope.Path, JsonSerializer.Serialize(bare, TeamDefinition.Json));
        Assert.Null(Note());

        string? Note() => presentations.For(project.WorkspaceId, project.Id)
            .StyleNote(member.InstanceId!, TeamMemberPlaceOfAnswer.Chat);
        string Store(string? expected, string path, string content) =>
            data.Write(expected, new Dictionary<string, string?> { [path] = content }, StudioDataAuthor.Studio, "Test change")!;
    }

    private static void Write(WebApplicationFactory<Program> factory, bool on) =>
        factory.Services.GetRequiredService<IConfiguration>()[TeamPresentationPolicy.WriteSetting] = on ? "true" : "false";

    private static Task<HttpResponseMessage> Put(HttpClient client, string path, string content, string type = "image/svg+xml") =>
        client.PutAsync(path, new StringContent(content, Encoding.UTF8, type));

    private static async Task<string?> Code(HttpResponseMessage response) => (await Body(response)).GetProperty("error").GetString();

    private static HttpClient Viewer(WebApplicationFactory<Program> factory, ProjectRecord project)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invite = security.InviteUser(new InviteUserRequest("look.viewer", "Look Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", viewer.CsrfToken);
        return client;
    }
}
