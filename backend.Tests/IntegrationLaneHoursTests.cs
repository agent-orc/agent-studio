using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>Hourly integration-lane report over lane event files (AGT-4658).</summary>
public sealed class IntegrationLaneHoursTests : IDisposable
{
    // Injected clock: the report window ends at this instant.
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 11, 50, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lane-hours-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Hourly_numbers_match_the_lane_event_fixture()
    {
        var (first, second) = WriteFixture();

        var response = GateEconomicsProjection.LaneHours(
            [("Alpha", first), ("Alpha", second)], ["Alpha"], project: null, hours: 24, now: Now);

        Assert.Equal(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero), response.FromUtc);
        Assert.Equal(2, response.Rows.Count);
        var ten = response.Rows[0];
        Assert.Equal(At(10, 0), ten.HourUtc);
        Assert.Equal([Ref("A-1", 1), Ref("A-2", 2)], ten.Integrated);
        Assert.Equal([Ref("A-3", 3)], ten.ConflictBeforeGate);
        Assert.Empty(ten.ConflictAfterGate);
        Assert.Empty(ten.GateRed);
        Assert.Equal([Ref("A-2", 2)], ten.TrainMembers);
        Assert.Equal(0.5, ten.TrainShare);

        var queue = Stage(ten, IntegrationLaneHours.QueueWait);
        Assert.Equal([300_000L, 1_260_000L, 1_200_000L], queue.Samples.Select(sample => sample.Ms));
        Assert.Equal(1_200_000, queue.MedianMs);
        Assert.Equal(1_248_000, queue.P90Ms);
        Assert.Equal([2_000L, 1_000L, 0L], Stage(ten, IntegrationLaneHours.MergeLockWait).Samples.Select(s => s.Ms));
        Assert.Equal([4_000L, 3_000L, 500L], Stage(ten, IntegrationLaneHours.Merge).Samples.Select(s => s.Ms));
        // The train member reused a compile: no gate ran, so it has no gate stage.
        var gate = Stage(ten, IntegrationLaneHours.GateRun);
        Assert.Equal([Ref("A-1", 1)], gate.Samples.Select(s => Ref(s.JobId, s.Sequence)));
        Assert.Equal(1_200_000, gate.MedianMs);
        Assert.Equal(60_000, Stage(ten, IntegrationLaneHours.GateTokenWait).MedianMs);
        var push = Stage(ten, IntegrationLaneHours.Push);
        Assert.Equal(8_000, push.MedianMs);
        Assert.Equal(8_800, push.P90Ms);
        Assert.All(ten.Stages, stage => Assert.Empty(stage.Unknown));

