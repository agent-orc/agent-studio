using AgentStudio.OrchestrationDecisions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5481: when a host may start one more Codex card.</summary>
public sealed class CodexSignInAdmissionPolicyTests
{
    private static readonly DateTime Report = new(2026, 12, 27, 8, 0, 0, DateTimeKind.Utc);
    private static readonly CodexSignInEntry Free = new(Valid: true, Busy: false);
    private static readonly CodexSignInEntry Busy = new(Valid: true, Busy: true);
    private static readonly CodexSignInEntry SignedOut = new(Valid: false, Busy: false);

    [Fact]
    public void A_runner_that_reports_no_sign_ins_keeps_claiming()
        => Expect(true, CodexSignInAdmissionPolicy.NotReportedReason, [], Before, After);

    [Fact]
    public void A_host_without_a_valid_sign_in_gets_no_codex_card()
        => Expect(false, CodexSignInAdmissionPolicy.RequiredReason, [SignedOut]);

    [Fact]
    public void A_free_entry_admits_one_card_and_a_signed_out_entry_none()
    {
        Expect(true, CodexSignInAdmissionPolicy.FreeReason, [Free, SignedOut]);
        Expect(false, CodexSignInAdmissionPolicy.BusyReason, [Free, SignedOut], Before);
    }

    [Fact]
    public void A_run_that_was_leased_before_the_report_is_not_counted_twice()
        => Expect(true, CodexSignInAdmissionPolicy.FreeReason, [Busy, Free], Before);

    [Fact]
    public void A_run_that_still_prepares_holds_the_entry_the_report_calls_free()
        => Expect(false, CodexSignInAdmissionPolicy.BusyReason, [Free], Before);

    [Fact]
    public void Work_without_a_lease_and_a_newer_lease_use_two_entries()
        => Expect(false, CodexSignInAdmissionPolicy.BusyReason, [Busy, Free], After);

    [Fact]
    public void A_report_counts_places_then_adds_later_leases_and_excludes_invalid_entries()
    {
        var three = new CodexSignInEntry(true, false, 0, 3);
        var twoUsed = three with { PlacesInUse = 2 };
        var invalid = three with { Valid = false };
        Expect(true, CodexSignInAdmissionPolicy.FreeReason, [three], Before, Before);
        Expect(false, CodexSignInAdmissionPolicy.BusyReason, [three], Before, Before, Before);
        Expect(true, CodexSignInAdmissionPolicy.FreeReason, [twoUsed], Before, Before);
        Expect(false, CodexSignInAdmissionPolicy.BusyReason, [twoUsed, invalid], After);
        Expect(false, CodexSignInAdmissionPolicy.BusyReason, [Busy, invalid]);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(0, null)]
    [InlineData(0, 7)]
    [InlineData(-1, 3)]
    public void Malformed_stored_counts_fall_back_to_a_single_place(int? used, int? limit)
    {
        var legacy = Free with { PlacesInUse = used, PlaceLimit = limit };
        Expect(true, CodexSignInAdmissionPolicy.FreeReason, [legacy]);
        Expect(false, CodexSignInAdmissionPolicy.BusyReason, [legacy], After);
    }

    // AGT-5789: a limit lowered on the host can leave more places in use than the new
    // limit allows for a while. That report is accepted and counted as full capacity,
    // never as malformed and never with a negative free count.
    [Fact]
    public void A_report_with_more_places_in_use_than_its_limit_counts_as_full()
    {
        var overLimit = new CodexSignInEntry(true, false, PlacesInUse: 5, PlaceLimit: 3);
        Expect(false, CodexSignInAdmissionPolicy.BusyReason, [overLimit]);
        // A second, still-free entry on the host keeps admitting: the over-limit
        // entry clamps to its own capacity instead of leaving a negative free count
        // that would wrongly subtract from the other entry's places.
        Expect(true, CodexSignInAdmissionPolicy.FreeReason, [overLimit, Free]);
    }

    [Fact]
    public void Mixed_reports_count_legacy_and_full_entries_alongside_partial_entries()
    {
        var partial = new CodexSignInEntry(true, false, 2, 3);
        var full = new CodexSignInEntry(true, true, 3, 3);
        Expect(true, CodexSignInAdmissionPolicy.FreeReason, [Busy, partial, Free, full], After);
        Expect(false, CodexSignInAdmissionPolicy.BusyReason, [Busy, partial, Free, full], After, After);
    }

    [Fact]
    public void A_report_includes_running_aspects_but_not_cards_claimed_after_it()
    {
        var entries = new[] { new CodexSignInEntry(true, false, 4, 6) };
        var facts = new CodexSignInFacts(entries, Report, [Before], [new(Before, 3)]);
        Assert.True(CodexSignInAdmissionPolicy.Decide(facts).Admit);
        Assert.False(CodexSignInAdmissionPolicy.Decide(facts with { Reviews = [new(Before, 5)] }).Admit);
        Assert.False(CodexSignInAdmissionPolicy.Decide(facts with { ActiveSince = [After, After] }).Admit);
        Assert.False(CodexSignInAdmissionPolicy.Decide(facts with { Reviews = [new(After, 2)] }).Admit);
    }

    private static readonly DateTime Before = Report.AddMinutes(-5);
    private static readonly DateTime After = Report.AddSeconds(20);

    private static void Expect(bool admit, string reason, CodexSignInEntry[] entries, params DateTime[] active)
        => Assert.Equal(new CodexSignInDecision(admit, reason),
            CodexSignInAdmissionPolicy.Decide(new CodexSignInFacts(entries, Report, active)));
}
