using System.Globalization;
using System.Security.Cryptography;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Gates;

/// <summary>Memory admission shared by the independent worker processes on one gate host.</summary>
internal sealed class GateHostMemory(
    string lockPrefix, long limitBytes, IReadOnlyList<GateHostMemory.Cgroup> groups, Func<string, string[]> read)
{
    internal const long GiB = 1024L * 1024 * 1024;
    private const int MaximumUnits = 64;

    /// <summary>
    /// Admission for one stage invocation. Memory values come only from the project's
    /// stage declarations. A command without its own binding uses the plan command it
    /// repeats. In a plan that uses declarations, a build or test the project lists
    /// without a reservation is serialized on the host (GP-D7 B); a platform-added
    /// command with no declared source keeps the 1 GiB shared default.
    /// </summary>
    internal sealed record Request(ProjectExecutionStage? Stage, ProjectStageResources? Resources,
        bool SharedDefault, string? Invocation)
    {
        /// <param name="stageMeasurement">Shards share their stage's peak; any other narrowed
        /// invocation (filter, guard step, targeted re-run) is measured on its own.</param>
        internal static Request Resolve(VerifyPlan? plan, VerifyCommand? verification, string command, bool stageMeasurement)
        {
            var listed = verification is null ? null : plan?.Listed(verification);
            var stage = verification?.Stage ?? listed?.Stage;
            var invocation = stage is null || stageMeasurement || stage.Command.Trim() == command.Trim() ? null : command;
            if (stage?.Resources is { } declared) return new(stage, declared, SharedDefault: false, invocation);
            var exclusive = plan?.HasStageDeclarations == true
                && verification?.Kind is VerifyCommandKind.Build or VerifyCommandKind.Test
                && (stage is not null || listed is not null);
            return new(stage, exclusive ? null : new(GiB), SharedDefault: !exclusive, invocation);
        }

        internal string Source => SharedDefault ? "central-fallback" : Resources is null ? "exclusive-legacy" : "declared";
    }

    // Round charges up and capacity down after leaving headroom for the host.
    private readonly long _unit = Math.Max(GiB,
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

    /// <summary>
    /// AGT-4744: the innermost memory limit among this process's cgroups and
    /// that group's usage without inactive file cache, the figure
    /// <c>docker stats</c> shows. Null outside a limited cgroup v2 group.
    /// </summary>
    internal static (long Limit, long? Used)? ReadProcessLimit(Func<string, string[]>? read = null)
    {
        if (!OperatingSystem.IsLinux() && read is null) return null;
        read ??= ReadLines;
        var group = ReadCgroups(read).Where(group => group.Limit is not null).MinBy(group => group.Limit);
        if (group is null) return null;
        var current = ParseNumber(read(group.File("memory.current")).FirstOrDefault());
        var inactiveFile = ReadField(read(group.File("memory.stat")), "inactive_file") ?? 0;
        return (group.Limit!.Value, current is { } used ? Math.Max(0, used - inactiveFile) : null);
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
    private long DeclaredCapacityBytes => Math.Min(CapacityBytes, limitBytes - limitBytes / 10);

    // AGT-5227: a measured reservation above the admissible capacity is capped
    // there when the declared startup memory fits; only an oversized declaration
    // is refused.
    private bool Caps(ProjectStageResources resources, long estimate)
        => estimate > DeclaredCapacityBytes && resources.MemoryBytes <= DeclaredCapacityBytes;

    private CapacityException? RefusalFor(ProjectStageResources resources, long estimate)
        => estimate > DeclaredCapacityBytes && !Caps(resources, estimate) ? new(estimate, DeclaredCapacityBytes) : null;

    internal CapacityException? CheckDeclaration(string project, string stageId, string? revision, ProjectStageResources resources)
    {
        var path = DeclarationPeakPath(project, stageId, revision, resources, invocation: null);
        return RefusalFor(resources, Estimate(resources, path is null ? null : ReadNumber(path)));
    }

    // Peak files are host-local. A stage, its shards and the stages of its
    // measurement group share one sample; a narrowed invocation of the stage
    // (a filtered run, a guard step, a targeted re-run) keeps its own sample.
    private string? DeclarationPeakPath(string project, string stageId, string? revision,
        ProjectStageResources? resources, string? invocation, int? processorCount = null)
    {
        if (resources?.MeasuredFloorBytes is null || revision is null) return null;
        string[] fields = [project, resources.MeasurementGroup ?? stageId, revision,
            CapacityBytes.ToString(CultureInfo.InvariantCulture), (processorCount ?? TestEnvelope.ProcessorCount).ToString(CultureInfo.InvariantCulture)];
        return lockPrefix + ".peak-" + Digest(invocation is null ? fields : [.. fields, invocation]) + ".json";
    }

    private long Estimate(ProjectStageResources? resources, long? sampled)
        => sampled is > 0 && resources?.MeasuredFloorBytes is { } floor
            ? Math.Max(floor, (long)Math.Min(long.MaxValue / 2m,
                decimal.Ceiling(sampled.Value * (100m + resources.PeakMarginPercent!.Value) / 100m)))
            : resources?.MemoryBytes ?? CapacityBytes;

    internal async Task<Lease> AcquireAsync(string project, string stageId, string? revision,
        ProjectStageResources? resources, CancellationToken ct, bool trackStage = true,
        bool sharedDefault = false, string? invocation = null, int? processorCount = null)
    {
        var stageSlots = trackStage ? new MachineGateSlots(lockPrefix + ".stage-" + Digest(project, stageId)) : null;
        var peakPath = DeclarationPeakPath(project, stageId, revision, resources, invocation, processorCount);
        var mutex = lockPrefix + ".admission.lock";
        while (true)
        {
            using (await GateSourceCacheRetention.LockAsync(mutex, ct).ConfigureAwait(false))
            {
                var sampled = peakPath is null ? null : ReadNumber(peakPath);
                var estimate = Estimate(resources, sampled);
                // The shared default clamps to the host; a declaration that cannot fit is refused.
                if (resources is not null && !sharedDefault && RefusalFor(resources, estimate) is { } refusal)
                    throw refusal;
                // A capped stage holds every memory unit, so no sibling of its parallel
                // group or other stage on the host runs beside it. Live headroom covers
                // its recorded peak; the margin is what exceeded the host.
                var capped = resources is not null && !sharedDefault && Caps(resources, estimate);

                var needed = IsReplay || resources is null || capped ? Capacity
                    : (int)Math.Clamp(1 + (estimate - 1) / _unit, 1, Capacity);
                if (HasLiveHeadroom(resources is null ? Math.Min(_unit, DeclaredCapacityBytes)
                    : capped ? Math.Min(sampled!.Value, DeclaredCapacityBytes) : Math.Min(estimate, CapacityBytes)))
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
                            if (slots.Count > 0 && MaximumUnits - slots.Count < cap)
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
                                    sampled is > 0 ? "measured" : sharedDefault ? "central-fallback"
                                        : resources is null ? "exclusive-legacy" : "declared")
                                { CappedAtBytes = capped ? DeclaredCapacityBytes : null };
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
        internal long CapacityBytes { get; } = capacity;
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
        /// <summary>The admissible capacity when the computed reservation exceeded it (AGT-5227).</summary>
        internal long? CappedAtBytes { get; init; }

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
