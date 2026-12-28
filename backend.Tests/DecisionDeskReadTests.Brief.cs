using Microsoft.AspNetCore.Routing;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// clock-independent: the document date is fixture data; the test compares the order of dates, never one with now.
namespace AgentStudio.Tests;

public sealed partial class DecisionDeskReadTests
{
    private const string BriefRoute = "/api/operator/attention/brief";

    [Fact]
    public async Task Brief_list_joins_cards_and_dossier_questions_in_plain_text_without_notices()
    {
        var sha = string.Concat(Enumerable.Repeat("a1b2c3d4", 5));
        WriteBriefCard("ALPHA-31", TaskStates.HumanReview, At.AddHours(-1),
            $"## Result\n\n**The restore** works (commit `{sha}`). It takes 4 minutes. Third sentence.");
        WriteBriefCard("ALPHA-32", TaskStates.Escalated, At.AddHours(-3), "The host is gone.");
        WriteCard("ALPHA-33", TaskStates.Ready, TaskModes.Coding);
        WriteCard("ALPHA-35", TaskStates.Completed, TaskModes.Coding);
        WriteCard("ALPHA-34", TaskStates.Preparation, TaskModes.Coding, decision: new DecisionContent
        {
            Question = "Which **restore path** should run?",
            Options = [new() { Id = "cold", Label = "**Cold** host", Consequences = $"Uses `{sha}` on the *spare* host." }, new() { Id = "warm", Label = "Warm host" }],
            RecommendedOptionId = "cold", Dependants = ["ALPHA-33", "ALPHA-35"], DueDate = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc),
        });
        using var factory = Build();
        WriteDossier(factory);
        using var http = LocalClient(factory);
        using var response = await http.GetAsync(BriefRoute);
        var answer = await Body(response);
        Assert.True(response.Headers.CacheControl?.NoStore);

        var counts = answer["counts"]!;
        Assert.Equal((2, 1, 1), (Count(counts, "questions"), Count(counts, "accept"), Count(counts, "stuck")));
        Assert.Equal(0, Count(answer, "unread"));
        var items = answer["items"]!.AsArray();
        Assert.Equal(4, items.Count);
        Assert.DoesNotContain(items, item => Value(item!, "occurrenceId") == FixtureNotice.Id);
        Assert.Equal(items.Select(item => item!["waitingSince"]!.GetValue<DateTime>()).Order(),
            items.Select(item => item!["waitingSince"]!.GetValue<DateTime>()));
        Assert.All(items, item => Assert.DoesNotMatch(@"[*#`\[\]]|\b[0-9a-f]{7,40}\b", Value(item!, "shortText")));

        var accept = Item("ALPHA-31");
        Assert.Equal("accept", Value(accept, "group"));
        Assert.Equal("The restore works.", Value(accept, "shortText"));
        Assert.Equal("stuck", Value(Item("ALPHA-32"), "group"));
        // The phone shows the sentences of the attention list.
        var listed = (await Body(await http.GetAsync("/api/operator/attention")))["items"]!.AsArray();
        foreach (var key in new[] { "ALPHA-31", "ALPHA-32" })
            Assert.Equal(Value(Assert.Single(listed, item => (string?)item!["cardKey"] == key)!, "plainReason"), Value(Item(key), "shortText"));

        var decision = Item("ALPHA-34");
        Assert.Equal("Which restore path should run?", Value(decision, "title"));
        Assert.Equal("ALPHA-34", Value(decision, "shortText"));
        Assert.Equal("Cold host", Value(decision, "recommended"));
        Assert.Equal((2, 1), (Count(decision, "choices"), Count(decision, "heldCards")));
        Assert.Equal("2026-12-30T00:00:00Z", Value(decision, "dueAt"));
        Assert.Equal("The question asks for an answer by then.", Value(decision, "dueReason"));
        // Nothing else has a date, however long it waits (AGT-5592).
        Assert.All(items.Where(item => item != decision), item => Assert.Null(item!["dueAt"] ?? item["dueReason"]));

