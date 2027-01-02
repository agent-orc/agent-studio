using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>AGT-4656: red-develop repairs leave the integration lane before older ordinary deliveries.</summary>
public sealed class IntegrationQueuePriorityTests : IDisposable
{
    private const string Project = "project";
    // The post-merge store keys its record by the stable project id; the host resolves it from the registry.
    private const string ProjectId = "PROJ-001";
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "queue-priority-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Policy_places_only_an_open_repair_of_a_red_develop_ahead()
    {
        var open = new RedDevelopRepairRegistration("repair", "fp-1", Resolved: false);
        var red = new IntegrationRedDevelopFacts("red", false, [open]);

        Assert.Equal(IntegrationQueueClass.RedDevelopRepair, IntegrationQueuePriorityPolicy.Place("repair", false, red).Class);
        Assert.StartsWith(IntegrationQueuePriorityPolicy.RedDevelopRepairReason,
            IntegrationQueuePriorityPolicy.Place("repair", false, red).RedDevelopRepairReason);
        Assert.Equal(IntegrationQueueClass.Ordinary, IntegrationQueuePriorityPolicy.Place("other", false, red).Class);
        Assert.Equal(IntegrationQueueClass.Ordinary, IntegrationQueuePriorityPolicy.Place("repair", false,
            red with { DevelopState = "green" }).Class);
        Assert.Equal(IntegrationQueueClass.Ordinary, IntegrationQueuePriorityPolicy.Place("repair", false,
            red with { Repairs = [open with { Resolved = true }] }).Class);
        Assert.Equal(IntegrationQueueClass.RedDevelopRepair, IntegrationQueuePriorityPolicy.Place("repair", false,
            red with { DevelopState = "running", LineStopped = true }).Class);
        Assert.Equal(IntegrationQueueClass.Ordinary, IntegrationQueuePriorityPolicy.Place("repair", false,
            red with { DevelopState = "running" }).Class);
        Assert.Equal(IntegrationQueueClass.Ordinary, IntegrationQueuePriorityPolicy.Place("repair", false,
            red with { DevelopState = "inconclusive" }).Class);
        Assert.Equal(IntegrationQueueClass.RedDevelopRepair, IntegrationQueuePriorityPolicy.Place("repair", false,
            red with { DevelopState = "inconclusive", LineStopped = true }).Class);
        Assert.Equal(IntegrationQueueClass.ConflictRecovery, IntegrationQueuePriorityPolicy.Place("repair", true, red).Class);
        Assert.Equal(0, IntegrationQueuePriorityPolicy.Rank(IntegrationQueueClass.ConflictRecovery, redRepairWaiting: false));
        Assert.Equal(0, IntegrationQueuePriorityPolicy.Rank(IntegrationQueueClass.Ordinary, redRepairWaiting: false));
        Assert.Equal(IntegrationQueueClass.Ordinary,
            IntegrationQueuePriorityPolicy.Place("repair", false, IntegrationRedDevelopFacts.None).Class);
    }

    [Theory]
    [InlineData("running", false, IntegrationQueueClass.RedDevelopRepair)]
    [InlineData("green", false, IntegrationQueueClass.RedDevelopRepair)]
    [InlineData("inconclusive", true, IntegrationQueueClass.ConflictRecovery)]
    public void Policy_places_the_active_quarantine_repair_independently_of_develop(
        string developState, bool reservation, IntegrationQueueClass expected)
    {
        var entry = Quarantine();
        var facts = new IntegrationRedDevelopFacts(developState, false, [])
        {
            ActiveQuarantines = HoldScopePolicy.ActiveHolds([entry], At),
        };

        var repair = IntegrationQueuePriorityPolicy.Place("repair", reservation, facts);
        Assert.Equal(expected, repair.Class);
        Assert.StartsWith("quarantine-repair:", repair.RedDevelopRepairReason);
        Assert.Equal(IntegrationQueueClass.Ordinary, IntegrationQueuePriorityPolicy.Place("other", false, facts).Class);

        var expired = facts with { ActiveQuarantines = HoldScopePolicy.ActiveHolds([entry], entry.ExpiresAtUtc) };
        Assert.Equal(IntegrationQueueClass.Ordinary, IntegrationQueuePriorityPolicy.Place("repair", false, expired).Class);
        var lifted = facts with { ActiveQuarantines = HoldScopePolicy.ActiveHolds([entry with { LiftedAtUtc = At }], At) };
        Assert.Equal(IntegrationQueueClass.Ordinary, IntegrationQueuePriorityPolicy.Place("repair", false, lifted).Class);
    }

