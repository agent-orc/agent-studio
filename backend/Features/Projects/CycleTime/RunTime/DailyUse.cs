using AgentStudio.Operator;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

internal sealed record DailyUseMachine(string Id, string Name);
internal sealed record DailyHostUse(double Hours, double? CpuMean, double? CpuP95, double? CpuMax,
    double? Load1, double? MemoryMeanBytes, long? MemoryMaxBytes, double SlotsMean, int SlotsMax);
internal sealed record DailyRunValues(int Count, double Median, double P90, double Max);
internal sealed record DailyRunUse(string Kind, int Total, int Measured, int Cgroup, int ProcessTree,
    DailyRunValues? Cores, DailyRunValues? PeakBytes);
internal sealed record DailyUseRow(DateOnly Day, DailyUseMachine Machine, DailyHostUse? Host, DailyRunUse[] Runs);

internal static class DailyUse
{
    internal static DailyRunUse Attempts(string kind, IEnumerable<RunTimeBreakdown> attempts)
    {
        var rows = attempts.ToArray();
        var measured = rows.Where(r => r.CpuSeconds > 0 && r.WallSeconds > 0 || r.MemoryPeakBytes > 0).ToArray();
        var cores = measured.Where(r => r.CpuSeconds > 0 && r.WallSeconds > 0)
            .Select(r => r.CpuSeconds!.Value / r.WallSeconds).Where(double.IsFinite);
        var peaks = measured.Where(r => r.MemoryPeakBytes > 0).Select(r => (double)r.MemoryPeakBytes!.Value);
        return new(kind, rows.Length, measured.Length,
            measured.Count(r => r.MeasurementMethod == "cgroup"), measured.Count(r => r.MeasurementMethod == "process-tree"),
            Describe(cores), Describe(peaks));
    }

    private static DailyRunValues? Describe(IEnumerable<double> observations)
    {
        var sorted = observations.Order().ToArray();
        return sorted.Length == 0 ? null : new(sorted.Length, CycleTimeStatistics.Median(sorted),
            CycleTimeStatistics.Percentile(sorted, .9), sorted[^1]);
    }

    internal sealed record Reading(string Series, bool Coding, HostTelemetrySample Sample);

    internal static DailyHostUse JoinHosts(string machineId, IEnumerable<DailyUseRow> rows)
    {
        var saved = rows.OrderByDescending(row => row.Host!.Hours)
            .ThenByDescending(row => row.Machine.Id == machineId)
            .ThenBy(row => row.Machine.Id, StringComparer.Ordinal)
            .Select(row => row.Host!).ToArray();
        return saved[0] with
        {
            CpuMax = saved.Max(host => host.CpuMax),
            MemoryMaxBytes = saved.Max(host => host.MemoryMaxBytes),
            SlotsMax = saved.Max(host => host.SlotsMax),
        };
    }

    // Compaction can smooth out peaks even when every five-minute interval survives.
    internal static bool PreservesHistory(DailyHostUse saved, DailyHostUse replay)
        => replay.Hours >= saved.Hours
            && (saved.CpuMax is null || replay.CpuMax >= saved.CpuMax)
            && (saved.MemoryMaxBytes is null || replay.MemoryMaxBytes >= saved.MemoryMaxBytes)
            && replay.SlotsMax >= saved.SlotsMax;

    private static readonly TimeSpan ReportingGap = TimeSpan.FromSeconds(30);

    private static IEnumerable<int> SlotTotals(IEnumerable<Reading> readings, Dictionary<string, HostTelemetrySample> latest)
    {
        foreach (var at in readings.Where(r => r.Coding).GroupBy(r => r.Sample.Timestamp).OrderBy(group => group.Key))
        {
            // Apply all handoffs at this instant before counting. Staggered reporters keep their last reading.
            foreach (var reading in at) latest[reading.Series] = reading.Sample;
            yield return latest.Values.Where(sample => at.Key - sample.Timestamp <= ReportingGap)
                .Sum(sample => sample.ActiveSlots);
        }
    }

    // One vote per occupied five-minute interval regardless of reporting frequency.
    // Prefer the best covered runner for host metrics. Slots belong to individual coding runners.
    internal static DailyHostUse Host(IEnumerable<Reading> readings)
    {
        var latest = new Dictionary<string, HostTelemetrySample>(StringComparer.Ordinal);
        var intervals = readings.GroupBy(r => r.Sample.Timestamp.TimeOfDay.Ticks / TimeSpan.FromMinutes(5).Ticks)
            .OrderBy(interval => interval.Key)
            .Select(interval =>
            {
                var sources = interval.GroupBy(r => r.Series).OrderByDescending(group => group.Count())
                    .ThenBy(group => group.Key, StringComparer.Ordinal).ToArray();
                var cpu = sources.Select(group => group.Average(r => ServerReading.Percent(r.Sample.CpuPercent)))
                    .FirstOrDefault(v => v.HasValue);
                var load = sources.Select(group => group.Average(r => r.Sample.Load1)).FirstOrDefault(v => v.HasValue);
                var memory = sources.Select(group => group.Where(r => r.Sample.MemoryUsedBytes >= 0)
                    .Select(r => r.Sample.MemoryUsedBytes).ToArray()).FirstOrDefault(values => values.Length > 0) ?? [];
                var totals = SlotTotals(interval, latest).DefaultIfEmpty().ToArray();
                return new
                {
                    Cpu = cpu, Load = load, Memory = memory.Average(v => (double?)v), Peak = memory.Max(),
                    Slots = totals.Average(), Most = totals.Max(),
                };
            }).ToArray();
        var processors = intervals.Select(point => point.Cpu).OfType<double>().Order().ToArray();
        return new(Math.Round(intervals.Length / 12d, 2), intervals.Average(point => point.Cpu),
            processors.Length > 0 ? CycleTimeStatistics.Percentile(processors, .95) : null,
            intervals.Max(point => point.Cpu), intervals.Average(point => point.Load),
            intervals.Average(point => point.Memory), intervals.Max(point => point.Peak),
            intervals.Average(point => point.Slots), intervals.Max(point => point.Most));
    }
}
