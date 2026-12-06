using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Persistence;

namespace AgentStudio.Pipeline;

/// <summary>Memory admission shared by the independent worker processes on one gate host.</summary>
internal sealed class GateHostMemory(
    string lockPrefix, long limitBytes, IReadOnlyList<GateHostMemory.Cgroup> groups, Func<string, string[]> read)
{
    internal const long GiB = 1024L * 1024 * 1024;
    private const int MaximumUnits = 64;

    // Round charges up and capacity down after leaving headroom for the host.
    private readonly long _unit = Math.Max(Math.Min(GiB, limitBytes - limitBytes / 10),
        (limitBytes - limitBytes / 10 + MaximumUnits - 1) / MaximumUnits);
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

    internal long CapacityBytes => Capacity * _unit;

    internal async Task<Lease> AcquireAsync(string project, string stageId, string? revision,
        ProjectStageResources? resources, CancellationToken ct, bool trackStage = true)
    {
        var stageSlots = trackStage ? new MachineGateSlots(lockPrefix + ".stage-" + Digest(project, stageId)) : null;
        // Peak files are host-local. Include the envelope and capacity class so
        // changes to the host configuration cannot reuse an incompatible sample.
        var peakPath = resources?.MeasuredFloorBytes is null || revision is null ? null
            : lockPrefix + ".peak-" + Digest(project, resources.MeasurementGroup ?? stageId, revision,
                CapacityBytes.ToString(CultureInfo.InvariantCulture), TestEnvelope.ProcessorCount.ToString(CultureInfo.InvariantCulture))
                + ".json";
        var mutex = lockPrefix + ".admission.lock";
        while (true)
        {
            using (await GateSourceCacheRetention.LockAsync(mutex, ct).ConfigureAwait(false))
            {
                var sampled = peakPath is null ? null : ReadNumber(peakPath);
                var estimate = sampled is > 0 && resources?.MeasuredFloorBytes is { } floor
                    ? Math.Max(floor, (long)Math.Min(long.MaxValue / 2m,
                        decimal.Ceiling(sampled.Value * (100m + resources.PeakMarginPercent!.Value) / 100m)))
                    : resources?.MemoryBytes ?? CapacityBytes;
                if (estimate > CapacityBytes)
                    throw new CapacityException(estimate, CapacityBytes);

                var needed = IsReplay || resources is null ? Capacity : (int)(1 + (estimate - 1) / _unit);
                if (HasLiveHeadroom(resources is null ? _unit : estimate))
                {
                    MachineGateSlots.Lease? stageLease = null;
                    IReadOnlyList<MachineGateSlots.Lease> memoryLeases = [];
                    var acquired = false;
                    try
                    {
                        if (stageSlots is not null)
                        {
                            // Use the full slot namespace even when a newer revision lowers
                            // the cap. A worker holding a higher slot still counts.
                            var cap = resources?.MaxPerHost ?? MaximumUnits;
                            var slots = await stageSlots.TryAcquireFreeAsync(MaximumUnits, MaximumUnits, ct).ConfigureAwait(false);
                            if (MaximumUnits - slots.Count < cap)
                                stageLease = slots[0];
                            foreach (var slot in slots)
                                if (slot != stageLease) slot.Dispose();
                        }
                        if (stageSlots is null || stageLease is not null)
                        {
                            memoryLeases = await _units.TryAcquireFreeAsync(Capacity, needed, ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            acquired = memoryLeases.Count == needed;
                            if (acquired)
                                return new Lease(memoryLeases, stageLease, peakPath, mutex, estimate, needed * _unit,
                                    resources is null ? "exclusive-legacy" : sampled is > 0 ? "measured" : "declared");
                        }
                    }
                    finally
                    {
                        if (!acquired)
                        {
                            foreach (var lease in memoryLeases) lease.Dispose();
                            stageLease?.Dispose();
                        }
                    }
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
    }

    private static string Digest(params string[] fields)
        => Convert.ToHexStringLower(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fields)));

    internal sealed class CapacityException(long requested, long capacity)
        : Exception($"Stage requires {requested} bytes but this host admits {capacity} bytes.")
    {
        internal long RequestedBytes { get; } = requested;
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

    internal sealed class Lease(IReadOnlyList<MachineGateSlots.Lease> units, MachineGateSlots.Lease? stageLease,
        string? peakPath, string mutex, long requestedBytes, long reservedBytes, string source) : IDisposable
    {
        internal long RequestedBytes { get; } = requestedBytes;
        internal long ReservedBytes { get; } = reservedBytes;
        internal string Source { get; } = source;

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
            stageLease?.Dispose();
        }
    }
}
