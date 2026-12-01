using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Management;

public sealed record ExecutionLocation(string HostId, string MachineId, string? KernelId, string? Kind,
    string? MachineVirtualization, string? ContainerName, IReadOnlyList<HostPlacementAncestorDto> Ancestors);

public sealed record ExecutionHostCpu(ExecutionLocation Location, double? WholeHostPercent, int? LogicalCores,
    StructureStamp Sample);

public sealed record ExecutionContainerCpu(ExecutionLocation Location, string ContainerId, string? Role,
    double? CpuCoresUsed, StructureStamp Sample);

public sealed record ExecutionSlotCount(int? Slots, StructureStamp Sample);

public sealed record ExecutionRoleSlots(ExecutionLocation Location, string ExecutorId, string InstanceId, string Name,
    string Role, ExecutionSlotCount Advertised, ExecutionSlotCount? Occupied);

public sealed record ExecutionWorkload(ExecutionAttemptLease Lease, ExecutionLocation Location, StructureStamp Sample);

public sealed record ExecutionWorkloads(StructureStamp Sample, IReadOnlyList<ExecutionWorkload>? Bindings, bool Incomplete);

public sealed record StructureExecutionFrame(DateTime At, IReadOnlyList<ExecutionHostCpu> HostCpu,
    IReadOnlyList<ExecutionContainerCpu> ContainerCpu, IReadOnlyList<ExecutionRoleSlots> RoleSlots,
    ExecutionWorkloads Workloads, bool CapacityAvailable, bool CapacityTruncated);

public sealed record StructureExecutionSnapshot(DateTime? SampledAt, DateTime AsOf, string? ProjectId, int StepSeconds,
    int WindowSeconds, IReadOnlyList<StructureExecutionFrame> Frames, ExecutionWorkloads? CurrentWorkloads);

