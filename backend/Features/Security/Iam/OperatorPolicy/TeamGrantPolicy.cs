namespace AgentStudio.Security;

/// <summary>How long the standing grants of a workspace's team members last; the Owner chooses one per workspace.</summary>
public static class TeamGrantDurations
{
    public const string SevenDays = "7-days";
    public const string ThirtyDays = "30-days";
    public const string NinetyDays = "90-days";
    public const string UntilEnded = "until-ended";
    public const string Default = SevenDays;
    public static readonly IReadOnlyList<string> All = [SevenDays, ThirtyDays, NinetyDays, UntilEnded];

    /// <summary>The fixed length in days; null for a grant without an end date.</summary>
    internal static int? Days(string duration) => duration switch
    {
        SevenDays => AccessSecurityStore.DefaultStandingGrantDays,
        ThirtyDays => 30,
        NinetyDays => 90,
        UntilEnded => null,
        _ => throw new ArgumentOutOfRangeException(nameof(duration), duration, "Unknown team grant duration."),
    };
}

/// <summary>The Owner's choice for one workspace. A workspace without an entry has the default.</summary>
public sealed record TeamGrantDurationSetting(string WorkspaceId, string Duration, DateTime ChangedAt, string ChangedBy);

public sealed record TeamGrantDurationRequest(string? Duration);

/// <summary>A member whose grant without an end date paused because the member completed no run.</summary>
public sealed record PausedTeamGrant(string InstanceId, DateTime PausedAtUtc);

/// <summary>What the team page says about the rights of the serving members of one workspace.</summary>
public sealed record TeamGrantOverview(string Duration, DateTime? EndsAtUtc, bool UntilEnded, IReadOnlyList<PausedTeamGrant> Paused);

/// <summary>The live dated team grants of one workspace that end next.</summary>
public sealed record EndingTeamGrants(string WorkspaceId, DateTime EndsAtUtc, int Members);

/// <summary>
/// The time rules of team member grants. A grant without an end date still carries a deadline in
/// <see cref="StandingGrant.ExpiresAt"/>: 30 days after its last completed run, renewal or issue.
/// So it stops admitting at the deadline even while no review runs.
/// </summary>
internal static class TeamGrantPolicy
{
    internal static readonly TimeSpan IdleLimit = TimeSpan.FromDays(30);
    internal static readonly TimeSpan EndNotice = TimeSpan.FromDays(3);

    /// <summary>The same grant with the chosen duration from <paramref name="now"/> on.</summary>
    internal static StandingGrant WithDuration(StandingGrant grant, string duration, DateTime now, int minimumDays = 0)
        => TeamGrantDurations.Days(duration) is { } days
            ? grant with { ExpiresAt = now.AddDays(Math.Max(days, minimumDays)), UntilEnded = false, PausedAt = null }
            : grant with { ExpiresAt = now + IdleLimit, UntilEnded = true, PausedAt = null };

    /// <summary>
    /// Moves the deadline of a grant without an end date to 30 days after the member's last completed
    /// run, or pauses the grant when that deadline has passed. Any other grant stays as it is.
    /// </summary>
    internal static StandingGrant Review(StandingGrant grant, DateTime? lastRunAt, DateTime now)
    {
        if (!grant.UntilEnded || grant.RevokedAt is not null || grant.PausedAt is not null) return grant;
        var active = grant.RenewedAt ?? grant.IssuedAt;
        if (lastRunAt is { } run && run > active) active = run < now ? run : now;
        var deadline = active + IdleLimit;
        return grant with { ExpiresAt = deadline, PausedAt = deadline <= now ? now : null };
    }
}
