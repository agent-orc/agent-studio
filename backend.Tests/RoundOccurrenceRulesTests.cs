using AgentStudio.MorningRound;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every rule gets its time as an argument.
/// <summary>AGT-5544: when a round starts, who is due, and what a session makes of its member.</summary>
public sealed class RoundOccurrenceRulesTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly DateOnly Tuesday = new(2026, 11, 10);
    private static readonly DateTime SevenInBerlin = Utc(2026, 11, 10, 6);
    private static readonly StoredRoundSettings On = new(true, RoundDays.Working, "07:00", DateTime.UnixEpoch);

    private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void The_run_of_a_day_starts_once_and_at_its_time()
    {
        Assert.Null(RoundRunPolicy.Due(On, [], SevenInBerlin.AddSeconds(-1), Berlin));
        Assert.Equal((Tuesday, SevenInBerlin), RoundRunPolicy.Due(On, [], SevenInBerlin.AddMinutes(3), Berlin));
        var ran = Run() with { FinishedAtUtc = SevenInBerlin.AddMinutes(10) };
        Assert.Null(RoundRunPolicy.Due(On, [ran], SevenInBerlin.AddHours(1), Berlin));
        // Another start time on the same day is no second round.
        Assert.Null(RoundRunPolicy.Due(On with { Start = "08:00" }, [ran], SevenInBerlin.AddHours(2), Berlin));
        Assert.Null(RoundRunPolicy.Due(On with { Enabled = false }, [], SevenInBerlin, Berlin));
        // Switched on in the afternoon, the round starts the next morning.
        Assert.Null(RoundRunPolicy.Due(On with { ChangedAtUtc = SevenInBerlin.AddHours(6) }, [], SevenInBerlin.AddHours(7), Berlin));
    }

    [Fact]
    public void A_run_of_a_person_holds_the_daily_one_back_until_it_ends()
    {
        var manual = Run() with { Id = "manual-1", StartedAtUtc = SevenInBerlin.AddMinutes(-5), StartedBy = RoundStartedBy.Person("owner") };
        Assert.Null(RoundRunPolicy.Due(On, [manual], SevenInBerlin, Berlin));
        var ended = manual with { FinishedAtUtc = SevenInBerlin.AddMinutes(8) };
        Assert.Equal((Tuesday, SevenInBerlin.AddMinutes(8)), RoundRunPolicy.Due(On, [ended], SevenInBerlin.AddMinutes(9), Berlin));
    }

    [Fact]
    public void Saturday_and_Sunday_run_only_with_all_days()
    {
        var friday = Utc(2026, 11, 13, 6);
        foreach (var weekend in new[] { friday.AddDays(1), friday.AddDays(2) })
        {
            Assert.Null(RoundRunPolicy.Due(On, [], weekend, Berlin));
            Assert.NotNull(RoundRunPolicy.Due(On with { Days = RoundDays.All }, [], weekend, Berlin));
        }
        Assert.Equal(friday.AddDays(3), RoundRunPolicy.NextStart(On, friday, Berlin));
        Assert.Equal(friday.AddDays(1), RoundRunPolicy.NextStart(On with { Days = RoundDays.All }, friday, Berlin));
        Assert.Null(RoundRunPolicy.NextStart(On with { Enabled = false }, friday, Berlin));
    }

    [Fact]
    public void The_start_keeps_its_local_time_over_a_time_change()
    {
        var all = On with { Days = RoundDays.All };
        // Berlin leaves summer time on 25 October 2026 and enters it on 28 March 2027.
        Assert.Equal(Utc(2026, 10, 24, 5), RoundRunPolicy.NextStart(all, Utc(2026, 10, 24, 0), Berlin));
        Assert.Equal(Utc(2026, 10, 25, 6), RoundRunPolicy.NextStart(all, Utc(2026, 10, 24, 5), Berlin));
        Assert.Equal(Utc(2027, 3, 28, 5), RoundRunPolicy.NextStart(all, Utc(2027, 3, 27, 6), Berlin));
        // The day keeps one run although it has 25 hours.
        var run = Run() with { Id = RoundRunPolicy.DailyId(new(2026, 10, 25)), Date = new(2026, 10, 25), FinishedAtUtc = Utc(2026, 10, 25, 6, 10) };
        Assert.Null(RoundRunPolicy.Due(all, [run], Utc(2026, 10, 25, 22, 59), Berlin));
        // A clock that skips the start hour starts at the first time after the gap.
        Assert.Equal(Utc(2027, 3, 28, 1), RoundOccurrence.StartAt(new(2027, 3, 28), new TimeOnly(2, 0), Berlin));
    }

    [Fact]
    public void The_chief_of_staff_starts_after_the_others_or_twenty_minutes_later()
    {
        var run = Run();
        Assert.Null(Chief(RoundRunPolicy.WithChiefDue(run, SevenInBerlin.AddMinutes(19))).DueAtUtc);
        Assert.Equal(SevenInBerlin.AddMinutes(20), Chief(RoundRunPolicy.WithChiefDue(run, SevenInBerlin.AddMinutes(20))).DueAtUtc);

        var quality = run.Members[1] with { State = RoundRunMemberStates.Written, FinishedAtUtc = SevenInBerlin.AddMinutes(4) };
        Assert.Equal(SevenInBerlin.AddMinutes(4), Chief(RoundRunPolicy.WithChiefDue(RoundRunPolicy.Replace(run, quality), SevenInBerlin.AddMinutes(5))).DueAtUtc);

        static StoredRoundMember Chief(StoredRoundRun run) => run.Members[0];
    }

    [Fact]
    public void A_member_without_a_session_fails_with_no_host_after_twenty_minutes()
    {
        var member = Run().Members[1];
        Assert.True(RoundRunPolicy.MayStart(member, SevenInBerlin.AddMinutes(19)));
        Assert.Same(member, RoundRunPolicy.Read(member, null, false, SevenInBerlin.AddMinutes(19)));
        Assert.False(RoundRunPolicy.MayStart(member, SevenInBerlin.AddMinutes(20)));
        var failed = RoundRunPolicy.Read(member, null, false, SevenInBerlin.AddMinutes(20));
        Assert.Equal((RoundRunMemberStates.Failed, RoundOccurrence.NoHost), (failed.State, failed.Reason));
    }

    [Fact]
    public void News_is_a_fact_with_another_value_than_in_the_last_text()
    {
        Dictionary<string, string> Values(string open) => new() { ["bugs.open"] = open };
        var last = new RoundPast(Tuesday, Values("4"));
        Assert.False(RoundRunPolicy.HasNews(Values("4"), last));
        Assert.True(RoundRunPolicy.HasNews(Values("5"), last));
        Assert.True(RoundRunPolicy.HasNews(new Dictionary<string, string>(), last));
        Assert.True(RoundRunPolicy.HasNews(Values("4"), null));
    }

    [Fact]
    public void A_later_failed_run_does_not_hide_the_last_text()
    {
        var written = Run() with { FinishedAtUtc = SevenInBerlin.AddMinutes(9), Members = [Run().Members[1] with
            { State = RoundRunMemberStates.Written, Values = new Dictionary<string, string> { ["bugs.open"] = "4" } }] };
        var failed = Run() with { Id = "manual-1", StartedAtUtc = SevenInBerlin.AddHours(1), Members = [Run().Members[1].Fail(RoundOccurrence.NoHost, SevenInBerlin)] };
        Assert.Equal("4", RoundRunPolicy.LastText([failed, written], "quality-1", _ => true)!.Values["bugs.open"]);
    }

    [Theory]
    [InlineData("round:PROJ-9:2026-11-10:daily-2026-11-10", true, false)]
    [InlineData("round:PROJ-9:2026-11-10:manual-1:over", true, true)]
    [InlineData("round:PROJ-9:2026-11-10:manual-1:objection", true, false, RoundSteps.Objection)]
    [InlineData("round:PROJ-9:2026-11-10:manual-1:over:proof", true, true, RoundSteps.Proof)]
    [InlineData("round:PROJ-9:2026-11-10:manual-1:later", false, false)]
    [InlineData("round:PROJ-9:10.11.2026:manual-1", false, false)]
    [InlineData("goal:PROJ-9:AGT-G1", false, false)]
    [InlineData(null, false, false)]
    public void The_reference_of_a_session_is_read_back(string? text, bool valid, bool overLimit, string? step = null)
    {
        var reference = RoundReference.Parse(text);
        Assert.Equal(valid, reference is not null);
        if (reference is not null) Assert.Equal((text, "PROJ-9", overLimit, step),
            (reference.ToString(), reference.ProjectId, reference.OverLimit, reference.Step));
    }

    [Fact]
    public void Everybody_with_a_text_is_asked_once_and_the_quality_lead_again_when_all_have_none()
    {
        var facts = new RoundObjectionFacts(true, ["chief-1", "quality-1"]);
        var asked = RoundRunPolicy.WithObjections(Texts(), facts, SevenInBerlin.AddMinutes(10));
        Assert.Equal([("chief-1", RoundSteps.Objection), ("quality-1", RoundSteps.Objection)], asked.ObjectionSessions!.Select(row => (row.InstanceId, row.Step!)));
        Assert.False(RoundRunPolicy.IsDone(asked));
        Assert.Same(asked, RoundRunPolicy.WithObjections(asked, facts, SevenInBerlin.AddMinutes(11)));

        Assert.Equal(new(RoundObjectionStates.Raised), After(RoundRunMemberStates.None, RoundRunMemberStates.Objected).Objections);
        var second = After(RoundRunMemberStates.None, RoundRunMemberStates.None);
        Assert.Equal((3, "quality-1", RoundSteps.Proof, null), (second.ObjectionSessions!.Count, second.ObjectionSessions[2].InstanceId,
            second.ObjectionSessions[2].Step, second.Objections));
        // The second look changes only its own session.
        var ended = RoundRunPolicy.Replace(second, second.ObjectionSessions[2] with { State = RoundRunMemberStates.Failed, Reason = "no-host" });
        Assert.Equal(RoundRunMemberStates.None, ended.ObjectionSessions![1].State);
        Assert.Equal(new(RoundObjectionStates.None), RoundRunPolicy.WithObjections(ended, facts, SevenInBerlin.AddMinutes(20)).Objections);

        // One member could not answer: only the second look can still say that nobody objects.
        var partly = After(RoundRunMemberStates.Failed, RoundRunMemberStates.None);
        Assert.Null(partly.Objections);
        Assert.Equal(new(RoundObjectionStates.Failed, "no-host"), End(partly, RoundRunMemberStates.Failed));
        Assert.Equal(new(RoundObjectionStates.None), End(partly, RoundRunMemberStates.None));

        StoredRoundRun After(string chief, string quality) => RoundRunPolicy.WithObjections(asked with { ObjectionSessions =
            [asked.ObjectionSessions![0] with { State = chief, Reason = "no-host" }, asked.ObjectionSessions[1] with { State = quality }] }, facts, SevenInBerlin.AddMinutes(12));
        RoundObjections? End(StoredRoundRun run, string proof) => RoundRunPolicy.WithObjections(
            RoundRunPolicy.Replace(run, run.ObjectionSessions![2] with { State = proof, Reason = "no-host" }), facts, SevenInBerlin.AddMinutes(20)).Objections;
    }

    [Fact]
    public void Nobody_is_asked_without_a_reason_to_or_the_means()
    {
        string[] both = ["chief-1", "quality-1"];
        Assert.Null(Ask(new(true, ["quality-1"])).ObjectionSessions);
        Assert.Null(RoundRunPolicy.WithObjections(Texts() with { Members = [Texts().Members[1]] }, new(true, both), SevenInBerlin).ObjectionSessions);
        Assert.Null(RoundRunPolicy.WithObjections(Run(), new(true, both), SevenInBerlin).ObjectionSessions);
        Assert.Null(Ask(new(true, both)).Objections);
        Assert.Equal(new(RoundObjectionStates.Skipped, RoundOccurrence.SwitchedOff), Ask(new(false, both)).Objections);
        Assert.Equal(new(RoundObjectionStates.Skipped, RoundOccurrence.TimeOver), Ask(new(true, both), 34).Objections);
        Assert.True(RoundRunPolicy.IsDone(Ask(new(true, both), 34)));

        static StoredRoundRun Ask(RoundObjectionFacts facts, int minutes = 33) => RoundRunPolicy.WithObjections(Texts(), facts, SevenInBerlin.AddMinutes(minutes));
    }

    [Theory]
    [InlineData(13_499, true)]
    [InlineData(13_500, false)]
    [InlineData(16_999, false)]
    public void The_chief_alone_needs_only_a_report_when_there_is_no_other_text(long left, bool confirm)
    {
        var chief = new RoundMemberBudget("c", RoundTeam.ChiefOfStaff, left);
        var plan = RoundRunPolicy.Plan([chief]);
        Assert.Equal(13_500, plan.EstimatedTokens);
        Assert.Equal(confirm, plan.RequiresConfirmation);
    }

    [Theory]
    [InlineData(17_000, true)]
    [InlineData(20_499, true)]
    [InlineData(20_500, false)]
    public void Only_the_quality_lead_needs_tokens_for_a_second_look_when_objections_are_possible(long left, bool confirm)
    {
        var quality = new RoundMemberBudget("q", RoundTeam.QualityLead, left);
        var chief = new RoundMemberBudget("c", RoundTeam.ChiefOfStaff, 17_000);
        var plan = RoundRunPolicy.Plan([chief, quality]);
        Assert.Equal(confirm, plan.RequiresConfirmation);
        Assert.Equal(37_500, plan.EstimatedTokens);
        Assert.Equal([17_000L, 20_500L], plan.MemberBudgets.Select(member => member.EstimatedTokens));
        Assert.Equal(17_000 + left, plan.TokensLeft);
    }

    [Fact]
    public void The_quality_lead_without_the_chief_needs_only_a_report()
    {
        var quality = new RoundMemberBudget("q", RoundTeam.QualityLead, 13_500);
        var plan = RoundRunPolicy.Plan([quality]);
        Assert.False(plan.RequiresConfirmation);
        Assert.Equal(13_500, plan.EstimatedTokens);
    }

    private static StoredRoundRun Texts() => Run() with { Members = Run().Members.Select(member => member with { State = RoundRunMemberStates.Written }).ToArray() };

    [Fact]
    public void Settings_need_all_three_known_fields()
    {
        Assert.Equal(new(true, "all", "06:00", SevenInBerlin), RoundRunPolicy.Settings(new(true, "all", "06:00"), SevenInBerlin));
        foreach (var wrong in new RoundSettingsInput?[] { null, new(null, "all", "06:00"), new(true, "weekend", "06:00"), new(true, "all", "09:00"), new(true, "all", null) })
            Assert.Null(RoundRunPolicy.Settings(wrong, SevenInBerlin));
        Assert.False(StoredRoundSettings.Default.Enabled);
    }

    private static StoredRoundRun Run() => new(RoundRunPolicy.DailyId(Tuesday), Tuesday, SevenInBerlin, null, RoundStartedBy.Schedule, false,
    [
        new("chief-1", RoundTeam.ChiefOfStaff, null),
        new("quality-1", RoundTeam.QualityLead, SevenInBerlin),
    ]);
}
