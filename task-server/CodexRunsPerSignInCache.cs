using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AgentStudio.TaskServer;

/// <summary>Body of the backend-only sync call that refreshes <see cref="CodexRunsPerSignInCache"/>.</summary>
public sealed record CodexRunsPerSignInCacheUpdateRequest(int? Global, IReadOnlyDictionary<string, int> HostOverrides);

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
    private int? _global;
    private Dictionary<string, int>? _hostOverrides;

    public CodexRunsPerSignInCache(IOptions<TaskServerOptions>? options = null)
    {
        _path = options is null ? null : Path.Combine(options.Value.ResolveDataDirectory(), "codex-runs-per-sign-in-cache.json");
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            var persisted = JsonSerializer.Deserialize<CodexRunsPerSignInCacheUpdateRequest>(File.ReadAllText(_path));
            if (persisted?.HostOverrides is null) return;
            _global = persisted.Global;
            _hostOverrides = new(persisted.HostOverrides, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public void Update(int? global, IReadOnlyDictionary<string, int> hostOverrides)
    {
        var normalized = new Dictionary<string, int>(hostOverrides, StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            Persist(global, normalized);
            _global = global;
            _hostOverrides = normalized;
        }
    }

    private void Persist(int? global, IReadOnlyDictionary<string, int> hostOverrides)
    {
        if (_path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new CodexRunsPerSignInCacheUpdateRequest(global, hostOverrides)));
            File.Move(temporary, _path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>A synchronized empty map allows a reset. A missing map means the first sync is pending.</summary>
    public (int? Limit, bool Pending) ResolveForHost(string hostId)
    {
        lock (_gate)
        {
            if (_hostOverrides is null) return (null, true);
            return (_hostOverrides.TryGetValue(hostId, out var hostLimit) ? hostLimit : _global, false);
        }
    }
}
