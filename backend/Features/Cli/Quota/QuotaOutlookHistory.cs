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

    internal static double? Median(IReadOnlyList<QuotaHistoryPoint> points,
        IReadOnlyList<(RunRecord Run, bool Coding)> runs, DateTime cutoff, DateTime now, TimeSpan ttl)
    {
        var ordered = points.OrderBy(p => p.At).ToArray();
        var draws = new List<double>();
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
            draws.Add(after.UsedPct - before.UsedPct);
        }
        if (draws.Count < 10) return null;
        draws.Sort();
        return (draws[(draws.Count - 1) / 2] + draws[draws.Count / 2]) / 2;
    }
}
