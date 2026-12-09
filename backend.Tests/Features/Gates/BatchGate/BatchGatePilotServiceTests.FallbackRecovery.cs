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

public sealed partial class BatchGatePilotRecoveryTests
{
    [Fact]
    public async Task Retried_emergency_fallback_joins_the_running_per_task_gate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "CODE-RETRY", "backend/Retry.cs", settleReview: false);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claimed = authority.ClaimReview(member.ReviewAttemptId, "review-executor", "review-host",
            600, "claim-" + member.Key);
        Assert.True(claimed.Accepted, claimed.Message);
        var passed = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(member.ReviewAttemptId, claimed.ReviewAttempt!.LastFence,
                claimed.ReviewAttempt.AuthorityEpoch, "pass-" + member.Key),
            member.ResultSha, ReviewTerminalOutcome.Pass));
        Assert.True(passed.Accepted, passed.Message);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(member.Key, _watchPath)!;
        var source = authority.GetRun(member.RunAttemptId)!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _gate.FallbackAsync = async (request, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Red(request.ExpectedSha);
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        // The report request times out on the client while the gate runs and
        // the client retries the same settled report.
        var first = pilot.RunEmergencyFallbackAsync(task, passed.ReviewAttempt!, source,
            _clock, CancellationToken.None);
        await _gate.FirstFallbackStarted;
        Assert.Equal(1, _gate.FallbackRuns);
        var retry = pilot.RunEmergencyFallbackAsync(task, passed.ReviewAttempt!, source,
            _clock, CancellationToken.None);
        release.SetResult();
        await Task.WhenAll(first, retry);

        Assert.Equal(1, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.Escalated);
        Assert.Null(Ownership(member.Key));
        Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
            .ListExecutions(ProjectName));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Held_ownership_lock_delays_enqueue_until_the_lock_is_released()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-LOCK-RETRY", "docs/lock-retry.md", settleReview: false);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claimed = authority.ClaimReview(member.ReviewAttemptId, "review-executor", "review-host",
            600, "claim-" + member.Key);
        Assert.True(claimed.Accepted, claimed.Message);
        var passed = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(member.ReviewAttemptId, claimed.ReviewAttempt!.LastFence,
                claimed.ReviewAttempt.AuthorityEpoch, "pass-" + member.Key),
            member.ResultSha, ReviewTerminalOutcome.Pass));
        Assert.True(passed.Accepted, passed.Message);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(member.Key, _watchPath)!;
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var lockPath = Path.Combine(TaskPaths.LogsDir(task.FolderPath), "batch-gate-ownership.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        Task<BatchGatePendingRecord> enqueue;
        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate,
                   FileAccess.ReadWrite, FileShare.None))
        {
            enqueue = pilot.EnqueueAsync(task, passed.ReviewAttempt!,
                authority.GetRun(member.RunAttemptId)!, _clock, CancellationToken.None);
            await Task.Delay(150, CancellationToken.None);
            Assert.False(enqueue.IsCompleted);
        }

        var pending = await enqueue.WaitAsync(HangGuard);
        Assert.Equal(member.ReviewAttemptId, pending.ReviewAttemptId);
        Assert.Equal(member.ReviewAttemptId, Ownership(member.Key)?.ReviewAttemptId);
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Per_task_fallback_interrupted_by_a_restart_resumes_on_the_next_tick()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-CRASH", "docs/crash.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        // The previous process persisted the active marker and stopped before
        // the per-task gate returned.
        BatchGateOwnershipStore.Write(Path.Combine(_watchPath, TaskStates.AutoReview, member.Key),
            new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                FallbackGateActive: true, FallbackGateStarts: 1));
        _gate.Fallback = request => Red(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Equal(1, _gate.FallbackRuns);
        Assert.Equal(0, _gate.BatchRuns);
        AssertLane(member.Key, TaskStates.Escalated);
        Assert.Null(Ownership(member.Key));
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Per_task_fallback_whose_gate_throws_is_retried_on_the_next_tick()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-THROW", "docs/throw.md");
        factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
            .SetBatchGate(ProjectName, new BatchGateFormationOptions(Enabled: false));
        var calls = 0;
        _gate.Fallback = request => ++calls == 1
            ? throw new IOException("gate host dropped the connection")
            : Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(1, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.AutoReview);
        var marker = Assert.IsType<BatchGateOwnership>(Ownership(member.Key));
        Assert.True(marker.FallbackGateActive);
        Assert.Equal(1, marker.FallbackGateStarts);
        // Re-enabled, the batch route would exclude the member as an active
        // per-task gate; only the interrupted-gate recovery can resume it.
        EnableBatchGate(factory, closeSize: 4);

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(2, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.Escalated);
        Assert.Null(Ownership(member.Key));
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Per_task_fallback_cut_by_two_api_restarts_runs_again_without_escalating_the_card()
    {
        // AGT-3584 / AGT-3647: each API restart of Deploy 36 cut the per-task
        // gate. A process killed under its gate leaves the active marker with
        // the start it charged, which the next instance must refund.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-RESTART", "docs/restart.md");
        factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
            .SetBatchGate(ProjectName, new BatchGateFormationOptions(Enabled: false));
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var cuts = 0;
        _gate.Fallback = request => ++cuts <= 2
            ? throw new IOException("API process ended under the gate")
            : Green(request.ExpectedSha);

        // Each instance stands for one API process with its own instance id.
        BatchGatePilotService ApiProcess()
        {
            var pilot = ActivatorUtilities.CreateInstance<BatchGatePilotService>(factory.Services);
            pilot.WaitForFlightsInTick = true;
            return pilot;
        }

        var first = ApiProcess();
        await first.TickAsync(CancellationToken.None);
        var afterFirst = Assert.IsType<BatchGateOwnership>(Ownership(member.Key));
        Assert.Equal(1, afterFirst.FallbackGateStarts);
        Assert.Equal(first.ServiceInstanceId, afterFirst.FallbackGateRunBy);
        EnableBatchGate(factory, closeSize: 4);

        var second = ApiProcess();
        await second.TickAsync(CancellationToken.None);
        var afterSecond = Assert.IsType<BatchGateOwnership>(Ownership(member.Key));
        Assert.Equal(1, afterSecond.FallbackGateStarts);
        Assert.Equal(second.ServiceInstanceId, afterSecond.FallbackGateRunBy);

        var third = ApiProcess();
        await third.TickAsync(CancellationToken.None);

        Assert.Equal(3, _gate.FallbackRuns);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, member.Key)));
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Per_task_fallback_that_throws_twice_in_one_instance_still_spends_its_budget()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-REPEAT", "docs/repeat.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        BatchGateOwnershipStore.Write(Path.Combine(_watchPath, TaskStates.AutoReview, member.Key),
            new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                FallbackGateActive: true,
                FallbackGateStarts: BatchGatePilotService.FallbackGateStartBudget,
                FallbackGateRunBy: pilot.ServiceInstanceId));
        _gate.Fallback = request => Green(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.Escalated);
    }

    [Fact]
    public async Task Review_settlement_that_cannot_enqueue_runs_the_per_task_gate_before_answering()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", ReviewRunnerId);
        EnableBatchGate(factory, closeSize: 4);
        // The review plan froze a deferred build/test, but the immutable result
        // carries code, so batch admission refuses it at settlement.
        var member = SeedMember(factory, "CODE-SETTLE", "backend/Pilot.cs", settleReview: false);
        _gate.Fallback = request => Red(request.ExpectedSha);
        await RegisterReviewExecutorAsync(http);
        var claimed = await http.PostAsJsonAsync(
            $"/api/v1/runners/{ReviewRunnerId}/review-claims",
            new Contract.ReviewClaimRequest(ReviewRunnerId, ReviewInstance, 300, AvailableSlots: 1));
        claimed.EnsureSuccessStatusCode();
        var claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        Assert.Equal("claimed", claim.Status);
        Assert.Equal(member.ReviewAttemptId, claim.Attempt!.AttemptId);

        var response = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report",
            PassingReport(claim, "batch-settle-pass"));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        var report = JsonSerializer.Deserialize<Contract.ReviewReportDto>(body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(TaskStates.Escalated, report.TaskState);
        Assert.Equal(1, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.Escalated);
        Assert.Empty(factory.Services.GetRequiredService<BatchGateStore>().ListPending());
        Assert.Null(Ownership(member.Key));
        // The emergency per-task gate ran, so the pilot report counts it.
        Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
            .ListExecutions(ProjectName));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_batch_enqueue_and_cancelled_emergency_gate_leave_review_retryable(
        bool reportedCancellation)
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", ReviewRunnerId);
        EnableBatchGate(factory, closeSize: 4);
        // Code in a documentation-only batch causes admission to fail.
        var member = SeedMember(factory, "CODE-CANCEL-RETRY", "backend/Cancel.cs",
            settleReview: false);
        _gate.FallbackAsync = (_, _) => reportedCancellation
            ? Task.FromResult(new BuildTestGateResult(BuildTestGateVerdict.Fail, null, 0,
                "", "Gate cancelled: shutdown.", false, false)
            {
                FailureKind = BuildTestGateFailureKind.Cancellation,
                CancellationReason = GateCancellationReasons.Shutdown,
            })
            : throw new TaskCanceledException("Gate transport cancelled.");
        await RegisterReviewExecutorAsync(http);
        var claimed = await http.PostAsJsonAsync(
            $"/api/v1/runners/{ReviewRunnerId}/review-claims",
            new Contract.ReviewClaimRequest(ReviewRunnerId, ReviewInstance, 300, AvailableSlots: 1));
        claimed.EnsureSuccessStatusCode();
        var claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        Assert.Equal(member.ReviewAttemptId, claim.Attempt!.AttemptId);
        var report = PassingReport(claim, "batch-cancelled-emergency");

        var failed = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report", report);

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.Equal(1, _gate.FallbackRuns);
        Assert.Equal(0, Ownership(member.Key)?.FallbackGateStarts);
        Assert.Empty(factory.Services.GetRequiredService<BatchGateStore>().ListExecutions(ProjectName));

        _gate.FallbackAsync = (request, _) => Task.FromResult(Red(request.ExpectedSha));
        var retried = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report", report);

        var body = await retried.Content.ReadAsStringAsync();
        Assert.True(retried.IsSuccessStatusCode, body);
        Assert.Equal(2, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.Escalated);
        Assert.DoesNotContain("Gate cancelled: shutdown", _errors.ToString());
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Superseded_emergency_cancellation_clears_the_old_ownership(
        bool reportedCancellation)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-STALE-CANCEL", "docs/stale-cancel.md",
            settleReview: false);
        var review = Settle(factory, member, ReviewTerminalOutcome.Pass);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(member.Key, _watchPath)!;
        var completion = new TaskCompletionSource<BuildTestGateResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _gate.FallbackAsync = (_, ct) => completion.Task.WaitAsync(ct);
        var flight = factory.Services.GetRequiredService<BatchGatePilotService>()
            .RunEmergencyFallbackAsync(task, review, authority.GetRun(member.RunAttemptId)!,
                _clock, CancellationToken.None);
        await _gate.FirstFallbackStarted;
        Assert.Equal(1, _gate.FallbackRuns);

        Supersede(authority, member.Key);
        if (reportedCancellation)
            completion.SetResult(new BuildTestGateResult(BuildTestGateVerdict.Fail, null, 0,
                "", "Gate cancelled: shutdown.", false, false)
            {
                FailureKind = BuildTestGateFailureKind.Cancellation,
                CancellationReason = GateCancellationReasons.Shutdown,
            });
        else
            completion.SetException(new TaskCanceledException("Gate transport cancelled."));
        await flight;

        Assert.Null(Ownership(member.Key));
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.Empty(factory.Services.GetRequiredService<BatchGateStore>()
            .ListExecutions(ProjectName));
    }
}
