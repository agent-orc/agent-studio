using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Persistence;

namespace AgentStudio.Tasks;

/// <summary>
/// Shared low-level helper for the job services in this folder. All four
/// (<see cref="TaskScannerService"/>, <see cref="TaskStateMachine"/>,
/// <see cref="TaskMutationService"/>, <see cref="TaskSessionLog"/>) need to
/// rewrite a single field in a job's <c>task.json</c> while preserving the
/// original key order; centralising that read-modify-write avoids each
/// service growing its own near-identical copy and drifting on details
/// like indent, encoding, or legacy-field handling. Rewrites replace the file
/// atomically so the watcher/scanner never observes the truncate window of a
/// direct <c>File.WriteAllText</c>.
/// </summary>
internal static class TaskJsonFile
{
    internal static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };
    private static readonly IAtomicJsonFileWriter FileWriter = new AtomicJsonFileWriter();
    private static readonly ConcurrentDictionary<string, object> WriteLocks = new(FileSystemPathComparer.Instance);

    internal static object SyncRoot(string jobDir) => WriteLocks.GetOrAdd(jobDir, static _ => new object());

    /// <summary>Restore selected fields while retaining concurrently appended card evidence.</summary>
    internal static void RestoreFieldsFromSnapshot(string jobDir, string snapshot,
        params string[] fieldNames)
    {
        lock (SyncRoot(jobDir))
        {
            var path = Path.Combine(jobDir, "task.json");
            var before = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(snapshot, ReadOpts)
                ?? throw new JsonException("Decision migration snapshot is invalid.");
            var current = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(TaskIndexWork.ReadText(path), ReadOpts)
                ?? throw new JsonException("Decision migration card is invalid.");
            var fields = fieldNames.ToHashSet(StringComparer.Ordinal);
            var restored = new Dictionary<string, object>();
            foreach (var entry in current)
            {
                if (!fields.Contains(entry.Key)) restored[entry.Key] = entry.Value;
                else if (before.TryGetValue(entry.Key, out var original)) restored[entry.Key] = original;
            }
            foreach (var field in fields)
                if (!restored.ContainsKey(field) && before.TryGetValue(field, out var original))
                    restored[field] = original;
            Write(path, restored);
        }
    }

    /// <summary>
    /// Reads <c>task.json</c>, replaces or adds a single top-level field, writes
    /// back preserving the existing field order.
    ///
    /// <para>Returns whether the field is now on disk. A missing file and a
    /// failed write are both reported as <see langword="false"/> rather than
    /// only logged: a caller that counts, reports, or moves on from the edit
    /// would otherwise publish a change that never happened. Callers that
    /// genuinely do not care may ignore the result, which keeps this the
    /// lenient counterpart of <see cref="UpdateFieldOrThrow"/>.</para>
    /// </summary>
    internal static bool UpdateField(
        string jobDir,
        string fieldName,
        object value,
        ILogger logger,
        IAtomicJsonFileWriter? fileWriter = null)
    {
        if (!File.Exists(Path.Combine(jobDir, "task.json")))
        {
            // Debug, not warning: a folder that moved lane under a
            // heartbeat write is routine, and the callers that care
            // learn about it from the return value instead.
            logger.LogDebug(
                "Cannot update field {Field}: task.json is missing at {Dir}", fieldName, jobDir);
            return false;
        }
        try
        {
            UpdateFieldOrThrow(jobDir, fieldName, value, fileWriter);
            return true;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            // Same routine case as the missing file above, just observed one step
            // later: the lane folder was moved or deleted between the existence
            // check and the swap. The write is deliberately not retried at a new
            // location - re-creating the folder there is what produced duplicate
            // lane entries (AGT-2867) - so this stays a reported non-write.
            logger.LogDebug(
                ex,
                "Cannot update field {Field}: the task folder vanished under the write at {Dir}",
                fieldName, jobDir);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update field {Field} in task.json at {Dir}", fieldName, jobDir);
            return false;
        }
    }

    /// <summary>
    /// Strict counterpart used by multi-file mutations that must roll back
    /// when any write fails. Unlike <see cref="UpdateField"/>, this method
    /// never turns a failed write into an apparent success.
    /// </summary>
    internal static void UpdateFieldOrThrow(
        string jobDir,
        string fieldName,
        object value,
        IAtomicJsonFileWriter? fileWriter = null)
    {
        lock (SyncRoot(jobDir))
        {
        var jobJsonPath = Path.Combine(jobDir, "task.json");
        if (!File.Exists(jobJsonPath))
            throw new FileNotFoundException("task.json was not found", jobJsonPath);

        var json = File.ReadAllText(jobJsonPath);
        var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, ReadOpts)
                  ?? new Dictionary<string, JsonElement>();

        var updated = new Dictionary<string, object>();
        var inserted = false;
        foreach (var kv in doc)
        {
            if (kv.Key == fieldName)
            {
                updated[fieldName] = value;
                inserted = true;
            }
            else
            {
                updated[kv.Key] = kv.Value;
            }
        }
        if (!inserted) updated[fieldName] = value;

        Write(jobJsonPath, updated, fileWriter);
        }
    }

    /// <summary>
    /// Reads a top-level string field. A missing field is a successful read
    /// with a <see langword="null"/> value; a missing or unreadable file is a
    /// failed read so callers can preserve their existing write path.
    /// </summary>
    internal static bool TryReadStringField(
        string jobDir,
        string fieldName,
        ILogger logger,
        out string? value)
    {
        value = null;
        var jobJsonPath = Path.Combine(jobDir, "task.json");
        if (!File.Exists(jobJsonPath)) return false;

        try
        {
            var json = File.ReadAllText(jobJsonPath);
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, ReadOpts)
                      ?? new Dictionary<string, JsonElement>();
            if (!doc.TryGetValue(fieldName, out var field) || field.ValueKind == JsonValueKind.Null)
                return true;
            if (field.ValueKind != JsonValueKind.String) return false;
            value = field.GetString();
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read field {Field} from task.json at {Dir}", fieldName, jobDir);
            return false;
        }
    }

    /// <summary>
    /// Replaces or adds multiple top-level fields in one atomic rewrite.
    /// </summary>
    internal static bool UpdateFields(
        string jobDir,
        IReadOnlyDictionary<string, object> values,
        ILogger logger,
        IAtomicJsonFileWriter? fileWriter = null)
    {
        lock (SyncRoot(jobDir))
        {
        var jobJsonPath = Path.Combine(jobDir, "task.json");
        if (!File.Exists(jobJsonPath)) return false;

        try
        {
            var json = File.ReadAllText(jobJsonPath);
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, ReadOpts)
                      ?? new Dictionary<string, JsonElement>();
            var updated = new Dictionary<string, object>();
            foreach (var kv in doc)
            {
                updated[kv.Key] = values.TryGetValue(kv.Key, out var replacement)
                    ? replacement
                    : kv.Value;
            }
            foreach (var kv in values)
            {
                if (!updated.ContainsKey(kv.Key)) updated[kv.Key] = kv.Value;
            }

            Write(jobJsonPath, updated, fileWriter);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update fields in task.json at {Dir}", jobDir);
            return false;
        }
        }
    }

    /// <summary>
    /// Remove a top-level key from <c>task.json</c> if present. No-op when the
    /// file or key is absent. Used to clean up obsolete fields after a feature
    /// is removed (e.g. the operator-override <c>excludedCommits</c> array).
    /// </summary>
    internal static bool RemoveField(string jobDir, string fieldName, ILogger logger)
    {
        lock (SyncRoot(jobDir))
        {
        var jobJsonPath = Path.Combine(jobDir, "task.json");
        if (!File.Exists(jobJsonPath)) return false;

        try
        {
            var json = File.ReadAllText(jobJsonPath);
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, ReadOpts)
                      ?? new Dictionary<string, JsonElement>();
            if (!doc.ContainsKey(fieldName)) return false;

            var updated = new Dictionary<string, object>();
            foreach (var kv in doc)
            {
                if (kv.Key == fieldName) continue;
                updated[kv.Key] = kv.Value;
            }

            Write(jobJsonPath, updated);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to remove field {Field} from task.json at {Dir}", fieldName, jobDir);
            return false;
        }
        }
    }

    /// <summary>
    /// Like <see cref="UpdateField"/> but also drops the legacy <c>priority</c>
    /// key and guarantees an <c>order</c> entry in the output. Used by
    /// <see cref="TaskStateMachine.ReorderJobs"/>.
    /// </summary>
    internal static void UpdateOrder(string jobDir, int order, ILogger logger)
    {
        lock (SyncRoot(jobDir))
        {
        var jobJsonPath = Path.Combine(jobDir, "task.json");
        if (!File.Exists(jobJsonPath)) return;

        try
        {
            var json = File.ReadAllText(jobJsonPath);
            var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, ReadOpts)
                      ?? new Dictionary<string, JsonElement>();

            var updated = new Dictionary<string, object>();
            foreach (var kv in doc)
            {
                if (kv.Key == "order") updated["order"] = order;
                else if (kv.Key == "priority") continue; // drop legacy priority
                else updated[kv.Key] = kv.Value;
            }
            if (!updated.ContainsKey("order")) updated["order"] = order;

            Write(jobJsonPath, updated);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update order in task.json at {Dir}", jobDir);
        }
        }
    }

    /// <summary>
    /// Every write here rewrites a <c>task.json</c> that already exists inside a
    /// lane folder, so it goes through
    /// <see cref="IAtomicJsonFileWriter.ReplaceExisting"/>: a folder that a
    /// concurrent lane writer moved or deleted must make the rewrite fail, never
    /// re-create the folder around it (AGT-2867).
    /// </summary>
    private static void Write(
        string path,
        Dictionary<string, object> value,
        IAtomicJsonFileWriter? fileWriter = null) =>
        (fileWriter ?? FileWriter).ReplaceExisting(path, JsonSerializer.Serialize(value, WriteOpts));
}
