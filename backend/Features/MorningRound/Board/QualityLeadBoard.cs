namespace AgentStudio.MorningRound;

/// <summary>Quality lead: the tests, how reliable they are and the open bugs.</summary>
internal static class QualityLeadBoard
{
    private const double PassGoal = 99;
    private const int ShownTests = 5;
    private const int ShownRuns = 12;
    private const string NoCounts = "No full test run with its number of tests is stored.";

    internal static RoundRoleBoard Build(RoundBoardInput input)
    {
        var (bugs, counts, runs, clock) = (input.Facts.Bugs, input.Facts.TestCounts, input.Facts.TestRuns, input.Clock);
        var rates = counts.Facts?.Runs.Where(run => Rate(run) is not null).ToArray() ?? [];
        return new(
        [
            RoundRoleBoard.Figure(bugs, "open bugs", OpenBugs),
            RoundRoleBoard.Figure(counts, "of the tests passed", _ => rates.Length == 0
                ? RoundRoleBoard.NoFigure("of the tests passed", NoCounts) : RateHeadline(rates)),
            RoundRoleBoard.Figure(runs, "unstable tests", facts => UnstableHeadline(Unstable(facts).Count)),
        ],
        RoundRoleBoard.ByDay(
            RoundRoleBoard.Row("Open bugs", BugsOf(bugs.Facts, day => day.Open), RoundWords.Number, RoundRoleBoard.Less),
            RoundRoleBoard.Row("New bugs", BugsOf(bugs.Facts, day => day.Opened), RoundWords.Number, RoundRoleBoard.Less),
            RoundRoleBoard.Row("Pass rate", ByDay(clock, day => rates.LastOrDefault(run => clock.Day(run.AtUtc) == day) is { } last ? Rate(last) : null),
                RoundWords.ExactPercent, RoundRoleBoard.More),
            RoundRoleBoard.Row("Unstable tests seen", ByDay(clock, day => runs.Facts is { } facts && facts.Runs.Any(run => clock.Day(run.AtUtc) == day)
                ? facts.Unstable.Where(test => clock.Day(test.AtUtc) == day).Select(test => test.Name).Distinct(StringComparer.Ordinal).Count() : null),
                RoundWords.Number, RoundRoleBoard.Less)),
        [
            RoundRoleBoard.Widget(input, "test-grid", counts, facts => TestGrid(facts, runs)),
            RoundRoleBoard.Widget(input, "flaky-runs", runs, FlakyRuns),
            RoundRoleBoard.Widget(input, "pass-rate", counts, _ => PassRate(rates, clock)),
            RoundRoleBoard.Widget(input, "open-bugs", bugs, OpenBugsPerDay),
        ]);
    }

    /// <summary>The figure of the round page, <c>bugsFigure</c>.</summary>
    internal static RoundHeadline OpenBugs(BugFacts facts)
    {
        var (now, change) = (facts.Days[^1].Open, facts.Days[^1].Open - facts.Days[0].Open);
        return new(RoundWords.Number(now), now == 1 ? "open bug" : "open bugs",
            change == 0 ? "as many as a week ago" : $"{Math.Abs(change)} {(change > 0 ? "more" : "fewer")} than a week ago",
            RoundRoleBoard.Change(now, facts.Days[0].Open));
    }

    private static double?[] BugsOf(BugFacts? facts, Func<BugDay, int> value)
        => facts is null ? [null, null, null] : [value(facts.Days[^1]), value(facts.Days[^2]), value(facts.Days[0])];

    private static double?[] ByDay(RoundClock clock, Func<DateOnly, double?> value)
        => [value(clock.Today), value(clock.Today.AddDays(-1)), value(clock.Today.AddDays(-7))];

    /// <summary>The green share of the tests that ran, in percent; null when none ran.</summary>
    private static double? Rate(GateTestCountReceipt run)
        => run.Tests.Total > run.Tests.Skipped ? 100d * run.Tests.Passed / (run.Tests.Total - run.Tests.Skipped) : null;

