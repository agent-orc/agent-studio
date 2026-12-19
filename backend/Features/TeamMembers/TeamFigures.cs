using System.Globalization;
using AgentStudio.DecisionRecords;

namespace AgentStudio.TeamMembers;

/// <summary>One fixed figure of a team version (owner decision E32, AGT-4965).</summary>
public sealed record TeamFigureDefinition(string Id, string Code, string Label, string Unit, bool LowerIsBetter);

/// <summary>A figure value and the number of decisions (or reports) it rests on.</summary>
public sealed record TeamFigureValue(string Figure, double? Value, int Basis);

/// <summary>What one decision contributes to the figures of every team version it names.</summary>
internal sealed record TeamDecisionFacts(string DecisionId, IReadOnlyList<string> TeamVersions, DateTime CreatedAtUtc,
    double? EffectHours, bool Overridden, bool? SecondOpinionDisagrees, bool EscalatedUpward, bool EscalatedToOwner,
    decimal? CostUsd, decimal? FollowUpUsd, int LaterErrors, int SkippedChecks);

/// <summary>Department reports of the team's departments, read for Q9.</summary>
internal sealed record TeamDepartmentStatus(string InstanceId, DateTime AtUtc, string Status);

/// <summary>
/// The nine fixed figures per team version. Q1 is split into p50 and p90 and Q4 into upward and
/// to the owner, so every stored value is one number. Rates are per 100 decisions so versions
/// with different volumes compare.
/// </summary>
public static class TeamFigures
{
    public const string EffectP50 = "q1-effect-p50";
    public const string EffectP90 = "q1-effect-p90";
    public const string Overrides = "q2-overrides";
    public const string Disagreement = "q3-disagreement";
    public const string EscalatedUpward = "q4-escalated-upward";
    public const string EscalatedToOwner = "q4-escalated-to-owner";
    public const string Cost = "q5-cost";
    public const string FollowUpCost = "q6-follow-up-cost";
    public const string LaterErrors = "q7-later-errors";
    public const string SkippedChecks = "q8-skipped-checks";
    public const string DepartmentStatus = "q9-department-status";

    public static readonly IReadOnlyList<TeamFigureDefinition> All =
    [
        new(EffectP50, "Q1", "Time until a decision takes effect, p50", "hours", true),
        new(EffectP90, "Q1", "Time until a decision takes effect, p90", "hours", true),
        new(Overrides, "Q2", "Overridden by the owner", "per 100 decisions", true),
        new(Disagreement, "Q3", "First and second opinion disagree", "per 100 with a second opinion", true),
        new(EscalatedUpward, "Q4", "Escalated upward", "per 100 decisions", true),
        new(EscalatedToOwner, "Q4", "Escalated to the owner", "per 100 decisions", true),
        new(Cost, "Q5", "Cost per decision", "USD", true),
        new(FollowUpCost, "Q6", "Follow-up cost per decision", "USD", true),
        new(LaterErrors, "Q7", "Later reverted or follow-up errors", "per 100 decisions", true),
        new(SkippedChecks, "Q8", "Checks skipped because of errors", "per 100 decisions", true),
        new(DepartmentStatus, "Q9", "Department status", "0 bad, 1 watch, 2 good", false),
    ];

    public static TeamFigureDefinition? Find(string id) => All.FirstOrDefault(figure => figure.Id == id);

    /// <summary>Department status as a value: the worst report counts.</summary>
    public static double? StatusValue(string? status) => status switch
    {
        "bad" => 0,
        "watch" => 1,
        "good" => 2,
        _ => null,
    };

    /// <summary>better, worse or same against the previous value; null when either is missing.</summary>
    public static string? Direction(string figure, double? value, double? previous)
    {
        if (value is not { } current || previous is not { } before || Find(figure) is not { } definition) return null;
        var tolerance = Math.Max(Math.Abs(before), 1e-9) * 0.005;
        if (Math.Abs(current - before) <= tolerance) return "same";
        return current < before == definition.LowerIsBetter ? "better" : "worse";
    }

    /// <summary>Monday of the UTC week a time falls in.</summary>
    public static DateOnly Week(DateTime utc)
    {
        var day = DateOnly.FromDateTime(utc);
        var offset = ((int)day.DayOfWeek + 6) % 7;
        return day.AddDays(-offset);
    }

    internal static IReadOnlyList<TeamFigureValue> Compute(IReadOnlyCollection<TeamDecisionFacts> decisions,
        IReadOnlyCollection<TeamDepartmentStatus> departments)
    {
        var count = decisions.Count;
        var effect = decisions.Select(decision => decision.EffectHours).OfType<double>().Order().ToArray();
        var opinions = decisions.Where(decision => decision.SecondOpinionDisagrees is not null).ToArray();
        var costs = decisions.Select(decision => decision.CostUsd).OfType<decimal>().ToArray();
        var followUps = decisions.Select(decision => decision.FollowUpUsd).OfType<decimal>().ToArray();
        var worst = departments.Select(report => StatusValue(report.Status)).OfType<double>().DefaultIfEmpty(double.NaN).Min();
        return
        [
            new(EffectP50, Percentile(effect, 0.5), effect.Length),
            new(EffectP90, Percentile(effect, 0.9), effect.Length),
            new(Overrides, Rate(decisions.Count(decision => decision.Overridden), count), count),
            new(Disagreement, Rate(opinions.Count(decision => decision.SecondOpinionDisagrees == true), opinions.Length), opinions.Length),
            new(EscalatedUpward, Rate(decisions.Count(decision => decision.EscalatedUpward), count), count),
            new(EscalatedToOwner, Rate(decisions.Count(decision => decision.EscalatedToOwner), count), count),
            new(Cost, Mean(costs), costs.Length),
            new(FollowUpCost, Mean(followUps), followUps.Length),
            new(LaterErrors, Rate(decisions.Sum(decision => decision.LaterErrors), count), count),
            new(SkippedChecks, Rate(decisions.Sum(decision => decision.SkippedChecks), count), count),
            new(DepartmentStatus, double.IsNaN(worst) ? null : worst, departments.Count),
        ];
    }

