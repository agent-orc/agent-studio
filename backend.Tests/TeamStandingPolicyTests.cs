using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5397: does the team work, since when, and why not.</summary>
public sealed class TeamStandingPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = Now.AddDays(-10);

    private static TeamMemberStandingFacts Member(string id, DateTime? ends, string state = TeamMemberStates.Active,
        bool onboarded = true, bool needs = true, DateTime? revoked = null, DateTime? since = null) =>
        new(id, state, since ?? Start, onboarded, needs, ends is not { } end ? null
            : new(end.AddDays(-7), end, revoked, revoked is null && end > Now));

    /// <summary>A grant without an end date; a deadline in the past paused it, whether or not a review recorded that.</summary>
    private static TeamMemberStandingFacts UntilEnded(string id, DateTime deadline, DateTime? paused = null, DateTime? revoked = null) =>
        new(id, TeamMemberStates.Active, Start, true, true, TeamMemberPermission.FromGrants([new StandingGrant
        {
            Id = "grant-" + id, PrincipalId = id, Scope = new(OperatorScopeKinds.Workspace), IssuedBy = "owner", Reason = "Team membership",
            IssuedAt = deadline.AddDays(-30), ExpiresAt = deadline, UntilEnded = true, PausedAt = paused, RevokedAt = revoked,
        }], Now));

    private static TeamStanding Evaluate(params TeamMemberStandingFacts[] members) => TeamStandingPolicy.Evaluate(members, false, Now);

    [Fact]
    public void The_brief_uses_only_grants_already_issued_and_prefers_a_live_one()
    {
        var grant = new StandingGrant
        {
            Id = "grant", PrincipalId = "member", Scope = new(OperatorScopeKinds.Workspace),
            IssuedBy = "owner", Reason = "Team membership", IssuedAt = Now, ExpiresAt = Now.AddDays(7),
        };
        var future = grant with { IssuedAt = Now.AddMinutes(1) };
        var ended = grant with { IssuedAt = Start, ExpiresAt = Now };
        var revoked = grant with { IssuedAt = Now.AddDays(-1), RevokedAt = Now };
        Assert.Null(TeamMemberPermission.FromGrants([future], Now));
        Assert.False(TeamMemberPermission.FromGrants([ended, future], Now)!.Live);
        Assert.Equal(Now, TeamMemberPermission.FromGrants([ended, revoked], Now)!.RevokedAtUtc);
        var live = grant with { IssuedAt = Now.AddDays(-2) };
        Assert.True(TeamMemberPermission.FromGrants([revoked, live, future], Now)!.Live);
        Assert.True(TeamMemberPermission.FromGrants([grant], Now)!.Live);
    }

    [Fact]
    public void A_valid_permission_works_since_the_last_member_started()
    {
        var team = Evaluate(Member("a", Now.AddDays(5)), Member("b", Now.AddDays(4)));
        Assert.Equal((TeamStandings.Working, Now.AddDays(-2), null, Now.AddDays(4), TeamPermissionStates.Valid),
            (team.State, team.SinceUtc, team.Reason, team.PermissionEndsAtUtc, team.Permission));
    }

    [Theory]
    [InlineData(24 * 60, TeamPermissionStates.Ending)]
    [InlineData(24 * 60 + 1, TeamPermissionStates.Valid)]
    public void A_permission_is_announced_24_hours_before_it_ends(int minutes, string expected)
    {
        var team = Evaluate(Member("a", Now.AddMinutes(minutes)), Member("b", Now.AddDays(5)));
        Assert.Equal((TeamStandings.Working, expected, Now.AddMinutes(minutes)), (team.State, team.Permission, team.PermissionEndsAtUtc));
    }

    [Fact]
    public void An_ended_permission_stands_still_since_the_last_member_stopped()
    {
        var team = Evaluate(Member("a", Now.AddDays(-4)), Member("b", Now.AddDays(-3)),
            Member("c", Now.AddDays(-3), TeamMemberStates.Paused, since: Now.AddDays(-5)));
        Assert.Equal((TeamStandings.StandingStill, Now.AddDays(-3), TeamStopReasons.PermissionEnded, Now.AddDays(-3), TeamPermissionStates.Ended),
            (team.State, team.SinceUtc, team.Reason, team.PermissionEndsAtUtc, team.Permission));
        Assert.Equal([TeamStopReasons.PermissionEnded, TeamStopReasons.PermissionEnded, TeamStopReasons.Paused],
            team.Members.Select(member => member.StopReason));
    }

    [Fact]
    public void A_part_of_the_team_works_and_the_ended_part_is_named()
    {
        var team = Evaluate(Member("a", Now.AddDays(-1)), Member("b", Now.AddDays(5)), Member("c", null, needs: false));
        Assert.Equal((TeamStandings.PartlyWorking, Now.AddDays(-1), TeamStopReasons.PermissionEnded, TeamPermissionStates.Ended),
            (team.State, team.SinceUtc, team.Reason, team.Permission));
        Assert.Equal(Now.AddDays(-1), team.PermissionEndsAtUtc);
        Assert.Equal(2, team.Members.Count(member => member.Works));
    }

    [Fact]
    public void A_permission_without_an_end_date_is_never_announced()
    {
        var team = Evaluate(UntilEnded("a", Now.AddHours(5)), UntilEnded("b", Now.AddDays(20)));
        Assert.Equal((TeamStandings.Working, null, null, TeamPermissionStates.Valid),
            (team.State, team.Reason, team.PermissionEndsAtUtc, team.Permission));
    }

    [Theory]
    [InlineData(5 * 24, TeamPermissionStates.Valid)]
    [InlineData(10, TeamPermissionStates.Ending)]
    public void Only_the_dated_permission_gives_the_end(int hours, string expected)
    {
        var team = Evaluate(Member("a", Now.AddHours(hours)), UntilEnded("b", Now.AddHours(5)));
        Assert.Equal((Now.AddHours(hours), expected), (team.PermissionEndsAtUtc, team.Permission));
    }

    [Fact]
    public void A_paused_permission_has_its_own_reason_since_the_pause()
    {
        var recorded = UntilEnded("a", Now.AddDays(-3), paused: Now.AddDays(-2));
        var team = Evaluate(recorded, UntilEnded("b", Now.AddDays(-4)));
        Assert.Equal((TeamStandings.StandingStill, TeamStopReasons.PermissionPaused, Now.AddDays(-2)), Facts(team));
        Assert.Equal((null, null), (team.PermissionEndsAtUtc, team.Permission));
        // Without a recorded pause the deadline stopped the member.
        Assert.Equal([(TeamStopReasons.PermissionPaused, Now.AddDays(-2)), (TeamStopReasons.PermissionPaused, Now.AddDays(-4))],
            team.Members.Select(member => (member.StopReason, member.SinceUtc!.Value)));

        var partly = Evaluate(recorded, UntilEnded("b", Now.AddHours(5)));
        Assert.Equal((TeamStandings.PartlyWorking, TeamStopReasons.PermissionPaused, Now.AddDays(-2)), Facts(partly));
        Assert.Equal((null, TeamPermissionStates.Valid), (partly.PermissionEndsAtUtc, partly.Permission));
        // A withdrawn grant does not come back with a renewal, even when it had paused before.
        Assert.Equal(TeamStopReasons.PermissionMissing,
            Evaluate(UntilEnded("a", Now.AddDays(-3), Now.AddDays(-2), Now.AddDays(-1))).Reason);
    }

    [Fact]
    public void A_paused_permission_ranks_directly_after_an_ended_one()
    {
        TeamMemberStandingFacts[] idle = [UntilEnded("a", Now.AddDays(-3)),
            Member("b", null, TeamMemberStates.Paused), Member("c", null, TeamMemberStates.Paused)];
        Assert.Equal(TeamStopReasons.PermissionPaused, Evaluate(idle).Reason);
        var ended = Evaluate([.. idle, UntilEnded("d", Now.AddDays(-1)), Member("e", Now.AddDays(-4))]);
        Assert.Equal((TeamStopReasons.PermissionEnded, Now.AddDays(-4), TeamPermissionStates.Ended),
            (ended.Reason, ended.PermissionEndsAtUtc, ended.Permission));
    }

    [Fact]
    public void A_withdrawn_or_missing_permission_is_not_an_ended_one()
    {
        var team = Evaluate(Member("a", Now.AddDays(3), revoked: Now.AddDays(-2)), Member("b", null));
        Assert.Equal((TeamStandings.StandingStill, TeamStopReasons.PermissionMissing, null, Now.AddDays(-2)),
            (team.State, team.Reason, team.Permission, team.SinceUtc));
    }

    [Fact]
    public void Paused_hired_stopped_and_empty_teams_name_their_reason()
    {
        Assert.Equal((TeamStandings.StandingStill, TeamStopReasons.Paused, Now.AddDays(-1)),
            Facts(Evaluate(Member("a", Now.AddDays(5), TeamMemberStates.Paused, since: Now.AddDays(-1)))));
        Assert.Equal((TeamStandings.StandingStill, TeamStopReasons.NotOnboarded, null), Facts(Evaluate(Member("a", null, onboarded: false))));
        Assert.Equal((TeamStandings.StandingStill, TeamStopReasons.NoMembers, null), Facts(Evaluate()));
        Assert.Equal((TeamStandings.StandingStill, TeamStopReasons.OperatorStop, null),
            Facts(TeamStandingPolicy.Evaluate([Member("a", Now.AddDays(5))], true, Now)));
        // A member that is still being hired does not make the team look incomplete.
        Assert.Equal(TeamStandings.Working, Evaluate(Member("a", Now.AddDays(5)), Member("b", null, onboarded: false)).State);
    }

    private static (string, string?, DateTime?) Facts(TeamStanding team) => (team.State, team.Reason, team.SinceUtc);
}