    private static RoundHeadline RateHeadline(IReadOnlyList<GateTestCountReceipt> rates)
    {
        var last = Rate(rates[^1])!.Value;
        var change = rates.Count > 1 ? RoundWords.OneDecimal(last) - RoundWords.OneDecimal(Rate(rates[^2])!.Value) : 0;
        return new(RoundWords.ExactPercent(last), "of the tests passed",
            rates.Count == 1 ? "the only run stored" : Math.Abs(change) < 0.05 ? "as in the run before"
                : $"{RoundWords.Number(Math.Abs(change))} {(RoundWords.Number(Math.Abs(change)) == "1" ? "point" : "points")} {(change > 0 ? "more" : "fewer")} than in the run before",
            last >= PassGoal ? RoundJudgements.Good : change < -0.05 ? RoundJudgements.Worse : RoundJudgements.Watch);
    }

    private static IReadOnlySet<string> Unstable(TestRunFacts facts)
        => facts.Unstable.Select(test => test.Name).ToHashSet(StringComparer.Ordinal);

    private static RoundHeadline UnstableHeadline(int count) => new(RoundWords.Number(count), count == 1 ? "unstable test" : "unstable tests",
        "in the last 14 days", count == 0 ? RoundJudgements.Good : RoundJudgements.Watch);

    private static RoundFinding TestGrid(TestCountFacts facts, RoundReading<TestRunFacts> runs)
    {
        if (facts.Runs.LastOrDefault(run => run.Tests.Total > 0) is not { } last) return RoundFinding.NotMeasured(NoCounts);
        if (runs.Facts is not { } known) return RoundFinding.NotMeasured(runs.Problem ?? RoundRoleBoard.NotMeasuredWords);
        var unstable = Math.Min(Unstable(known).Count, last.Tests.Total);
        return new(new(RoundWords.Number(last.Tests.Total), "tests in the last full run", $"{unstable} unstable in the last 14 days",
                unstable == 0 ? RoundJudgements.Good : RoundJudgements.Watch),
            new RoundGridChart(last.Tests.Total, unstable, "Stable", "Unstable"));
    }

    private static RoundFinding FlakyRuns(TestRunFacts facts)
    {
        var named = Unstable(facts);
        // A red run that names no test says nothing about a single one.
        var runs = facts.Runs.Where(run => run.Green || run.Failed.Count > 0).OrderBy(run => run.AtUtc).TakeLast(ShownRuns).ToArray();
        if (runs.Length == 0) return RoundFinding.NotMeasured("No full test run is stored.");
        var rows = named.Select(name => (Name: name, Runs: runs.Select(run => !run.Unstable.Contains(name) && !run.Failed.Contains(name)).ToArray(),
                Seen: facts.Unstable.Count(test => test.Name == name)))
            .OrderByDescending(row => row.Runs.Count(green => !green)).ThenByDescending(row => row.Seen).ThenBy(row => row.Name, StringComparer.Ordinal)
            .Take(ShownTests).Select(row => new RoundRunsRow(ShortName(row.Name), row.Runs)).ToArray();
        return new(UnstableHeadline(named.Count), new RoundRunsChart(rows),
            named.Count > rows.Length ? $"The {rows.Length} that failed most often of {named.Count}." : null);
    }

    /// <summary>"Class.Method" of a full test name; the values of a theory stay out.</summary>
    private static string ShortName(string test)
    {
        var name = test.Split('(', 2)[0];
        var parts = name.Split('.');
        return parts.Length > 2 ? string.Join('.', parts[^2..]) : name;
    }

    private static RoundFinding PassRate(IReadOnlyList<GateTestCountReceipt> rates, RoundClock clock)
    {
        if (rates.Count == 0) return RoundFinding.NotMeasured(NoCounts);
        var shown = rates.TakeLast(10).Select(run => (run.AtUtc, Rate: Rate(run)!.Value)).ToArray();
        return new(RateHeadline(rates), new RoundLineChart("%", Math.Max(0, Math.Floor(Math.Min(PassGoal, shown.Min(run => run.Rate))) - 1), 100,
            [.. shown.Select(run => new RoundPoint(RoundWords.DayTime(clock.Local(run.AtUtc)), Math.Round(run.Rate, 2)))])
        {
            Goal = new("Goal", PassGoal),
        });
    }

    private static RoundFinding OpenBugsPerDay(BugFacts facts) => new(OpenBugs(facts), new RoundColumnsChart("bugs",
        [.. facts.Days.Select((day, index) => new RoundPoint(RoundWords.DayMonth(day.Date), day.Open) { Highlighted = index == facts.Days.Count - 1 ? true : null })]),
        "A day ends at midnight UTC.");
}
