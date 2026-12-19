namespace AgentRunner;

internal enum WorkflowDeliveryAction
{
    Continue,
    OfferFeedback,
    Block,
}

internal sealed record WorkflowDeliveryDecision(WorkflowDeliveryAction Action, string? Reason = null);

internal static class WorkflowDeliveryPolicy
{
    internal static WorkflowDeliveryDecision Decide(
        IReadOnlyList<string> paths, bool feedbackIssued, string? recordedBlocker, bool feedbackAvailable = true)
    {
        if (recordedBlocker is not null)
            return new(WorkflowDeliveryAction.Block, recordedBlocker);

        if (paths.Count == 0)
            return new(WorkflowDeliveryAction.Continue);

        var names = string.Join(", ", paths);
        var reason = $"Workflow delivery blocked for {names}. Remove the workflow changes and record a unified diff with a reason under Owner step in JOB_RESULTS_DIR/status.md.";
        return new(feedbackIssued || !feedbackAvailable
            ? WorkflowDeliveryAction.Block
            : WorkflowDeliveryAction.OfferFeedback, reason);
    }
}
