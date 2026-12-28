namespace AgentStudio.MorningRound;

/// <summary>Deployment and hosting: the systems, the servers and what happens when one of them fails.</summary>
internal static class HostingBoard
{
    private const double Limit = 80;
    private const double Watch = 70;
    /// <summary>A server without a reading for this long has no value of now.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);
    private const string NoReading = "No server sent a reading in the last hour.";

    internal static RoundRoleBoard Build(RoundBoardInput input)
    {
        var (hosts, systems, clock) = (input.Facts.Hosts, input.Facts.Systems, input.Clock);
        var disks = hosts.Facts is { } known ? Disks(known, clock) : [];
        var load = hosts.Facts is { } sampled ? Busiest(sampled, clock.NowUtc) : null;
        return new(
        [
            RoundRoleBoard.Figure(systems, "systems running", SystemsRunning),
            RoundRoleBoard.Figure(hosts, "used on the fullest disk", _ => disks.Count == 0
                ? RoundRoleBoard.NoFigure("used on the fullest disk", NoReading) : DiskHeadline(disks[0])),
            RoundRoleBoard.Figure(hosts, "load of the busiest server", _ => load is null
                ? RoundRoleBoard.NoFigure("load of the busiest server", NoReading) : LoadHeadline(load)),
        ],
        RoundRoleBoard.ByDay(
            input.Stored("Systems running", RoundFigureKeys.SystemsRunning, Running(systems.Facts), RoundWords.Number, RoundRoleBoard.More),
            RoundRoleBoard.Row("Fullest disk", ByDay(hosts.Facts, clock, DiskOfDay), RoundWords.Percent, RoundRoleBoard.Less),
            RoundRoleBoard.Row("Load of the busiest server", ByDay(hosts.Facts, clock, LoadOfDay), RoundWords.Percent, RoundRoleBoard.Less)),
        [
            RoundRoleBoard.Widget(input, "server-disk", hosts, facts => ServerDisk(facts, disks)),
            RoundRoleBoard.Widget(input, "server-load", hosts, _ => ServerLoad(load, clock)),
            RoundRoleBoard.Widget(input, "spare-capacity", input.Facts.Checks, facts => SpareCapacity(facts, clock)),
        ]);
    }

    internal static void Collect(RoundBoardFacts facts, IDictionary<string, double> values)
    {
        if (Running(facts.Systems.Facts) is { } running) values[RoundFigureKeys.SystemsRunning] = running;
    }

    /// <summary>The figure of the round page, <c>environmentsFigure</c>.</summary>
    internal static RoundHeadline SystemsRunning(SystemFacts facts)
    {
        var systems = facts.Systems;
        var running = systems.Count(system => system.State == "running");
        var unknown = systems.Count(system => system.State == "unknown");
        var down = systems.FirstOrDefault(system => system.State is not ("running" or "starting" or "unknown"));
        var problem = down ?? systems.FirstOrDefault(system => system.State == "starting");
        // Without a single observation there is nothing to count: "0 of 3" would say that all are down.
        return new(systems.Count == 0 ? "0" : unknown == systems.Count ? "Not observed" : $"{running} of {systems.Count}",
            "systems running",
            systems.Count == 0 ? "no environment declared" : problem is not null ? $"{problem.Name}: {RoundWords.State(problem.State)}"
                : unknown == systems.Count ? RoundWords.Counted(systems.Count, "environment", "environments")
                : unknown > 0 ? $"{unknown} not observed" : "all running",
            down is not null ? RoundJudgements.Worse : systems.Count == 0 ? RoundJudgements.Same
                : problem is not null || unknown > 0 ? RoundJudgements.Watch : RoundJudgements.Good);
    }

    private static double? Running(SystemFacts? facts)
        => facts is { Systems.Count: > 0 } && facts.Systems.Any(system => system.State != "unknown")
            ? facts.Systems.Count(system => system.State == "running") : null;

    /// <summary><paramref name="Night"/> is null when the server sent no reading in the last night.</summary>
    private sealed record Disk(string Host, double Now, double? Night);

    /// <summary>The disks with a value of now, the fullest first.</summary>
    private static IReadOnlyList<Disk> Disks(HostFacts facts, RoundClock clock)
    {
        var (from, to) = clock.LastNight();
        return [.. facts.Hosts.Select(host => (host.Name, host.Samples, Last: host.Samples.LastOrDefault(sample => sample.DiskUsed is not null)))
            .Where(host => host.Last is not null && clock.NowUtc - host.Last.AtUtc <= Fresh)
            .Select(host => new Disk(host.Name, host.Last!.DiskUsed!.Value,
                host.Samples.Where(sample => sample.AtUtc >= from && sample.AtUtc <= to).Max(sample => sample.DiskUsed)))
            .OrderByDescending(disk => disk.Now)];
    }

    private static RoundHeadline DiskHeadline(Disk disk) => new(RoundWords.Percent(disk.Now), $"used on {disk.Host}",
        disk.Now > Limit ? $"over the limit of {RoundWords.Percent(Limit)}" : $"limit {RoundWords.Percent(Limit)}",
        disk.Now > Limit ? RoundJudgements.Worse : disk.Now > Watch ? RoundJudgements.Watch : RoundJudgements.Good);

