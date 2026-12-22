using AgentStudio.Gates;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5342: processor share, lanes and suite weights of the full merge check.</summary>
public sealed class GateFullCheckPlanTests : IDisposable
{
    private const int Cores = 28;
    private const int Slots = 4;
    private const int Partitions = Slots + 1;

    // Measured suite times of the Studio full check (AGT-5321): tools-contract,
    // backend, backend-isolated, runner, task-server, orchestrator-engine,
    // frontend unit and k8s package.
    private static readonly int[] Measured = [95, 600, 10, 420, 450, 35, 360, 60];

    private readonly TempWorkspace _workspace = new("full-check-plan");

    public void Dispose() => _workspace.Dispose();

    [Theory]
    [InlineData(0, 0, 28)]
    [InlineData(1, 0, 28)]
    [InlineData(2, 0, 28)]
    [InlineData(3, 0, 28)]
    [InlineData(0, 1, 23)]
    [InlineData(1, 1, 23)]
    [InlineData(2, 1, 23)]
    [InlineData(3, 1, 23)]
    public void Full_check_gets_the_processors_no_other_check_holds(int borrowed, int otherChecks, int processors)
    {
        var share = GateFullSuiteSchedule.Share(Cores, Partitions, borrowed, otherChecks);

        Assert.Equal(5, share.PerPartition);
        Assert.Equal(processors, share.Processors);
        Assert.Equal(borrowed, share.Borrowed);
        Assert.Equal(otherChecks, share.HeldByOthers);
        var lanes = GateFullSuiteSchedule.LaneCount(Measured, share.Processors, 1 + borrowed);
        Assert.InRange(lanes, 3, share.Processors / GateFullSuiteSchedule.MinimumLaneProcessors);
        // The backend suite alone bounds the phase: no lane waits behind it.
        Assert.Equal(600, GateFullSuiteSchedule.Makespan(Measured, lanes));
        Assert.Equal(GateFullSuiteSchedule.Makespan(Measured, Measured.Length), GateFullSuiteSchedule.Makespan(Measured, lanes));
        var allocation = GateFullSuiteSchedule.Allocate(share.Processors,
            GateFullSuiteSchedule.Lanes(Measured, lanes).Select(lane => lane.Sum(index => Measured[index])).ToArray(),
            Math.Min(share.PerPartition, share.Processors / lanes));
        Assert.Equal(share.Processors, allocation.Sum());
        Assert.Equal(allocation.Max(), allocation[0]);
    }

    [Fact]
    public void Earlier_plan_with_two_borrowed_slots_ran_two_lanes_and_now_runs_at_least_three()
    {
        // Before AGT-5342 the share was the own and borrowed slots (3 x 5) and
        // three or more slots left one share for the longest lane: 2 lanes.
        var share = GateFullSuiteSchedule.Share(Cores, Partitions, borrowed: 2, heldByOthers: 0);
        Assert.True(GateFullSuiteSchedule.LaneCount(Measured, share.Processors, 3) >= 3);
        Assert.Equal(1020, GateFullSuiteSchedule.Makespan(Measured, 2));
        Assert.Equal(600, GateFullSuiteSchedule.Makespan(Measured, GateFullSuiteSchedule.LaneCount(Measured, share.Processors, 3)));
    }

