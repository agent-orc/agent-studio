using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the policy takes "now" as an argument, and every test passes a fixed one.
/// <summary>AGT-5391: the sentence for each case of a team that stands still.</summary>
public sealed class TeamStandstillPolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 27, 9, 0, 0, DateTimeKind.Utc);
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private const string TooLong = "team-member-ground-cap-exceeded";

    [Fact]
    public void Ended_permissions_name_the_member_or_the_count_and_the_day_or_the_days()
    {
        var fourteenth = new DateTime(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc);
        // 23:30 UTC is already the next day in the zone of the workspace.
        var lateEvening = new DateTime(2026, 12, 22, 23, 30, 0, DateTimeKind.Utc);

        Assert.Equal(["The permission of Quinn ended on 23 December."], Texts(Member("Quinn", lateEvening)));
        Assert.Equal(["The permission of 2 members ended on 23 December."], Texts(Member("Quinn", lateEvening), Member("Mara", lateEvening)));
        Assert.Equal(["The permission of 2 members ended between 14 December and 23 December."],
            Texts(Member("Quinn", fourteenth), Member("Mara", lateEvening)));
        Assert.Equal(["The permission of Quinn ended on 30 December 2025."], Texts(Member("Quinn", Now.AddDays(-362))));
    }

    [Fact]
    public void An_ending_permission_names_the_time_today_or_tomorrow_and_the_zone_only_without_a_workspace_zone()
    {
        var today = new DateTime(2026, 12, 27, 16, 40, 0, DateTimeKind.Utc);
        Assert.Equal(["The permission of 2 members ends today at 17:40."], Texts(Member("Quinn", today), Member("Mara", today)));
        Assert.Equal(["The permission of 2 members ends soon, the first one today at 17:40."],
            Texts(Member("Quinn", today), Member("Mara", today.AddHours(12))));
        Assert.Equal(["The permission of Quinn ends tomorrow at 09:30."], Texts(Member("Quinn", Now.AddHours(23.5))));
        Assert.Equal("The permission of Quinn ends today at 16:40 UTC.",
            Assert.Single(TeamStandstillPolicy.Evaluate([Member("Quinn", today)], Now, TimeZoneInfo.Utc).Cases).Text);
    }

    [Fact]
    public void A_permission_without_an_end_date_is_only_reported_once_it_paused()
    {
        Assert.Empty(Texts(Member("Quinn", Now.AddHours(3), untilEnded: true)));
        Assert.Equal(["The permission of Quinn ended on 27 December."], Texts(Member("Quinn", Now.AddHours(-1), untilEnded: true)));
    }

    [Fact]
    public void Three_failed_sessions_name_the_members_and_their_reason()
    {
        TeamSessionEnd[] failed = [Failed(3), Failed(2), Failed(1)];
        Assert.Equal(["The last three sessions of Quinn failed: The text for the session was too long."], Texts(Working("Quinn", failed)));
        Assert.Equal(["The last three sessions of Quinn, Mara and 2 more failed: The text for the session was too long."],
            Texts(Working("Quinn", failed), Working("Mara", failed), Working("Avery", failed), Working("Riley", failed)));
        Assert.Equal(["The last three sessions of Quinn failed, the newest one for this reason: The call to the model failed."],
            Texts(Working("Quinn", Failed(3), Failed(1, "model-call-failed"), Failed(2))));
        Assert.Equal(["The last three sessions of Quinn failed: No reason was recorded."],
            Texts(Working("Quinn", Failed(3, null), Failed(2, null), Failed(1, null))));
        Assert.Equal(["The last three sessions of Quinn failed: The reason has no description yet."],
            Texts(Working("Quinn", Failed(3, "new-code"), Failed(2, "new-code"), Failed(1, "new-code"))));
    }

    [Fact]
    public void Fewer_failures_or_a_completed_session_among_the_last_three_are_no_case()
    {
        Assert.Empty(Texts(Working("Quinn", Failed(2), Failed(1))));
        Assert.Empty(Texts(Working("Quinn", Failed(4), Failed(3), Failed(2), new(Now.AddHours(-1), true, null))));
        Assert.Empty(Texts(Working("Quinn", Failed(4), new(Now.AddHours(-3), true, null), Failed(2), Failed(1))));
        Assert.Single(Texts(Working("Quinn", new(Now.AddHours(-4), true, null), Failed(3), Failed(2), Failed(1))));
    }

    [Fact]
    public void Cases_keep_the_order_of_the_table_and_start_with_the_earliest_one()
    {
        var (cases, since) = TeamStandstillPolicy.Evaluate([Working("Avery", Failed(3), Failed(2), Failed(1)),
            Member("Mara", Now.AddHours(5)), Member("Quinn", Now.AddDays(-4))], Now, Berlin);
        Assert.Equal([(TeamStandstillKinds.PermissionEnded, "Quinn"), (TeamStandstillKinds.PermissionEnding, "Mara"),
            (TeamStandstillKinds.SessionsFailed, "Avery")], cases.Select(row => (row.Kind, Assert.Single(row.InstanceIds))));
        Assert.Equal(Now.AddDays(-4), since);
    }

    [Fact]
    public void The_last_completed_session_is_named_or_said_to_be_missing()
    {
        Assert.Equal("No session was completed so far.", TeamStandstillPolicy.LastCompleted(null, Now, Berlin));
        Assert.Equal("The last session was completed on 7 December at 06:12.",
            TeamStandstillPolicy.LastCompleted(new DateTime(2026, 12, 7, 5, 12, 0, DateTimeKind.Utc), Now, Berlin));
    }

    private static IEnumerable<string> Texts(params TeamStandstillMember[] members)
        => TeamStandstillPolicy.Evaluate(members, Now, Berlin).Cases.Select(row => row.Text);

    private static TeamSessionEnd Failed(int hoursAgo, string? reason = TooLong) => new(Now.AddHours(-hoursAgo), false, reason);

    private static TeamStandstillMember Working(string name, params TeamSessionEnd[] sessions) => Member(name, Now.AddDays(5), sessions: sessions);

    /// <summary>The standing comes from the real policy, so both agree on what an ended permission is.</summary>
    private static TeamStandstillMember Member(string name, DateTime ends, bool untilEnded = false, params TeamSessionEnd[] sessions)
    {
        var permission = new TeamMemberPermission(ends.AddDays(-7), ends, null, ends > Now)
        {
            UntilEnded = untilEnded, PausedAtUtc = untilEnded && ends <= Now ? ends : null,
        };
        var standing = Assert.Single(TeamStandingPolicy.Evaluate(
            [new(name, TeamMemberStates.Active, ends.AddDays(-7), true, true, permission)], false, Now).Members);
        return new(name, name, standing, permission, sessions);
    }
}
