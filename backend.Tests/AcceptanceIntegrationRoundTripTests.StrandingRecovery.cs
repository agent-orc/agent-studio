extern alias EngineAssembly;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;
using AgentStudio.TestSupport;
using AgentStudio.Watcher;
using Contract = AgentStudio.TaskServer.Contracts;
using EngineOperatorLoop = EngineAssembly::AgentStudio.OrchestratorEngine.AiOperatorDecisionLoop;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(DesignReviewDecisions.RuleChange, "accept")]
    [InlineData(DesignReviewDecisions.ReviewUi, "waive")]
    public async Task Published_delivery_waits_in_human_review_for_its_design_decision(string kind, string choice)
    {
        var sha = PublishDelivery("design.txt", "delivered work\n");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _tempDir,
            ["DesignReviewDecisions:Mode"] = "Active",
        }).Build();
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var store = new StudioDecisionStore(config, projects);
        var clock = new FakeTimeProvider(new DateTimeOffset(VerificationFixtureAtUtc));
        var decisions = new DesignReviewDecisions(store, new TeamDecisionCoordinator(store, null!, clock),
            projects, clock, config, null!);
        using var services = new ServiceCollection().AddLogging().AddSingleton(decisions).BuildServiceProvider();
        var deps = Build(sha, initialState: TaskStates.AutoReview, reviewPlan: OwnBuildTestPlan(),
            reviewVerdicts: OwnBuildTestVerdicts(), services: services, authorityClock: () => clock.GetUtcNow().UtcDateTime);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var record = await decisions.DecideAsync(card, new DesignDecisionGrounds(kind, sha, false, "DR-23",
            [new("DR-23", "Corner scale")], [], [], null), () => sha, _ => [], default);
        Assert.Equal(StudioDecisionStatuses.Open, record.Status);

        var stranding = StrandingFixture(deps, time: clock);
        clock.Advance(TimeSpan.FromMinutes(45));
        Assert.Equal(1, await stranding.Watchdog.RunOnceAsync());
        var moved = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, moved.State);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", sha, GitService.IntegrationLaneRef("develop")).Code);
        var lane = Assert.Single(deps.Timeline.ReadAll(moved.FolderPath), entry => entry.Kind == TimelineEventKinds.LaneChanged);
        Assert.Equal(record.Id, lane.Details!["designDecisionIds"]);
        Assert.Contains(kind, lane.Details["designDecisionReason"]);
        Assert.Contains(record.Question, lane.Details["designDecisionReason"]);
        var blocked = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.DesignDecisionRequired, blocked.Status);
        Assert.Contains(record.Id, blocked.Message);
        Assert.Equal(record.Id, blocked.DesignDecision?.Id);
        Assert.Equal(record.Question, blocked.DesignDecision?.Question);
        Assert.Equal(kind, blocked.DesignDecision?.Kind);
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        await TaskEndpointHelpers.MoveResult(blocked).ExecuteAsync(context);
        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal("design-decision-required", body.RootElement.GetProperty("code").GetString());
        Assert.Equal(blocked.Message, body.RootElement.GetProperty("error").GetString());
        var decision = body.RootElement.GetProperty("decision");
        Assert.Equal(record.Id, decision.GetProperty("id").GetString());
        Assert.Equal(kind, decision.GetProperty("kind").GetString());
        Assert.Equal(record.Question, decision.GetProperty("question").GetString());
        Assert.True(decision.GetProperty("blocksAcceptance").GetBoolean());
        var preview = deps.Transitions.PreviewCompletion(moved);
        Assert.Equal(CompletionAdmissionStages.Decision, preview.Stage);
        Assert.False(preview.OverrideAllowed);
        Assert.Equal(MoveJobStatus.DesignDecisionRequired,
            (await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
                operatorOverride: true, reason: "I reviewed the delivery.")).Status);
        clock.Advance(TimeSpan.FromMinutes(60));
        Assert.Equal(0, await stranding.Watchdog.RunOnceAsync());
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Single(stranding.Records.All());
        Assert.Single(deps.Timeline.ReadAll(moved.FolderPath), entry => entry.Kind == TimelineEventKinds.LaneChanged);

        Assert.True(store.Override(record, record.Timeline.Count,
            new StudioDecisionStep("owner-override", clock.GetUtcNow().UtcDateTime, StudioDecisionStatuses.Overridden,
                choice, "Reviewed the cited rule.", []) { RuleId = choice == "waive" ? "DR-23" : null }, []));
        var resolved = Assert.Single(decisions.ForDelivery(moved, deps.Authority));
        Assert.False(resolved.BlocksAcceptance);
        Assert.Equal(choice, resolved.Choice);
        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.True(accepted.Status == MoveJobStatus.Success, accepted.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stranding_watchdog_starts_missing_review_in_both_transition_modes(bool engineMode)
    {
        var deliverySha = PublishDelivery("stranded-review.txt", "delivered work\n");
        var clock = VerificationFixtureAtUtc;
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            seedContent: false, engineMode: engineMode, authorityClock: () => clock);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            VerificationFixtureAtUtc, NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var batches = new BatchGateStore(_tempDir);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, batches, null!, deps.Settings, deps.Pipeline,
            new AutoReviewPostProcessingQueue(), deps.Transitions, null!, null!,
            records, receipts, deps.Configuration, NullLogger<AutoReviewStrandingWatchdog>.Instance);

        Assert.Equal(1, await watchdog.RunOnceAsync());
        Assert.Equal(AttemptLifecycleState.Pending,
            deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.State);
        Assert.Contains(records.All(), record => record.Action == AutoReviewStrandingAction.StartStep.ToString());
    }

    [Fact]
    public async Task Stranding_watchdog_schedules_unscheduled_current_delivery_infrastructure_retry_once()
    {
        var clock = VerificationFixtureAtUtc;
        var deliverySha = PublishDelivery("stranded-infra-review.txt", "delivered work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            seedContent: false, authorityClock: () => clock);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            clock.AddMinutes(-90), NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;
        var created = deps.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey, run.RepositoryId, deliverySha, run.AttemptId,
            AttemptAuthorityService.Hash("requirements"), AttemptAuthorityService.Hash("policy"),
            run.EvidenceDigests, "initial-infra-review"));
        Assert.True(created.Accepted);
        var claimed = deps.Authority.ClaimReview(created.AttemptId, "reviewer", "host", 60,
            "claim-infra-review").ReviewAttempt!;
        var settled = deps.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence,
                claimed.AuthorityEpoch, "settle-infra-review"),
            deliverySha, ReviewTerminalOutcome.InfrastructureFailure,
            "ToolUnavailable", "Review host lost its toolchain."));
        Assert.True(settled.Accepted);
        clock = VerificationFixtureAtUtc.AddMinutes(45);

        var lifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            lifecycle, new BatchGateStore(_tempDir), null!, deps.Settings,
            deps.Pipeline, new AutoReviewPostProcessingQueue(), deps.Transitions,
            null!, null!, records, receipts, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance);

        Assert.Equal(1, await watchdog.RunOnceAsync());
        Assert.Equal(0, await watchdog.RunOnceAsync());
        Assert.True(deps.Authority.HasScheduledReviewInfrastructureRetry(claimed.AttemptId));
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        var intervention = Assert.Single(records.All());
        Assert.Equal(AutoReviewStrandingAction.StartStep.ToString(), intervention.Action);
        Assert.Contains("ReviewInfra/ToolUnavailable", intervention.Done);
        Assert.Contains("Review host lost its toolchain", intervention.Done);
        Assert.Contains(deps.Timeline.ReadAll(card.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.StallInterventionRecorded
            && entry.Summary.Contains("ReviewInfra/ToolUnavailable"));
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("monolith")]
    [InlineData("engine")]
    [InlineData("engine-with-new-hold")]
    public async Task Stranding_park_receipt_can_recover_the_unchanged_delivery(string route)
    {
        var clock = VerificationFixtureAtUtc;
        var deliverySha = PublishDelivery("stranded-review-retry.txt", "delivered work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            seedContent: false, authorityClock: () => clock);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            clock.AddMinutes(-90), NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var run = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;
        var created = deps.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            TaskKey, run.RepositoryId, deliverySha, run.AttemptId,
            AttemptAuthorityService.Hash("requirements"), AttemptAuthorityService.Hash("policy"),
            run.EvidenceDigests, "initial-failed-review"));
        Assert.True(created.Accepted);
        var claimed = deps.Authority.ClaimReview(created.AttemptId, "reviewer", "host", 60,
            "claim-failed-review").ReviewAttempt!;
        Assert.True(deps.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence,
                claimed.AuthorityEpoch, "settle-failed-review"),
            deliverySha, ReviewTerminalOutcome.ProductFailure,
            "ReviewFailed", "Review host failed to finish.")).Accepted);
        clock = VerificationFixtureAtUtc.AddMinutes(45);

        var lifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var escalation = new HumanReviewEscalation(deps.States, deps.Transitions,
            _tempDir, NullLogger.Instance, deps.Scanner);
        var watchdogTime = new FakeTimeProvider(new DateTimeOffset(clock));
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            lifecycle, new BatchGateStore(_tempDir), null!, deps.Settings,
            deps.Pipeline, new AutoReviewPostProcessingQueue(), deps.Transitions,
            null!, escalation, records, receipts, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, time: watchdogTime);

        Assert.Equal(1, await watchdog.RunOnceAsync());
        var first = Assert.Single(records.All());
        var parked = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, parked.State);
        Assert.Equal(HumanReviewEscalationCategories.Environmental,
            parked.ParkedBlocker?.BlockerType);
        Assert.Equal(ParkedBlockerConditionKinds.ReviewRetryAvailable,
            parked.ParkedBlocker?.ConditionKind);
        var recall = new ParkedBlockerProbe(attempts: deps.Authority).Evaluate(
            ParkedBlockerCatalog.ConditionFor(HumanReviewEscalationCategories.AutoReviewStranded),
            new ParkedBlockerContext(TaskKey: TaskKey), clock);
        Assert.Equal(ParkedBlockerStatuses.Recallable, recall.Status);
        Assert.True(first.Undoable);
        Assert.Contains("Last run completed at", parked.ParkedBlocker?.Reason);
        Assert.Contains("Last review ended as ReviewFailed", parked.ParkedBlocker?.Reason);

        if (route != "manual")
        {
            var engine = route.StartsWith("engine", StringComparison.Ordinal);
            if (engine) deps.Configuration["Orchestration:Transitions:OperatorDecision"] = "Engine";
            var services = new ServiceCollection();
            ParkedCardRecallSweep sweep = null!;
            services.AddSingleton<IAiOperatorEffect>(_ => sweep);
            using var provider = services.BuildServiceProvider();
            var applier = new MonolithOrchestrationApplier(deps.Scanner, deps.Transitions, deps.Mutations,
                deps.Timeline, deps.Authority, lifecycle, escalation, null!, null!, null!, deps.Settings,
                null!, null!, null!, watchdogTime, deps.Configuration, provider, log);
            var decisionsPath = Path.Combine(_tempDir, "recall-occurrences");
            var store = new MonolithOrchestrationStore(decisionsPath, watchdogTime, applier);
            sweep = new ParkedCardRecallSweep(deps.Scanner, new ParkedBlockerProbe(attempts: deps.Authority),
                NullLogger<ParkedCardRecallSweep>.Instance, deps.Timeline, clock: watchdogTime,
                reviewRetry: watchdog, attempts: deps.Authority, interventions: records,
                decisions: new AiOperatorDecisionGateway(deps.Configuration, store));
            Assert.True(Assert.Single(sweep.Sweep()).IsRecallable);
            Assert.Equal(TaskStates.Escalated, deps.Scanner.FindJob(Slug, _watchPath)!.State);

            await sweep.RunOnceAsync();
            if (engine)
            {
                await sweep.RunOnceAsync();
                Assert.Equal(TaskStates.Escalated, deps.Scanner.FindJob(Slug, _watchPath)!.State);
                Assert.Equal(claimed.AttemptId, deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
                Assert.True(Assert.Single(records.All()).Undoable);

                // A restarted authority can apply the persisted decision.
                var restarted = new MonolithOrchestrationStore(decisionsPath, watchdogTime, applier);
                var pending = Assert.Single(restarted.List(Project, null));
                Assert.Equal("pending", pending.Status);
                var claim = restarted.Claim(new Contract.OrchestrationClaimRequest("engine_test", "instance",
                    [Contract.OrchestrationStage.OperatorDecision]));
                Assert.Equal(pending.RunId, claim.Run?.RunId);
                var decision = await new EngineOperatorLoop().ExecuteAsync(claim.Run!, default);
                Assert.Equal("Act:return-to-auto-review", AiOperatorDecisionGateway.ReadDecision(decision.OutputJson).ReceiptAction);

                if (route == "engine-with-new-hold")
                {
                    var marker = ParkedBlockerMarker.TryRead(parked.FolderPath)!;
                    ParkedBlockerMarker.Write(parked.FolderPath, marker with { NeedsInputFile = "needs-input.md" });
                }

                var completion = new Contract.CompleteOrchestrationStageRequest("engine_test", "instance",
                    claim.Lease!.LeaseId, claim.Lease.Fence, Contract.OrchestrationStage.OperatorDecision,
                    decision.Action, decision.OutputJson, "complete-recall");
                var completed = await restarted.CompleteAsync(pending.RunId, completion, default);
                if (route == "engine-with-new-hold")
                {
                    Assert.Equal("cancelled", completed.Status);
                    Assert.Equal(TaskStates.Escalated, deps.Scanner.FindJob(Slug, _watchPath)!.State);
                    Assert.Equal(claimed.AttemptId, deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
                    Assert.True(Assert.Single(records.All()).Undoable);
                    return;
                }
                Assert.Equal("completed", completed.Status);
                var replay = await restarted.CompleteAsync(pending.RunId, completion, default);
                Assert.Equal(completed with { StageResults = null }, replay with { StageResults = null });
                Assert.Equal(Assert.Single(completed.StageResults!), Assert.Single(replay.StageResults!));
            }

            var resumed = deps.Authority.GetTaskProjection(TaskKey);
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
            Assert.Equal(run.AttemptId, resumed.CurrentRunAttempt?.AttemptId);
            Assert.NotEqual(claimed.AttemptId, resumed.CurrentReviewAttempt?.AttemptId);
            Assert.Equal(AttemptLifecycleState.Pending, resumed.CurrentReviewAttempt?.State);

            await sweep.RunOnceAsync();
            Assert.Equal(resumed.CurrentReviewAttempt?.AttemptId,
                deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
            Assert.False(Assert.Single(records.All()).Undoable);
            var recalled = deps.Scanner.FindJob(Slug, _watchPath)!;
            var receipt = Assert.Single(deps.Timeline.ReadAll(recalled.FolderPath), entry =>
                entry.Actor == "studio-recall" && entry.Details?.GetValueOrDefault("status") == "sent");
            Assert.Equal("review-retry-available", receipt.Details!["conditionKind"]);
            Assert.Equal("A1", receipt.Details["autonomy"]);
            Assert.Equal("return-to-auto-review", receipt.Details["action"]);
            return;
        }

        var undone = await watchdog.UndoParkAsync(first.Id, "operator");
        Assert.True(undone.Undone, undone.Message);
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.False((await watchdog.UndoParkAsync(first.Id, "operator")).Undone);

        Assert.Equal(0, await watchdog.RunOnceAsync());
        clock = clock.AddMinutes(31);
        watchdogTime.Advance(TimeSpan.FromMinutes(31));

        // A second visit gets a distinct receipt, then Retry review mints a
        // successor from the same immutable run without a coding attempt.
        card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            clock.AddMinutes(-90), NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        Assert.Equal(1, await watchdog.RunOnceAsync());
        var second = records.All().Single(record => record.Id != first.Id);
        var result = await watchdog.RetryParkedReviewAsync(deps.Scanner.FindJob(Slug, _watchPath)!);
        Assert.True(result.Started, result.Reason);
        var projection = deps.Authority.GetTaskProjection(TaskKey);
        Assert.Equal(run.AttemptId, projection.CurrentRunAttempt?.AttemptId);
        Assert.NotEqual(claimed.AttemptId, projection.CurrentReviewAttempt?.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, projection.CurrentReviewAttempt?.State);
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.False((await watchdog.UndoParkAsync(second.Id, "operator")).Undone);
    }

    [Fact]
    public async Task Stranding_watchdog_requests_new_review_when_passed_review_covers_older_run()
    {
        var deliverySha = PublishDelivery("stranded-new-run.txt", "delivered work\n");
        var clock = VerificationFixtureAtUtc;
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            authorityClock: () => clock);
        var olderReview = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.Equal(ReviewTerminalOutcome.Pass, olderReview.Outcome);
        var acquired = deps.Authority.AcquireRun(TaskKey, "PROJ-FIXTURE", null,
            "agent-runner-01", "host-fixture", 60, "new-run-fixture").RunAttempt!;
        var settled = deps.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(acquired.AttemptId, acquired.LastFence,
                acquired.AuthorityEpoch, "settle-new-run-fixture"),
            Outcome = "done",
            ResultSha = deliverySha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope("PROJ-FIXTURE",
                acquired.AttemptId, Git(_repo, "rev-parse", $"{deliverySha}^").Out.Trim(),
                deliverySha, $"refs/heads/{DeliveryRef}", null,
                new string('a', 64), RepositoryUrl: _origin),
        });
        Assert.True(settled.Accepted);
        Assert.Equal(olderReview.AttemptId,
            deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);

        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            VerificationFixtureAtUtc, NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, new BatchGateStore(_tempDir), null!, deps.Settings,
            deps.Pipeline, new AutoReviewPostProcessingQueue(), deps.Transitions,
            null!, null!, records, receipts, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance);

        Assert.Equal(1, await watchdog.RunOnceAsync());
        var currentReview = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.NotEqual(olderReview.AttemptId, currentReview.AttemptId);
        Assert.Equal(acquired.AttemptId, currentReview.SourceRunAttemptId);
        Assert.Equal(deliverySha, currentReview.Subject.ExpectedResultSha);
        Assert.Contains(records.All(), record => record.Action == AutoReviewStrandingAction.StartStep.ToString());
    }

    /// <summary>
    /// AGT-3740 - AGT-3243 on 10.11.2026: a passed review that ran its own
    /// build and tests sat in Auto Review without a delivery settlement record.
    /// The watchdog re-entered the batch, batch admission refused it with
    /// BuildTestNotDeferred, and the card escalated after 70 minutes on every
    /// lane visit. Its journaled verdicts admit per-task integration, so the
    /// watchdog integrates it with that evidence and never tries the batch.
    /// </summary>
    [Fact]
    public async Task Stranding_watchdog_integrates_a_passed_review_that_ran_its_own_build_tests()
    {
        var deliverySha = PublishDelivery("own-build-tests.txt", "delivered work\n");
        var clock = VerificationFixtureAtUtc;
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            reviewPlan: OwnBuildTestPlan(), reviewVerdicts: OwnBuildTestVerdicts(),
            authorityClock: () => clock);
        var stranding = StrandingFixture(deps);
        Assert.Null(RemoteDeliverySettlementStore.Read(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath));

        Assert.Equal(1, await stranding.Watchdog.RunOnceAsync());

        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.NotEqual(TaskStates.AutoReview, card.State);
        Assert.NotEqual(TaskStates.Escalated, card.State);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha,
            GitService.IntegrationLaneRef("develop")).Code);
        var record = Assert.Single(stranding.Records.All());
        Assert.Equal(AutoReviewStrandingAction.IntegratePerTask.ToString(), record.Action);
        Assert.Equal(StallInterventionStatuses.Verified, record.Status);
        Assert.StartsWith("Review ran its own build and tests (Test selection requires the full suite); "
            + "this card goes to per-task integration.", record.Done);
        Assert.DoesNotContain("BuildTestNotDeferred", record.Done);
        Assert.Empty(stranding.Batches.ListPending());
        var route = Assert.Single(stranding.Batches.ListFallbackCauses(Project));
        Assert.Equal(PerTaskFallbackRules.ReviewRanBuildTests, route.Rule);
        Assert.Contains("this card goes to per-task integration", route.Event);
    }

    /// <summary>
    /// AGT-3740: without a journaled report no recorded verdict can admit the
    /// delivery per task. The card gets a re-planned review instead of an
    /// escalation, and the next sweep leaves the card to that review.
    /// </summary>
    [Fact]
    public async Task Stranding_watchdog_replans_a_passed_review_without_a_recorded_verdict()
    {
        var deliverySha = PublishDelivery("own-build-tests-replan.txt", "delivered work\n");
        var clock = VerificationFixtureAtUtc;
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview,
            reviewPlan: OwnBuildTestPlan(), reviewVerdicts: OwnBuildTestVerdicts(),
            authorityClock: () => clock);
        var passed = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        File.Delete(RemoteReviewSettlementJournal.PathFor(folder, passed.AttemptId));
        var stranding = StrandingFixture(deps);

        Assert.Equal(1, await stranding.Watchdog.RunOnceAsync());

        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, card.State);
        var replanned = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        Assert.NotEqual(passed.AttemptId, replanned.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, replanned.State);
        Assert.Equal(deliverySha, replanned.Subject.ExpectedResultSha);
        // A fresh plan is sealed for the new review; the old one never deferred.
        Assert.Null(replanned.Subject.Plan);
        var record = Assert.Single(stranding.Records.All());
        Assert.Equal(AutoReviewStrandingAction.IntegratePerTask.ToString(), record.Action);
        Assert.Equal(StallInterventionStatuses.Verified, record.Status);
        Assert.StartsWith("Review ran its own build and tests (Test selection requires the full suite); "
            + "this card goes to a re-planned review.", record.Done);
        Assert.Contains("this card goes to a re-planned review",
            Assert.Single(stranding.Batches.ListFallbackCauses(Project)).Event);

        // The re-planned review owns the card now: no second intervention.
        Assert.Equal(0, await stranding.Watchdog.RunOnceAsync());
        Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Single(stranding.Records.All());
    }

    /// <summary>
    /// AGT-3740: the batch queue's own refusal names the rule and the route
    /// instead of an empty "Batch admission failed: BuildTestNotDeferred."
    /// </summary>
    [Fact]
    public void Batch_admission_refusal_of_a_review_that_ran_its_own_build_tests_names_the_route()
    {
        Assert.Equal("Review ran its own build and tests (Test selection requires the full suite); "
                + "this card goes to per-task integration.",
            BatchGatePolicy.AdmissionRefusal(BatchExclusionReason.BuildTestNotDeferred,
                OwnBuildTestPlan().BuildTestDeferralDisabledReason));
        Assert.Equal("Review ran its own build and tests (the review plan recorded no batch deferral rule); "
                + "this card goes to per-task integration.",
            BatchGatePolicy.AdmissionRefusal(BatchExclusionReason.BuildTestNotDeferred, null));
        Assert.Equal("Batch admission failed: ReviewNotPassed.",
            BatchGatePolicy.AdmissionRefusal(BatchExclusionReason.ReviewNotPassed, null));
    }

    /// <summary>A sealed plan that kept build and tests in the review, as AGT-3243's did.</summary>
    private static Contract.ReviewPlanDto OwnBuildTestPlan() => new(
        [
            new Contract.ReviewCommandDto("build-tests-1", "build-tests", "dotnet",
                ["build", "agent-taskboard.sln", "--no-restore"]),
            new Contract.ReviewCommandDto("requirement-fit", "requirement-fit", "codex", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect),
        ],
        ["build-tests", "requirement-fit"],
        BuildTestDeferredToBatch: false,
        BuildTestDeferralDisabledReason: "Test selection requires the full suite.");

    private static Contract.ReviewVerdictDto[] OwnBuildTestVerdicts() =>
    [
        new("build-tests", "pass", "Product", "The six build and test commands passed."),
        new("requirement-fit", "pass", "Product", "The fixture delivery answers its brief."),
    ];

    private StrandingStack StrandingFixture(Deps deps, IEngineDeliveryIntegration? engine = null, TimeProvider? time = null)
    {
        deps.Settings.SetBatchGate(Project, new BatchGateFormationOptions(
            Enabled: true, DocumentationOnly: false, Scope: "code"));
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "enteredLaneAt",
            VerificationFixtureAtUtc, NullLogger.Instance));
        deps.Scanner.InvalidateCache();
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var escalation = new HumanReviewEscalation(deps.States, deps.Transitions, deps.Configuration,
            NullLogger<HumanReviewEscalation>.Instance, deps.Scanner);
        var resume = new AutoReviewDeliveryResumeService(deps.Scanner, deps.Authority, deps.Integration,
            deps.Settings, coordinator, deps.Transitions, escalation,
            NullLogger<AutoReviewDeliveryResumeService>.Instance, configuration: deps.Configuration);
        var batches = new BatchGateStore(Path.Combine(_tempDir, "batch-gate"));
        var records = new StallInterventionStore(() => _tempDir);
        var log = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var projector = new WatcherActivityProjector(log, deps.Scanner, deps.Configuration,
            NullLogger<WatcherActivityProjector>.Instance);
        var receipts = new StallInterventionReceipts(log, projector, deps.Scanner, deps.Timeline,
            NullLogger<StallInterventionReceipts>.Instance);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        // No batch pilot: a review that ran its own build and tests must never reach it.
        var watchdog = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, batches, null!, deps.Settings, deps.Pipeline,
            new AutoReviewPostProcessingQueue(), deps.Transitions, resume, escalation,
            records, receipts, deps.Configuration, NullLogger<AutoReviewStrandingWatchdog>.Instance,
            coordinator, time: time, engine: engine);
        return new StrandingStack(watchdog, records, batches);
    }

    private sealed record StrandingStack(
        AutoReviewStrandingWatchdog Watchdog, StallInterventionStore Records, BatchGateStore Batches);
}
