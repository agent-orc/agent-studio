using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

/// <summary>Body of the backend-only sync call that refreshes <see cref="CodexRunsPerSignInCache"/>.</summary>
public sealed record CodexRunsPerSignInCacheUpdateRequest(
    int? Global, IReadOnlyDictionary<string, int> HostOverrides, long? Version = null);

/// <summary>
/// AGT-5789: the Studio-set codex-runs-per-sign-in policy, mirrored into the standalone Task
/// Server by <c>PUT /api/v1/codex-runs-per-sign-in-cache</c> so the versioned claim plane
/// (<see cref="TaskServerStore.ClaimAsync"/>) can echo it without a dependency on Studio's own
/// model-selection-policy store, which lives in a different deployable. Backend pushes on every
/// successful write to <c>/api/cli/quota/codex-runs-per-sign-in</c> and on a short interval. The
/// in-memory cache alone would reset to "no choice" (null) across a Task Server restart, and a
/// poll answered in that gap could hand out more runs than the actually-stored, lower policy
/// allows - so every update is also mirrored to disk and reloaded at construction, keeping the
/// last authoritative answer in force until the next push (possibly itself "no choice", an
/// explicit reset) replaces it.
/// </summary>
public sealed class CodexRunsPerSignInCache
{
    private readonly object _gate = new();
    private readonly string? _path;
    private CodexRunsPerSignInCacheUpdateRequest? _policy;

    public CodexRunsPerSignInCache(IOptions<TaskServerOptions>? options = null)
    {
        _path = options is null ? null : Path.Combine(options.Value.ResolveDataDirectory(), "codex-runs-per-sign-in-cache.json");
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            var persisted = JsonSerializer.Deserialize<CodexRunsPerSignInCacheUpdateRequest>(File.ReadAllText(_path));
            if (persisted?.HostOverrides is null) return;
            _policy = Normalize(persisted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private static CodexRunsPerSignInCacheUpdateRequest Normalize(CodexRunsPerSignInCacheUpdateRequest policy)
        => policy with { HostOverrides = new Dictionary<string, int>(policy.HostOverrides, StringComparer.OrdinalIgnoreCase) };

    public void Update(CodexRunsPerSignInCacheUpdateRequest request)
    {
        lock (_gate)
        {
            // Legacy snapshots have no version. Once Studio sends a revision, a delayed
            // unversioned push or a replay cannot replace it.
            if (_policy?.Version is long current && (request.Version is not long incoming || incoming <= current))
                return;
            var next = Normalize(request);
            Persist(next);
            _policy = next;
        }
    }

    private void Persist(CodexRunsPerSignInCacheUpdateRequest policy)
    {
        if (_path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(policy));
            File.Move(temporary, _path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>A synchronized empty map allows a reset. A missing map means the first sync is pending.</summary>
    public (int? Limit, bool Pending) ResolveForHost(string hostId)
    {
        lock (_gate)
        {
            if (_policy is null) return (null, true);
            return (_policy.HostOverrides.TryGetValue(hostId, out var hostLimit) ? hostLimit : _policy.Global, false);
        }
    }
}
