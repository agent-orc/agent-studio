using System.Globalization;
using System.Text.Json;

namespace AgentStudio.Operator;

/// <summary>What a pass of the collector last knew about the backup.</summary>
internal sealed record ServerBackupReading(bool Read, DateTime? LastGoodAt);

/// <summary>Everything the pure rules need to describe one machine.</summary>
/// <param name="FreePlaces">Null when nobody knows.</param>
/// <param name="Hold">Null while the machine takes new work.</param>
internal sealed record ServerFacts(string Id, string Name, IReadOnlyList<string> Roles, DateTime? LastSeenAt, ServerReading? Reading,
    IReadOnlyList<ServerCard>? Cards, int? Running, int? FreePlaces, ServerHold? Hold, ServerBackupReading? Backup, ServerHistoryDocument? History);

/// <summary>Pure rules of the servers on the phone: states, sentences, the one forecast, the days and the size limit.</summary>
internal static class ServersBriefRules
{
    internal const int HistoryDays = 14;
    internal const int ForecastValues = 7;
    internal const double FullPercent = 90;
    internal static readonly TimeSpan ReportAge = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan BackupAge = TimeSpan.FromHours(48);
    /// <summary>How far the clock of a machine may run ahead of this one.</summary>
    internal static readonly TimeSpan ClockLead = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan HoldAge = TimeSpan.FromHours(1);
    /// <summary>The answer stays below 30 KB; the margin is spare.</summary>
    internal const int MaxBytes = 29_500;

    private static readonly string[] Numbers =
        ["no", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];

    private static readonly (string Role, string Job)[] Jobs =
    [
        ("studio", "the studio"), ("coding", "coding work of the agents"), ("review", "checks of finished work"),
        ("gate", "tests of new versions"), ("post", "work after a delivery"),
    ];

    internal static string Job(IReadOnlyList<string> roles)
    {
        var jobs = Jobs.Where(row => roles.Contains(row.Role)).Select(row => row.Job).ToArray();
        return jobs.Length == 0 ? "No known job" : Capital(jobs.Length == 1 ? jobs[0]
            : string.Join(", ", jobs[..^1]) + " and " + jobs[^1]);
    }

    internal static ServerBrief Describe(ServerFacts facts, DateTime now, TimeZoneInfo zone)
    {
        var days = Days(facts.History, now);
        var forecast = Forecast(days);
        var silent = facts.LastSeenAt is not { } seen || now - seen > ReportAge;
        var heldSince = facts.Hold is { } held ? held.Since ?? facts.History?.HeldSinceUtc : null;
        var warning = silent ? facts.LastSeenAt is { } last ? $"It has not reported for {Duration(now - last)}." : "It has never reported."
            : facts.Reading?.Disk is > FullPercent and var disk ? $"The disk is {Math.Floor(disk):0} percent full."
            : forecast is { Days: <= HistoryDays } soon ? soon.Text
            : facts.Backup is { Read: true } backup && !(now - backup.LastGoodAt <= BackupAge) ? BackupText(backup.LastGoodAt, zone)
            : facts.Hold is { } hold && now - heldSince > HoldAge ? HoldText(hold) : null;
        var state = warning is not null ? BriefStates.Warning : facts.Reading is null ? BriefStates.None : BriefStates.Ok;
        return new(facts.Id, facts.Name, Job(facts.Roles), state,
            warning ?? (state == BriefStates.None ? "Nobody measures this server yet." : forecast?.Text
                ?? (facts.Hold is { } short_ ? HoldText(short_) : Work(facts.Running, facts.FreePlaces))),
            Round(facts.Reading?.Processor), Round(facts.Reading?.Memory), Round(facts.Reading?.Disk), facts.Reading?.At,
            facts.Running, silent ? null : facts.Hold is null ? facts.FreePlaces : 0,
            silent || facts.Hold is null ? null : HoldText(facts.Hold), forecast?.Text,
            facts.Backup is null ? null : new(facts.Backup.LastGoodAt) { Unread = facts.Backup.Read ? null : true },
            facts.Cards ?? [], days);
    }

    internal static IReadOnlyList<ServerBrief> Order(IEnumerable<ServerBrief> servers) => servers
        .OrderBy(server => server.State == BriefStates.Warning ? 0 : 1)
        .ThenBy(server => server.Name, StringComparer.OrdinalIgnoreCase).ThenBy(server => server.Id, StringComparer.Ordinal).ToArray();

    // ---- Days and forecast ------------------------------------------------

    /// <summary>The stored days of the last fourteen, oldest first.</summary>
    internal static IReadOnlyList<ServerDayValues> Days(ServerHistoryDocument? history, DateTime now)
        => history is null ? [] : Kept(history.Days, now).Select(day => new ServerDayValues(day.Key,
            Round(day.Value.Processor), Round(day.Value.Memory), Round(day.Value.Disk))).ToArray();

    private static IEnumerable<KeyValuePair<string, ServerDay>> Kept(IReadOnlyDictionary<string, ServerDay> days, DateTime now)
    {
        var (first, last) = (Day(now.AddDays(1 - HistoryDays)), Day(now));
        return days.Where(day => string.CompareOrdinal(day.Key, first) >= 0 && string.CompareOrdinal(day.Key, last) <= 0)
            .OrderBy(day => day.Key, StringComparer.Ordinal);
    }

