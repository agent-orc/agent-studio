using System.Globalization;

namespace AgentStudio.MorningRound;

/// <summary>
/// Writes numbers and times the way the morning round page does. <c>round-text.ts</c> has the same rules;
/// <c>testdata/morning-round/figures.json</c> holds both sides to the same words.
/// </summary>
internal static class RoundWords
{
    /// <summary>Stands for a value that is not stored.</summary>
    internal const string Missing = "–";
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    /// <summary>At most one decimal place, a half rounds up.</summary>
    internal static string Number(double value) => OneDecimal(value).ToString("0.#", Culture);

    internal static double OneDecimal(double value) => Math.Floor(value * 10 + 0.5) / 10;

    internal static double Whole(double value) => Math.Floor(value + 0.5);

    internal static string Percent(double value) => $"{Whole(value).ToString("0", Culture)} %";

    internal static string ExactPercent(double value) => $"{Number(value)} %";

    internal static string Counted(int count, string one, string many) => $"{count.ToString(Culture)} {(count == 1 ? one : many)}";

    /// <summary>An amount of time in its largest useful unit, for example 7.1 h.</summary>
    internal static string AmountOfTime(TimeSpan time)
    {
        var minutes = Math.Max(0, time.TotalMinutes);
        return minutes < 59.5 ? $"{Whole(minutes).ToString("0", Culture)} min"
            : minutes < 48 * 60 ? $"{Number(minutes / 60)} h" : $"{Number(minutes / 1440)} days";
    }

    /// <summary>How long something waits, in whole hours or days: "5 hours", "3 days".</summary>
    internal static string Wait(TimeSpan time)
    {
        var hours = (int)Math.Floor(Math.Max(0, time.TotalHours));
        return hours < 1 ? "less than an hour" : hours < 24 ? Counted(hours, "hour", "hours") : Counted(hours / 24, "day", "days");
    }

    internal static string Clock(DateTime local) => local.ToString("HH:mm", Culture);

    /// <summary>"Thursday 09:00".</summary>
    internal static string WeekdayTime(DateTime local) => local.ToString("dddd HH:mm", Culture);

    /// <summary>"Mon".</summary>
    internal static string Weekday(DateOnly day) => day.ToString("ddd", Culture);

    /// <summary>"27 Dec".</summary>
    internal static string DayMonth(DateOnly day) => day.ToString("d MMM", Culture);

    /// <summary>"27 Dec 14:05".</summary>
    internal static string DayTime(DateTime local) => local.ToString("d MMM HH:mm", Culture);

    /// <summary>A moment inside a sentence: "today, 07:12", "yesterday, 18:30" or "Monday 22 December".</summary>
    internal static string Moment(DateTime utc, RoundClock clock)
    {
        var local = clock.Local(utc);
        return (clock.Today.DayNumber - DateOnly.FromDateTime(local).DayNumber) switch
        {
            0 => $"today, {Clock(local)}",
            1 => $"yesterday, {Clock(local)}",
            _ => local.ToString(local.Year == clock.Today.Year ? "dddd d MMMM" : "dddd, d MMMM yyyy", Culture),
        };
    }

    /// <summary>"runtime-crash" as words inside a sentence.</summary>
    internal static string State(string state) => state.Replace('-', ' ').ToLowerInvariant();
}
