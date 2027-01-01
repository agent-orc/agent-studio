namespace AgentStudio.TaskServer;

/// <summary>Body of the backend-only sync call that refreshes <see cref="CodexRunsPerSignInCache"/>.</summary>
public sealed record CodexRunsPerSignInCacheUpdateRequest(int? Global, IReadOnlyDictionary<string, int> HostOverrides);

/// <summary>
/// AGT-5789: the Studio-set codex-runs-per-sign-in policy, mirrored into the standalone Task
/// Server by <c>PUT /api/v1/codex-runs-per-sign-in-cache</c> so the versioned claim plane
/// (<see cref="TaskServerStore.ClaimAsync"/>) can echo it without a dependency on Studio's own
/// model-selection-policy store, which lives in a different deployable. Backend pushes on every
/// successful write to <c>/api/cli/quota/codex-runs-per-sign-in</c> and on a short interval, so a
/// stale or never-synced cache degrades to "no choice" (null) rather than to a wrong value.
/// </summary>
public sealed class CodexRunsPerSignInCache
{
    private readonly object _gate = new();
    private int? _global;
    private Dictionary<string, int> _hostOverrides = new(StringComparer.OrdinalIgnoreCase);

    public void Update(int? global, IReadOnlyDictionary<string, int> hostOverrides)
    {
        var normalized = new Dictionary<string, int>(hostOverrides, StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            _global = global;
            _hostOverrides = normalized;
        }
    }

    /// <summary>The host's own override, else the all-hosts value, else null ("no choice").</summary>
    public int? ResolveForHost(string hostId)
    {
        lock (_gate)
            return _hostOverrides.TryGetValue(hostId, out var hostLimit) ? hostLimit : _global;
    }
}
