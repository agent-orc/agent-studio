using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class IntegrationConflictRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "conflict-recovery-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch;

    [Fact]
    public async Task UnchangedCollisionSurvivesRestartAndExplicitReplayAndDoesNotIntegrateAgain()
    {
        var request = Request("first", 1);
        var tip = "target-1";
        var touched = false;
        var calls = 0;
        IntegrationConflictRecovery Recovery() => new(_ => tip, (_, _, _) => touched,
            _ => ["shared.cs"], _ => []);
        RemoteDeliveryIntegrationCoordinator Coordinator() => new(
            _ => { calls++; return Task.FromResult(Conflict(tip)); },
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, conflictRecovery: Recovery());
        await Coordinator().EnqueueAsync(request);
        await Coordinator().EnqueueAsync(request with { ReviewAttemptId = "new-review" }, discardCompletedReplay: true);
        Assert.Equal(1, calls);
        foreach (var unknown in new string?[] { null, "", " " })
        {
            var replay = await Coordinator().EnqueueAsync(request with { ReviewedResultSha = unknown },
                discardCompletedReplay: true);
            Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, replay.Outcome);
            Assert.Equal(1, calls);
        }
        tip = "unrelated-target";
        await Coordinator().EnqueueAsync(request, discardCompletedReplay: true);
        Assert.Equal(1, calls);
        touched = true;
        await Coordinator().EnqueueAsync(request, discardCompletedReplay: true);
        Assert.Equal(2, calls);
        await Coordinator().EnqueueAsync(request with { ReviewedResultSha = "new-delivery" }, discardCompletedReplay: true);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task QueuedConflictRoundHoldsLaterOverlappingDeliveryButLetsUnrelatedWorkPass()
    {
        var recovery = Request("repair", 1);
        var later = Request("later", 2);
        var unrelated = Request("unrelated", 3);
        var current = new TaskInfo { Id = "repair", FolderPath = recovery.JobFolderPath, State = TaskStates.Ready };
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        RecordConflictRound(timeline, current);
        var store = new IntegrationConflictRecovery(_ => "tip", (_, _, _) => false,
            request => request.JobId == "unrelated" ? ["other.cs"] : ["shared.cs"], _ => [current], timeline);
        store.Record(recovery, Conflict("tip"));
        IntegrationConflictRecovery.MarkQueued(recovery.JobFolderPath);
        var entered = new List<string>();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(request =>
        {
            entered.Add(request.JobId);
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, conflictRecovery: store)
        { HoldRetryDelay = TimeSpan.FromMilliseconds(5) };
        var pending = coordinator.EnqueueAsync(later);
        await coordinator.EnqueueAsync(unrelated).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(pending.IsCompleted);
        // The repaired delivery arrived last but retains its original position.
        await coordinator.EnqueueAsync(recovery with { ReviewedResultSha = "resolved-sha", DeliveredAtUtc = At.AddHours(1) });
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["unrelated", "repair", "later"], entered);
    }

    [Fact]
    public async Task MissingReservationOwnerReentersAheadOfBothOverlappingDeliveries()
    {
        var original = Request("A", 1);
        var laterB = Request("B", 2);
        var laterC = Request("C", 3);
        var card = new TaskInfo
        {
            Id = original.JobId, Key = original.JobId, ProjectName = original.Project,
            FolderPath = original.JobFolderPath, WatchPath = original.WatchPath!, State = TaskStates.AutoReview,
        };
        var sha = new string('a', 40);
        var clock = new FakeTimeProvider(At.AddHours(1));
        var authority = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance,
            utcNow: () => clock.GetUtcNow().UtcDateTime);
        var run = authority.AcquireRun(card.Id, card.ProjectName, null, "runner", "host", 60, "run").RunAttempt!;
        var envelope = new ImmutableResultEnvelope(run.RepositoryId, run.AttemptId, new string('0', 40),
            sha, "refs/agent-studio/results/" + run.AttemptId, null, new string('1', 64));
        Assert.True(authority.SettleRun(new()
        {
            Write = new(run.AttemptId, run.LastFence, run.AuthorityEpoch, "deliver"),
            Outcome = "done", ResultSha = sha, ResultEnvelope = envelope,
            ResultEnvelopeDigest = ResultEnvelopeDigest.Compute(envelope),
        }).Accepted);
        var review = authority.CreateReviewAttempt(new(card.Id, run.RepositoryId, sha, run.AttemptId,
            "requirements", "policy", [], "review")).ReviewAttempt!;
        review = authority.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim").ReviewAttempt!;
        Assert.True(authority.SettleReview(new(
            new(review.AttemptId, review.LastFence, review.AuthorityEpoch, "pass"),
            sha, ReviewTerminalOutcome.Pass, "Pass", "Passed.")).Accepted);
        var settlement = new RemoteDeliverySettlementRecord
        {
            TaskKey = card.Id, ReviewAttemptId = review.AttemptId, ShouldIntegrate = true,
            Stage = RemoteDeliverySettlementStage.IntegrationPending, Outcome = "Pass",
            IntegrationBranch = "develop", IntegrationStrategy = IntegrationStrategies.DirectMerge,
            PipelineType = PipelineTypes.Task, DeliveredAtUtc = At.AddHours(1),
            RecordedAtUtc = clock.GetUtcNow(), DiscardCompletedReplay = true,
        };
        RemoteDeliverySettlementStore.Write(card.FolderPath, settlement);
        Assert.Null(IntegrationConflictRecovery.PrepareQueued(original, original.ReviewedResultSha!, Conflict("tip")));

        var config = Configuration();
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var batches = new BatchGateStore(_root);
        Assert.NotNull(AutoReviewStrandingWatchdog.PendingIntegration(card, authority, batches, settings, monolithOwned: false));
        var recovery = new IntegrationConflictRecovery(_ => "tip", (_, _, _) => false,
            _ => ["shared.cs"], _ => [card]);
        var entered = new List<string>();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(request =>
        {
            entered.Add(request.JobId);
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
        }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, conflictRecovery: recovery,
            pendingIntegration: candidate => AutoReviewStrandingWatchdog.PendingIntegration(
                candidate, authority, batches, settings, monolithOwned: false));
        coordinator.HoldForStartupRecovery(TimeSpan.FromSeconds(10));
        var b = coordinator.EnqueueAsync(laterB);
        var c = coordinator.EnqueueAsync(laterC);
        Assert.False(coordinator.HoldsDelivery(original.Project, original.JobId));
        coordinator.ReleaseStartupRecovery();

        await Task.WhenAll(b, c).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["A", "B", "C"], entered);
        Assert.Null(IntegrationConflictRecovery.ReadReservation(card));

        var replay = AutoReviewDeliveryResumeService.BuildIntegrationRequest(card, settlement, review, settings,
            monolithOwned: false);
        await coordinator.EnqueueAsync(replay, discardReplayCompletedBefore: settlement.RecordedAtUtc);
        Assert.Equal(["A", "B", "C"], entered);
    }

    [Theory]
    [InlineData(TaskStates.AutoReview)]
    [InlineData(TaskStates.Ready)]
    public async Task ReceiptWithoutAQueuedDeliveryOrConflictRoundDoesNotHoldTheLane(string state)
    {
        var owner = Request("A", 1);
        var later = Request("B", 2);
        var card = new TaskInfo { Id = owner.JobId, FolderPath = owner.JobFolderPath, State = state };
        Assert.Null(IntegrationConflictRecovery.PrepareQueued(owner, owner.ReviewedResultSha!, Conflict("tip")));
        var recovery = new IntegrationConflictRecovery(_ => "tip", (_, _, _) => false,
            _ => ["shared.cs"], _ => [card], new TimelineLog(NullLogger<TimelineLog>.Instance));
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            _ => Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged)),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, conflictRecovery: recovery);

        var result = await coordinator.EnqueueAsync(later).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.NotNull(IntegrationConflictRecovery.ReadReservation(card));
    }

    [Fact]
    public async Task ContinuousHoldRaisesOnePipelineHealthAlarmAndClearsWhenReleased()
    {
        var clock = new FakeTimeProvider(At.AddHours(2));
        var owner = Request("A", 1);
        var laterB = Request("B", 2);
        var laterC = Request("C", 3);
        var card = new TaskInfo { Id = owner.JobId, FolderPath = owner.JobFolderPath, State = TaskStates.Progress };
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        RecordConflictRound(timeline, card);
        Assert.Null(IntegrationConflictRecovery.PrepareQueued(owner, owner.ReviewedResultSha!, Conflict("tip")));
        var queue = new DeliveryIntegrationQueueBoard(clock);
        var pathReads = 0;
        var recovery = new IntegrationConflictRecovery(_ => "tip", (_, _, _) => false,
            _ =>
            {
                Interlocked.Increment(ref pathReads);
                return ["shared.cs"];
            }, _ => [card], timeline);
        var laneLog = new HoldLogger();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            _ => Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged)),
            laneLog, conflictRecovery: recovery, queueBoard: queue)
        { HoldRetryDelay = TimeSpan.FromMilliseconds(20) };
        var config = Configuration();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var health = new PipelineHealthService(new(), scanner, timeline, log,
            NullLogger<PipelineHealthService>.Instance, deliveryQueue: queue);

        coordinator.HoldForStartupRecovery(TimeSpan.FromSeconds(10));
        var b = coordinator.EnqueueAsync(laterB);
        var c = coordinator.EnqueueAsync(laterC);
        coordinator.ReleaseStartupRecovery();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (queue.ReadProject(owner.Project)?.Rows.Count(row => row.Holds.Count > 0) != 2
                   || Volatile.Read(ref pathReads) < 7)
                await Task.Delay(10, timeout.Token);
            Assert.Single(laneLog.Changes);
            var heldAt = clock.GetUtcNow();
            Assert.Contains($"B held by A on develop since {heldAt:O}", laneLog.Changes.Last());
            Assert.Contains($"C held by A on develop since {heldAt:O}", laneLog.Changes.Last());

            // The reservation predates the hold. The alarm measures the time the deliveries were held.
            await health.EvaluateAsync(clock.GetUtcNow().UtcDateTime);
            Assert.Empty(health.Snapshot(owner.Project, clock.GetUtcNow().UtcDateTime)!.Alerts);

            var facts = new AgentStudio.Operator.OperatorIntegrationConflictHoldFactSource(health);
            clock.Advance(PipelineHealthConventions.IntegrationConflictHoldBudget - TimeSpan.FromMinutes(1));
            await health.EvaluateAsync(clock.GetUtcNow().UtcDateTime);
            Assert.Empty(facts.Collect(clock.GetUtcNow().UtcDateTime));

            clock.Advance(TimeSpan.FromMinutes(1));
            await health.EvaluateAsync(clock.GetUtcNow().UtcDateTime);
            var fact = Assert.Single(facts.Collect(clock.GetUtcNow().UtcDateTime));
            Assert.Equal(AgentStudio.Operator.OperatorDecisionTypes.IntegrationConflictHold, fact.Type);
            Assert.Equal(owner.Project, fact.Project);
            Assert.Equal("A", fact.CardKey);
            clock.Advance(TimeSpan.FromHours(2));
            await health.EvaluateAsync(clock.GetUtcNow().UtcDateTime);
            var snapshot = health.Snapshot(owner.Project, clock.GetUtcNow().UtcDateTime)!;
            Assert.Equal("alarm", snapshot.Status);
            var alert = Assert.Single(snapshot.Alerts);
            Assert.Equal(PipelineHealthConventions.IntegrationConflictHoldKind, alert.Kind);
            Assert.Equal("Integration reservation for A is holding B, C", alert.Summary);
            Assert.Equal("A", alert.JobId);
            Assert.Single(log.Read(_root), row => row.Topic == OrchestratorLogTopics.PipelineHealth);
        }
        finally
        {
            await coordinator.EnqueueAsync(owner with { ReviewedResultSha = "resolved" }).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(b, c).WaitAsync(TimeSpan.FromSeconds(5));
        }

        await health.EvaluateAsync(clock.GetUtcNow().UtcDateTime);
        Assert.Empty(health.Snapshot(owner.Project, clock.GetUtcNow().UtcDateTime)!.Alerts);
        Assert.Empty(new AgentStudio.Operator.OperatorIntegrationConflictHoldFactSource(health)
            .Collect(clock.GetUtcNow().UtcDateTime));
        Assert.Equal(2, laneLog.Changes.Count);
        Assert.EndsWith("holds=none", laneLog.Changes.Last());
    }

    private sealed class HoldLogger : ILogger<RemoteDeliveryIntegrationCoordinator>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Changes { get; } = new();
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("remote-delivery-integration conflict holds changed", StringComparison.Ordinal))
                Changes.Enqueue(message);
        }
    }

    private IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "project", ["WatchPaths:0:Path"] = _root,
            ["TaskRepository"] = _root,
        }).Build();

    private static void RecordConflictRound(TimelineLog timeline, TaskInfo card)
        => Assert.True(timeline.Append(card.FolderPath, new TimelineEvent
        {
            Kind = TimelineEventKinds.LaneChanged,
            Details = new()
            {
                ["from"] = TaskStates.AutoReview, ["to"] = TaskStates.Ready,
                [LaneChangeCauses.DetailKey] = LaneChangeCauses.IntegrationRecovery,
            },
        }));

    private RemoteDeliveryIntegrationRequest Request(string id, int minute)
    {
        var folder = Path.Combine(_root, id);
        Directory.CreateDirectory(folder);
        return new("project", id, folder, _root, "develop", IntegrationStrategies.DirectMerge,
            PipelineTypes.Task, At.AddMinutes(minute), ReviewedResultSha: "delivery-" + id);
    }

    private static MergeIntoIntegrationResult Conflict(string tip) => MergeIntoIntegrationResult.RequiresAgentRound(
        ["shared.cs"], "Net-change replay conflicted.", new IntegrationConflictReport
        { IntegrationTipSha = tip, DeliverySha = "delivery-first", ConflictedFiles = ["shared.cs"] });

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
