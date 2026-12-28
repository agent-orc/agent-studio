using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Dispatch;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5249, QD-D5 option B: fit outcomes per fit rule and provider, and the Owner decision records
/// that propose a fit table change when a rule has at least 20 finished cards on each provider and
/// their first-round acceptance differs by at least 15 points. Nothing edits the table file.
/// </summary>
public sealed class FitOutcomesTests : IDisposable
{
    private const string Project = "Fit Project";
    private static readonly DateTime December = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime January = December.AddMonths(1);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fit-outcomes-" + Guid.NewGuid().ToString("N"));
    private string Watch => Path.Combine(_root, "cards");

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static ProviderFitTable Table => new(1, "fixture.1", [
        new("frontend", new(TitleWords: ["frontend"]), "claude"),
        new("backend-infrastructure", new(TitleWords: ["backend"]), "codex"),
    ]);

    /// <summary><paramref name="accepted"/> of <paramref name="count"/> finished cards of one rule on one provider.</summary>
    private static IEnumerable<FitOutcomeCard> Cards(string rule, string provider, int count, int accepted, DateTime at,
        bool moved = false, double? points = null) =>
        Enumerable.Range(0, count).Select(index => new FitOutcomeCard($"{rule}-{provider}-{at:MMdd}-{index}", Project,
            [rule], provider, at.AddHours(index), moved, moved ? ["round-1"] : [], index < accepted,
            index < accepted ? 1 : 3, points));

    private static FitOutcomeReport Report(IEnumerable<FitOutcomeCard> cards) =>
        ProviderFitOutcomePolicy.Report(Table, cards.ToArray(), December, January);

    // ---- policy thresholds -------------------------------------------------------------------------

    [Fact]
    public void FitOutcomes_propose_at_twenty_cards_and_fifteen_points()
    {
        var proposal = Assert.Single(Report(Cards("backend-infrastructure", "claude", 20, 18, December.AddDays(1))
            .Concat(Cards("backend-infrastructure", "codex", 20, 15, December.AddDays(2)))).Proposals);
        Assert.Equal(("backend-infrastructure", "codex", "claude"), (proposal.RuleId, proposal.CurrentFit, proposal.ProposedFit));
        Assert.Equal(15.0, proposal.DifferencePoints);
        Assert.Equal((20, 18, 0.9), (proposal.Claude.Cards, proposal.Claude.FirstRoundAccepted, proposal.Claude.FirstRoundAcceptance));
        Assert.Equal((20, 15, 0.75), (proposal.Codex.Cards, proposal.Codex.FirstRoundAccepted, proposal.Codex.FirstRoundAcceptance));
        Assert.Equal("fixture.1", proposal.TableRevision);
    }

    [Fact]
    public void FitOutcomes_do_not_propose_below_twenty_cards_on_a_provider()
    {
        Assert.Empty(Report(Cards("backend-infrastructure", "claude", 19, 19, December.AddDays(1))
            .Concat(Cards("backend-infrastructure", "codex", 40, 10, December.AddDays(2)))).Proposals);
        Assert.Empty(Report(Cards("backend-infrastructure", "claude", 40, 40, December.AddDays(1))
            .Concat(Cards("backend-infrastructure", "codex", 19, 0, December.AddDays(2)))).Proposals);
    }

    [Fact]
    public void FitOutcomes_do_not_propose_below_fifteen_points()
    {
        // 90 % against 76 %: 14 points.
        Assert.Empty(Report(Cards("backend-infrastructure", "claude", 50, 45, December.AddDays(1))
            .Concat(Cards("backend-infrastructure", "codex", 50, 38, December.AddDays(3)))).Proposals);
        // 90 % against 74 %: 16 points.
        Assert.Single(Report(Cards("backend-infrastructure", "claude", 50, 45, December.AddDays(1))
            .Concat(Cards("backend-infrastructure", "codex", 50, 37, December.AddDays(3)))).Proposals);
    }

    [Fact]
    public void FitOutcomes_do_not_propose_the_fit_a_rule_already_has_or_an_unmatched_group()
    {
        var report = Report(Cards("frontend", "claude", 20, 20, December.AddDays(1))
            .Concat(Cards("frontend", "codex", 20, 5, December.AddDays(2)))
            .Concat(Cards(ProviderFitOutcomePolicy.Unmatched, "claude", 20, 20, December.AddDays(3)))
            .Concat(Cards(ProviderFitOutcomePolicy.Unmatched, "codex", 20, 0, December.AddDays(4))));
        Assert.Empty(report.Proposals);
        Assert.Contains(report.Totals, row => row.RuleId == ProviderFitOutcomePolicy.Unmatched && row.Provider == "codex");
    }

