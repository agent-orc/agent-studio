using AgentStudio.Operator;

namespace AgentStudio.Security;

public sealed class OperatorApprovalFactSource(AccessSecurityStore store) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.OperatorApprovalPending];
    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc)
        => store.ListOperatorBatches().Where(batch => batch.State == "pending").Select(batch =>
            new OperatorDecisionFact(OperatorDecisionTypes.OperatorApprovalPending, $"operator-approval.pending|{batch.Id}",
                null, null, $"{batch.Actor} asks to run {batch.Class} for {batch.Items.Count} cards.", batch.SubmittedAt,
                [new("Confirm batch", batch.Link)], Title: $"Confirm {batch.Items.Count} operator items") { Due = DecisionDue.Approval(batch.ExpiresAt) })
            .Concat(store.ListOperatorApprovals().Where(approval => OperatorApprovalPolicy.State(approval, nowUtc) == OperatorApprovalStates.Pending)
                // AGT-5467: the row reads what the request does; the agent's reason stays inside the request, marked as its words.
                .Select(approval => (Approval: approval, Text: OperatorApprovalExplainer.Explain(approval)))
                .Select(row => new OperatorDecisionFact(OperatorDecisionTypes.OperatorApprovalPending,
                    $"operator-approval.pending|{row.Approval.Id}", null, null, row.Text.Effect, row.Approval.RequestedAt,
                    [new("Approval request", $"/workspace/settings/access?approval={Uri.EscapeDataString(row.Approval.Id)}")],
                    Title: row.Text.Sentence)
                    { RequiresPersonalApproval = true, Due = DecisionDue.Approval(row.Approval.ExpiresAt) })).ToList();
}
