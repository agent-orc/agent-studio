using AgentStudio.Watcher;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: pure policy inputs; DecidedAtUtc/LastSeenUtc are frozen facts.

/// <summary>
/// AGT-5749: <see cref="ProposalRecoveryPolicy.ShouldSupersede"/> decides whether a
/// pending host-offline proposal (the operator was asked whether to act on a host
/// that looked gone) is stale because the host reported back - its Watcher case
/// resolved - after the proposal was decided. No test named this policy directly
/// before this card.
/// </summary>
public sealed class ProposalRecoveryPolicyTests
{
    private static readonly DateTime DecidedAt = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static StallInterventionRecord Proposal(string kind = StallKinds.HostOffline, string status = StallInterventionStatuses.Proposed) => new()
    {
        Id = "SI-1", WriteKey = "key", Subject = "host:h:coding", Kind = kind, Host = "h",
        Action = StallInterventionActions.ProposeRestartService, Autonomy = "A2", Disposition = "Propose",
        ReasonCode = "host-offline", Status = status, DecidedAtUtc = DecidedAt,
    };

    private static WatcherCase Case(string state, DateTime lastSeenUtc) => new()
    {
        Id = "WC-1", Fingerprint = "fp", DetectorClass = WatcherDetectorClasses.Silence, Project = "Fixture",
        State = state, LastSeenUtc = lastSeenUtc,
    };

    [Fact]
    public void Host_reporting_back_after_the_decision_supersedes_the_pending_proposal()
        => Assert.True(ProposalRecoveryPolicy.ShouldSupersede(Proposal(),
            Case(WatcherCaseStates.Resolved, DecidedAt.AddMinutes(5))));

    [Fact]
    public void A_resolution_recorded_before_the_decision_does_not_supersede_it()
        // The case closed earlier (e.g. a stale snapshot); the proposal still reflects the latest look.
        => Assert.False(ProposalRecoveryPolicy.ShouldSupersede(Proposal(),
            Case(WatcherCaseStates.Resolved, DecidedAt.AddMinutes(-5))));

    [Fact]
    public void A_case_that_is_still_open_never_supersedes_the_proposal()
        => Assert.False(ProposalRecoveryPolicy.ShouldSupersede(Proposal(),
            Case(WatcherCaseStates.Open, DecidedAt.AddMinutes(5))));

    [Fact]
    public void No_matching_case_never_supersedes_the_proposal()
        => Assert.False(ProposalRecoveryPolicy.ShouldSupersede(Proposal(), null));

    [Fact]
    public void Only_a_host_offline_kind_can_be_superseded_by_its_case_resolving()
        => Assert.False(ProposalRecoveryPolicy.ShouldSupersede(Proposal(kind: StallKinds.IdleCapacity),
            Case(WatcherCaseStates.Resolved, DecidedAt.AddMinutes(5))));

    [Fact]
    public void Only_a_still_pending_proposal_can_be_superseded()
        => Assert.False(ProposalRecoveryPolicy.ShouldSupersede(Proposal(status: StallInterventionStatuses.Applied),
            Case(WatcherCaseStates.Resolved, DecidedAt.AddMinutes(5))));
}
