using System.Globalization;
using AgentStudio.Tokens;

namespace AgentStudio.DailyUpdate;

/// <summary>When an episode is written, and how it is addressed. Pure.</summary>
internal static class EpisodeSchedule
{
    private const string DateFormat = "yyyy-MM-dd";
    /// <summary>The first update looks back this far; later ones look back to the update before.</summary>
    private static readonly TimeSpan FirstWindow = TimeSpan.FromHours(24);

    internal static DateOnly Today(DateTime nowUtc, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));

    /// <summary>Whether the time of today has come. A server that was off at that time writes as soon as it runs.</summary>
    internal static bool Due(DateTime nowUtc, TimeZoneInfo zone, TimeOnly time) => nowUtc >= At(Today(nowUtc, zone), zone, time);

    /// <summary>The next time an episode is written.</summary>
    internal static DateTime Next(DateTime nowUtc, TimeZoneInfo zone, TimeOnly time)
        => At(Due(nowUtc, zone, time) ? Today(nowUtc, zone).AddDays(1) : Today(nowUtc, zone), zone, time);

    internal static DateTime Since(DateTime nowUtc, DateTime? previousUtc)
        => previousUtc is { } previous && previous < nowUtc ? previous : nowUtc - FirstWindow;

    internal static string Id(DateOnly date, string kind) => date.ToString(DateFormat, CultureInfo.InvariantCulture) + "-" + kind;

    private static DateTime At(DateOnly date, TimeZoneInfo zone, TimeOnly time) => UsageCockpitProjection.ToUtc(date.ToDateTime(time), zone);
}