    [Fact]
    public void FitOutcomes_split_months_moved_cards_and_points()
    {
        var cards = Cards("frontend", "claude", 4, 3, December.AddDays(-3), points: 0.5)
            .Concat(Cards("frontend", "claude", 2, 1, December.AddDays(5), moved: true, points: 1.5))
            .Concat(Cards("frontend", "claude", 1, 1, January.AddDays(1)))
            .Concat([new FitOutcomeCard("none-1", Project, [], "Codex", December.AddDays(6), false, [], true, 1, null)])
            .ToArray();
        var report = ProviderFitOutcomePolicy.Report(Table, cards, December.AddMonths(-1), January);

        Assert.Equal(["2026-11", "2026-12"], report.Months.Where(row => row.RuleId == "frontend").Select(row => row.Month));
        var total = Assert.Single(report.Totals, row => row.RuleId == "frontend");
        Assert.Equal((6, 4, 0.6667), (total.All.Cards, total.All.FirstRoundAccepted, total.All.FirstRoundAcceptance));
        Assert.Equal((2, 1, 0.5), (total.Moved.Cards, total.Moved.FirstRoundAccepted, total.Moved.FirstRoundAcceptance));
        Assert.Equal((4, 3), (total.Unmoved.Cards, total.Unmoved.FirstRoundAccepted));
        Assert.Equal(1, total.Rounds);
        Assert.Equal((0.5, 6), (total.All.MedianPointsPerCard, total.All.PointsSampleCards));
        Assert.Equal(1.5, total.Moved.MedianPointsPerCard);
        Assert.Equal(1.67, total.All.MeanReviewRounds);
        var unmatched = Assert.Single(report.Totals, row => row.RuleId == ProviderFitOutcomePolicy.Unmatched);
        Assert.Equal("codex", unmatched.Provider);
        Assert.Null(unmatched.All.MedianPointsPerCard);
    }

    // ---- the join over cards, moves, round records and runs -----------------------------------------

    [Fact]
    public void FitOutcomes_source_joins_finished_cards_moves_round_records_and_runs()
    {
        Seed("frontend-card", "Frontend polish", "codex", [TaskStates.Progress, TaskStates.AutoReview, TaskStates.HumanReview]);
        Seed("backend-card", "Backend runner fix", "claude",
            [TaskStates.Progress, TaskStates.AutoReview, TaskStates.Progress, TaskStates.AutoReview, TaskStates.HumanReview]);
        Seed("concept-card", "Frontend concept", "claude", [TaskStates.Progress, TaskStates.HumanReview], mode: "concept");
        using var factory = Factory();
        var services = factory.Services;
        var decisions = services.GetRequiredService<StudioDecisionStore>();
        var round = new DistributionRound("20261203T090000Z-round", December.AddDays(2).AddHours(9), "schedule", "rules",
            DistributionRoundStatus.Applied, "rules.1", "rules", true, [], [], [], [], []);
        var recordId = decisions.Create(StudioDecisionWriter.Source("quota-distribution-round", round.Id), null, "Round", [], new(),
            StudioDecisionWriter.Step("distribution-round", round.At, "default-plan", "Round", "engine", "engine") with { DistributionRound = round })!;
        var frontend = services.GetRequiredService<TaskScannerService>().ScanAllAutomationJobsWithArchive().Single(task => task.Id == "frontend-card");
        new TimelineLog(Microsoft.Extensions.Logging.Abstractions.NullLogger<TimelineLog>.Instance).Append(frontend.FolderPath, new TimelineEvent
        {
            Ts = December.AddDays(2).AddHours(9), Kind = TimelineEventKinds.DistributionMove, Actor = "system:quota-distribution",
            Summary = "Distribution move apply", Details = new() { ["moveId"] = "move-1", ["operation"] = "apply", ["decisionRecordId"] = recordId },
        });

        var cards = services.GetRequiredService<IFitOutcomeSource>().Collect(December, January);

        Assert.Equal(2, cards.Count);
        var moved = Assert.Single(cards, card => card.Provider == "codex");
        Assert.Contains("frontend", moved.RuleIds);
        Assert.True(moved.Moved);
        Assert.Equal([round.Id], moved.RoundIds);
        Assert.True(moved.FirstRoundAccepted);
        Assert.Equal(1, moved.ReviewRounds);
        var bounced = Assert.Single(cards, card => card.Provider == "claude");
        Assert.Contains("backend-infrastructure", bounced.RuleIds);
        Assert.False(bounced.Moved);
        Assert.Empty(bounced.RoundIds);
        Assert.False(bounced.FirstRoundAccepted);
        Assert.Equal(2, bounced.ReviewRounds);
    }

