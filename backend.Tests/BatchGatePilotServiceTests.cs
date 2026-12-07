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
/// Drives the documentation-only batch pilot through the real host wiring:
/// attempt authority, task lanes, Git publication and the review-report
/// endpoint. Only the gate runner is scripted, and the pilot's background
/// tick is removed so each test owns the tick order.
/// This fixture holds no tests. Its tests sit in sealed classes, one per
/// topic, because the gate shards a suite by class and one class of 234
/// tests set the length of its shard (AGT-3566).
/// </summary>
public abstract partial class BatchGatePilotServiceTests : IDisposable
{
    private protected const string ProjectName = "batch-pilot";
    private protected const string RepositoryId = "batch-pilot-repo";
    private protected const string ReviewRunnerId = "batch-review-runner";
    private protected const string ReviewInstance = "batch-review-host:7001";

    private readonly TempWorkspace _ownedWorkspace = new("atp-batch-pilot");
    private protected readonly string _workspace;
    private protected readonly string _watchPath;
    private protected readonly string _repo;
    private protected readonly string _origin;
    private protected readonly ScriptedGate _gate = new();
    /// <summary>Without a host the outage probes with one gate run per backoff step (AGT-3746).</summary>
    private protected readonly ScriptedGateHostProbe _probe = new();
    private protected readonly ErrorLog _errors = new();
    private protected DateTimeOffset _clock = new(2026, 9, 27, 10, 0, 0, TimeSpan.Zero);

    public BatchGatePilotServiceTests()
    {
        _workspace = _ownedWorkspace.Path;
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        _repo = Path.Combine(_workspace, "repo");
        _origin = Path.Combine(_workspace, "origin.git");
        try
        {
            foreach (var state in TaskStates.All)
                Directory.CreateDirectory(Path.Combine(_watchPath, state));
            GitRepositoryTemplate.CopyTo("batch-gate-pilot:repo-and-origin:v1", _workspace, SeedRepositoryAndOrigin);
        }
        catch
        {
            _ownedWorkspace.Dispose();
            throw;
        }
    }

    // Built once per test process; each test starts from a copy (AGT-3419).
    private protected static void SeedRepositoryAndOrigin(string root)
    {
        var repo = Path.Combine(root, "repo");
        var origin = Path.Combine(root, "origin.git");
        Directory.CreateDirectory(repo);
        Git(root, "init", "-q", "--bare", "--initial-branch=develop", origin);
        Git(repo, "init", "-q", "-b", "develop");
        Git(repo, "config", "user.email", "batch-test@example.invalid");
        Git(repo, "config", "user.name", "Batch Test");
        Directory.CreateDirectory(Path.Combine(repo, ".agent-studio"));
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "prepare"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "project.yml"),
            "schemaVersion: 1\nstack: [custom]\ntoolVersions:\ncommands:\n"
            + "  prepare: .agent-studio/prepare\n  build:\n  test: [echo test]\n"
            + "  lint:\ntestSuites:\ncachePaths:\ncapabilities: [linux]\nenvironment:\n");
        File.WriteAllText(Path.Combine(repo, "README.md"), "Batch pilot.\n");
        Git(repo, "add", ".");
        Git(repo, "commit", "-qm", "base");
        Git(repo, "remote", "add", "origin", origin);
        Git(repo, "push", "-q", "origin", "develop");
        // Publication fast-forwards the local integration ref; keep it unchecked-out.
        Git(repo, "checkout", "-q", "--detach");
    }

    public void Dispose() => _ownedWorkspace.Dispose();
}

public sealed class BatchGatePilotEjectTests : BatchGatePilotServiceTests
{
    [Fact]
    public async Task Eject_from_active_batch_is_refused_with_release_condition()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-ACTIVE-EJECT", "docs/active-eject.md");
        SeedMember(factory, "DOC-ACTIVE-OTHER", "docs/active-other.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var batch = ClosePendingBatch(factory);

        using var response = await client.PostAsJsonAsync(
            $"/api/projects/{ProjectName}/batch-gate/members/{member.Key}/eject",
            new { reason = "Inspect this card alone" });

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        var refusal = await response.Content.ReadAsStringAsync();
        Assert.Contains("Wait for it to finish or pause before ejecting", refusal);
        Assert.Equal(batch.BatchId, Ownership(member.Key)?.BatchId);
        Assert.False(store.HasEject(ProjectName, member.Key));
    }

    [Fact]
    public async Task Eject_of_red_parent_without_isolation_releases_member_on_next_tick()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-RED-EJECT", "docs/red-eject.md");
        SeedMember(factory, "DOC-RED-OTHER", "docs/red-other.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var batch = ClosePendingBatch(factory);
        foreach (var phase in new[] { BatchPhase.Assembling, BatchPhase.Assembled, BatchPhase.Running })
            store.AppendState(new BatchGateState(batch.BatchId, batch.MembershipDigest,
                phase, null, 1, _clock));
        store.AppendState(new BatchGateState(batch.BatchId, batch.MembershipDigest,
            BatchPhase.Red, member.ResultSha, 1, _clock, "deterministic suite red"));

        using var response = await client.PostAsJsonAsync(
            $"/api/projects/{ProjectName}/batch-gate/members/{member.Key}/eject",
            new { reason = "Inspect this card alone" });
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, batch.BatchId, BatchPhase.Abandoned);
        Assert.Null(Ownership(member.Key)?.BatchId);
        var outcome = store.ReadEject(ProjectName, member.Key);
        Assert.NotNull(outcome);
        Assert.Equal("released", outcome.Status);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Actor));
        Assert.Equal("Inspect this card alone", outcome.Reason);
        using var stateResponse = await client.GetAsync(
            $"/api/projects/{ProjectName}/batch-gate/state?history=10");
        Assert.Equal(System.Net.HttpStatusCode.OK, stateResponse.StatusCode);
        using var state = JsonDocument.Parse(await stateResponse.Content.ReadAsStringAsync());
        var visible = Assert.Single(state.RootElement.GetProperty("ejectRequests").EnumerateArray());
        Assert.Equal("released", visible.GetProperty("status").GetString());
        Assert.Equal("Inspect this card alone", visible.GetProperty("reason").GetString());
    }
}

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