    [Fact]
    public async Task Red_repair_is_dequeued_before_older_ordinary_deliveries_and_records_why()
    {
        var store = RedStore(developState: "red", resolved: false, "repair");
        var lane = await Drain(Facts(store), [Request("old-1", 1), Request("old-2", 2), Request("repair", 9)]);

        Assert.Equal(["running", "repair", "old-1", "old-2"], lane);
        var dequeued = IntegrationLaneEvents.Read(Folder("repair")).Single(row => row.Kind == "dequeued");
        Assert.StartsWith(IntegrationQueuePriorityPolicy.RedDevelopRepairReason, dequeued.Reason);
        Assert.Contains("ahead of 2 older waiting deliveries", dequeued.Reason);
        Assert.Null(IntegrationLaneEvents.Read(Folder("old-1")).Single(row => row.Kind == "dequeued").Reason);
    }

    [Theory]
    [InlineData("green", false)]
    [InlineData("red", true)]
    public async Task Repair_of_a_red_state_that_is_already_green_keeps_delivery_order(string developState, bool resolved)
    {
        var store = RedStore(developState, resolved, "repair");
        var lane = await Drain(Facts(store), [Request("old-1", 1), Request("repair", 9), Request("old-2", 2)]);

        Assert.Equal(["running", "old-1", "old-2", "repair"], lane);
        Assert.Null(IntegrationLaneEvents.Read(Folder("repair")).Single(row => row.Kind == "dequeued").Reason);
    }

    [Fact]
    public async Task Restarted_coordinator_reads_the_same_record_and_keeps_the_order()
    {
        RedStore(developState: "red", resolved: false, "repair");
        // A restart loses the in-memory queue; the repair registration is re-read from disk.
        var lane = await Drain(Facts(new PostMergeRunStore(StoreRoot)),
            [Request("old-1", 1), Request("old-2", 2), Request("repair", 9)]);

        Assert.Equal(["running", "repair", "old-1", "old-2"], lane);
    }

    [Fact]
    public async Task Two_repairs_keep_delivery_order_among_themselves()
    {
        var store = RedStore(developState: "red", resolved: false, "repair-a", "repair-b");
        var lane = await Drain(Facts(store),
            [Request("old-1", 1), Request("repair-a", 8), Request("repair-b", 7), Request("old-2", 2)]);

        Assert.Equal(["running", "repair-b", "repair-a", "old-1", "old-2"], lane);
    }

    [Fact]
    public async Task Conflict_recovery_reservation_stays_ahead_of_a_red_repair()
    {
        var store = RedStore(developState: "red", resolved: false, "repair");
        var (holder, recovery) = Holder(5);

        var lane = await Drain(Facts(store),
            [Request("old-1", 1), Request("repair", 9), holder with { ReviewedResultSha = "resolved", DeliveredAtUtc = At.AddMinutes(10) }],
            recovery);

        Assert.Equal(["running", "holder", "repair", "old-1"], lane);
    }

    [Fact]
    public async Task Without_a_waiting_repair_a_holder_keeps_its_reserved_time_behind_an_older_ordinary_delivery()
    {
        var store = RedStore(developState: "red", resolved: false, "repair");
        var holder = Holder(5);

        var lane = await Drain(Facts(store),
            [Request("old-1", 1), holder.Request with { ReviewedResultSha = "resolved", DeliveredAtUtc = At.AddMinutes(10) }],
            holder.Recovery);

        Assert.Equal(["running", "old-1", "holder"], lane);
    }

    [Theory]
    [InlineData("running")]
    [InlineData("inconclusive")]
    public async Task Repair_without_evidence_of_a_red_develop_keeps_delivery_order(string developState)
    {
        var store = RedStore(developState, resolved: false, "repair");
        var lane = await Drain(Facts(store), [Request("old-1", 1), Request("repair", 9), Request("old-2", 2)]);

        Assert.Equal(["running", "old-1", "old-2", "repair"], lane);
    }

    [Theory]
    [InlineData("red", true)]
    [InlineData("green", false)]
    public async Task Repair_holding_a_reservation_activates_priority_only_while_develop_is_red(
        string developState, bool repairFirst)
    {
        var store = RedStore(developState, resolved: false, "holder");
        var (holder, recovery) = Holder(5);

        var lane = await Drain(Facts(store),
            [Request("old-1", 1), holder with { ReviewedResultSha = "resolved", DeliveredAtUtc = At.AddMinutes(10) }],
            recovery);

        string[] expected = repairFirst ? ["running", "holder", "old-1"] : ["running", "old-1", "holder"];
        Assert.Equal(expected, lane);
        var dequeued = IntegrationLaneEvents.Read(holder.JobFolderPath).Single(row => row.Kind == "dequeued");
        if (repairFirst)
        {
            Assert.StartsWith(IntegrationQueuePriorityPolicy.RedDevelopRepairReason, dequeued.Reason);
            Assert.Contains("ahead of 1 older waiting delivery", dequeued.Reason);
        }
        else
        {
            Assert.Null(dequeued.Reason);
        }
    }

