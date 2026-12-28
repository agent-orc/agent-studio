using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>The permission a member runs on: its standing grant.</summary>
internal sealed record TeamMemberPermission(DateTime IssuedAtUtc, DateTime ExpiresAtUtc, DateTime? RevokedAtUtc, bool Live)
{
    /// <summary>The permission has no end date; <see cref="ExpiresAtUtc"/> is then only its idle deadline.</summary>
    internal bool UntilEnded { get; init; }
    /// <summary>When a permission without an end date paused because the member completed no run for 30 days.</summary>
    internal DateTime? PausedAtUtc { get; init; }

    /// <summary>Prefer the latest live grant. If none is live, explain the most recent grant already issued.</summary>
    internal static TeamMemberPermission? FromGrants(IEnumerable<StandingGrant> grants, DateTime now)
    {
        var current = grants.Where(grant => grant.IssuedAt <= now)
            .Select(grant => new TeamMemberPermission(grant.IssuedAt, grant.ExpiresAt, grant.RevokedAt, OperatorPolicy.IsLive(grant, now))
            {
                UntilEnded = grant.UntilEnded,
                // The deadline stops the member even before the review records the pause.
                PausedAtUtc = OperatorPolicy.State(grant, now) == StandingGrantStates.Paused ? grant.PausedAt ?? grant.ExpiresAt : null,
            });
        return current.OrderByDescending(permission => permission.Live).ThenByDescending(permission => permission.IssuedAtUtc)
            .FirstOrDefault();
    }
}

internal static class TeamStandings
{
    internal const string Working = "working";
    internal const string PartlyWorking = "partly-working";
    internal const string StandingStill = "standing-still";
}

/// <summary>Why a member, or the whole team, does not work.</summary>
internal static class TeamStopReasons
{
    /// <summary>The permission ran out. Renewing it starts the member again.</summary>
    internal const string PermissionEnded = "permission-ended";
    /// <summary>The permission has no end date and paused after 30 days without a completed run. Renewing it continues the member.</summary>
    internal const string PermissionPaused = "permission-paused";
    /// <summary>The permission was withdrawn or never given. Renewing does not bring it back.</summary>
    internal const string PermissionMissing = "permission-missing";
    internal const string Paused = "paused";
    internal const string NotOnboarded = "not-onboarded";
    /// <summary>The operator stop holds every session of the installation.</summary>
    internal const string OperatorStop = "operator-stop";
    internal const string NoMembers = "no-members";
}

internal static class TeamPermissionStates
{
    internal const string Valid = "valid";
    internal const string Ending = "ending";
    internal const string Ended = "ended";
}

/// <summary>What decides whether one member works. <see cref="SinceUtc"/> is the start of its current state.</summary>
internal sealed record TeamMemberStandingFacts(string InstanceId, string State, DateTime SinceUtc, bool Onboarded,
    bool NeedsPermission, TeamMemberPermission? Permission);

/// <summary>One member: it works, or it stopped for <see cref="StopReason"/>. Both have a start when it is known.</summary>
internal sealed record TeamMemberStanding(string InstanceId, string? StopReason, DateTime? SinceUtc)
{
    internal bool Works => StopReason is null;
}

/// <summary>
/// The team's state. <see cref="PermissionEndsAtUtc"/> gives the latest expiry that stopped a member,
/// or the next expiry among working members when nobody has an expired permission. A permission without
/// an end date has no expiry here.
/// </summary>
internal sealed record TeamStanding(string State, DateTime? SinceUtc, string? Reason, DateTime? PermissionEndsAtUtc,
    string? Permission, IReadOnlyList<TeamMemberStanding> Members);

/// <summary>
/// AGT-5397: does the team work, since when, and if not, why. Pure, so that a page and a message
/// can state the same facts.
/// </summary>
internal static class TeamStandingPolicy
{
    /// <summary>A permission that ends within this time is announced before the team stops.</summary>
    internal static readonly TimeSpan EndingWithin = TimeSpan.FromHours(24);