/// <summary>
/// Settings and state API, look-ahead snapshots, review verification minutes
/// and the delivery a card enqueues.
/// </summary>
public sealed class BatchGatePilotPlanningTests : BatchGatePilotServiceTests
{
    [Fact]
    public async Task Enabling_batch_verification_requires_a_remote_fallback_gate_host()
    {
        using var factory = BuildFactory(new Dictionary<string, string?>
        {
            ["RemoteGate:SshHost"] = null,
            ["RemoteGate:WorkerPath"] = null,
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var refused = await client.PutAsJsonAsync($"/api/projects/{ProjectName}/batch-gate",
            new BatchGateFormationOptions(Enabled: true, Scope: "code"));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
        using var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
        Assert.Equal("enabled", body.RootElement.GetProperty("field").GetString());
        Assert.Contains("RemoteGate:SshHost", body.RootElement.GetProperty("error").GetString());
        Assert.Contains("RemoteGate:WorkerPath", body.RootElement.GetProperty("error").GetString());
        Assert.False(factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).BatchGate.Enabled);
    }

    [Fact]
    public async Task Batch_gate_settings_and_state_api_follow_the_shared_shape()
    {
        using var factory = BuildFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var invalid = await client.PutAsJsonAsync($"/api/projects/{ProjectName}/batch-gate",
            new BatchGateFormationOptions(Planner: "look-ahead", MaximumSize: 9));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var body = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync()))
            Assert.Equal("maximumSize", body.RootElement.GetProperty("field").GetString());
        using var wrongType = new StringContent("{\"maximumSize\":\"many\"}",
            System.Text.Encoding.UTF8, "application/json");
        var malformed = await client.PutAsync($"/api/projects/{ProjectName}/batch-gate", wrongType);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, malformed.StatusCode);
        using (var body = JsonDocument.Parse(await malformed.Content.ReadAsStringAsync()))
            Assert.Equal("maximumSize", body.RootElement.GetProperty("field").GetString());

        var valid = await client.PutAsJsonAsync($"/api/projects/{ProjectName}/batch-gate",
            new BatchGateFormationOptions(Enabled: true, Scope: "code",
                Planner: "look-ahead", MinimumSize: 2, MaximumSize: 6,
                DeadlineMinutes: 20, LookAheadMinutes: 45,
                Advisor: new BatchGateAdvisorOptions(Mode: "advise")));
        Assert.Equal(System.Net.HttpStatusCode.OK, valid.StatusCode);
        using (var body = JsonDocument.Parse(await valid.Content.ReadAsStringAsync()))
        {
            Assert.Equal("code", body.RootElement.GetProperty("settings").GetProperty("scope").GetString());
            Assert.Equal("off", body.RootElement.GetProperty("settings").GetProperty("stacking").GetString());
            Assert.Equal(8, body.RootElement.GetProperty("limits").GetProperty("hardMaximumSize").GetInt32());
        }

        using var state = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/state?history=10"));
        Assert.True(state.RootElement.TryGetProperty("plan", out _));
        Assert.True(state.RootElement.TryGetProperty("pending", out _));
        Assert.True(state.RootElement.TryGetProperty("batches", out _));
        Assert.True(state.RootElement.TryGetProperty("members", out _));

        var close = await client.PostAsync($"/api/projects/{ProjectName}/batch-gate/close-now", null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, close.StatusCode);
        using var accepted = JsonDocument.Parse(await close.Content.ReadAsStringAsync());
        Assert.True(accepted.RootElement.GetProperty("accepted").GetBoolean());

    }

    [Fact]
    public async Task Enabling_the_gate_replans_a_queued_review_from_its_fetched_result_sha()
    {
        // Stable 9e2526be5: the re-plan diffed the result ref, which the Studio
        // checkout holds only under refs/remotes/origin, so no diff was found and
        // every queued review kept its full build/test plan.
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .SetIntegrationBranch(ProjectName, "develop");
        var queued = SeedMember(factory, "DOC-REPLAN", "docs/replan.md",
            settleReview: false, deferredPlan: false);
        Assert.Empty(Git(_repo, "for-each-ref", "refs/heads/agent-studio/results/"));
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        Assert.False(authority.GetReview(queued.ReviewAttemptId)!.Subject.Plan!.BuildTestDeferredToBatch);

        var response = await http.PutAsJsonAsync($"/api/projects/{ProjectName}/batch-gate",
            new BatchGateFormationOptions(Enabled: true, Scope: "documentation",
                ReviewTestLevel: "build-only"));
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);

        // The re-plan runs after the response; its timeline event follows the plan write.
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, queued.Key);
        var timeline = factory.Services.GetRequiredService<TimelineLog>();
        await WaitForAsync(() => timeline.ReadAll(folder).Any(item =>
            item.Kind == TimelineEventKinds.ReviewAttemptReplanned
            && item.RunId == queued.ReviewAttemptId));
        var plan = authority.GetReview(queued.ReviewAttemptId)!.Subject.Plan!;
        Assert.True(plan.BuildTestDeferredToBatch);
        Assert.Equal("build-only", plan.TestLevel);
    }

    [Fact]
    public async Task Pending_member_uses_current_gate_profile_when_the_project_profile_changes()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PROFILE", "docs/profile.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var oldDigest = Assert.Single(store.ListPending()).Subject.GateProfileDigest;
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .SetBuildProfile(ProjectName, new BuildProfile { BuildCmds = ["cd ."] });
        _gate.Batch = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        Assert.NotEqual(oldDigest, manifest.Scope.GateProfileDigest);
        Assert.Equal(manifest.Scope.GateProfileDigest,
            Assert.Single(manifest.Members).GateProfileDigest);
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Batch_shadow_records_the_monolith_receipt_only_after_the_lane_move_applied()
    {
        // AGT-3138: a failed MoveAsync must not leave a monolith Continue
        // receipt that an engine receipt can match for the switch streak.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var rollout = factory.Services.GetRequiredService<OrchestrationRolloutStore>();
        rollout.Switch("GateResult", "shadow", "operator", "compare batch gate outcomes");
        var member = SeedMember(factory, "DOC-SHADOW", "docs/shadow.md");
        _gate.Batch = request => Green(request.ExpectedSha);
        var blocker = Path.Combine(_watchPath, TaskStates.HumanReview, member.Key);
        File.WriteAllText(blocker, "A file at the target lane path makes the lane move fail.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var orchestration = factory.Services.GetRequiredService<MonolithOrchestrationStore>();

        await pilot.TickAsync(CancellationToken.None);

        AssertLane(member.Key, TaskStates.AutoReview);
        var shadow = Assert.Single(orchestration.List(ProjectName, null),
            run => orchestration.GetOccurrence(run.RunId)!.IdempotencyKey.StartsWith("batch-result:", StringComparison.Ordinal));
        Assert.True(orchestration.GetOccurrence(shadow.RunId)!.Shadow);
        Assert.Null(orchestration.GetOccurrence(shadow.RunId)!.MonolithReceipt);
        var claim = ClaimShadow(orchestration, shadow.RunId);
        var output = JsonSerializer.Serialize(new
        {
            transition = AgentStudio.OrchestrationDecisions.TransitionDecisionPolicy.Create(
                AgentStudio.OrchestrationDecisions.TransitionAction.Continue,
                "The build and test gate passed.", member.Key, member.ReviewAttemptId, 0, 1),
        });
        await orchestration.CompleteAsync(shadow.RunId, new("engine", "shadow",
            claim.Lease!.LeaseId, claim.Lease.Fence, Contract.OrchestrationStage.GateDispatch,
            Contract.OrchestrationAction.Continue, output, "complete:batch-shadow"), default);
        Assert.NotNull(orchestration.GetOccurrence(shadow.RunId)!.EngineReceipt);
        var unapplied = rollout.GetProfiles().Single(item => item.Profile == "GateResult");
        Assert.Equal(0, unapplied.Streak);
        Assert.Equal(0, unapplied.MismatchCount);

        File.Delete(blocker);
        await pilot.TickAsync(CancellationToken.None);

        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Equal("Continue", orchestration.GetOccurrence(shadow.RunId)!.MonolithReceipt!.Action);
        Assert.Equal(1, rollout.GetProfiles().Single(item => item.Profile == "GateResult").Streak);
    }

    [Fact]
    public async Task Batch_shadow_recovers_an_applied_move_whose_receipt_was_lost()
    {
        // AGT-3138: the process stops after MoveAsync applied the lane move but
        // before the receipt write. The replay exits because the card left
        // AutoReview; recovery compares the saved intent against the lane.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var rollout = factory.Services.GetRequiredService<OrchestrationRolloutStore>();
        rollout.Switch("GateResult", "shadow", "operator", "compare batch gate outcomes");
        var member = SeedMember(factory, "DOC-SHADOW-STOP", "docs/shadow-stop.md");
        _gate.Batch = request => Green(request.ExpectedSha);
        var blocker = Path.Combine(_watchPath, TaskStates.HumanReview, member.Key);
        File.WriteAllText(blocker, "A file at the target lane path makes the lane move fail.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var orchestration = factory.Services.GetRequiredService<MonolithOrchestrationStore>();
        await pilot.TickAsync(CancellationToken.None);
        var shadow = Assert.Single(orchestration.List(ProjectName, null),
            run => orchestration.GetOccurrence(run.RunId)!.IdempotencyKey.StartsWith("batch-result:", StringComparison.Ordinal));
        Assert.Null(orchestration.GetOccurrence(shadow.RunId)!.MonolithIntent);
        var claim = ClaimShadow(orchestration, shadow.RunId);
        var output = JsonSerializer.Serialize(new
        {
            transition = AgentStudio.OrchestrationDecisions.TransitionDecisionPolicy.Create(
                AgentStudio.OrchestrationDecisions.TransitionAction.ReturnToReady,
                "The engine returns the card.", member.Key, member.ReviewAttemptId, 0, 1),
        });
        await orchestration.CompleteAsync(shadow.RunId, new("engine", "shadow",
            claim.Lease!.LeaseId, claim.Lease.Fence, Contract.OrchestrationStage.GateDispatch,
            Contract.OrchestrationAction.Reissue, output, "complete:batch-shadow-stop"), default);

        // The stop: the intent is saved and the lane move applied, the receipt is not.
        File.Delete(blocker);
        orchestration.RecordMonolithIntent(shadow.RunId, "Continue", "Batch gate passed.",
            TaskStates.HumanReview);
        var moved = await factory.Services.GetRequiredService<TaskTransitionService>().MoveAsync(
            member.Key, TaskStates.HumanReview, _watchPath, CancellationToken.None,
            cause: "batch-gate:stop", suppressProductExecution: true,
            expectedSourceState: TaskStates.AutoReview,
            transitionCause: LaneChangeCauses.ReviewVerdict, transitionDetail: "batch-gate-passed");
        Assert.Equal(MoveJobStatus.Success, moved.Status);

        factory.Services.GetRequiredService<MonolithOrchestrationRecoveryService>()
            .RecoverShadowOutcomes();

        Assert.Equal("Continue", orchestration.GetOccurrence(shadow.RunId)!.MonolithReceipt!.Action);
        var profile = rollout.GetProfiles().Single(item => item.Profile == "GateResult");
        Assert.Equal(0, profile.Streak);
        Assert.Equal("ReturnToReady", profile.LastMismatch!.Engine.Action);
    }

    [Fact]
    public void Snapshot_reuses_diff_stats_for_the_same_result_sha()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-SNAPSHOT-CACHE", "docs/cache.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var builder = new BatchGateSnapshotBuilder(store,
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AgentStudio.Git.GitService>());
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).BatchGate;
        var pending = store.ListPending();

        builder.Build(ProjectName, "develop", pending, settings, _clock);
        builder.Build(ProjectName, "develop", pending, settings, _clock);

        Assert.Equal(1, builder.DiffReadCount);
    }

    [Fact]
    public async Task State_route_reads_risk_from_the_tick_cache_and_starts_no_git()
    {
        // AGT-3413: the route ran merge-base and diff for every pending card.
        var observer = new GitReadRecorder();
        using var factory = BuildFactory(testServices: services =>
            services.AddSingleton<AgentStudio.Git.IGitReadRequestObserver>(observer));
        using var client = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-STATE-CACHE", "docs/state-cache.md");
        var route = $"/api/projects/{ProjectName}/batch-gate/state?history=10";

        // Cold: the tick has not read the diff, so the card keeps the lane estimate.
        using (var cold = JsonDocument.Parse(await client.GetStringAsync(route)))
        {
            var pending = Assert.Single(cold.RootElement.GetProperty("pending").EnumerateArray());
            Assert.Equal(member.Key, pending.GetProperty("taskKey").GetString());
            Assert.Equal(.08, pending.GetProperty("risk").GetDouble());
            Assert.Empty(pending.GetProperty("paths").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, pending.GetProperty("riskAgeMinutes").ValueKind);
        }

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var expected = Assert.Single(Builder(factory).Build(ProjectName, "develop",
            store.ListPending(), Settings(factory), _clock).Waiting);
        // Past the tick's five-minute reuse window the route still answers the last known value.
        _clock = _clock.AddMinutes(7);

        using (var warm = JsonDocument.Parse(await client.GetStringAsync(route)))
        {
            var pending = Assert.Single(warm.RootElement.GetProperty("pending").EnumerateArray());
            Assert.Equal(expected.Risk, pending.GetProperty("risk").GetDouble());
            Assert.Equal(["docs/state-cache.md"], pending.GetProperty("paths").EnumerateArray()
                .Select(path => path.GetString()!).ToArray());
            Assert.Equal(7, pending.GetProperty("riskAgeMinutes").GetDouble());
        }
        var reads = observer.Records.Where(record =>
            record.RouteTemplate == "/api/projects/{projectName}/batch-gate/state").ToArray();
        Assert.Equal(2, reads.Length);
        Assert.All(reads, record => Assert.Empty(record.Commands));
    }

    [Fact]
    public void Look_ahead_snapshot_includes_queued_reviews()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-SNAPSHOT-WAITING", "docs/waiting.md");
        var queued = SeedMember(factory, "DOC-SNAPSHOT-QUEUED", "docs/queued.md",
            settleReview: false);
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var builder = new BatchGateSnapshotBuilder(store,
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AgentStudio.Git.GitService>());
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).BatchGate;

        var snapshot = builder.Build(ProjectName, "develop", store.ListPending(),
            settings, _clock);

        Assert.Contains(snapshot.Upcoming,
            item => item.TaskKey == queued.Key && item.Stage == "review"
                && item.EtaUtc is not null);
    }

    [Fact]
    public void Look_ahead_snapshot_ignores_queued_reviews_without_a_deferred_plan()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-FULL-WAITING", "docs/waiting.md");
        var queued = SeedMember(factory, "DOC-FULL-QUEUED", "docs/queued.md",
            settleReview: false, deferredPlan: false);

        var snapshot = BuildSnapshot(factory);

        Assert.DoesNotContain(snapshot.Upcoming, item => item.TaskKey == queued.Key);
    }

    [Fact]
    public void Look_ahead_snapshot_ignores_reviews_of_a_superseded_run()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-STALE-WAITING", "docs/waiting.md");
        var queued = SeedMember(factory, "DOC-STALE-QUEUED", "docs/queued.md",
            settleReview: false);
        Supersede(factory.Services.GetRequiredService<AttemptAuthorityService>(), queued.Key);

        var snapshot = BuildSnapshot(factory);

        Assert.DoesNotContain(snapshot.Upcoming, item => item.TaskKey == queued.Key);
    }

    [Fact]
    public void Look_ahead_snapshot_reads_the_current_run_by_card_key()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-KEYED-WAITING", "docs/waiting.md");
        // Production cards carry a slug id; the authority keys runs by card key.
        var queued = SeedMember(factory, "DOC-KEYED-QUEUED", "docs/queued.md",
            settleReview: false, taskId: "doc-keyed-queued-slug");

        var snapshot = BuildSnapshot(factory);

        Assert.Contains(snapshot.Upcoming,
            item => item.TaskKey == queued.Key && item.Stage == "review");
    }

    [Fact]
    public void Look_ahead_plan_holds_a_lone_card_only_for_a_deferred_review()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-IDLE-WAITING", "docs/waiting.md");
        SeedMember(factory, "DOC-IDLE-FULL", "docs/full.md",
            settleReview: false, deferredPlan: false);

        var alone = BatchGateLookAheadPlanner.Plan(BuildSnapshot(factory, idleGateHost: true));

        Assert.Equal("per-task", alone.Decision);
        Assert.Empty(alone.Upcoming);

        SeedMember(factory, "DOC-IDLE-DEFERRED", "docs/deferred.md", settleReview: false);
        var held = BatchGateLookAheadPlanner.Plan(BuildSnapshot(factory, idleGateHost: true));

        Assert.Equal("wait", held.Decision);
        Assert.Equal("DOC-IDLE-DEFERRED", Assert.Single(held.Upcoming,
            item => item.Stage == "review").TaskKey);
    }

    [Fact]
    public async Task Deferred_review_settlement_records_its_review_verification_minutes_once()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", ReviewRunnerId);
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-VERIFY", "docs/verify.md", settleReview: false,
            verificationCommand: VerificationCommand());
        await RegisterReviewExecutorAsync(http);
        var claimed = await http.PostAsJsonAsync(
            $"/api/v1/runners/{ReviewRunnerId}/review-claims",
            new Contract.ReviewClaimRequest(ReviewRunnerId, ReviewInstance, 300, AvailableSlots: 1));
        claimed.EnsureSuccessStatusCode();
        var claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        Assert.Equal(member.ReviewAttemptId, claim.Attempt!.AttemptId);
        var report = PassingReport(claim, "batch-verify-pass") with
        {
            Commands = [Evidence(member.ResultSha, "candidate", _clock, 12)],
        };

        var response = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report", report);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var replayed = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report", report);
        Assert.True(replayed.IsSuccessStatusCode, await replayed.Content.ReadAsStringAsync());

        var fact = Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
            .ListReviewVerifications(ProjectName));
        Assert.Equal(member.Key, fact.TaskKey);
        Assert.Equal(member.ReviewAttemptId, fact.ReviewAttemptId);
        Assert.Equal(12, fact.CandidateMinutes, 6);
        Assert.Equal(0, fact.BaselineMinutes);
        Assert.Equal(1, fact.CountedCommands);
    }

    [Fact]
    public void Deferred_review_with_a_product_failure_records_its_review_verification()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-VERIFY-RED", "docs/red.md", settleReview: false,
            verificationCommand: VerificationCommand());
        var review = Settle(factory, member, ReviewTerminalOutcome.ProductFailure);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        Assert.True(pilot.RecordReviewVerification(ProjectName, review,
            [Evidence(member.ResultSha, "candidate", _clock, 9)]));

        var fact = Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
            .ListReviewVerifications(ProjectName));
        Assert.Equal("ProductFailure", fact.Outcome);
        Assert.Equal(9, fact.CandidateMinutes, 6);
    }

    [Fact]
    public void Review_without_a_deferred_plan_records_no_review_verification()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-VERIFY-FULL", "docs/full.md", settleReview: false,
            deferredPlan: false, verificationCommand: VerificationCommand());
        var review = Settle(factory, member, ReviewTerminalOutcome.Pass);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        Assert.False(pilot.RecordReviewVerification(ProjectName, review,
            [Evidence(member.ResultSha, "candidate", _clock, 9)]));

        Assert.Empty(factory.Services.GetRequiredService<BatchGateStore>()
            .ListReviewVerifications(ProjectName));
    }

    [Fact]
    public void Cached_baseline_adds_no_minutes_while_its_candidate_still_counts()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-VERIFY-CACHE", "docs/cache.md", settleReview: false,
            verificationCommand: VerificationCommand());
        var review = Settle(factory, member, ReviewTerminalOutcome.Pass);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var cachedAt = _clock.AddMinutes(-90);

        Assert.True(pilot.RecordReviewVerification(ProjectName, review,
        [
            Evidence(member.ResultSha, "candidate", _clock, 10) with
            {
                BaselineCacheHit = true, BaselineReusedFromAttemptId = "review-older",
            },
            // A cache hit is written with the cache creation time; it never ran.
            Evidence(member.ResultSha, "baseline-0123456789ab", cachedAt, 0) with
            {
                BaselineCacheHit = true, BaselineReusedFromAttemptId = "review-older",
            },
            Evidence(member.ResultSha, "baseline-ba9876543210", _clock, 4),
            Evidence(member.ResultSha, "clean-repeat", _clock.AddMinutes(10), 3),
            Evidence(member.ResultSha, "candidate", _clock, 30) with { Aspect = "requirement-fit" },
            Evidence(member.ResultSha, "candidate", _clock, 30) with
            {
                ExecutionKind = Contract.ReviewCommandKinds.AgentAspect,
            },
        ]));

        var fact = Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
            .ListReviewVerifications(ProjectName));
        Assert.Equal(13, fact.CandidateMinutes, 6);
        Assert.Equal(4, fact.BaselineMinutes, 6);
        Assert.Equal(3, fact.CountedCommands);
    }

    [Fact]
    public void Snapshot_reads_paths_and_lines_from_the_fetched_result_sha()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        var member = SeedMember(factory, "CODE-REMOTE-RESULT", "src/Remote.cs",
            content: "one\ntwo\nthree\n");
        Assert.Empty(Git(_repo, "for-each-ref", "refs/heads/agent-studio/results/"));

        var card = Assert.Single(Snapshot(factory).Waiting);

        Assert.Equal(["src/Remote.cs"], card.Paths);
        Assert.Equal(3, DeliveryLines(factory, member));
        Assert.Equal(BatchGateRiskModel.Score(["src/Remote.cs"], 3, false, false, false),
            card.Risk);
        Assert.True(card.Risk > .08);
    }

    [Fact]
    public void Enqueue_records_a_documentation_delivery_from_the_fetched_result_sha()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);

        SeedMember(factory, "DOC-REMOTE-RESULT", "docs/remote.md");

        var pending = Assert.Single(factory.Services.GetRequiredService<BatchGateStore>().ListPending());
        Assert.True(pending.Subject.DocumentationOnly);
    }

    [Fact]
    public void Snapshot_ignores_integration_commits_after_the_card_base()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        var member = SeedMember(factory, "CODE-DRIFT", "src/Own.cs", content: "own\nlines\n");
        var before = Assert.Single(Snapshot(factory).Waiting);

        AdvanceOriginDevelop("src/unrelated.cs");

        var after = Assert.Single(Snapshot(factory).Waiting);
        Assert.Equal(["src/Own.cs"], after.Paths);
        Assert.Equal(before.Paths, after.Paths);
        Assert.Equal(before.Risk, after.Risk);
        Assert.Equal(2, DeliveryLines(factory, member));
    }

    [Fact]
    public void Snapshot_and_enqueue_measure_against_origin_when_the_local_branch_is_stale()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        AdvanceOriginDevelop("src/drift.cs");
        Assert.NotEqual(Git(_repo, "rev-parse", "refs/heads/develop"),
            Git(_repo, "rev-parse", "refs/remotes/origin/develop"));

        var member = SeedMember(factory, "DOC-STALE-BASE", "docs/stale-base.md");

        var card = Assert.Single(Snapshot(factory).Waiting);
        Assert.Equal(["docs/stale-base.md"], card.Paths);
        Assert.Equal(1, DeliveryLines(factory, member));
        Assert.Equal(BatchGateRiskModel.Score(["docs/stale-base.md"], 1, false, false, false),
            card.Risk);
        Assert.True(Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
            .ListPending()).Subject.DocumentationOnly);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Snapshot_sends_a_card_without_a_computable_diff_to_the_per_task_gate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-MISSING-RESULT", "docs/missing.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var seeded = Assert.Single(store.ListPending());
        var missing = seeded with { RepositoryPath = Path.Combine(_workspace, "unavailable-repository") };
        var log = new CapturingLog();
        var builder = Builder(factory, log);

        var first = builder.Build(ProjectName, "develop", [missing], Settings(factory), _clock);
        builder.Build(ProjectName, "develop", [missing], Settings(factory), _clock);

        var card = Assert.Single(first.Waiting);
        Assert.Empty(card.Paths);
        Assert.True(card.Risk >= .55, $"Risk {card.Risk} is below the balanced limit.");
        var entry = Assert.Single(log.Entries, entry =>
            entry.Contains("batch-gate-diff-unavailable", StringComparison.Ordinal));
        Assert.Contains($"task={seeded.Subject.TaskKey} sha={seeded.Subject.ResultSha}", entry);
        Assert.Equal(1, builder.DiffReadCount);
    }
}

/// <summary>
/// Formation and close decisions of the planner and the per-task fallback
/// level of a card.
/// </summary>
public sealed class BatchGatePilotFormationTests : BatchGatePilotServiceTests
{
    public BatchGatePilotFormationTests()
    {
        // Transition failures reopen real files; none simulates kernel or power loss.
        AgentStudio.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
    }

    [Fact]
    public async Task Operator_close_now_overrides_an_advisor_veto_hold()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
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
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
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
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>();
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

/// <summary>
/// Members that leave without a gate, patch-equivalent containment, green
/// publication and red isolation.
/// </summary>
public sealed class BatchGatePilotPublicationTests : BatchGatePilotServiceTests
{
    [Fact]
    public async Task Member_already_on_the_integration_branch_leaves_as_integrated_without_a_gate()
    {
        // AGT-3103: an operator pushed the delivery before its review settled.
        // The member needs neither a candidate nor a per-task gate.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-CONTAINED", "docs/contained.md");
        Git(_repo, "push", "-q", "origin", $"{member.ResultSha}:refs/heads/develop");
        var containedIn = RemoteTip();
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListManifests());
        Assert.Empty(store.ListPending());
        AssertLane(member.Key, TaskStates.HumanReview);
        var ownership = Ownership(member.Key);
        Assert.Equal(containedIn, ownership?.ContainedInSha);
        Assert.True(ownership!.FallbackIntegrated);
        Assert.True(File.Exists(Path.Combine(TaskPaths.LogsDir(
            Path.Combine(_watchPath, TaskStates.HumanReview, member.Key)), ownership.FallbackEvidencePath!)));
        Assert.Equal(containedIn, RemoteTip());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ejected_member_published_under_another_sha_leaves_as_integrated_without_a_gate(
        bool interruptedGate)
    {
        // AGT-3143: the eject handoff skips formation, so it must apply the
        // containment check itself. A patch-equal copy on the branch counts.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-EJECT-CONTAINED", "docs/eject-contained.md");
        var containedIn = PublishPatchEquivalent(member.ResultSha);
        _gate.Batch = _ => throw new InvalidOperationException("Ejected member reached the batch suite.");
        _gate.Fallback = _ => throw new InvalidOperationException("Contained member ran a per-task gate.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        if (interruptedGate)
        {
            var pending = Assert.Single(store.ListPending());
            BatchGateOwnershipStore.Write(Path.Combine(_watchPath, TaskStates.AutoReview, member.Key),
                new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                    FallbackGateActive: true, FallbackGateStarts: 1));
        }
        Assert.True(pilot.RequestEject(ProjectName, member.Key));

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListPending());
        Assert.False(store.HasEject(ProjectName, member.Key));
        var ownership = HumanReviewOwnership(member.Key);
        Assert.Equal(containedIn, ownership?.ContainedInSha);
        Assert.True(ownership!.FallbackIntegrated);
        Assert.False(ownership.FallbackGateActive);
        Assert.Equal(Git(_origin, "rev-parse", containedIn + "^{tree}"),
            Git(_origin, "rev-parse", "refs/heads/develop^{tree}"));
    }

