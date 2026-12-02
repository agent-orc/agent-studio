namespace AgentStudio.OrchestrationDecisions;

public enum FailureRecoveryKind { Coding, ReportReview, DevelopRed, Conflict }

public enum FailureRecoveryAction
{
    GatherEvidence, LinkOwner, RepairFirst, ReviewResults, DeferFeedback,
    RequestDiagnostic, Escalate, Supersede,
}

public sealed record FailureRecoveryFacts(
    FailureRecoveryKind Kind, int UnchangedReceipts, bool CurrentGeneration,
    bool RecoveryOwned, bool Running, bool ReportOnly, bool RetainedReport,
    bool ConfirmedRed, bool HasDiagnosticDelta, bool CompatibleResume, bool BudgetExhausted);

public static class FailureRecoveryPolicy
{
    public static FailureRecoveryAction Decide(FailureRecoveryFacts facts)
    {
        if (!facts.CurrentGeneration) return FailureRecoveryAction.Supersede;
        if (facts.Kind == FailureRecoveryKind.DevelopRed && !facts.ConfirmedRed)
            return FailureRecoveryAction.GatherEvidence;
        if (facts.RecoveryOwned) return FailureRecoveryAction.LinkOwner;
        if (facts.UnchangedReceipts >= (facts.Kind == FailureRecoveryKind.Conflict ? 2 : 3))
            return FailureRecoveryAction.Escalate;
        if (facts.Kind == FailureRecoveryKind.DevelopRed)
            return FailureRecoveryAction.RepairFirst;
        if (facts.ReportOnly)
            return facts.Kind == FailureRecoveryKind.ReportReview && facts.RetainedReport && !facts.Running
                ? FailureRecoveryAction.ReviewResults : FailureRecoveryAction.GatherEvidence;
        if (facts.Kind == FailureRecoveryKind.ReportReview) return FailureRecoveryAction.GatherEvidence;
        if (facts.BudgetExhausted) return FailureRecoveryAction.Escalate;
        if (facts.Running) return FailureRecoveryAction.DeferFeedback;
        return facts.HasDiagnosticDelta && facts.CompatibleResume
            ? FailureRecoveryAction.RequestDiagnostic : FailureRecoveryAction.GatherEvidence;
    }
}
