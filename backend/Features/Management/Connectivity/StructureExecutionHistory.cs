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
    private readonly Dictionary<string, RunnerCapabilitySnapshotDto> _registrations = new(StringComparer.Ordinal);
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
                .ThenByDescending(report => report.Telemetry?.ObservedAt)
                .ThenBy(report => report.InstanceId, StringComparer.Ordinal).First())
            .OrderByDescending(report => report.LastSeenAt).ThenBy(report => report.RunnerId, StringComparer.Ordinal)
            .Take(ReportLimit + 1).ToArray();
        var current = CurrentRegistrations(fresh.Take(ReportLimit), now);
        var machines = current.Where(report => !string.IsNullOrEmpty(report.Telemetry?.Placement?.KernelId))
            .GroupBy(report => report.Telemetry!.Placement!.KernelId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group
                .OrderByDescending(report => report.Telemetry!.Placement is { Kind: HostPlacementKinds.Container, ParentMachineId: not null })
                .ThenBy(report => MachineId(report, studioMachineId, studioKernelId), StringComparer.Ordinal)
                .Select(report => MachineId(report, studioMachineId, studioKernelId)).First(), StringComparer.Ordinal);
        var locations = current.ToDictionary(report => report.RunnerId, report =>
        {
            var place = report.Telemetry?.Placement;
            var machine = place?.KernelId is { } kernel && machines.TryGetValue(kernel, out var known)
                ? known : MachineId(report, studioMachineId, studioKernelId);
            return new ExecutionLocation(report.HostId, machine, place?.KernelId, place?.Kind,
                place?.MachineVirtualization, place?.ContainerName,
                place?.Ancestors?.Take(16).ToArray() ?? []);
        }, StringComparer.Ordinal);

        var hostCpu = current.Where(report => report.Telemetry is { } telemetry && Heartbeat(report, telemetry, now) is not null)
            .Select(report =>
            {
                var telemetry = report.Telemetry!;
                return new ExecutionHostCpu(locations[report.RunnerId], telemetry.CpuPercent,
                    telemetry.CpuCores > 0 ? telemetry.CpuCores : null, Heartbeat(report, telemetry, now)!);
            })
            .GroupBy(point => point.Location.MachineId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(point => point.Sample.ObservedAt)
                .ThenBy(point => point.Sample.ObservedBy, StringComparer.Ordinal).First())
            .Where(point => Advance(_hostSamples, point.Location.MachineId, point.Sample)).ToArray();

        var containers = current.SelectMany(report =>
        {
            if (report.Telemetry?.Structure is not { } reading || Cgroup(reading, now) is not { } stamp)
                return Enumerable.Empty<ExecutionContainerCpu>();
            return (reading.StudioContainers ?? []).Select(container => new ExecutionContainerCpu(locations[report.RunnerId],
                container.Id, container.Role, container.Resources.CpuCoresUsed, stamp));
        }).GroupBy(point => (point.Location.MachineId, point.ContainerId))
            .Select(group => group.OrderByDescending(point => point.Sample.ObservedAt)
                .ThenBy(point => point.Sample.ObservedBy, StringComparer.Ordinal).First())
            .OrderByDescending(point => point.Sample.ObservedAt).ThenBy(point => point.ContainerId, StringComparer.Ordinal)
            .Take(ContainerLimit + 1).ToArray();
        var containerCpu = containers.Take(ContainerLimit)
            .Where(point => Advance(_containerSamples, (point.Location.MachineId, point.ContainerId), point.Sample)).ToArray();

        var slots = current.Select(report => Slots(report, locations[report.RunnerId], now))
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

    private RunnerCapabilitySnapshotDto[] CurrentRegistrations(IEnumerable<RunnerCapabilitySnapshotDto> reports, DateTime now)
    {
        Trim(_registrations, report => report.LastSeenAt + HeartbeatLifetime <= now);
        var current = new List<RunnerCapabilitySnapshotDto>();
        foreach (var incomingReport in reports)
        {
            var report = incomingReport;
            if (_registrations.TryGetValue(report.RunnerId, out var previous))
            {
                if (report.RegisteredAt < previous.RegisteredAt || report.LastSeenAt < previous.LastSeenAt)
                    continue;
                if (previous.InstanceId == report.InstanceId && previous.HostId == report.HostId
                    && report.Telemetry is { } late && previous.Telemetry is { } accepted)
                {
                    // Heartbeat CPU and cgroups have independent clocks.
                    var cgroups = late.Structure is { } incoming && accepted.Structure is { } known
                        && incoming.ObservedAt < known.ObservedAt ? known : late.Structure;
                    report = report with { Telemetry = (late.ObservedAt < accepted.ObservedAt ? accepted : late)
                        with { Structure = cgroups } };
                }
            }
            current.Add(report);
        }

        foreach (var report in current) _registrations[report.RunnerId] = report;
        return current.ToArray();
    }

    private ExecutionRoleSlots? Slots(RunnerCapabilitySnapshotDto report, ExecutionLocation location, DateTime now)
    {
        var registered = new StructureStamp(report.RegisteredAt, "runner registration", report.LastSeenAt + HeartbeatLifetime);
        var advertised = report.Telemetry?.Structure is { SlotLimit: { } max } reading && Cgroup(reading, now) is { } stamp
            ? new ExecutionSlotCount(max, stamp)
            : new ExecutionSlotCount(report.RoleMaxParallelism, registered);
        var occupied = report.Telemetry is { } telemetry && Heartbeat(report, telemetry, now) is { } heartbeat
            ? new ExecutionSlotCount(telemetry.ActiveSlots, heartbeat) : null;
        var point = new ExecutionRoleSlots(location, report.RunnerId, report.InstanceId, report.Name,
            ObservedStructureProjection.RoleOf(report), advertised, occupied);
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
        IReadOnlyList<RunnerCapabilitySnapshotDto> reports, IReadOnlyDictionary<string, ExecutionLocation> locations)
    {
        if (leases is null || leases.ObservedAt > now || leases.ObservedAt + LeaseReadLifetime <= now)
            return new(new(now, "execution authority unavailable", now), null, Incomplete: true);
        var stamp = new StructureStamp(leases.ObservedAt, "execution authority", leases.ObservedAt + LeaseReadLifetime);
        var byRunner = reports.ToDictionary(report => report.RunnerId, StringComparer.Ordinal);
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

    private static string MachineId(RunnerCapabilitySnapshotDto report, string studioMachineId, string? studioKernelId)
        => report.Telemetry?.Placement is { Kind: HostPlacementKinds.Container, ParentMachineId: { } parent } ? parent
            : studioKernelId is not null && studioKernelId == report.Telemetry?.Placement?.KernelId ? studioMachineId
            : report.HostId;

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