    [Fact]
    public async Task Member_ejected_from_a_red_base_hold_and_already_published_runs_no_gate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var ejected = SeedMember(factory, "DOC-HELD-CONTAINED", "docs/held-contained.md");
        SeedMember(factory, "DOC-HELD-RETAINED", "docs/held-retained.md");
        _gate.Batch = request => Red(request.ExpectedSha);
        _gate.Base = request => Red(request.ExpectedSha);
        _gate.Fallback = request => request.ExpectedSha == ejected.ResultSha
            ? throw new InvalidOperationException("Contained member ran a per-task gate.")
            : Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        await pilot.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Paused);
        var containedIn = PublishPatchEquivalent(ejected.ResultSha);

        Assert.True(pilot.RequestEject(ProjectName, ejected.Key));
        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(containedIn, HumanReviewOwnership(ejected.Key)?.ContainedInSha);
        Assert.DoesNotContain(store.ListPending(), item => item.Subject.TaskKey == ejected.Key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Acceptance_repairs_an_unintegrated_fallback_marker_when_delivery_is_published(
        bool patchEquivalent)
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-FALLBACK-CONTAINED", "docs/fallback-contained.md",
            initialState: TaskStates.HumanReview);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, member.Key);
        var marker = BatchGateOwnershipStore.Read(folder)!;
        BatchGateOwnershipStore.Write(folder, marker with
        {
            FallbackTestedSha = member.ResultSha,
            FallbackIntegrated = false,
        });
        if (patchEquivalent) PublishPatchEquivalent(member.ResultSha);
        else Git(_repo, "push", "-q", "origin", $"{member.ResultSha}:refs/heads/develop");
        var containedIn = RemoteTip();

        if (patchEquivalent)
            Assert.Equal(Git(_repo, "show", $"{member.ResultSha}:docs/fallback-contained.md"),
                Git(_repo, "show", $"{containedIn}:docs/fallback-contained.md"));
        else
            Git(_origin, "merge-base", "--is-ancestor", member.ResultSha, "refs/heads/develop");

        // This test exercises fallback-marker repair. The published graph was
        // verified above; supply that containment fact so the unrelated Git
        // reachability projection cannot time out under suite load.
        factory.Services.GetRequiredService<TaskIntegrationStatusService>().TestStatusOverride = job =>
            job.Id == member.Key
                ? new TaskIntegrationStatus
                {
                    Status = IntegrationStatuses.Integrated,
                    Sha = containedIn[..7],
                    IntegrationBranch = "develop",
                    TargetRefFingerprint = containedIn,
                    Detail = "Published fixture delivery.",
                }
                : null;

        using var response = await http.PostAsJsonAsync(
            $"/api/tasks/{member.Key}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Completed, operatorOverride = true,
                reason = "Published delivery verified by operator." });

        Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        AssertLane(member.Key, TaskStates.Completed);
        var ownership = Ownership(member.Key)!;
        Assert.Equal(containedIn, ownership.ContainedInSha);
        Assert.True(ownership.FallbackIntegrated);
        Assert.True(File.Exists(Path.Combine(TaskPaths.LogsDir(
            Path.Combine(_watchPath, TaskStates.Completed, member.Key)),
            ownership.FallbackEvidencePath!)));
        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);

        // AGT-3139: the reconciler reads the same containment as acceptance.
        await factory.Services.GetRequiredService<DeliveryChainReconciler>().RunOnceAsync();

        AssertLane(member.Key, TaskStates.Completed);
    }

    [Fact]
    public async Task Patch_equivalent_member_leaves_through_its_containment_record_without_a_gate()
    {
        // AGT-3139: an operator candidate merge or a rebase published the
        // delivery's patches under another SHA. The per-task coordinator
        // checks ancestry only, so it would merge and gate the tree again.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-EQUIVALENT", "docs/equivalent.md");
        var containedIn = PublishPatchEquivalent(member.ResultSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListManifests());
        Assert.Empty(store.ListPending());
        Assert.Equal(containedIn, RemoteTip());
        AssertLane(member.Key, TaskStates.HumanReview);
        var ownership = Ownership(member.Key)!;
        Assert.Equal(containedIn, ownership.ContainedInSha);
        Assert.True(ownership.FallbackIntegrated);
        var mapping = Assert.Single(Card(factory, member.Key).IntegrationRecords,
            record => record.Classification == IntegrationRecordClasses.CuratedMapping);
        Assert.Equal(member.ResultSha, mapping.SourceSha);
        Assert.Equal(containedIn, mapping.IntegrationSha);
        Assert.Equal(member.RunAttemptId, mapping.DeliveryEpoch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Patch_equivalent_fallback_leaves_through_its_containment_record_without_a_gate(
        bool interruptedGate)
    {
        // AGT-3139: batch gating disabled after the member queued, or a per-task
        // gate the previous process lost, hands the member to a fallback. Its
        // patches are already published, so neither path may gate it again.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-EQUIVALENT-FALLBACK", "docs/equivalent-fallback.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        if (interruptedGate)
            BatchGateOwnershipStore.Write(Path.Combine(_watchPath, TaskStates.AutoReview, member.Key),
                new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                    FallbackGateActive: true, FallbackGateStarts: 1));
        else
            factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
                .SetBatchGate(ProjectName, new BatchGateFormationOptions(Enabled: false));
        var containedIn = PublishPatchEquivalent(member.ResultSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListPending());
        Assert.Equal(containedIn, RemoteTip());
        AssertLane(member.Key, TaskStates.HumanReview);
        var ownership = Ownership(member.Key)!;
        Assert.Equal(containedIn, ownership.ContainedInSha);
        Assert.True(ownership.FallbackIntegrated);
        Assert.False(ownership.FallbackGateActive);
    }

    [Fact]
    public async Task Accepted_patch_equivalent_member_stays_completed_through_a_reconciler_pass()
    {
        // AGT-3139: the delivery reconciler recomputes the integration status.
        // Read by ancestry alone, it returned the released card to Auto Review
        // and treated the accepted card's integrated-delivery claim as stale.
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-EQUIVALENT-ACCEPTED", "docs/equivalent-accepted.md");
        var containedIn = PublishPatchEquivalent(member.ResultSha);
        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);
        var reconciler = factory.Services.GetRequiredService<DeliveryChainReconciler>();

        await reconciler.RunOnceAsync();

        AssertLane(member.Key, TaskStates.HumanReview);
        using var response = await http.PostAsJsonAsync(
            $"/api/tasks/{member.Key}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Completed, operatorOverride = true,
                reason = "Published equivalent delivery verified by operator." });
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK,
            await response.Content.ReadAsStringAsync());
        var accepted = Card(factory, member.Key);
        Assert.Equal(member.ResultSha, accepted.CompletionClaim?.ResultSha);
        var status = factory.Services.GetRequiredService<TaskIntegrationStatusService>()
            .BuildLookup([accepted])[accepted.TaskKey];
        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        // A passed content review records the claim on the integrated delivery
        // instead of the override; the reconciler must keep that claim fresh.
        Assert.Null(OperatorDecisionHarness.ReconciliationTarget(accepted with
        {
            CompletionClaim = accepted.CompletionClaim! with
            {
                Basis = CompletionClaimBases.IntegratedDelivery,
            },
        }, status));

        await reconciler.RunOnceAsync();

        AssertLane(member.Key, TaskStates.Completed);
        Assert.Equal(containedIn, RemoteTip());
        Assert.Equal(0, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
    }

    [Fact]
    public async Task Acceptance_with_uncontained_fallback_marker_returns_typed_conflict()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-FALLBACK-MISSING", "docs/fallback-missing.md",
            initialState: TaskStates.HumanReview);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, member.Key);
        BatchGateOwnershipStore.Write(folder, BatchGateOwnershipStore.Read(folder)! with
        {
            FallbackTestedSha = string.Empty,
            FallbackIntegrated = false,
        });

        using var response = await http.PostAsJsonAsync(
            $"/api/tasks/{member.Key}/move?watchPath={Uri.EscapeDataString(_watchPath)}",
            new { targetState = TaskStates.Completed, operatorOverride = true,
                reason = "Operator reviewed the delivery." });

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("batch-gate-evidence-missing", body.RootElement.GetProperty("code").GetString());
        Assert.Equal("batch-gate-evidence-missing", body.RootElement.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("hint").GetString()));
        Assert.Null(Ownership(member.Key)?.ContainedInSha);
        AssertLane(member.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Published_batch_releases_admitted_member_and_starts_conflict_round()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var admitted = SeedMember(factory, "DOC-RECOVER-ADMITTED", "docs/admitted.md");
        var ejected = SeedMember(factory, "DOC-RECOVER-EJECTED", "README.md");
        var originalBase = RemoteTip();
        Git(_repo, "checkout", "-q", "--detach", originalBase);
        File.WriteAllText(Path.Combine(_repo, "README.md"), "Integration changed this line.\n");
        Git(_repo, "add", "README.md");
        Git(_repo, "commit", "-qm", "integration conflict");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        _gate.Batch = request => Green(request.ExpectedSha);
        _gate.Fallback = _ => throw new InvalidOperationException("A conflicted member ran a per-task gate.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.WaitForFlightsInTick = false;
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var closed = ClosePendingBatch(factory);
        await pilot.TickAsync(CancellationToken.None);
        await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        Assert.Contains(store.ListManifests(), manifest =>
            store.LatestState(manifest.BatchId).Phase == BatchPhase.Published);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.True(Directory.Exists(Path.Combine(_watchPath,
            TaskStates.HumanReview, admitted.Key)));
        await pilot.TickAsync(CancellationToken.None);
        AssertLane(admitted.Key, TaskStates.HumanReview);
        AssertLane(ejected.Key, TaskStates.Ready);
        var fact = Assert.Single(store.ListExecutions(ProjectName).Where(f => f.BatchRunId is not null));
        Assert.Equal([admitted.Key], fact.MemberKeys);
        Assert.Equal(closed.BatchId, fact.BatchId);
        Assert.Equal(2, store.ReadManifest(fact.BatchId!).Members.Count);
        var row = GateEconomicsEndpoints.ProjectRow(ProjectName, [],
            since: fact.StartedAtUtc.AddDays(-1), now: fact.CompletedAtUtc,
            retest: null, batchMetrics:
            [new BatchGateMetric(ProjectName, fact.MemberKeys!.Count, fact, Published: true)]);
        Assert.Equal(1, row.GatedMerges);
    }

    [Fact]
    public async Task Green_batch_publishes_the_tested_candidate_and_releases_every_member()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var first = SeedMember(factory, "DOC-GREEN-1", "docs/first.md");
        // The second delivery was cut on top of the first, so both replay with
        // identity SHA mappings onto one candidate.
        var second = SeedMember(factory, "DOC-GREEN-2", "docs/second.md",
            parentSha: first.ResultSha);
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        var publication = store.ReadPublication(manifest.BatchId)!;
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        Assert.Equal(1, _gate.BatchRuns);
        foreach (var member in new[] { first, second })
        {
            AssertLane(member.Key, TaskStates.HumanReview);
            var record = store.TryReadMember(manifest.BatchId, member.Key, publication.BatchRunId);
            Assert.NotNull(record);
            Assert.Equal(member.RunAttemptId, record!.RunAttempt);
            Assert.Equal(publication.TestedCandidateSha, record.TestedCandidateSha);
        }
        Assert.Empty(store.ListPending());
        Assert.True(pilot.Report(ProjectName).CorrectnessFloorMet);
    }

    [Fact]
    public async Task Fix_round_member_with_a_develop_merge_joins_the_batch_by_a_candidate_merge()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var oldBase = RemoteTip();
        AdvanceOriginDevelop("docs/drift.md");
        var linear = SeedMember(factory, "DOC-LINEAR", "docs/linear.md");
        var fixRound = SeedMember(factory, "DOC-FIX-ROUND", "docs/fix-round.md",
            parentSha: oldBase, mergeFrom: "refs/remotes/origin/develop");
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        var publication = store.ReadPublication(manifest.BatchId)!;
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Equal("linear", store.ReadReplay(manifest.BatchId, linear.Key).Strategy);
        AssertMergedMember(store, manifest.BatchId, publication.BatchRunId, fixRound);
        AssertLane(linear.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Red_isolation_ejects_a_linear_offender_and_publishes_a_merged_fix_round_survivor()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var oldBase = RemoteTip();
        AdvanceOriginDevelop("docs/drift.md");
        var offender = SeedMember(factory, "DOC-OFFENDER", "docs/offender.md");
        var fixRound = SeedMember(factory, "DOC-FIX-SURVIVOR", "docs/fix-survivor.md",
            parentSha: oldBase, mergeFrom: "refs/remotes/origin/develop");
        // Only a candidate that carries the offender's file is red.
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/offender.md")
            ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
        _gate.Fallback = request => Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var primary = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        AssertPhase(store, primary.BatchId, BatchPhase.Red);
        var survivor = Assert.Single(store.ListManifests(), item =>
            store.LatestState(item.BatchId).Phase == BatchPhase.Published);
        Assert.Equal([fixRound.Key], survivor.Members.Select(member => member.TaskKey));
        var publication = store.ReadPublication(survivor.BatchId)!;
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        Assert.False(TreeHas(RemoteTip(), "docs/offender.md"));
        AssertMergedMember(store, survivor.BatchId, publication.BatchRunId, fixRound);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == offender.Key && finding.Status == "proven-red");
        AssertLane(offender.Key, TaskStates.Escalated);
    }

    [Fact]
    public async Task Isolation_publishes_green_child_and_continues_after_other_member_changes_delivery()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 3);
        var a = SeedMember(factory, "DOC-ISO-A", "docs/iso-a.md");
        var b = SeedMember(factory, "DOC-ISO-B", "docs/iso-b.md");
        var c = SeedMember(factory, "DOC-ISO-C", "docs/iso-c.md");
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var changed = false;
        _gate.Batch = request =>
        {
            var hasA = TreeHas(request.ExpectedSha!, "docs/iso-a.md");
            var hasB = TreeHas(request.ExpectedSha!, "docs/iso-b.md");
            var hasC = TreeHas(request.ExpectedSha!, "docs/iso-c.md");
            // AGT-3752: after A publishes, later children start on its tip.
            var ownA = hasA && TreeHas(RemoteTip(), "docs/iso-a.md");
            if (hasB && hasC && (!hasA || ownA) && !changed)
            {
                changed = true;
                Supersede(authority, b.Key);
            }
            return hasB ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
        };
        _gate.Fallback = _ => throw new InvalidOperationException("Isolation member ran fallback.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.True(changed);
        AssertLane(a.Key, TaskStates.HumanReview);
        Assert.Null(Ownership(b.Key));
        Assert.Contains(store.ListManifests(), child => child.ParentBatchId is not null
            && child.Members.Select(member => member.TaskKey).SequenceEqual([c.Key])
            && store.ListRuns(child.BatchId).Count > 0);
        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == b.Key && finding.Status == "superseded");
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.NotEqual(store.ListManifests().Single(parent => parent.ParentBatchId is null).BaseSha,
            RemoteTip());
    }

    [Fact]
    public async Task Red_pair_and_green_child_persist_the_culprit_across_restart()
    {
        using var factory = BuildFactory();
        var client = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var a = SeedMember(factory, "DOC-PAIR-A", "docs/pair-a.md");
        var b = SeedMember(factory, "DOC-PAIR-B", "docs/pair-b.md");
        SeedMember(factory, "DOC-PAIR-C", "docs/pair-c.md");
        SeedMember(factory, "DOC-PAIR-D", "docs/pair-d.md");
        _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/pair-b.md")
            ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
        _gate.Fallback = _ => throw new InvalidOperationException("Proven culprit ran fallback.");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var findings = store.ListIsolationFindings(ProjectName);
        Assert.Contains(findings, finding => finding.TaskKey == b.Key
            && finding.Status == "proven-red");
        Assert.Contains(findings, finding => finding.TaskKey == a.Key
            && finding.Status == "proven-green");
        AssertLane(b.Key, TaskStates.Escalated);
        AssertLane(a.Key, TaskStates.HumanReview);
        using var state = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/state"));
        var culprit = Assert.Single(state.RootElement.GetProperty("isolationFindings").EnumerateArray(),
            finding => finding.GetProperty("status").GetString() == "proven-red");
        // AGT-3577: the finding names the child run that proved it and opens its evidence.
        var proving = culprit.GetProperty("provingBatchId").GetString();
        Assert.Contains(store.ListManifests(), manifest => manifest.BatchId == proving
            && manifest.ParentBatchId == culprit.GetProperty("parentBatchId").GetString()
            && manifest.Members.Any(member => member.TaskKey == b.Key));
        Assert.Contains(store.ListRuns(proving!), run =>
            run.BatchRunId == culprit.GetProperty("provingRunId").GetString());
        Assert.True(culprit.GetProperty("evidenceAvailable").GetBoolean());
        using var evidence = await client.GetAsync(
            $"/api/projects/{ProjectName}/batch-gate/isolation-evidence?parentBatchId="
            + Uri.EscapeDataString(culprit.GetProperty("parentBatchId").GetString()!)
            + "&taskKey=" + Uri.EscapeDataString(b.Key));
        Assert.Equal(System.Net.HttpStatusCode.OK, evidence.StatusCode);
        Assert.StartsWith("text/plain", evidence.Content.Headers.ContentType?.ToString());
        using var report = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/report"));
        Assert.Contains(report.RootElement.GetProperty("isolationFindings").EnumerateArray(),
            finding => finding.GetProperty("status").GetString() == "proven-green");

        factory.Dispose();
        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 4);
        Assert.Contains(restarted.Services.GetRequiredService<BatchGateStore>()
            .ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == b.Key && finding.Status == "proven-red");
    }

    [Fact]
    public async Task Interrupted_isolation_replans_from_child_findings()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 3);
        var a = SeedMember(factory, "DOC-RECOVER-A", "docs/recover-a.md");
        var b = SeedMember(factory, "DOC-RECOVER-B", "docs/recover-b.md");
        var c = SeedMember(factory, "DOC-RECOVER-C", "docs/recover-c.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var parent = ClosePendingBatch(factory);
        BatchGateStates.Reach(store, new BatchGateState(parent.BatchId, parent.MembershipDigest,
            BatchPhase.Running, null, 1, _clock));
        CloseChild([a.Key, b.Key], BatchPhase.Red);
        CloseChild([a.Key], BatchPhase.Green);
        CloseChild([b.Key, c.Key], BatchPhase.Running);
        _gate.Batch = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Contains(store.ListIsolationFindings(ProjectName), finding =>
            finding.TaskKey == b.Key && finding.Status == "proven-red");
        Assert.Contains(store.ListManifests(), manifest =>
            manifest.ParentBatchId is null && manifest.BatchId != parent.BatchId
            && manifest.Members.Select(member => member.TaskKey).SequenceEqual([a.Key, c.Key]));
        AssertLane(b.Key, TaskStates.Escalated);

        void CloseChild(string[] keys, BatchPhase phase)
        {
            var members = parent.Members.Where(member => keys.Contains(member.TaskKey)).ToArray();
            var digest = BatchGatePolicy.MembershipDigest(parent.BaseSha, parent.Scope, members);
            var child = parent with
            {
                BatchId = Guid.NewGuid().ToString("N"),
                MembershipDigest = digest,
                Members = members,
                ParentBatchId = parent.BatchId,
            };
            store.CloseManifest(child);
            if (phase == BatchPhase.Red)
            {
                var runId = Guid.NewGuid().ToString("N");
                var evidence = Path.Combine(_workspace, runId + ".jsonl");
                File.WriteAllText(evidence, JsonSerializer.Serialize(Red(child.BaseSha)));
                BatchGateStates.Reach(store, new BatchGateState(child.BatchId, digest,
                    BatchPhase.Assembled, child.BaseSha, 1, _clock));
                store.RecordRun(new BatchGateRunRecord(runId, child.BatchId, digest,
                    child.BaseSha, child.BaseSha, child.Scope.GateProfile,
                    child.Scope.GateProfileDigest, "fixture", 1, ["echo test"], _clock, evidence));
                store.RecordVerdict(new BatchGateRunVerdict(runId, child.BatchId, digest,
                    child.BaseSha, child.Scope.GateProfileDigest, "red",
                    "DeterministicSuiteRed", evidence, _clock));
            }
            BatchGateStates.Reach(store, new BatchGateState(child.BatchId, digest, phase,
                phase == BatchPhase.Red ? child.BaseSha : null, 1, _clock));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Red_parent_is_paused_and_members_released_after_restart(bool childRunning)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var members = Enumerable.Range(1, 4)
            .Select(index => SeedMember(factory, $"DOC-RED-RESTART-{index}", $"docs/red-restart-{index}.md"))
            .ToArray();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var parent = ClosePendingBatch(factory);
        _gate.Batch = request => Green(request.ExpectedSha);
        BatchGateStates.Reach(store, new BatchGateState(parent.BatchId, parent.MembershipDigest,
            BatchPhase.Red, null, 1, _clock, "deterministic suite red"));
        if (childRunning)
        {
            var subset = parent.Members.Take(2).ToArray();
            var digest = BatchGatePolicy.MembershipDigest(parent.BaseSha, parent.Scope, subset);
            var child = parent with { BatchId = Guid.NewGuid().ToString("N"),
                MembershipDigest = digest, Members = subset, ParentBatchId = parent.BatchId,
                Diagnostic = true };
            store.CloseManifest(child);
            BatchGateStates.Reach(store, new BatchGateState(child.BatchId, digest,
                BatchPhase.Running, null, 1, _clock));
            // The abandoned child may already have cleared every parent's
            // ownership marker before the restarted host sees the red parent.
            foreach (var item in store.ListPending())
                BatchGateOwnershipStore.Write(item.JobFolderPath,
                    new BatchGateOwnership(item.ReviewAttemptId, item.Subject));
        }
        else
        {
            // The red verdict can be durable while the old process still
            // owns a two-minute coordinator lease. Its dead PID is reclaimable.
            var held = factory.Services.GetRequiredService<BatchGateLeaseService>()
                .TryAcquire(parent.Scope, "old-process")!;
            var path = Assert.Single(Directory.GetFiles(
                Path.Combine(_workspace, "batch-gate-leases"), "lease.json",
                SearchOption.AllDirectories));
            File.WriteAllText(path, JsonSerializer.Serialize(held with { ProcessId = int.MaxValue }));
        }

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 4);
        var guard = restarted.Services.GetRequiredService<BatchIsolationGuard>();
        var scanner = restarted.Services.GetRequiredService<TaskScannerService>();
        foreach (var member in members)
            Assert.Null(guard.Find(scanner.FindJob(member.Key, _watchPath)!));
        await restarted.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Equal(BatchPhase.Paused, store.LatestState(parent.BatchId).Phase);
        Assert.Equal("isolation interrupted", store.LatestState(parent.BatchId).Reason);
        if (childRunning)
            Assert.Equal(BatchPhase.Abandoned, store.LatestState(Assert.Single(
                store.ListManifests(), manifest => manifest.ParentBatchId == parent.BatchId).BatchId).Phase);
        foreach (var member in members)
        {
            Assert.NotEqual(parent.BatchId, Ownership(member.Key)?.BatchId);
            Assert.Null(guard.Find(scanner.FindJob(member.Key, _watchPath)!));
        }
    }

}

