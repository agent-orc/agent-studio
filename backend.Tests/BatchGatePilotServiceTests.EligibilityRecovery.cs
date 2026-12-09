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
