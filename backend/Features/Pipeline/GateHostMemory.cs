using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.Persistence;

namespace AgentStudio.Pipeline;

/// <summary>Memory admission shared by the independent worker processes on one gate host.</summary>
internal sealed class GateHostMemory(string lockPrefix, long limitBytes, IReadOnlyList<string> eventFiles)
{
    internal const long GiB = 1024L * 1024 * 1024;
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
    internal bool CanWatchOom => eventFiles.Count > 0;
    internal bool IsReplay { get; init; }

    internal static GateHostMemory ForWorker(bool replay)
    {
        const string root = "/sys/fs/cgroup";
        var membership = ReadLines("/proc/self/cgroup")
            .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
        var directory = Path.GetFullPath(Path.Combine(root, membership?[4..] ?? ""));
        if (!directory.StartsWith(root + "/", StringComparison.Ordinal)) directory = root;
        var events = new List<string>();
        var limit = long.MaxValue;
        while (true)
        {
            if (ReadNumber(Path.Combine(directory, "memory.max")) is > 0 and var max)
                limit = Math.Min(limit, max);
            var path = Path.Combine(directory, "memory.events");
            if (File.Exists(path)) events.Add(path);
            if (directory == root) break;
            directory = Path.GetDirectoryName(directory)!;
        }
        if (limit == long.MaxValue)
        {
            var total = ReadLines("/proc/meminfo").FirstOrDefault(line => line.StartsWith("MemTotal:", StringComparison.Ordinal));
            limit = total?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [_, var kib, ..]
                && long.TryParse(kib, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value * 1024 : Math.Max(GiB, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        }
        return new GateHostMemory(BuildTestGateRunner.MachineGateLockPath + ".memory", limit, events) { IsReplay = replay };
    }

    internal static bool IsFrontendBuild(string command) => FrontendBuild.IsMatch(command);

    internal long?[] ReadOomKills()
        => eventFiles.Select(path => ReadLines(path)
            .FirstOrDefault(line => line.StartsWith("oom_kill ", StringComparison.Ordinal)) is { } line
            && long.TryParse(line.AsSpan("oom_kill ".Length), CultureInfo.InvariantCulture, out var count)
                ? (long?)count : null).ToArray();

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
                var leases = await _units.TryAcquireFreeAsync(Capacity, needed, ct).ConfigureAwait(false);
                if (leases.Count == needed) return new Lease(leases, peakPath, lockPrefix + ".admission.lock");
                foreach (var lease in leases) lease.Dispose();
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
    }

    private static long? ReadNumber(string path)
        => long.TryParse(ReadLines(path).FirstOrDefault(), CultureInfo.InvariantCulture, out var value) ? value : null;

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
