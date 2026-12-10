using System.Text.Json;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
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

public sealed class AtomicJsonFileWriter : IAtomicJsonFileWriter
{
    private static readonly AsyncLocal<bool> DiskFlushSuspended = new();
    private static readonly AsyncLocal<DirectoryOperations?> DirectoryOperationsOverride = new();

    private sealed record DirectoryOperations(
        Func<string, int> Open, Func<int, int> Sync, Action<int> Close);

    private sealed class DirectoryOperationsScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    // Flow-local injection exercises syscall failures without changing other writers.
    internal static IDisposable OverrideDirectoryOperationsForTests(
        Func<string, int> openDirectory, Func<int, int> syncDirectory, Action<int> closeDirectory)
    {
        var previous = DirectoryOperationsOverride.Value;
        DirectoryOperationsOverride.Value = new(openDirectory, syncDirectory, closeDirectory);
        return new DirectoryOperationsScope(() => DirectoryOperationsOverride.Value = previous);
    }

    private readonly bool _keepLastGoodBackup;

    /// <summary>
    /// False only in a flow whose test fixture called
    /// <see cref="SuspendDiskFlushForTests"/>.
    /// </summary>
    internal static bool FlushesToDisk => !DiskFlushSuspended.Value;

    /// <summary>
    /// For test fixtures that never simulate a power loss (AGT-3567). Writes made
    /// in the calling flow, including tasks it starts, stay atomic (temp file,
    /// then rename) but skip the file and directory fsync: on a loaded runner
    /// those flushes were a third of <c>AcceptanceIntegrationRoundTripTests</c>.
    /// Work that runs in another flow, such as a request a test host serves,
    /// still flushes.
    /// </summary>
    internal static void SuspendDiskFlushForTests() => DiskFlushSuspended.Value = true;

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

    /// <summary>
    /// How long a swap keeps retrying while concurrent readers hold the
    /// destination open. Readers of these stores are short plain opens
    /// (<c>File.ReadAllText</c>); one millisecond between attempts lets them
    /// finish. The budget is deliberately generous: losing the mutation is
    /// worse than a blocked writer, and only a reader that re-opens the file
    /// back-to-back on a saturated CPU gets anywhere near it (measured: up to
    /// ~8 s against a spinning reader with every core busy, sub-millisecond
    /// otherwise). After the budget the failure surfaces to the caller.
    /// </summary>
    private static readonly TimeSpan SwapRetryBudget = TimeSpan.FromSeconds(10);

    public void Write(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        Swap(path, content);
    }

    /// <inheritdoc />
    public void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        Swap(path, temporaryPath =>
        {
            using var stream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, value, options);
            stream.Flush(flushToDisk: FlushesToDisk);
        });
    }

    /// <inheritdoc />
    public void ReplaceExisting(string path, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // No Directory.CreateDirectory: the temp file is a sibling of the
        // destination, so a folder that a lane writer moved or deleted while we
        // were preparing the content makes the temp write fail with
        // DirectoryNotFoundException instead of resurrecting the folder.
        Swap(path, content);
    }

    private void Swap(string path, string content)
        => Swap(path, temporaryPath =>
        {
            using var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true))
                writer.Write(content);
            stream.Flush(flushToDisk: FlushesToDisk);
        });

    private void Swap(string path, Action<string> writeTemporary)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            writeTemporary(tempPath);
            if (_keepLastGoodBackup && File.Exists(path))
            {
                var backupTemp = $"{path}.bak.{Guid.NewGuid():N}.tmp";
                try
                {
                    using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var backup = new FileStream(backupTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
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
                        backup.Flush(flushToDisk: FlushesToDisk);
                    }
                    MoveWithRetry(backupTemp, path + ".bak");
                    FlushDirectory(path);
                }
                catch (JsonException)
                {
                    // The caller recovered a valid backup and is replacing a
                    // corrupt primary. Preserve that backup during the repair.
                    System.Diagnostics.Trace.TraceWarning("JSON primary was corrupt during replacement: {0}", path);
                }
                finally
                {
                    if (File.Exists(backupTemp)) File.Delete(backupTemp);
                }
            }
            MoveWithRetry(tempPath, path);
            FlushDirectory(path);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    /// <summary>
    /// Persist namespace metadata on Unix. Failure after a rename is an uncertain
    /// commit, not a durable success. Windows retains its existing file-flush-only
    /// policy because this directory flushing contract is not supported there.
    /// </summary>
    internal static void FlushDirectory(string path)
    {
        if (OperatingSystem.IsWindows() || !FlushesToDisk) return;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var operations = DirectoryOperationsOverride.Value;
        var descriptor = operations is null ? open(directory, 0) : operations.Open(directory);
        if (descriptor < 0)
            throw new DirectoryDurabilityException(path, directory, "open", Marshal.GetLastPInvokeError());
        try
        {
            var result = operations is null ? fsync(descriptor) : operations.Sync(descriptor);
            if (result < 0)
                throw new DirectoryDurabilityException(path, directory, "fsync", Marshal.GetLastPInvokeError());
        }
        finally
        {
            if (operations is null) _ = close(descriptor);
            else operations.Close(descriptor);
        }
    }

    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int descriptor);
    [DllImport("libc", SetLastError = true)] private static extern int close(int descriptor);

    /// <summary>
    /// Swaps the temp file into place so that CONCURRENT PLAIN READERS never
    /// observe a missing, locked, or truncated destination.
    ///
    /// <para><c>File.Move(overwrite: true)</c> is a single rename-with-replace
    /// (<c>rename(2)</c> on POSIX, <c>FileRenameInformation</c> with
    /// ReplaceIfExists on NTFS): the destination name always resolves to either
    /// the old or the new file. What it does NOT tolerate is any open handle on
    /// the destination - Windows then refuses the rename
    /// (<see cref="IOException"/> sharing violation or
    /// <see cref="UnauthorizedAccessException"/> access denied) and the writer
    /// must retry a moment later instead of dropping the mutation. Plain readers
    /// hold the file for microseconds, so the retry normally succeeds on the
    /// first or second attempt.</para>
    ///
    /// <para><c>File.Replace</c> (ReplaceFile) is the wrong tool here despite
    /// its name: Windows implements it as two renames (destination to backup,
    /// then replacement to destination), so between them the destination name
    /// does not exist and a concurrent open fails with FileNotFound - measured
    /// at roughly twenty missed opens per write under a spinning reader, versus
    /// none with the single rename - and while it holds the destination every
    /// reader is locked out (hundreds of sharing violations per write). It does
    /// win the race against a spinning reader somewhat more often, which is not
    /// worth either cost: the realistic readers of these stores never spin.</para>
    /// </summary>
    private static void MoveWithRetry(string tempPath, string path)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Move(tempPath, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException
                && started.Elapsed < SwapRetryBudget)
            {
                Thread.Sleep(1);
            }
        }
    }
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
