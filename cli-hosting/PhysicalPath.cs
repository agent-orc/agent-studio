using System.Runtime.InteropServices;

namespace AgentStudio.CliHosting;

public static class PhysicalPath
{
    // The string marshaller copies and frees the buffer allocated by libc.
    [DllImport("libc", EntryPoint = "realpath")]
    [return: MarshalAs(UnmanagedType.LPUTF8Str)]
    private static extern string? RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint buffer);

    /// <summary>Resolves directory links along an existing path.</summary>
    public static string? ResolveDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Exists) return null;
        if (OperatingSystem.IsLinux()) return RealPath(directory.FullName, 0);
        if (directory.Parent is { } parent)
        {
            if (ResolveDirectory(parent.FullName) is not { } physicalParent) return null;
            directory = new DirectoryInfo(Path.Combine(physicalParent, directory.Name));
        }
        return directory.ResolveLinkTarget(returnFinalTarget: true) is { } target
            ? ResolveDirectory(target.FullName)
            : directory.FullName;
    }
}
