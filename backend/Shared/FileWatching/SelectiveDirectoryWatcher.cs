using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentStudio.Shared;

/// <summary>One change reported by <see cref="SelectiveDirectoryWatcher"/>.</summary>
internal readonly record struct WatchedPathChange(
    WatcherChangeTypes ChangeType,
    string FullPath,
    string? OldFullPath = null);

/// <summary>
/// Watches a directory tree but leaves out the subtrees a caller excludes
/// (AGT-4800). A recursive <see cref="FileSystemWatcher"/> on Linux adds one
/// inotify watch per directory below its root and offers no way to skip a
/// subtree, so archived card folders, Git object stores and dependency folders
/// were all watched (27,681 directories on production) although every event
/// from them was discarded.
///
/// <para>
/// On Linux (x64 and arm64) this class owns one inotify instance per root and
/// adds a watch only for the root and for each directory below it whose
/// <c>excludeDirectory</c> rule returns false. An excluded directory is still
/// reported as an entry of its watched parent (create, delete, rename), but
/// nothing below it is watched. Directories created or moved in later are
/// watched under the same rule; <see cref="Refresh"/> re-evaluates the rule
/// for one directory whose state changed (for example a card that was
/// archived or restored).
/// </para>
///
/// <para>
/// Elsewhere (Windows, macOS, or when inotify cannot start) a recursive
/// <see cref="FileSystemWatcher"/> is used, because a recursive watch there is
/// one handle, and events below an excluded directory are dropped in software.
/// Both modes report the same changes.
/// </para>
///
/// <para>
/// Callbacks run on the watcher's own thread, like
/// <see cref="FileSystemWatcher"/> events. A callback that throws is logged and
/// does not stop the watcher.
/// </para>
/// </summary>
internal sealed class SelectiveDirectoryWatcher : IDisposable
{
    internal const string InotifyMode = "inotify";
    internal const string RecursiveMode = "recursive";

    private readonly Func<string, bool> _exclude;
    private readonly Action<WatchedPathChange> _onChange;
    private readonly Action<Exception>? _onError;
    private readonly ILogger? _logger;
    private readonly IDisposable _census;
    private readonly Lock _gate = new();
    private readonly Dictionary<int, string> _pathByWatch = new();
    private readonly Dictionary<string, int> _watchByPath = new(FileSystemPathComparer.Instance);
    private readonly HashSet<string> _excluded = new(FileSystemPathComparer.Instance);
    private readonly ConcurrentDictionary<string, bool> _fallbackExcluded = new(FileSystemPathComparer.Instance);
    private readonly FileSystemWatcher? _fallback;
    private readonly int _fallbackDirectories;
    private readonly Thread? _reader;
    private readonly int[] _wakePipe = [-1, -1];
    private int _fd = -1;
    private int _limitReported;
    private volatile bool _disposed;
    private volatile bool _faulted;

    public SelectiveDirectoryWatcher(
        string owner,
        string root,
        Func<string, bool> excludeDirectory,
        Action<WatchedPathChange> onChange,
        Action<Exception>? onError = null,
        ILogger? logger = null,
        bool forceRecursiveFallback = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Normalize(root);
        if (!Directory.Exists(Root))
            throw new ArgumentException($"The directory '{Root}' does not exist.", nameof(root));
        Owner = owner;
        _exclude = excludeDirectory;
        _onChange = onChange;
        _onError = onError;
        _logger = logger;

        if (!forceRecursiveFallback && TryStartInotify())
        {
            Mode = InotifyMode;
            AddTree(Root);
            _reader = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "selective-watch:" + owner,
            };
            _reader.Start();
        }
        else
        {
            Mode = RecursiveMode;
            _fallbackDirectories = CountDirectories(Root);
            _fallback = new FileSystemWatcher(Root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            _fallback.Changed += (_, e) => RaiseFallback(WatcherChangeTypes.Changed, e.FullPath, null);
            _fallback.Created += (_, e) => RaiseFallback(WatcherChangeTypes.Created, e.FullPath, null);
            _fallback.Deleted += (_, e) => RaiseFallback(WatcherChangeTypes.Deleted, e.FullPath, null);
            _fallback.Renamed += (_, e) => RaiseFallback(WatcherChangeTypes.Renamed, e.FullPath, e.OldFullPath);
            // An overflow only drops events; any other error can stop the
            // recursive watcher, so the owner has to start a new one.
            _fallback.Error += (_, e) =>
            {
                var error = e.GetException();
                if (error is InternalBufferOverflowException) RaiseError(error);
                else RaiseFatal(error);
            };
            _fallback.EnableRaisingEvents = true;
        }
        _census = FileWatchCensus.Register(owner, () => WatchedDirectoryCount, () => ExcludedSubtreeCount);
    }

