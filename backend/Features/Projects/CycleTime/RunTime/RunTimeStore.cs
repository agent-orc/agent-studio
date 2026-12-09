using AgentStudio.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Projects.CycleTime.RunTime;

/// <summary>
/// Durable home of the computed run-time breakdowns: one JSON line per
/// breakdown in a per-day file (<c>&lt;root&gt;/yyyy-MM-dd.jsonl</c>, the UTC
/// day the attempt started) under the installation's local state root. A
/// recomputation appends a newer line; readers keep the newest line per kind
/// and attempt. Files are memoised against their length and write time, so a
/// warm report reads nothing from disk and a cold one reads only the window's
/// day files, never a task folder.
/// </summary>
public sealed class RunTimeStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root;
    private readonly object _writeGate = new();
    private readonly ConcurrentDictionary<string, ((long Length, long Ticks) Stamp, IReadOnlyList<RunTimeBreakdown> Rows)> _memo =
        new(StringComparer.Ordinal);

    public RunTimeStore(string root) => _root = root;

    public string Root => _root;

    public static string Key(string kind, string attemptId) => kind + "|" + attemptId;

    public void Append(RunTimeBreakdown breakdown) => AppendMany([breakdown]);

    public void AppendMany(IReadOnlyCollection<RunTimeBreakdown> breakdowns)
    {
        if (breakdowns.Count == 0) return;
        lock (_writeGate)
        {
            Directory.CreateDirectory(_root);
            foreach (var day in breakdowns.GroupBy(b => DayOf(b.StartedAt)))
            {
                var builder = new StringBuilder();
                foreach (var breakdown in day)
                    builder.Append(JsonSerializer.Serialize(breakdown, Json)).Append('\n');
                using var stream = new FileStream(PathFor(day.Key), FileMode.Append, FileAccess.Write, FileShare.Read);
                var bytes = Encoding.UTF8.GetBytes(builder.ToString());
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
        }
    }

    /// <summary>
    /// Breakdowns whose attempt started in <c>[from, to)</c>, newest line per
    /// kind and attempt. <paramref name="from"/> null reads every day file.
    /// </summary>
    public IReadOnlyList<RunTimeBreakdown> Read(DateTime? from, DateTime to)
    {
        if (!Directory.Exists(_root)) return [];
        var firstDay = from is null ? (DateTime?)null : DayOf(from.Value);
        var lastDay = DayOf(to);
        var latest = new Dictionary<string, RunTimeBreakdown>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(_root, "*.jsonl"))
        {
            if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day))
                continue;
            if (firstDay is not null && day < firstDay.Value || day > lastDay) continue;
            foreach (var row in ReadFile(path))
            {
                if (from is not null && row.StartedAt < from.Value || row.StartedAt >= to) continue;
                var key = Key(row.Kind, row.AttemptId);
                if (!latest.TryGetValue(key, out var existing) || row.ComputedAt >= existing.ComputedAt)
                    latest[key] = row;
            }
        }
        return latest.Values.ToList();
    }

    private IReadOnlyList<RunTimeBreakdown> ReadFile(string path)
    {
        var info = new FileInfo(path);
        var stamp = (info.Length, info.LastWriteTimeUtc.Ticks);
        if (_memo.TryGetValue(path, out var memo) && memo.Stamp == stamp) return memo.Rows;
        var rows = new List<RunTimeBreakdown>();
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<RunTimeBreakdown>(line, Json) is { } row) rows.Add(Normalize(row));
                }
                catch (JsonException ex)
                {
                    SilentCatch.Note(ex, "RunTimeStore: a line torn by a crash mid-append is skipped; the backfill recomputes its attempt.");
                }
            }
        }
        _memo[path] = (stamp, rows);
        return rows;
    }

    private static RunTimeBreakdown Normalize(RunTimeBreakdown row) => row with
    {
        StartedAt = Utc(row.StartedAt),
        FinishedAt = row.FinishedAt is { } finished ? Utc(finished) : null,
        ComputedAt = Utc(row.ComputedAt),
        Checks = row.Checks.Select(c => c with { StartedAt = Utc(c.StartedAt) }).ToList(),
    };

    private string PathFor(DateTime day) => Path.Combine(_root, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

    private static DateTime DayOf(DateTime value) => Utc(value).Date;

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
