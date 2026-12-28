using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Docs;
using AgentStudio.Goals;
using AgentStudio.Runner;
using AgentStudio.Security;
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

    /// <summary>AGT-5555: an active goal page keeps its state, and each answer leaves the list of what waits.</summary>
    [Fact]
    public async Task The_open_decisions_of_an_active_goal_page_wait_for_the_person_until_each_is_answered()
    {
        WriteDocument("first", Questions);
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        await Ok(SetGoals(client, "first", CreateGoal(factory, "One")));
        await Ok(SetKind(client, "first", "goal"));
        Assert.Equal("decided", Descriptor("first")["status"]!.GetValue<string>());
        Assert.Equal(2, Document(factory, "first").GetProperty("workbench").GetProperty("openDecisionCount").GetInt32());
        Assert.Equal(["dossier|first|proof", "dossier|first|window"], await Waiting(client));

        await Ok(await Confirm(factory, client, Answer("window", "days-7", "Short is enough.")));

        Assert.Equal(["dossier|first|proof"], await Waiting(client));
        var descriptor = Descriptor("first");
        Assert.Equal(("decided", "active"), (descriptor["status"]!.GetValue<string>(), descriptor["state"]!.GetValue<string>()));
        var document = Document(factory, "first").GetProperty("workbench");
        Assert.Equal((1, "active"), (document.GetProperty("openDecisionCount").GetInt32(), document.GetProperty("state").GetString()));

        await Ok(await Confirm(factory, client, Answer("window", "days-7", "Short is enough."), Answer("proof", "receipt")));
        Assert.Empty(await Waiting(client));

        // An archived page takes no more answers.
        await Ok(Move(client, "first", "done"));
        using var archived = await Confirm(factory, client, Answer("window", "days-30"));
        Assert.Equal(HttpStatusCode.Conflict, archived.StatusCode);
    }

    [Fact]
    public async Task An_added_paragraph_is_stored_with_name_and_time_and_the_earlier_text_cannot_be_changed()
    {
        WriteDocument("first", Questions);
        using var factory = Factory();
        using var client = await OwnerClient(factory);
        await Ok(SetGoals(client, "first", CreateGoal(factory, "One")));
        await Ok(SetKind(client, "first", "goal"));
        // The server writes name and time; what a client sends for them does not count.
        await Ok(await Confirm(factory, client, new { decisionId = "window", kind = "single", selectedOptionIds = new[] { "days-7" },
            comment = "Short is enough.", commentBy = "Somebody else", commentAt = "2020-01-01T00:00:00Z" }));
        var first = Recorded("first", "window");
        Assert.Equal(("Short is enough.", "Ada Owner"), (first["comment"]!.GetValue<string>(), first["commentBy"]!.GetValue<string>()));
        Assert.StartsWith(DateTime.UtcNow.ToString("yyyy"), first["commentAt"]!.GetValue<string>());

        await Ok(await ConfirmAs(factory, client, "Ben", Answer("window", "days-7", "Short is enough.\n\nThe auditor agrees.")));
        var added = Recorded("first", "window");
        Assert.Matches(@"^Short is enough\.\n\nBen, \d{1,2} \w{3} \d{4}, \d\d:\d\d UTC:\nThe auditor agrees\.$", added["comment"]!.GetValue<string>());
        Assert.Equal(first["commentBy"]!.GetValue<string>(), added["commentBy"]!.GetValue<string>());
        Assert.Equal(first["commentAt"]!.GetValue<string>(), added["commentAt"]!.GetValue<string>());

        var before = File.ReadAllText(DescriptorPath("first"));
        foreach (var text in new[] { "Long is better.", "Short", "Short is enough. Or not." })
        {
            using var refused = await Confirm(factory, client, Answer("window", "days-7", text));
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal("comment-locked", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
        }
        Assert.Equal(before, File.ReadAllText(DescriptorPath("first")));

        // An answer the request leaves out, and another choice without a comment, keep the text too.
        await Ok(await Confirm(factory, client, Answer("proof", "receipt")));
        await Ok(await Confirm(factory, client, Answer("window", "days-30"), Answer("proof", "receipt")));
        var changed = Recorded("first", "window");
        Assert.Equal("days-30", changed["selectedOptionIds"]![0]!.GetValue<string>());
        Assert.Equal(added["comment"]!.GetValue<string>(), changed["comment"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_comment_recorded_before_names_and_times_were_stored_reads_with_those_of_its_receipt()
    {
        WriteDocument("first", Questions);
        var descriptor = Descriptor("first");
        descriptor["status"] = "decision-pending";
        descriptor["decision"] = JsonNode.Parse("""
            {"outcome":"record-only","action":"recorded","state":"succeeded","operationId":"older-answer","sourceRevision":"abcdef0",
             "preparedAt":"2026-12-01T08:00:00Z","preparedBy":"Ada","confirmedAt":"2026-12-01T08:00:00Z","confirmedBy":"Ada",
             "decidedAt":"2026-12-01T08:00:00Z","spawnedTaskKeys":[],
             "responses":[{"decisionId":"window","kind":"single","selectedOptionIds":["days-7"],"comment":"Older text."}]}
            """);
        File.WriteAllText(DescriptorPath("first"), descriptor.ToJsonString());
        using var factory = Factory();
        using var client = await OwnerClient(factory);

        var recorded = Document(factory, "first").GetProperty("workbench").GetProperty("recordedResponses")[0];
        Assert.Equal(("Ada", "2026-12-01T08:00:00Z"), (recorded.GetProperty("commentBy").GetString(), recorded.GetProperty("commentAt").GetString()));

        await Ok(await ConfirmAs(factory, client, "Ben", Answer("window", "days-7", "Older text.\n\nNewer text.")));
        Assert.Equal("2026-12-01T08:00:00Z", Recorded("first", "window")["commentAt"]!.GetValue<string>());
    }

    private const string Questions = """
        <h1>Page</h1>
        <section data-decision-id="window" data-decision-kind="single"><h2>Which window?</h2>
          <label data-option-id="days-7"><input type="radio">7 days</label><label data-option-id="days-30"><input type="radio">30 days</label></section>
        <section data-decision-id="proof" data-decision-kind="single"><h2>Which proof?</h2>
          <label data-option-id="receipt"><input type="radio">Receipt</label><label data-option-id="none"><input type="radio">None</label></section>
        """;

    private static object Answer(string decisionId, string option, string? comment = null) =>
        new { decisionId, kind = "single", selectedOptionIds = new[] { option }, comment };

    private static Task<HttpResponseMessage> Confirm(WebApplicationFactory<Program> factory, HttpClient client, params object[] responses) =>
        ConfirmAs(factory, client, "Ada Owner", responses);

    private static async Task<HttpResponseMessage> ConfirmAs(WebApplicationFactory<Program> factory, HttpClient client, string actor,
        params object[] responses)
    {
        const string id = "first";
        return await client.PostAsJsonAsync($"/api/projects/Project/workbenches/{id}/decisions/confirm", new
        {
            operationId = "answer-" + Guid.NewGuid().ToString("N"), outcome = "record-only", actor, confirmed = true,
            expectedFingerprint = Document(factory, id).GetProperty("fingerprint").GetString(), responses,
        });
    }

    /// <summary>The document as its route returns it; read outside a request, which may not start Git to fill the cold cache.</summary>
    private static JsonElement Document(WebApplicationFactory<Program> factory, string id) => JsonSerializer.SerializeToElement(
        factory.Services.GetRequiredService<ProjectDocsService>().ReadWikiWorkbench("Project", id), JsonSerializerOptions.Web);

    private static async Task<string[]> Waiting(HttpClient client) =>
        [.. (await Ok(client.GetAsync("/api/operator/attention/brief"))).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("occurrenceId").GetString()!).Where(id => id.StartsWith("dossier|")).Order(StringComparer.Ordinal)];

    private JsonObject Recorded(string id, string decisionId) => Descriptor(id)["decision"]!["responses"]!.AsArray()
        .Select(response => response!.AsObject()).Single(response => response["decisionId"]!.GetValue<string>() == decisionId);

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
        JsonNode.Parse(File.ReadAllText(DescriptorPath(id)))!.AsObject();

    private string DescriptorPath(string id) => Path.Combine(_root, "docs", id, "workbench.json");

    private void WriteDocument(string id, string? page = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "docs", id)).FullName;
        File.WriteAllText(Path.Combine(folder, "index.html"), page ?? $"<h1>{id}</h1>");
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
