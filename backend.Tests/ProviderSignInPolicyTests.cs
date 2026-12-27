using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

// clock-independent: the policy takes every time as an input and never reads a clock.
namespace AgentStudio.Tests;

/// <summary>AGT-5480: confirmation, grouping, closing and text of a lost provider sign-in.</summary>
public sealed class ProviderSignInPolicyTests
{
    private static readonly DateTime At = new(2026, 12, 27, 8, 50, 0, DateTimeKind.Utc);

    [Theory]
    // Signals of an older runner contract, which sends no health outcome.
    [InlineData("unavailable", "sign-in-expired", null, null, null, ProviderSignInState.Invalid)]
    [InlineData("ready", "credential_invalid", null, null, null, ProviderSignInState.Invalid)]
    [InlineData("unavailable", "interactive-sign-in-unsupported", null, null, null, ProviderSignInState.Invalid)]
    [InlineData("unavailable", "signed-out", null, null, null, ProviderSignInState.Invalid)]
    [InlineData("ready", "ok", "credential_invalid", null, null, ProviderSignInState.Invalid)]
    [InlineData("ready", "ok", null, "invalid", null, ProviderSignInState.Invalid)]
    [InlineData("ready", "ok", null, null, null, ProviderSignInState.Valid)]
    [InlineData("ready", "healthy", "healthy", "valid", null, ProviderSignInState.Valid)]
    [InlineData("ready", "credentials-expiring", null, null, null, ProviderSignInState.Valid)]
    [InlineData("ready", "ok", null, null, "unverified: binary presence only.", ProviderSignInState.Unknown)]
    [InlineData("ready", "ok", "unverified", "unknown", null, ProviderSignInState.Unknown)]
    [InlineData("limited", "rate-limited", null, null, null, ProviderSignInState.Unknown)]
    [InlineData("ready", "quota_exhausted", null, null, null, ProviderSignInState.Unknown)]
    [InlineData("ready", "network_failure", null, null, null, ProviderSignInState.Unknown)]
    [InlineData("unavailable", "ok", null, null, null, ProviderSignInState.Unknown)]
    public void A_report_is_read_by_its_health_or_its_signal(string status, string signal, string? outcome,
        string? health, string? detail, ProviderSignInState expected)
        => Assert.Equal(expected, ProviderSignInPolicy.Classify(new CapabilityHealthDto("provider-auth:claude",
            "provider-auth", status, "healthy", null, At, At.AddMinutes(3), true, null, null, null, null, 0,
            null, null, detail, [], [], Signal: signal, HealthOutcome: outcome, CredentialHealth: health)));

    [Fact]
    public void An_invalid_sign_in_is_confirmed_after_three_minutes_and_two_reports()
    {
        var once = Run(ProviderSignInState.Invalid, 0);
        Assert.Equal(ProviderSignInState.Unknown, State(At.AddMinutes(2.9), once));
        // Still fresh at three minutes, but one check only.
        Assert.Equal(ProviderSignInState.Unknown, State(At.AddMinutes(3),
            ProviderSignInPolicy.Next(null, ProviderSignInState.Invalid, At, At.AddMinutes(10))));

        var run = Run(ProviderSignInState.Invalid, 0, 1, 2, 3);
        Assert.Equal(ProviderSignInState.Unknown, State(At.AddMinutes(2.9), run));
        Assert.Equal((ProviderSignInState.Invalid, At), ProviderSignInPolicy.Host([run], At.AddMinutes(3)));
        Assert.Equal(ProviderSignInState.Unknown, State(At.AddMinutes(7), run));
    }

    [Fact]
    public void A_repeated_report_counts_once_and_a_gap_or_another_state_starts_again()
    {
        Assert.Equal(1, Run(ProviderSignInState.Invalid, 0, 0).Reports);
        Assert.Equal(At.AddMinutes(9), Run(ProviderSignInState.Invalid, 0, 1, 9).SinceUtc);
        var limited = ProviderSignInPolicy.Next(Run(ProviderSignInState.Invalid, 0, 1), ProviderSignInState.Unknown,
            At.AddMinutes(2), At.AddMinutes(5));
        Assert.Equal((ProviderSignInState.Unknown, 1), (limited.State, limited.Reports));
    }

