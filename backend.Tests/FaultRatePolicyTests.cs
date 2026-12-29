using AgentStudio.Deploy;
using AgentStudio.Integration;
using AgentStudio.Operator;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5585: how often a change has a fault only the full check finds, and what that says about open changes.</summary>
public sealed class FaultRatePolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(200, 2, 0.01, false)]
    [InlineData(199, 2, 0.02, true)]
    [InlineData(0, 0, 0.02, true)]
    [InlineData(200, 0, 0, false)]
    public void The_rate_is_measured_from_two_hundred_changes(int changes, int faults, double share, bool estimate)
        => Assert.Equal(new FaultRate(changes, faults, (decimal)share, estimate),
            FaultRatePolicy.Count(Changes(changes), new([], Changes(faults))));

    [Fact]
    public void A_change_with_two_faults_counts_once()
    {
        var facts = FaultRatePolicy.Facts(State([], Fault("first", Sha(1)), Fault("second", Sha(1)), Fault("third", Sha(2))));

        Assert.Equal((200, 2, 0.01m), Counted(facts));
    }

    [Fact]
    public void Faults_of_the_environment_and_flaky_tests_do_not_count()
    {
        var lifted = Fault("lifted", Sha(3)) with { ResolvedAtUtc = Now };
        var noEnvelope = Fault("no envelope", Sha(4)) with { FirstRedAtUtc = Now.AddDays(-1), TestId = "Demo.Tests.One" };
        // Only a confirmed regression gets a missed fault; a flaky test and a fault without a cause have none.
        var flaky = Fault("flaky", Sha(5)) with { MissedFault = null };
        var noCause = Fault("no cause", null);
        // A cause outside the counted changes belongs to another time.
        var older = Fault("older", Sha(900));
        var state = State([Run("no-envelope", "red", Now.AddDays(-1)) with
            {
                EnvelopeCanaryPassed = false,
                TestVerdicts = [new("Demo.Tests.One", "unit", "routine", [new("initial", "fail", null, null)], "regression")],
            }],
            Fault("first", Sha(1)), Fault("second", Sha(2)), lifted, noEnvelope, flaky, noCause, older) with
        {
            StopLifts = [new("red", Sha(9), null, "owner", "The host was out of memory.", Now) { ResolvedIncidents = ["lifted"] }],
        };

        Assert.Equal((200, 2, 0.01m), Counted(FaultRatePolicy.Facts(state)));
    }

    [Fact]
    public void Only_full_checks_with_a_result_in_sixty_days_set_the_range()
    {
        var facts = FaultRatePolicy.Facts(State(
        [
            Run("before", "green", Now.AddDays(-61), tip: Sha(10)),
            Run("green", "green", Now.AddDays(-59), tip: Sha(11)),
            Run("red", "red", Now.AddDays(-2), tip: Sha(12)) with { Verdicts = [new("test", 1, false, FailedTests: ["Demo.Tests.One"])] },
            Run("build-failed", "red", Now.AddDays(-1), tip: Sha(13)) with { Verdicts = [new("build", 1, false)] },
            Run("affected-only", "green", Now.AddDays(-1), tip: Sha(14)) with { SuiteSelection = new(["unit"], ["integration"], []) },
            Run("stopped", "inconclusive", Now.AddDays(-1), tip: Sha(15)),
        ]));

        Assert.Equal(new CheckedCommits(Sha(10), false, Sha(12)), FaultRatePolicy.Range(facts, Now));
        // Without a result before the window, the first one says where its changes begin.
        Assert.Equal(new CheckedCommits("from", false, Sha(11)), FaultRatePolicy.Range(new([new(Sha(11), Now, "from")], []), Now));
        // When it does not say that either, they begin with the commit it checked.
        Assert.Equal(new CheckedCommits(Sha(11), true, Sha(12)),
            FaultRatePolicy.Range(new([new(Sha(11), Now.AddDays(-9), null), new(Sha(12), Now, Sha(11))], []), Now));
        Assert.Null(FaultRatePolicy.Range(new([new(Sha(11), Now.AddDays(-61), null)], []), Now));
    }

    [Theory]
    [InlineData(61, null)]
    [InlineData(60, null)]
    [InlineData(59.5, 59)]
    [InlineData(23, 23)]
    [InlineData(0.2, 1)]
    public void Kept_runs_that_do_not_cover_sixty_days_say_what_they_cover(double daysAgo, int? covered)
    {
        // Any kept run counts, also one that left out a suite.
        var oldest = Run("oldest", "green", Now.AddDays(-daysAgo).AddHours(1)) with { SuiteSelection = new(["unit"], ["integration"], []) };

        Assert.Equal(covered, FaultRatePolicy.CoveredDays(FaultRatePolicy.Facts(State([oldest, Run("newest", "green", Now)])), Now));
        Assert.Null(FaultRatePolicy.CoveredDays(FaultRateFacts.None, Now));
    }

    [Theory]
    [InlineData(0.01, 0, 100)]
    [InlineData(0.01, 5, 95)]
    [InlineData(0.01, 10, 90)]
    [InlineData(0.01, 11, 89)]
    [InlineData(0.02, 5, 90)]
    [InlineData(0.02, 6, 88)]
    [InlineData(0, 40, 100)]
    [InlineData(1, 1, 0)]
    [InlineData(0.5, 10_000, 0)]
    public void The_figure_falls_with_every_open_change(double rate, int open, int percent)
        => Assert.Equal(percent, QuickChangePlaces.Percent((decimal)rate, open));

    [Fact]
    public void The_waiting_text_names_the_target()
    {
        Assert.Equal("Beta would be 89 % sure. The next full check comes first.", QuickChangePlaces.Waiting(QuickMarkTargets.Beta, 89));
        Assert.Equal("Master would be 88 % sure. The next full check comes first.", QuickChangePlaces.Waiting(QuickMarkTargets.Master, 88));
    }

    [Fact]
    public void The_phone_page_lists_the_least_sure_target_first()
    {
        QuickChangeFigureView Figure(bool estimate, params QuickChangeTargetFigure[] targets)
            => new(95, 90, new(1, 200, 2, estimate, 23), Now, targets);

        var rows = OperatorNowProjection.Sureness(
        [
            ("Off", Figure(true)), ("Unknown", null), ("Website", Figure(false, new QuickChangeTargetFigure("beta", "Beta", 100, 0, 0))),
            ("Shop", Figure(true, new QuickChangeTargetFigure("beta", "Beta", 92, 4, 0), new QuickChangeTargetFigure("master", "Master", 90, 5, 1))),
        ]);

        Assert.Equal(
        [
            new("Shop", "Master", 90, 5, true, Now.UtcDateTime, 23), new("Shop", "Beta", 92, 4, true, Now.UtcDateTime, 23),
            new("Website", "Beta", 100, 0, false, Now.UtcDateTime, 23),
        ], rows);
    }

    private static (int, int, decimal) Counted(FaultRateFacts facts)
    {
        var rate = FaultRatePolicy.Count(Changes(200), facts);
        return (rate.Changes, rate.Faults, rate.Share);
    }

    private static string[] Changes(int count) => [.. Enumerable.Range(1, count).Select(Sha)];
    private static string Sha(int number) => number.ToString("x40");

    private static PostMergeProjectState State(PostMergeRunRecord[] runs, params PostMergeIncident[] incidents)
        => PostMergeProjectState.Empty("demo") with { Runs = runs, Incidents = incidents };

    private static PostMergeRunRecord Run(string id, string status, DateTimeOffset finished, string? tip = null)
        => new(id, "demo", "window", tip ?? Sha(9), null, null, null, 1, ["test"],
            status == "green" ? [new("test", 0, false)] : [new("test", 1, false)], status, finished.AddHours(-1), finished);

    private static PostMergeIncident Fault(string fingerprint, string? merge)
        => new(fingerprint, "repair", "FixForward", Now.AddDays(-3), null, merge, [], [])
        {
            TestId = "Demo.Tests." + fingerprint,
            MissedFault = new(PostMergeMissedFaultReasons.NotSelected, "Demo.Tests." + fingerprint, null, null, null, "red", merge, Now),
        };
}
