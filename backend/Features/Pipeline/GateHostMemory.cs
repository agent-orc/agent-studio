using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Persistence;

namespace AgentStudio.Pipeline;

/// <summary>Memory admission shared by the independent worker processes on one gate host.</summary>
internal sealed class GateHostMemory(
    string lockPrefix, long limitBytes, IReadOnlyList<GateHostMemory.Cgroup> groups, Func<string, string[]> read)
{
    internal const long GiB = 1024L * 1024 * 1024;
    internal const string FrontendGoMemoryLimit = "8GiB";
    private const int MaximumUnits = 64;
    private const long FrontendBuildBytes = 16 * GiB;
    private const long UnmeasuredTestBytes = 16 * GiB;
    private const long MinimumMeasuredTestBytes = 4 * GiB;
    private static readonly Regex FrontendBuild = new(
        @"(?:^|[\s/])(?:npm-frontend\.sh|npm)\s+run\s+build\b|\bng\s+build\b",
        RegexOptions.CultureInvariant);

    // Keep headroom for the OS, worker processes, and cache. Round stage
    // charges up and capacity down so rounding never overcommits the host.
    private readonly long _unit = Math.Max(GiB, (limitBytes - limitBytes / 10 + MaximumUnits - 1) / MaximumUnits);
    private readonly MachineGateSlots _units = new(lockPrefix);
    private int Capacity => (int)Math.Clamp((limitBytes - limitBytes / 10) / _unit, 1, MaximumUnits);
    internal bool CanWatchOom => groups.Any(group => group.WatchOom);
    internal bool IsReplay { get; init; }

    internal sealed record Cgroup(string Directory, long? Limit, bool WatchOom)
    {
        internal string File(string name) => Path.Combine(Directory, name);
    }

    internal static GateHostMemory ForWorker(
        bool replay, Func<string, string[]>? read = null, string? lockPrefix = null)
    {
        read ??= ReadLines;
        lockPrefix ??= BuildTestGateRunner.MachineGateLockPath + ".memory";
        var groups = OperatingSystem.IsLinux() ? ReadCgroups(read) : [];
        var limit = groups.Min(group => group.Limit);
        if (limit is null)
        {
            var total = ReadField(read("/proc/meminfo"), "MemTotal:");
            limit = total is > 0 && total <= long.MaxValue / 1024
                ? total * 1024 : Math.Max(GiB, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        }
        return new GateHostMemory(lockPrefix, limit.Value, groups, read) { IsReplay = replay };
    }

    private static List<Cgroup> ReadCgroups(Func<string, string[]> read)
    {
        const string root = "/sys/fs/cgroup";
        var membership = read("/proc/self/cgroup")
            .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
        var directory = Path.GetFullPath(Path.Combine(root, membership?[4..] ?? ""));
        if (!directory.StartsWith(root + "/", StringComparison.Ordinal)) directory = root;
        var groups = new List<Cgroup>();
        while (true)
        {
            var limit = ParseNumber(read(Path.Combine(directory, "memory.max")).FirstOrDefault());
            var watchOom = ReadField(read(Path.Combine(directory, "memory.events")), "oom_kill") is not null;
            if (limit is > 0 || watchOom)
                groups.Add(new Cgroup(directory, limit is > 0 ? limit : null, watchOom));
            if (directory == root) break;
            directory = Path.GetDirectoryName(directory)!;
        }
        return groups;
    }

    internal static bool IsFrontendBuild(string command) => FrontendBuild.IsMatch(command);

    internal long?[] ReadOomKills()
        => groups.Where(group => group.WatchOom)
            .Select(group => ReadField(read(group.File("memory.events")), "oom_kill")).ToArray();

    internal bool OomKillSince(long?[] before)
    {
        var current = ReadOomKills();
        for (var index = 0; index < current.Length; index++)
            if (current[index] > before[index]) return true;
        return false;
    }

    internal async Task<Lease> AcquireAsync(string command, string? measuredCommand, CancellationToken ct)
    {
        var frontend = IsFrontendBuild(command);
        var peakPath = frontend || measuredCommand is null ? null : lockPrefix + ".peak-" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(measuredCommand))) + ".json";
        while (true)
        {
            using (await GateSourceCacheRetention.LockAsync(lockPrefix + ".admission.lock", ct).ConfigureAwait(false))
            {
                var sampled = peakPath is null ? null : ReadNumber(peakPath);
                var estimate = sampled is > 0
                    ? Math.Max(MinimumMeasuredTestBytes, sampled.Value + sampled.Value / 4)
                    : frontend ? FrontendBuildBytes
                    : peakPath is not null ? UnmeasuredTestBytes : GiB;
                var needed = IsReplay ? Capacity : (int)Math.Clamp(1 + (estimate - 1) / _unit, 1, Capacity);
                if (HasLiveHeadroom(Math.Min(estimate, Capacity * _unit)))
                {
                    var leases = await _units.TryAcquireFreeAsync(Capacity, needed, ct).ConfigureAwait(false);
                    if (leases.Count == needed) return new Lease(leases, peakPath, lockPrefix + ".admission.lock");
                    foreach (var lease in leases) lease.Dispose();
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
    }

    private bool HasLiveHeadroom(long bytes)
    {
        foreach (var group in groups)
        {
            if (group.Limit is not { } limit
                || ParseNumber(read(group.File("memory.current")).FirstOrDefault()) is not { } current)
                continue;
            // Idle file cache can be reclaimed as demand rises. Counting it
            // against admission could keep an idle, warm host blocked.
            var inactiveFile = ReadField(read(group.File("memory.stat")), "inactive_file") ?? 0;
            var workingBytes = current - Math.Min(current, inactiveFile);
            if (bytes > limit - limit / 10 - workingBytes) return false;
        }
        return true;
    }

    private static long? ReadField(string[] lines, string key)
    {
        foreach (var line in lines)
        {
            if (line.StartsWith(key, StringComparison.Ordinal) && line.Length > key.Length
                && char.IsWhiteSpace(line[key.Length]))
            {
                var fields = line[key.Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                return ParseNumber(fields.FirstOrDefault());
            }
        }
        return null;
    }

    private static long? ParseNumber(string? raw)
        => long.TryParse(raw, CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;

    private static long? ReadNumber(string path) => ParseNumber(ReadLines(path).FirstOrDefault());

    private static string[] ReadLines(string path)
    {
        try { return File.ReadAllLines(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return []; }
    }

    internal sealed class Lease(IReadOnlyList<MachineGateSlots.Lease> units, string? peakPath, string mutex) : IDisposable
    {
        internal async Task RecordPeakAsync(long bytes, CancellationToken ct)
        {
            if (peakPath is null || bytes <= 0) return;
            try
            {
                using var admission = await GateSourceCacheRetention.LockAsync(mutex, ct).ConfigureAwait(false);
                if (bytes > (ReadNumber(peakPath) ?? 0))
                    new AtomicJsonFileWriter().Write(peakPath, bytes.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            { SilentCatch.Note(ex, "GateHostMemory: could not record stage peak"); }
        }

        public void Dispose()
        {
            foreach (var lease in units) lease.Dispose();
        }
    }
}
