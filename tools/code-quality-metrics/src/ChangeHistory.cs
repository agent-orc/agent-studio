using System.Text.RegularExpressions;

namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 5 "Changes and repairs" and "Changed together".</summary>
public static partial class ChangeHistory
{
    public sealed record Result(
        IReadOnlyDictionary<string, int> ChangesByFile,
        IReadOnlyDictionary<string, int> RepairsByFile,
        IReadOnlyList<ChangedTogetherPair> ChangedTogetherPairs,
        CommitHistorySummary Summary);

    [GeneratedRegex(@"^(?:\[[^\]]+\]\s*)?(fix|repair|revert|hotfix)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RepairPrefix();

    [GeneratedRegex(@"\b(fix|fixes|fixed|repair|regression)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RepairWord();

    public static bool IsRepair(string subject) => RepairPrefix().IsMatch(subject) || RepairWord().IsMatch(subject);

    public static Result Analyze(IReadOnlyList<GitLogEntry> entries, IReadOnlySet<string> currentProducts,
        Func<string, string> partOf, Func<string, string> featureOf)
    {
        var changes = new Dictionary<string, int>(StringComparer.Ordinal);
        var repairsByFile = new Dictionary<string, int>(StringComparer.Ordinal);
        var pairCounts = new Dictionary<(string, string), int>();
        var repairedFiles = new HashSet<string>(StringComparer.Ordinal);
        var totalRepairs = 0;
        var eligibleCommits = 0;
        foreach (var entry in entries)
        {
            var productFiles = entry.Files
                .Where(path => RepositoryFiles.IsMeasuredCode(path) && !RepositoryFiles.IsTestFile(path))
                .Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (productFiles.Count == 0) continue;
            eligibleCommits++;
            var repair = IsRepair(entry.Subject);
            if (repair) totalRepairs++;
            var historicalCount = productFiles.Count;
            if (historicalCount > 40) continue;
            productFiles.RemoveAll(path => !currentProducts.Contains(path));
            foreach (var file in productFiles)
            {
                changes[file] = changes.GetValueOrDefault(file) + 1;
                if (repair)
                {
                    repairsByFile[file] = repairsByFile.GetValueOrDefault(file) + 1;
                    repairedFiles.Add(file);
                }
            }
            if (historicalCount is >= 2 and <= 15)
            {
                for (var i = 0; i < productFiles.Count; i++)
                {
                    for (var j = i + 1; j < productFiles.Count; j++)
                    {
                        var (a, b) = (productFiles[i], productFiles[j]);
                        if (partOf(a) != partOf(b)) continue;
                        if (featureOf(a) == featureOf(b)) continue;
                        var key = (a, b);
                        pairCounts[key] = pairCounts.GetValueOrDefault(key) + 1;
                    }
                }
            }
        }
        var pairs = pairCounts.Where(kv => kv.Value >= 4)
            .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.Item1, StringComparer.Ordinal).Take(24)
            .Select(kv => new ChangedTogetherPair(kv.Key.Item1, kv.Key.Item2, partOf(kv.Key.Item1), kv.Value))
            .ToList();
        return new Result(changes, repairsByFile, pairs,
            new CommitHistorySummary(eligibleCommits, totalRepairs, repairedFiles.Count));
    }
}
