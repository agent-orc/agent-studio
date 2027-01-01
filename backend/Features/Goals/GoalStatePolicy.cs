using System.Globalization;
using AgentStudio.Shared;

namespace AgentStudio.Goals;

/// <summary>
/// Thresholds of the computed goal state (owner decision E3, 21 December 2026). The
/// forecast sample sizes follow decision D4 of the same day.
/// </summary>
public sealed record GoalStateOptions(TimeSpan StallAfter, double BudgetAskShare)
{
    /// <summary>Q1 and Q3 look this far back for goal card progress and a team-lead run.</summary>
    public static readonly TimeSpan DefaultStallAfter = TimeSpan.FromHours(24);

    /// <summary>Q4 holds when the goal spend is above this share of the goal budget.</summary>
    public const double DefaultBudgetAskShare = 0.8;

    /// <summary>The forecast median reads the lead times of this many most recently accepted cards.</summary>
    public const int LeadTimeSample = 10;

    /// <summary>Below this many accepted goal cards the forecast uses the project median.</summary>
    public const int GoalSampleMinimum = 5;

    public static GoalStateOptions Default { get; } = new(DefaultStallAfter, DefaultBudgetAskShare);
}

/// <summary>The computed state of an active or paused Outcome, Q1 to Q5.</summary>
public static class GoalSteeringStates
{
    public const string Running = "running";
    public const string WaitingForOwner = "waiting-for-owner";
    public const string Stalled = "stalled";
    public const string AtRisk = "at-risk";
    public const string Paused = "paused";
}

public static class GoalStateRules
{
    public const string Running = "Q1";
    public const string WaitingForOwner = "Q2";
    public const string Stalled = "Q3";
    public const string AtRisk = "Q4";
    public const string Paused = "Q5";
}

public static class GoalForecastMedianSources
{
    public const string Goal = "goal";
    public const string Project = "project";
    public const string None = "none";
}

/// <summary>
/// One card: its current lane, the milestone its goal link names, and the times of its
/// claims, acceptances and verified integrations.
/// </summary>
public sealed record GoalCardFacts(string Key, string Lane, string? Milestone,
    IReadOnlyList<DateTime> ClaimedAtUtc, IReadOnlyList<DateTime> AcceptedAtUtc, IReadOnlyList<DateTime> IntegratedAtUtc)
{
    /// <summary>In <c>6-completed</c>, or archived after an acceptance.</summary>
    public bool Accepted => Lane == TaskStates.Completed || Lane == TaskStates.Archive && AcceptedAtUtc.Count > 0;

    /// <summary>Not accepted and not archived.</summary>
    public bool Open => !Accepted && Lane != TaskStates.Archive;

    /// <summary>The last acceptance of an accepted card.</summary>
    public DateTime? LastAcceptedAtUtc => Accepted && AcceptedAtUtc.Count > 0 ? AcceptedAtUtc.Max() : null;

    /// <summary>From the first claim to the last acceptance; null without both.</summary>
    public TimeSpan? LeadTime
    {
        get
        {
            if (LastAcceptedAtUtc is not { } accepted) return null;
            var claims = ClaimedAtUtc.Where(claimed => claimed <= accepted).ToArray();
            return claims.Length == 0 ? null : accepted - claims.Min();
        }
    }
}

/// <summary>An open decision record that names the goal or holds one of its cards.</summary>
public sealed record GoalOpenDecisionFacts(string Id, string Question, bool NamesGoal, IReadOnlyList<string> GoalCardKeys);

/// <summary>
/// Everything the goal state reads. <see cref="SpendShare"/> is the goal spend divided by
/// the goal budget; null means unknown and never raises Q4. <see cref="LastTeamLeadRunAtUtc"/>
/// stays null until team-lead runs are recorded (AGT-5291).
/// </summary>
public sealed record GoalStateFacts(
    string GoalType,
    string LifecycleState,
    string? PausedUntil,
    IReadOnlyList<GoalCardFacts> GoalCards,
    IReadOnlyList<GoalCardFacts> ProjectCards,
    IReadOnlyList<GoalOpenDecisionFacts> OpenDecisions,
    IReadOnlyList<GoalMilestone> Milestones,
    DateTime? LastTeamLeadRunAtUtc,
    double? SpendShare,
    DateTime NowUtc);

public sealed record GoalStateReason(string Rule, string State, IReadOnlyList<string> Facts);

/// <summary>
/// The next planned milestone: open goal cards that name it, times the median lead time.
/// <see cref="ForecastDate"/> is null when cards are open and no lead time is known.
/// </summary>
public sealed record GoalMilestoneForecast(string MilestoneId, string Title, string Due, int OpenCards,
    double? MedianLeadTimeHours, string MedianSource, int AcceptedGoalCards, string? ForecastDate, bool Late);

