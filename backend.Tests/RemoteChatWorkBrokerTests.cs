using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.Shared;

using Xunit;

namespace AgentStudio.Tests;

public sealed class RemoteChatWorkBrokerTests
{
    private static readonly RemoteChatWorkRoute Route = new(
        "runner-01",
        "PROJ-002",
        "Agent Studio",
        "ssh://git.example.invalid/agent-studio.git",
        "develop");

    [Fact]
    public async Task Progress_is_fenced_deduplicated_and_cannot_finish_the_turn()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        var stream = new OrchestratorChatTurnStream("project:sample", "turn-1", Route.ProjectName);
        var pending = broker.EnqueueTurnAsync(Route, "hello", "claude-opus-5", null, CancellationToken.None, stream: stream);
        var work = broker.TryClaim(new(Route.RunnerId, Route.RunnerId, "host")).Work!;
        var at = DateTime.UnixEpoch;
        var progress = new RemoteChatWorkProgressRequest(work.WorkId, work.ClaimToken, Route.RunnerId, 1,
            [new("text.delta", at, "Answer", Text: "Hello")]);
        Assert.False(broker.Progress(progress with { RunnerId = "wrong-runner" }));
        Assert.False(broker.Progress(progress with { ClaimToken = "wrong-token" }));
        Assert.False(broker.Progress(progress with { Events = [new("turn.finished", at, "Finished")] }));
        Assert.True(broker.Progress(progress));
        Assert.True(broker.Progress(progress));
        Assert.Single(stream.Page(0).Events);
        Assert.Equal("Hello", stream.PartialText);
        Assert.False(pending.IsCompleted);

