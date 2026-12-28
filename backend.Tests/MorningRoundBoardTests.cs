using AgentStudio.MorningRound;
using Xunit;

// clock-independent: the builders compute for the fixed moment of a RoundClock and read no other clock.
namespace AgentStudio.Tests;

/// <summary>AGT-5603: every widget, key figure and comparison of the board, computed from given facts.</summary>
public sealed class MorningRoundBoardTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc);
    private static readonly RoundClock Clock = new(Now, TimeZoneInfo.Utc);
    private const string Unread = "The source could not be read.";

    private static RoundReading<T> Has<T>(T facts) where T : class => new(Now, facts, null);
    private static RoundReading<T> None<T>() where T : class => new(Now, null, Unread);

    internal static readonly RoundBoardFacts Empty = new(None<QuestionFacts>(), None<GoalFacts>(), None<DeployFacts>(), None<ReleaseFacts>(),
        None<NextReleaseFacts>(), None<SystemFacts>(), None<HostFacts>(), None<CheckFacts>(), None<BugFacts>(), None<TestRunFacts>(),
        None<TestCountFacts>(), None<QueueFacts>(), None<ReviewWaitFacts>(), None<QuotaFacts>(), None<QuotaSplitFacts>(), None<StaffFacts>());

    private static RoundBoardInput Input(RoundBoardFacts facts, RoundFigureDay? yesterday = null, RoundFigureDay? lastWeek = null, params ExpiredQuota[] expired)
        => new("PROJ-1", Clock, facts, yesterday, lastWeek, expired);

    private static RoundFigureDay Day(params (string Key, double Value)[] values)
        => new(1, new(2026, 12, 27), values.ToDictionary(row => row.Key, row => row.Value), []);

    private static T Chart<T>(RoundRoleBoard board, string id) where T : RoundChart
    {
        var widget = board.Widgets.Single(widget => widget.Id == id);
        Assert.Equal((RoundWidgetStates.Ready, null), (widget.State, widget.Reason));
        return Assert.IsType<T>(widget.Chart);
    }

    private static string Reason(RoundRoleBoard board, string id)
    {
        var widget = board.Widgets.Single(widget => widget.Id == id);
        Assert.Equal(RoundWidgetStates.NotMeasured, widget.State);
        Assert.Null(widget.Chart);
        Assert.Equal("–", widget.Headline.Value);
        return widget.Reason!;
    }

    private static (string, double)[] Points(IEnumerable<RoundPoint> points) => [.. points.Select(point => (point.Label, point.Value))];
    private static string[] Values(RoundRoleBoard board, string label) => [.. board.Comparison.Rows.Single(row => row.Label == label).Values];
    private static string Judgement(RoundRoleBoard board, string label) => board.Comparison.Rows.Single(row => row.Label == label).Judgement;

    [Fact]
    public void Without_facts_every_role_has_its_widgets_not_measured_and_no_invented_figure()
    {
        var boards = Boards(Input(Empty));
        foreach (var (role, board) in RoundWidgetCatalog.Roles.Zip(boards))
        {
            Assert.Equal(role.Widgets.Select(widget => widget.Id), board.Widgets.Select(widget => widget.Id));
            foreach (var widget in board.Widgets) Assert.Equal(Unread, Reason(board, widget.Id));
            Assert.Equal(3, board.Key.Count);
            Assert.All(board.Key, figure => Assert.Equal(("–", Unread), (figure.Value, figure.Compare)));
            Assert.Equal(3, board.Comparison.Columns.Count);
            Assert.InRange(board.Comparison.Rows.Count, 3, 5);
            Assert.All(board.Comparison.Rows, row => Assert.Equal(["–", "–", "–", "same"], [.. row.Values, row.Judgement]));
        }
    }

    private static RoundRoleBoard[] Boards(RoundBoardInput input) => [ChiefOfStaffBoard.Build(input), ReleaseManagerBoard.Build(input),
        HostingBoard.Build(input), QualityLeadBoard.Build(input), ReviewLeadBoard.Build(input), CostControllerBoard.Build(input)];

    [Fact]
    public void The_catalogue_has_the_ordered_widgets_and_every_route_names_the_project()
    {
        Assert.Equal(["chief-of-staff", "release-manager", "deployment-hosting", "quality-lead", "review-lead", "cost-controller"],
            RoundWidgetCatalog.Roles.Select(role => role.RoleId));
        Assert.Equal(["decision-clock", "release-check", "goals-state", "cards-per-deploy", "switch-time", "next-release", "server-disk",
                "server-load", "spare-capacity", "test-grid", "flaky-runs", "pass-rate", "open-bugs", "review-queue", "time-per-card",
                "queue-trend", "week-quota", "quota-split", "unused-quota"],
            RoundWidgetCatalog.Roles.SelectMany(role => role.Widgets).Select(widget => widget.Id));
        Assert.All(RoundWidgetCatalog.Roles, role => Assert.Equal(role.RoleId == "quality-lead" ? 4 : 3, RoundChoicePolicy.Default(role).Report.Count));
        Assert.Equal("/projects/PROJ-1/deploy", ReleaseManagerBoard.Build(Input(Empty)).Widgets[0].Source.Route);
    }

    [Fact]
    public void Chief_of_staff_shows_what_is_due_and_judges_a_shorter_list_as_good()
    {
        WaitingQuestion Asked(string key, double hours, DateTime? due) => new(key, key + "?", Now.AddHours(-hours), due);
        var board = ChiefOfStaffBoard.Build(Input(Empty with
        {
            Questions = Has(new QuestionFacts([Asked("A-1", 5, Now.AddHours(6)), Asked("A-2", 30, Now.AddHours(2)), Asked("A-3", 1, Now.AddDays(1)),
                Asked("A-4", 1, Now.AddDays(-1)), Asked("A-5", 1, null)], 0)),
            Goals = Has(new GoalFacts(["achieved", "running", "active", "healthy", "stalled", "at-risk", "draft", "paused"])),
        }, Day((RoundFigureKeys.OpenQuestions, 7), (RoundFigureKeys.GoalsOnCourse, 4)), Day((RoundFigureKeys.OpenQuestions, 2))));

        Assert.Equal(new("5", "open questions", "oldest 1 day", "watch"), board.Key[0]);
        Assert.Equal(new("2", "answers due today", "1 overdue", "worse"), board.Key[1]);
        var clock = Chart<RoundDeadlinesChart>(board, "decision-clock");
        Assert.Equal((Now.Date, Now.Date.AddDays(1)), (clock.FromUtc, clock.ToUtc));
        Assert.Equal([("A-2", "A-2?"), ("A-1", "A-1?")], clock.Points.Select(point => (point.Label, point.Words)));
        Assert.Equal("1 answer is due tomorrow", clock.After);
        Assert.Equal([("Reached", 1d, "good"), ("On course", 3d, "data"), ("Watch", 2d, "watch")],
            Chart<RoundPartsChart>(board, "goals-state").Parts.Select(part => (part.Label, part.Value, part.Tone)));
        Assert.Equal(["5", "7", "2"], Values(board, "Open questions"));
        Assert.Equal("good", Judgement(board, "Open questions"));
        Assert.Equal(["3", "4", "–"], Values(board, "Goals on course"));
        Assert.Equal("worse", Judgement(board, "Goals on course"));
    }

    [Fact]
    public void Chief_of_staff_has_no_goals_widget_without_a_goal_and_an_empty_day_is_a_value()
    {
        var board = ChiefOfStaffBoard.Build(Input(Empty with { Questions = Has(new QuestionFacts([], 0)), Goals = Has(new GoalFacts(["draft"])) }));
        Assert.Equal(new("0", "answers due today", "none overdue", "good"), board.Key[1]);
        Assert.Equal("No answer is due tomorrow", Chart<RoundDeadlinesChart>(board, "decision-clock").After);
        Assert.Contains("no goal", Reason(board, "goals-state"));
    }

    [Fact]
    public void The_release_check_says_for_each_point_whether_it_is_in_order_or_not_measured()
    {
        RoundRoleBoard Board(WaitingRelease? release) => ChiefOfStaffBoard.Build(Input(Empty with { Release = Has(new ReleaseFacts(release)) }));

        var waiting = Board(new("1.4", true, "Release 1.3", true, null));
        Assert.Equal([("Checks", "Green", "good"), ("Way back", "Release 1.3", "good"), ("Data format", "Not measured", "watch"), ("Sign-in", "Not measured", "watch")],
            Chart<RoundListChart>(waiting, "release-check").Rows.Select(row => (row.Label, row.Words, row.Tone)));
        Assert.Equal(new("2 of 4", "points in order for 1.4", "not measured: data format, sign-in", "watch"), waiting.Widgets[1].Headline);
        Assert.Equal("worse", Board(new("1.4", false, null, null, true)).Widgets[1].Headline.Judgement);
        var none = Board(null);
        Assert.Empty(Chart<RoundListChart>(none, "release-check").Rows);
        Assert.Equal("no release waits", none.Widgets[1].Headline.Words);
    }

    private static DeployRun Deploy(double daysAgo, double minutes, int? cards, bool succeeded = true, bool production = true)
        => new(production ? "production" : "staging", production, succeeded, Now.AddDays(-daysAgo), Now.AddDays(-daysAgo), Now.AddDays(-daysAgo).AddMinutes(minutes), cards);

    [Fact]
    public void Release_manager_shows_the_last_seven_production_deploys_and_compares_the_last_three()
    {
        DeployRun[] runs = [Deploy(1, 6.04, 3), Deploy(1.5, 9, 2, succeeded: false), Deploy(2, 4, 5), Deploy(2.5, 1, 9, production: false),
            .. Enumerable.Range(3, 8).Select(day => Deploy(day, day, day))];
        var board = ReleaseManagerBoard.Build(Input(Empty with { Deploys = Has(new DeployFacts(runs)) }));

        Assert.Equal(new("9", "deploys in 7 days", "1 failed", "watch"), board.Key[0]);
        Assert.Equal(new("3", "cards in the last deploy", "on average 5 before", "same"), board.Key[1]);
        Assert.Equal(new("6 min", "to switch in the last deploy", "goal 5 min", "watch"), board.Key[2]);
        var cards = Chart<RoundColumnsChart>(board, "cards-per-deploy");
        Assert.Equal([7, 6, 5, 4, 3, 5, 3], cards.Points.Select(point => point.Value));
        Assert.Equal([null, null, null, null, null, null, true], cards.Points.Select(point => point.Highlighted));
        Assert.Equal("27 Dec 09:06", cards.Points[^1].Label);
        var minutes = Chart<RoundColumnsChart>(board, "switch-time");
        Assert.Equal((new("Goal", 5), 6d, 7), (minutes.Goal!, minutes.Points[^1].Value, minutes.Points.Count));
        Assert.Equal(["27 Dec 09:06", "26 Dec 21:09", "26 Dec 09:04"], board.Comparison.Columns);
        Assert.Equal(["Succeeded", "Failed", "Succeeded"], Values(board, "Result"));
        Assert.Equal(["6", "9", "4"], Values(board, "Minutes to switch"));
        Assert.Equal(("good", "good", "same"), (Judgement(board, "Result"), Judgement(board, "Minutes to switch"), Judgement(board, "Cards")));
    }

    [Fact]
    public void A_project_without_a_finished_deploy_has_a_count_of_zero_but_no_last_deploy()
    {
        var board = ReleaseManagerBoard.Build(Input(Empty with { Deploys = Has(new DeployFacts([])) }));
        Assert.Equal(new("0", "deploys in 7 days", "no deploy finished", "same"), board.Key[0]);
        Assert.Equal("–", board.Key[1].Value);
        Assert.Equal("No finished deploy is stored.", Reason(board, "cards-per-deploy"));
        Assert.Equal("No finished deploy is stored.", Reason(board, "switch-time"));
        Assert.Equal(["–", "–", "–"], board.Comparison.Columns);
    }

    [Fact]
    public void The_next_release_counts_its_cards_by_class_and_a_change_that_needs_care_wins()
    {
        var board = ReleaseManagerBoard.Build(Input(Empty with
        {
            NextRelease = Has(new NextReleaseFacts([new(true, []), new(false, ["Interface only"]), new(false, []), new(false, null), new(false, null),
                new(true, ["Changes start-up", "Changes stored data"])])),
        }));
        Assert.Equal([("Quick change", 1d, "good"), ("Interface only", 1d, "good"), ("Other change", 1d, "data"), ("Changes stored data", 1d, "watch"), ("Not classified", 2d, "quiet")],
            Chart<RoundPartsChart>(board, "next-release").Parts.Select(part => (part.Label, part.Value, part.Tone)));
        Assert.Equal(new("6", "cards wait for the next deploy", "1 card needs care", "watch"), board.Widgets[2].Headline);
    }

    private static HostSeries Host(string name, params (double HoursAgo, double? Cpu, double? Disk)[] samples)
        => new(name, [.. samples.OrderByDescending(sample => sample.HoursAgo).Select(sample => new HostSample(Now.AddHours(-sample.HoursAgo), sample.Cpu, sample.Disk))]);

    [Fact]
    public void Hosting_shows_the_disks_with_the_mark_of_the_night_and_the_busiest_server()
    {
        var board = HostingBoard.Build(Input(Empty with
        {
            Systems = Has(new SystemFacts([new("Live", "running"), new("Demo", "stopped")])),
            Hosts = Has(new HostFacts([Host("small", (0.1, 20, 40)), Host("silent", (5, 99, 99)),
                Host("big", (0.1, 60, 81), (0.5, 40, 80), (1.5, 90, 75), (6.5, 30, 88), (25, 30, 70), (24 * 7, 10, 60))])),
        }, Day((RoundFigureKeys.SystemsRunning, 2))));

        Assert.Equal(new("1 of 2", "systems running", "Demo: stopped", "worse"), board.Key[0]);
        Assert.Equal(new("81 %", "used on big", "over the limit of 80 %", "worse"), board.Key[1]);
        var disks = Chart<RoundMeterChart>(board, "server-disk");
        Assert.Equal(80, disks.Limit);
        Assert.Equal([new("big", 81, 88), new("small", 40, 40)], disks.Rows);
        Assert.Equal("1 server sent no reading in the last hour. No reading of last night for small; the mark is the value of now.", board.Widgets[0].Caption);
        var load = Chart<RoundLineChart>(board, "server-load");
        Assert.Equal([("02:00", 30d), ("07:00", 90d), ("08:00", 50d)], Points(load.Points));
        Assert.Equal(new("Limit", 80), load.Goal);
        Assert.Equal(new("50 %", "load on big in the last hour", "highest hour 90 %", "watch"), board.Key[2]);
        Assert.Equal(["1", "2", "–"], Values(board, "Systems running"));
        Assert.Equal(["99 %", "70 %", "60 %"], Values(board, "Fullest disk"));
        Assert.Equal("worse", Judgement(board, "Fullest disk"));
    }

    [Fact]
    public void Hosting_without_a_reading_of_the_last_hour_has_no_value_of_now()
    {
        var board = HostingBoard.Build(Input(Empty with { Hosts = Has(new HostFacts([Host("silent", (5, 99, 99))])) }));
        Assert.Equal("No server sent a reading in the last hour.", Reason(board, "server-disk"));
        Assert.Equal("No server sent a reading in the last hour.", Reason(board, "server-load"));
        Assert.Equal("–", board.Key[1].Value);
    }

    private static ReviewCheck Check(string card, string? host, double daysAgo, double minutes, double? writing = null)
        => new(card, host, Now.AddDays(-daysAgo), TimeSpan.FromMinutes(minutes), writing is { } known ? TimeSpan.FromMinutes(known) : null);

    [Fact]
    public void Spare_capacity_calculates_one_server_less_and_says_so()
    {
        RoundRoleBoard Board(params ReviewCheck[] checks) => HostingBoard.Build(Input(Empty with { Checks = Has(new CheckFacts(checks)) }));
        var board = Board(Check("A-1", "one", 1, 10), Check("A-2", "two", 1, 20), Check("A-3", "three", 2, 30), Check("A-4", "old", 8, 500));
        Assert.Equal([("All 3 servers", 20d), ("One server less, calculated", 30d)], Points(Chart<RoundBarsChart>(board, "spare-capacity").Rows));
        Assert.Contains("calculated", board.Widgets[2].Headline.Words);
        Assert.Contains("one server", Reason(Board(Check("A-1", "one", 1, 10)), "spare-capacity"));
        Assert.Contains("names its server", Reason(Board(Check("A-1", null, 1, 10)), "spare-capacity"));
    }

    private static readonly BugFacts Bugs = new([.. Enumerable.Range(0, 8).Select(index =>
        new BugDay(new DateOnly(2026, 12, 21).AddDays(index), 9 - index, index == 7 ? 2 : 0))]);

    private static GateTestCountReceipt Counts(double daysAgo, int total, int failed, int skipped = 0)
        => new(Now.AddDays(-daysAgo), new(total, total - failed - skipped, failed, skipped));

    [Fact]
    public void Quality_lead_shows_the_tests_their_pass_rate_and_the_bugs()
    {
        const string flaky = "AgentStudio.Tests.QueueTests.Order(name: \"a.b\")";
        const string other = "AgentStudio.Tests.ClockTests.Midnight";
        var board = QualityLeadBoard.Build(Input(Empty with
        {
            Bugs = Has(Bugs),
            TestCounts = Has(new TestCountFacts([Counts(7, 1000, 0), Counts(1, 1000, 20), Counts(0.1, 1020, 10, 20)])),
            TestRuns = Has(new TestRunFacts([new(Now.AddDays(-2), true, [], []), new(Now.AddDays(-1), true, [flaky], []),
                    new(Now.AddHours(-3), false, [], []), new(Now.AddHours(-2), false, [], [flaky, other])],
                [new(flaky, Now.AddDays(-1)), new(flaky, Now.AddHours(-2)), new(other, Now.AddHours(-2))])),
        }));

        Assert.Equal(new("2", "open bugs", "7 fewer than a week ago", "good"), board.Key[0]);
        Assert.Equal(new("99 %", "of the tests passed", "1 point more than in the run before", "good"), board.Key[1]);
        Assert.Equal(new("2", "unstable tests", "in the last 14 days", "watch"), board.Key[2]);
        Assert.Equal(new RoundGridChart(1020, 2, "Stable", "Unstable"), Chart<RoundGridChart>(board, "test-grid"));
        // The red run that names no test is left out.
        Assert.Equal([("QueueTests.Order", "True,False,False"), ("ClockTests.Midnight", "True,True,False")],
            Chart<RoundRunsChart>(board, "flaky-runs").Rows.Select(row => (row.Label, string.Join(',', row.Runs))));
        var rate = Chart<RoundLineChart>(board, "pass-rate");
        Assert.Equal([100, 98, 99], rate.Points.Select(point => point.Value));
        Assert.Equal((97, 100, new("Goal", 99)), (rate.Min, rate.Max, rate.Goal!));
        var bugs = Chart<RoundColumnsChart>(board, "open-bugs");
        Assert.Equal([9, 8, 7, 6, 5, 4, 3, 2], bugs.Points.Select(point => point.Value));
        Assert.True(bugs.Points[^1].Highlighted);
        Assert.Equal(["2", "3", "9"], Values(board, "Open bugs"));
        Assert.Equal(["2", "0", "0"], Values(board, "New bugs"));
        Assert.Equal("worse", Judgement(board, "New bugs"));
        Assert.Equal(["99 %", "98 %", "100 %"], Values(board, "Pass rate"));
        Assert.Equal(["2", "1", "–"], Values(board, "Unstable tests seen"));
    }

    [Fact]
    public void The_unstable_tests_stop_at_five_rows_and_twelve_runs()
    {
        var tests = Enumerable.Range(1, 7).Select(index => $"Suite.Case{index}").ToArray();
        var facts = new TestRunFacts([.. Enumerable.Range(0, 20).Select(index => new FullTestRun(Now.AddHours(index - 20), true, index == 19 ? tests : [], []))],
            [.. tests.Select(test => new UnstableTest(test, Now.AddHours(-1)))]);
        var rows = Chart<RoundRunsChart>(QualityLeadBoard.Build(Input(Empty with { TestRuns = Has(facts) })), "flaky-runs").Rows;
        Assert.Equal(5, rows.Count);
        Assert.All(rows, row => Assert.Equal([.. Enumerable.Repeat(true, 11), false], row.Runs));
    }

    [Fact]
    public void Test_widgets_without_a_full_run_say_what_is_missing()
    {
        var board = QualityLeadBoard.Build(Input(Empty with
        {
            TestCounts = Has(new TestCountFacts([Counts(1, 0, 0)])), TestRuns = Has(new TestRunFacts([], [new("Suite.Case", Now)])),
        }));
        Assert.Contains("number of tests", Reason(board, "test-grid"));
        Assert.Contains("number of tests", Reason(board, "pass-rate"));
        Assert.Equal("No full test run is stored.", Reason(board, "flaky-runs"));
    }

    private static readonly (DateOnly, int)[] Mornings = [.. Enumerable.Range(0, 8).Select(index => (new DateOnly(2026, 12, 21).AddDays(index), index))];

    [Fact]
    public void Review_lead_shows_the_queue_and_where_the_time_goes()
    {
        var board = ReviewLeadBoard.Build(Input(Empty with
        {
            Queue = Has(new QueueFacts([new("A-1", Now.AddHours(-2), false), new("A-2", Now.AddHours(-30), true)], Mornings)),
            ReviewWaits = Has(new ReviewWaitFacts(2, TimeSpan.FromHours(7.1), new Dictionary<string, TimeSpan>
                { ["A-7"] = TimeSpan.FromMinutes(100), ["A-8"] = TimeSpan.FromMinutes(20), ["A-9"] = TimeSpan.FromMinutes(999) })),
            Checks = Has(new CheckFacts([Check("A-7", "one", 1, 10), Check("A-7", "one", 1, 20, 4), Check("A-8", "two", 0.1, 10)])),
        }));

        Assert.Equal(new("7.1 h", "median wait for a review", "median of 2 cards, 7 days", "same"), board.Key[0]);
        Assert.Equal(new("2", "cards wait now", "1 needs the Owner", "watch"), board.Key[1]);
        Assert.Equal(new("30 h", "longest wait now", "A-2", "watch"), board.Key[2]);
        var queue = Chart<RoundColumnsChart>(board, "review-queue");
        Assert.Equal([("A-2", 30d), ("A-1", 2d)], Points(queue.Points));
        Assert.Equal([true, null], queue.Points.Select(point => point.Highlighted));
        Assert.Equal(["Needs the Owner", "Waits for a reviewer"], queue.Groups!);
        Assert.Equal([("Pause", 60d), ("Checking", 20d), ("Writing the result", 4d)], Points(Chart<RoundBarsChart>(board, "time-per-card").Rows));
        Assert.Contains("stored for 1", board.Widgets[1].Caption);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], Chart<RoundLineChart>(board, "queue-trend").Points.Select(point => point.Value));
        Assert.Equal(["7", "6", "0"], Values(board, "Cards in review at 07:00"));
        Assert.Equal("worse", Judgement(board, "Cards in review at 07:00"));
        Assert.Equal(["1", "2", "0"], Values(board, "Reviews finished"));
        Assert.Equal(["10", "15", "–"], Values(board, "Minutes per check"));
    }

    [Fact]
    public void An_empty_review_queue_is_good_and_at_most_twelve_cards_are_shown()
    {
        RoundRoleBoard Board(int cards) => ReviewLeadBoard.Build(Input(Empty with
        {
            Queue = Has(new QueueFacts([.. Enumerable.Range(1, cards).Select(index => new WaitingCard("A-" + index, Now.AddHours(-index), false))], Mornings)),
        }));
        Assert.Equal(new("0", "cards wait now", "nothing waits", "good"), Board(0).Key[1]);
        Assert.Empty(Chart<RoundColumnsChart>(Board(0), "review-queue").Points);
        var many = Board(20);
        Assert.Equal(Enumerable.Range(9, 12).Reverse().Select(hours => (double)hours), Chart<RoundColumnsChart>(many, "review-queue").Points.Select(point => point.Value));
        Assert.Contains("12 longest", many.Widgets[0].Caption);
    }

    [Fact]
    public void Time_per_card_needs_the_waits_and_a_finished_card()
    {
        var checks = Has(new CheckFacts([Check("A-7", "one", 1, 10)]));
        Assert.Equal(Unread, Reason(ReviewLeadBoard.Build(Input(Empty with { Checks = checks })), "time-per-card"));
        Assert.Contains("No review was finished", Reason(ReviewLeadBoard.Build(Input(Empty with
        {
            Checks = checks, ReviewWaits = Has(new ReviewWaitFacts(0, null, new Dictionary<string, TimeSpan>())),
        })), "time-per-card"));
    }

    // The week began on Saturday at 09:00 and ends on the next one.
    private static readonly DateTime Start = Now.AddDays(-2);

    private static WeekQuota Week(double used, double? expected, params (double DaysAfterStart, double Used)[] readings) => new("claude", null, "Claude", used, Now, false,
        Start, Start.AddDays(7), expected, [.. readings.Select(reading => new QuotaReading(Start.AddDays(reading.DaysAfterStart), reading.Used,
            reading.DaysAfterStart < 0 ? Start : Start.AddDays(7)))]);

    [Fact]
    public void Cost_controller_shows_the_week_beside_the_last_one_and_the_expected_course()
    {
        var week = Week(30, 80, (-7, 1), (-6, 12), (-5, 20), (-0.1, 75), (0.2, 4), (1, 15), (2, 30));
        var board = CostControllerBoard.Build(Input(Empty with { Quota = Has(new QuotaFacts([week])) }, Day((RoundFigureKeys.QuotaExpected, 60)),
            expired: [.. CostControllerBoard.Expired(week, Now), new("claude/", Start.AddDays(-7), 10), new("other/", Start, 99)]));

        Assert.Equal(new("30 %", "of the week quota used", "resets Saturday 09:00", "same"), board.Key[0]);
        Assert.Equal(new("80 %", "expected at the reset", "limit 100 %", "good"), board.Key[1]);
        Assert.Equal(new("25 %", "expired at the last reset", "10 % the week before", "worse"), board.Key[2]);
        var line = Chart<RoundLineChart>(board, "week-quota");
        Assert.Equal([("Sat", 4d), ("Sun", 15d), ("Mon", 30d)], Points(line.Points));
        Assert.Equal([1, 12, 20], line.Before!);
        Assert.Equal((new("Mon", 30), new("Sat", 80), 6), (line.Expected![0], line.Expected[^1], line.Expected.Count));
        Assert.Equal([("19 Dec", 10d), ("26 Dec", 25d)], Points(Chart<RoundColumnsChart>(board, "unused-quota").Points));
        Assert.Equal(["30 %", "15 %", "20 %"], Values(board, "Week quota used"));
        Assert.Equal(["15 %", "11 %", "8 %"], Values(board, "Used that day"));
        Assert.Equal(["80 %", "60 %", "–"], Values(board, "Expected at the reset"));
        Assert.Equal("good", Judgement(board, "Expected at the reset"));
    }

    [Fact]
    public void A_young_week_without_a_reset_history_leaves_out_what_it_cannot_know()
    {
        var board = CostControllerBoard.Build(Input(Empty with { Quota = Has(new QuotaFacts([Week(3, null, (2, 3))])) }));
        var line = Chart<RoundLineChart>(board, "week-quota");
        Assert.Null(line.Before);
        Assert.Null(line.Expected);
        Assert.Equal("–", board.Key[1].Value);
        Assert.Contains("No reset", Reason(board, "unused-quota"));
        Assert.Contains("when its week ends", Reason(CostControllerBoard.Build(Input(Empty with
            { Quota = Has(new QuotaFacts([Week(3, null) with { StartUtc = null, ResetUtc = null }])) })), "week-quota"));
    }

    [Fact]
    public void An_expired_week_counts_only_when_it_was_read_on_its_last_day()
    {
        Assert.Empty(CostControllerBoard.Expired(Week(4, null, (-3, 60), (0.2, 4)), Now));
        // An early reset ends the week with the first reading of the next one.
        var early = Week(4, null) with
        {
            Readings = [new(Now.AddDays(-3), 40, Now.AddDays(2)), new(Now.AddDays(-2.5), 1, Now.AddDays(4.5))],
        };
        Assert.Equal([new("claude/", Now.AddDays(-2.5), 60)], CostControllerBoard.Expired(early, Now));
    }

    [Fact]
    public void The_quota_is_split_by_tokens_and_called_calculated()
    {
        RoundRoleBoard Board(QuotaSplitFacts split) => CostControllerBoard.Build(Input(Empty with { QuotaSplit = Has(split) }));
        var board = Board(new(60, 100, 400, 50, 50));
        Assert.Equal([("Checks", 10d), ("Coding", 40d), ("Reports", 5d), ("Other", 5d)], Points(Chart<RoundBarsChart>(board, "quota-split").Rows));
        Assert.Equal("for coding, calculated", board.Widgets[1].Headline.Words);
        Assert.Equal("No tokens of this week are stored.", Reason(Board(new(60, 0, 0, 0, 0)), "quota-split"));
    }

    [Fact]
    public void Days_and_mornings_follow_the_time_zone_of_the_workspace_over_a_clock_change()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var clock = new RoundClock(new(2026, 3, 29, 22, 30, 0, DateTimeKind.Utc), berlin);
        Assert.Equal(new DateOnly(2026, 3, 30), clock.Today);
        Assert.Equal(new DateTime(2026, 3, 28, 6, 0, 0), clock.Utc(new(2026, 3, 28), RoundClock.MorningHour));
        Assert.Equal(new DateTime(2026, 3, 30, 5, 0, 0), clock.Utc(new(2026, 3, 30), RoundClock.MorningHour));
        // 02:00 does not exist on the day of the change.
        Assert.Equal(new DateTime(2026, 3, 29, 1, 0, 0), clock.Utc(new(2026, 3, 29), 2));
        Assert.Equal((new DateTime(2026, 3, 29, 20, 0, 0), clock.NowUtc), clock.LastNight());
    }
}