    private static RoundFinding ServerDisk(HostFacts facts, IReadOnlyList<Disk> disks)
    {
        if (disks.Count == 0) return RoundFinding.NotMeasured(NoReading);
        var silent = facts.Hosts.Count - disks.Count;
        var unmarked = disks.Where(disk => disk.Night is null).Select(disk => disk.Host).ToArray();
        string?[] notes =
        [
            silent == 0 ? null : $"{RoundWords.Counted(silent, "server", "servers")} sent no reading in the last hour.",
            unmarked.Length == 0 ? null : $"No reading of last night for {string.Join(", ", unmarked)}; the mark is the value of now.",
        ];
        return new(DiskHeadline(disks[0]), new RoundMeterChart(Limit, "Highest value of last night",
                [.. disks.Select(disk => new RoundMeterRow(disk.Host, RoundWords.OneDecimal(disk.Now), RoundWords.OneDecimal(disk.Night ?? disk.Now)))]),
            notes.Any(note => note is not null) ? string.Join(" ", notes.Where(note => note is not null)) : null);
    }

    private sealed record HourLoad(DateTime FromUtc, double Percent);
    private sealed record HostLoad(string Host, IReadOnlyList<HourLoad> Hours);

    /// <summary>The server with the highest average of the 24 hours before a moment, in averages per hour.</summary>
    private static HostLoad? Busiest(HostFacts facts, DateTime until)
        => facts.Hosts.Select(host => (host.Name, Samples: host.Samples
                .Where(sample => sample.Cpu is not null && sample.AtUtc > until.AddHours(-24) && sample.AtUtc <= until).ToArray()))
            .Where(host => host.Samples.Length > 0 && until - host.Samples[^1].AtUtc <= Fresh)
            .OrderByDescending(host => host.Samples.Average(sample => sample.Cpu!.Value))
            .Select(host => new HostLoad(host.Name, [.. host.Samples
                .GroupBy(sample => (int)Math.Floor((sample.AtUtc - until).TotalHours - 1e-9)).OrderBy(hour => hour.Key)
                .Select(hour => new HourLoad(until.AddHours(hour.Key), hour.Average(sample => sample.Cpu!.Value)))]))
            .FirstOrDefault();

    private static RoundHeadline LoadHeadline(HostLoad load)
    {
        var (last, highest) = (load.Hours[^1].Percent, load.Hours.Max(hour => hour.Percent));
        return new(RoundWords.Percent(last), $"load on {load.Host} in the last hour", $"highest hour {RoundWords.Percent(highest)}",
            last > Limit ? RoundJudgements.Worse : highest > Limit ? RoundJudgements.Watch : RoundJudgements.Good);
    }

    private static RoundFinding ServerLoad(HostLoad? load, RoundClock clock) => load is null ? RoundFinding.NotMeasured(NoReading)
        : new(LoadHeadline(load), new RoundLineChart("%", 0, 100,
                [.. load.Hours.Select(hour => new RoundPoint(RoundWords.Clock(clock.Local(hour.FromUtc)), RoundWords.OneDecimal(hour.Percent)))])
            {
                Goal = new("Limit", Limit),
            }, $"{load.Host}, average per hour.");

    private static double?[] ByDay(HostFacts? facts, RoundClock clock, Func<HostSeries, DateTime, DateTime, double?> value)
        => [.. new[] { 0, -1, -7 }.Select(offset => clock.Today.AddDays(offset)).Select(day => facts?.Hosts
            .Select(host => value(host, clock.Utc(day), clock.Utc(day.AddDays(1)))).Max())];

    private static double? DiskOfDay(HostSeries host, DateTime from, DateTime to)
        => host.Samples.LastOrDefault(sample => sample.DiskUsed is not null && sample.AtUtc >= from && sample.AtUtc < to)?.DiskUsed;

    private static double? LoadOfDay(HostSeries host, DateTime from, DateTime to)
        => host.Samples.Where(sample => sample.AtUtc >= from && sample.AtUtc < to).Average(sample => sample.Cpu);

    private static RoundFinding SpareCapacity(CheckFacts facts, RoundClock clock)
    {
        var week = facts.Checks.Where(check => check.FinishedAtUtc > clock.NowUtc.AddDays(-7) && check.Host is not null).ToArray();
        var servers = week.Select(check => check.Host).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (servers == 0) return RoundFinding.NotMeasured("No check of the last seven days names its server.");
        if (servers == 1) return RoundFinding.NotMeasured("All checks of the last seven days ran on one server, so there is no spare one.");
        var minutes = week.Average(check => check.Checking.TotalMinutes);
        // The same work on one server less takes longer by the share of the missing server.
        var less = minutes * servers / (servers - 1);
        return new(new($"{RoundWords.Number(less)} min", "per check with one server less, calculated",
                $"{RoundWords.Number(minutes)} min with all {servers} servers", RoundJudgements.Same),
            new RoundBarsChart("min",
            [
                new($"All {servers} servers", RoundWords.OneDecimal(minutes)),
                new("One server less, calculated", RoundWords.OneDecimal(less)) { Highlighted = true },
            ]), "Average of the last seven days. The second value is calculated: the same checks spread over one server less.");
    }
}
