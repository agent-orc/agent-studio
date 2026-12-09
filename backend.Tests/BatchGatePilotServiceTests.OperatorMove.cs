using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.BatchGate;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>Operator lane moves and explicit batch withdrawal.</summary>
public sealed class BatchGatePilotOperatorMoveTests : BatchGatePilotServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Operator_move_refuses_running_batch_member_without_changing_batch(bool put)
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-MOVE-GUARD-A", "docs/move-guard-a.md");
        var other = SeedMember(factory, "DOC-MOVE-GUARD-B", "docs/move-guard-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var batch = ClosePendingBatch(factory);
        BatchGateStates.Reach(store, new BatchGateState(batch.BatchId, batch.MembershipDigest,
            BatchPhase.Running, member.ResultSha, 1, _clock));

        var request = new MoveJobRequest { TargetState = TaskStates.Backlog };
        using var response = put
            ? await client.PutAsJsonAsync($"/api/tasks/{member.Key}/state", request)
            : await client.PostAsJsonAsync($"/api/tasks/{member.Key}/move", request);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("active-batch-member", body.RootElement.GetProperty("error").GetString());
        Assert.Contains(batch.BatchId, body.RootElement.GetProperty("message").GetString());
        Assert.Contains(other.Key, body.RootElement.GetProperty("message").GetString());
        AssertPhase(store, batch.BatchId, BatchPhase.Running);
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Operator_withdraw_records_both_audits_and_abandonment_cause()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-WITHDRAW-A", "docs/withdraw-a.md");
        var other = SeedMember(factory, "DOC-WITHDRAW-B", "docs/withdraw-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var batch = ClosePendingBatch(factory);
        const string reason = "Operator moved this card back for another edit.";

        using var response = await client.PostAsJsonAsync($"/api/tasks/{member.Key}/move",
            new MoveJobRequest { TargetState = TaskStates.Backlog,
                WithdrawFromBatch = true, Reason = reason });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        AssertLane(member.Key, TaskStates.Backlog);
        var audit = Assert.Single(store.ListWithdrawals(batch.BatchId));
        Assert.Equal(member.Key, audit.TaskKey);
        Assert.Equal(reason, audit.Reason);
        Assert.False(string.IsNullOrWhiteSpace(audit.Actor));
        Assert.True(store.HasCloseNow(ProjectName));
        Assert.Contains(factory.Services.GetRequiredService<TimelineLog>().ReadAll(
            Path.Combine(_watchPath, TaskStates.Backlog, member.Key)),
            item => item.Kind == TimelineEventKinds.BatchWithdrawn && item.Summary.Contains(batch.BatchId));

        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);
        var abandoned = AssertPhase(store, batch.BatchId, BatchPhase.Abandoned);
        Assert.Equal(member.Key, abandoned.CausedByTaskKey);
        Assert.Contains(reason, abandoned.Reason);
        Assert.NotEqual(batch.BatchId, Ownership(other.Key)?.BatchId);
        using var state = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/state"));
        var recorded = state.RootElement.GetProperty("batches").EnumerateArray()
            .Single(item => item.GetProperty("batchId").GetString() == batch.BatchId);
        Assert.Equal(member.Key, recorded.GetProperty("causedByTaskKey").GetString());
        Assert.False(string.IsNullOrWhiteSpace(recorded.GetProperty("phaseReason").GetString()));
    }

    [Fact]
    public async Task Batch_move_refuses_running_batch_member_and_batch_keeps_running()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-BATCH-MOVE-A", "docs/batch-move-a.md");
        var other = SeedMember(factory, "DOC-BATCH-MOVE-B", "docs/batch-move-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var batch = ClosePendingBatch(factory);
        BatchGateStates.Reach(store, new BatchGateState(batch.BatchId, batch.MembershipDigest,
            BatchPhase.Running, member.ResultSha, 1, _clock));

        // The fixture removes hosted services; run the batch-move worker here.
        var jobs = factory.Services.GetRequiredService<BatchMoveJobCoordinator>();
        await jobs.StartAsync(CancellationToken.None);
        try
        {
            using var response = await client.PostAsJsonAsync("/api/tasks/batch-move", new BatchMoveRequest
            {
                Items = [new() { JobId = member.Key, WatchPath = _watchPath, TargetState = TaskStates.Backlog }],
            });
            Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
            var accepted = (await response.Content.ReadFromJsonAsync<BatchMoveJobResponse>())!;
            BatchMoveJobResponse? job = null;
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < HangGuard)
            {
                job = await client.GetFromJsonAsync<BatchMoveJobResponse>($"/api/tasks/batch-move/{accepted.Id}");
                if (job is not null && BatchMoveJobStates.IsTerminal(job.Status)) break;
                await Task.Delay(20);
            }

            var item = Assert.Single(job!.Results);
            Assert.Equal("refused", item.Status);
            Assert.StartsWith(ActiveBatchMemberGuardPolicy.Code, item.Message);
            Assert.Contains(batch.BatchId, item.Message);
            Assert.Contains("(running)", item.Message);
            Assert.Contains(other.Key, item.Message);
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
        }
        AssertPhase(store, batch.BatchId, BatchPhase.Running);
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.False(store.HasEject(ProjectName, member.Key));
        Assert.Empty(store.ListWithdrawals(batch.BatchId));
        Assert.Equal(batch.BatchId, Ownership(member.Key)?.BatchId);
    }

    [Fact]
    public async Task Withdraw_move_that_throws_after_the_eject_leaves_no_eject_behind()
    {
        using var factory = BuildFactory();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-WITHDRAW-THROW-A", "docs/withdraw-throw-a.md");
        SeedMember(factory, "DOC-WITHDRAW-THROW-B", "docs/withdraw-throw-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var batch = ClosePendingBatch(factory);
        BatchGateStates.Reach(store, new BatchGateState(batch.BatchId, batch.MembershipDigest,
            BatchPhase.Running, member.ResultSha, 1, _clock));
        var guard = new ActiveBatchMemberGuard(store);
        var membership = Assert.IsType<ActiveBatchMembership>(
            guard.Find(Card(factory, member.Key), TaskStates.Backlog));

        var ejectRequested = false;
        await Assert.ThrowsAsync<IOException>(() => guard.WithdrawAsync(membership, () =>
        {
            ejectRequested = store.HasEject(ProjectName, member.Key);
            throw new IOException("The client aborted the request.");
        }));

        Assert.True(ejectRequested);
        Assert.False(store.HasEject(ProjectName, member.Key));
        Assert.Empty(store.ListWithdrawals(batch.BatchId));
        AssertPhase(store, batch.BatchId, BatchPhase.Running);
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Operator_move_keeps_pending_unbatched_member_movable()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-PENDING-MOVE", "docs/pending-move.md");
        using var response = await client.PutAsJsonAsync($"/api/tasks/{member.Key}/state",
            new MoveJobRequest { TargetState = TaskStates.Backlog });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        AssertLane(member.Key, TaskStates.Backlog);
        Assert.Empty(factory.Services.GetRequiredService<BatchGateStore>().ListManifests());
    }
}
