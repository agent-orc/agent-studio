using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Goals;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: descriptor dates only order two archived documents.

/// <summary>
/// The document kind <c>goal</c> through the real host (AGT-5554): the kind and
/// goals routes keep both rules of a goal document, every other writer keeps
/// them too, and the goal reads name the document as the page of the goal.
/// </summary>
public sealed class GoalDocumentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "goal-documents-" + Guid.NewGuid().ToString("N"));

    public GoalDocumentTests() => Directory.CreateDirectory(Path.Combine(_root, "docs"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task The_kind_goal_needs_exactly_one_goal_and_no_other_document_that_is_not_archived()
    {
        WriteDocument("first");
        WriteDocument("second");
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        var (one, two) = (CreateGoal(factory, "One"), CreateGoal(factory, "Two"));

        await Refused(SetKind(client, "first", "goal"), "would name none");
        await Ok(SetGoals(client, "first", one, two));
        await Refused(SetKind(client, "first", "goal"), $"would name 2: {one}, {two}");
        Assert.Null(Descriptor("first")["kind"]);

        await Ok(SetGoals(client, "first", one));
        var set = await Ok(SetKind(client, "first", "goal"));
        Assert.Equal(("goal", "active"), (set.GetProperty("kind").GetString(), set.GetProperty("state").GetString()));

        await Ok(SetGoals(client, "second", one));
        await Refused(SetKind(client, "second", "goal"), "\"Page of first\" (first)");
        await Ok(Move(client, "first", "done"));
        await Ok(SetKind(client, "second", "goal"));
        // Taking the archived one back would give the goal two documents again.
        await Refused(Move(client, "first", "active"), "\"Page of second\" (second)");
        Assert.Equal("done", Descriptor("first")["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_goal_document_keeps_exactly_one_goal()
    {
        WriteDocument("first");
        WriteDocument("second");
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        var (one, two) = (CreateGoal(factory, "One"), CreateGoal(factory, "Two"));
        await Ok(SetGoals(client, "first", one));
        await Ok(SetKind(client, "first", "goal"));
        await Ok(SetGoals(client, "second", two));
        await Ok(SetKind(client, "second", "goal"));

        await Refused(SetGoals(client, "first"), "would name none");
        await Refused(SetGoals(client, "first", one, two), "would name 2");
        await Refused(SetGoals(client, "first", two), "\"Page of second\" (second)");
        Assert.Equal(one, Assert.Single(Descriptor("first")["goals"]!.AsArray())!.GetValue<string>());

        // Another kind gives the document back its freedom.
        await Ok(SetKind(client, "first", "plan"));
        await Ok(SetGoals(client, "first"));
    }

    [Fact]
    public async Task The_goal_and_the_phone_name_the_page_of_a_goal_and_null_without_one()
    {
        WriteDocument("first");
        WriteDocument("second");
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        var goal = CreateGoal(factory, "One");
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Project")!;
        var phone = $"/api/workspaces/{project.WorkspaceId}/team-members/brief/goals/{project.Id}/{goal}";
        async Task<JsonElement> Page() => (await Ok(client.GetAsync($"/api/projects/Project/goals/{goal}"))).GetProperty("page");

        await Ok(SetGoals(client, "first", goal));
        Assert.Equal(JsonValueKind.Null, (await Page()).ValueKind);
        Assert.False((await Ok(client.GetAsync(phone))).TryGetProperty("page", out _));

        await Ok(SetKind(client, "first", "goal"));
        var page = await Page();
        Assert.Equal(["id", "title", "entryPath"], page.EnumerateObject().Select(field => field.Name));
        Assert.Equal(("first", "Page of first", "docs/first/index.html"), (page.GetProperty("id").GetString(),
            page.GetProperty("title").GetString(), page.GetProperty("entryPath").GetString()));
        var link = (await Ok(client.GetAsync(phone))).GetProperty("page");
        Assert.Equal((project.Id, "first", "Page of first"), (link.GetProperty("project").GetString(),
            link.GetProperty("key").GetString(), link.GetProperty("title").GetString()));

        // A write of the goal answers with its page, so the open goal page keeps it.
        var moved = await Ok(client.PostAsJsonAsync($"/api/projects/Project/goals/{goal}/move", new { to = "active", reason = "Start." }));
        Assert.Equal("first", moved.GetProperty("goal").GetProperty("page").GetProperty("id").GetString());

        // A finished goal keeps its archived page until another document takes the place.
        await Ok(Move(client, "first", "done"));
        Assert.Equal("first", (await Page()).GetProperty("id").GetString());
        await Ok(SetGoals(client, "second", goal));
        await Ok(SetKind(client, "second", "goal"));
        Assert.Equal("second", (await Page()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task The_page_follows_its_goal_into_the_archive_and_back()
    {
        WriteDocument("first");
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        var goal = CreateGoal(factory, "One");
        var url = $"/api/projects/Project/goals/{goal}";
        await Ok(SetGoals(client, "first", goal));
        await Ok(SetKind(client, "first", "goal"));
        Task<HttpResponseMessage> MoveGoal(string to, string reason) => client.PostAsJsonAsync(url + "/move", new { to, reason });
        (string?, string?, string?) Page()
        {
            var last = Descriptor("first")["lifecycleHistory"]!.AsArray()[^1]!;
            return (Descriptor("first")["state"]!.GetValue<string>(), last["editedBy"]!.GetValue<string>(), last["note"]!.GetValue<string>());
        }

        await Ok(client.PostAsJsonAsync(url + "/milestones", new { title = "Step", due = "2027-01-01", criteria = Array.Empty<string>() }));
        await Ok(MoveGoal("active", "Start."));
        var reached = (await Ok(client.PostAsJsonAsync(url + "/milestones/M1/reach", new { }))).GetProperty("goal");
        Assert.Equal(("achieved", "first"), (reached.GetProperty("state").GetString(), reached.GetProperty("page").GetProperty("id").GetString()));
        Assert.Equal(("done", "Studio", "All milestones reached"), Page());

        var entries = Descriptor("first")["lifecycleHistory"]!.AsArray().Count;
        await Ok(MoveGoal("closed", "Filed."));
        Assert.Equal(entries, Descriptor("first")["lifecycleHistory"]!.AsArray().Count);

        await Ok(MoveGoal("active", "More to do."));
        Assert.Equal(("active", "Operator", "More to do."), Page());
        await Ok(MoveGoal("dropped", "Not needed."));
        Assert.Equal(("done", "Operator", "Not needed."), Page());
    }

    [Fact]
    public async Task A_missed_page_move_is_repeated_and_a_later_change_by_hand_stands()
    {
        WriteDocument("first");
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        var goals = factory.Services.GetRequiredService<GoalService>();
        var goal = CreateGoal(factory, "One");
        await Ok(SetGoals(client, "first", goal));
        await Ok(SetKind(client, "first", "goal"));
        Assert.True(goals.Move("Project", goal, new() { To = "active", Reason = "Start." }).Success);

        // The descriptor cannot be written, so the goal is achieved and its page stays behind.
        var descriptor = Path.Combine(_root, "docs", "first", "workbench.json");
        var valid = File.ReadAllText(descriptor);
        File.WriteAllText(descriptor, "{");
        factory.Services.GetRequiredService<ProjectDocsService>().InvalidateWikiContent("Project");
        Assert.True(goals.Move("Project", goal, new() { To = "achieved", Reason = "Done." }).Success);
        File.WriteAllText(descriptor, valid);
        factory.Services.GetRequiredService<ProjectDocsService>().InvalidateWikiContent("Project");
        Assert.Equal("active", Descriptor("first")["state"]!.GetValue<string>());

        goals.ReconcilePages("Project");
        Assert.Equal("done", Descriptor("first")["state"]!.GetValue<string>());
        Assert.Equal("Done.", Descriptor("first")["statusReason"]!.GetValue<string>());

        // Somebody opens the page again after the goal was achieved.
        await Ok(Move(client, "first", "active"));
        var edited = Descriptor("first");
        edited["lifecycleHistory"]!.AsArray()[^1]!["editedAt"] = DateTimeOffset.Parse(goals.Get("Project", goal)!.ArchivedAt!, System.Globalization.CultureInfo.InvariantCulture)
            .AddMinutes(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        File.WriteAllText(descriptor, edited.ToJsonString());
        factory.Services.GetRequiredService<ProjectDocsService>().InvalidateWikiContent("Project");
        goals.ReconcilePages("Project");
        Assert.Equal("active", Descriptor("first")["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_authoring_routes_keep_the_rules_too()
    {
        WriteDocument("first");
        WriteDocument("second");
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        var goal = CreateGoal(factory, "One");

        await Refused(client.PostAsJsonAsync("/api/projects/Project/dossiers", new { title = "New page", kind = "goal" }), "exactly one goal");
        Assert.False(Directory.Exists(Path.Combine(_root, "docs", "new-page")));
        await Refused(await SetField(client, "first"), "would name none");
        await Ok(SetGoals(client, "first", goal));
        Assert.Equal("active", (await Ok(await SetField(client, "first"))).GetProperty("state").GetString());
        await Ok(SetGoals(client, "second", goal));
        await Refused(await SetField(client, "second"), "(first)");

        await Ok(MoveDossier(client, "first", "done"));
        await Ok(await SetField(client, "second"));
        await Refused(await MoveDossier(client, "first", "active"), "(second)");
    }

    [Fact]
    public void The_chat_does_not_offer_to_create_a_goal_document()
    {
        using var factory = Factory();
        var check = factory.Services.GetRequiredService<ChatActionService>().ValidateMemberProposal(new ChatActionProposal
        {
            Kind = ChatActionKinds.DocumentCreate, Project = "Project",
            Args = JsonSerializer.SerializeToElement(new { title = "Page", body = "# Page", kind = "goal" }),
        }, Path.Combine(_root, ".orchestrator", "jobs"));

        Assert.Contains("cannot create a Goal document", check.Error);
    }

    private static Task<HttpResponseMessage> SetKind(HttpClient client, string id, string kind) =>
        client.PutAsJsonAsync($"/api/projects/Project/workbenches/{id}/kind", new { kind, reason = "Test.", actor = "Operator" });

    private static Task<HttpResponseMessage> SetGoals(HttpClient client, string id, params string[] goals) =>
        client.PutAsJsonAsync($"/api/projects/Project/workbenches/{id}/goals", new { goals });

    private static Task<HttpResponseMessage> Move(HttpClient client, string id, string state) =>
        client.PostAsJsonAsync($"/api/projects/Project/workbenches/{id}/state", new { state, reason = "Test.", actor = "Operator" });

    private static async Task<HttpResponseMessage> SetField(HttpClient client, string id) =>
        await client.PutAsJsonAsync($"/api/projects/Project/dossiers/{id}/fields",
            new { kind = "goal", reason = "Test.", expectedRevision = await Revision(client, id) });

    private static async Task<HttpResponseMessage> MoveDossier(HttpClient client, string id, string to) =>
        await client.PostAsJsonAsync($"/api/projects/Project/dossiers/{id}/move",
            new { to, reason = "Test.", expectedRevision = await Revision(client, id) });

    private static async Task<string> Revision(HttpClient client, string id) =>
        (await Ok(client.GetAsync($"/api/projects/Project/dossiers/{id}"))).GetProperty("revision").GetString()!;

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> request) => await Ok(await request);

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    private static async Task Refused(Task<HttpResponseMessage> request, string reason) => await Refused(await request, reason);

    private static async Task Refused(HttpResponseMessage response, string reason)
    {
        using (response)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(response.StatusCode == HttpStatusCode.Conflict, body.GetRawText());
            Assert.Equal("goal-document", body.GetProperty("errorCode").GetString());
            Assert.Contains(reason, body.GetProperty("error").GetString());
        }
    }

    private static string CreateGoal(WebApplicationFactory<Program> factory, string title)
    {
        var result = factory.Services.GetRequiredService<GoalService>().Create("Project",
            new CreateGoalRequest { Type = "outcome", Title = title, Owner = "product-manager" });
        Assert.True(result.Success, result.Error);
        return result.Goal!.Key;
    }

    private JsonObject Descriptor(string id) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(_root, "docs", id, "workbench.json")))!.AsObject();

    private void WriteDocument(string id)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "docs", id)).FullName;
        File.WriteAllText(Path.Combine(folder, "index.html"), $"<h1>{id}</h1>");
        File.WriteAllText(Path.Combine(folder, "workbench.json"), $$"""
          {"schemaVersion":1,"id":"{{id}}","title":"Page of {{id}}","summary":"The goal in one page.","entrypoint":"index.html","status":"decided","updatedAt":"2026-12-20T10:00:00Z"}
          """);
    }

    private static async Task<HttpClient> OwnerClient(WebApplicationFactory<Program> factory)
    {
        var password = string.Join(' ', "goal", "owner", "battery", "staple!");
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        (await client.PostAsJsonAsync("/api/auth/bootstrap", new { username = "local.owner", password, displayName = "Local Owner" }))
            .EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "local.owner", password })).EnsureSuccessStatusCode();
        return client;
    }

    private WebApplicationFactory<Program> Factory()
    {
        // The goals of these tests belong to the role product-manager; this member fills it, so they can start.
        GoalServiceTests.WriteMembers(Path.Combine(_root, ".metadata", "team-members"), DefaultWorkspace.Id,
            GoalServiceTests.Activation("product-manager") with
            {
                InstanceId = "product-instance", Name = "Pat", DisplayName = "Pat", Handle = "@pat",
                Place = new TeamMemberPlace(TeamMemberPlaces.Workspace, DefaultWorkspace.Id),
            });
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = SecurityProfiles.Local,
                ["AllowedHosts"] = "*",
                ["WatchPaths:0:Name"] = "Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
            }));
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(
            Path.Combine(_root, ".orchestrator", "jobs"), "Project", DefaultWorkspace.Id);
        return factory;
    }
}