    public string Owner { get; }
    public string Root { get; }

    /// <summary><see cref="InotifyMode"/> or <see cref="RecursiveMode"/>.</summary>
    public string Mode { get; }

    /// <summary>
    /// True once the watch stopped delivering events after an error. The
    /// owner disposes a faulted watcher and starts a new one (AGT-5341).
    /// </summary>
    public bool IsFaulted => _faulted;

    /// <summary>
    /// Directories covered: inotify watches in <see cref="InotifyMode"/>, the
    /// directories below the root at start in <see cref="RecursiveMode"/>.
    /// </summary>
    public int WatchedDirectoryCount
    {
        get
        {
            if (_fallback is not null) return _fallbackDirectories;
            lock (_gate) return _pathByWatch.Count;
        }
    }

    /// <summary>Excluded subtree roots currently known below watched directories.</summary>
    public int ExcludedSubtreeCount
    {
        get
        {
            if (_fallback is not null) return _fallbackExcluded.Count(pair => pair.Value);
            lock (_gate) return _excluded.Count;
        }
    }

    /// <summary>Whether <paramref name="directory"/> currently has its own watch.</summary>
    public bool IsWatching(string directory)
    {
        var path = Normalize(directory);
        if (_fallback is not null) return !IsBelowExcluded(path, includeSelf: true);
        lock (_gate) return _watchByPath.ContainsKey(path);
    }

    /// <summary>
    /// Re-evaluates the exclusion rule for <paramref name="directory"/>: a
    /// watched directory that is now excluded loses the watches of its
    /// subtree, and an unwatched directory under a watched parent that is no
    /// longer excluded is watched with its subtree.
    /// </summary>
    public void Refresh(string directory)
    {
        if (_disposed) return;
        var path = Normalize(directory);
        if (_fallback is not null)
        {
            foreach (var key in _fallbackExcluded.Keys)
            {
                if (IsSameOrBelow(key, path)) _fallbackExcluded.TryRemove(key, out _);
            }
            return;
        }

        bool watched, parentWatched;
        var parent = Path.GetDirectoryName(path);
        lock (_gate)
        {
            watched = _watchByPath.ContainsKey(path);
            parentWatched = parent is not null && _watchByPath.ContainsKey(parent);
        }
        if (watched)
        {
            if (!IsRoot(path) && IsExcluded(path))
            {
                RemoveSubtree(path);
                lock (_gate) _excluded.Add(path);
            }
            return;
        }
        if (parentWatched && Directory.Exists(path)) AddTree(path);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _census.Dispose();
        if (_fallback is not null)
        {
            _fallback.EnableRaisingEvents = false;
            _fallback.Dispose();
            return;
        }

        if (_reader is null)
        {
            CloseDescriptors();
            return;
        }
        // The reader closes the descriptors when its loop ends.
        Wake();
        if (Thread.CurrentThread != _reader && !_reader.Join(TimeSpan.FromSeconds(2)))
            _logger?.LogWarning("selective-watch-reader-did-not-stop owner={Owner}", Owner);
    }

    // ---- inotify ---------------------------------------------------------------------------------

