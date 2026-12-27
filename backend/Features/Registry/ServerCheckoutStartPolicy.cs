namespace AgentStudio.Registry;

/// <summary>When a saved repository URL leads to a server checkout without a second action (AGT-5513).</summary>
internal static class ServerCheckoutStartPolicy
{
    /// <summary>
    /// A project that has no checkout gets one for its new URL. Where the host can
    /// issue no token, the Owner starts it, as before.
    /// </summary>
    internal static bool StartsOnSave(string? previousUrl, string? url, bool archived, bool hasCheckout, bool hostIssuesTokens)
        => url is not null && !string.Equals(url, previousUrl, StringComparison.Ordinal)
            && !archived && !hasCheckout && hostIssuesTokens;

    /// <summary>A clone that failed for a URL the Owner replaced meanwhile runs again for the current one.</summary>
    internal static bool ClonesAgain(bool failed, string? attemptedUrl, string? currentUrl, bool hasCheckout)
        => failed && currentUrl is not null && !string.Equals(attemptedUrl, currentUrl, StringComparison.Ordinal) && !hasCheckout;
}
