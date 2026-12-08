using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class SteeringPolicyRuleTests
{
    private static readonly SteeringCardFacts Fresh = new(Admitted: true, IdentityComplete: true, RevertTargetKnown: true,
        LinkedCardState: null, EvidenceAlreadyApplied: false, OtherExperimentActive: false,
        CardsUsed: 0, CardAllowance: 1, UpdatesUsed: 0, UpdateAllowance: 1);

    [Fact]
    public void A_complete_admitted_case_creates_one_card_and_every_gap_holds_with_its_reason()
    {
        Assert.Equal(new SteeringCardDecision(SteeringCardAction.Create, SteeringCardReasons.AuthorizedCase),
            SteeringCardPolicy.Decide(Fresh));
        Assert.Equal(SteeringCardReasons.IdentityIncomplete, SteeringCardPolicy.Decide(Fresh with { IdentityComplete = false }).Reason);
        Assert.Equal(SteeringCardReasons.RevertTargetUnknown, SteeringCardPolicy.Decide(Fresh with { RevertTargetKnown = false }).Reason);
        Assert.Equal(SteeringCardReasons.ExperimentActive, SteeringCardPolicy.Decide(Fresh with { OtherExperimentActive = true }).Reason);
        Assert.Equal(SteeringCardReasons.CardAllowanceExhausted, SteeringCardPolicy.Decide(Fresh with { CardsUsed = 1 }).Reason);
        Assert.Equal(SteeringCardReasons.NotAdmitted, SteeringCardPolicy.Decide(Fresh with { Admitted = false }).Reason);
        foreach (var hold in new[] { Fresh with { Admitted = false }, Fresh with { OtherExperimentActive = true } })
            Assert.Equal(SteeringCardAction.Hold, SteeringCardPolicy.Decide(hold).Action);
    }

    [Fact]
    public void A_linked_card_coalesces_repeats_takes_new_evidence_only_while_steerable_and_within_allowance()
    {
        var linked = Fresh with { LinkedCardState = TaskStates.Ready };
        Assert.Equal(SteeringCardAction.Steer, SteeringCardPolicy.Decide(linked).Action);
        // A repeat never reaches the card twice, and one condition never opens a second card.
        Assert.Equal(SteeringCardAction.Coalesce, SteeringCardPolicy.Decide(linked with { EvidenceAlreadyApplied = true }).Action);
        Assert.Equal(SteeringCardAction.Steer, SteeringCardPolicy.Decide(linked with { OtherExperimentActive = true }).Action);
        Assert.Equal(SteeringCardReasons.UpdateAllowanceExhausted, SteeringCardPolicy.Decide(linked with { UpdatesUsed = 1 }).Reason);
        Assert.Equal(SteeringCardReasons.NotAdmitted, SteeringCardPolicy.Decide(linked with { Admitted = false }).Reason);
        foreach (var lane in new[] { TaskStates.AutoReview, TaskStates.HumanReview, TaskStates.Escalated })
            Assert.Equal(SteeringCardReasons.CardInDelivery, SteeringCardPolicy.Decide(linked with { LinkedCardState = lane }).Reason);
        foreach (var lane in new[] { TaskStates.Completed, TaskStates.Archive })
            Assert.Equal(SteeringCardReasons.ExperimentClosed, SteeringCardPolicy.Decide(linked with { LinkedCardState = lane }).Reason);
        Assert.True(SteeringCardPolicy.IsSteering("steering-case:ws/key"));
        Assert.False(SteeringCardPolicy.IsSteering("installation-persona:x"));
    }

    private static SteeringPathChange Change(string status, string path, string? oldPath, int removed, bool binary)
        => new(status, path, oldPath, removed, binary);

    [Fact]
    public void The_authorized_diff_checks_both_rename_sides_and_deletions_and_routes_indirect_effects_to_a_person()
    {
        string[] allowed = [".agent-studio/project.yml", ".agent-studio/build/canary.sh"];
        SteeringDiffVerdict Evaluate(params SteeringPathChange[] changes) =>
            SteeringDiffPolicy.Evaluate(new SteeringDiffFacts(true, allowed, changes));

        Assert.Equal(SteeringDiffOutcome.Admit, Evaluate(Change("M", ".agent-studio/project.yml", null, 0, false)).Outcome);
        Assert.Equal(SteeringDiffOutcome.Admit, Evaluate().Outcome);

        var renamedOut = Evaluate(Change("R100", "backend/project.yml", ".agent-studio/project.yml", 0, false));
        Assert.Equal(SteeringDiffOutcome.Refuse, renamedOut.Outcome);
        Assert.Equal(["backend/project.yml"], renamedOut.OutOfScope);
        var renamedIn = Evaluate(Change("R090", ".agent-studio/build/canary.sh", "scripts/agent-check.sh", 2, false));
        Assert.Equal(["scripts/agent-check.sh"], renamedIn.OutOfScope);
        var deleted = Evaluate(Change("D", "backend/Host/Program.cs", null, 10, false));
        Assert.Equal((SteeringDiffOutcome.Refuse, SteeringDiffReasons.PathsOutsideScope), (deleted.Outcome, deleted.Reason));

        var script = Evaluate(Change("M", ".agent-studio/build/canary.sh", null, 1, false));
        Assert.Equal(SteeringDiffOutcome.AdmitWithHumanReview, script.Outcome);
        Assert.Contains("script .agent-studio/build/canary.sh", script.IndirectEffects);
        Assert.Contains("declaration lines removed .agent-studio/project.yml",
            Evaluate(Change("M", ".agent-studio/project.yml", null, 3, false)).IndirectEffects);
        Assert.Contains("deleted .agent-studio/build/canary.sh",
            Evaluate(Change("D", ".agent-studio/build/canary.sh", null, 4, false)).IndirectEffects);

        Assert.Equal(SteeringDiffReasons.DiffUnavailable,
            SteeringDiffPolicy.Evaluate(new SteeringDiffFacts(true, allowed, null)).Reason);
        Assert.Equal(SteeringDiffReasons.AuthorityNotCurrent, SteeringDiffPolicy.Evaluate(new SteeringDiffFacts(false, allowed,
            [new("M", ".agent-studio/project.yml", null, 0, false)])).Reason);
    }
}