    private const uint InModify = 0x2;
    private const uint InAttrib = 0x4;
    private const uint InMovedFrom = 0x40;
    private const uint InMovedTo = 0x80;
    private const uint InCreate = 0x100;
    private const uint InDelete = 0x200;
    private const uint InQueueOverflow = 0x4000;
    private const uint InIgnored = 0x8000;
    private const uint InOnlyDirectory = 0x0100_0000;
    private const uint InDontFollow = 0x0200_0000;
    private const uint InExcludeUnlinked = 0x0400_0000;
    private const uint InIsDirectory = 0x4000_0000;
    private const uint WatchMask = InModify | InAttrib | InMovedFrom | InMovedTo | InCreate | InDelete
        | InOnlyDirectory | InExcludeUnlinked;
    // O_NONBLOCK and O_CLOEXEC; identical on Linux x64 and arm64.
    private const int NonBlock = 0x800;
    private const int CloseOnExec = 0x8_0000;
    private const int ErrorInterrupted = 4;
    private const int ErrorNoEntry = 2;
    private const int ErrorTryAgain = 11;
    private const int ErrorNotDirectory = 20;
    private const int ErrorNoSpace = 28;
    private const short PollIn = 1;
    private const int EventHeaderBytes = 16;
    private const int MovePairWaitMilliseconds = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int Fd;
        public short Events;
        public short ReturnedEvents;
    }

    [DllImport("libc", EntryPoint = "inotify_init1", SetLastError = true)]
    private static extern int InotifyInit(int flags);

    [DllImport("libc", EntryPoint = "inotify_add_watch", SetLastError = true)]
    private static extern int InotifyAddWatch(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mask);

    [DllImport("libc", EntryPoint = "inotify_rm_watch", SetLastError = true)]
    private static extern int InotifyRemoveWatch(int fd, int watch);

    [DllImport("libc", EntryPoint = "pipe2", SetLastError = true)]
    private static extern int Pipe([Out] int[] descriptors, int flags);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll([In, Out] PollDescriptor[] descriptors, nuint count, int timeout);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint Read(int fd, [Out] byte[] buffer, nint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint Write(int fd, byte[] buffer, nint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);

    private static bool InotifySupported =>
        OperatingSystem.IsLinux()
        && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    private bool TryStartInotify()
    {
        if (!InotifySupported) return false;
        try
        {
            var fd = InotifyInit(NonBlock | CloseOnExec);
            if (fd < 0)
            {
                _logger?.LogWarning("selective-watch-inotify-unavailable owner={Owner} errno={Errno}",
                    Owner, Marshal.GetLastPInvokeError());
                return false;
            }
            if (Pipe(_wakePipe, NonBlock | CloseOnExec) != 0)
            {
                _logger?.LogWarning("selective-watch-pipe-unavailable owner={Owner} errno={Errno}",
                    Owner, Marshal.GetLastPInvokeError());
                Close(fd);
                return false;
            }
            _fd = fd;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            SilentCatch.Note(ex, "SelectiveDirectoryWatcher: inotify interop unavailable");
            return false;
        }
    }

    private void ReadLoop()
    {
        var buffer = new byte[64 * 1024];
        var descriptors = new PollDescriptor[2];
        PendingMove? pending = null;
        try
        {
            while (!_disposed)
            {
                descriptors[0] = new PollDescriptor { Fd = _fd, Events = PollIn };
                descriptors[1] = new PollDescriptor { Fd = _wakePipe[0], Events = PollIn };
                // A rename reaches the queue as two events, and a read can
                // return between them. A move-out waits briefly for its
                // move-in before it is reported as a delete.
                var ready = Poll(descriptors, 2, pending is null ? -1 : MovePairWaitMilliseconds);
                if (ready < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == ErrorInterrupted) continue;
                    RaiseFatal(new IOException($"poll failed for the watch of '{Root}' (errno {errno})."));
                    return;
                }
                if (_disposed || descriptors[1].ReturnedEvents != 0) return;
                if (ready == 0)
                {
                    if (pending is { } lone)
                    {
                        pending = null;
                        MovedOut(lone);
                    }
                    continue;
                }

                while (true)
                {
                    var read = Read(_fd, buffer, buffer.Length);
                    if (read < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        if (errno == ErrorInterrupted) continue;
                        if (errno == ErrorTryAgain) break;
                        RaiseFatal(new IOException($"read failed for the watch of '{Root}' (errno {errno})."));
                        return;
                    }
                    if (read == 0) break;
                    Process(buffer, (int)read, ref pending);
                }
            }
        }
        catch (Exception ex)
        {
            RaiseFatal(ex);
        }
        finally
        {
            CloseDescriptors();
        }
    }

    private readonly record struct PendingMove(uint Cookie, string Path, bool IsDirectory);

    private void Process(byte[] buffer, int length, ref PendingMove? pending)
    {
        var offset = 0;
        while (offset + EventHeaderBytes <= length)
        {
            var watch = BitConverter.ToInt32(buffer, offset);
            var mask = BitConverter.ToUInt32(buffer, offset + 4);
            var cookie = BitConverter.ToUInt32(buffer, offset + 8);
            var nameLength = BitConverter.ToInt32(buffer, offset + 12);
            string? name = null;
            if (nameLength > 0)
            {
                var span = buffer.AsSpan(offset + EventHeaderBytes, nameLength);
                var end = span.IndexOf((byte)0);
                name = Encoding.UTF8.GetString(end >= 0 ? span[..end] : span);
            }
            offset += EventHeaderBytes + nameLength;
            Handle(watch, mask, cookie, name, ref pending);
        }
    }

    private void Handle(int watch, uint mask, uint cookie, string? name, ref PendingMove? pending)
    {
        if ((mask & InQueueOverflow) != 0)
        {
            RaiseError(new InternalBufferOverflowException(
                $"Too many changes at once in '{Root}'; the kernel event queue overflowed."));
            return;
        }
        if ((mask & InIgnored) != 0)
        {
            lock (_gate)
            {
                if (_pathByWatch.Remove(watch, out var removed)
                    && _watchByPath.TryGetValue(removed, out var current) && current == watch)
                    _watchByPath.Remove(removed);
            }
            return;
        }

        string? directory;
        lock (_gate) _pathByWatch.TryGetValue(watch, out directory);
        // Events about a watched directory itself (no name) are reported by its parent.
        if (directory is null || string.IsNullOrEmpty(name)) return;
        var path = Path.Join(directory, name);
        var isDirectory = (mask & InIsDirectory) != 0;

        if ((mask & InMovedTo) != 0)
        {
            if (pending is { } from && from.Cookie == cookie)
            {
                pending = null;
                if (from.IsDirectory) Forget(from.Path);
                if (isDirectory) AddTree(path);
                Raise(new WatchedPathChange(WatcherChangeTypes.Renamed, path, from.Path));
                return;
            }
            if (pending is { } stale)
            {
                pending = null;
                MovedOut(stale);
            }
            if (isDirectory) AddTree(path);
            Raise(new WatchedPathChange(WatcherChangeTypes.Created, path));
            return;
        }

        if (pending is { } unpaired)
        {
            pending = null;
            MovedOut(unpaired);
        }

        if ((mask & InMovedFrom) != 0)
        {
            pending = new PendingMove(cookie, path, isDirectory);
        }
        else if ((mask & InCreate) != 0)
        {
            if (isDirectory) AddTree(path);
            Raise(new WatchedPathChange(WatcherChangeTypes.Created, path));
        }
        else if ((mask & InDelete) != 0)
        {
            if (isDirectory) Forget(path);
            Raise(new WatchedPathChange(WatcherChangeTypes.Deleted, path));
        }
        else if ((mask & (InModify | InAttrib)) != 0)
        {
            Raise(new WatchedPathChange(WatcherChangeTypes.Changed, path));
        }
    }

    private void MovedOut(PendingMove move)
    {
        if (move.IsDirectory) Forget(move.Path);
        Raise(new WatchedPathChange(WatcherChangeTypes.Deleted, move.Path));
    }

    /// <summary>Drops the watches and exclusion records at and below <paramref name="path"/>.</summary>
    private void Forget(string path)
    {
        RemoveSubtree(path);
        lock (_gate) _excluded.RemoveWhere(excluded => IsSameOrBelow(excluded, path));
    }

    private void AddTree(string top)
    {
        var pending = new Stack<string>();
        pending.Push(top);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            if (!IsRoot(directory) && IsExcluded(directory))
            {
                lock (_gate) _excluded.Add(directory);
                continue;
            }
            if (!AddWatch(directory)) continue;
            try
            {
                foreach (var child in Directory.EnumerateDirectories(directory, "*", ChildDirectories))
                    pending.Push(child);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Removed or unreadable between the watch and the listing: the
                // parent's event reports it.
                SilentCatch.Note(ex, "SelectiveDirectoryWatcher: directory listing failed");
            }
        }
    }

    private static readonly EnumerationOptions ChildDirectories = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    private bool AddWatch(string directory)
    {
        lock (_gate)
        {
            if (_disposed || _fd < 0) return false;
            // The root may be a symbolic link (a relocated workspace), like a
            // FileSystemWatcher root; directories below it are never followed.
            var watch = InotifyAddWatch(_fd, directory, IsRoot(directory) ? WatchMask : WatchMask | InDontFollow);
            if (watch < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno is ErrorNoEntry or ErrorNotDirectory) return false;
                if (errno == ErrorNoSpace && Interlocked.Exchange(ref _limitReported, 1) == 0)
                {
                    _logger?.LogError(
                        "selective-watch-limit-reached owner={Owner} root={Root} watched={Watched}; raise fs.inotify.max_user_watches",
                        Owner, Root, _pathByWatch.Count);
                    ThreadPool.QueueUserWorkItem(_ => RaiseError(new IOException(
                        $"The inotify watch limit was reached while watching '{Root}'.")));
                }
                else if (errno != ErrorNoSpace)
                {
                    _logger?.LogDebug("selective-watch-add-failed owner={Owner} path={Path} errno={Errno}",
                        Owner, directory, errno);
                }
                return false;
            }
            if (_pathByWatch.TryGetValue(watch, out var previous)
                && _watchByPath.TryGetValue(previous, out var previousWatch) && previousWatch == watch)
                _watchByPath.Remove(previous);
            _pathByWatch[watch] = directory;
            _watchByPath[directory] = watch;
            _excluded.Remove(directory);
            return true;
        }
    }

    private void RemoveSubtree(string path)
    {
        lock (_gate)
        {
            if (_fd < 0) return;
            var removed = _watchByPath.Where(pair => IsSameOrBelow(pair.Key, path)).ToList();
            foreach (var (directory, watch) in removed)
            {
                _watchByPath.Remove(directory);
                _pathByWatch.Remove(watch);
                InotifyRemoveWatch(_fd, watch);
            }
        }
    }

    private void Wake()
    {
        // Under the gate: the reader closes the pipe under the same gate, so a
        // descriptor number reused by another file is never written to.
        lock (_gate)
        {
            if (_wakePipe[1] >= 0) Write(_wakePipe[1], [1], 1);
        }
    }

    private void CloseDescriptors()
    {
        lock (_gate)
        {
            if (_fd >= 0) Close(_fd);
            _fd = -1;
            for (var i = 0; i < _wakePipe.Length; i++)
            {
                if (_wakePipe[i] >= 0) Close(_wakePipe[i]);
                _wakePipe[i] = -1;
            }
            _pathByWatch.Clear();
            _watchByPath.Clear();
            _excluded.Clear();
        }
    }

    // ---- recursive fallback ----------------------------------------------------------------------

    private void RaiseFallback(WatcherChangeTypes type, string path, string? oldPath)
    {
        if (IsBelowExcluded(path, includeSelf: false)
            && (oldPath is null || IsBelowExcluded(oldPath, includeSelf: false))) return;
        Raise(new WatchedPathChange(type, path, oldPath));
    }

    /// <summary>
    /// Whether an excluded directory lies between the root and
    /// <paramref name="path"/> (its parent and up; the path itself too when
    /// <paramref name="includeSelf"/>).
    /// </summary>
    private bool IsBelowExcluded(string path, bool includeSelf)
    {
        var current = includeSelf ? path : Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(current) && IsSameOrBelow(current, Root) && !IsRoot(current))
        {
            var directory = current;
            if (_fallbackExcluded.GetOrAdd(directory, IsExcluded)) return true;
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    private static int CountDirectories(string root)
    {
        try
        {
            return 1 + Directory.EnumerateDirectories(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "SelectiveDirectoryWatcher: directory count failed");
            return 1;
        }
    }

    // ---- shared ----------------------------------------------------------------------------------

    private bool IsExcluded(string directory)
    {
        try { return _exclude(directory); }
        catch (Exception ex)
        {
            // Watching too much is safe; missing a change is not.
            _logger?.LogDebug(ex, "selective-watch-rule-failed owner={Owner} path={Path}", Owner, directory);
            return false;
        }
    }

    private void Raise(WatchedPathChange change)
    {
        if (_disposed) return;
        try { _onChange(change); }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "selective-watch-subscriber-failed owner={Owner} path={Path}", Owner, change.FullPath);
        }
    }

    /// <summary>
    /// Test seam: reports an error the way a kernel queue overflow does, or,
    /// with <paramref name="stopsDelivery"/>, ends delivery the way a failed
    /// poll or read does, without breaking a kernel descriptor.
    /// </summary>
    internal void ReportErrorForTest(Exception error, bool stopsDelivery)
    {
        if (!stopsDelivery)
        {
            RaiseError(error);
            return;
        }
        if (_fallback is not null) _fallback.EnableRaisingEvents = false;
        else Wake();
        RaiseFatal(error);
    }

    private void RaiseFatal(Exception? error)
    {
        _faulted = true;
        RaiseError(error);
    }

    private void RaiseError(Exception? error)
    {
        if (_disposed) return;
        var exception = error ?? new IOException($"The watch of '{Root}' reported an unknown error.");
        _logger?.LogWarning(exception, "selective-watch-error owner={Owner} root={Root}", Owner, Root);
        try { _onError?.Invoke(exception); }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "selective-watch-error-subscriber-failed owner={Owner}", Owner);
        }
    }

    private bool IsRoot(string path) => FileSystemPathComparer.Instance.Equals(path, Root);

    private static bool IsSameOrBelow(string path, string directory)
    {
        if (FileSystemPathComparer.Instance.Equals(path, directory)) return true;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return path.Length > directory.Length
            && path.StartsWith(directory, comparison)
            && (path[directory.Length] == Path.DirectorySeparatorChar
                || path[directory.Length] == Path.AltDirectorySeparatorChar);
    }

    private static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