    [Fact]
    public async Task Repair_whose_reservation_already_leads_reports_no_priority_reordering()
    {
        var store = RedStore(developState: "red", resolved: false, "holder");
        // Reserved at minute 0, before old-1 was delivered: the reservation order alone runs it first,
        // even though its redelivery at minute 10 is later than old-1.
        var (holder, recovery) = Holder(0);

        var lane = await Drain(Facts(store),
            [Request("old-1", 1), holder with { ReviewedResultSha = "resolved", DeliveredAtUtc = At.AddMinutes(10) }],
            recovery);

        Assert.Equal(["running", "holder", "old-1"], lane);
        Assert.Null(IntegrationLaneEvents.Read(holder.JobFolderPath).Single(row => row.Kind == "dequeued").Reason);
    }

    [Fact]
    public async Task Active_quarantine_repair_runs_first_while_develop_is_running_and_held_cards_resume_after_lift()
    {
        var entry = Quarantine();
        var state = RedStore("running", false, "repair").Read(ProjectId) with { Quarantines = [entry] };
        var entered = new List<string>();
        var trains = new List<string[]>();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(request =>
        {
            entered.Add(request.JobId);
            if (request.JobId == "repair")
                Volatile.Write(ref state, state with { Quarantines = [] });
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            redDevelop: _ => RemoteDeliveryIntegrationCoordinator.RedDevelopFacts(Volatile.Read(ref state), At),
            quarantineHold: request => HoldReason(Volatile.Read(ref state), request),
            planTrain: requests =>
            {
                trains.Add(requests.Select(request => request.JobId).ToArray());
                return Task.CompletedTask;
            }) { HoldRetryDelay = TimeSpan.FromMilliseconds(20) };

        coordinator.HoldForStartupRecovery(TimeSpan.FromSeconds(10));
        var pending = new[] { Request("held-1", 1), Request("held-2", 2), Request("unrelated", 3), Request("repair", 9) }
            .Select(request => coordinator.EnqueueAsync(request)).ToArray();
        coordinator.ReleaseStartupRecovery();
        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["repair", "held-1", "held-2", "unrelated"], entered);
        Assert.Equal(["repair", "unrelated"], trains[0]);
        Assert.Contains("quarantine-repair", IntegrationLaneEvents.Read(Folder("repair"))
            .Single(row => row.Kind == "dequeued").Reason);
    }

