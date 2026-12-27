using AgentStudio.Gates;
using AgentStudio.Pipeline;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5342: the full check's processors, lanes and suite order.</summary>
public sealed class GateFullCheckShareTests : IDisposable
{
    // The gate host of AGT-5321: 28 processors, four slots and the integration lane, 28 / 5 = 5 per share.
    private const int Cores = 28;
    private const int Slots = 4;

    private readonly TempWorkspace _workspace = new("gate-full-check-share");

    public void Dispose() => _workspace.Dispose();

    // A long full check borrows from the three shared slots; the short slot stays open to short checks.
    // Without another running check only the shared slots it did not borrow are held; another
    // running check holds the short slot as well.
    [Theory]
    [InlineData(0, false, 13, 3, 4)]
    [InlineData(1, false, 18, 3, 5)]
    [InlineData(2, false, 23, 3, 5)]
    [InlineData(3, false, 28, 4, 5)]
    [InlineData(0, true, 8, 2, 4)]
    [InlineData(1, true, 13, 3, 4)]
    [InlineData(2, true, 18, 3, 5)]
    [InlineData(3, true, 23, 3, 5)]
    public void Full_check_takes_every_processor_no_other_admitted_check_holds(
        int borrowed, bool anotherCheck, int processors, int lanes, int laneMinimum)
    {
        var heldByOthers = 3 - borrowed + (anotherCheck ? 1 : 0);

        var share = GateFullSuiteSchedule.Share(Cores, Slots, borrowed, heldByOthers);

        Assert.Equal(5, share.PerSlot);
        Assert.Equal(processors, share.Processors);
        Assert.Equal(lanes, share.Lanes);
        Assert.Equal(laneMinimum, share.LaneMinimum);
        // More than the slots it holds: before AGT-5342 the check got (1 + borrowed) * 5 processors.
        Assert.True(share.Processors > (1 + borrowed) * share.PerSlot);
        Assert.Equal(share.Processors, GateFullSuiteSchedule.Allocate(share.Processors,
            Enumerable.Repeat(60, share.Lanes).ToArray(), share.LaneMinimum).Sum());
        Assert.Contains($"borrowed-slots={borrowed}", share.Describe());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(9)]
    public void Full_check_runs_three_lanes_once_each_gets_three_processors(int heldByOthers)
    {
        var share = GateFullSuiteSchedule.Share(Cores, Slots, 0, heldByOthers);

        Assert.InRange(share.Processors, share.PerSlot, Cores);
        Assert.True(share.Processors < 9 || share.Lanes >= 3, share.Describe());
        Assert.True(share.Lanes * share.LaneMinimum <= share.Processors, share.Describe());
    }

    [Fact]
    public void Hosts_below_nine_processors_keep_the_slot_rule()
    {
        // 4 cores and one slot: two shares of 2 processors, one lane each.
        Assert.Equal(2, GateFullSuiteSchedule.Share(4, 1, 0, 0).Lanes);
        Assert.Equal(2, GateFullSuiteSchedule.Share(8, 1, 0, 0).Lanes);
        Assert.Equal(3, GateFullSuiteSchedule.Share(9, 1, 0, 0).Lanes);
        Assert.Equal(1, GateFullSuiteSchedule.Share(1, 4, 0, 4).Processors);
    }

    [Fact]
    public async Task A_check_that_starts_later_still_gets_its_own_share()
    {
        var slots = new MachineGateSlots(_workspace.Combine("gate"));
        // The full check holds the integration lane and borrows every shared slot that is free.
        using var lane = await slots.AcquireAsync(Slots, TimeSpan.FromSeconds(5), null, CancellationToken.None,
            GateDurationClass.Long, integrationPriority: true);
        Assert.NotNull(lane);
        var borrowed = await slots.TryAcquireFreeAsync(Slots, Slots, CancellationToken.None, GateDurationClass.Long);
        try
        {
            Assert.Equal(3, borrowed.Count);
            var held = await slots.CountHeldAsync(Slots, CancellationToken.None);
            var first = GateFullSuiteSchedule.Share(Cores, Slots, borrowed.Count, held - 1 - borrowed.Count);
            Assert.Equal(Cores, first.Processors);

            // The probe released the short slot: a short check that starts later is admitted at once.
            using var later = await slots.AcquireAsync(Slots, TimeSpan.FromSeconds(5), null, CancellationToken.None,
                GateDurationClass.Short);
            Assert.NotNull(later);
            Assert.Equal(GateSlotFairnessPolicy.ReservedSlot(Slots), later!.Slot);

            // The next phase of the full check leaves the later check its share.
            held = await slots.CountHeldAsync(Slots, CancellationToken.None);
            Assert.Equal(Slots + 1, held);
            var next = GateFullSuiteSchedule.Share(Cores, Slots, borrowed.Count, held - 1 - borrowed.Count);
            Assert.Equal(Cores - next.PerSlot, next.Processors);

            // A second full check that starts later sees the first one's lane and borrowed slots as held.
            var second = GateFullSuiteSchedule.Share(Cores, Slots, 0, 1 + borrowed.Count);
            Assert.True(second.Processors >= second.PerSlot, second.Describe());
        }
        finally
        {
            foreach (var lease in borrowed) lease.Dispose();
        }
    }

