using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Contract = AgentStudio.TaskServer.Contracts;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AutoReviewRestartDrillTests
{
    /// <summary>
    /// Drill (b): the gate died after its merge had been published by a later
    /// gate. The delivery is an ancestor of <c>origin/develop</c> and the
    /// integration record says <c>integrated</c>, so the completion step must be
    /// re-runnable from that record alone - and must not merge anything again.
    /// </summary>
    [Fact]
    public async Task A_delivery_published_by_a_later_gate_completes_on_the_next_pass_without_remerging()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "agt-2854");
        // The later gate merged and pushed this delivery along with its own.
        Git(_repo, "merge", "-q", "--no-ff", "-m", "chore: later gate published agt-2854", "task/agt-2854");
        Git(_repo, "push", "-q", "origin", "develop");
        Git(_repo, "fetch", "-q", "origin");
        var publishedTip = Git(_repo, "rev-parse", "develop");

        var restarted = Build();
        Assert.Equal(
            IntegrationStatuses.Integrated,
            Status(restarted, card.Id).Status);

        var classified = await restarted.Orchestrator.ProcessCardAsync(
            _root, Project, card.Id, _watchPath, CancellationToken.None);
        Assert.Equal(PostProcessingCardStatus.Deferred, classified.Status);
        Assert.Equal(PostProcessingCardResult.AwaitingIntegrationCompletion, classified.Reason);

        var report = await restarted.Resume.RunOnceAsync("restart-drill");

        Assert.Equal(1, report.Completed);
        Assert.Equal(0, report.Integrated);
        Assert.Equal(0, report.Failed);
        var moved = restarted.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, moved.State);
        // Nothing was merged a second time.
        Assert.Equal(publishedTip, Git(_repo, "rev-parse", "develop"));
        Assert.Equal(IntegrationStatuses.Integrated, Status(restarted, card.Id).Status);
    }

    /// <summary>
    /// The card the resume must keep its hands off: the review has not settled,
    /// so the canonical executor still owns it and nothing may be integrated or
    /// moved on its behalf.
    /// </summary>
    [Fact]
    public async Task A_card_whose_review_has_not_settled_is_left_to_its_executor()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "open-review", settleReview: false);
        var tip = Git(_repo, "rev-parse", "develop");

        var restarted = Build();
        var report = await restarted.Resume.RunOnceAsync("restart-drill");

        Assert.Equal(0, report.Integrated);
        Assert.Equal(0, report.Completed);
        Assert.Equal(0, report.Failed);
        Assert.Equal(
            TaskStates.AutoReview,
            restarted.Scanner.FindJob(card.Id, _watchPath)!.State);
        Assert.Equal(tip, Git(_repo, "rev-parse", "develop"));
    }

    /// <summary>
    /// AGT-3083: the settlement reconciler ends every 30-second pass with this
    /// sweep, one integration read per card in the lane. With the shared origin
    /// store the whole pass costs at most one Git configuration capture.
    /// </summary>
    [Fact]
    public async Task A_resume_pass_over_many_cards_on_one_repository_captures_the_config_at_most_once()
    {
        var seeded = Build();
        var cards = Enumerable.Range(0, 6)
            .Select(i => SeedPassedDelivery(seeded, "origin-pass-" + i, settleReview: false))
            .ToArray();
        var captures = 0;
        var store = new GitOriginStore(root =>
        {
            Interlocked.Increment(ref captures);
            return GitConfigSignature.Capture(root);
        });

        var restarted = Build(originStore: store);
        var first = await restarted.Resume.RunOnceAsync("origin-store");
        var second = await restarted.Resume.RunOnceAsync("origin-store");

        Assert.Equal(0, first.Failed);
        Assert.Equal(0, second.Failed);
        Assert.True(Volatile.Read(ref captures) <= 1, $"expected at most one capture, got {captures}");
        foreach (var card in cards)
            Assert.Equal(TaskStates.AutoReview, restarted.Scanner.FindJob(card.Id, _watchPath)!.State);
    }

    /// <summary>
    /// The safety belt on the sidecar: a passed review whose delivery is not on
    /// the branch and whose settlement record is missing is never integrated on
    /// the strength of "Pass" alone. The aspect verdicts that decided the
    /// build/test gate are not reconstructible from the attempt, so guessing
    /// here would admit exactly the delivery the gate exists to refuse.
    /// </summary>
    [Fact]
    public async Task A_passed_delivery_without_a_settlement_record_is_not_integrated_on_trust()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "no-record");
        var tip = Git(_repo, "rev-parse", "develop");

        var restarted = Build();
        var report = await restarted.Resume.RunOnceAsync("restart-drill");

        Assert.Equal(0, report.Integrated);
        Assert.Equal(0, report.Completed);
        Assert.Equal(tip, Git(_repo, "rev-parse", "develop"));
        Assert.Equal(
            TaskStates.AutoReview,
            restarted.Scanner.FindJob(card.Id, _watchPath)!.State);
    }

    /// <summary>
    /// A refused delivery gate still owes the card its transition: without it
    /// the card strands in <c>4-auto-review</c> exactly like AGT-2855, only with
    /// a failure nobody can see.
    /// </summary>
    [Fact]
    public async Task A_refused_delivery_gate_still_moves_the_card_out_of_auto_review()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "gate-refused");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: false));
        var tip = Git(_repo, "rev-parse", "develop");

        var restarted = Build();
        var report = await restarted.Resume.RunOnceAsync("restart-drill");

        Assert.Equal(1, report.Completed);
        Assert.Equal(0, report.Integrated);
        var moved = restarted.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, moved.State);
        Assert.Equal(tip, Git(_repo, "rev-parse", "develop"));
        var step = restarted.Pipeline.Read(moved.FolderPath)!.Steps
            .Last(item => item.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.Equal(AcceptedIntegrationFailureCodes.DeliveryGateFailed, step.FailureCode);
    }

    /// <summary>
    /// Idempotence of the whole sweep: running it twice must not merge twice,
    /// move twice, or report a failure the second time around. The boot sweep
    /// and the per-deferral pass both call it, so they will overlap.
    /// </summary>
    [Fact]
    public async Task Running_the_sweep_twice_changes_nothing_the_second_time()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "twice");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));

        var restarted = Build();
        await restarted.Resume.RunOnceAsync("restart-drill");
        var tipAfterFirst = Git(_repo, "rev-parse", "develop");

        var second = await Build().Resume.RunOnceAsync("restart-drill");

        Assert.Equal(0, second.Integrated);
        Assert.Equal(0, second.Completed);
        Assert.Equal(0, second.Failed);
        Assert.Equal(tipAfterFirst, Git(_repo, "rev-parse", "develop"));
    }

    [Fact]
    public async Task Spent_integration_recovery_budget_parks_with_the_exact_reason()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "spent-recovery-budget");
        RemoteDeliverySettlementStore.Write(
            card.FolderPath,
            Settlement(card, shouldIntegrate: true) with
            {
                Stage = RemoteDeliverySettlementStage.IntegrationSettled,
                IntegrationOutcome = MergeIntoIntegrationOutcome.AgentRoundRequired.ToString(),
                IntegrationDetail = "automatic recovery budget used: 2/2",
            });

        var restarted = Build();
        var report = await restarted.Resume.RunOnceAsync("restart-drill");

        Assert.Equal(1, report.Completed);
        var parked = restarted.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, parked.State);
        Assert.Contains("Delivery integration stopped after automatic recovery budget used: 2/2", parked.ParkedBlocker?.Reason);
        Assert.Contains("Review the integration evidence and retry", parked.ParkedBlocker?.Reason);
        Assert.True(parked.ParkedBlocker?.RequiresDecisionCard);
    }

    /// <summary>
    /// AGT-2849 owns the branch repair; until it has judged an interrupted gate,
    /// the merge on the branch may be exactly the one about to be rolled back.
    /// The resume therefore keeps out while a gate journal is still open.
    /// </summary>
    [Fact]
    public async Task An_open_integration_gate_journal_keeps_the_resume_out()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "gate-open");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));
        IntegrationGateJournal.Open(card.FolderPath, new IntegrationGateJournalEntry
        {
            Project = Project,
            JobId = card.Id,
            RepoRoot = _repo,
            IntegrationBranch = "develop",
            PreMergeTip = Git(_repo, "rev-parse", "develop"),
            StartedAt = DateTimeOffset.UtcNow,
        });
        var tip = Git(_repo, "rev-parse", "develop");

        var restarted = Build();
        var report = await restarted.Resume.RunOnceAsync("restart-drill");

        Assert.Equal(0, report.Integrated);
        Assert.Equal(0, report.Completed);
        Assert.Equal(0, report.Failed);
        Assert.Equal(tip, Git(_repo, "rev-parse", "develop"));
        Assert.Equal(
            TaskStates.AutoReview,
            restarted.Scanner.FindJob(card.Id, _watchPath)!.State);
    }

    /// <summary>
    /// The seam the incident actually ran through: the post-processing pass that
    /// would have deferred this card (and, five attempts later, logged
    /// deferral-exhausted) settles it instead, and closes its own lifecycle as
    /// completed rather than as a verdict that never landed.
    /// </summary>
    [Fact]
    public async Task The_post_processing_pass_that_would_have_deferred_a_passed_card_settles_it_instead()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "worker-seam");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));

        var restarted = Build();
        var request = new AutoReviewPostProcessingRequest(
            Project, card.Id, _watchPath, DateTime.UtcNow, "deferral-retry", Attempt: 4);

        // What the classifier says on its own: the executor is not what is
        // missing, the integration is.
        var classified = await restarted.Orchestrator.ProcessCardAsync(
            _root, Project, card.Id, _watchPath, CancellationToken.None);
        Assert.Equal(PostProcessingCardStatus.Deferred, classified.Status);
        Assert.Equal(PostProcessingCardResult.AwaitingDeliveryIntegration, classified.Reason);

        var settledOutcome = await restarted.Worker.ResumeDeliveryIfOwedAsync(
            request, classified, CancellationToken.None);

        Assert.Equal(PostProcessingCardStatus.Decided, settledOutcome.Status);
        Assert.StartsWith(
            AutoReviewPostProcessingWorker.DeliveryResumedReason,
            settledOutcome.Reason,
            StringComparison.Ordinal);
        var moved = restarted.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, moved.State);
        Assert.True(IsOnIntegrationLane(card.DeliverySha), "the delivery did not reach the integration lane");
        Assert.Equal(RemoteDeliveryParkReason.CompletedReviewPark, moved.ParkedBlocker?.Reason);
    }

    /// <summary>
    /// AGT-2995, the QS-106 shape: the integration failed with a typed Error,
    /// the card was parked in Human Review, the cause was repaired, and an
    /// operator moved the card back to Auto Review. The post-processing pass
    /// must re-run the integration decision - not complete the old transition
    /// and park the card again with the same stale verdict.
    /// </summary>
    [Fact]
    public async Task An_operator_move_out_of_an_integration_park_reruns_the_integration()
    {
        var seeded = Build();
        var card = SeedPassedDelivery(seeded, "operator-move");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));

        // origin/develop and the integration lane diverge: the first
        // integration cannot synchronize its branch. Since AGT-2996 the lane,
        // not the checkout's develop, is what follows origin; a local-only
        // develop commit no longer blocks anything, an unpublished lane merge
        // that origin moved past does.
        var other = Path.Combine(_root, "other");
        Git(_root, "clone", "-q", "-b", "develop", _origin, other);
        Git(other, "config", "user.email", "other@example.com");
        Git(other, "config", "user.name", "Other");
        File.WriteAllText(Path.Combine(other, "remote.txt"), "remote\n");
        Git(other, "add", "-A");
        Git(other, "commit", "-q", "-m", "chore: remote-only develop work");
        Git(other, "push", "-q", "origin", "develop");
        Git(_repo, "checkout", "-q", "-b", "unpublished-lane", "develop");
        File.WriteAllText(Path.Combine(_repo, "local.txt"), "local\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "chore: unpublished lane work");
        Git(_repo, "update-ref", IntegrationLane, Git(_repo, "rev-parse", "HEAD"));
        Git(_repo, "checkout", "-q", "develop");

        var first = await seeded.Resume.RunOnceAsync("delivery");
        Assert.Equal(1, first.Integrated);
        var parked = seeded.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, parked.State);
        Assert.Equal(RemoteDeliveryParkReason.ForCode(AcceptedIntegrationFailureCodes.BranchSyncFailed), parked.ParkedBlocker?.Reason);
        Assert.Equal(
            RemoteDeliverySettlementStage.LaneSettled,
            RemoteDeliverySettlementStore.Read(parked.FolderPath)!.Stage);

        // The operator repairs the branch and moves the card out of the park.
        Git(_repo, "fetch", "-q", "origin");
        Git(_repo, "update-ref", IntegrationLane, "refs/remotes/origin/develop");
        var moved = await seeded.Transitions.MoveAsync(
            card.Id, TaskStates.AutoReview, _watchPath, cause: "operator");
        Assert.Equal(MoveJobStatus.Success, moved.Status);

        var restarted = Build();
        var classified = await restarted.Orchestrator.ProcessCardAsync(
            _root, Project, card.Id, _watchPath, CancellationToken.None);
        Assert.Equal(PostProcessingCardStatus.Deferred, classified.Status);
        Assert.Equal(PostProcessingCardResult.AwaitingDeliveryIntegration, classified.Reason);

        // The direct resume path does not inspect the request's queue timestamp.
        var request = new AutoReviewPostProcessingRequest(
            Project, card.Id, _watchPath, DateTime.UnixEpoch, "deferral-retry", Attempt: 1);
        var settledOutcome = await restarted.Worker.ResumeDeliveryIfOwedAsync(
            request, classified, CancellationToken.None);

        Assert.Equal(PostProcessingCardStatus.Decided, settledOutcome.Status);
        Assert.EndsWith(AutoReviewResumePolicy.Reasons.OperatorReentry, settledOutcome.Reason, StringComparison.Ordinal);
        var settled = restarted.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, settled.State);
        Assert.True(IsOnIntegrationLane(card.DeliverySha), "the delivery did not reach the integration lane");
        Assert.False(
            settled.ParkedBlocker?.Reason?.StartsWith(RemoteDeliveryParkReason.Prefix, StringComparison.Ordinal) ?? false,
            $"stale park reason re-applied: {settled.ParkedBlocker?.Reason}");
        var record = RemoteDeliverySettlementStore.Read(settled.FolderPath)!;
        Assert.Equal(nameof(MergeIntoIntegrationOutcome.Merged), record.IntegrationOutcome);
        Assert.Null(record.IntegrationDetail);
        // Still the one review the subject earned: nothing was re-reviewed.
        Assert.Single(restarted.Authority.GetTaskProjection(card.TaskKey).ReviewAttempts);
    }

    [Fact]
    public async Task Infrastructure_requeue_reintegrates_passed_review_without_operator_action_or_cached_failure()
    {
        var calls = 0;
        var stack = Build(_ => Task.FromResult(++calls == 1
            ? MergeIntoIntegrationResult.Failed(
                AcceptedIntegrationFailureCodes.IntegrationError, "host timeout")
            : MergeIntoIntegrationResult.Of(
                MergeIntoIntegrationOutcome.Merged, mergedSha: new string('a', 40))));
        var card = SeedPassedDelivery(stack, "infrastructure-requeue");
        RemoteDeliverySettlementStore.Write(card.FolderPath, Settlement(card, shouldIntegrate: true));

        Assert.Equal(1, (await stack.Resume.RunOnceAsync("initial")).Integrated);
        var parked = stack.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, parked.State);
        Assert.Equal("Error", RemoteDeliverySettlementStore.Read(parked.FolderPath)!.IntegrationOutcome);

        Assert.True(RemoteDeliverySettlementStore.RequeueInfrastructure(parked.FolderPath));
        var move = await stack.Transitions.MoveAsync(
            card.Id, TaskStates.AutoReview, _watchPath, cause: TimelineActors.System);
        Assert.Equal(MoveJobStatus.Success, move.Status);

        var retry = await stack.Resume.RunOnceAsync("infrastructure-requeue");

        Assert.Equal(1, retry.Integrated);
        Assert.Equal(2, calls);
        var completed = stack.Scanner.FindJob(card.Id, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, completed.State);
        var settlement = RemoteDeliverySettlementStore.Read(completed.FolderPath)!;
        Assert.Equal(nameof(MergeIntoIntegrationOutcome.Merged), settlement.IntegrationOutcome);
        Assert.False(settlement.DiscardCompletedReplay);
        Assert.Single(stack.Authority.GetTaskProjection(card.TaskKey).ReviewAttempts);
    }

    private static RemoteDeliverySettlementRecord Settlement(SeededCard card, bool shouldIntegrate) => new()
    {
        TaskKey = card.TaskKey,
        ReviewAttemptId = card.ReviewAttemptId,
        Outcome = nameof(ReviewTerminalOutcome.Pass),
        ShouldIntegrate = shouldIntegrate,
        BuildTestGate = shouldIntegrate
            ? nameof(RemoteBuildTestGateClass.NotApplicable)
            : nameof(RemoteBuildTestGateClass.Failed),
        GateReason = shouldIntegrate
            ? "The Remote Review plan has no applicable build/test gate."
            : "At least one applicable Remote Review build/test gate did not pass.",
        IntegrationBranch = "develop",
        IntegrationStrategy = IntegrationStrategies.DirectMerge,
        PipelineType = PipelineTypes.Task,
        DeliveredAtUtc = DateTimeOffset.UtcNow,
        Stage = RemoteDeliverySettlementStage.IntegrationPending,
        RecordedAtUtc = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// AGT-2996: an integration merges onto the Studio-owned lane; the
    /// checkout's <c>develop</c> follows only once the push worker published
    /// it, and this drill never pushes (<see cref="AutoPushStrategies.Never"/>).
    /// </summary>
    private static readonly string IntegrationLane = GitService.IntegrationLaneRef("develop");

    private bool IsOnIntegrationLane(string sha)
        => Git(_repo, ["merge-base", "--is-ancestor", sha, IntegrationLane], allowFailure: true) == 0;

    private TaskIntegrationStatus Status(Stack stack, string id)
        => stack.Integration
            .BuildLookup([stack.Scanner.FindJob(id, _watchPath)!])
            .Values
            .Single();

    /// <summary>
    /// A card in <c>4-auto-review</c> whose work sits on its own task branch and
    /// whose canonical ReviewAttempt has settled Pass - the durable state the
    /// backend had for AGT-2855 at 08:39.
    /// </summary>
    private SeededCard SeedPassedDelivery(
        Stack stack,
        string id,
        bool settleReview = true,
        string lane = TaskStates.AutoReview,
        ReviewTerminalOutcome reviewOutcome = ReviewTerminalOutcome.Pass)
    {
        Git(_repo, "checkout", "-q", "-b", "task/" + id, "develop");
        File.WriteAllText(Path.Combine(_repo, id + ".txt"), id + "\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "feat: " + id);
        var deliverySha = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "checkout", "-q", "develop");

        var taskKey = "AGT-" + id;
        var folder = Path.Combine(_watchPath, lane, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "task.json"),
            JsonSerializer.Serialize(
                new
                {
                    id,
                    key = taskKey,
                    title = id,
                    state = lane,
                    order = 1,
                    agent = "codex",
                    cliType = "codex",
                    mode = TaskModes.Coding,
                    projectName = Project,
                    ownerClientId = DefaultClientIdentity.Id,
                    commit = CommitRecord(deliverySha),
                    commits = new[] { CommitRecord(deliverySha) },
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"Implement {id}.\n");
        File.WriteAllText(Path.Combine(folder, "status.md"), "- Result: Success\n");
        stack.Pipeline.Begin(folder, PipelineCatalogue.Standard, Project, id);

        var run = stack.Authority.AcquireRun(
            taskKey, "repo_" + id, null, "runner-a", "coding-host", 60, "run-" + id).RunAttempt!;
        Assert.True(stack.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete-" + id),
            Outcome = "done",
            ResultSha = deliverySha,
        }).Accepted);
        var review = stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "repo_" + id, deliverySha, run.AttemptId, "req", "policy", [],
            "review-create-" + id)).ReviewAttempt!;

        if (settleReview)
        {
            var claimed = stack.Authority.ClaimReview(
                review.AttemptId, "reviewer", "review-host", 60, "review-claim-" + id).ReviewAttempt!;
            var settled = stack.Authority.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(
                    claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-settle-" + id),
                deliverySha,
                reviewOutcome,
                Reason: "All aspects passed."));
            Assert.True(settled.Accepted);
            Assert.Equal(reviewOutcome, settled.ReviewAttempt!.Outcome);
        }

        return new SeededCard(id, taskKey, folder, deliverySha, review.AttemptId);
    }
}
