using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.CodeQualityMetrics;
using AgentStudio.Infrastructure.Persistence;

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

    private string ProjectDir(string project) => Path.Combine(root, SafeSegment(project));

    private static string SafeSegment(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private static string MeasurementPath(string dir, string commit) => Path.Combine(dir, commit + ".json");

    private static string PointerPath(string dir) => Path.Combine(dir, "latest.json");

    /// <summary>Returns false when this commit already has a record (the replay case).</summary>
    public bool Save(string project, MeasurementResult measurement)
    {
        var dir = ProjectDir(project);
        lock (_writer)
        {
            Directory.CreateDirectory(dir);
            var path = MeasurementPath(dir, measurement.Commit);
            if (File.Exists(path)) return false;
            var record = new CodeQualityRecord(project, clock.GetUtcNow(), measurement);
            AtomicWrite(path, record);
            AtomicWrite(PointerPath(dir), new CodeQualityLatestPointer(measurement.Commit));
            return true;
        }
    }

    public CodeQualityRecord? Latest(string project)
    {
        var dir = ProjectDir(project);
        var pointerPath = PointerPath(dir);
        if (!File.Exists(pointerPath)) return null;
        var pointer = JsonSerializer.Deserialize<CodeQualityLatestPointer>(File.ReadAllText(pointerPath), Json);
        return pointer?.Commit is null ? null : Read(project, pointer.Commit);
    }

    public CodeQualityRecord? Read(string project, string commit)
    {
        var path = MeasurementPath(ProjectDir(project), commit);
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<CodeQualityRecord>(File.ReadAllText(path), Json);
    }

    /// <summary>Deletes measurement files older than the retention window. At most once a day
    /// (mirrors <c>FullCheckStore</c>'s sweep guard), and never the file the pointer names.</summary>
    public void Prune()
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        lock (_writer)
        {
            if (_lastSweep == today) return;
            _lastSweep = today;
        }
        if (!Directory.Exists(root)) return;
        var cutoffUtc = clock.GetUtcNow().UtcDateTime.AddDays(-RetentionDays);
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var pointerPath = PointerPath(dir);
            var keep = File.Exists(pointerPath)
                ? JsonSerializer.Deserialize<CodeQualityLatestPointer>(File.ReadAllText(pointerPath), Json)?.Commit
                : null;
            foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
            {
                if (Path.GetFileNameWithoutExtension(path) == keep) continue;
                if (File.GetLastWriteTimeUtc(path) < cutoffUtc) File.Delete(path);
            }
        }
    }

    private static void AtomicWrite<T>(string path, T value) =>
        DurableFile.WriteAllText(path, JsonSerializer.Serialize(value, Json));
}
