using System.Runtime.InteropServices;

namespace AgentStudio.Infrastructure.Persistence;

/// <summary>What a publication may do with a destination name that already exists.</summary>
internal enum AtomicPublishMode
{
    /// <summary>Single rename-with-replace: readers see the old or the new file, never neither.</summary>
    Replace,

    /// <summary>No-clobber: the first writer wins and a later writer leaves the winner unchanged.</summary>
    CreateOnly,
}

/// <summary>Whether a publication may materialise the destination folder.</summary>
internal enum ParentDirectoryPolicy
{
    /// <summary>The caller owns the folder; create it when missing.</summary>
    Create,

    /// <summary>Another writer owns the folder; a missing folder fails the write and stays missing.</summary>
    MustExist,
}

/// <summary>
/// Sibling-temp file publication shared by persistence writers (AGT-4866 write-core).
///
/// <para>Content goes into a fresh <c>&lt;path&gt;.&lt;guid&gt;.tmp</c> beside the
/// destination, is flushed to disk, and is then published by one namespace update.
/// After publication the directory is flushed on platforms that support it.
/// The temp file is removed on every path, including a failed publication.</para>
///
/// <para>Two failure classes stay distinguishable. A plain <see cref="IOException"/>
/// (or <see cref="UnauthorizedAccessException"/>) from the write or publication means
/// nothing was published: the destination still holds its previous content. A
/// <see cref="DirectoryDurabilityException"/> means publication already happened and
/// is visible, but its durability is unconfirmed: recover from disk before retrying
/// and never acknowledge it.</para>
/// </summary>
internal static class AtomicFilePublication
{
    private static readonly AsyncLocal<bool> DiskFlushSuspended = new();
    private static readonly AsyncLocal<DirectoryOperations?> DirectoryOperationsOverride = new();
    private static readonly AsyncLocal<MoveOverride?> MoveOperationOverride = new();

    private sealed record DirectoryOperations(
        Func<string, int> Open, Func<int, int> Sync, Action<int> Close);

    private sealed record MoveOverride(Action<string, string, bool> Move, TimeSpan RetryBudget);

    private sealed class RestoreScope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>
    /// How long a replace keeps retrying while concurrent readers hold the
    /// destination open. Readers of these stores are short plain opens
    /// (<c>File.ReadAllText</c>); one millisecond between attempts lets them
    /// finish. The budget is deliberately generous: losing the mutation is
    /// worse than a blocked writer, and only a reader that re-opens the file
    /// back-to-back on a saturated CPU gets anywhere near it (measured: up to
    /// ~8 s against a spinning reader with every core busy, sub-millisecond
    /// otherwise). After the budget the failure surfaces to the caller.
    /// </summary>
    private static readonly TimeSpan SwapRetryBudget = TimeSpan.FromSeconds(10);

    /// <summary>False only in a flow whose test fixture called <see cref="SuspendDiskFlushForTests"/>.</summary>
    internal static bool FlushesToDisk => !DiskFlushSuspended.Value;

    /// <summary>
    /// For test fixtures that never simulate a power loss (AGT-3567). Writes made
    /// in the calling flow, including tasks it starts, stay atomic (temp file,
    /// then rename) but skip the file and directory fsync. Work that runs in
    /// another flow, such as a request a test host serves, still flushes.
    /// </summary>
    internal static void SuspendDiskFlushForTests() => DiskFlushSuspended.Value = true;

    // Flow-local injection exercises syscall failures without changing other writers.
    internal static IDisposable OverrideDirectoryOperationsForTests(
        Func<string, int> openDirectory, Func<int, int> syncDirectory, Action<int> closeDirectory)
    {
        var previous = DirectoryOperationsOverride.Value;
        DirectoryOperationsOverride.Value = new(openDirectory, syncDirectory, closeDirectory);
        return new RestoreScope(() => DirectoryOperationsOverride.Value = previous);
    }

    /// <summary>
    /// Flow-local replacement of the publishing operation <c>(source, destination, overwrite)</c>
    /// with an optional shorter retry budget, so a failed swap can be injected
    /// without waiting for the production budget.
    /// </summary>
    internal static IDisposable OverrideMoveForTests(
        Action<string, string, bool> move, TimeSpan? retryBudget = null)
    {
        var previous = MoveOperationOverride.Value;
        MoveOperationOverride.Value = new(move, retryBudget ?? SwapRetryBudget);
        return new RestoreScope(() => MoveOperationOverride.Value = previous);
    }

