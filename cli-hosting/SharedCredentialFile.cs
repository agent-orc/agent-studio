using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace AgentStudio.CliHosting;

/// <summary>
/// The credential file of one Codex sign-in entry. Codex 0.170.0 and later refuses to save a
/// refreshed token while the file has more than one hard link.
/// </summary>
internal static class SharedCredentialFile
{
    /// <summary>One fixed name, so that the next start finds the rest of an interrupted replacement.</summary>
    internal static string TemporaryPath(string path) => path + ".studio-own-file.tmp";

    /// <summary>The file Codex writes. It follows a symbolic link at the entry's own path.</summary>
    internal static string Resolve(string path)
    {
        var file = new FileInfo(path);
        return file.LinkTarget is null ? path : file.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
    }

    /// <summary>The number of hard links, or zero when the file is absent.</summary>
    internal static uint CountLinks(string path)
    {
        if (!File.Exists(path)) return 0;
        if (OperatingSystem.IsLinux())
        {
            const int currentDirectory = -100;
            const uint linkCount = 0x4;
            if (LinuxFileMetadata.Read(currentDirectory, path, 0, linkCount, out var metadata) == 0
                && (metadata.Mask & linkCount) != 0) return metadata.Links;
        }
        else if (OperatingSystem.IsWindows())
        {
            using var handle = File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete);
            if (GetFileInformationByHandle(handle, out var information)) return information.Links;
        }
        // Execution hosts run Linux or Windows. Other systems have no managed task homes to detach.
        else return 1;
        throw new IOException("Cannot read the number of hard links of a credential file.",
            new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    /// <summary>
    /// Publish the same content as a file of its own. The rename leaves the other hard links on the
    /// old file. The caller must hold every place of the entry. Returns false when a CLI without a
    /// place, such as a chat, changed the file meanwhile; its newer token then stays in force.
    /// </summary>
    internal static bool TryReplaceWithOwnFile(string path, Action? beforePublish = null)
    {
        var temporary = TemporaryPath(path);
        var modifiedAt = File.GetLastWriteTimeUtc(path);
        var content = ReadAll(path);
        // An older CLI truncates the file before it writes the new token.
        if (content.Length == 0) return false;
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            // The write time is the credential generation that hosts report. The content is the same.
            File.SetLastWriteTimeUtc(temporary, modifiedAt);
            beforePublish?.Invoke();
            if (!CryptographicOperations.FixedTimeEquals(content, ReadAll(path))) return false;
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        finally { File.Delete(temporary); }
    }

    private static byte[] ReadAll(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var content = new MemoryStream();
        stream.CopyTo(content);
        return content.ToArray();
    }

    // BY_HANDLE_FILE_INFORMATION
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInformation { [FieldOffset(40)] public uint Links; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WindowsFileInformation information);
}
