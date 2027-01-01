using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// AGT-5416: a skipped session names the condition that stopped it.
public sealed partial class TeamMemberSchedulingTests
{
    [Fact]
    public void Repeated_skip_keeps_one_entry_and_another_code_adds_a_second_one()
    {
        var store = new TeamMemberSchedulingService(_root);
        var admitted = AdmitManual(store);
        var first = store.RecordClaimSkip(admitted, TeamMemberClaimSkip.NoModelRoute, Now.AddMinutes(1))!;
        store.RecordClaimSkip(admitted, TeamMemberClaimSkip.NoModelRoute, Now.AddMinutes(2));

        var repeated = Assert.Single(new TeamMemberSchedulingService(_root).Receipts("main"));
        Assert.Equal(new TeamMemberNoCallAttempt(Now.AddMinutes(1), "no-model-route"), Assert.Single(repeated.NoCalls));
        Assert.Equal((TeamMemberOccurrenceStates.Admitted, Now.AddMinutes(2)), (repeated.State, repeated.LastNoCallAtUtc));
        Assert.Equal(admitted.HostId, first.HostId);

        store.RecordClaimSkip(admitted, TeamMemberClaimSkip.MemberNotOnboarded, Now.AddMinutes(3));
        Assert.Equal(["no-model-route", "member-not-onboarded"],
            Assert.Single(store.Receipts("main")).NoCalls.Select(attempt => attempt.Reason));
        var log = store.ReadLog("main", admitted.InstanceId, null, 10).Entries;
        Assert.Equal([("no-call", "member-not-onboarded"), ("no-call", "no-model-route")],
            log.Select(entry => (entry.Event.Kind, entry.Event.Reason)));
        Assert.True(store.VerifyLog("main", admitted.InstanceId).Valid);
    }

    [Fact]
    public void Session_without_a_model_route_fails_after_thirty_minutes_with_the_code_as_last_entry()
    {
        var store = new TeamMemberSchedulingService(_root);
        var admitted = AdmitManual(store);
        store.RecordClaimSkip(admitted, TeamMemberClaimSkip.NoModelRoute, Now.AddMinutes(1));

        Assert.Empty(store.Sweep("main", Now.AddMinutes(29), null, [Warden()], Events(), _ => Open));
        var failed = Assert.Single(store.Sweep("main", Now.AddMinutes(30), null, [Warden()], Events(), _ => Open));

        Assert.Equal((TeamMemberOccurrenceStates.Failed, "runner-lease-unclaimed"), (failed.State, failed.Reason));
        Assert.Equal("no-model-route", Assert.Single(failed.NoCalls).Reason);
    }

    [Fact]
    public void Session_no_host_looked_at_keeps_the_unclaimed_entry()
    {
        var store = new TeamMemberSchedulingService(_root);
        AdmitManual(store);
        var failed = Assert.Single(store.Sweep("main", Now.AddMinutes(30), null, [Warden()], Events(), _ => Open));
        Assert.Equal("runner-lease-unclaimed", Assert.Single(failed.NoCalls).Reason);
    }