    internal static TeamStanding Evaluate(IReadOnlyList<TeamMemberStandingFacts> members, bool operatorStop, DateTime now)
    {
        var standings = members.Select(member => Member(member, operatorStop)).ToArray();
        // A member that is still being hired does not make a running team look incomplete.
        var counted = standings.Where(member => member.StopReason != TeamStopReasons.NotOnboarded).ToArray();
        var working = counted.Where(member => member.Works).ToArray();
        var stopped = counted.Where(member => !member.Works).ToArray();

        var facts = members.ToDictionary(member => member.InstanceId, StringComparer.Ordinal);
        DateTime? End(TeamMemberStanding member) => facts[member.InstanceId] is { NeedsPermission: true, Permission: { UntilEnded: false } permission }
            ? permission.ExpiresAtUtc : null;
        var ended = stopped.Where(member => member.StopReason == TeamStopReasons.PermissionEnded).ToArray();
        var endsAt = ended.Max(End) ?? working.Min(End);
        var permission = ended.Length > 0 ? TeamPermissionStates.Ended
            : endsAt <= now + EndingWithin ? TeamPermissionStates.Ending
            : working.Any(member => facts[member.InstanceId].NeedsPermission) ? TeamPermissionStates.Valid : null;

        if (counted.Length == 0)
            return new(TeamStandings.StandingStill, null,
                standings.Length == 0 ? TeamStopReasons.NoMembers : TeamStopReasons.NotOnboarded, null, null, standings);
        if (stopped.Length == 0)
            return new(TeamStandings.Working, working.Max(member => member.SinceUtc), null, endsAt, permission, standings);
        // The team stands still from the moment its last member stopped.
        return new(working.Length == 0 ? TeamStandings.StandingStill : TeamStandings.PartlyWorking,
            working.Length == 0 ? stopped.Max(member => member.SinceUtc) : stopped.Min(member => member.SinceUtc),
            MainReason(stopped), endsAt, permission, standings);
    }

    private static TeamMemberStanding Member(TeamMemberStandingFacts member, bool operatorStop)
    {
        if (!member.Onboarded) return new(member.InstanceId, TeamStopReasons.NotOnboarded, member.SinceUtc);
        if (member.State is not (TeamMemberStates.Active or TeamMemberStates.Shadow))
            return new(member.InstanceId, TeamStopReasons.Paused, member.SinceUtc);
        // The time of the operator stop is not recorded.
        if (operatorStop) return new(member.InstanceId, TeamStopReasons.OperatorStop, null);
        if (!member.NeedsPermission) return new(member.InstanceId, null, member.SinceUtc);
        return member.Permission switch
        {
            null => new(member.InstanceId, TeamStopReasons.PermissionMissing, null),
            { Live: true } live => new(member.InstanceId, null, live.IssuedAtUtc > member.SinceUtc ? live.IssuedAtUtc : member.SinceUtc),
            { RevokedAtUtc: { } revoked } => new(member.InstanceId, TeamStopReasons.PermissionMissing, revoked),
            { PausedAtUtc: { } paused } => new(member.InstanceId, TeamStopReasons.PermissionPaused, paused),
            var over => new(member.InstanceId, TeamStopReasons.PermissionEnded, over.ExpiresAtUtc),
        };
    }

    /// <summary>The reason a person can act on first; among equals the one of the most members.</summary>
    private static string MainReason(IReadOnlyList<TeamMemberStanding> stopped)
        => stopped.GroupBy(member => member.StopReason!)
            .OrderBy(group => group.Key switch
            {
                TeamStopReasons.PermissionEnded => 0,
                TeamStopReasons.PermissionPaused => 1,
                TeamStopReasons.OperatorStop => 2,
                _ => 3,
            })
            .ThenByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal).First().Key;
}
