using System.Text.Json;
using System.Runtime.ExceptionServices;
using System.Text;

namespace AgentStudio.Infrastructure.Persistence;

/// <summary>
/// Injectable atomic-write boundary for small JSON state stores. Tests can
/// force a write failure without relying on platform-specific file permissions.
/// </summary>
public interface IAtomicJsonFileWriter
{
    /// <summary>
    /// Returns only after file contents and supported directory metadata flushes
    /// complete. A DirectoryDurabilityException means a namespace update may
    /// already be visible: recover from disk before retrying, never acknowledge it.
    /// </summary>
    void Write(string path, string content);

    /// <summary>
    /// Writes structured state without requiring a complete JSON string.
    /// The default preserves existing adapters and failure-injection writers;
    /// the filesystem implementation streams directly to its atomic temp file.
    /// </summary>
    void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
        => Write(path, JsonSerializer.Serialize(value, options));

    /// <summary>
    /// Rewrites a file whose directory must already exist, and fails instead of
    /// re-creating it.
    ///
    /// <para><see cref="Write"/> creates the destination directory, which is
    /// right for a store that owns its own folder (the project registry, a
    /// settings file) but wrong for a file that lives inside a folder another
    /// writer may move or delete underneath it. A <c>task.json</c> rewrite that
    /// races a lane move re-created the vanished source folder and re-seeded it
    /// with the pre-move content, so the same task appeared in two lanes at once:
    /// the scanner then reported a duplicate id, and the next delete removed the
    /// resurrected ghost while the real folder stayed in the target lane (AGT-2867).
    /// Refusing to create the directory turns that into a clean failed write the
    /// caller already knows how to report.</para>
    ///
    /// <para>The default implementation keeps existing writers (including test
    /// doubles that only override <see cref="Write"/>) working unchanged.</para>
    /// </summary>
    void ReplaceExisting(string path, string content) => Write(path, content);
}

/// <summary>Per-caller opt-in for the last-good <c>.bak</c> sibling.</summary>
public static class AtomicJsonFileWriterBackups
{
    /// <summary>
    /// Returns a writer that keeps the replaced version as <c>&lt;file&gt;.bak</c>.
    /// Only runtime stores under the workspace <c>.metadata</c> opt in. A sibling
    /// backup next to a file in a project repository (Dossier descriptors,
    /// wiki pages) or a task folder is an untracked file: it dirties the
    /// worktree and an agent's <c>git add -A</c> commits it. Test doubles are
    /// returned unchanged so failure injection keeps working.
    /// </summary>
    public static IAtomicJsonFileWriter WithLastGoodBackup(this IAtomicJsonFileWriter writer)
        => writer is AtomicJsonFileWriter ? AtomicJsonFileWriter.KeepingLastGoodBackup() : writer;
}

/// <summary>
/// JSON façade over <see cref="AtomicFilePublication"/>. The façade owns
/// serialization, the opt-in last-good <c>.bak</c> sibling and its validation;
/// the sibling-temp write, publication, flushes and cleanup live in the primitive.
/// </summary>
public sealed class AtomicJsonFileWriter : IAtomicJsonFileWriter
{
    // Existing entry points for test fixtures and flush-only callers; the state
    // lives in AtomicFilePublication so every writer sharing it sees one switch.
    internal static IDisposable OverrideDirectoryOperationsForTests(
        Func<string, int> openDirectory, Func<int, int> syncDirectory, Action<int> closeDirectory)
        => AtomicFilePublication.OverrideDirectoryOperationsForTests(openDirectory, syncDirectory, closeDirectory);

    private readonly bool _keepLastGoodBackup;

    /// <summary>
    /// False only in a flow whose test fixture called
    /// <see cref="SuspendDiskFlushForTests"/>.
    /// </summary>
    internal static bool FlushesToDisk => AtomicFilePublication.FlushesToDisk;

    /// <summary>
    /// For test fixtures that never simulate a power loss (AGT-3567). Writes made
    /// in the calling flow, including tasks it starts, stay atomic (temp file,
    /// then rename) but skip the file and directory fsync: on a loaded runner
    /// those flushes were a third of <c>AcceptanceIntegrationRoundTripTests</c>.
    /// Work that runs in another flow, such as a request a test host serves,
    /// still flushes.
    /// </summary>
    internal static IDisposable SuspendDiskFlushForTests() => AtomicFilePublication.SuspendDiskFlushForTests();

    public AtomicJsonFileWriter() : this(keepLastGoodBackup: false)
    {
    }

    private AtomicJsonFileWriter(bool keepLastGoodBackup) => _keepLastGoodBackup = keepLastGoodBackup;

    /// <summary>A writer that keeps <c>&lt;file&gt;.bak</c>; see
    /// <see cref="AtomicJsonFileWriterBackups.WithLastGoodBackup"/>.</summary>
    public static AtomicJsonFileWriter KeepingLastGoodBackup() => new(keepLastGoodBackup: true);

