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

/// <summary>
/// Formation and close decisions of the planner and the per-task fallback
/// level of a card.
/// </summary>
public sealed class BatchGatePilotFormationTests : BatchGatePilotServiceTests
{
    public BatchGatePilotFormationTests()
    {
        // Transition failures reopen real files; none simulates kernel or power loss.
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
    }

    [Fact]
    public async Task Operator_close_now_overrides_an_advisor_veto_hold()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
            .SetBatchGate(ProjectName, new BatchGateFormationOptions(
                Enabled: true, Planner: "look-ahead", MinimumSize: 2,
                MaximumSize: 2, DeadlineMinutes: 20));
        SeedMember(factory, "DOC-VETO-A", "docs/veto-a.md");
        SeedMember(factory, "DOC-VETO-B", "docs/veto-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        store.AppendPlanDecision(ProjectName, new AgentStudio.TaskServer.Contracts.BatchGate.BatchPlanDecision(
            "wait", "advisor hold", _clock.AddMinutes(10), [], 2, [],
            new AgentStudio.TaskServer.Contracts.BatchGate.BatchAdvisorView(
                "enforce", "veto", ["wait"], "model", _clock)));
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.RequestCloseNow(ProjectName);

        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, Assert.Single(store.ListManifests()).BatchId, BatchPhase.Published);
        Assert.Equal(1, _gate.BatchRuns);
    }

    // AGT-3055 fix round: behind the Task Server proxy the engine claims
    // occurrences at the Task Server, never in the monolith store. Engine
    // ownership of BatchPlan is refused there and the monolith keeps deciding,
    // so queued batches still close instead of waiting on an unclaimable occurrence.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Engine_owned_batch_plan_is_refused_behind_the_task_server_proxy(bool proxied)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Orchestration:Transitions:BatchPlan"] = "Engine",
        };
        if (proxied) configuration["TaskServer:BaseUrl"] = "http://127.0.0.1:5071";
        using var factory = BuildFactory(configuration: configuration);
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
            .SetBatchGate(ProjectName, new BatchGateFormationOptions(
                Enabled: true, Planner: "look-ahead", MinimumSize: 2,
                MaximumSize: 2, DeadlineMinutes: 20));
        SeedMember(factory, "DOC-PROXY-A", "docs/proxy-a.md");
        SeedMember(factory, "DOC-PROXY-B", "docs/proxy-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        _gate.Batch = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        var occurrences = factory.Services.GetRequiredService<MonolithOrchestrationStore>()
            .List(ProjectName, null).Where(run => run.CurrentStage == Contract.OrchestrationStage.BatchPlan).ToArray();
        if (proxied)
        {
            Assert.Empty(occurrences);
            AssertPhase(store, Assert.Single(store.ListManifests()).BatchId, BatchPhase.Published);
            Assert.Equal(1, _gate.BatchRuns);
            Assert.Contains("batch-plan-engine-ownership-refused", _errors.ToString(), StringComparison.Ordinal);
        }
        else
        {
            // Without the proxy the engine claims here; the tick only publishes the occurrence.
            Assert.Equal("pending", Assert.Single(occurrences).Status);
            Assert.Empty(store.ListManifests());
            Assert.Equal(0, _gate.BatchRuns);
        }
    }

    [Fact]
    public async Task Batch_gate_emits_machine_slot_waiting_and_acquired_events()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-GATE-LANE", "docs/gate-lane.md");
        var health = factory.Services.GetRequiredService<PipelineHealthDetector>();
        health.GateAcquired(new PipelineGateContext("other-run", "other-project",
            _repo, "other-card", _clock.UtcDateTime));
        _gate.Batch = request =>
        {
            request.OnMachineGateWaiting?.Invoke();
            request.OnMachineGateAcquired?.Invoke();
            return Green(request.ExpectedSha);
        };

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        var folder = Assert.Single(TaskStates.All.Select(state =>
                Path.Combine(_watchPath, state, member.Key)).Where(Directory.Exists));
        var events = IntegrationLaneEvents.Read(folder);
        var waiting = Assert.Single(events, e => e.Kind == "gate-token-waiting");
        Assert.Equal("other-project", waiting.HoldingProject);
        var acquired = Assert.Single(events, e => e.Kind == "gate-token-acquired");
        Assert.Equal(waiting.Sequence, acquired.Sequence);
        Assert.Equal(member.Key, acquired.JobId);
    }

    [Fact]
    public async Task Pending_member_uses_current_platform_version_after_an_upgrade()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-VERSION", "docs/version.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        var path = Assert.Single(Directory.GetFiles(Path.Combine(
            Path.GetDirectoryName(store.BatchDirectory("unused"))!, "pending"), "*.json"));
        File.WriteAllText(path, JsonSerializer.Serialize(pending with
        {
            Subject = pending.Subject with { PlatformVersion = "previous-version" },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        _gate.Batch = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        Assert.NotEqual("previous-version", manifest.Scope.PlatformVersion);
        Assert.Equal(manifest.Scope.PlatformVersion,
            Assert.Single(manifest.Members).PlatformVersion);
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Superseded_pending_review_does_not_block_its_replacement_from_the_batch()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-REREVIEW", "docs/rereview.md");
        // A newer review of the same delivery passes and is enqueued while the
        // first pending record is still in the queue.
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var plan = new Contract.ReviewPlanDto(
            [new Contract.ReviewCommandDto("aspect-requirement-fit", "requirement-fit", "claude", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery.")],
            ["requirement-fit"], BuildTestDeferredToBatch: true);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            member.Key, RepositoryId, member.ResultSha, member.RunAttemptId, "requirements",
            "policy", [], "create-again-" + member.Key,
            ResultRef: "refs/heads/agent-studio/results/" + member.Key, Plan: plan));
        Assert.True(created.Accepted, created.Message);
        var reviewId = created.ReviewAttempt!.AttemptId;
        var claimed = authority.ClaimReview(reviewId, "review-executor", "review-host", 600,
            "claim-again-" + member.Key);
        Assert.True(claimed.Accepted, claimed.Message);
        var passed = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(reviewId, claimed.ReviewAttempt!.LastFence,
                claimed.ReviewAttempt.AuthorityEpoch, "pass-again-" + member.Key),
            member.ResultSha, ReviewTerminalOutcome.Pass));
        Assert.True(passed.Accepted, passed.Message);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var task = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(member.Key, _watchPath)!;
        await pilot.EnqueueAsync(task, passed.ReviewAttempt!,
            authority.GetRun(member.RunAttemptId)!, _clock, CancellationToken.None);
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        Assert.Equal(2, store.ListPending().Count);
        _gate.Batch = request => Green(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Empty(store.ListPending());
        Assert.Equal(1, _gate.BatchRuns);
    }

    [Fact]
    public async Task Paused_batch_returns_its_members_to_the_per_task_gate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PAUSE", "docs/pause.md");
        // The batch run and its one same-SHA retry are both infrastructure red,
        // which is the visible pause.
        _gate.Batch = _ => Infrastructure();
        _gate.Fallback = request => Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        Assert.StartsWith("GateInfra",
            AssertPhase(store, manifest.BatchId, BatchPhase.Paused).Reason, StringComparison.Ordinal);
        Assert.Equal(2, _gate.BatchRuns);
        Assert.Equal(manifest.BatchId, Ownership(member.Key)?.BatchId);
        AssertLane(member.Key, TaskStates.AutoReview);

        await pilot.TickAsync(CancellationToken.None);

        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.StartsWith("paused-to-per-task-gate", state.Reason, StringComparison.Ordinal);
        Assert.Equal(1, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.Escalated);
        Assert.Null(Ownership(member.Key));
        Assert.Empty(store.ListPending());
        Assert.Empty(store.ListPausedManifests());
    }

    [Fact]
    public async Task Formed_batch_starts_while_a_per_task_fallback_gate_is_running()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        var slots = factory.Services.GetRequiredService<GateSlotUsageTracker>();
        slots.Acquired("capacity-probe", 3);
        slots.Released("capacity-probe");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var releaseFallback = new TaskCompletionSource<BuildTestGateResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _gate.FallbackAsync = (request, _) => releaseFallback.Task;
        _gate.Batch = request => Green(request.ExpectedSha);
        _gate.Merge = request => Green(request.ExpectedSha);

        SeedMember(factory, "CODE-SOLO", "backend/solo.cs");
        _clock = _clock.AddMinutes(16);
        await pilot.TickAsync(CancellationToken.None);
        await _gate.FirstFallbackStarted;
        Assert.True(_gate.Requests.First(request => request.Executor == "batch-fallback")
            .ReserveBatchSlot);

        SeedMember(factory, "CODE-BATCH-A", "backend/batch-a.cs");
        SeedMember(factory, "CODE-BATCH-B", "backend/batch-b.cs");
        try
        {
            await pilot.TickAsync(CancellationToken.None);
            await _gate.FirstBatchStarted;
            Assert.Equal(1, _gate.BatchRuns);
            Assert.False(releaseFallback.Task.IsCompleted);
        }
        finally
        {
            releaseFallback.TrySetResult(Green(_gate.Requests.First(request =>
                request.Executor == "batch-fallback").ExpectedSha));
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Paused_member_published_under_another_sha_leaves_as_integrated_without_a_gate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PAUSE-CONTAINED", "docs/pause-contained.md");
        _gate.Batch = _ => Infrastructure();
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Paused);
        var containedIn = PublishPatchEquivalent(member.ResultSha);
        _gate.Fallback = _ => throw new InvalidOperationException("Contained member ran a per-task gate.");

        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListPending());
        Assert.Equal(containedIn, HumanReviewOwnership(member.Key)?.ContainedInSha);
        AssertLane(member.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Running_batch_does_not_block_next_formation_tick()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _gate.BatchAsync = async (request, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Green(request.ExpectedSha);
        };
        try
        {
            SeedMember(factory, "DOC-ASYNC-1", "docs/async-1.md");
            SeedMember(factory, "DOC-ASYNC-2", "docs/async-2.md");
            await pilot.TickAsync(CancellationToken.None);
            await _gate.FirstBatchStarted;
            Assert.Equal(1, _gate.BatchRuns);

            SeedMember(factory, "DOC-ASYNC-3", "docs/async-3.md");
            SeedMember(factory, "DOC-ASYNC-4", "docs/async-4.md");
            await pilot.TickAsync(CancellationToken.None);

            Assert.Equal(2, store.ListManifests().Count);
            Assert.Equal(1, _gate.BatchRuns);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Two_conflicts_send_agent_rounds_and_replan_four_deferred_members_without_fallback()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 6);
        var members = Enumerable.Range(1, 6)
            .Select(index => SeedMember(factory, $"DOC-CONFLICT-{index}",
                index <= 2 ? "README.md" : $"docs/deferred-{index}.md"))
            .ToArray();
        var originalBase = RemoteTip();
        Git(_repo, "checkout", "-q", "--detach", originalBase);
        File.WriteAllText(Path.Combine(_repo, "README.md"), "Integration changed this line.\n");
        Git(_repo, "add", "README.md");
        Git(_repo, "commit", "-qm", "integration conflict");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        _gate.Batch = request => Green(request.ExpectedSha);
        _gate.Fallback = _ => throw new InvalidOperationException("A deferred or conflicted member ran a per-task gate.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        var manifest = ClosePendingBatch(factory);
        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Equal(2, members.Count(member =>
            store.ReadReplay(manifest.BatchId, member.Key).Outcome == "conflict"));
        Assert.Equal(4, members.Count(member =>
            store.ReadReplay(manifest.BatchId, member.Key).Outcome == "cascade-deferred"));
        foreach (var member in members.Take(2))
        {
            AssertLane(member.Key, TaskStates.Ready);
            Assert.Contains("README.md", File.ReadAllText(Path.Combine(_watchPath,
                TaskStates.Ready, member.Key, "prompt.md")));
        }
        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        var next = Assert.Single(store.ListManifests().Where(item => item.BatchId != manifest.BatchId));
        Assert.Equal(members.Skip(2).Select(item => item.Key),
            next.Members.Select(item => item.TaskKey));
        Assert.Equal(0, _gate.FallbackRuns);
    }

    [Fact]
    public async Task Conflicted_member_starts_agent_round_after_batch_reservation_releases()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-EJECT-INTEGRATE", "README.md");
        var originalBase = RemoteTip();
        Git(_repo, "checkout", "-q", "--detach", originalBase);
        File.WriteAllText(Path.Combine(_repo, "README.md"), "Integration changed this line.\n");
        Git(_repo, "add", "README.md");
        Git(_repo, "commit", "-qm", "integration conflict");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        _gate.Batch = _ => throw new InvalidOperationException("Ejected member reached the batch suite.");
        _gate.Fallback = _ => throw new InvalidOperationException("A conflicted member ran a per-task gate.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListPending());
        AssertLane(member.Key, TaskStates.Ready);
    }

    [Fact]
    public async Task Lone_cascade_deferred_member_joins_next_batch_without_a_per_task_gate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var conflicted = SeedMember(factory, "DOC-LONE-CONFLICT", "README.md");
        var deferred = SeedMember(factory, "DOC-LONE-DEFERRED", "docs/deferred.md");
        Git(_repo, "checkout", "-q", "--detach", RemoteTip());
        File.WriteAllText(Path.Combine(_repo, "README.md"), "Integration changed this line.\n");
        Git(_repo, "add", "README.md");
        Git(_repo, "commit", "-qm", "integration conflict");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        _gate.Batch = request => Green(request.ExpectedSha);
        _gate.Fallback = _ => throw new InvalidOperationException("A deferred member ran a per-task gate.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>();
        settings.SetBatchGate(ProjectName, settings.Get(ProjectName).BatchGate with { MinimumSize = 1 });
        var manifest = ClosePendingBatch(factory);

        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);

        Assert.Equal("conflict", store.ReadReplay(manifest.BatchId, conflicted.Key).Outcome);
        Assert.Equal("cascade-deferred", store.ReadReplay(manifest.BatchId, deferred.Key).Outcome);
        var next = Assert.Single(store.ListManifests(), item => item.BatchId != manifest.BatchId);
        Assert.Equal(deferred.Key, Assert.Single(next.Members).TaskKey);
        AssertLane(conflicted.Key, TaskStates.Ready);
        AssertLane(deferred.Key, TaskStates.HumanReview);
        Assert.Equal(0, _gate.FallbackRuns);
    }

    // AGT-3414: a documentation-only delivery runs what a documentation batch
    // runs, the build and lint commands without a test, on either path.
    [Fact]
    public async Task Documentation_batch_at_minimum_closes_at_once_and_runs_no_test()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        WithBuildStep();
        var member = SeedMember(factory, "DOC-AT-ONCE", "docs/at-once.md");
        var partner = SeedMember(factory, "DOC-AT-ONCE-PARTNER", "docs/at-once-partner.md");
        string? level = null;
        _gate.Batch = request => { level = request.RequiredTestLevel; return Green(request.ExpectedSha); };
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        Assert.Equal([member.Key, partner.Key], manifest.Members.Select(item => item.TaskKey));
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        Assert.Equal(TestExecutionLevels.BuildOnly, level);
        Assert.Equal(0, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.HumanReview);
        AssertLane(partner.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Per_task_fallback_of_a_documentation_card_runs_no_test()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        WithBuildStep();
        var member = SeedMember(factory, "DOC-FALLBACK-LEVEL", "README.md");
        DisableBatchGate(factory);
        _gate.Fallback = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        Assert.Equal(TestExecutionLevels.BuildOnly, FallbackLevel());
        Assert.Equal(member.ResultSha, Ownership(member.Key)?.FallbackTestedSha);
    }

    [Fact]
    public async Task Per_task_fallback_of_a_code_card_runs_the_complete_suite()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        WithBuildStep();
        SeedMember(factory, "CODE-FALLBACK-LEVEL", "src/Fallback.cs");
        DisableBatchGate(factory);
        _gate.Fallback = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        Assert.Equal(TestExecutionLevels.Full, FallbackLevel());
    }

    [Fact]
    public async Task Per_task_fallback_of_a_mixed_delivery_runs_the_complete_suite()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        WithBuildStep();
        var member = SeedMember(factory, "MIXED-FALLBACK-LEVEL", "docs/mixed.md",
            parentSha: CodeCommit("src/MixedFallback.cs"));
        Assert.False(Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
            .ListPending()).Subject.DocumentationOnly);
        DisableBatchGate(factory);
        _gate.Fallback = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        Assert.Equal(TestExecutionLevels.Full, FallbackLevel());
        Assert.Equal(member.ResultSha, Ownership(member.Key)?.FallbackTestedSha);
    }

    [Fact]
    public async Task Mixed_candidate_runs_the_complete_suite_even_with_a_documentation_flag()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1, scope: "code");
        WithBuildStep();
        SeedMember(factory, "MIXED-FORGED-FLAG", "docs/forged.md",
            parentSha: CodeCommit("src/Forged.cs"));
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        var path = Assert.Single(Directory.GetFiles(Path.Combine(
            Path.GetDirectoryName(store.BatchDirectory("unused"))!, "pending"), "*.json"));
        File.WriteAllText(path, JsonSerializer.Serialize(pending with
        {
            Subject = pending.Subject with { DocumentationOnly = true },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        string? level = null;
        _gate.Batch = request => { level = request.RequiredTestLevel; return Green(request.ExpectedSha); };

        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(TestExecutionLevels.Full, level);
    }

}
