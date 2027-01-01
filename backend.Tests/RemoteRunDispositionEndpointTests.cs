extern alias Runner;
extern alias EngineAssembly;

using AgentStudio.DecisionRecords;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RemoteRunDispositionEndpointTests(RemoteRunDispositionEndpointTests.Claims claims)
    : IClassFixture<RemoteRunDispositionEndpointTests.Claims>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "run-disposition-" + Guid.NewGuid().ToString("N"));
    private string WatchPath => _sharedWatchPath ?? Path.Combine(_root, "projects", "disposition");
    private string? _sharedWatchPath;

    // One-card requests with distinct ids can share the monolith. Sweeps and
    // repeated identities need an empty lease journal. Engine tests also
    // bind a different transition policy and inspect the whole decision list.
    public sealed class Claims() : SharedTestHost("disposition-claims-")
    {
        internal string Watch => Path.Combine(Root, "projects", "disposition");

        protected override void ConfigureHost(IWebHostBuilder builder)
            => Configure(builder, Root, Watch, engineCoding: false);
    }

    [Fact]
    public async Task Backlog_revoke_stops_a_claim_using_the_visible_card_key_on_the_next_heartbeat()
    {
        await using var factory = BuildFactory();
        using var http = Client(factory);
        const string id = "keyed-revoke";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-4877");
        Assert.NotEqual(taskKey, Current(factory, id).TaskKey);
        var lease = factory.Services.GetRequiredService<RunLeaseService>().Peek(taskKey).Lease!;
        using var runner = new Runner::AgentRunner.TaskServerClient(http, "runner-a", DefaultClientIdentity.Id);
        using var run = new CancellationTokenSource();
        // The heartbeat ends by event: the answered revoke makes the next heartbeat cancel the run.
        // The outer limit only guards against a hang, so a slow host cannot cancel the heartbeat first.
        using var hangGuard = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var delays = 0;
        var options = new Runner::AgentRunner.RunnerOptions
        {
            ServerUrl = http.BaseAddress!.ToString(), RunnerId = "runner-a", RunnerName = "Runner A",
            Hostname = "host-a", BackendName = "codex", WorkDir = _root, BaseBranch = "develop",
            TtlSeconds = 120, HeartbeatSeconds = 30,
        };
        var runnerLease = new RunLeaseInfoDto(
            taskKey, "runner-a", "Runner A", "host-a", 0, "codex", lease.LeaseId,
            lease.FencingToken, lease.AcquiredAt, lease.ExpiresAt, attempt.AttemptId, attempt.AuthorityEpoch);
        var heartbeat = new Runner::AgentRunner.LeaseHeartbeat(runner, options, runnerLease, _ => { },
            async (_, _) =>
            {
                Assert.True(++delays == 1, "A second heartbeat ran: the revoke did not stop the run on the next heartbeat.");
                var moved = await http.PostAsJsonAsync(MoveRoute(taskKey),
                    new { targetState = TaskStates.Backlog, runIntent = "revoke" }, hangGuard.Token);
                Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
            });

        await heartbeat.RunAsync(run, hangGuard.Token);

        Assert.False(hangGuard.IsCancellationRequested,
            "The heartbeat hit the two-minute hang guard instead of stopping on the revoke.");
        Assert.True(run.IsCancellationRequested, "The revoke did not cancel the run on the next heartbeat.");
        Assert.True(heartbeat.LeaseLost);
        Assert.Equal(1, delays);
        Assert.Contains("revoked", heartbeat.LeaseLossReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TaskStates.Backlog, Current(factory, id).State);
    }

    [Fact]
    public async Task Move_to_ready_of_a_keyed_remote_run_revokes_it_and_refuses_the_next_renewal()
    {
        // AGT-5331: the claim files the run under the visible key, the board
        // moved AGT-5310 to Ready and the host kept renewing.
        var factory = SharedClaims();
        using var http = Client(factory);
        const string id = "keyed-ready-revoke";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-5331A");
        Assert.NotEqual(taskKey, Current(factory, id).TaskKey);
        var leases = factory.Services.GetRequiredService<RunLeaseService>();

        var moved = await http.PostAsJsonAsync(MoveRoute(id),
            new { targetState = TaskStates.Ready, runIntent = "revoke" });

        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        Assert.Equal(TaskStates.Ready, Current(factory, id).State);
        var run = factory.Services.GetRequiredService<AttemptAuthorityService>().GetRun(attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Superseded, run.State);
        Assert.Equal("operator-revoked", run.TerminalOutcome);
        Assert.Equal("Free", leases.Peek(taskKey).Outcome);
        var renewed = leases.Renew(new RunLeaseHeartbeatRequest(taskKey, attempt.Lease!.LeaseId, attempt.LastFence,
            "runner-a", 120, attempt.AttemptId, attempt.AuthorityEpoch, "heartbeat-after-revoke"));
        Assert.False(renewed.Granted);
    }

    [Fact]
    public async Task Move_out_of_progress_of_a_keyed_remote_run_without_intent_is_refused()
    {
        var factory = SharedClaims();
        using var http = Client(factory);
        const string id = "keyed-ready-no-intent";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-5331B");

        var moved = await http.PostAsJsonAsync(MoveRoute(id), new { targetState = TaskStates.Ready });

        Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);
        Assert.Equal(TaskStates.Progress, Current(factory, id).State);
        Assert.Equal(AttemptLifecycleState.Leased,
            factory.Services.GetRequiredService<AttemptAuthorityService>().GetRun(attempt.AttemptId)!.State);
        Assert.Equal("Held", factory.Services.GetRequiredService<RunLeaseService>().Peek(taskKey).Outcome);
    }

    [Fact]
    public async Task Stale_board_move_of_a_just_claimed_card_is_refused_and_keeps_the_run()
    {
        // AGT-5331: the board still shows the card in Ready; the claim moved it
        // to Progress in between. The operator gets a refusal, not a silent revoke.
        var factory = SharedClaims();
        using var http = Client(factory);
        const string id = "keyed-stale-board";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-5331C");

        var moved = await http.PostAsJsonAsync(MoveRoute(id), new
        {
            targetState = TaskStates.Backlog, runIntent = "revoke", expectedSourceState = TaskStates.Ready,
        });

        Assert.Equal(HttpStatusCode.Conflict, moved.StatusCode);
        Assert.Contains("lane-changed", await moved.Content.ReadAsStringAsync());
        Assert.Equal(TaskStates.Progress, Current(factory, id).State);
        Assert.Equal(AttemptLifecycleState.Leased,
            factory.Services.GetRequiredService<AttemptAuthorityService>().GetRun(attempt.AttemptId)!.State);
        Assert.Equal("Held", factory.Services.GetRequiredService<RunLeaseService>().Peek(taskKey).Outcome);
    }

    [Fact]
    public async Task Direct_start_under_another_name_of_a_claimed_card_is_refused()
    {
        // AGT-5331: the claim holds the run under the visible key; a one-shot
        // host asks for the same card by its folder id.
        var factory = SharedClaims();
        using var http = Client(factory);
        const string id = "keyed-second-acquire";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-5331D");
        var card = Current(factory, id);

        var acquired = await AcquireAsync(http, id, "runner-b");

        var body = (await acquired.Content.ReadFromJsonAsync<RunLeaseResponse>())!;
        Assert.False(body.Granted);
        Assert.Equal("Held", body.Outcome);
        Assert.Equal(attempt.AttemptId, body.Lease!.AttemptId);
        var leases = factory.Services.GetRequiredService<RunLeaseService>();
        Assert.Equal("Held", leases.Peek(taskKey).Outcome);
        Assert.Equal("Free", leases.Peek(card.TaskKey).Outcome);
        Assert.Equal("Free", leases.Peek(id).Outcome);
    }

    [Fact]
    public async Task Direct_start_files_the_run_under_the_authority_key_of_a_card_in_progress()
    {
        var factory = SharedClaims();
        using var http = Client(factory);
        const string id = "keyed-direct-start";
        Seed(factory, id, "AGT-5331E", TaskStates.Progress);

        var acquired = await AcquireAsync(http, id, "runner-b");

        var body = (await acquired.Content.ReadFromJsonAsync<RunLeaseResponse>())!;
        Assert.True(body.Granted, body.Message);
        Assert.Equal("AGT-5331E", body.Lease!.TaskKey);
        Assert.Equal("Held", factory.Services.GetRequiredService<RunLeaseService>().Peek("AGT-5331E").Outcome);
        Assert.Equal(TaskStates.Progress, Current(factory, id).State);
    }

    [Fact]
    public async Task Direct_start_of_a_ready_card_is_refused_and_leaves_it_in_ready()
    {
        var factory = SharedClaims();
        using var http = Client(factory);
        const string id = "keyed-ready-direct-start";
        Seed(factory, id, "AGT-5331F", TaskStates.Ready);

        var acquired = await AcquireAsync(http, "AGT-5331F", "runner-b");

        Assert.Equal(HttpStatusCode.Conflict, acquired.StatusCode);
        var body = (await acquired.Content.ReadFromJsonAsync<RunLeaseResponse>())!;
        Assert.False(body.Granted);
        Assert.Equal("NotInProgress", body.Outcome);
        Assert.Equal(TaskStates.Ready, Current(factory, id).State);
        Assert.Null(factory.Services.GetRequiredService<AttemptAuthorityService>()
            .GetTaskProjection("AGT-5331F").CurrentRunAttempt);
    }

    [Fact]
    public async Task Late_fenced_delivery_is_recorded_as_abandoned_and_keeps_its_ref()
    {
        await using var factory = BuildFactory(engineCoding: true);
        using var client = Client(factory);
        const string id = "late-delivery";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-4871");
        var response = await client.PostAsJsonAsync(MoveRoute(taskKey),
            new { targetState = TaskStates.Backlog, runIntent = "revoke" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var delivery = DeliveredCompletion(taskKey, attempt);
        var stale = await client.PostAsJsonAsync("/api/runner/completion", delivery with { LeaseId = "different-lease",
            AttemptChainId = "different-lease" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var completion = await client.PostAsJsonAsync("/api/runner/completion", delivery);
        Assert.Equal(HttpStatusCode.OK, completion.StatusCode);
        var receipt = await completion.Content.ReadFromJsonAsync<RemoteRunCompletionResponse>();
        Assert.Equal(TaskStates.Backlog, receipt!.TargetState);
        Assert.Equal("completion-abandoned", receipt.Outcome);
        Assert.Null(receipt.ReviewAttemptId);
        Assert.Null(receipt.ReviewSubjectId);

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var recorded = authority.GetRun(attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Superseded, recorded.State);
        Assert.Equal(delivery.ResultSha, recorded.ResultSha);
        Assert.Equal(delivery.ImmutableResultRef, recorded.ResultEnvelope!.ImmutableRemoteRef);
        Assert.False(recorded.CompletionPending);
        Assert.Null(authority.GetTaskProjection(taskKey).CurrentReviewAttempt);
        Assert.Empty(factory.Services.GetRequiredService<MonolithOrchestrationStore>().List("disposition", null));
        var card = Current(factory, id);
        Assert.Equal(TaskStates.Backlog, card.State);
        Assert.Null(ReviewSubjectStore.Read(card.FolderPath));

        var replay = await client.PostAsJsonAsync("/api/runner/completion", delivery);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(receipt, await replay.Content.ReadFromJsonAsync<RemoteRunCompletionResponse>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_revoke_to_backlog_abandons_a_settled_delivery_before_a_late_reply(bool retryAfterLaneMove)
    {
        await using var factory = BuildFactory(engineCoding: true);
        using var client = Client(factory);
        const string id = "settled-before-batch-revoke";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-5758");
        var delivery = DeliveredCompletion(taskKey, attempt);
        using var completion = await client.PostAsJsonAsync("/api/runner/completion", delivery);
        Assert.Equal(HttpStatusCode.OK, completion.StatusCode);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var settled = authority.GetRun(attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Completed, settled.State);
        Assert.False(settled.CompletionPending);
        Assert.Equal(TaskStates.Progress, settled.CompletionReceipt!.TargetState);
        Assert.Equal("pending", Assert.Single(factory.Services.GetRequiredService<MonolithOrchestrationStore>()
            .List("disposition", null)).Status);

        if (retryAfterLaneMove)
        {
            // Recreate the durable state after the lane write but before the executor revoked the attempt.
            var moved = await factory.Services.GetRequiredService<TaskTransitionService>()
                .MoveAsync(id, TaskStates.Backlog, WatchPath, cause: "human:owner");
            Assert.Equal(MoveJobStatus.Success, moved.Status);
            Assert.Equal(TaskStates.Backlog, Current(factory, id).State);
            Assert.Equal(AttemptLifecycleState.Completed, authority.GetTaskProjection(taskKey).CurrentRunAttempt!.State);
        }

        var result = await factory.Services.GetRequiredService<IBatchMoveItemExecutor>().ExecuteAsync(
            new BatchMoveItem { JobId = id, WatchPath = WatchPath, TargetState = TaskStates.Backlog, RunIntent = "revoke" },
            default, "human:owner");

        Assert.Equal("moved", result.Status);
        var run = authority.GetRun(attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Superseded, run.State);
        Assert.False(run.CompletionPending);
        Assert.Equal(delivery.ImmutableResultRef, run.ResultEnvelope!.ImmutableRemoteRef);
        using var replay = await client.PostAsJsonAsync("/api/runner/completion", delivery);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("completion-abandoned", (await replay.Content.ReadFromJsonAsync<RemoteRunCompletionResponse>())!.Outcome);
        Assert.Equal(TaskStates.Backlog, Current(factory, id).State);
    }

    [Fact]
    public async Task Revoke_abandons_a_delivery_already_settled_while_waiting_for_the_engine()
    {
        await using var factory = BuildFactory(engineCoding: true);
        using var client = Client(factory);
        const string id = "settled-before-revoke";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-4871");
        var delivery = DeliveredCompletion(taskKey, attempt);
        var completion = await client.PostAsJsonAsync("/api/runner/completion", delivery);
        Assert.Equal(HttpStatusCode.OK, completion.StatusCode);
        var store = factory.Services.GetRequiredService<MonolithOrchestrationStore>();
        var pending = Assert.Single(store.List("disposition", null));
        Assert.Equal("pending", pending.Status);

        var moved = await client.PostAsJsonAsync(MoveRoute(taskKey),
            new { targetState = TaskStates.Backlog, runIntent = "revoke" });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);

        Assert.Equal("cancelled", store.Get(pending.RunId)!.Status);
        Assert.Equal(TaskStates.Backlog, Current(factory, id).State);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var abandoned = authority.GetRun(attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Superseded, abandoned.State);
        Assert.Equal("completion-abandoned", abandoned.TerminalOutcome);
        Assert.Equal(delivery.ImmutableResultRef, abandoned.ResultEnvelope!.ImmutableRemoteRef);
        Assert.Null(authority.GetTaskProjection(taskKey).CurrentReviewAttempt);
    }

    [Fact]
    public async Task A_preexisting_engine_decision_from_backlog_abandons_the_settled_delivery()
    {
        await using var factory = BuildFactory(engineCoding: true);
        using var client = Client(factory);
        const string id = "previous-backlog-delivery";
        var (taskKey, attempt) = Claim(factory, id, referenceKey: "AGT-4871");
        // Recreate the lane and occurrence persisted by the old server after
        // its missed revoke. The engine executes the real queued decision.
        Assert.Equal(MoveJobStatus.Success, (await factory.Services.GetRequiredService<TaskTransitionService>()
            .MoveAsync(id, TaskStates.Backlog, WatchPath, cause: "human:operator")).Status);
        var delivery = DeliveredCompletion(taskKey, attempt);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var result = new ImmutableResultEnvelope(attempt.RepositoryId, attempt.AttemptId,
            delivery.BaseSha!, delivery.ResultSha!, delivery.ImmutableResultRef!, null, delivery.ArtifactManifestDigest!);
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch, delivery.IdempotencyKey!),
            Outcome = "done", ResultSha = delivery.ResultSha, ResultEnvelope = result,
            ExecutorId = "runner-a", LeaseId = attempt.Lease!.LeaseId,
            RequiresCompletionReceipt = true,
        }).Status);

        var store = factory.Services.GetRequiredService<MonolithOrchestrationStore>();
        var occurrence = store.Create("disposition", id, OrchestrationStage.ReviewDecision,
            JsonSerializer.Serialize(new { agentOutcome = "done", runAttemptId = attempt.AttemptId,
                targetState = TaskStates.AutoReview }), "old-coding-completion", TaskStates.Backlog,
            attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch, profile: "CodingCompletion");
        var claim = store.Claim(new("engine-a", "instance-a", [OrchestrationStage.ReviewDecision]));
        Assert.Equal(occurrence.RunId, claim.Run!.RunId);
        var decision = await new EngineAssembly::AgentStudio.OrchestratorEngine.ReviewDecisionOrchestratorLoop()
            .ExecuteAsync(claim.Run, default);
        var settled = await store.CompleteAsync(occurrence.RunId,
            new("engine-a", "instance-a", claim.Lease!.LeaseId, claim.Lease.Fence,
                OrchestrationStage.ReviewDecision, decision.Action, decision.OutputJson, "old-engine-decision"), default);

        Assert.Equal("cancelled", settled.Status);
        Assert.Contains("coding-completion-abandoned", store.GetOccurrence(occurrence.RunId)!.CancellationReason);
        Assert.Equal(TaskStates.Backlog, Current(factory, id).State);
        var run = authority.GetRun(attempt.AttemptId)!;
        Assert.Equal(AttemptLifecycleState.Superseded, run.State);
        Assert.Equal("completion-abandoned", run.TerminalOutcome);
        Assert.Equal(delivery.ImmutableResultRef, run.ResultEnvelope!.ImmutableRemoteRef);
        Assert.Null(authority.GetTaskProjection(taskKey).CurrentReviewAttempt);
    }

    [Fact]
    public async Task Operator_move_revokes_fenced_completion_at_http_boundary()
    {
        var factory = SharedClaims();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "AGT-REVOKE");

        var response = await client.PostAsJsonAsync(MoveRoute("AGT-REVOKE"),
            new { targetState = TaskStates.Backlog, runIntent = "revoke", reason = "Sharpen brief" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(TaskStates.Backlog, Current(factory, "AGT-REVOKE").State);

        var completion = await client.PostAsJsonAsync("/api/runner/completion", Completion(taskKey, attempt));
        Assert.Equal(HttpStatusCode.Conflict, completion.StatusCode);
        Assert.Equal(TaskStates.Backlog, Current(factory, "AGT-REVOKE").State);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("AGT-5439M")]
    public async Task Move_to_ready_during_pending_completion_is_allowed_with_a_visible_warning(string? referenceKey)
    {
        // AGT-4774: the operator moved AGT-4745 between Ready and Backlog while
        // its earlier attempt still owned a pending completion.
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "AGT-PENDING-MOVE", referenceKey);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch,
                "complete-" + attempt.AttemptId),
            Outcome = "blocked",
            ExecutorId = "runner-a",
            LeaseId = attempt.Lease!.LeaseId,
            RequiresCompletionReceipt = true,
        }).Status);
        var timeline = factory.Services.GetRequiredService<TimelineLog>();

        var backlog = await client.PostAsJsonAsync(MoveRoute("AGT-PENDING-MOVE"), new { targetState = TaskStates.Backlog });
        Assert.Equal(HttpStatusCode.OK, backlog.StatusCode);
        Assert.DoesNotContain(timeline.ReadAll(Current(factory, "AGT-PENDING-MOVE").FolderPath),
            item => item.Kind == TimelineEventKinds.ReadyWithPendingCompletion);

        var ready = await client.PostAsJsonAsync(MoveRoute("AGT-PENDING-MOVE"), new { targetState = TaskStates.Ready });
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var card = Current(factory, "AGT-PENDING-MOVE");
        Assert.Equal(TaskStates.Ready, card.State);
        var warning = Assert.Single(timeline.ReadAll(card.FolderPath),
            item => item.Kind == TimelineEventKinds.ReadyWithPendingCompletion);
        Assert.Equal(attempt.AttemptId, warning.RunId);
        Assert.Contains($"run {attempt.AttemptId} owns a pending completion since", warning.Summary);
        Assert.True(authority.GetTaskProjection(taskKey).CurrentRunAttempt!.CompletionPending);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("AGT-5439")]
    public async Task Batch_move_requires_intent_and_revokes_when_explicit(string? referenceKey)
    {
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "AGT-BATCH-REVOKE", referenceKey);
        var executor = factory.Services.GetRequiredService<IBatchMoveItemExecutor>();
        var item = new BatchMoveItem
        {
            JobId = "AGT-BATCH-REVOKE", WatchPath = WatchPath, TargetState = TaskStates.Backlog,
        };

        var missing = await executor.ExecuteAsync(item, default, "human:owner");
        Assert.Equal("rejected", missing.Status);
        Assert.Equal("run-intent-required", missing.Message);
        Assert.Equal(TaskStates.Progress, Current(factory, item.JobId).State);

        var moved = await executor.ExecuteAsync(item with { RunIntent = "revoke" }, default, "human:owner");
        Assert.Equal("moved", moved.Status);
        var completion = await client.PostAsJsonAsync("/api/runner/completion", Completion(taskKey, attempt));
        Assert.Equal(HttpStatusCode.Conflict, completion.StatusCode);
        Assert.Equal(TaskStates.Backlog, Current(factory, item.JobId).State);
    }

    [Fact]
    public async Task Steer_then_operator_move_revokes_the_still_live_attempt()
    {
        var factory = SharedClaims();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "AGT-STEER-REVOKE");
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        Assert.NotNull(mutations.SavePendingIntent("AGT-STEER-REVOKE", "continue", "Use the correction",
            "operator-continue", null, WatchPath));

        var steer = await client.PostAsJsonAsync(MoveRoute("AGT-STEER-REVOKE"),
            new { targetState = TaskStates.Ready, runIntent = "steer" });
        Assert.Equal(HttpStatusCode.OK, steer.StatusCode);
        Assert.Equal(TaskStates.Ready, Current(factory, "AGT-STEER-REVOKE").State);

        var revoke = await client.PostAsJsonAsync(MoveRoute("AGT-STEER-REVOKE"),
            new { targetState = TaskStates.Backlog, runIntent = "revoke" });
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        var completion = await client.PostAsJsonAsync("/api/runner/completion", Completion(taskKey, attempt));
        Assert.Equal(HttpStatusCode.Conflict, completion.StatusCode);
        Assert.Equal(TaskStates.Backlog, Current(factory, "AGT-STEER-REVOKE").State);
    }

    [Fact]
    public async Task Explicit_steer_keeps_completion_authorized_at_http_boundary()
    {
        var factory = SharedClaims();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "AGT-STEER-DELIVER");
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        Assert.NotNull(mutations.SavePendingIntent("AGT-STEER-DELIVER", "continue", "Next round",
            "operator-continue", null, WatchPath));

        var steer = await client.PostAsJsonAsync(MoveRoute("AGT-STEER-DELIVER"),
            new { targetState = TaskStates.Ready, runIntent = "steer" });
        Assert.Equal(HttpStatusCode.OK, steer.StatusCode);

        var completion = await client.PostAsJsonAsync("/api/runner/completion", Completion(taskKey, attempt));
        Assert.Equal(HttpStatusCode.OK, completion.StatusCode);
        // The queued continuation keeps the card Ready after this attempt
        // settles; the completion itself remains authorized.
        Assert.Equal(TaskStates.Ready, Current(factory, "AGT-STEER-DELIVER").State);
        Assert.Equal(AttemptLifecycleState.Failed,
            factory.Services.GetRequiredService<AttemptAuthorityService>().GetRun(attempt.AttemptId)!.State);
    }

    [Fact]
    public async Task Batch_move_to_ready_names_the_pending_completion_of_a_keyed_card()
    {
        var factory = SharedClaims();
        using var client = Client(factory);
        const string id = "keyed-batch-pending";
        var (_, attempt) = Claim(factory, id, referenceKey: "AGT-5439P");
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.Equal(AttemptWriteStatus.Accepted, authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch,
                "complete-" + attempt.AttemptId),
            Outcome = "blocked",
            ExecutorId = "runner-a",
            LeaseId = attempt.Lease!.LeaseId,
            RequiresCompletionReceipt = true,
        }).Status);

        var moved = await factory.Services.GetRequiredService<IBatchMoveItemExecutor>().ExecuteAsync(
            new BatchMoveItem { JobId = id, WatchPath = WatchPath, TargetState = TaskStates.Ready },
            default, "human:owner");

        Assert.Equal("moved", moved.Status);
        var warning = Assert.Single(factory.Services.GetRequiredService<TimelineLog>()
            .ReadAll(Current(factory, id).FolderPath), item => item.Kind == TimelineEventKinds.ReadyWithPendingCompletion);
        Assert.Equal(attempt.AttemptId, warning.RunId);
    }

    [Theory]
    [InlineData("accept", TaskStates.AutoReview, false)]
    [InlineData("starting-point", TaskStates.Ready, false)]
    [InlineData("discard", TaskStates.Ready, false)]
    [InlineData("discard", TaskStates.Escalated, true)]
    public async Task Edited_prompt_offers_current_completed_delivery_for_decision(
        string choice, string targetLane, bool replaceCurrentAttempt)
    {
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (taskKey, attempt) = Claim(factory, "AGT-OLDER-BRIEF", referenceKey: "AGT-4429");
        Assert.NotEqual(taskKey, Current(factory, "AGT-OLDER-BRIEF").TaskKey);
        var original = attempt.BriefVersion;
        var promptEdit = await client.PutAsJsonAsync(
            $"/api/tasks/AGT-OLDER-BRIEF/files/prompt.md?watchPath={Uri.EscapeDataString(WatchPath)}",
            new { content = "Sharpened brief" });
        Assert.True(promptEdit.StatusCode == HttpStatusCode.OK,
            await promptEdit.Content.ReadAsStringAsync());
        Assert.NotEqual(original, BriefVersionStore.ReadOrCreate(Current(factory, "AGT-OLDER-BRIEF").FolderPath));
        var difference = await client.GetFromJsonAsync<BriefVersionStore.BriefDifference>(
            $"/api/tasks/AGT-OLDER-BRIEF/brief-difference?watchPath={Uri.EscapeDataString(WatchPath)}");
        Assert.NotNull(difference);
        Assert.Equal("Original brief", difference.Before);
        Assert.Equal("Sharpened brief", difference.After);
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>()
            .ReadAll(Current(factory, "AGT-OLDER-BRIEF").FolderPath),
            row => row.Kind == TimelineEventKinds.BriefChanged
                && row.Details?.GetValueOrDefault("fromVersion") == original);

        var completion = await client.PostAsJsonAsync("/api/runner/completion", DeliveredCompletion(taskKey, attempt));
        Assert.True(completion.StatusCode == HttpStatusCode.OK,
            await completion.Content.ReadAsStringAsync());
        var parked = Current(factory, "AGT-OLDER-BRIEF");
        Assert.Equal(TaskStates.Escalated, parked.State);
        var offer = Assert.IsType<OlderBriefDeliveryOffer>(OlderBriefDeliveryStore.Read(parked.FolderPath));
        Assert.Equal("pending", offer.Status);
        var projection = await client.GetFromJsonAsync<JsonElement>($"/api/attempts/tasks/{taskKey}");
        var currentRun = projection.GetProperty("currentRunAttempt");
        Assert.Equal(offer.AttemptId, currentRun.GetProperty("attemptId").GetString());
        Assert.Equal("completed", currentRun.GetProperty("state").GetString());
        Assert.NotNull(offer.ResultRef);
        Assert.NotNull(offer.ResultSha);

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var replacement = replaceCurrentAttempt
            ? authority.AcquireRun(taskKey, "repo", null, "runner-b", "host-b", 120, "replacement")
            : null;
        var decision = await client.PostAsJsonAsync(
            $"/api/tasks/{taskKey}/older-brief-delivery/decision?watchPath={Uri.EscapeDataString(WatchPath)}",
            new { decision = choice });
        if (replaceCurrentAttempt)
        {
            Assert.Equal(HttpStatusCode.Conflict, decision.StatusCode);
            var body = await decision.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(offer.AttemptId, body.GetProperty("offeredAttemptId").GetString());
            Assert.Equal("completed", body.GetProperty("offeredAttemptState").GetString());
            Assert.Equal(replacement!.RunAttempt!.AttemptId, body.GetProperty("currentAttemptId").GetString());
            Assert.Equal("leased", body.GetProperty("currentAttemptState").GetString());
            Assert.Equal(targetLane, Current(factory, "AGT-OLDER-BRIEF").State);
            Assert.Equal("pending", OlderBriefDeliveryStore.Read(parked.FolderPath)?.Status);
            return;
        }
        Assert.True(decision.StatusCode == HttpStatusCode.OK, await decision.Content.ReadAsStringAsync());
        var decided = Current(factory, "AGT-OLDER-BRIEF");
        Assert.Equal(targetLane, decided.State);
        var recorded = OlderBriefDeliveryStore.Read(decided.FolderPath)!;
        Assert.Equal(choice, recorded.Status);
        Assert.NotNull(recorded.DecisionId);
        var records = factory.Services.GetRequiredService<StudioDecisionStore>();
        var record = Assert.Single(records.List("card", taskKey));
        Assert.Equal(recorded.DecisionId, record.Id);
        Assert.Equal(choice, record.Choice);
        Assert.Equal(StudioDecisionStatuses.Decided, record.Status);
        var continuation = AgentStudio.Runner.ContinuationBaseStore.Read(decided.FolderPath);
        if (choice == "starting-point")
        {
            Assert.Equal(offer.ResultRef, continuation?.Ref);
            Assert.Equal(offer.ResultSha, continuation?.CommitSha);
        }
        else
        {
            Assert.Null(continuation);
        }
        if (choice == "accept")
            Assert.Equal(attempt.AttemptId, AgentStudio.Review.ReviewSubjectStore.Read(decided.FolderPath)?.RunAttemptId);

        var replay = await client.PostAsJsonAsync("/api/runner/completion", DeliveredCompletion(taskKey, attempt));
        Assert.True(replay.StatusCode == HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
        Assert.Equal(targetLane, Current(factory, "AGT-OLDER-BRIEF").State);
        Assert.Equal(choice, OlderBriefDeliveryStore.Read(decided.FolderPath)?.Status);
    }

    [Fact]
    public async Task Liveness_sweep_keeps_a_claimed_keyless_card_in_progress_for_the_prompt_save()
    {
        // AGT-3075: the uptime liveness sweep looked the lease up under the
        // task.json id while the claim holds it under the scanner key, demoted
        // the live claim to 2-ready, and the concurrent prompt save hit the
        // moved folder as a "locked" 503.
        await using var factory = BuildFactory();
        using var client = Client(factory);
        var (taskKey, _) = Claim(factory, "AGT-SWEPT-CLAIM");
        Assert.NotEqual("AGT-SWEPT-CLAIM", taskKey);

        var outcomes = await factory.Services.GetRequiredService<AgentStudio.Runner.RunLivenessMonitor>().SweepAsync();

        Assert.Empty(outcomes);
        Assert.Equal(TaskStates.Progress, Current(factory, "AGT-SWEPT-CLAIM").State);
        var promptEdit = await client.PutAsJsonAsync(
            $"/api/tasks/AGT-SWEPT-CLAIM/files/prompt.md?watchPath={Uri.EscapeDataString(WatchPath)}",
            new { content = "Sharpened brief" });
        Assert.True(promptEdit.StatusCode == HttpStatusCode.OK,
            await promptEdit.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Saving_an_unrelated_file_does_not_change_the_claimed_brief_version()
    {
        var factory = SharedClaims();
        using var client = Client(factory);
        var (_, attempt) = Claim(factory, "AGT-UNCHANGED-BRIEF");
        var save = await client.PutAsJsonAsync(
            $"/api/tasks/AGT-UNCHANGED-BRIEF/files/status.md?watchPath={Uri.EscapeDataString(WatchPath)}",
            new { content = "Progress note" });

        Assert.NotEqual(HttpStatusCode.OK, save.StatusCode);
        Assert.Equal(attempt.BriefVersion,
            BriefVersionStore.ReadOrCreate(Current(factory, "AGT-UNCHANGED-BRIEF").FolderPath));
    }

    [Fact]
    public async Task Integration_blocker_completion_returns_ready_with_a_machine_dependency()
    {
        var factory = SharedClaims();
        using var client = Client(factory);
        var parentFolder = Path.Combine(WatchPath, TaskStates.AutoReview, "parent");
        Directory.CreateDirectory(parentFolder);
        File.WriteAllText(Path.Combine(parentFolder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "parent", key = "AGT-3973", title = "Pending parent implementation",
            state = TaskStates.AutoReview, agent = "codex",
        }));
        var (taskKey, attempt) = Claim(factory, "AGT-INTEGRATION-WAIT");
        var parent = Current(factory, "parent");
        var response = await client.PostAsJsonAsync("/api/runner/completion", DeliveredCompletion(taskKey, attempt) with
        {
            Outcome = "blocked",
            Reason = $"{parent.Key}-implementation-not-integrated",
        });
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("blocked", body.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(TaskStates.Ready, body.RootElement.GetProperty("targetState").GetString());
        var waiting = Current(factory, "AGT-INTEGRATION-WAIT");
        Assert.Equal(TaskStates.Ready, waiting.State);
        Assert.Equal(parent.Key, Assert.Single(waiting.References.DependsOn).Key);
        var index = factory.Services.GetRequiredService<TaskScannerService>().GetReferenceIndex();
        Assert.True(index.EvaluateWaitsOn(waiting).Blocked);
        Assert.False(index.EvaluateWaitsOn(waiting, new Dictionary<string, TaskIntegrationStatus>
        {
            [parent.TaskKey] = new() { Status = IntegrationStatuses.Integrated },
        }).Blocked);
    }

    private (string TaskKey, RunAttemptDto Attempt) Claim(WebApplicationFactory<Program> factory, string id, string? referenceKey = null)
    {
        var folder = Seed(factory, id, referenceKey, TaskStates.Progress);
        var card = Current(factory, id);
        var taskKey = TaskIdentity.AuthorityKey(card);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claim = authority.AcquireRun(taskKey, "repo", null, "runner-a", "host-a", 120,
            "claim-" + id, briefVersion: BriefVersionStore.ReadOrCreate(folder));
        Assert.Equal(AttemptWriteStatus.Accepted, claim.Status);
        return (taskKey, claim.RunAttempt!);
    }

    private string Seed(WebApplicationFactory<Program> factory, string id, string? referenceKey, string state)
    {
        var folder = Path.Combine(WatchPath, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key = referenceKey, title = "Disposition fixture", state, order = 1, agent = "codex",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Original brief");
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        return folder;
    }

    private static Task<HttpResponseMessage> AcquireAsync(HttpClient http, string taskKey, string runnerId)
        => http.PostAsJsonAsync("/api/runner/lease/acquire", new RunLeaseAcquireRequest(
            taskKey, runnerId, "Runner " + runnerId, "host-" + runnerId, 1, "codex",
            IdempotencyKey: $"acquire:{runnerId}:{taskKey}"));

    private static RemoteRunCompletionRequest Completion(string taskKey, RunAttemptDto attempt) => new(
        taskKey, attempt.Lease!.LeaseId, attempt.LastFence, "runner-a", "blocked",
        AttemptId: attempt.AttemptId, AuthorityEpoch: attempt.AuthorityEpoch,
        IdempotencyKey: "complete-" + attempt.AttemptId);

    private static RemoteRunCompletionRequest DeliveredCompletion(string taskKey, RunAttemptDto attempt)
    {
        var resultSha = new string('a', 40);
        return Completion(taskKey, attempt) with
        {
            Outcome = "done",
            ResultSha = resultSha,
            BaseSha = new string('b', 40),
            ArtifactManifestDigest = new string('c', 64),
            ImmutableResultRef = AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult(
                attempt.AttemptId, attempt.LastFence, resultSha),
            AttemptChainId = attempt.Lease!.LeaseId,
        };
    }

    private TaskInfo Current(WebApplicationFactory<Program> factory, string id)
    {
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        return factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobs().Single(task => task.Id == id);
    }

    private string MoveRoute(string id)
        => $"/api/tasks/{id}/move?watchPath={Uri.EscapeDataString(WatchPath)}";

    private WebApplicationFactory<Program> SharedClaims()
    {
        _sharedWatchPath = claims.Watch;
        return claims.Factory;
    }

    private WebApplicationFactory<Program> BuildFactory(bool engineCoding = false)
        => new TestHostFactory().WithWebHostBuilder(builder => Configure(builder, _root, WatchPath, engineCoding));

    private static void Configure(IWebHostBuilder builder, string root, string watch, bool engineCoding)
    {
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(watch, state));
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = root,
                ["WatchPaths:0:Name"] = "disposition",
                ["WatchPaths:0:Path"] = watch,
                ["WatchPaths:0:RootPath"] = watch,
                ["Orchestration:Transitions:CodingCompletion"] = engineCoding ? "Engine" : "Monolith",
            }));
        // This fixture drives the liveness sweep explicitly. No periodic
        // worker may move its claimed card between that sweep and the read.
        builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}
