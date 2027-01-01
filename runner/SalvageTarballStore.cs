using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AgentRunner;

/// <summary>
/// The host salvage directory: worktree tarballs written by the retired host
/// snapshot script as <c>[&lt;project&gt;-]&lt;card&gt;[-&lt;suffix&gt;]-&lt;stamp&gt;.tgz</c>.
/// A final name publishes a complete, immutable archive. Writers must write and
/// close a temporary file in this directory, then rename it into place. A new
/// snapshot can replace the name, but must never edit the published file in place.
/// The runner only restores interrupted claims by moving the closed archive back.
/// Only top-level regular files with that name shape are retention candidates;
/// every other entry is measured for the report but never deleted.
/// </summary>
internal static partial class SalvageTarballStore
{
    internal const string MissingCreationTime = "the file system reports no creation time";
    private const string ClaimPrefix = ".salvage-claim-";
    private const string ClaimLock = ".lock";

    // Stamp is HHMM (snapshot script) or yyyyMMdd-HHmmss (manual salvage). The
    // optional project prefix is tried first, so PROJ-002-AGT-2177-1430 resolves
    // to project PROJ-002 and card AGT-2177.
    [GeneratedRegex(
        @"^(?:(?<project>[A-Za-z][A-Za-z0-9]*-\d+)-)?(?<card>[A-Za-z][A-Za-z0-9]*-\d+)(?:-[A-Za-z][A-Za-z0-9-]*?)?-(?:\d{4}|\d{8}-\d{6})\.tgz$",
        RegexOptions.CultureInvariant)]
    private static partial Regex TarballName();

    public static bool TryParseName(string fileName, out string? projectId, out string cardKey)
    {
        var match = TarballName().Match(fileName);
        if (!match.Success)
        {
            projectId = null;
            cardKey = string.Empty;
            return false;
        }
        projectId = match.Groups["project"].Success
            ? match.Groups["project"].Value.ToUpperInvariant()
            : null;
        cardKey = SalvageRetentionPolicy.NormalizeCardKey(match.Groups["card"].Value);
        return true;
    }

    /// <summary>Measure the whole directory and list the retention candidates.</summary>
    public static SalvageTarballInventory Inventory(string root, CancellationToken ct = default, bool forDeletion = true,
        ReadTarballIdentity? readIdentity = null)
    {
        readIdentity ??= SalvageTarballIdentity.Read;
        ct.ThrowIfCancellationRequested();
        var fullRoot = Path.GetFullPath(root);
        if (!Directory.Exists(fullRoot))
            return new SalvageTarballInventory(fullRoot, false, 0, 0, 0, null, null, []);

        long size = 0;
        var count = 0;
        var unrecognized = 0;
        string? oldest = null;
        DateTime? oldestAt = null;
        var tarballs = new List<SalvageEntry>();
        foreach (var path in Directory.EnumerateFileSystemEntries(fullRoot))
        {
            ct.ThrowIfCancellationRequested();
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            count++;
            var candidate = TryParseName(info.Name, out var projectId, out var cardKey);
            var missingBirthTime = false;
            var identity = forDeletion && candidate && info is FileInfo && info.LinkTarget is null
                ? readIdentity(path, out missingBirthTime)
                : null;
            var modified = info.LastWriteTimeUtc;
            if (oldestAt is null || modified < oldestAt)
            {
                oldestAt = modified;
                oldest = info.Name;
            }

            var isRegularFile = info is FileInfo && (info.Attributes & FileAttributes.ReparsePoint) == 0;
            var entrySize = info switch
            {
                FileInfo file when isRegularFile => file.Length,
                DirectoryInfo directory when (directory.Attributes & FileAttributes.ReparsePoint) == 0
                    => DirectorySize(directory, ct),
                _ => 0,
            };
            size += entrySize;

            if (isRegularFile && candidate)
            {
                tarballs.Add(new SalvageEntry(
                    SalvageEntryKind.Tarball, info.Name, projectId, cardKey, modified, entrySize)
                {
                    TarballIdentity = identity,
                    MissingBirthTime = missingBirthTime,
                });
            }
            else
            {
                unrecognized++;
            }
        }

        return new SalvageTarballInventory(fullRoot, true, size, count, unrecognized, oldest, oldestAt, tarballs);
    }

