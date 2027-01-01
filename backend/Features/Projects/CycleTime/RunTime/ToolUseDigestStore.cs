using AgentStudio.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Projects;

/// <summary>
/// Durable home of the computed tool-use digests (AGT-5769), one JSON line
/// per digest in a per-day file under the installation's local state root,
/// beside <see cref="RunTimeStore"/> but in its own root so the two stores
/// never share a day file. A recomputation appends a newer line; readers keep
/// the newest line per attempt. Files are memoised against their length and
/// write time, matching <see cref="RunTimeStore"/>.
/// </summary>
public sealed class ToolUseDigestStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root;
    private readonly object _writeGate = new();
    private readonly ConcurrentDictionary<string, ((long Length, long Ticks) Stamp, IReadOnlyList<ToolUseDigest> Rows)> _memo =
        new(StringComparer.Ordinal);

    public ToolUseDigestStore(string root) => _root = root;

    public string Root => _root;

    public void Append(ToolUseDigest digest) => AppendMany([digest]);

    public void AppendMany(IReadOnlyCollection<ToolUseDigest> digests)
    {
        if (digests.Count == 0) return;
        lock (_writeGate)
        {
            Directory.CreateDirectory(_root);
            foreach (var day in digests.GroupBy(d => DayOf(d.StartedAt)))
            {
                var builder = new StringBuilder();
                // A leading newline guards against a prior append left torn by a crash mid-write
                // (no trailing '\n' on its last line): without it, this batch's first line would
                // fuse onto that partial line and ReadFile would skip both as one invalid line.
                // The reader already ignores blank lines, so this is free when the file already
                // ends cleanly.
                builder.Append('\n');
                foreach (var digest in day)
                    builder.Append(JsonSerializer.Serialize(digest, Json)).Append('\n');
                using var stream = new FileStream(PathFor(day.Key), FileMode.Append, FileAccess.Write, FileShare.Read);
                var bytes = Encoding.UTF8.GetBytes(builder.ToString());
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
        }
    }

    /// <summary>Digests whose attempt started in <c>[from, to)</c>, newest line per attempt id.</summary>
    public IReadOnlyList<ToolUseDigest> Read(DateTime? from, DateTime to)
    {
        if (!Directory.Exists(_root)) return [];
        var firstDay = from is null ? (DateTime?)null : DayOf(from.Value);
        var lastDay = DayOf(to);
        var latest = new Dictionary<string, ToolUseDigest>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(_root, "*.jsonl"))
        {
            if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day))
                continue;
            if (firstDay is not null && day < firstDay.Value || day > lastDay) continue;
            foreach (var row in ReadFile(path))
            {
                if (from is not null && row.StartedAt < from.Value || row.StartedAt >= to) continue;
                if (!latest.TryGetValue(row.AttemptId, out var existing) || row.ComputedAt >= existing.ComputedAt)
                    latest[row.AttemptId] = row;
            }
        }
        return latest.Values.ToList();
    }

    /// <summary>Current-format attempts in <c>[from, to)</c>. Backfill older rows to recover family counts.</summary>
    public IReadOnlySet<string> ExistingAttemptIds(DateTime from, DateTime to)
        => Read(from, to).Where(d => d.BuilderVersion >= ToolUseDigestBuilder.Version)
            .Select(d => d.AttemptId).ToHashSet(StringComparer.Ordinal);

    private IReadOnlyList<ToolUseDigest> ReadFile(string path)
    {
        var info = new FileInfo(path);
        var stamp = (info.Length, info.LastWriteTimeUtc.Ticks);
        if (_memo.TryGetValue(path, out var memo) && memo.Stamp == stamp) return memo.Rows;
        var rows = new List<ToolUseDigest>();
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<ToolUseDigest>(line, Json) is { } row) rows.Add(Normalize(row));
                }
                catch (JsonException ex)
                {
                    SilentCatch.Note(ex, "ToolUseDigestStore: a line torn by a crash mid-append is skipped; the backfill recomputes its attempt.");
                }
            }
        }
        _memo[path] = (stamp, rows);
        return rows;
    }

    private static ToolUseDigest Normalize(ToolUseDigest row) => row with { StartedAt = Utc(row.StartedAt), ComputedAt = Utc(row.ComputedAt) };

    private string PathFor(DateTime day) => Path.Combine(_root, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");

    private static DateTime DayOf(DateTime value) => Utc(value).Date;

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