/// <summary>
/// Base checks of a red candidate, push markers, publication recovery,
/// superseded members, lost coordinator leases and emergency fallbacks.
/// </summary>
public sealed class BatchGatePilotRecoveryTests : BatchGatePilotServiceTests
{
    public BatchGatePilotRecoveryTests()
    {
        // Transition failures reopen real files; none simulates kernel or power loss.
        AgentStudio.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
    }

    [Fact]
    public async Task Broken_published_manifest_does_not_block_the_next_batch()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        SeedMember(factory, "DOC-BROKEN-RECOVERY", "docs/broken.md");
        await pilot.TickAsync(CancellationToken.None);
        var first = Assert.Single(store.ListManifests());
        AssertPhase(store, first.BatchId, BatchPhase.Published);
        var publication = store.ReadPublication(first.BatchId)!;
        var verdictPath = Path.Combine(store.BatchDirectory(first.BatchId), "runs",
            publication.BatchRunId + ".verdict.json");
        File.WriteAllText(verdictPath, "{}");

        var next = SeedMember(factory, "DOC-AFTER-BROKEN-RECOVERY", "docs/next.md");
        await pilot.TickAsync(CancellationToken.None);

        var second = Assert.Single(store.ListManifests(), manifest => manifest.BatchId != first.BatchId);
        AssertPhase(store, second.BatchId, BatchPhase.Published);
        AssertLane(next.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Verified_remote_publication_releases_member_when_local_checkout_is_dirty()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-LOCAL-SYNC", "docs/local-sync.md");
        var localBase = Git(_repo, "rev-parse", "develop").Trim();
        Git(_repo, "checkout", "-q", "develop");
        Directory.CreateDirectory(Path.Combine(_repo, "docs"));
        File.WriteAllText(Path.Combine(_repo, "docs", "local-sync.md"), "local untracked edit\n");
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Empty(store.ListPending());
        Assert.Equal(store.ReadPublication(manifest.BatchId)!.TestedCandidateSha, RemoteTip());
        Assert.Equal(localBase, Git(_repo, "rev-parse", "develop").Trim());
        Assert.Equal("local untracked edit\n",
            File.ReadAllText(Path.Combine(_repo, "docs", "local-sync.md")));
        var lag = factory.Services.GetRequiredService<AgentStudio.Git.GitService>()
            .GetDeveloperCheckoutStatus(_repo, "develop");
        Assert.Equal("behind", lag.Status);
        Assert.Equal(RemoteTip(), lag.PublishedSha);
        Assert.Equal(1, lag.Behind);
        Assert.Contains("local-sync.md", lag.Reason);
    }

    [Fact]
    public async Task Resumed_publication_releases_member_when_local_checkout_refuses_the_fast_forward()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-RESUME-DIRTY", "docs/resume-dirty.md");
        var localBase = Git(_repo, "rev-parse", "develop").Trim();
        Git(_repo, "checkout", "-q", "develop");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        string? blockedPath = null;
        _gate.Batch = request =>
        {
            var manifest = Assert.Single(store.ListManifests());
            blockedPath = Path.Combine(store.BatchDirectory(manifest.BatchId), "publication.json");
            Directory.CreateDirectory(blockedPath);
            return Green(request.ExpectedSha);
        };
        _gate.Fallback = request => Red(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        var closed = Assert.Single(store.ListManifests());
        AssertPhase(store, closed.BatchId, BatchPhase.Publishing);
        Directory.Delete(blockedPath!);
        Directory.CreateDirectory(Path.Combine(_repo, "docs"));
        File.WriteAllText(Path.Combine(_repo, "docs", "resume-dirty.md"), "local untracked edit\n");
        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 1);
        await restarted.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        var publication = store.ReadPublication(closed.BatchId);
        Assert.NotNull(publication);
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        AssertPhase(store, closed.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Empty(store.ListPending());
        Assert.Equal(localBase, Git(_repo, "rev-parse", "develop").Trim());
        Assert.Equal("local untracked edit\n",
            File.ReadAllText(Path.Combine(_repo, "docs", "resume-dirty.md")));
        var lag = restarted.Services.GetRequiredService<AgentStudio.Git.GitService>()
            .GetDeveloperCheckoutStatus(_repo, "develop");
        Assert.Equal("behind", lag.Status);
        Assert.Contains("resume-dirty.md", lag.Reason);
    }

    [Fact]
    public async Task Base_red_with_matching_failure_pauses_without_publication_or_validation()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>();
        settings.SetBuildProfile(ProjectName, new BuildProfile { BuildCmds = ["cd ."] });
        var member = SeedMember(factory, "DOC-BASE-RED", "docs/base-red.md");
        _gate.Batch = request =>
        {
            Assert.Null(request.JobId);
            return Red(request.ExpectedSha);
        };
        _gate.Base = request =>
        {
            Assert.Null(request.JobId);
            return Red(request.ExpectedSha);
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var validatedBefore = settings.Get(ProjectName).BuildProfile!.LastValidatedAt;

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        Assert.Equal("integration-branch-red",
            AssertPhase(store, manifest.BatchId, BatchPhase.Paused).Reason);
        AssertLane(member.Key, TaskStates.AutoReview);
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(1, _gate.BaseRuns);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        var run = Assert.Single(store.ListRuns(manifest.BatchId));
        Assert.Equal("pre-existing-base-red",
            store.ReadVerdict(manifest.BatchId, run.BatchRunId)!.Classification);
        Assert.Equal("fail", store.ReadVerdict(manifest.BatchId, run.BatchRunId)!.Outcome);
        Assert.Equal(validatedBefore, settings.Get(ProjectName).BuildProfile!.LastValidatedAt);
        Assert.NotNull(store.ReadBaseVerdict(ProjectName, manifest.BaseSha,
            manifest.Scope.GateProfileDigest));

        await pilot.TickAsync(CancellationToken.None);
        AssertPhase(store, manifest.BatchId, BatchPhase.Paused);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Single(store.ListPending());
        Assert.Single(store.ListManifests());
        Assert.Contains("integration-branch-red", JsonSerializer.Serialize(pilot.State(ProjectName)));
        using var state = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/state"));
        var shown = Assert.Single(state.RootElement.GetProperty("batches").EnumerateArray());
        Assert.Equal("integration-branch-red", shown.GetProperty("phaseReason").GetString());
        Assert.False(shown.GetProperty("baseVerdict").GetProperty("provisional").GetBoolean());
        Assert.Equal(1, pilot.Report(ProjectName).IntegrationBranchRedBatches);
        using var report = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/report"));
        Assert.Equal(1, report.RootElement.GetProperty("integrationBranchRedBatches").GetInt32());

        var previousBase = RemoteTip();
        Git(_repo, "checkout", "-q", "--detach", previousBase);
        File.WriteAllText(Path.Combine(_repo, "README.md"), "Base moved while red.\n");
        Git(_repo, "add", "README.md");
        Git(_repo, "commit", "-qm", "base move");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        _gate.Batch = request => Green(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        var retry = Assert.Single(store.ListManifests(), item => item.BatchId != manifest.BatchId);
        AssertPhase(store, retry.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
    }

    [Fact]
    public async Task Contended_base_red_is_rechecked_before_the_batch_can_pause()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        SeedMember(factory, "DOC-CONTENDED-BASE", "docs/contended-base.md");
        _gate.Batch = request => Red(request.ExpectedSha);
        _gate.Fallback = request => Red(request.ExpectedSha);
        _gate.Base = request => _gate.BaseRuns == 1
            ? Red(request.ExpectedSha) with { GateCollisionDetected = true }
            : Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        Assert.NotEqual("integration-branch-red", store.LatestState(manifest.BatchId).Reason);
        Assert.Equal(2, _gate.BaseRuns);
        Assert.Equal("pass", store.ReadBaseVerdict(ProjectName, manifest.BaseSha,
            manifest.Scope.GateProfileDigest)?.Outcome);
    }

    [Fact]
    public async Task Deterministic_red_with_flaky_quarantine_enters_isolation()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        SeedMember(factory, "DOC-MIXED-RED", "docs/mixed-red.md");
        _gate.Batch = request => Red(request.ExpectedSha) with
        {
            RetryPerformed = true,
            FlakyQuarantinedFailures = ["Product.Tests.Flaky"],
        };
        _gate.Fallback = request => Red(request.ExpectedSha);
        _gate.Base = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        Assert.NotEqual("re-run cleared requires a fresh gate verdict",
            store.LatestState(manifest.BatchId).Reason);
        Assert.Equal("deterministic-suite-red", store.ReadVerdict(manifest.BatchId,
            Assert.Single(store.ListRuns(manifest.BatchId)).BatchRunId)?.Classification);
    }

    [Fact]
    public async Task Distinct_base_and_candidate_test_failures_isolate_members()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        SeedMember(factory, "DOC-TEST-A", "docs/test-a.md");
        SeedMember(factory, "DOC-TEST-B", "docs/test-b.md");
        _gate.Batch = request => Red(request.ExpectedSha) with
        {
            Processes = [new BuildTestGateProcessEvidence
            {
                ExitCode = 1, StandardOutput = "  Failed Product.Tests.Member [1 ms]",
            }],
        };
        _gate.Fallback = request => Red(request.ExpectedSha);
        _gate.Base = request => Red(request.ExpectedSha) with
        {
            Processes = [new BuildTestGateProcessEvidence
            {
                ExitCode = 1, StandardOutput = "  Failed Product.Tests.Base [1 ms]",
            }],
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var primary = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        Assert.NotEqual("integration-branch-red", store.LatestState(primary.BatchId).Reason);
        Assert.Contains(store.ListManifests(), item => item.ParentBatchId == primary.BatchId);
    }

    [Fact]
    public async Task Legacy_cached_base_failure_uses_saved_test_names_for_isolation()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        SeedMember(factory, "DOC-LEGACY-BASE", "docs/legacy-base.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        var baseSha = RemoteTip();
        var evidence = Path.Combine(_workspace, "legacy-base.json");
        File.WriteAllText(evidence, JsonSerializer.Serialize(Red(baseSha) with
        {
            Processes = [new BuildTestGateProcessEvidence
            {
                ExitCode = 1, StandardOutput = "  Failed Product.Tests.Base [1 ms]",
            }],
        }));
        store.RecordBaseVerdict(new BatchGateBaseVerdict(ProjectName, baseSha,
            pending.Subject.GateProfileDigest, "fail", null, "legacy red", evidence, _clock));
        _gate.Batch = request => Red(request.ExpectedSha) with
        {
            Processes = [new BuildTestGateProcessEvidence
            {
                ExitCode = 1, StandardOutput = "  Failed Product.Tests.Member [1 ms]",
            }],
        };
        _gate.Fallback = request => Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);

