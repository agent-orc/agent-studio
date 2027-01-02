using AgentStudio.Runner;
using AgentStudio.Watcher;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5480: the open sign-in requests as decisions of the Owner. The request
/// itself is a stall intervention; this source only lists it. The first link
/// is the page of the first machine.
/// </summary>
public sealed class OperatorProviderSignInFactSource(StallInterventionStore requests) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.ProviderSignInRequired];

    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc)
        => requests.OpenSignInRequests().Select(request => new OperatorDecisionFact(
            OperatorDecisionTypes.ProviderSignInRequired,
            $"{OperatorDecisionTypes.ProviderSignInRequired}|{request.Id}", null, null, request.Proposal ?? request.Why,
            request.SignInHosts.Min(host => host.SinceUtc),
            request.SignInHosts.Select(host => new OperatorEvidenceLink($"Open {host.Name}",
                $"/workspace/settings/environment?host={Uri.EscapeDataString(host.HostId)}")).ToArray(),
            Title: MonolithTransitionAdapter.SignInTitle(request.Provider ?? string.Empty, request.SignInHosts))).ToArray();
}
