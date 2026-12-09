using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4657: a publication checks the waiting deliveries of its target and
/// starts the conflict round of a delivery that now conflicts at once.
/// </summary>
public sealed class QueuedDeliveryConflictPrecheckTests : IAsyncLifetime
{
    private const string Tip = "1111111111111111111111111111111111111111";
    private const string NextTip = "2222222222222222222222222222222222222222";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "queued-conflict-precheck-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;
    private readonly List<string> _integrated = [];
    private readonly List<(string Job, string Tip)> _checked = [];
    private readonly List<string> _rounds = [];
    private readonly TaskCompletionSource _headRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _headEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Deliveries still queued when a test ends keep writing lane events into
    // their job folders; teardown waits for them before deleting the root.
    private readonly List<Task> _deliveries = [];

    [Fact]
    public async Task ConflictingQueuedDelivery_GetsItsReceiptAndRoundAtThePublication()
    {
        var head = Request("head", 1);
        var conflicting = Request("conflicting", 2);
        var clean = Request("clean", 3);
        var coordinator = Coordinator(request => request.JobId == "conflicting");
        var headDone = coordinator.EnqueueAsync(head);
        await _headEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var conflictingDone = coordinator.EnqueueAsync(conflicting);
        var cleanDone = coordinator.EnqueueAsync(clean);

        await coordinator.PrecheckQueuedDeliveriesAsync(Publication(Tip));

        var result = await conflictingDone.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, result.Outcome);
        Assert.Equal(Tip, result.ConflictReport!.IntegrationTipSha);
        Assert.Equal(["conflicting"], _rounds);
        Assert.False(cleanDone.IsCompleted);
        // The receipt keeps the original delivery time as the re-entry position.
        using (var receipt = JsonDocument.Parse(File.ReadAllText(
                   Path.Combine(conflicting.JobFolderPath, "integration-conflict-recovery.json"))))
        {
            Assert.Equal(conflicting.DeliveredAtUtc,
                receipt.RootElement.GetProperty("originalDeliveredAtUtc").GetDateTimeOffset());
            Assert.Equal(conflicting.ReviewedResultSha, receipt.RootElement.GetProperty("deliverySha").GetString());
        }
        var lane = IntegrationLaneEvents.Read(conflicting.JobFolderPath);
        var row = Assert.Single(lane, entry => entry.Kind == RemoteDeliveryIntegrationCoordinator.ConflictPrecheckEvent);
        Assert.Equal(Tip, row.Receipt);
        Assert.Equal("Conflict", row.Outcome);
        Assert.Contains(lane, entry => entry.Kind == "ejected" && entry.Outcome == "AgentRoundRequired");
        Assert.DoesNotContain(IntegrationLaneEvents.Read(clean.JobFolderPath), entry => entry.Kind == "ejected");

