using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public static class ReviewCheckoutRetryPolicy
{
    private const int MaximumAttempts = 3;

    public static bool Exhausted(string? classification, int attemptNumber)
        => classification == ReviewCheckoutReadPolicy.FailureClassification && attemptNumber >= MaximumAttempts;

    public static bool FailedOnHost(string? classification, string? failedHost, string claimingHost)
        => classification == ReviewCheckoutReadPolicy.FailureClassification
            && string.Equals(failedHost, claimingHost, StringComparison.Ordinal);

    /// <summary>
    /// Whether a checkout-read retry must avoid the claiming executor's host
    /// (AGT-4652). The exclusion holds only while the executor would run Codex
    /// checkout reads on a sandbox proof that is not newer than the host's last
    /// failure in the chain. Without a proof the claim routes those steps to
    /// another provider or skips the plan, so the failed sandbox is not used.
    /// A proof established after the failure (a restarted daemon whose startup
    /// probe read the file) shows the cause was resolved on that host.
    /// Several review containers can share one host ID, so a permanent
    /// exclusion left retries without any eligible executor.
    /// </summary>
    /// <param name="lastFailureOnHostAt">When the chain last failed a checkout read on this host; null when it never did.</param>
    /// <param name="checkoutReadProvenSince">When the executor's current checkout-read proof was established; null without a proof.</param>
    public static bool ExcludesHost(DateTime? lastFailureOnHostAt, DateTime? checkoutReadProvenSince)
        => lastFailureOnHostAt is { } failedAt
            && checkoutReadProvenSince is { } provenSince
            && provenSince <= failedAt;
}
