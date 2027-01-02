using System.Globalization;

namespace AgentStudio.TeamMembers;

/// <summary>One finished session of a member. <see cref="Reason"/> is its stored reason code.</summary>
internal sealed record TeamSessionEnd(DateTime AtUtc, bool Completed, string? Reason);

/// <summary>One active or shadow member: its permission and the sessions that started and ended, in any order.</summary>
internal sealed record TeamStandstillMember(string InstanceId, string Name, TeamMemberStanding Standing,
    TeamMemberPermission? Permission, IReadOnlyList<TeamSessionEnd> Sessions);

/// <summary>AGT-5391: which members stand still, and the sentence for each case. Pure.</summary>
internal static class TeamStandstillPolicy
{
    internal const int FailedSessions = 3;

    internal static (IReadOnlyList<TeamStandstillCase> Cases, DateTime SinceUtc) Evaluate(
        IReadOnlyList<TeamStandstillMember> members, DateTime now, TimeZoneInfo zone)
    {
        var cases = new List<TeamStandstillCase>();
        var since = new List<DateTime>();
        var clock = new Clock(now, zone);

        // A paused permission needs the same renewal as an ended one.
        var ended = members.Where(member => member.Standing.StopReason is TeamStopReasons.PermissionEnded or TeamStopReasons.PermissionPaused).ToArray();
        if (ended.Length > 0)
        {
            var ends = ended.Select(member => member.Standing.SinceUtc!.Value).Order().ToArray();
            var (first, last) = (clock.Day(ends[0]), clock.Day(ends[^1]));
            Add(TeamStandstillKinds.PermissionEnded, ended, ends[0],
                $"The permission of {Count(ended)} ended {(first == last ? "on " + last : $"between {first} and {last}")}.");
        }

        // A permission without an end date moves its deadline with every completed session, so its end is not announced.
        var ending = members.Where(member => member.Standing.Works && member.Permission is { UntilEnded: false } permission
            && permission.ExpiresAtUtc <= now + TeamStandingPolicy.EndingWithin).ToArray();
        if (ending.Length > 0)
        {
            var ends = ending.Select(member => member.Permission!.ExpiresAtUtc).Order().ToArray();
            var (first, last) = (clock.Moment(ends[0]), clock.Moment(ends[^1]));
            Add(TeamStandstillKinds.PermissionEnding, ending, ends[0] - TeamStandingPolicy.EndingWithin,
                $"The permission of {Count(ending)} {(first == last ? "ends " + first : $"ends soon, the first one {first}")}.", ends[0]);
        }

        var failing = members.Select(member => (Member: member, Run: FailedRun(member.Sessions)))
            .Where(row => row.Run.Count > 0).ToArray();
        if (failing.Length > 0)
        {
            var newest = failing.Select(row => row.Run[0]).MaxBy(session => session.AtUtc)!;
            var sameReason = failing.SelectMany(row => row.Run).Select(session => Reason(session.Reason)).Distinct().Count() == 1;
            Add(TeamStandstillKinds.SessionsFailed, failing.Select(row => row.Member).ToArray(),
                failing.Min(row => row.Run[^1].AtUtc),
                $"The last three sessions of {Names(failing.Select(row => row.Member.Name).ToArray())} failed"
                + (sameReason ? ": " : ", the newest one for this reason: ") + Reason(newest.Reason));
        }
        return (cases, since.Count == 0 ? now : since.Min());

        void Add(string kind, IReadOnlyList<TeamStandstillMember> affected, DateTime start, string text, DateTime? endsAtUtc = null)
        {
            cases.Add(new(kind, text, affected.Select(member => member.InstanceId).ToArray()) { EndsAtUtc = endsAtUtc });
            since.Add(start);
        }
    }

    internal static string LastCompleted(DateTime? at, DateTime now, TimeZoneInfo zone)
    {
        if (at is not { } completed) return "No session was completed so far.";
        var clock = new Clock(now, zone);
        return $"The last session was completed on {clock.Day(completed)} at {clock.Time(completed)}.";
    }

    /// <summary>The newest sessions, newest first, when the last three all failed; else empty.</summary>
    private static IReadOnlyList<TeamSessionEnd> FailedRun(IReadOnlyList<TeamSessionEnd> sessions)
    {
        var newest = sessions.OrderByDescending(session => session.AtUtc).Take(FailedSessions).ToArray();
        return newest.Length == FailedSessions && newest.All(session => !session.Completed) ? newest : [];
    }

    private static string Reason(string? code)
        => code is null ? "No reason was recorded."
            : TeamMemberRunReasons.Describes(code) ? TeamMemberRunReasons.Text(code) : "The reason has no description yet.";

    private static string Count(IReadOnlyList<TeamStandstillMember> members)
        => members.Count == 1 ? members[0].Name : $"{members.Count} members";

    private static string Names(IReadOnlyList<string> names) => names.Count switch
    {
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
    };

    /// <summary>Times in the zone of the workspace. A workspace without one reads UTC, so its times say so.</summary>
    private sealed record Clock(DateTime Now, TimeZoneInfo Zone)
    {
        private DateTime Local(DateTime at) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), Zone);

        internal string Day(DateTime at)
            => Local(at).ToString(Local(at).Year == Local(Now).Year ? "d MMMM" : "d MMMM yyyy", CultureInfo.InvariantCulture);

        internal string Time(DateTime at)
            => Local(at).ToString("HH:mm", CultureInfo.InvariantCulture) + (Zone.Equals(TimeZoneInfo.Utc) ? " UTC" : "");

        internal string Moment(DateTime at)
            => $"{(Local(at).Date == Local(Now).Date ? "today" : "tomorrow")} at {Time(at)}";
    }
}
