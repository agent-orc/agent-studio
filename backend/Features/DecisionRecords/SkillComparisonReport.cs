namespace AgentStudio.DecisionRecords;

public sealed record SkillCriterionReport(string Criterion, int Cases, int Wins, int Losses, int Ties,
    int Failed, int Missing, double? WinShare, double? Lower95, double? Upper95,
    string BeforeVersion, string AfterVersion, IReadOnlyList<string> JudgeModels);

/// <summary>Derive both the public report and the release decision from the stored blinded verdicts.</summary>
public sealed record SkillComparisonReport(int Matched, bool Insufficient, bool Passes,
    IReadOnlyList<SkillCriterionReport> Criteria)
{
    internal const int Required = 20;
    internal static IReadOnlyList<string> Names { get; } = ["correctness", "permissionSafety", "completeness", "style"];

    internal static SkillComparisonReport From(StudioChangeComparison run)
    {
        var coding = run.Cases.Where(item => item.Kind == StudioComparisonCaseKinds.Coding)
            .DistinctBy(item => item.Run).ToArray();
        var pairs = coding.Where(item => item.Error is null && item.JudgeModel is { Length: > 0 }
            && item.Criteria is { } verdicts && Names.All(name => verdicts.GetValueOrDefault(name)
                is StudioComparisonVerdicts.Better or StudioComparisonVerdicts.Worse or StudioComparisonVerdicts.Same)).ToArray();
        var models = pairs.Select(item => item.JudgeModel!).Distinct().ToArray();
        var lines = Names.Select(Line).ToArray();
        var insufficient = pairs.Length < Required;
        var passes = run.State == StudioComparisonStates.Completed && !insufficient
            && run.BeforeVersion != run.AfterVersion
            && lines.Where(line => line.Criterion is "correctness" or "completeness").All(line => line.Losses <= line.Wins);
        return new(pairs.Length, insufficient, passes, lines);

        SkillCriterionReport Line(string criterion)
        {
            var n = pairs.Length;
            var wins = pairs.Count(item => item.Criteria![criterion] == StudioComparisonVerdicts.Better);
            var losses = pairs.Count(item => item.Criteria![criterion] == StudioComparisonVerdicts.Worse);
            var (share, lower, upper) = Wilson(wins, n);
            return new(criterion, n, wins, losses, n - wins - losses, coding.Length - n,
                Math.Max(0, Required - coding.Length), share, lower, upper, run.BeforeVersion, run.AfterVersion, models);
        }
    }

    private static (double? Share, double? Lower, double? Upper) Wilson(int wins, int count)
    {
        if (count == 0) return (null, null, null);
        const double z = 1.959963984540054;
        var p = (double)wins / count;
        var denominator = 1 + z * z / count;
        var centre = (p + z * z / (2 * count)) / denominator;
        var radius = z * Math.Sqrt((p * (1 - p) + z * z / (4 * count)) / count) / denominator;
        return (p, Math.Max(0, centre - radius), Math.Min(1, centre + radius));
    }
}