        var primary = Assert.Single(store.ListManifests(), item => item.ParentBatchId is null);
        Assert.NotEqual("integration-branch-red", store.LatestState(primary.BatchId).Reason);
        Assert.Equal(0, _gate.BaseRuns);
    }

    [Fact]
    public async Task Base_red_with_different_failure_does_not_halve_members()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var first = SeedMember(factory, "DOC-BASE-RED-A", "docs/base-a.md");
        var second = SeedMember(factory, "DOC-BASE-RED-B", "docs/base-b.md");
        _gate.Batch = request => Red(request.ExpectedSha) with
        {
            Reason = "candidate failed at an earlier step",
        };
        _gate.Base = request => Red(request.ExpectedSha) with
        {
            Reason = "base failed at another step",
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        Assert.Equal("integration-branch-red",
            AssertPhase(store, manifest.BatchId, BatchPhase.Paused).Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(1, _gate.BaseRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Equal(2, store.ListPending().Count);
        AssertLane(first.Key, TaskStates.AutoReview);
        AssertLane(second.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Eject_from_red_base_hold_releases_only_requested_member()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var ejected = SeedMember(factory, "DOC-HELD-EJECT", "docs/held-eject.md");
        var retained = SeedMember(factory, "DOC-HELD-KEEP", "docs/held-keep.md");
        _gate.Batch = request => Red(request.ExpectedSha);
        _gate.Base = request => Red(request.ExpectedSha);
        _gate.Fallback = request => Red(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        await pilot.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Paused);

        Assert.True(pilot.RequestEject(ProjectName, ejected.Key));
        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(1, _gate.FallbackRuns);
        AssertLane(retained.Key, TaskStates.AutoReview);
        Assert.Equal(1, _gate.BatchRuns);
    }

    [Fact]
    public async Task Interrupted_ejected_fallback_keeps_eject_until_terminal_retry()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var ejected = SeedMember(factory, "DOC-EJECT-RETRY", "docs/eject-retry.md");
        _ = SeedMember(factory, "DOC-EJECT-KEEP", "docs/eject-keep.md");
        _gate.Batch = request => Red(request.ExpectedSha);
        _gate.Base = request => Red(request.ExpectedSha);
        _gate.Fallback = request => new BuildTestGateResult(BuildTestGateVerdict.Fail, null, 0,
            "", "Gate cancelled: shutdown.", false, false)
        {
            FailureKind = BuildTestGateFailureKind.Cancellation,
            CancellationReason = GateCancellationReasons.Shutdown,
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        await pilot.TickAsync(CancellationToken.None);

        Assert.True(pilot.RequestEject(ProjectName, ejected.Key));
        await pilot.TickAsync(CancellationToken.None);

        Assert.True(store.HasEject(ProjectName, ejected.Key));
        AssertLane(ejected.Key, TaskStates.AutoReview);
        Assert.Equal(1, _gate.FallbackRuns);

        _gate.Fallback = request => Red(request.ExpectedSha);
        await pilot.TickAsync(CancellationToken.None);
        Assert.False(store.HasEject(ProjectName, ejected.Key));
        AssertLane(ejected.Key, TaskStates.Escalated);
        Assert.Equal(2, _gate.FallbackRuns);
    }

    [Fact]
    public async Task Superseded_push_marker_uses_current_card_folder_and_does_not_hold_batch()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PUSH-SUPERSEDED", "docs/push-superseded.md");
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, member.Key);
        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>();
        pipeline.EnsureRun(folder, PipelineCatalogue.Standard, ProjectName, member.Key);
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            ApprovedIntegrationSha = RemoteTip(),
            StartedAt = _clock.UtcDateTime,
            CompletedAt = _clock.UtcDateTime,
        });
        var reservations = factory.Services
            .GetRequiredService<BatchIntegrationReservationService>();
        reservations.MarkPushPending(ProjectName, member.Key, member.ResultSha,
            Path.Combine(_workspace, "former-card-folder"), _repo, "develop", _watchPath);
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Null(reservations.GetWait(ProjectName));
        AssertPhase(factory.Services.GetRequiredService<BatchGateStore>(),
            Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
                .ListManifests()).BatchId, BatchPhase.Published);
    }

    [Fact]
    public async Task Terminal_non_fast_forward_push_does_not_hold_other_batches()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PUSH-BLOCKED", "docs/push-blocked.md");
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, member.Key);
        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>();
        pipeline.EnsureRun(folder, PipelineCatalogue.Standard, ProjectName, member.Key);
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            ApprovedIntegrationSha = member.ResultSha,
            StartedAt = _clock.UtcDateTime,
            CompletedAt = _clock.UtcDateTime,
        });
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "push-blocked",
            StartedAt = _clock.UtcDateTime,
            CompletedAt = _clock.UtcDateTime,
        });
        var reservations = factory.Services
            .GetRequiredService<BatchIntegrationReservationService>();
        reservations.MarkPushPending(ProjectName, member.Key, member.ResultSha,
            folder, _repo, "develop", _watchPath);
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.Null(reservations.GetWait(ProjectName));
        AssertPhase(factory.Services.GetRequiredService<BatchGateStore>(),
            Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
                .ListManifests()).BatchId, BatchPhase.Published);
    }

    [Fact]
    public async Task Disabled_code_gate_does_not_reconcile_or_fetch_pending_pushes()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        var reservations = factory.Services
            .GetRequiredService<BatchIntegrationReservationService>();
        reservations.MarkPushPending(ProjectName, "AGT-MISSING", "unpublished",
            repositoryPath: _repo, integrationBranch: "develop", watchPath: _watchPath);
        var fetchHead = Path.Combine(_repo, ".git", "FETCH_HEAD");
        if (File.Exists(fetchHead)) File.Delete(fetchHead);

        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        await pilot.TickAsync(CancellationToken.None);

        Assert.NotNull(reservations.GetWait(ProjectName));
        Assert.False(File.Exists(fetchHead));
        Assert.DoesNotContain("waiting on push", JsonSerializer.Serialize(pilot.State(ProjectName)));
    }

    [Fact]
    public void Old_blocked_push_row_does_not_clear_a_new_merge_marker()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PUSH-REINTEGRATED", "docs/reintegrated.md");
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, member.Key);
        var pipeline = factory.Services.GetRequiredService<PipelineExecutionLog>();
        pipeline.EnsureRun(folder, PipelineCatalogue.Standard, ProjectName, member.Key);
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "push-blocked",
            StartedAt = _clock.UtcDateTime,
            CompletedAt = _clock.UtcDateTime,
        });
        pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            ApprovedIntegrationSha = member.ResultSha,
            StartedAt = _clock.AddMinutes(1).UtcDateTime,
            CompletedAt = _clock.AddMinutes(1).UtcDateTime,
        });
        var marker = new PendingIntegrationPush(member.Key, member.ResultSha,
            folder, _repo, "develop", _watchPath, _clock);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        Assert.False(pilot.IsStalePush(ProjectName, marker,
            new Dictionary<(string Repo, string Branch), string?>(), CancellationToken.None));
    }

    [Fact]
    public async Task Publication_record_failure_after_remote_push_recovers_the_tested_batch()
    {
        var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-PUBLISH-RECOVER", "docs/publish-recover.md");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        string? blockedPath = null;
        _gate.Batch = request =>
        {
            var manifest = Assert.Single(store.ListManifests());
            blockedPath = Path.Combine(store.BatchDirectory(manifest.BatchId), "publication.json");
            Directory.CreateDirectory(blockedPath);
            return Green(request.ExpectedSha);
        };
        _gate.Fallback = request => Red(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        var closed = Assert.Single(store.ListManifests());
        Assert.NotEqual(closed.BaseSha, RemoteTip());
        Assert.Null(store.ReadPublication(closed.BatchId));
        var publishing = AssertPhase(store, closed.BatchId, BatchPhase.Publishing);
        Assert.NotNull(publishing.BatchRunId);
        Assert.True(publishing.RefMutationFence!.Value > 0);
        AssertLane(member.Key, TaskStates.AutoReview);

        Directory.Delete(blockedPath!);
        // A restart stops the first host: two live hosts would race their lane
        // moves on one workspace, each behind its own in-process lane mutex.
        factory.Dispose();
        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 1);
        await restarted.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        var publication = store.ReadPublication(closed.BatchId);
        Assert.NotNull(publication);
        Assert.Equal(publishing.RefMutationFence!.Value, publication.RefMutationFence);
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        AssertPhase(store, closed.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.NotNull(store.TryReadMember(closed.BatchId, member.Key, publication.BatchRunId));
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Empty(store.ListPending());
    }

    [Theory]
    [InlineData("before-push")]
    [InlineData("after-push")]
    [InlineData("before-receipt")]
    [InlineData("after-receipt")]
    [InlineData("before-first-move")]
    [InlineData("after-first-move")]
    [InlineData("after-second-move")]
    public async Task Publication_transition_crash_matrix_resumes_exact_sha_and_every_member(string crashPoint)
    {
        var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var first = SeedMember(factory, "DOC-PUBLICATION-STEP-A", "docs/publication-step-a.md");
        var second = SeedMember(factory, "DOC-PUBLICATION-STEP-B", "docs/publication-step-b.md");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        _gate.Batch = request => Green(request.ExpectedSha);
        var crashed = false;
        void Crash()
        {
            if (crashed) return;
            crashed = true;
            throw new IOException("Simulated publication process exit.");
        }
        if (crashPoint == "after-push") pilot.AfterRemotePushForTesting = Crash;
        if (crashPoint is "after-first-move" or "after-second-move")
            pilot.AfterMemberMoveForTesting = key =>
            {
                if (key == (crashPoint == "after-first-move" ? first.Key : second.Key)) Crash();
            };
        BatchGateDurableWrites.ObserverForTesting = (path, stage) =>
        {
            if (stage != BatchGateWriteStage.Completed || crashed) return;
            var file = Path.GetFileName(path);
            if (crashPoint == "before-push" && file == "push-intent.json"
                || crashPoint == "before-receipt" && file == "remote-verified.json"
                || crashPoint == "after-receipt" && file == "publication.json"
                || crashPoint == "before-first-move" && file.StartsWith("attributed-", StringComparison.Ordinal))
                Crash();
        };
        try
        {
            try
            {
                await pilot.TickAsync(CancellationToken.None);
                await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
            }
            catch (IOException) when (crashed) { }
        }
        finally
        {
            BatchGateDurableWrites.ObserverForTesting = null;
            factory.Dispose();
        }
        Assert.True(crashed);

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 2);
        var recovered = restarted.Services.GetRequiredService<BatchGatePilotService>();
        for (var tick = 0; tick < 3; tick++)
            await recovered.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        var publication = Assert.IsType<BatchGatePublication>(store.ReadPublication(manifest.BatchId));
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        AssertLane(first.Key, TaskStates.HumanReview);
        AssertLane(second.Key, TaskStates.HumanReview);
        foreach (var step in new[] { "publishing", "push-intent", "remote-verified",
                     "receipt", "published" })
            Assert.Equal(publication.TestedCandidateSha,
                store.ReadPublicationStep(manifest.BatchId, step)?.CandidateSha);
        foreach (var member in new[] { first, second })
        {
            var record = Assert.IsType<BatchGateMemberRecord>(
                store.TryReadMember(manifest.BatchId, member.Key, publication.BatchRunId));
            Assert.Equal(publication.TestedCandidateSha, record.TestedCandidateSha);
            Assert.Equal(publication.TestedCandidateSha,
                store.ReadPublicationStep(manifest.BatchId, "released", member.Key)?.CandidateSha);
        }
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Ambiguous_remote_after_push_holds_all_members_without_another_sha_verdict()
    {
        var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var first = SeedMember(factory, "DOC-AMBIGUOUS-A", "docs/ambiguous-a.md");
        var second = SeedMember(factory, "DOC-AMBIGUOUS-B", "docs/ambiguous-b.md");
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        _gate.Batch = request => Green(request.ExpectedSha);
        pilot.AfterRemotePushForTesting = () => throw new IOException("Process stopped after remote push.");
        try
        {
            await pilot.TickAsync(CancellationToken.None);
            await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
        }
        catch (IOException) { }
        var manifest = Assert.Single(store.ListManifests());
        Assert.Null(store.ReadPublication(manifest.BatchId));
        AssertPhase(store, manifest.BatchId, BatchPhase.Publishing);
        Git(_repo, "fetch", "-q", "origin");
        AdvanceOriginDevelop("docs/another-remote-writer.md");
        factory.Dispose();

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 2);
        await restarted.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);
        var held = AssertPhase(store, manifest.BatchId, BatchPhase.Publishing);
        Assert.Equal("publication-remote-proof-ambiguous", held.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        AssertLane(first.Key, TaskStates.AutoReview);
        AssertLane(second.Key, TaskStates.AutoReview);
        Assert.Null(store.TryReadMember(manifest.BatchId, first.Key, held.BatchRunId!));
        Assert.Null(store.TryReadMember(manifest.BatchId, second.Key, held.BatchRunId!));
        Assert.Equal(0, _gate.FallbackRuns);
    }

    [Fact]
    public void Remote_cas_refuses_a_lost_host_fence_at_the_push_boundary()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var baseSha = RemoteTip();
        var member = SeedMember(factory, "DOC-FENCE-BOUNDARY", "docs/fence-boundary.md");
        var git = factory.Services.GetRequiredService<AgentStudio.Git.GitService>();
        var result = git.PublishBatchCandidate(_repo, "develop", baseSha,
            member.ResultSha, CancellationToken.None, mutationFenceCurrent: () => false);

        Assert.False(result.Success);
        Assert.Equal("lease-lost", result.Status);
        Assert.Equal(baseSha, RemoteTip());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unattributable_member_leaves_through_containment_after_batch_or_publication_recovery(
        bool interruptedPublication)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var contained = SeedMember(factory, "DOC-RESTART-CONTAINED", "docs/restart-contained.md",
            settleReview: false);
        var admitted = SeedMember(factory, "DOC-RESTART-ADMITTED", "docs/restart-admitted.md",
            parentSha: contained.ResultSha);
        // Both deliveries are absent from develop at formation. The first
        // replay advances the candidate past the second member's result SHA,
        // so assembly must eject that member as unattributable.
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var settled = Settle(factory, contained, ReviewTerminalOutcome.Pass);
        var task = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(contained.Key, _watchPath)!;
        await factory.Services.GetRequiredService<BatchGatePilotService>().EnqueueAsync(task,
            settled, authority.GetRun(contained.RunAttemptId)!, _clock, CancellationToken.None);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        string? blockedPath = null;
        _gate.Batch = request =>
        {
            if (interruptedPublication)
            {
                var manifest = Assert.Single(store.ListManifests());
                blockedPath = Path.Combine(store.BatchDirectory(manifest.BatchId), "publication.json");
                Directory.CreateDirectory(blockedPath);
            }
            return Green(request.ExpectedSha);
        };
        _gate.Fallback = _ => throw new InvalidOperationException("Contained member ran a per-task gate.");

        // With an interrupted publication, the process stops after the remote
        // push and before it schedules the ejected member's fallback.
        var closed = ClosePendingBatch(factory);
        await pilot.TickAsync(CancellationToken.None);

        Assert.Equal(2, closed.Members.Count);
        Assert.Equal("unattributable", store.ReadReplay(closed.BatchId, contained.Key).Outcome);
        if (interruptedPublication)
        {
            AssertPhase(store, closed.BatchId, BatchPhase.Publishing);
            Assert.Equal(0, _gate.FallbackRuns);
            Assert.False(Ownership(contained.Key)?.FallbackGateActive ?? false);
            AssertLane(contained.Key, TaskStates.AutoReview);

            Directory.Delete(blockedPath!);
            factory.Dispose();
            using var restarted = BuildFactory();
            _ = restarted.CreateClient();
            EnableBatchGate(restarted, closeSize: 2);
            await restarted.Services.GetRequiredService<BatchGatePilotService>()
                .TickAsync(CancellationToken.None);
        }

        AssertPhase(store, closed.BatchId, BatchPhase.Published);
        AssertLane(admitted.Key, TaskStates.HumanReview);
        Assert.Equal(1, _gate.BatchRuns);
        Assert.Equal(Assert.Single(store.ListRuns(closed.BatchId)).CandidateSha, RemoteTip());
        var completed = Path.Combine(_watchPath, TaskStates.HumanReview, contained.Key);
        Assert.Equal(0, _gate.FallbackRuns);
        Assert.Equal(RemoteTip(), BatchGateOwnershipStore.Read(completed)?.ContainedInSha);
        Assert.True(BatchGateOwnershipStore.Read(completed)?.FallbackIntegrated);
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public async Task Member_superseded_during_the_gate_discards_the_verdict_and_publishes_nothing()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var superseded = SeedMember(factory, "DOC-RUN-1", "docs/run-one.md");
        var survivor = SeedMember(factory, "DOC-RUN-2", "docs/run-two.md");
        var baseTip = RemoteTip();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        _gate.Batch = request =>
        {
            // A reissue while the suite runs makes the frozen member stale.
            Supersede(authority, superseded.Key);
            return Green(request.ExpectedSha);
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();

        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal("superseded during gate", state.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(superseded.Key));
        Assert.Null(Ownership(survivor.Key)?.BatchId);
        var pending = Assert.Single(store.ListPending());
        Assert.Equal(survivor.Key, pending.Subject.TaskKey);
        AssertLane(survivor.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Member_superseded_after_the_green_verdict_blocks_publication()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-GREEN-STALE", "docs/green-stale.md");
        var baseTip = RemoteTip();
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var refLeases = factory.Services.GetRequiredService<RefMutationLeaseService>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();

        // Holding the shared ref-mutation lease parks the pilot between its
        // green verdict and the publish decision.
        Task tick;
        using (await refLeases.AcquireAsync(ProjectName, _repo, "develop", CancellationToken.None))
        {
            tick = pilot.TickAsync(CancellationToken.None);
            await WaitForAsync(() => store.ListManifests() is [var formed]
                && Directory.Exists(Path.Combine(store.BatchDirectory(formed.BatchId), "state"))
                && store.LatestState(formed.BatchId).Phase == BatchPhase.Green);
            Supersede(authority, member.Key);
        }
        await tick;

        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(nameof(BatchPublishDecision.Superseded), state.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(member.Key));
        Assert.Empty(store.ListPending());
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Coordinator_lease_lost_during_the_run_forbids_publication()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-LEASE", "docs/lease.md");
        var baseTip = RemoteTip();
        var leases = factory.Services.GetRequiredService<BatchGateLeaseService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        BatchCoordinatorLease? intruder = null;
        _gate.Batch = request =>
        {
            // The grant expires and another coordinator takes the scope.
            _clock = _clock.AddMinutes(3);
            intruder = leases.TryAcquire(Assert.Single(store.ListManifests()).Scope, "intruder");
            return Green(request.ExpectedSha);
        };
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();

        await pilot.TickAsync(CancellationToken.None);

        Assert.NotNull(intruder);
        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(nameof(BatchPublishDecision.LeaseLost), state.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(member.Key)?.BatchId);
        Assert.Equal(member.Key, Assert.Single(store.ListPending()).Subject.TaskKey);
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Coordinator_lease_lost_by_the_heartbeat_mid_gate_abandons_the_batch_without_ending_the_tick()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-HEARTBEAT", "docs/heartbeat.md");
        var baseTip = RemoteTip();
        var leases = factory.Services.GetRequiredService<BatchGateLeaseService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.HeartbeatInterval = TimeSpan.FromMilliseconds(50);
        BatchCoordinatorLease? intruder = null;
        _gate.BatchAsync = async (_, ct) =>
        {
            // The grant expires and another coordinator takes the scope while
            // the suite still runs; only the heartbeat can notice.
            _clock = _clock.AddMinutes(3);
            var scope = Assert.Single(store.ListManifests()).Scope;
            // The 50 ms heartbeat briefly holds the scope's lock file, and
            // contention throws IOException; callers retry. The pause ignores
            // ct because the heartbeat cancels it once it sees the lost lease.
            for (var attempt = 0; intruder is null && attempt < 200; attempt++)
            {
                try { intruder = leases.TryAcquire(scope, "intruder"); }
                catch (IOException) { await Task.Delay(10, CancellationToken.None); }
            }
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("The lost lease did not stop the gate.");
        };

        await pilot.TickAsync(CancellationToken.None);

        Assert.NotNull(intruder);
        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal("coordinator lease lost during the gate", state.Reason);
        Assert.Null(store.ReadPublication(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(member.Key)?.BatchId);
        Assert.Equal(member.Key, Assert.Single(store.ListPending()).Subject.TaskKey);
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Member_superseded_before_the_suite_starts_is_ejected_and_no_gate_runs()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var superseded = SeedMember(factory, "DOC-EARLY-1", "docs/early-one.md");
        var survivor = SeedMember(factory, "DOC-EARLY-2", "docs/early-two.md");
        var baseTip = RemoteTip();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        _gate.Batch = _ => throw new InvalidOperationException("A stale manifest reached the suite.");
        using var ready = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        pilot.AfterAssemblyForTesting = () =>
        {
            ready.Set();
            Assert.True(go.Wait(TimeSpan.FromMinutes(2)), "The supersession was not released.");
        };

        var tick = Task.Run(() => pilot.TickAsync(CancellationToken.None));
        try
        {
            await WaitForAsync(() => ready.IsSet);
            Supersede(authority, superseded.Key);
        }
        finally
        {
            go.Set();
        }
        await tick;

        var manifest = Assert.Single(store.ListManifests());
        var state = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal("superseded after replay", state.Reason);
        Assert.Equal(0, _gate.BatchRuns);
        Assert.Empty(store.ListRuns(manifest.BatchId));
        Assert.Equal(baseTip, RemoteTip());
        Assert.Null(Ownership(superseded.Key));
        Assert.Null(Ownership(survivor.Key)?.BatchId);
        Assert.Equal(survivor.Key, Assert.Single(store.ListPending()).Subject.TaskKey);
        AssertLane(survivor.Key, TaskStates.AutoReview);
    }

    [Fact]
    public async Task Member_superseded_after_verified_publication_keeps_history_and_never_transfers_the_verdict()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-AFTER", "docs/after.md");
        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        await pilot.TickAsync(CancellationToken.None);
        var manifest = Assert.Single(store.ListManifests());
        var publication = store.ReadPublication(manifest.BatchId)!;
        var frozen = Assert.Single(manifest.Members);

        Supersede(authority, member.Key);
        await pilot.TickAsync(CancellationToken.None);

        // The published history stays exactly as verified.
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        Assert.Equal(publication.TestedCandidateSha, RemoteTip());
        Assert.Equal(1, _gate.BatchRuns);
        var record = store.TryReadMember(manifest.BatchId, member.Key, publication.BatchRunId)!;
        Assert.Equal(member.RunAttemptId, record.RunAttempt);
        // The newer attempt cannot reuse the old generation's gate result.
        var newer = authority.GetTaskProjection(member.Key).CurrentRunAttempt!;
        Assert.NotEqual(member.RunAttemptId, newer.AttemptId);
        var release = store.CheckRelease(frozen with
        {
            RunAttempt = newer.AttemptId,
            FencingToken = newer.LastFence,
            DeliveryEpoch = newer.AuthorityEpoch,
            CurrentGeneration = true,
        }, manifest.BatchId, publication.BatchRunId);
        Assert.False(release.Allowed);
        Assert.Equal("batch-gate-evidence-missing", release.FailureCode);
    }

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
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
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
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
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

    [Fact]
    public async Task Batch_deferred_settlement_journals_no_delivery_so_recovery_leaves_the_member_to_the_batch()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", ReviewRunnerId);
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-SETTLE", "docs/pilot.md", settleReview: false);
        await RegisterReviewExecutorAsync(http);
        var claimed = await http.PostAsJsonAsync(
            $"/api/v1/runners/{ReviewRunnerId}/review-claims",
            new Contract.ReviewClaimRequest(ReviewRunnerId, ReviewInstance, 300, AvailableSlots: 1));
        claimed.EnsureSuccessStatusCode();
        var claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        Assert.Equal(member.ReviewAttemptId, claim.Attempt!.AttemptId);

        var response = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt.AttemptId}/report",
            PassingReport(claim, "batch-doc-settle-pass"));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        var pending = Assert.Single(factory.Services.GetRequiredService<BatchGateStore>().ListPending());
        Assert.Equal(member.ReviewAttemptId, pending.ReviewAttemptId);
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, member.Key);
        var entry = RemoteReviewSettlementJournal.Read(folder, member.ReviewAttemptId).Entry;
        Assert.NotNull(entry);
        Assert.Null(entry!.Delivery);
        Assert.True(RemoteReviewSettlementPolicy.IsBatchDeferredPass(entry));

        // A restart replays the journal: neither the reconciler nor Auto Review
        // resume may integrate the member or settle it as a failed delivery gate.
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        var task = scanner.FindJob(member.Key, _watchPath)!;
        var resume = factory.Services.GetRequiredService<AutoReviewDeliveryResumeService>();
        var reconciler = new RemoteReviewSettlementReconciler(scanner,
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            new RemoteReviewEvidenceProjectionQueue(), resume,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RemoteReviewSettlementReconciler>.Instance);
        Assert.NotEqual(RemoteReviewSettlementReconcileStatus.Repair, reconciler.Reconcile(task));
        Assert.Null(RemoteDeliverySettlementStore.Read(folder));
        var resumed = await resume.ResumeAsync(task, "test");
        Assert.Equal(AutoReviewResumeAction.None, resumed.Action);
        AssertLane(member.Key, TaskStates.AutoReview);
    }

    [Fact]
    [Trait("Category", "ReviewBase")]
    public async Task Batch_deferred_actionable_concern_waits_for_a_fix_before_admission()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", ReviewRunnerId);
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-CONCERN", "docs/concern.md", settleReview: false);
        await RegisterReviewExecutorAsync(http);
        var claimed = await http.PostAsJsonAsync(
            $"/api/v1/runners/{ReviewRunnerId}/review-claims",
            new Contract.ReviewClaimRequest(ReviewRunnerId, ReviewInstance, 300, AvailableSlots: 1));
        claimed.EnsureSuccessStatusCode();
        var claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        var passing = PassingReport(claim, "batch-concern");
        // The planned requirement-fit verdict stays: without it the report
        // settles as review infrastructure, not as a concern round (AGT-4691).
        var report = passing with
        {
            Verdicts = [.. passing.Verdicts, new Contract.ReviewVerdictDto("code-quality", "concerns", "RemoteAspectVerdict",
                "docs/concern.md omits the required retry behavior.", "docs/concern.md",
                "Describe how retry errors are handled.")],
        };

        var response = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt!.AttemptId}/report", report);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Empty(factory.Services.GetRequiredService<BatchGateStore>().ListPending());
        AssertLane(member.Key, TaskStates.Ready);
        var folder = Path.Combine(_watchPath, TaskStates.Ready, member.Key);
        var round = Assert.IsType<ReviewConcernRoundLedger>(ReviewConcernRoundStore.Read(folder));
        Assert.Equal(1, round.Used);
        Assert.True(round.StillOpen);
        var followUp = await File.ReadAllTextAsync(Path.Combine(folder, "orchestrator-follow-up.md"));
        Assert.Contains("docs/concern.md omits the required retry behavior.", followUp);
        Assert.Contains("Describe how retry errors are handled.", followUp);
    }

    [Fact]
    public async Task Deferred_review_with_a_base_branch_defect_still_enters_the_batch()
    {
        using var factory = BuildFactory();
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Client-Id", ReviewRunnerId);
        EnableBatchGate(factory, closeSize: 1);
        var member = SeedMember(factory, "DOC-BASE-DEFECT", "docs/base-defect.md",
            settleReview: false);
        await RegisterReviewExecutorAsync(http);
        var claimed = await http.PostAsJsonAsync(
            $"/api/v1/runners/{ReviewRunnerId}/review-claims",
            new Contract.ReviewClaimRequest(ReviewRunnerId, ReviewInstance, 300, AvailableSlots: 1));
        claimed.EnsureSuccessStatusCode();
        var claim = (await claimed.Content.ReadFromJsonAsync<Contract.ReviewClaimResponse>())!;
        var report = PassingReport(claim, "batch-base-defect") with
        {
            Outcome = "IntegrationBranchDefect",
        };

        var response = await http.PostAsJsonAsync(
            $"/api/v1/reviews/attempts/{claim.Attempt!.AttemptId}/report", report);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(member.ReviewAttemptId,
            Assert.Single(factory.Services.GetRequiredService<BatchGateStore>().ListPending()).ReviewAttemptId);
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, member.Key);
        var entry = RemoteReviewSettlementJournal.Read(folder, member.ReviewAttemptId).Entry;
        Assert.NotNull(entry);
        Assert.Null(entry!.Delivery);
        Assert.True(RemoteReviewSettlementPolicy.IsBatchDeferredPass(entry));
        AssertLane(member.Key, TaskStates.AutoReview);

        _gate.Batch = request => Green(request.ExpectedSha);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        await pilot.TickAsync(CancellationToken.None);

        var manifest = Assert.Single(store.ListManifests());
        AssertPhase(store, manifest.BatchId, BatchPhase.Published);
        AssertLane(member.Key, TaskStates.HumanReview);
        Assert.Empty(store.ListPending());
    }

    [Fact]
    public void Enqueue_admits_a_card_whose_slug_id_differs_from_its_reference_key()
    {
        // Production cards live in tasks/<bucket>/<KEY> with a slug id in
        // task.json, while the attempt authority is keyed by the reference key.
        // Looking the card up by its slug found no current attempts, and every
        // passed deferred review failed admission as SupersededGeneration.
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-SLUG", "docs/slug.md", settleReview: false);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claimed = authority.ClaimReview(member.ReviewAttemptId, "review-executor", "review-host", 600,
            "claim-" + member.Key);
        Assert.True(claimed.Accepted, claimed.Message);
        var passed = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(member.ReviewAttemptId, claimed.ReviewAttempt!.LastFence,
                claimed.ReviewAttempt.AuthorityEpoch, "pass-" + member.Key),
            member.ResultSha, ReviewTerminalOutcome.Pass));
        Assert.True(passed.Accepted, passed.Message);
        var seeded = factory.Services.GetRequiredService<TaskScannerService>().FindJob(member.Key, _watchPath)!;
        var flatLayoutCard = seeded with { Id = "doc-slug-documents-the-pilot", Key = member.Key };

        var pending = factory.Services.GetRequiredService<BatchGatePilotService>()
            .EnqueueAsync(flatLayoutCard, passed.ReviewAttempt!,
                authority.GetRun(member.RunAttemptId)!, _clock, CancellationToken.None)
            .GetAwaiter().GetResult();

        Assert.Equal(member.Key, pending.Subject.TaskKey);
        Assert.True(pending.Subject.CurrentGeneration);
        Assert.Equal(member.Key, Assert.Single(factory.Services.GetRequiredService<BatchGateStore>()
            .ListPending()).Subject.TaskKey);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Snapshot_excludes_pending_continuations_before_reading_the_delivery_diff()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var waiting = SeedMember(factory, "DOC-INTENT-WAITING", "docs/waiting.md");
        var upcoming = SeedMember(factory, "DOC-INTENT-UPCOMING", "docs/upcoming.md",
            settleReview: false);
        SaveContinuation(factory, waiting);
        SaveContinuation(factory, upcoming);
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var builder = Builder(factory);

        var snapshot = builder.Build(ProjectName, "develop", store.ListPending(),
            new BatchGateFormationOptions(), _clock);

        Assert.Empty(snapshot.Waiting);
        Assert.Empty(snapshot.Upcoming);
        Assert.Equal(0, builder.DiffReadCount);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public void Snapshot_excludes_a_superseded_review_subject(bool settledReview)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-SUBJECT", "docs/subject.md",
            settleReview: settledReview);
        ReplaceDelivery(factory, member);
        var builder = Builder(factory);

        var snapshot = builder.Build(ProjectName, "develop",
            factory.Services.GetRequiredService<BatchGateStore>().ListPending(),
            Settings(factory), _clock);

        Assert.Empty(snapshot.Waiting);
        Assert.Empty(snapshot.Upcoming);
        Assert.Equal(0, builder.DiffReadCount);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Snapshot_excludes_the_old_delivery_when_a_continuation_is_queued_in_progress()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-PROGRESS", "docs/progress.md");
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var task = scanner.FindJob(member.Key, _watchPath)!;
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, member.Key);
        Directory.Move(task.FolderPath, progressFolder);
        var taskPath = Path.Combine(progressFolder, "task.json");
        var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(taskPath))!;
        document["state"] = TaskStates.Progress;
        File.WriteAllText(taskPath, document.ToJsonString());
        scanner.InvalidateCache();
        Assert.Equal(TaskStates.Progress, scanner.FindJob(member.Key, _watchPath)!.State);

        var snapshot = BuildSnapshot(factory);

        Assert.Empty(snapshot.Waiting);
        Assert.DoesNotContain(snapshot.Upcoming, card => card.Stage == "review");
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void Formed_batch_removal_replans_survivors_or_dissolves_below_minimum(
        int size, bool supersededReview)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: size);
        var members = Enumerable.Range(0, size).Select(index =>
            SeedMember(factory, $"DOC-REPLAN-{index}", $"docs/replan-{index}.md")).ToArray();
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var manifest = ClosePendingBatch(factory);
        if (supersededReview) ReplaceDelivery(factory, members[0]);
        else SaveContinuation(factory, members[0]);

        factory.Services.GetRequiredService<BatchGatePilotService>().ReconcileFormedBatches();

        var retired = AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Equal(_clock, retired.RecordedAtUtc);
        Assert.Contains(members[0].Key + ": " + (supersededReview
            ? "review-subject-mismatch" : "pending-continue-intent"), retired.Reason);
        Assert.Empty(store.ListRecoverableManifests());
        Assert.Empty(store.ListRuns(manifest.BatchId));
        Assert.All(members, member => Assert.Null(Ownership(member.Key)?.BatchId));
        var snapshot = BuildSnapshot(factory) with { CloseNow = true };
        Assert.Equal(size - 1, snapshot.Waiting.Count);
        var plan = BatchGateLookAheadPlanner.Plan(snapshot);
        Assert.Equal(size == 2 ? "per-task" : "close", plan.Decision);
        Assert.Equal(members.Skip(1).Select(member => member.Key), plan.ProposedMembers);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Formed_batch_release_failure_retries_remaining_ownership_after_restart()
    {
        BatchGateManifest manifest;
        SeededMember[] members;
        using (var factory = BuildFactory())
        {
            _ = factory.CreateClient();
            EnableBatchGate(factory, closeSize: 3);
            members = Enumerable.Range(0, 3).Select(index =>
                SeedMember(factory, $"DOC-RELEASE-{index}", $"docs/release-{index}.md"))
                .ToArray();
            var store = factory.Services.GetRequiredService<BatchGateStore>();
            manifest = ClosePendingBatch(factory);
            SaveContinuation(factory, members[0]);
            var survivorFolder = Path.Combine(_watchPath, TaskStates.AutoReview, members[1].Key);
            var lockPath = Path.Combine(TaskPaths.LogsDir(survivorFolder),
                "batch-gate-ownership.lock");
            using (var blockedWrite = new FileStream(lockPath, FileMode.OpenOrCreate,
                       FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => factory.Services
                    .GetRequiredService<BatchGatePilotService>().ReconcileFormedBatches());
            }

            AssertPhase(store, manifest.BatchId, BatchPhase.Formed);
            Assert.Null(Ownership(members[0].Key)?.BatchId);
            Assert.Equal(manifest.BatchId, Ownership(members[1].Key)?.BatchId);
            Assert.Contains(store.ListRecoverableManifests(), item => item.BatchId == manifest.BatchId);
        }

        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        restarted.Services.GetRequiredService<BatchGatePilotService>().ReconcileFormedBatches();

        var recoveredStore = restarted.Services.GetRequiredService<BatchGateStore>();
        var retired = AssertPhase(recoveredStore, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Contains(members[0].Key + ": pending-continue-intent", retired.Reason);
        Assert.All(members, member => Assert.Null(Ownership(member.Key)?.BatchId));
        var snapshot = BuildSnapshot(restarted) with { CloseNow = true };
        Assert.Equal(members.Skip(1).Select(member => member.Key),
            BatchGateLookAheadPlanner.Plan(snapshot).ProposedMembers);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public void Running_batch_is_untouched_by_eligibility_reconciliation(bool supersededReview)
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var member = SeedMember(factory, "DOC-RUNNING-A", "docs/running-a.md");
        SeedMember(factory, "DOC-RUNNING-B", "docs/running-b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var manifest = ClosePendingBatch(factory);
        var running = new BatchGateState(manifest.BatchId, manifest.MembershipDigest,
            BatchPhase.Running, member.ResultSha, 1, _clock);
        BatchGateStates.Reach(store, running);
        if (supersededReview) ReplaceDelivery(factory, member);
        else SaveContinuation(factory, member);

        factory.Services.GetRequiredService<BatchGatePilotService>().ReconcileFormedBatches();

        Assert.Equal(running, store.LatestState(manifest.BatchId));
        Assert.Equal(manifest.BatchId, Ownership(member.Key)?.BatchId);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Tick_replans_a_formed_batch_before_starting_its_gate()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 3);
        var removed = SeedMember(factory, "DOC-TICK-REMOVE", "docs/remove.md");
        SeedMember(factory, "DOC-TICK-A", "docs/a.md");
        SeedMember(factory, "DOC-TICK-B", "docs/b.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var manifest = ClosePendingBatch(factory);
        SaveContinuation(factory, removed);
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        pilot.RequestCloseNow(ProjectName);
        _gate.Batch = request => Green(request.ExpectedSha);

        await pilot.TickAsync(CancellationToken.None);

        AssertPhase(store, manifest.BatchId, BatchPhase.Abandoned);
        Assert.Empty(store.ListRuns(manifest.BatchId));
        var successor = Assert.Single(store.ListManifests(), item => item.BatchId != manifest.BatchId);
        Assert.DoesNotContain(successor.Members, member => member.TaskKey == removed.Key);
        Assert.Equal(2, successor.Members.Count);
        AssertPhase(store, successor.BatchId, BatchPhase.Published);
        AssertLane(removed.Key, TaskStates.AutoReview);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void New_delivery_returns_to_planning_after_its_review_passes()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2);
        var old = SeedMember(factory, "DOC-RETURN", "docs/old.md");
        SaveContinuation(factory, old);
        Assert.Empty(BuildSnapshot(factory).Waiting);
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        File.Delete(Path.Combine(scanner.FindJob(old.Key, _watchPath)!.FolderPath, "pending-intent.json"));
        var replacement = SeedMember(factory, old.Key, "docs/new.md",
            settleReview: false, parentSha: old.ResultSha, generation: "-replacement");
        Assert.Empty(BuildSnapshot(factory).Waiting);
        var passed = Settle(factory, replacement, ReviewTerminalOutcome.Pass);
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        factory.Services.GetRequiredService<BatchGatePilotService>()
            .EnqueueAsync(scanner.FindJob(old.Key, _watchPath)!, passed,
                authority.GetRun(replacement.RunAttemptId)!, _clock, CancellationToken.None)
            .GetAwaiter().GetResult();

        Assert.Equal(old.Key, Assert.Single(BuildSnapshot(factory).Waiting).TaskKey);
    }
}

