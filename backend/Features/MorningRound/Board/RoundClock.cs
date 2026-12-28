namespace AgentStudio.MorningRound;

/// <summary>One moment of the board and the time zone of its workspace, in which its days are counted.</summary>
internal sealed record RoundClock(DateTime NowUtc, TimeZoneInfo Zone)
{
    /// <summary>The hour a morning is counted at.</summary>
    internal const int MorningHour = 7;
    private const int NightStartHour = 22;
    private const int NightEndHour = 6;

    internal DateOnly Today => Day(NowUtc);

    internal DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    internal DateOnly Day(DateTime utc) => DateOnly.FromDateTime(Local(utc));

    /// <summary>The moment a local hour of a day falls on; an hour the clock change skips moves to the next one.</summary>
    internal DateTime Utc(DateOnly day, int hour = 0)
    {
        var local = day.ToDateTime(new TimeOnly(hour, 0));
        while (Zone.IsInvalidTime(local)) local = local.AddMinutes(30);
        return TimeZoneInfo.ConvertTimeToUtc(local, Zone);
    }

    /// <summary>From 22:00 of yesterday to 06:00 of today, or to now while the night lasts.</summary>
    internal (DateTime From, DateTime To) LastNight()
    {
        var end = Utc(Today, NightEndHour);
        return (Utc(Today.AddDays(-1), NightStartHour), end < NowUtc ? end : NowUtc);
    }

    /// <summary>The last days with today at the end, oldest first.</summary>
    internal IReadOnlyList<DateOnly> LastDays(int count)
        => [.. Enumerable.Range(0, count).Select(index => Today.AddDays(index - count + 1))];
}
