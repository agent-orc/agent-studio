using AgentStudio.Diagnostics;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Shared;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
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
public sealed partial class ToolUseDigestStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root;
    private readonly object _writeGate = new();
    private readonly ConcurrentDictionary<string, ((long Length, long Ticks) Stamp, IReadOnlyList<ToolUseDigest> Rows)> _memo =
        new(StringComparer.Ordinal);

    public ToolUseDigestStore(string root, TimeProvider? time = null)
    {
        _root = root;
        _time = time ?? TimeProvider.System;
        DeployedAt = DeploymentTime();
    }

    public string Root => _root;

    public void Append(ToolUseDigest digest) => AppendMany([digest]);

    public void AppendMany(IReadOnlyCollection<ToolUseDigest> digests)
    {
        if (digests.Count == 0) return;
        lock (_writeGate)
        {
            Directory.CreateDirectory(_root);
            var deferred = RecoverPending(static _ => true);
            ExceptionDispatchInfo? publicationFailure = null;
            var now = _time.GetUtcNow().UtcDateTime;
            foreach (var day in digests.GroupBy(d => DayOf(d.StartedAt)))
            {
                // Older backfill days cannot change the rolling sample. Keep their single durable flush.
                if (day.Key < (now - ToolUseOutlierPolicy.Window).Date)
                {
                    AppendDay(day.Key, day);
                    continue;
                }
                foreach (var digest in day)
                {
                    now = _time.GetUtcNow().UtcDateTime;
                    if (!InWindow(digest, now))
                    {
                        AppendDay(day.Key, [digest]);
                        continue;
                    }

                    var pending = new Pending(now, digest, deferred);
                    _writer.WriteJson(PendingPath, pending, Json);
                    AppendDay(day.Key, [digest]);
                    var crossings = Evaluate(pending);
                    try
                    {
                        if (crossings.Count > 0) PublishDay(now.Date, crossings);
                    }
                    catch (Exception ex) when (IsPublicationFailure(ex))
                    {
                        // Finish storing the batch before reporting the failed publication.
                        publicationFailure ??= ExceptionDispatchInfo.Capture(ex);
                        deferred.AddRange(crossings);
                    }
                    if (deferred.Count == 0) File.Delete(PendingPath);
                }
            }
            publicationFailure?.Throw();
        }
    }

    private void AppendDay(DateTime day, IEnumerable<ToolUseDigest> rows)
    {
        // A leading newline separates the batch from a torn prior append.
        var builder = new StringBuilder("\n");
        foreach (var row in rows)
            builder.Append(JsonSerializer.Serialize(row, Json)).Append('\n');
        using var stream = new FileStream(PathFor(day), FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(Encoding.UTF8.GetBytes(builder.ToString()));
        stream.Flush(flushToDisk: true);
    }

    /// <summary>Digests whose attempt started in <c>[from, to)</c>, newest line per attempt id.</summary>
    public IReadOnlyList<ToolUseDigest> Read(DateTime? from, DateTime to) => Read(from, to, null);

    private IReadOnlyList<ToolUseDigest> Read(DateTime? from, DateTime to, string? projectPath)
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
                if (projectPath is not null && !WatchPathComparison.PathsEqual(projectPath, row.WatchPath)) continue;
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
