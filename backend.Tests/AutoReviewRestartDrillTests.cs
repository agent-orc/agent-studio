using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Contract = AgentStudio.TaskServer.Contracts;

using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the continuation SavedAtUtc date is stored metadata, never compared with the clock.

/// <summary>
/// AGT-2860: the restart drill for the post-review delivery sequence, built on
/// the AGT-2849 harness shape (real git with a real origin, real merge runner,
/// and a FRESH set of services afterwards - which is all a restarted process
/// has: durable files and a branch, and no memory of the request that died).
///
/// <para>
/// The incident: the Stable backend restarted at 08:48-08:55 on 17.09.2026.
/// AGT-2855 had passed review at 08:39 with its integration queued behind
/// AGT-2854's running gate; the restart killed that gate, the post-processing
/// deferral budget was exhausted five attempts later, and the card sat in
/// <c>4-auto-review</c> with <c>integration: pending</c> and a terminal Pass
/// that nothing would ever act on. AGT-2854 showed the other half: its merge was
/// published by the next green gate, its integration record said
/// <c>integrated</c>, and the card still never left the lane.
/// </para>
/// </summary>
[Trait("Category", "MachineBound")]
public sealed partial class AutoReviewRestartDrillTests : IDisposable
{
    private const string Project = "Fixture";
    private readonly string _root;
    private readonly string _watchPath;
    private readonly string _repo;
    private readonly string _origin;

    public AutoReviewRestartDrillTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "auto-review-restart-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "project-store");
        _repo = Path.Combine(_root, "repo");
        _origin = Path.Combine(_root, "origin.git");
        Directory.CreateDirectory(_root);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));

        Git(_root, "init", "-q", "--bare", "-b", "develop", _origin);
        Git(_root, "init", "-q", "-b", "develop", _repo);
        Git(_repo, "config", "user.email", "test@example.com");
        Git(_repo, "config", "user.name", "Restart Drill Test");
        File.WriteAllText(Path.Combine(_repo, "base.txt"), "base\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "seed");
        Git(_repo, "remote", "add", "origin", _origin);
        Git(_repo, "push", "-q", "origin", "develop");
        Git(_repo, "fetch", "-q", "origin");
    }

    [Fact]
    public async Task Review_orchestrator_waits_for_engine_delivery_and_resumes_after_rollback()
    {
        var stack = Build();
        var card = SeedPassedDelivery(stack, "owner-orchestrator");
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
        var engine = await stack.Orchestrator.ProcessCardAsync(
            _root, Project, card.Id, _watchPath, CancellationToken.None);
        Assert.Equal(PostProcessingCardStatus.Deferred, engine.Status);
        Assert.Equal("engine-owned-coding-completion", engine.Reason);
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Monolith";
        var rollback = await stack.Orchestrator.ProcessCardAsync(
            _root, Project, card.Id, _watchPath, CancellationToken.None);
        Assert.NotEqual("engine-owned-coding-completion", rollback.Reason);
    }

    [Fact]
    public async Task Post_processing_worker_waits_for_coding_owner_and_runs_after_rollback()
    {
        var clock = new FakeTimeProvider();
        var stack = Build(clock: clock);
        var card = SeedPassedDelivery(stack, "owner-postprocessing");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));
        var request = new AutoReviewPostProcessingRequest(
            Project, card.Id, _watchPath, clock.GetUtcNow().UtcDateTime, "owner-test");
        stack.Configuration["Orchestration:Transitions:CodingCompletion"] = "Engine";
        await stack.Worker.ProcessAsync(request, CancellationToken.None);
        Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
        stack.Configuration["Orchestration:Transitions:CodingCompletion"] = "Monolith";
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
        await stack.Worker.ProcessAsync(request, CancellationToken.None);
        Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Monolith";
        await stack.Worker.ProcessAsync(request, CancellationToken.None);
        Assert.Equal(TaskStates.HumanReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
    }

    [Fact]
    public async Task Delivery_resume_waits_for_both_engine_profiles_and_runs_after_rollback()
    {
        var stack = Build();
        var card = SeedPassedDelivery(stack, "owner-resume");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
        Assert.Equal(0, (await stack.Resume.RunOnceAsync("engine")).Integrated);
        Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Monolith";
        stack.Configuration["Orchestration:Transitions:CodingCompletion"] = "Engine";
        Assert.Equal(0, (await stack.Resume.RunOnceAsync("engine-coding")).Integrated);
        stack.Configuration["Orchestration:Transitions:CodingCompletion"] = "Monolith";
        Assert.Equal(1, (await stack.Resume.RunOnceAsync("rollback")).Integrated);
    }

    [Fact]
    public void Settlement_reconciler_waits_for_review_owner_and_resumes_after_rollback()
    {
        var stack = Build();
        var card = SeedPassedDelivery(stack, "owner-settlement");
        var entry = JournalEntry(card, stack) with { Delivery = Settlement(card, shouldIntegrate: true) };
        RemoteReviewSettlementJournal.Write(card.FolderPath, entry);
        var reconciler = Reconciler(stack);
        var task = stack.Scanner.FindJob(card.Id, _watchPath)!;
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
        Assert.Equal(RemoteReviewSettlementReconcileStatus.DeferredOwnership, reconciler.Reconcile(task));
        Assert.Null(RemoteDeliverySettlementStore.Read(card.FolderPath));
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Monolith";
        Assert.NotEqual(RemoteReviewSettlementReconcileStatus.NoWork, reconciler.Reconcile(task));
        Assert.NotNull(RemoteDeliverySettlementStore.Read(card.FolderPath));
    }

    [Fact]
    public async Task Settlement_reconciler_applies_a_rollout_switch_on_the_next_pass()
    {
        var stack = Build();
        var card = SeedPassedDelivery(stack, "settlement-owner-race", lane: TaskStates.Archive);
        RemoteReviewSettlementJournal.Write(card.FolderPath,
            JournalEntry(card, stack) with { Delivery = Settlement(card, shouldIntegrate: true) });
        var queue = new RemoteReviewEvidenceProjectionQueue();
        var reconciler = new RemoteReviewSettlementReconciler(stack.Scanner, stack.Authority,
            queue, stack.Resume, NullLogger<RemoteReviewSettlementReconciler>.Instance,
            stack.Mutations, stack.Transitions, stack.Timeline, stack.Configuration);
        var checks = 0;
        reconciler.BeforeReconcile = () =>
        {
            if (++checks == 1)
                stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
        };

        await reconciler.RunOnceAsync();
        await reconciler.ResumePass;
        Assert.Equal(1, checks);
        Assert.True(queue.Reader.TryRead(out var request));
        Assert.Equal(card.ReviewAttemptId, request.AttemptId);
        var grade = Path.Combine(card.FolderPath, RemoteReviewReportEvidence.EvidenceFileName(card.ReviewAttemptId));
        Assert.False(File.Exists(grade));

        await reconciler.RunOnceAsync();
        Assert.Equal(1, checks);
        Assert.True(File.Exists(grade));
    }

    [Theory]
    [InlineData(RemoteReviewContinuationKind.FindingRound, TaskStates.Ready)]
    [InlineData(RemoteReviewContinuationKind.BudgetEscalation, TaskStates.Escalated)]
    public async Task Continuation_waiting_on_attempt_gate_rechecks_owner_before_lane_move(
        RemoteReviewContinuationKind kind, string target)
    {
        var stack = Build();
        var card = SeedPassedDelivery(stack, "continuation-owner-race-" + kind,
            reviewOutcome: ReviewTerminalOutcome.ProductFailure);
        var entry = FindingRoundEntry(card, stack);
        if (kind == RemoteReviewContinuationKind.BudgetEscalation)
            entry = entry with
            {
                Continuation = new RemoteReviewContinuation(
                    kind, string.Empty, ["build-tests"], 1, new CardRoundBudgetState(4, 4)),
            };
        var task = stack.Scanner.FindJob(card.Id, _watchPath)!;
        var gate = RemoteReviewContinuationProjection.GateForAttempt(entry.AttemptId);
        await gate.WaitAsync();
        try
        {
            bool OwnsReviewReport()
                => MonolithTransitionSwitch.For(stack.Configuration, "ReviewReport")
                    != OrchestrationExecutionMode.Engine;
            var pending = RemoteReviewContinuationProjection.ApplyAsync(
                task, entry, stack.Scanner, stack.Transitions, stack.Mutations,
                stack.Timeline, NullLogger.Instance, OwnsReviewReport, CancellationToken.None);
            Assert.False(pending.IsCompleted);
            stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
            gate.Release();
            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);

            stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Monolith";
            Assert.True(await RemoteReviewContinuationProjection.ApplyAsync(
                task, entry, stack.Scanner, stack.Transitions, stack.Mutations,
                stack.Timeline, NullLogger.Instance, OwnsReviewReport, CancellationToken.None));
            Assert.Equal(target, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
        }
        finally
        {
            if (gate.CurrentCount == 0) gate.Release();
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Plan_skew_continuation_reopens_from_full_ref_without_a_review_finding()
    {
        var stack = Build();
        var card = SeedPassedDelivery(stack, "plan-skew-round",
            reviewOutcome: ReviewTerminalOutcome.DeliveryPredatesReviewPlan);
        var resultRef = $"refs/heads/task/{card.Id}";
        var continuationBase = ReviewFixRoundBase.Decide(
            card.ReviewAttemptId, resultRef, card.DeliverySha, DateTime.UnixEpoch);
        Assert.NotNull(continuationBase);
        var entry = JournalEntry(card, stack);
        var report = entry.Report with
        {
            Outcome = Contract.ReviewOutcomeKinds.DeliveryPredatesReviewPlan,
            Workspace = entry.Report.Workspace with { IntegrationTipSha = Git(_repo, "rev-parse", "develop") },
            Summary = "Review plan needs scripts/check-release-build.sh, which this delivery predates; merge round sent.",
        };
        entry = entry with
        {
            Report = report,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
            Continuation = new RemoteReviewContinuation(
                RemoteReviewContinuationKind.PlanMergeRound,
                $"Merge develop into the delivery at `{resultRef}` and submit the result.",
                [], 0, new CardRoundBudgetState(0, 4), Base: continuationBase),
        };
        var task = stack.Scanner.FindJob(card.Id, _watchPath)!;

        Assert.True(await RemoteReviewContinuationProjection.ApplyAsync(
            task, entry, stack.Scanner, stack.Transitions, stack.Mutations,
            stack.Timeline, NullLogger.Instance, () => true, CancellationToken.None));

        var ready = stack.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.Ready, ready.State);
        Assert.Contains(resultRef, File.ReadAllText(Path.Combine(ready.FolderPath, "prompt.md")),
            StringComparison.Ordinal);
        Assert.Null(ReviewConcernRoundStore.Read(ready.FolderPath));
        Assert.Contains(stack.Timeline.ReadAll(ready.FolderPath), item =>
            item.Kind == TimelineEventKinds.QualityLoopReopened
            && item.Details?.GetValueOrDefault("cause") == "review-plan-skew");
    }

    [Fact]
    public async Task Delivery_resume_rechecks_owner_after_integration_and_rollback_retries()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<MergeIntoIntegrationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var stack = Build(_ =>
        {
            started.TrySetResult();
            return release.Task;
        });
        var card = SeedPassedDelivery(stack, "delivery-owner-race");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));
        var task = stack.Scanner.FindJob(card.Id, _watchPath)!;
        var pending = stack.Resume.ResumeAsync(task, "owner-race");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
        release.SetResult(MergeIntoIntegrationResult.Of(
            MergeIntoIntegrationOutcome.Merged, mergedSha: new string('a', 40)));
        Assert.Equal("engine-owned", (await pending).Reason);
        Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);

        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Monolith";
        Assert.True((await stack.Resume.ResumeAsync(task, "owner-rollback")).Resumed);
        Assert.Equal(TaskStates.HumanReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
    }

    [Fact]
    public async Task Evidence_worker_waits_for_review_owner_and_projects_after_rollback()
    {
        var stack = Build();
        var card = SeedPassedDelivery(stack, "owner-evidence");
        var entry = JournalEntry(card, stack);
        RemoteReviewSettlementJournal.Write(card.FolderPath, entry);
        var worker = EvidenceWorker(stack);
        var request = EvidenceRequest(card, stack, entry);
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Engine";
        await worker.ProcessAsync(request, CancellationToken.None);
        Assert.False(RemoteReviewSettlementJournal.Read(card.FolderPath, card.ReviewAttemptId).Entry!.EvidenceComplete);
        stack.Configuration["Orchestration:Transitions:ReviewReport"] = "Monolith";
        await worker.ProcessAsync(request, CancellationToken.None);
        Assert.True(RemoteReviewSettlementJournal.Read(card.FolderPath, card.ReviewAttemptId).Entry!.EvidenceComplete);
    }

    /// <summary>
    /// Drill (a): the review Pass is durable, the backend restarts before the
    /// integration starts, and the integration then runs without anybody
    /// creating a second ReviewAttempt for the same already passed subject.
    /// </summary>
    [Fact]
    public async Task Restart_before_integration_starts_integrates_afterwards_without_a_new_review()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "agt-2855");
        // What the report endpoint writes before its first side effect. The
        // request then died here: no merge, no lane move.
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));

        // The restart.
        var restarted = Build();
        var report = await restarted.Resume.RunOnceAsync("restart-drill");

        Assert.Equal(1, report.Integrated);
        Assert.Equal(0, report.Failed);
        Assert.True(IsOnIntegrationLane(card.DeliverySha), "the delivery did not reach the integration lane");
        var moved = restarted.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, moved.State);

        // No second review: the subject passed once and stays passed. This is
        // the 45-minute re-review the operator had to order by hand.
        var attempts = restarted.Authority.GetTaskProjection(card.TaskKey).ReviewAttempts;
        var only = Assert.Single(attempts);
        Assert.Equal(card.ReviewAttemptId, only.AttemptId);
        Assert.Equal(ReviewTerminalOutcome.Pass, only.Outcome);

        var settlement = RemoteDeliverySettlementStore.Read(moved.FolderPath)!;
        Assert.Equal(RemoteDeliverySettlementStage.LaneSettled, settlement.Stage);
    }

    [Fact]
    public async Task Legacy_exhausted_record_does_not_strand_a_passed_delivery_after_restart()
    {
        var clock = new FakeTimeProvider();
        var seeded = Build(clock: clock);
        var card = SeedPassedDelivery(seeded, "bounded-resume");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));
        AutoReviewResumeRetryStore.Write(card.FolderPath, new AutoReviewResumeRetryRecord(
            card.ReviewAttemptId, AutoReviewResumeRetryPolicy.MaxAttempts,
            clock.GetUtcNow(), "lane write could not progress"));

        var restarted = Build(clock: clock);
        var outcome = await restarted.Resume.ResumeAsync(
            restarted.Scanner.FindJob(card.Id, _watchPath)!, "bounded-restart");

        Assert.True(outcome.Resumed);
        Assert.Equal(TaskStates.HumanReview,
            restarted.Scanner.FindJob(card.Id, _watchPath)!.State);
        Assert.Null(AutoReviewResumeRetryStore.Read(
            restarted.Scanner.FindJob(card.Id, _watchPath)!.FolderPath, card.ReviewAttemptId));
    }

    [Fact]
    public async Task Resume_failure_budget_is_bounded_and_a_changed_verdict_reopens_it()
    {
        var clock = new FakeTimeProvider();
        var stack = Build(clock: clock);
        var card = SeedPassedDelivery(stack, "bounded-service-resume");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: false));
        var task = stack.Scanner.FindJob(card.Id, _watchPath)!;
        var occupiedTarget = Path.Combine(_watchPath, TaskStates.HumanReview, card.Id);
        File.WriteAllText(occupiedTarget, "occupied target");

        // Recording the refused delivery gate advances the settlement sidecar
        // once. That is real progress and starts a fresh budget for the stable
        // verdict exercised below.
        Assert.False((await stack.Resume.ResumeAsync(task, "gate-recorded")).Resumed);

        for (var attempt = 1; attempt <= AutoReviewResumeRetryPolicy.MaxAttempts; attempt++)
        {
            var failure = await stack.Resume.ResumeAsync(task, "bounded-service-test");
            Assert.False(failure.Resumed);
            var saved = Assert.IsType<AutoReviewResumeRetryRecord>(
                AutoReviewResumeRetryStore.Read(card.FolderPath, card.ReviewAttemptId));
            Assert.Equal(attempt, saved.Attempts);
            var skipped = await stack.Resume.ResumeAsync(task, "same-window");
            Assert.Equal(attempt == AutoReviewResumeRetryPolicy.MaxAttempts
                ? "delivery-resume-exhausted" : "delivery-resume-backoff", skipped.Reason);
            clock.Advance(AutoReviewResumeRetryPolicy.Delay(attempt));
        }

        Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
        var surfaced = await stack.Worker.ResumeDeliveryIfOwedAsync(
            new AutoReviewPostProcessingRequest(Project, card.Id, _watchPath,
                clock.GetUtcNow().UtcDateTime, "bounded-service-test", Attempt: 5),
            PostProcessingCardResult.Deferred(PostProcessingCardResult.AwaitingIntegrationCompletion),
            CancellationToken.None);
        Assert.Equal(PostProcessingCardStatus.Deferred, surfaced.Status);

        // A later owner changes the durable integration verdict. The old
        // budget cannot veto its continuation.
        File.Delete(occupiedTarget);
        RemoteDeliverySettlementStore.RecordIntegration(card.FolderPath, "Recovered", null);
        var reopened = await stack.Resume.ResumeAsync(task, "verdict-changed");
        Assert.True(reopened.Resumed);
        Assert.Equal(TaskStates.HumanReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
    }

    [Fact]
    public void Deferred_delivery_keeps_the_integrating_phase_for_the_reconciler()
    {
        var clock = new FakeTimeProvider();
        var stack = Build(clock: clock);
        var card = SeedPassedDelivery(stack, "deferred-integrating");
        Assert.True(PostProcessingLifecycleStore.BeginPostProcessing(
            card.FolderPath, clock.GetUtcNow().UtcDateTime,
            PipelineCatalogue.OrchestratorDecisionStepId, "retry pass",
            NullLogger.Instance, replaceChecks: false));
        stack.Mutations.SetJobPhase(card.FolderPath, LifecyclePhases.Integrating);
        using var cancellation = new CancellationTokenSource();

        stack.Worker.ApplyOutcome(new AutoReviewPostProcessingRequest(
                Project, card.Id, _watchPath, clock.GetUtcNow().UtcDateTime,
                "phase-test", Attempt: 0),
            PostProcessingCardResult.Deferred(PostProcessingCardResult.AwaitingIntegrationCompletion),
            cancellation.Token);
        cancellation.Cancel();

        Assert.Equal(LifecyclePhases.Integrating,
            stack.Scanner.FindJob(card.Id, _watchPath)!.Phase);
    }

    [Fact]
    public async Task Refused_integration_transition_waits_for_its_owner_without_spending_resume_budget()
    {
        var clock = new FakeTimeProvider();
        var integrations = 0;
        var stack = Build(_ =>
        {
            integrations++;
            return Task.FromResult(MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Merged, mergedSha: new string('a', 40)));
        }, clock: clock, guardedTransitions: true);
        var card = SeedPassedDelivery(stack, "integration-owner");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));
        var task = stack.Scanner.FindJob(card.Id, _watchPath)!;

        for (var pass = 0; pass < 12; pass++)
        {
            var outcome = await stack.Resume.ResumeAsync(task, "integration-owner-test");
            Assert.Equal(AutoReviewDeliveryResumeService.Reasons.IntegrationOwnedWait, outcome.Reason);
            clock.Advance(TimeSpan.FromMinutes(10));
        }

        Assert.Equal(1, integrations);
        Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
        Assert.Equal(LifecyclePhases.Integrating, stack.Scanner.FindJob(card.Id, _watchPath)!.Phase);
        var retry = Assert.IsType<AutoReviewResumeRetryRecord>(
            AutoReviewResumeRetryStore.Read(card.FolderPath, card.ReviewAttemptId));
        Assert.True(retry.WaitingForIntegration);
        Assert.Equal(0, retry.Attempts);
        Assert.True(retry.NextAtUtc > clock.GetUtcNow() - TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task Rewritten_origin_push_resumes_card_without_a_manual_fetch()
    {
        var clock = new FakeTimeProvider();
        var stack = Build(clock: clock, guardedTransitions: true);
        var card = SeedPassedDelivery(stack, "rewritten-origin");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));

        var first = await stack.Resume.ResumeAsync(
            stack.Scanner.FindJob(card.Id, _watchPath)!, "before-push");
        Assert.Equal(AutoReviewDeliveryResumeService.Reasons.IntegrationOwnedWait, first.Reason);
        Assert.Equal(TaskStates.AutoReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
        var retry = Assert.IsType<AutoReviewResumeRetryRecord>(
            AutoReviewResumeRetryStore.Read(card.FolderPath, card.ReviewAttemptId));
        Assert.NotNull(retry.NextAtUtc);
        Assert.Equal(IntegrationStatuses.MergedLocally, Status(stack, card.Id).Status);

        Git(_repo, "config", $"url.file://{_origin}.insteadOf", "rewrite://fixture");
        Git(_repo, "remote", "set-url", "origin", "rewrite://fixture");
        var publishedSha = Git(_repo, "rev-parse", GitService.IntegrationLaneRef("develop"));
        var git = new GitService(NullLogger<GitService>.Instance, stack.Scanner, stack.Configuration);
        var runner = new MergeIntoDevelopRunner(git, stack.Pipeline,
            NullLogger<MergeIntoDevelopRunner>.Instance);
        var pushed = await runner.PushIntegrationBranchAsync(
            Project, card.Id, card.FolderPath, _watchPath, "develop",
            approvedSha: publishedSha);

        Assert.True(pushed.Success, pushed.Error);
        Assert.Equal("pushed", pushed.Status);
        Assert.Equal(publishedSha, Git(_origin, "rev-parse", "develop"));
        Assert.Equal(publishedSha, Git(_repo, "rev-parse", "origin/develop"));
        Assert.Equal(IntegrationStatuses.Integrated, Status(stack, card.Id).Status);

        var resumed = await stack.Resume.RunOnceAsync("scheduled-resume");
        Assert.Equal(1, resumed.Completed);
        Assert.Equal(TaskStates.HumanReview, stack.Scanner.FindJob(card.Id, _watchPath)!.State);
        Assert.Null(AutoReviewResumeRetryStore.Read(
            stack.Scanner.FindJob(card.Id, _watchPath)!.FolderPath, card.ReviewAttemptId));
    }

    /// <summary>
    /// A complete, freshly constructed service stack. Calling this a second time
    /// is the restart: the durable workspace, the authority file and the git
    /// repository are shared; nothing else is.
    /// </summary>
    private Stack Build(
        Func<RemoteDeliveryIntegrationRequest, Task<MergeIntoIntegrationResult>>? integrate = null,
        GitOriginStore? originStore = null,
        TimeProvider? clock = null,
        bool guardedTransitions = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _repo,
            ["WatchPaths:0:RepositoryPath"] = _repo,
            ["TaskRepository"] = _root,
            ["ReviewDecisionOrchestrator:Enabled"] = "true",
            ["ReviewDecisionOrchestrator:CallsPerHour"] = "100",
        }).Build();

        var scanner = new TaskScannerService(
            configuration,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
        settings.SetIntegrationBranch(Project, "develop");
        settings.SetAutoPushStrategy(Project, AutoPushStrategies.Never);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, configuration);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var integration = new TaskIntegrationStatusService(
            git, settings, pipeline, NullLogger<TaskIntegrationStatusService>.Instance,
            originStore: originStore);
        var authority = new AttemptAuthorityService(
            configuration, NullLogger<AttemptAuthorityService>.Instance);
        // The state machine writes the lane_changed rows a journaled
        // continuation reads back to tell a landed move from a missing one;
        // production wires the same TimelineLog into it.
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance,
            timeline: timeline,
            integrationStatus: guardedTransitions ? integration : null,
            configuration: guardedTransitions ? configuration : null,
            attemptAuthority: guardedTransitions ? authority : null);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(configuration, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
        var transitions = new TaskTransitionService(
            scanner,
            states,
            mutations,
            git,
            settings,
            NullLogger<TaskTransitionService>.Instance,
            integrationStatus: integration,
            timeline: timeline,
            pipelineLog: pipeline,
            attemptAuthority: authority);
        var escalation = new HumanReviewEscalation(
            states, transitions, _root, NullLogger<HumanReviewEscalation>.Instance, scanner);
        var runner = new MergeIntoDevelopRunner(
            git,
            pipeline,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            integrationWorktrees: new IntegrationWorktreeProvider(git));
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            integrate ?? (request => runner.RunAsync(
                request.Project,
                request.JobId,
                request.JobFolderPath,
                request.WatchPath,
                request.IntegrationBranch,
                CancellationToken.None,
                request.IntegrationStrategy,
                request.PipelineType)),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            recordFailure: (request, failureCode, summary, detail) =>
            {
                var now = DateTime.UtcNow;
                pipeline.RecordStep(request.JobFolderPath, new PipelineStepExecution
                {
                    StepId = PipelineCatalogue.MergeIntoDevelopStepId,
                    Kind = StepKind.Tool,
                    Status = PipelineStepStatus.Failed,
                    StartedAt = now,
                    CompletedAt = now,
                    Verdict = failureCode,
                    VerdictSummary = summary,
                    Reason = detail,
                    FailureCode = failureCode,
                });
            }, configuration: configuration);
        var resume = new AutoReviewDeliveryResumeService(
            scanner,
            authority,
            integration,
            settings,
            coordinator,
            transitions,
            escalation,
            NullLogger<AutoReviewDeliveryResumeService>.Instance,
            time: clock, configuration: configuration);

        var indexCache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, configuration);
        scanner.SetIndexCache(indexCache);
        var prompts = new RuntimePromptService(configuration, NullLogger<RuntimePromptService>.Instance);
        var orchestrator = new ReviewDecisionOrchestrator(
            scanner,
            states,
            new AgentStudio.TaskAccess.TaskAccessService(
                scanner,
                mutations,
                states,
                transitions,
                indexCache,
                NullLogger<AgentStudio.TaskAccess.TaskAccessService>.Instance),
            new OrchestratorChatLog(NullLogger<OrchestratorChatLog>.Instance),
            prompts,
            new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance),
            new AutoReviewStatusSnapshot(),
            configuration,
            NullLogger<ReviewDecisionOrchestrator>.Instance,
            attemptAuthority: authority,
            integrationStatus: integration);
        orchestrator.CliRunner = (_, _) => Task.FromResult("");
        var worker = new AutoReviewPostProcessingWorker(
            new AutoReviewPostProcessingQueue(),
            orchestrator,
            scanner,
            mutations,
            configuration,
            NullLogger<AutoReviewPostProcessingWorker>.Instance,
            reviewExecutorRegistry: null,
            deliveryResume: resume);

        return new Stack(scanner, authority, integration, pipeline, timeline, resume, orchestrator, worker,
            transitions, mutations, configuration);
    }

    private static object CommitRecord(string sha) => new
    {
        sha,
        shortSha = sha[..8],
        message = "delivery",
        filesChanged = 1,
        files = Array.Empty<object>(),
        at = DateTimeOffset.UtcNow,
        attribution = "automatic",
        confidence = 1,
    };

    private sealed class CollectingLogger<T>(List<string> entries) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries) entries.Add(formatter(state, exception));
        }
    }

    private sealed record SeededCard(
        string Id,
        string TaskKey,
        string FolderPath,
        string DeliverySha,
        string ReviewAttemptId);

    private sealed record Stack(
        TaskScannerService Scanner,
        AttemptAuthorityService Authority,
        TaskIntegrationStatusService Integration,
        PipelineExecutionLog Pipeline,
        TimelineLog Timeline,
        AutoReviewDeliveryResumeService Resume,
        ReviewDecisionOrchestrator Orchestrator,
        AutoReviewPostProcessingWorker Worker,
        TaskTransitionService Transitions,
        TaskMutationService Mutations,
        IConfigurationRoot Configuration);

    private static string Git(string cwd, params string[] args)
    {
        var (exitCode, stdout, stderr) = RunGit(cwd, args);
        Assert.True(exitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    private static int Git(string cwd, string[] args, bool allowFailure)
    {
        var (exitCode, _, stderr) = RunGit(cwd, args);
        Assert.True(allowFailure || exitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return exitCode;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunGit(string cwd, string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Restart drill cleanup is best-effort."); }
    }
}