        var dossier = Assert.Single(items, item => Value(item!, "subjectKind") == "dossier")!;
        Assert.Equal("Which restore path?", Value(dossier, "title"));
        Assert.Equal("Compare restore paths.", Value(dossier, "shortText"));
        Assert.Equal("Cold", Value(dossier, "recommended"));

        // Every row selects its own brief detail.
        foreach (var item in items)
        {
            using var read = await http.PostAsJsonAsync(Route, new DecisionDeskQuery(Value(item!, "occurrenceId"),
                Value(item!, "subjectKind"), Value(item!, "subjectKey"), Value(item!, "project"),
                DecisionId: (string?)item!["decisionId"], View: "brief"));
            var detail = await Body(read);
            Assert.Equal(Value(item!, "occurrenceId"), Value(detail, "occurrenceId"));
            if (Value(item!, "subjectKind") == "card") Assert.Equal(Value(item!, "shortText"), Value(detail, "shortText"));
            var answerable = (string?)item!["cardKey"] == "ALPHA-34" || Value(item, "subjectKind") == "dossier";
            Assert.Equal(answerable, detail["acceptsOwnAnswer"]?.GetValue<bool>() == true);
            if ((string?)item["cardKey"] != "ALPHA-34") continue;
            // A finished card is named, but it does not count as waiting.
            Assert.Equal([("ALPHA-33", false), ("ALPHA-35", true)], detail["whatWaits"]!["value"]!.AsArray()
                .Select(wait => (Value(wait!, "title"), wait!["finished"]?.GetValue<bool>() == true)));
            Assert.Equal("Which restore path should run?", Value(detail, "question"));
            Assert.Equal("Cold host", Value(detail["options"]![0]!, "label"));
            Assert.Equal("Uses the commit on the spare host.", Value(detail["options"]![0]!, "consequences"));
        }

        // The candidate observer names what the acceptance still needs; the list and the phone add it.
        factory.Services.GetRequiredService<OperatorDecisionLog>().Append([new OperatorDecisionFact(
            OperatorDecisionTypes.AcceptanceCandidateChanged, "acceptance-rail.candidate-changed|one|waiting", ProjectId(factory), "ALPHA-31", "", At, [])
        {
            AcceptanceCandidate = new("ALPHA-31", "ALPHA-31", Project, TaskStates.HumanReview, "one", "waiting",
                AcceptanceReadinessClasses.OwnerDecision, "", "human-operator", null, null, null, null, null, null, null, null, At, null, null)
            { CompletionReadiness = AcceptanceReadinessClasses.NotIntegrated },
        }]);
        foreach (var (route, field) in new[] { ("/api/operator/attention", "plainReason"), (BriefRoute, "shortText") })
            Assert.Equal("The restore works. The work is not merged yet.", Value(Assert.Single(
                (await Body(await http.GetAsync(route)))["items"]!.AsArray(), item => (string?)item!["cardKey"] == "ALPHA-31")!, field));

