using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// AGT-5544: the sessions of the morning round have a limit per project and day beside the weekly allowance.
public sealed partial class TeamMemberSchedulingTests
{
    private static string RoundRef(string run, bool overLimit = false)
        => new RoundReference("PROJ-002", DateOnly.FromDateTime(Now), run, overLimit).ToString();

    private static TeamMemberOccurrenceReceipt? RoundSweep(TeamMemberSchedulingService store, DateTime at, TeamMemberActivationV1 member,
        string reference, TeamMemberAdmissionFacts? facts = null, DateTime? due = null)
        => store.Sweep("main", at, null, [member], Events(new TeamMemberTrigger(due ?? at, RoundOccurrence.Manual, reference)), _ => facts ?? Open, roundsOnly: true)
            .SingleOrDefault();

    [Fact]
    public void RoundOccurrence_uses_the_workspace_pool_and_not_the_weekly_allowance()
    {
        var member = Warden() with { ActivatedAt = Now, Allowance = Warden().Allowance with { TokensPerWeek = 1_000, SessionsPerWeek = 0 } };
        var store = new TeamMemberSchedulingService(_root);
        store.SetBudget("main", 5_000, 2, 1_000);
        var before = store.Budget("main", Now, null, [member]);
        var first = RoundSweep(store, Now, member, RoundRef("a"))!;
        Assert.Equal((TeamMemberOccurrenceStates.Admitted, RoundOccurrence.Manual), (first.State, first.WakeCause));
        Run(store, first, Now, 4_500, 500);

        var after = store.Budget("main", Now.AddMinutes(5), null, [member]);
        Assert.Equal(before.TeamMembers[member.TeamMemberId], after.TeamMembers[member.TeamMemberId]);
        Assert.Equal((before.UsedSessions, 5_000L), (after.UsedSessions, after.UsedTokens));
        var second = RoundSweep(store, Now.AddMinutes(5), member, RoundRef("b"))!;
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "team-member-pool-exhausted"), (second.State, second.Reason));
    }

    [Fact]
    public void RoundOccurrence_beyond_the_limit_of_the_day_ends_with_that_reason()
    {
        var member = Warden() with { ActivatedAt = Now };
        var store = new TeamMemberSchedulingService(_root);
        Run(store, RoundSweep(store, Now, member, RoundRef("a"))!, Now, 110_000, 0);
        var due = Now.AddMinutes(5);
        var held = RoundSweep(store, due, member, RoundRef("b"))!;
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, RoundOccurrence.LimitReason), (held.State, held.Reason));
        // A run that may pass the limit is not held, and neither is another day.
        Assert.Equal(TeamMemberOccurrenceStates.Admitted, RoundSweep(store, due, member, RoundRef("c", overLimit: true))!.State);

        var ended = Assert.Single(store.Sweep("main", due.AddMinutes(20), null, [], Events(), _ => Open, roundsOnly: true), row => row.Key == held.Key);
        Assert.Equal((TeamMemberOccurrenceStates.Failed, RoundOccurrence.LimitReason), (ended.State, ended.Reason));
    }

    [Fact]
    public void RoundOccurrence_waits_for_a_host_and_ends_without_one_after_twenty_minutes()
    {
        var member = Warden() with { ActivatedAt = Now };
        var store = new TeamMemberSchedulingService(_root);
        var busy = Open with { IdleHostIds = [] };
        var waiting = RoundSweep(store, Now, member, RoundRef("a"), busy)!;
        Assert.Equal((TeamMemberOccurrenceStates.Waiting, "runner-slot-unavailable"), (waiting.State, waiting.Reason));
        // An ordinary pass neither starts it, ends it nor counts it as the regular look.
        store.Sweep("main", Now.AddMinutes(25), null, [member], Events(), _ => Open);
        Assert.Equal(TeamMemberOccurrenceStates.Waiting, Assert.Single(store.Receipts("main"), row => row.Key == waiting.Key).State);

        var ended = Assert.Single(store.Sweep("main", Now.AddMinutes(25), null, [member], Events(), _ => Open, roundsOnly: true));
        Assert.Equal((waiting.Key, TeamMemberOccurrenceStates.Failed, RoundOccurrence.NoHost), (ended.Key, ended.State, ended.Reason));
        // Its start time has passed, so the same run starts no new session.
        Assert.Null(RoundSweep(store, Now.AddMinutes(26), member, RoundRef("a"), due: Now));
    }

    [Fact]
    public void RoundOccurrence_has_one_session_per_member_and_run()
    {
        var member = Warden() with { ActivatedAt = Now };
        var store = new TeamMemberSchedulingService(_root);
        Assert.NotNull(RoundSweep(store, Now, member, RoundRef("a")));
        // Neither a restart, a later look at the same run nor a new version of the member starts another one.
        store = new TeamMemberSchedulingService(_root);
        Assert.Null(RoundSweep(store, Now.AddMinutes(2), member, RoundRef("a"), due: Now));
        Assert.Null(RoundSweep(store, Now.AddMinutes(3), member with { DescriptorRevision = "9.9.9" }, RoundRef("a"), due: Now));
        Assert.Single(store.Receipts("main"));
    }
}
