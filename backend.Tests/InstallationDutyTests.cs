using AgentStudio.TeamMembers;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: policy inputs and period boundaries use explicit timestamps.
public sealed class InstallationDutyTests
{
    private static readonly DateTime Cutoff = new(2026, 11, 23, 8, 0, 0, DateTimeKind.Utc);
    private static readonly MeasurementPeriod Week = new(Cutoff.AddDays(-7), Cutoff, Cutoff);

    [Fact]
    public void ObservedRepeatWaitRateRetainsTheUnknownInstallationCoverage()
    {
        var spend = new InstallationSpend([], [], [], [], true, new Dictionary<MeasurementPeriod, EfficiencyCalls>
        {
            [Week] = new(5, 4, 1, ["repeat"]),
        });
        var input = spend.Waits(Week);
        var snapshot = InstallationMeasurements.Evaluate(InstallationMeasurements.Waits, Week, Cutoff, input);
        Assert.Equal(5, snapshot.Denominator);
        Assert.Equal(4, snapshot.Sample);
        Assert.Equal(1m, snapshot.Numerator);
        Assert.Equal(25m, snapshot.Value);
        Assert.Equal("unknown", snapshot.Status);
        Assert.Equal("repeat", Assert.Single(snapshot.Evidence));
    }

    [Fact]
    public void CoveredCardsUseDistinctAttemptsAndUsageAndKeepPublishedCause()
    {
        var cards = Enumerable.Range(0, 10).Select(i => new EfficiencyCard($"card-{i}", "research", Cutoff.AddHours(-1))).ToArray();
        var attempts = cards.Select(card => new EfficiencyAttempt(card.Id, "run", RunTriggers.ReviewFinding)).ToArray();
        var usage = cards.Select((card, i) => new EfficiencyUsage($"usage-{i}", Cutoff.AddHours(-3),
            card.Id, "run", (i + 1) * 100, i == 0 ? null : 0.1m, "gpt-6.2-sol", "medium", null)).ToArray();
        var spend = new InstallationSpend([.. usage, usage[0]], [.. attempts, attempts[0]], cards, [], true,
            new Dictionary<MeasurementPeriod, EfficiencyCalls>());
        var input = spend.Tokens("research", Week);
        var rule = InstallationMeasurements.Tokens with { Target = 600 };
        var result = InstallationMeasurements.Evaluate(rule, Week, Cutoff, input, input with { Value = 525 });
        Assert.Equal(550m, result.Value);
        Assert.Equal(25m, result.Trend);
        Assert.Equal("met", result.Status);
        var mode = Assert.Single(spend.Summarize(Week).Modes);
        Assert.Equal(10, mode.Attempts);
        Assert.Equal(10, mode.Causes[RunTriggers.ReviewFinding]);
        Assert.Equal(1, mode.UnpricedReceipts);
        Assert.Equal(5500, mode.ObservedTokens);
    }

    [Fact]
    public void RedCarriesAcrossMidnightAndOnlyExactGreenEndsIt()
    {
        var day = MeasurementPeriod.DayEnding(Cutoff);
        var redAt = day.StartUtc.AddHours(-2);
        var red = InstallationQuality.Observe(new("project", "develop", "old",
            [new("red", "old", redAt, "red")]), null, day.StartUtc);
        var changed = InstallationQuality.Observe(new("project", "develop", "new",
            [new("stale-green", "old", Cutoff.AddHours(-1), "green")]), red, Cutoff);
        Assert.Equal("unverified", changed.Status);
        Assert.Equal(redAt, changed.RedSinceUtc);

        var greenAt = day.StartUtc.AddHours(3);
        var green = InstallationQuality.Observe(new("project", "develop", "new",
            [new("exact-green", "new", greenAt, "green")]), changed, Cutoff);
        Assert.Equal("green", green.Status);
        Assert.Null(green.RedSinceUtc);
        var input = InstallationQuality.Red(day, new([green], [], []),
            [(day.StartUtc, new([red], [], [])), (day.StartUtc.AddHours(1), new([changed], [], []))],
            redAt);
        var result = InstallationMeasurements.Evaluate(InstallationMeasurements.Red, day, Cutoff, input);
        Assert.Equal(300m, result.Value);
        Assert.Equal(0, result.Sample);
        Assert.Equal("missed", result.Status);
    }

