using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5478: the fingerprint text and the pure rules of a host pause.</summary>
public sealed class HostPreparationPausePolicyTests
{
    private const string Cause = "runner-environment-preparation-failed";
    private static readonly DateTime Now = new(2026, 12, 27, 11, 33, 0, DateTimeKind.Utc);
    private static readonly HostPreparationPauseSettings Settings = new(
        TimeSpan.FromMinutes(30), 3, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(60));

    [Theory]
    [InlineData(
        "fatal: Unable to create '/srv/work/PROJ-002/worktrees/AGT-5474/index.lock': File exists. run=run_1f023d42aa18406fa6e6053976f07617",
        "fatal: Unable to create '/home/agent/PROJ-007/worktrees/WEB-12/index.lock': File exists. run=run_9c023d42aa18406fa6e6053976f07617")]
    [InlineData(
        "git worktree add -B AGT-5474 /srv/worktrees/AGT-5474 6d00b26357a exceeded its deadline",
        "git worktree add -B AGT-5475 /srv/worktrees/AGT-5475 630fb81d0f4 exceeded its deadline")]
    [InlineData(
        "clone of card AGT-1 failed; attempt=1f023d42-aa18-406f-a6e6-053976f07617; worktree=/a/b; host=x",
        "clone of card AGT-22 failed; attempt=2f023d42-aa18-406f-a6e6-053976f07617; worktree=/c/d/e; host=x")]
    public void One_defect_has_one_fingerprint_on_every_card(string left, string right)
        => Assert.Equal(RemoteClaimFailureBudget.Fingerprint(Cause, left), RemoteClaimFailureBudget.Fingerprint(Cause, right));

    [Theory]
    [InlineData("fatal: Unable to create '/w/AGT-1/index.lock': File exists", "fatal: Unable to create '/w/AGT-1/index.lock': No space left on device")]
    [InlineData("clone failed: https://github.com/acme/site 403", "clone failed: https://github.com/acme/shop 403")]
    [InlineData("step prepare-3 failed", "step prepare-4 failed")]
    [InlineData("the defaced checkout", "the effaced checkout")]
    public void Different_errors_have_different_fingerprints(string left, string right)
        => Assert.NotEqual(RemoteClaimFailureBudget.Fingerprint(Cause, left), RemoteClaimFailureBudget.Fingerprint(Cause, right));

    [Fact]
    public void Failures_of_enough_different_cards_start_a_pause()
    {
        Assert.Equal([0, 1, 2, 3], HostPreparationPausePolicy.FailuresThatPause(
            [Failed("a", 20), Failed("a", 15), Failed("b", 10), Failed("c", 0)], Settings, Now));
        Assert.Empty(HostPreparationPausePolicy.FailuresThatPause(
            [Failed("a", 20), Failed("a", 15), Failed("a", 10), Failed("b", 0)], Settings, Now));
    }

    [Fact]
    public void A_success_in_between_the_window_and_an_earlier_pause_end_the_streak()
    {
        Assert.Empty(HostPreparationPausePolicy.FailuresThatPause(
            [Failed("a", 20), Failed("b", 15), new("x", false, Now.AddMinutes(-10)), Failed("c", 0)], Settings, Now));
        Assert.Empty(HostPreparationPausePolicy.FailuresThatPause(
            [Failed("a", 31), Failed("b", 15), Failed("c", 0)], Settings, Now));
        Assert.Empty(HostPreparationPausePolicy.FailuresThatPause(
            [Failed("a", 20) with { Settled = true }, Failed("b", 15), Failed("c", 0)], Settings, Now));
    }

    [Theory]
    [InlineData(10, 20)]
    [InlineData(20, 40)]
    [InlineData(40, 60)]
    [InlineData(60, 60)]
    public void The_next_pause_is_twice_as_long_up_to_the_longest(int previous, int next)
        => Assert.Equal(TimeSpan.FromMinutes(next),
            HostPreparationPausePolicy.NextPause(TimeSpan.FromMinutes(previous), Settings));

    [Theory]
    [InlineData(null, false, HostPreparationAdmission.Open)]
    [InlineData(1, false, HostPreparationAdmission.Paused)]
    [InlineData(0, false, HostPreparationAdmission.OneCard)]
    [InlineData(0, true, HostPreparationAdmission.WaitsForCard)]
    public void A_paused_host_gets_one_card_when_its_time_is_over(int? minutesLeft, bool preparing, HostPreparationAdmission expected)
        => Assert.Equal(expected, HostPreparationPausePolicy.Admit(
            minutesLeft is { } left ? Now.AddMinutes(left) : null, preparing, Now));

    [Theory]
    [InlineData(3, 1, 2)]
    [InlineData(3, 3, 0)]
    [InlineData(1, 4, 0)]
    public void Failures_of_the_host_leave_the_attempts_of_the_card(int recorded, int causedByHost, int remaining)
        => Assert.Equal(remaining, HostPreparationPausePolicy.RemainingAttempts(recorded, causedByHost));

    private static HostPreparationResult Failed(string card, int minutesAgo) => new(card, true, Now.AddMinutes(-minutesAgo));
}
