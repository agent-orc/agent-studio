using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentRunner;

/// <summary>Classifies Unix entries without opening their contents, and pins regular files before reading.</summary>
internal static class PostMergeCheckpointFile
{
    internal const int Regular = 0x8000;
    private const int TypeMask = 0xf000;

    internal static int Kind(string path)
    {
        if (OperatingSystem.IsWindows()) return Regular;
        return Mode(-100, path, noFollow: true) & TypeMask;
    }

    internal static FileStream OpenRead(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new IOException($"Checkpoint entry is not a regular file: {path}");
            return File.OpenRead(path);
        }
        if (Kind(path) != Regular)
            throw new IOException($"Checkpoint entry is not a regular file: {path}");

        // Linux O_PATH pins the inode without invoking a device or FIFO open.
        // Reopening the pinned descriptor cannot race a replacement of the name.
        if (OperatingSystem.IsLinux())
        {
            using var pinned = Open(path, 0x200000 | 0x80000 | LinuxNoFollow);
            if ((Mode(pinned.DangerousGetHandle().ToInt32(), "", noFollow: false) & TypeMask) != Regular)
                throw new IOException($"Checkpoint entry changed kind: {path}");
            return File.OpenRead($"/proc/self/fd/{pinned.DangerousGetHandle().ToInt32()}");
        }

        // Darwin uses O_NONBLOCK and O_NOFOLLOW. Validate the opened inode before reading.
        var handle = Open(path, 4 | 0x100 | 0x1000000);
        try
        {
            if ((Mode(handle.DangerousGetHandle().ToInt32(), "", noFollow: false) & TypeMask) != Regular)
                throw new IOException($"Checkpoint entry changed kind: {path}");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    internal static string ReadText(string path)
    {
        using var stream = OpenRead(path);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static int LinuxNoFollow => RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64
        ? 0x8000 : 0x20000;

    private static SafeFileHandle Open(string path, int flags)
    {
        var handle = new SafeFileHandle((nint)UnixOpen(path, flags), ownsHandle: true);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw new IOException($"Cannot open checkpoint entry: {path}");
    }

    private static int Mode(int descriptor, string path, bool noFollow)
    {
        if (OperatingSystem.IsLinux())
        {
            if (LinuxStat(descriptor, path, noFollow ? 0x100 : 0x1000, 1, out var status) == 0)
                return status.Mode;
        }
        else if (OperatingSystem.IsMacOS())
        {
            var result = noFollow ? MacLStat(path, out var status) : MacFStat(descriptor, out status);
            if (result == 0) return status.Mode;
        }
        throw new IOException($"Cannot classify checkpoint entry: {path}");
    }

    // statx has the same layout on Linux x64 and arm64. Darwin uses its native stat layout.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatus { [FieldOffset(28)] public ushort Mode; }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStatus { [FieldOffset(4)] public ushort Mode; }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStat(int descriptor, string path, int flags, uint mask, out LinuxStatus status);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int MacLStat(string path, out MacStatus status);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int MacFStat(int descriptor, out MacStatus status);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int UnixOpen(string path, int flags);
}
