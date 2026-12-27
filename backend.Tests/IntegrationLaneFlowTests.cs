using AgentStudio.Pipeline;
using AgentStudio.Projects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5393: the time between the end of coding and the merge splits into
/// review slot wait, review runs, integration lane wait (with its stored
/// reason), own integration check, and merge and push.
/// </summary>
// clock-independent: every timeline and lane event uses fixed fixture instants; the coordinator test reads only event order.
public sealed class IntegrationLaneFlowTests
{
    private static readonly DateTime T0 = new(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
    private const int CodingEnd = 10;

    [Fact]
    public void A_card_that_waits_only_for_a_review_slot_has_no_lane_wait()
    {
        var row = Card("slot-only", 38,
            E(1, 25, "enqueued"), E(1, 25, "dequeued"),
            E(1, 26, "gate-requested"), E(1, 36, "gate-finished"), E(1, 38, "published"));

        AssertParts(row, reviewSlot: 5, review: 10, lane: 0, check: 10, merge: 3);
        AssertPartsAddUp(row, 38);
    }

    [Fact]
    public void A_card_behind_another_delivery_names_the_delivery()
    {
        var row = Card("behind", 98,
            E(1, 25, "enqueued"), Wait(1, 25, "otherDelivery", blocking: "AGT-9001"), E(1, 85, "dequeued"),
            E(1, 86, "gate-requested"), E(1, 96, "gate-finished"), E(1, 98, "published"));

        AssertParts(row, reviewSlot: 5, review: 10, lane: 60, check: 10, merge: 3);
        AssertPartsAddUp(row, 98);
        var wait = Assert.Single(LaneSegments(row));
        Assert.Equal("otherDelivery", wait.Kind);
        Assert.Equal("AGT-9001", wait.BlockingJobId);
    }

    [Fact]
    public void A_card_held_by_a_quarantine_keeps_the_test_and_repair_card()
    {
        var row = Card("held", 78,
            E(1, 25, "enqueued"),
            Wait(1, 25, "quarantine", test: "Studio.Tests.FlakyTest", repair: "AGT-7000"),
            Wait(1, 55, "otherDelivery", blocking: "AGT-9002"),
            E(1, 65, "dequeued"), E(1, 66, "gate-requested"), E(1, 76, "gate-finished"), E(1, 78, "published"));

        AssertParts(row, reviewSlot: 5, review: 10, lane: 40, check: 10, merge: 3);
        AssertPartsAddUp(row, 78);
        Assert.Equal(30, Reason(row, "quarantine"));
        Assert.Equal(10, Reason(row, "otherDelivery"));
        var quarantine = Assert.Single(LaneSegments(row), s => s.Kind == "quarantine");
        Assert.Equal("Studio.Tests.FlakyTest", quarantine.QuarantineTest);
        Assert.Equal("AGT-7000", quarantine.RepairCardId);
    }

    [Fact]
    public void A_card_with_two_environment_retries_counts_the_retry_gaps_and_the_gate_host_wait()
    {
        var row = Card("retried", 83,
            E(1, 25, "enqueued"), E(1, 25, "dequeued"), E(1, 26, "gate-requested"),
            E(1, 36, "ejected", outcome: "GateEnvironmentFailure"),
            E(2, 46, "enqueued", reason: "gate-environment-retry"), E(2, 46, "dequeued"), E(2, 46, "gate-requested"),
            E(2, 56, "ejected", outcome: "GateEnvironmentFailure"),
            E(3, 66, "enqueued"), E(3, 66, "dequeued"), E(3, 66, "gate-requested"), E(3, 66, "gate-token-waiting"),
            E(3, 71, "gate-token-acquired"), E(3, 81, "gate-finished"), E(3, 83, "published"));

        AssertParts(row, reviewSlot: 5, review: 10, lane: 25, check: 30, merge: 3);
        AssertPartsAddUp(row, 83);
        Assert.Equal(20, Reason(row, "environmentRetry"));
        Assert.Equal(5, Reason(row, "gateHostUnavailable"));
    }

    [Fact]
    public void A_card_without_recorded_reasons_reads_reason_not_recorded()
    {
        var row = Card("older", 78,
            E(1, 25, "enqueued"), E(1, 65, "dequeued"),
            E(1, 66, "gate-requested"), E(1, 76, "gate-finished"), E(1, 78, "published"));

        AssertParts(row, reviewSlot: 5, review: 10, lane: 40, check: 10, merge: 3);
        AssertPartsAddUp(row, 78);
        Assert.Equal(40, Reason(row, "notRecorded"));
    }

    [Fact]
    public void A_card_without_a_lane_file_keeps_its_ledger_lane_wait_as_not_recorded()
    {
        var events = Timeline(40).Concat(
        [
            new TimelineEvent { Ts = T0.AddMinutes(30), Kind = TimelineEventKinds.IntegrationStarted },
            new TimelineEvent { Ts = T0.AddMinutes(39), Kind = TimelineEventKinds.IntegrationSucceeded,
                Details = new() { ["outcome"] = "Merged" } },
        ]).ToList();
        var row = TaskCycleTimeAnalyzer.Analyze(Info("ledger"), events, null).Row!;

        var wait = Assert.Single(LaneSegments(row));
        Assert.Equal("notRecorded", wait.Kind);
        Assert.Equal(5, Part(row, IntegrationLaneAggregates.LaneWait));
        Assert.Equal(9, Part(row, IntegrationLaneAggregates.MergePush));
    }

    [Fact]
    public void The_section_reports_median_p90_reason_shares_and_names_the_blocking_card()
    {
        var analyses = new[]
        {
            Analyze("slot-only", 38, E(1, 25, "enqueued"), E(1, 25, "dequeued"), E(1, 38, "published")),
            Analyze("behind", 98, E(1, 25, "enqueued"), Wait(1, 25, "otherDelivery", blocking: "agt-9001-id"),
                E(1, 85, "dequeued"), E(1, 98, "published")),
            Analyze("held", 78, E(1, 25, "enqueued"),
                Wait(1, 25, "quarantine", test: "Studio.Tests.FlakyTest", repair: "AGT-7000"),
                Wait(1, 55, "otherDelivery", blocking: "AGT-9002"), E(1, 65, "dequeued"), E(1, 78, "published")),
            Analyze("older", 78, E(1, 25, "enqueued"), E(1, 65, "dequeued"), E(1, 78, "published")),
        };
        var cards = new[]
        {
            new TaskInfo { Id = "agt-9001-id", Key = "AGT-9001", TaskKey = "AGT-9001", WatchPath = "/project", Title = "Blocker" },
            new TaskInfo { Id = "agt-7000-id", Key = "AGT-7000", TaskKey = "AGT-7000", WatchPath = "/project", Title = "Repair" },
        };

        var lane = ProjectCycleTimeService.BuildResponse("Demo", null, null, "all", T0.AddDays(1), null, analyses,
            cards: cards).IntegrationLane!;

        Assert.Equal(3, lane.Wait.Count);
        Assert.Equal(40 * 60, lane.Wait.P50);
        Assert.Equal(60 * 60, lane.Wait.P90);
        Assert.Equal(IntegrationLaneAggregates.Parts, lane.AfterCoding.Select(p => p.Id));
        Assert.Equal("Waiting for the integration lane", lane.AfterCoding[2].Label);
        Assert.Equal(1, lane.Reasons.Sum(r => r.Share), 3);
        Assert.Equal(70 * 60, lane.Reasons.Single(r => r.Reason == "otherDelivery").Seconds);
        Assert.Equal("Another delivery is checked", lane.Reasons.Single(r => r.Reason == "otherDelivery").Label);
        Assert.Equal(40 * 60, lane.Reasons.Single(r => r.Reason == "notRecorded").Seconds);

        var longest = lane.LongestWaits[0];
        Assert.Equal("BEHIND", longest.TaskKey);
        Assert.Equal(60 * 60, longest.Seconds);
        Assert.Equal("otherDelivery", longest.Reason);
        Assert.Equal(new IntegrationLaneCardRef("AGT-9001", "agt-9001-id", "/project"), longest.BlockingCard);

        var quarantined = lane.LongestWaits.Single(w => w.TaskKey == "HELD");
        Assert.Equal("quarantine", quarantined.Reason);
        Assert.Equal("Studio.Tests.FlakyTest", quarantined.QuarantineTest);
        Assert.Equal("agt-7000-id", quarantined.RepairCard!.TaskId);
    }

    [Fact]
    public void The_run_time_cards_split_the_lane_wait_from_the_review_waits()
    {
        var row = Card("behind", 98,
            E(1, 25, "enqueued"), Wait(1, 25, "otherDelivery", blocking: "AGT-9001"), E(1, 85, "dequeued"),
            E(1, 98, "published"));

        var waits = RunTimeCardReport.Waits(row);

        Assert.Equal(5 * 60, waits[RunTimeCardReport.ReviewSlot]);
        Assert.Equal(60 * 60, waits[RunTimeCardReport.IntegrationLane]);
        Assert.Equal(0, waits[RunTimeCardReport.GateQueue]);
        Assert.Equal(RunTimeCardReport.WaitKeys.OrderBy(k => k), waits.Keys.OrderBy(k => k));
    }

    [Theory]
    [InlineData("Quarantine q-1: Studio.Tests.FlakyTest holds backend/Features; repair AGT-7000.")]
    [InlineData("Active quarantine hold: delivery merge-base paths are unavailable. Waiting for Studio.Tests.FlakyTest repair AGT-7000.")]
    public void Quarantine_sentences_yield_the_test_and_the_repair_card(string text)
    {
        var wait = IntegrationLaneWaitReasons.Classify(new IntegrationLaneWaitFacts(QuarantineHold: text))!;

        Assert.Equal(IntegrationLaneWaitReasons.Quarantine, wait.Reason);
        Assert.Equal("Studio.Tests.FlakyTest", wait.QuarantineTest);
        Assert.Equal("AGT-7000", wait.RepairCardId);
    }

    [Fact]
    public void Classify_names_each_lane_wait_and_nothing_for_the_free_head()
    {
        Assert.Equal(IntegrationLaneWaitReasons.OtherHold,
            IntegrationLaneWaitReasons.Classify(new(CatalogWait: "runtime catalog pending"))!.Reason);
        var held = IntegrationLaneWaitReasons.Classify(new(ConflictHolder: "AGT-5"))!;
        Assert.Equal((IntegrationLaneWaitReasons.OtherDelivery, "AGT-5"), (held.Reason, held.BlockingJobId));
        Assert.Equal(IntegrationLaneWaitReasons.EnvironmentRetry,
            IntegrationLaneWaitReasons.Classify(new(RetryBackoff: true, LastHeldOutcome: "StaleBase"))!.Reason);
        Assert.Equal(IntegrationLaneWaitReasons.Quarantine, IntegrationLaneWaitReasons.Classify(new(RetryBackoff: true,
            LastHeldOutcome: "BlockedFailingArea", LastHeldReason: "Quarantine q: T holds a; repair AGT-1."))!.Reason);
        var behind = IntegrationLaneWaitReasons.Classify(new(Eligible: true, AheadJobId: "AGT-1"))!;
        Assert.Equal((IntegrationLaneWaitReasons.OtherDelivery, "AGT-1"), (behind.Reason, behind.BlockingJobId));
        Assert.Null(IntegrationLaneWaitReasons.Classify(new(Eligible: true)));
        Assert.Equal(IntegrationLaneWaitReasons.OtherHold, IntegrationLaneWaitReasons.Classify(new())!.Reason);
    }

    [Fact]
    public void NextToStore_skips_repeats_and_bounds_the_history_per_delivery()
    {
        var behindOne = new IntegrationLaneWait(IntegrationLaneWaitReasons.OtherDelivery, "AGT-1");
        var behindTwo = new IntegrationLaneWait(IntegrationLaneWaitReasons.OtherDelivery, "AGT-2");
        var max = IntegrationLaneWaitReasons.MaxChangesPerDelivery;

        Assert.Same(behindOne, IntegrationLaneWaitReasons.NextToStore(behindOne, null, 0));
        Assert.Null(IntegrationLaneWaitReasons.NextToStore(behindOne with { Detail = "new text" }, behindOne, 1));
        Assert.Same(behindTwo, IntegrationLaneWaitReasons.NextToStore(behindTwo, behindOne, max - 2));
        var last = IntegrationLaneWaitReasons.NextToStore(behindOne, behindTwo, max - 1)!;
        Assert.Equal(IntegrationLaneWaitReasons.NotRecorded, last.Reason);
        Assert.Equal(IntegrationLaneWaitReasons.LimitReachedDetail, last.Detail);
        Assert.Null(IntegrationLaneWaitReasons.NextToStore(behindTwo, last, max));
    }

    [Fact]
    public async Task The_coordinator_stores_each_reason_change_once_in_the_lane_events()
    {
        var root = Path.Combine(Path.GetTempPath(), "lane-wait-" + Guid.NewGuid().ToString("N"));
        var folders = new[] { "AGT-1", "AGT-2", "AGT-3" }.ToDictionary(id => id, id => Directory.CreateDirectory(Path.Combine(root, id)).FullName);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var headStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quarantined = 1;
        var timeout = TimeSpan.FromSeconds(30);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            async request =>
            {
                if (request.JobId == "AGT-1")
                {
                    headStarted.TrySetResult();
                    await release.Task;
                }
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged);
            },
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            quarantineHold: request => request.JobId == "AGT-3" && Volatile.Read(ref quarantined) == 1
                ? "Quarantine q-1: Studio.Tests.FlakyTest holds backend/Features; repair AGT-7000." : null)
        {
            HoldRetryDelay = TimeSpan.FromMilliseconds(20),
        };
        try
        {
            var head = coordinator.EnqueueAsync(Request("AGT-1", folders["AGT-1"], 0));
            await headStarted.Task.WaitAsync(timeout);
            var second = coordinator.EnqueueAsync(Request("AGT-2", folders["AGT-2"], 1));
            var third = coordinator.EnqueueAsync(Request("AGT-3", folders["AGT-3"], 2));
            Assert.True(SpinWait.SpinUntil(() => Waits("AGT-3").Any() && Waits("AGT-2").Any(), timeout));
            // Several more board publications while nothing changes store nothing new.
            await Task.Delay(200);

            var behind = Assert.Single(Waits("AGT-2"));
            Assert.Equal((IntegrationLaneWaitReasons.OtherDelivery, "AGT-1"), (behind.WaitReason, behind.BlockingJobId));
            var hold = Assert.Single(Waits("AGT-3"));
            Assert.Equal((IntegrationLaneWaitReasons.Quarantine, "Studio.Tests.FlakyTest", "AGT-7000"),
                (hold.WaitReason, hold.QuarantineTest, hold.RepairCardId));

            Volatile.Write(ref quarantined, 0);
            release.SetResult();
            await Task.WhenAll(head, second, third).WaitAsync(timeout);
            var events = IntegrationLaneEvents.Read(folders["AGT-2"]).Select(e => e.Kind).ToList();
            Assert.True(events.IndexOf(IntegrationLaneWaitReasons.EventKind) < events.IndexOf("dequeued"));
        }
        finally
        {
            release.TrySetResult();
            Directory.Delete(root, recursive: true);
        }