        JsonNode Item(string key) => Assert.Single(items, item => (string?)item!["cardKey"] == key)!;
    }

    [Fact]
    public async Task Brief_list_dates_a_question_by_the_goal_milestone_that_waits_for_its_card()
    {
        var blocked = WriteCard("ALPHA-61", TaskStates.Preparation, TaskModes.Coding);
        TaskJsonFile.UpdateFieldOrThrow(blocked, "goal", new { key = "ALPHA-G1", milestone = "M2" });
        DecisionContent Question(string blocks, DateTime? due = null) => new()
        {
            Question = "Which restore path should run?", Dependants = [blocks], DueDate = due,
            Options = [new() { Id = "cold", Label = "Cold host" }, new() { Id = "warm", Label = "Warm host" }],
        };
        WriteCard("ALPHA-62", TaskStates.Preparation, TaskModes.Coding, decision: Question("ALPHA-61"));
        WriteCard("ALPHA-63", TaskStates.Preparation, TaskModes.Coding,
            decision: Question("ALPHA-61", new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc)));
        WriteCard("ALPHA-64", TaskStates.Preparation, TaskModes.Coding, decision: Question("ALPHA-65"));
        TaskJsonFile.UpdateFieldOrThrow(WriteCard("ALPHA-65", TaskStates.Preparation, TaskModes.Coding), "goal", new { key = "ALPHA-G1" });
        var folder = Path.Combine(Repository, GoalService.Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "ALPHA-G1.json"), """
            {"schemaVersion":1,"key":"ALPHA-G1","type":"outcome","title":"Restore","state":"active","owner":"product-manager","milestones":[
              {"id":"M1","title":"Done already","due":"2026-11-20","state":"reached","reachedAt":"2026-11-19T10:00:00Z","criteria":[],"moves":[]},
              {"id":"M2","title":"First restore","due":"2026-12-04","state":"planned","criteria":[],"moves":[]}]}
            """);
        using var factory = Build();
        WriteDossier(factory);
        using var http = LocalClient(factory);

        var items = (await Body(await http.GetAsync(BriefRoute)))["items"]!.AsArray();

        (string?, string?) Due(string key)
        {
            var item = Assert.Single(items, item => (string?)item!["cardKey"] == key)!;
            return ((string?)item["dueAt"], (string?)item["dueReason"]);
        }
        Assert.Equal(("2026-12-04T00:00:00Z", "The milestone \"First restore\" needs the answer."), Due("ALPHA-62"));
        // The earlier date counts.
        Assert.Equal(("2026-11-29T00:00:00Z", "The question asks for an answer by then."), Due("ALPHA-63"));
        // A card that names the goal without a milestone gives no date.
        Assert.Equal((null, null), Due("ALPHA-64"));
    }

    [Fact]
    public async Task An_own_answer_on_a_card_is_read_back_from_the_settled_question()
    {
        var question = new DecisionContent
        {
            Question = "Which restore path should run?",
            Options = [new() { Id = "cold", Label = "Cold host" }, new() { Id = "warm", Label = "Warm host" }],
        };
        var folder = WriteCard("ALPHA-71", TaskStates.Preparation, TaskModes.Coding, decision: question);
        string occurrence;
        using (var factory = Build())
        using (var http = LocalClient(factory))
        {
            occurrence = await Occurrence(http, "ALPHA-71");
            var open = await Body(await Read(http, occurrence, "ALPHA-71"));
            Assert.True(open["acceptsOwnAnswer"]!.GetValue<bool>());
        }

        Directory.Delete(folder, recursive: true);
        WriteCard("ALPHA-71", TaskStates.Completed, TaskModes.Coding,
            decision: DecisionCardPolicy.Decide(question, null, "Restore on both hosts.", "operator", At));
        using var settled = Build();
        using var client = LocalClient(settled);
        var detail = await Body(await Read(client, occurrence, "ALPHA-71"));
        var choice = detail["recordedChoice"]!["value"]!;
        Assert.True(choice["ownAnswer"]!.GetValue<bool>());
        Assert.Empty(choice["optionIds"]!.AsArray());
        Assert.Equal("Restore on both hosts.", Value(choice["reason"]!, "value"));
        Assert.Null(detail["acceptsOwnAnswer"]);
    }

    [Fact]
    public async Task Brief_list_stays_below_60_KB_with_120_waiting_cards()
    {
        var summary = string.Join(' ', Enumerable.Repeat("Der \"größte\" Teil der Arbeit läuft", 12)) + ".";
        for (var index = 0; index < 120; index++)
            WriteBriefCard($"ALPHA-{100 + index}", TaskStates.HumanReview, At.AddMinutes(-index), summary);
        using var factory = Build();
        using var http = LocalClient(factory);
        using var response = await http.GetAsync(BriefRoute);
        // No Wiki snapshot is published here: the cards still arrive, and the answer names the gap.
        var content = await response.Content.ReadAsStringAsync();
        var bytes = Encoding.UTF8.GetByteCount(content);
        Assert.True(bytes < 60_000, $"The answer has {bytes} bytes.");
        var answer = JsonNode.Parse(content)!;
        Assert.Equal(120, answer["items"]!.AsArray().Count);
        Assert.Equal(1, Count(answer, "unread"));
    }

    [Fact]
    public void Brief_list_stays_below_60_KB_with_long_questions_of_members()
    {
        var text = string.Join(' ', Enumerable.Repeat("Der \"größte\" Teil der Arbeit läuft", 12));
        DecisionBriefItem Waiting(int index, string kind) => new($"{kind}|{index}", kind, $"pit_{Guid.NewGuid():N}", DecisionBriefGroups.Questions, text, text, At)
        {
            Project = "PROJ-001", ProjectName = "Agent Studio", Choices = 4, Recommended = text,
            Options = kind == DecisionBriefList.MemberRequest ? [text, text, text, text] : null,
            Member = kind == DecisionBriefList.MemberRequest ? new("default", $"prs_{Guid.NewGuid():N}", "release-manager", "Casey", "Release manager") : null,
        };

        var few = JsonNode.Parse(DecisionBriefList.Write([Waiting(0, DecisionBriefList.MemberRequest)]))!["items"]![0]!;
        Assert.Equal(4, few["options"]!.AsArray().Count);
        var many = DecisionBriefList.Write([.. Enumerable.Range(0, 70).Select(index => Waiting(index, "card")),
            .. Enumerable.Range(0, 30).Select(index => Waiting(index, DecisionBriefList.MemberRequest))]);
        Assert.True(many.Length < 60_000, $"The answer has {many.Length} bytes.");
        Assert.Equal(100, JsonNode.Parse(many)!["items"]!.AsArray().Count);
    }

    [Fact]
    public async Task Brief_detail_of_a_large_delivery_stays_below_60_KB_without_file_lists()
    {
        var large = Commits("large", LargeFileCount);
        var card = WriteDelivery("ALPHA-41", large);
        for (var index = 0; index < 120; index++) WriteResult(card, $"capture-{index:000}.txt", "evidence");
        WriteResult(card, "zz-screen.png", "picture");
        WriteResult(card, "zz-report.html", "<html></html>");
        var log = new TimelineLog(NullLogger<TimelineLog>.Instance);
        for (var index = 0; index < 80; index++)
            log.Append(card, new TimelineEvent { Ts = At.AddMinutes(index), Kind = "note", Summary = $"event {index}" });

        using var factory = Build();
        using var http = LocalClient(factory);
        var occurrence = await Occurrence(http, "ALPHA-41");
        using var response = await http.PostAsJsonAsync(Route,
            new DecisionDeskQuery(occurrence, "card", "ALPHA-41", Project, View: "brief"));
        var bytes = Encoding.UTF8.GetByteCount(await response.Content.ReadAsStringAsync());
        Assert.True(bytes < 60_000, $"The answer has {bytes} bytes.");
        var detail = await Body(response);
        Assert.Equal("ALPHA-41", Value(detail, "shortText"));

        var delivery = detail["delivery"]!;
        var commits = delivery["commits"]!["value"]!.AsArray();
        Assert.Equal(20, commits.Count);
        Assert.All(commits, commit => Assert.Empty(commit!["commit"]!["files"]!.AsArray()));
        Assert.Equal(167, Count(commits[0]!, "fileCount"));
        Assert.Equal(CommitCount, Count(delivery["totals"]!, "commits"));
        var results = delivery["results"]!["value"]!.AsArray().Select(file => Value(file!, "path")).ToArray();
        Assert.Equal(20, results.Length);
        Assert.Equal(["zz-report.html", "zz-screen.png"], results[..2]);
        Assert.Equal(122, Count(delivery["totals"]!, "results"));
        Assert.Equal(20, delivery["timeline"]!["value"]!.AsArray().Count);
        Assert.Equal(20, detail["evidence"]!.AsArray().Count);
        Assert.True(Count(detail["totals"]!, "evidence") > 120);

        // The brief view shows the same evidence, so its revision fences an answer like the full view.
        using var full = await Read(http, occurrence, "ALPHA-41", Value(detail, "revision"));
        var complete = await Body(full);
        Assert.Equal(50, complete["evidence"]!.AsArray().Count);
        Assert.Null(complete["shortText"]);
        using var unknown = await http.PostAsJsonAsync(Route,
            new DecisionDeskQuery(occurrence, "card", "ALPHA-41", Project, View: "tiny"));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task Brief_routes_refuse_a_person_without_the_permission()
    {
        WriteBriefCard("ALPHA-51", TaskStates.HumanReview, At, "The restore works.");
        using var factory = Build(networked: true);
        WriteDossier(factory);
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("owner.account", "owner password phrase!", null));
        factory.Services.GetRequiredService<StudioDecisionStore>().Create("team-hire-approval:one", null,
            "Approve hiring Mira above the team budget", [new("approve", "Approve hire")], new(),
            StudioDecisionWriter.Step("team-hire-approval", At, null, "The team needs a writer.", "team-member:top", "team-member",
                StudioDecisionStatuses.Open) with
                { TeamHireApproval = new(DefaultWorkspace.Id, null, "list", "candidate", "Mira", 12, 40, 45, [], "top") });
        var invite = security.InviteUser(new InviteUserRequest("scoped.viewer", "Scoped Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject("beta"))]), owner.User.Id);
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, "viewer password phrase!"));

        using var ownerClient = SessionClient(factory, owner.SessionToken, owner.CsrfToken);
        var visible = (await Body(await ownerClient.GetAsync(BriefRoute)))["items"]!.AsArray();
        Assert.Equal(["card", "dossier", "record"], visible.Select(item => Value(item!, "subjectKind")).Order());
        var query = new DecisionDeskQuery(Value(visible.Single(item => Value(item!, "subjectKind") == "card")!, "occurrenceId"),
            "card", "ALPHA-51", Project, View: "brief");
        using (var allowed = await ownerClient.PostAsJsonAsync(Route, query)) Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        // A person without this project sees and probes nothing of it.
        using var viewerClient = SessionClient(factory, viewer.SessionToken, viewer.CsrfToken);
        Assert.Empty((await Body(await viewerClient.GetAsync(BriefRoute)))["items"]!.AsArray());
        using var hidden = await viewerClient.PostAsJsonAsync(Route, query);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        Assert.Empty(await hidden.Content.ReadAsStringAsync());

        using var stranger = LocalClient(factory);
        using var list = await stranger.GetAsync(BriefRoute);
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        using var detail = await stranger.PostAsJsonAsync(Route, query);
        Assert.Equal(HttpStatusCode.Unauthorized, detail.StatusCode);
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToArray();
        foreach (var (method, path) in new[] { ("GET", BriefRoute), ("POST", Route) })
        {
            var endpoint = Assert.Single(endpoints, candidate => "/" + candidate.RoutePattern.RawText?.TrimStart('/') == path
                && candidate.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains(method) == true);
            Assert.Equal(IamPermissions.ProjectRead, RoutePermissionCatalog.Resolve(endpoint, method)?.Permission);
        }
    }

    private static string ProjectId(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(Project)!.Id;

    private void WriteBriefCard(string key, string state, DateTime entered, string summary)
    {
        var card = WriteCard(key, state, TaskModes.Coding);
        TaskJsonFile.UpdateFieldOrThrow(card, "summary", summary);
        TaskJsonFile.UpdateFieldOrThrow(card, "enteredLaneAt", entered);
    }

    [Fact]
    public async Task Brief_list_leaves_out_a_dossier_question_whose_answer_is_recorded()
    {
        using var factory = Build();
        WriteDossier(factory);
        using var http = LocalClient(factory);
        Assert.Contains((await Body(await http.GetAsync(BriefRoute)))["items"]!.AsArray(),
            item => Value(item!, "subjectKind") == "dossier");

        var document = factory.Services.GetRequiredService<ProjectDocsService>().ReadDecisionWorkbench(
            factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName(Project)!, "restore-plan")!;
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        using var saved = await http.PostAsJsonAsync($"/api/projects/{Project}/workbenches/restore-plan/decisions/confirm",
            new ConfirmWorkbenchDecisionRequest
            {
                OperationId = "answer-restore", Outcome = "record-only", Actor = "Owner", Confirmed = true,
                ExpectedFingerprint = document.Fingerprint,
                Responses = [new() { DecisionId = "restore", Kind = "single", SelectedOptionIds = ["warm"], Comment = "Faster." }],
            });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        Assert.NotNull(factory.Services.GetRequiredService<ProjectDocsService>().ListWikiWorkbenchPreviews(Project, "restore-plan"));

        Assert.DoesNotContain((await Body(await http.GetAsync(BriefRoute)))["items"]!.AsArray(),
            item => Value(item!, "subjectKind") == "dossier");
    }

    [Fact]
    public async Task Brief_list_shows_the_step_of_an_answer_for_seven_days()
    {
        WriteCard("ALPHA-61", TaskStates.Completed, TaskModes.Coding);
        using var factory = Build();
        WriteDossier(factory);
        using var http = LocalClient(factory);
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        Assert.Empty((await Body(await http.GetAsync(BriefRoute)))["answers"]!.AsArray());

        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        string Utc(double days) => now.AddDays(days).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        object Entry(string id, string title, string card) => new
        {
            id, title, question = title, options = new { A = "**Cold** host", B = "Warm host" }, optionCards = new { A = new[] { card } },
        };
        File.WriteAllText(Path.Combine(Repository, "docs", "restore-plan", "workbench.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1, id = "restore-plan", title = "Restore plan", summary = "Compare restore paths.", status = "decision-pending",
            entrypoint = "index.html", updatedAt = Utc(-1),
            openDecisions = new[] { Entry("D-1", "Which host?", "ALPHA-61"), Entry("D-2", "Which disk?", "ALPHA-62"), Entry("D-3", "Which night?", "ALPHA-61") },
            decision = new
            {
                outcome = "record-only", action = "recorded", state = "succeeded", operationId = "operation-zero", sourceFingerprint = new string('a', 64),
                preparedAt = Utc(-1), preparedBy = "Ada", confirmedAt = Utc(-1), confirmedBy = "Ada", decidedAt = Utc(-1), spawnedTaskKeys = Array.Empty<string>(),
                responses = new[]
                {
                    new { decisionId = "D-1", kind = "single", selectedOptionIds = new[] { "A" }, answeredAt = Utc(-6.9) },
                    new { decisionId = "D-2", kind = "single", selectedOptionIds = new[] { "B" }, answeredAt = Utc(-1) },
                    new { decisionId = "D-3", kind = "single", selectedOptionIds = new[] { "A" }, answeredAt = Utc(-7.1) },
                    // A question that stands only in the page.
                    new { decisionId = "restore", kind = "single", selectedOptionIds = new[] { "warm" }, answeredAt = Utc(-2) },
                },
            },
        }));
        factory.Services.GetRequiredService<ProjectDocsService>().InvalidateWikiContent(Project);
        Assert.NotNull(factory.Services.GetRequiredService<ProjectDocsService>().ListWikiWorkbenchPreviews(Project, "restore-plan"));

        var answer = await Body(await http.GetAsync(BriefRoute));

        // Newest first; the third answer is older than seven days. No answer counts as a question.
        Assert.Equal(["Which disk?: Warm host (decided)", "Which restore path?: Warm (decided)", "Which host?: Cold host (checked)"],
            answer["answers"]!.AsArray().Select(item => $"{Value(item!, "title")}: {Value(item!, "answer")} ({Value(item!, "step")})"));
        Assert.Equal(0, Count(answer["counts"]!, "questions"));
        Assert.All(answer["answers"]!.AsArray(), item => Assert.Equal((Project, ProjectId(factory)), (Value(item!, "projectName"), Value(item!, "project"))));
    }

    [Fact]
    public async Task Brief_list_still_shows_what_waits_when_the_card_of_an_answer_cannot_be_read()
    {
        WriteCard("ALPHA-71", TaskStates.Escalated, TaskModes.Coding);
        WriteCard("ALPHA-72", TaskStates.Archive, TaskModes.Coding);
        using var factory = Build();
        WriteDossier(factory);
        var at = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime.AddDays(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        File.WriteAllText(Path.Combine(Repository, "docs", "restore-plan", "workbench.json"), $$"""
            {
              "schemaVersion": 1, "id": "restore-plan", "title": "Restore plan", "summary": "Compare restore paths.", "status": "decision-pending",
              "entrypoint": "index.html", "updatedAt": "{{at}}",
              "openDecisions": [{ "id": "D-1", "title": "Which host?", "options": { "A": "Cold host" }, "optionCards": { "A": ["ALPHA-72"] } }],
              "decision": { "outcome": "record-only", "action": "recorded", "state": "succeeded", "operationId": "operation-zero",
                "sourceFingerprint": "{{new string('a', 64)}}", "preparedAt": "{{at}}", "preparedBy": "Ada", "confirmedAt": "{{at}}",
                "confirmedBy": "Ada", "decidedAt": "{{at}}", "spawnedTaskKeys": [],
                "responses": [{ "decisionId": "D-1", "kind": "single", "selectedOptionIds": ["A"] }] }
            }
            """);
        factory.Services.GetRequiredService<ProjectDocsService>().InvalidateWikiContent(Project);
        Assert.NotNull(factory.Services.GetRequiredService<ProjectDocsService>().ListWikiWorkbenchPreviews(Project, "restore-plan"));
        using var http = LocalClient(factory);
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        Assert.Single((await Body(await http.GetAsync(BriefRoute)))["answers"]!.AsArray());

        // A link to itself exists but fails to open, also for a test that runs as root.
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob("ALPHA-72")!;
        var timeline = TaskPaths.TimelineLog(card.FolderPath);
        Directory.CreateDirectory(Path.GetDirectoryName(timeline)!);
        File.Delete(timeline);
        File.CreateSymbolicLink(timeline, timeline);
        var answer = await Body(await http.GetAsync(BriefRoute));

        Assert.Empty(answer["answers"]!.AsArray());
        Assert.Contains(answer["items"]!.AsArray(), item => Value(item!, "cardKey") == "ALPHA-71");
    }

    [Fact]
    public void Brief_list_drops_old_answers_before_it_exceeds_its_size()
    {
        var answers = Enumerable.Range(0, 1000).Select(index => new DecisionBriefAnswered($"alpha|plan|{index}", "alpha", "Alpha",
            new string('q', 100), new string('a', 100), At.AddMinutes(-index), "decided")).ToArray();

        var written = DecisionBriefList.Write([], 0, answers);

        Assert.True(written.Length <= DecisionBriefList.MaxBytes);
        var kept = JsonNode.Parse(written)!["answers"]!.AsArray();
        Assert.NotEmpty(kept);
        Assert.Equal("alpha|plan|0", Value(kept[0]!, "id"));
    }

    private void WriteDossier(WebApplicationFactory<Program> factory)
    {
        var dossier = Path.Combine(Repository, "docs", "restore-plan");
        Directory.CreateDirectory(dossier);
        File.WriteAllText(Path.Combine(dossier, "workbench.json"),
            """{"schemaVersion":1,"id":"restore-plan","title":"Restore plan","summary":"Compare restore paths.","status":"decision-pending","entrypoint":"index.html","updatedAt":"2026-11-28T08:00:00Z"}""");
        File.WriteAllText(Path.Combine(dossier, "index.html"), """
            <html><body><section data-decision-id="restore" data-decision-kind="single" data-recommended-option-id="cold">
              <h2>Which restore path?</h2>
              <div data-option-id="cold">Cold</div><div data-option-id="warm">Warm</div>
            </section></body></html>
            """);
        // The Wiki warmup publishes the snapshot that a GET reads.
        Assert.NotNull(factory.Services.GetRequiredService<ProjectDocsService>().ListWikiWorkbenchPreviews(Project, "restore-plan"));
    }
}
