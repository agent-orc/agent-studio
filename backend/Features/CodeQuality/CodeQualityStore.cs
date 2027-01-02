using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.CodeQualityMetrics;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Shared;

namespace AgentStudio.CodeQuality;

/// <summary>
/// Item 11: one JSON file per measurement, beside the full check history. A per-project
/// <c>latest.json</c> pointer answers `latest`/`files`/`dependencies` without listing the
/// directory. Replaying the same commit keeps the first record (no second file, pointer unmoved).
/// </summary>
public sealed class CodeQualityStore(string root, TimeProvider clock)
{
    private const int RetentionDays = 365;
    private readonly object _writer = new();
    private DateOnly _lastSweep;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // Summary reads skip the per-file table and its large arrays of repository paths.
    private static readonly JsonSerializerOptions SummaryJson = new(Json)
    {
        Converters = { new SkipFileTable() }
    };

    private sealed class SkipFileTable : JsonConverter<IReadOnlyList<FileMetrics>>
    {
        public override IReadOnlyList<FileMetrics> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            reader.Skip();
            return [];
        }

        public override void Write(Utf8JsonWriter writer, IReadOnlyList<FileMetrics> files, JsonSerializerOptions options) =>
            throw new NotSupportedException("The summary projection is read-only.");
    }

    private string ProjectDir(string project) => Path.Combine(root, SafeSegment(project));

    private static string SafeSegment(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private static string MeasurementPath(string dir, string commit) => Path.Combine(dir, commit + ".json");

    private static string PointerPath(string dir) => Path.Combine(dir, "latest.json");

    private static readonly TimeSpan Window = TimeSpan.FromHours(12);
    private sealed record Reservation(string Commit, DateTimeOffset Started);
    private static string ReservationPath(string dir) => Path.Combine(dir, "pending");

    // A pending record doubles as the recovery marker between the two durable writes.
    private Reservation? Recover(string dir)
    {
        var path = ReservationPath(dir);
        if (!File.Exists(path)) return null;
        var pending = JsonSerializer.Deserialize<Reservation>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Invalid code quality reservation.");
        if (ReadMeasurement(dir, pending.Commit, Json) is not null)
        {
            AtomicWrite(PointerPath(dir), new CodeQualityLatestPointer(pending.Commit));
            File.Delete(path);
            return null;
        }
        return pending;
    }

    private static string? Blocked(CodeQualityRecord? latest, Reservation? pending, string commit, DateTimeOffset now)
    {
        if (latest is not null && now - latest.RecordedAtUtc < Window)
            return "measured another commit within the last 12 hours";
        if (pending is not null && now - pending.Started < Window && pending.Commit != commit)
            return "another measurement is in progress";
        return null;
    }

    public (CodeQualityRecord? Latest, string? Reason) Reserve(string project, string commit, DateTimeOffset now)
    {
        var dir = ProjectDir(project);
        commit = commit.ToLowerInvariant();
        lock (_writer)
        {
            var pending = Recover(dir);
            var latest = Latest(project);
            if (latest?.Measurement.Commit == commit || ReadMeasurement(dir, commit, Json) is not null)
                return (latest, "already measured");
            if (pending?.Commit == commit && now - pending.Started < Window)
                return (latest, "measurement in progress");
            var reason = Blocked(latest, pending, commit, now);
            if (reason is not null) return (latest, reason);
            AtomicWrite(ReservationPath(dir), new Reservation(commit, now));
            return (latest, null);
        }
    }

    public enum SaveResult { Stored, Replay, Conflict }

    public SaveResult Save(string project, MeasurementResult measurement)
    {
        var dir = ProjectDir(project);
        var commit = measurement.Commit.ToLowerInvariant();
        lock (_writer)
        {
            var pending = Recover(dir);
            var now = clock.GetUtcNow();
            var path = MeasurementPath(dir, commit);
            var latest = Latest(project);
            if (ReadMeasurement(dir, commit, Json) is { } original)
            {
                // Older stores may have written a record without a recovery marker.
                if (latest is null || original.RecordedAtUtc > latest.RecordedAtUtc)
                    AtomicWrite(PointerPath(dir), new CodeQualityLatestPointer(commit));
                return SaveResult.Replay;
            }
            if (Blocked(latest, pending, commit, now) is not null) return SaveResult.Conflict;
            AtomicWrite(ReservationPath(dir), new Reservation(commit, now));
            AtomicWrite(path, new CodeQualityRecord(project, now, measurement with { Commit = commit }, measurement.Files.Count));
            AtomicWrite(PointerPath(dir), new CodeQualityLatestPointer(commit));
            File.Delete(ReservationPath(dir));
            return SaveResult.Stored;
        }
    }

    public CodeQualityRecord? Latest(string project) => Latest(project, Json);

    internal CodeQualityRecord? Summary(string project) => Latest(project, SummaryJson);

    private CodeQualityRecord? Latest(string project, JsonSerializerOptions options)
    {
        var dir = ProjectDir(project);
        var pointerPath = PointerPath(dir);
        if (!File.Exists(pointerPath)) return null;
        var pointer = JsonSerializer.Deserialize<CodeQualityLatestPointer>(File.ReadAllText(pointerPath), Json);
        return pointer?.Commit is null ? null : ReadMeasurement(dir, pointer.Commit, options);
    }

    public CodeQualityRecord? Read(string project, string commit) => ReadMeasurement(ProjectDir(project), commit, Json);

    private static CodeQualityRecord? ReadMeasurement(string dir, string commit, JsonSerializerOptions options)
    {
        var path = MeasurementPath(dir, commit);
        var record = ReadReport<CodeQualityRecord>(path, options);
        if (record?.Measurement is null || !string.Equals(record.Measurement.Commit, commit, StringComparison.OrdinalIgnoreCase))
            return null;
        // Older records need the files for the exact count and the current dependency graph.
        if (options == SummaryJson && (record.FileCount is null ||
            record.Measurement.Features is null || record.Measurement.Links is null))
            return ReadReport<CodeQualityRecord>(path, Json);
        return record;
    }

    private static T? ReadReport<T>(string path, JsonSerializerOptions options) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            ReadOnlySpan<byte> data = File.ReadAllBytes(path);
            if (data.StartsWith(Encoding.UTF8.Preamble))
                data = data[Encoding.UTF8.Preamble.Length..];
            return JsonSerializer.Deserialize<T>(data, options);
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, $"Unreadable code quality report {path}");
            return null;
        }
    }

    // Sortable UTC timestamps keep coverage independent of the measurement reservation and pointer.
    // Publishing one immutable file also makes an interrupted upload safe to replay.
    private string CoverageDir(string project) => Path.Combine(ProjectDir(project), "coverage");

    public void SaveCoverage(string project, CoverageUpload upload)
    {
        lock (_writer)
        {
            var name = FormattableString.Invariant($"{upload.MeasuredAtUtc.UtcTicks:D19}-{upload.Commit}.json");
            var path = Path.Combine(CoverageDir(project), name);
            if (ReadCoverage(path) is null) AtomicWrite(path, upload);
        }
    }

    public CoverageUpload? Coverage(string project, string? commit)
    {
        lock (_writer)
        {
            var dir = CoverageDir(project);
            if (!Directory.Exists(dir)) return null;
            var files = Directory.GetFiles(dir, "*.json");
            return NewestCoverage(files, commit).Upload;
        }
    }

    /// <summary>
    /// Names the reports <see cref="Latest(string)"/> and <see cref="Coverage"/> answer from, without reading them.
    /// Reports never change once written, so equal keys mean equal reports.
    /// </summary>
    internal string ReportKey(string project)
    {
        lock (_writer)
        {
            var dir = ProjectDir(project);
            var pointer = PointerPath(dir);
            var measurement = File.Exists(pointer) ? File.ReadAllText(pointer) : "";
            var coverage = CoverageDir(project);
            var runs = Directory.Exists(coverage) ? Directory.GetFiles(coverage, "*.json") : [];
            return $"{measurement}\n{runs.Length}\n{Path.GetFileName(runs.Max(StringComparer.Ordinal))}";
        }
    }

    private static CoverageUpload? ReadCoverage(string path) =>
        ReadReport<CoverageUpload>(path, Json) is { Commit: not null, Files: not null, IncompleteSuites: not null } upload
            ? upload : null;

    private static (string? Path, CoverageUpload? Upload) NewestCoverage(string[] files, string? commit)
    {
        var candidates = files.OrderByDescending(path => commit is not null &&
                path.EndsWith($"-{commit}.json", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(path => path, StringComparer.Ordinal);
        foreach (var path in candidates)
            if (ReadCoverage(path) is { } upload) return (path, upload);
        return (null, null);
    }

    /// <summary>Deletes measurement files older than the retention window. At most once a day
    /// (mirrors <c>FullCheckStore</c>'s sweep guard), and never the file the pointer names.</summary>
    public void Prune()
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        lock (_writer)
        {
            if (_lastSweep == today) return;
            if (!Directory.Exists(root)) return;
            var cutoffUtc = clock.GetUtcNow().UtcDateTime.AddDays(-RetentionDays);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                Recover(dir);
                var coverage = Path.Combine(dir, "coverage");
                if (Directory.Exists(coverage))
                {
                    var runs = Directory.GetFiles(coverage, "*.json");
                    var newest = NewestCoverage(runs, null).Path;
                    foreach (var run in runs)
                        if (run != newest && File.GetLastWriteTimeUtc(run) < cutoffUtc) File.Delete(run);
                }
                var pointerPath = PointerPath(dir);
                var keep = File.Exists(pointerPath)
                    ? JsonSerializer.Deserialize<CodeQualityLatestPointer>(File.ReadAllText(pointerPath), Json)?.Commit
                    : null;
                foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
                {
                    if (path == pointerPath || Path.GetFileNameWithoutExtension(path) == keep) continue;
                    if (File.GetLastWriteTimeUtc(path) < cutoffUtc) File.Delete(path);
                }
            }
            _lastSweep = today;
        }
    }

    private static void AtomicWrite<T>(string path, T value) =>
        DurableFile.WriteAllText(path, JsonSerializer.Serialize(value, Json));
}
