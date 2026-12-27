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

    private static readonly DateTime Before = Report.AddMinutes(-5);
    private static readonly DateTime After = Report.AddSeconds(20);

    private static void Expect(bool admit, string reason, CodexSignInEntry[] entries, params DateTime[] active)
        => Assert.Equal(new CodexSignInDecision(admit, reason),
            CodexSignInAdmissionPolicy.Decide(new CodexSignInFacts(entries, Report, active)));
}