    /// <summary>
    /// Delete one tarball. The path must resolve to a regular file directly
    /// inside the salvage root; anything else is refused.
    /// </summary>
    public static bool TryDelete(string root, SalvageEntry entry, out string? error, Action? beforeClaim = null,
        ReadTarballIdentity? readIdentity = null)
    {
        readIdentity ??= SalvageTarballIdentity.Read;
        error = null;
        var fullRoot = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(fullRoot, entry.Id));
        if (entry.Kind != SalvageEntryKind.Tarball
            || !string.Equals(Path.GetDirectoryName(path), fullRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
        {
            error = "entry is not a tarball directly inside the salvage root";
            return false;
        }
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return true;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                error = "entry is a link";
                return false;
            }
            var missingBirthTime = entry.MissingBirthTime;
            if (entry.TarballIdentity is not { } expected
                || readIdentity(path, out missingBirthTime) != expected || !MatchesInventory(info, entry))
            {
                error = missingBirthTime ? MissingCreationTime : "tarball changed since inventory";
                return false;
            }
            // Preserve the basename across a crash. Only the owner of the open
            // lock can finish the claim or put it back.
            var claimPath = Path.Combine(fullRoot, $"{ClaimPrefix}{Guid.NewGuid():N}");
            var directory = OperatingSystem.IsWindows()
                ? Directory.CreateDirectory(claimPath)
                : Directory.CreateDirectory(claimPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var claimed = Path.Combine(directory.FullName, entry.Id);
            var marker = Path.Combine(directory.FullName, ClaimLock);
            try
            {
                using var owner = File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                beforeClaim?.Invoke();
                File.Move(path, claimed, overwrite: true);
                try
                {
                    // A publication can win the race with the move. Only unlink the
                    // inventoried file, now isolated from publishers in our claim.
                    if (readIdentity(claimed, out missingBirthTime) != expected
                        || !MatchesInventory(new FileInfo(claimed), entry))
                    {
                        error = missingBirthTime ? MissingCreationTime : "tarball changed since inventory";
                        return false;
                    }
                    File.Delete(claimed);
                    return true;
                }
                finally
                {
                    if (File.Exists(claimed)) File.Move(claimed, path, overwrite: false);
                }
            }
            finally
            {
                RemoveEmptyClaim(directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return false;
        }
    }

    internal static int RestoreInterruptedClaims(string root, Action<string> log, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return 0;
        var failures = 0;
        foreach (var directory in new DirectoryInfo(root).EnumerateDirectories(ClaimPrefix + "*"))
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(directory.Name[ClaimPrefix.Length..], "N", out _)
                || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;

            var marker = Path.Combine(directory.FullName, ClaimLock);
            if (!File.Exists(marker) || new FileInfo(marker).LinkTarget is not null) continue;
            try
            {
                using (File.Open(marker, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    foreach (var file in directory.EnumerateFiles())
                    {
                        if (TryParseName(file.Name, out _, out _) && file.LinkTarget is null)
                            File.Move(file.FullName, Path.Combine(root, file.Name), overwrite: false);
                    }
                }
                RemoveEmptyClaim(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures++;
                log($"salvage-retention restore-failed claim={directory.Name} error={exception.Message}");
            }
        }
        return failures;
    }

    private static void RemoveEmptyClaim(DirectoryInfo directory)
    {
        try
        {
            if (directory.EnumerateFileSystemInfos().Any(info => info.Name != ClaimLock)) return;
            File.Delete(Path.Combine(directory.FullName, ClaimLock));
            directory.Delete();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Removing an empty directory cannot change the archive outcome.
        }
    }

    private static bool MatchesInventory(FileInfo file, SalvageEntry entry)
        => (file.Attributes & FileAttributes.ReparsePoint) == 0
            && file.LastWriteTimeUtc == entry.CreatedAt && file.Length == entry.SizeBytes;

    private static long DirectorySize(DirectoryInfo directory, CancellationToken ct)
    {
        try
        {
            long bytes = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var file in directory.EnumerateFiles("*", options))
            {
                ct.ThrowIfCancellationRequested();
                bytes += file.Length;
            }
            return bytes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}

internal delegate SalvageTarballIdentity? ReadTarballIdentity(string path, out bool missingBirthTime);

// File names, lengths and write times can all be reused by a publisher.
// Compare the file ID and its creation time, which survive the claim rename.
internal sealed record SalvageTarballIdentity(ulong Device, ulong FileId, long BirthTime)
{
    internal static SalvageTarballIdentity? Read(string path, out bool missingBirthTime)
    {
        missingBirthTime = false;
        if (OperatingSystem.IsLinux())
        {
            const int currentDirectory = -100, noFollow = 0x100;
            return Statx(currentDirectory, path, noFollow, TypeAndInode | Birth, out var file) == 0
                ? FromLinuxStatus(file, out missingBirthTime)
                : null;
        }
        if (OperatingSystem.IsMacOS())
        {
            if (MacFileMetadata.Read(path, out var file) != 0 || file.IsDirectory) return null;
            return new(file.Device, file.FileId, File.GetCreationTimeUtc(path).Ticks);
        }
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var handle = File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete);
                if (!GetFileInformationByHandle(handle, out var file)) return null;
                return new(file.Volume, ((ulong)file.IndexHigh << 32) | file.IndexLow, file.Creation);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A locked file can still be counted, but cannot be selected for deletion.
                return null;
            }
        }
        return null;
    }

    private const uint TypeAndInode = 0x101, Birth = 0x800;

    internal static SalvageTarballIdentity? FromLinuxStatus(LinuxStatus file, out bool missingBirthTime)
    {
        missingBirthTime = false;
        if ((file.Mask & TypeAndInode) != TypeAndInode || (file.Mode & 0xf000) != 0x8000)
            return null;
        // A replacement can reuse the inode, so an absent timestamp cannot stand in for zero.
        missingBirthTime = (file.Mask & Birth) == 0;
        if (missingBirthTime) return null;
        return new(((ulong)file.Major << 32) | file.Minor, file.Inode,
            file.BirthSeconds * 1_000_000_000 + file.BirthNanoseconds);
    }

    // Linux statx and Windows BY_HANDLE_FILE_INFORMATION have fixed layouts.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct LinuxStatus
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public uint BirthNanoseconds;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int directory, string path, int flags, uint mask, out LinuxStatus status);

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsInformation
    {
        [FieldOffset(4)] public long Creation;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(44)] public uint IndexHigh;
        [FieldOffset(48)] public uint IndexLow;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsInformation information);
}

internal sealed record SalvageTarballInventory(
    string Root,
    bool Exists,
    long SizeBytes,
    int EntryCount,
    int UnrecognizedCount,
    string? OldestEntry,
    DateTime? OldestEntryAt,
    IReadOnlyList<SalvageEntry> Tarballs);
