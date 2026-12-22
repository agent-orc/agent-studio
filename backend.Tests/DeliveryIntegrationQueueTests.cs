using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// clock-independent: delivery and board times are fixed labels for ordering and text; no assertion compares them with now.
namespace AgentStudio.Tests;

/// <summary>
/// AGT-4020: the delivery integration queue hands every waiting card to the
/// post-merge train in drain order, and a waiting card names its position and
/// what is in front of it.
/// </summary>
public sealed class DeliveryIntegrationQueueTests
{
    [Fact]
    public async Task TheTrainGetsTheHeadAndEveryWaitingCardInDeliveryOrder()
    {
        var board = new DeliveryIntegrationQueueBoard();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var headStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowClear = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(30);
        var trains = new List<string[]>();
        var integrated = new List<string>();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            async request =>
            {
                lock (integrated) integrated.Add(request.JobId);
                if (request.JobId == "AGT-1")
                {
                    headStarted.TrySetResult();
                    await release.Task;
                }
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged);
            },
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            reclaimAfterIntegration: request =>
            {
                if (request.JobId == "AGT-6") allowClear.Task.GetAwaiter().GetResult();
            },
            planTrain: queue =>
            {
                lock (trains) trains.Add(queue.Select(request => request.JobId).ToArray());
                return Task.CompletedTask;
            },
            queueBoard: board);

        var head = coordinator.EnqueueAsync(Request("AGT-1", 0));
        await headStarted.Task.WaitAsync(timeout);
        var waiting = new[] { ("AGT-6", 6), ("AGT-3", 3), ("AGT-2", 2), ("AGT-5", 5), ("AGT-4", 4) }
            .Select(item => coordinator.EnqueueAsync(Request(item.Item1, item.Item2))).ToArray();

        try
        {
            var third = board.PositionOf("project", "AGT-3");
            Assert.NotNull(third);
            Assert.Equal(3, third!.Position);
            Assert.Equal(6, third.Total);
            Assert.Equal(["AGT-1", "AGT-2"], third.Ahead.Select(row => row.JobId));
            Assert.StartsWith("integration queue position 3 of 6; in front: AGT-1 (integrating since ", third.Describe());
            Assert.EndsWith(", AGT-2", third.Describe());
            Assert.Equal("integration queue position 1 of 6; integrating now",
                board.PositionOf("project", "AGT-1")!.Describe());

            release.SetResult();
            var results = await Task.WhenAll(waiting.Append(head)).WaitAsync(timeout);
            Assert.All(results, result => Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome));

            Assert.Equal(["AGT-1", "AGT-2", "AGT-3", "AGT-4", "AGT-5", "AGT-6"], integrated);
            Assert.Equal(["AGT-2", "AGT-3", "AGT-4", "AGT-5", "AGT-6"], trains[0]);
            // The last delivery has completed, but its reclaim still holds the drain.
            Assert.Equal(1, board.PositionOf("project", "AGT-6")?.Position);
        }
        finally
        {
            release.TrySetResult();
            allowClear.TrySetResult();
            Assert.True(SpinWait.SpinUntil(() => board.ReadProject("project") is null, timeout),
                "The drain did not clear the published project queue after reclaim.");
        }
    }

    [Fact]
    public async Task Drain_retries_a_failed_admission_read_and_keeps_each_pending_train_member()
    {
        var failNextAdmission = false;
        var failedReads = 0;
        var conflictRecovery = new IntegrationConflictRecovery(
            _ => null, (_, _, _) => false, _ => [], _ =>
            {
                if (failNextAdmission && Interlocked.Increment(ref failedReads) == 1)
                    throw new IOException("Reservation facts are temporarily unavailable.");
                return [];
            });
        var train = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            _ => Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged)),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            planTrain: queue =>
            {
                train.TrySetResult(queue.Select(request => request.JobId).ToArray());
                return Task.CompletedTask;
            }, conflictRecovery: conflictRecovery)
        {
            HoldRetryDelay = TimeSpan.FromMilliseconds(10),
        };
        coordinator.HoldForStartupRecovery(TimeSpan.FromMinutes(1));
        var old = coordinator.EnqueueAsync(Request("older-delivery", 0));
        var recent = coordinator.EnqueueAsync(Request("just-settled", 1));
        failNextAdmission = true;
        coordinator.ReleaseStartupRecovery();

        var timeout = TimeSpan.FromSeconds(10);
        Assert.Equal(["older-delivery", "just-settled"], await train.Task.WaitAsync(timeout));
        Assert.All(await Task.WhenAll(old, recent).WaitAsync(timeout),
            result => Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome));
    }

    /// <summary>
    /// AGT-5316: a head whose merge check used up its gate-run budget leaves the
    /// lane after its one attempt, and the train behind it integrates without it.
    /// </summary>
    [Fact]
    public async Task AHeadThatUsedUpTheGateRunBudget_LeavesTheLane_AndTheMembersBehindItIntegrate()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var headStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(30);
        var integrated = new List<string>();
        var trains = new List<string[]>();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            async request =>
            {
                lock (integrated) integrated.Add(request.JobId);
                if (request.JobId != "AGT-5307") return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged);
                headStarted.TrySetResult();
                await release.Task;
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.GateEnvironmentFailure, error:
                    "The build gate blocked the merge into develop: `dotnet test` violated gate-run budget "
                    + "(limit=1500000ms, consumed=1500536ms, phase=verification)");
            },
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            planTrain: queue =>
            {
                lock (trains) trains.Add(queue.Select(request => request.JobId).ToArray());
                return Task.CompletedTask;
            });

        var head = coordinator.EnqueueAsync(Request("AGT-5307", 0));
        await headStarted.Task.WaitAsync(timeout);
        var second = coordinator.EnqueueAsync(Request("AGT-5308", 1));
        var third = coordinator.EnqueueAsync(Request("AGT-5309", 2));
        release.SetResult();
        var results = await Task.WhenAll(head, second, third).WaitAsync(timeout);

        Assert.Equal(MergeIntoIntegrationOutcome.GateEnvironmentFailure, results[0].Outcome);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, results[1].Outcome);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, results[2].Outcome);
        // One attempt for the head; the lane never replays it on the same tree.
        Assert.Equal(["AGT-5307", "AGT-5308", "AGT-5309"], integrated);
        Assert.Equal(["AGT-5308", "AGT-5309"], trains[0]);
        Assert.False(coordinator.HoldsDelivery("project", "AGT-5307"));
    }

    [Fact]
    public void AWaitingCardNamesItsPositionWhatIsInFrontAndWhyItsLastAttemptFailed()
    {
        var board = new DeliveryIntegrationQueueBoard();
        var since = new DateTimeOffset(2026, 11, 23, 15, 41, 0, TimeSpan.Zero);
        board.Publish("project",
        [
            new("AGT-3993", DeliveryIntegrationQueueBoard.CompilingTrain(6), since),
            new("AGT-4002", DeliveryIntegrationQueueBoard.Waiting, since),
            new("AGT-4011", DeliveryIntegrationQueueBoard.Waiting, since),
        ]);
        board.RecordOutcome("project", "AGT-4011",
            "The build gate blocked the merge into develop: guard step failed without a failing guard test (timed out).");

        var line = TaskLiveStatusProjection.WithIntegrationQueue(
            new TaskLiveQueue { Kind = "review", State = TaskLiveQueueStates.Integration, Reason = "waiting for delivery integration" },
            board.PositionOf("project", "AGT-4011"));

        Assert.Equal(TaskLiveQueueStates.Integration, line!.State);
        Assert.Equal(
            "integration queue position 3 of 3; in front: AGT-3993 (compiling the combined tree of 6 cards since 15:41:00Z), AGT-4002; "
            + "previous attempt failed: The build gate blocked the merge into develop: guard step failed without a failing guard test (timed out).",
            line.Reason);

        board.RecordOutcome("project", "AGT-4011", null);
        Assert.DoesNotContain("previous attempt", board.PositionOf("project", "AGT-4011")!.Describe());
        // A card the queue does not hold, and a line about something else, are left alone.
        var reviewing = new TaskLiveQueue { Kind = "review", State = TaskLiveQueueStates.Reviewing, Reason = "reviewing" };
        Assert.Same(reviewing, TaskLiveStatusProjection.WithIntegrationQueue(reviewing, board.PositionOf("project", "AGT-4002")));
        Assert.Null(TaskLiveStatusProjection.WithIntegrationQueue(null, board.PositionOf("project", "AGT-9999")));
    }

    private static RemoteDeliveryIntegrationRequest Request(string jobId, int minute)
        => new(
            "project",
            jobId,
            "/task/" + jobId,
            "/project",
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            new DateTimeOffset(2026, 11, 23, 15, minute, 0, TimeSpan.Zero));
}
