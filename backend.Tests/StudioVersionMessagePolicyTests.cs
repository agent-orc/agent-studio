using AgentStudio.Deploy;
using AgentStudio.Runner;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5539: the choices behind a message about a version, without a host.</summary>
// clock-independent: the policy gets every time as a value.
public sealed class StudioVersionMessagePolicyTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 28, 11, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("feature", false)]
    [InlineData("bug", true)]
    [InlineData("chore", true)]
    public void Only_a_feature_is_news(string type, bool repair)
        => Assert.Equal(new("Title", "Text", repair), StudioVersionMessagePolicy.Card("Title", "Text", type));

    [Theory]
    [InlineData("verified", true)]
    [InlineData("failed", false)]
    [InlineData(null, false)]
    public void A_backup_is_tested_only_after_a_passed_check(string? verification, bool tested)
        => Assert.Equal(new(At, tested), StudioVersionMessagePolicy.Backup("2026-12-28T11:30:00Z", verification));

    [Theory]
    [InlineData(null)]
    [InlineData("yesterday")]
    public void A_backup_without_a_readable_time_is_not_named(string? createdAt)
        => Assert.Null(StudioVersionMessagePolicy.Backup(createdAt, "verified"));

    [Theory]
    [InlineData("live", OrchestratorLogKinds.Observation)]
    [InlineData("waits-for-owner", OrchestratorLogKinds.Alert)]
    [InlineData("went-back", OrchestratorLogKinds.Alert)]
    public void The_event_decides_the_kind_and_the_first_line_is_the_summary(string name, string kind)
    {
        var entry = StudioVersionMessagePolicy.Entry(new("one", name, "First.\nSecond.\nThird.", At));
        Assert.Equal((kind, "First.", "Second.\nThird.", "one", At.UtcDateTime),
            (entry.Kind, entry.Summary, entry.Reasoning, entry.ReceiptId, entry.Ts));
        Assert.Null(StudioVersionMessagePolicy.Entry(new("one", name, "First.", At)).Reasoning);
    }

    [Fact]
    public void A_commit_has_one_summary_and_only_the_newest_are_kept()
    {
        var state = new StudioVersionState();
        for (var number = 0; number <= StudioVersionMessagePolicy.KeptSummaries; number++)
            state = StudioVersionMessagePolicy.WithSummary(state, new($"commit-{number}", "Text", "actor", At));
        Assert.Equal((StudioVersionMessagePolicy.KeptSummaries, "commit-1"), (state.Summaries.Count, state.Summaries[0].Commit));

        state = StudioVersionMessagePolicy.WithSummary(state, new("commit-5", "Better", "actor", At));
        Assert.Equal(StudioVersionMessagePolicy.KeptSummaries, state.Summaries.Count);
        Assert.Equal("Better", Assert.Single(state.Summaries, item => item.Commit == "commit-5").Text);
        Assert.Equal("commit-5", state.Summaries[^1].Commit);
    }
}