    [Fact]
    public void Lanes_stay_below_three_only_when_the_share_or_the_commands_do_not_allow_three()
    {
        Assert.Equal(2, GateFullSuiteSchedule.LaneCount(Measured, 8, 1));
        Assert.Equal(1, GateFullSuiteSchedule.LaneCount(Measured, 5, 1));
        Assert.Equal(2, GateFullSuiteSchedule.LaneCount([600, 10], 28, 5));
        // One dominant suite still gets three lanes when the share allows them.
        Assert.Equal(3, GateFullSuiteSchedule.LaneCount([1000, 10, 10, 10], 28, 5));
        // Without a processor share (hermetic runs) the granted slots decide.
        Assert.Equal(2, GateFullSuiteSchedule.LaneCount(Measured, null, 2));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_check_that_starts_later_still_gets_its_own_share(int borrowedByFirst)
    {
        var first = GateFullSuiteSchedule.Share(Cores, Partitions, borrowedByFirst, heldByOthers: 0);
        // The later check sees the first check's own and borrowed parts as held.
        var later = GateFullSuiteSchedule.Share(Cores, Partitions, borrowed: 0, heldByOthers: 1 + borrowedByFirst);

        Assert.Equal(Cores, first.Processors);
        Assert.True(later.Processors >= later.PerPartition);
        Assert.Equal(Cores - (1 + borrowedByFirst) * later.PerPartition, later.Processors);
        // A count above the other parts can never take this check's own part.
        Assert.Equal(later.PerPartition + Cores % Partitions,
            GateFullSuiteSchedule.Share(Cores, Partitions, borrowed: 0, heldByOthers: 99).Processors);
    }

    [Fact]
    public void Recorded_times_change_the_order_of_the_suites()
    {
        // Declared runner 90 s, task server 150 s: the task server starts first.
        var declared = new[]
        {
            GateFullSuiteSchedule.SuiteWeight(90, []),
            GateFullSuiteSchedule.SuiteWeight(150, [400, 410]),
        };
        Assert.All(declared, weight => Assert.Equal(GateFullSuiteSchedule.DeclaredWeight, weight.Source));
        Assert.Equal([1, 0], GateFullSuiteSchedule.Lanes(declared.Select(item => item.Seconds).ToArray(), 1)[0]);

        // Three recorded runs of the runner suite replace its declared time with their median.
        var recorded = new[]
        {
            GateFullSuiteSchedule.SuiteWeight(90, [430, 400.2, 445]),
            GateFullSuiteSchedule.SuiteWeight(150, [400, 410]),
        };
        Assert.Equal((430, GateFullSuiteSchedule.RecordedWeight), recorded[0]);
        Assert.Equal([0, 1], GateFullSuiteSchedule.Lanes(recorded.Select(item => item.Seconds).ToArray(), 1)[0]);
        Assert.Equal((408, GateFullSuiteSchedule.RecordedWeight), GateFullSuiteSchedule.SuiteWeight(150, [400, 405, 410, 420]));
        Assert.Equal((GateFullSuiteSchedule.DefaultWeightSeconds, GateFullSuiteSchedule.DefaultWeight),
            GateFullSuiteSchedule.SuiteWeight(null, [double.NaN, -1, 5]));
    }

    [Fact]
    public async Task Suite_history_keeps_recent_runs_per_project_and_survives_a_damaged_file()
    {
        var root = _workspace.Combine("durations");
        var history = new GateSuiteDurationHistory(root);
        for (var run = 0; run < GateSuiteDurationHistory.HistoryLength + 2; run++)
            await history.RecordAsync("studio", "runner-routine", TimeSpan.FromSeconds(400 + run), CancellationToken.None);
        await history.RecordAsync("other", "runner-routine", TimeSpan.FromSeconds(5), CancellationToken.None);

        var runs = new GateSuiteDurationHistory(root).Read("studio")["runner-routine"];
        Assert.Equal(GateSuiteDurationHistory.HistoryLength, runs.Count);
        Assert.Equal(402, runs[0]);
        Assert.Equal([5d], new GateSuiteDurationHistory(root).Read("other")["runner-routine"]);

        foreach (var file in Directory.GetFiles(root, "*.json")) File.WriteAllText(file, "{");
        Assert.Empty(history.Read("studio"));
        await history.RecordAsync("studio", "runner-routine", TimeSpan.FromSeconds(1), CancellationToken.None);
        Assert.Equal([1d], history.Read("studio")["runner-routine"]);
    }
}
