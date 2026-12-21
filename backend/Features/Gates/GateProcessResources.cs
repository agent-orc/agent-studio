using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace AgentStudio.Gates;

/// <summary>
/// Samples the shell and its descendants, including workers, every five seconds.
/// CPU is a sampled lower bound: children that start and exit between snapshots
/// cannot be counted. Missing host telemetry never earns an extension.
/// </summary>
internal interface IGateProcessResources : IDisposable
{
    GateResourceEvidence Sample();
}

internal enum GateResourceOperatingSystem
{
    Other,
    Linux,
    Windows,
}

internal readonly record struct GateWindowsProcessEntry(int ProcessId, int ParentProcessId);

/// <summary>
/// The OS-specific snapshot boundary. Its internal constructor lets tests feed
/// recorded Windows Toolhelp and GetSystemTimes values through the same branch
/// while running on Linux.
/// </summary>
internal sealed class GateProcessResourcePlatform
{
    private readonly GateResourceOperatingSystem _operatingSystem;
    private readonly Func<SystemLoadThrottle.CpuTicks?> _readHostCpu;
    private readonly Func<IReadOnlyList<GateWindowsProcessEntry>> _readWindowsProcesses;
    private readonly string _procRoot = "/proc";

    private GateProcessResourcePlatform()
    {
        _operatingSystem = OperatingSystem.IsLinux()
            ? GateResourceOperatingSystem.Linux
            : OperatingSystem.IsWindows()
                ? GateResourceOperatingSystem.Windows
                : GateResourceOperatingSystem.Other;
        _readHostCpu = ReadHostCpu;
        _readWindowsProcesses = ReadNativeWindowsProcesses;
        ProcessorCount = _operatingSystem == GateResourceOperatingSystem.Linux
            ? File.ReadLines("/proc/stat").Count(line =>
                line.Length > 3 && line.StartsWith("cpu", StringComparison.Ordinal) && char.IsDigit(line[3]))
            : Environment.ProcessorCount;
    }

    internal GateProcessResourcePlatform(
        GateResourceOperatingSystem operatingSystem,
        Func<SystemLoadThrottle.CpuTicks?> readHostCpu,
        Func<IReadOnlyList<GateWindowsProcessEntry>> readWindowsProcesses,
        int processorCount, string procRoot = "/proc")
    {
        _operatingSystem = operatingSystem;
        _readHostCpu = readHostCpu;
        _readWindowsProcesses = readWindowsProcesses;
        _procRoot = procRoot;
        ProcessorCount = Math.Max(1, processorCount);
    }

    internal static GateProcessResourcePlatform Current { get; } = new();
    internal int ProcessorCount { get; }
    internal bool IsLinux => _operatingSystem == GateResourceOperatingSystem.Linux;
    internal SystemLoadThrottle.CpuTicks? ReadHostCpuTicks() => _readHostCpu();

    internal Dictionary<int, int> ReadParents()
    {
        var result = new Dictionary<int, int>();
        if (IsLinux)
        {
            foreach (var directory in Directory.EnumerateDirectories(_procRoot))
            {
                if (!int.TryParse(Path.GetFileName(directory), out var pid)) continue;
                try
                {
                    var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                    var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                    if (int.TryParse(fields[1], out var parent)) result[pid] = parent;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { SilentCatch.Note(ex, "GateProcessResources: child vanished from proc snapshot"); }
            }
        }
        else if (_operatingSystem == GateResourceOperatingSystem.Windows)
        {
            foreach (var entry in _readWindowsProcesses())
                result[entry.ProcessId] = entry.ParentProcessId;
        }
        return result;
    }

    internal long? ReadPssBytes(int pid)
    {
        try
        {
            var path = Path.Combine(_procRoot, pid.ToString(CultureInfo.InvariantCulture), "smaps_rollup");
            foreach (var line in File.ReadLines(path))
            {
                if (!line.StartsWith("Pss:", StringComparison.Ordinal)) continue;
                var fields = line[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 2 && fields[1] == "kB"
                    && long.TryParse(fields[0], CultureInfo.InvariantCulture, out var kib)
                    && kib >= 0 && kib <= long.MaxValue / 1024)
                    return kib * 1024;
                break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "GateProcessResources: PSS unavailable, using working set");
        }
        return null;
    }

    private static SystemLoadThrottle.CpuTicks? ReadHostCpu()
        => SystemLoadThrottle.SystemCpuReader.TryRead(out var ticks) ? ticks : null;

    private static IReadOnlyList<GateWindowsProcessEntry> ReadNativeWindowsProcesses()
    {
        var result = new List<GateWindowsProcessEntry>();
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) throw new System.ComponentModel.Win32Exception();
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), ExeFile = "" };
            if (!Process32First(snapshot, ref entry)) throw new System.ComponentModel.Win32Exception();
            do { result.Add(new((int)entry.ProcessId, (int)entry.ParentProcessId)); }
            while (Process32Next(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }
        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}

