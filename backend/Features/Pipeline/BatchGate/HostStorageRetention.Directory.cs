using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgentStudio.Pipeline;

public static partial class HostStorageRetention
{
    /// <summary>
    /// Anchors instance inspection and nonrecursive removal to open directories.
    /// Linux uses no-follow openat and confined rename claims. Windows denies
    /// directory rename while a handle is open.
    /// </summary>
    internal sealed class PinnedRetentionDirectory : IDisposable
    {
        private readonly SafeFileHandle _handle;
        private readonly PinnedRetentionDirectory? _parent;
        private readonly bool _ownsParent;
        private readonly string _name;
        private readonly string _originalPath;
        public string IoPath { get; }
        public DateTime LastWriteTimeUtc => File.GetLastWriteTimeUtc(_handle);
        public IEnumerable<int> AncestorDescriptors
        {
            get
            {
                for (var directory = this; directory._parent is not null; directory = directory._parent)
                    yield return directory.Descriptor;
            }
        }

        private int Descriptor => _handle.DangerousGetHandle().ToInt32();

        private PinnedRetentionDirectory(PinnedRetentionDirectory? parent, string name,
            bool ownsParent = false)
        {
            _parent = parent;
            _name = name;
            _ownsParent = ownsParent;
            _originalPath = parent is null ? name : Path.Combine(parent._originalPath, name);
            if (OperatingSystem.IsWindows())
            {
                IoPath = parent is null ? name : Path.Combine(parent.IoPath, name);
                // FILE_READ_ATTRIBUTES, OPEN_EXISTING, BACKUP_SEMANTICS | OPEN_REPARSE_POINT.
                _handle = CreateFile(IoPath, 0x80, FileShare.ReadWrite, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            }
            else if (OperatingSystem.IsLinux())
            {
                var (directory, noFollow) = RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 or Architecture.X86 => (0x10000, 0x20000),
                    Architecture.Arm or Architecture.Arm64 => (0x4000, 0x8000),
                    _ => throw new PlatformNotSupportedException("Instance retention directory ABI is unsupported."),
                };
                // O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, relative to a pinned parent.
                var descriptor = OpenAt(parent?.Descriptor ?? -100, name, directory | noFollow | 0x80000);
                _handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
                IoPath = "/proc/self/fd/" + descriptor;
            }
            else throw new PlatformNotSupportedException("Safe instance retention is supported on Linux and Windows.");
            try
            {
                if (_handle.IsInvalid)
                    throw Failure("open");
                if ((File.GetAttributes(_handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                    != FileAttributes.Directory)
                    throw new IOException("Linked or invalid instance retention directory.");
            }
            catch { _handle.Dispose(); throw; }
        }

        public static PinnedRetentionDirectory OpenRoot(string path)
        {
            // Pin the entire chain, including ancestors of the configured state root.
            // An absolute open with O_NOFOLLOW protects only its final component.
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full)!;
            var current = new PinnedRetentionDirectory(null, root);
            try
            {
                foreach (var name in full[root.Length..].Split(Path.DirectorySeparatorChar,
                             StringSplitOptions.RemoveEmptyEntries))
                    current = new PinnedRetentionDirectory(current, name, ownsParent: true);
                return current;
            }
            catch { current.Dispose(); throw; }
        }

        public PinnedRetentionDirectory OpenChild(string name)
        {
            if (name is "" or "." or ".." || name.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
                throw new IOException("Invalid instance retention entry name.");
            return new PinnedRetentionDirectory(this, name);
        }

        public void VerifyLocation()
        {
            _parent?.VerifyLocation();
            if (OperatingSystem.IsLinux()
                && !string.Equals(new FileInfo(IoPath).LinkTarget, _originalPath, StringComparison.Ordinal))
                throw new IOException("Instance retention directory moved after inspection.");
        }

        public PinnedRetentionDirectory CreateStagingDirectory()
        {
            VerifyLocation();
            var name = ".retention-" + Guid.NewGuid().ToString("N");
            if (MakeDirectoryAt(Descriptor, name, 0x1c0) != 0) // 0700
                throw Failure("create staging directory");
            return OpenChild(name);
        }

        public void DeleteOrigin(PinnedRetentionDirectory? staging, DateTime deadlineUtc)
        {
            const string origin = "batch-state-origin";
            VerifyLocation();
            if (OperatingSystem.IsWindows())
            {
                File.Delete(Path.Combine(IoPath, origin));
                return;
            }

            var destination = staging ?? throw new IOException("Instance retention staging is unavailable.");
            ClaimAndRemove(origin, destination, origin, 0, () =>
            {
                var path = Path.Combine(destination.IoPath, origin);
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                    || File.GetLastWriteTimeUtc(path) > deadlineUtc)
                    throw new IOException("Instance retention metadata changed after inspection.");
            });
        }

        public void DeleteEmpty(PinnedRetentionDirectory? staging = null)
        {
            if (_parent is null) throw new IOException("Cannot remove the retention anchor.");
            VerifyLocation();
            if (OperatingSystem.IsWindows())
            {
                // Windows denies rename until the leaf handle is released.
                _handle.Dispose();
                Directory.Delete(Path.Combine(_parent.IoPath, _name));
                return;
            }

            // Verify the identity after claiming the name, since the entry
            // at the original name may have changed since inspection.
            var destination = staging ?? _parent;
            var claimed = ".retention-" + Guid.NewGuid().ToString("N");
            _parent.ClaimAndRemove(_name, destination, claimed, 0x200, () => // AT_REMOVEDIR
            {
                if (!string.Equals(new FileInfo(IoPath).LinkTarget,
                        Path.Combine(destination._originalPath, claimed), StringComparison.Ordinal))
                    throw new IOException("Instance retention entry was replaced after inspection.");
            });
        }

        private void ClaimAndRemove(string name, PinnedRetentionDirectory destination, string claimed,
            int unlinkFlags, Action verifyClaim)
        {
            destination.VerifyLocation();
            if (RenameAt(Descriptor, name, destination.Descriptor, claimed, 1) != 0)
                throw Failure("claim entry"); // RENAME_NOREPLACE
            var removed = false;
            try
            {
                destination.VerifyLocation();
                verifyClaim();
                if (UnlinkAt(destination.Descriptor, claimed, unlinkFlags) != 0)
                    throw Failure("unlink entry");
                removed = true;
            }
            finally
            {
                // Do not overwrite anything installed at the original name.
                if (!removed && RenameAt(destination.Descriptor, claimed, Descriptor, name, 1) != 0)
                    throw Failure("restore retained entry");
            }
        }

        public void Dispose()
        {
            _handle.Dispose();
            if (_ownsParent) _parent?.Dispose();
        }

        private static IOException Failure(string operation)
            => new("Instance retention could not " + operation + ".", new Win32Exception(Marshal.GetLastPInvokeError()));

        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        private static extern int OpenAt(int directory, string name, int flags);

        [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
        private static extern int RenameAt(int oldDirectory, string oldName, int newDirectory, string newName, uint flags);

        [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
        private static extern int MakeDirectoryAt(int directory, string name, uint mode);

        [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
        private static extern int UnlinkAt(int directory, string name, int flags);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
            IntPtr security, uint disposition, uint flags, IntPtr template);
    }
}