public sealed class BatchGateInfrastructureRetryTests : BatchGatePilotServiceTests
{
    [Fact]
    public async Task Per_task_fallback_interrupted_past_its_start_budget_escalates_as_gate_infra()
    {
        using var factory = BuildFactory();
        _ = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-BUDGET", "docs/budget.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        BatchGateOwnershipStore.Write(Path.Combine(_watchPath, TaskStates.AutoReview, member.Key),
            new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                FallbackGateActive: true,
                FallbackGateStarts: BatchGatePilotService.FallbackGateStartBudget));
        _gate.Fallback = request => Green(request.ExpectedSha);

        await factory.Services.GetRequiredService<BatchGatePilotService>()
            .TickAsync(CancellationToken.None);

        Assert.Equal(0, _gate.FallbackRuns);
        AssertLane(member.Key, TaskStates.Escalated);
        var parked = factory.Services.GetRequiredService<TaskScannerService>()
            .FindJob(member.Key, _watchPath)!.ParkedBlocker;
        Assert.Equal(HumanReviewEscalationCategories.GateInfrastructure, parked?.BlockerType);
        Assert.Contains("retry the gate", parked?.Reason);
        Assert.Null(Ownership(member.Key));
        Assert.Empty(store.ListPending());

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>();
        settings.SetBatchGate(ProjectName, Settings(factory) with { Enabled = false });
        var disabledRetry = await client.PostAsync(
            $"/api/projects/{ProjectName}/batch-gate/infrastructure/{member.Key}/retry", null);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, disabledRetry.StatusCode);
        Assert.Contains("Re-enable batch verification", await disabledRetry.Content.ReadAsStringAsync());
        AssertLane(member.Key, TaskStates.Escalated);
        Assert.Empty(store.ListPending());
        settings.SetBatchGate(ProjectName, Settings(factory) with { Enabled = true });
        var retry = await client.PostAsync(
            $"/api/projects/{ProjectName}/batch-gate/infrastructure/{member.Key}/retry", null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, retry.StatusCode);
        var requested = await retry.Content.ReadFromJsonAsync<BatchGateInfrastructureRetry>();
        Assert.NotNull(requested);
        Assert.Equal("pending", requested.Status);
        var duplicate = await client.PostAsync(
            $"/api/projects/{ProjectName}/batch-gate/infrastructure/{member.Key}/retry", null);
        Assert.Equal(requested.RequestId,
            (await duplicate.Content.ReadFromJsonAsync<BatchGateInfrastructureRetry>())!.RequestId);
        AssertLane(member.Key, TaskStates.Escalated);
        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);
        Assert.Equal("applied", store.ReadInfrastructureRetry(ProjectName, pending.ReviewAttemptId)?.Status);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, member.Key)));
    }

    [Fact]
    public async Task Infrastructure_retry_answers_while_tick_is_held_and_records_later_refusal()
    {
        using var factory = BuildFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        EnableBatchGate(factory, closeSize: 4);
        var member = SeedMember(factory, "DOC-HELD-RETRY", "docs/held-retry.md");
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = Assert.Single(store.ListPending());
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        BatchGateOwnershipStore.Write(Path.Combine(_watchPath, TaskStates.AutoReview, member.Key),
            new BatchGateOwnership(pending.ReviewAttemptId, pending.Subject,
                FallbackGateActive: true,
                FallbackGateStarts: BatchGatePilotService.FallbackGateStartBudget));
        await pilot.TickAsync(CancellationToken.None);
        AssertLane(member.Key, TaskStates.Escalated);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pilot.DuringTickForTesting = async () => { entered.SetResult(); await release.Task; };
        var heldTick = pilot.TickAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var response = await client.PostAsync(
                $"/api/projects/{ProjectName}/batch-gate/infrastructure/{member.Key}/retry", null)
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
            var request = (await response.Content.ReadFromJsonAsync<BatchGateInfrastructureRetry>())!;
            Assert.Equal("pending", request.Status);
            Assert.Equal(request.RequestId, store.ReadInfrastructureRetry(ProjectName, pending.ReviewAttemptId)?.RequestId);
            Assert.Contains(request.RequestId, JsonSerializer.Serialize(pilot.State(ProjectName)));
            var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>();
            settings.SetBatchGate(ProjectName, Settings(factory) with { Enabled = false });
        }
        finally { release.SetResult(); }
        await heldTick;
        var refused = store.ReadInfrastructureRetry(ProjectName, pending.ReviewAttemptId);
        Assert.Equal("refused", refused?.Status);
        Assert.Contains("disabled", refused?.Reason);
        AssertLane(member.Key, TaskStates.Escalated);
        var settingsAfterRefusal = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>();
        settingsAfterRefusal.SetBatchGate(ProjectName, Settings(factory) with { Enabled = true });
        var repeated = await client.PostAsync(
            $"/api/projects/{ProjectName}/batch-gate/infrastructure/{member.Key}/retry", null);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, repeated.StatusCode);
        var nextRequest = (await repeated.Content.ReadFromJsonAsync<BatchGateInfrastructureRetry>())!;
        Assert.Equal("pending", nextRequest.Status);
        Assert.NotEqual(refused?.RequestId, nextRequest.RequestId);
    }

}

