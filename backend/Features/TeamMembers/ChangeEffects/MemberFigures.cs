namespace AgentStudio.TeamMembers;

/// <summary>What one affected run contributes: its cost when known and the cards it worked on.</summary>
internal sealed record MemberRunFacts(string Run, DateTime AtUtc, bool? UsedAfterVersion, double? CostUsd,
    IReadOnlyList<string> Cards);

/// <summary>What one decision of the area contributes to acceptance, overrides and later errors.</summary>
internal sealed record MemberDecisionFacts(string DecisionId, DateTime AtUtc, bool? UsedAfterVersion, bool Resolved,
    bool Overridden, int LaterErrors);

/// <summary>
/// The fixed per-member figures of a change's affected area (AGT-4978). Acceptance is the share of
/// resolved decisions the owner did not override; overrides and later errors are per 100 decisions,
/// like Q2 and Q7 of the team figures; rounds per card are affected runs per card they worked on.
/// </summary>
internal static class MemberFigures
{
    public const string Acceptance = "m1-acceptance";
    public const string RoundsPerCard = "m2-rounds-per-card";
    public const string Overrides = "m3-overrides";
    public const string CostPerRun = "m4-cost-per-run";
    public const string LaterErrors = "m5-later-errors";

    public static readonly IReadOnlyList<TeamFigureDefinition> All =
    [
        new(Acceptance, "M1", "Acceptance rate", "% of resolved decisions", false),
        new(RoundsPerCard, "M2", "Rounds per card", "runs per card", true),
        new(Overrides, "M3", "Owner overrides", "per 100 decisions", true),
        new(CostPerRun, "M4", "Cost per run", "USD", true),
        new(LaterErrors, "M5", "Later errors", "per 100 decisions", true),
    ];

    internal static IReadOnlyList<TeamFigureValue> Compute(IReadOnlyCollection<MemberRunFacts> runs,
        IReadOnlyCollection<MemberDecisionFacts> decisions)
    {
        var resolved = decisions.Where(decision => decision.Resolved).ToArray();
        var costs = runs.Select(run => run.CostUsd).OfType<double>().ToArray();
        var cards = runs.SelectMany(run => run.Cards.Select(card => (card, run.Run))).Distinct()
            .GroupBy(item => item.card, StringComparer.OrdinalIgnoreCase).Select(group => group.Count()).ToArray();
        return
        [
            new(Acceptance, Rate(resolved.Count(decision => !decision.Overridden), resolved.Length), resolved.Length),
            new(RoundsPerCard, cards.Length == 0 ? null : Math.Round(cards.Average(), 2), cards.Length),
            new(Overrides, Rate(decisions.Count(decision => decision.Overridden), decisions.Count), decisions.Count),
            new(CostPerRun, costs.Length == 0 ? null : Math.Round(costs.Average(), 4), costs.Length),
            new(LaterErrors, Rate(decisions.Sum(decision => decision.LaterErrors), decisions.Count), decisions.Count),
        ];
    }

    /// <summary>
    /// The figures of a period over the runs and decisions that started in it. For instructions the
    /// after-window counts only facts that used the new version, the before-window only the others.
    /// </summary>
    internal static Func<DateTime, DateTime, bool, IReadOnlyList<TeamFigureValue>> Measure(
        IReadOnlyList<MemberRunFacts> runs, IReadOnlyList<MemberDecisionFacts> decisions) => (start, end, afterWindow) =>
    {
        bool Counts(DateTime at, bool? used) => at >= start && at < end && (used is null || used == afterWindow);
        return Compute(runs.Where(run => Counts(run.AtUtc, run.UsedAfterVersion)).ToArray(),
            decisions.Where(decision => Counts(decision.AtUtc, decision.UsedAfterVersion)).ToArray());
    };

    private static double? Rate(int part, int whole) => whole == 0 ? null : Math.Round(part * 100.0 / whole, 1);
}
