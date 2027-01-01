using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

/// <summary>One fingerprint's waste, summed over the window, with enough evidence to find the cards.</summary>
public sealed record ToolUseWeeklyWasteGroup(
    string Fingerprint, string Class, int WastedCalls, double WastedSeconds,
    IReadOnlyList<string> RunIds, IReadOnlyList<string> CardKeys);

/// <summary>AGT-5153 decision D5: the outlier thresholds, each with the window's observed share.</summary>
public sealed record ToolUseWeeklyThreshold(string Id, double Share, double Threshold, bool Crossed);

public sealed record ToolUseWeeklyCoverage(
    int Attempts, IReadOnlyDictionary<string, int> AttemptsByCli, int FramesSkipped, int RedactionsApplied, int ParserVersion);

/// <summary>
/// The bounded weekly view a team member session reads (AGT-5769, Do item
/// 5): totals per tool class, the top 20 wasted-call and wasted-second
/// fingerprint groups, the median result size, coverage, and the D5
/// threshold block. Never holds output text or a raw command line.
/// </summary>
public sealed record ToolUseWeeklyView(
    string Project,
    string Window,
    DateTime Since,
    DateTime Until,
    IReadOnlyDictionary<string, int> CallTotalsByClass,
    IReadOnlyList<ToolUseWeeklyWasteGroup> TopByWastedCalls,
    IReadOnlyList<ToolUseWeeklyWasteGroup> TopByWastedSeconds,
    double? MedianContextBytes,
    ToolUseWeeklyCoverage Coverage,
    IReadOnlyList<ToolUseWeeklyThreshold> Thresholds)
{
    public IReadOnlyList<ToolUseFindingSummary> OpenFindings { get; init; } = [];
    public IReadOnlyList<ToolUseFindingKey> FindingKeys { get; init; } = [];

    internal ToolUseWeeklyView TrimFinding() => FindingKeys.Count > 0
        ? this with { FindingKeys = FindingKeys.SkipLast(1).ToArray() }
        : this with { OpenFindings = OpenFindings.SkipLast(1).ToArray() };

    internal int Ranks => Math.Max(TopByWastedCalls.Count, TopByWastedSeconds.Count);

    internal ToolUseWeeklyView TakeRanks(int count) => this with
    {
        TopByWastedCalls = TopByWastedCalls.Take(count).ToArray(),
        TopByWastedSeconds = TopByWastedSeconds.Take(count).ToArray(),
    };
}

/// <summary>Pure aggregation of stored digests into the bounded weekly view.</summary>
public static class ToolUseWeeklyFold
{
    public const int TopGroupCount = 20;
    public const int MaxViewBytes = 10 * 1024;
    public const int MaxEvidencePerGroup = 5;

    public const string TimeoutRerunShareId = ToolUseOutlierPolicy.TimeoutRerunShareId;
    public const string RepeatedStatusShareId = ToolUseOutlierPolicy.RepeatedStatusShareId;
    public const string FailedCallShareId = ToolUseOutlierPolicy.FailedCallShareId;
    public const string CheckWallTimeShareId = ToolUseOutlierPolicy.CheckWallTimeShareId;

    public const double TimeoutRerunThreshold = ToolUseOutlierPolicy.TimeoutRerunThreshold;
    public const double RepeatedStatusThreshold = ToolUseOutlierPolicy.RepeatedStatusThreshold;
    public const double FailedCallThreshold = ToolUseOutlierPolicy.FailedCallThreshold;
    public const double CheckWallTimeThreshold = ToolUseOutlierPolicy.CheckWallTimeThreshold;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static ToolUseWeeklyView Fold(string project, string window, DateTime since, DateTime until,
        IReadOnlyList<ToolUseDigest> digests, IReadOnlyList<ToolUseFindingSummary>? findings = null)
    {
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var call in digests.SelectMany(d => d.Calls))
            totals[call.Class] = totals.GetValueOrDefault(call.Class) + call.Count;

        var groups = digests
            .SelectMany(d => d.Waste.Select(w => (Digest: d, Waste: w)))
            .GroupBy(x => (x.Waste.Fingerprint, x.Waste.Class))
            .Select(g => new ToolUseWeeklyWasteGroup(
                g.Key.Fingerprint, g.Key.Class,
                g.Sum(x => x.Waste.WastedCalls),
                Math.Round(g.Sum(x => x.Waste.WastedSeconds), 1),
                g.Select(x => x.Digest.AttemptId).Distinct(StringComparer.Ordinal).Take(MaxEvidencePerGroup).ToList(),
                g.Select(x => x.Digest.TaskKey).Distinct(StringComparer.Ordinal).Take(MaxEvidencePerGroup).ToList()))
            .ToList();

        var thresholds = Measures(digests).Select(row =>
            new ToolUseWeeklyThreshold(row.Id, Math.Round(row.Value, 4), row.Threshold, row.Crossed)).ToArray();