    [Fact]
    public void A_machine_is_invalid_by_one_role_and_valid_only_by_all_roles_twice()
    {
        var now = At.AddMinutes(3);
        var invalid = Run(ProviderSignInState.Invalid, 0, 1, 2, 3);
        var valid = Run(ProviderSignInState.Valid, 2, 3);
        Assert.Equal(ProviderSignInState.Invalid, State(now, valid, invalid));
        Assert.Equal(ProviderSignInState.Valid, State(now, valid, valid));
        Assert.Equal(ProviderSignInState.Unknown, State(now, valid, Run(ProviderSignInState.Valid, 3)));
        Assert.Equal(ProviderSignInState.Unknown, State(now));
    }

    [Fact]
    public void Machines_within_fifteen_minutes_of_the_first_share_a_request()
    {
        var groups = ProviderSignInPolicy.Group([Host("c", 16), Host("a", 0), Host("b", 15), Host("d", 31)]);
        Assert.Equal(["a,b", "c,d"], groups.Select(group => string.Join(",", group.Select(host => host.HostId))));

        var extended = ProviderSignInPolicy.Extend([Host("a", 0)], [Host("late", 16), Host("b", 15)]);
        Assert.Equal(["a", "b"], extended.Select(host => host.HostId));
    }

    [Fact]
    public void A_request_closes_only_when_every_named_machine_is_valid()
    {
        Assert.True(ProviderSignInPolicy.Recovered([ProviderSignInState.Valid, ProviderSignInState.Valid]));
        Assert.False(ProviderSignInPolicy.Recovered([ProviderSignInState.Valid, ProviderSignInState.Invalid]));
        Assert.False(ProviderSignInPolicy.Recovered([ProviderSignInState.Valid, ProviderSignInState.Unknown]));
        Assert.False(ProviderSignInPolicy.Recovered([]));
    }

    [Fact]
    public void The_request_names_machines_times_and_the_waiting_number()
    {
        var plan = ProviderSignInPolicy.Plan(new("claude", [Host("a", 0), Host("b", 2)], 1));
        Assert.Equal("The Owner has to sign in to Claude again on Machine a (since 2026-12-27 08:50 UTC) and "
            + "Machine b (since 2026-12-27 08:52 UTC). 1 waiting card needs Claude.", plan.Proposal);
        Assert.EndsWith("0 waiting cards need Claude.", ProviderSignInPolicy.Plan(new("claude", [Host("a", 0)], 0)).Proposal);
        Assert.Equal((StallInterventionActions.ProposeProviderLogin, AutonomyClass.A2), (plan.Action, plan.Autonomy));
        Assert.Equal("Sign in to Claude again on Machine a", ProviderSignInPolicy.Title("claude", [Host("a", 0)]));
    }

    [Theory]
    [InlineData(false, 1, true)]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, false)]
    public void A_single_host_stall_holds_for_the_shared_request_but_still_reroutes(bool review, int healthy, bool holds)
    {
        var plan = StallInterventionPolicy.Decide(new(StallInterventionTriggers.Stall, StallKinds.ProviderAuthInvalid,
            "host:kori-1:claude", At, At, [], new(), [], Provider: new("kori-1", "claude", "auth-invalid",
                Enumerable.Repeat("kori-2", healthy).ToArray(), 0, false, review, SharedRequest: true)));
        Assert.Equal(holds ? StallInterventionActions.None : StallInterventionActions.RerouteProvider, plan.Action);
        if (holds) Assert.Equal(StallInterventionPolicy.SharedSignInRequest, plan.ReasonCode);
    }

    private static StallSignInHost Host(string id, int minute) => new(id, "Machine " + id, At.AddMinutes(minute));

    private static ProviderSignInRun Run(ProviderSignInState state, params int[] minutes)
        => minutes.Aggregate((ProviderSignInRun?)null, (run, minute) => ProviderSignInPolicy.Next(run, state,
            At.AddMinutes(minute), At.AddMinutes(minute + 3)))!;

    private static ProviderSignInState State(DateTime now, params ProviderSignInRun[] roles)
        => ProviderSignInPolicy.Host(roles, now).State;
}
