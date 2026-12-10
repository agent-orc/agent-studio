using System.Diagnostics;
using AgentStudio.Integration;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class GateFailureRouterTests
{
    [Fact]
    public async Task ProductionSizeDeliveryReconciliation()
    {
        const int completed = 1840;
        const int humanReview = 57;
        const int autoReview = 3;
        const int count = completed + humanReview + autoReview;
        var sha = Git(_repo, "rev-parse", "develop");
        SeedCompletedCards(completed, sha, withClaim: true);
        SeedCompletedCards(humanReview, sha, withClaim: true, TaskStates.HumanReview, completed);
        SeedCompletedCards(autoReview, sha, withClaim: true, TaskStates.AutoReview, completed + humanReview);
        var summaries = new List<string>();
        var stack = Build(reconcileLogger: new CollectingReconcileLogger(summaries));
        using var index = AttachIndex(stack);
        var cards = stack.Scanner.ScanAllAutomationJobs();
        Assert.Equal(count, cards.Count);

        // Warm Git for the repository through one card. The pass still
        // computes the remaining cards on its first visit.
        stack.Integration.BuildLookup([cards[0]]);
        var clock = Stopwatch.StartNew();
        var firstMoved = await stack.Reconciler.RunOnceAsync();
        var firstMs = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var secondMoved = await stack.Reconciler.RunOnceAsync();
        var secondMs = clock.Elapsed.TotalMilliseconds;

        // Measure the board projection independently from the reconciler.
        var projection = Build().Integration;
        clock.Restart();
        var firstProjection = projection.BuildProjectionLookup(cards);
        var firstProjectionMs = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var secondProjection = projection.BuildProjectionLookup(cards);
        var secondProjectionMs = clock.Elapsed.TotalMilliseconds;

        Console.WriteLine($"Delivery fixture cards={count} pass1Ms={firstMs:F3} pass2Ms={secondMs:F3} "
            + $"projection1Ms={firstProjectionMs:F3} projection2Ms={secondProjectionMs:F3}");
        foreach (var summary in summaries) Console.WriteLine(summary);

        Assert.Equal(0, firstMoved);
        Assert.Equal(0, secondMoved);
        Assert.Contains("scanned=1900 recomputed=1900 ", summaries[0]);
        Assert.Contains("scanned=1900 recomputed=0 ", summaries[1]);
        Assert.True(secondMs < firstMs * 0.1, $"First pass {firstMs:F3} ms, unchanged pass {secondMs:F3} ms");
        Assert.Equal(count, projection.CardComputationCount);
        Assert.Equal(count, secondProjection.Count);
        Assert.All(firstProjection.Values, status => Assert.Equal(IntegrationStatuses.Integrated, status.Status));
        foreach (var (key, status) in firstProjection)
            Assert.Same(status, secondProjection[key]);

        var firstMerge = stack.Merge.BuildLookup(cards);
        var secondMerge = stack.Merge.BuildLookup(cards);
        Assert.Equal(count, secondMerge.Count);
        foreach (var (key, signal) in firstMerge)
            Assert.Same(signal, secondMerge[key]);
    }

    [Fact]
    public async Task DeliveryReconciler_RecomputesOnlyTheCardThatMovedLane()
    {
        var sha = Git(_repo, "rev-parse", "develop");
        var ids = SeedCompletedCards(2, sha, withClaim: true, TaskStates.AutoReview);
        var summaries = new List<string>();
        var stack = Build(reconcileLogger: new CollectingReconcileLogger(summaries));
        using var index = AttachIndex(stack);
        await stack.Reconciler.RunOnceAsync();

        var outcome = await stack.Transitions.MoveAsync(ids[0], TaskStates.HumanReview, _watchPath,
            expectedSourceState: TaskStates.AutoReview, suppressProductExecution: true);
        Assert.Equal(MoveJobStatus.Success, outcome.Status);
        var (live, _) = index.GetCleanSnapshotPartitions();
        Assert.Equal(TaskStates.HumanReview, Assert.Single(live, card => card.Id == ids[0]).State);
        Assert.Equal(0, await stack.Reconciler.RunOnceAsync());
        Console.WriteLine(summaries[1]);
        Assert.Contains("scanned=2 recomputed=1 ", summaries[1]);
        Assert.Equal(3, stack.Integration.CardComputationCount);
    }

    [Fact]
    public async Task DeliveryReconciler_RecomputesOnlyTheCardWithNewIntegrationStatus()
    {
        var sha = Git(_repo, "rev-parse", "develop");
        SeedCompletedCards(2, sha, withClaim: true);
        var summaries = new List<string>();
        var stack = Build(reconcileLogger: new CollectingReconcileLogger(summaries));
        using var index = AttachIndex(stack);
        await stack.Reconciler.RunOnceAsync();
        var cards = stack.Scanner.ScanAllAutomationJobs();
        var before = stack.Integration.BuildLookup(cards);
        var changed = cards[0];
        IntegrationVerificationStore.Write(changed.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified, Sha = sha, IntegrationBranch = "develop",
        });

        Assert.Equal(0, await stack.Reconciler.RunOnceAsync());
        Assert.Contains("scanned=2 recomputed=1 ", summaries[1]);
        Assert.Equal(3, stack.Integration.CardComputationCount);
        var after = stack.Integration.BuildLookup(cards);
        Assert.Equal(IntegrationVerificationStates.Verified, after[changed.TaskKey].Verification?.State);
        Assert.Same(before[cards[1].TaskKey], after[cards[1].TaskKey]);
    }

    [Fact]
    public async Task DeliveryReconciler_RecomputesOnlyCardsUsingTheNewTargetHead()
    {
        var sha = Git(_repo, "rev-parse", "develop");
        SeedCompletedCards(2, sha, withClaim: true);
        var secondWatch = Path.Combine(_root, "second-store");
        var secondRepo = Path.Combine(_root, "second-repo");
        Git(_root, "clone", "-q", _repo, secondRepo);
        SeedCompletedCards(1, sha, withClaim: true, offset: 2, watchPath: secondWatch, project: "Second");
        var summaries = new List<string>();
        var stack = Build(reconcileLogger: new CollectingReconcileLogger(summaries),
            secondProject: ("Second", secondWatch, secondRepo));
        using var index = AttachIndex(stack);
        await stack.Reconciler.RunOnceAsync();
        var cards = stack.Scanner.ScanAllAutomationJobs();
        var before = stack.Integration.BuildLookup(cards);
        var mergeBefore = stack.Merge.BuildLookup(cards);

        Git(_repo, "commit", "-q", "--allow-empty", "-m", "advance target");
        Assert.Equal(0, await stack.Reconciler.RunOnceAsync());
        Assert.Contains("scanned=3 recomputed=2 ", summaries[1]);
        Assert.Equal(5, stack.Integration.CardComputationCount);
        var after = stack.Integration.BuildLookup(cards);
        var mergeAfter = stack.Merge.BuildLookup(cards);
        foreach (var card in cards)
        {
            if (card.ProjectName == Project)
                Assert.NotEqual(before[card.TaskKey].TargetRefFingerprint, after[card.TaskKey].TargetRefFingerprint);
            else
            {
                Assert.Same(before[card.TaskKey], after[card.TaskKey]);
                Assert.Same(mergeBefore[card.TaskKey], mergeAfter[card.TaskKey]);
            }
        }
    }

    [Fact]
    public async Task DeliveryReconciler_LogsWhyEveryCardNeededNewFacts()
    {
        SeedCompletedCards(2, Git(_repo, "rev-parse", "develop"), withClaim: true);
        var summaries = new List<string>();
        var stack = Build(reconcileLogger: new CollectingReconcileLogger(summaries));
        using var index = AttachIndex(stack);
        await stack.Reconciler.RunOnceAsync();

        Git(_repo, "commit", "-q", "--allow-empty", "-m", "advance target");
        await stack.Reconciler.RunOnceAsync();

        Assert.Contains("scanned=2 recomputed=2 ", summaries[1]);
        Assert.Contains("recomputeReason=target-refs-changed-for-all-cards", summaries[1]);
    }

    private static TaskIndexCache AttachIndex(Stack stack)
    {
        var index = new TaskIndexCache(stack.Scanner, NullLogger<TaskIndexCache>.Instance, stack.Configuration);
        stack.Scanner.SetIndexCache(index);
        return index;
    }
}
