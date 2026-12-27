using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

/// <summary>The sign-in reports of one registered runner role for one provider.</summary>
public sealed record ProviderSignInReport(
    string HostId, string RunnerName, bool ReviewRole, DateTime LastSeenAt, string Provider, ProviderSignInRun Run);

/// <summary>
/// AGT-5480: remembers per runner and provider since when the advertised
/// sign-in state holds. An advertisement time moves every minute, so the
/// snapshot alone cannot tell how long a sign-in is invalid. The memory
/// survives a runner restart (the machine keeps its sign-in) but not a restart
/// of this process. The registry calls it under its own lock.
/// </summary>
internal sealed class ProviderSignInTracker
{
    private const string Prefix = "provider-auth:";
    private readonly Dictionary<string, IReadOnlyDictionary<string, ProviderSignInRun>> _runs = new(StringComparer.Ordinal);

    /// <summary>Takes one advertisement; a provider it no longer names is forgotten.</summary>
    public void Observe(string runnerId, IEnumerable<Contract.CapabilityHealthDto> capabilities)
    {
        var known = Of(runnerId);
        _runs[runnerId] = capabilities.Where(item => item.Key.StartsWith(Prefix, StringComparison.Ordinal))
            .ToDictionary(item => item.Key[Prefix.Length..],
                item => MonolithTransitionAdapter.NextProviderSignIn(
                    known.GetValueOrDefault(item.Key[Prefix.Length..]), item),
                StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, ProviderSignInRun> Of(string runnerId)
        => _runs.GetValueOrDefault(runnerId) ?? new Dictionary<string, ProviderSignInRun>();
}
