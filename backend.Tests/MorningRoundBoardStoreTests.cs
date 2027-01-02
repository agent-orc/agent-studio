using AgentStudio.MorningRound;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// clock-independent: the stores get the day as an argument; no date here meets the clock of the machine.
namespace AgentStudio.Tests;

/// <summary>AGT-5603: the stored day values and the stored choice of the board.</summary>
public sealed class MorningRoundBoardStoreTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 28);
    private readonly string _root = TestTempRoot.Create("morning-round-board");
    private readonly RoundFigureStore _figures;
    private readonly RoundChoiceStore _choices;

    public MorningRoundBoardStoreTests()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("TaskRepository", _root)]).Build();
        _figures = new(configuration, NullLogger<RoundFigureStore>.Instance);
        _choices = new(configuration);
    }

    private string Folder => Path.Combine(_root, ".metadata", "morning-rounds", "ws", "PROJ-1", "figures");

    private RoundFigureDay Record(DateOnly day, bool replace, ExpiredQuota[] expired, params (string Key, double Value)[] values)
        => _figures.Record("ws", "PROJ-1", day, values.ToDictionary(row => row.Key, row => row.Value), expired, replace);

    [Fact]
    public void The_first_value_of_a_day_stays_until_the_end_of_the_round_replaces_it()
    {
        Assert.Null(_figures.Read("ws", "PROJ-1", Today, Today));
        Record(Today, replace: false, [], ("questions.open", 5));
        Record(Today, replace: false, [], ("questions.open", 6), ("goals.watch", 1));
        Assert.Equal([("goals.watch", 1d), ("questions.open", 5d)], Stored());
        // A source that failed at the end of the round has no value, and the stored one stays.
        Record(Today, replace: true, [], ("goals.watch", 3));
        Assert.Equal([("goals.watch", 3d), ("questions.open", 5d)], Stored());

        (string, double)[] Stored() => [.. _figures.Read("ws", "PROJ-1", Today, Today)!.Values.Select(row => (row.Key, row.Value))];
    }

    [Fact]
    public void Thirty_five_days_are_kept_and_the_expired_quotas_go_from_day_to_day()
    {
        var reset = new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc);
        Record(Today.AddDays(-35), replace: false, [new("claude/", reset, 40)], ("goals.watch", 1));
        Record(Today.AddDays(-34), replace: false, [], ("goals.watch", 1));
        // A second reading of one reset replaces the first.
        var today = Record(Today, replace: false, [new("claude/", reset.AddMinutes(5), 38), new("claude/", reset.AddDays(7), 10)], ("goals.watch", 1));

        Assert.Equal([38, 10], today.ExpiredQuotas.Select(week => week.UnusedPercent));
        Assert.Equal(["2026-11-24.json", "2026-12-28.json"], Directory.GetFiles(Folder).Select(Path.GetFileName).Order());
        Assert.Null(_figures.Read("ws", "PROJ-1", Today.AddDays(-35), Today));
    }

    [Fact]
    public void An_unreadable_day_counts_as_missing_and_is_written_anew()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "2026-12-27.json"), "{ broken");
        Assert.Null(_figures.Read("ws", "PROJ-1", Today.AddDays(-1), Today));
        Record(Today.AddDays(-1), replace: false, [], ("goals.watch", 2));
        Assert.Equal(2, _figures.Read("ws", "PROJ-1", Today.AddDays(-1), Today)!.Values["goals.watch"]);
    }

    [Fact]
    public void The_choice_is_kept_per_role_and_an_unreadable_file_is_not_replaced()
    {
        _choices.Write("ws", "PROJ-1", "quality-lead", new("open-bugs", ["open-bugs"]));
        _choices.Write("ws", "PROJ-1", "review-lead", new("queue-trend", ["queue-trend", "review-queue"]));
        var stored = _choices.Read("ws", "PROJ-1");
        Assert.Equal(["quality-lead", "review-lead"], stored.Keys.Order());
        Assert.Equal(["queue-trend", "review-queue"], stored["review-lead"].Report);
        Assert.Empty(_choices.Read("ws", "PROJ-2"));

        File.WriteAllText(Path.Combine(_root, ".metadata", "morning-round-choices", "ws", "PROJ-1.json"), "{ broken");
        Assert.Throws<InvalidDataException>(() => _choices.Write("ws", "PROJ-1", "quality-lead", new("pass-rate", ["pass-rate"])));
    }

    [Fact]
    public void A_stored_widget_that_no_longer_exists_falls_back_to_the_default()
    {
        var role = RoundWidgetCatalog.Find("review-lead")!;
        var gone = RoundChoicePolicy.Effective(role, new("gone", ["gone", "queue-trend"]));
        Assert.Equal(("review-queue", "queue-trend"), (gone.Overview, Assert.Single(gone.Report)));
        Assert.Equal(["review-queue", "time-per-card", "queue-trend"], RoundChoicePolicy.Effective(role, new("queue-trend", ["gone"])).Report);
    }

    [Fact]
    public void Only_an_executed_run_of_the_full_suite_gives_test_counts()
    {
        GateTestCountReceipt? Read(string card, bool full, GateVerdictSource source, params GateTestCounts[] suites)
        {
            var folder = Directory.CreateDirectory(Path.Combine(_root, card)).FullName;
            IntegrationGateReceipts.Record(folder, "pre-develop-build-gate", new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 10, "ok", "green", true, false)
            {
                TestedSha = new string('a', 40), ExpectedSha = new string('a', 40), VerdictSource = source,
                TestSelection = new TestSelectionAudit { Level = TestExecutionLevels.Full, FullSuiteRan = full },
                TestShards = [.. suites.Select((counts, index) => new GateShardSuiteEvidence("suite" + index, "dotnet test", 1, "fixed", "hash", "digest", 1, 10,
                    [new(0, "one", 0, 1, 1, 1, 0, GateShardOutcomes.Passed, counts, [])]))],
            });
            return IntegrationGateReceipts.ReadFullRunTestCounts(Assert.Single(Directory.GetFiles(Path.Combine(folder, "post-steps"), "*.log")));
        }

        Assert.Equal(new GateTestCounts(50, 47, 1, 2), Read("full", true, GateVerdictSource.Executed, new(40, 39, 0, 1), new(10, 8, 1, 1))!.Tests);
        Assert.Null(Read("part", false, GateVerdictSource.Executed, new GateTestCounts(40, 39, 0, 1)));
        Assert.Null(Read("cached", true, Enum.GetValues<GateVerdictSource>().First(source => source != GateVerdictSource.Executed), new GateTestCounts(40, 39, 0, 1)));
        Assert.Null(Read("uncounted", true, GateVerdictSource.Executed));
        Assert.Null(IntegrationGateReceipts.ReadFullRunTestCounts(Path.Combine(_root, "gone.log")));
    }

    public void Dispose() => TestTempRoot.TryDelete(_root);
}