        Assert.True(broker.Complete(new(work.WorkId, work.ClaimToken, Route.RunnerId, true,
            "Hello world", "claude-opus-5", null, null, null)));
        Assert.False(broker.Progress(progress with { Batch = 2 }));
        Assert.Equal("Hello world", (await pending).ReplyText);
    }

    [Fact]
    public async Task Session_turn_steers_and_reports_deliveries_through_the_renew()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        var stream = new OrchestratorChatTurnStream("project:sample", "turn-1", Route.ProjectName);
        var reports = new List<ChatFollowUpReport>();
        stream.FollowUpReported = reports.Add;
        var session = new RemoteChatSessionTurn("project:sample", "hash", "refresh", "hello");
        var pending = broker.EnqueueTurnAsync(Route, "hello", "claude-opus-5", null, CancellationToken.None,
            stream: stream, session: session);
        var work = broker.TryClaim(new(Route.RunnerId, Route.RunnerId, "host")).Work!;
        Assert.Equal(session, work.Session);
        var renew = new RemoteChatWorkRenewRequest(work.WorkId, work.ClaimToken, Route.RunnerId);

        // Before the Runner reports its session, the turn takes no steered message.
        Assert.Null(stream.Control);
        Assert.Equal(new RemoteChatWorkRenewResponse(true), broker.Renew(renew));
        Assert.Null(stream.Control);
        broker.Renew(renew with { Session = new RemoteChatSessionState(Steer: true) });
        var control = Assert.IsAssignableFrom<IChatTurnControl>(stream.Control);
        Assert.True(control.CanSteer);
        Assert.Contains(stream.Page(0).Events, item => item.Type == "turn.session" && item.Status == "steer");

        var handed = await control.SteerAsync("follow-1", "Also this", CancellationToken.None);
        Assert.Equal(ChatFollowUpDeliveryStates.InTurn, handed!.State);
        var signal = broker.Renew(renew with { Session = new RemoteChatSessionState(true) })!;
        Assert.Equal(new RemoteChatFollowUpSignal("follow-1", "Also this"), Assert.Single(signal.FollowUps!));
        Assert.Null(broker.Renew(renew with { Session = new RemoteChatSessionState(true) })!.FollowUps);

        broker.Renew(renew with
        {
            Session = new RemoteChatSessionState(true, [new("follow-1", ChatFollowUpDeliveryStates.Delivered)]),
        });
        Assert.Equal("follow-1", Assert.Single(reports).Id);
        Assert.Null(broker.Renew(renew with { ClaimToken = "stale" }));

        // A message the Runner never took goes back to the queue when the turn completes.
        Assert.NotNull(await control.SteerAsync("follow-2", "Too late", CancellationToken.None));
        Assert.True(broker.Complete(new(work.WorkId, work.ClaimToken, Route.RunnerId, true, "Answer", "claude-opus-5",
            null, null, null)));
        Assert.Equal(new ChatFollowUpReport("follow-2", ChatFollowUpDeliveryStates.Queued,
            "The turn ended before the Runner took the message."), reports[^1]);
        Assert.Null(await control.SteerAsync("follow-3", "After the end", CancellationToken.None));
        Assert.Equal("Answer", (await pending).ReplyText);
    }

    [Fact]
    public async Task A_runner_that_disappears_after_pickup_releases_the_waiting_chat_when_its_claim_expires()
    {
        var clock = new FakeTimeProvider();
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance,
            clock: clock);
        using var stop = new CancellationTokenSource();
        var pending = broker.EnqueueTurnAsync(Route, "hello", "claude-opus-5", null, stop.Token);
        var work = broker.TryClaim(new(Route.RunnerId, Route.RunnerId, "host")).Work!;

        clock.Advance(work.ClaimExpiresAt - clock.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(1));
        try
        {
            await Assert.ThrowsAsync<RemoteChatHostUnreachableException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Null(broker.GetStatus(Route.ProjectName, null));
            Assert.False(broker.Complete(new(work.WorkId, work.ClaimToken, Route.RunnerId, true,
                "late answer", work.Model, null, null, null)));
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    [Fact]
    public async Task A_restarted_runner_claims_the_next_message_instead_of_replaying_a_stopped_turn()
    {
        var clock = new FakeTimeProvider();
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance,
            clock: clock);
        using var stop = new CancellationTokenSource();
        var first = broker.EnqueueTurnAsync(Route, "first", "claude-opus-5", null, stop.Token);
        var runner = new RemoteChatWorkClaimRequest(Route.RunnerId, Route.RunnerId, "host");
        var work = broker.TryClaim(runner).Work!;
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        clock.Advance(work.ClaimExpiresAt - clock.GetUtcNow().UtcDateTime);
        var second = broker.EnqueueTurnAsync(Route, "second", "claude-opus-5", null, CancellationToken.None);
        var next = broker.TryClaim(runner).Work!;
        Assert.Equal("second", next.Prompt);
        Assert.False(broker.Complete(new(work.WorkId, work.ClaimToken, Route.RunnerId, true,
            "late answer", work.Model, null, null, null)));
        Assert.True(broker.Complete(new(next.WorkId, next.ClaimToken, Route.RunnerId, true,
            "second answer", next.Model, null, null, null)));
        Assert.Equal("second answer", (await second).ReplyText);
    }

    [Fact]
    public async Task Stop_of_a_claimed_turn_reaches_the_runner_on_its_next_renew()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        using var stop = new CancellationTokenSource();
        var pending = broker.EnqueueTurnAsync(Route, "hello", "claude-opus-5", null, stop.Token);
        var work = broker.TryClaim(new(Route.RunnerId, Route.RunnerId, "host")).Work!;
        var renew = new RemoteChatWorkRenewRequest(work.WorkId, work.ClaimToken, Route.RunnerId);
        Assert.False(broker.Renew(renew)!.Stop);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(broker.Renew(renew)!.Stop);
        Assert.True(broker.Complete(new(work.WorkId, work.ClaimToken, Route.RunnerId, false, "", "claude-opus-5",
            null, "stopped", null)));
    }

    [Fact]
    public async Task Assigned_runner_claims_turn_and_completion_preserves_exact_host_checkout()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        Assert.False(broker.IsRunnerReachable(Route.RunnerId));
        var pending = broker.EnqueueTurnAsync(
            Route,
            "Inspect the repository.",
            ModelIds.ClaudeOpus5,
            "high",
            CancellationToken.None,
            cliType: CliTypes.Claude,
            configuredCliType: CliTypes.Codex,
            configuredModel: ModelIds.Gpt56Sol,
            quotaFallbackReason: "codex weekly cap reached");

        var wrongRunner = broker.TryClaim(new RemoteChatWorkClaimRequest(
            "runner-02", "runner-02", "other-host"));
        Assert.Equal(RemoteChatWorkClaimStatuses.Empty, wrongRunner.Status);

        var claim = broker.TryClaim(new RemoteChatWorkClaimRequest(
            "runner-01", "agent-runner-01", "agent-runner-01"));
        Assert.True(broker.IsRunnerReachable(Route.RunnerId));
        Assert.Equal(RemoteChatWorkClaimStatuses.Claimed, claim.Status);
        Assert.NotNull(claim.Work);
        Assert.Equal(Route.RepositoryUrl, claim.Work!.RepositoryUrl);
        Assert.Equal(Route.DefaultBranch, claim.Work.DefaultBranch);
        Assert.Equal("Inspect the repository.", claim.Work.Prompt);
        Assert.Equal(CliTypes.Claude, claim.Work.CliType);
        Assert.Equal(ModelIds.ClaudeOpus5, claim.Work.Model);
        var running = broker.GetStatus(Route.ProjectName, contextKey: null);
        Assert.Equal("running", running?.State);
        Assert.Equal("agent-runner-01", running?.HostName);
        Assert.NotNull(running?.StartedAt);
        Assert.Equal(CliTypes.Codex, claim.Work.ConfiguredCliType);
        Assert.Equal(ModelIds.Gpt56Sol, claim.Work.ConfiguredModel);

        var context = new ChatExecutionContext(
            "remote",
            "agent-runner-01",
            "/srv/agent-runner/work/PROJ-002/project-chat",
            "develop",
            "0123456789abcdef0123456789abcdef01234567",
            "ready",
            DateTime.UtcNow);
        var accepted = broker.Complete(new RemoteChatWorkCompletionRequest(
            claim.Work.WorkId,
            claim.Work.ClaimToken,
            "runner-01",
            true,
            $"tool-output cwd={context.RepoPath}",
            ModelIds.ClaudeOpus5,
            null,
            null,
            context));

        Assert.True(accepted);
        var result = await pending;
        Assert.True(result.Success);
        Assert.NotNull(result.QueuedAt);
        Assert.NotNull(result.StartedAt);
        Assert.NotNull(result.FinishedAt);
        Assert.True(result.QueuedAt <= result.StartedAt);
        Assert.True(result.StartedAt <= result.FinishedAt);
        Assert.Contains(context.RepoPath!, result.ReplyText);
        Assert.Equal(CliTypes.Claude, result.CliType);
        Assert.Equal(ModelIds.Gpt56Sol, result.ConfiguredModel);
        Assert.Equal("codex weekly cap reached", result.QuotaFallbackReason);
        Assert.Equal(context, broker.GetContext(Route));
        Assert.Null(broker.GetStatus(Route.ProjectName, contextKey: null));

        var reassigned = Route with { RunnerId = "runner-02" };
        Assert.Null(broker.GetContext(reassigned));
    }

    [Fact]
    public async Task Concurrent_contexts_in_one_project_keep_their_own_execution_metadata()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        var taskRoute = Route with { ContextKey = "task:Agent Studio/AGT-2901" };
        var dossierRoute = Route with { ContextKey = "workbench:Agent Studio/dossier-1" };
        var taskPending = broker.EnqueueTurnAsync(
            taskRoute, "Task question", "gpt-5.5", null, CancellationToken.None);
        var dossierPending = broker.EnqueueTurnAsync(
            dossierRoute, "Dossier question", "gpt-5.5", null, CancellationToken.None);
        var runner = new RemoteChatWorkClaimRequest("runner-01", "runner-01", "agent-runner-01");
        var taskWork = broker.TryClaim(runner).Work!;
        var dossierWork = broker.TryClaim(runner).Work!;
        var taskContext = new ChatExecutionContext(
            "remote", "agent-runner-01", "/srv/task-chat", "develop", "task-sha", "ready", DateTime.UtcNow);
        var dossierContext = taskContext with { RepoPath = "/srv/dossier-chat", HeadSha = "dossier-sha" };

        Assert.True(broker.Complete(new RemoteChatWorkCompletionRequest(
            dossierWork.WorkId, dossierWork.ClaimToken, "runner-01", true,
            "dossier reply", "gpt-5.5", null, null, dossierContext)));
        Assert.True(broker.Complete(new RemoteChatWorkCompletionRequest(
            taskWork.WorkId, taskWork.ClaimToken, "runner-01", true,
            "task reply", "gpt-5.5", null, null, taskContext)));
        await Task.WhenAll(taskPending, dossierPending);

        Assert.Equal(taskContext, broker.GetContext(taskRoute));
        Assert.Equal(dossierContext, broker.GetContext(dossierRoute));
        Assert.Null(broker.GetContext(Route));

        var fallbackContext = taskContext with { RepoPath = "/local/task-chat" };
        broker.RecordLocalFallback(taskRoute, fallbackContext);
        Assert.Equal(fallbackContext, broker.GetContext(taskRoute));
        Assert.Equal(dossierContext, broker.GetContext(dossierRoute));
        Assert.Null(broker.GetContext(taskRoute with { RunnerId = "runner-02" }));
    }

    [Fact]
    public async Task Capability_preparation_can_defer_fallback_work_without_consuming_it()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        using var cancelled = new CancellationTokenSource();
        var pending = broker.EnqueueTurnAsync(
            Route,
            "Use the fallback family.",
            ModelIds.ClaudeOpus5,
            "high",
            cancelled.Token,
            cliType: CliTypes.Claude);

        var deferred = broker.TryClaim(
            new RemoteChatWorkClaimRequest("runner-01", "runner-01", "host"),
            candidate => new RemoteChatWorkClaimPreparation(
                candidate.CliType == CliTypes.Codex,
                "claude capability unavailable"));

        Assert.Equal(RemoteChatWorkClaimStatuses.Empty, deferred.Status);
        Assert.Equal("claude capability unavailable", deferred.Message);
        var waiting = broker.GetStatus(Route.ProjectName, contextKey: null);
        Assert.Equal("queued", waiting?.State);
        Assert.Equal("claude capability unavailable", waiting?.Reason);
        var claimedLater = broker.TryClaim(new RemoteChatWorkClaimRequest(
            "runner-01", "runner-01", "host"));
        Assert.Equal(RemoteChatWorkClaimStatuses.Claimed, claimedLater.Status);
        Assert.True(broker.Complete(new RemoteChatWorkCompletionRequest(
            claimedLater.Work!.WorkId,
            claimedLater.Work.ClaimToken,
            "runner-01",
            true,
            "done",
            ModelIds.ClaudeOpus5,
            null,
            null,
            null)));
        Assert.True((await pending).Success);
    }

    [Fact]
    public async Task Cancelled_unclaimed_turn_is_removed_before_a_host_can_pick_it_up()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        using var cancelled = new CancellationTokenSource();
        var pending = broker.EnqueueTurnAsync(
            Route,
            "This request will be cancelled.",
            "gpt-5.5",
            null,
            cancelled.Token);

        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        var claim = broker.TryClaim(new RemoteChatWorkClaimRequest(
            "runner-01", "agent-runner-01", "agent-runner-01"));
        Assert.Equal(RemoteChatWorkClaimStatuses.Empty, claim.Status);
    }

    [Fact]
    public void Inspection_work_is_deduplicated_per_project_checkout()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);

        broker.RequestInspection(Route);
        broker.RequestInspection(Route);

        var first = broker.TryClaim(new RemoteChatWorkClaimRequest(
            "runner-01", "agent-runner-01", "agent-runner-01"));
        var second = broker.TryClaim(new RemoteChatWorkClaimRequest(
            "runner-01", "agent-runner-01", "agent-runner-01"));

        Assert.Equal(RemoteChatWorkClaimStatuses.Claimed, first.Status);
        Assert.Equal(RemoteChatWorkKinds.Inspect, first.Work?.Kind);
        Assert.Equal(RemoteChatWorkClaimStatuses.Empty, second.Status);
    }

    [Fact]
    public async Task Unreachable_host_releases_queued_turn_for_workstation_fallback()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(),
            NullLogger<RemoteChatWorkBroker>.Instance,
            TimeSpan.FromMilliseconds(25));
        await Assert.ThrowsAsync<RemoteChatHostUnreachableException>(() =>
            broker.EnqueueTurnAsync(Route, "question", "gpt-5.5", null, CancellationToken.None));
        Assert.Null(broker.GetStatus(Route.ProjectName, contextKey: null));
    }

    [Fact]
    public async Task Usage_separates_light_and_heavy_chat_from_coding_capacity()
    {
        var broker = new RemoteChatWorkBroker(TokenTestServices.Pricing(), NullLogger<RemoteChatWorkBroker>.Instance);
        var pending = broker.EnqueueTurnAsync(
            Route, "question", "gpt-5.5", null, CancellationToken.None);
        var work = broker.TryClaim(new RemoteChatWorkClaimRequest(
            "runner-01", "runner-01", "agent-runner-01")).Work!;
        var light = Assert.Single(broker.GetUsage());
        Assert.Equal(1, light.ActiveTurns);
        Assert.Equal(0, light.HeavyTurns);

        Assert.True(broker.Renew(new RemoteChatWorkRenewRequest(
            work.WorkId, work.ClaimToken, "runner-01", Heavy: true, CpuPercent: 54))?.Renewed);
        var heavy = Assert.Single(broker.GetUsage());
        Assert.Equal(1, heavy.HeavyTurns);
        Assert.Equal(54, heavy.CpuPercent);

        Assert.True(broker.Complete(new RemoteChatWorkCompletionRequest(
            work.WorkId, work.ClaimToken, "runner-01", true, "done", "gpt-5.5",
            new OrchestratorTokenUsage { InputTokens = 7, OutputTokens = 3 },
            null, null)));
        await pending;
        var completed = Assert.Single(broker.GetUsage());
        Assert.Equal(0, completed.ActiveTurns);
        Assert.Equal(0, completed.HeavyTurns);
        Assert.Equal(10, completed.Tokens);
        Assert.NotNull(completed.CostUsd);
    }
}
