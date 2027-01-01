using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AgentRunner;

/// <summary>
/// The host salvage directory: worktree tarballs written by the retired host
/// snapshot script as <c>[&lt;project&gt;-]&lt;card&gt;[-&lt;suffix&gt;]-&lt;stamp&gt;.tgz</c>.
/// Only top-level regular files with that name shape are retention candidates;
/// every other entry is measured for the report but never deleted.
/// </summary>
internal static partial class SalvageTarballStore
{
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
    public static SalvageTarballInventory Inventory(string root, CancellationToken ct = default)
    {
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
            var identity = candidate && info is FileInfo && info.LinkTarget is null
                ? SalvageTarballIdentity.Read(path)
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
    public static bool TryDelete(string root, SalvageEntry entry, out string? error, Action? beforeClaim = null)
    {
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
            if (entry.TarballIdentity is not { } expected
                || SalvageTarballIdentity.Read(path) != expected || !MatchesInventory(info, entry))
            {
                error = "tarball changed since inventory";
                return false;
            }
            beforeClaim?.Invoke();
            // Claim the name with a same-directory rename. A publisher can reuse
            // the public path immediately, so never unlink that path.
            var claimed = Path.Combine(fullRoot, $".salvage-{Guid.NewGuid():N}.tmp");
            File.Move(path, claimed, overwrite: true);
            var deleted = false;
            try
            {
                var file = new FileInfo(claimed);
                if (!expected.SameFile(SalvageTarballIdentity.Read(claimed)) || !MatchesInventory(file, entry))
                {
                    error = "tarball changed since inventory";
                    return false;
                }
                file.Delete();
                deleted = true;
                return true;
            }
            finally
            {
                // Never overwrite another publication during rollback. On a
                // collision the claimed file stays recoverable outside retention.
                if (!deleted) File.Move(claimed, path, overwrite: false);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return false;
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

// File names, lengths and write times can all be reused by a publisher.
// The change time also detects in-place edits, but a rename itself can change it.
internal sealed record SalvageTarballIdentity(
    ulong Device, ulong FileId, long BirthTime, long ChangeTime, uint ChangeNanoseconds)
{
    internal bool SameFile(SalvageTarballIdentity? other)
        => other is not null && Device == other.Device && FileId == other.FileId && BirthTime == other.BirthTime;

    internal static SalvageTarballIdentity? Read(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            const int currentDirectory = -100, noFollow = 0x100;
            const uint typeInodeAndChange = 0x181, birth = 0x800;
            if (Statx(currentDirectory, path, noFollow, typeInodeAndChange | birth, out var file) != 0
                || (file.Mask & typeInodeAndChange) != typeInodeAndChange || (file.Mode & 0xf000) != 0x8000)
                return null;
            return new(((ulong)file.Major << 32) | file.Minor, file.Inode,
                (file.Mask & birth) == 0 ? 0 : file.BirthSeconds * 1_000_000_000 + file.BirthNanoseconds,
                file.ChangeSeconds, file.ChangeNanoseconds);
        }
        if (OperatingSystem.IsMacOS())
        {
            if (MacFileMetadata.Read(path, out var file) != 0 || file.IsDirectory) return null;
            return new(file.Device, file.FileId, File.GetCreationTimeUtc(path).Ticks, 0, 0);
        }
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var handle = File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete);
                if (!GetFileInformationByHandle(handle, out var file)) return null;
                return new(file.Volume, ((ulong)file.IndexHigh << 32) | file.IndexLow, file.Creation, 0, 0);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A locked file can still be counted, but cannot be selected for deletion.
                return null;
            }
        }
        return null;
    }

    // Linux statx and Windows BY_HANDLE_FILE_INFORMATION have fixed layouts.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatus
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public uint BirthNanoseconds;
        [FieldOffset(96)] public long ChangeSeconds;
        [FieldOffset(104)] public uint ChangeNanoseconds;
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
