using AgentStudio.Integration;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class IntegrationRoundTakeBackPolicyTests
{
    private const string Delivery = "1111111111111111111111111111111111111111";
    private const string Published = "2222222222222222222222222222222222222222";
    private const string Earlier = "3333333333333333333333333333333333333333";

    [Theory]
    [InlineData(TaskStates.Ready, TaskStates.HumanReview, true, true, QueuedRoundMoveAction.TakeBack)]
    [InlineData(TaskStates.Ready, TaskStates.Preparation, true, true, QueuedRoundMoveAction.TakeBack)]
    [InlineData(TaskStates.Ready, TaskStates.HumanReview, true, false, QueuedRoundMoveAction.KeepNotRequested)]
    [InlineData(TaskStates.Ready, TaskStates.Progress, true, true, QueuedRoundMoveAction.KeepNotRequested)]
    [InlineData(TaskStates.Ready, TaskStates.Completed, true, true, QueuedRoundMoveAction.KeepNotRequested)]
    [InlineData(TaskStates.Preparation, TaskStates.HumanReview, true, false, QueuedRoundMoveAction.TakeBack)]
    [InlineData(TaskStates.AutoReview, TaskStates.HumanReview, true, false, QueuedRoundMoveAction.TakeBack)]
    [InlineData(TaskStates.Preparation, TaskStates.Backlog, true, false, QueuedRoundMoveAction.KeepNotRequested)]
    [InlineData(TaskStates.AutoReview, TaskStates.HumanReview, false, true, QueuedRoundMoveAction.KeepNotRequested)]
    public void Only_an_operator_move_takes_a_round_back(
        string from, string to, bool operatorMove, bool revoke, QueuedRoundMoveAction expected)
        => Assert.Equal(expected, IntegrationConflictPolicy.QueuedRoundMove(
            new(from, to, operatorMove, revoke, RoundWaiting: true, RunSinceQueued: false, DeliveryIntegrated: true)));

    [Theory]
    [InlineData(false, false, true, QueuedRoundMoveAction.KeepNoWaitingRound)]
    [InlineData(true, true, true, QueuedRoundMoveAction.KeepRunStarted)]
    [InlineData(true, false, null, QueuedRoundMoveAction.CheckDelivery)]
    [InlineData(true, false, false, QueuedRoundMoveAction.KeepNotIntegrated)]
    public void A_round_is_kept_without_proof(bool waiting, bool run, bool? integrated, QueuedRoundMoveAction expected)
        => Assert.Equal(expected, IntegrationConflictPolicy.QueuedRoundMove(
            new(TaskStates.Ready, TaskStates.HumanReview, true, true, waiting, run, integrated)));

    [Theory]
    [InlineData("human:owner", true)]
    [InlineData("service-account:ops", true)]
    [InlineData("operator-agent:a/session:b", true)]
    [InlineData("system", false)]
    [InlineData(null, false)]
    public void Operator_actors_are_people_and_operator_accounts(string? actor, bool expected)
        => Assert.Equal(expected, TimelineActors.IsOperator(actor));

    [Fact]
    public void The_timeline_tells_whether_a_run_started_or_the_round_was_taken_back()
    {
        TimelineEvent[] queued = [Lane(TaskStates.Ready, LaneChangeCauses.IntegrationRecovery), Row(TimelineEventKinds.IntegrationRecoveryQueued)];
        static (bool TakenBack, bool RunStarted)? Read(params TimelineEvent[] rows)
            => IntegrationRoundFacts.LatestRound(rows) is { } round ? (round.TakenBack, round.RunStarted) : null;

        Assert.Null(Read());
        Assert.Equal((false, false), Read(queued));
        Assert.Equal((false, false), Read([.. queued, Lane(TaskStates.Preparation)]));
        Assert.Equal((false, true), Read([.. queued, Lane(TaskStates.Progress)]));
        Assert.Equal((false, true), Read([.. queued, Row(TimelineEventKinds.AgentRunStarted)]));
        Assert.Equal((true, false), Read([.. queued, Row(TimelineEventKinds.IntegrationRoundTakenBack)]));
        // A claim between the move into Ready and the queued row is a run of this round.
        Assert.Equal((false, true), Read(queued[0], Lane(TaskStates.Progress), queued[1]));
        // A run before the round does not end it.
        Assert.Equal((false, false), Read([Row(TimelineEventKinds.AgentRunStarted), .. queued]));
    }

    [Fact]
    public void The_publishing_commit_joins_the_generation_it_publishes()
    {
        TaskCommitInfo[] chain =
        [
            new() { Sha = Earlier, DeliveryGeneration = 1, SupersededBySha = Published },
            new() { Sha = Delivery, DeliveryGeneration = 2, DeliveryAttemptId = "run-2", SupersededBySha = Published },
            new() { Sha = Published, DeliveryGeneration = 1, DeliveryAttemptId = "run-1" },
        ];

        var aligned = DeliveryGenerationPolicy.WithPublishedGeneration(chain);

        Assert.Equal([1, 2, 2], aligned.Select(commit => commit.DeliveryGeneration ?? 0));
        Assert.Equal("run-2", aligned[2].DeliveryAttemptId);
        Assert.Equal(aligned, DeliveryGenerationPolicy.WithPublishedGeneration(aligned));
        // A commit that published only an earlier generation stays history.
        TaskCommitInfo[] newer = [.. chain, new() { Sha = new string('4', 40), DeliveryGeneration = 3 }];
        Assert.Equal(newer, DeliveryGenerationPolicy.WithPublishedGeneration(newer));
    }

    [Fact]
    public void A_newer_delivery_than_the_round_has_no_integration_commit_to_name()
    {
        TaskCommitInfo[] chain =
        [
            new() { Sha = Delivery, DeliveryGeneration = 1 },
            new() { Sha = Published, DeliveryGeneration = 2 },
        ];
        var status = new TaskIntegrationStatus { Status = IntegrationStatuses.Integrated };
        var contained = new HashSet<string> { Delivery, Published };

        Assert.Null(IntegrationRoundFacts.IntegrationCommit(chain, Delivery, status, contained));
        Assert.Equal(Published, IntegrationRoundFacts.IntegrationCommit(chain, Published, status, contained));
    }

    private static TimelineEvent Row(string kind) => new() { Ts = DateTime.UnixEpoch, Kind = kind };

    private static TimelineEvent Lane(string to, string? cause = null) => new()
    {
        Ts = DateTime.UnixEpoch,
        Kind = TimelineEventKinds.LaneChanged,
        Details = cause is null ? new() { ["to"] = to } : new() { ["to"] = to, [LaneChangeCauses.DetailKey] = cause },
    };
}
