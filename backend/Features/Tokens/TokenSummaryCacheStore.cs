using System.Text;
using System.Text.Json;

namespace AgentStudio.Tokens;

/// <summary>
/// Persists the workspace <see cref="TokenSummaryAggregate"/> so the
/// status-bar usage modal renders last-known totals on app start, before
/// any per-project poll has completed. Stored at
/// <c>&lt;TaskRepository&gt;/.runtime/workspace-token-aggregate-cache.json</c> (or
/// <c>AppContext.BaseDirectory/runtime/</c> without a TaskRepository),
/// written atomically via .tmp + rename. The snapshot is valid for the
/// watched project names and paths captured by its refresh.
/// </summary>
public sealed class TokenSummaryCacheStore
{
    private readonly ILogger<TokenSummaryCacheStore> _logger;
    private readonly string _path;
    private readonly object _writeLock = new();

    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public TokenSummaryCacheStore(IConfiguration config, ILogger<TokenSummaryCacheStore> logger)
    {
        _logger = logger;
        var taskRepo = config["TaskRepository"];
        var baseDir = !string.IsNullOrWhiteSpace(taskRepo)
            ? Path.Combine(taskRepo, ".runtime")
            : Path.Combine(AppContext.BaseDirectory, "runtime");
        try { Directory.CreateDirectory(baseDir); } catch (Exception __ex) { SilentCatch.Note(__ex, "TokenSummaryCacheStore: best-effort"); /* best-effort */ }
        // The old cache file could contain a scoped aggregate with no scope metadata.
        _path = Path.Combine(baseDir, "workspace-token-aggregate-cache.json");
    }

    public TokenSummaryAggregate? Read(IReadOnlyList<WatchPathEntry> projects)
    {
        if (!File.Exists(_path)) return null;
        try
        {
            var raw = File.ReadAllText(_path);
            var cached = JsonSerializer.Deserialize<CacheEntry>(raw, ReadOpts);
            return cached?.Projects is { } cachedProjects && cachedProjects.SequenceEqual(ProjectScope(projects))
                ? cached.Aggregate
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read token-aggregate cache at {Path}", _path);
            return null;
        }
    }

    public void Write(IReadOnlyList<WatchPathEntry> projects, TokenSummaryAggregate aggregate)
    {
        try
        {
            var json = JsonSerializer.Serialize(new CacheEntry(ProjectScope(projects), aggregate), WriteOpts);
            lock (_writeLock)
            {
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, _path, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist token-aggregate cache to {Path}", _path);
        }
    }

    public void Invalidate()
    {
        try
        {
            lock (_writeLock)
            {
                if (File.Exists(_path)) File.Delete(_path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to invalidate token-aggregate cache at {Path}", _path);
        }
    }

    private static CachedProject[] ProjectScope(IReadOnlyList<WatchPathEntry> projects)
        => projects.Select(project => new CachedProject(project.Name, project.Path))
            .OrderBy(project => project.Name, StringComparer.Ordinal)
            .ThenBy(project => project.Path, StringComparer.Ordinal)
            .ToArray();

    private sealed record CachedProject(string Name, string Path);

    private sealed record CacheEntry(CachedProject[] Projects, TokenSummaryAggregate Aggregate);
}