        var eleven = response.Rows[1];
        Assert.Equal(At(11, 0), eleven.HourUtc);
        Assert.Equal([Ref("A-4", 4)], eleven.Integrated);
        Assert.Empty(eleven.ConflictBeforeGate);
        Assert.Equal([Ref("A-5", 5)], eleven.ConflictAfterGate);
        Assert.Equal([Ref("A-6", 6)], eleven.GateRed);
        Assert.Empty(eleven.TrainMembers);
        Assert.Equal(0, eleven.TrainShare);
        // A-5 was dequeued without a recorded enqueue: its wait is unknown.
        var lateQueue = Stage(eleven, IntegrationLaneHours.QueueWait);
        Assert.Equal([Ref("A-5", 5)], lateQueue.Unknown);
        Assert.Equal([120_000L, 600_000L], lateQueue.Samples.Select(s => s.Ms));
        // The legacy A-4 rows carry no token wait and no push duration.
        Assert.Equal([Ref("A-4", 4)], Stage(eleven, IntegrationLaneHours.GateTokenWait).Unknown);
        Assert.Equal([5_000L, 0L], Stage(eleven, IntegrationLaneHours.GateTokenWait).Samples.Select(s => s.Ms));
        Assert.Equal([1_000_000L, 300_000L, 600_000L], Stage(eleven, IntegrationLaneHours.GateRun).Samples.Select(s => s.Ms));
        var legacyPush = Stage(eleven, IntegrationLaneHours.Push);
        Assert.Equal([Ref("A-4", 4)], legacyPush.Unknown);
        Assert.Null(legacyPush.MedianMs);
        Assert.Empty(Stage(eleven, IntegrationLaneHours.MergeLockWait).Samples);
    }

    [Fact]
    public void Old_rows_without_stage_fields_load_and_count_as_unknown()
    {
        var folder = Folder("legacy");
        File.WriteAllLines(Path.Combine(folder, IntegrationLaneEvents.FileName),
        [
            Legacy("L-1", 7, At(9, 0), "enqueued"),
            Legacy("L-1", 7, At(9, 1), "dequeued"),
            Legacy("L-1", 7, At(9, 2), "merge-finished"),
            Legacy("L-1", 7, At(9, 3), "gate-requested"),
            Legacy("L-1", 7, At(9, 20), "gate-finished"),
            Legacy("L-1", 7, At(9, 21), "published"),
        ]);

        var row = Assert.Single(GateEconomicsProjection.LaneHours(
            [("Alpha", folder)], ["Alpha"], "alpha", hours: 24, now: Now).Rows);

        Assert.Equal([Ref("L-1", 7)], row.Integrated);
        Assert.Equal(60_000, Stage(row, IntegrationLaneHours.QueueWait).MedianMs);
        foreach (var stage in new[] { IntegrationLaneHours.Merge, IntegrationLaneHours.GateTokenWait,
                     IntegrationLaneHours.GateRun, IntegrationLaneHours.Push })
        {
            Assert.Equal([Ref("L-1", 7)], Stage(row, stage).Unknown);
            Assert.Null(Stage(row, stage).MedianMs);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unfinished_gate_request_makes_gate_timings_unknown_even_after_a_finished_attempt(bool verdictReused)
    {
        var folder = Folder("open-gate");
        void Add(string kind, DateTimeOffset at, long? queueWaitMs = null, long? durationMs = null, int? gateAttempts = null)
            => IntegrationLaneEvents.Append(folder, "Alpha", "G-1", kind, sequence: 3, atUtc: at,
                queueWaitMs: queueWaitMs, durationMs: durationMs, outcome: kind == "gate-finished" ? "Ok" : null,
                gateAttempts: gateAttempts);
        Add("enqueued", At(9, 0));
        Add("dequeued", At(9, 1));
        Add("gate-requested", At(9, 2));
        Add("gate-finished", At(9, 10), queueWaitMs: 30_000, durationMs: 400_000, gateAttempts: 1);
        // The second request has no timed finish, even if a later verdict is reused.
        Add("gate-requested", At(9, 11));
        if (verdictReused)
            Add("gate-finished", At(9, 30), durationMs: 0, gateAttempts: 0);
        Add("published", At(9, 40));

        var row = Assert.Single(GateEconomicsProjection.LaneHours(
            [("Alpha", folder)], ["Alpha"], "Alpha", hours: 24, now: Now).Rows);

        foreach (var stage in new[] { IntegrationLaneHours.GateTokenWait, IntegrationLaneHours.GateRun })
        {
            Assert.Equal([Ref("G-1", 3)], Stage(row, stage).Unknown);
            Assert.Empty(Stage(row, stage).Samples);
            Assert.Null(Stage(row, stage).MedianMs);
            Assert.Null(Stage(row, stage).P90Ms);
        }
    }

    [Fact]
    public void Scoped_caller_sees_only_member_projects()
    {
        var registry = new ProjectRegistry(new ConfigurationBuilder().Build(), NullLogger<ProjectRegistry>.Instance);
        var alpha = registry.EnsureProjectForStorage(Path.Combine(_root, "alpha"), "Alpha", DefaultWorkspace.Id);
        registry.EnsureProjectForStorage(Path.Combine(_root, "beta"), "Beta", DefaultWorkspace.Id);
        var (first, _) = WriteFixture();
        var beta = Folder("beta-job");
        IntegrationLaneEvents.Append(beta, "Beta", "B-1", "enqueued", sequence: 1, atUtc: At(10, 0));
        IntegrationLaneEvents.Append(beta, "Beta", "B-1", "published", sequence: 1, atUtc: At(10, 5));
        var context = new DefaultHttpContext();
        context.Items[AccessSecurityMiddleware.HumanPrincipalItem] = GateEconomicsAccessTests.Principal(StudioRoles.Operator, [alpha.Id]);
        var allowed = GateEconomicsEndpoints.AccessFilter(context, registry)!;
        var visible = new[] { "Alpha", "Beta" }.Where(allowed).ToArray();
        (string, string)[] folders = [("Alpha", first), ("Beta", beta)];

        var all = GateEconomicsProjection.LaneHours(folders, visible, project: null, hours: 24, now: Now);
        var named = GateEconomicsProjection.LaneHours(folders, visible, project: "Beta", hours: 24, now: Now);

        Assert.Equal(["Alpha"], all.Rows.Select(row => row.Project).Distinct());
        Assert.Empty(named.Rows);
        Assert.Single(GateEconomicsProjection.LaneHours(folders, ["Alpha", "Beta"], "Beta", 24, now: Now).Rows);
    }

    private (string First, string Second) WriteFixture()
    {
        var first = Folder("alpha-a");
        var second = Folder("alpha-b");
        void Add(string folder, string job, long sequence, DateTimeOffset at, string kind,
            long? mergeLockWaitMs = null, long? queueWaitMs = null, long? durationMs = null,
            string? level = null, string? outcome = null, string? reuseToken = null,
            Dictionary<string, long>? stages = null, int? gateAttempts = null)
            => IntegrationLaneEvents.Append(folder, "Alpha", job, kind, sequence: sequence, atUtc: at,
                mergeLockWaitMs: mergeLockWaitMs, queueWaitMs: queueWaitMs, durationMs: durationMs,
                level: level, outcome: outcome, reuseToken: reuseToken, stageDurationsMs: stages,
                gateAttempts: gateAttempts);

        // A-1: full gate, published at 10:31.
        Add(first, "A-1", 1, At(10, 0), "enqueued");
        Add(first, "A-1", 1, At(10, 5), "dequeued");
        Add(first, "A-1", 1, At(10, 5), "merge-lock-acquired", mergeLockWaitMs: 2_000);
        Add(first, "A-1", 1, At(10, 6), "merge-finished", stages: new() { ["merge"] = 4_000 });
        Add(first, "A-1", 1, At(10, 6), "gate-requested");
        Add(first, "A-1", 1, At(10, 30), "gate-finished", queueWaitMs: 60_000, durationMs: 1_200_000,
            level: "full", outcome: "Ok", gateAttempts: 1);
        Add(first, "A-1", 1, At(10, 31), "push-finished", stages: new() { ["push"] = 9_000 });
        Add(first, "A-1", 1, At(10, 31), "published", outcome: "pushed");
        // A-2: post-merge train member, published at 10:33.
        Add(first, "A-2", 2, At(10, 10), "enqueued");
        Add(first, "A-2", 2, At(10, 31), "dequeued");
        Add(first, "A-2", 2, At(10, 31), "merge-lock-acquired", mergeLockWaitMs: 1_000);
        Add(first, "A-2", 2, At(10, 32), "merge-finished", stages: new() { ["merge"] = 3_000 });
        Add(first, "A-2", 2, At(10, 32), "gate-finished", durationMs: 0, level: "post-merge-train",
            outcome: "Ok", reuseToken: "post-merge-train", gateAttempts: 0);
        Add(first, "A-2", 2, At(10, 33), "push-finished", stages: new() { ["push"] = 7_000 });
        Add(first, "A-2", 2, At(10, 33), "published", outcome: "pushed");
        // A-3: conflict at the merge, before any gate.
        Add(second, "A-3", 3, At(10, 20), "enqueued");
        Add(second, "A-3", 3, At(10, 40), "dequeued");
        Add(second, "A-3", 3, At(10, 40), "merge-lock-acquired", mergeLockWaitMs: 0);
        Add(second, "A-3", 3, At(10, 41), "merge-finished", outcome: "Conflict", stages: new() { ["merge"] = 500 });
        Add(second, "A-3", 3, At(10, 41), "ejected", outcome: "Conflict");
        // A-5: conflict after a gate verdict; no enqueue recorded.
        Add(second, "A-5", 5, At(11, 10), "dequeued");
        Add(second, "A-5", 5, At(11, 30), "gate-finished", queueWaitMs: 0, durationMs: 600_000,
            outcome: "Ok", gateAttempts: 1);
        Add(second, "A-5", 5, At(11, 40), "ejected", outcome: "Conflict");
        // A-6: red gate.
        Add(second, "A-6", 6, At(11, 0), "enqueued");
        Add(second, "A-6", 6, At(11, 10), "dequeued");
        Add(second, "A-6", 6, At(11, 29), "gate-finished", queueWaitMs: 5_000, durationMs: 300_000,
            outcome: "Fail", gateAttempts: 1);
        Add(second, "A-6", 6, At(11, 30), "ejected", outcome: "GateFailed");
        // A-7: still in the lane; A-8: published outside the 24-hour window.
        Add(second, "A-7", 8, At(11, 45), "enqueued");
        Add(second, "A-8", 9, Now.AddDays(-2), "published", outcome: "pushed");
        // A-4: rows written before token waits and stage durations existed.
        File.AppendAllLines(Path.Combine(first, IntegrationLaneEvents.FileName),
        [
            Legacy("A-4", 4, At(11, 0), "enqueued"),
            Legacy("A-4", 4, At(11, 2), "dequeued"),
            Legacy("A-4", 4, At(11, 3), "gate-requested"),
            Legacy("A-4", 4, At(11, 20), "gate-finished", ",\"DurationMs\":1000000,\"Outcome\":\"Ok\""),
            Legacy("A-4", 4, At(11, 21), "push-finished"),
            Legacy("A-4", 4, At(11, 21), "published"),
        ]);
        return (first, second);
    }

    private static string Legacy(string job, long sequence, DateTimeOffset at, string kind, string extra = "")
        => $"{{\"Project\":\"Alpha\",\"JobId\":\"{job}\",\"Sequence\":{sequence},\"AtUtc\":\"{at:O}\",\"Kind\":\"{kind}\"{extra}}}";

    private string Folder(string name)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static DateTimeOffset At(int hour, int minute) => new(2026, 11, 30, hour, minute, 0, TimeSpan.Zero);

    private static LaneDeliveryRef Ref(string job, long sequence) => new(job, sequence);

    private static LaneStageHour Stage(LaneHourRow row, string stage) => row.Stages.Single(item => item.Stage == stage);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
