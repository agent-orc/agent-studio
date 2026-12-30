namespace AgentStudio.Tasks;

/// <summary>
/// The integration branch an acceptance fetched before it took the claim gate,
/// and whether that fetch succeeded (AGT-5691).
/// </summary>
public sealed record PreparedPublication(string Branch, bool Fetched);

internal enum PublishedTipSource
{
    /// <summary>Nobody fetched this branch for the acceptance: ask the remote.</summary>
    Remote,
    /// <summary>The branch was just fetched: read its newest known tip.</summary>
    LastFetch,
    /// <summary>The fetch failed: an older tip proves nothing, and the acceptance is refused.</summary>
    Unavailable,
}

/// <summary>Where the admission under the claim gate takes the published tip from.</summary>
internal static class PublishedTipPolicy
{
    public static PublishedTipSource Decide(PreparedPublication? prepared, string branch)
        => prepared is null || !string.Equals(prepared.Branch, branch, StringComparison.Ordinal)
            ? PublishedTipSource.Remote
            : prepared.Fetched ? PublishedTipSource.LastFetch : PublishedTipSource.Unavailable;
}