        _headRelease.SetResult();
        await Task.WhenAll(headDone, cleanDone).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["head", "clean"], _integrated);
        Assert.Equal(["conflicting"], _rounds);
    }

    [Fact]
    public async Task SameTipIsCheckedOncePerDelivery_AlsoAfterRestart()
    {
        var waiting = Request("waiting", 2);
        var first = Coordinator(_ => false);
        Track(first.EnqueueAsync(Request("head", 1)));
        await _headEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Track(first.EnqueueAsync(waiting));

        await first.PrecheckQueuedDeliveriesAsync(Publication(Tip));
        await first.PrecheckQueuedDeliveriesAsync(Publication(Tip));
        Assert.Equal([("waiting", Tip)], _checked);

        // A restarted process queues the same delivery again and sees the push
        // backstop publish the same tip; the durable row prevents a second check.
        var blocker = new TaskCompletionSource<MergeIntoIntegrationResult>();
        var otherHeadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new RemoteDeliveryIntegrationCoordinator(
            _ =>
            {
                otherHeadEntered.TrySetResult();
                return blocker.Task;
            }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            precheck: (request, tip) =>
            {
                _checked.Add((request.JobId, tip));
                return new QueuedDeliveryPrecheck(QueuedDeliveryPrecheckVerdict.Clean, "direct-merge-clean");
            });
        Track(restarted.EnqueueAsync(Request("other-head", 0)));
        // As for the first process: the lane head must be merging, not waiting.
        await otherHeadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Track(restarted.EnqueueAsync(waiting));
        await restarted.PrecheckQueuedDeliveriesAsync(Publication(Tip));
        Assert.Equal([("waiting", Tip)], _checked);

        await restarted.PrecheckQueuedDeliveriesAsync(Publication(NextTip));
        Assert.Equal([("waiting", Tip), ("waiting", NextTip)], _checked);
        blocker.SetResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
        _headRelease.SetResult();
    }

    [Fact]
    public async Task DeliveryInAConflictRoundOrQuarantineOrOfAnotherTarget_IsNotChecked()
    {
        var head = Request("head", 1);
        var inRound = Request("in-round", 2);
        var quarantined = Request("quarantined", 3);
        var mainTarget = Request("main-target", 4) with { IntegrationBranch = "main" };
        var otherTarget = Request("other-target", 5) with { IntegrationBranch = "release/next" };
        // The lane head already found this exact delivery conflicting earlier.
        Assert.Null(new IntegrationConflictRecovery(_ => Tip, (_, _, _) => false, _ => ["shared.cs"], _ => [])
            .Record(inRound, ConflictAt("0000000000000000000000000000000000000000")));
        File.WriteAllText(Path.Combine(quarantined.JobFolderPath, IntegrationAgentRoundService.QuarantineFileName), "{}");
        var coordinator = Coordinator(_ => true);
        Track(coordinator.EnqueueAsync(head));
        await _headEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = new[] { inRound, quarantined, mainTarget, otherTarget }
            .Select(request => Track(coordinator.EnqueueAsync(request))).ToArray();

        await coordinator.PrecheckQueuedDeliveriesAsync(Publication(Tip));
        await coordinator.PrecheckQueuedDeliveriesAsync(Publication(Tip) with { IntegrationBranch = "main" });

        Assert.Empty(_checked);
        Assert.Empty(_rounds);
        Assert.All(pending, task => Assert.False(task.IsCompleted));
        _headRelease.SetResult();
    }

    [Fact]
    public async Task DeliveryHeldBehindAnOlderConflictOwner_IsNotChecked()
    {
        var owner = Request("owner", 1);
        var head = Request("head", 2);
        var held = Request("held", 3);
        var ownerCard = new TaskInfo { Id = "owner", FolderPath = owner.JobFolderPath, State = TaskStates.Ready };
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        Assert.True(timeline.Append(ownerCard.FolderPath, TimelineEventKinds.LaneChanged, TimelineActors.System,
            "Queued conflict round.", details: new()
            {
                ["from"] = TaskStates.AutoReview, ["to"] = TaskStates.Ready,
                [LaneChangeCauses.DetailKey] = LaneChangeCauses.IntegrationRecovery,
            }));
        var recovery = new IntegrationConflictRecovery(_ => Tip, (_, _, _) => false,
            request => request.JobId == "head" ? ["head.cs"] : ["shared.cs"], _ => [ownerCard], timeline);
        recovery.Record(owner, ConflictAt(Tip));
        IntegrationConflictRecovery.MarkQueued(owner.JobFolderPath);
        var coordinator = Coordinator(_ => true, recovery);
        Track(coordinator.EnqueueAsync(head));
        await _headEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = coordinator.EnqueueAsync(held);

        try
        {
            await coordinator.PrecheckQueuedDeliveriesAsync(Publication(Tip));

            Assert.Empty(_checked);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            recovery.Record(owner, MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
            _headRelease.TrySetResult();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(true, false, true, false, false, false, false, QueuedConflictPrecheckAction.Check)]
    [InlineData(false, false, true, false, false, false, false, QueuedConflictPrecheckAction.SkipOtherTarget)]
    [InlineData(true, true, true, false, false, false, false, QueuedConflictPrecheckAction.SkipReleaseLine)]
    [InlineData(true, false, false, false, false, false, false, QueuedConflictPrecheckAction.SkipSuperseded)]
    [InlineData(true, false, true, true, false, false, false, QueuedConflictPrecheckAction.SkipAlreadyChecked)]
    [InlineData(true, false, true, false, true, false, false, QueuedConflictPrecheckAction.SkipConflictRound)]
    [InlineData(true, false, true, false, false, true, false, QueuedConflictPrecheckAction.SkipQuarantined)]
    [InlineData(true, false, true, false, false, false, true, QueuedConflictPrecheckAction.SkipHeldByOwner)]
    public void PolicyChecksOnlyACurrentFreeDeliveryOncePerTip(bool sameTarget, bool release, bool current,
        bool checkedAtTip, bool receipt, bool quarantined, bool held, QueuedConflictPrecheckAction expected)
        => Assert.Equal(expected, IntegrationConflictPolicy.Precheck(new QueuedConflictPrecheckFacts(
            sameTarget, release, current, checkedAtTip, receipt, quarantined, held)));

    private RemoteDeliveryIntegrationCoordinator Coordinator(
        Func<RemoteDeliveryIntegrationRequest, bool> conflicts, IntegrationConflictRecovery? recovery = null)
        => new(
            async request =>
            {
                _integrated.Add(request.JobId);
                if (_integrated.Count == 1)
                {
                    _headEntered.TrySetResult();
                    await _headRelease.Task;
                }
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged);
            },
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            startAgentRound: (request, _) =>
            {
                _rounds.Add(request.JobId);
                return Task.FromResult(new IntegrationAgentRoundStartResult(true, "started"));
            },
            conflictRecovery: recovery ?? new IntegrationConflictRecovery(_ => Tip, (_, _, _) => false,
                _ => ["shared.cs"], _ => []),
            precheck: (request, tip) =>
            {
                _checked.Add((request.JobId, tip));
                return conflicts(request)
                    ? new QueuedDeliveryPrecheck(QueuedDeliveryPrecheckVerdict.Conflict, "merge-conflict", ConflictAt(tip))
                    : new QueuedDeliveryPrecheck(QueuedDeliveryPrecheckVerdict.Clean, "direct-merge-clean");
            });

    private static MergeIntoIntegrationResult ConflictAt(string tip) => MergeIntoIntegrationResult.RequiresAgentRound(
        ["shared.cs"], "Merge into develop conflicted.", new IntegrationConflictReport
        { IntegrationTipSha = tip, DeliverySha = "delivery", ConflictedFiles = ["shared.cs"] });

    private static IntegrationPublication Publication(string tip) => new("project", "develop", tip, null);

    private RemoteDeliveryIntegrationRequest Request(string id, int minute)
    {
        var folder = Path.Combine(_root, id);
        Directory.CreateDirectory(folder);
        return new("project", id, folder, _root, "develop", IntegrationStrategies.DirectMerge,
            PipelineTypes.Task, At.AddMinutes(minute),
            ReviewedResultSha: Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
                System.Text.Encoding.UTF8.GetBytes(id))).ToLowerInvariant());
    }

    private Task<T> Track<T>(Task<T> delivery)
    {
        _deliveries.Add(delivery);
        return delivery;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _headRelease.TrySetResult();
        // A delivery held for a conflict round may never finish; the bound
        // only keeps teardown from deleting folders that are still written.
        await Task.WhenAny(Task.WhenAll(_deliveries), Task.Delay(TimeSpan.FromSeconds(5)));
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
