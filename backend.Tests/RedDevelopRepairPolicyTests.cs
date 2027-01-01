using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class RedDevelopRepairPolicyTests
{
    [Theory]
    [InlineData(1, true, false, 119, RedDevelopRepairAction.Revert)]
    [InlineData(0, true, false, 119, RedDevelopRepairAction.FixForward)]
    [InlineData(2, true, false, 119, RedDevelopRepairAction.FixForward)]
    [InlineData(1, false, false, 119, RedDevelopRepairAction.FixForward)]
    [InlineData(1, true, true, 119, RedDevelopRepairAction.FixForward)]
    [InlineData(1, true, false, 120, RedDevelopRepairAction.Revert)]
    [InlineData(0, false, true, 121, RedDevelopRepairAction.FixForward)]
    [InlineData(0, false, false, 60 * 72, RedDevelopRepairAction.FixForward)]
    public void D2DecisionTable(int suspects, bool clean, bool dependent, int incidentMinutes,
        RedDevelopRepairAction expected)
    {
        var decision = RedDevelopRepairPolicy.Decide(new(suspects, clean, dependent,
            TimeSpan.FromMinutes(incidentMinutes)));
        Assert.Equal(expected, decision.Action);
        Assert.NotEmpty(decision.Reason);
    }

    [Theory]
    [InlineData(1, true, false, 119, false, null)]
    [InlineData(1, true, false, 120, false, RedDevelopOwnerOption.RevertAttributedMerge)]
    [InlineData(0, false, false, 120, false, RedDevelopOwnerOption.KeepFixingForward)]
    [InlineData(1, true, false, 180, true, RedDevelopOwnerOption.LiftEnvironmentStop)]
    public void A_line_stopped_for_two_hours_asks_the_owner_once(int suspects, bool clean, bool dependent,
        int incidentMinutes, bool environment, RedDevelopOwnerOption? recommended)
    {
        // AGT-4760: even a delivery-owned repair cannot clear a stop that no new measurement reaches.
        var decision = RedDevelopRepairPolicy.Decide(new(suspects, clean, dependent,
            TimeSpan.FromMinutes(incidentMinutes), TaskStates.AutoReview, LineStopped: true, EnvironmentEvidence: environment));
        if (recommended is null)
        {
            Assert.Equal(RedDevelopRepairAction.Hold, decision.Action);
            return;
        }
        Assert.Equal(RedDevelopRepairAction.AskOwner, decision.Action);
        Assert.Equal(recommended, decision.Question!.Recommended);
        Assert.Contains(RedDevelopOwnerOption.LiftEnvironmentStop, decision.Question.Options);
    }

    [Theory]
    [InlineData(0, false, 1, null, true)]
    [InlineData(137, false, 1, 0, true)]
    [InlineData(0, true, null, 1, true)]
    [InlineData(1, false, 0, 0, false)]
    [InlineData(137, false, null, null, false)]
    public void Kernel_kill_evidence_is_independent_of_the_parent_exit_code(
        int exitCode, bool timedOut, int? kills, int? groupKills, bool failure)
    {
        var sample = new TestMemoryEvidence(1000, null, null, 0, 0) { OomKills = kills, OomGroupKills = groupKills };
        var reason = PostMergeEnvironmentFaultPolicy.MemoryFailure(exitCode, timedOut, sample);
        Assert.Equal(failure, reason is not null);
        if (failure) Assert.Contains("kernel OOM kill", reason);
    }

    [Theory]
    [InlineData("container", "unavailable", true)]
    [InlineData(null, "container", true)]
    [InlineData("worker", null, true)]
    [InlineData("unavailable", null, false)]
    [InlineData(null, "unavailable", false)]
    [InlineData(null, "worker", true)]
    [InlineData(null, null, true)]
    [InlineData("worker", "unavailable", true)]
    public void Only_a_host_with_the_reference_envelope_executes_a_window(string? advertised, string? lastReceipt,
        bool expected)
        => Assert.Equal(expected, PostMergeEnvironmentFaultPolicy.HostMayExecute(advertised, lastReceipt));

    [Theory]
    [InlineData("red", false, false, "red")]
    [InlineData("red", true, false, "inconclusive")]
    [InlineData("red", false, true, "inconclusive")]
    [InlineData("green", true, false, "green")]
    public void A_red_measurement_without_the_envelope_is_inconclusive(string status, bool unavailable, bool canary,
        string expected)
        => Assert.Equal(expected, PostMergeEnvironmentFaultPolicy.TerminalStatus(status, unavailable, canary));

    [Theory]
    [InlineData(false, "red", false, "develop-not-stopped")]
    [InlineData(true, null, false, "run-not-found")]
    [InlineData(true, "green", false, "run-not-red")]
    [InlineData(true, "red", true, "newer-red-receipt")]
    [InlineData(true, "red", false, null)]
    public void The_owner_lifts_only_the_current_stop(bool stopped, string? status, bool newer, string? refusal)
        => Assert.Equal(refusal, PostMergeEnvironmentFaultPolicy.LiftRefusal(stopped, status, newer));

    [Fact]
    public void The_vocabulary_has_no_escalation_or_lane_move()
        => Assert.Equal(["Revert", "FixForward", "Hold", "AskOwner"], Enum.GetNames<RedDevelopRepairAction>());

    [Theory]
    [InlineData(TaskStates.AutoReview)]
    [InlineData(TaskStates.HumanReview)]
    [InlineData(TaskStates.Completed)]
    public void An_elapsed_timer_preserves_a_delivery_owned_repair(string lane)
    {
        var decision = RedDevelopRepairPolicy.Decide(new(1, true, false, TimeSpan.FromDays(3), lane));

        Assert.Equal(RedDevelopRepairAction.Hold, decision.Action);
        Assert.Null(decision.Question);
    }

    [Theory]
    [InlineData(TaskStates.Completed, RecurringRepairCardAction.CreateNew)]
    [InlineData(TaskStates.Archive, RecurringRepairCardAction.CreateNew)]
    [InlineData(null, RecurringRepairCardAction.CreateNew)]
    [InlineData(TaskStates.Progress, RecurringRepairCardAction.Attach)]
    [InlineData(TaskStates.AutoReview, RecurringRepairCardAction.Attach)]
    [InlineData(TaskStates.HumanReview, RecurringRepairCardAction.Attach)]
    [InlineData(TaskStates.Backlog, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.Preparation, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.OrchestratorPrep, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.Ready, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.FailedPickup, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.CodeNotComplete, RecurringRepairCardAction.Reopen)]
    [InlineData(TaskStates.Escalated, RecurringRepairCardAction.Reopen)]
    public void A_recurring_fingerprint_never_pulls_a_delivery_or_settled_card_back(string? lane,
        RecurringRepairCardAction expected)
        => Assert.Equal(expected, RedDevelopRepairPolicy.RecurringCard(lane));

    [Fact]
    public void ContainmentHoldsOnlyOverlappingMergesAndEveryReleaseCandidate()
    {
        Assert.False(RedDevelopRepairPolicy.MayMerge(["backend/A.cs"], ["backend/A.cs"]));
        Assert.True(RedDevelopRepairPolicy.MayMerge(["frontend/B.ts"], ["backend/A.cs"]));
        Assert.False(RedDevelopRepairPolicy.MayCreateRelease(true));
        Assert.True(RedDevelopRepairPolicy.MayCreateRelease(false));
    }
}