    // ---- endpoint ----------------------------------------------------------------------------------

    [Fact]
    public async Task FitOutcomes_endpoint_returns_counts_and_rates_per_rule_and_provider()
    {
        var source = new FixedSource(Cards("frontend", "claude", 4, 3, December.AddDays(1))
            .Concat(Cards("frontend", "codex", 2, 1, December.AddDays(2), moved: true))
            .Concat(Cards("backend-infrastructure", "codex", 5, 5, December.AddDays(3))).ToArray());
        await using var factory = Factory(source);
        using var client = Client(factory);

        using var response = await client.GetAsync("/api/quota-distribution/fit-outcomes?from=2026-12-01&to=2027-01-01");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var totals = body.RootElement.GetProperty("totals").EnumerateArray()
            .ToDictionary(row => (row.GetProperty("ruleId").GetString(), row.GetProperty("provider").GetString()));
        Assert.Equal(3, totals.Count);
        var claude = totals[("frontend", "claude")].GetProperty("all");
        Assert.Equal(4, claude.GetProperty("cards").GetInt32());
        Assert.Equal(3, claude.GetProperty("firstRoundAccepted").GetInt32());
        Assert.Equal(0.75, claude.GetProperty("firstRoundAcceptance").GetDouble());
        var codex = totals[("frontend", "codex")];
        Assert.Equal(0.5, codex.GetProperty("all").GetProperty("firstRoundAcceptance").GetDouble());
        Assert.Equal(2, codex.GetProperty("moved").GetProperty("cards").GetInt32());
        Assert.Equal(0, codex.GetProperty("unmoved").GetProperty("cards").GetInt32());
        Assert.Equal(1, codex.GetProperty("rounds").GetInt32());
        Assert.Equal(1.0, totals[("backend-infrastructure", "codex")].GetProperty("all").GetProperty("firstRoundAcceptance").GetDouble());
        Assert.All(body.RootElement.GetProperty("months").EnumerateArray(), row => Assert.Equal("2026-12", row.GetProperty("month").GetString()));
        Assert.Empty(body.RootElement.GetProperty("proposals").EnumerateArray());
        Assert.Equal((December, January), source.Requests.Single());

        using var reversed = await client.GetAsync("/api/quota-distribution/fit-outcomes?from=2027-01-01&to=2026-12-01");
        Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
        using var invalid = await client.GetAsync("/api/quota-distribution/fit-outcomes?from=yesterday");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    // ---- proposals ---------------------------------------------------------------------------------

    [Fact]
    [Trait("Category", "Guard")]
    public void FitOutcomes_proposal_creates_a_decision_record_and_changes_no_file()
    {
        var table = Path.Combine(RepositoryRoot.Find(), FitOutcomeService.TablePath);
        var before = SHA256.HashData(File.ReadAllBytes(table));
        var written = File.GetLastWriteTimeUtc(table);
        var source = new FixedSource(Cards("backend-infrastructure", "claude", 20, 18, December.AddDays(1))
            .Concat(Cards("backend-infrastructure", "codex", 20, 15, December.AddDays(2))).ToArray());
        using var factory = Factory(source, new DateTimeOffset(January.AddDays(4)));
        var services = factory.Services;
        var outcomes = services.GetRequiredService<FitOutcomeService>();
        var revision = services.GetRequiredService<ProviderFitRegistry>().Table.Revision;
        var tasksBefore = services.GetRequiredService<TaskScannerService>().ScanAllAutomationJobsWithArchive().Count;

        var id = Assert.Single(outcomes.ProposeDue());

        var record = services.GetRequiredService<StudioDecisionStore>().Read(id)!;
        Assert.Equal(StudioDecisionStatuses.Open, record.Status);
        var proposal = record.Timeline[0].FitProposal!;
        Assert.Equal(("backend-infrastructure", "codex", "claude"), (proposal.RuleId, proposal.CurrentFit, proposal.ProposedFit));
        Assert.Equal((December, January), (proposal.From, proposal.To));
        Assert.Equal(revision, proposal.TableRevision);
        Assert.Equal((20, 18, 20, 15), (proposal.Claude.Cards, proposal.Claude.FirstRoundAccepted, proposal.Codex.Cards, proposal.Codex.FirstRoundAccepted));
        Assert.Contains("18 of 20", record.Reasons);
        Assert.Contains("15.0 points", record.Reasons);
        Assert.Equal(["accept", "decline"], record.Options.Select(option => option.Id));
        // A second pass and a restarted pass of the same month find the open record.
        Assert.Empty(outcomes.ProposeDue());
        Assert.Equal([id], outcomes.Propose(December));

        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(table)));
        Assert.Equal(written, File.GetLastWriteTimeUtc(table));
        Assert.Equal(revision, services.GetRequiredService<ProviderFitRegistry>().Table.Revision);
        Assert.Equal(tasksBefore, services.GetRequiredService<TaskScannerService>().ScanAllAutomationJobsWithArchive().Count);
    }

    [Fact]
    public void FitOutcomes_open_no_record_below_the_thresholds()
    {
        var source = new FixedSource(Cards("backend-infrastructure", "claude", 19, 19, December.AddDays(1))
            .Concat(Cards("backend-infrastructure", "codex", 20, 0, December.AddDays(2))).ToArray());
        using var factory = Factory(source, new DateTimeOffset(January.AddDays(4)));
        var outcomes = factory.Services.GetRequiredService<FitOutcomeService>();

        Assert.Empty(outcomes.ProposeDue());
        var revision = factory.Services.GetRequiredService<ProviderFitRegistry>().Table.Revision;
        Assert.Null(factory.Services.GetRequiredService<StudioDecisionStore>().FindId(
            StudioDecisionWriter.Source(FitOutcomeService.DecisionKind, "backend-infrastructure", "2026-12", revision)));
    }

    [Fact]
    public void FitOutcomes_owner_acceptance_creates_one_card_that_edits_the_table()
    {
        var source = new FixedSource(Cards("backend-infrastructure", "claude", 20, 18, December.AddDays(1))
            .Concat(Cards("backend-infrastructure", "codex", 20, 15, December.AddDays(2)))
            .Concat(Cards("frontend", "claude", 20, 0, December.AddDays(3)))
            .Concat(Cards("frontend", "codex", 20, 20, December.AddDays(4))).ToArray());
        using var factory = Factory(source, new DateTimeOffset(January.AddDays(4)));
        var services = factory.Services;
        var outcomes = services.GetRequiredService<FitOutcomeService>();
        var ids = outcomes.Propose(December);
        Assert.Equal(2, ids.Count);
        var decisions = services.GetRequiredService<StudioDecisionStore>();
        var backend = ids.Single(id => decisions.Read(id)!.Timeline[0].FitProposal!.RuleId == "backend-infrastructure");
        var frontend = ids.Single(id => id != backend);

        Assert.Equal("project-not-found", outcomes.Accept(backend, "Unknown", "owner-1").Error);
        var accepted = outcomes.Accept(backend, Project, "owner-1");
        Assert.Null(accepted.Error);
        Assert.Equal(StudioDecisionStatuses.Decided, accepted.Record!.Status);
        Assert.Equal("accept", accepted.Record.Choice);
        Assert.Contains(accepted.CardKey!, accepted.Record.Places.CardKeys);
        Assert.Equal("owner", accepted.Record.Timeline[^1].Deciders[0].Kind);
        var card = services.GetRequiredService<TaskScannerService>().ScanAllAutomationJobsWithArchive()
            .Single(task => (task.Key ?? task.TaskKey) == accepted.CardKey);
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Equal(TaskModes.Coding, card.Mode);
        Assert.StartsWith(FitOutcomeService.CreationSourcePrefix + backend, card.CreationSource);
        Assert.Contains(FitOutcomeService.TablePath, File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md")));

        // A repeated acceptance returns the same card; a declined proposal cannot be accepted afterwards.
        Assert.Equal(accepted.CardKey, outcomes.Accept(backend, Project, "owner-1").CardKey);
        Assert.Single(services.GetRequiredService<TaskScannerService>().ScanAllAutomationJobsWithArchive(),
            task => task.CreationSource?.StartsWith(FitOutcomeService.CreationSourcePrefix, StringComparison.Ordinal) == true);
        var declined = outcomes.Decline(frontend, "owner-1", "Not yet.");
        Assert.Equal(("decline", "Not yet."), (declined.Record!.Choice, declined.Record.Reasons));
        Assert.Equal("proposal-decided", outcomes.Accept(frontend, Project, "owner-1").Error);
        Assert.Equal("proposal-not-found", outcomes.Accept("DEC-INST-999", Project, "owner-1").Error);
    }

    [Fact]
    public async Task FitOutcomes_proposal_answers_are_refused_without_the_owner()
    {
        await using var factory = Factory(new FixedSource([]));
        using var client = Client(factory);

        using var response = await client.PostAsync("/api/quota-distribution/fit-proposals/DEC-INST-1/accept",
            new StringContent("""{"project":"Fit Project"}""", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---- fixtures ----------------------------------------------------------------------------------

    private sealed class FixedSource(IReadOnlyList<FitOutcomeCard> cards) : IFitOutcomeSource
    {
        public List<(DateTime From, DateTime To)> Requests { get; } = [];

        public IReadOnlyList<FitOutcomeCard> Collect(DateTime from, DateTime to)
        {
            Requests.Add((from, to));
            return cards;
        }
    }

    private WebApplicationFactory<Program> Factory(IFitOutcomeSource? source = null, DateTimeOffset? now = null)
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, state));
        var clock = new FakeTimeProvider(now ?? new DateTimeOffset(January.AddDays(10)));
        return new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = Watch,
                ["WatchPaths:0:RootPath"] = Watch,
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                if (source is null) return;
                services.RemoveAll<IFitOutcomeSource>();
                services.AddSingleton(source);
            });
        });
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    /// <summary>
    /// A finished card of December: one run on <paramref name="cli"/> and the lane path from Ready
    /// through <paramref name="lanes"/> to Completed, one hour per lane.
    /// </summary>
    private void Seed(string slug, string title, string cli, IReadOnlyList<string> lanes, string mode = "coding")
    {
        var created = December.AddDays(2);
        var completed = created.AddHours(lanes.Count + 1);
        var dir = Path.Combine(Watch, TaskStates.Completed, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(new
        {
            id = slug, title, state = TaskStates.Completed, order = 1, agent = cli, mode,
            createdAt = created, enteredLaneAt = completed,
        }));
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {title}\n");
        var timeline = new TimelineLog(Microsoft.Extensions.Logging.Abstractions.NullLogger<TimelineLog>.Instance);
        timeline.Append(dir, new TimelineEvent
        {
            Ts = created, Kind = TimelineEventKinds.PromptCreated, Actor = TimelineActors.System, Summary = "created",
            Details = new() { ["targetState"] = TaskStates.Ready },
        });
        var path = new[] { TaskStates.Ready }.Concat(lanes).Append(TaskStates.Completed).ToArray();
        for (var index = 1; index < path.Length; index++)
            timeline.Append(dir, new TimelineEvent
            {
                Ts = created.AddHours(index), Kind = TimelineEventKinds.LaneChanged, Actor = TimelineActors.System,
                Summary = $"{path[index - 1]} -> {path[index]}",
                Details = new() { ["from"] = path[index - 1], ["to"] = path[index] },
            });
        var start = created.AddHours(1);
        File.AppendAllText(Path.Combine(dir, "logs", "session-events.jsonl"),
            JsonSerializer.Serialize(new SessionEvent { Ts = start, Kind = "start", Cli = cli, Resumed = false }) + Environment.NewLine);
        File.AppendAllLines(Path.Combine(dir, "logs", "cli-output.log"), [
            FormattableString.Invariant($"[{start.AddSeconds(1):yyyy-MM-ddTHH:mm:ss.fffZ}] [system] [taskboard] Started {cli} CLI (PID 1234)"),
            FormattableString.Invariant($"[{start.AddMinutes(30):yyyy-MM-ddTHH:mm:ss.fffZ}] [system] [taskboard] {cli} CLI exited: status=completed, exitCode=0, duration=1799.0s"),
        ]);
    }
}