    [Fact]
    public async Task Counting_held_slots_releases_every_probe()
    {
        var slots = new MachineGateSlots(_workspace.Combine("probe"));
        Assert.Equal(0, await slots.CountHeldAsync(Slots, CancellationToken.None));
        using var one = await slots.AcquireAsync(Slots, TimeSpan.FromSeconds(5), null, CancellationToken.None);
        Assert.Equal(1, await slots.CountHeldAsync(Slots, CancellationToken.None));
        var free = await slots.TryAcquireFreeAsync(Slots, Slots, CancellationToken.None);
        try
        {
            Assert.Equal(Slots - 1, free.Count);
            Assert.Equal(Slots, await slots.CountHeldAsync(Slots, CancellationToken.None));
        }
        finally
        {
            foreach (var lease in free) lease.Dispose();
        }
    }

    [Fact]
    public void Recorded_times_change_the_order_of_the_suites()
    {
        // Declared times before AGT-5342; the runner suite was declared with 90 s and takes longer than the Task Server.
        string[] suites = ["backend-routine", "task-server-routine", "runner-routine", "tools-contract", "backend-isolated-routine"];
        int[] declared = [1440, 150, 90, 30, 30];
        var recorded = new Dictionary<string, IReadOnlyList<double>>
        {
            ["backend-routine"] = [610, 590, 600],
            ["task-server-routine"] = [455, 440, 450, 460],
            ["runner-routine"] = [470, 480, 500],
            ["tools-contract"] = [95, 95, 95],
            ["backend-isolated-routine"] = [10, 10],
        };

        var before = suites.Select((_, index) => GateFullSuiteSchedule.Estimate(declared[index], null)).ToArray();
        var after = suites.Select((suite, index) =>
            GateFullSuiteSchedule.Estimate(declared[index], recorded.GetValueOrDefault(suite))).ToArray();
        var weightsBefore = before.Select(estimate => estimate.Seconds).ToArray();
        var weightsAfter = after.Select(estimate => estimate.Seconds).ToArray();

        Assert.All(before, estimate => Assert.Equal(GateSuiteEstimate.Declared, estimate.Source));
        Assert.Equal([600, 452, 480, 95, 30], weightsAfter);
        // Two records of the isolated suite are not enough; its declared time stays.
        Assert.Equal(GateSuiteEstimate.Declared, after[4].Source);

        var lanesBefore = GateFullSuiteSchedule.Lanes(weightsBefore, 3);
        var lanesAfter = GateFullSuiteSchedule.Lanes(weightsAfter, 3);
        Assert.Equal([[0], [1], [2, 3, 4]], lanesBefore.Select(lane => lane.ToArray()));
        // The runner suite now starts second and the Task Server suite takes the third lane.
        Assert.Equal([[0], [2, 4], [1, 3]], lanesAfter.Select(lane => lane.ToArray()));
        Assert.Equal(1_440_000, GateFullSuiteSchedule.ModelledMs(lanesBefore, weightsBefore));
        Assert.Equal(600_000, GateFullSuiteSchedule.ModelledMs(lanesAfter, weightsAfter));
    }

    [Fact]
    public void Too_few_records_keep_the_declared_time()
    {
        Assert.Equal(new GateSuiteEstimate(420, GateSuiteEstimate.Declared),
            GateFullSuiteSchedule.Estimate(420, [100, 120]));
        Assert.Equal(new GateSuiteEstimate(60, GateSuiteEstimate.Default), GateFullSuiteSchedule.Estimate(null, null));
        // Only the last ten runs count.
        var history = Enumerable.Repeat(1000d, 10).Concat(Enumerable.Repeat(100d, 10)).ToArray();
        Assert.Equal(100, GateFullSuiteSchedule.Estimate(30, history).Seconds);
    }

    [Fact]
    public async Task History_keeps_the_last_ten_runs_per_project_and_survives_a_broken_file()
    {
        var root = _workspace.Combine("durations");
        var history = new GateSuiteDurationHistory(root);
        for (var run = 1; run <= 12; run++)
            await history.RecordAsync("studio", new Dictionary<string, double> { ["runner-routine"] = run * 10 },
                CancellationToken.None);
        await history.RecordAsync("other", new Dictionary<string, double> { ["runner-routine"] = 5 }, CancellationToken.None);

        var runs = history.Read("studio")["runner-routine"];
        Assert.Equal(Enumerable.Range(3, 10).Select(run => run * 10d), runs);
        Assert.Equal(new GateSuiteEstimate(75, GateSuiteEstimate.RecordedMedian),
            GateFullSuiteSchedule.Estimate(90, runs));
        Assert.Equal([5d], history.Read("other")["runner-routine"]);

        foreach (var file in Directory.GetFiles(root, "*.json")) File.WriteAllText(file, "{not json");
        Assert.Empty(history.Read("studio"));
        await history.RecordAsync("studio", new Dictionary<string, double> { ["runner-routine"] = 420 }, CancellationToken.None);
        Assert.Equal([420d], history.Read("studio")["runner-routine"]);
    }
}
