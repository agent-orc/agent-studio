using AgentStudio.Goals;
using AgentStudio.Shared;
using Xunit;

// clock-independent: the pure policy reads only the fixed Now passed in its facts, never the wall clock.

namespace AgentStudio.Tests;

/// <summary>
/// The computed Outcome state (AGT-5282, owner decision E3 of 21 December 2026): each rule
/// Q1 to Q5 from the facts that trigger it, the precedence of decision D5 and the milestone
/// forecast of decision D4.
/// </summary>
public sealed class GoalStatePolicyTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Q1_running_when_a_goal_card_was_claimed_within_24_hours_and_no_milestone_is_at_risk()
    {
        var result = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-3)])]));

        Assert.Equal((GoalSteeringStates.Running, GoalStateRules.Running), (result.State, result.Rule));
        Assert.Contains("AGT-1 claimed at 2026-12-21T09:00Z.", Assert.Single(result.Reasons).Facts);
        Assert.Null(result.ContinuesWhen);
    }

    [Fact]
    public void Q1_counts_integrations_and_acceptances_as_progress()
    {
        var integrated = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-1", TaskStates.AutoReview,
            claimed: [Now.AddDays(-5)], integrated: [Now.AddHours(-1)])]));
        var accepted = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-2", TaskStates.Completed,
            claimed: [Now.AddDays(-5)], accepted: [Now.AddHours(-2)])]));

        Assert.Equal(GoalStateRules.Running, integrated.Rule);
        Assert.Equal(GoalStateRules.Running, accepted.Rule);
    }

    [Fact]
    public void Q2_waiting_for_owner_when_an_open_decision_names_the_goal()
    {
        var result = GoalStatePolicy.Evaluate(Facts(
            cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-1)])],
            decisions: [new("DEC-AGT-812", "Which host serves Stage?", NamesGoal: true, [])]));

        Assert.Equal((GoalSteeringStates.WaitingForOwner, GoalStateRules.WaitingForOwner), (result.State, result.Rule));
        Assert.Equal("continues when the owner decides DEC-AGT-812", result.ContinuesWhen);
        Assert.Equal([GoalStateRules.WaitingForOwner, GoalStateRules.Running], result.Reasons.Select(reason => reason.Rule));
    }

    [Fact]
    public void Q2_holds_for_a_decision_on_a_goal_card_and_for_a_goal_card_in_human_review()
    {
        var onCard = GoalStatePolicy.Evaluate(Facts(
            cards: [Card("AGT-1", TaskStates.Ready)],
            decisions: [new("DEC-AGT-9", "Pick a column", NamesGoal: false, ["AGT-1"])]));
        var otherCard = GoalStatePolicy.Evaluate(Facts(
            cards: [Card("AGT-1", TaskStates.Ready)],
            decisions: [new("DEC-AGT-9", "Pick a column", NamesGoal: false, ["AGT-77"])]));
        var review = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-3", TaskStates.HumanReview)]));

        Assert.Equal(GoalStateRules.WaitingForOwner, onCard.Rule);
        Assert.Contains("Decision DEC-AGT-9 is open and holds AGT-1: Pick a column", onCard.Reasons[0].Facts);
        Assert.NotEqual(GoalStateRules.WaitingForOwner, otherCard.Rule);
        Assert.Equal(GoalStateRules.WaitingForOwner, review.Rule);
        Assert.Equal("continues when the owner accepts AGT-3", review.ContinuesWhen);
    }

    [Fact]
    public void Q3_stalled_after_24_hours_without_card_progress_and_without_a_team_lead_run()
    {
        var result = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-25)])]));

        Assert.Equal((GoalSteeringStates.Stalled, GoalStateRules.Stalled), (result.State, result.Rule));
        Assert.Contains("Last progress: AGT-1 claimed at 2026-12-20T11:00Z.", result.Reasons[0].Facts);
        Assert.Equal("continues when a goal card is claimed or the team lead runs", result.ContinuesWhen);
    }

    [Fact]
    public void A_future_team_lead_run_is_not_progress_in_the_last_day()
    {
        var result = GoalStatePolicy.Evaluate(Facts(lastTeamLeadRun: Now.AddMinutes(1)));

        Assert.Equal(GoalStateRules.Stalled, result.Rule);
    }

    [Fact]
    public void A_recent_team_lead_run_keeps_the_goal_from_stalling()
    {
        var result = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-25)])],
            lastTeamLeadRun: Now.AddHours(-2)));

        Assert.Equal(GoalSteeringStates.Running, result.State);
        Assert.Null(result.Rule);
        Assert.Empty(result.Reasons);
    }

    [Fact]
    public void Q4_at_risk_when_the_next_milestone_forecast_is_after_its_due_date()
    {
        // Three open cards of M1 at the project median of two days end on 27 December; M1 is due on 24 December.
        var result = GoalStatePolicy.Evaluate(Facts(
            cards: [Card("AGT-1", TaskStates.Progress, "M1", claimed: [Now.AddHours(-1)]), Card("AGT-2", TaskStates.Ready, "M1"),
                Card("AGT-3", TaskStates.Backlog, "M1")],
            project: [Accepted("AGT-90", TimeSpan.FromDays(2), Now.AddDays(-1))],
            milestones: [Milestone("M1", "MemoWikis Stage test", "2026-12-24")]));

        Assert.Equal((GoalSteeringStates.AtRisk, GoalStateRules.AtRisk), (result.State, result.Rule));
        Assert.Equal("continues when MemoWikis Stage test is moved or reached", result.ContinuesWhen);
        Assert.Equal(new GoalMilestoneForecast("M1", "MemoWikis Stage test", "2026-12-24", 3, 48, GoalForecastMedianSources.Project,
            0, "2026-12-27", Late: true), result.Forecast);
        Assert.DoesNotContain(result.Reasons, reason => reason.Rule == GoalStateRules.Running);
    }

    [Fact]
    public void Q4_at_risk_when_goal_spend_is_above_80_percent_of_the_budget()
    {
        var result = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-1)])],
            spendShare: 0.85));

        Assert.Equal(GoalStateRules.AtRisk, result.Rule);
        Assert.Contains("The goal spent 85 percent of its budget, above 80 percent.", result.Reasons[0].Facts);
        Assert.Equal([GoalStateRules.AtRisk, GoalStateRules.Running], result.Reasons.Select(reason => reason.Rule));
    }

    [Fact]
    public void A_goal_without_budget_data_never_shows_Q4_for_budget()
    {
        var unknown = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-1)])],
            spendShare: null));
        var atShare = GoalStatePolicy.Evaluate(Facts(cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-1)])],
            spendShare: 0.8));

        Assert.Equal(GoalStateRules.Running, unknown.Rule);
        Assert.DoesNotContain(unknown.Reasons, reason => reason.Rule == GoalStateRules.AtRisk);
        Assert.Equal(GoalStateRules.Running, atShare.Rule);
    }

    [Fact]
    public void Q5_paused_when_the_owner_paused_the_Outcome()
    {
        var result = GoalStatePolicy.Evaluate(Facts(state: "paused", pausedUntil: "2027-01-05",
            cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-1)])]));

        Assert.Equal((GoalSteeringStates.Paused, GoalStateRules.Paused), (result.State, result.Rule));
        Assert.Contains("The owner paused the Outcome until 2027-01-05.", result.Reasons[0].Facts);
        Assert.Equal("continues when the owner resumes the Outcome", result.ContinuesWhen);
    }

    [Fact]
    public void Precedence_is_paused_waiting_at_risk_stalled_running_and_every_holding_rule_stays_a_reason()
    {
        var all = Facts(state: "paused",
            cards: [Card("AGT-1", TaskStates.HumanReview, "M1", claimed: [Now.AddDays(-3)])],
            project: [Accepted("AGT-90", TimeSpan.FromDays(1), Now.AddDays(-2))],
            milestones: [Milestone("M1", "Stage test", "2026-12-20")],
            spendShare: 0.9);

        var paused = GoalStatePolicy.Evaluate(all);
        var waiting = GoalStatePolicy.Evaluate(all with { LifecycleState = "active" });
        var risk = GoalStatePolicy.Evaluate(all with { LifecycleState = "active",
            GoalCards = [Card("AGT-1", TaskStates.Ready, "M1", claimed: [Now.AddDays(-3)])] });
        var stalled = GoalStatePolicy.Evaluate(all with { LifecycleState = "active", Milestones = [], SpendShare = null,
            GoalCards = [Card("AGT-1", TaskStates.Ready, claimed: [Now.AddDays(-3)])] });

        Assert.Equal([GoalStateRules.Paused, GoalStateRules.WaitingForOwner, GoalStateRules.AtRisk, GoalStateRules.Stalled],
            paused.Reasons.Select(reason => reason.Rule));
        Assert.Equal(GoalSteeringStates.Paused, paused.State);
        Assert.Equal("continues when the owner resumes the Outcome", paused.ContinuesWhen);
        Assert.Equal(GoalSteeringStates.WaitingForOwner, waiting.State);
        Assert.Equal([GoalStateRules.WaitingForOwner, GoalStateRules.AtRisk, GoalStateRules.Stalled],
            waiting.Reasons.Select(reason => reason.Rule));
        Assert.Equal(GoalSteeringStates.AtRisk, risk.State);
        Assert.Equal("continues when Stage test is moved or reached", risk.ContinuesWhen);
        Assert.Equal([GoalStateRules.AtRisk, GoalStateRules.Stalled], risk.Reasons.Select(reason => reason.Rule));
        Assert.Equal(GoalSteeringStates.Stalled, stalled.State);
    }

    [Theory]
    [InlineData(GoalSteeringStates.WaitingForOwner, -30)]
    [InlineData(GoalSteeringStates.AtRisk, null)]
    [InlineData(GoalSteeringStates.Stalled, -26)]
    [InlineData(GoalSteeringStates.Running, -90)]
    [InlineData(GoalSteeringStates.Paused, -90)]
    public void Each_state_has_its_own_start(string state, int? hours)
    {
        // A time after now, for example of a host whose clock is ahead, is no progress.
        var facts = Facts(cards: [Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-50), Now.AddHours(1)], integrated: [Now.AddHours(-26)])],
            lastTeamLeadRun: Now.AddHours(-40));

        Assert.Equal(hours is { } offset ? Now.AddHours(offset) : null,
            GoalStatePolicy.Since(state, facts, Now.AddHours(-90), Now.AddHours(-30)));
    }

    [Fact]
    public void A_stall_starts_with_the_latest_of_progress_team_lead_run_and_state_change()
    {
        var old = Card("AGT-1", TaskStates.Progress, claimed: [Now.AddHours(-50)]);
        DateTime? Stalled(GoalStateFacts facts, DateTime? changed) => GoalStatePolicy.Since(GoalSteeringStates.Stalled, facts, changed, null);

        Assert.Equal(Now.AddHours(-30), Stalled(Facts(cards: [old], lastTeamLeadRun: Now.AddHours(-30)), Now.AddHours(-90)));
        Assert.Equal(Now.AddHours(-25), Stalled(Facts(cards: [old]), Now.AddHours(-25)));
        Assert.Null(Stalled(Facts(), null));
    }

    [Fact]
    public void The_forecast_uses_the_goal_median_with_five_accepted_goal_cards()
    {
        // Goal lead times 1, 2, 3, 4 and 5 days give a median of 3 days; the project median of 10 days is ignored.
        var goalCards = Enumerable.Range(1, 5)
            .Select(days => Accepted($"AGT-{days}", TimeSpan.FromDays(days), Now.AddDays(-days), "M1"))
            .Append(Card("AGT-10", TaskStates.Ready, "M1")).ToArray();

        var forecast = GoalStatePolicy.Evaluate(Facts(cards: goalCards,
            project: [Accepted("AGT-90", TimeSpan.FromDays(10), Now.AddDays(-1))],
            milestones: [Milestone("M1", "Stage test", "2027-01-31")])).Forecast!;

        Assert.Equal((GoalForecastMedianSources.Goal, 5, 72d, 1, "2026-12-24", false),
            (forecast.MedianSource, forecast.AcceptedGoalCards, forecast.MedianLeadTimeHours, forecast.OpenCards,
                forecast.ForecastDate, forecast.Late));
    }

    [Fact]
    public void The_forecast_uses_the_project_median_below_five_accepted_goal_cards()
    {
        var goalCards = Enumerable.Range(1, 4)
            .Select(days => Accepted($"AGT-{days}", TimeSpan.FromDays(days), Now.AddDays(-days), "M1"))
            .Append(Card("AGT-10", TaskStates.Ready, "M1")).ToArray();
        var project = new[]
        {
            Accepted("AGT-90", TimeSpan.FromDays(10), Now.AddDays(-1)),
            Accepted("AGT-91", TimeSpan.FromDays(6), Now.AddDays(-2)),
        };

        var forecast = GoalStatePolicy.Evaluate(Facts(cards: goalCards, project: project,
            milestones: [Milestone("M1", "Stage test", "2027-01-31")])).Forecast!;

        Assert.Equal((GoalForecastMedianSources.Project, 4, 192d, "2026-12-29"),
            (forecast.MedianSource, forecast.AcceptedGoalCards, forecast.MedianLeadTimeHours, forecast.ForecastDate));
    }

    [Fact]
    public void The_median_reads_only_the_last_ten_accepted_cards()
    {
        // Ten recent one-day cards and five older thirty-day cards: only the recent ten count.
        var recent = Enumerable.Range(1, 10).Select(index => Accepted($"AGT-{index}", TimeSpan.FromDays(1), Now.AddHours(-index), "M1"));
        var older = Enumerable.Range(11, 5).Select(index => Accepted($"AGT-{index}", TimeSpan.FromDays(30), Now.AddDays(-index), "M1"));

        var forecast = GoalStatePolicy.Evaluate(Facts(cards: [.. recent, .. older, Card("AGT-99", TaskStates.Ready, "M1")],
            milestones: [Milestone("M1", "Stage test", "2027-01-31")])).Forecast!;

        Assert.Equal((10, 24d), (forecast.AcceptedGoalCards, forecast.MedianLeadTimeHours));
    }

    [Fact]
    public void Without_any_lead_time_an_open_milestone_has_no_forecast_and_is_late_only_once_overdue()
    {
        var open = Card("AGT-1", TaskStates.Ready, "M1", claimed: [Now.AddHours(-1)]);
        var future = GoalStatePolicy.Evaluate(Facts(cards: [open], milestones: [Milestone("M1", "Stage test", "2027-01-31")]));
        var overdue = GoalStatePolicy.Evaluate(Facts(cards: [open], milestones: [Milestone("M1", "Stage test", "2026-12-20")]));

        Assert.Equal((null, GoalForecastMedianSources.None, false), (future.Forecast!.ForecastDate, future.Forecast.MedianSource, future.Forecast.Late));
        Assert.Equal(GoalStateRules.Running, future.Rule);
        Assert.True(overdue.Forecast!.Late);
        Assert.Equal(GoalStateRules.AtRisk, overdue.Rule);
        Assert.Contains("Milestone M1 (Stage test) was due 2026-12-20 and is not reached.", overdue.Reasons[0].Facts);
    }

    [Fact]
    public void The_forecast_skips_reached_milestones_and_counts_only_open_cards_of_the_next_one()
    {
        var forecast = GoalStatePolicy.Forecast(Facts(
            cards: [Card("AGT-1", TaskStates.Ready, "M2"), Card("AGT-2", TaskStates.Ready, "M1"),
                Card("AGT-3", TaskStates.Archive, "M2"), Accepted("AGT-4", TimeSpan.FromDays(1), Now.AddDays(-1), "M2")],
            milestones: [Milestone("M1", "Done already", "2026-12-01", "reached"), Milestone("M2", "Next", "2027-02-01")]))!;

        Assert.Equal(("M2", 1), (forecast.MilestoneId, forecast.OpenCards));
    }

    [Theory]
    [InlineData("outcome", "proposed")]
    [InlineData("outcome", "achieved")]
    [InlineData("guardrail", "healthy")]
    public void Only_active_or_paused_Outcomes_have_a_computed_state(string type, string state)
    {
        var result = GoalStatePolicy.Evaluate(Facts(type: type, state: state));

        Assert.Equal(GoalStateResult.None, result);
    }

    [Fact]
    public void The_options_hold_the_decided_thresholds()
    {
        Assert.Equal((TimeSpan.FromHours(24), 0.8), (GoalStateOptions.Default.StallAfter, GoalStateOptions.Default.BudgetAskShare));
    }

    private static GoalStateFacts Facts(string type = GoalContracts.Outcome, string state = "active", string? pausedUntil = null,
        GoalCardFacts[]? cards = null, GoalCardFacts[]? project = null, GoalOpenDecisionFacts[]? decisions = null,
        GoalMilestone[]? milestones = null, DateTime? lastTeamLeadRun = null, double? spendShare = null) =>
        new(type, state, pausedUntil, cards ?? [], project ?? [], decisions ?? [], milestones ?? [], lastTeamLeadRun,
            spendShare, Now);

    private static GoalCardFacts Card(string key, string lane, string? milestone = null, DateTime[]? claimed = null,
        DateTime[]? accepted = null, DateTime[]? integrated = null) =>
        new(key, lane, milestone, claimed ?? [], accepted ?? [], integrated ?? []);

    private static GoalCardFacts Accepted(string key, TimeSpan lead, DateTime at, string? milestone = null) =>
        Card(key, TaskStates.Completed, milestone, claimed: [at - lead], accepted: [at]);

    private static GoalMilestone Milestone(string id, string title, string due, string state = "planned") =>
        new(id, title, due, [], state, []);
}
