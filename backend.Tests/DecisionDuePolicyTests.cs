using AgentStudio.Goals;
using AgentStudio.Operator;
using AgentStudio.Shared;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the dates are plain inputs of a pure policy that never reads "now".

/// <summary>Direct tests of the dates a waiting answer can have (AGT-5592); no host, clock or files.</summary>
public sealed class DecisionDuePolicyTests
{
    private static readonly DateTime Early = new(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Late = Early.AddDays(3);

    private static TaskInfo Card(string? milestone = "M1", string state = TaskStates.Ready, string goal = "A-G1")
        => new() { State = state, Goal = new(goal, milestone) };

    private static GoalView Goal(string state = "active", string milestone = "planned", string due = "2026-12-04")
        => new() { Key = "A-G1", State = state, Milestones = [
            new("M1", "First restore", due, [], milestone, []), new("M2", "Second restore", "2026-12-07", [], "planned", [])] };

    [Theory]
    [InlineData("active", "planned", "2026-12-04", true)]
    [InlineData("paused", "planned", "2026-12-04", true)]
    [InlineData("draft", "planned", "2026-12-04", false)]
    [InlineData("active", "reached", "2026-12-04", false)]
    [InlineData("active", "missed", "2026-12-04", false)]
    [InlineData("active", "planned", "soon", false)]
    public void Only_a_planned_milestone_of_a_live_goal_names_a_date(string goal, string milestone, string due, bool known)
        => Assert.Equal(known ? new DecisionDue(Early, "The milestone \"First restore\" needs the answer.") : null,
            DecisionDue.Milestone([Card()], [Goal(goal, milestone, due)]));

    [Fact]
    public void Only_an_open_card_with_a_known_milestone_counts_and_the_first_date_wins()
    {
        Assert.Null(DecisionDue.Milestone([], [Goal()]));
        Assert.Null(DecisionDue.Milestone([new TaskInfo { State = TaskStates.Ready }, Card(null), Card("M9"), Card(goal: "A-G2"),
            Card(state: TaskStates.Completed), Card(state: TaskStates.Archive)], [Goal()]));
        Assert.Equal(Early, DecisionDue.Milestone([Card("M2"), Card()], [Goal()])!.AtUtc);
        Assert.Equal(Late, DecisionDue.Milestone([Card("M2"), Card(state: TaskStates.Completed)], [Goal()])!.AtUtc);
    }

    [Fact]
    public void The_earliest_known_date_counts_and_none_stays_none()
    {
        Assert.Null(DecisionDue.Requested(null));
        Assert.Null(DecisionDue.Earliest(null, null));
        Assert.Equal(DecisionDue.Approval(Early),
            DecisionDue.Earliest(null, DecisionDue.TeamPermission(Late), DecisionDue.Approval(Early)));
        Assert.Equal(DateTimeKind.Utc, DecisionDue.Requested(DateTime.SpecifyKind(Early, DateTimeKind.Unspecified))!.AtUtc.Kind);
    }
}
