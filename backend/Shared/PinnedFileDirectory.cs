using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentStudio.Shared;

/// <summary>
/// Pins every directory below the repository. Unix I/O uses the open parent
/// descriptor; Windows directory handles deny rename/deletion until disposal.
/// This complements the shared path check across check/open/replace races.
/// </summary>
internal sealed class PinnedFileDirectory : IDisposable
{
    private readonly List<SafeFileHandle> _handles = [];
    public string IoPath { get; private set; } = "";
    private int Descriptor => _handles[^1].DangerousGetHandle().ToInt32();

    // Linux ARM uses different O_DIRECTORY/O_NOFOLLOW bits from x86.
    // Keep the ABI selection in one place and refuse unrecognised platforms.
    internal static (int Directory, int NoFollow, int CloseOnExec, int NonBlock) UnixOpenFlags(
        bool macOS, Architecture architecture) => (macOS, architecture) switch
        {
            (true, Architecture.X64 or Architecture.Arm64) => (0x100000, 0x100, 0x1000000, 4),
            (false, Architecture.X64 or Architecture.X86) => (0x10000, 0x20000, 0x80000, 0x800),
            (false, Architecture.Arm or Architecture.Arm64) => (0x4000, 0x8000, 0x80000, 0x800),
            _ => throw new PlatformNotSupportedException("Design evidence file ABI is not supported."),
        };

    public static PinnedFileDirectory Open(string root, string path)
    {
        if (!FilesystemPathBoundary.IsPathUnderWithoutLinks(root, path))
            throw new IOException("The directory could not be opened without links.");
        var result = new PinnedFileDirectory();
        try
        {
            var current = Path.GetFullPath(root);
            var segments = Path.GetRelativePath(current, path)
                .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            result.PinDirectory(current, -100);
            foreach (var segment in segments)
            {
                if (segment == ".") continue;
                current = Path.Combine(current, segment);
                result.PinDirectory(OperatingSystem.IsWindows() ? current : segment,
                    OperatingSystem.IsWindows() ? -1 : result.Descriptor);
            }
            result.IoPath = OperatingSystem.IsWindows() ? current
                : (OperatingSystem.IsMacOS() ? "/dev/fd/" : "/proc/self/fd/") + result.Descriptor;
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private void PinDirectory(string path, int parent)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
            handle = CreateFile(path, 0x80, FileShare.ReadWrite, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        else
        {
            // macOS AT_FDCWD differs from Linux.
            if (OperatingSystem.IsMacOS() && parent == -100) parent = -2;
            var flags = UnixOpenFlags(OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture);
            handle = UnixOpen(parent, path, flags.Directory | flags.NoFollow | flags.CloseOnExec);
        }
        _handles.Add(handle);
        if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("The directory could not be opened without links.");
    }

    public FileStream OpenRead(string name)
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
            handle = CreateFile(Path.Combine(IoPath, name), 0x80000000, FileShare.Read | FileShare.Delete,
                IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        else
        {
            var flags = UnixOpenFlags(OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture);
            handle = UnixOpen(Descriptor, name, flags.NoFollow | flags.CloseOnExec | flags.NonBlock);
        }
        try
        {
            if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException("The file could not be opened without links.");
            if (!OperatingSystem.IsWindows() && !IsUnixRegularFile(handle))
                throw new IOException("The file must be a regular file.");
            var stream = new FileStream(handle, FileAccess.Read);
            if (stream.CanSeek) return stream;
            stream.Dispose();
            throw new IOException("The file must be a regular file.");
        }
        catch { handle.Dispose(); throw; }
    }

    public void Replace(string name, string text, SafeFileHandle source)
    {
        var temporary = Path.Combine(IoPath, ".accepted-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode(source));
                using var writer = new StreamWriter(output, leaveOpen: true);
                writer.Write(text);
                writer.Flush();
                output.Flush(flushToDisk: true);
            }
            // Rename replaces the directory entry itself, never a substituted
            // leaf link's target. Both paths use the same pinned parent.
            File.Move(temporary, Path.Combine(IoPath, name), overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public void Dispose()
    {
        for (var i = _handles.Count - 1; i >= 0; i--) _handles[i].Dispose();
    }

    private static SafeFileHandle UnixOpen(int parent, string name, int flags)
        => new((nint)OpenAt(parent, name, flags), ownsHandle: true);

    private static bool IsUnixRegularFile(SafeFileHandle handle)
    {
        var descriptor = handle.DangerousGetHandle().ToInt32();
        if (OperatingSystem.IsMacOS())
            return MacStat(descriptor, out var status) == 0 && (status.Mode & 0xf000) == 0x8000;
        return LinuxStat(descriptor, "", 0x1000, 1, out var linuxStatus) == 0
            && (linuxStatus.Mode & 0xf000) == 0x8000;
    }

    // statx with AT_EMPTY_PATH checks the open Linux handle, including on
    // arm64. Darwin's fstat has a different layout and mode offset.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileStatus { [FieldOffset(28)] public ushort Mode; }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacFileStatus { [FieldOffset(4)] public ushort Mode; }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStat(int descriptor, string path, int flags, uint mask, out LinuxFileStatus status);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int MacStat(int descriptor, out MacFileStatus status);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int directory, string name, int flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
}
