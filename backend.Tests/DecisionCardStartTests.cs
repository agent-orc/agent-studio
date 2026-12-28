using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// A confirmed answer starts the cards its option names (AGT-5556), through
/// the real confirm route: the map is read and refused, cards move once, the
/// brief carries the Owner's comment, a changed answer takes back its own
/// cards, and the goals of the document get their journal entry.
/// </summary>
public sealed class DecisionCardStartTests : IDisposable
{
    private const string Document = "/api/projects/Project/workbenches/routing";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-card-start-" + Guid.NewGuid().ToString("N"));
    private string Jobs => Path.Combine(_root, ".orchestrator", "jobs");

    public DecisionCardStartTests()
    {
        foreach (var lane in TaskStates.All) Directory.CreateDirectory(Path.Combine(Jobs, lane));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best-effort */ }
    }

    [Fact]
    public void Option_cards_are_read_with_normalized_keys_and_stay_absent_without_the_map()
    {
        var entries = Read("""{ "A": ["prj-1", "PRJ-1", "PRJ-2"], "B": [] }""");

        Assert.Equal(["PRJ-1", "PRJ-2"], entries[0].OptionCards!["A"].Select(card => card.Key));
        Assert.Empty(entries[0].OptionCards!["B"]);
        Assert.Null(entries[1].OptionCards);
        Assert.DoesNotContain("optionCards", JsonSerializer.Serialize(entries[1], JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData("""{ "C": ["PRJ-1"] }""", "unknown option 'C'")]
    [InlineData("""{ "A": ["PRJ-W1"] }""", "malformed card key")]
    [InlineData("""{ "A": ["PRJ-1\n"] }""", "malformed card key")]
    [InlineData("""{ "A": [7] }""", "malformed card key")]
    [InlineData("""{ "A": "PRJ-1" }""", "needs a list")]
    [InlineData("""["PRJ-1"]""", "must map option ids")]
    public void A_malformed_map_is_refused(string map, string problem) =>
        Assert.Contains(problem, Assert.Throws<InvalidDataException>(() => Read(map)).Message);

    [Fact]
    public void An_option_names_at_most_twenty_cards()
    {
        string Map(int count) => new JsonObject
        {
            ["A"] = new JsonArray(Enumerable.Range(1, count).Select(number => (JsonNode)$"PRJ-{number}").ToArray()),
        }.ToJsonString();

        Assert.Equal(20, Read(Map(20))[0].OptionCards!["A"].Count);
        Assert.Contains("more than 20", Assert.Throws<InvalidDataException>(() => Read(Map(21))).Message);
    }

    [Fact]
    public void An_edit_keeps_every_option_that_starts_cards()
    {
        var descriptor = JsonNode.Parse(Descriptor("""{ "A": ["PRJ-1"] }"""))!.AsObject();
        (string Code, string Message)? Edit(Dictionary<string, string> options) => DocumentDecisionEntries.Apply(descriptor,
            new DocumentDecisionChange { Action = "edit", DecisionId = "D-1", Options = options }, "Ada", "2026-12-28T10:00:00Z"); // clock-independent: stored text that no code compares with now

        Assert.Equal("validation", Edit(new() { ["B"] = "Pause" })!.Value.Code);
        Assert.Null(Edit(new() { ["A"] = "Build all" }));
    }

    [Theory]
    [InlineData(null, false, "refused")]
    [InlineData(TaskStates.OrchestratorPrep, false, "already-running")]
    [InlineData(TaskStates.Ready, false, "already-ready")]
    [InlineData(TaskStates.Ready, true, "already-running")]
    [InlineData(TaskStates.HumanReview, false, "already-running")]
    [InlineData(TaskStates.Archive, false, "already-finished")]
    public void A_chosen_card_outside_Backlog_and_Preparation_is_not_moved(string? lane, bool live, string status)
    {
        var plan = DecisionCardStartPolicy.Chosen(new DecisionCardFacts(lane, live));

        Assert.Equal(status, plan.Status);
        Assert.NotEqual(DecisionCardStep.Start, plan.Step);
    }

    [Theory]
    [InlineData(TaskStates.Backlog)]
    [InlineData(TaskStates.Preparation)]
    public void A_waiting_card_starts_once_per_request(string lane)
    {
        var waiting = new DecisionCardFacts(lane, Live: false);

        Assert.Equal(new DecisionCardPlan(DecisionCardStep.Start, "started"), DecisionCardStartPolicy.Chosen(waiting));
        Assert.Equal(new DecisionCardPlan(DecisionCardStep.Settled, "started"), DecisionCardStartPolicy.Chosen(waiting with { Applied = true }));
        Assert.Equal(new DecisionCardPlan(DecisionCardStep.Settled, "returned"),
            DecisionCardStartPolicy.Former(waiting with { StartedBefore = true, Applied = true }));
    }

    [Fact]
    public void Only_a_card_that_this_decision_put_into_Ready_goes_back()
    {
        var ready = new DecisionCardFacts(TaskStates.Ready, Live: false, StartedBefore: true, OwnsReady: true);

        Assert.Equal(DecisionCardStep.Return, DecisionCardStartPolicy.Former(ready).Step);
        Assert.Equal(DecisionCardStep.Restate, DecisionCardStartPolicy.Former(ready with { OwnsReady = false }).Step);
        Assert.Equal(DecisionCardStep.Restate, DecisionCardStartPolicy.Former(ready with { NamedByOtherAnswer = true }).Step);
        Assert.Equal("already-running", DecisionCardStartPolicy.Former(ready with { Live = true }).Status);
        Assert.Equal(DecisionCardStep.Skip, DecisionCardStartPolicy.Former(ready with { StartedBefore = false }).Step);
        Assert.Equal(DecisionCardStep.Skip, DecisionCardStartPolicy.Former(ready with { Lane = TaskStates.Preparation }).Step);
    }

    [Fact]
    public async Task A_confirmed_answer_moves_its_waiting_cards_once_and_reports_every_card()
    {
        Card(1, TaskStates.Backlog);
        Card(2, TaskStates.Preparation);
        Card(3, TaskStates.Backlog);
        Card(4, TaskStates.Completed);
        Card(5, TaskStates.Preparation, kind: TaskKinds.Decision);
        WriteDocument("""{ "A": ["PRJ-1", "PRJ-5", "PRJ-99", "PRJ-2", "PRJ-3", "PRJ-4"] }""");
        using var factory = Factory();
        using var http = Client(factory);
        // The host requeues a card that waits in Progress without a run at start, so this one gets there later.
        var states = factory.Services.GetRequiredService<TaskStateMachine>();
        Assert.Equal(MoveJobStatus.Success, states.MoveJob("card-3", TaskStates.Progress, Jobs).Status);

        // The detail route itself reads Git, which the strict read guard refuses in a test host.
        var described = factory.Services.GetRequiredService<DecisionCardStartService>().Describe("Project", Item(factory));
        var named = JsonSerializer.SerializeToElement(described, JsonSerializerOptions.Web)
            .GetProperty("decisionEntries")[0].GetProperty("optionCards").GetProperty("A");
        Assert.Equal(("PRJ-1", "Card 1", TaskStates.Backlog), (named[0].GetProperty("key").GetString(),
            named[0].GetProperty("title").GetString(), named[0].GetProperty("lane").GetString()));
        Assert.Equal("""{"key":"PRJ-99"}""", named[2].GetRawText());

        var request = Request(factory, "operation-one", ("D-1", "A", "Keep it <!-- small -->\nand fast."));
        var result = await Confirm(http, request);

        var cards = Cards(result);
        Assert.Equal(["PRJ-1 started", "PRJ-5 refused", "PRJ-99 refused", "PRJ-2 started", "PRJ-3 already-running",
            "PRJ-4 already-finished"], cards.Select(card => $"{card.Key} {card.Status}"));
        Assert.All(cards.Where(card => card.Status == "refused"), card => Assert.False(string.IsNullOrWhiteSpace(card.Reason)));
        Assert.True(result.GetProperty("cardStarts").GetProperty("movesAllowed").GetBoolean());
        Assert.Equal([TaskStates.Ready, TaskStates.Ready, TaskStates.Progress, TaskStates.Completed, TaskStates.Preparation],
            Lanes(factory, 1, 2, 3, 4, 5));
        var brief = Prompt(factory, 1);
        Assert.StartsWith("# Card 1", brief);
        Assert.Contains("## Owner decision\n\n- Question: Which work starts?\n- Chosen option: A, Build it\n- Comment:\n\n"
            + "  > Keep it &lt;!-- small --&gt;\n  > and fast.\n\n- Decided by: Ada Owner at 20", brief);
        Assert.DoesNotContain("Owner decision", Prompt(factory, 3));
        Assert.DoesNotContain("Owner decision", Prompt(factory, 4));

        // The same request again answers the same and moves nothing, not even a card the Owner took back.
        Assert.Equal(MoveJobStatus.Success, states.MoveJob("card-2", TaskStates.Preparation, Jobs, "human:ada").Status);
        var moves = Moves(factory, 1);
        var repeated = await Confirm(http, request);
        Assert.True(repeated.GetProperty("idempotent").GetBoolean());
        Assert.Equal(cards.Select(card => card.Status), Cards(repeated).Select(card => card.Status));
        Assert.Equal((moves, brief), (Moves(factory, 1), Prompt(factory, 1)));
        Assert.Equal([TaskStates.Ready, TaskStates.Preparation], Lanes(factory, 1, 2));

        using var conflict = await http.PostAsJsonAsync(Document + "/decisions/confirm",
            Request(factory, "operation-one", ("D-1", "B", null)));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("operation-id-conflict", (await conflict.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task A_changed_answer_takes_back_its_waiting_cards_and_names_the_running_ones()
    {
        foreach (var number in new[] { 1, 2, 3, 4, 6 }) Card(number, TaskStates.Backlog);
        WriteDocument("""{ "A": ["PRJ-1", "PRJ-2", "PRJ-3"], "B": ["PRJ-2", "PRJ-4"] }""", second: """{ "A": ["PRJ-6"] }""");
        using var factory = Factory();
        using var http = Client(factory);
        var first = await Confirm(http, Request(factory, "operation-one", ("D-1", "A", "First."), ("D-2", "A", null)));
        Assert.All(Cards(first), card => Assert.Equal((card.Key, "started", null), (card.Key, card.Status, card.Reason)));
        Assert.Equal([TaskStates.Ready, TaskStates.Ready, TaskStates.Ready, TaskStates.Backlog, TaskStates.Ready],
            Lanes(factory, 1, 2, 3, 4, 6));
        var states = factory.Services.GetRequiredService<TaskStateMachine>();
        Assert.Equal(MoveJobStatus.Success, states.MoveJob("card-3", TaskStates.Progress, Jobs).Status);
        Assert.Equal(MoveJobStatus.Success, states.MoveJob("card-6", TaskStates.Preparation, Jobs, "human:ada").Status);
        var running = Prompt(factory, 3);

        var result = await Confirm(http, Request(factory, "operation-two", ("D-1", "B", "First.\n\nSecond."), ("D-2", "A", null)));

        Assert.Equal(["PRJ-2 already-ready", "PRJ-4 started", "PRJ-1 returned", "PRJ-3 already-running"],
            Cards(result).Select(card => $"{card.Key} {card.Status}"));
        // The unchanged second answer moves nothing.
        Assert.Equal([TaskStates.Preparation, TaskStates.Ready, TaskStates.Progress, TaskStates.Ready, TaskStates.Preparation],
            Lanes(factory, 1, 2, 3, 4, 6));
        Assert.Equal(running, Prompt(factory, 3));
        foreach (var number in new[] { 1, 2 })
        {
            Assert.Equal(2, Prompt(factory, number).Split("## Owner decision").Length);
            Assert.Contains("Chosen option: B, Pause it", Prompt(factory, number));
            // A changed answer keeps the earlier comment and adds to it (AGT-5555).
            Assert.Contains("  > First.\n", Prompt(factory, number));
            Assert.Contains("  > Second.\n", Prompt(factory, number));
        }
        Assert.Contains("does not name this card any more", Prompt(factory, 1));
        Assert.DoesNotContain("does not name this card any more", Prompt(factory, 2));
    }

    [Fact]
    public async Task An_own_answer_takes_back_the_cards_of_the_former_option_and_tells_them_the_answer()
    {
        Card(1, TaskStates.Backlog);
        using var factory = Factory();
        var goal = factory.Services.GetRequiredService<GoalService>().Create("Project",
            new CreateGoalRequest { Type = "outcome", Title = "Stage serves", Owner = "product-manager" }).Goal!.Key;
        WriteDocument("""{ "A": ["PRJ-1"] }""", goal: goal);
        factory.Services.GetRequiredService<ProjectDocsService>().InvalidateWikiContent("Project");
        using var http = Client(factory);
        await Confirm(http, Request(factory, "operation-one", ("D-1", "A", null)));
        var request = Request(factory, "operation-two");

        var result = await Confirm(http, request with
        {
            Responses = [new() { DecisionId = "D-1", Kind = "single", Comment = "Build half of it.", OwnAnswer = true }],
        });

        Assert.Equal(["PRJ-1 returned"], Cards(result).Select(card => $"{card.Key} {card.Status}"));
        Assert.Equal([TaskStates.Preparation], Lanes(factory, 1));
        Assert.Contains("- Chosen option: none, the Owner answered in their own words\n- Comment:\n\n  > Build half of it.", Prompt(factory, 1));
        var journal = await http.GetFromJsonAsync<JsonElement>($"/api/projects/Project/goals/{goal}/journal");
        Assert.Contains(journal.GetProperty("entries").EnumerateArray(), entry =>
            entry.GetProperty("text").GetString()!.StartsWith("Which work starts? (D-1): Build half of it.", StringComparison.Ordinal));
        Assert.Equal(1, WorkbenchBriefPolicy.OpenQuestions(Item(factory), ""));
    }

    [Fact]
    public async Task A_repeat_finishes_the_cards_of_an_answer_that_a_server_stop_interrupted()
    {
        Card(1, TaskStates.Backlog);
        Card(2, TaskStates.Backlog);
        WriteDocument("""{ "A": ["PRJ-1", "PRJ-2"] }""");
        using var factory = Factory();
        using var http = Client(factory);
        var request = Request(factory, "operation-one", ("D-1", "A", "Go."));
        // The server stopped after the answer was saved and before any card was handled.
        Assert.True(factory.Services.GetRequiredService<WorkbenchDecisionService>().Confirm("Project", "routing", request).Success);
        Assert.Equal([TaskStates.Backlog, TaskStates.Backlog], Lanes(factory, 1, 2));

        var result = await Confirm(http, request);

        Assert.True(result.GetProperty("idempotent").GetBoolean());
        Assert.Equal(["PRJ-1 started", "PRJ-2 started"], Cards(result).Select(card => $"{card.Key} {card.Status}"));
        Assert.Equal([TaskStates.Ready, TaskStates.Ready], Lanes(factory, 1, 2));
        Assert.Contains("  > Go.", Prompt(factory, 1));
    }

    [Fact]
    public async Task Without_the_right_to_move_cards_the_answer_is_saved_and_no_card_moves()
    {
        Card(1, TaskStates.Backlog);
        WriteDocument("""{ "A": ["PRJ-1"] }""");
        using var factory = Factory();
        var context = new DefaultHttpContext { RequestServices = factory.Services };
        context.Items[AccessSecurityMiddleware.RequestAccessItem] = new RequestAccess(
            new IamSubject(IamPrincipalKind.User, "reader", new HashSet<string>()), [],
            IamPermissions.ProjectDocsWrite, (bound, requested) => bound == requested);

        var result = await factory.Services.GetRequiredService<DecisionCardStartService>().ConfirmAsync("Project", "routing",
            Request(factory, "operation-one", ("D-1", "A", "Go.")), context, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.False(result.CardStarts!.MovesAllowed);
        Assert.Contains("Your answer is saved. No card moved. You do not have the right", result.CardStarts.Message);
        Assert.Equal("refused", Assert.Single(Assert.Single(result.CardStarts.Answers).Cards).Status);
        Assert.Equal([TaskStates.Backlog], Lanes(factory, 1));
        Assert.DoesNotContain("Owner decision", Prompt(factory, 1));
        Assert.Equal("A", Assert.Single(Item(factory).RecordedResponses).SelectedOptionIds.Single());
    }

    [Fact]
    public async Task Each_goal_of_the_document_gets_one_journal_entry_per_answer()
    {
        Card(1, TaskStates.Backlog);
        using var factory = Factory();
        var created = factory.Services.GetRequiredService<GoalService>().Create("Project",
            new CreateGoalRequest { Type = "outcome", Title = "Stage serves", Owner = "product-manager" });
        Assert.True(created.Success, created.Error);
        var goal = created.Goal!.Key;
        WriteDocument("""{ "A": ["PRJ-1"] }""", goal: goal);
        factory.Services.GetRequiredService<ProjectDocsService>().InvalidateWikiContent("Project");
        using var http = Client(factory);
        var request = Request(factory, "operation-one", ("D-1", "A", "Go."), ("D-2", "B", null));

        await Confirm(http, request);
        await Confirm(http, request);

        var journal = await http.GetFromJsonAsync<JsonElement>($"/api/projects/Project/goals/{goal}/journal");
        var entries = journal.GetProperty("entries").EnumerateArray()
            .Where(entry => entry.GetProperty("kind").GetString() == "decision").ToArray();
        Assert.Equal(["Which work starts? (D-1): A, Build it. Started: PRJ-1.", "Which work follows? (D-2): B, Pause it. No card yet."],
            entries.Select(entry => entry.GetProperty("text").GetString()).OrderDescending());
        Assert.All(entries, entry => Assert.Equal("Ada Owner", entry.GetProperty("author").GetString()));
        // The decided record that names the goal is what GoalTriggers turns into goal.event.
        var record = Assert.Single(factory.Services.GetRequiredService<StudioDecisionStore>().ListGoal("Project", goal));
        Assert.Equal(StudioDecisionStatuses.Decided, record.Status);
        Assert.All(entries, entry => Assert.Contains(record.Id, entry.GetProperty("refs").EnumerateArray().Select(item => item.GetString())));
    }

    private static IReadOnlyList<DocumentDecisionEntry> Read(string map)
    {
        using var descriptor = JsonDocument.Parse(Descriptor(map));
        return DocumentDecisionEntries.Read(descriptor.RootElement)!;
    }

    // clock-independent: the descriptor's edit dates are stored text that no code compares with now.
    private static string Descriptor(string map, string? second = null, string? goal = null) => $$"""
        {
          "schemaVersion": 2, "id": "routing", "title": "Routing policy", "summary": "Choose the direction.",
          "entrypoint": "index.html", "pageKind": "workbench", "lifecycleState": "review-requested",
          "phase": "decision-ready", "editedBy": "Ada", "editedAt": "2026-07-26T10:00:00Z",
          "lifecycleHistory": [{ "state": "review-requested", "editedBy": "Ada", "editedAt": "2026-07-26T10:00:00Z" }],
          "goals": [{{(goal is null ? "" : $"\"{goal}\"")}}],
          "openDecisions": [
            { "id": "D-1", "title": "Start", "question": "Which work starts?",
              "options": { "A": "Build it", "B": "Pause it" }, "optionCards": {{map}} },
            { "id": "D-2", "title": "Follow", "question": "Which work follows?",
              "options": { "A": "Build it", "B": "Pause it" }{{(second is null ? "" : $", \"optionCards\": {second}")}} }
          ]
        }
        """;

    private void WriteDocument(string map, string? second = null, string? goal = null)
    {
        var folder = Path.Combine(_root, "docs", "workbenches", "routing");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), "<h1>Routing</h1>");
        File.WriteAllText(Path.Combine(folder, "workbench.json"), Descriptor(map, second, goal));
    }

    private void Card(int number, string lane, string kind = TaskKinds.Task)
    {
        var folder = Path.Combine(Jobs, lane, $"card-{number}");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = $"card-{number}", key = $"PRJ-{number}", title = $"Card {number}", state = lane, kind,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# Card {number}\n\nBuild part {number}.\n");
    }

    private static ConfirmWorkbenchDecisionRequest Request(WebApplicationFactory<Program> factory, string operationId,
        params (string Decision, string Option, string? Comment)[] answers) => new()
    {
        OperationId = operationId, Outcome = "record-only", Actor = "Ada Owner", Confirmed = true,
        ExpectedFingerprint = factory.Services.GetRequiredService<WorkbenchCatalogueService>().Read("Project", "routing")!.Fingerprint,
        Responses = answers.Select(answer => new WorkbenchDecisionResponse
        {
            DecisionId = answer.Decision, Kind = "single", SelectedOptionIds = [answer.Option], Comment = answer.Comment,
        }).ToList(),
    };

    private static async Task<JsonElement> Confirm(HttpClient http, ConfirmWorkbenchDecisionRequest request)
    {
        using var response = await http.PostAsJsonAsync(Document + "/decisions/confirm", request);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.IsSuccessStatusCode, body.ToString());
        return body;
    }

    private static DecisionCardStart[] Cards(JsonElement result) => result.GetProperty("cardStarts")
        .Deserialize<DecisionCardStarts>(JsonSerializerOptions.Web)!.Answers.SelectMany(answer => answer.Cards).ToArray();

    private static WorkbenchListItem Item(WebApplicationFactory<Program> factory) =>
        factory.Services.GetRequiredService<WorkbenchCatalogueService>().List("Project", includeHistory: true)!.Items.Single();

    private TaskInfo Find(WebApplicationFactory<Program> factory, int number) =>
        factory.Services.GetRequiredService<TaskScannerService>().FindJob($"PRJ-{number}", Jobs)!;

    private string[] Lanes(WebApplicationFactory<Program> factory, params int[] numbers) =>
        numbers.Select(number => Find(factory, number).State).ToArray();

    private string Prompt(WebApplicationFactory<Program> factory, int number) =>
        File.ReadAllText(Path.Combine(Find(factory, number).FolderPath, "prompt.md"));

    private int Moves(WebApplicationFactory<Program> factory, int number) =>
        factory.Services.GetRequiredService<TimelineLog>().ReadAll(Find(factory, number).FolderPath)
            .Count(row => row.Kind == TimelineEventKinds.LaneChanged);

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private WebApplicationFactory<Program> Factory()
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = Path.Combine(_root, ".orchestrator"),
                ["WatchPaths:0:Name"] = "Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Jobs,
            }));
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Jobs, "Project", DefaultWorkspace.Id);
        return factory;
    }
}
