using AgentStudio.Projects;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every history and its end are fixed values handed to a pure builder.

/// <summary>AGT-5866: the four times of a card add up to its span, without gaps and overlaps.</summary>
public sealed class CardPhaseTimesTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private sealed record History(TimelineEvent[] Events, CardActivity[] Runs, CardActivity[] Reviews, double? End);

    private static readonly Dictionary<string, History> Histories = new()
    {
        ["one clean round"] = new([Created(TaskStates.Ready), Lane(10, TaskStates.Ready, TaskStates.Progress),
            Lane(50, TaskStates.Progress, TaskStates.AutoReview), Lane(80, TaskStates.AutoReview, TaskStates.HumanReview),
            Lane(200, TaskStates.HumanReview, TaskStates.Completed)], [Act(12, 48)], [Act(55, 75)], 200),
        ["starts in backlog"] = new([Created(TaskStates.Backlog), Lane(500, TaskStates.Backlog, TaskStates.Ready),
            Lane(510, TaskStates.Ready, TaskStates.Progress)], [Act(511, 530)], [], null),
        ["still in ready"] = new([Created(TaskStates.Ready)], [], [], null),
        ["running now"] = new([Created(TaskStates.Ready), Lane(5, TaskStates.Ready, TaskStates.Progress)], [Act(6, null)], [], null),
        ["two rounds"] = new([Created(TaskStates.Ready), Lane(10, TaskStates.Ready, TaskStates.Progress),
            Lane(40, TaskStates.Progress, TaskStates.AutoReview), Lane(60, TaskStates.AutoReview, TaskStates.Ready),
            Lane(70, TaskStates.Ready, TaskStates.Progress), Lane(90, TaskStates.Progress, TaskStates.AutoReview),
            Lane(120, TaskStates.AutoReview, TaskStates.Completed)], [Act(10, 40), Act(71, 89)], [Act(41, 59), Act(95, 119)], 120),
        ["run and review overlap"] = new([Created(TaskStates.Ready), Lane(10, TaskStates.Ready, TaskStates.Progress),
            Lane(40, TaskStates.Progress, TaskStates.AutoReview)], [Act(10, 50)], [Act(40, 70)], 100),
        ["overlapping runs"] = new([Created(TaskStates.Ready), Lane(10, TaskStates.Ready, TaskStates.Progress)],
            [Act(10, 50), Act(30, 80)], [], 90),
        ["run without an end"] = new([Created(TaskStates.Ready), Lane(10, TaskStates.Ready, TaskStates.Progress),
            Lane(40, TaskStates.Progress, TaskStates.Escalated)], [Act(12, null)], [], 400),
        ["no runs recorded"] = new([Created(TaskStates.Ready), Lane(10, TaskStates.Ready, TaskStates.Progress),
            Lane(40, TaskStates.Progress, TaskStates.AutoReview), Lane(60, TaskStates.AutoReview, TaskStates.HumanReview)], [], [], 70),
        ["run before ready and after acceptance"] = new([Created(TaskStates.Backlog), Lane(20, TaskStates.Backlog, TaskStates.Ready),
            Lane(30, TaskStates.Ready, TaskStates.Progress)], [Act(5, 25), Act(60, 300)], [], 100),
    };

    public static TheoryData<string> Names => [.. Histories.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public void Four_times_add_up_to_the_span(string name)
    {
        var history = Histories[name];
        var times = CardPhaseTimesBuilder.Build(history.Events, history.Runs, history.Reviews, T0,
            history.End is { } end ? T0.AddMinutes(end) : null, T0.AddMinutes(1_000))!;

        Assert.Equal(CardPhases.All, times.Totals.Select(total => total.Phase));
        Assert.Equal(times.Seconds, times.Totals.Sum(total => total.Seconds), 6);
        Assert.Equal((times.To - times.From).TotalSeconds, times.Seconds, 6);
        Assert.Equal(times.From, times.Spans[0].From);
        Assert.Equal(times.To, times.Spans[^1].To);
        for (var i = 1; i < times.Spans.Count; i++) Assert.Equal(times.Spans[i - 1].To, times.Spans[i].From);
        Assert.Equal(history.End is null, times.Open);
    }

    [Fact]
    public void Runs_reviews_and_lanes_give_the_expected_minutes()
    {
        Assert.Equal([36, 20, 24, 120], Minutes("one clean round"));
        Assert.Equal([19, 0, 481, 0], Minutes("starts in backlog"));
        Assert.Equal([994, 0, 6, 0], Minutes("running now"));
        Assert.Equal([40, 20, 40, 0], Minutes("run and review overlap"));
        Assert.Equal([30, 20, 10, 10], Minutes("no runs recorded"));
        Assert.Equal([28, 0, 12, 360], Minutes("run without an end"));
    }

    [Fact]
    public void A_card_that_was_never_ready_has_no_times()
        => Assert.Null(CardPhaseTimesBuilder.Build([Created(TaskStates.Backlog)], [], [], T0, null, T0.AddDays(1)));

    private static double[] Minutes(string name)
    {
        var history = Histories[name];
        return CardPhaseTimesBuilder.Build(history.Events, history.Runs, history.Reviews, T0,
                history.End is { } end ? T0.AddMinutes(end) : null, T0.AddMinutes(1_000))!
            .Totals.Select(total => Math.Round(total.Seconds / 60, 3)).ToArray();
    }

    private static TimelineEvent Created(string lane) => new()
        { Ts = T0, Kind = TimelineEventKinds.PromptCreated, Details = new() { ["targetState"] = lane } };

    private static TimelineEvent Lane(double minute, string from, string to) => new()
        { Ts = T0.AddMinutes(minute), Kind = TimelineEventKinds.LaneChanged, Details = new() { ["from"] = from, ["to"] = to } };

    private static CardActivity Act(double from, double? to) => new(T0.AddMinutes(from), to is { } end ? T0.AddMinutes(end) : null);
}
