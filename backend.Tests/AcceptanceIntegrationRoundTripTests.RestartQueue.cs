using AgentStudio.Runner;
using AgentStudio.Watcher;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    /// <summary>
    /// AGT-4693 (01.12.2026): the Task Server restarted while AGT-4592,
    /// AGT-4639, AGT-4685 and AGT-4687 waited for the integration lane with a
    /// settled IntegrationBranchDefect review. The pending integration request
    /// lived only in memory, and the stranding watchdog escalated every card
    /// within four minutes of the start. After the restart the watchdog
    /// rebuilds the queue from the durable settlement before its first sweep,
    /// and the queued request owns the card.
    /// </summary>
    [Theory]
    [InlineData(ReviewTerminalOutcome.IntegrationBranchDefect, false)]
    [InlineData(ReviewTerminalOutcome.Pass, false)]
    [InlineData(ReviewTerminalOutcome.Pass, true)]
    [Trait("Category", "MachineBound")]
    public async Task Restart_rebuilds_the_waiting_integration_before_the_first_stranding_sweep(
        ReviewTerminalOutcome outcome, bool recoverDuringPass)
    {
        var clock = VerificationFixtureAtUtc;
        var deliverySha = PublishDelivery("restart-queue.txt", "delivered work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            seedContent: false, authorityClock: () => clock);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            clock.AddMinutes(-90), NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;
        var created = deps.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey, run.RepositoryId, deliverySha, run.AttemptId,
            AttemptAuthorityService.Hash("requirements"), AttemptAuthorityService.Hash("policy"),
            run.EvidenceDigests, "restart-queue-review"));
        Assert.True(created.Accepted);
        var claimed = deps.Authority.ClaimReview(created.AttemptId, "reviewer", "host", 60,
            "claim-restart-queue-review").ReviewAttempt!;
        Assert.True(deps.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence,
                claimed.AuthorityEpoch, "settle-restart-queue-review"),
            deliverySha, outcome, outcome.ToString(),
            "The integration branch was red before this delivery.")).Accepted);
        // The durable state the process had before the restart: the review
        // settled and admitted the delivery, which waited for the lane.
        var deliveredAt = new DateTimeOffset(clock.AddMinutes(-60), TimeSpan.Zero);
        RemoteDeliverySettlementStore.Write(card.FolderPath, new RemoteDeliverySettlementRecord
        {
            TaskKey = TaskKey,
            ReviewAttemptId = claimed.AttemptId,
            JournalRequired = false,
            Outcome = outcome.ToString(),
            ShouldIntegrate = true,
            BuildTestGate = "Passed",
            GateReason = "The review admitted the delivery.",
            IntegrationBranch = "develop",
            IntegrationStrategy = IntegrationStrategies.DirectMerge,
            PipelineType = PipelineTypes.Task,
            DeliveredAtUtc = deliveredAt,
            Stage = RemoteDeliverySettlementStage.IntegrationPending,
            RecordedAtUtc = deliveredAt,
        });
        IntegrationLaneEvents.Append(card.FolderPath, card.ProjectName, card.Id, "enqueued",
            sequence: 17, deliveredAtUtc: deliveredAt.AddDays(-1), atUtc: deliveredAt.AddDays(-1));
        clock = VerificationFixtureAtUtc.AddMinutes(45);

        // The restarted process: a fresh, empty integration lane.
        var entered = new TaskCompletionSource<RemoteDeliveryIntegrationRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var train = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(async request =>
        {
            entered.TrySetResult(request);
            await release.Task;
            return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged,
                mergedSha: new string('a', 40));
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, planTrain: queue =>
        {
            train.TrySetResult(queue.Select(request => request.JobId).ToArray());
            return Task.CompletedTask;
        });
        var lifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var escalation = new HumanReviewEscalation(deps.States, deps.Transitions,
            _tempDir, NullLogger.Instance, deps.Scanner);
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            lifecycle, new BatchGateStore(_tempDir), null!, deps.Settings,
            deps.Pipeline, new AutoReviewPostProcessingQueue(), deps.Transitions,
            null!, escalation, records, receipts, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator,
            time: new FakeTimeProvider(new DateTimeOffset(clock)));

        try
        {
            Task<MergeIntoIntegrationResult>? recent = null;
            if (recoverDuringPass)
            {
                coordinator.HoldForStartupRecovery(TimeSpan.FromMinutes(1));
                recent = coordinator.EnqueueAsync(new RemoteDeliveryIntegrationRequest(card.ProjectName,
                    "just-settled", Path.Combine(_tempDir, "just-settled"), card.WatchPath,
                    "develop", IntegrationStrategies.DirectMerge, PipelineTypes.Task, new DateTimeOffset(clock)));
                Assert.Equal(0, watchdog.RecoverPreviouslyEnqueuedDeliveries(default));
                IntegrationLaneEvents.Append(card.FolderPath, card.ProjectName, card.Id, "enqueued",
                    sequence: 18, deliveredAtUtc: deliveredAt, atUtc: deliveredAt);
                IntegrationLaneEvents.Append(card.FolderPath, card.ProjectName, card.Id,
                    RemoteDeliveryIntegrationCoordinator.ConflictPrecheckEvent, sequence: 18, atUtc: deliveredAt);
                // AGT-5393: the stored wait reason of a queued delivery does not end its queue stay.
                IntegrationLaneEvents.Append(card.FolderPath, card.ProjectName, card.Id,
                    IntegrationLaneWaitReasons.EventKind, sequence: 18, atUtc: deliveredAt,
                    wait: new IntegrationLaneWait(IntegrationLaneWaitReasons.OtherDelivery, "AGT-1"));
                Assert.Equal(1, watchdog.RecoverPreviouslyEnqueuedDeliveries(default));
                coordinator.ReleaseStartupRecovery();
                Assert.Equal([card.Id, "just-settled"],
                    await train.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            else
            {
                await watchdog.StartAsync(CancellationToken.None);
            }
            var request = await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            if (!recoverDuringPass) await watchdog.StopAsync(CancellationToken.None);

            Assert.Equal(card.Id, request.JobId);
            Assert.Equal(claimed.AttemptId, request.ReviewAttemptId);
            Assert.Equal(deliverySha, request.ReviewedResultSha);
            Assert.Equal(deliveredAt, request.DeliveredAtUtc);
            Assert.True(coordinator.HoldsDelivery(card.ProjectName, card.Id));

            // The first stranding sweep after the start finds the owner.
            Assert.Equal(0, await watchdog.RunOnceAsync());
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
            Assert.DoesNotContain(records.All(), record => record.Kind == "auto-review-stranded");
            release.TrySetResult();
            if (recent is not null) await recent.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            release.TrySetResult();
            coordinator.ReleaseStartupRecovery();
        }
    }
}
