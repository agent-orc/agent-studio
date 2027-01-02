using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// AGT-5407: goal sessions have their own daily limits beside the weekly allowance of the member.
public sealed partial class TeamMemberSchedulingTests
{
    private static readonly string GoalRef = GoalOccurrence.Reference("PROJ-002", "AGT-G9");

    [Fact]
    public void Seven_daily_goal_sessions_and_the_weekly_report_run_beside_a_two_session_allowance()
    {
        var monday = TeamMemberSchedulingService.WeekStart(Now);
        var lead = Warden() with
        {
            ActivatedAt = monday,
            Allowance = Warden().Allowance with { SessionsPerWeek = 2, InvestigationsPerWeek = 0 },
            Descriptor = Warden().Descriptor with { Cadence = Warden().Descriptor.Cadence with { Days = ["sunday"] } },
        };
        var store = new TeamMemberSchedulingService(_root);
        for (var day = 0; day < 7; day++)
        {
            var date = monday.AddDays(day);
            if (day == 6)
            {
                var report = Assert.Single(store.Sweep("main", date.AddHours(6.5), null, [lead], Events(), _ => Open));
                Assert.Equal((TeamMemberOccurrenceStates.Admitted, "base-rhythm"), (report.State, report.WakeCause));
                Run(store, report, date.AddHours(6.5), 2_000, 400);
            }
            var at = date.AddHours(8);
            var goal = Assert.Single(store.Sweep("main", at, null, [lead],
                Events(new TeamMemberTrigger(at, GoalOccurrence.Daily, GoalRef)), _ => Open));
            Assert.Equal((TeamMemberOccurrenceStates.Admitted, GoalOccurrence.Daily), (goal.State, goal.WakeCause));
            Run(store, goal, at, 3_000, 500);
        }

        var budget = new TeamMemberSchedulingService(_root).Budget("main", monday.AddDays(6).AddHours(9), null, [lead]);
        Assert.Equal((1, 2_400L), (budget.TeamMembers[lead.TeamMemberId].UsedSessions, budget.TeamMembers[lead.TeamMemberId].UsedTokens));
        Assert.Equal(1, budget.UsedSessions);
        Assert.Equal(2_400L + 7 * 3_500L, budget.UsedTokens);
        Assert.Equal(new TeamMemberBudgetGoal(TeamMemberActivationStore.InstanceKey("main", lead.TeamMemberId), lead.TeamMemberId, "PROJ-002", "AGT-G9", 7, 7 * 3_500L),
            Assert.Single(budget.Goals));
    }

    [Fact]
    public void Fifth_event_session_of_a_goal_waits_until_the_next_workspace_day()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var store = new TeamMemberSchedulingService(_root);
        var lead = Warden() with
        {
            ActivatedAt = Now.Date,
            Descriptor = Warden().Descriptor with { Cadence = Warden().Descriptor.Cadence with { Days = ["sunday"] } },
        };
        var day = Now.Date.AddDays(1);
        TeamMemberOccurrenceReceipt Event(DateTime at, DateTime trigger) => Assert.Single(store.Sweep("main", at, null, [lead],
            Events(new TeamMemberTrigger(trigger, GoalOccurrence.Event, GoalRef)), _ => Open, zone),
            row => row.WakeCause == GoalOccurrence.Event);
        for (var hour = 8; hour <= 14; hour += 2)
        {
            var at = day.AddHours(hour);
            var admitted = Event(at, at);
            Assert.Equal(TeamMemberOccurrenceStates.Admitted, admitted.State);
            Run(store, admitted, at, 1_000, 100);
        }

        var fifthAt = day.AddHours(16);
        var fifth = Event(fifthAt, fifthAt);
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, GoalOccurrence.LimitReason), (fifth.State, fifth.Reason));
        // 22:30 UTC is still the same calendar day in Berlin; 23:30 UTC is the next one.
        var sameDay = Event(day.AddHours(22.5), fifthAt);
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, GoalOccurrence.LimitReason), (sameDay.State, sameDay.Reason));
        var retried = Event(day.AddHours(23.5), fifthAt);
        Assert.Equal((fifth.Key, TeamMemberOccurrenceStates.Admitted), (retried.Key, retried.State));
    }

    [Fact]
    public void Goal_session_ignores_the_member_allowance_but_waits_for_an_exhausted_workspace_pool()
    {
        var lead = Warden() with { Allowance = Warden().Allowance with { TokensPerWeek = 1_000 } };
        var store = new TeamMemberSchedulingService(_root);
        store.SetBudget("main", 5_000, 2, 1_000);
        var manual = Assert.Single(store.Sweep("main", Now, null, [lead],
            Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "run-now:a")), _ => Open),
            row => row.TriggerRefs.Contains("run-now:a"));
        Run(store, manual, Now, 1_000, 0);

        var dailyAt = Now.AddHours(1);
        var daily = Assert.Single(store.Sweep("main", dailyAt, null, [lead],
            Events(new TeamMemberTrigger(dailyAt, GoalOccurrence.Daily, GoalRef)), _ => Open));
        Assert.Equal(TeamMemberOccurrenceStates.Admitted, daily.State);
        Run(store, daily, dailyAt, 3_500, 500);

        var eventAt = dailyAt.AddHours(2);
        var waiting = Assert.Single(store.Sweep("main", eventAt, null, [lead],
            Events(new TeamMemberTrigger(eventAt, GoalOccurrence.Event, GoalRef)), _ => Open));
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "team-member-pool-exhausted"), (waiting.State, waiting.Reason));
    }

    [Fact]
    public void Failed_run_without_tokens_uses_no_session_and_a_run_that_failed_after_input_does()
    {
        var lead = Warden();
        var store = new TeamMemberSchedulingService(_root);
        TeamMemberOccurrenceReceipt Fail(DateTime at, string trigger, string type, long input)
        {
            var row = Assert.Single(store.Sweep("main", at, null, [lead],
                Events(new TeamMemberTrigger(at, type, trigger)), _ => Open), r => r.TriggerRefs.Contains(trigger));
            var claim = store.Claim("main", row.Key, row.HostId!, at, "digest", "model")!;
            return store.Finish("main", row.Key, row.HostId!, claim.ClaimToken!, false, "model-call-failed",
                input, 0, null, finishedAt: at.AddMinutes(1))!;
        }
        Fail(Now, "run-now:a", TeamMemberSchedulingService.ManualRunTrigger, 0);
        Fail(Now.AddMinutes(5), GoalRef, GoalOccurrence.Event, 0);
        var budget = store.Budget("main", Now.AddMinutes(10), null, [lead]);
        Assert.Equal((0, 0), (budget.UsedSessions, budget.TeamMembers[lead.TeamMemberId].UsedSessions));
        Assert.Equal(0, Assert.Single(budget.Goals).Sessions);

        Fail(Now.AddHours(1), "run-now:b", TeamMemberSchedulingService.ManualRunTrigger, 5_000);
        budget = store.Budget("main", Now.AddHours(2), null, [lead]);
        Assert.Equal((1, 1), (budget.UsedSessions, budget.TeamMembers[lead.TeamMemberId].UsedSessions));
    }

    private static void Run(TeamMemberSchedulingService store, TeamMemberOccurrenceReceipt row, DateTime at, long input, long output)
    {
        var claim = store.Claim("main", row.Key, row.HostId!, at, "digest", "model")!;
        Assert.NotNull(store.Finish("main", row.Key, row.HostId!, claim.ClaimToken!, true, null, input, output, null,
            finishedAt: at.AddMinutes(1)));
    }
}
