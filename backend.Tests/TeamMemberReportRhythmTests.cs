using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every scheduling call receives an explicit time derived from the fixed activation.
public sealed class TeamMemberReportRhythmTests : IDisposable
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<TeamMemberTrigger>> NoEvents
        = new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "team-member-rhythm-" + Guid.NewGuid().ToString("N"));

    public static TheoryData<string, DayOfWeek, int, int> Roles()
    {
        var data = new TheoryData<string, DayOfWeek, int, int>();
        for (var day = 0; day < 7; day++)
        {
            data.Add("budget-steward", DayOfWeek.Sunday, 20, day);
            data.Add("documentation-editor", DayOfWeek.Wednesday, 7, day);
            data.Add("presenter", DayOfWeek.Monday, 0, day);
            data.Add("product-manager", DayOfWeek.Thursday, 7, day);
            data.Add("design-lead", DayOfWeek.Friday, 7, day);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void A_weekly_role_runs_once_on_its_named_day_whatever_weekday_it_was_activated_on(
        string role, DayOfWeek named, int hour, int activationOffset)
    {
        // Noon separates the due times before and after the activation on the named day itself.
        var activatedLocal = new DateTime(2026, 11, 9, 12, 0, 0).AddDays(activationOffset);
        var activation = Activate(role, Utc(activatedLocal));
        var due = activatedLocal.Date.AddHours(hour);
        while (due.DayOfWeek != named || due < activatedLocal) due = due.AddDays(1);

        Assert.Equal(new TeamMemberWake(Utc(due), "base-rhythm"), Next(activation, activation.ActivatedAt));

        var scheduler = new TeamMemberSchedulingService(_root);
        for (var at = activation.ActivatedAt; at < Utc(due); at = at.AddHours(1))
            Assert.Empty(CadenceRuns(scheduler, activation, at));
        var receipt = Assert.Single(CadenceRuns(scheduler, activation, Utc(due)));
        Assert.Equal(Utc(due), receipt.WindowEndUtc);
        for (var at = Utc(due).AddHours(1); at < Utc(due.AddDays(7)); at = at.AddHours(1))
            CadenceRuns(scheduler, activation, at);
        Assert.Single(scheduler.Receipts("main"), row => row.TriggerRefs.Contains("cadence"));
        Assert.Equal(Utc(due.AddDays(7)), Next(activation, Utc(due.AddDays(1)))?.AtUtc);
    }

    [Fact]
    public void The_live_product_manager_runs_next_thursday_without_catching_up()
    {
        var activation = Activate("product-manager", new DateTime(2026, 12, 16, 1, 31, 17, DateTimeKind.Utc));
        var now = new DateTime(2026, 12, 27, 1, 0, 0, DateTimeKind.Utc);
        var due = new DateTime(2026, 12, 31, 6, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new TeamMemberWake(due, "base-rhythm"), Next(activation, now));
        Assert.Equal(new DateTime(2026, 12, 31, 7, 0, 0), TimeZoneInfo.ConvertTimeFromUtc(due, Berlin));
        var scheduler = new TeamMemberSchedulingService(_root);
        Assert.Empty(CadenceRuns(scheduler, activation, now));
        Assert.Equal(due, Assert.Single(CadenceRuns(scheduler, activation, due)).WindowEndUtc);
    }

    [Theory]
    [InlineData(2026, 3, 23, 26, 6, 5)]
    [InlineData(2026, 10, 19, 22, 5, 6)]
    public void The_local_due_time_stays_fixed_across_a_clock_change(
        int year, int month, int activationDay, int firstDay, int firstUtcHour, int secondUtcHour)
    {
        var activation = Activate("product-manager", new DateTime(year, month, activationDay, 12, 0, 0, DateTimeKind.Utc));
        var first = new DateTime(year, month, firstDay, firstUtcHour, 0, 0, DateTimeKind.Utc);
        var second = first.Date.AddDays(7).AddHours(secondUtcHour);

        Assert.Equal(first, Next(activation, activation.ActivatedAt)?.AtUtc);
        Assert.Equal(second, Next(activation, first.AddDays(1))?.AtUtc);
        var scheduler = new TeamMemberSchedulingService(_root);
        Assert.Equal(first, Assert.Single(CadenceRuns(scheduler, activation, first)).WindowEndUtc);
        Assert.Empty(CadenceRuns(scheduler, activation, second.AddMinutes(-1)));
        Assert.Equal(second, Assert.Single(CadenceRuns(scheduler, activation, second)).WindowEndUtc);
    }

    [Fact]
    public void Each_named_day_repeats_once_per_period_of_whole_weeks()
    {
        // Activated on Wednesday 11 November 2026: Friday comes first, Tuesday follows in the same period.
        var activation = Activate("product-manager", Utc(new DateTime(2026, 11, 11, 12, 0, 0)));
        activation = activation with { Descriptor = activation.Descriptor with
            { Cadence = activation.Descriptor.Cadence with { Report = "P14D", Days = ["tuesday", "friday"] } } };

        var at = activation.ActivatedAt;
        var days = new List<int>();
        for (var n = 0; n < 4; n++)
        {
            var due = Next(activation, at)!.AtUtc;
            days.Add((due.Date - new DateTime(2026, 11, 11)).Days);
            at = due.AddDays(1);
        }
        Assert.Equal([2, 6, 16, 20], days);
    }

    [Theory]
    [InlineData("P1D", null, 1)]
    [InlineData("P1D", "thursday", 1)]
    [InlineData("P7D", null, 7)]
    [InlineData("P3D", "thursday", 15)]
    public void Other_cadences_keep_counting_from_the_activation_day(string report, string? day, int expectedDays)
    {
        var activation = Activate("product-manager", Utc(new DateTime(2026, 11, 11, 12, 0, 0)));
        activation = activation with { Descriptor = activation.Descriptor with
            { Cadence = activation.Descriptor.Cadence with { Report = report, Days = day is null ? null : [day] } } };
        var due = Utc(new DateTime(2026, 11, 11, 7, 0, 0).AddDays(expectedDays));

        Assert.Equal(due, Next(activation, activation.ActivatedAt)?.AtUtc);
        Assert.Equal(due, Assert.Single(CadenceRuns(new TeamMemberSchedulingService(_root), activation, due)).WindowEndUtc);
    }

    [Fact]
    public void The_validator_accepts_every_reachable_weekday_and_names_the_unreachable_ones()
    {
        var descriptor = new TeamMemberCatalogue().Find("product-manager")!.Descriptor;
        IReadOnlyList<string> Validate(int period, params string[] days) => TeamMemberDescriptorValidator.Validate(
            descriptor with { Cadence = descriptor.Cadence with { Report = $"P{period}D", Days = days } });

        for (var period = 1; period <= 99; period++)
            Assert.Empty(Validate(period, "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"));
        Assert.Equal("cadence.days must name lowercase weekdays that cadence.report P14D reaches; never reached: Thursday, someday.",
            Assert.Single(Validate(14, "monday", "Thursday", "someday")));
    }

    private static DateTime Utc(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(local, Berlin);

    // A due wake without a receipt stays next for a day, so callers step past it to see the following one.
    private static TeamMemberWake? Next(TeamMemberActivationV1 activation, DateTime now)
        => TeamMemberSchedulingService.NextWake("main", activation, [], now, Berlin);

    private static TeamMemberOccurrenceReceipt[] CadenceRuns(TeamMemberSchedulingService scheduler,
        TeamMemberActivationV1 activation, DateTime now)
        => scheduler.Sweep("main", now, null, [activation], NoEvents, _ => new("ok", true, ["runner"], true), Berlin)
            .Where(row => row.TriggerRefs.Contains("cadence") && row.State == TeamMemberOccurrenceStates.Admitted).ToArray();

    private static TeamMemberActivationV1 Activate(string role, DateTime activatedAt)
    {
        var descriptor = new TeamMemberCatalogue().Find(role)!.Descriptor;
        return new TeamMemberActivationV1(descriptor.Id, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1,
            descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor,
            new TeamMemberActivationSettingsV1(null, null, null), descriptor.Attributes, descriptor.Budget,
            descriptor.Scope, descriptor.Operations, activatedAt, "owner", activatedAt,
            null, null, []) { RoleId = descriptor.Id };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
