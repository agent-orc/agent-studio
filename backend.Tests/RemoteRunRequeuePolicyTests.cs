using Xunit;

namespace AgentStudio.Tests;

public sealed class RemoteRunRequeuePolicyTests
{
    [Fact]
    public void Missing_heartbeat_inside_grace_is_not_requeued()
    {
        var decision = RemoteRunRequeuePolicy.Decide(new RemoteRunRequeueFacts(
            SecondsSinceLastAuthorityActivity: 45,
            GraceSeconds: 120,
            RunnerRespondedWithActiveSet: true,
            RunnerReportsTaskActive: false));

        Assert.Equal(RemoteRunRequeueAction.WaitForGrace, decision.Action);
    }

    [Fact]
    public void Grace_elapsed_without_runner_answer_is_not_requeued()
    {
        var decision = RemoteRunRequeuePolicy.Decide(new RemoteRunRequeueFacts(
            SecondsSinceLastAuthorityActivity: 180,
            GraceSeconds: 120,
            RunnerRespondedWithActiveSet: false,
            RunnerReportsTaskActive: false));

        Assert.Equal(RemoteRunRequeueAction.WaitForRunner, decision.Action);
    }

    [Fact]
    public void Grace_elapsed_but_runner_reports_active_is_not_requeued()
    {
        var decision = RemoteRunRequeuePolicy.Decide(new RemoteRunRequeueFacts(
            SecondsSinceLastAuthorityActivity: 180,
            GraceSeconds: 120,
            RunnerRespondedWithActiveSet: true,
            RunnerReportsTaskActive: true));

        Assert.Equal(RemoteRunRequeueAction.KeepProgress, decision.Action);
    }

    [Fact]
    public void Grace_elapsed_and_runner_confirms_inactive_requeues()
    {
        var decision = RemoteRunRequeuePolicy.Decide(new RemoteRunRequeueFacts(
            SecondsSinceLastAuthorityActivity: 180,
            GraceSeconds: 120,
            RunnerRespondedWithActiveSet: true,
            RunnerReportsTaskActive: false));

        Assert.Equal(RemoteRunRequeueAction.Requeue, decision.Action);
        Assert.Equal("remote-runner-confirmed-inactive", decision.ReasonCode);
    }

    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private static RunLeaseInfoDto LeaseOf(string runnerId, DateTime lastHeartbeat) => new(
        "AGT-1", runnerId, runnerId, "host-a", 42, "remote", "lease-1", 3,
        lastHeartbeat, lastHeartbeat.AddSeconds(120)) { LastHeartbeatAt = lastHeartbeat, ClientId = "client-a" };

    private static RemoteRunRequeueDecision PollBy(string runnerId, RunLeaseInfoDto lease, DateTime? ownerClientSeen)
    {
        var owner = RemoteRunRequeuePolicy.LeaseOwner(lease, runnerId, ownerClientSeen, Now);
        return RemoteRunRequeuePolicy.Decide(new RemoteRunRequeueFacts(
            SecondsSinceLastAuthorityActivity: (Now - lease.LastHeartbeatAt).TotalSeconds,
            GraceSeconds: 120,
            RunnerRespondedWithActiveSet: true,
            RunnerReportsTaskActive: false,
            LeaseHeldByOtherRunner: owner.HeldByOtherRunner,
            SecondsSinceLeaseOwnerSeen: owner.SecondsSinceOwnerSeen));
    }

    [Fact]
    public void Poll_from_another_runner_does_not_requeue_while_the_lease_owner_is_in_contact()
    {
        // AGT-5332 D8: in a class placement runner B is "assigned" too, but its
        // active set says nothing about runner A's lease. A renewed 150s ago
        // and its host made a request 30s ago, so it is still handing back.
        var lease = LeaseOf("runner-a", Now.AddSeconds(-150));

        var decision = PollBy("runner-b", lease, ownerClientSeen: Now.AddSeconds(-30));

        Assert.Equal(RemoteRunRequeueAction.WaitForRunner, decision.Action);
        Assert.Equal("remote-lease-owner-in-contact", decision.ReasonCode);
    }

    [Fact]
    public void Poll_from_another_runner_requeues_once_the_lease_owner_is_gone_for_the_grace()
    {
        var lease = LeaseOf("runner-a", Now.AddSeconds(-300));

        Assert.Equal(RemoteRunRequeueAction.Requeue,
            PollBy("runner-b", lease, ownerClientSeen: Now.AddSeconds(-200)).Action);
        Assert.Equal(RemoteRunRequeueAction.Requeue, PollBy("runner-b", lease, ownerClientSeen: null).Action);
    }

    [Fact]
    public void Poll_from_the_lease_owner_decides_on_its_own_active_set()
    {
        // The owner itself just polled, so its own last contact never holds it back.
        var lease = LeaseOf("runner-a", Now.AddSeconds(-300));

        var owner = RemoteRunRequeuePolicy.LeaseOwner(lease, " runner-a ", Now, Now);

        Assert.False(owner.HeldByOtherRunner);
        Assert.Equal(RemoteRunRequeueAction.Requeue, PollBy("runner-a", lease, ownerClientSeen: Now).Action);
    }

    [Fact]
    public void Card_without_a_lease_has_no_foreign_owner()
    {
        Assert.False(RemoteRunRequeuePolicy.LeaseOwner(null, "runner-b", null, Now).HeldByOtherRunner);
    }
}