    [Fact]
    public void LoadContrastRequiresExactTipAndMatchingHostAndEnvelope()
    {
        var failed = Run("high", "sha", .8, false);
        var ordinary = Run("ordinary", "sha", .2, true);
        var other = Run("other", "new", .2, true);
        var success = Assert.Single(InstallationQuality.Diagnose("project", [failed, ordinary, other], Week));
        Assert.Equal("matched-load-contrast", success.LoadLink);
        Assert.Equal(1, success.OrdinaryLoadPasses);
        Assert.Equal("unconfirmed", Assert.Single(InstallationQuality.Diagnose("project", [failed, other], Week)).LoadLink);
    }

    [Fact]
    public void LaterFailureOnAnotherTipAndHostCannotRelabelAnExactLoadContrast()
    {
        var high = Run("high", "sha", .8, false);
        var ordinary = Run("ordinary", "sha", .2, true);
        var unrelated = Run("later", "new", .2, false) with
        {
            ExecutionHost = "other-host",
            FinishedAtUtc = Cutoff.AddMinutes(-30),
        };
        var failures = InstallationQuality.Diagnose("project", [high, ordinary, unrelated], Week);
        Assert.Equal(2, failures.Length);
        var contrast = Assert.Single(failures, row => row.LoadLink == "matched-load-contrast");
        Assert.Equal(("sha", "host"), (contrast.Sha, contrast.Host));
        Assert.Equal(["high", "ordinary"], contrast.Evidence);
        var other = Assert.Single(failures, row => row.Sha == "new");
        Assert.Equal("unconfirmed", other.LoadLink);
        Assert.Equal(["later"], other.Evidence);
    }

    [Theory]
    [InlineData(25_000, 1, 15_000)]
    [InlineData(18_000, 1, 8_000)]
    [InlineData(25_000, 0.5, 6_000)]
    [InlineData(11_999, 1, null)]
    [InlineData(25_000, 0.19, null)]
    public void ResearchFitsTokenAndDollarCeilings(long tokens, double dollars, int? output)
        => Assert.Equal((long?)output, InstallationResearchCards.OutputAllowance(tokens, (decimal)dollars, .2m, .75m));

    [Fact]
    public void DailyAndComparableWeeklyCutoffsUseBerlinWallTime()
    {
        var spring = new DateTime(2026, 3, 29, 8, 0, 0, DateTimeKind.Utc);
        var day = MeasurementPeriod.DayEnding(MeasurementPeriod.DailyCutoff(spring));
        Assert.Equal(TimeSpan.FromHours(23), day.EndUtc - day.StartUtc);
        var week = MeasurementPeriod.Week(spring);
        var prior = week.Previous(MeasurementCadence.Weekly);
        Assert.Equal(MeasurementPeriod.Local(week.CutoffUtc).TimeOfDay, MeasurementPeriod.Local(prior.CutoffUtc).TimeOfDay);
    }

    private static PostMergeRunRecord Run(string id, string sha, double load, bool ok) =>
        new(id, "project", "window", sha, null, null, null, 1, ["test"],
            [new("test", ok ? 0 : 1, false, FailedTests: ok ? [] : ["Failure"]) { SuiteId = "suite" }],
            ok ? "green" : "red", Cutoff.AddHours(-2), Cutoff.AddHours(-1))
        {
            ExecutionHost = "host",
            Envelope = new("allow", "env", "worker", null, 4, "10", "plan", load, load),
            TestVerdicts = ok ? [] :
                [new("Failure", "suite", "routine", [new("initial", "fail", 1, sha)], "unknown")],
        };
}
