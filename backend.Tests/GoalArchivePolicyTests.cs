using Xunit;
using AgentStudio.Docs;
using AgentStudio.Goals;

namespace AgentStudio.Tests;

/// <summary>AGT-5558: which goals are archived, which moves are a return, and which state the page of a goal takes.</summary>
public sealed class GoalArchivePolicyTests
{
    private static readonly DateTime MovedAt = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("outcome", "achieved", true)]
    [InlineData("outcome", "closed", true)]
    [InlineData("outcome", "dropped", true)]
    [InlineData("outcome", "active", false)]
    [InlineData("outcome", "paused", false)]
    [InlineData("guardrail", "achieved", false)]
    [InlineData(null, null, false)]
    public void Only_an_ended_outcome_is_archived(string? type, string? state, bool archived) =>
        Assert.Equal(archived, GoalContracts.IsArchived(type, state));

    [Theory]
    [InlineData("achieved", "active", true)]
    [InlineData("closed", "active", true)]
    [InlineData("paused", "active", false)]
    [InlineData("proposed", "active", false)]
    [InlineData("achieved", "closed", false)]
    public void A_return_leads_from_achieved_or_closed_to_active(string from, string to, bool isReturn) =>
        Assert.Equal(isReturn, GoalContracts.IsReturn(from, to));

    [Theory]
    [InlineData("active", "achieved", "active", "done")]
    [InlineData("achieved", "closed", "done", null)]
    [InlineData("active", "dropped", "active", "done")]
    [InlineData("achieved", "active", "done", "active")]
    [InlineData("achieved", "active", "active", null)]
    [InlineData("paused", "active", "done", null)]
    [InlineData("active", "paused", "active", null)]
    public void The_page_follows_the_goal_into_the_archive_and_back(string from, string to, string page, string? expected) =>
        Assert.Equal(expected, GoalDocumentPolicy.FollowingState(Goal(from, to), Page(page, MovedAt.AddDays(-1)), onlyMissed: false));

    [Theory]
    [InlineData(-1, "done")]
    [InlineData(1, null)]
    public void A_repeated_move_leaves_a_page_that_changed_after_the_goal(int minutes, string? expected) =>
        Assert.Equal(expected, GoalDocumentPolicy.FollowingState(Goal("active", "achieved"), Page("active", MovedAt.AddMinutes(minutes)), onlyMissed: true));

    [Fact]
    public void A_guardrail_and_a_goal_without_history_move_no_page()
    {
        var page = Page("active", MovedAt);
        Assert.Null(GoalDocumentPolicy.FollowingState(Goal("at-risk", "healthy") with { Type = GoalContracts.Guardrail }, page, onlyMissed: false));
        Assert.Null(GoalDocumentPolicy.FollowingState(Goal("active", "achieved") with { LastStateChange = null }, page, onlyMissed: false));
    }

    private static GoalView Goal(string from, string to) => new()
    {
        Key = "AGT-G1", Type = GoalContracts.Outcome, State = to,
        LastStateChange = new GoalHistoryEntry(MovedAt.ToString("O"), "Studio", "All milestones reached", from, to),
    };

    private static WorkbenchListItem Page(string state, DateTime changed) =>
        new("page", "Page", "", "active", null, changed, "index.html", true, null, []) { Kind = "goal", State = state, Goals = ["AGT-G1"] };
}
