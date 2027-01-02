using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3009: the delivery-chain reconciler, the real integration-status lookup
/// over a throwaway repository, and a captured merge-gate log in the card's
/// <c>post-steps</c>. These are the paths that used to park every red gate as
/// an <c>operator-decision</c>; the assertions are about the lane the card ends
/// in and the typed blocker it carries there.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed partial class GateFailureRouterTests : IDisposable
{
    private const string Project = "Fixture";

    /// <summary>A fixed instant: the routing must not depend on the day the test runs.</summary>
    private static readonly DateTimeOffset Now = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root;
    private readonly string _watchPath;
    private readonly string _repo;

    public GateFailureRouterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "gate-failure-router-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "project-store");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_root);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
        Git(_root, "init", "-q", "-b", "develop", _repo);
        Git(_repo, "config", "user.email", "test@example.com");
        Git(_repo, "config", "user.name", "Gate Failure Router Test");
        File.WriteAllText(Path.Combine(_repo, "base.txt"), "base\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "seed");
    }

    [Fact]
    public async Task DeliveryReconciler_LeavesLegacyDeliveredLaneIntactAfterTargetHeadMoves()
    {
        var acceptedSha = Git(_repo, "rev-parse", "develop");
        var ids = SeedCompletedCards(12, acceptedSha, withClaim: true);
        Assert.True(ids.Length < DeliveryChainReconciler.MaxCompletedReopensPerPass);
        var stack = Build();
        var cards = ids.Select(id => Card(stack, id)).ToArray();
        var before = stack.Integration.BuildLookup(cards);

        Git(_repo, "commit", "-q", "--allow-empty", "-m", "advance target");
        var after = stack.Integration.BuildLookup(cards);
        Assert.NotEqual(before[cards[0].TaskKey].TargetRefFingerprint,
            after[cards[0].TaskKey].TargetRefFingerprint);
        Assert.All(after.Values, status => Assert.Equal(IntegrationStatuses.Integrated, status.Status));

        Assert.Equal(0, await stack.Reconciler.RunOnceAsync());
        Assert.All(ids, id => Assert.Equal(TaskStates.Completed, Card(stack, id).State));
    }

    [Fact]
    public async Task DeliveryReconciler_BlocksAnOversizedDeliveredReopenBatch()
    {
        var sha = Git(_repo, "rev-parse", "develop");
        var ids = SeedCompletedCards(DeliveryChainReconciler.MaxCompletedReopensPerPass + 1,
            sha, withClaim: false);
        var summaries = new List<string>();
        var stack = Build(reconcileLogger: new CollectingReconcileLogger(summaries));

        Assert.Equal(0, await stack.Reconciler.RunOnceAsync());
        Assert.All(ids, id => Assert.Equal(TaskStates.Completed, Card(stack, id).State));
        Assert.Single(summaries);
        Assert.Contains("alarm=completed-reopen-limit", summaries[0]);
    }

    [Theory]
    [InlineData("environment-worker-crash.AGT-2724.log", TaskStates.AutoReview)]
    [InlineData("environment-worker-crash.AGT-2724.log", TaskStates.HumanReview)]
    public async Task EnvironmentClass_NeverReachesHumanReview_AndIsHandedToTheReplayLadder(
        string fixture, string lane)
    {
        var stack = Build();
        var id = SeedRedGate(stack, "worker crash", fixture, lane);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.AutoReview, card.State);
        Assert.Null(card.ParkedBlocker);
        // The durable code now names the class the product decided, so the
        // bounded gate-environment ladder owns the replay.
        var step = stack.Integration.ReadLatestMergeStep(card)!;
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEnvironmentFailure, step.FailureCode);
        Assert.StartsWith("[gate-triage environment]", step.Reason);
        var status = stack.Integration.BuildLookup([card])[card.TaskKey];
        var ladder = DecideFacts(card, status, reviewPassed: true, attemptsSpent: 0,
            lastAttemptAt: null, failedAt: Now, GateEnvironmentRetryOptions.Default,
            Now);
        Assert.Equal(GateEnvironmentRetryAction.Wait, ladder.Action);

        // Repeat sweeps neither park it nor raise anything.
        await stack.Reconciler.RunOnceAsync();
        Assert.Equal(TaskStates.AutoReview, Card(stack, id).State);
        Assert.Empty(stack.Interventions.List(_watchPath));
    }

    [Fact]
    public async Task RunBudgetWithoutARedTest_ParksTypedAtOnce_AndPinsItsSubject()
    {
        var stack = Build();
        var id = SeedRedGate(stack, "run budget", "environment-run-budget.AGT-2839.log", TaskStates.AutoReview,
            AcceptedIntegrationFailureCodes.GateEnvironmentFailure);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.Escalated, card.State);
        Assert.Equal(GateFailureParkCategories.RunBudget, card.ParkedBlocker?.BlockerType);
        Assert.Contains("gate-run budget of 30 min without a red test", card.ParkedBlocker!.Reason);
        Assert.Contains("Retry integration", card.ParkedBlocker.Reason);
        var receipt = GateFailureRouter.ReadReceipt(card.FolderPath)!;
        Assert.Equal(GateFailureRouteAction.ParkExhausted, receipt.Route!.Action);
        var status = stack.Integration.BuildLookup([card])[card.TaskKey];
        Assert.Equal(status.TargetRefFingerprint, receipt.RunBudgetSubject?.TargetRefFingerprint);
        Assert.Equal(GateRunBudgetDefaults.DefaultSeconds, receipt.RunBudgetSubject?.BudgetSeconds);
        var step = stack.Integration.ReadLatestMergeStep(card)!;
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEnvironmentFailure, step.FailureCode);
        Assert.True(GateRunBudgetStops.Read(card.FolderPath, status, receipt.DeliverySha, step.CompletedAt).Stop);
        Assert.Empty(stack.Interventions.List(_watchPath));
    }

    [Fact]
    public async Task EnvironmentClass_WithTheLadderSpent_ParksTyped_NotAsOperatorDecision()
    {
        var stack = Build();
        var id = SeedRedGate(stack, "worker crash", "environment-worker-crash.AGT-2724.log", TaskStates.AutoReview);
        var folder = Card(stack, id).FolderPath;
        var delivery = ReviewSubjectStore.Read(folder)!.ResultSha;
        GateEnvironmentRetryReceipts.RecordParked(stack.Timeline, folder, delivery, 3, "ladder spent");

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.Escalated, card.State);
        Assert.Equal(GateFailureParkCategories.EnvironmentExhausted, card.ParkedBlocker?.BlockerType);
    }

    [Fact]
    public async Task TransportFailure_DoesNotEnterIntegrationReplayLadder()
    {
        var stack = Build();
        var id = SeedRedGate(stack, "transport", "environment-transport.derived.log", TaskStates.AutoReview);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.Escalated, card.State);
        Assert.Equal(GateFailureParkCategories.EnvironmentExhausted, card.ParkedBlocker?.BlockerType);
        Assert.Equal("transport-gate-retry-spent", GateFailureRouter.ReadReceipt(card.FolderPath)!.Route!.Reason);
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEnvironmentFailure,
            stack.Integration.ReadLatestMergeStep(card)!.FailureCode);
    }

    [Fact]
    public async Task HostWaitExpired_IsTrueForARefusedReplay_WithoutAnOpenOutage()
    {
        var clock = new FakeTimeProvider(Now);
        var hostHealth = new GateHostOutageMonitor(clock);
        var stack = Build(hostHealth: hostHealth, time: clock);
        var id = SeedRedGate(stack, "refused replay", "environment-transport.derived.log", TaskStates.AutoReview);
        for (var attempt = 0; attempt < 3; attempt++)
            hostHealth.TransportFailed("ssh: connect to host gate port 22: Connection refused");
        await stack.Reconciler.RunOnceAsync();
        hostHealth.Reachable();

        var card = Card(stack, id);
        var wait = GateFailureRouter.ReadHostWait(card, stack.Integration.ReadLatestMergeStep(card))!;
        Assert.False(stack.Router.HostWaitExpired(card, stack.Integration.BuildLookup([card])[card.TaskKey]));

        GateFailureRouter.RecordReplayRefusal(card.FolderPath, wait, final: true, "The review is out of date.",
            Now.UtcDateTime);

        Assert.Null(hostHealth.Current);
        Assert.True(stack.Router.HostWaitExpired(card, stack.Integration.BuildLookup([card])[card.TaskKey]));
        var receipt = GateFailureRouter.ReadReceipt(card.FolderPath)!;
        Assert.Equal(GateFailureRouteAction.ParkExhausted, receipt.Route!.Action);
        Assert.EndsWith("The integration check cannot be repeated: The review is out of date.", receipt.ParkReason);
    }

    [Fact]
    public async Task RefusedGitCredential_IsReplayedByTheLadder_AndParksWithACredentialReasonOnlyWhenSpent()
    {
        // 2 November 2026: merge-into-develop ran before the host's App tokens
        // were written, and the delivery chain parked the card on its first try.
        const string refusal = "Integration branch 'develop' could not be fetched from origin: "
            + "fatal: could not read Username for 'https://github.com': terminal prompts disabled";
        var stack = Build();
        var id = SeedRedGate(stack, "private repository", "environment-worker-crash.AGT-2724.log",
            TaskStates.AutoReview, AcceptedIntegrationFailureCodes.GitCredentialUnavailable,
            reason: refusal, verdict: "error");

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.AutoReview, card.State);
        Assert.Null(card.ParkedBlocker);
        var step = stack.Integration.ReadLatestMergeStep(card)!;
        Assert.Equal(AcceptedIntegrationFailureCodes.GitCredentialUnavailable, step.FailureCode);
        Assert.Equal(refusal, step.Reason);
        var status = stack.Integration.BuildLookup([card])[card.TaskKey];
        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.True(GateEnvironmentRetryFactsReader.IsGateEnvironmentFailure(status));
        Assert.Equal(GateFailureRouteAction.ReplayGate, GateFailureRouter.ReadReceipt(card.FolderPath)!.Route!.Action);
        Assert.Empty(stack.Interventions.List(_watchPath));

        GateEnvironmentRetryReceipts.RecordParked(stack.Timeline, card.FolderPath,
            ReviewSubjectStore.Read(card.FolderPath)!.ResultSha, 3, "ladder spent");

        await stack.Reconciler.RunOnceAsync();

        card = Card(stack, id);
        Assert.Equal(TaskStates.Escalated, card.State);
        Assert.Equal(GateFailureParkCategories.EnvironmentExhausted, card.ParkedBlocker?.BlockerType);
        Assert.Contains("refuses this host's Git credential", card.ParkedBlocker!.Reason);
    }

    [Theory]
    [InlineData("Gate cancelled: shutdown.", TaskStates.AutoReview)]
    [InlineData("Integration gate interrupted on develop.", TaskStates.Escalated)]
    public async Task GateInterruptedByTheServicesOwnStop_IsResumedEvenWithTheLadderSpent(string reason, string lane)
    {
        // A stop says nothing about the gate host; a crash still spends the ladder.
        var stack = Build();
        var id = SeedRedGate(stack, "interrupted", "environment-worker-crash.AGT-2724.log",
            TaskStates.AutoReview, AcceptedIntegrationFailureCodes.GateInterrupted,
            reason: reason, verdict: "gate-interrupted");
        var folder = Card(stack, id).FolderPath;
        var delivery = ReviewSubjectStore.Read(folder)!.ResultSha;
        for (var rung = 1; rung <= 3; rung++)
            GateEnvironmentRetryReceipts.RecordRetry(stack.Timeline, folder, delivery,
                GateEnvironmentRetrySources.Sweep, rung, $"rung {rung}");

        await stack.Reconciler.RunOnceAsync();

        Assert.Equal(lane, Card(stack, id).State);
    }

    [Fact]
    public async Task UndecidableClass_ParksForAPerson_StatingClassAndMissingEvidence()
    {
        var stack = Build();
        var id = SeedRedGate(stack, "conflict", "undecidable-conflict.AGT-2712.log", TaskStates.AutoReview);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.Escalated, card.State);
        Assert.Equal(GateFailureParkCategories.Undecidable, card.ParkedBlocker?.BlockerType);
        Assert.Contains("class undecidable", card.ParkedBlocker!.Reason);
        Assert.Contains("Missing evidence:", card.ParkedBlocker.Reason);
        Assert.NotEqual(ParkedBlockerCatalog.OperatorDecision, card.ParkedBlocker.BlockerType);
    }

    [Fact]
    public async Task ProductClass_StartsNoCauseCard_AndParksTypedWhenTheFixRoundCannotStart()
    {
        // No TaskRunnerService in this stack, so the fix round cannot start and
        // the bounded fallback parks with the product category.
        var stack = Build();
        var id = SeedRedGate(stack, "product", "product.AGT-2722.log", TaskStates.AutoReview);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.Escalated, card.State);
        Assert.Equal(GateFailureParkCategories.Product, card.ParkedBlocker?.BlockerType);
        Assert.Contains("AutoPushStrategyTests.CompletedPushWorker_PushesQueuedCommitToMain", card.ParkedBlocker!.Reason);
        Assert.Empty(stack.Interventions.List(_watchPath));
        var receipt = GateFailureRouter.ReadReceipt(card.FolderPath)!;
        Assert.Equal("fix-round-could-not-start", receipt.Route!.Reason);
    }

    [Fact]
    public async Task ProductClass_StartsFixRound_WithFailingItemAndReason()
    {
        string? startedPrompt = null;
        var started = 0;
        var stack = Build((_, prompt, _) =>
        {
            started++;
            startedPrompt = prompt;
            return Task.CompletedTask;
        });
        var id = SeedRedGate(stack, "product", "product.AGT-2722.log", TaskStates.AutoReview);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.AutoReview, card.State);
        Assert.Null(card.ParkedBlocker);
        Assert.Contains("AutoPushStrategyTests.CompletedPushWorker_PushesQueuedCommitToMain", startedPrompt);
        Assert.Contains("The merge gate failed on", startedPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(GateFailureRouteAction.FixRound, GateFailureRouter.ReadReceipt(card.FolderPath)!.Route!.Action);
        var subject = ReviewSubjectStore.Read(card.FolderPath)!;
        Assert.Contains(subject.ResultSha, startedPrompt);
        Assert.Contains(subject.ResultRef!, startedPrompt);
        await stack.Reconciler.RunOnceAsync();
        Assert.Equal(1, started);
        Assert.Contains(stack.Timeline.ReadAll(card.FolderPath), entry =>
            entry.Kind == TimelineEventKinds.IntegrationRecoveryQueued
            && entry.Details?.GetValueOrDefault("source") == GateFailureRouter.FixRoundSource);
    }

    [Fact]
    public async Task BudgetError_RetypesEnvironmentFailure_AndStartsFixRound()
    {
        var prompts = new List<string>();
        var stack = Build((_, prompt, _) =>
        {
            prompts.Add(prompt);
            return Task.CompletedTask;
        });
        var id = SeedRedGate(stack, "frontend budget", "frontend-budget.AGT-4906.log", TaskStates.AutoReview,
            failureCode: AcceptedIntegrationFailureCodes.GateEnvironmentFailure);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        var step = stack.Integration.ReadLatestMergeStep(card)!;
        Assert.Equal(AcceptedIntegrationFailureCodes.BuildGateFailed, step.FailureCode);
        Assert.StartsWith("[gate-triage product]", step.Reason);
        Assert.Equal(GateFailureRouteAction.FixRound, GateFailureRouter.ReadReceipt(card.FolderPath)!.Route!.Action);

        await stack.Reconciler.RunOnceAsync();

        var startedPrompt = Assert.Single(prompts);
        Assert.Contains("bundle initial exceeded maximum budget", startedPrompt);
        Assert.Contains("596 bytes", startedPrompt);
    }

    [Fact]
    public async Task InvalidDefinition_SameFingerprintAcrossDeliveryShas_StopsAfterTwoFixRounds()
    {
        var started = 0;
        var stack = Build((_, _, _) =>
        {
            started++;
            return Task.CompletedTask;
        });
        var id = SeedRedGate(stack, "definition", "product.AGT-2722.log", TaskStates.AutoReview);
        var card = Card(stack, id);
        var folder = card.FolderPath;
        var issue = new AgentStudio.TaskServer.Contracts.ProjectDefinitionIssue(
            "testSuites[0].id", "suite-id-invalid", "Test suite ids are required and unique.", 14);
        var reason = AgentStudio.TaskServer.Contracts.ProjectDefinitionIssueText.InvalidReason([issue]);
        var log = "verdict=Fail exit=n/a durationMs=1 failureKind=Code\n"
            + "reason=" + reason + "\n"
            + "budget=none\n--- last-300-lines ---\n";
        var status = stack.Integration.BuildLookup([card])[card.TaskKey];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var sha = new string((char)('a' + attempt), 40);
            ReviewSubjectStore.Write(folder, ReviewSubjectStore.Read(folder)! with { ResultSha = sha });
            File.WriteAllText(Path.Combine(folder, "post-steps", $"pre-develop-build-gate-{attempt + 2}.log"), BindDelivery(log, sha));
            var route = await stack.Router.RouteAsync(card, status);
            if (attempt < 2)
                Assert.Equal(GateFailureRouteAction.FixRound, route.Route.Action);
            else
            {
                Assert.Equal(GateFailureRouteAction.ParkExhausted, route.Route.Action);
                Assert.Contains("testSuites[0].id (line 14) [suite-id-invalid]", route.ParkReason);
            }
        }
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task FailedCauseCreation_LeavesCardUnparkedAndDoesNotSaveAReceipt()
    {
        var stack = Build(withoutInterventions: true);
        var id = SeedRedGate(stack, "red baseline", "integration-branch.derived-from-AGT-2752.log",
            TaskStates.AutoReview);

        await stack.Reconciler.RunOnceAsync();
        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(TaskStates.AutoReview, card.State);
        Assert.Null(card.ParkedBlocker);
        Assert.Null(GateFailureRouter.ReadReceipt(card.FolderPath));

        // Recovery must do the failed action, not replay a false success receipt.
        var recovered = Build();
        await recovered.Reconciler.RunOnceAsync();
        var cause = Assert.Single(recovered.Interventions.List(_watchPath));
        card = Card(recovered, id);
        Assert.Equal(cause.FollowUpKey, GateFailureRouter.ReadReceipt(card.FolderPath)!.CauseKey);
        Assert.Contains(cause.FollowUpKey, card.References.BlockedBy);
    }

    [Fact]
    public async Task Legacy_attach_receipt_without_cause_is_retried()
    {
        var stack = Build(withoutInterventions: true);
        var id = SeedRedGate(stack, "legacy receipt", "integration-branch.derived-from-AGT-2752.log",
            TaskStates.AutoReview);
        var card = Card(stack, id);
        var receipt = new GateFailureTriageReceipt
        {
            LogName = "pre-develop-build-gate-1.log",
            DeliverySha = ReviewSubjectStore.Read(card.FolderPath)!.ResultSha,
            Triage = GateFailureTriagePolicy.Classify(
                GateFailureTriagePolicyTests.Fixture("integration-branch.derived-from-AGT-2752.log")),
            Route = new GateFailureRoute(GateFailureRouteAction.AttachToCause,
                GateFailureParkCategories.SharedCause, "integration-branch-cause"),
        };
        File.WriteAllText(Path.Combine(card.FolderPath, "post-steps", GateFailureTriageReceipt.FileName),
            JsonSerializer.Serialize(receipt, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var recovered = Build();
        await recovered.Reconciler.RunOnceAsync();

        var cause = Assert.Single(recovered.Interventions.List(_watchPath));
        card = Card(recovered, id);
        Assert.Equal(cause.FollowUpKey, GateFailureRouter.ReadReceipt(card.FolderPath)!.CauseKey);
        Assert.Contains(cause.FollowUpKey, card.References.BlockedBy);
    }

    [Fact]
    public async Task SecondCardWithTheSameFingerprint_OpensACauseCard_AndWaitsOnIt()
    {
        var stack = Build();
        var firstId = SeedRedGate(stack, "first", "shared-cause.AGT-2677.log", TaskStates.AutoReview);

        await stack.Reconciler.RunOnceAsync();

        var first = Card(stack, firstId);
        Assert.Equal(GateFailureParkCategories.Product, first.ParkedBlocker?.BlockerType);
        Assert.Empty(stack.Interventions.List(_watchPath));

        var secondId = SeedRedGate(stack, "second", "shared-cause.AGT-2752.log", TaskStates.AutoReview);
        await stack.Reconciler.RunOnceAsync();

        var cause = Assert.Single(stack.Interventions.List(_watchPath));
        Assert.Equal("gate/shared-cause", cause.FailureClass);
        var second = Card(stack, secondId);
        Assert.Contains(second.Key!, cause.AffectedCards);
        Assert.DoesNotContain(first.Key!, cause.AffectedCards);
        Assert.Contains(
            "batchmovejobtests.endpoint_reportsprogress_continuesafteritemfailure_anddoesnotblockreviewread",
            cause.Signature);
        var causeCard = stack.Scanner.FindJob(cause.FollowUpTaskId, _watchPath)!;
        Assert.Equal(TaskStates.Preparation, causeCard.State);

        Assert.Equal(TaskStates.Escalated, second.State);
        Assert.Equal(GateFailureParkCategories.SharedCause, second.ParkedBlocker?.BlockerType);
        Assert.Contains($"Waiting on {cause.FollowUpKey}", second.ParkedBlocker!.Reason);
        Assert.Contains(cause.FollowUpKey, second.References.BlockedBy);

        // The counter saw both cards under one fingerprint.
        var fingerprint = GateFailureRouter.ReadReceipt(second.FolderPath)!.Triage!.Fingerprint;
        Assert.Equal(new[] { first.Key!, second.Key! }.Order(StringComparer.Ordinal),
            stack.Counter.Cards(fingerprint));
    }

    [Fact]
    public async Task LocalCounter_GivesTheFirstCardAFixRound_AndAttachesTheSecondToTheCause()
    {
        var stack = Build(fixRoundStarter: (_, _, _) => Task.CompletedTask, localFingerprints: true);
        var firstId = SeedRedGate(stack, "first", "shared-cause.AGT-2677.log", TaskStates.AutoReview);
        await stack.Reconciler.RunOnceAsync();

        var first = GateFailureRouter.ReadReceipt(Card(stack, firstId).FolderPath)!;
        Assert.Equal(GateFailureRouteAction.FixRound, first.Route!.Action);

        var secondId = SeedRedGate(stack, "second", "shared-cause.AGT-2752.log", TaskStates.AutoReview);
        await stack.Reconciler.RunOnceAsync();

        var second = GateFailureRouter.ReadReceipt(Card(stack, secondId).FolderPath)!;
        Assert.Equal(first.Triage!.Fingerprint, second.Triage!.Fingerprint);
        Assert.Equal(GateFailureRouteAction.AttachToCause, second.Route!.Action);
        Assert.Equal("fingerprint-seen-on-other-cards", second.Route.Reason);
    }

    [Fact]
    public async Task IntegrationBranchClass_AttachesToTheCauseCard_InsteadOfChargingTheCard()
    {
        var stack = Build();
        var id = SeedRedGate(stack, "red baseline", "integration-branch.derived-from-AGT-2752.log", TaskStates.AutoReview);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        var cause = Assert.Single(stack.Interventions.List(_watchPath));
        Assert.Equal(GateFailureParkCategories.SharedCause, card.ParkedBlocker?.BlockerType);
        Assert.Contains(cause.FollowUpKey, card.References.BlockedBy);
        Assert.Equal(AcceptedIntegrationFailureCodes.BuildGateFailed,
            stack.Integration.ReadLatestMergeStep(card)!.FailureCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RecoveredOriginClosesOnlyItsSoleAutomaticCause(bool shared, bool integrated)
    {
        var stack = Build();
        var id = SeedRedGate(stack, "red baseline", "integration-branch.derived-from-AGT-2752.log",
            TaskStates.AutoReview);
        await stack.Reconciler.RunOnceAsync();
        if (shared)
        {
            SeedRedGate(stack, "second origin", "integration-branch.derived-from-AGT-2752.log", TaskStates.AutoReview);
            await stack.Reconciler.RunOnceAsync();
        }
        var card = Card(stack, id);
        var cause = Assert.Single(stack.Interventions.List(_watchPath));
        var sha = ReviewSubjectStore.Read(card.FolderPath)!.ResultSha;
        // The cause ledger and origin reference survived, but the routing receipt did not.
        File.Delete(Path.Combine(card.FolderPath, "post-steps", GateFailureTriageReceipt.FileName));
        if (integrated)
            Git(_repo, "merge", "--ff-only", sha);
        else
            IntegrationGateReceipts.Record(card.FolderPath, IntegrationGateJournal.PreDevelopBuildGateStep,
                new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 1, "", "Passed", false, false)
                { ExpectedSha = sha, TestedSha = sha }, deliverySha: sha);

        await stack.Reconciler.RunOnceAsync();

        Assert.Equal(shared ? "open" : "closed", Assert.Single(stack.Interventions.List(_watchPath)).Status);
        if (!shared)
        {
            var archived = stack.Scanner.FindJob(cause.FollowUpTaskId, _watchPath);
            Assert.NotNull(archived);
            Assert.Equal(TaskStates.Archive, archived.State);
            Assert.Contains(stack.Timeline.ReadAll(archived.FolderPath),
                entry => entry.Kind == TimelineEventKinds.LaneChanged
                    && entry.Details!.Values.Any(value => value.Contains(integrated ? "origin integrated" : "current merge gate passed")));
        }
    }

    [Fact]
    public async Task GateEnvironmentFailureWithARedBaseline_IsTakenAwayFromTheReplayLadder()
    {
        // AGT-2916 types a red-baseline failure as a gate environment failure;
        // replaying it would only re-measure the broken branch.
        var stack = Build();
        var id = SeedRedGate(stack, "red baseline", "integration-branch.derived-from-AGT-2752.log", TaskStates.AutoReview,
            AcceptedIntegrationFailureCodes.GateEnvironmentFailure);

        await stack.Reconciler.RunOnceAsync();

        var card = Card(stack, id);
        Assert.Equal(AcceptedIntegrationFailureCodes.BuildGateFailed,
            stack.Integration.ReadLatestMergeStep(card)!.FailureCode);
        Assert.Equal(GateFailureParkCategories.SharedCause, card.ParkedBlocker?.BlockerType);
    }

    /// <summary>
    /// Creates the card through the mutation service, the way the product does,
    /// then gives it a delivery commit, a passed-review subject, the captured
    /// gate log, and the failed merge step. The returned id doubles as the
    /// card key the assertions use.
    /// </summary>
    private string[] SeedCompletedCards(int count, string sha, bool withClaim, string lane = TaskStates.Completed,
        int offset = 0, string? watchPath = null, string project = Project)
    {
        var ids = new string[count];
        for (var i = 0; i < count; i++)
        {
            var index = offset + i;
            var id = $"accepted-{index}";
            ids[i] = id;
            var folder = Path.Combine(watchPath ?? _watchPath, lane, id);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
            {
                id, key = $"FIX-{index}", title = id, state = lane, ownerClientId = DefaultClientIdentity.Id,
                projectName = project, mode = TaskModes.Coding, requiresIntegration = true,
                commits = new[] { Commit(sha) },
                completionClaim = withClaim ? new TaskCompletionClaim
                {
                    Basis = CompletionClaimBases.IntegratedDelivery,
                    IntegrationBranch = "develop",
                } : null,
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        return ids;
    }

    [Fact]
    public async Task SupersededRedGateCannotCreateCauseForFixedDelivery()
    {
        var stack = Build();
        var id = SeedRedGate(stack, "old compile error", "integration-branch.derived-from-AGT-2752.log",
            TaskStates.AutoReview);
        var card = Card(stack, id);
        var status = stack.Integration.BuildLookup([card])[card.TaskKey];
        var oldSha = ReviewSubjectStore.Read(card.FolderPath)!.ResultSha;
        File.WriteAllText(Path.Combine(card.FolderPath, "post-steps", "pre-develop-build-gate-1.log"),
            $"verdict=Fail failureKind=Code\nexpectedSha={oldSha} testedSha={oldSha} deliverySha={oldSha}\n"
            + "reason=compile failed; diagnosis=environment confidence=1.00; baseline=red; clean-repeat=red\n"
            + "--- last-300-lines ---\nrunner/RemoteProjectChatRunner.cs(144,50): error CS1503: Argument 1 has the wrong type\n");
        ReviewSubjectStore.Write(card.FolderPath, ReviewSubjectStore.Read(card.FolderPath)! with
        {
            ResultSha = "0e1dd001495a21f00f723da6f9331ee241c88462",
        });
        var route = await stack.Router.RouteAsync(card, status);
        Assert.Equal(GateFailureClasses.Undecidable, route.Triage.Class);
        Assert.True(route.Triage.CanReplayEvidence);
        Assert.Empty(stack.Interventions.List(_watchPath));
    }

    internal static string BindDelivery(string log, string deliverySha)
    {
        var lines = log.Split('\n').ToList();
        if (lines[1].StartsWith("expectedSha=", StringComparison.Ordinal))
            lines[1] = lines[1].TrimEnd('\r') + " deliverySha=" + deliverySha;
        else
            lines.Insert(1, "deliverySha=" + deliverySha);
        return string.Join('\n', lines);
    }

    private string SeedRedGate(
        Stack stack, string label, string fixture, string lane,
        string failureCode = AcceptedIntegrationFailureCodes.BuildGateFailed,
        string? reason = null, string? verdict = null)
    {
        var id = stack.Mutations.CreateJob(new CreateTaskRequest
        {
            Title = label,
            WatchPath = _watchPath,
            TargetState = TaskStates.AutoReview,
            PromptMarkdown = $"Implement {label}.",
        })!;
        Assert.NotNull(id);
        var created = stack.Scanner.FindJob(id, _watchPath)!;
        var key = created.Key ?? id;
        var folder = created.FolderPath;

        Git(_repo, "checkout", "-q", "-b", "task/" + key, "develop");
        File.WriteAllText(Path.Combine(_repo, key + ".txt"), key + "\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "feat: " + key);
        var deliverySha = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "checkout", "-q", "develop");

        var taskJson = Path.Combine(folder, "task.json");
        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(taskJson))!;
        void Set(string name, object value) => fields[name] = JsonSerializer.SerializeToElement(value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Set("state", lane);
        Set("phase", LifecyclePhases.Integrating);
        Set("mode", TaskModes.Coding);
        Set("projectName", Project);
        Set("commit", Commit(deliverySha));
        Set("commits", new[] { Commit(deliverySha) });
        File.WriteAllText(taskJson, JsonSerializer.Serialize(fields,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

        Directory.CreateDirectory(Path.Combine(folder, "post-steps"));
        File.WriteAllText(Path.Combine(folder, "post-steps", "pre-develop-build-gate-1.log"),
            BindDelivery(GateFailureTriagePolicyTests.Fixture(fixture), deliverySha));
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = key,
            RunAttemptId = "run-" + key,
            Project = Project,
            Repository = _repo,
            ResultSha = deliverySha,
            ResultRef = "task/" + key,
            AttemptChainId = "chain-" + key,
            IntegrationBranch = "develop",
            CompletedAtUtc = Now.AddMinutes(-5),
        });
        var failedAt = Now.UtcDateTime.AddMinutes(-1);
        stack.Pipeline.Begin(folder, PipelineCatalogue.Standard, Project, id);
        stack.Pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            StartedAt = failedAt,
            CompletedAt = failedAt,
            Verdict = verdict ?? (failureCode == AcceptedIntegrationFailureCodes.BuildGateFailed
                ? "gate-failed" : "gate-environment-failure"),
            Reason = reason ?? "The build gate blocked the merge into develop: see post-steps/pre-develop-build-gate-1.log.",
            FailureCode = failureCode,
        });
        stack.Scanner.InvalidateCache();
        return id;
    }

    private TaskInfo Card(Stack stack, string id)
    {
        stack.Scanner.InvalidateCache();
        return stack.Scanner.FindJob(id, _watchPath)!;
    }

    private Stack Build(
        Func<TaskInfo, string, CancellationToken, Task>? fixRoundStarter = null,
        bool withoutInterventions = false,
        ILogger<DeliveryChainReconciler>? reconcileLogger = null,
        (string Name, string WatchPath, string Repository)? secondProject = null,
        GateHostOutageMonitor? hostHealth = null, TimeProvider? time = null,
        bool localFingerprints = false)
    {
        var values = new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _repo,
            ["WatchPaths:0:RepositoryPath"] = _repo,
            ["TaskRepository"] = _root,
            ["DeliveryChain:Guarded"] = "true",
        };
        if (secondProject is { } second)
        {
            values["WatchPaths:1:Name"] = second.Name;
            values["WatchPaths:1:Path"] = second.WatchPath;
            values["WatchPaths:1:RootPath"] = second.Repository;
            values["WatchPaths:1:RepositoryPath"] = second.Repository;
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
        settings.SetIntegrationBranch(Project, "develop");
        if (secondProject is { } branchProject) settings.SetIntegrationBranch(branchProject.Name, "develop");
        var git = new GitService(NullLogger<GitService>.Instance, scanner, configuration);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var integration = new TaskIntegrationStatusService(
            git, settings, pipeline, NullLogger<TaskIntegrationStatusService>.Instance);
        var registry = new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance);
        registry.EnsureProjectForStorage(_watchPath, Project, DefaultWorkspace.Id);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(configuration, NullLogger<ClientIdentityStore>.Instance), registry,
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance, timeline);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance,
            timeline: timeline, integrationStatus: integration, configuration: configuration);
        var transitions = new TaskTransitionService(scanner, states, mutations, git, settings,
            NullLogger<TaskTransitionService>.Instance, integrationStatus: integration,
            configuration: configuration);
        var interventions = new FailureInterventionService(mutations, scanner, timeline,
            new OrchestratorLog(NullLogger<OrchestratorLog>.Instance),
            NullLogger<FailureInterventionService>.Instance,
            new RuntimePromptService(configuration, NullLogger<RuntimePromptService>.Instance),
            pipelineLog: pipeline, states: states);
        var counter = new InMemoryFingerprintCounter();
        var router = new GateFailureRouter(integration, pipeline, settings, timeline, configuration,
            NullLogger<GateFailureRouter>.Instance, localFingerprints ? LocalCounter() : counter,
            withoutInterventions ? null : interventions, fixRoundStarter: fixRoundStarter,
            time: time, hostHealth: hostHealth);
        var reconciler = new DeliveryChainReconciler(scanner, integration, transitions, configuration,
            reconcileLogger ?? NullLogger<DeliveryChainReconciler>.Instance, router);
        var merge = new BoardMergeStatusService(git, settings, NullLogger<BoardMergeStatusService>.Instance, integration);
        return new Stack(scanner, mutations, timeline, pipeline, integration, interventions, counter, router, reconciler,
            transitions, merge, configuration);

        LocalGateFailureFingerprintCounter LocalCounter()
        {
            var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
            return new(new LocalFailureFingerprints(new FailureFingerprintStore(configuration, clock), scanner,
                    registry, clock, NullLogger<LocalFailureFingerprints>.Instance),
                NullLogger<LocalGateFailureFingerprintCounter>.Instance);
        }
    }

    private static object Commit(string sha) => new
    {
        sha,
        shortSha = sha[..8],
        message = "delivery",
        filesChanged = 1,
        files = Array.Empty<object>(),
        at = Now,
        attribution = "automatic",
        confidence = 1,
    };

    private static string Git(string cwd, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Gate failure router test cleanup is best-effort."); }
    }

    private sealed record Stack(
        TaskScannerService Scanner,
        TaskMutationService Mutations,
        TimelineLog Timeline,
        PipelineExecutionLog Pipeline,
        TaskIntegrationStatusService Integration,
        FailureInterventionService Interventions,
        InMemoryFingerprintCounter Counter,
        GateFailureRouter Router,
        DeliveryChainReconciler Reconciler,
        TaskTransitionService Transitions,
        BoardMergeStatusService Merge,
        IConfiguration Configuration);

    private sealed class CollectingReconcileLogger(List<string> summaries)
        : ILogger<DeliveryChainReconciler>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("delivery-chain-reconcile-summary", StringComparison.Ordinal))
                summaries.Add(message);
        }
    }

    /// <summary>The Task Server store's contract: idempotent per report key, distinct cards per fingerprint.</summary>
    private sealed class InMemoryFingerprintCounter : IGateFailureFingerprintCounter
    {
        private readonly Dictionary<string, (string Fingerprint, string Card)> _events = new(StringComparer.Ordinal);

        public IReadOnlyList<string> Cards(string fingerprint)
            => _events.Values.Where(item => item.Fingerprint == fingerprint)
                .Select(item => item.Card).Distinct().Order(StringComparer.Ordinal).ToArray();

        public Task<IReadOnlyList<string>?> RecordAndReadCardsAsync(
            string fingerprint, string cardKey, string reportKey, CancellationToken ct)
        {
            _events.TryAdd(reportKey, (fingerprint, cardKey));
            return Task.FromResult<IReadOnlyList<string>?>(Cards(fingerprint));
        }
    }

    private static GateEnvironmentRetryDecision DecideFacts(
        TaskInfo task,
        TaskIntegrationStatus? status,
        bool reviewPassed,
        int attemptsSpent,
        DateTimeOffset? lastAttemptAt,
        DateTimeOffset? failedAt,
        GateEnvironmentRetryOptions options,
        DateTimeOffset now)
        => GateEnvironmentRetryPolicy.Decide(GateEnvironmentRetryFactsReader.Facts(
            task, status, reviewPassed, attemptsSpent, lastAttemptAt, failedAt, options, now));
}