    /// <summary>Read a JSON document, falling back to the last flushed version.
    /// The callback reports the exact source used to the owning service. Without
    /// a valid backup the primary failure is rethrown unchanged, so callers keep
    /// their existing exception handling.</summary>
    public static string ReadAllTextWithBackup(string path, Action<string>? recovered = null)
    {
        Exception? primaryFailure = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                var text = File.ReadAllText(path);
                using var document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                    throw new JsonException("JSON state root must be an object or array.");
                return text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                primaryFailure = ex;
                if (attempt == 9 || ex is JsonException or FileNotFoundException or DirectoryNotFoundException)
                    break;
                Thread.Sleep(1);
            }
        }
        try
        {
            var backup = File.ReadAllText(path + ".bak");
            using var document = JsonDocument.Parse(backup);
            if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                throw new JsonException("JSON backup root must be an object or array.");
            recovered?.Invoke(path + ".bak");
            System.Diagnostics.Trace.TraceWarning(
                "JSON store recovered from backup: primary={0} source={1}", path, path + ".bak");
            return backup;
        }
        catch (Exception backupFailure) when (
            backupFailure is IOException or UnauthorizedAccessException or JsonException)
        {
            if (backupFailure is not (FileNotFoundException or DirectoryNotFoundException))
                System.Diagnostics.Trace.TraceWarning(
                    "JSON store backup unusable: primary={0} error={1}", path, backupFailure.Message);
        }
        ExceptionDispatchInfo.Throw(primaryFailure!);
        throw primaryFailure!;
    }

    public void Write(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Replace(path, ParentDirectoryPolicy.Create, content);
    }

    /// <inheritdoc />
    public void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Replace(path, ParentDirectoryPolicy.Create, stream => JsonSerializer.Serialize(stream, value, options));
    }

    /// <inheritdoc />
    public void ReplaceExisting(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // MustExist: a folder that a lane writer moved or deleted while we were
        // preparing the content fails the temp write with
        // DirectoryNotFoundException instead of resurrecting the folder.
        Replace(path, ParentDirectoryPolicy.MustExist, content);
    }

    private void Replace(string path, ParentDirectoryPolicy parent, string content)
        => Replace(path, parent, stream =>
        {
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            writer.Write(content);
        });

    private void Replace(string path, ParentDirectoryPolicy parent, Action<Stream> writeContent)
        => AtomicFilePublication.Replace(path, parent, writeContent,
            _keepLastGoodBackup ? () => KeepLastGood(path) : null);

    /// <summary>
    /// Publishes the current primary as <c>&lt;file&gt;.bak</c> before the new
    /// version replaces it. Runs after the new content is complete, so a failed
    /// new write never rotates the backup.
    /// </summary>
    private static void KeepLastGood(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            AtomicFilePublication.Replace(path + ".bak", ParentDirectoryPolicy.MustExist, backup =>
            {
                using var source = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // A damaged JSON primary must never replace a known-good backup.
                // ReplaceExisting also serves text documents, which cannot be parsed as JSON.
                if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    using (var old = JsonDocument.Parse(source))
                        if (old.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                            throw new JsonException("JSON state root must be an object or array.");
                    source.Position = 0;
                }
                source.CopyTo(backup);
            });
        }
        catch (JsonException)
        {
            // The caller recovered a valid backup and is replacing a
            // corrupt primary. Preserve that backup during the repair.
            System.Diagnostics.Trace.TraceWarning("JSON primary was corrupt during replacement: {0}", path);
        }
    }

    /// <summary>
    /// Persist namespace metadata on Unix. Failure after a rename is an uncertain
    /// commit, not a durable success. See <see cref="AtomicFilePublication.FlushDirectory"/>.
    /// </summary>
    internal static void FlushDirectory(string path) => AtomicFilePublication.FlushDirectory(path);
}

/// <summary>Typed failure surfaced by strict project metadata writes.</summary>
public sealed class ProjectPersistenceException : IOException
{
    public ProjectPersistenceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A directory namespace update may be visible but its durability is unconfirmed.
/// Callers must reload disk state before retrying and must not acknowledge success.
/// </summary>
public sealed class DirectoryDurabilityException : IOException
{
    public string FilePath { get; }
    public string DirectoryPath { get; }
    public string Operation { get; }
    public int Errno { get; }
    public bool CommitUncertain => true;

    public DirectoryDurabilityException(string path, string directory, string operation, int errno)
        : base($"Directory durability {operation} failed: errno={errno}, directory='{directory}', "
            + $"path='{path}'. Commit is uncertain; recover from disk before retrying.",
            new System.ComponentModel.Win32Exception(errno))
    {
        FilePath = path;
        DirectoryPath = directory;
        Operation = operation;
        Errno = errno;
    }
}
