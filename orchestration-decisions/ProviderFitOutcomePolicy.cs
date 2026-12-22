using System.Globalization;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// One finished card for the fit outcome report (AGT-5249). <see cref="Provider"/> ran its first coding
/// run; <see cref="RuleIds"/> are the fit rules that match it; <see cref="Moved"/> is true when a
/// distribution move applied to it, and <see cref="RoundIds"/> name the rounds whose decision records
/// carried those moves. <see cref="PointsDrawn"/> is null when a run of the card has no measured draw.
/// </summary>
public sealed record FitOutcomeCard(string CardKey, string Project, IReadOnlyList<string> RuleIds, string Provider,
    DateTime FinishedAt, bool Moved, IReadOnlyList<string> RoundIds, bool FirstRoundAccepted, int ReviewRounds,
    double? PointsDrawn);

/// <summary>
/// Outcomes of a group of finished cards. <see cref="FirstRoundAcceptance"/> is a share from 0 to 1;
/// <see cref="MedianPointsPerCard"/> is the median over the <see cref="PointsSampleCards"/> cards with a
/// measured draw. Both are null for an empty group.
/// </summary>
public sealed record FitOutcomeStats(int Cards, int FirstRoundAccepted, double? FirstRoundAcceptance,
    double? MeanReviewRounds, double? MedianPointsPerCard, int PointsSampleCards);

/// <summary>Outcomes of one fit rule and provider in one month (<c>yyyy-MM</c>), or over the whole range when the month is null.</summary>
public sealed record FitOutcomeRow(string RuleId, string Provider, string? Month, FitOutcomeStats All,
    FitOutcomeStats Moved, FitOutcomeStats Unmoved, int Rounds);

/// <summary>A proposed fit table change with the numbers behind it (QD-D5 option B).</summary>
public sealed record FitOutcomeProposal(string RuleId, string CurrentFit, string ProposedFit, DateTime From, DateTime To,
    string TableRevision, FitOutcomeStats Claude, FitOutcomeStats Codex, double DifferencePoints);

public sealed record FitOutcomeReport(DateTime From, DateTime To, string TableRevision,
    IReadOnlyList<FitOutcomeRow> Months, IReadOnlyList<FitOutcomeRow> Totals, IReadOnlyList<FitOutcomeProposal> Proposals);

/// <summary>
/// QD-D5 option B (AGT-5249): measures per fit rule and provider how finished cards fared and proposes a
/// fit table change when a rule has at least <see cref="MinCardsPerProvider"/> finished cards on each
/// provider and their first-round acceptance differs by at least <see cref="MinDifferencePoints"/>
/// percentage points. A proposal only names a change; the table changes through an Owner decision.
/// </summary>
public static class ProviderFitOutcomePolicy
{
    public const int MinCardsPerProvider = 20;
    public const int MinDifferencePoints = 15;
    /// <summary>The rule id of cards that match no fit rule; it never gets a proposal.</summary>
    public const string Unmatched = "unmatched";

    public static string Month(DateTime at) => at.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public static FitOutcomeReport Report(ProviderFitTable table, IReadOnlyList<FitOutcomeCard> cards, DateTime from, DateTime to)
    {
        var inRange = cards.Where(card => card.FinishedAt >= from && card.FinishedAt < to).ToArray();
        var byRule = inRange.SelectMany(card => (card.RuleIds.Count == 0 ? (IReadOnlyList<string>)[Unmatched] : card.RuleIds)
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(rule => (Rule: rule, Card: card)))
            .ToArray();
        var months = byRule.GroupBy(item => (item.Rule, Provider: item.Card.Provider.ToLowerInvariant(), Month: Month(item.Card.FinishedAt)))
            .Select(group => Row(group.Key.Rule, group.Key.Provider, group.Key.Month, group.Select(item => item.Card).ToArray()))
            .OrderBy(row => row.Month, StringComparer.Ordinal).ThenBy(row => row.RuleId, StringComparer.Ordinal)
            .ThenBy(row => row.Provider, StringComparer.Ordinal).ToArray();
        var totals = byRule.GroupBy(item => (item.Rule, Provider: item.Card.Provider.ToLowerInvariant()))
            .Select(group => Row(group.Key.Rule, group.Key.Provider, null, group.Select(item => item.Card).ToArray()))
            .OrderBy(row => row.RuleId, StringComparer.Ordinal).ThenBy(row => row.Provider, StringComparer.Ordinal).ToArray();
        return new(from, to, table.Revision, months, totals, Proposals(table, totals, from, to));
    }

    /// <summary>
    /// The proposals the range totals support: both providers reach the card minimum, the acceptance
    /// difference reaches the point minimum, and the better provider is not already the rule's fit.
    /// </summary>
    public static IReadOnlyList<FitOutcomeProposal> Proposals(ProviderFitTable table, IReadOnlyList<FitOutcomeRow> totals,
        DateTime from, DateTime to)
    {
        var proposals = new List<FitOutcomeProposal>();
        foreach (var rule in table.Rules)
        {
            var claude = totals.FirstOrDefault(row => row.Month is null && row.Provider == "claude"
                && row.RuleId.Equals(rule.Id, StringComparison.OrdinalIgnoreCase))?.All;
            var codex = totals.FirstOrDefault(row => row.Month is null && row.Provider == "codex"
                && row.RuleId.Equals(rule.Id, StringComparison.OrdinalIgnoreCase))?.All;
            if (claude is null || codex is null || claude.Cards < MinCardsPerProvider || codex.Cards < MinCardsPerProvider)
                continue;
            // Integer cross products keep the threshold exact: |a/n - b/m| >= 15/100.
            var difference = (long)claude.FirstRoundAccepted * codex.Cards - (long)codex.FirstRoundAccepted * claude.Cards;
            if (100 * Math.Abs(difference) < (long)MinDifferencePoints * claude.Cards * codex.Cards) continue;
            var better = difference > 0 ? "claude" : "codex";
            if (rule.Fit == better) continue;
            var points = Math.Round(100.0 * difference / ((double)claude.Cards * codex.Cards), 1);
            proposals.Add(new(rule.Id, rule.Fit, better, from, to, table.Revision, claude, codex, points));
        }
        return proposals;
    }

    private static FitOutcomeRow Row(string rule, string provider, string? month, IReadOnlyList<FitOutcomeCard> cards) =>
        new(rule, provider, month, Stats(cards), Stats(cards.Where(card => card.Moved).ToArray()),
            Stats(cards.Where(card => !card.Moved).ToArray()),
            cards.SelectMany(card => card.RoundIds).Distinct(StringComparer.Ordinal).Count());

    public static FitOutcomeStats Stats(IReadOnlyList<FitOutcomeCard> cards)
    {
        var accepted = cards.Count(card => card.FirstRoundAccepted);
        var points = cards.Select(card => card.PointsDrawn).OfType<double>().Order().ToArray();
        return new(cards.Count, accepted,
            cards.Count == 0 ? null : Math.Round((double)accepted / cards.Count, 4),
            cards.Count == 0 ? null : Math.Round(cards.Average(card => card.ReviewRounds), 2),
            points.Length == 0 ? null : Math.Round((points[(points.Length - 1) / 2] + points[points.Length / 2]) / 2, 3),
            points.Length);
    }
}
