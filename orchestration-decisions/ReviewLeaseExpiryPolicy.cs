namespace AgentStudio.OrchestrationDecisions;

public static class ReviewLeaseExpiryPolicy
{
    // A null delay assigns the delivery to the operator with no automatic retry.
    public static TimeSpan? RecoveryDelay(int retriesSpent, int retryBudget,
        bool previouslyExpired, IReadOnlyList<TimeSpan> retryBackoff)
        => retriesSpent >= retryBudget ? null
            : previouslyExpired ? retryBackoff[Math.Min(retriesSpent, retryBackoff.Count - 1)]
            : TimeSpan.Zero;
}