/// <summary>
/// The computed state. <see cref="State"/> and <see cref="Rule"/> are null for a goal that is
/// not an active or paused Outcome. <see cref="Reasons"/> lists every rule that holds, in
/// precedence order. <see cref="ContinuesWhen"/> names the first blocker.
/// </summary>
public sealed record GoalStateResult(string? State, string? Rule, IReadOnlyList<GoalStateReason> Reasons,
    GoalMilestoneForecast? Forecast, string? ContinuesWhen)
{
    public static GoalStateResult None { get; } = new(null, null, [], null, null);
}

/// <summary>
/// Computes the state of an Outcome from facts (owner decision E3, 21 December 2026).
/// Precedence (decision D5): Paused, Waiting for owner, At risk, Stalled, Running. Pure:
/// no I/O, no clock; the caller passes <see cref="GoalStateFacts.NowUtc"/>.
/// </summary>
public static class GoalStatePolicy
{
    public static GoalStateResult Evaluate(GoalStateFacts facts, GoalStateOptions? options = null)
    {
        options ??= GoalStateOptions.Default;
        if (facts.GoalType != GoalContracts.Outcome || facts.LifecycleState is not ("active" or "paused"))
            return GoalStateResult.None;

        var since = facts.NowUtc - options.StallAfter;
        var forecast = Forecast(facts);
        var holding = new List<(GoalStateReason Reason, string? ContinuesWhen)>();

        if (facts.LifecycleState == "paused")
            holding.Add((new(GoalStateRules.Paused, GoalSteeringStates.Paused,
                    [facts.PausedUntil is { } until ? $"The owner paused the Outcome until {until}." : "The owner paused the Outcome."]),
                "continues when the owner resumes the Outcome"));

        if (WaitingForOwner(facts) is { } waiting) holding.Add(waiting);
        if (AtRisk(facts, forecast, options) is { } risk) holding.Add(risk);

        var progress = facts.GoalCards.SelectMany(card => Progress(card).Where(step => step.At >= since && step.At <= facts.NowUtc))
            .OrderByDescending(step => step.At).ToArray();
        var teamLeadRan = facts.LastTeamLeadRunAtUtc is { } run && run >= since && run <= facts.NowUtc;
        if (progress.Length == 0 && !teamLeadRan)
        {
            var last = facts.GoalCards.SelectMany(card => Progress(card).Where(step => step.At <= facts.NowUtc))
                .OrderByDescending(step => step.At).FirstOrDefault();
            holding.Add((new(GoalStateRules.Stalled, GoalSteeringStates.Stalled,
                [
                    $"No goal card was claimed, integrated or accepted since {Stamp(since)}.",
                    last.Card is null ? "No goal card has progressed yet." : $"Last progress: {last.Card} {last.Kind} at {Stamp(last.At)}.",
                    facts.LastTeamLeadRunAtUtc is { } lead ? $"Last team-lead run at {Stamp(lead)}." : "No team-lead run is recorded.",
                ]),
                "continues when a goal card is claimed or the team lead runs"));
        }
        if (progress.Length > 0 && forecast?.Late != true)
            holding.Add((new(GoalStateRules.Running, GoalSteeringStates.Running,
                progress.Take(3).Select(step => $"{step.Card} {step.Kind} at {Stamp(step.At)}.").ToArray()), null));

        if (holding.Count == 0)
            return new(GoalSteeringStates.Running, null, [], forecast, null);
        return new(holding[0].Reason.State, holding[0].Reason.Rule, holding.Select(item => item.Reason).ToArray(), forecast,
            holding.FirstOrDefault(item => item.ContinuesWhen is not null).ContinuesWhen);
    }

    /// <summary>
    /// The start of the computed state (AGT-5397): the longest open wait, the last progress before a stall, or
    /// the last change of the stored state. Null while the goal is at risk, because no fact dates that.
    /// </summary>
    internal static DateTime? Since(string state, GoalStateFacts facts, DateTime? changedAtUtc, DateTime? waitingSinceUtc) => state switch
    {
        GoalSteeringStates.WaitingForOwner => waitingSinceUtc,
        GoalSteeringStates.AtRisk => null,
        GoalSteeringStates.Stalled => facts.GoalCards.SelectMany(Progress).Select(step => (DateTime?)step.At)
            .Append(facts.LastTeamLeadRunAtUtc).Append(changedAtUtc).Where(at => at <= facts.NowUtc).Max(),
        _ => changedAtUtc,
    };

