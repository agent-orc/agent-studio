using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Improvements;
using AgentStudio.Registry;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every list and live time has an explicit day, and the check never reads the clock.

/// <summary>
/// The improvement of a card through the real host: routes, stored lists, the
/// check after the deploy and its timeline event. Only the live times are given.
/// </summary>
public sealed class ImprovementEffectTests : IDisposable
{
    private const string Loss = "coding.build";
    private static readonly DateOnly L = new(2026, 12, 10);
    private static readonly DateTime LiveAt = new(2026, 12, 10, 15, 30, 0, DateTimeKind.Utc);
    private static readonly (int Day, double Value)[] FourWeeks = [(-21, 30.0), (-14, 29.0), (-7, 30.0), (0, 29.4)];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "improvement-effect-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, DateTime> _live = new(StringComparer.OrdinalIgnoreCase);
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    private string Tasks => Path.Combine(_root, ".orchestrator", "jobs");

    public ImprovementEffectTests()
    {
        Directory.CreateDirectory(Tasks);
        _factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Security:Profile"] = "local",
                ["WatchPaths:0:Name"] = "Project",
                ["WatchPaths:0:RootPath"] = _root,
                ["WatchPaths:0:Path"] = Tasks,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.AddSingleton<ImprovementLiveTimes>(new GivenLiveTimes(_live));
            });
        });
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        _factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(Tasks, "Project", DefaultWorkspace.Id);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(18.1, "better", true, "Builds in coding runs: 29.4 to 18.1 minutes per card. Better. Target 20 reached.")]
    [InlineData(29.0, "no-visible-effect", false, "Builds in coding runs: 29.4 to 29 minutes per card. No visible effect. Target 20 not reached.")]
    [InlineData(40.0, "worse", false, "Builds in coding runs: 29.4 to 40 minutes per card. Worse. Target 20 not reached.")]
    public async Task The_same_loss_before_and_after_the_deploy_decides_the_outcome(double after, string outcome, bool reached, string text)
    {
        Store(FourWeeks);
        var folder = SeedCard("AGT-1");
        await Put("AGT-1", Loss, 20);
        _live["AGT-1"] = LiveAt;
        Store((8, after));

        Assert.True(Service.Run(Project));

        var row = Assert.Single(await Cards());
        Assert.Equal(("closed", outcome, reached, after), (Text(row, "state"), Text(row, "outcome"),
            row.GetProperty("targetReached").GetBoolean(), row.GetProperty("afterMinutesPerCard").GetDouble()));
        Assert.Equal((TaskStates.Completed, "Builds in coding runs", 29.4, "2026-12-10", 20.0), (Text(row, "lane"), Text(row, "label"),
            row.GetProperty("startMinutesPerCard").GetDouble(), Text(row, "startDay"), row.GetProperty("targetMinutesPerCard").GetDouble()));
        Assert.Equal(text, Assert.Single(Events(folder)).Summary);
        using var stored = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "task.json")));
        Assert.Equal(TaskStates.Completed, Text(stored.RootElement, "state"));
        Assert.Equal(outcome, Text(stored.RootElement.GetProperty("improvement").GetProperty("effect"), "outcome"));
    }

    [Fact]
    public async Task Two_cards_for_the_same_loss_name_each_other()
    {
        Store(FourWeeks);
        SeedCard("AGT-1");
        SeedCard("AGT-2");
        SeedCard("AGT-3");
        await Put("AGT-1", Loss, 20);
        await Put("AGT-2", Loss, 15);
        // Another loss on the same day does not disturb the check.
        Store((0, 29.4));
        await Put("AGT-3", "coding.tests", 1);
        _live["AGT-1"] = LiveAt;
        _live["AGT-2"] = LiveAt.AddDays(3);
        _live["AGT-3"] = LiveAt;

        Store((8, 18.1));
        Assert.True(Service.Run(Project));
        Assert.Equal(["measuring", "closed", "closed"], (await Cards()).Select(card => Text(card, "state")));
        // AGT-1 is closed now; it still counts for AGT-2.
        Store((-4, 29.0), (3, 22.0), (11, 18.0));
        Assert.True(Service.Run(Project));

        var cards = (await Cards()).ToDictionary(card => Text(card, "key")!);
        Assert.Equal(("not-attributable", "Another card for the same loss went live in the measured weeks: AGT-2."),
            (Text(cards["AGT-1"], "outcome"), Text(cards["AGT-1"], "reason")));
        Assert.Equal(("not-attributable", "Another card for the same loss went live in the measured weeks: AGT-1."),
            (Text(cards["AGT-2"], "outcome"), Text(cards["AGT-2"], "reason")));
        Assert.DoesNotContain("AGT-", Text(cards["AGT-3"], "reason"));
    }

    [Fact]
    public async Task The_value_before_is_that_of_the_deploy_day_not_the_start_value()
    {
        Store((-7, 33.0));
        SeedCard("AGT-1");
        await Put("AGT-1", Loss, 20);
        Store((0, 29.4));
        _live["AGT-1"] = LiveAt;
        Assert.Equal(JsonValueKind.Null, Assert.Single(await Cards()).GetProperty("beforeMinutesPerCard").ValueKind);

        Store((8, 18.1));
        Assert.True(Service.Run(Project));

        var row = Assert.Single(await Cards());
        Assert.Equal((33.0, 29.4, 18.1), (row.GetProperty("startMinutesPerCard").GetDouble(),
            row.GetProperty("beforeMinutesPerCard").GetDouble(), row.GetProperty("afterMinutesPerCard").GetDouble()));
    }

    [Fact]
    public async Task One_list_before_the_deploy_is_too_few()
    {
        Store((0, 29.4));
        SeedCard("AGT-1");
        await Put("AGT-1", Loss, 20);
        _live["AGT-1"] = LiveAt;
        Store((8, 18.1));

        Assert.True(Service.Run(Project));

        var row = Assert.Single(await Cards());
        Assert.Equal(("not-attributable", "Too few weeks before the deploy."), (Text(row, "outcome"), Text(row, "reason")));
    }

    [Fact]
    public async Task The_check_measures_until_the_list_of_the_eighth_day_and_closes_once()
    {
        Store(FourWeeks);
        var folder = SeedCard("AGT-1");
        await Put("AGT-1", Loss, 20);
        Assert.Equal("planned", Text(Assert.Single(await Cards()), "state"));

        _live["AGT-1"] = LiveAt;
        Store((7, 19.0));
        Assert.True(Service.Run(Project));
        var measuring = Assert.Single(await Cards());
        Assert.Equal(("measuring", null), (Text(measuring, "state"), Text(measuring, "outcome")));
        Assert.Empty(Events(folder));

        Store((8, 18.1));
        Assert.True(Service.Run(Project));
        Store((8, 50.0));
        Assert.True(Service.Run(Project));

        Assert.Equal(("closed", "better"), (Text(Assert.Single(await Cards()), "state"), Text(Assert.Single(await Cards()), "outcome")));
        Assert.Single(Events(folder));
    }

    [Fact]
    public async Task A_run_after_a_lost_card_write_stores_the_result_without_a_second_event()
    {
        Store(FourWeeks);
        var folder = SeedCard("AGT-1");
        await Put("AGT-1", Loss, 20);
        _live["AGT-1"] = LiveAt;
        Store((8, 18.1));
        // The state after a stop between the event and the card write.
        File.AppendAllText(TaskPaths.TimelineLog(folder), JsonSerializer.Serialize(new TimelineEvent
        {
            Ts = LiveAt.AddDays(8), Kind = TimelineEventKinds.ImprovementMeasured, Summary = "earlier",
        }, Json) + "\n");

        Assert.True(Service.Run(Project));

        Assert.Equal("closed", Text(Assert.Single(await Cards()), "state"));
        Assert.Equal("earlier", Assert.Single(Events(folder)).Summary);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task A_locked_list_keeps_the_check_open_until_it_can_be_read(int lockedDay)
    {
        Store(FourWeeks);
        SeedCard("AGT-1");
        await Put("AGT-1", Loss, 20);
        _live["AGT-1"] = LiveAt;
        Store((8, 18.1));
        var path = Path.Combine(_factory.Services.GetRequiredService<ImprovementLossStore>().Root, Project.Id, $"{L.AddDays(lockedDay):yyyy-MM-dd}.json");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(Service.Run(Project));
        Assert.Equal("measuring", Text(Assert.Single(await Cards()), "state"));

        Assert.True(Service.Run(Project));
        Assert.Equal("better", Text(Assert.Single(await Cards()), "outcome"));
    }

    [Fact]
    public async Task A_run_whose_event_cannot_be_written_confirms_nothing_and_is_repeated()
    {
        Store(FourWeeks);
        var folder = SeedCard("AGT-1");
        await Put("AGT-1", Loss, 20);
        _live["AGT-1"] = LiveAt;
        Store((8, 18.1));
        // A folder in place of the ledger makes the append fail.
        File.Delete(TaskPaths.TimelineLog(folder));
        Directory.CreateDirectory(TaskPaths.TimelineLog(folder));

        Assert.False(Service.Run(Project));
        Assert.Equal("measuring", Text(Assert.Single(await Cards()), "state"));

        Directory.Delete(TaskPaths.TimelineLog(folder));
        Assert.True(Service.Run(Project));
        Assert.Equal("closed", Text(Assert.Single(await Cards()), "state"));
        Assert.Single(Events(folder));
    }

    [Theory]
    [InlineData("coding.unknown", 20.0, 29.4, "Unknown lossKey 'coding.unknown'")]
    [InlineData(null, 20.0, 29.4, "Unknown lossKey ''")]
    [InlineData(Loss, null, 29.4, "zero or more")]
    [InlineData(Loss, -1.0, 29.4, "zero or more")]
    [InlineData(Loss, double.NaN, 29.4, "zero or more")]
    [InlineData(Loss, 35.0, 29.4, "newest value, 29.4 minutes per card on 2026-12-10")]
    [InlineData(Loss, 29.4, 29.4, "newest value")]
    [InlineData(Loss, 20.0, 29.4, null)]
    [InlineData(Loss, 0.0, 29.4, null)]
    [InlineData(" coding.build ", 20.0, null, null)]
    public void The_policy_accepts_a_known_loss_and_a_smaller_target(string? lossKey, double? target, double? newest, string? refusal)
    {
        var decision = ImprovementTargetPolicy.Decide(new(lossKey, target), newest is { } value ? List(L, value) : null);

        if (refusal is not null)
        {
            Assert.Null(decision.Improvement);
            Assert.Contains(refusal, decision.Refusal!.Error);
            return;
        }
        Assert.Null(decision.Refusal);
        Assert.Equal((Loss, target, newest, newest is null ? (DateOnly?)null : L), (decision.Improvement!.LossKey,
            decision.Improvement.TargetMinutesPerCard, decision.Improvement.StartMinutesPerCard, decision.Improvement.StartDay));
    }

    [Fact]
    public void A_deploy_day_without_a_list_is_not_attributable()
    {
        var effect = ImprovementEffectCalculator.Evaluate(new TaskImprovement { LossKey = Loss, TargetMinutesPerCard = 20 }, LiveAt,
            day => day == L ? null : List(day, 18.1), [])!;

        Assert.Equal(("not-attributable", "The week before the deploy has no value.", true),
            (effect.Outcome, effect.Reason, effect.TargetReached));
    }

    [Fact]
    public void A_week_with_finished_cards_and_no_losses_reaches_the_target()
    {
        var after = ImprovementLossList.Empty with { Day = L.AddDays(8), FinishedCards = 3 };
        var effect = ImprovementEffectCalculator.Evaluate(new TaskImprovement { LossKey = Loss, TargetMinutesPerCard = 20 },
            LiveAt, day => day == after.Day ? after : List(day, 29.4), [])!;

        Assert.Equal(("better", 0.0, true), (effect.Outcome, effect.AfterMinutesPerCard, effect.TargetReached));
    }

    [Fact]
    public void A_loss_without_a_row_counts_as_zero_only_when_cards_finished()
    {
        var improvement = new TaskImprovement { LossKey = Loss, TargetMinutesPerCard = 20 };
        TaskImprovementEffect Evaluate(ImprovementLossList after) => ImprovementEffectCalculator.Evaluate(improvement, LiveAt,
            day => day == L.AddDays(8) ? after : FourWeeks.Where(w => L.AddDays(w.Day) == day).Select(w => List(day, w.Value)).FirstOrDefault(), [])!;
        var other = new ImprovementLoss("coding.tests", "Tests in coding runs", "run", 1, 5, 5, 0, []);

        var gone = Evaluate(ImprovementLossList.Empty with { Day = L.AddDays(8), Losses = [other] });
        Assert.Equal(("better", 0.0, true), (gone.Outcome, gone.AfterMinutesPerCard, gone.TargetReached));
        var idle = Evaluate(ImprovementLossList.Empty with { Day = L.AddDays(8), Losses = [other with { MinutesPerCard = null }] });
        Assert.Equal(("not-attributable", null, false, "No card finished in the week after the deploy."),
            (idle.Outcome, idle.AfterMinutesPerCard, idle.TargetReached, idle.Reason));
    }

    [Theory]
    [InlineData(-7, 0, true)]
    [InlineData(-8, 23, false)]
    [InlineData(7, 23, true)]
    [InlineData(8, 0, false)]
    public void Only_cards_that_went_live_in_the_measured_weeks_disturb(int day, int hour, bool disturbs)
    {
        var effect = ImprovementEffectCalculator.Evaluate(new TaskImprovement { LossKey = Loss, TargetMinutesPerCard = 20 }, LiveAt,
            date => List(date, date > L ? 18.1 : 29.4), [new("AGT-2", LiveAt.Date.AddDays(day).AddHours(hour))])!;

        Assert.Equal(disturbs ? "not-attributable" : "better", effect.Outcome);
    }

    [Fact]
    public async Task The_routes_refuse_an_unknown_loss_a_target_without_gain_and_a_live_card()
    {
        Store(FourWeeks);
        var folder = SeedCard("AGT-1");

        var unknown = await Send(HttpMethod.Put, "AGT-1", "coding.unknown", 20, HttpStatusCode.BadRequest);
        Assert.Contains("coding.unknown", Text(unknown, "error"));
        Assert.Equal(ImprovementLossBuilder.Keys, unknown.GetProperty("knownKeys").EnumerateArray().Select(key => key.GetString()!));
        var high = await Send(HttpMethod.Put, "AGT-1", Loss, 35, HttpStatusCode.BadRequest);
        Assert.Contains("29.4", Text(high, "error"));
        await Send(HttpMethod.Put, "AGT-1", Loss, 29.4, HttpStatusCode.BadRequest);
        await Send(HttpMethod.Put, "AGT-1", Loss, null, HttpStatusCode.BadRequest);
        Assert.False(high.TryGetProperty("knownKeys", out _));
        await Send(HttpMethod.Put, "AGT-404", Loss, 20, HttpStatusCode.NotFound);

        var saved = (await Send(HttpMethod.Put, "AGT-1", Loss, 20, HttpStatusCode.OK)).GetProperty("improvement");
        Assert.Equal((29.4, "2026-12-10"), (saved.GetProperty("startMinutesPerCard").GetDouble(), Text(saved, "startDay")));
        await Send(HttpMethod.Delete, "AGT-1", null, null, HttpStatusCode.OK);
        Assert.Empty(await Cards());
        Assert.DoesNotContain("improvement", File.ReadAllText(Path.Combine(folder, "task.json")));

        await Put("AGT-1", Loss, 20);
        _live["AGT-1"] = LiveAt;
        await Send(HttpMethod.Put, "AGT-1", Loss, 10, HttpStatusCode.Conflict);
        await Send(HttpMethod.Delete, "AGT-1", null, null, HttpStatusCode.Conflict);
        Assert.Equal(20, Assert.Single(await Cards()).GetProperty("targetMinutesPerCard").GetDouble());

        using var project = await _client.GetAsync("/api/projects/Nowhere/improvements");
        Assert.Equal(HttpStatusCode.NotFound, project.StatusCode);
    }

    [Fact]
    public async Task A_create_request_carries_the_improvement_or_creates_nothing()
    {
        Store(FourWeeks);
        async Task<HttpStatusCode> Create(string title, string lossKey)
        {
            using var response = await _client.PostAsJsonAsync("/api/tasks/", new
            {
                title, watchPath = Tasks, promptMarkdown = "# Faster builds", improvement = new { lossKey, targetMinutesPerCard = 20 },
            });
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Create("Refused", "coding.unknown"));
        Assert.Equal(HttpStatusCode.OK, await Create("Faster builds", Loss));

        var row = Assert.Single(await Cards());
        Assert.Equal(("Faster builds", "planned", 29.4), (Text(row, "title"), Text(row, "state"), row.GetProperty("startMinutesPerCard").GetDouble()));
        Assert.Single(_factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobsWithArchive());
    }

    private ImprovementEffectService Service => _factory.Services.GetRequiredService<ImprovementEffectService>();

    private ProjectRecord Project => _factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("Project")!;

    private void Store(params (int Day, double Value)[] lists)
    {
        var store = _factory.Services.GetRequiredService<ImprovementLossStore>();
        foreach (var (day, value) in lists) store.Write(Project.Id, List(L.AddDays(day), value));
    }

    private static ImprovementLossList List(DateOnly day, double value) => ImprovementLossList.Empty with
    {
        Day = day,
        Losses =
        [
            new(Loss, "Builds in coding runs", "run", value, value, null, null, []),
            new("coding.tests", "Tests in coding runs", "run", 5, 5, null, null, []),
        ],
    };

    private Task Put(string card, string lossKey, double target) => Send(HttpMethod.Put, card, lossKey, target, HttpStatusCode.OK);

    private async Task<JsonElement> Send(HttpMethod method, string card, string? lossKey, double? target, HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, $"/api/tasks/{card}/improvement?project=Project");
        if (method == HttpMethod.Put) request.Content = JsonContent.Create(new { lossKey, targetMinutesPerCard = target });
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(body);
    }

    private async Task<IReadOnlyList<JsonElement>> Cards()
        => (await _client.GetFromJsonAsync<JsonElement>("/api/projects/Project/improvements")).GetProperty("cards").EnumerateArray().ToList();

    private static string? Text(JsonElement value, string name) => value.GetProperty(name).GetString();

    private static IReadOnlyList<TimelineEvent> Events(string folder) => File.ReadLines(TaskPaths.TimelineLog(folder))
        .Select(line => JsonSerializer.Deserialize<TimelineEvent>(line, Json)!)
        .Where(row => row.Kind == TimelineEventKinds.ImprovementMeasured).ToList();

    private string SeedCard(string key)
    {
        var folder = Path.Combine(Tasks, TaskStates.Completed, key);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state = TaskStates.Completed, order = 1, agent = "codex",
            createdAt = LiveAt.AddDays(-1), enteredLaneAt = LiveAt,
        }, Json));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"# {key}\n");
        File.WriteAllText(TaskPaths.TimelineLog(folder), "");
        _factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        return folder;
    }

    private sealed class GivenLiveTimes(IReadOnlyDictionary<string, DateTime> live) : ImprovementLiveTimes(null!)
    {
        public override IReadOnlyDictionary<string, DateTime> Read(string projectName) => live;
    }
}
