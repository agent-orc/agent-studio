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
        Assert.False(factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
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
        factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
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
        factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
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
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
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
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.Settings.ProjectSettingsService>()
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
