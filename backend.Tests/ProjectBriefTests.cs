using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5589 on the real host: measured from cards, deployments and health checks, then read over HTTP.</summary>
public sealed class ProjectBriefTests : IDisposable
{
    private const string Route = "/api/operator/projects/brief";
    private const string Password = "correct horse battery staple!";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "project-brief-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        if (Directory.Exists(_root + "-keys")) Directory.Delete(_root + "-keys", true);
    }

    [Fact]
    public async Task Every_source_fills_its_stage_and_the_history_comes_from_existing_data()
    {
        Projects("alpha");
        Card("alpha", "ALPHA-1", Now.AddDays(-2), hours: 2);
        Card("alpha", "ALPHA-2", Now.AddDays(-1), hours: 6, bounced: true);
        Card("alpha", "ALPHA-3", Now.AddDays(-15), hours: 4);
        WaitingCard("alpha", "ALPHA-4");
        Production("alpha");
        await using var host = Factory(["alpha"]);
        Deployments(host, "alpha",
            Run("rel-1", DeploymentTriggers.Deploy, -20), Run("rel-2", DeploymentTriggers.Deploy, -3),
            Run("rel-1", DeploymentTriggers.Rollback, -2), Run("rel-3", DeploymentTriggers.Deploy, -1),
            Run("rel-3", DeploymentTriggers.Redeploy, -0.5));
        Answers(host, "alpha", 100, failed: 5, latency: 120);

        await Refresh(host);
        var answer = await Read(host);
        var project = Assert.Single(answer.GetProperty("projects").EnumerateArray());

        Assert.Equal(["build", "release", "run", "use", "learn"],
            project.GetProperty("stages").EnumerateArray().Select(stage => Text(stage, "id")));
        Assert.Equal(["ok", "ok", "ok", "none", "none"],
            project.GetProperty("stages").EnumerateArray().Select(stage => Text(stage, "state")));
        Assert.Equal(JsonValueKind.Null, project.GetProperty("success").ValueKind);
        Assert.False(project.TryGetProperty("unread", out _));
        Assert.Equal(2, Value(project, "finished-cards"));
        Assert.Equal(4, Value(project, "start-to-finish"));
        Assert.Equal(50, Value(project, "first-round"));
        Assert.Equal(1, Value(project, "waiting-cards"));
        Assert.Equal(2, Value(project, "versions"));
        Assert.Equal(1, Value(project, "versions-taken-back"));
        Assert.Equal(3, Value(project, "version-check"));
        Assert.Equal(95, Value(project, "answers"));
        Assert.Equal(120, Value(project, "answer-time"));
        Assert.Equal(0, Value(project, "last-incident.production"));

        // Two weeks ago one card finished and the week before none; the first version went live 20 days ago.
        Assert.Equal([1, 0, 2], Series(project, "finished-cards"));
        Assert.Equal([1, 0, 2], Series(project, "versions"));
        Assert.Equal([1], Series(project, "waiting-cards"));
        var number = Number(project, "answers");
        Assert.All(new[] { "name", "unit", "better", "state", "means", "how" }, field => Assert.NotEmpty(Text(number, field)));
        Assert.Equal([("build", 2.0), ("release", 2.0), ("run", 95.0)], answer.GetProperty("totals").EnumerateArray()
            .Where(total => total.GetProperty("value").ValueKind == JsonValueKind.Number)
            .Select(total => (Text(total, "stage"), total.GetProperty("value").GetDouble())));
    }

    [Fact]
    public async Task A_missing_source_is_not_measured_and_never_a_warning()
    {
        Projects("alpha", "beta");
        Card("alpha", "ALPHA-1", Now.AddDays(-20), hours: 2);
        await using var host = Factory(["alpha", "beta"]);
        await Refresh(host);
        var projects = (await Read(host)).GetProperty("projects").EnumerateArray().ToDictionary(item => Text(item, "name"));

        // Cards but no environment and nothing finished this week.
        Assert.Equal("ok", State(projects["alpha"], "build"));
        Assert.Equal(0, Value(projects["alpha"], "finished-cards"));
        Assert.Equal(JsonValueKind.Null, Number(projects["alpha"], "start-to-finish").GetProperty("value").ValueKind);
        Assert.Equal("none", Text(Number(projects["alpha"], "start-to-finish"), "state"));
        Assert.Equal(("none", "none"), (State(projects["alpha"], "release"), State(projects["alpha"], "run")));
        // No cards at all.
        Assert.All(projects["beta"].GetProperty("stages").EnumerateArray(), stage =>
        {
            Assert.Equal("none", Text(stage, "state"));
            Assert.Equal(0, stage.GetProperty("numbers").GetArrayLength());
        });
        Assert.All(projects.Values, project => Assert.False(project.TryGetProperty("unread", out _)));
    }

    [Fact]
    public async Task A_failing_source_marks_its_stage_and_nothing_else_and_recovers()
    {
        Projects("alpha", "beta");
        Card("alpha", "ALPHA-1", Now.AddDays(-1), hours: 2);
        Card("beta", "BETA-1", Now.AddDays(-1), hours: 2);
        await using var host = Factory(["alpha", "beta"]);
        Deployments(host, "alpha", Run("rel-1", DeploymentTriggers.Deploy, -1));
        var file = Path.Combine(_root, "deployments", "projects", "alpha", "deployments.json");
        var valid = await File.ReadAllTextAsync(file);
        await File.WriteAllTextAsync(file, "{");

        await Refresh(host);
        var projects = (await Read(host)).GetProperty("projects").EnumerateArray().ToDictionary(item => Text(item, "name"));
        Assert.Equal(["release"], projects["alpha"].GetProperty("unread").EnumerateArray().Select(stage => stage.GetString()));
        Assert.Equal("none", State(projects["alpha"], "release"));
        Assert.Equal(1, Value(projects["alpha"], "finished-cards"));
        Assert.False(projects["beta"].TryGetProperty("unread", out _));

        await File.WriteAllTextAsync(file, valid);
        await Refresh(host);
        var recovered = (await Read(host)).GetProperty("projects")[0];
        Assert.False(recovered.TryGetProperty("unread", out _));
        Assert.Equal(1, Value(recovered, "versions"));
    }

    [Fact]
    public async Task Before_the_first_measurement_every_measured_stage_is_marked()
    {
        Projects("alpha");
        await using var host = Factory(["alpha"]);
        var project = (await Read(host)).GetProperty("projects")[0];
        Assert.Equal(["build", "release", "run"], project.GetProperty("unread").EnumerateArray().Select(stage => stage.GetString()));
        Assert.All(project.GetProperty("stages").EnumerateArray(), stage => Assert.Equal("none", Text(stage, "state")));
    }

    [Fact]
    public async Task Production_that_does_not_answer_warns_without_a_target()
    {
        Projects("alpha");
        Production("alpha");
        await using var host = Factory(["alpha"]);
        Answers(host, "alpha", 10, failed: 5, latency: 80);
        await Refresh(host);
        // Half of the answers are missing, but nobody set a target and the last probe succeeded.
        Assert.Equal("ok", State((await Read(host)).GetProperty("projects")[0], "run"));

        var health = host.Services.GetRequiredService<HealthCheckStore>();
        var state = health.Load("alpha");
        var check = state.Checks["production/http"];
        check.OpenIncident = new("i", "production", "http", _clock.GetUtcNow(), "timeout", 3);
        health.Save("alpha", state);
        await Refresh(host);
        var project = (await Read(host)).GetProperty("projects")[0];
        Assert.Equal("warning", State(project, "run"));
        Assert.Equal("warning", Text(Number(project, "answers"), "state"));
        Assert.Equal("ok", Text(Number(project, "answer-time"), "state"));
    }

    [Fact]
    public async Task The_installation_project_reads_the_deploy_records_of_the_installation()
    {
        Projects("alpha", "beta");
        await using var host = Factory(["alpha", "beta"], source: "alpha");
        var records = host.Services.GetRequiredService<DeployRecordStore>();
        Record(records, "one", 'a', -3, "succeeded", 300);
        Record(records, "two", 'b', -2, "rolled-back", 540);
        Record(records, "three", 'c', -1, "stopped-before-switch", 6000);
        Record(records, "other", 'd', -1, "succeeded", 6000, project: "beta");
        await Refresh(host);
        var projects = (await Read(host)).GetProperty("projects").EnumerateArray().ToDictionary(item => Text(item, "name"));
        Assert.Equal((1, 1, 7), (Value(projects["alpha"], "versions"), Value(projects["alpha"], "versions-taken-back"),
            Value(projects["alpha"], "version-check")));
        Assert.Equal("none", State(projects["beta"], "release"));
    }

    [Fact]
    public async Task The_measure_of_success_is_set_changed_and_removed_and_survives_a_restart_with_the_history()
    {
        Projects("alpha");
        Card("alpha", "ALPHA-1", Now.AddDays(-1), hours: 2);
        const string route = "/api/projects/alpha/success-measure";
        string before;
        await using (var host = Factory(["alpha"]))
        {
            using var http = Client(host);
            await Refresh(host);
            _clock.Advance(TimeSpan.FromDays(7));
            await Refresh(host);
            var measured = (await Read(host)).GetProperty("projects")[0];
            Assert.Equal([1, 0], Series(measured, "finished-cards"));

            foreach (var refused in new object[] { new { id = "unknown", target = 1 }, new { id = "finished-cards" },
                         new { id = "finished-cards", target = -1 }, new { id = "first-round", target = 101 },
                         new { id = "last-incident.", target = 1 } })
                Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync(route, refused)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await http.PutAsJsonAsync("/api/projects/unknown/success-measure", new { id = "finished-cards", target = 1 })).StatusCode);

            await Set(http, "waiting-cards", 3);
            Assert.Equal(("yes", "ok"), Success((await Read(host)).GetProperty("projects")[0]));
            await Set(http, "answers", 99);
            Assert.Equal(("not-measured", "ok"), Success((await Read(host)).GetProperty("projects")[0]));
            await Set(http, "finished-cards", 2);
            // Only a target that somebody set warns, and the worst number decides the state of the stage.
            Assert.Equal(("no", "warning"), Success((await Read(host)).GetProperty("projects")[0]));
            before = await http.GetStringAsync(Route);
        }

        await using (var host = Factory(["alpha"]))
        {
            // No pass ran since the start: the answer comes from the stored files.
            using var http = Client(host);
            Assert.Equal(before, await http.GetStringAsync(Route));
            Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync(route)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync(route)).StatusCode);
            var project = (await Read(host)).GetProperty("projects")[0];
            Assert.Equal(JsonValueKind.Null, project.GetProperty("success").ValueKind);
            Assert.Equal("ok", State(project, "build"));
        }

        static async Task Set(HttpClient http, string id, double target)
        {
            using var response = await http.PutAsJsonAsync(route, new { id, target });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        static (string, string) Success(JsonElement project)
            => (Text(project.GetProperty("success"), "verdict"), State(project, "build"));
    }

    [Fact]
    public async Task A_person_reads_only_the_own_projects_and_needs_the_settings_permission_to_write()
    {
        Projects("alpha", "beta");
        await using var host = Factory(["alpha", "beta"], networked: true);
        var security = host.Services.GetRequiredService<AccessSecurityStore>();
        var owner = security.Bootstrap(new BootstrapRequest("first.owner", Password, null));
        (string Session, string Csrf) Person(string name, string role, string project)
        {
            var invite = security.InviteUser(new InviteUserRequest(name, name, "", null,
                [new IamGrantRequest(role, IamScope.ForProject(project))]), owner.User.Id);
            var accepted = security.AcceptInvitation(new AcceptInvitationRequest(invite.Token, Password));
            return (accepted.SessionToken, accepted.CsrfToken);
        }
        var viewer = Person("viewer", IamRoles.Viewer, "alpha");
        var developer = Person("developer", IamRoles.Developer, "alpha");
        var admin = Person("admin", IamRoles.Admin, "alpha");
        using var anonymous = Client(host);
        using var reads = Client(host, viewer.Session, viewer.Csrf);
        using var works = Client(host, developer.Session, developer.Csrf);
        using var writes = Client(host, admin.Session, admin.Csrf);
        using var all = Client(host, owner.SessionToken, owner.CsrfToken);
        var measure = new { id = "finished-cards", target = 1 };

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Route)).StatusCode);
        Assert.Equal(["alpha"], await Names(reads));
        Assert.Equal(["alpha", "beta"], await Names(all));
        // The answer says who may choose the measure, so a page offers the choice to nobody else.
        Assert.Equal([], await Choosable(reads));
        Assert.Equal([], await Choosable(works));
        Assert.Equal(["alpha"], await Choosable(writes));
        Assert.Equal(["alpha", "beta"], await Choosable(all));
        foreach (var refused in new[] { reads, works })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await refused.PutAsJsonAsync("/api/projects/alpha/success-measure", measure)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await refused.DeleteAsync("/api/projects/alpha/success-measure")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await writes.PutAsJsonAsync("/api/projects/beta/success-measure", measure)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writes.DeleteAsync("/api/projects/beta/success-measure")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await writes.PutAsJsonAsync("/api/projects/alpha/success-measure", measure)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await writes.DeleteAsync("/api/projects/alpha/success-measure")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await all.PutAsJsonAsync("/api/projects/beta/success-measure", measure)).StatusCode);

        static async Task<IEnumerable<string>> Choosable(HttpClient http)
            => (await http.GetFromJsonAsync<JsonElement>(Route)).GetProperty("projects").EnumerateArray()
                .Where(item => item.TryGetProperty("canSetMeasure", out var can) && can.GetBoolean()).Select(item => Text(item, "name")).Order().ToArray();
        static async Task<IEnumerable<string>> Names(HttpClient http)
            => (await http.GetFromJsonAsync<JsonElement>(Route)).GetProperty("projects").EnumerateArray().Select(item => Text(item, "name")).Order().ToArray();
    }

    [Fact]
    public async Task Thirty_projects_stay_below_60_KB_and_a_second_request_reads_no_card_files()
    {
        var names = Enumerable.Range(1, 30).Select(index => $"project-{index:00}").ToArray();
        Projects(names);
        foreach (var name in names)
            for (var week = 0; week < 8; week++) Card(name, $"{name}-{week}", Now.AddDays(-1 - 7 * week), hours: 3);
        await using var host = Factory(names);
        await Refresh(host);
        using var http = Client(host);
        var first = await http.GetByteArrayAsync(Route);
        Assert.InRange(first.Length, 1, 60_000);
        using var answer = JsonDocument.Parse(first);
        Assert.False(answer.RootElement.TryGetProperty("shortened", out _));
        Assert.All(answer.RootElement.GetProperty("projects").EnumerateArray(),
            project => Assert.Equal(Enumerable.Repeat(1.0, 8), Series(project, "finished-cards")));

        // Without any card on the disk only the stored measurement can give the same answer.
        Directory.Delete(Path.Combine(_root, "projects"), true);
        Assert.Equal(first, await http.GetByteArrayAsync(Route));
    }

    [Fact]
    public void A_full_answer_drops_the_series_first_and_keeps_every_project_and_warning()
    {
        ProjectBrief Full(int index)
        {
            var numbers = new[] { "finished-cards", "start-to-finish", "first-round", "waiting-cards", "versions",
                "versions-taken-back", "version-check", "answers", "answer-time", "last-incident.production" }
                .Select(id => new BriefMeasurement(id, 99.25) { Alarm = id == "answers" }).ToArray();
            var today = DateOnly.FromDateTime(Now);
            var days = Enumerable.Range(0, 8).ToDictionary(week => ProjectBriefRules.Day(today.AddDays(-7 * week)),
                _ => (IReadOnlyDictionary<string, double>)numbers.ToDictionary(number => number.Id, number => number.Value!.Value));
            return ProjectBriefRules.Project(new ProjectRecord { Id = $"PROJ-{index:000}", DisplayName = $"Project number {index}", WorkspaceId = "WS-1" },
                new(_clock.GetUtcNow(), numbers, [], [], days), new SuccessMeasure("versions", 3)) with { CanSetMeasure = true };
        }
        JsonElement Write(int count)
        {
            var projects = Enumerable.Range(1, count).Select(Full).ToArray();
            var bytes = ProjectBriefRules.Write(new(_clock.GetUtcNow(), [], ProjectBriefRules.Totals(projects), projects));
            Assert.InRange(bytes.Length, 1, 60_000);
            return JsonSerializer.Deserialize<JsonElement>(bytes);
        }

        var few = Write(10);
        Assert.Equal(8, Series(few.GetProperty("projects")[0], "versions").Length);
        var more = Write(22);
        Assert.Equal("series", Text(more, "shortened"));
        Assert.False(Number(more.GetProperty("projects")[0], "versions").TryGetProperty("series", out _));
        Assert.NotEmpty(Text(Number(more.GetProperty("projects")[0], "versions"), "means"));
        Write(30);
        var many = Write(80);
        Assert.Equal("numbers", Text(many, "shortened"));
        Assert.Equal(80, many.GetProperty("projects").GetArrayLength());
        Assert.All(many.GetProperty("projects").EnumerateArray(), project =>
        {
            Assert.Equal("warning", Text(Number(project, "answers"), "state"));
            Assert.Equal(99.25, Value(project, "versions"));
            Assert.True(project.GetProperty("canSetMeasure").GetBoolean());
        });
    }

    [Theory]
    [InlineData("finished-cards", 5.0, 5.0, false, "ok", "yes")]
    [InlineData("finished-cards", 4.0, 5.0, false, "warning", "no")]
    [InlineData("answer-time", 200.0, 300.0, false, "ok", "yes")]
    [InlineData("answer-time", 400.0, 300.0, false, "warning", "no")]
    [InlineData("answer-time", 400.0, null, false, "ok", null)]
    [InlineData("answers", null, 99.0, false, "none", "not-measured")]
    [InlineData("answers", 100.0, null, true, "warning", null)]
    public void Only_a_missed_target_or_a_silent_environment_warns(string id, double? value, double? target, bool alarm,
        string state, string? verdict)
    {
        var number = BriefNumbers.Find(id)!;
        Assert.Equal(state, ProjectBriefRules.State(number, value, target, alarm));
        if (target is { } wanted) Assert.Equal(verdict, ProjectBriefRules.Verdict(number, value, wanted));
    }

    [Fact]
    public void The_worst_number_decides_and_none_never_warns()
    {
        Assert.Equal("warning", ProjectBriefRules.Worst(["ok", "warning", "none"]));
        Assert.Equal("ok", ProjectBriefRules.Worst(["none", "ok"]));
        Assert.Equal("none", ProjectBriefRules.Worst(["none", "none"]));
        Assert.Equal("none", ProjectBriefRules.Worst([]));
    }

    [Fact]
    public void Several_environments_keep_four_numbers_and_the_chosen_one()
    {
        var numbers = new[] { "answers", "answer-time", "last-incident.eu", "last-incident.us", "last-incident.asia" }
            .Select(id => new BriefMeasurement(id, 1)).ToArray();
        var project = ProjectBriefRules.Project(new ProjectRecord { Id = "PROJ-1" }, new(_clock.GetUtcNow(), numbers, [], [],
            new Dictionary<string, IReadOnlyDictionary<string, double>>()), new SuccessMeasure("last-incident.asia", 1));
        Assert.Equal(["answers", "answer-time", "last-incident.eu", "last-incident.asia"],
            project.Stages.Single(stage => stage.Id == "run").Numbers.Select(number => number.Id));
        Assert.Equal("yes", project.Success!.Verdict);
    }

    [Fact]
    public void A_damaged_history_file_is_kept_beside_the_new_one()
    {
        var folder = Path.Combine(_root, "project-brief");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "PROJ-1.json"), "{");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("TaskRepository", _root)]).Build();
        var store = new ProjectBriefStore(configuration, new AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter(),
            NullLogger<ProjectBriefStore>.Instance);
        Assert.Null(store.Load("PROJ-1"));
        Assert.Equal("{", File.ReadAllText(Path.Combine(folder, "PROJ-1.json.unreadable")));
    }

    [Theory]
    [InlineData(0, "ledger", 2)]
    [InlineData(1, "ledger", 0)]
    [InlineData(0, "lane-entry", 0)]
    public void Past_card_days_are_filled_only_when_every_completion_is_exact(int unknown, string source, int expected)
    {
        var card = Finished(Now.Date.AddDays(-1).AddHours(-1), source);
        // The card was created and finished two days ago; three days ago the project had no cards.
        var days = Days(1, 2, 3).ToArray();
        Assert.Equal(expected, ProjectBriefMeasures.PastCards([card], unknown, older: false, days).Count());
        // Cards that finished before the history make every day known, also one without a finished card.
        if (expected > 0) Assert.Equal([1, 1, 0], ProjectBriefMeasures.PastCards([card], unknown, older: true, days)
            .Select(day => day.Numbers[0].Value));
        Assert.Empty(ProjectBriefMeasures.PastCards([], unknown, older: false, days));
    }

    [Fact]
    public void Only_deployed_production_counts_and_only_a_probe_makes_it_silent()
    {
        var http = Check("http", "http", "ok");
        var load = Check("load", "telemetry", "down");
        Assert.False(ProjectBriefMeasures.Silent([Health("up", [http])]));
        Assert.True(ProjectBriefMeasures.Silent([Health("up", [http]), Health("down", [http with { Status = "down" }])]));
        Assert.False(ProjectBriefMeasures.Silent([Health("down", [http, load], incident: "load")]));
        Assert.True(ProjectBriefMeasures.Silent([Health("down", [http], incident: "removed")]));

        var (production, complete) = ProjectBriefMeasures.Production([Health("up", [http]),
            Health("up", [http]) with { Kind = "staging" }, Health(EnvironmentHealthService.NotDeployed, [http])]);
        Assert.Single(production);
        Assert.True(complete);
        (production, complete) = ProjectBriefMeasures.Production([Health("invalid", [])]);
        Assert.Empty(production);
        Assert.False(complete);
    }

    [Fact]
    public void Past_answers_have_a_time_only_while_the_whole_raw_day_exists()
    {
        var now = _clock.GetUtcNow();
        var old = Days(40).Single().End.AddHours(-2);
        var recent = Days(2).Single().End.AddHours(-2);
        var probe = new ProbeHistory(true, [new(old, 4, 1, 90, 90, 90)], [new(recent, true, 70, 200, null)]);
        var second = new ProbeHistory(false, [], [new(recent, false, 900, 500, "error")]);
        var past = ProjectBriefMeasures.PastAnswers([probe, second], Days(40, 20, 2), now).Select(day => day.Numbers).ToArray();
        Assert.Equal([75, null, 0], past.Select(numbers => numbers[0].Value));
        Assert.Equal([null, null, 70], past.Select(numbers => numbers[1].Value));
    }

    [Fact]
    public void A_failed_write_never_shows_the_measurement_and_the_next_one_repeats_it()
    {
        var writer = new FailingWriter();
        var store = new ProjectBriefStore(new ConfigurationBuilder().AddInMemoryCollection([new("TaskRepository", _root)]).Build(),
            writer, NullLogger<ProjectBriefStore>.Instance);
        ProjectBriefDocument Measured(double value) => new(_clock.GetUtcNow(), [new("versions", value)], [], [],
            new Dictionary<string, IReadOnlyDictionary<string, double>>());
        store.Save("PROJ-1", Measured(1));
        writer.Fails = true;
        Assert.Throws<IOException>(() => store.Save("PROJ-1", Measured(2)));
        Assert.Equal(1, store.Load("PROJ-1")!.Numbers[0].Value);
        writer.Fails = false;
        store.Save("PROJ-1", Measured(2));
        Assert.Equal(2, store.Load("PROJ-1")!.Numbers[0].Value);
    }

    [Fact]
    public async Task A_failed_settings_write_is_no_success_and_keeps_the_previous_measure()
    {
        Projects("alpha");
        await using var host = Factory(["alpha"]);
        using var http = Client(host);
        const string route = "/api/projects/alpha/success-measure";
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsJsonAsync(route, new { id = "versions", target = 1 })).StatusCode);
        var file = Directory.GetFiles(_root, "project-settings.json", SearchOption.AllDirectories).Single();
        File.Move(file, file + ".saved");
        Directory.CreateDirectory(file);
        foreach (var write in new Func<Task<HttpResponseMessage>>[]
                 { () => http.PutAsJsonAsync(route, new { id = "versions", target = 2 }), () => http.DeleteAsync(route) })
        {
            var succeeded = false;
            try { succeeded = (await write()).IsSuccessStatusCode; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            Assert.False(succeeded);
        }
        Assert.Equal(1, (await Read(host)).GetProperty("projects")[0].GetProperty("success").GetProperty("target").GetDouble());
    }

    private sealed class FailingWriter : AgentStudio.Infrastructure.Persistence.IAtomicJsonFileWriter
    {
        internal bool Fails { get; set; }
        public void Write(string path, string content)
        {
            if (Fails) throw new IOException("disk full");
            File.WriteAllText(path, content);
        }
    }

    /// <summary>Past days by their distance from today, each with the midnight that ended it.</summary>
    private IEnumerable<(DateOnly Day, DateTimeOffset End)> Days(params int[] back) => back.Select(count =>
        (DateOnly.FromDateTime(Now).AddDays(-count), new DateTimeOffset(Now.Date.AddDays(1 - count), TimeSpan.Zero)));

    private static TaskCycleTime Finished(DateTime at, string source) => new("id", "A-1", "Card", TaskStates.Completed, "", at.AddHours(-3),
        at.AddHours(-2), at, source, null, 0, 0, 7200, 1, 1, 0, 1, null, null, [], 0, null);

    private static EnvironmentHealthCheckView Check(string id, string kind, string status) => new(id, kind, "", false, 200, false, 60, 5, 3, 2,
        status, null, 0, null, null, null, new(null, null, null), null);

    private EnvironmentHealthView Health(string status, EnvironmentHealthCheckView[] checks, string? incident = null) => new("alpha", "production",
        "Production", EnvironmentKinds.Production, "", status, null, null, null, new(null, null, null),
        incident is null ? null : new("i", "production", incident, _clock.GetUtcNow(), "error", 3), null, checks);

    private static async Task Refresh(WebApplicationFactory<Program> host)
    {
        host.Services.GetRequiredService<TaskScannerService>().ScanAllJobs();
        Assert.True(await host.Services.GetRequiredService<ProjectBriefCollector>().RefreshAsync(CancellationToken.None));
    }

    private static async Task<JsonElement> Read(WebApplicationFactory<Program> host)
    {
        using var http = Client(host);
        using var response = await http.GetAsync(Route);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string Text(JsonElement item, string name) => item.GetProperty(name).GetString()!;

    private static string State(JsonElement project, string stage) => Text(project.GetProperty("stages").EnumerateArray()
        .Single(item => Text(item, "id") == stage), "state");

    private static JsonElement Number(JsonElement project, string id) => project.GetProperty("stages").EnumerateArray()
        .SelectMany(stage => stage.GetProperty("numbers").EnumerateArray()).Single(number => Text(number, "id") == id);

    private static double Value(JsonElement project, string id) => Number(project, id).GetProperty("value").GetDouble();

    private static double[] Series(JsonElement project, string id)
        => Number(project, id).GetProperty("series").EnumerateArray().Select(value => value.GetDouble()).ToArray();

    private string Board(string project) => Path.Combine(_root, "projects", project);
    private string Repository(string project) => Path.Combine(_root, "repositories", project);

    private void Projects(params string[] names)
    {
        foreach (var name in names)
        {
            foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Board(name), state));
            Directory.CreateDirectory(Repository(name));
        }
    }

    private void Card(string project, string key, DateTime finished, double hours, bool bounced = false)
    {
        var started = finished.AddHours(-hours);
        var folder = WriteCard(project, key, TaskStates.Completed, started.AddHours(-1), finished);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        void Lane(DateTime at, string from, string to) => timeline.Append(folder, new TimelineEvent
        {
            Ts = at, Kind = TimelineEventKinds.LaneChanged, Actor = "system", Summary = $"{from} -> {to}",
            Details = new Dictionary<string, string> { ["from"] = from, ["to"] = to },
        });
        timeline.Append(folder, new TimelineEvent
        {
            Ts = started.AddHours(-1), Kind = TimelineEventKinds.PromptCreated, Actor = "system", Summary = "created",
            Details = new Dictionary<string, string> { ["targetState"] = TaskStates.Ready },
        });
        Lane(started, TaskStates.Ready, TaskStates.Progress);
        if (bounced)
        {
            Lane(started.AddMinutes(10), TaskStates.Progress, TaskStates.AutoReview);
            Lane(started.AddMinutes(20), TaskStates.AutoReview, TaskStates.Progress);
        }
        Lane(started.AddMinutes(30), TaskStates.Progress, TaskStates.AutoReview);
        Lane(finished, TaskStates.AutoReview, TaskStates.Completed);
    }

    private void WaitingCard(string project, string key)
        => WriteCard(project, key, TaskStates.HumanReview, Now.AddHours(-2), Now.AddHours(-1));

    private string WriteCard(string project, string key, string state, DateTime created, DateTime entered)
    {
        var folder = Path.Combine(Board(project), state, key);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state, order = 1, agent = "claude", kind = "task", createdAt = created, enteredLaneAt = entered,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture card.");
        return folder;
    }

    private void Production(string project)
    {
        var folder = Path.Combine(Repository(project), "docs", "deployments", "environments");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "production.json"), """
            { "id": "production", "name": "Production", "kind": "production", "targetHostId": "prod-host",
              "address": "http://production.example", "template": "container", "destination": "8082",
              "healthUrl": "https://production.example/health" }
            """);
        var state = new ProjectEnvironmentService.State();
        state.History.Add(new("production", Now.AddDays(-20), new DeploymentHistoryItem(Now.AddDays(-20), "healthy", "app:1", null, null)));
        Directory.CreateDirectory(Path.Combine(_root, "deployments"));
        File.WriteAllText(Path.Combine(_root, "deployments", project + ".json"), JsonSerializer.Serialize(state, Web));
    }

    private void Answers(WebApplicationFactory<Program> host, string project, int count, int failed, int latency)
    {
        var health = host.Services.GetRequiredService<HealthCheckStore>();
        HealthSample? last = null;
        for (var index = count; index > 0; index--)
            health.Append(project, "production", "http", last = new(_clock.GetUtcNow().AddMinutes(-index), index > failed,
                index > failed ? latency : null, 200, index > failed ? null : "timeout"));
        var state = health.Load(project);
        state.Checks["production/http"] = new() { LastRunAt = last!.At, LastSample = last with { Ok = true, Error = null } };
        health.Save(project, state);
    }

    private DeploymentRecord Run(string release, string trigger, double days) => new()
    {
        Id = $"{release}-{trigger}-{-days}".Replace('.', '-'), ReleaseId = release, EnvironmentId = "production", Trigger = trigger,
        State = DeploymentStates.Succeeded, DeployStep = DeployStepNames.StartContainer, CreatedAtUtc = Now.AddDays(days),
        StartedAtUtc = Now.AddDays(days), FinishedAtUtc = Now.AddDays(days),
        ReleaseChecks = trigger == DeploymentTriggers.Rollback || days < -7 ? []
            : [new("load-test", "app.example", "passed", Now.AddDays(days).AddMinutes(-3), Now.AddDays(days), "image")],
    };

    private void Deployments(WebApplicationFactory<Program> host, string project, params DeploymentRecord[] runs)
    {
        var store = host.Services.GetRequiredService<DeployStore>();
        var environment = new EnvironmentDeclaration("production", "Production", "production", "prod-host", "http://production.example",
            "container", "8082", null, "none", [], 8080);
        foreach (var release in runs.Select(run => run.ReleaseId).Distinct())
            store.AppendRelease(project, new ReleaseRecord(new Release(release, project, release, new string('a', 40), [], "p", "v", [],
                Now, "default"), [environment]));
        store.SaveDeployments(project, runs);
    }

    private void Record(DeployRecordStore records, string id, char commit, double days, string outcome, int preflightSeconds,
        string? project = null)
    {
        var at = _clock.GetUtcNow().AddDays(days);
        var result = records.Upsert(new DeployRecordReport
        {
            Id = id, StartedAtUtc = at.AddMinutes(-20), EndedAtUtc = at, ToCommit = new string(commit, 40), Outcome = outcome, Project = project,
            Rollout = new(null, null, 60, null, null, preflightSeconds, null, null, null, null, null, null, null, null, null, null),
        }, "test");
        Assert.True(result.Kind == DeployOutcomeKind.Ok, result.Error);
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, string? session = null, string? csrf = null)
    {
        var client = host.CreateClient(new() { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        if (session is null) return client;
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        client.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        return client;
    }

    private WebApplicationFactory<Program> Factory(string[] projects, bool networked = false, string source = "none")
        => new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                projects.SelectMany((name, index) => new Dictionary<string, string?>
                {
                    [$"WatchPaths:{index}:Name"] = name, [$"WatchPaths:{index}:Path"] = Board(name),
                    [$"WatchPaths:{index}:RootPath"] = Repository(name), [$"WatchPaths:{index}:RepositoryPath"] = Repository(name),
                }).Concat(new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _root, ["Security:Profile"] = networked ? "networked" : "local", ["AllowedHosts"] = "*",
                    ["Secrets:KeyFile"] = Path.Combine(_root + "-keys", "secrets.kek"), ["InstanceDeploy:SourceProject"] = source,
                })));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                services.RemoveAll<AccessSecurityStore>();
                services.AddSingleton(provider => LowCostPasswordHashes.Store(provider));
            });
        });
}
