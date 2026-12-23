using System.Text;

namespace AgentStudio.Infrastructure.Persistence;

/// <summary>
/// The durable replacement of a whole state file (AGT-5348). Every store that
/// replaces a JSON state file with a temp file and a rename uses this helper,
/// or <see cref="AtomicJsonFileWriter"/>, which shares the same primitive.
///
/// <para>The content goes into a sibling temp file, is flushed to the disk
/// (<c>FileStream.Flush(flushToDisk: true)</c>), replaces the destination with
/// one rename, and on Linux the folder is flushed as well
/// (<see cref="AtomicFilePublication"/>). After a power loss at any moment the
/// destination holds either its old or its new version. A plain
/// <c>File.WriteAllText</c> followed by <c>File.Move</c> does not: the rename
/// can reach the disk before the content, and the file is then empty
/// (runner-01, 2026-12-22: <c>.security/access-state.json</c> had 0 bytes).</para>
///
/// <para><c>StateFileWriterGuardTests</c> fails on a new temp-and-rename writer
/// in the backend that does not go through this helper.</para>
/// </summary>
public static class DurableFile
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="content"/> (UTF-8 without BOM),
    /// creating the folder when it is missing.
    /// </summary>
    /// <param name="unixMode">Mode of the new file on Unix, applied before any content is written.</param>
    public static void WriteAllText(string path, string content, UnixFileMode? unixMode = null)
        => Write(path, stream =>
        {
            using var writer = new StreamWriter(stream, Utf8, leaveOpen: true);
            writer.Write(content);
        }, unixMode);

    /// <inheritdoc cref="WriteAllText"/>
    public static void WriteAllBytes(string path, byte[] content, UnixFileMode? unixMode = null)
        => Write(path, stream => stream.Write(content), unixMode);

    /// <summary>Publishes a new file without replacing an existing destination.</summary>
    internal static bool TryCreate(string path, byte[] content)
        => AtomicFilePublication.TryCreate(path, ParentDirectoryPolicy.MustExist, stream => stream.Write(content));

    /// <summary>Moves an existing file into an existing folder, replacing any previous destination.</summary>
    internal static void Move(string source, string destination)
        => AtomicFilePublication.MoveExisting(source, destination);

    /// <summary>
    /// Replaces <paramref name="path"/> with what <paramref name="writeContent"/> writes.
    /// An exception from the callback or the write publishes nothing; a
    /// <see cref="DirectoryDurabilityException"/> means the new version is visible
    /// but its durability is unconfirmed.
    /// </summary>
    public static void Write(string path, Action<Stream> writeContent, UnixFileMode? unixMode = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writeContent);
        AtomicFilePublication.Replace(path, ParentDirectoryPolicy.Create, stream =>
        {
            // The mode moves with the rename, so the destination never exists with wider permissions.
            // Best effort like the stores did before: a file system that refuses the mode keeps the
            // owner-only folder as the boundary instead of failing the write.
            if (unixMode is { } mode && !OperatingSystem.IsWindows() && stream is FileStream file)
            {
                try { File.SetUnixFileMode(file.SafeFileHandle, mode); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    SilentCatch.Note(exception, "DurableFile: could not restrict the mode of " + path);
                }
            }
            writeContent(stream);
        });
    }
}
