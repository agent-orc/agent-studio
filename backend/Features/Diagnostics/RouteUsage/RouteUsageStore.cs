using System.Globalization;
using System.Text.Json;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Durable per-route call counts (AGT-4739). Each key is a route template,
/// an HTTP method and a caller class; it keeps totals per status class, the
/// first and last call, and daily buckets for <see cref="DailyRetention"/>.
/// Older daily buckets are dropped; the totals keep every call since
/// <see cref="RouteUsageDocument.CountingSince"/> and the audit-log seed.
///
/// <para>
/// The store holds no user identity, query value or body: callers hand it a
/// template from endpoint metadata, a method, a caller class and a status.
/// Counts live in memory and <see cref="Flush"/> writes the whole document
/// atomically (temporary file, then rename) under
/// <c>&lt;TaskRepository&gt;/.runtime/route-usage/</c>, so they survive deploys
/// and restarts. A crash loses at most the calls since the last flush.
/// The number of keys is bounded by the routes the host maps, the methods,
/// five caller classes and one unmatched template; <see cref="MaxKeys"/> caps it.
/// </para>
/// </summary>
public sealed class RouteUsageStore
{
    public const int SchemaVersion = 1;
    public const string FileName = "route-usage.json";
    /// <summary>The template of an <c>/api</c> or <c>/hubs</c> request no route matched.</summary>
    public const string UnmatchedTemplate = "(unmatched)";
    public const int MaxKeys = 20_000;
    public static readonly TimeSpan DailyRetention = TimeSpan.FromDays(180);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _folder;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private readonly Dictionary<(string Method, string Template, string CallerClass), RouteUsageRecord> _records = new();
    private RouteUsageDocument _document;
    private bool _dirty;

    public RouteUsageStore(IConfiguration configuration, ILogger<RouteUsageStore> logger, TimeProvider clock)
        : this(FolderFor(configuration), clock, logger)
    {
    }

    internal RouteUsageStore(string folder, TimeProvider clock, ILogger? logger = null)
    {
        _folder = folder;
        _clock = clock;
        _logger = logger;
        _document = Load();
        foreach (var record in _document.Routes)
            _records[(record.Method, record.Template, record.CallerClass)] = record;
    }

    public string FilePath => Path.Combine(_folder, FileName);

    public DateTime CountingSince { get { lock (_gate) return _document.CountingSince; } }

    public RouteUsageSeedInfo? Seed { get { lock (_gate) return _document.Seed; } }

    public static string FolderFor(IConfiguration configuration)
    {
        var taskRepo = configuration["TaskRepository"];
        var runtime = !string.IsNullOrWhiteSpace(taskRepo)
            ? Path.Combine(taskRepo, ".runtime")
            : Path.Combine(AppContext.BaseDirectory, "runtime");
        return Path.Combine(runtime, "route-usage");
    }

    /// <summary>Counts one call at the current time.</summary>
    public void Record(string method, string template, string callerClass, int status, bool viaAlias)
        => Add(method, template, callerClass, StatusClass(status), viaAlias, _clock.GetUtcNow().UtcDateTime, 1);

    /// <summary>
    /// Merges the audit-log import once. The import covers only entries
    /// before <see cref="CountingSince"/>, so no call is counted twice.
    /// Returns false when a seed was already applied.
    /// </summary>
    public bool ApplySeed(RouteUsageSeedInfo info, IEnumerable<RouteUsageSeedCall> calls)
    {
        lock (_gate)
        {
            if (_document.Seed is not null) return false;
            foreach (var call in calls)
                AddLocked(call.Method, call.Template, call.CallerClass, StatusClass(call.Status), false, call.At, 1);
            _document.Seed = info;
            _dirty = true;
            return true;
        }
    }

    /// <summary>A deep copy of the stored keys, for the report.</summary>
    public RouteUsageDocument Snapshot()
    {
        lock (_gate)
        {
            _document.Routes = _records.Values.ToList();
            return JsonSerializer.Deserialize<RouteUsageDocument>(JsonSerializer.Serialize(_document, Json), Json)!;
        }
    }