public abstract partial class BatchGatePilotServiceTests
{
    private protected BatchGateManifest ClosePendingBatch(WebApplicationFactory<Program> factory)
    {
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = store.ListPending();
        var first = pending[0].Subject;
        var scope = new BatchGateScope(first.Project, first.Repository, first.IntegrationBranch,
            first.GateProfile, first.GateProfileDigest, first.PlatformVersion);
        var formed = BatchGatePolicy.Close(pending.Select(item => item.Subject), scope,
            RemoteTip(), Settings(factory), pending.Select(item => item.Subject.TaskKey).ToArray(), _clock);
        var manifest = Assert.IsType<BatchGateManifest>(formed.Manifest);
        store.CloseManifest(manifest);
        foreach (var item in pending)
            BatchGateOwnershipStore.Write(item.JobFolderPath,
                new BatchGateOwnership(item.ReviewAttemptId, item.Subject, manifest.BatchId));
        return manifest;
    }

    private protected static void ReplaceDelivery(WebApplicationFactory<Program> factory, SeededMember member)
    {
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(member.Key, RepositoryId, null, "coding-runner",
            "coding-host", 600, "replacement-" + member.Key).RunAttempt!;
        var sha = new string('b', 40);
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch,
                "replacement-settle-" + member.Key),
            Outcome = "done", ResultSha = sha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(RepositoryId, run.AttemptId,
                member.ResultSha, sha, "refs/heads/agent-studio/results/replacement-" + member.Key,
                null, new string('a', 64)),
        });
        Assert.True(settled.Accepted, settled.Message);
    }

    private protected void SaveContinuation(WebApplicationFactory<Program> factory, SeededMember member)
    {
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var task = scanner.FindJob(member.Key, _watchPath)!;
        File.WriteAllText(Path.Combine(task.FolderPath, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = "Fix the review findings.", SavedAt = _clock.UtcDateTime,
            }));
        scanner.InvalidateCache();
        Assert.NotNull(scanner.FindJob(member.Key, _watchPath)!.PendingIntent);
    }

    private protected sealed record SeededMember(string Key, string RunAttemptId, string ReviewAttemptId, string ResultSha);

    private protected SeededMember SeedMember(WebApplicationFactory<Program> factory, string key,
        string changedFile, bool settleReview = true, string? parentSha = null,
        bool deferredPlan = true, string? taskId = null,
        Contract.ReviewCommandDto? verificationCommand = null, string? content = null,
        string? mergeFrom = null, string generation = "",
        string initialState = TaskStates.AutoReview, string? commitMessage = null, string? integrationRef = null)
    {
        var tips = Git(_repo, "rev-parse", "origin/develop", "HEAD").Split('\n');
        var baseSha = tips[0].Trim();
        var resultRef = "refs/heads/agent-studio/results/" + key;
        string resultSha;
        if (mergeFrom is null)
        {
            // One fast-import writes the commit and the remote-tracking ref a
            // fetch of the pushed result would write (AGT-3566).
            resultSha = ImportCommit(parentSha ?? baseSha, changedFile, content ?? key + "\n",
                commitMessage ?? key,
                $"refs/remotes/origin/agent-studio/results/{key}");
            Git(_repo, "push", "-q", "origin", $"{resultSha}:{resultRef}");
            Assert.Empty(Git(_repo, "for-each-ref", resultRef));
            if (tips[1].Trim() != baseSha) Git(_repo, "checkout", "-q", "--detach", baseSha);
        }
        else
        {
            Git(_repo, "checkout", "-q", "--detach", parentSha ?? baseSha);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, changedFile))!);
            File.WriteAllText(Path.Combine(_repo, changedFile), content ?? key + "\n");
            Git(_repo, "add", ".");
            Git(_repo, "commit", "-qm", key);
            // A fix round told to "merge current origin/develop first" leaves a
            // merge commit inside its delivery range.
            Git(_repo, "merge", "-q", "--no-ff", "--no-edit", mergeFrom);
            resultSha = Git(_repo, "rev-parse", "HEAD");
            PublishResult(key, resultSha);
            Git(_repo, "checkout", "-q", "--detach", baseSha);
        }

        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(key, RepositoryId, null, "coding-runner", "coding-host",
            600, "acquire-" + key + generation).RunAttempt!;
        var settledRun = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch,
                "settle-" + key + generation),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(RepositoryId, run.AttemptId,
                baseSha, resultSha, resultRef, null, new string('a', 64)),
        });
        Assert.True(settledRun.Accepted, settledRun.Message);
        // The card carries what a remote completion records: the attributed
        // result commit and the card-local review subject.
        var folder = Path.Combine(_watchPath, initialState, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = taskId ?? key, key, title = key, state = initialState, order = 1, agent = "claude",
            kind = TaskKinds.Task, enteredLaneAt = _clock.UtcDateTime,
            commits = new[]
            {
                new
                {
                    sha = resultSha, shortSha = resultSha[..9], message = key,
                    repository = RepositoryId, branch = "agent-studio/results/" + key,
                    runAttemptId = run.AttemptId, resultSha, at = _clock.UtcDateTime,
                },
            },
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Document the pilot.\n");
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = key, RunAttemptId = run.AttemptId, AttemptChainId = "chain-" + key,
            Project = ProjectName, Repository = RepositoryId, ResultSha = resultSha,
            ImmutableResultRef = resultRef, CompletedAtUtc = _clock,
        });
        Contract.ReviewCommandDto[] commands =
        [
            new("aspect-requirement-fit", "requirement-fit", "claude", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery."),
            .. verificationCommand is null ? [] : new[] { verificationCommand },
        ];
        var plan = new Contract.ReviewPlanDto(commands, ["requirement-fit"],
            IntegrationRef: integrationRef, BuildTestDeferredToBatch: deferredPlan);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            key, RepositoryId, resultSha, run.AttemptId, "requirements", "policy", [],
            "create-" + key + generation, ResultRef: resultRef, Plan: plan));
        Assert.True(created.Accepted, created.Message);
        var reviewId = created.ReviewAttempt!.AttemptId;
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        if (!settleReview) return new SeededMember(key, run.AttemptId, reviewId, resultSha);

        var claimed = authority.ClaimReview(reviewId, "review-executor", "review-host", 600,
            "claim-" + key);
        Assert.True(claimed.Accepted, claimed.Message);
        var lease = claimed.ReviewAttempt!;
        var passed = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(reviewId, lease.LastFence, lease.AuthorityEpoch, "pass-" + key),
            resultSha, ReviewTerminalOutcome.Pass));
        Assert.True(passed.Accepted, passed.Message);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(key, _watchPath)!;
        factory.Services.GetRequiredService<BatchGatePilotService>()
            .EnqueueAsync(task, passed.ReviewAttempt!, authority.GetRun(run.AttemptId)!,
                _clock, CancellationToken.None).GetAwaiter().GetResult();
        return new SeededMember(key, run.AttemptId, reviewId, resultSha);
    }

    // The production Studio checkout only holds what the completion fetch
    // stores: the result commit under refs/remotes/origin, never a local
    // refs/heads result ref. Replay fetches that ref itself.
    private protected void PublishResult(string key, string resultSha)
    {
        Git(_repo, "push", "-q", "origin", $"{resultSha}:refs/heads/agent-studio/results/{key}");
        Git(_repo, "fetch", "-q", "--no-tags", "origin",
            $"+refs/heads/agent-studio/results/{key}:refs/remotes/origin/agent-studio/results/{key}");
        Assert.Empty(Git(_repo, "for-each-ref", $"refs/heads/agent-studio/results/{key}"));
    }

    // The commit a clean checkout of the parent plus one written file would
    // commit, without the checkout, add, commit and rev-parse processes.
    private string ImportCommit(string parentSha, string changedFile, string content, string message, string targetRef)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(content);
        var subject = System.Text.Encoding.UTF8.GetBytes(message + "\n");
        using var script = new MemoryStream();
        void Write(string text) => script.Write(System.Text.Encoding.UTF8.GetBytes(text));
        Write($"commit {targetRef}\nmark :1\n");
        // As git commit, git stamps the commit with its own clock.
        Write("author Batch Test <batch-test@example.invalid> now\n");
        Write("committer Batch Test <batch-test@example.invalid> now\n");
        Write($"data {subject.Length}\n"); script.Write(subject);
        Write($"from {parentSha}\nM 100644 inline {changedFile.Replace('\\', '/')}\n");
        Write($"data {body.Length}\n"); script.Write(body);
        Write("\nget-mark :1\n");
        return GitWithInput(_repo, script.ToArray(), "fast-import", "--quiet", "--force", "--date-format=now");
    }

    private protected BatchPlanInput BuildSnapshot(WebApplicationFactory<Program> factory,
        bool idleGateHost = false)
    {
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var builder = new BatchGateSnapshotBuilder(store,
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AgentStudio.Git.GitService>());
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).BatchGate;
        return builder.Build(ProjectName, "develop", store.ListPending(), settings, _clock,
            idleGateHost: idleGateHost);
    }

    private protected static ReviewAttemptDto Settle(WebApplicationFactory<Program> factory,
        SeededMember member, ReviewTerminalOutcome outcome)
    {
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claimed = authority.ClaimReview(member.ReviewAttemptId, "review-executor", "review-host",
            600, "claim-" + member.Key);
        Assert.True(claimed.Accepted, claimed.Message);
        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(member.ReviewAttemptId, claimed.ReviewAttempt!.LastFence,
                claimed.ReviewAttempt.AuthorityEpoch, "settle-review-" + member.Key),
            member.ResultSha, outcome));
        Assert.True(settled.Accepted, settled.Message);
        return settled.ReviewAttempt!;
    }

    private protected static Contract.ReviewCommandDto VerificationCommand()
        => new("verify-build", "review-verification", "dotnet", ["build"]);

    private protected static Contract.ReviewCommandEvidenceDto Evidence(string sha, string workspaceRole,
        DateTimeOffset startedAt, double minutes)
        => new("verify-build", "review-verification", "dotnet", ["build"], sha, sha,
            new string('c', 64), startedAt.UtcDateTime, startedAt.AddMinutes(minutes).UtcDateTime,
            0, null, new string('d', 64), new string('e', 64), WorkspaceRole: workspaceRole);

    private protected static void Supersede(AttemptAuthorityService authority, string key)
    {
        var reissued = authority.AcquireRun(key, RepositoryId, null, "coding-runner",
            "coding-host", 600, "reissue-" + key);
        Assert.True(reissued.Accepted, reissued.Message);
    }

    private protected static void EnableBatchGate(WebApplicationFactory<Program> factory, int closeSize,
        string scope = "documentation")
    {
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>();
        settings.SetIntegrationBranch(ProjectName, "develop");
        settings.SetBatchGate(ProjectName, new BatchGateFormationOptions(
            Enabled: true, Scope: scope, CloseSize: closeSize,
            MinimumSize: Math.Min(2, closeSize), PressureSize: 1));
    }

    private protected static BatchGateSnapshotBuilder Builder(WebApplicationFactory<Program> factory,
        ILogger? logger = null)
        => new(factory.Services.GetRequiredService<BatchGateStore>(),
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AgentStudio.Git.GitService>(), logger);

    private protected static BatchGateFormationOptions Settings(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).BatchGate;

    // A fresh builder per call so a moved integration ref is read again.
    private protected BatchPlanInput Snapshot(WebApplicationFactory<Program> factory)
        => Builder(factory).Build(ProjectName, "develop",
            factory.Services.GetRequiredService<BatchGateStore>().ListPending(),
            Settings(factory), _clock);

    private protected int DeliveryLines(WebApplicationFactory<Program> factory, SeededMember member)
    {
        var git = factory.Services.GetRequiredService<AgentStudio.Git.GitService>();
        var tip = git.GetBranchTip(_repo, BatchGateDeliveryDiff.IntegrationRef("develop"))!;
        return BatchGateDeliveryDiff.ReadAtTip(git, _repo, tip, member.ResultSha)!.Lines;
    }

    // Moves origin's develop past every seeded card while the local develop
    // branch stays where the fixture left it, as on the Studio checkout.
    private protected void AdvanceOriginDevelop(string changedFile)
    {
        var restore = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "checkout", "-q", "--detach", "refs/remotes/origin/develop");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, changedFile))!);
        File.WriteAllText(Path.Combine(_repo, changedFile),
            string.Concat(Enumerable.Range(0, 40).Select(line => $"drift {line}\n")));
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-qm", "unrelated develop change");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        Git(_repo, "fetch", "-q", "origin");
        Git(_repo, "checkout", "-q", "--detach", restore);
    }

    private protected BatchGateOwnership? Ownership(string key)
        => TaskStates.All.Select(state => Path.Combine(_watchPath, state, key))
            .Where(Directory.Exists)
            .Select(BatchGateOwnershipStore.Read)
            .SingleOrDefault();

    /// <summary>
    /// The per-task gate can open its own shadow occurrence for the seeded card;
    /// claims keep other occurrences leased until the batch occurrence is claimed.
    /// </summary>
    private protected static Contract.OrchestrationClaimResponse ClaimShadow(
        MonolithOrchestrationStore orchestration, string runId)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var claim = orchestration.Claim(new("engine", "shadow",
                [Contract.OrchestrationStage.GateDispatch]));
            if (claim.Run?.RunId == runId) return claim;
        }
        throw new Xunit.Sdk.XunitException($"Shadow occurrence {runId} was not claimable.");
    }

    // A patch-equal member is not an ancestor of the branch, so the Auto
    // Review delivery resume can still write into its old lane folder while
    // the release moves it. That race predates AGT-3143; read the released lane.
    private protected BatchGateOwnership? HumanReviewOwnership(string key)
    {
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, key);
        Assert.True(Directory.Exists(folder), $"{key} did not reach {TaskStates.HumanReview}. Errors: {_errors}");
        return BatchGateOwnershipStore.Read(folder);
    }

    private protected void AssertLane(string key, string expected)
    {
        var lane = Assert.Single(TaskStates.All, state => Directory.Exists(Path.Combine(_watchPath, state, key)));
        Assert.True(lane == expected, $"{key} is in {lane}, expected {expected}. Errors: {_errors}");
    }

    private protected string RemoteTip() => Git(_origin, "rev-parse", "refs/heads/develop");

    private protected static BatchGateState AssertPhase(BatchGateStore store, string batchId, BatchPhase expected)
    {
        var state = store.LatestState(batchId);
        Assert.True(state.Phase == expected, $"Expected {expected}, got {state.Phase}: {state.Reason}");
        return state;
    }

    // Bounds a hang only. Every wait below completes on an explicit signal or
    // on durable state the awaited step writes, never on elapsed time.
    private protected static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(2);

    // Polls durable state that only an unobservable step writes: the parked
    // Git hook or the fire-and-forget re-plan of the settings endpoint.
    private protected static async Task WaitForAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < HangGuard,
                "The pilot did not reach the awaited phase.");
            await Task.Delay(50);
        }
    }

    private protected static BuildTestGateResult Green(string? sha)
        => new(BuildTestGateVerdict.Ok, 0, 1, "ok", "ok", false, false) { TestedSha = sha };

    private protected static BuildTestGateResult Red(string? sha)
        => new(BuildTestGateVerdict.Fail, 1, 1, "failed", "deterministic-suite-red", false, false)
        {
            TestedSha = sha,
            FailureKind = BuildTestGateFailureKind.Code,
        };

    private protected static BuildTestGateResult Infrastructure()
        => new(BuildTestGateVerdict.Fail, null, 1, "host lost", "GateInfra", false, false)
        {
            FailureKind = BuildTestGateFailureKind.Environment,
        };

    private protected async Task RegisterReviewExecutorAsync(HttpClient http)
    {
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{ReviewRunnerId}",
            new Contract.RegisterRunnerRequest(
                ReviewRunnerId, "review-host", ReviewInstance, "1.0.0",
                Contract.TaskServerProtocol.Current,
                [
                    Contract.ReviewCapabilities.ReviewExecutor,
                    Contract.ReviewCapabilities.BaselineComparison,
                    Contract.ReviewCapabilities.DependencyPreparation,
                    Contract.ReviewCapabilities.GitMaterialization,
                    Contract.ReviewCapabilities.SemanticReview,
                ]));
        registration.EnsureSuccessStatusCode();
    }

    private protected static Contract.ReviewReportRequest PassingReport(
        Contract.ReviewClaimResponse claim, string idempotencyKey)
    {
        var lease = claim.Lease!;
        var subject = claim.Subject!;
        return new Contract.ReviewReportRequest(
            lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, idempotencyKey,
            "Pass", null, "The documentation review passed.",
            new Contract.ReviewWorkspaceProofDto(
                subject.RepositoryId, subject.ExpectedResultSha, subject.ExpectedResultSha,
                "0123456789abcdef0123456789abcdef01234567", false, false,
                new string('c', 64), lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                lease.HostId, lease.ExecutorId, lease.InstanceId, "linux", "x64", "10.0",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [],
            [new Contract.ReviewVerdictDto("requirement-fit", "pass", "RemoteAspectVerdict",
                "The documentation matches the card.")],
            lease.AuthorityEpoch);
    }

    private protected WebApplicationFactory<Program> BuildFactory(
        IReadOnlyDictionary<string, string?>? configuration = null, Action<IServiceCollection>? testServices = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["WatchPaths:0:Name"] = ProjectName,
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _repo,
                    ["WatchPaths:0:RepositoryPath"] = _repo,
                    ["ReviewDecisionOrchestrator:Enabled"] = "false",
                    // Each test drives one reader at a time, so a refresh has no
                    // concurrent readers to wait for (AGT-3566).
                    ["TaskIndexCache:RefreshCoalesceMilliseconds"] = "0",
                    // These tests drive the suite through the fake build/test gate runner.
                    [ClaimedBatchGateRunner.ExecutionKey] = ClaimedBatchGateRunner.BridgeMode,
                    ["RemoteGate:SshHost"] = "gate-test",
                    ["RemoteGate:WorkerPath"] = "/opt/studio/OrchestratorApi.dll",
                }).AddInMemoryCollection(configuration ?? new Dictionary<string, string?>()));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<BatchGateStore>();
                services.AddSingleton(new BatchGateStore(Path.Combine(_workspace, "batch-gates")));
                services.RemoveAll<BatchGateLeaseService>();
                services.AddSingleton(new BatchGateLeaseService(
                    Path.Combine(_workspace, "batch-gate-leases"), () => _clock));
                services.RemoveAll<RefMutationLeaseService>();
                services.AddSingleton(new RefMutationLeaseService(
                    Path.Combine(_workspace, "ref-mutation-leases")));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new PilotTimeProvider(() => _clock));
                services.AddSingleton<ILoggerProvider>(_errors);
                services.RemoveAll<IBuildTestGateRunner>();
                services.AddSingleton<IBuildTestGateRunner>(_gate);
                services.RemoveAll<IGateHostProbe>();
                services.AddSingleton<IGateHostProbe>(_probe);
                // AGT-3866: disk admission never reads the host running the suite.
                services.RemoveAll<Contract.IHostFilesystemProbe>();
                services.AddSingleton<Contract.IHostFilesystemProbe>(Contract.FixedHostFilesystemProbe.Healthy);
                services.RemoveAll<AttemptAuthorityService>();
                services.AddSingleton(sp => new AttemptAuthorityService(
                    sp.GetRequiredService<IConfiguration>(),
                    sp.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                    () => _clock.UtcDateTime));
                // State transitions in this fixture are driven explicitly.
                // Keep only the queue consumer needed by report requests; the
                // periodic host loops can otherwise resume a seeded review or
                // move its lane between the tick and the assertion.
                services.RemoveAll<IHostedService>();
                services.AddHostedService<RemoteReviewEvidenceProjectionWorker>();
                services.AddSingleton<MonolithOrchestrationRecoveryService>();
            });
            if (testServices is not null) builder.ConfigureTestServices(testServices);
        });
        factory.Services.GetRequiredService<BatchGatePilotService>().WaitForFlightsInTick = true;
        // AGT-3965: these tests pin the pre-merge batch gate, which only strict keeps;
        // a project without a stored strategy is fast and integrates post-merge.
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .SetTestingStrategy(ProjectName, TestingStrategies.Strict);
        return factory;
    }

    private protected sealed class PilotTimeProvider(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }

    /// <summary>The gate host transport probe (AGT-3792); it never opens a connection.</summary>
    private protected sealed class ScriptedGateHostProbe : IGateHostProbe
    {
        private int _probes;

        public string? Host { get; set; }
        public Func<GateHostProbeResult> Answer { get; set; } = () => new GateHostProbeResult(true);
        public int Probes => Volatile.Read(ref _probes);

        public Task<GateHostProbeResult> ProbeAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _probes);
            return Task.FromResult(Answer());
        }
    }

    private protected static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
    }

    private static string GitWithInput(string cwd, byte[] input, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        process.StandardInput.BaseStream.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error.Result}");
        return output.Result.Trim();
    }

    private protected sealed class CapturingLog : ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();
        public IReadOnlyList<string> Entries => _entries.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _entries.Enqueue(formatter(state, exception));
    }

    private protected sealed class ErrorLog : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> IllegalBatchTransitions { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception?.GetBaseException() is BatchPhaseTransitionRefusedException
                { Refusal: BatchPhaseTransitionPolicy.IllegalTransition } refusal)
                IllegalBatchTransitions.Enqueue(refusal.Message);
            if (logLevel >= LogLevel.Error) _entries.Enqueue(formatter(state, exception) + " " + exception?.Message);
        }
        public void Dispose() { }
        public override string ToString() => string.Join(" | ", _entries);
    }

    private protected sealed class ScriptedGate : IBuildTestGateRunner
    {
        public Func<BuildTestGateRequest, BuildTestGateResult> Batch { get; set; }
            = _ => throw new InvalidOperationException("No batch gate result is scripted.");
        public Func<BuildTestGateRequest, BuildTestGateResult> Base { get; set; }
            = request => Green(request.ExpectedSha);
        public Func<BuildTestGateRequest, BuildTestGateResult> Fallback { get; set; }
            = _ => throw new InvalidOperationException("No per-task gate result is scripted.");
        /// <summary>
        /// The merge-into-develop gate of the publish step. Unset, it counts as
        /// a per-task gate as before.
        /// </summary>
        public Func<BuildTestGateRequest, BuildTestGateResult>? Merge { get; set; }
        public Func<BuildTestGateRequest, BuildTestGateResult> PreCheck { get; set; }
            = request => Green(request.ExpectedSha);
        public Func<BuildTestGateRequest, CancellationToken, Task<BuildTestGateResult>>? BatchAsync { get; set; }
        public Func<BuildTestGateRequest, CancellationToken, Task<BuildTestGateResult>>? FallbackAsync { get; set; }
        private int _batchRuns;
        private int _baseRuns;
        private int _fallbackRuns;
        private int _mergeRuns;
        private int _preCheckRuns;
        private readonly TaskCompletionSource _batchStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _fallbackStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int BatchRuns => Volatile.Read(ref _batchRuns);
        public int BaseRuns => Volatile.Read(ref _baseRuns);
        public int FallbackRuns => Volatile.Read(ref _fallbackRuns);
        public int MergeRuns => Volatile.Read(ref _mergeRuns);
        public int PreCheckRuns => Volatile.Read(ref _preCheckRuns);
        /// <summary>Completes when the first batch suite starts.</summary>
        public Task FirstBatchStarted => _batchStarted.Task.WaitAsync(HangGuard);
        /// <summary>Completes when the first per-task gate starts.</summary>
        public Task FirstFallbackStarted => _fallbackStarted.Task.WaitAsync(HangGuard);

        /// <summary>Every request in arrival order.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<BuildTestGateRequest> Requests { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<(BuildTestGateRequest Request, IReadOnlyList<string>? Paths)> SelectionInputs { get; } = new();

        public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles, BuildProfile? profile, PostStepMode mode,
            TimeSpan timeout, CancellationToken ct)
        {
            Requests.Enqueue(request);
            SelectionInputs.Enqueue((request, changedFiles));
            if (request.GateId == "batch-gate")
            {
                Interlocked.Increment(ref _batchRuns);
                _batchStarted.TrySetResult();
                return BatchAsync?.Invoke(request, ct) ?? Task.FromResult(Batch(request));
            }
            if (request.GateId == "batch-base")
            {
                Interlocked.Increment(ref _baseRuns);
                return Task.FromResult(Base(request));
            }
            if (Merge is not null && request.Executor == "merge-into-develop-build-gate")
            {
                Interlocked.Increment(ref _mergeRuns);
                return Task.FromResult(Merge(request));
            }
            if (request.GateId == "batch-pre-check")
            {
                Interlocked.Increment(ref _preCheckRuns);
                return Task.FromResult(PreCheck(request));
            }
            Interlocked.Increment(ref _fallbackRuns);
            _fallbackStarted.TrySetResult();
            return FallbackAsync?.Invoke(request, ct) ?? Task.FromResult(Fallback(request));
        }
    }

    private protected sealed class GitReadRecorder : AgentStudio.Git.IGitReadRequestObserver
    {
        public System.Collections.Concurrent.ConcurrentQueue<AgentStudio.Git.GitReadRequestRecord> Records { get; } = new();
        public void OnCompleted(AgentStudio.Git.GitReadRequestRecord record) => Records.Enqueue(record);
    }

    // The single per-task gate request's test level.
    private protected string? FallbackLevel()
        => Assert.Single(_gate.Requests, request => request.Executor == "batch-fallback").RequiredTestLevel;

    // The build-only level needs a non-test command to run: the integration
    // branch's project definition gains a build command.
    private protected void WithBuildStep()
    {
        Git(_repo, "checkout", "-q", "--detach", "refs/remotes/origin/develop");
        File.WriteAllText(Path.Combine(_repo, ".agent-studio", "project.yml"),
            "schemaVersion: 1\nstack: [custom]\ntoolVersions:\ncommands:\n"
            + "  prepare: .agent-studio/prepare\n  build: [echo build]\n  test: [echo test]\n"
            + "  lint:\ntestSuites:\ncachePaths:\ncapabilities: [linux]\nenvironment:\n");
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-qm", "build step");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        Git(_repo, "fetch", "-q", "origin");
    }

    // A disabled pilot hands every queued member to its per-task gate.
    private protected static void DisableBatchGate(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .SetBatchGate(ProjectName, new BatchGateFormationOptions(Enabled: false));

    // A code commit on top of origin's develop that is not published there.
    private protected string CodeCommit(string path)
    {
        Git(_repo, "checkout", "-q", "--detach", RemoteTip());
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, path))!);
        File.WriteAllText(Path.Combine(_repo, path), "class Code {}\n");
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-qm", "code " + path);
        return Git(_repo, "rev-parse", "HEAD");
    }

    /// <summary>Publishes the result's patch on top of unrelated work, under another SHA.</summary>
    private protected string PublishPatchEquivalent(string resultSha)
    {
        Git(_repo, "checkout", "-q", "--detach", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "unrelated.txt"), "other published work\n");
        Git(_repo, "add", "unrelated.txt");
        Git(_repo, "commit", "-qm", "unrelated publication");
        Git(_repo, "cherry-pick", resultSha);
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        var tip = RemoteTip();
        Assert.NotEqual(resultSha, tip);
        return tip;
    }

    private protected TaskInfo Card(WebApplicationFactory<Program> factory, string key)
    {
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        return scanner.FindJob(key, _watchPath)!;
    }

    // A merged member keeps every delivery SHA: the candidate merge has the
    // tip before it and the untouched result SHA as its exact parents, so the
    // result maps to that merge and no commit of the card is rewritten.
    private protected void AssertMergedMember(BatchGateStore store, string batchId, string runId,
        SeededMember member)
    {
        var replay = store.ReadReplay(batchId, member.Key);
        Assert.Equal("admitted", replay.Outcome);
        Assert.Equal("merge", replay.Strategy);
        var replacement = Assert.Single(replay.Replacements);
        Assert.Equal(member.ResultSha, replacement.OriginalSha);
        Assert.Equal(replay.TipAfterSha, replacement.RebasedSha);
        Assert.Equal($"{replay.TipAfterSha} {replay.TipBeforeSha} {member.ResultSha}",
            Git(_repo, "rev-list", "--parents", "-n", "1", replay.TipAfterSha!));
        Git(_origin, "merge-base", "--is-ancestor", member.ResultSha, "refs/heads/develop");
        var record = store.TryReadMember(batchId, member.Key, runId);
        Assert.NotNull(record);
        Assert.Equal([replay.TipAfterSha!], record!.ReplacementShas);
        AssertLane(member.Key, TaskStates.HumanReview);
        var task = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            _watchPath, TaskStates.HumanReview, member.Key, "task.json"))).RootElement;
        Assert.All(task.GetProperty("commits").EnumerateArray(), commit =>
            Assert.False(commit.TryGetProperty("supersededBySha", out var by)
                && by.ValueKind == JsonValueKind.String));
        Assert.Contains(task.GetProperty("integrationRecords").EnumerateArray(), item =>
            item.GetProperty("classification").GetString() == "curated-mapping"
            && item.GetProperty("sourceSha").GetString() == member.ResultSha
            && item.GetProperty("integrationSha").GetString() == replay.TipAfterSha);
    }

    private protected bool TreeHas(string sha, string path)
        => Git(_repo, "ls-tree", "--name-only", sha, path).Length > 0;
}