        var coverage = new ToolUseWeeklyCoverage(
            digests.Count,
            digests.GroupBy(d => d.Coverage.Cli ?? "unknown", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase),
            digests.Sum(d => d.Coverage.FramesSkipped),
            digests.Sum(d => d.Coverage.RedactionsApplied),
            digests.Count == 0 ? ToolUseDigestBuilder.Version : digests.Max(d => d.Coverage.ParserVersion));

        var medianContext = MedianOfMedians(digests.Select(d => d.MedianOutputBytes).OfType<double>().ToList());

        var view = new ToolUseWeeklyView(project, window, since, until, totals,
            Top(groups, g => g.WastedCalls), Top(groups, g => g.WastedSeconds),
            medianContext, coverage, thresholds)
        {
            OpenFindings = findings ?? [],
            FindingKeys = window == "current" ? ToolUseFindingKey.Candidates(digests) : [],
        };
        return Bound(view);
    }

    /// <summary>Drops the lowest-ranked groups from both top lists until the serialized view fits <see cref="MaxViewBytes"/>.</summary>
    private static ToolUseWeeklyView Bound(ToolUseWeeklyView view)
    {
        var current = view;
        while (current.Ranks > 0 && Size(current) > MaxViewBytes)
            current = current.TakeRanks(current.Ranks - 1);
        while (Size(current) > MaxViewBytes && (current.FindingKeys.Count > 0 || current.OpenFindings.Count > 0))
            current = current.TrimFinding();
        return current;
    }

    private static int Size(ToolUseWeeklyView view) => JsonSerializer.SerializeToUtf8Bytes(view, Json).Length;

    private static List<ToolUseWeeklyWasteGroup> Top(IReadOnlyList<ToolUseWeeklyWasteGroup> groups, Func<ToolUseWeeklyWasteGroup, double> rank)
        => groups.OrderByDescending(rank).ThenBy(g => g.Fingerprint, StringComparer.Ordinal).Take(TopGroupCount).ToList();

    internal sealed record Figure(string Id, double Part, double Total, double Limit);

    internal static Figure[] Figures(IReadOnlyList<ToolUseDigest> digests, string family = "all")
    {
        var all = family == "all";
        var checkCalls = digests.Sum(d => all ? d.CheckCalls : d.ChecksByFamily.GetValueOrDefault(family));
        var totalCalls = all ? digests.SelectMany(d => d.Calls).Sum(c => c.Count) : checkCalls;
        var failedCalls = all ? digests.SelectMany(d => d.FailedCalls).Sum(f => f.Count)
            : digests.Sum(d => d.FailedChecksByFamily.GetValueOrDefault(family));
        var reruns = digests.SelectMany(d => d.TimeoutReruns).Where(r => all || r.CheckFamily == family).Sum(r => r.Reruns);
        // Older digests summed concurrent checks. Bound each attempt before mixing it with other runs.
        var checkWallSeconds = digests.Sum(d => Math.Min(
            all ? d.CheckWallSeconds : d.CheckSecondsByFamily.GetValueOrDefault(family), d.WallSecondsByClass.Values.Sum()));
        var totalWallSeconds = digests.Sum(d => d.WallSecondsByClass.Values.Sum());
        var statusTotal = StatusCommandSummary.Sum(digests.Select(d => d.StatusCommands).OfType<StatusCommandSummary>());

        return [
            new(TimeoutRerunShareId, reruns, checkCalls, TimeoutRerunThreshold),
            new(RepeatedStatusShareId, statusTotal.RepeatedStatusCalls, statusTotal.CommandCalls, RepeatedStatusThreshold),
            new(FailedCallShareId, failedCalls, totalCalls, FailedCallThreshold),
            new(CheckWallTimeShareId, checkWallSeconds, totalWallSeconds, CheckWallTimeThreshold),
        ];
    }

    // The rolling alarm uses the same denominators and legacy bounds, before display rounding.
    internal static IReadOnlyList<ToolUseShare> Measures(IReadOnlyList<ToolUseDigest> digests)
    {
        var figures = Figures(digests);
        double Ratio(string id)
        {
            var figure = figures.Single(row => row.Id == id);
            return Share(figure.Part, figure.Total);
        }

        return MonolithTransitionAdapter.ToolUseMeasures(Ratio(TimeoutRerunShareId), Ratio(RepeatedStatusShareId),
            Ratio(FailedCallShareId), Ratio(CheckWallTimeShareId));
    }

    private static double Share(double part, double whole) => whole <= 0 ? 0 : part / whole;

    /// <summary>
    /// Median of each attempt's own median result size. An honest
    /// approximation of the window's median, not a recomputation over every
    /// call: the digest never retains a call's individual byte size.
    /// </summary>
    private static double? MedianOfMedians(IReadOnlyList<double> perAttemptMedians)
        => perAttemptMedians.Count == 0 ? null
            : Math.Round(CycleTimeStatistics.Median(perAttemptMedians.OrderBy(v => v).ToList()), 1);
}
