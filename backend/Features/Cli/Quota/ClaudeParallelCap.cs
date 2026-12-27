using System.Collections.Concurrent;
using AgentStudio.CliHosting;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Cli;

/// <summary>
/// The CLI and provider sign-in one coding or review lease runs on. A null
/// <see cref="SignIn"/> means the sign-in of the claiming host is not identified.
/// </summary>
public sealed record ProviderLeaseUse(string CliType, string? SignIn);

/// <summary>
/// The installation-wide limit of heavy Claude attempts per Claude sign-in
/// (AGT-5225). The attempt authority applies it over the live leases of every
/// host. The Owner sets the value (<see cref="ClaudeParallelSetting"/>, AGT-5482);
/// the separate limit per host in <see cref="ProviderProcessAdmission"/> is fixed.
/// </summary>
public static class ClaudeParallelCap
{
    public const string Code = ProviderProcessAdmission.ClaudeBusy;

    /// <summary>
    /// Stable text per limit: the admission recorder de-duplicates on it, so it
    /// names the value in force and no current count.
    /// </summary>
    public static string Reason(int limit) =>
        $"{Code}: the shared limit of {limit} heavy Claude attempts for this Claude sign-in across all hosts is reached; "
        + "the card waits until enough of them end.";

    /// <summary>Why the claim must wait, or null when it may start. A null limit means no shared limit.</summary>
    public static string? Refusal(IEnumerable<ProviderLeaseUse> liveLeases, ProviderLeaseUse claim, int? limit)
        => claim.CliType == CliTypes.Claude && limit is { } value
           && liveLeases.Count(live => live.CliType == CliTypes.Claude && MaySignInAlike(live.SignIn, claim.SignIn)) >= value
            ? Reason(value) : null;

    /// <summary>The admission decision a refused claim records: the resolved route, held back.</summary>
    public static QuotaAdmissionPlan Hold(QuotaAdmissionPlan route, string reason) => route with
    {
        Outcome = QuotaAdmissionOutcome.Throttle,
        Reason = reason,
        ReasonCode = Code,
        IsFallback = false,
        ModelFallback = null,
        NextResetAt = null,
        NearbyResetWait = false,
        // The receipt of the launch decision does not describe this hold.
        SelectionEventId = null,
    };

    // Managed hosts sign in with an environment token that names no account, so
    // an unidentified sign-in may be any of them and counts with every other.
    private static bool MaySignInAlike(string? left, string? right)
        => left is null || right is null || string.Equals(left, right, StringComparison.Ordinal);
}

/// <summary>
/// The sign-in each runner last named in its quota claim, by the same
/// subscription digest that groups quota readings. Held in memory: a runner
/// repeats its claim every 30 seconds, and until then it is unidentified.
/// </summary>
public sealed class RunnerSignInRegistry
{
    private readonly ConcurrentDictionary<(string RunnerId, string Provider), string> _signIns = new();

    public void Observe(string runnerId, string provider, string? subscriptionKey)
    {
        if (!HostQuotaCoordinator.SupportsProvider(provider)) return;
        if (HostQuotaCoordinator.Valid(provider, subscriptionKey)
            && subscriptionKey != ProviderAccountDigest.Create(provider, null))
            _signIns[(runnerId, provider)] = subscriptionKey!;
        else
            _signIns.TryRemove((runnerId, provider), out _);
    }

    public ProviderLeaseUse Use(string runnerId, string? cliType)
    {
        var provider = CliTypes.Normalize(cliType);
        return new(provider, _signIns.GetValueOrDefault((runnerId, provider)));
    }
}