/// <summary>One bounded, process-local history for all Structure readers. Only the background sampler writes it.</summary>
internal sealed class StructureExecutionHistory
{
    internal const int StepSeconds = 15;
    internal const int WindowSeconds = 900;
    internal const int ReportLimit = 128;
    private const int ContainerLimit = 128;
    private static readonly TimeSpan HeartbeatLifetime = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan LeaseReadLifetime = TimeSpan.FromSeconds(30);
    private sealed record Registration(RunnerCapabilitySnapshotDto Report, HostTelemetrySnapshotDto? Heartbeat,
        HostStructureReading? Cgroup, DateTime? CgroupObservedAt)
    {
        // Only an accepted heartbeat valid at the frame time places a runner; rejected future-dated telemetry never does.
        internal HostPlacementDto? Placement { get; init; }
    }

    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StructureStamp> _hostSamples = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Machine, string Container), StructureStamp> _containerSamples = new();
    private readonly Dictionary<string, ExecutionRoleSlots> _slotSamples = new(StringComparer.Ordinal);
    private volatile StructureExecutionFrame[] _frames = [];

    internal bool IsDue(DateTime now) => _frames.LastOrDefault() is not { } last
        || now >= last.At.AddSeconds(StepSeconds);

    internal void Sample(DateTime now, IReadOnlyList<RunnerCapabilitySnapshotDto>? reports, ExecutionLeaseObservation? leases,
        string studioMachineId, string? studioKernelId)
    {
        var fresh = (reports ?? []).Where(report => report.Status == "active" && report.LastSeenAt <= now
                && report.LastSeenAt + HeartbeatLifetime > now)
            .GroupBy(report => report.RunnerId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(report => report.RegisteredAt)
                .ThenByDescending(report => report.LastSeenAt)
                .ThenByDescending(report => report.Telemetry is { } telemetry && telemetry.ObservedAt <= now
                    ? telemetry.ObservedAt : (DateTime?)null)
                .ThenBy(report => report.InstanceId, StringComparer.Ordinal).First())
            .OrderByDescending(report => report.LastSeenAt).ThenBy(report => report.RunnerId, StringComparer.Ordinal)
            .Take(ReportLimit + 1).ToArray();
        var current = CurrentRegistrations(fresh.Take(ReportLimit), now);
        var machines = current.Where(registration => !string.IsNullOrEmpty(registration.Placement?.KernelId))
            .GroupBy(registration => registration.Placement!.KernelId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group
                .OrderByDescending(registration => registration.Placement is { Kind: HostPlacementKinds.Container, ParentMachineId: not null })
                .ThenBy(registration => MachineId(registration, studioMachineId, studioKernelId), StringComparer.Ordinal)
                .Select(registration => MachineId(registration, studioMachineId, studioKernelId)).First(), StringComparer.Ordinal);
        var locations = current.ToDictionary(registration => registration.Report.RunnerId, registration =>
        {
            var place = registration.Placement;
            var machine = place?.KernelId is { } kernel && machines.TryGetValue(kernel, out var known)
                ? known : MachineId(registration, studioMachineId, studioKernelId);
            return new ExecutionLocation(registration.Report.HostId, machine, place?.KernelId, place?.Kind,
                place?.MachineVirtualization, place?.ContainerName,
                place?.Ancestors?.Take(16).ToArray() ?? []);
        }, StringComparer.Ordinal);

        var hostCpu = current.Select(registration =>
            {
                var report = registration.Report;
                return registration.Heartbeat is { } telemetry && Heartbeat(report, telemetry, now) is { } stamp
                    ? new ExecutionHostCpu(locations[report.RunnerId], telemetry.CpuPercent,
                        telemetry.CpuCores > 0 ? telemetry.CpuCores : null, stamp)
                    : null;
            })
            .OfType<ExecutionHostCpu>()
            .GroupBy(point => point.Location.MachineId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(point => point.Sample.ObservedAt)
                .ThenBy(point => point.Sample.ObservedBy, StringComparer.Ordinal).First())
            .Where(point => Advance(_hostSamples, point.Location.MachineId, point.Sample)).ToArray();

        var containers = current.SelectMany(registration =>
        {
            if (registration.Cgroup is not { } reading || Cgroup(reading, now) is not { } stamp)
                return Enumerable.Empty<ExecutionContainerCpu>();
            return (reading.StudioContainers ?? []).Select(container => new ExecutionContainerCpu(
                locations[registration.Report.RunnerId], container.Id, container.Role, container.Resources.CpuCoresUsed, stamp));
        }).GroupBy(point => (point.Location.MachineId, point.ContainerId))
            .Select(group => group.OrderByDescending(point => point.Sample.ObservedAt)
                .ThenBy(point => point.Sample.ObservedBy, StringComparer.Ordinal).First())
            .OrderByDescending(point => point.Sample.ObservedAt).ThenBy(point => point.ContainerId, StringComparer.Ordinal)
            .Take(ContainerLimit + 1).ToArray();
        var containerCpu = containers.Take(ContainerLimit)
            .Where(point => Advance(_containerSamples, (point.Location.MachineId, point.ContainerId), point.Sample)).ToArray();

        var slots = current.Select(registration => Slots(registration, locations[registration.Report.RunnerId], now))
            .OfType<ExecutionRoleSlots>().ToArray();
        var workload = Workloads(now, leases, current, locations);
        var frame = new StructureExecutionFrame(now, hostCpu, containerCpu, slots, workload, reports is not null,
            fresh.Length > ReportLimit || containers.Length > ContainerLimit);

        var cutoff = now.AddSeconds(-WindowSeconds);
        _frames = [.. _frames.Where(item => item.At > cutoff), frame];
        Trim(_hostSamples, sample => sample.FreshUntil <= now);
        Trim(_containerSamples, sample => sample.FreshUntil <= now);
        Trim(_slotSamples, sample => sample.Advertised.Sample.FreshUntil <= now);
    }

    internal StructureExecutionSnapshot Read(DateTime now, string? projectId, Func<string, bool> visible)
    {
        var source = _frames;
        var frames = source.Where(frame => frame.At > now.AddSeconds(-WindowSeconds))
            .Select(frame => frame with { Workloads = Filter(frame.Workloads) }).ToArray();
        var latest = frames.LastOrDefault();
        var current = latest?.Workloads;
        if (current?.Bindings is { } bindings)
            current = current with
            {
                Bindings = current.Sample.FreshUntil <= now ? null
                    : bindings.Where(binding => binding.Sample.FreshUntil > now).ToArray()
            };
        return new(latest?.At, now, projectId, StepSeconds, WindowSeconds, frames, current);

        ExecutionWorkloads Filter(ExecutionWorkloads workloads) => workloads.Bindings is not { } all ? workloads
            : workloads with { Bindings = all.Where(binding => binding.Lease.ProjectId is { } id && visible(id)).ToArray() };
    }

    private Registration[] CurrentRegistrations(IEnumerable<RunnerCapabilitySnapshotDto> reports, DateTime now)
    {
        Trim(_registrations, registration => registration.Report.LastSeenAt + HeartbeatLifetime <= now);
        var current = new List<Registration>();
        foreach (var report in reports)
        {
            _registrations.TryGetValue(report.RunnerId, out var previous);
            if (previous is not null && (report.RegisteredAt < previous.Report.RegisteredAt
                || report.LastSeenAt < previous.Report.LastSeenAt))
                continue;
            if (previous is not null
                && (previous.Report.InstanceId != report.InstanceId || previous.Report.HostId != report.HostId))
                previous = null;

            // Heartbeat CPU and cgroups have independent clocks.
            var heartbeat = report.Telemetry;
            if (heartbeat is not null && (heartbeat.ObservedAt > now
                || heartbeat.ObservedAt < previous?.Heartbeat?.ObservedAt))
                heartbeat = previous?.Heartbeat;

            var cgroup = report.Telemetry?.Structure;
            var cgroupObservedAt = previous?.CgroupObservedAt;
            if (cgroup is not null)
            {
                if (cgroup.ObservedAt > now || cgroup.ObservedAt < cgroupObservedAt)
                    cgroup = previous?.Cgroup;
                else
                    cgroupObservedAt = cgroup.ObservedAt;
            }

            // An omitted reading is unavailable but keeps the boundary for delayed readings.
            var registration = new Registration(report, heartbeat, cgroup, cgroupObservedAt)
            {
                Placement = heartbeat is not null && Heartbeat(report, heartbeat, now) is not null ? heartbeat.Placement : null,
            };
            _registrations[report.RunnerId] = registration;
            current.Add(registration);
        }
        return current.ToArray();
    }

    private ExecutionRoleSlots? Slots(Registration registration, ExecutionLocation location, DateTime now)
    {
        var report = registration.Report;
        var registered = new StructureStamp(report.RegisteredAt, "runner registration", report.LastSeenAt + HeartbeatLifetime);
        var reading = registration.Cgroup;
        var cgroupStamp = reading is null ? null : Cgroup(reading, now);
        var advertised = cgroupStamp is not null && reading?.SlotLimit is { } max
            ? new ExecutionSlotCount(max, cgroupStamp)
            : new ExecutionSlotCount(report.RoleMaxParallelism, registered);
        var occupied = registration.Heartbeat is { } telemetry && Heartbeat(report, telemetry, now) is { } heartbeat
            ? new ExecutionSlotCount(telemetry.ActiveSlots, heartbeat) : null;
        var point = new ExecutionRoleSlots(location, report.RunnerId, report.InstanceId, report.Name,
            ObservedStructureProjection.RoleOf(report, cgroupStamp is not null ? reading : null), advertised, occupied);
        if (_slotSamples.TryGetValue(report.RunnerId, out var previous)
            && previous.InstanceId == point.InstanceId
            && previous.Location.KernelId == point.Location.KernelId
            && previous.Location.MachineId == point.Location.MachineId
            && previous.Location.HostId == point.Location.HostId
            && previous.Role == point.Role && previous.Name == point.Name
            && previous.Advertised == point.Advertised && previous.Occupied == point.Occupied)
            return null;
        _slotSamples[report.RunnerId] = point;
        return point;
    }

    private static ExecutionWorkloads Workloads(DateTime now, ExecutionLeaseObservation? leases,
        IReadOnlyList<Registration> registrations, IReadOnlyDictionary<string, ExecutionLocation> locations)
    {
        if (leases is null || leases.ObservedAt > now || leases.ObservedAt + LeaseReadLifetime <= now)
            return new(new(now, "execution authority unavailable", now), null, Incomplete: true);
        var stamp = new StructureStamp(leases.ObservedAt, "execution authority", leases.ObservedAt + LeaseReadLifetime);
        var byRunner = registrations.ToDictionary(registration => registration.Report.RunnerId,
            registration => registration.Report, StringComparer.Ordinal);
        var bindings = new List<ExecutionWorkload>();
        var incomplete = leases.Truncated;
        foreach (var lease in leases.Attempts.DistinctBy(lease => (lease.Kind, lease.AttemptId)))
        {
            if (lease.ExpiresAt <= now || lease.AcquiredAt > leases.ObservedAt) continue;
            if (lease.ProjectId is null || !byRunner.TryGetValue(lease.ExecutorId, out var report)
                || (lease.HostId is not null && report.HostId != lease.HostId)
                || (lease.InstanceId is { Length: > 0 } instance
                    ? report.InstanceId != instance
                    : lease.HostId is null || lease.AcquiredAt < report.RegisteredAt))
            {
                incomplete = true;
                continue;
            }
            bindings.Add(new(lease, locations[report.RunnerId], stamp with
            {
                FreshUntil = new[] { stamp.FreshUntil, report.LastSeenAt + HeartbeatLifetime, lease.ExpiresAt }.Min()
            }));
        }
        return new(stamp, bindings, incomplete);
    }

    private static string MachineId(Registration registration, string studioMachineId, string? studioKernelId)
        => registration.Placement is { Kind: HostPlacementKinds.Container, ParentMachineId: { } parent } ? parent
            : studioKernelId is not null && studioKernelId == registration.Placement?.KernelId ? studioMachineId
            : registration.Report.HostId;

    private static StructureStamp? Heartbeat(RunnerCapabilitySnapshotDto report, HostTelemetrySnapshotDto telemetry, DateTime now)
        => telemetry.ObservedAt <= now && telemetry.ObservedAt + HeartbeatLifetime > now
            ? new(telemetry.ObservedAt, report.RunnerId, telemetry.ObservedAt + HeartbeatLifetime) : null;

    private static StructureStamp? Cgroup(HostStructureReading reading, DateTime now)
    {
        if (reading.ObservedAt > now || reading.ObservedAt <= now - HeartbeatLifetime || reading.FreshUntil <= now)
            return null;
        var freshUntil = reading.ObservedAt + HeartbeatLifetime;
        return new(reading.ObservedAt, reading.ObservedBy,
            reading.FreshUntil < freshUntil ? reading.FreshUntil : freshUntil);
    }

    private static bool Advance<TKey>(Dictionary<TKey, StructureStamp> samples, TKey key, StructureStamp stamp) where TKey : notnull
    {
        if (samples.TryGetValue(key, out var previous) && stamp.ObservedAt <= previous.ObservedAt) return false;
        samples[key] = stamp;
        return true;
    }

    private static void Trim<TKey, TValue>(Dictionary<TKey, TValue> items, Func<TValue, bool> expired) where TKey : notnull
    {
        foreach (var key in items.Where(item => expired(item.Value)).Select(item => item.Key).ToArray())
            items.Remove(key);
    }
}