    [Fact]
    public async Task Only_held_deliveries_leave_the_lane_idle_until_quarantine_ends()
    {
        var state = RedStore("running", false, "repair").Read(ProjectId) with { Quarantines = [Quarantine()] };
        var board = new DeliveryIntegrationQueueBoard();
        var attempts = 0;
        var compiles = 0;
        var coordinator = new RemoteDeliveryIntegrationCoordinator(_ =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            queueBoard: board,
            redDevelop: _ => RemoteDeliveryIntegrationCoordinator.RedDevelopFacts(Volatile.Read(ref state), At),
            quarantineHold: request => HoldReason(Volatile.Read(ref state), request),
            planTrain: _ =>
            {
                Interlocked.Increment(ref compiles);
                return Task.CompletedTask;
            }) { HoldRetryDelay = TimeSpan.FromMilliseconds(20) };

        var first = coordinator.EnqueueAsync(Request("held-1", 1));
        var second = coordinator.EnqueueAsync(Request("held-2", 2));
        await Task.Delay(150);
        Assert.Equal(0, Volatile.Read(ref attempts));
        Assert.Equal(0, Volatile.Read(ref compiles));
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        var position = Assert.IsType<DeliveryIntegrationQueuePosition>(board.PositionOf(Project, "held-1"));
        Assert.Equal(0, position.Position);
        Assert.Equal(0, position.Total);
        Assert.Contains("Suite.Test", position.Describe());
        Assert.Contains("repair", position.Describe());
        Assert.DoesNotContain(IntegrationLaneEvents.Read(Folder("held-1")), row => row.Kind == "dequeued");

        Volatile.Write(ref state, state with { Quarantines = [] });
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, attempts);
        Assert.Equal(1, compiles);
    }

    [Fact]
    public async Task Failed_train_hold_inspection_does_not_fail_the_admitted_head()
    {
        var board = new DeliveryIntegrationQueueBoard();
        var failed = false;
        var compiles = 0;
        var coordinator = new RemoteDeliveryIntegrationCoordinator(_ =>
            Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged)),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            queueBoard: board,
            quarantineHold: request =>
            {
                if (request.JobId == "head" && board.PositionOf(Project, "head")?.Activity == DeliveryIntegrationQueueBoard.Integrating)
                {
                    failed = true;
                    throw new IOException("Hold inspection failed.");
                }
                return null;
            },
            planTrain: _ =>
            {
                Interlocked.Increment(ref compiles);
                return Task.CompletedTask;
            });

        coordinator.HoldForStartupRecovery(TimeSpan.FromSeconds(10));
        var head = coordinator.EnqueueAsync(Request("head", 1));
        var next = coordinator.EnqueueAsync(Request("next", 2));
        coordinator.ReleaseStartupRecovery();
        var results = await Task.WhenAll(head, next).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(failed);
        Assert.Equal(0, compiles);
        Assert.All(results, result => Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome));
    }

    private static Contract.ProjectTestQuarantine Quarantine()
    {
        var now = At;
        return new("quarantine-one", "Suite.Test", "repair", DateOnly.FromDateTime(now.AddDays(1).UtcDateTime),
            null, null, "held", "test", now, now.AddDays(1), "fp-repair", [], ["src"]);
    }

    private static string? HoldReason(Contract.PostMergeProjectState state, RemoteDeliveryIntegrationRequest request)
        => HoldScopePolicy.IntegrationBlock(request.JobId == "unrelated" ? ["docs/readme.md"] : ["src/changed.cs"],
            HoldScopePolicy.ActiveHolds(state.Quarantines, At), request.JobId);

    private (RemoteDeliveryIntegrationRequest Request, IntegrationConflictRecovery Recovery) Holder(int minute)
    {
        var holder = Request("holder", minute);
        var current = new TaskInfo { Id = "holder", FolderPath = holder.JobFolderPath, State = TaskStates.AutoReview };
        var recovery = new IntegrationConflictRecovery(_ => "tip", (_, _, _) => false,
            request => request.JobId == "holder" ? ["shared.cs"] : ["other-" + request.JobId + ".cs"], _ => [current]);
        recovery.Record(holder, MergeIntoIntegrationResult.RequiresAgentRound(["shared.cs"], "conflict",
            new IntegrationConflictReport { IntegrationTipSha = "tip", DeliverySha = "delivery-holder", ConflictedFiles = ["shared.cs"] }));
        IntegrationConflictRecovery.MarkQueued(holder.JobFolderPath);
        return (holder, recovery);
    }

    /// <summary>Holds the lane on a running delivery, queues the rest, then releases it and records the dequeue order.</summary>
    private async Task<string[]> Drain(Func<RemoteDeliveryIntegrationRequest, IntegrationRedDevelopFacts> facts,
        IReadOnlyList<RemoteDeliveryIntegrationRequest> waiting, IntegrationConflictRecovery? recovery = null)
    {
        var entered = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(async request =>
        {
            lock (entered) entered.Add(request.JobId);
            if (request.JobId == "running")
            {
                started.TrySetResult();
                await release.Task;
            }
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged);
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, conflictRecovery: recovery, redDevelop: facts)
        { HoldRetryDelay = TimeSpan.FromMilliseconds(5) };

        var running = coordinator.EnqueueAsync(Request("running", 0));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = waiting.Select(request => coordinator.EnqueueAsync(request)).ToArray();
        release.SetResult();
        await Task.WhenAll([running, .. queued]).WaitAsync(TimeSpan.FromSeconds(10));
        lock (entered) return entered.ToArray();
    }

    private static Func<RemoteDeliveryIntegrationRequest, IntegrationRedDevelopFacts> Facts(PostMergeRunStore store)
        => _ => RemoteDeliveryIntegrationCoordinator.RedDevelopFacts(store.Read(ProjectId));

    private string StoreRoot => Path.Combine(_root, "post-merge");

    private PostMergeRunStore RedStore(string developState, bool resolved, params string[] repairCards)
    {
        var store = new PostMergeRunStore(StoreRoot);
        store.SetDevelopDisposition(ProjectId, developState, lineStop: null);
        store.UpdateIncidents(ProjectId, _ => repairCards.Select(card => new Contract.PostMergeIncident(
            "fp-" + card, card, "FixForward", At, resolved ? At.AddHours(1) : null, null, ["Suite.Test"], []))
            .ToArray());
        return store;
    }

    private string Folder(string id) => Path.Combine(_root, "cards", id);

    private RemoteDeliveryIntegrationRequest Request(string id, int minute)
    {
        Directory.CreateDirectory(Folder(id));
        return new(Project, id, Folder(id), _root, "develop", IntegrationStrategies.DirectMerge,
            PipelineTypes.Task, At.AddMinutes(minute), ReviewedResultSha: "delivery-" + id);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