internal sealed class GateProcessResources : IGateProcessResources
{
    private readonly int _rootPid;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<long> _now;
    private readonly GateProcessResourcePlatform _platform;
    private readonly Dictionary<int, (Process Process, double Cpu)> _tracked = [];
    private SystemLoadThrottle.CpuTicks? _host;
    private double _cpu;
    private double _hostWeighted;
    private double _externalWeighted;
    private int _hostProcessorCount;
    private double _peak;
    private long _peakMemoryBytes;
    private string? _peakMemoryMeasure;
    private long _measuredMs;
    private long _lastMs;
    private long _externalMs;
    private long _recentExternalMs;
    private double _recentCpu;
    private readonly Queue<(long At, double Cpu)> _progress = new();
    private int _samples;
    private bool _available;

    internal GateProcessResources(int rootPid)
        : this(rootPid, GateProcessResourcePlatform.Current)
    {
    }

    internal GateProcessResources(
        int rootPid,
        GateProcessResourcePlatform platform,
        Func<long>? now = null)
    {
        _rootPid = rootPid;
        _platform = platform;
        _now = now ?? (() => _clock.ElapsedMilliseconds);
        _host = _platform.ReadHostCpuTicks();
        Sample();
    }

    public GateResourceEvidence Sample()
    {
        try { return SampleCore(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SilentCatch.Note(ex, "GateProcessResources: resource evidence unavailable");
            _available = false;
            _recentExternalMs = 0;
            _recentCpu = 0;
            return Snapshot(_now());
        }
    }

    private GateResourceEvidence SampleCore()
    {
        var now = _now();
        var elapsed = now - _lastMs;
        if (_samples > 0 && elapsed < 100) return Snapshot(now);
        var before = _cpu;
        var treeAvailable = true;
        try
        {
            var parents = _platform.ReadParents();
            var members = _tracked.Keys.Append(_rootPid).ToHashSet();
            bool added;
            do
            {
                added = false;
                foreach (var (pid, parent) in parents)
                    if (members.Contains(parent)) added |= members.Add(pid);
            } while (added);
            foreach (var pid in members)
            {
                if (_tracked.ContainsKey(pid)) continue;
                try { _tracked[pid] = (Process.GetProcessById(pid), 0); }
                catch (ArgumentException ex) { SilentCatch.Note(ex, "GateProcessResources: child exited before open"); }
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            treeAvailable = false;
            SilentCatch.Note(ex, "GateProcessResources: process snapshot unavailable");
        }
        var memoryBytes = 0L;
        var usedPss = false;
        var usedRss = false;
        foreach (var (pid, entry) in _tracked.ToArray())
        {
            try
            {
                entry.Process.Refresh();
                var cpu = entry.Process.TotalProcessorTime.TotalMilliseconds;
                _cpu += Math.Max(0, cpu - entry.Cpu);
                _tracked[pid] = (entry.Process, cpu);
                if (!entry.Process.HasExited)
                {
                    if (_platform.IsLinux)
                    {
                        if (_platform.ReadPssBytes(pid) is { } pss)
                        {
                            memoryBytes += pss;
                            usedPss = true;
                        }
                        else
                        {
                            memoryBytes += entry.Process.WorkingSet64;
                            usedRss = true;
                        }
                    }
                    continue;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (ex is System.ComponentModel.Win32Exception) treeAvailable = false;
                SilentCatch.Note(ex, "GateProcessResources: child exited during CPU sample");
            }
            entry.Process.Dispose();
            _tracked.Remove(pid);
        }

        if (memoryBytes > _peakMemoryBytes)
        {
            _peakMemoryBytes = memoryBytes;
            _peakMemoryMeasure = usedPss ? usedRss ? "pss+rss" : "pss" : "rss";
        }
        _available = false;
        if (_platform.ReadHostCpuTicks() is { } host)
        {
            if (_host is { } previous && elapsed > 0 && host.Total > previous.Total && host.Idle >= previous.Idle)
            {
                var total = host.Total - previous.Total;
                var idle = Math.Min(total, host.Idle - previous.Idle);
                var hostPercent = 100d * (total - idle) / total;
                // Host tick counters span all host CPUs. The platform boundary
                // therefore reports physical host counters and their matching
                // processor count, including recorded Windows samples in tests.
                var cores = _platform.ProcessorCount;
                var deltaCpu = _cpu - before;
                _progress.Enqueue((now, deltaCpu));
                while (_progress.TryPeek(out var progress) && now - progress.At > 15_000) _progress.Dequeue();
                _recentCpu = _progress.Sum(sample => sample.Cpu);
                var treePercent = Math.Clamp(100d * deltaCpu / elapsed / Math.Max(1, cores), 0, 100);
                _hostProcessorCount = Math.Max(1, cores);
                _hostWeighted += hostPercent * elapsed;
                _externalWeighted += Math.Max(0, hostPercent - treePercent) * elapsed;
                _peak = Math.Max(_peak, hostPercent);
                _measuredMs += elapsed;
                _samples++;
                _available = treeAvailable;
                if (treeAvailable && GateContentionBudget.IsExternalContention(hostPercent, treePercent))
                {
                    _externalMs += elapsed;
                    _recentExternalMs += elapsed;
                }
                else { _recentExternalMs = 0; _recentCpu = 0; }
            }
            _host = host;
        }
        if (!_available) { _recentExternalMs = 0; _recentCpu = 0; }
        _lastMs = now;
        return Snapshot(now);
    }

    internal static long? ReadTreeWorkingSet(IReadOnlyCollection<int> roots)
    {
        if (roots.Count == 0) return 0;
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows()) return null;

        try
        {
            var children = GateProcessResourcePlatform.Current.ReadParents().ToLookup(pair => pair.Value, pair => pair.Key);
            var pending = new Queue<int>(roots);
            var visited = new HashSet<int>();
            long bytes = 0;
            while (pending.TryDequeue(out var pid))
            {
                if (!visited.Add(pid)) continue;
                try
                {
                    using var process = Process.GetProcessById(pid);
                    bytes += process.WorkingSet64;
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                           or System.ComponentModel.Win32Exception)
                {
                    SilentCatch.Note(ex, "Process exited or its working set was unavailable");
                }
                foreach (var child in children[pid]) pending.Enqueue(child);
            }
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            SilentCatch.Note(ex, "Process tree working set unavailable");
            return null;
        }
    }

    private GateResourceEvidence Snapshot(long now)
        => new(now, _cpu, _measuredMs > 0 ? _hostWeighted / _measuredMs : null,
            _samples > 0 ? _peak : null, _externalMs, _recentExternalMs, _recentCpu, _samples, _available, _hostProcessorCount,
            _measuredMs > 0 ? _externalWeighted / _measuredMs : null)
        { PeakProcessTreeRssBytes = _peakMemoryBytes, PeakMemoryMeasure = _peakMemoryMeasure };

    public void Dispose()
    {
        foreach (var entry in _tracked.Values) entry.Process.Dispose();
        _tracked.Clear();
    }

}
