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
using AgentStudio.TestSupport;
using AgentStudio.Watcher;
using Contract = AgentStudio.TaskServer.Contracts;
using EngineOperatorLoop = EngineAssembly::AgentStudio.OrchestratorEngine.AiOperatorDecisionLoop;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stale_delivery_verdict_requests_a_fresh_review_and_records_the_handoff()
    {
        var deliverySha = PublishDelivery("stale-handoff.txt", "new delivery\n");
        var deps = Build(deliverySha, guarded: true);
        var previous = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt;
        Assert.NotNull(previous);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var stranding = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, null!, null!, deps.Settings, deps.Pipeline, null!,
            deps.Transitions, null!, null!, null!, null!, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);

        Assert.Equal(1, await reconciler.RunOnceAsync());

        await WaitUntilAsync(() => deps.Timeline.ReadAll(
            deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath)
            .Any(entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested));

        var returned = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.AutoReview, returned.State);
        var requested = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt;
        Assert.NotNull(requested);
        Assert.NotEqual(previous.AttemptId, requested.AttemptId);
        Assert.Equal(AttemptLifecycleState.Pending, requested.State);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha,
            GitService.IntegrationLaneRef("develop")).Code);
        var timeline = deps.Timeline.ReadAll(returned.FolderPath).ToArray();
        var integratedAt = Array.FindIndex(timeline, entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded);
        var reviewedAt = Array.FindIndex(timeline, entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested);
        Assert.True(integratedAt >= 0 && reviewedAt > integratedAt);
        Assert.Contains(deps.Timeline.ReadAll(returned.FolderPath),
            entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested);

        // A restarted reconciler sees the durable lane change but the review
        // phase prevents a second integration or ReviewAttempt.
        var restarted = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);
        Assert.Equal(0, await restarted.RunOnceAsync());
        Assert.Equal(requested.AttemptId,
            deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt?.AttemptId);
    }

    /// <summary>
    /// AGT-3621 - newcomer playthrough H5: the delivery chain promoted an
    /// integrated card with a stale-verdict park and its Auto Review phase
    /// `integrating` still set. Nobody accepted it, yet the backstop read the
    /// phase as an interrupted acceptance and moved it to Accepted.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Promotion_waits_for_a_person_and_is_not_accepted_by_the_backstop()
    {
        var deliverySha = PublishDelivery("promotion.txt", "integrated delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, guarded: true, initialState: TaskStates.AutoReview);
        var integrating = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Mutations.SetJobPhase(integrating.FolderPath, LifecyclePhases.Integrating);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            timeline: deps.Timeline);

        Assert.Equal(1, await reconciler.RunOnceAsync());

        var promoted = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, promoted.State);
        Assert.Null(promoted.Phase);
        Assert.NotNull(promoted.ParkedBlocker);
        Assert.Equal(LaneChangeCauses.Promoted, promoted.ParkedBlocker!.Cause);
        Assert.Equal(DeliveryChainReasons.Integrated, promoted.ParkedBlocker.CauseDetail);
        Assert.Equal(DeliveryChainReconciler.PromotionReason, promoted.ParkedBlocker.Reason);
        Assert.DoesNotContain(deps.Timeline.ReadAll(promoted.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.LaneChanged
            && entry.Details?.GetValueOrDefault(LaneChangeCauses.DetailQualifierKey) == DeliveryChainReasons.VerdictStale);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, deps.Merge, deps.Integration, deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance, deps.Transitions, deps.Timeline);
        backstop.RunOnce();

        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    /// <summary>
    /// AGT-3621 - a card promoted before the fix still carries the phase and the
    /// stale-verdict park. The backstop clears the phase and leaves the verdict
    /// to a person instead of accepting the card.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public void Backstop_clears_a_promotion_phase_instead_of_accepting_the_card()
    {
        var deliverySha = PublishDelivery("leaked-phase.txt", "integrated delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, guarded: true, initialState: TaskStates.AutoReview);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.HumanReview, _watchPath,
            cause: TimelineActors.System, reason: "delivery-verdict-stale: Integrate the current delivery and repeat review.",
            transitionCause: LaneChangeCauses.AcceptanceIntegrationFailed,
            transitionDetail: DeliveryChainReasons.VerdictStale).Status);
        card = deps.Scanner.FindJob(Slug, _watchPath)!;
        // The pre-fix promotion left this phase behind.
        deps.Mutations.SetJobPhase(card.FolderPath, LifecyclePhases.Integrating);
        Assert.True(AcceptedIntegrationBackstopPolicy.CarriesPromotionPhase(deps.Scanner.FindJob(Slug, _watchPath)!));

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner, deps.Settings, deps.Merge, deps.Integration, deps.Mutations, deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance, deps.Transitions, deps.Timeline);

        Assert.Equal(0, backstop.RunOnce());
        var waiting = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, waiting.State);
        Assert.Null(waiting.Phase);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stale_delivery_verdict_queues_a_merge_round_when_current_delivery_conflicts()
    {
        var deliverySha = PublishDelivery("shared.txt", "delivery version\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "develop version\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "develop edits shared");
        RunGit(_repo, "push", "-q", "origin", "develop");
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(deliverySha, guarded: true);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var stranding = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, null!, null!, deps.Settings, deps.Pipeline, null!,
            deps.Transitions, null!, null!, null!, null!, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);

        Assert.Equal(1, await reconciler.RunOnceAsync());

        // Promotion to Ready precedes the recovery event. Wait for the handoff
        // evidence as well, so the assertion does not race the background turn.
        await WaitUntilAsync(() =>
        {
            var current = deps.Scanner.FindJob(Slug, _watchPath);
            return current?.State == TaskStates.Ready
                && deps.Timeline.ReadAll(current.FolderPath)
                    .Any(entry => entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued);
        });

        var queued = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Ready, queued.State);
        Assert.Equal(ContinueModes.Steer, queued.PendingIntent?.Mode);
        Assert.Contains(deps.Timeline.ReadAll(queued.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued);
        Assert.DoesNotContain(deps.Timeline.ReadAll(queued.FolderPath),
            entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Stale_integration_gate_does_not_delay_another_card_in_the_same_pass()
    {
        var deliverySha = PublishDelivery("blocked-stale.txt", "new delivery\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, string.Empty, "passed", true, false));
        var deps = Build(deliverySha, gateRunner: gate, guarded: true);
        var integratedSha = Git(_repo, "rev-parse", "origin/develop").Out.Trim();
        const string secondId = "already-integrated";
        var secondFolder = Path.Combine(_watchPath, TaskStates.AutoReview, secondId);
        Directory.CreateDirectory(secondFolder);
        File.WriteAllText(Path.Combine(secondFolder, "task.json"), JsonSerializer.Serialize(new
        {
            id = secondId, key = "AGT-INTEGRATED", title = "Already integrated",
            state = TaskStates.AutoReview, order = 2, agent = "codex", mode = TaskModes.Coding,
            phase = LifecyclePhases.Integrating,
            projectName = Project, integrationBranch = "develop", codeActivityDetected = true,
            commit = Commit(integratedSha), commits = new[] { Commit(integratedSha) },
        }));
        deps.Scanner.InvalidateCache();
        var second = deps.Scanner.FindJob(secondId, _watchPath)!;
        Assert.Equal(IntegrationStatuses.Integrated,
            deps.Integration.BuildLookup([second])[second.TaskKey].Status);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var stranding = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, null!, null!, deps.Settings, deps.Pipeline, null!,
            deps.Transitions, null!, null!, null!, null!, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);

        try
        {
            Assert.Equal(2, await reconciler.RunOnceAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            await gate.Entered.WaitAsync(AsyncTestDeadline);
            Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(secondId, _watchPath)!.State);
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
            Assert.Equal(0, await reconciler.RunOnceAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        }
        finally { gate.Release(); }
        await WaitUntilAsync(() => deps.Timeline.ReadAll(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath)
            .Any(entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Engine_delivery_chain_application_returns_while_stale_integration_gate_is_blocked()
    {
        var deliverySha = PublishDelivery("engine-stale.txt", "new delivery\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, string.Empty, "passed", true, false));
        var deps = Build(deliverySha, gateRunner: gate, guarded: true, engineMode: true);
        var reviewLifecycle = new ReviewAttemptTaskLifecycleService(deps.Authority,
            deps.Scanner, deps.Timeline, NullLogger<ReviewAttemptTaskLifecycleService>.Instance);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(deps.Merge, deps.Scanner,
            deps.Provenance, deps.Pipeline, deps.Timeline, AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, deps.Authority);
        var stranding = new AutoReviewStrandingWatchdog(deps.Scanner, deps.Authority,
            reviewLifecycle, null!, null!, deps.Settings, deps.Pipeline, null!,
            deps.Transitions, null!, null!, null!, null!, deps.Configuration,
            NullLogger<AutoReviewStrandingWatchdog>.Instance, coordinator);
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration,
            deps.Transitions, deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance,
            stranding: stranding, timeline: deps.Timeline);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var status = deps.Integration.BuildLookup([card])[card.TaskKey];
        var facts = DeliveryChainReconciler.Facts(card, status, false);
        var payload = new AiOperatorDecisionPayload(AiOperatorDeciders.DeliveryChain,
            AiOperatorDecisionGateway.FactsSubjectKey("delivery", card.Id, facts), DeliveryChain: facts);
        var decision = AiOperatorDecisionPolicy.Decide(payload);
        Assert.Equal(AiOperatorEffects.ReturnToAutoReview, decision.Effect);
        var applier = new DeliveryChainTestApplier(reconciler);
        var store = new MonolithOrchestrationStore(Path.Combine(_tempDir, "engine-store"),
            new FakeTimeProvider(), applier);
        var run = store.CreateOperatorDecision(Project, Slug, AiOperatorDeciders.DeliveryChain,
            JsonSerializer.Serialize(payload), payload.SubjectKey, TaskStates.HumanReview,
            "attempt", 1, 1, null);
        var claim = store.Claim(new Contract.OrchestrationClaimRequest("engine_test", "instance",
            [Contract.OrchestrationStage.OperatorDecision]));
        Assert.Equal(run.RunId, claim.Run?.RunId);

        try
        {
            var completed = await store.CompleteAsync(run.RunId,
                new Contract.CompleteOrchestrationStageRequest("engine_test", "instance",
                    claim.Lease!.LeaseId, claim.Lease.Fence,
                    Contract.OrchestrationStage.OperatorDecision, Contract.OrchestrationAction.Continue,
                    JsonSerializer.Serialize(new { operatorDecision = decision }), "engine-write"),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("completed", completed.Status);
            await gate.Entered.WaitAsync(AsyncTestDeadline);
            Assert.Equal(TaskStates.AutoReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        }
        finally { gate.Release(); }
        await WaitUntilAsync(() => deps.Timeline.ReadAll(deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath)
            .Any(entry => entry.Kind == TimelineEventKinds.DeliveryReviewRequested));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < AsyncTestDeadline, "Timed out waiting for the delivery handoff.");
            await Task.Delay(50);
        }
    }

    private sealed class DeliveryChainTestApplier(DeliveryChainReconciler reconciler)
        : IMonolithOrchestrationApplier
    {
        public Task ApplyAsync(MonolithOrchestrationOccurrence occurrence,
            Contract.CompleteOrchestrationStageRequest completion, CancellationToken ct)
            => reconciler.ApplyAsync(new AiOperatorApplication(occurrence.Run.RunId,
                occurrence.Run.ProjectId, occurrence.Run.TaskId, occurrence.ExpectedSourceState,
                completion.IdempotencyKey,
                AiOperatorDecisionGateway.ReadPayload(occurrence.Run.PayloadJson),
                AiOperatorDecisionGateway.ReadDecision(completion.OutputJson),
                occurrence.AuthorityAttemptId, occurrence.AuthorityFence, occurrence.AuthorityEpoch), ct);
    }
}
