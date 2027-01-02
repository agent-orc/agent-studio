namespace AgentStudio.CodeQualityMetrics;

public sealed record CoverageBaseResponse(string? BaseCommit, string? BaseLabel);

public sealed record CoverageCount(int Covered, int Total)
{
    public int Open => Total - Covered;
}

public sealed record CoverageTotals(CoverageCount Lines, CoverageCount Branches, CoverageCount Methods, CoverageCount? ChangedLines);

public sealed record CoverageFile(string Path, string Part, string Feature, int Repairs, bool IsNew, CoverageTotals? Counts);

public sealed record CoverageUpload(string Commit, DateTimeOffset MeasuredAtUtc, string? BaseCommit,
    string? BaseLabel, IReadOnlyList<string> IncompleteSuites, IReadOnlyList<CoverageFile> Files,
    IReadOnlyList<string>? ScheduledSuites = null);

public sealed record CoverageSummary(CoverageTotals Totals, int UnmeasuredFiles, int UntestedFiles,
    int Below50Files, int AtLeast90Files, IReadOnlyList<PointsToTroubleScore> PointsToTrouble);

public static class CoverageMetrics
{
    public static CoverageSummary Summarize(IEnumerable<CoverageFile> files, bool hasBase)
    {
        var all = files.ToList();
        var measured = all.Where(f => f.Counts is not null).Select(f => f.Counts!).ToList();
        var eligible = all.Where(f => f.Counts?.Lines.Total >= 10).ToList();
        var scores = new List<PointsToTroubleScore>();
        Score("open-lines", c => c.Lines.Open);
        Score("open-branches", c => c.Branches.Open);
        Score("uncovered-lines", c => Share(c.Lines));
        Score("uncovered-branches", c => Share(c.Branches));
        Score("uncovered-methods", c => Share(c.Methods));

        CoverageCount Sum(Func<CoverageTotals, CoverageCount> select)
            => new(measured.Sum(c => select(c).Covered), measured.Sum(c => select(c).Total));

        return new(new(Sum(c => c.Lines), Sum(c => c.Branches), Sum(c => c.Methods),
                hasBase ? Sum(c => c.ChangedLines!) : null),
            all.Count - measured.Count,
            eligible.Count(f => f.Counts!.Lines.Covered == 0),
            eligible.Count(f => Share(f.Counts!.Lines) > 0.5),
            eligible.Count(f => Share(f.Counts!.Lines) <= 0.1), scores);

        static double? Share(CoverageCount count) => count.Total == 0 ? null : (double)count.Open / count.Total;

        void Score(string metric, Func<CoverageTotals, double?> select)
        {
            var repaired = new List<double>();
            var other = new List<double>();
            foreach (var file in eligible)
            {
                if (select(file.Counts!) is { } value)
                    (file.Repairs > 0 ? repaired : other).Add(value);
            }
            if (repaired.Count > 0 && other.Count > 0)
                scores.Add(new(metric, PointsToTrouble.Auc(repaired, other)));
        }
    }
}
