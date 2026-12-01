namespace AgentStudio.Tasks;

/// <summary>
/// AGT-4692: how far one remote coding claim walks the Ready queue. A card
/// skipped for quota admission, capability, or overlap keeps its position;
/// the claim continues to the next card in queue order until it finds one it
/// can launch, the queue ends, or this bound is reached.
/// </summary>
public static class RemoteClaimScan
{
    /// <summary>Candidates one claim evaluates at most, well above a handful of quota waits at the head.</summary>
    public const int MaxCandidates = 128;
}
