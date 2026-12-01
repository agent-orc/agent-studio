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
    /// A failed host needs a ready checkout-read probe that began after its
    /// last failure in the chain. Both times are recorded by the authority.
    /// </summary>
    public static bool ExcludesHost(DateTime? lastFailureOnHostAt, DateTime? checkoutReadProbeIssuedAt)
        => lastFailureOnHostAt is { } failedAt
            && (checkoutReadProbeIssuedAt is null || checkoutReadProbeIssuedAt <= failedAt);
}