    /// <summary>Q2: an open decision names the goal or holds a goal card, or a goal card waits for acceptance.</summary>
    private static (GoalStateReason, string?)? WaitingForOwner(GoalStateFacts facts)
    {
        var cards = facts.GoalCards.Select(card => card.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var decisions = facts.OpenDecisions
            .Where(decision => decision.NamesGoal || decision.GoalCardKeys.Any(cards.Contains)).ToArray();
        var reviews = facts.GoalCards.Where(card => card.Lane == TaskStates.HumanReview).Select(card => card.Key).ToArray();
        if (decisions.Length == 0 && reviews.Length == 0) return null;
        var lines = decisions.Select(decision => decision.NamesGoal
                ? $"Decision {decision.Id} is open: {decision.Question}"
                : $"Decision {decision.Id} is open and holds {string.Join(", ", decision.GoalCardKeys.Where(cards.Contains))}: {decision.Question}")
            .Concat(reviews.Select(key => $"{key} waits for acceptance in {TaskStates.HumanReview}."))
            .ToArray();
        var blocker = decisions.Length > 0
            ? $"continues when the owner decides {decisions[0].Id}"
            : $"continues when the owner accepts {reviews[0]}";
        return (new(GoalStateRules.WaitingForOwner, GoalSteeringStates.WaitingForOwner, lines), blocker);
    }

    /// <summary>Q4: the next milestone's forecast is after its due date, or the spend is above the ask share.</summary>
    private static (GoalStateReason, string?)? AtRisk(GoalStateFacts facts, GoalMilestoneForecast? forecast, GoalStateOptions options)
    {
        var lines = new List<string>();
        string? blocker = null;
        if (forecast is { Late: true })
        {
            lines.Add(forecast.ForecastDate is { } date
                ? $"Milestone {forecast.MilestoneId} ({forecast.Title}) is due {forecast.Due}; the forecast is {date}."
                : $"Milestone {forecast.MilestoneId} ({forecast.Title}) was due {forecast.Due} and is not reached.");
            blocker = $"continues when {forecast.Title} is moved or reached";
        }
        if (facts.SpendShare is { } share && share > options.BudgetAskShare)
        {
            lines.Add($"The goal spent {Percent(share)} of its budget, above {Percent(options.BudgetAskShare)}.");
            blocker ??= $"continues when the owner raises the goal budget or the spend falls to {Percent(options.BudgetAskShare)} of it";
        }
        return lines.Count == 0 ? null : (new(GoalStateRules.AtRisk, GoalSteeringStates.AtRisk, lines), blocker);
    }

    /// <summary>
    /// Decision D4: open cards of the next planned milestone times the median lead time from
    /// claim to acceptance of the goal's last 10 accepted cards, or of the project's last 10
    /// while the goal has fewer than 5 accepted cards with a lead time.
    /// </summary>
    internal static GoalMilestoneForecast? Forecast(GoalStateFacts facts)
    {
        var next = facts.Milestones.Where(milestone => milestone.State == "planned")
            .OrderBy(milestone => milestone.Due, StringComparer.Ordinal).FirstOrDefault();
        if (next is null || !DateOnly.TryParseExact(next.Due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due))
            return null;
        var open = facts.GoalCards.Count(card => card.Open && card.Milestone == next.Id);
        var goalSample = Sample(facts.GoalCards);
        var (median, source) = goalSample.Count >= GoalStateOptions.GoalSampleMinimum
            ? (Median(goalSample), GoalForecastMedianSources.Goal)
            : Sample(facts.ProjectCards) is { Count: > 0 } project
                ? (Median(project), GoalForecastMedianSources.Project)
                : ((TimeSpan?)null, GoalForecastMedianSources.None);
        var today = DateOnly.FromDateTime(facts.NowUtc);
        DateOnly? forecast = open == 0 ? today
            : median is { } lead ? DateOnly.FromDateTime(facts.NowUtc + lead * open) : null;
        var late = (forecast ?? today) > due;
        return new(next.Id, next.Title, next.Due, open, median is { } hours ? Math.Round(hours.TotalHours, 1) : null, source,
            goalSample.Count, forecast?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), late);
    }

    /// <summary>Lead times of the most recently accepted cards that have one.</summary>
    private static IReadOnlyList<TimeSpan> Sample(IReadOnlyList<GoalCardFacts> cards) =>
        cards.Where(card => card.LeadTime is { } lead && lead >= TimeSpan.Zero)
            .OrderByDescending(card => card.LastAcceptedAtUtc).Take(GoalStateOptions.LeadTimeSample)
            .Select(card => card.LeadTime!.Value).ToArray();

    internal static TimeSpan Median(IReadOnlyList<TimeSpan> values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static IEnumerable<(string Card, string Kind, DateTime At)> Progress(GoalCardFacts card) =>
        card.ClaimedAtUtc.Select(at => (card.Key, "claimed", at))
            .Concat(card.IntegratedAtUtc.Select(at => (card.Key, "integrated", at)))
            .Concat(card.AcceptedAtUtc.Select(at => (card.Key, "accepted", at)));

    private static string Stamp(DateTime at) => at.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);

    private static string Percent(double share) => (share * 100).ToString("0.#", CultureInfo.InvariantCulture) + " percent";
}
