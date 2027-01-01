using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Tasks;

internal enum TaskJsonWriteStatus
{
    Persisted,
    Missing,
    Failed,
    Uncertain,
}

internal readonly record struct TaskJsonWriteReceipt(
    TaskJsonWriteStatus Status, string? Revision = null, JsonElement PreviousValue = default);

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

    /// <summary>Returns true only when the replacement is durably written.</summary>
    internal static bool UpdateField(
        string jobDir,
        string fieldName,
        object value,
        ILogger logger,
        IAtomicJsonFileWriter? fileWriter = null)
        => UpdateFieldWithStatus(jobDir, fieldName, value, logger, fileWriter) == TaskJsonWriteStatus.Persisted;

    /// <summary>Replaces one field and reports the revision of the written bytes.</summary>
    internal static TaskJsonWriteReceipt UpdateFieldWithReceipt(
        string jobDir,
        string fieldName,
        object value,
        ILogger logger,
        IAtomicJsonFileWriter? fileWriter = null)
        => RewriteFields(jobDir, new Dictionary<string, object> { [fieldName] = value },
            logger, fileWriter, receiptField: fieldName);

    /// <summary>Strict counterpart for callers that manage their own write failures.</summary>
    internal static void UpdateFieldOrThrow(
        string jobDir,
        string fieldName,
        object value,
        IAtomicJsonFileWriter? fileWriter = null)
    {
        lock (SyncRoot(jobDir))
        {
            var path = Path.Combine(jobDir, "task.json");
            var current = ReadFields(path);
            ReplaceFields(path, current, new Dictionary<string, object> { [fieldName] = value }, fileWriter);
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
    /// Replaces or adds multiple top-level fields in one atomic rewrite, which
    /// also drops <paramref name="removeField"/> when it is set and present.
    /// </summary>
    internal static bool UpdateFields(
        string jobDir,
        IReadOnlyDictionary<string, object> values,
        ILogger logger,
        IAtomicJsonFileWriter? fileWriter = null,
        string? removeField = null)
        => RewriteFields(jobDir, values, logger, fileWriter, removeField: removeField).Status == TaskJsonWriteStatus.Persisted;

    internal static TaskJsonWriteStatus UpdateFieldWithStatus(
        string jobDir,
        string fieldName,
        object value,
        ILogger logger,
        IAtomicJsonFileWriter? fileWriter = null)
        => RewriteFields(jobDir, new Dictionary<string, object> { [fieldName] = value }, logger, fileWriter).Status;

    /// <summary>Removes a field, returning false when the file or field is absent.</summary>
    internal static bool RemoveField(string jobDir, string fieldName, ILogger logger)
        => RewriteFields(jobDir, null, logger, null, removeField: fieldName).Status
            == TaskJsonWriteStatus.Persisted;

    /// <summary>Durably clears a field, even if it is already absent.</summary>
    internal static TaskJsonWriteStatus ClearField(
        string jobDir, string fieldName, ILogger logger, IAtomicJsonFileWriter? fileWriter)
        => RewriteFields(jobDir, null, logger, fileWriter, removeField: fieldName, writeIfAbsent: true).Status;

    private static TaskJsonWriteReceipt RewriteFields(
        string jobDir,
        IReadOnlyDictionary<string, object>? values,
        ILogger logger,
        IAtomicJsonFileWriter? fileWriter,
        string? receiptField = null,
        string? removeField = null,
        bool writeIfAbsent = false)
    {
        lock (SyncRoot(jobDir))
        {
            var path = Path.Combine(jobDir, "task.json");
            try
            {
                // Reading directly preserves the difference between missing and inaccessible files.
                var current = ReadFields(path);
                if (removeField is not null)
                {
                    var removed = current.Remove(removeField);
                    if (values is null)
                    {
                        if (!removed && !writeIfAbsent) return new(TaskJsonWriteStatus.Missing);
                        Write(path, current, fileWriter);
                        return new(TaskJsonWriteStatus.Persisted);
                    }
                }

                var content = ReplaceFields(path, current, values!, fileWriter);
                if (receiptField is null) return new(TaskJsonWriteStatus.Persisted);

                // Match the task detail ETag and hash the exact bytes written.
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
                var revision = "\"" + Convert.ToHexString(hash).ToLowerInvariant() + "\"";
                return new(TaskJsonWriteStatus.Persisted, revision, current.GetValueOrDefault(receiptField));
            }
            catch (DirectoryDurabilityException ex)
            {
                logger.LogError(ex, "The task.json write at {Dir} could not be confirmed durable", jobDir);
                return new(TaskJsonWriteStatus.Uncertain);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                logger.LogDebug(ex, "Cannot update task.json: the task file or folder is missing at {Dir}", jobDir);
                return new(TaskJsonWriteStatus.Missing);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to update task.json at {Dir}", jobDir);
                return new(TaskJsonWriteStatus.Failed);
            }
        }
    }

    internal static Dictionary<string, JsonElement> ReadFields(string path)
        => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path), ReadOpts)
            ?? new Dictionary<string, JsonElement>();

    private static string ReplaceFields(string path, Dictionary<string, JsonElement> current,
        IReadOnlyDictionary<string, object> values, IAtomicJsonFileWriter? fileWriter)
    {
        var updated = new Dictionary<string, object>();
        foreach (var (key, value) in current)
            updated[key] = values.TryGetValue(key, out var replacement) ? replacement : value;
        foreach (var (key, value) in values)
            updated.TryAdd(key, value);

        return Write(path, updated, fileWriter);
    }

    /// <summary>
    /// Like <see cref="UpdateField"/> but also drops the legacy <c>priority</c>
    /// key and guarantees an <c>order</c> entry in the output. Used by
    /// <see cref="TaskStateMachine.ReorderJobs"/>.
    /// </summary>
    internal static bool UpdateOrder(string jobDir, int order, ILogger logger)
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
                if (kv.Key == "order") updated["order"] = order;
                else if (kv.Key == "priority") continue; // drop legacy priority
                else updated[kv.Key] = kv.Value;
            }
            if (!updated.ContainsKey("order")) updated["order"] = order;

            Write(jobJsonPath, updated);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update order in task.json at {Dir}", jobDir);
            return false;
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
    internal static string Write<T>(string path, T value, IAtomicJsonFileWriter? fileWriter = null)
    {
        var content = JsonSerializer.Serialize(value, WriteOpts);
        (fileWriter ?? FileWriter).ReplaceExisting(path, content);
        SidecarFileGeneration.MarkFolderChanged(path);
        return content;
    }
}
