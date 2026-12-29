using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Goals;
using AgentStudio.Registry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// clock-independent: every date is stored fixture data; the service compares none of them with now.
namespace AgentStudio.Tests;

/// <summary>
/// How far the cards of a confirmed answer are (AGT-5557): through the real descriptor, card folders,
/// deploy records and goal files of a test host, as the document detail reads them.
/// </summary>
public sealed class DecisionProgressTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
    private static readonly EnvironmentDeclaration Production = new("production", "Production", "production", "prod-host",
        "http://production.example", "container", "8082", null, "none", [], 8080);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "decision-progress-" + Guid.NewGuid().ToString("N"));
    private string Jobs => Path.Combine(_root, ".orchestrator", "jobs");

    public DecisionProgressTests()
    {
        foreach (var lane in TaskStates.All) Directory.CreateDirectory(Path.Combine(Jobs, lane));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best-effort */ }
    }

    [Fact]
    public void The_step_is_decided_until_a_card_of_the_chosen_option_starts()
    {
        Card(1, TaskStates.Ready);
        Card(2, TaskStates.Backlog);
        Card(3, TaskStates.Progress);
        WriteDocument("""{ "A": ["PRJ-1", "PRJ-2", "PRJ-99"], "B": ["PRJ-3"] }""", "A");
        using var factory = Factory();

        var progress = Progress(factory)!;

        // The card of the option that was not chosen runs, and counts for nothing.
        Assert.Equal(DecisionProgressSteps.Decided, progress.Step);
        Assert.Equal([("PRJ-1", "Card 1", TaskStates.Ready), ("PRJ-2", "Card 2", TaskStates.Backlog), ("PRJ-99", null, null)],
            progress.Cards.Select(card => (card.Key, card.Title, card.Lane)));
        Assert.Null(progress.PlannedBy);
    }

    [Theory]
    [InlineData(TaskStates.Progress)]
    [InlineData(TaskStates.AutoReview)]
    [InlineData(TaskStates.HumanReview)]
    [InlineData(TaskStates.Completed)]
    public void One_started_card_puts_the_answer_in_work(string lane)
    {
        Card(1, TaskStates.Backlog);
        // The host requeues a card that waits in Progress without a run at start, so this one gets there later.
        Card(2, lane == TaskStates.Progress ? TaskStates.Ready : lane);
        WriteDocument("""{ "A": ["PRJ-1", "PRJ-2"] }""", "A");
        using var factory = Factory();
        if (lane == TaskStates.Progress) Move(factory, 2, lane);

        Assert.Equal(DecisionProgressSteps.InWork, Progress(factory)!.Step);
    }

    [Fact]
    public void A_project_without_environments_ends_at_checked()
    {
        Card(1, TaskStates.Completed);
        Card(2, TaskStates.Completed);
        WriteDocument("""{ "A": ["PRJ-1", "PRJ-2"] }""", "A");
        using var factory = Factory();

        var progress = Progress(factory)!;

        Assert.Equal(DecisionProgressSteps.Checked, progress.Step);
        Assert.All(progress.Cards, card => Assert.Null(card.Live));
    }

    [Fact]
    public void Archiving_a_completed_card_keeps_checked_and_an_abandoned_card_never_counts_as_checked()
    {
        Card(1, TaskStates.Archive, archivedFrom: TaskStates.Completed);
        Card(2, TaskStates.Archive, archivedFrom: TaskStates.Backlog);
        WriteDocument("""{ "A": ["PRJ-1"], "B": ["PRJ-2"] }""", "A", second: "B");
        using var factory = Factory();

        Assert.Equal(DecisionProgressSteps.Checked, Progress(factory)!.Step);
        Assert.Equal(DecisionProgressSteps.Decided, Progress(factory, "D-2")!.Step);
    }

    [Fact]
    public void The_step_is_live_when_production_runs_every_card_and_a_rollback_takes_it_back()
    {
        Card(1, TaskStates.Completed);
        Card(2, TaskStates.Completed);
        WriteDocument("""{ "A": ["PRJ-1", "PRJ-2"] }""", "A");
        DeclareProduction();
        using var factory = Factory();
        Assert.Equal((DecisionProgressSteps.Checked, false), (Progress(factory)!.Step, Progress(factory)!.Cards[0].Live));
        Release(factory, "1.0", "PRJ-1");
        Release(factory, "1.1", "PRJ-1", "PRJ-2");

        Deploy(factory, Run("1.0", 0));
        Assert.Equal([true, false], Progress(factory)!.Cards.Select(card => card.Live));
        Assert.Equal(DecisionProgressSteps.Checked, Progress(factory)!.Step);

        Deploy(factory, Run("1.0", 0), Run("1.1", 1));
        Assert.Equal(DecisionProgressSteps.Live, Progress(factory)!.Step);

        // The phone list starts no Git: it says "checked" until the background refresh has published the facts.
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Project")!;
        Assert.True(factory.Services.GetRequiredService<ProjectDocsService>().PreloadWikiContent("Project"));
        string Phone() => Assert.Single(factory.Services.GetRequiredService<DecisionProgressService>().Recent(project, At.AddDays(-7))).Step;
        Assert.Equal(DecisionProgressSteps.Checked, Phone());
        factory.Services.GetRequiredService<ProductStateService>().Refresh("Project");
        Assert.Equal(DecisionProgressSteps.Live, Phone());

        Deploy(factory, Run("1.0", 0), Run("1.1", 1), Run("1.0", 2, DeploymentTriggers.Rollback));
        Assert.Equal(DecisionProgressSteps.Checked, Progress(factory)!.Step);
        Assert.Equal([true, false], Progress(factory)!.Cards.Select(card => card.Live));
    }

    [Fact]
    public void Unreadable_delivery_records_leave_the_answer_readable()
    {
        Card(1, TaskStates.Completed);
        WriteDocument("""{ "A": ["PRJ-1"] }""", "A");
        DeclareProduction();
        using var factory = Factory();
        Release(factory, "1.0", "PRJ-1");
        Deploy(factory, Run("1.0", 0));
        Assert.Equal(DecisionProgressSteps.Live, Progress(factory)!.Step);

        foreach (var file in Directory.EnumerateFiles(_root, "*.json*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("run-1-0-0", StringComparison.Ordinal)).ToArray())
            File.WriteAllText(file, "{ broken");

        Assert.Equal((DecisionProgressSteps.Checked, null), (Progress(factory)!.Step, Progress(factory)!.Cards[0].Live));
    }

    [Fact]
    public void Held_by_names_the_first_card_that_needs_a_person_and_is_null_without_one()
    {
        Card(1, TaskStates.Ready);
        Card(2, TaskStates.HumanReview);
        Card(3, TaskStates.Backlog);
        WriteDocument("""{ "A": ["PRJ-1", "PRJ-3"], "B": ["PRJ-1", "PRJ-3", "PRJ-2"] }""", "A", second: "B");
        using var factory = Factory();

        Assert.Contains("\"heldBy\":null", JsonSerializer.Serialize(Progress(factory), JsonSerializerOptions.Web));
        Assert.Equal(new DecisionProgressHold("PRJ-2", "Card 2", DecisionHoldReasons.WaitsForPerson,
            "The card waits until a person accepts the work."), Progress(factory, "D-2")!.HeldBy);

        Move(factory, 3, TaskStates.Escalated);

        foreach (var decision in new[] { "D-1", "D-2" })
        {
            var held = Progress(factory, decision)!.HeldBy!;
            Assert.Equal(("PRJ-3", "Card 3", DecisionHoldReasons.Escalated), (held.Key, held.Title, held.Reason));
            Assert.EndsWith(".", held.Sentence);
        }
    }

    [Fact]
    public void A_refused_brief_holds_a_waiting_card_until_the_card_runs()
    {
        var refused = new BriefCheckRecord
        {
            Status = BriefCheckStatuses.Findings, Hash = "one",
            Findings = [new("goal", "Make it better", "Name the page that changes. Then add a test.")],
        };
        Card(1, TaskStates.Preparation, briefCheck: refused);
        WriteDocument("""{ "A": ["PRJ-1"] }""", "A");
        using var factory = Factory();

        Assert.Equal(new DecisionProgressHold("PRJ-1", "Card 1", DecisionHoldReasons.BriefRefused,
            "The brief check refused the brief: Name the page that changes."), Progress(factory)!.HeldBy);
        Assert.Equal(DecisionProgressSteps.Decided, Progress(factory)!.Step);

        // A person let the card run anyway; the old finding holds nothing.
        Assert.Null(DecisionProgressPolicy.Hold(new TaskInfo { Key = "PRJ-1", State = TaskStates.Progress, BriefCheck = refused }));
        Assert.Null(DecisionProgressPolicy.Hold(new TaskInfo
            { Key = "PRJ-1", State = TaskStates.Ready, BriefCheck = refused with { Status = BriefCheckStatuses.Released } }));
    }

    [Fact]
    public void The_sentence_of_a_hold_comes_from_the_card()
    {
        static string Sentence(TaskInfo card) => DecisionProgressPolicy.Hold(card with { Key = "PRJ-1" })!.Sentence;
        var parked = new ParkedBlockerStatus("host", "manual", "", At, 0, "The backup disk of Stage is full. Free some space.", "blocked", null, "");

        Assert.Equal("The backup disk of Stage is full.", Sentence(new TaskInfo { State = TaskStates.Escalated, ParkedBlocker = parked }));
        Assert.Equal("The card is escalated and needs a person.", Sentence(new TaskInfo { State = TaskStates.Escalated }));
        Assert.Equal("Waits for the new disk.", Sentence(new TaskInfo
            { State = TaskStates.Ready, OperatorPark = new OperatorPark { Reason = "Waits for the new disk" } }));
        Assert.Equal("The run asked a question and waits for the answer.",
            Sentence(new TaskInfo { State = TaskStates.Progress, SteerPendingSince = At }));
        Assert.Equal("The card asks a question that nobody has answered.",
            Sentence(new TaskInfo { State = TaskStates.Preparation, Decision = new DecisionContent { Question = "Which port?" } }));
        Assert.Null(DecisionProgressPolicy.Hold(new TaskInfo { Key = "PRJ-1", State = TaskStates.Completed, ParkedBlocker = parked }));
    }

    [Fact]
    public void An_answer_without_cards_names_the_responsible_member_of_the_goal()
    {
        using var factory = Factory();
        var created = factory.Services.GetRequiredService<GoalService>().Create("Project",
            new CreateGoalRequest { Type = "outcome", Title = "Stage serves", Owner = "product-manager" });
        Assert.True(created.Success, created.Error);
        WriteDocument("""{ "A": [], "B": ["PRJ-1"] }""", "A", goal: created.Goal!.Key);

        var progress = Progress(factory)!;

        Assert.Equal(DecisionProgressSteps.Decided, progress.Step);
        Assert.Empty(progress.Cards);
        var responsible = factory.Services.GetRequiredService<GoalService>().Get("Project", created.Goal.Key)!.Responsible!;
        Assert.Equal(responsible.Filled ? responsible.Name : null, progress.PlannedBy);
    }

    [Fact]
    public void An_answer_that_stands_only_in_the_page_names_the_responsible_member_of_the_goal()
    {
        GoalServiceTests.WriteMembers(Path.Combine(_root, ".orchestrator", ".metadata", "team-members"), DefaultWorkspace.Id,
            GoalServiceTests.Activation("product-manager") with
            {
                InstanceId = "product-instance", Name = "Pat", DisplayName = "Pat", Handle = "@pat",
                Place = new TeamMembers.TeamMemberPlace(TeamMembers.TeamMemberPlaces.Workspace, DefaultWorkspace.Id),
            });
        using var factory = Factory();
        var created = factory.Services.GetRequiredService<GoalService>().Create("Project",
            new CreateGoalRequest { Type = "outcome", Title = "Stage serves", Owner = "product-manager" });
        Assert.Equal("Pat", created.Goal?.Responsible?.Name);
        WriteDocument("""{ "A": ["PRJ-1"] }""", "A", goal: created.Goal!.Key);
        var item = Item(factory);
        var inPage = new WorkbenchDecisionResponse { DecisionId = "page-question", Kind = "single", SelectedOptionIds = ["yes"] };
        WorkbenchListItem Describe(WorkbenchListItem document) =>
            factory.Services.GetRequiredService<DecisionProgressService>().Describe("Project", document);

        Assert.Equal("Pat", Describe(item with { DecisionEntries = null, RecordedResponses = [inPage] }).PlannedBy);
        var beside = Describe(item with { RecordedResponses = [.. item.RecordedResponses, inPage] });
        Assert.Equal("Pat", beside.PlannedBy);
        Assert.Contains("\"plannedBy\":\"Pat\"", JsonSerializer.Serialize(beside, JsonSerializerOptions.Web));
        Assert.Null(beside.DecisionEntries!.Single(entry => entry.Id == "D-1").Progress!.PlannedBy);

        // Nothing to name: the only answer has an entry, or no goal of the document has a responsible member.
        Assert.DoesNotContain("plannedBy", JsonSerializer.Serialize(Describe(item), JsonSerializerOptions.Web));
        var unfilled = factory.Services.GetRequiredService<GoalService>().Create("Project",
            new CreateGoalRequest { Type = "outcome", Title = "Costs fall", Owner = "cost-controller" }).Goal!;
        Assert.False(unfilled.Responsible!.Filled);
        foreach (var linked in new string[][] { [], ["PRJ-G99"], [unfilled.Key] })
            Assert.Null(Describe(item with { Goals = linked, RecordedResponses = [inPage] }).PlannedBy);
    }

    [Fact]
    public void Only_a_confirmed_decision_has_progress()
    {
        Card(1, TaskStates.Ready);
        WriteDocument("""{ "A": ["PRJ-1"] }""", answer: null, second: "A");
        using var factory = Factory();

        Assert.Null(Progress(factory));
        Assert.NotNull(Progress(factory, "D-2"));
        Assert.DoesNotContain("progress", JsonSerializer.Serialize(Entry(factory, "D-1"), JsonSerializerOptions.Web));
    }

    [Fact]
    public void An_unchanged_answer_keeps_its_time_and_a_new_choice_gets_a_new_one()
    {
        WriteDocument("""{ "A": ["PRJ-1"] }""", "A", confirmedAt: "2026-07-01T10:00:00Z");
        using var factory = Factory();
        // The receipt from before AGT-5557 has one time for the whole answer set.
        Assert.Equal("2026-07-01T10:00:00Z", Item(factory).RecordedResponses.Single().AnsweredAt);

        void Save(string operation, params WorkbenchDecisionResponse[] responses) => Confirm(factory, operation, responses);
        WorkbenchDecisionResponse Response(string id, string option, string? comment = null) => new()
        { DecisionId = id, Kind = "single", SelectedOptionIds = [option], Comment = comment, AnsweredAt = "1999-01-01T00:00:00Z" };

        Save("operation-one", Response("D-1", "A", "One more word."), Response("D-2", "B"));
        var first = Item(factory).RecordedResponses;
        Assert.Equal("2026-07-01T10:00:00Z", first[0].AnsweredAt);
        Assert.StartsWith("20", first[1].AnsweredAt);
        Assert.NotEqual(first[0].AnsweredAt, first[1].AnsweredAt);

        Save("operation-two", Response("D-1", "B", "One more word."), Response("D-2", "B"));
        var second = Item(factory).RecordedResponses;
        Assert.NotEqual("2026-07-01T10:00:00Z", second[0].AnsweredAt);
        Assert.Equal(first[1].AnsweredAt, second[1].AnsweredAt);
    }

    [Fact]
    public void An_answer_in_own_words_replaces_the_option_and_names_no_card()
    {
        Card(1, TaskStates.Completed);
        WriteDocument("""{ "A": ["PRJ-1"] }""", "A");
        using var factory = Factory();
        var document = Item(factory);
        var own = new WorkbenchDecisionResponse
        {
            DecisionId = "D-1", Kind = "single", OwnAnswer = true, Comment = "Only after the backups work.", AnsweredAt = "2026-12-20T10:00:00Z",
        };

        var answer = Assert.Single(DecisionProgressService.Answers(document with { RecordedResponses = [own] }),
            candidate => candidate.Entry?.Id == "D-1");

        Assert.Empty(answer.OptionIds);
        Assert.Equal(("Only after the backups work.", At), (answer.OwnText, answer.AnsweredAtUtc));
    }

    [Fact]
    public void A_saved_own_answer_gets_its_own_time_and_an_unchanged_repeat_keeps_it()
    {
        Card(1, TaskStates.Completed);
        WriteDocument("""{ "A": ["PRJ-1"] }""", "A", confirmedAt: "2026-07-01T10:00:00Z");
        using var factory = Factory();
        Assert.Equal(DecisionProgressSteps.Checked, Progress(factory)!.Step);
        var own = new WorkbenchDecisionResponse { DecisionId = "D-1", Kind = "single", OwnAnswer = true, Comment = "Only after the backups work." };

        Confirm(factory, "operation-one", own);
        var first = Item(factory).RecordedResponses.Single().AnsweredAt;
        Assert.NotNull(first);
        Assert.NotEqual("2026-07-01T10:00:00Z", first);
        var progress = Progress(factory)!;
        Assert.Equal(DecisionProgressSteps.Decided, progress.Step);
        Assert.Empty(progress.Cards);

        // A client that does not know the mark sends the text back as a plain comment.
        Confirm(factory, "operation-two", own with { OwnAnswer = false });
        var repeated = Item(factory).RecordedResponses.Single();
        Assert.True(repeated.OwnAnswer);
        Assert.Equal(first, repeated.AnsweredAt);
    }

    private static void Confirm(WebApplicationFactory<Program> factory, string operation, params WorkbenchDecisionResponse[] responses)
    {
        var saved = factory.Services.GetRequiredService<WorkbenchDecisionService>().Confirm("Project", "routing", new ConfirmWorkbenchDecisionRequest
        {
            OperationId = operation, Outcome = "record-only", Actor = "Ada Owner", Confirmed = true, Responses = [.. responses],
            ExpectedFingerprint = factory.Services.GetRequiredService<WorkbenchCatalogueService>().Read("Project", "routing")!.Fingerprint,
        });
        Assert.True(saved.Success, saved.Error);
    }

    private DecisionProgress? Progress(WebApplicationFactory<Program> factory, string decision = "D-1") => Entry(factory, decision).Progress;

    /// <summary>The composition of the detail route, which itself reads Git and so refuses to run in a test host.</summary>
    private static DocumentDecisionEntry Entry(WebApplicationFactory<Program> factory, string decision) =>
        factory.Services.GetRequiredService<DecisionProgressService>().Describe("Project",
            factory.Services.GetRequiredService<DecisionCardStartService>().Describe("Project", Item(factory)))
            .DecisionEntries!.Single(entry => entry.Id == decision);

    private static WorkbenchListItem Item(WebApplicationFactory<Program> factory)
    {
        var item = factory.Services.GetRequiredService<WorkbenchCatalogueService>().List("Project", includeHistory: true)!.Items.Single();
        Assert.True(item.Valid, item.Error);
        return item;
    }

    private void Move(WebApplicationFactory<Program> factory, int number, string lane) => Assert.Equal(MoveJobStatus.Success,
        factory.Services.GetRequiredService<TaskStateMachine>().MoveJob($"card-{number}", lane, Jobs).Status);

    private void DeclareProduction()
    {
        // A work tree, so that Studio takes the folder as the project's repository.
        foreach (var folder in new[] { "objects", "refs" }) Directory.CreateDirectory(Path.Combine(_root, ".git", folder));
        File.WriteAllText(Path.Combine(_root, ".git", "HEAD"), "ref: refs/heads/main");
        var file = Path.Combine(_root, "docs", "deployments", "environments", "production.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """
            { "id": "production", "name": "Production", "kind": "production", "targetHostId": "prod-host", "address": "http://production.example",
              "template": "container", "destination": "8082", "healthUrl": "https://production.example/health" }
            """);
    }

    private static void Release(WebApplicationFactory<Program> factory, string version, params string[] cards) =>
        factory.Services.GetRequiredService<DeployStore>().AppendRelease("Project", new ReleaseRecord(
            new Release(version, "Project", version, new string(version[^1] == '0' ? 'a' : 'b', 40), [], "p", "v", cards, At, "default"), [Production]));

    private static void Deploy(WebApplicationFactory<Program> factory, params DeploymentRecord[] runs) =>
        factory.Services.GetRequiredService<DeployStore>().SaveDeployments("Project", runs);

    private static DeploymentRecord Run(string release, int hours, string trigger = DeploymentTriggers.Deploy) => new()
    {
        Id = $"run-{release.Replace('.', '-')}-{hours}", ReleaseId = release, EnvironmentId = "production", Trigger = trigger,
        State = DeploymentStates.Succeeded, DeployStep = DeployStepNames.StartContainer, CreatedAtUtc = At.AddHours(hours),
        StartedAtUtc = At.AddHours(hours), FinishedAtUtc = At.AddHours(hours).AddMinutes(4),
    };

    private void WriteDocument(string map, string? answer, string? second = null, string? goal = null,
        string confirmedAt = "2026-12-20T10:00:00Z")
    {
        var responses = new[] { ("D-1", answer), ("D-2", second) }.Where(item => item.Item2 is not null)
            .Select(item => new { decisionId = item.Item1, kind = "single", selectedOptionIds = new[] { item.Item2 } });
        var receipt = new
        {
            outcome = "record-only", action = "recorded", state = "succeeded", operationId = "operation-zero", sourceFingerprint = new string('a', 64),
            preparedAt = confirmedAt, preparedBy = "Ada", confirmedAt, confirmedBy = "Ada", decidedAt = confirmedAt,
            spawnedTaskKeys = Array.Empty<string>(), responses,
        };
        var folder = Path.Combine(_root, "docs", "workbenches", "routing");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "index.html"), "<h1>Routing</h1>");
        File.WriteAllText(Path.Combine(folder, "workbench.json"), $$"""
            {
              "schemaVersion": 2, "id": "routing", "key": "PRJ-W1", "title": "Routing policy", "summary": "Choose the direction.",
              "entrypoint": "index.html", "pageKind": "workbench", "lifecycleState": "review-requested",
              "phase": "decision-ready", "editedBy": "Ada", "editedAt": "2026-07-26T10:00:00Z",
              "lifecycleHistory": [{ "state": "review-requested", "editedBy": "Ada", "editedAt": "2026-07-26T10:00:00Z" }],
              "goals": [{{(goal is null ? "" : $"\"{goal}\"")}}],
              {{(answer ?? second) switch { null => "", _ => $"\"decision\": {JsonSerializer.Serialize(receipt)}," }}}
              "openDecisions": [
                { "id": "D-1", "title": "Start", "options": { "A": "Build it", "B": "Pause it" }, "optionCards": {{map}} },
                { "id": "D-2", "title": "Follow", "options": { "A": "Build it", "B": "Pause it" }, "optionCards": {{map}} }
              ]
            }
            """);
    }

    private void Card(int number, string lane, BriefCheckRecord? briefCheck = null, string? archivedFrom = null)
    {
        var folder = Path.Combine(Jobs, lane, $"card-{number}");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = $"card-{number}", key = $"PRJ-{number}", title = $"Card {number}", state = lane, kind = TaskKinds.Task, briefCheck,
        }, JsonSerializerOptions.Web));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# Card {number}\n");
        if (archivedFrom is null) return;
        new TimelineLog(NullLogger<TimelineLog>.Instance).Append(folder, new TimelineEvent
        {
            Ts = At, Kind = TimelineEventKinds.LaneChanged, Actor = "system", Summary = "archived",
            Details = new Dictionary<string, string> { ["from"] = archivedFrom, ["to"] = lane },
        });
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
                ["WatchPaths:0:RepositoryPath"] = _root,
                ["WatchPaths:0:Path"] = Jobs,
            }));
            builder.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
        _ = factory.Server;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Jobs, "Project", DefaultWorkspace.Id);
        return factory;
    }
}