    /// <summary>The history after one more reading. A reading that is not newer, or from another day than today, changes nothing.</summary>
    internal static ServerHistoryDocument Add(ServerHistoryDocument? history, ServerReading? reading, bool held, DateTime now)
    {
        var days = Kept(history?.Days ?? new Dictionary<string, ServerDay>(), now).ToDictionary(StringComparer.Ordinal);
        var at = history?.ReadingAtUtc;
        if (reading is not null && !(reading.At <= at) && Day(reading.At) == Day(now))
        {
            var day = days.GetValueOrDefault(Day(now)) ?? new(null, 0, null, 0, null);
            var (processor, processorReadings) = Mean(day.Processor, day.ProcessorReadings, reading.Processor);
            var (memory, memoryReadings) = Mean(day.Memory, day.MemoryReadings, reading.Memory);
            days[Day(now)] = new(processor, processorReadings, memory, memoryReadings, reading.Disk ?? day.Disk);
            at = reading.At;
        }
        return new(at, held ? history?.HeldSinceUtc ?? now : null, days);
    }

    private static (double? Value, int Readings) Mean(double? mean, int readings, double? value)
        => value is not { } next ? (mean, readings) : (((mean ?? 0) * readings + next) / (readings + 1), readings + 1);

    /// <summary>
    /// When the disk is 90 percent full if it goes on growing as it did. Null with fewer than seven values,
    /// when it did not grow from most values to the next, and when it is already that full.
    /// </summary>
    internal static (string Text, double Days)? Forecast(IReadOnlyList<ServerDayValues> days)
    {
        var values = days.Where(day => day.Disk is not null)
            .Select(day => (Day: DateOnly.ParseExact(day.Day, DayFormat, CultureInfo.InvariantCulture).DayNumber, Disk: day.Disk!.Value)).ToArray();
        if (values.Length < ForecastValues) return null;
        var grew = values.Zip(values.Skip(1)).Count(pair => pair.Second.Disk > pair.First.Disk);
        var pace = (values[^1].Disk - values[0].Disk) / (values[^1].Day - values[0].Day);
        if (grew * 2 <= values.Length - 1 || pace <= 0 || values[^1].Disk >= FullPercent) return null;
        var left = (FullPercent - values[^1].Disk) / pace;
        return ($"At this pace the disk is 90 percent full in {Span(left)}.", left);
    }

    // ---- Words ------------------------------------------------------------

    private static string Span(double days) => days switch
    {
        < 14 => Count(Math.Max(1, (int)days), "day"),
        < 63 => Count((int)(days / 7), "week"),
        < 365 => Count((int)(days / 30.4), "month"),
        _ => "more than a year",
    };

    private static string Duration(TimeSpan time) => time switch
    {
        { TotalHours: < 1 } => Count((int)time.TotalMinutes, "minute"),
        { TotalDays: < 2 } => Count((int)time.TotalHours, "hour"),
        _ => Count((int)time.TotalDays, "day"),
    };

    private static string Count(int count, string unit) => $"{Word(count)} {unit}{(count == 1 ? "" : "s")}";

    private static string Word(int count) => count < Numbers.Length ? Numbers[count] : count.ToString(CultureInfo.InvariantCulture);

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string BackupText(DateTime? lastGood, TimeZoneInfo zone) => lastGood is not { } at ? "There is no good backup yet."
        : $"No backup since {TimeZoneInfo.ConvertTimeFromUtc(at, zone).ToString("d MMMM", CultureInfo.InvariantCulture)}.";

    private static string HoldText(ServerHold hold) => $"It takes no new work: {hold.Reason}.";

    private static string Work(int? running, int? free)
    {
        if (running is null || running == 0 && free is null) return "Nothing needs a look here.";
        var cards = $"{Capital(running == 1 ? "one card runs" : Word(running.Value) + (running == 0 ? " card runs" : " cards run"))} here.";
        return free switch
        {
            null => cards,
            0 => cards + " There is no room for more.",
            _ => $"{cards} There is room for {Word(free.Value)}{(running == 0 ? "" : " more")}.",
        };
    }

    private const string DayFormat = "yyyy-MM-dd";

    internal static string Day(DateTime utc) => utc.ToString(DayFormat, CultureInfo.InvariantCulture);

    internal static bool IsDay(string text)
        => DateOnly.TryParseExact(text, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static double? Round(double? value) => value is { } number ? Math.Round(number, 1) : null;

    // ---- Size -------------------------------------------------------------

    /// <summary>Shortens titles, then the lists of cards, then the days until the answer fits. No machine and no state is left out.</summary>
    internal static ServersBriefResponse Fit(ServersBriefResponse response, JsonSerializerOptions json)
    {
        ServersBriefResponse fitted = response;
        foreach (var (cards, title, history, shortened) in new[]
                 { (8, 100, true, null), (8, 60, true, null), (3, 60, true, "cards"), (0, 0, true, "cards"), (0, 0, false, "history") })
        {
            fitted = response with
            {
                Shortened = shortened,
                Servers = response.Servers.Select(server => server with
                {
                    Cards = server.Cards.Take(cards).Select(card => card with
                    {
                        Title = OperatorNowProjection.Cut(card.Title, title), Project = OperatorNowProjection.Cut(card.Project, 40),
                    }).ToArray(),
                    History = history ? server.History : [],
                }).ToArray(),
            };
            if (JsonSerializer.SerializeToUtf8Bytes(fitted, json).Length <= MaxBytes) break;
        }
        return fitted;
    }
}
