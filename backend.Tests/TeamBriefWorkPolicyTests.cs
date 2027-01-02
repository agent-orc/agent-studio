using AgentStudio.Milestones;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every decision gets its time as an argument.
/// <summary>AGT-5418: the decisions of the Work tab over plain facts.</summary>
public sealed class TeamBriefWorkPolicyTests
{
    /// <summary>A Monday; the product manager looks every Thursday at 07:00.</summary>
    private static readonly DateTime Now = new(2026, 11, 9, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Thursday = new(2026, 11, 12, 7, 0, 0, DateTimeKind.Utc);
    private const string Goal = "goal:PROJ-1:ALPHA-G1";

    [Theory]
    [InlineData(MilestoneStates.Proposed, TeamBriefOutcomes.WaitsForYou)]
    [InlineData(MilestoneStates.Confirmed, TeamBriefOutcomes.Accepted)]
    [InlineData(MilestoneStates.Rejected, TeamBriefOutcomes.Rejected)]
    public void A_milestone_says_what_was_decided(string state, string expected)
        => Assert.Equal(expected, TeamBriefWorkPolicy.MilestoneOutcome(state));

    [Theory]
    [InlineData("", TeamBriefOutcomes.NothingToDo)]
    [InlineData("duplicate", TeamBriefOutcomes.NothingToDo)]
    [InlineData("open", TeamBriefOutcomes.WaitsForYou)]
    [InlineData("draft", TeamBriefOutcomes.WaitsForYou)]
    [InlineData("accepted,deferred", TeamBriefOutcomes.WaitsForYou)]
    [InlineData("rejected,accepted", TeamBriefOutcomes.Accepted)]
    [InlineData("changed", TeamBriefOutcomes.Accepted)]
    [InlineData("resolved", TeamBriefOutcomes.Accepted)]
    [InlineData("rejected", TeamBriefOutcomes.Rejected)]
    public void An_open_proposal_counts_before_an_accepted_and_that_before_a_rejected_one(string states, string expected)
        => Assert.Equal(expected, TeamBriefWorkPolicy.ProposalOutcome(states.Split(',', StringSplitOptions.RemoveEmptyEntries)));

    [Theory]
    [InlineData("base-rhythm", false, 7, TeamBriefSessionKinds.WeeklyLook)]
    [InlineData("base-rhythm", false, 1, TeamBriefSessionKinds.RegularLook)]
    [InlineData("self-set", false, 7, TeamBriefSessionKinds.RegularLook)]
    [InlineData(null, false, 7, TeamBriefSessionKinds.RegularLook)]
    [InlineData(GoalOccurrence.Daily, false, 7, TeamBriefSessionKinds.GoalCheck)]
    [InlineData(GoalOccurrence.Event, false, 7, TeamBriefSessionKinds.GoalCheck)]
    [InlineData(TeamMemberSchedulingService.ManualRunTrigger, false, 7, TeamBriefSessionKinds.Asked)]
    [InlineData(TeamMemberSchedulingService.ManualRunTrigger, true, 7, TeamBriefSessionKinds.SecondTry)]
    public void A_session_has_one_kind(string? cause, bool retry, int days, string expected)
        => Assert.Equal(expected, TeamBriefWorkPolicy.Kind(cause, retry, TimeSpan.FromDays(days)));

    [Fact]
    public void The_next_try_is_the_first_planned_session_about_the_same_subject()
    {
        TeamMemberPlannedSession[] planned = [new(Now.AddHours(1), "base-rhythm", null, false),
            new(Now.AddHours(5), GoalOccurrence.Daily, Goal, false), new(Now.AddHours(3), GoalOccurrence.Daily, Goal, false)];
        var goalCheck = Receipt(TeamMemberOccurrenceStates.Completed, GoalOccurrence.Daily, Goal);
        DateTime? Next(string? goal, params TeamMemberOccurrenceReceipt[] sessions)
            => TeamBriefWorkPolicy.NextTry(Now, goal, sessions, planned);

        Assert.Equal(Now.AddHours(3), Next(Goal));
        Assert.Equal(Now.AddHours(1), Next(null));
        Assert.Null(Next("goal:PROJ-1:ALPHA-G2"));
        // Only a later success about the same goal was the next try already.
        Assert.Null(Next(Goal, goalCheck with { FinishedAtUtc = Now.AddMinutes(1) }));
        Assert.Equal(Now.AddHours(1), Next(null, goalCheck with { FinishedAtUtc = Now.AddMinutes(1) }));
        // A text for the morning round is no second try of the regular look.
        Assert.Equal(Now.AddHours(1), Next(null, Receipt(TeamMemberOccurrenceStates.Completed, RoundOccurrence.Daily, "round:PROJ-1:2026-11-10:daily-2026-11-10") with { FinishedAtUtc = Now.AddMinutes(1) }));
        Assert.Equal(Now.AddHours(3), Next(Goal, goalCheck with { FinishedAtUtc = Now.AddMinutes(-1) }));
        Assert.Equal(Now.AddHours(3), Next(Goal, goalCheck with { State = TeamMemberOccurrenceStates.Failed, FinishedAtUtc = Now.AddMinutes(1) }));
    }

    [Fact]
    public void Planned_sessions_follow_the_rhythm_until_the_end_of_the_window()
    {
        var member = Member();
        Assert.Equal([new(Thursday, "base-rhythm", null, false)], Planned(member));
        Assert.Equal([Thursday, Thursday.AddDays(7)], Planned(member, days: 14).Select(session => session.AtUtc));
        Assert.Empty(Planned(member, days: 1));
        Assert.Empty(Planned(member with { State = TeamMemberStates.Paused }));
    }

    [Fact]
    public void Sessions_that_are_due_and_did_not_start_are_one_second_try_per_subject()
    {
        var waiting = Receipt(TeamMemberOccurrenceStates.Waiting, GoalOccurrence.Daily, Goal);
        TeamMemberPlannedSession[] Due(params TeamMemberOccurrenceReceipt[] receipts)
            => Planned(Member(), receipts: receipts).Where(session => session.AtUtc <= Now).ToArray();

        Assert.Equal([new(Now.AddHours(-1), GoalOccurrence.Daily, Goal, true)],
            Due(waiting with { Key = "old", WindowEndUtc = Now.AddDays(-1) }, waiting));
        Assert.Empty(Due(waiting with { WindowEndUtc = Now.AddDays(-8) }));
        Assert.Empty(Due(waiting with { DescriptorRevision = "another" }));
        Assert.Empty(Due(waiting with { State = TeamMemberOccurrenceStates.Failed }));
        var asked = Assert.Single(Due(Receipt(TeamMemberOccurrenceStates.Waiting, null, "run-now") with
            { TriggerKinds = [TeamMemberSchedulingService.ManualRunTrigger] }));
        Assert.Equal((TeamMemberSchedulingService.ManualRunTrigger, null, true), (asked.Cause, asked.Target, asked.Retry));
    }

    [Fact]
    public void A_time_the_member_chose_comes_before_its_rhythm()
    {
        var chosen = Now.AddDays(1);
        var last = Receipt(TeamMemberOccurrenceStates.Completed, "base-rhythm", "cadence") with
            { FinishedAtUtc = Now.AddHours(-1), RequestedWakeAtUtc = chosen };

        Assert.Equal([chosen, Thursday], Planned(Member(), receipts: last).Select(session => session.AtUtc));
        Assert.Equal([Thursday], Planned(Member(), receipts: last with { RequestedWakeAtUtc = Thursday.AddDays(1) }).Select(session => session.AtUtc));
    }

    [Fact]
    public void The_daily_goal_session_keeps_its_local_hour_and_skips_a_day_without_it()
    {
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        Assert.Equal(new DateTime(2026, 7, 1, 6, 0, 0, DateTimeKind.Utc), GoalOccurrence.DailyAt(new DateTime(2026, 7, 1, 15, 0, 0), berlin));
        Assert.Equal(new DateTime(2026, 12, 1, 7, 0, 0, DateTimeKind.Utc), GoalOccurrence.DailyAt(new DateTime(2026, 12, 1), berlin));
        var jump = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 8, 0, 0), 3, 1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 8, 0, 0), 10, 1));
        var zone = TimeZoneInfo.CreateCustomTimeZone("skips-eight", TimeSpan.Zero, "skips-eight", "standard", "summer", [jump]);
        Assert.Null(GoalOccurrence.DailyAt(new DateTime(2026, 3, 1), zone));
    }

    [Theory]
    [InlineData("team-member-session-timeout", "The session took too long.")]
    [InlineData("team-member-lease-expired", "The host did not report a result in time.")]
    [InlineData(TeamMemberAnswerFormat.Refused, "The answer had the wrong format.")]
    [InlineData("model-call-failed", "The call to the model failed.")]
    [InlineData("a-code-nobody-knows", "The session ended with an error.")]
    [InlineData(null, "The session ended with an error.")]
    public void A_reason_is_a_sentence_and_never_a_code(string? code, string sentence)
        => Assert.Equal(sentence, TeamBriefWorkPolicy.FailureReason(code));

    private static IReadOnlyList<TeamMemberPlannedSession> Planned(TeamMemberActivationV1 member, int days = 7,
        params TeamMemberOccurrenceReceipt[] receipts)
        => TeamMemberSchedulingService.PlannedSessions(member, receipts, Now, Now.AddDays(days), TimeZoneInfo.Utc);

    private static TeamMemberActivationV1 Member()
    {
        var descriptor = new TeamMemberCatalogue().Find("product-manager")!.Descriptor;
        return new TeamMemberActivationV1(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1,
            descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor,
            new TeamMemberActivationSettingsV1(null, null, null), descriptor.Attributes, descriptor.Budget,
            descriptor.Scope, descriptor.Operations, Now.AddDays(-14), "owner", Now.AddDays(-14),
            null, null, []) { RoleId = descriptor.Id };
    }

    private static TeamMemberOccurrenceReceipt Receipt(string state, string? cause, string reference)
        => new("run", "main", Member().TeamMemberId, Member().RoleId!, Member().DescriptorRevision, Now.AddHours(-1), Now.AddHours(-1),
            state, null, [reference], null) { WakeCause = cause };
}
