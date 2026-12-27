using System.Globalization;
using AgentStudio.Diagnostics;

namespace AgentStudio.Watcher;

/// <summary>
/// Hygiene detector for the memory monitor's caches without effect (AGT-5414).
/// Reports one workspace-wide observation per open finding, so each cache gets
/// one case and one draft card with the numbers a repair needs. The class is
/// the one the operational host and deploy findings use: the product already
/// computed the condition, and no model call is needed.
/// <para>
/// The monitor starts empty after a restart. Until it watched a full hour, the
/// probe repeats the cases that already have a draft. Otherwise every deploy
/// would close such a case, withdraw its draft and write it again minutes later.
/// </para>
/// </summary>
public sealed class CacheWithoutEffectProbe(ApiMemoryMonitor monitor, WatcherCaseStore cases) : IWatcherSignalProbe
{
    internal const string FindingKey = "finding";
    internal const string FindingName = "cache-without-effect";

    public string Name => FindingName;

    public IReadOnlyList<WatcherSignalObservation> Collect(string workspaceRoot, DateTime nowUtc)
    {
        // Read before the findings: a window that fills in between only makes
        // the probe repeat a case for one more sweep.
        var watchedFullWindow = monitor.CacheWindowIsFull;
        var results = monitor.CacheFindings().Select(finding => Observe(finding, nowUtc)).ToList();
        if (watchedFullWindow) return results;

        var reported = results.Select(WatcherFingerprint.Compute).ToHashSet(StringComparer.Ordinal);
        results.AddRange(cases.All(workspaceRoot)
            .Where(item => item.ProposalId is not null && item.ClearedReason is null
                && item.LastDetails.GetValueOrDefault(FindingKey) == FindingName
                && !reported.Contains(item.Fingerprint))
            .Select(item => new WatcherSignalObservation
            {
                DetectorClass = item.DetectorClass,
                Project = item.Project,
                FingerprintKey = Key(item.LastDetails.GetValueOrDefault("owner"), item.LastDetails.GetValueOrDefault("cache")),
                Summary = item.LastSummary,
                ObservedAtUtc = nowUtc,
                SinceUtc = item.SinceUtc,
                Details = item.LastDetails,
            }));
        return results;
    }

    private static string Key(string? owner, string? cache) => $"{FindingName}:{owner}.{cache}";

    private static WatcherSignalObservation Observe(ApiCacheFinding finding, DateTime nowUtc) => new()
    {
        DetectorClass = WatcherDetectorClasses.Hygiene,
        Project = QuotaProbeSignalProbe.WorkspaceProject,
        FingerprintKey = Key(finding.Owner, finding.Cache),
        Summary = finding.Describe(),
        ObservedAtUtc = nowUtc,
        SinceUtc = finding.DetectedAtUtc.UtcDateTime,
        Details = new Dictionary<string, string>
        {
            [FindingKey] = FindingName,
            ["owner"] = finding.Owner,
            ["cache"] = finding.Cache,
            ["budget"] = finding.Budget(),
            ["entries"] = finding.Entries.ToString(CultureInfo.InvariantCulture),
            ["requests"] = finding.Requests.ToString(CultureInfo.InvariantCulture),
            ["hitRatePercent"] = finding.HitRatePercent.ToString("0.#", CultureInfo.InvariantCulture),
            ["evictionsPerHour"] = finding.EvictionsPerHour.ToString(CultureInfo.InvariantCulture),
            ["windowMinutes"] = finding.WindowMinutes.ToString(CultureInfo.InvariantCulture),
            ["onMiss"] = finding.OnMiss,
            ["usualRepairs"] = "Store a smaller value per entry, or raise the budget above one pass over the data. "
                + "See docs/operations/api-memory.md, section Cache without effect.",
        },
    };
}
