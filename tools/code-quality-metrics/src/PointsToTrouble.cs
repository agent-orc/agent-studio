namespace AgentStudio.CodeQualityMetrics;

/// <summary>Item 5 "Points to trouble": take one repaired and one other product file. The value is the
/// share of pairs in which the metric is higher for the repaired one (area under the curve), computed
/// as the Mann-Whitney U statistic so it scales to thousands of files without enumerating every pair.</summary>
public static class PointsToTrouble
{
    public static IReadOnlyList<PointsToTroubleScore> Compute(IReadOnlyList<FileMetrics> files, IReadOnlySet<string> repairedPaths)
    {
        var repaired = files.Where(f => repairedPaths.Contains(f.Path)).ToList();
        var other = files.Where(f => !repairedPaths.Contains(f.Path)).ToList();
        if (repaired.Count == 0 || other.Count == 0) return [];
        return
        [
            new PointsToTroubleScore("changes", Auc(repaired.Select(f => (double)f.Changes), other.Select(f => (double)f.Changes))),
            new PointsToTroubleScore("branches-times-changes",
                Auc(repaired.Select(f => (double)f.Branches * f.Changes), other.Select(f => (double)f.Branches * f.Changes))),
            new PointsToTroubleScore("lines", Auc(repaired.Select(f => (double)f.Lines), other.Select(f => (double)f.Lines))),
            new PointsToTroubleScore("branches", Auc(repaired.Select(f => (double)f.Branches), other.Select(f => (double)f.Branches))),
        ];
    }

    /// <summary>Area under the ROC curve for "repaired" vs "other", as a 0-100 score; 50 is chance.</summary>
    internal static double Auc(IEnumerable<double> repairedValues, IEnumerable<double> otherValues)
    {
        var repaired = repairedValues.ToArray();
        var other = otherValues.ToArray();
        var n = repaired.Length;
        var m = other.Length;
        if (n == 0 || m == 0) return 50.0;
        var combined = repaired.Select(v => (Value: v, IsRepaired: true))
            .Concat(other.Select(v => (Value: v, IsRepaired: false)))
            .OrderBy(x => x.Value).ToArray();
        var ranks = new double[combined.Length];
        var i = 0;
        while (i < combined.Length)
        {
            var j = i;
            while (j + 1 < combined.Length && combined[j + 1].Value == combined[i].Value) j++;
            var averageRank = (i + 1 + j + 1) / 2.0;
            for (var k = i; k <= j; k++) ranks[k] = averageRank;
            i = j + 1;
        }
        var rankSumRepaired = combined.Select((x, idx) => (x, idx)).Where(p => p.x.IsRepaired).Sum(p => ranks[p.idx]);
        var u = rankSumRepaired - n * (n + 1) / 2.0;
        return u / (n * (double)m) * 100.0;
    }
}
