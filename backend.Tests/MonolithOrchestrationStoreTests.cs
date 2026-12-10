using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class MonolithOrchestrationStoreTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Claim_complete_and_duplicate_completion_apply_once()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var claimed = fixture.Store.Claim(Claim("engine_one"));
        Assert.Equal("claimed", claimed.Status);
        Assert.Equal(run.RunId, claimed.Run!.RunId);
        var completion = Complete(claimed);

        var done = await fixture.Store.CompleteAsync(run.RunId, completion, default);
        var replay = await fixture.Store.CompleteAsync(run.RunId, completion, default);

        Assert.Equal("completed", done.Status);
        Assert.Equal(done with { StageResults = null }, replay with { StageResults = null });
        Assert.Equal(Assert.Single(done.StageResults!), Assert.Single(replay.StageResults!));
        Assert.Equal(1, fixture.Applier.Count);
    }

    [Fact]
    public void Claim_and_expiry_visit_only_indexed_open_runs_after_restart()
    {
        using var fixture = new Fixture(_time);
        var now = _time.GetUtcNow().UtcDateTime;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string Seed(int i, string status, OrchestrationStage stage = OrchestrationStage.ReviewDecision,
            bool claimable = true, DateTime? expiry = null)
        {
            var id = $"orch_{i:D8}";
            var updated = now.AddTicks(i - 30020);
            var run = new OrchestrationRunDto(id, "project", $"card-{i}", 1, status, stage,
                "{}", 0, updated, updated, status == "completed" ? updated : null, []);
            var lease = expiry is { } expiresAt
                ? new OrchestrationLeaseDto($"lease-{i}", id, "original", "instance", 7, updated, expiresAt, "active")
                : null;
            var item = new MonolithOrchestrationOccurrence(run, $"key-{i}", TaskStates.AutoReview,
                $"attempt-{i}", 2, 3, lease, lease?.Fence ?? 0, Claimable: claimable);
            File.WriteAllBytes(Path.Combine(fixture.DirectoryPath, id + ".json"),
                JsonSerializer.SerializeToUtf8Bytes(item, json));
            return id;
        }

        for (var i = 0; i < 30_000; i++) Seed(i, i % 2 == 0 ? "completed" : "failed");
        var oldest = Seed(30_000, "pending");
        for (var i = 30_001; i < 30_010; i++) Seed(i, "pending");
        var expired = Seed(30_010, "leased", expiry: now);
        for (var i = 30_011; i < 30_015; i++) Seed(i, "leased", expiry: now.AddMinutes(2));
        for (var i = 30_015; i < 30_018; i++) Seed(i, "applying");
        var unactivated = Seed(30_018, "pending", claimable: false);
        var unsupported = Seed(30_019, "pending", OrchestrationStage.Council);

        var store = fixture.Restart();
        var claim = store.Claim(Claim("engine_one"), out var pendingVisited, out var leasesVisited);

        Assert.Equal(oldest, claim.Run!.RunId);
        Assert.Equal(1, pendingVisited);
        Assert.Equal(2, leasesVisited);
        Assert.Equal("pending", store.Get(expired)!.Status);
        Assert.Equal("expired", store.GetOccurrence(expired)!.Lease!.Status);

        for (var i = 30_001; i < 30_010; i++)
            Assert.Equal($"orch_{i:D8}", store.Claim(Claim("engine_one")).Run!.RunId);
        var reclaimed = store.Claim(Claim("engine_one"));
        Assert.Equal(expired, reclaimed.Run!.RunId);
        Assert.Equal(8, reclaimed.Lease!.Fence);
        Assert.Equal("empty", store.Claim(Claim("engine_one")).Status);
        Assert.Equal("pending", store.Get(unactivated)!.Status);
        Assert.Equal("pending", store.Get(unsupported)!.Status);
    }

    [Fact]
    public void Claim_orders_by_updated_at_then_run_id_across_supported_stages()
    {
        using var fixture = new Fixture(_time);
        var older = fixture.Create();
        _time.Advance(TimeSpan.FromSeconds(1));
        var tied = new[] { OrchestrationStage.Council, OrchestrationStage.ReviewDecision }
            .Select(stage => fixture.Store.Create("project", "card", stage, "{}", $"key-{stage}",
                TaskStates.AutoReview, "attempt", 2, 3))
            .OrderBy(run => run.RunId).ToArray();
        var request = Claim("engine_one") with
        {
            SupportedStages = [tied[1].CurrentStage, tied[0].CurrentStage],
        };

        Assert.Equal(older.RunId, fixture.Store.Claim(request).Run!.RunId);
        Assert.Equal(tied[0].RunId, fixture.Store.Claim(request).Run!.RunId);
        Assert.Equal(tied[1].RunId, fixture.Store.Claim(request).Run!.RunId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Terminal_runs_return_persisted_output_after_restart(bool fail)
    {
        using var fixture = new Fixture(_time);
        if (fail) fixture.Applier.Refusal = "test refusal";

        const string output = """{"activeChoice":{"question":"Continue?"}}""";
        var run = fixture.Create();
        var claim = fixture.Store.Claim(Claim("engine_one"));
        var completion = Complete(claim) with { OutputJson = output };
        await fixture.Store.CompleteAsync(run.RunId, completion, default);
        var restarted = fixture.Restart();
        var terminal = restarted.GetOccurrence(run.RunId)!;

        Assert.Equal(fail ? "failed" : "completed", terminal.Run.Status);
        Assert.Equal(output, terminal.Completion!.OutputJson);
        Assert.Equal(!fail, restarted.CanBlockCard(run.RunId, "project", "card", TaskStates.AutoReview));
        Assert.Empty(Assert.Single(restarted.ListRunMetadata("project", terminal.Run.Status)).PayloadJson);
        Assert.Equal(run.PayloadJson, restarted.GetByIdempotencyKey("transition_key")!.PayloadJson);
        if (!fail)
            Assert.Equal(output, Assert.Single(Assert.Single(restarted.List("project", "completed")).StageResults!).OutputJson);
        var replay = await restarted.CompleteAsync(run.RunId, completion, default);
        Assert.Equal(terminal.Run.Status, replay.Status);
        Assert.Equal(1, fixture.Applier.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            restarted.CompleteAsync(run.RunId, completion with { OutputJson = "{}" }, default));
    }

    [Fact]
    public void A_failed_claim_write_keeps_the_pending_run_claimable()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var path = Path.Combine(fixture.DirectoryPath, run.RunId + ".json");
        var backup = path + ".backup";
        File.Move(path, backup);
        Directory.CreateDirectory(path);

        Assert.ThrowsAny<IOException>(() => fixture.Store.Claim(Claim("engine_one")));
        Assert.Equal("pending", fixture.Store.Get(run.RunId)!.Status);

        Directory.Delete(path);
        File.Move(backup, path);
        var claim = fixture.Store.Claim(Claim("engine_one"));
        Assert.Equal(1, claim.Lease!.Fence);
        Assert.Equal(claim.Lease, fixture.Restart().GetOccurrence(run.RunId)!.Lease);
    }

    [Fact]
    public void Renew_release_and_reclaim_increment_the_fence()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var first = fixture.Store.Claim(Claim("engine_one"));
        var lease = first.Lease!;
        var renewed = fixture.Store.Renew(run.RunId,
            new(lease.EngineId, lease.InstanceId, lease.LeaseId, lease.Fence, 180));
        Assert.True(renewed.ExpiresAt > lease.ExpiresAt);

        var released = fixture.Store.Release(run.RunId,
            new(lease.EngineId, lease.InstanceId, lease.LeaseId, lease.Fence, "retry"));
        Assert.Equal("pending", released.Status);
        var second = fixture.Store.Claim(Claim("engine_two"));
        Assert.Equal(lease.Fence + 1, second.Lease!.Fence);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Renew(run.RunId,
            new(lease.EngineId, lease.InstanceId, lease.LeaseId, lease.Fence)));
    }

    [Fact]
    public async Task Expired_lease_is_reclaimed_and_stale_completion_is_rejected()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var stale = fixture.Store.Claim(Claim("engine_one"));
        _time.Advance(TimeSpan.FromMinutes(3));
        var fresh = fixture.Store.Claim(Claim("engine_two"));

        Assert.Equal(stale.Lease!.Fence + 1, fresh.Lease!.Fence);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Store.CompleteAsync(run.RunId, Complete(stale), default));
        Assert.Equal(0, fixture.Applier.Count);
    }

    [Fact]
    public void Expired_claim_is_alertable_without_another_engine_claim()
    {
        using var fixture = new Fixture(_time);
        fixture.Create();
        var claimed = fixture.Store.Claim(Claim("engine_one"));
        var occurrence = fixture.Store.GetOccurrence(claimed.Run!.RunId)!;
        Assert.False(MonolithOrchestrationRecoveryService.ShouldAlert(occurrence,
            _time.GetUtcNow().UtcDateTime));

        _time.Advance(TimeSpan.FromMinutes(3));

        Assert.Equal("leased", fixture.Store.Get(claimed.Run.RunId)!.Status);
        Assert.True(MonolithOrchestrationRecoveryService.ShouldAlert(occurrence,
            _time.GetUtcNow().UtcDateTime));
    }

    [Fact]
    public void Active_decision_wait_crosses_the_healthy_engine_alert_bound_at_fifteen_minutes()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var occurrence = fixture.Store.GetOccurrence(run.RunId)!;
        _time.Advance(TimeSpan.FromMinutes(14));
        Assert.False(MonolithOrchestrationRecoveryService.ShouldAlertHealthyLongWait(
            occurrence, _time.GetUtcNow().UtcDateTime));
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(MonolithOrchestrationRecoveryService.ShouldAlertHealthyLongWait(
            occurrence, _time.GetUtcNow().UtcDateTime));
        fixture.Store.Supersede(run.RunId, TaskStates.Ready);
        Assert.False(MonolithOrchestrationRecoveryService.ShouldAlertHealthyLongWait(
            fixture.Store.GetOccurrence(run.RunId)!, _time.GetUtcNow().UtcDateTime));
    }

    [Fact]
    public async Task ApplyingAcceptDecisionsAllEnqueueWhileTheFirstIntegrationIsStillRunning()
    {
        using var fixture = new Fixture(_time);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        var cards = new[] { "card-a", "card-b", "card-c" };
        foreach (var card in cards)
        {
            var run = fixture.Store.Create("project", card, OrchestrationStage.ReviewDecision, "{}",
                $"review:{card}", TaskStates.AutoReview, $"attempt:{card}", 2, 3);
            var claim = fixture.Store.Claim(Claim("engine_one"));
            Assert.Equal(run.RunId, claim.Run!.RunId);
            var receipt = fixture.Store.SubmitCompletion(run.RunId, Complete(claim) with
            {
                OutputJson = """{"decision":"AcceptAndIntegrate"}""",
                IdempotencyKey = $"complete:{card}",
            }, stopped.Token);
            Assert.Equal("applying", receipt.Status);
        }

        var board = new DeliveryIntegrationQueueBoard(_time);
        var release = new TaskCompletionSource<MergeIntoIntegrationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(_ => release.Task,
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, queueBoard: board);
        var restarted = new MonolithOrchestrationStore(fixture.DirectoryPath, _time,
            new QueuingApplier(coordinator, fixture.DirectoryPath, _time.GetUtcNow()));
        var recovery = restarted.RecoverApplyingAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (board.ReadProject("project")?.Rows.Count != cards.Length)
                await Task.Delay(10, timeout.Token);

            Assert.False(recovery.IsCompleted);
            Assert.Equal(cards, board.ReadProject("project")!.Rows.Select(row => row.JobId).Order());
            Assert.Equal(3, restarted.List(null, "applying").Count);
        }
        finally
        {
            release.TrySetResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
            await recovery.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(3, restarted.List(null, "completed").Count);
    }

    private sealed class QueuingApplier(RemoteDeliveryIntegrationCoordinator coordinator, string directory,
        DateTimeOffset deliveredAt) : IMonolithOrchestrationApplier
    {
        public Task ApplyAsync(MonolithOrchestrationOccurrence occurrence,
            CompleteOrchestrationStageRequest completion, CancellationToken ct)
        {
            var folder = Directory.CreateDirectory(Path.Combine(directory, occurrence.Run.TaskId)).FullName;
            return coordinator.EnqueueAsync(new(occurrence.Run.ProjectId, occurrence.Run.TaskId,
                folder, directory, "develop", IntegrationStrategies.DirectMerge, PipelineTypes.Task, deliveredAt));
        }
    }

    [Fact]
    public async Task Pending_and_applying_occurrences_recover_after_restart()
    {
        using var fixture = new Fixture(_time);
        var pending = fixture.Create();
        var restarted = fixture.Restart();
        Assert.Equal("pending", restarted.Get(pending.RunId)!.Status);
        var claim = restarted.Claim(Claim("engine_one"));
        fixture.Applier.ThrowNext = true;
        await Assert.ThrowsAsync<IOException>(() =>
            restarted.CompleteAsync(pending.RunId, Complete(claim), default));
        Assert.Equal("applying", restarted.Get(pending.RunId)!.Status);
        Assert.True(restarted.CanBlockCard(pending.RunId, "project", "card", TaskStates.AutoReview));

        var recovered = fixture.Restart();
        await recovered.RecoverApplyingAsync(default);
        Assert.Equal("completed", recovered.Get(pending.RunId)!.Status);
        Assert.False(recovered.CanBlockCard(pending.RunId, "project", "card", TaskStates.AutoReview));
        Assert.Equal("empty", recovered.Claim(Claim("engine_one")).Status);
        Assert.Equal(1, fixture.Applier.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_bounds_the_first_enqueue_wait_and_retries_without_duplicating_delivery(bool catalogWait)
    {
        using var fixture = new Fixture(_time);
        var logger = new RecoveryLogger();
        var lane = new HangingIntegrationLane(_time, catalogWait);
        var setup = new MonolithOrchestrationStore(fixture.DirectoryPath, _time, lane);
        var runs = Enumerable.Range(1, 3).Select(i =>
        {
            var run = setup.Create($"project-{i}", $"card-{i}", OrchestrationStage.ReviewDecision,
                "{}", $"review-{i}", TaskStates.AutoReview, $"attempt-{i}", 2, 3, profile: "ReviewReport");
            setup.SubmitCompletion(run.RunId, Complete(setup.Claim(Claim("engine_one"))) with
            {
                IdempotencyKey = $"complete-{i}",
                OutputJson = """{"decision":"AcceptAndIntegrate"}""",
            }, new CancellationToken(canceled: true));
            _time.Advance(TimeSpan.FromMinutes(1));
            return run;
        }).ToArray();

        _time.Advance(TimeSpan.FromMinutes(30));
        var recovered = new MonolithOrchestrationStore(fixture.DirectoryPath, _time, lane, logger: logger);
        var deadline = TimeSpan.FromSeconds(10);
        try
        {
            var pass = recovered.RecoverApplyingAsync(default);
            await lane.Waiting.Reader.ReadAsync().AsTask().WaitAsync(deadline);
            await lane.FirstDeliveryStarted.Task.WaitAsync(deadline);
            Assert.False(pass.IsCompleted);
            Assert.Equal(
                $"orchestration-application-recovery-pass applying=3 oldestAgeSeconds=1980 waitingRun={runs[0].RunId}",
                Assert.Single(logger.Passes));

            // The other two deliveries finish in real time. The fake clock must not
            // reach the budget before they do: advancing it expires every open wait.
            using (var settled = new CancellationTokenSource(deadline))
            {
                while (runs[1..].Any(run => recovered.Get(run.RunId)?.Status != "completed"))
                    await Task.Delay(TimeSpan.FromMilliseconds(10), settled.Token);
            }

            _time.Advance(MonolithOrchestrationStore.IntegrationWaitBudget);
            await pass.WaitAsync(deadline);

            Assert.All(runs[1..], run => Assert.Equal("completed", recovered.Get(run.RunId)?.Status));
            var pending = Assert.Single(recovered.OverdueUnattemptedApplications());
            Assert.Equal(runs[0].RunId, pending.Run.RunId);
            Assert.Null(pending.ApplicationFailure);
            Assert.False(recovered.IsApplying(runs[0].RunId));

            recovered.ReapplyOverdueApplications(default);
            await lane.Waiting.Reader.ReadAsync().AsTask().WaitAsync(deadline);
            Assert.Equal(1, lane.FirstDeliveryStarts);
            Assert.Equal("applying", recovered.Get(runs[0].RunId)?.Status);
        }
        finally
        {
            lane.Release.TrySetResult();
            using var timeout = new CancellationTokenSource(deadline);
            while (recovered.IsApplying(runs[0].RunId))
                await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }
        Assert.Equal("completed", recovered.Get(runs[0].RunId)?.Status);
    }

    private sealed class RecoveryLogger : ILogger<MonolithOrchestrationStore>
    {
        public List<string> Passes { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("orchestration-application-recovery-pass ", StringComparison.Ordinal))
                Passes.Add(message);
        }
    }

    private sealed class HangingIntegrationLane : IMonolithOrchestrationApplier
    {
        private readonly TimeProvider _time;
        private readonly RemoteDeliveryIntegrationCoordinator _lane;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstDeliveryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Threading.Channels.Channel<bool> Waiting { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<bool>();
        private int _firstDeliveryStarts;
        public int FirstDeliveryStarts => Volatile.Read(ref _firstDeliveryStarts);

        public HangingIntegrationLane(TimeProvider time, bool catalogWait)
        {
            _time = time;
            _lane = new RemoteDeliveryIntegrationCoordinator(async request =>
            {
                if (request.JobId == "card-1")
                {
                    Interlocked.Increment(ref _firstDeliveryStarts);
                    FirstDeliveryStarted.TrySetResult();
                    if (catalogWait && !Release.Task.IsCompleted)
                        return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.RuntimeCatalogWaiting);
                    await Release.Task;
                }
                return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged);
            }, NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
                checkCatalogWait: (request, _) => Task.FromResult(
                    catalogWait && request.JobId == "card-1" && _firstDeliveryStarts > 0 && !Release.Task.IsCompleted
                        ? MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.RuntimeCatalogWaiting)
                        : null))
            { HoldRetryDelay = TimeSpan.FromMilliseconds(20) };
        }

        public Task ApplyAsync(MonolithOrchestrationOccurrence item,
            CompleteOrchestrationStageRequest completion, CancellationToken ct)
        {
            Assert.Equal("AcceptAndIntegrate", item.EngineReceipt?.Action);
            var request = new RemoteDeliveryIntegrationRequest(item.Run.ProjectId, item.Run.TaskId,
                Path.Combine(Path.GetTempPath(), item.Run.RunId), null, "develop",
                IntegrationStrategies.DirectMerge, PipelineTypes.Task,
                new DateTimeOffset(item.Run.CreatedAt));
            var result = MonolithOrchestrationApplier.WaitForIntegrationAsync(_lane.EnqueueAsync(request), _time, ct);
            if (item.Run.TaskId == "card-1") Waiting.Writer.TryWrite(true);
            return result;
        }
    }

    [Theory]
    [InlineData(TaskStates.Ready)]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.Archive)]
    public async Task Applying_decision_is_superseded_after_the_card_leaves_its_source_lane(string observedState)
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var claim = fixture.Store.Claim(Claim("engine_one"));
        var completion = Complete(claim) with { OutputJson = "{\"decision\":\"DegradeWithFollowUp\"}" };
        fixture.Applier.ThrowNext = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Store.CompleteAsync(run.RunId,
            completion, default));
        Assert.True(fixture.Store.CanBlockCard(run.RunId, "project", "card", TaskStates.AutoReview));
        fixture.Applier.CurrentState = observedState;

        var restarted = fixture.Restart();
        await restarted.RecoverApplyingAsync(default);

        Assert.Equal("cancelled", restarted.Get(run.RunId)!.Status);
        Assert.Contains($"observed={observedState}", restarted.GetOccurrence(run.RunId)!.CancellationReason);
        Assert.False(restarted.CanBlockCard(run.RunId, "project", "card", observedState));
        Assert.Empty(restarted.WaitingOccurrences());
        Assert.Equal("empty", restarted.Claim(Claim("engine_one")).Status);
        Assert.Equal(0, fixture.Applier.Count);
        Assert.Equal(observedState, Assert.Single(fixture.Applier.SupersededStates));
        Assert.Equal("cancelled", fixture.Restart().Get(run.RunId)!.Status);
    }

    [Fact]
    public async Task Operator_fix_round_supersedes_an_applying_review_decision_at_the_lane_move()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var claim = fixture.Store.Claim(Claim("engine_one"));
        var completion = Complete(claim) with { OutputJson = "{\"decision\":\"DegradeWithFollowUp\"}" };
        fixture.Applier.ThrowNext = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Store.CompleteAsync(run.RunId,
            completion, default));

        var moved = await fixture.Store.WithCardMoveAsync("project", "card",
            TaskStates.AutoReview, TaskStates.Ready,
            () => Task.FromResult(new MoveJobOutcome(MoveJobStatus.Success)), default);

        Assert.Equal(MoveJobStatus.Success, moved.Status);
        Assert.Equal("cancelled", fixture.Store.Get(run.RunId)!.Status);
        Assert.False(fixture.Store.CanBlockCard(run.RunId, "project", "card", TaskStates.Ready));
        Assert.Equal(TaskStates.Ready, Assert.Single(fixture.Applier.SupersededStates));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.CompleteAsync(
            run.RunId, completion, default));
        Assert.Equal(0, fixture.Applier.Count);
    }

    [Fact]
    public async Task Malformed_applying_decision_is_settled_once_after_restart()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var claim = fixture.Store.Claim(Claim("engine_one"));
        fixture.Applier.ThrowNext = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Store.CompleteAsync(run.RunId,
            Complete(claim), default));
        fixture.Applier.ThrowMalformed = true;
        var recovered = fixture.Restart();
        var malformed = new List<string>();
        await recovered.RecoverApplyingAsync(default,
            onMalformed: (item, _) => malformed.Add(item.Run.RunId));
        await recovered.RecoverApplyingAsync(default,
            onMalformed: (item, _) => malformed.Add(item.Run.RunId));

        Assert.Equal(run.RunId, Assert.Single(malformed));
        Assert.Equal("failed", recovered.Get(run.RunId)!.Status);
        Assert.Contains("unrecoverable-application", recovered.GetOccurrence(run.RunId)!.CancellationReason);
        Assert.False(recovered.CanBlockCard(run.RunId, "project", "card", TaskStates.AutoReview));
        Assert.Empty(recovered.WaitingOccurrences());
        Assert.Equal("failed", fixture.Restart().Get(run.RunId)!.Status);
    }

    [Fact]
    public async Task Refused_operator_move_keeps_the_applying_decision_recoverable()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var claim = fixture.Store.Claim(Claim("engine_one"));
        fixture.Applier.ThrowNext = true;
        await Assert.ThrowsAsync<IOException>(() => fixture.Store.CompleteAsync(run.RunId,
            Complete(claim), default));

        await fixture.Store.WithCardMoveAsync("project", "card", TaskStates.AutoReview,
            TaskStates.Ready,
            () => Task.FromResult(new MoveJobOutcome(MoveJobStatus.Failure)), default);
        Assert.Equal("applying", fixture.Store.Get(run.RunId)!.Status);
        await fixture.Store.RecoverApplyingAsync(default);
        Assert.Equal("completed", fixture.Store.Get(run.RunId)!.Status);
        Assert.Equal(1, fixture.Applier.Count);
    }

    [Fact]
    public async Task Operator_continue_supersedes_only_decisions_open_when_it_started()
    {
        using var fixture = new Fixture(_time);
        var review = fixture.Create();
        var prior = fixture.Store.OpenLaneDecisionIds("project", "card");
        var later = fixture.Store.Create("project", "card", OrchestrationStage.GateDispatch,
            "{}", "gate:after-continue", TaskStates.AutoReview, "gate_attempt", 2, 3);

        await fixture.Store.SupersedeRunsAsync("project", "card", prior,
            TaskStates.AutoReview, "operator-continue", default);

        Assert.Equal("cancelled", fixture.Store.Get(review.RunId)!.Status);
        Assert.Contains("operator-continue", fixture.Store.GetOccurrence(review.RunId)!.CancellationReason);
        Assert.Equal("pending", fixture.Store.Get(later.RunId)!.Status);
        Assert.Equal(TaskStates.AutoReview, Assert.Single(fixture.Applier.SupersededStates));
    }

    [Fact]
    public async Task Deterministic_refusal_settles_once_and_recovery_does_not_reapply()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var claimed = fixture.Store.Claim(Claim("engine_one"));
        fixture.Applier.Refusal = "IntegrationFailed integration-pending";

        var refused = await fixture.Store.CompleteAsync(run.RunId, Complete(claimed), default);
        await fixture.Store.RecoverApplyingAsync(default);
        await fixture.Store.RecoverApplyingAsync(default);

        Assert.Equal("failed", refused.Status);
        Assert.Equal(1, fixture.Applier.Calls);
        var persisted = fixture.Restart().GetOccurrence(run.RunId)!;
        Assert.Equal(1, persisted.ApplicationAttempts);
        Assert.Equal(fixture.Applier.Refusal, persisted.ApplicationFailure);
        Assert.Empty(fixture.Store.WaitingOccurrences());
    }

    [Fact]
    public async Task Transient_application_failure_has_three_attempt_limit()
    {
        using var fixture = new Fixture(_time);
        var run = fixture.Create();
        var claimed = fixture.Store.Claim(Claim("engine_one"));
        fixture.Applier.AlwaysFail = true;

        await Assert.ThrowsAsync<IOException>(() =>
            fixture.Store.CompleteAsync(run.RunId, Complete(claimed), default));
        var retries = new List<string>();
        await fixture.Store.RecoverApplyingAsync(default,
            onRetry: (item, _) => retries.Add(item.Run.RunId));
        await fixture.Store.RecoverApplyingAsync(default);
        await fixture.Store.RecoverApplyingAsync(default);

        Assert.Equal("failed", fixture.Store.Get(run.RunId)!.Status);
        Assert.Equal(run.RunId, Assert.Single(retries));
        Assert.Equal(MonolithOrchestrationStore.MaximumApplicationAttempts, fixture.Applier.Calls);
        Assert.Equal(MonolithOrchestrationStore.MaximumApplicationAttempts,
            fixture.Restart().GetOccurrence(run.RunId)!.ApplicationAttempts);
    }

    [Fact]
    public void Idempotent_occurrence_creation_does_not_duplicate_pending_work()
    {
        using var fixture = new Fixture(_time);
        var first = fixture.Create();
        var second = fixture.Create();
        Assert.Equal(first.RunId, second.RunId);
        Assert.Single(fixture.Store.List(null, null));
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Create("project", "card",
            OrchestrationStage.ReviewDecision, "{\"changed\":true}", "transition_key",
            TaskStates.AutoReview, "attempt", 3, 3));
    }

    [Fact]
    public void Prepared_review_occurrence_survives_restart_and_cannot_be_claimed_before_settlement()
    {
        using var fixture = new Fixture(_time);
        var prepared = fixture.Store.Create("project", "card", OrchestrationStage.ReviewDecision,
            "{}", "review-report:review_attempt:report_key", TaskStates.AutoReview,
            "review_attempt", 3, 4, claimable: false);
        Assert.Equal("empty", fixture.Store.Claim(Claim("engine_one")).Status);

        var restarted = fixture.Restart();
        Assert.Equal(prepared.RunId, Assert.Single(restarted.AwaitingActivation()).Run.RunId);
        Assert.Equal("empty", restarted.Claim(Claim("engine_one")).Status);
        restarted.Activate(prepared.RunId);
        Assert.Equal(prepared.RunId, restarted.Claim(Claim("engine_one")).Run!.RunId);
        Assert.Empty(fixture.Restart().AwaitingActivation());
    }

    [Theory]
    [InlineData("review-settlement-failed")]
    [InlineData("review-settlement-rejected")]
    public void Unaccepted_review_has_a_durable_cancellation_receipt_and_can_be_prepared_again(string reason)
    {
        using var fixture = new Fixture(_time);
        var prepared = fixture.Store.Create("project", "card", OrchestrationStage.ReviewDecision,
            "{}", "review-report:review_attempt:report_key", TaskStates.AutoReview,
            "review_attempt", 3, 4, claimable: false);

        fixture.Store.CancelUnactivated(prepared.RunId, reason);
        var restarted = fixture.Restart();
        Assert.Equal("cancelled", restarted.Get(prepared.RunId)!.Status);
        var receipt = Assert.Single(restarted.List(null, "cancelled"));
        var persisted = System.Text.Json.JsonSerializer.Deserialize<MonolithOrchestrationOccurrence>(
            File.ReadAllText(Path.Combine(fixture.DirectoryPath, receipt.RunId + ".json")),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(reason, persisted!.CancellationReason);
        Assert.Empty(restarted.WaitingOccurrences());
        Assert.Equal(prepared.RunId, Assert.Single(restarted.AwaitingActivation()).Run.RunId);
        Assert.Equal("empty", restarted.Claim(Claim("engine_one")).Status);

        var retried = restarted.Create("project", "card", OrchestrationStage.ReviewDecision,
            "{\"reviewOutcome\":\"Pass\"}", "review-report:review_attempt:report_key", TaskStates.AutoReview,
            "review_attempt", 4, 5, claimable: false);
        Assert.Equal(prepared.RunId, retried.RunId);
        Assert.Equal("{\"reviewOutcome\":\"Pass\"}", restarted.Get(retried.RunId)!.PayloadJson);
        Assert.Equal(4, restarted.GetOccurrence(retried.RunId)!.AuthorityFence);
        Assert.Equal(5, restarted.GetOccurrence(retried.RunId)!.AuthorityEpoch);
        restarted.Activate(retried.RunId);
        Assert.Equal(retried.RunId, restarted.Claim(Claim("engine_one")).Run!.RunId);
    }

    [Fact]
    public void Unaccepted_review_retried_with_the_same_report_reopens_the_cancelled_preparation()
    {
        using var fixture = new Fixture(_time);
        var prepared = fixture.Store.Create("project", "card", OrchestrationStage.ReviewDecision,
            "{}", "review-report:review_attempt:report_key", TaskStates.AutoReview,
            "review_attempt", 3, 4, claimable: false);
        fixture.Store.CancelUnactivated(prepared.RunId, "review-settlement-rejected");
        var restarted = fixture.Restart();

        var retried = restarted.Create("project", "card", OrchestrationStage.ReviewDecision,
            "{}", "review-report:review_attempt:report_key", TaskStates.AutoReview,
            "review_attempt", 3, 4, claimable: false);

        Assert.Equal(prepared.RunId, retried.RunId);
        Assert.Equal("pending", retried.Status);
        Assert.Null(restarted.GetOccurrence(retried.RunId)!.CancellationReason);
        restarted.Activate(retried.RunId);
        Assert.Equal(retried.RunId, restarted.Claim(Claim("engine_one")).Run!.RunId);
    }

    [Fact]
    public void Superseded_preparation_stays_terminal_after_restart_and_same_key_replay()
    {
        using var fixture = new Fixture(_time);
        var prepared = fixture.Store.Create("project", "card", OrchestrationStage.ReviewDecision,
            "{}", "review-report:attempt:report", TaskStates.AutoReview,
            "attempt", 3, 4, claimable: false);
        fixture.Store.Supersede(prepared.RunId, TaskStates.Ready);

        var restarted = fixture.Restart();
        Assert.Empty(restarted.AwaitingActivation());
        var replay = restarted.Create("project", "card", OrchestrationStage.ReviewDecision,
            "{}", "review-report:attempt:report", TaskStates.AutoReview,
            "attempt", 3, 4, claimable: false);
        Assert.Equal("cancelled", replay.Status);
        Assert.Throws<InvalidOperationException>(() => restarted.Activate(prepared.RunId));
        Assert.Equal("empty", restarted.Claim(Claim("engine_one")).Status);
    }

    [Fact]
    public async Task Periodic_sweep_coalesces_until_the_prior_occurrence_is_applied()
    {
        using var fixture = new Fixture(_time);
        var first = fixture.Store.CreatePeriodic("project", "card",
            OrchestrationStage.OperatorSweep, "{}", "fix:review-one",
            TaskStates.HumanReview, "review_attempt", 3, 4, TimeSpan.FromMinutes(10));
        _time.Advance(TimeSpan.FromMinutes(11));
        var stillPending = fixture.Store.CreatePeriodic("project", "card",
            OrchestrationStage.OperatorSweep, "{}", "fix:review-one",
            TaskStates.HumanReview, "review_attempt", 3, 4, TimeSpan.FromMinutes(10));
        Assert.Equal(first.RunId, stillPending.RunId);
        var claimed = fixture.Store.Claim(new("engine", "instance",
            [OrchestrationStage.OperatorSweep]));
        await fixture.Store.CompleteAsync(first.RunId,
            new("engine", "instance", claimed.Lease!.LeaseId, claimed.Lease.Fence,
                OrchestrationStage.OperatorSweep, OrchestrationAction.Continue,
                "{}", "complete:periodic"), default);
        var next = fixture.Store.CreatePeriodic("project", "card",
            OrchestrationStage.OperatorSweep, "{}", "fix:review-two",
            TaskStates.HumanReview, "review_attempt", 3, 4, TimeSpan.FromMinutes(10));
        Assert.NotEqual(first.RunId, next.RunId);
    }

    private static OrchestrationClaimRequest Claim(string engine)
        => new(engine, "instance_one", [OrchestrationStage.ReviewDecision], 120);

    private static CompleteOrchestrationStageRequest Complete(OrchestrationClaimResponse claim)
        => new(claim.Lease!.EngineId, claim.Lease.InstanceId, claim.Lease.LeaseId,
            claim.Lease.Fence, OrchestrationStage.ReviewDecision,
            OrchestrationAction.Continue, "{}", "completion_key");

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(),
            "orchestration-test-" + Guid.NewGuid().ToString("N"));
        public string DirectoryPath => _directory;
        private readonly FakeTimeProvider _time;
        public FakeApplier Applier { get; } = new();
        public MonolithOrchestrationStore Store { get; }

        public Fixture(FakeTimeProvider time)
        {
            _time = time;
            Store = Restart();
        }

        public MonolithOrchestrationStore Restart() => new(_directory, _time, Applier);
        public OrchestrationRunDto Create() => Store.Create("project", "card",
            OrchestrationStage.ReviewDecision, "{}", "transition_key",
            TaskStates.AutoReview, "attempt", 2, 3);
        public void Dispose() => Directory.Delete(_directory, recursive: true);
    }

    private sealed class FakeApplier : IMonolithOrchestrationApplier, IOrchestrationSupersessionAudit
    {
        public int Count { get; private set; }
        public int Calls { get; private set; }
        public bool ThrowNext { get; set; }
        public bool ThrowMalformed { get; set; }
        public string CurrentState { get; set; } = TaskStates.AutoReview;
        public List<string?> SupersededStates { get; } = [];
        public void RecordSuperseded(MonolithOrchestrationOccurrence occurrence, string? observedState)
            => SupersededStates.Add(observedState);
        public bool AlwaysFail { get; set; }
        public string? Refusal { get; set; }
        public Task ApplyAsync(MonolithOrchestrationOccurrence occurrence,
            CompleteOrchestrationStageRequest completion, CancellationToken ct)
        {
            Calls++;
            if (Refusal is not null)
                throw new OrchestrationApplicationRefusedException(Refusal);
            if (AlwaysFail)
                throw new IOException("Simulated persistent storage error.");
            if (ThrowNext)
            {
                ThrowNext = false;
                throw new IOException("Simulated crash before authority effect.");
            }
            if (ThrowMalformed)
                throw new InvalidDataException("Frozen decision data is malformed.");
            if (CurrentState != occurrence.ExpectedSourceState)
                throw new OrchestrationSourceStateMismatchException(CurrentState);
            Count++;
            return Task.CompletedTask;
        }
    }
}