    /// <summary>
    /// Figures of several teams as one row, for a template placed in several projects: each
    /// value weighted by the decisions it rests on, department status the worst.
    /// </summary>
    public static IReadOnlyList<TeamFigureValue> Combine(IEnumerable<IReadOnlyList<TeamFigureValue>> teams)
    {
        var values = teams.SelectMany(team => team).ToArray();
        return All.Select(definition =>
        {
            var known = values.Where(value => value.Figure == definition.Id && value.Value is not null && value.Basis > 0).ToArray();
            var basis = known.Sum(value => value.Basis);
            double? combined = known.Length == 0 ? null
                : definition.Id == DepartmentStatus ? known.Min(value => value.Value)
                : Math.Round(known.Sum(value => value.Value!.Value * value.Basis) / basis, 4);
            return new TeamFigureValue(definition.Id, combined, basis);
        }).ToArray();
    }

    /// <summary>
    /// The decision-only facts. Cost, follow-up errors and skipped checks come from the ledger
    /// and the cards the caller reads.
    /// </summary>
    internal static TeamDecisionFacts Facts(StudioDecisionRecord record, IReadOnlyList<string> teamVersions,
        decimal? cost, decimal? followUp, int laterCardErrors, int skippedCardChecks)
    {
        var created = record.Timeline[0].AtUtc;
        var effective = record.Timeline.FirstOrDefault(step => !step.IsAdvisory
            && step.Status is StudioDecisionStatuses.Decided or StudioDecisionStatuses.Overridden);
        var overridden = record.Timeline.Any(step => step.Kind == "owner-override");
        var opinions = record.Timeline.SelectMany(step => step.Deciders)
            .Where(decider => decider.Kind != "owner").OrderBy(decider => decider.AtUtc).ToArray();
        var first = opinions.FirstOrDefault();
        var second = first is null ? null : opinions.FirstOrDefault(decider => decider.Identity != first.Identity);
        var initial = record.Timeline[0].Deciders;
        var later = record.Timeline.Skip(1).Where(step => !step.IsAdvisory && step.Kind != "owner-override").ToArray();
        var upward = later.SelectMany(step => step.Deciders).Any(decider => decider.Kind != "owner"
            && initial.All(start => start.Identity != decider.Identity));
        var toOwner = initial.All(decider => decider.Kind != "owner")
            && later.SelectMany(step => step.Deciders).Any(decider => decider.Kind == "owner");
        var skipped = record.Timeline.Count(step => step.Kind == "brief-check-shadow-unavailable") + skippedCardChecks;
        return new(record.Id, teamVersions, created,
            effective is null ? null : Math.Max(0, (effective.AtUtc - created).TotalHours),
            overridden, second is null ? null : !string.Equals(first!.Verdict, second.Verdict, StringComparison.OrdinalIgnoreCase),
            upward, toOwner, cost, followUp, (overridden ? 1 : 0) + laterCardErrors, skipped);
    }

    /// <summary>
    /// A decision of the team: change records of a new configuration version (AGT-4976) and the
    /// owner's own decisions can carry a team version too but say nothing about how the team decides.
    /// Neither does a revert proposal of the Organisation department (AGT-4980).
    /// </summary>
    internal static bool IsTeamDecision(StudioDecisionRecord record) =>
        record.Timeline.Count > 0 && record.Timeline[0].Kind is not (StudioChanges.Kind or StudioChanges.TeamChangeKind
            or StudioChangeWatch.RevertProposalKind)
        && !(record.Timeline[0].Deciders.Count > 0 && record.Timeline[0].Deciders.All(decider => decider.Kind == "owner"));

    internal static IReadOnlyList<string> TeamVersions(StudioDecisionRecord record, string teamId) =>
        record.Versions.Where(entry => entry.Kind == StudioVersionKinds.Team && entry.Id == teamId)
            .Select(entry => entry.Version).Distinct(StringComparer.Ordinal).ToArray();

    internal static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static double? Rate(int part, int whole) => whole == 0 ? null : Math.Round(part * 100.0 / whole, 1);

    private static double? Mean(decimal[] values) => values.Length == 0 ? null : Math.Round((double)values.Average(), 4);

    private static double? Percentile(double[] sorted, double quantile)
    {
        if (sorted.Length == 0) return null;
        var rank = quantile * (sorted.Length - 1);
        var low = (int)Math.Floor(rank);
        var high = (int)Math.Ceiling(rank);
        return Math.Round(sorted[low] + (sorted[high] - sorted[low]) * (rank - low), 1);
    }
}
