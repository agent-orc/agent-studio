using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.MorningRound;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5603: GET /api/projects/{projectName}/morning-round/board and the choice route.</summary>
public sealed class MorningRoundBoardEndpointTests : IDisposable
{
    private const string Route = "/api/projects/Harbor/morning-round/board";
    private static readonly DateTime Now = new(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));
    private readonly string _root = TestTempRoot.Create("morning-round-board");

    private string Board => Path.Combine(_root, "projects", "harbor");
    private string Repository => Path.Combine(_root, "repositories", "harbor");
    private string Figures(ProjectRecord project) => Path.Combine(_root, ".metadata", "morning-rounds", project.WorkspaceId, project.Id, "figures");

    [Fact]
    public async Task Every_widget_is_filled_from_the_services_and_the_first_figures_are_those_of_the_page()
    {
        using var factory = Factory();
        var project = Seed(factory);
        using var client = Client(factory);

        var board = await Json(client, Route);

        Assert.Equal("2026-12-28", board.GetProperty("date").GetString());
        var members = board.GetProperty("members").EnumerateArray().ToArray();
        Assert.Equal(RoundWidgetCatalog.Roles.Select(role => role.RoleId), members.Select(member => member.GetProperty("roleId").GetString()));
        var widgets = members.SelectMany(member => member.GetProperty("widgets").EnumerateArray()).ToDictionary(widget => widget.GetProperty("id").GetString()!);
        var open = widgets.Values.Where(widget => widget.GetProperty("state").GetString() != "ready").Select(widget => widget.GetProperty("id") + ": " + widget.GetProperty("reason"));
        Assert.Equal(["quota-split: No tokens of this week are stored.", "unused-quota: No reset of the week quota is stored yet."], open.ToArray());
        string[] forms = ["deadlines", "list", "parts", "columns", "columns", "parts", "meter", "line", "bars", "grid", "runs", "line", "columns", "columns", "bars", "line", "line"];
        Assert.Equal(forms, widgets.Values.Where(widget => widget.GetProperty("chart").ValueKind == JsonValueKind.Object).Select(widget => widget.GetProperty("chart").GetProperty("form").GetString()));
        Assert.Equal(JsonValueKind.Null, members[0].GetProperty("instanceId").ValueKind);
        Assert.Equal("BUG-3", widgets["review-queue"].GetProperty("chart").GetProperty("points")[0].GetProperty("label").GetString());
        // BUG-3 came on Sunday at 03:00 and HARBOR-1 left the review on Saturday at 18:00.
        Assert.Equal([0, 0, 0, 0, 0, 1, 1, 1], widgets["queue-trend"].GetProperty("chart").GetProperty("points").EnumerateArray().Select(point => point.GetProperty("value").GetDouble()));
        Assert.Equal((40, 1), (widgets["test-grid"].GetProperty("chart").GetProperty("all").GetInt32(), widgets["test-grid"].GetProperty("chart").GetProperty("open").GetInt32()));
        Assert.Equal(2, widgets["cards-per-deploy"].GetProperty("chart").GetProperty("points")[0].GetProperty("value").GetDouble());

        // The six routes the round page reads, on the same host.
        var clock = new RoundClock(Now, TimeZoneInfo.Utc);
        string Page(string state) => $"/api/projects/Harbor/deploy/deployments/page?state={state}&sinceUtc=2026-12-21T09:00:00Z&limit=50";
        RoundHeadline[] page =
        [
            MorningRoundPageFigures.Questions(await Json(client, "/api/operator/attention/brief"), project.Id, clock),
            MorningRoundPageFigures.Deploys(await Json(client, Page("succeeded")), await Json(client, Page("failed")), clock),
            MorningRoundPageFigures.Environments(await Json(client, "/api/projects/Harbor/deploy/operations")),
            MorningRoundPageFigures.Bugs(await Json(client, "/api/projects/Harbor/bugs?from=2026-12-21&to=2026-12-28")),
            MorningRoundPageFigures.Review(await Json(client, "/api/projects/Harbor/cycle-time?window=7d")),
            MorningRoundPageFigures.Quota(await Json(client, $"/api/usage/cockpit?workspaceId={project.WorkspaceId}"), clock),
        ];
        Assert.Equal(["1", "2", "1 of 1", "2", "3 h", "62 %"], page.Select(figure => figure.Value));
        Assert.Equal(page, members.Select(member => member.GetProperty("key")[0].Deserialize<RoundHeadline>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!));
    }

    [Fact]
    public async Task A_failing_source_leaves_the_other_widgets_alone()
    {
        using var factory = Factory();
        Seed(factory);
        File.WriteAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "post-merge"), "*.json", SearchOption.AllDirectories)), "{ broken");
        Write("docs/goals/HAR-G1.json", "{ broken");
        using var client = Client(factory);

        var board = await Json(client, Route);
        // An unreadable goal must not look like a project without goals.
        var chief = Member(board, "chief-of-staff").GetProperty("widgets").EnumerateArray().Single(widget => widget.GetProperty("id").GetString() == "goals-state");
        Assert.Equal("The goals could not be read.", chief.GetProperty("reason").GetString());
        var quality = Member(board, "quality-lead").GetProperty("widgets").EnumerateArray().ToDictionary(widget => widget.GetProperty("id").GetString()!);
        Assert.Equal("The full test runs could not be read.", quality["flaky-runs"].GetProperty("reason").GetString());
        Assert.Equal("not-measured", quality["test-grid"].GetProperty("state").GetString());
        Assert.Equal("ready", quality["pass-rate"].GetProperty("state").GetString());
        Assert.False(quality["pass-rate"].TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task An_empty_project_answers_with_reasons_and_without_an_error()
    {
        using var factory = Factory();
        using var client = Client(factory);
        var widgets = (await Json(client, Route)).GetProperty("members").EnumerateArray().SelectMany(member => member.GetProperty("widgets").EnumerateArray()).ToArray();
        Assert.Equal(19, widgets.Length);
        Assert.All(widgets.Where(widget => widget.GetProperty("state").GetString() == "not-measured"), widget =>
        {
            Assert.DoesNotContain("could not be read", widget.GetProperty("reason").GetString());
            Assert.DoesNotContain("still being read", widget.GetProperty("reason").GetString());
        });
    }

    [Fact]
    public async Task The_first_read_of_a_day_is_compared_on_the_next_days_and_a_missing_day_shows_a_dash()
    {
        using var factory = Factory();
        var project = Seed(factory);
        using var client = Client(factory);
        Assert.Equal(["1", "–", "–"], await Questions(client));
        Assert.Equal("2026-12-28.json", Path.GetFileName(Assert.Single(Directory.GetFiles(Figures(project)))));

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(["1", "1", "–"], await Questions(client));
        // Nobody opens the round on 30 December, so the day after has no yesterday.
        _clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(["1", "–", "–"], await Questions(client));
        _clock.Advance(TimeSpan.FromDays(4));
        Assert.Equal(["1", "–", "1"], await Questions(client));
    }

    [Fact]
    public async Task The_question_of_a_member_counts_in_its_own_workspace_with_its_name_and_deadline()
    {
        using var factory = Factory(SecurityProfiles.Networked);
        var project = Seed(factory);
        var items = factory.Services.GetRequiredService<TeamMemberItemStore>();
        var other = factory.Services.GetRequiredService<WorkspaceRegistry>().Create("Elsewhere").Id;
        void Ask(string workspace, string title) => items.Upsert(workspace, "quality-lead", "quality-lead", "run", new(TeamMemberItemKinds.DecisionRequest,
            title, "Without an answer nothing changes.", null, [], 3, 3, 0.8, title, Now.AddHours(3), Options: ["A", "B"], RecommendedOption: "A"), 0, Now.AddHours(-1));
        Ask(project.WorkspaceId, "Which test comes first?");
        Ask(other, "A question of another workspace");
        // Only the signed-in Owner can answer, so nobody else gets these questions.
        var owner = factory.Services.GetRequiredService<AccessSecurityStore>().Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={owner.SessionToken}");

        Assert.Equal(3, (await Json(client, "/api/operator/attention/brief")).GetProperty("items").EnumerateArray()
            .Count(item => item.GetProperty("group").GetString() == "questions"));
        var chief = Member(await Json(client, Route), "chief-of-staff");
        Assert.Equal("2", chief.GetProperty("key")[0].GetProperty("value").GetString());
        var clock = chief.GetProperty("widgets").EnumerateArray().Single(widget => widget.GetProperty("id").GetString() == "decision-clock").ToString();
        Assert.Contains("answers due today", clock);
        Assert.Contains("Which test comes first?", clock);
        Assert.Contains("\"quality-lead\"", clock);
        Assert.DoesNotContain("another workspace", clock);
    }

    private static async Task<string?[]> Questions(HttpClient client)
        => [.. Member(await Json(client, Route), "chief-of-staff").GetProperty("comparison").GetProperty("rows")[0].GetProperty("values").EnumerateArray().Select(value => value.GetString())];

    [Fact]
    public async Task The_answer_is_kept_for_a_minute()
    {
        using var factory = Factory();
        Seed(factory);
        using var client = Client(factory);
        async Task<string?> OpenBugs() => Member(await Json(client, Route), "quality-lead").GetProperty("key")[0].GetProperty("value").GetString();
        Assert.Equal("2", await OpenBugs());

        Card("BUG-9", TaskStates.Ready, Now.AddMinutes(-1), Now.AddMinutes(-1), bug: true);
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        _clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal("2", await OpenBugs());
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("3", await OpenBugs());
    }

    [Fact]
    public async Task The_end_of_a_round_stores_the_values_of_that_moment()
    {
        using var factory = Factory();
        var project = Seed(factory);
        using var client = Client(factory);
        await Json(client, Route);
        var figures = factory.Services.GetRequiredService<RoundFigureStore>();
        var today = new DateOnly(2026, 12, 28);
        var first = figures.Read(project.WorkspaceId, project.Id, today, today)!.Values;
        Assert.Equal((1, 1), (first[RoundFigureKeys.SystemsRunning], first[RoundFigureKeys.OpenQuestions]));

        Environments(running: false);
        var rounds = factory.Services.GetRequiredService<MorningRoundService>();
        foreach (var role in RoundWidgetCatalog.Roles.SkipLast(1)) Assert.True(rounds.WriteState(project, today, role.RoleId, null, RoundMemberStates.NotStaffed));
        Assert.True(rounds.WriteState(project, today, "cost-controller", "cost", RoundMemberStates.Running));
        await rounds.RoundEnd;
        Assert.Equal(1, figures.Read(project.WorkspaceId, project.Id, today, today)!.Values[RoundFigureKeys.SystemsRunning]);

        Assert.True(rounds.WriteState(project, today, "cost-controller", "cost", RoundMemberStates.Failed, "Timed out."));
        await rounds.RoundEnd;
        var last = figures.Read(project.WorkspaceId, project.Id, today, today)!.Values;
        Assert.Equal((0, 1), (last[RoundFigureKeys.SystemsRunning], last[RoundFigureKeys.OpenQuestions]));
    }

    [Fact]
    public async Task A_stop_waits_for_the_values_of_a_round_that_just_ended()
    {
        using var factory = Factory(stopsRounds: true);
        var (project, rounds, source) = EndRoundWithAnOpenSource(factory);

        var stop = rounds.StopAsync(default);
        Assert.False(stop.IsCompleted);
        Assert.False(Directory.Exists(Figures(project)));
        source.SetException(new RoundNotMeasuredException("No goals."));
        await stop;

        Assert.Equal("2026-12-28.json", Path.GetFileName(Assert.Single(Directory.GetFiles(Figures(project)))));
    }

    [Fact]
    public async Task A_stopped_host_writes_no_values_when_a_source_answers_too_late()
    {
        var factory = Factory(stopsRounds: true);
        var (project, rounds, source) = EndRoundWithAnOpenSource(factory);

        var disposal = factory.DisposeAsync().AsTask();
        while (!disposal.IsCompleted)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }
        await disposal;
        source.SetException(new RoundNotMeasuredException("No goals."));
        await rounds.RoundEnd;

        Assert.False(Directory.Exists(Figures(project)));
    }

    /// <summary>Ends a round of today while the read of the goals is still open.</summary>
    private static (ProjectRecord Project, MorningRoundService Rounds, TaskCompletionSource<GoalFacts> Source) EndRoundWithAnOpenSource(
        WebApplicationFactory<Program> factory)
    {
        var project = Project(factory);
        var source = new TaskCompletionSource<GoalFacts>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Services.GetRequiredService<RoundReadingCache>().Start("goals|" + project.Id, "The goals", Now, fresh: true, () => source.Task);
        var rounds = factory.Services.GetRequiredService<MorningRoundService>();
        foreach (var role in RoundWidgetCatalog.Roles)
            Assert.True(rounds.WriteState(project, new DateOnly(2026, 12, 28), role.RoleId, null, RoundMemberStates.NotStaffed));
        Assert.False(rounds.RoundEnd.IsCompleted);
        return (project, rounds, source);
    }

    [Fact]
    public async Task The_choice_is_stored_per_role_and_the_defaults_stand_before_it()
    {
        using var factory = Factory();
        using var client = Client(factory);
        (string?, string) Chosen(JsonElement board, string role) => (Member(board, role).GetProperty("overview").GetString(),
            string.Join(',', Member(board, role).GetProperty("report").EnumerateArray().Select(id => id.GetString())));
        var before = await Json(client, Route);
        Assert.Equal(("test-grid", "test-grid,flaky-runs,pass-rate,open-bugs"), Chosen(before, "quality-lead"));
        Assert.Equal(("review-queue", "review-queue,time-per-card,queue-trend"), Chosen(before, "review-lead"));

        using var stored = await client.PutAsJsonAsync(Route + "/quality-lead/choice", new { overview = "open-bugs", report = new[] { "pass-rate", "open-bugs" } });
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        Assert.Equal("""{"overview":"open-bugs","report":["pass-rate","open-bugs"]}""", await stored.Content.ReadAsStringAsync());

        // The choice shows at once, although the figures are kept for a minute.
        var after = await Json(client, Route);
        Assert.Equal(("open-bugs", "pass-rate,open-bugs"), Chosen(after, "quality-lead"));
        Assert.Equal(("review-queue", "review-queue,time-per-card,queue-trend"), Chosen(after, "review-lead"));
        Assert.Empty(Directory.GetFiles(_root, "project.yml", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("quality-lead", """{"overview":"week-quota","report":["pass-rate"]}""", HttpStatusCode.BadRequest, "unknown-widget")]
    [InlineData("quality-lead", """{"overview":"pass-rate","report":["pass-rate","week-quota"]}""", HttpStatusCode.BadRequest, "unknown-widget")]
    [InlineData("quality-lead", """{"overview":"pass-rate","report":["pass-rate","pass-rate"]}""", HttpStatusCode.BadRequest, "duplicate-widget")]
    [InlineData("quality-lead", """{"overview":"pass-rate","report":[]}""", HttpStatusCode.BadRequest, "choice-incomplete")]
    [InlineData("quality-lead", """{"report":["pass-rate"]}""", HttpStatusCode.BadRequest, "choice-incomplete")]
    [InlineData("developer", """{"overview":"pass-rate","report":["pass-rate"]}""", HttpStatusCode.NotFound, "not-found")]
    public async Task A_choice_that_does_not_fit_the_role_is_refused_and_nothing_is_stored(string role, string body, HttpStatusCode status, string code)
    {
        using var factory = Factory();
        using var client = Client(factory);
        using var response = await client.PutAsync($"{Route}/{role}/choice", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("errorCode").GetString());
        Assert.False(Directory.Exists(Path.Combine(_root, ".metadata", "morning-round-choices")));
    }

    [Fact]
    public void More_than_four_widgets_are_refused_for_the_report()
    {
        // No role has five widgets yet, so the rule is checked on a role that has.
        RoundRoleDefinition role = new("many", 3, [.. Enumerable.Range(1, 5).Select(index => new RoundWidgetDefinition("w" + index, "", "", "", ""))]);
        Assert.Equal("too-many-widgets", RoundChoicePolicy.Refusal(role, new("w1", ["w1", "w2", "w3", "w4", "w5"]))?.Code);
        Assert.Null(RoundChoicePolicy.Refusal(role, new("w1", ["w1", "w2", "w3", "w4"])));
    }

    [Fact]
    public async Task An_unknown_project_is_not_found()
    {
        using var factory = Factory();
        using var client = Client(factory);
        using var response = await client.GetAsync("/api/projects/unknown-project/morning-round/board");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Only_the_owner_reads_the_board_and_changes_the_choice()
    {
        using var factory = Factory(SecurityProfiles.Networked);
        var project = Project(factory);
        var store = factory.Services.GetRequiredService<AccessSecurityStore>();
        var owner = store.Bootstrap(new BootstrapRequest("first.owner", "correct horse battery staple!", null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });

        async Task<HttpStatusCode> Send(HttpMethod method, string route, string? session, string? csrf)
        {
            using var request = new HttpRequestMessage(method, route);
            if (method == HttpMethod.Put) request.Content = JsonContent.Create(new { overview = "pass-rate", report = new[] { "pass-rate" } });
            if (session is not null)
            {
                request.Headers.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
                request.Headers.Add("X-CSRF-Token", csrf);
                request.Headers.Add("Origin", "https://studio.test");
            }
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
        async Task<(HttpStatusCode, HttpStatusCode)> Both(string? session, string? csrf)
            => (await Send(HttpMethod.Get, Route, session, csrf), await Send(HttpMethod.Put, Route + "/quality-lead/choice", session, csrf));

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), await Both(owner.SessionToken, owner.CsrfToken));
        Assert.Equal((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized), await Both(null, null));
        foreach (var role in new[] { StudioRoles.Operator, StudioRoles.Contributor })
        {
            var invitation = store.InviteUser(new InviteUserRequest(role + ".person", role, role, [project.Id]));
            var person = store.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, "another long password for a person!"));
            Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), await Both(person.SessionToken, person.CsrfToken));
        }
    }

    [Fact]
    public async Task A_slow_source_does_not_hold_the_answer_and_comes_with_the_next_one()
    {
        var cache = new RoundReadingCache(NullLogger<RoundReadingCache>.Instance);
        var gate = new TaskCompletionSource<BugFacts>();
        RoundReadingCache.Pending<BugFacts> Start(DateTime at, bool fresh = false) => cache.Start("bugs", "The bugs", at, fresh, () => gate.Task);

        var first = Start(Now);
        Assert.Equal("The bugs are still being read. Try again in a moment.", first.Now.Problem);
        var facts = new BugFacts([]);
        gate.SetResult(facts);
        Assert.Same(facts, (await first.Read).Facts);
        // A newer read that takes long shows the last reading with its time.
        gate = new();
        var second = Start(Now.AddMinutes(2));
        Assert.Equal((facts, Now), (second.Now.Facts, second.Now.AtUtc));
        Assert.Same(second.Read, Start(Now.AddMinutes(4)).Read);
        gate.SetException(new IOException("disk"));
        Assert.Equal("The bugs could not be read.", (await second.Read).Problem);
    }

    [Fact]
    public void A_role_is_filled_by_the_member_of_the_project_before_one_of_the_workspace()
    {
        var descriptor = new TeamMemberCatalogue().Find("quality-lead")!.Descriptor;
        TeamMemberActivationV1 Member(string id, string role, string state, TeamMemberPlace? place) => new(id, TeamMemberSources.Catalogue, state, 1,
            descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null), descriptor.Attributes, descriptor.Budget,
            new(["PROJ-1"], descriptor.Scope.Areas), descriptor.Operations, Now, "owner", Now, null, null, [])
            { InstanceId = id, RoleId = role, Place = place };
        var project = new TeamMemberPlace(TeamMemberPlaces.Project, "PROJ-1");
        var staff = RoundTeamSource.Staff([Member("a", "quality-lead", TeamMemberStates.Active, null), Member("b", "quality-lead", TeamMemberStates.Shadow, project),
            Member("c", "review-lead", TeamMemberStates.Paused, project), Member("d", "release-manager", TeamMemberStates.Active, new(TeamMemberPlaces.Project, "PROJ-2")),
            Member("e", "cost-controller", TeamMemberStates.Active, null)], "PROJ-1");
        Assert.Equal([("cost-controller", "e"), ("quality-lead", "b")], staff.InstanceByRole.OrderBy(row => row.Key).Select(row => (row.Key, row.Value)));
    }

    private static JsonElement Member(JsonElement board, string role)
        => board.GetProperty("members").EnumerateArray().Single(member => member.GetProperty("roleId").GetString() == role);

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return client;
    }

    private static ProjectRecord Project(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Harbor")!;

    private static async Task<JsonElement> Json(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{route}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>One stored fact for every source but the tokens.</summary>
    private ProjectRecord Seed(WebApplicationFactory<Program> factory)
    {
        var services = factory.Services;
        var project = Project(factory);
        Card("BUG-1", TaskStates.Ready, Now.AddDays(-10), Now.AddDays(-10), bug: true);
        Card("BUG-3", TaskStates.HumanReview, Now.AddDays(-3), Now.AddHours(-54), bug: true, moves: [(-54, TaskStates.Progress, TaskStates.HumanReview)]);
        Card("ASK-1", TaskStates.Preparation, Now.AddHours(-5), Now.AddHours(-5), decision: new DecisionContent
        {
            Question = "Which port?", Options = [new() { Id = "a", Label = "One" }, new() { Id = "b", Label = "Two" }], DueDate = Now.AddHours(6),
        });
        var finished = Card("HARBOR-1", TaskStates.Completed, Now.AddDays(-3), Now.AddHours(-39), moves:
            [(-47, TaskStates.Ready, TaskStates.Progress), (-42, TaskStates.Progress, TaskStates.AutoReview), (-39, TaskStates.AutoReview, TaskStates.Completed)]);
        IntegrationGateReceipts.Record(finished, "pre-develop-build-gate", new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 10, "ok", "green", true, false)
        {
            TestedSha = new string('a', 40), ExpectedSha = new string('a', 40), VerdictSource = GateVerdictSource.Executed,
            TestSelection = new TestSelectionAudit { Level = TestExecutionLevels.Full, FullSuiteRan = true },
            TestShards = [new("backend", "dotnet test", 1, "fixed", "hash", "digest", 1, 10,
                [new(0, "one", 0, 1, 1, 1, 0, GateShardOutcomes.Passed, new(40, 39, 0, 1), [])])],
        }, time: _clock);
        Directory.SetLastWriteTimeUtc(finished, Now.AddHours(-39));

        services.GetRequiredService<RunTimeStore>().AppendMany([.. new[] { "one", "two" }.Select((host, index) => new RunTimeBreakdown
        {
            Kind = RunTimeAttemptKinds.Review, AttemptId = "a" + index, TaskKey = "HARBOR-1", WatchPath = Board, StartedAt = Now.AddHours(-41 + index),
            FinishedAt = Now.AddHours(-40.5 + index), Finished = true, Host = host, WallSeconds = 1800, ComputedAt = Now.AddHours(-39),
        })]);
        var telemetry = services.GetRequiredService<HostTelemetryStore>();
        telemetry.Append("api-host", new HostTelemetrySample(Now.AddMinutes(-5), 25, null, null, null, null, null, null, null, null, null, 4, 0,
            Filesystems: [new("workspace", "/", 300, 1000)]));
        var runs = services.GetRequiredService<PostMergeRunStore>();
        var run = new PostMergeRunRecord("night", "Harbor", "nightly", new string('a', 40), null, null, null, 1, ["dotnet test"], [], "running", Now.AddHours(-8), null);
        runs.Record(project.Id, run);
        runs.Record(project.Id, run with { Status = "green", FinishedAtUtc = Now.AddHours(-7), Verdicts = [new("dotnet test", 0, false, FlakyTests: ["Suite.Flaky"])] });

        Environments(running: true);
        var deploys = services.GetRequiredService<DeployStore>();
        var environment = new EnvironmentDeclaration("production", "Production", "production", "prod-host", "http://production.example", "container", "8082", null, "none", [], 8080);
        foreach (var (version, cards) in new[] { ("1.0", new[] { "HARBOR-1", "BUG-0" }), ("1.1", new[] { "HARBOR-2" }) })
            deploys.AppendRelease("Harbor", new ReleaseRecord(new Release(version, "Harbor", version, new string('a', 40), [], "p", "v", cards, Now.AddDays(-4), "default"), [environment]));
        DeploymentRecord Deploy(string release, double days, string state) => new()
        {
            Id = "run-" + release.Replace('.', '-'), ReleaseId = release, EnvironmentId = "production", Trigger = DeploymentTriggers.Deploy, State = state,
            DeployStep = DeployStepNames.StartContainer, CreatedAtUtc = Now.AddDays(days), StartedAtUtc = Now.AddDays(days), FinishedAtUtc = Now.AddDays(days).AddMinutes(4),
        };
        // The failed run names a release without a record: Studio would open a bug card for a known one.
        deploys.SaveDeployments("Harbor", [Deploy("1.0", -2, DeploymentStates.Succeeded), Deploy("1.2", -1, DeploymentStates.Failed)]);
        services.GetRequiredService<TaskScannerService>().InvalidateCache();
        // The goal files count from the published copy of the documents, which a running Studio keeps ready.
        Assert.True(services.GetRequiredService<ProjectDocsService>().PreloadWikiContent("Harbor"));
        return project;
    }

    private void Environments(bool running)
    {
        var state = new ProjectEnvironmentService.State();
        state.History.Add(new("production", Now.AddDays(-2), new DeploymentHistoryItem(Now.AddDays(-2), "healthy", "app:1", null, null)));
        state.Observed.Add(new("production", new RunTargetObservation("Harbor", "production", running ? "running" : "stopped", "app:1", null, 0, Now, [])));
        Directory.CreateDirectory(Path.Combine(_root, "deployments"));
        File.WriteAllText(Path.Combine(_root, "deployments", "harbor.json"), JsonSerializer.Serialize(state, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private string Card(string key, string state, DateTime created, DateTime entered, bool bug = false, DecisionContent? decision = null,
        (double Hours, string From, string To)[]? moves = null)
    {
        var folder = Path.Combine(Board, state, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state, order = 1, agent = "claude", kind = decision is null ? "task" : "decision", taskType = bug ? PipelineTypes.Bug : PipelineTypes.Feature,
            createdAt = created, enteredLaneAt = entered, decision,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture card.");
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        foreach (var (hours, from, to) in moves ?? [])
            timeline.Append(folder, new TimelineEvent
            {
                Ts = Now.AddHours(hours), Kind = TimelineEventKinds.LaneChanged, Actor = "system", Summary = $"{from} -> {to}",
                Details = new Dictionary<string, string> { ["from"] = from, ["to"] = to },
            });
        return folder;
    }

    private WebApplicationFactory<Program> Factory(string profile = SecurityProfiles.Local, bool stopsRounds = false)
    {
        foreach (var lane in TaskStates.All) Directory.CreateDirectory(Path.Combine(Board, lane));
        // A work tree, so that Studio finds the root of the repository in its files and starts no Git.
        Write(".git/HEAD", "ref: refs/heads/main");
        Directory.CreateDirectory(Path.Combine(Repository, ".git", "objects"));
        Directory.CreateDirectory(Path.Combine(Repository, ".git", "refs"));
        Write("docs/deployments/environments/production.json", """
            { "id": "production", "name": "Production", "kind": "production", "targetHostId": "prod-host", "address": "http://production.example",
              "template": "container", "destination": "8082", "healthUrl": "https://production.example/health" }
            """);
        Write("docs/goals/HAR-G1.json", """
            { "schemaVersion": 1, "key": "HAR-G1", "type": "guardrail", "state": "healthy", "title": "Restore works", "owner": "quality-lead", "rank": 1,
              "check": { "what": "Restore time", "frequency": "monthly" }, "threshold": { "status": "proposed", "value": "Under an hour" } }
            """);
        Directory.CreateDirectory(Path.Combine(_root, ".runtime"));
        File.WriteAllText(Path.Combine(_root, ".runtime", "quota-cache.json"), JsonSerializer.Serialize(new[] { new Shared.QuotaSnapshot
        {
            CliType = "claude", FetchedAt = Now.AddMinutes(-5),
            Windows = [new() { Label = "Weekly", UsedPct = 61.5, ResetAt = Now.AddDays(3), ObservedStartAt = Now.AddDays(-4) }],
        } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var factory = new TestHostFactory().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Test");
            host.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                if (stopsRounds) services.AddHostedService(provider => provider.GetRequiredService<MorningRoundService>());
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider, _clock));
                services.RemoveAll<PostMergeRunStore>();
                services.AddSingleton(new PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<RunTimeStore>();
                services.AddSingleton(new RunTimeStore(Path.Combine(_root, "run-time")));
                // Both profiles compare deadlines to the date used by Seed and Ask.
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = profile,
                ["AllowedHosts"] = profile == SecurityProfiles.Networked ? "studio.test" : "*",
                ["WatchPaths:0:Name"] = "Harbor", ["WatchPaths:0:Path"] = Board,
                ["WatchPaths:0:RootPath"] = Repository, ["WatchPaths:0:RepositoryPath"] = Repository,
                ["Secrets:KeyFile"] = Path.Combine(_root + "-keys", "secrets.kek"), ["InstanceDeploy:SourceProject"] = "none",
                // A loaded test machine must not turn a slow read into another answer.
                ["MorningRound:SourceBudgetMs"] = "60000",
            }));
        });
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Board, "Harbor", DefaultWorkspace.Id);
        return factory;
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(Repository, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public void Dispose()
    {
        TestTempRoot.TryDelete(_root);
        TestTempRoot.TryDelete(_root + "-keys");
    }
}
