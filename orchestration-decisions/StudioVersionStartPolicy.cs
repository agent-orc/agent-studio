using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.OrchestrationDecisions;

[JsonConverter(typeof(JsonStringEnumConverter<StudioVersionStart>))]
public enum StudioVersionStart
{
    [JsonStringEnumMemberName("may-start")] MayStart,
    [JsonStringEnumMemberName("wait")] Wait,
    [JsonStringEnumMemberName("needs-owner")] NeedsOwner,
}

/// <summary>Why a version waits.</summary>
public static class StudioVersionWaitReasons
{
    public const string Hold = "hold";
    public const string TwoWaysBack = "two-ways-back";
    public const string Refused = "refused";
    public const string VersionsPerDay = "versions-per-day";
    public const string Distance = "distance";
    public const string QuietTime = "quiet-time";
}

/// <summary>One change that needs the Owner, as <c>prepared.json</c> names it. Null stands for a value that cannot be read.</summary>
public sealed record StudioVersionOwnerFact(string Rule, string Subject, JsonElement? Old = null, JsonElement? New = null);

/// <param name="QuietFrom">Local start of the quiet time. The same value as <paramref name="QuietUntil"/> means no quiet time.</param>
public sealed record StudioVersionLimits(int VersionsPerDay, TimeSpan Distance, TimeOnly QuietFrom, TimeOnly QuietUntil);

/// <param name="Zone">Time zone of the installation. It sets the day and the quiet time.</param>
/// <param name="HoldFile">The file <c>hold</c> exists in the journal directory of the deploy service.</param>
/// <param name="HoldOffAt">When the hold was last turned off.</param>
/// <param name="WaysBack">When the server went back to an old version.</param>
/// <param name="OwnerFacts">What needs the Owner: changes of this version, and cards on it that wait for the Owner.</param>
/// <param name="StartedByOwner">The Owner started exactly this commit.</param>
/// <param name="Versions">When earlier versions were switched. A way back is not a version.</param>
public sealed record StudioVersionStartFacts(DateTimeOffset Now, TimeZoneInfo Zone, StudioVersionLimits Limits,
    bool HoldOn, bool HoldFile, DateTimeOffset? HoldOffAt, IReadOnlyList<DateTimeOffset> WaysBack, bool Refused,
    IReadOnlyList<StudioVersionOwnerFact> OwnerFacts, bool StartedByOwner, IReadOnlyList<DateTimeOffset> Versions);

/// <param name="EarliestUtc">Null when only a person can end the wait.</param>
public sealed record StudioVersionStartDecision(StudioVersionStart Result, string? Reason, DateTimeOffset? EarliestUtc,
    IReadOnlyList<StudioVersionOwnerFact> Facts);

/// <summary>
/// AGT-5537: decides whether a prepared version of Studio may be switched. The first rule
/// that matches gives the result. A way back never asks this policy.
/// </summary>
public static class StudioVersionStartPolicy
{
    /// <summary>The longest way to the watch: 45 min for a quiet moment, 10 min for the switch, 10 min for the first checks.</summary>
    public static readonly TimeSpan SwitchTime = TimeSpan.FromMinutes(65);
    public static readonly TimeSpan WatchTime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan WaysBackWindow = TimeSpan.FromHours(24);

    public static StudioVersionStartDecision Decide(StudioVersionStartFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.HoldOn || facts.HoldFile) return Wait(StudioVersionWaitReasons.Hold);
        if (facts.WaysBack.Count(at => at > facts.Now - WaysBackWindow && !(at <= facts.HoldOffAt)) >= 2)
            return Wait(StudioVersionWaitReasons.TwoWaysBack);
        if (facts.Refused) return Wait(StudioVersionWaitReasons.Refused);
        if (facts.OwnerFacts.Count > 0 && !facts.StartedByOwner)
            return new(StudioVersionStart.NeedsOwner, null, null, facts.OwnerFacts);

        var today = LocalDay(facts.Now, facts.Zone);
        if (facts.Versions.Count(at => LocalDay(at, facts.Zone) == today) >= facts.Limits.VersionsPerDay)
            return Wait(StudioVersionWaitReasons.VersionsPerDay, At(today.AddDays(1), TimeOnly.MinValue, facts.Zone));
        if (facts.Versions.Count > 0 && facts.Versions.Max() + facts.Limits.Distance is var next && next > facts.Now)
            return Wait(StudioVersionWaitReasons.Distance, next);
        if (QuietEnd(facts, today) is { } end) return Wait(StudioVersionWaitReasons.QuietTime, end);
        return new(StudioVersionStart.MayStart, null, null, []);
    }

    /// <summary>End of the quiet time that a start now would touch before its watch has ended, or null.</summary>
    private static DateTimeOffset? QuietEnd(StudioVersionStartFacts facts, DateOnly today)
    {
        var (from, until) = (facts.Limits.QuietFrom, facts.Limits.QuietUntil);
        if (from == until) return null;
        var watched = facts.Now + SwitchTime + WatchTime;
        // The quiet time that began yesterday may still run.
        for (var day = today.AddDays(-1); day <= today.AddDays(1); day = day.AddDays(1))
        {
            var end = At(until > from ? day : day.AddDays(1), until, facts.Zone);
            if (facts.Now < end && watched > At(day, from, facts.Zone)) return end;
        }
        return null;
    }

    private static DateOnly LocalDay(DateTimeOffset at, TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    private static DateTimeOffset At(DateOnly day, TimeOnly time, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(time);
        // A local time that the clock change skips means the first minute after it.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    private static StudioVersionStartDecision Wait(string reason, DateTimeOffset? earliest = null)
        => new(StudioVersionStart.Wait, reason, earliest?.ToUniversalTime(), []);
}