    /// <summary>Writes the counts when they changed. Returns false when the write failed; the counts stay in memory.</summary>
    public bool Flush()
    {
        string text;
        lock (_gate)
        {
            if (!_dirty) return true;
            var cutoff = Day(_clock.GetUtcNow().UtcDateTime - DailyRetention);
            foreach (var record in _records.Values)
                foreach (var day in record.Days.Keys.Where(day => string.CompareOrdinal(day, cutoff) < 0).ToList())
                    record.Days.Remove(day);
            _document.Routes = _records.Values
                .OrderBy(record => record.Template, StringComparer.Ordinal)
                .ThenBy(record => record.Method, StringComparer.Ordinal)
                .ThenBy(record => record.CallerClass, StringComparer.Ordinal)
                .ToList();
            text = JsonSerializer.Serialize(_document, Json);
            _dirty = false;
        }
        var temp = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(_folder);
            File.WriteAllText(temp, text);
            File.Move(temp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(error, "route_usage_flush_failed path={Path}", FilePath);
            lock (_gate) _dirty = true;
            return false;
        }
    }

    internal static string StatusClass(int status)
        => status is >= 100 and <= 599 ? (status / 100).ToString(CultureInfo.InvariantCulture) + "xx" : "5xx";

    private static string Day(DateTime at) => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void Add(string method, string template, string callerClass, string statusClass, bool viaAlias, DateTime at, long count)
    {
        lock (_gate) AddLocked(method, template, callerClass, statusClass, viaAlias, at, count);
    }

    private void AddLocked(string method, string template, string callerClass, string statusClass, bool viaAlias, DateTime at, long count)
    {
        var key = (method.ToUpperInvariant(), template, callerClass);
        if (!_records.TryGetValue(key, out var record))
        {
            if (_records.Count >= MaxKeys)
            {
                _document.DroppedRequests += count;
                _dirty = true;
                return;
            }
            record = new RouteUsageRecord
            {
                Method = key.Item1, Template = template, CallerClass = callerClass,
                Counts = new RouteUsageCounts { FirstSeenAt = at, LastSeenAt = at },
            };
            _records[key] = record;
        }
        var counts = record.Counts;
        counts.Total += count;
        counts.Statuses[statusClass] = counts.Statuses.GetValueOrDefault(statusClass) + count;
        if (viaAlias) counts.ViaAlias += count;
        if (at < counts.FirstSeenAt) counts.FirstSeenAt = at;
        if (at > counts.LastSeenAt) counts.LastSeenAt = at;
        if (at >= _clock.GetUtcNow().UtcDateTime - DailyRetention)
        {
            var day = Day(at);
            if (!record.Days.TryGetValue(day, out var bucket)) record.Days[day] = bucket = new(StringComparer.Ordinal);
            bucket[statusClass] = bucket.GetValueOrDefault(statusClass) + count;
        }
        _dirty = true;
    }

    private RouteUsageDocument Load()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        if (!File.Exists(FilePath)) return Fresh(now);
        try
        {
            var document = JsonSerializer.Deserialize<RouteUsageDocument>(File.ReadAllText(FilePath), Json);
            if (document is { SchemaVersion: SchemaVersion } && document.CountingSince != default)
            {
                document.Routes ??= [];
                return document;
            }
            _logger?.LogWarning("route_usage_unknown_schema path={Path}", FilePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger?.LogWarning(error, "route_usage_unreadable path={Path}", FilePath);
        }
        // Keep the unreadable file for inspection and start counting again;
        // the seed then imports the audit log up to the new start.
        try { File.Move(FilePath, FilePath + ".unreadable-" + now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), overwrite: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(error, "route_usage_set_aside_failed path={Path}", FilePath);
        }
        return Fresh(now);
    }

    private RouteUsageDocument Fresh(DateTime now)
    {
        _dirty = true;
        return new RouteUsageDocument { CountingSince = now };
    }
}

/// <summary>One call the audit-log import found, already mapped to its template and caller class.</summary>
public sealed record RouteUsageSeedCall(string Method, string Template, string CallerClass, int Status, DateTime At);
