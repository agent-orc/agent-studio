using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.Projects;

public sealed record ToolUseFindingKey(string FindingId, string Class, string Family, string Metric)
{
    public static ToolUseFindingKey For(string group, string family)
    {
        var metric = group switch
        {
            "G1" => ToolUseWeeklyFold.FailedCallShareId,
            "G4" => ToolUseWeeklyFold.RepeatedStatusShareId,
            "G5" => ToolUseWeeklyFold.TimeoutRerunShareId,
            "G7" => ToolUseWeeklyFold.CheckWallTimeShareId,
            _ => throw new ArgumentOutOfRangeException(nameof(group)),
        };
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(group + "\n" + family));
        return new($"tuf-{group}-{Convert.ToHexStringLower(hash.AsSpan(0, 4))}", group, family, metric);
    }

    internal static ToolUseFindingKey[] Candidates(IReadOnlyList<ToolUseDigest> rows)
    {
        var families = rows.SelectMany(row => row.ChecksByFamily.Keys).GroupBy(name => name, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key).Take(12).ToList();
        if (rows.Count > 0) families.Add("all");
        return families.SelectMany(family => new[] { "G5", "G4", "G1", "G7" }
            .Where(group => group != "G5" || family != "all")
            .Select(group => For(group, family))).ToArray();
    }
}

public sealed record ToolUseFindingSummary(string FindingId, string Class, string Family, string Metric,
    double? Before, double? After, string State, bool AlertPending = false);

public sealed record ToolUseMeasurement(DateTime Since, DateTime Until, int Attempts, double Share);

/// <summary>Use the fold's ratios on attempts containing the family. G4 uses the runner summary for those attempts.</summary>
public static class ToolUseMeasurementPolicy
{
    public static ToolUseMeasurement? Measure(ToolUseFindingKey key, DateTime since, DateTime until,
        IReadOnlyList<ToolUseDigest> rows)
    {
        var attempts = rows.Where(d => d.StartedAt >= since && d.StartedAt < until &&
                (key.Class != "G4" || d.StatusCommands is { CommandCalls: > 0 }) &&
                (key.Family == "all" || d.ChecksByFamily.GetValueOrDefault(key.Family) > 0))
            .DistinctBy(d => d.AttemptId).ToArray();
        if (attempts.Length == 0) return null;
        var figure = ToolUseWeeklyFold.Figures(attempts, key.Family).Single(row => row.Id == key.Metric);
        return figure.Total <= 0 ? null : new(since, until, attempts.Length, figure.Part / figure.Total);
    }

    public static string Verdict(ToolUseFindingKey key, ToolUseMeasurement before, ToolUseMeasurement after)
    {
        var threshold = ToolUseWeeklyFold.Figures([]).Single(row => row.Id == key.Metric).Limit;
        return after.Share <= before.Share / 2 || after.Share < threshold ? "improved" : "not-improved";
    }
}
