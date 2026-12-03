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