    [Theory]
    [InlineData("member-not-running", true)]
    [InlineData("member-version-changed", true)]
    [InlineData("no-project-in-scope", true)]
    [InlineData("investigation-not-allowed", true)]
    [InlineData("goal-not-open", true)]
    [InlineData("goal-lead-changed", true)]
    [InlineData("member-not-onboarded", false)]
    [InlineData("no-model-route", false)]
    [InlineData("card-planning-not-supported", false)]
    [InlineData("fleet-diagnosis-not-supported", false)]
    [InlineData("design-walk-not-supported", false)]
    [InlineData("design-walk-material-missing", false)]
    [InlineData("goal-not-readable", false)]
    public void Only_a_final_condition_ends_the_session_and_frees_its_place(string code, bool ends)
    {
        var store = new TeamMemberSchedulingService(_root);
        store.SetBudget("main", null, 1);
        var admitted = AdmitManual(store);
        var stored = store.RecordClaimSkip(admitted, code, Now)!;
        Assert.Equal(ends ? (TeamMemberOccurrenceStates.Failed, code) : (TeamMemberOccurrenceStates.Admitted, null),
            (stored.State, stored.Reason));
        Assert.True(TeamMemberClaimSkip.IsCode(code));

        var other = Warden() with { TeamMemberId = "second-warden" };
        var next = Assert.Single(store.Sweep("main", Now, null, [Warden(), other],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [other.TeamMemberId] = [new(Now, TeamMemberSchedulingService.ManualRunTrigger, "run-now:next")],
            }, _ => Open));
        Assert.Equal(ends ? (TeamMemberOccurrenceStates.Admitted, null) : (TeamMemberOccurrenceStates.Waiting, "workspace-occurrences-full"),
            (next.State, next.Reason));
        // A host that still holds the earlier view cannot change an ended session.
        if (ends) Assert.Null(store.RecordClaimSkip(admitted, TeamMemberClaimSkip.NoModelRoute, Now));
    }

    [Theory]
    [InlineData(GoalOccurrence.Daily)]
    [InlineData(GoalOccurrence.Event)]
    public void New_goal_lead_starts_in_the_sweep_that_ends_the_former_leads_session(string cause)
    {
        var store = new TeamMemberSchedulingService(_root);
        var (former, lead) = Leads();
        var trigger = new TeamMemberTrigger(Now, cause, GoalRef);
        TeamMemberOccurrenceReceipt[] Sweep(DateTime at, TeamMemberActivationV1 member, params string[] formerKeys) =>
            store.Sweep("main", at, null, [former, lead], new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
                { [member.TeamMemberId] = [trigger] }, _ => Open with { IdleHostIds = [] },
                formerLeadSessions: formerKeys.ToHashSet()).ToArray();

        var waiting = Assert.Single(Sweep(Now, former));
        Assert.Equal(TeamMemberOccurrenceStates.Waiting, waiting.State);

        var changed = Sweep(Now.AddMinutes(1), lead, waiting.Key);
        var ended = Assert.Single(changed, row => row.TeamMemberId == former.TeamMemberId);
        Assert.Equal((TeamMemberOccurrenceStates.Failed, "goal-lead-changed", "goal-lead-changed"),
            (ended.State, ended.Reason, ended.NoCalls[^1].Reason));
        var started = Assert.Single(changed, row => row.TeamMemberId == lead.TeamMemberId);
        Assert.Equal((cause, GoalRef), (started.WakeCause, GoalOccurrence.Target(started)));

        // The goal goes back to the first lead before a newer event arrives.
        var back = Sweep(Now.AddMinutes(2), former, started.Key);
        var again = Assert.Single(back, row => row.TeamMemberId == former.TeamMemberId);
        Assert.Equal(TeamMemberOccurrenceStates.Waiting, again.State);
        Assert.NotEqual(ended.Key, again.Key);
    }

    [Fact]
    public void Running_session_of_the_former_goal_lead_is_not_stopped()
    {
        var store = new TeamMemberSchedulingService(_root);
        var (former, lead) = Leads();
        var admitted = Assert.Single(store.Sweep("main", Now, null, [former],
            Events(new TeamMemberTrigger(Now, GoalOccurrence.Event, GoalRef)), _ => Open));
        store.Claim("main", admitted.Key, admitted.HostId!, Now, "digest", "model");
        store.Sweep("main", Now.AddMinutes(1), null, [former, lead], Events(), _ => Open,
            formerLeadSessions: new HashSet<string> { admitted.Key });
        Assert.Equal(TeamMemberOccurrenceStates.Claimed, Assert.Single(store.Receipts("main")).State);
    }

    private static (TeamMemberActivationV1 Former, TeamMemberActivationV1 Lead) Leads()
    {
        var former = Warden() with { ActivatedAt = Now };
        return (former, former with { TeamMemberId = "second-warden" });
    }

    private static TeamMemberOccurrenceReceipt AdmitManual(TeamMemberSchedulingService store)
    {
        var admitted = Assert.Single(store.Sweep("main", Now, null, [Warden() with { ActivatedAt = Now }],
            Events(new TeamMemberTrigger(Now, TeamMemberSchedulingService.ManualRunTrigger, "run-now:skip")), _ => Open));
        Assert.Equal(TeamMemberOccurrenceStates.Admitted, admitted.State);
        return admitted;
    }
}