        IEnumerable<IntegrationLaneEvent> Waits(string id) => IntegrationLaneEvents.Read(folders[id])
            .Where(e => e.Kind == IntegrationLaneWaitReasons.EventKind);
    }

    private static TaskCycleTime Card(string id, int mergedAt, params IntegrationLaneEvent[] lane)
        => Analyze(id, mergedAt, lane).Row!;

    private static TaskCycleAnalysis Analyze(string id, int mergedAt, params IntegrationLaneEvent[] lane)
        => TaskCycleTimeAnalyzer.Analyze(Info(id), Timeline(mergedAt), null,
            laneEvidence: IntegrationLaneFlowEvidence.Build(lane));

    /// <summary>Coding ends at minute 10, review claim at 15, aspect verdict at 25, merge at <paramref name="mergedAt"/>.</summary>
    private static List<TimelineEvent> Timeline(int mergedAt) =>
    [
        new() { Ts = T0, Kind = TimelineEventKinds.PromptCreated, Details = new() { ["targetState"] = TaskStates.Progress } },
        Lane(CodingEnd, TaskStates.Progress, TaskStates.AutoReview, "delivered"),
        new() { Ts = T0.AddMinutes(15), Kind = TimelineEventKinds.ReviewAttemptClaimed, RunId = "review_a",
            Details = new() { ["attemptId"] = "review_a", ["executorId"] = "review-host" } },
        new() { Ts = T0.AddMinutes(25), Kind = TimelineEventKinds.PostStepFinished, RunId = "review_a",
            Details = new() { ["attemptId"] = "review_a", ["pipelineStepId"] = "aspect-code-quality", ["durationMs"] = "600000" } },
        Lane(mergedAt, TaskStates.AutoReview, TaskStates.HumanReview, "integrated"),
        Lane(mergedAt + 30, TaskStates.HumanReview, TaskStates.Completed, "accepted", "human:operator"),
    ];

    private static TimelineEvent Lane(int minute, string from, string to, string cause, string actor = "system") => new()
    {
        Ts = T0.AddMinutes(minute), Kind = TimelineEventKinds.LaneChanged, Actor = actor,
        Details = new() { ["from"] = from, ["to"] = to, ["cause"] = cause },
    };

    private static TaskInfo Info(string id) => new()
    {
        Id = id, Key = id.ToUpperInvariant(), TaskKey = id.ToUpperInvariant(), State = TaskStates.Completed,
        Title = id, CreatedAt = T0, EnteredLaneAt = T0.AddHours(8), WatchPath = "/project",
    };

    private static IntegrationLaneEvent E(long sequence, int minute, string kind, string? outcome = null, string? reason = null)
        => new("project", "card", sequence, new DateTimeOffset(T0.AddMinutes(minute)), kind, Outcome: outcome, Reason: reason);

    private static IntegrationLaneEvent Wait(long sequence, int minute, string reason, string? blocking = null,
        string? test = null, string? repair = null)
        => E(sequence, minute, IntegrationLaneWaitReasons.EventKind) with
        { WaitReason = reason, BlockingJobId = blocking, QuarantineTest = test, RepairCardId = repair };

    private static RemoteDeliveryIntegrationRequest Request(string jobId, string folder, int minute)
        => new("project", jobId, folder, "/project", "develop", IntegrationStrategies.DirectMerge, PipelineTypes.Task,
            new DateTimeOffset(2026, 12, 20, 8, minute, 0, TimeSpan.Zero));

    private static IEnumerable<FlowSegment> LaneSegments(TaskCycleTime row)
        => row.Flow!.Segments.Where(s => s.Resource == IntegrationLaneFlowEvidence.Resource);

    private static double Part(TaskCycleTime row, string part)
        => row.Flow!.Segments.Where(s => IntegrationLaneAggregates.PartOf(s) == part).Sum(s => s.Seconds) / 60;

    private static double Reason(TaskCycleTime row, string reason)
        => LaneSegments(row).Where(s => s.Kind == reason).Sum(s => s.Seconds) / 60;

    private static void AssertParts(TaskCycleTime row, double reviewSlot, double review, double lane, double check, double merge)
    {
        Assert.Equal(reviewSlot, Part(row, IntegrationLaneAggregates.ReviewSlotWait), 3);
        Assert.Equal(review, Part(row, IntegrationLaneAggregates.ReviewRuns), 3);
        Assert.Equal(lane, Part(row, IntegrationLaneAggregates.LaneWait), 3);
        Assert.Equal(check, Part(row, IntegrationLaneAggregates.OwnCheck), 3);
        Assert.Equal(merge, Part(row, IntegrationLaneAggregates.MergePush), 3);
    }

    /// <summary>Every second from the end of coding to the merge belongs to exactly one of the five parts.</summary>
    private static void AssertPartsAddUp(TaskCycleTime row, int mergedAt)
    {
        var from = T0.AddMinutes(CodingEnd);
        var to = T0.AddMinutes(mergedAt);
        var window = row.Flow!.Segments.Where(s => s.Start >= from && s.End <= to).ToList();
        Assert.All(window, s => Assert.NotNull(IntegrationLaneAggregates.PartOf(s)));
        Assert.Equal((to - from).TotalSeconds, window.Sum(s => s.Seconds), 3);
        Assert.Equal((to - from).TotalSeconds,
            IntegrationLaneAggregates.Parts.Sum(part => Part(row, part)) * 60, 3);
    }
}
