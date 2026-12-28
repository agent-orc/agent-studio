using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.Deploy;
using AgentStudio.Diagnostics;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5639: the speed of the main pages after a deploy. The browser is a fake here; the real
/// capture script and its GET-only rule run in <c>frontend/e2e/perf/page-speed-capture.spec.ts</c>.
/// </summary>
public sealed class PageSpeedTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
    private static readonly PageSpeedPolicy Policy = PageSpeedPolicy.Load();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "page-speed-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(Start.AddDays(1));
    private readonly FakeBrowser _browser = new();
    private readonly Dictionary<string, string?> _settings;
    private readonly List<DeployRecord> _deploys = [];
    private IReadOnlyList<TaskInfo> _cards = [];
    private string? _project = "PROJ-002";
    private AccessSecurityStore? _security;

    public PageSpeedTests()
    {
        Directory.CreateDirectory(_root);
        _settings = new()
        {
            ["TaskRepository"] = Path.Combine(_root, "workspace"),
            ["WorkspaceArtifacts:PushOutboxPath"] = Path.Combine(_root, "outbox"),
            ["Secrets:KeyFile"] = Path.Combine(_root, "keys.kek"),
            ["DesignWalk:DevelopCheckout"] = _root,
            ["PageSpeed:StudioUrl"] = "https://studio.example.test",
        };
    }

    [Fact]
    public void The_policy_names_the_pages_and_limits_of_the_card()
    {
        Assert.Equal((2, 0.5, 5), (Policy.Limits.ReadableSeconds, Policy.Limits.IdleMainThreadSeconds, Policy.Limits.DataMegabytes));
        Assert.Equal(["#/overview", "#/projects/{project}/board", "#/tasks/{runningCard}", "#/tasks/{finishedCard}",
            "#/workspace/team", "#/decisions/needs", "#/projects/{project}/settings", "#/m/today"], Policy.Pages.Select(page => page.Route));
        Assert.Equal(390, Policy.Pages[^1].Width);
    }

    [Fact]
    public void A_page_within_its_limits_shows_its_change_and_raises_nothing()
    {
        PageSpeedMeasurement[] history = [Deploy(2, Values(readable: 2)), Deploy(1, Values(readable: 1.5))];

        var row = Overview(history);

        Assert.Equal((PageSpeedPolicy.Within, "deploy-1"), (row.State, row.PreviousDeploy!.Id));
        Assert.Equal((2d, 2d, 1.5, 0.5, false), Metric(row, "readable"));
        Assert.Empty(Policy.Crossings(history));
    }

    [Theory]
    [InlineData(2.6, 0.1, 1_000_000, "readable after 2.6 s, before 1 s, limit 2 s")]
    [InlineData(1, 0.9, 1_000_000, "main thread busy in 10 idle seconds 0.9 s, before 0.1 s, limit 0.5 s")]
    [InlineData(1, 0.1, 6_200_000, "data 6.2 MB, before 1 MB, limit 5 MB")]
    public void A_page_that_becomes_too_slow_raises_one_item_with_both_values_and_the_deploy(double readable, double idle, long bytes, string text)
    {
        PageSpeedMeasurement[] history = [Deploy(2, Values(readable, idle, bytes)), Deploy(1, Values())];

        Assert.Equal(PageSpeedPolicy.Over, Overview(history).State);
        var crossing = Assert.Single(Policy.Crossings(history));
        Assert.Equal(("overview", "deploy-2"), (crossing.Page.Id, crossing.Deploy.Id));
        Assert.Equal(text, PageSpeedPolicy.Describe(crossing));
    }

    [Fact]
    public void A_page_that_stays_too_slow_keeps_the_item_of_the_deploy_that_made_it_slow()
    {
        PageSpeedMeasurement[] history =
            [Deploy(4, Values(readable: 3)), Deploy(3, null), Deploy(2, Values(readable: 2.6)), Deploy(1, Values())];

        Assert.Equal("deploy-2", Assert.Single(Policy.Crossings(history)).Deploy.Id);
        // Back within its limits the item ends, and the next crossing is a new one.
        Assert.Empty(Policy.Crossings([Deploy(5, Values()), .. history]));
        Assert.Equal("deploy-6", Assert.Single(Policy.Crossings([Deploy(6, Values(readable: 3)), Deploy(5, Values()), .. history])).Deploy.Id);
    }

    [Fact]
    public void A_page_that_was_always_too_slow_raises_nothing()
        => Assert.Empty(Policy.Crossings([Deploy(2, Values(readable: 4)), Deploy(1, Values(readable: 3))]));

    [Fact]
    public void A_page_with_too_much_data_still_reports_that_it_also_became_slow()
    {
        PageSpeedMeasurement[] history = [Deploy(2, Values(readable: 2.6, bytes: 6_300_000)), Deploy(1, Values(bytes: 6_200_000))];

        var crossing = Assert.Single(Policy.Crossings(history));
        Assert.Equal("readable after 2.6 s, before 1 s, limit 2 s", PageSpeedPolicy.Describe(crossing));
        // Two limits broken by one deploy are one item.
        Assert.Equal(2, Assert.Single(Policy.Crossings([history[0], Deploy(1, Values())])).Metrics.Count);
    }

    [Fact]
    public void A_page_that_could_not_be_measured_shows_the_reason_and_compares_nothing()
    {
        PageSpeedMeasurement[] history = [Deploy(3, null), Deploy(2, Values())];

        var row = Overview(history);

        Assert.Equal((PageSpeedPolicy.NotMeasured, "The browser stopped."), (row.State, row.Reason));
        Assert.Equal((null, 2d, 1d, null, false), Metric(row, "readable"));
        Assert.Empty(Policy.Crossings(history));
        // The next measured deploy compares with the last one that has a value.
        Assert.Equal("deploy-2", Overview([Deploy(4, Values()), .. history]).PreviousDeploy!.Id);
    }

    [Fact]
    public void Two_runs_count_with_their_better_values()
    {
        var better = PageSpeedPolicy.Better([Values(readable: 3, idle: 0.2, bytes: 900), Values(readable: 1.2, idle: 0.7, bytes: 800)])!;

        Assert.Equal((1.2, 0.2, 800), (better.ReadableSeconds, better.IdleMainThreadSeconds, better.DataBytes));
        Assert.Null(PageSpeedPolicy.Better([]));
    }

    [Fact]
    public async Task The_measurement_opens_the_running_card_with_the_longest_log_and_the_newest_finished_card()
    {
        _cards =
        [
            Card("AGT-1", TaskStates.Progress, log: 10), Card("AGT-2", TaskStates.Progress, log: 500),
            Card("AGT-3", TaskStates.Completed, finishedHoursAgo: 5), Card("AGT-4", TaskStates.Completed, finishedHoursAgo: 1),
        ];

        var result = await Service().MeasureAsync(Deploy(1, null).Deploy, _cards, default);

        Assert.Equal(["#/overview", "#/projects/PROJ-002/board", "#/tasks/AGT-2", "#/tasks/AGT-4", "#/workspace/team",
            "#/decisions/needs", "#/projects/PROJ-002/settings", "#/m/today"], _browser.Plan!.Pages.Select(page => page.Route));
        Assert.Null(_browser.Plan.Session);
        Assert.All(result.Pages, page => Assert.NotNull(page.Values));
    }

    [Fact]
    public async Task Without_a_running_card_only_that_page_is_recorded_as_not_measured()
    {
        _cards = [Card("AGT-4", TaskStates.Completed)];

        var result = await Service().MeasureAsync(Deploy(1, null).Deploy, _cards, default);

        Assert.Equal(("running-card", "No card was running."), Assert.Single(result.Pages, page => page.Values is null) is var page
            ? (page.Page, page.Reason) : default);
        Assert.DoesNotContain(_browser.Plan!.Pages, visit => visit.Id == "running-card");
    }

    [Fact]
    public async Task A_failed_browser_becomes_the_reason_of_every_page()
    {
        _browser.Failure = new IOException("The browser could not run (exit 1).");

        var result = await Service().MeasureAsync(Deploy(1, null).Deploy, [], default);

        Assert.All(result.Pages, page => Assert.Null(page.Values));
        Assert.Equal("The browser could not run (exit 1).", result.Pages[0].Reason);
    }

    [Fact]
    public void Only_the_last_successful_deploy_of_Studio_is_due()
    {
        DeployRecord[] deploys = [Record("deploy-1", 1), Record("deploy-2", 2), Record("deploy-3", 3, outcome: "rolled-back"),
            Record("app", 4, project: "PROJ-009"), Record("deploy-5", 5, outcome: null)];

        Assert.Equal("deploy-2", PageSpeedPolicy.Due(deploys, [])!.Id);
        Assert.Equal("deploy-2", PageSpeedPolicy.Due(deploys, [Deploy(1, null)])!.Id);
        // Measured already, also when the measurement failed, or older than the last measured deploy.
        Assert.Null(PageSpeedPolicy.Due(deploys, [Deploy(2, null)]));
        Assert.Null(PageSpeedPolicy.Due(deploys, [Deploy(6, Values())]));
        Assert.Null(PageSpeedPolicy.Due([], []));
    }

    [Theory]
    [InlineData("no json")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("""[{"id":"overview","error":null}]""")]
    [InlineData("""[{"id":"overview","runs":[null],"error":null}]""")]
    [InlineData("""[{"id":"overview","runs":[{"readableSeconds":1}],"error":null}]""")]
    [InlineData("""[{"id":"overview","runs":[],"error":null},{"id":"overview","runs":[],"error":null}]""")]
    public void An_incomplete_answer_of_the_browser_is_refused_instead_of_counting_as_zero(string answer)
        => Assert.Throws<InvalidDataException>(() => CheckoutPageSpeedBrowser.Parse(answer));

    [Fact]
    public async Task Without_cards_or_project_those_pages_name_their_reason()
    {
        _project = null;

        var pages = (await Service().MeasureAsync(Deploy(1, null).Deploy, [], default)).Pages.ToDictionary(page => page.Page, page => page.Reason);

        Assert.Equal("No finished card was on the board.", pages["finished-card"]);
        Assert.Equal("The project of Studio itself is not known.", pages["board"]);
        Assert.Null(pages["overview"]);
    }

    [Fact]
    public async Task The_networked_measurement_signs_in_without_the_browser_and_ends_its_session()
    {
        _settings["Security:Profile"] = "networked";
        var password = string.Join(' ', "measuring", "pages", Guid.NewGuid().ToString("N"));
        var security = Security();
        var owner = security.Bootstrap(new BootstrapRequest("page.speed", password, null));
        var person = security.AuthenticateSession(owner.SessionToken)!;
        var seed = security.BeginTotpEnrollment(person);
        security.ConfirmTotpEnrollment(person, SecondFactorCodes.CurrentTotp(seed, _clock.GetUtcNow().UtcDateTime));
        _clock.Advance(TimeSpan.FromMinutes(2));
        _settings["PageSpeed:SignInFile"] = Path.Combine(_root, "sign-in.json");
        File.WriteAllText(_settings["PageSpeed:SignInFile"]!,
            JsonSerializer.Serialize(new { username = "page.speed", password, totpSecret = seed }));

        bool? valid = null;
        _browser.Seen = plan => valid = security.AuthenticateSession(plan.Session!.Value) is not null;
        var result = await Service().MeasureAsync(Deploy(1, null).Deploy, [], default);

        Assert.Equal(AccessSecurityStore.SessionCookieName, _browser.Plan!.Session!.Name);
        Assert.True(valid);
        Assert.Null(security.AuthenticateSession(_browser.Plan.Session.Value));
        Assert.NotNull(result.Pages[0].Values);
    }

    [Fact]
    public async Task A_missing_sign_in_file_is_the_reason_and_starts_no_browser()
    {
        _settings["Security:Profile"] = "networked";

        var result = await Service().MeasureAsync(Deploy(1, null).Deploy, [], default);

        Assert.Equal("The sign-in file of the measurement is missing (PageSpeed:SignInFile).", result.Pages[0].Reason);
        Assert.Null(_browser.Plan);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task The_script_gets_the_plan_and_its_answer_becomes_the_values()
    {
        Directory.CreateDirectory(Path.Combine(_root, "scripts"));
        File.WriteAllText(Path.Combine(_root, CheckoutPageSpeedBrowser.Script), """
            import { writeFileSync } from 'node:fs';
            const { baseUrl, pages, session } = JSON.parse(process.env.PAGE_SPEED_PLAN);
            const run = { readableSeconds: 1.2, loadMainThreadSeconds: 0.7, idleMainThreadSeconds: 0.1, heapBytes: 9, requests: 3,
              dataBytes: 800, largest: [{ path: `${baseUrl} ${pages[0].route} ${pages[0].width} ${session}`, bytes: 500 }] };
            writeFileSync(process.env.PAGE_SPEED_OUTPUT, JSON.stringify([{ id: pages[0].id, runs: [run], error: 'second run failed' }]));
            """);

        var capture = Assert.Single(await new CheckoutPageSpeedBrowser(Configuration())
            .RunAsync(new("https://studio.example.test", [new("overview", "#/overview", 1440)], null), default));

        Assert.Equal(("overview", "second run failed"), (capture.Id, capture.Error));
        var run = Assert.Single(capture.Runs);
        Assert.Equal((1.2, 0.7, 0.1, 9, 3, 800), (run.ReadableSeconds, run.LoadMainThreadSeconds, run.IdleMainThreadSeconds, run.HeapBytes, run.Requests, run.DataBytes));
        Assert.Equal(new PageSpeedAnswer("https://studio.example.test #/overview 1440 null", 500), Assert.Single(run.Largest));
    }

    [Fact]
    public async Task The_route_answers_the_table()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Test");
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _settings["TaskRepository"],
            }));
            host.ConfigureTestServices(TestHostFactory.RemoveBackgroundHostedServices);
        });
        using var client = factory.CreateClient();

        using var answer = JsonDocument.Parse(await client.GetStringAsync(PageSpeedEndpoints.Route));

        Assert.False(answer.RootElement.GetProperty("setUp").GetBoolean());
        Assert.Equal(JsonValueKind.Null, answer.RootElement.GetProperty("deploy").ValueKind);
        var row = answer.RootElement.GetProperty("pages")[0];
        Assert.Equal(("Overview", "not-measured"), (row.GetProperty("title").GetString(), row.GetProperty("state").GetString()));
        Assert.Equal(2, row.GetProperty("metrics")[0].GetProperty("limit").GetDouble());
    }

    [Fact]
    public void Without_an_address_the_table_says_that_the_measurement_is_not_set_up()
    {
        _settings.Remove("PageSpeed:StudioUrl");

        var view = Service().View()!;

        Assert.False(view.SetUp);
        Assert.Equal(Policy.Pages.Count, view.Pages.Count);
        Assert.All(view.Pages, row => Assert.Equal((PageSpeedPolicy.NotMeasured, "No deploy was measured yet."), (row.State, row.Reason)));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_deploy_is_measured_once_stored_and_reported_until_the_page_is_fast_again()
    {
        var history = History();
        var pages = Service(history);
        var facts = new PageSpeedFactSource(history, pages);
        async Task<string[]> After(int number, double readable)
        {
            _deploys.Add(Record($"Deploy {number}", number));
            _browser.Values = Values(readable);
            await pages.RunAsync(Admit, default);
            return facts.Collect(_clock.GetUtcNow().UtcDateTime)!.Where(fact => fact.Key.Contains("|overview|")).Select(fact => fact.Key).ToArray();
        }

        Assert.Empty(await After(1, 1));
        Assert.Equal(["page-speed.over-limit|overview|Deploy 2"], await After(2, 2.6));
        Assert.Equal(["page-speed.over-limit|overview|Deploy 2"], await After(3, 2.8));
        var fact = facts.Collect(_clock.GetUtcNow().UtcDateTime)![0];
        Assert.Equal("Overview became too slow with Deploy 2: readable after 2.6 s, before 1 s, limit 2 s.", fact.Reason);
        Assert.Empty(await After(4, 1));

        await pages.RunAsync(Admit, default);
        Assert.Equal(4, _browser.Calls);
        var view = pages.View()!;
        Assert.Equal(("Deploy 4", null), (view.Deploy!.Id, view.Notice));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_failed_measurement_leaves_the_deploy_as_it_is_and_shows_in_the_table()
    {
        var pages = Service(History());
        var deploy = Record("Deploy 1", 1);
        _deploys.Add(deploy);
        _browser.Failure = new InvalidOperationException("internal detail");

        await pages.RunAsync(Admit, default);

        Assert.Equal(deploy, Assert.Single(_deploys));
        var row = pages.View()!.Pages[0];
        Assert.Equal((PageSpeedPolicy.NotMeasured, "The measurement failed. The server log names the error."), (row.State, row.Reason));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task A_result_waits_for_the_backup_and_is_stored_without_a_second_measurement()
    {
        var pages = Service(History());
        _deploys.Add(Record("Deploy 1", 1));

        await pages.RunAsync(_ => Task.FromResult<IDisposable?>(null), default);
        Assert.Contains("not stored yet", pages.View()!.Notice);
        Assert.Null(pages.View()!.Deploy);

        await pages.RunAsync(Admit, default);
        Assert.Equal(("Deploy 1", 1), (pages.View()!.Deploy!.Id, _browser.Calls));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void The_data_repository_keeps_the_last_50_deploys()
    {
        var history = History();
        for (var number = 1; number <= PageSpeedHistory.Kept + 2; number++) history.Save(Deploy(number, Values()));
        history.Save(Deploy(PageSpeedHistory.Kept + 2, Values(readable: 9)));

        var kept = history.Read()!;

        Assert.Equal((50, "deploy-52", "deploy-3"), (kept.Count, kept[0].Deploy.Id, kept[^1].Deploy.Id));
        Assert.Equal(1, kept[0].Pages[0].Values!.ReadableSeconds);
    }

    [Fact]
    public void A_stored_file_must_be_a_measurement_under_the_name_of_its_deploy()
    {
        var validator = new PageSpeedDataValidator();
        var measurement = Deploy(1, Values());
        var path = PageSpeedHistory.FilePath(measurement.Deploy);
        var content = JsonSerializer.Serialize(measurement, PageSpeedHistory.Json);

        Assert.True(validator.Matches(path));
        Assert.False(validator.Matches("installation/settings.json"));
        Assert.Null(validator.Error(path, content));
        Assert.NotNull(validator.Error(PageSpeedHistory.Folder + "other.json", content));
        Assert.NotNull(validator.Error(path, "{}"));
        Assert.NotNull(validator.Error(path, "no json"));
    }

    private static Task<IDisposable?> Admit(CancellationToken ct) => Task.FromResult<IDisposable?>(new MemoryStream());

    private static PageSpeedValues Values(double readable = 1, double idle = 0.1, long bytes = 1_000_000)
        => new(readable, 0.4, idle, 40_000_000, 60, bytes, [new("/api/tasks/grouped", bytes / 2)]);

    private static PageSpeedMeasurement Deploy(int number, PageSpeedValues? values)
        => new(new($"deploy-{number}", null, new string('a', 40), Start.AddHours(number)), Start.AddHours(number).AddMinutes(5),
            [new("overview", "#/overview", values, values is null ? "The browser stopped." : null)]);

    private static DeployRecord Record(string id, int hour, string? outcome = "succeeded", string? project = null) => new()
    {
        Id = id, Project = project, Outcome = outcome, ToCommit = new string('b', 40),
        StartedAtUtc = Start.AddHours(hour), EndedAtUtc = outcome is null ? null : Start.AddHours(hour).AddMinutes(4),
    };

    private TaskInfo Card(string key, string state, int log = 0, int finishedHoursAgo = 0)
    {
        var folder = Path.Combine(_root, key);
        if (log > 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TaskPaths.CliOutputLog(folder))!);
            File.WriteAllText(TaskPaths.CliOutputLog(folder), new string('x', log));
        }
        return new() { Id = key, Key = key, State = state, FolderPath = folder, EnteredLaneAt = Start.UtcDateTime.AddHours(-finishedHoursAgo) };
    }

    private static PageSpeedRow Overview(IReadOnlyList<PageSpeedMeasurement> history) => Policy.Rows(history, "")[0];

    private static (double?, double, double?, double?, bool) Metric(PageSpeedRow row, string id)
    {
        var metric = row.Metrics.Single(item => item.Id == id);
        return (metric.Value, metric.Limit, metric.Previous, metric.Change, metric.Over);
    }

    private IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(_settings).Build();

    private AccessSecurityStore Security()
        => _security ??= new(Configuration(), NullLogger<AccessSecurityStore>.Instance, _clock);

    private PageSpeedService Service(PageSpeedHistory? history = null) => new(Configuration(), history ?? History(), _browser,
        () => _deploys, () => _cards, () => _project, Security(), _clock, NullLogger<PageSpeedService>.Instance);

    private PageSpeedHistory History()
    {
        var config = Configuration();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        return new(new StudioDataRepository(config, [new PageSpeedDataValidator()], new WorkspaceArtifactPushQueue(config),
            new AgentMessageBusBridge(new AgentMessageBusStore(), config, NullLogger<AgentMessageBusBridge>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance), scanner, NullLogger<StudioDataRepository>.Instance));
    }

    public void Dispose() => TestTempRoot.TryDelete(_root);

    private sealed class FakeBrowser : IPageSpeedBrowser
    {
        internal PageSpeedPlan? Plan { get; private set; }
        internal int Calls { get; private set; }
        internal Exception? Failure { get; set; }
        internal PageSpeedValues Values { get; set; } = PageSpeedTests.Values();
        internal Action<PageSpeedPlan>? Seen { get; set; }

        public Task<IReadOnlyList<PageSpeedCapture>> RunAsync(PageSpeedPlan plan, CancellationToken ct)
        {
            Calls++;
            Plan = plan;
            Seen?.Invoke(plan);
            return Failure is not null ? throw Failure
                : Task.FromResult<IReadOnlyList<PageSpeedCapture>>(plan.Pages.Select(page => new PageSpeedCapture(page.Id, [Values], null)).ToArray());
        }
    }
}
