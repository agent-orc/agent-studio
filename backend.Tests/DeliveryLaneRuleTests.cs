using AgentStudio.Integration;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5487: the lane rule of a queued delivery and the notice of a move that comes too late.</summary>
public sealed class DeliveryLaneRuleTests : IDisposable
{
    private const string Person = "human:local-default";
    private static readonly DateTimeOffset Entered = new(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Directory.CreateTempSubdirectory("atp-lane-rule-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData(TaskStates.AutoReview, null, true, false, QueuedDeliveryLaneAction.Integrate)]
    [InlineData(TaskStates.AutoReview, null, false, false, QueuedDeliveryLaneAction.Supersede)]
    [InlineData(TaskStates.Escalated, null, true, true, QueuedDeliveryLaneAction.Withdraw)]
    [InlineData(TaskStates.Escalated, null, false, true, QueuedDeliveryLaneAction.Withdraw)]
    [InlineData(TaskStates.HumanReview, null, true, false, QueuedDeliveryLaneAction.Supersede)]
    [InlineData(TaskStates.Escalated, TaskStates.Escalated, true, true, QueuedDeliveryLaneAction.Integrate)]
    [InlineData(TaskStates.AutoReview, TaskStates.Escalated, true, true, QueuedDeliveryLaneAction.Withdraw)]
    [InlineData(null, null, true, true, QueuedDeliveryLaneAction.Supersede)]
    public void Lane_of_the_card_decides_about_its_queued_delivery(
        string? cardLane, string? retryLane, bool current, bool person, QueuedDeliveryLaneAction expected)
        => Assert.Equal(expected, QueuedDeliveryLanePolicy.Decide(new(cardLane, retryLane, current, person)));

    [Theory]
    [InlineData("publication-started", true)]
    [InlineData("publication-started,publication-queued", true)]
    [InlineData("publication-started,published", true)]
    [InlineData("publication-started,held", false)]
    [InlineData("publication-started,ejected", false)]
    [InlineData("publication-started,enqueued", false)]
    [InlineData("enqueued,dequeued,gate-started", false)]
    [InlineData("", false)]
    public void Last_step_of_this_lane_visit_tells_whether_the_publication_started(string kinds, bool expected)
    {
        var rows = kinds.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select((kind, index) => new IntegrationLaneEvent("Demo", "card", index, Entered.AddMinutes(index + 1), kind))
            .ToArray();

        Assert.Equal(expected, DeliveryLaneRule.PublicationStarted(rows, Entered.UtcDateTime));
        // The rows of an earlier visit to the lane say nothing about this one.
        Assert.False(DeliveryLaneRule.PublicationStarted(rows, Entered.AddHours(1).UtcDateTime));
    }

    [Theory]
    [InlineData(TaskStates.AutoReview, TaskStates.Escalated, Person, true)]
    [InlineData(TaskStates.AutoReview, TaskStates.Backlog, "operator-agent:demo", true)]
    [InlineData(TaskStates.HumanReview, TaskStates.Ready, Person, true)]
    // Acceptance does not try to stop the merge, and the engine needs no notice.
    [InlineData(TaskStates.HumanReview, TaskStates.Completed, Person, false)]
    [InlineData(TaskStates.AutoReview, TaskStates.AutoReview, Person, false)]
    [InlineData(TaskStates.AutoReview, TaskStates.HumanReview, "system", false)]
    public void Notice_goes_to_the_person_who_moves_a_card_of_a_started_publication(
        string from, string to, string actor, bool told)
    {
        var card = new TaskInfo { Id = "card", State = from, EnteredLaneAt = Entered.UtcDateTime };
        Assert.Null(DeliveryLaneRule.MoveNotice(card, to, actor, _folder, timeline: null));

        IntegrationLaneEvents.Append(_folder, "Demo", "card", DeliveryLaneRule.PublicationStartedEvent, sequence: 1,
            atUtc: Entered.AddMinutes(1));

        Assert.Equal(told ? "This delivery is already being merged into develop. Moving the card does not stop it." : null,
            DeliveryLaneRule.MoveNotice(card, to, actor, _folder, timeline: null));
    }

    [Theory]
    [InlineData(-20, true)]
    // The publication of an earlier round says nothing about the delivery of this one.
    [InlineData(-40, false)]
    public void Merged_card_that_the_engine_moved_to_human_review_still_gets_the_notice(int publishedMinutes, bool told)
    {
        var now = Entered.UtcDateTime;
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        timeline.Append(_folder, new TimelineEvent
        {
            Ts = now.AddMinutes(-30), Kind = TimelineEventKinds.LaneChanged, Actor = "system", Summary = "Delivered.",
            Details = new Dictionary<string, string> { ["from"] = TaskStates.Progress, ["to"] = TaskStates.AutoReview },
        });
        IntegrationLaneEvents.Append(_folder, "Demo", "card", "published", sequence: 1,
            atUtc: Entered.AddMinutes(publishedMinutes));
        var card = new TaskInfo { Id = "card", State = TaskStates.HumanReview, EnteredLaneAt = now.AddMinutes(-10) };

        Assert.Equal(told ? DeliveryLaneRule.AlreadyMergingNotice : null,
            DeliveryLaneRule.MoveNotice(card, TaskStates.Escalated, Person, _folder, timeline));
        Assert.Null(DeliveryLaneRule.MoveNotice(card, TaskStates.Completed, Person, _folder, timeline));
    }
}