    /// <summary>The sibling temp name used for <paramref name="path"/>.</summary>
    internal static string SiblingTemporaryPath(string path) => $"{path}.{Guid.NewGuid():N}.tmp";

    /// <summary>
    /// Publishes content over <paramref name="path"/> with one rename-with-replace.
    /// <paramref name="beforePublish"/> runs after the temp file is complete and
    /// flushed, right before the rename; a failure there publishes nothing.
    /// </summary>
    internal static void Replace(
        string path,
        ParentDirectoryPolicy parent,
        Action<Stream> writeContent,
        Action? beforePublish = null)
        => Publish(path, parent, AtomicPublishMode.Replace, writeContent, beforePublish);

    /// <summary>
    /// Publishes content at <paramref name="path"/> only if nothing exists there.
    /// Returns false, leaving the existing file unchanged, when another writer
    /// published first.
    /// </summary>
    internal static bool TryCreate(string path, ParentDirectoryPolicy parent, Action<Stream> writeContent)
        => Publish(path, parent, AtomicPublishMode.CreateOnly, writeContent, beforePublish: null);

    internal static void MoveExisting(string source, string destination)
    {
        if (FlushesToDisk && !OperatingSystem.IsWindows())
        {
            using var handle = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.FlushToDisk(handle);
        }
        MoveWithRetry(source, destination, AtomicPublishMode.Replace);
        FlushDirectory(destination);
        if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(source)),
                Path.GetDirectoryName(Path.GetFullPath(destination)), StringComparison.Ordinal))
            FlushDirectory(source);
    }

    private static bool Publish(
        string path,
        ParentDirectoryPolicy parent,
        AtomicPublishMode mode,
        Action<Stream> writeContent,
        Action? beforePublish)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writeContent);
        if (parent == ParentDirectoryPolicy.Create)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        }
        // With MustExist there is no Directory.CreateDirectory: the temp file is a
        // sibling of the destination, so a folder that another writer moved or
        // deleted makes the temp write fail with DirectoryNotFoundException
        // instead of resurrecting the folder.

        var tempPath = SiblingTemporaryPath(path);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writeContent(stream);
                stream.Flush(flushToDisk: FlushesToDisk);
            }
            beforePublish?.Invoke();
            if (!MoveWithRetry(tempPath, path, mode)) return false;
            FlushDirectory(path);
            return true;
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

    private const int LinkDestinationExists = 17; // EEXIST on Linux and macOS

    private static bool TryLinkNoReplace(string tempPath, string path)
    {
        if (link(Path.GetFullPath(tempPath), Path.GetFullPath(path)) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == LinkDestinationExists) return false;
        throw new IOException($"Could not publish '{path}' using a hard link.",
            new System.ComponentModel.Win32Exception(error));
    }

    [DllImport("libc", SetLastError = true)] private static extern int link(string oldPath, string newPath);
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int descriptor);
    [DllImport("libc", SetLastError = true)] private static extern int close(int descriptor);

    /// <summary>
    /// Moves the temp file into place so that CONCURRENT PLAIN READERS never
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
    /// reader is locked out (hundreds of sharing violations per write).</para>
    ///
    /// <para>Create-only publication must refuse an existing destination
    /// atomically. On Unix <c>File.Move(overwrite: false)</c> checks for the
    /// destination and then calls <c>rename(2)</c>, which replaces a file another
    /// writer published in between, so concurrent writers could all "win". Unix
    /// therefore publishes with <c>link(2)</c>, which fails with EEXIST when the
    /// name exists. The temp name is removed afterwards like on every path. A file
    /// system without hard links fails the publication.
    /// Windows <c>File.Move(overwrite: false)</c> is an atomic no-replace rename.
    /// A refusal while the destination exists is a lost race, reported as false
    /// and never retried.</para>
    /// </summary>
    private static bool MoveWithRetry(string tempPath, string path, AtomicPublishMode mode)
    {
        var injected = MoveOperationOverride.Value;
        var budget = injected?.RetryBudget ?? SwapRetryBudget;
        var overwrite = mode == AtomicPublishMode.Replace;
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (injected is not null) injected.Move(tempPath, path, overwrite);
                else if (overwrite || OperatingSystem.IsWindows()) File.Move(tempPath, path, overwrite);
                else return TryLinkNoReplace(tempPath, path);
                return true;
            }
            catch (IOException) when (!overwrite && File.Exists(path))
            {
                return false;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException
                && started.Elapsed < budget)
            {
                Thread.Sleep(1);
            }
        }
    }
}
