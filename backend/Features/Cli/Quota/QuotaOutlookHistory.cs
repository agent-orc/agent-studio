using AgentStudio.Runner;
using AgentStudio.Tasks;

namespace AgentStudio.Cli;

internal static class QuotaOutlookHistory
{
    internal static IReadOnlyDictionary<(string CliType, string WindowLabel), double> Read(
        QuotaHistoryStore history, TaskScannerService scanner, QuotaReport report)
    {
        var result = new Dictionary<(string, string), double>();
        if (!report.Snapshots.Any(snapshot => snapshot.Windows.Count > 0)) return result;
        var cutoff = report.At - QuotaHistoryStore.Retention;
        var runs = scanner.ScanAllAutomationJobsWithArchive()
            .Where(task => task.LastActivity >= cutoff)
            .SelectMany(task => TaskGitFactReads.Runs(task).Select(run => (Run: run, Coding: task.Mode == TaskModes.Coding)))
            .ToArray();
        foreach (var provider in report.Snapshots.Where(s => s.Windows.Count > 0).GroupBy(s => s.CliType))
        {
            var points = history.Read(provider.Key, cutoff).Where(p => p.At <= report.At).ToArray();
            // Run records do not identify the subscription. Only attribute readings
            // when the provider has a single observed account over the sample period.
            if (points.Select(p => p.SubscriptionKey).Concat(provider.Select(s => s.SubscriptionKey)).Distinct().Count() != 1)
                continue;
            var providerRuns = runs.Where(r => string.Equals(r.Run.Cli, provider.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var window in points.GroupBy(p => p.Window))
            {
                var median = Median(window.ToArray(), providerRuns, cutoff, report.At,
                    TimeSpan.FromSeconds(report.TtlSeconds));
                if (median is { } value) result[(provider.Key, window.Key)] = value;
            }
        }
        return result;
    }

    /// <summary>
    /// AGT-5249: the points each run of <paramref name="provider"/> drew in its longest window, measured
    /// like <see cref="Median"/>. <paramref name="runs"/> must hold every run of the sample period, so a
    /// bracket another run shares is not attributed. Empty when the provider used more than one account.
    /// </summary>
    internal static IReadOnlyDictionary<RunRecord, double> RunDraws(QuotaHistoryStore history, string provider,
        IReadOnlyList<(RunRecord Run, bool Coding)> runs, DateTime now, TimeSpan ttl)
    {
        var cutoff = now - QuotaHistoryStore.Retention;
        var points = history.Read(provider, cutoff).Where(p => p.At <= now).ToArray();
        var result = new Dictionary<RunRecord, double>(ReferenceEqualityComparer.Instance);
        if (points.Select(p => p.SubscriptionKey).Distinct().Count() != 1) return result;
        var window = points.GroupBy(p => p.Window)
            .MaxBy(group => QuotaWindowProjection.InferWindowLength(group.Key) ?? TimeSpan.Zero)!.ToArray();
        var providerRuns = runs.Where(r => string.Equals(r.Run.Cli, provider, StringComparison.OrdinalIgnoreCase)).ToArray();
        var draws = Draws(window, providerRuns, cutoff, now, ttl);
        for (var i = 0; i < providerRuns.Length; i++)
            if (draws[i] is { } draw) result[providerRuns[i].Run] = draw;
        return result;
    }

    internal static double? Median(IReadOnlyList<QuotaHistoryPoint> points,
        IReadOnlyList<(RunRecord Run, bool Coding)> runs, DateTime cutoff, DateTime now, TimeSpan ttl)
    {
        var draws = Draws(points, runs, cutoff, now, ttl).OfType<double>().ToList();
        if (draws.Count < 10) return null;
        draws.Sort();
        return (draws[(draws.Count - 1) / 2] + draws[draws.Count / 2]) / 2;
    }

    /// <summary>
    /// The points each run drew, by run index: the used-percent rise between the readings that bracket
    /// a coding run alone in one window period. Null where the readings cannot measure the run.
    /// </summary>
    internal static double?[] Draws(IReadOnlyList<QuotaHistoryPoint> points,
        IReadOnlyList<(RunRecord Run, bool Coding)> runs, DateTime cutoff, DateTime now, TimeSpan ttl)
    {
        var ordered = points.OrderBy(p => p.At).ToArray();
        var draws = new double?[runs.Count];
        for (var i = 0; i < runs.Count; i++)
        {
            var (run, coding) = runs[i];
            if (!coding || run.EndedAt is not { } end || end <= run.StartedAt
                || run.StartedAt < cutoff || end > now) continue;
            var before = ordered.LastOrDefault(p => p.At <= run.StartedAt);
            var after = ordered.FirstOrDefault(p => p.At >= end);
            if (before is null || after is null || before.ResetAt is not { } reset
                || after.ResetAt != reset || after.At >= reset
                || run.StartedAt - before.At > ttl || after.At - end > ttl
                || before.SubscriptionKey != after.SubscriptionKey || after.UsedPct < before.UsedPct)
                continue;
            // A bracket containing another run cannot measure this card's draw.
            if (runs.Where((_, index) => index != i).Any(other =>
                other.Run.StartedAt < after.At && (other.Run.EndedAt ?? now) > before.At))
                continue;
            draws[i] = after.UsedPct - before.UsedPct;
        }
        return draws;
    }
}
