using AgentStudio.Integration;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5878: only a merge round of a reviewed delivery starts with an open dependency.</summary>
public sealed class MergeRoundDependencyPolicyTests : IDisposable
{
    private static readonly MergeRoundDependencyFacts MergeRound =
        new(TaskStates.Ready, true, "abc", "ABC", "Pass", false, false);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "merge-round-" + Guid.NewGuid().ToString("N"));
    private readonly TimelineLog _timeline = new(NullLogger<TimelineLog>.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void Only_a_ready_merge_round_of_a_passed_delivery_starts_with_open_dependencies()
    {
        Assert.True(Starts(MergeRound));
        Assert.True(Starts(MergeRound with { ReviewOutcome = "IntegrationBranchDefect" }));

        Assert.False(Starts(MergeRound with { Lane = TaskStates.Progress }));
        Assert.False(Starts(MergeRound with { ConflictRoundActive = false }));
        Assert.False(Starts(MergeRound with { ConflictDeliverySha = null, ReviewedDeliverySha = null }));
        Assert.False(Starts(MergeRound with { ReviewedDeliverySha = null }));
        Assert.False(Starts(MergeRound with { ReviewedDeliverySha = "other" }));
        Assert.False(Starts(MergeRound with { ReviewOutcome = null }));
        Assert.False(Starts(MergeRound with { ReviewOutcome = "DeliveryMergeConflict" }));
        Assert.False(Starts(MergeRound with { PersonContinuationQueued = true }));
        Assert.False(Starts(MergeRound with { ReturnedForIntegration = true }));
    }

    [Fact]
    public void Facts_beside_the_card_tell_a_merge_round_from_other_rounds()
    {
        var card = ConflictRound();
        Assert.True(MergeRoundDependencies.AreWaived(card));
        // A rescued round and a retry without a saved intent stay merge rounds.
        Assert.True(MergeRoundDependencies.AreWaived(card with { PendingIntent = null }));
        Assert.True(MergeRoundDependencies.AreWaived(card with
        { PendingIntent = new() { SavedReason = FollowUpQueueReasons.RunStopped("host-restart") } }));

        Assert.False(MergeRoundDependencies.AreWaived(card with { References = new() }));
        foreach (var person in new PendingIntent[]
                 {
                     new() { SavedReason = FollowUpQueueReasons.ProjectBusy },
                     new() { SavedReason = FollowUpQueueReasons.LaneNotRunnable },
                     new() { SavedReason = FollowUpQueueReasons.DeliveryUnderReview },
                     new() { SavedReason = FollowUpQueueReasons.RemoteExecution },
                     new() { SavedReason = "other", Author = "human:owner" },
                 })
            Assert.False(MergeRoundDependencies.AreWaived(card with { PendingIntent = person }));
    }

    [Fact]
    public void A_merge_round_that_returned_to_wait_for_its_dependency_does_not_start_again()
    {
        var card = ConflictRound();
        Move(TaskStates.Ready, TaskStates.Progress, LaneChangeCauses.Claimed, null);
        Move(TaskStates.Progress, TaskStates.Ready, LaneChangeCauses.LeaseRecovery, null);
        Assert.True(MergeRoundDependencies.AreWaived(card));

        Move(TaskStates.Ready, TaskStates.Progress, LaneChangeCauses.Claimed, null);
        Move(TaskStates.Progress, TaskStates.Ready, LaneChangeCauses.Promoted, LaneChangeCauses.DetailWaitingForIntegration);
        Assert.False(MergeRoundDependencies.AreWaived(card));
    }

    [Fact]
    public void A_waived_edge_is_named_and_every_reader_sees_the_same_answer()
    {
        var open = new TaskInfo { Id = "a", Key = "A", State = TaskStates.Archive };
        var decision = new TaskInfo
        {
            Id = "d", Key = "D", Kind = TaskKinds.Decision, State = TaskStates.HumanReview,
            Decision = new() { Status = DecisionStatuses.Pending },
        };
        var done = new TaskInfo { Id = "c", Key = "C", State = TaskStates.Completed };
        var card = new TaskInfo
        {
            Id = "b", Key = "B", State = TaskStates.Ready,
            References = new() { DependsOn = [new("A", releaseGate: true), new("D"), new("MISSING"), new("C")] },
        };
        var index = TaskReferenceIndex.Build([open, decision, done, card]);

        var held = index.EvaluateWaitsOn(card);
        Assert.True(held.Blocked);
        Assert.True(held.UnsatisfiableGate);

        var waived = index.EvaluateWaitsOn(card with { MergeRoundWaivesDependencies = true });
        Assert.False(waived.Blocked);
        Assert.False(waived.UnsatisfiableGate);
        Assert.All(waived.Items, item => Assert.True(
            item is { Fulfilled: true, WaitingForRelease: false, Unsatisfiable: false, PendingDecision: false }));
        Assert.Equal(["merge-round", "merge-round", "merge-round", "completion"],
            waived.Items.Select(item => item.FulfillmentRule));
    }

    [Fact]
    public void A_dependency_cycle_still_holds_a_merge_round()
    {
        var a = new TaskInfo { Id = "a", Key = "A", State = TaskStates.Ready, References = new() { DependsOn = [new("B")] } };
        var b = new TaskInfo
        {
            Id = "b", Key = "B", State = TaskStates.Ready, MergeRoundWaivesDependencies = true,
            References = new() { DependsOn = [new("A")] },
        };
        var status = TaskReferenceIndex.Build([a, b]).EvaluateWaitsOn(b);
        Assert.True(status.CycleDetected);
        Assert.True(status.Blocked);
        Assert.Equal("delivery-integration", Assert.Single(status.Items).FulfillmentRule);
    }

    private static bool Starts(MergeRoundDependencyFacts facts) => MergeRoundDependencyPolicy.StartsWithOpenDependencies(facts);

    private TaskInfo ConflictRound()
    {
        var sha = new string('b', 40);
        Directory.CreateDirectory(_folder);
        ReviewVerificationStore.Write(_folder, new() { Outcome = "Pass", ResultSha = sha });
        Assert.Null(IntegrationConflictRecovery.PrepareQueued(new("fixture", "b", _folder, _folder, "develop",
                IntegrationStrategies.DirectMerge, PipelineTypes.Task, DateTimeOffset.UnixEpoch), sha,
            MergeIntoIntegrationResult.RequiresAgentRound(["shared.cs"], "Conflict.")));
        Move(TaskStates.AutoReview, TaskStates.Ready, LaneChangeCauses.IntegrationRecovery, null);
        return new TaskInfo
        {
            Id = "b", Key = "B", State = TaskStates.Ready, FolderPath = _folder,
            References = new() { DependsOn = [new("A")] },
            PendingIntent = new() { SavedReason = IntegrationAgentRoundService.AttributionAmbiguousReason },
        };
    }

    private void Move(string from, string to, string cause, string? detail)
    {
        var details = new Dictionary<string, string>
        { ["from"] = from, ["to"] = to, [LaneChangeCauses.DetailKey] = cause };
        if (detail is not null) details[LaneChangeCauses.DetailQualifierKey] = detail;
        Assert.True(_timeline.Append(_folder, TimelineEventKinds.LaneChanged, TimelineActors.System, "Lane changed", details: details));
    }
}
