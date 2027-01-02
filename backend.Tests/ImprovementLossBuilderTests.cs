using AgentStudio.Improvements;
using AgentStudio.Projects;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>The pure list "where the time goes": fixed table, order, minutes per card, change and examples.</summary>
public sealed class ImprovementLossBuilderTests
{
    private static readonly DateOnly Day = new(2026, 12, 27);
    private static readonly DateTime Until = new(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Since = Until.AddDays(-7);

    [Fact]
    [Trait("Category", "Guard")]
    public void The_documented_table_of_losses_is_the_fixed_table()
    {
        var page = File.ReadAllText(Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "docs/operations/improvements.md"));
        var section = page.Split("\n## Table of losses")[1].Split("\n## ")[0];
        var documented = section.Split('\n')
            .Where(line => line.StartsWith('|'))
            .Skip(2) // header and separator
            .Select(line => line.Split('|').Select(cell => cell.Trim()).ToArray())
            .Select(cells => (Key: cells[1], Label: cells[2], Group: cells[3]));

        Assert.Equal(
            ImprovementLossBuilder.Table.Select(loss => (Key: $"`{loss.Key}`", loss.Label, loss.Group)).OrderBy(row => row.Key, StringComparer.Ordinal),
            documented.OrderBy(row => row.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void The_list_is_sorted_by_hours_with_minutes_per_finished_card()
    {
        var list = Build(Week());

        Assert.Equal(
        [
            ("wait.coding-slot", "wait", 15.0, 90.0),
            ("coding.build", "run", 10.0, 60.0),
            ("coding.model", "run", 5.0, 30.0),
        ], list.Losses.Select(l => (l.Key, l.Group, l.Hours, l.MinutesPerCard!.Value)));
        Assert.All(list.Losses, l => Assert.Null(l.MinutesPerCardBefore));
        Assert.All(list.Losses, l => Assert.Null(l.ChangePercent));
        Assert.Equal(Day, list.Day);
        Assert.Equal(10, list.FinishedCards);
        Assert.Equal("Extra rounds are part of the coding hours above.", list.OverlapNote);
    }

    [Fact]
    public void The_change_compares_minutes_per_card_with_the_week_before()
    {
        var before = Input(10, coding: [(RunTimeCategories.Build, 72_000), (RunTimeCategories.Tests, 3_600)]);

        var list = Build(Week(), before);

        var build = Loss(list, "coding.build");
        Assert.Equal((120.0, -50.0), (build.MinutesPerCardBefore, build.ChangePercent));
        // New this week: a change from zero has no percentage.
        var model = Loss(list, "coding.model");
        Assert.Equal((0.0, (double?)null), (model.MinutesPerCardBefore, model.ChangePercent));
        // Gone this week: the row stays, because one of the two weeks has hours.
        var tests = Loss(list, "coding.tests");
        Assert.Equal((0.0, 0.0, -100.0), (tests.Hours, tests.MinutesPerCard, tests.ChangePercent));
        Assert.DoesNotContain(list.Losses, l => l.Key == "coding.e2e");
    }

    [Fact]
    public void Without_a_finished_card_minutes_are_null_and_the_order_stays()
    {
        var list = Build(Week(cards: 0), Week());

        Assert.Equal(0, list.FinishedCards);
        Assert.Equal(["wait.coding-slot", "coding.build", "coding.model"], list.Losses.Select(l => l.Key));
        Assert.All(list.Losses, l => Assert.Null(l.MinutesPerCard));
        Assert.All(list.Losses, l => Assert.Null(l.ChangePercent));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_source_reaches_its_row_and_human_and_dependency_waits_stay_out()
    {
        var input = Input(1,
            coding:
            [
                (RunTimeCategories.Build, 1_000), (RunTimeCategories.Tests, 1_100), (RunTimeCategories.EndToEnd, 1_200),
                (RunTimeCategories.LintGuards, 1_300), (RunTimeCategories.Other, 1_400), (RunTimeCategories.Model, 1_500),
            ],
            review:
            [
                (RunTimeCategories.Build, 1_600), (RunTimeCategories.Tests, 1_700),
                (RunTimeCategories.LintGuards, 100), (RunTimeCategories.EndToEnd, 200), (RunTimeCategories.Other, 300),
                (RunTimeCategories.Preparation, 400), (RunTimeCategories.Model, 800),
            ],
            segments:
            [
                Segment("AGT-1", "resourceWait", 1_900, resource: "codingSlot"),
                Segment("AGT-1", "resourceWait", 2_000, resource: "reviewSlot"),
                Segment("AGT-1", "resourceWait", 2_100, resource: "integrationLane"),
                Segment("AGT-1", "resourceWait", 50_000, resource: "gateHost"),
                Segment("AGT-1", "systemHold", 1_200, kind: "causeBreaker"),
                Segment("AGT-1", "systemHold", 1_000, kind: "machineTail"),
                Segment("AGT-1", "active", 2_500, step: "codingNoDelivery"),
                Segment("AGT-1", "humanWait", 7_200, kind: "humanReview"),
                Segment("AGT-1", "dependencyWait", 3_600),
            ],
            rounds:
            [
                new(TimelineEventKinds.IntegrationRecoveryQueued, "AGT-1", 2_300),
                new(TimelineEventKinds.QualityLoopReopened, "AGT-1", 2_400),
            ]);

        var list = Build(input);

        Assert.Equal(
        [
            "rework.no-delivery", "rework.findings", "rework.conflict", "wait.system-hold", "wait.integration-lane",
            "wait.review-slot", "wait.coding-slot", "review.other", "review.tests", "review.build",
            "coding.model", "coding.other", "coding.lint", "coding.e2e", "coding.tests", "coding.build",
        ], list.Losses.Select(l => l.Key));
        Assert.Equal(30.0, Loss(list, "review.other").MinutesPerCard);
        Assert.Equal(new ImprovementExcludedHours(2, 1), list.ExcludedHours);
        Assert.All(list.Losses, l => Assert.Equal(l.Group == "run" ? [] : ["AGT-1"], l.Examples));
        // The published table names exactly these rows.
        var page = File.ReadAllLines(Path.Combine(AgentStudio.TestSupport.RepositoryRoot.Find(), "docs/operations/improvements.md"));
        var published = page.Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .Where(cells => cells.Length == 6 && cells[3] is ("run" or "wait" or "rework"))
            .Select(cells => (cells[1].Trim('`'), cells[2], cells[3]));
        Assert.Equal(published.Order(), list.Losses.Select(l => (l.Key, l.Label, l.Group)).Order());
    }

    [Fact]
    public void Examples_name_the_three_cards_with_the_largest_share()
    {
        var list = Build(Input(4, segments:
        [
            Segment("AGT-1", "resourceWait", 100, resource: "reviewSlot"),
            Segment("AGT-2", "resourceWait", 300, resource: "reviewSlot"),
            Segment("AGT-3", "resourceWait", 200, resource: "reviewSlot"),
            Segment("AGT-4", "resourceWait", 150, resource: "reviewSlot"),
            Segment("AGT-4", "resourceWait", 250, resource: "reviewSlot"),
        ]));

        Assert.Equal(["AGT-4", "AGT-2", "AGT-3"], Loss(list, "wait.review-slot").Examples);
    }

    [Fact]
    public void A_coding_attempt_after_a_queued_integration_recovery_is_a_conflict_round()
    {
        var start = Since.AddDays(1);
        var rounds = ImprovementExtraRounds.Find(
            [Attempt("AGT-7", "a1", start, 3_600), Attempt("AGT-7", "a2", start.AddHours(3), 1_800)],
            Since, Until, _ => [Event(TimelineEventKinds.IntegrationRecoveryQueued, start.AddHours(2))]);

        var loss = Loss(Build(Input(10, rounds: rounds)), "rework.conflict");

        Assert.Equal(("rework", 0.5), (loss.Group, loss.Hours));
        Assert.Equal(["AGT-7"], loss.Examples);
    }

    [Fact]
    public void An_attempt_counts_once_for_each_kind_of_event_since_its_previous_attempt()
    {
        var start = Since.AddHours(1);
        var rounds = ImprovementExtraRounds.Find(
            [
                // Before the window: only a bound for the next attempt.
                Attempt("AGT-1", "a0", Since.AddHours(-1), 10),
                Attempt("AGT-1", "a1", start, 20),
                Attempt("AGT-1", "a2", start.AddHours(2), 30),
                // No event since a2, for example after a lost lease.
                Attempt("AGT-1", "a3", start.AddHours(3), 40),
                // Outside the coding composition, so also outside the rework rows.
                Attempt("AGT-1", "a4", start.AddHours(5), 50) with { HasCommandEvents = false },
                Attempt("AGT-1", "a5", Until, 60),
                Attempt("AGT-1", "r1", start.AddHours(2), 70) with { Kind = RunTimeAttemptKinds.Review },
            ],
            Since, Until, _ =>
            [
                Event(TimelineEventKinds.QualityLoopReopened, Since.AddHours(-2)),
                Event(TimelineEventKinds.IntegrationRecoveryQueued, start.AddMinutes(30)),
                Event(TimelineEventKinds.QualityLoopReopened, start.AddMinutes(60)),
                Event(TimelineEventKinds.IntegrationRecoveryQueued, start.AddMinutes(90)),
                Event(TimelineEventKinds.LaneChanged, start.AddMinutes(150)),
                Event(TimelineEventKinds.IntegrationRecoveryQueued, start.AddHours(4)),
                Event(TimelineEventKinds.IntegrationRecoveryQueued, Until.AddMinutes(-1)),
            ]);

        Assert.Equal(
        [
            new ImprovementExtraRound(TimelineEventKinds.IntegrationRecoveryQueued, "AGT-1", 30),
            new ImprovementExtraRound(TimelineEventKinds.QualityLoopReopened, "AGT-1", 30),
        ], rounds);
    }

    // ---- fixture ----

    private static ImprovementLossInput Week(int cards = 10) => Input(cards,
        coding: [(RunTimeCategories.Build, 36_000), (RunTimeCategories.Model, 18_000)],
        segments: [Segment("AGT-1", "resourceWait", 54_000, resource: "codingSlot")]);

    private static ImprovementLossList Build(ImprovementLossInput current, ImprovementLossInput? before = null)
        => ImprovementLossBuilder.Build(Day, current, before);

    private static ImprovementLoss Loss(ImprovementLossList list, string key) => Assert.Single(list.Losses, l => l.Key == key);

    /// <summary>The reports as their own aggregations build them from segments and stored breakdowns.</summary>
    private static ImprovementLossInput Input(int cards,
        (string Category, double Seconds)[]? coding = null,
        (string Category, double Seconds)[]? review = null,
        (string Card, FlowSegment Segment)[]? segments = null,
        IReadOnlyList<ImprovementExtraRound>? rounds = null)
    {
        var tasks = (segments ?? []).GroupBy(s => s.Card).Select(g => Row(g.Key, g.Select(s => s.Segment).ToList())).ToList();
        var cycle = new ProjectCycleTimeResponse("Demo", "PROJ-001", "AGT", "7d", Until, Since,
            new ProjectCycleTimeCoverage(cards, cards, cards, 0, 0, 0, 0, 0), [], [],
            CycleTimeTransitionAggregation.Build(tasks), tasks)
        {
            Flow = FlowAggregates.BuildTotals(tasks),
            Steps = FlowAggregates.BuildDimensions(tasks, "active"),
            Resources = FlowAggregates.BuildDimensions(tasks, "resourceWait"),
            Holds = FlowAggregates.BuildDimensions(tasks, "systemHold"),
        };
        var rows = new List<RunTimeBreakdown>();
        foreach (var (kind, categories) in new[] { (RunTimeAttemptKinds.Coding, coding), (RunTimeAttemptKinds.Review, review) })
            if (categories is not null)
                rows.Add(Attempt("AGT-1", kind, Since, categories.Sum(c => c.Seconds)) with
                {
                    Kind = kind, Categories = categories.ToDictionary(c => c.Category, c => c.Seconds),
                });
        return new ImprovementLossInput(cycle, RunTimeReport.Build("Demo", "7d", Until, Since, Until, rows), rounds ?? []);
    }

    private static TaskCycleTime Row(string key, IReadOnlyList<FlowSegment> segments) => new(
        key, key, key, TaskStates.Completed, "/tasks", Since, Since, Until.AddHours(-1), "ledger", new CycleTimeStageSeconds(),
        0, 0, 0, 1, 0, 0, 0, null, null, [], 0, [])
    {
        Flow = new FlowEpisode(Since, Until.AddHours(-1), null, segments, 0, 0, []),
    };

    private static (string, FlowSegment) Segment(string card, string @class, double seconds,
        string? step = null, string? resource = null, string? kind = null)
        => (card, new FlowSegment(@class, step, resource, kind, Since, Since.AddSeconds(seconds), seconds));

    private static RunTimeBreakdown Attempt(string card, string id, DateTime start, double seconds) => new()
    {
        Kind = RunTimeAttemptKinds.Coding, AttemptId = id, TaskKey = card, WatchPath = "/tasks",
        StartedAt = start, WallSeconds = seconds, HasCommandEvents = true,
    };

    private static TimelineEvent Event(string kind, DateTime at) => new() { Kind = kind, Ts = at };
}
